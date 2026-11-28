using System.ComponentModel;

namespace Ocr;

/// <summary>Hosts the app in the terminal's alternate screen with a pinned status bar, re-centering on resize.</summary>
internal static class Screen
{
    private const string WorkingHint = "↑/↓ j/k scroll · PgUp/PgDn page · g/G top/end · Ctrl+C quit";
    private const int BottomMargin = 2;

    private static readonly object Gate = new();
    private static readonly List<IRenderable> History = [];
    private static Func<IRenderable>? _view;
    private static Func<(Markup Content, int Width)>? _progressView;
    private static IReadOnlyList<Segment[]>? _renderedLines;
    private static Timer? _timer;
    private static TerminalInputMode? _inputMode;
    private static (int W, int H) _size;
    private static bool _progressActive;
    private static bool _helpMode;
    private static bool _dirtyLines = true;
    private static bool _autoScroll = true;
    private static int _readingInput;
    private static int _scrollOffset;
    private static int _renderedWidth;
    private static int _tickCount;
    private static long _lastProgressRefreshMs;
    private static Stopwatch? _busyClock;

    /// <summary>Gets the state text shown at the left of the status bar.</summary>
    internal static string State { get; private set; } = "Working";

    /// <summary>Gets the key hints shown at the right of the status bar.</summary>
    internal static string Hint { get; private set; } = WorkingHint;

    /// <summary>Gets whether the full-screen view is currently shown.</summary>
    internal static bool Active { get; private set; }

    /// <summary>Gets whether the terminal can host the full-screen view.</summary>
    internal static bool Available =>
        !Console.IsOutputRedirected && !Console.IsInputRedirected &&
        Environment.GetEnvironmentVariable("TERM") != "dumb" &&
        AnsiConsole.Profile.Capabilities.Ansi;

    /// <summary>Gets the width of the centered content column.</summary>
    internal static int Width => Console.IsOutputRedirected ? 84 : Math.Clamp(Console.WindowWidth - 4, 20, 100);

    /// <summary>Places a block in a left-aligned column centered in the terminal.</summary>
    internal static IRenderable Wrap(IRenderable item) =>
        Align.Center(new Rows(new Grid { Width = Width }.AddColumn().AddRow(item)));

    /// <summary>Runs the body in the alternate screen and restores the previous terminal content afterwards.</summary>
    internal static void Run(Action body)
    {
        Active = true;
        Console.CancelKeyPress += (_, _) => Leave();
        try
        {
            _inputMode = TerminalInputMode.DisableEcho();
            Ctl("\e[?1049h");
            _timer = new Timer(_ => Tick(), null, 50, 50);
            Paint();
            body();
        }
        finally
        {
            Leave();
        }
    }

    /// <summary>Leaves the alternate screen; safe to call more than once.</summary>
    internal static void Leave()
    {
        lock (Gate)
        {
            if (!Active)
                return;
            Active = false;
            _timer?.Dispose();
            Ctl("\e[r\e[?25h\e[?1049l");
            _inputMode?.Dispose();
            _inputMode = null;
        }
    }

    /// <summary>Appends a block to the screen.</summary>
    internal static void Add(IRenderable item)
    {
        lock (Gate)
        {
            History.Add(item);
            _dirtyLines = true;
            Paint();
        }
    }

    /// <summary>Removes every block from the screen.</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            History.Clear();
            _scrollOffset = 0;
            _autoScroll = true;
            _dirtyLines = true;
            Paint();
        }
    }

    /// <summary>Shows a live view and feeds it key presses until the handler returns <see langword="true"/>.</summary>
    internal static void Interact(string state, string hint, Func<IRenderable> view, Func<ConsoleKeyInfo, bool> onKey)
    {
        Interlocked.Increment(ref _readingInput);
        try
        {
            DrainInput();
            lock (Gate)
            {
                (State, Hint, _view) = (state, hint, view);
                Paint();
            }

            bool done;
            do
            {
                done = onKey(Console.ReadKey(true));
                while (!done && Console.KeyAvailable)
                    done = onKey(Console.ReadKey(true));
                if (!done)
                    Paint();
            } while (!done);
        }
        finally
        {
            Interlocked.Decrement(ref _readingInput);
            lock (Gate)
            {
                (State, Hint, _view) = ("Working", WorkingHint, null);
                _autoScroll = true;
                _dirtyLines = true;
                Paint();
            }
        }
    }

    /// <summary>Shows a message with a ticking elapsed timer while a blocking operation runs.</summary>
    internal static T Busy<T>(string message, Func<T> work)
    {
        var clock = Stopwatch.StartNew();
        lock (Gate)
        {
            _busyClock = clock;
            _view = () => new Markup(
                $"[{ConsoleHelper.Gold}]{Markup.Escape(message)}[/]  [grey]{clock.Elapsed:mm\\:ss}[/]");
            Paint();
        }

        try
        {
            return work();
        }
        finally
        {
            lock (Gate)
            {
                _busyClock = null;
                _view = null;
                Paint();
            }
        }
    }

    /// <summary>Gets whether a progress bar is currently active.</summary>
    internal static bool ProgressActive => _progressActive;

    /// <summary>Runs work items while showing completion count and estimated remaining time.</summary>
    internal static void Progress(string description, int count, Action<int> work, int maxParallelism = 0)
    {
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallelism > 0 ? maxParallelism : Environment.ProcessorCount
        };
        int done = 0;
        var clock = Stopwatch.StartNew();
        double smoothedEta = 0, etaStamp = 0;
        int etaFinished = 0;

        // Exponentially smoothed ETA that counts down between completions, so it does not jump up.
        double EstimateRemaining(int finished, int total)
        {
            double now = clock.Elapsed.TotalSeconds;
            if (finished > 0 && finished != etaFinished)
            {
                double raw = now * (total - finished) / finished;
                double expected = Math.Max(0, smoothedEta - (now - etaStamp));
                smoothedEta = finished == total ? 0 : etaFinished == 0 ? raw : 0.8 * expected + 0.2 * raw;
                (etaFinished, etaStamp) = (finished, now);
            }

            return Math.Max(0, smoothedEta - (now - etaStamp));
        }

        (Markup Content, int Width) View(bool final = false)
        {
            int finished = Volatile.Read(ref done);
            string label = $"{description} ({finished}/{count})";
            double fraction = count == 0 ? 1 : (double)finished / count;
            string eta = finished == 0 ? "--:--" : FormatEta(
                TimeSpan.FromSeconds(EstimateRemaining(finished, count)));
            string percent = $"{(int)(fraction * 100),3}%";
            string elapsed = $"{clock.Elapsed:mm\\:ss}";
            string tail = final ? $"completed in {elapsed}" : $"{elapsed} · ETA {eta}";
            string tailColor = final ? ConsoleHelper.Lime : "grey";
            string details = $"{percent} {tail}";
            int maxWidth = Math.Min(Width, Math.Max(1, Console.WindowWidth - 2));
            int bar = Math.Max(0, maxWidth - label.Length - details.Length - 2);
            int filled = (int)(bar * fraction);
            string barColor = finished == count ? ConsoleHelper.Lime : ConsoleHelper.Ember;
            return (new Markup(
                $"[{ConsoleHelper.Gold}]{Markup.Escape(label)}[/] " +
                $"[{barColor}]{new string('━', filled)}[/][grey]{new string('━', bar - filled)}[/] " +
                $"[{ConsoleHelper.Lime}]{percent}[/] [{tailColor}]{tail}[/]"),
                label.Length + details.Length + 2 + bar);
        }

        lock (Gate)
        {
            _progressView = () => View();
            _progressActive = true;
            _lastProgressRefreshMs = 0;
            Paint();
        }

        try
        {
            Parallel.For(0, count, options, i =>
            {
                work(i);
                Interlocked.Increment(ref done);
                RefreshProgress();
            });
        }
        finally
        {
            lock (Gate)
            {
                (_progressView, _progressActive) = (null, false);
                if (done == count)
                {
                    History.Add(new Text(""));
                    History.Add(View(final: true).Content);
                    History.Add(new Text(""));
                    _dirtyLines = true;
                }
                Paint();
            }
        }
    }

    private static string FormatEta(TimeSpan remaining) =>
        remaining.TotalHours >= 1
            ? $"{(int)remaining.TotalHours:D2}:{remaining:mm\\:ss}"
            : $"{remaining:mm\\:ss}";

    /// <summary>Shows a closing hint and waits for any key.</summary>
    internal static void WaitForKey(string state, bool helpMode = false)
    {
        Interlocked.Increment(ref _readingInput);
        try
        {
            DrainInput();

            lock (Gate)
            {
                _helpMode = helpMode;
                if (helpMode)
                {
                    _scrollOffset = 0;
                    _autoScroll = false;
                }
                _dirtyLines = true;
                (State, Hint, _view) = (state,
                    helpMode ? "↑/↓ or j/k scroll · PgUp/PgDn page · Esc/q exit · Ctrl+C quit" : "Press any key to exit",
                    null);
                Paint();
            }

            if (!helpMode)
            {
                while (true)
                {
                    ConsoleKeyInfo key = Console.ReadKey(true);
                    if (!TryScroll(key))
                        return;
                }
            }

            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(true);
                if (key.Key == ConsoleKey.Escape || key.KeyChar is 'q' or 'Q')
                    return;

                TryScroll(key);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _readingInput);
        }
    }

    private static void Tick()
    {
        try
        {
            if (!Active)
                return;

            if (Volatile.Read(ref _readingInput) == 0)
                ProcessBackgroundInput();

            int tick = Interlocked.Increment(ref _tickCount);
            if (tick % 10 == 0 && _progressActive)
            {
                long now = Environment.TickCount64;
                if (now - Volatile.Read(ref _lastProgressRefreshMs) >= 400)
                    RefreshProgress();
            }
            else if (tick % 10 == 0 && _busyClock is not null)
                Paint();
            else if (_size != (Console.WindowWidth, Console.WindowHeight))
                Paint();
        }
        catch (IOException)
        {
        }
    }

    private static void ProcessBackgroundInput()
    {
        if (Console.IsInputRedirected)
            return;

        try
        {
            while (Console.KeyAvailable)
                TryScroll(Console.ReadKey(true));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
        }
    }

    private static void DrainInput()
    {
        if (Console.IsInputRedirected)
            return;

        try
        {
            while (Console.KeyAvailable)
                Console.ReadKey(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
        }
    }

    private static void Paint()
    {
        lock (Gate)
        {
            if (!Active)
                return;

            (int w, int h) = _size = (Console.WindowWidth, Console.WindowHeight);
            int viewportHeight = ViewportHeight(h);
            Ctl($"\e[?2026h\e[?25l\e[1;{Math.Max(1, h - 1)}r\e[2J\e[H");

            if (_dirtyLines || _renderedLines is null || _renderedWidth != Width || _view is not null)
            {
                _renderedLines = RenderLines();
                _renderedWidth = Width;
                _dirtyLines = false;
            }

            int maxOffset = MaxOffset(_renderedLines.Count, viewportHeight);
            _scrollOffset = _autoScroll ? maxOffset : Math.Clamp(_scrollOffset, 0, maxOffset);
            AnsiConsole.Write(Align.Center(new Viewport(_renderedLines, _scrollOffset, viewportHeight, Width),
                _helpMode ? VerticalAlignment.Middle : VerticalAlignment.Top));

            if (_progressActive)
                DrawProgress(w, h);
            Bar(w, h);
            Ctl("\e[?2026l");
        }
    }

    private static IReadOnlyList<Segment[]> RenderLines()
    {
        var lines = new List<Segment[]>();
        RenderOptions options = RenderOptions.Create(AnsiConsole.Console, null);

        void Append(IRenderable item)
        {
            var line = new List<Segment>();
            foreach (Segment segment in Wrap(item).Render(options, Width))
            {
                if (segment.IsLineBreak)
                {
                    lines.Add(line.ToArray());
                    line.Clear();
                }
                else
                {
                    line.Add(segment);
                }
            }

            if (line.Count > 0)
                lines.Add(line.ToArray());
        }

        foreach (IRenderable item in History)
            Append(item);

        if (_view is not null)
            Append(_view());

        return lines;
    }

    private static bool TryScroll(ConsoleKeyInfo key)
    {
        lock (Gate)
        {
            if (_renderedLines is null)
                return false;

            int viewportHeight = ViewportHeight(_size.H);
            int page = Math.Max(1, viewportHeight - 2);
            int halfPage = Math.Max(1, page / 2);
            int maxOffset = MaxOffset(_renderedLines.Count, viewportHeight);
            int? target = key.Key switch
            {
                ConsoleKey.UpArrow or ConsoleKey.K => _scrollOffset - 1,
                ConsoleKey.DownArrow or ConsoleKey.J => _scrollOffset + 1,
                ConsoleKey.PageUp or ConsoleKey.B => _scrollOffset - page,
                ConsoleKey.PageDown or ConsoleKey.Spacebar or ConsoleKey.F => _scrollOffset + page,
                ConsoleKey.U => _scrollOffset - halfPage,
                ConsoleKey.D => _scrollOffset + halfPage,
                ConsoleKey.Home => 0,
                ConsoleKey.End => maxOffset,
                _ => key.KeyChar switch
                {
                    'g' => 0,
                    'G' => maxOffset,
                    _ => (int?)null
                }
            };

            if (target is null)
                return false;

            int next = Math.Clamp(target.Value, 0, maxOffset);
            _autoScroll = !_helpMode && next == maxOffset;
            if (next != _scrollOffset)
            {
                _scrollOffset = next;
                Paint();
            }

            return true;
        }
    }

    private static void RefreshProgress()
    {
        lock (Gate)
        {
            if (!Active || !_progressActive)
                return;

            long now = Environment.TickCount64;
            if (now - _lastProgressRefreshMs < 400)
                return;
            _lastProgressRefreshMs = now;

            (int w, int h) = (Console.WindowWidth, Console.WindowHeight);
            if (_size != (w, h))
                Paint();
            else
                DrawProgress(w, h);
        }
    }

    private static void DrawProgress(int w, int h)
    {
        if (_progressView is null)
            return;

        (Markup content, int width) = _progressView();
        int row = Math.Max(1, h - 2);
        int column = Math.Max(1, (w - width) / 2 + 1);
        Ctl($"\e[?2026h\e7\e[{row};1H\e[2K\e[{row};{column}H");
        AnsiConsole.Write(content);
        Ctl("\e8\e[?2026l");
    }

    private static void Bar(int w, int h)
    {
        string elapsed = _busyClock is { } c ? $" {c.Elapsed:mm\\:ss}" : "";
        string left = $" OCR · {State}{elapsed}";
        string right = $"{Hint}  {w}×{h} ";
        string text = (left + right.PadLeft(Math.Max(0, w - left.Length))).PadRight(w)[..w];
        Ctl($"\e7\e[{h};1H");
        AnsiConsole.Markup($"[#000000 on {ConsoleHelper.Ember}]{Markup.Escape(text)}[/]");
        Ctl("\e8");
    }

    private static int ViewportHeight(int windowHeight) =>
        Math.Max(1, _progressActive ? windowHeight - 3 : windowHeight - 1);

    private static int MaxOffset(int lineCount, int viewportHeight)
    {
        int margin = _helpMode && lineCount <= viewportHeight
            ? 0
            : Math.Min(BottomMargin, Math.Max(0, viewportHeight - 1));
        return Math.Max(0, lineCount - viewportHeight + margin);
    }

    private static void Ctl(string code) => AnsiConsole.Write(new ControlCode(code));

    private sealed class TerminalInputMode : IDisposable
    {
        private const uint EnableEchoInput = 0x0004;
        private readonly string? _unixMode;
        private readonly IntPtr _consoleHandle;
        private readonly uint _windowsMode;

        private TerminalInputMode(string unixMode)
        {
            _unixMode = unixMode;
        }

        private TerminalInputMode(IntPtr consoleHandle, uint windowsMode)
        {
            _consoleHandle = consoleHandle;
            _windowsMode = windowsMode;
        }

        internal static TerminalInputMode DisableEcho()
        {
            if (OperatingSystem.IsWindows())
            {
                IntPtr handle = GetStdHandle(-10);
                if (!GetConsoleMode(handle, out uint mode) ||
                    !SetConsoleMode(handle, mode & ~EnableEchoInput))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                return new TerminalInputMode(handle, mode);
            }

            string modeString = RunStty("-g").Trim();
            if (modeString.Length == 0)
                throw new IOException("Could not read the terminal input mode.");

            RunStty("-echo", "-echonl");
            return new TerminalInputMode(modeString);
        }

        public void Dispose()
        {
            if (_unixMode is not null)
            {
                RunStty(_unixMode);
                return;
            }

            if (!SetConsoleMode(_consoleHandle, _windowsMode))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        private static string RunStty(params string[] arguments)
        {
            var startInfo = new ProcessStartInfo("stty")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            foreach (string argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using Process process = Process.Start(startInfo)
                ?? throw new IOException("Could not start stty to configure terminal input.");
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new IOException($"Could not configure terminal input: {error.Trim()}");

            return output;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int standardHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetConsoleMode(IntPtr consoleHandle, out uint mode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetConsoleMode(IntPtr consoleHandle, uint mode);
    }

    private sealed class Viewport(IReadOnlyList<Segment[]> lines, int offset, int height, int width) : IRenderable
    {
        public Measurement Measure(RenderOptions options, int maxWidth) =>
            new(0, Math.Min(width, maxWidth));

        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
        {
            int end = Math.Min(lines.Count, offset + height);
            for (int i = offset; i < end; i++)
            {
                foreach (Segment segment in lines[i])
                    yield return segment;
                if (i < end - 1)
                    yield return Segment.LineBreak;
            }
        }
    }
}
