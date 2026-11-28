using System.ComponentModel;

namespace Ocr;

/// <summary>Hosts the app in the terminal's alternate screen with a pinned status bar, re-centering on resize.</summary>
internal static class Screen
{
    private static readonly object Gate = new();
    private static readonly List<IRenderable> History = [];
    private static Func<IRenderable>? _view;
    private static Func<(Markup Content, int Width)>? _progressView;
    private static IReadOnlyList<Segment[]>? _helpLines;
    private static Timer? _timer;
    private static TerminalInputMode? _inputMode;
    private static (int W, int H) _size;
    private static bool _progressActive;
    private static int _helpOffset;
    private static int _helpWidth;

    /// <summary>Gets the state text shown at the left of the status bar.</summary>
    internal static string State { get; private set; } = "Working";

    /// <summary>Gets the key hints shown at the right of the status bar.</summary>
    internal static string Hint { get; private set; } = "Ctrl+C quit";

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
            _timer = new Timer(_ => Tick(), null, 500, 500);
            Paint();
            body();
        }
        finally
        {
            try
            {
                Leave();
            }
            finally
            {
                _inputMode?.Dispose();
                _inputMode = null;
            }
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
        }
    }

    /// <summary>Appends a block to the screen.</summary>
    internal static void Add(IRenderable item)
    {
        lock (Gate)
        {
            History.Add(item);
            if (_size == (Console.WindowWidth, Console.WindowHeight))
                AnsiConsole.Write(Wrap(item));
            else
                Paint();
        }
    }

    /// <summary>Removes every block from the screen.</summary>
    internal static void Clear()
    {
        lock (Gate)
        {
            History.Clear();
            Paint();
        }
    }

    /// <summary>Shows a live view and feeds it key presses until the handler returns <see langword="true"/>.</summary>
    internal static void Interact(string state, string hint, Func<IRenderable> view, Func<ConsoleKeyInfo, bool> onKey)
    {
        lock (Gate)
        {
            (State, Hint, _view) = (state, hint, view);
            Paint();
        }

        try
        {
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
            lock (Gate)
            {
                (State, Hint, _view) = ("Working", "Ctrl+C quit", null);
                Paint();
            }
        }
    }

    /// <summary>Shows a message while a blocking operation runs.</summary>
    internal static T Busy<T>(string message, Func<T> work)
    {
        lock (Gate)
        {
            _view = () => new Markup($"[{ConsoleHelper.Gold}]{Markup.Escape(message)}[/]");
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
                _view = null;
                Paint();
            }
        }
    }

    /// <summary>Runs work items in parallel while showing completion count and estimated remaining time.</summary>
    internal static void Progress(string description, int count, Action<int> work)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount };
        int done = 0;
        var clock = Stopwatch.StartNew();

        (Markup Content, int Width) View()
        {
            int finished = Volatile.Read(ref done);
            string label = $"{description} ({finished}/{count})";
            double fraction = count == 0 ? 1 : (double)finished / count;
            string eta = finished == 0 ? "--:--" : FormatEta(
                TimeSpan.FromSeconds(clock.Elapsed.TotalSeconds * (count - finished) / finished));
            string percent = $"{(int)(fraction * 100),3}%";
            string elapsed = $"{clock.Elapsed:mm\\:ss}";
            string details = $"{percent} {elapsed} · ETA {eta}";
            int maxWidth = Math.Min(Width, Math.Max(1, Console.WindowWidth - 2));
            int bar = Math.Max(0, maxWidth - label.Length - details.Length - 2);
            int filled = (int)(bar * fraction);
            return (new Markup(
                $"[{ConsoleHelper.Gold}]{Markup.Escape(label)}[/] " +
                $"[{ConsoleHelper.Ember}]{new string('━', filled)}[/][grey]{new string('━', bar - filled)}[/] " +
                $"[{ConsoleHelper.Lime}]{percent}[/] [grey]{elapsed} · ETA {eta}[/]"),
                label.Length + details.Length + 2 + bar);
        }

        lock (Gate)
        {
            (_progressView, _progressActive) = (View, true);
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
                    History.Add(View().Content);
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
        while (Console.KeyAvailable)
            Console.ReadKey(true);

        lock (Gate)
        {
            _helpLines = helpMode ? RenderHistoryLines() : null;
            _helpOffset = 0;
            _helpWidth = Width;
            (State, Hint, _view) = (state,
                helpMode ? "↑/↓ or j/k scroll · PgUp/PgDn page · Esc/q exit · Ctrl+C quit" : "Press any key to exit",
                null);
            Paint();
        }

        if (!helpMode)
        {
            Console.ReadKey(true);
            return;
        }

        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Escape || key.KeyChar is 'q' or 'Q')
                return;

            ScrollHelp(key);
        }
    }

    private static void Tick()
    {
        try
        {
            if (!Active)
                return;

            if (_progressActive)
                RefreshProgress();
            else if (_size != (Console.WindowWidth, Console.WindowHeight))
                Paint();
        }
        catch (IOException)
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
            Ctl($"\e[?2026h\e[?25l\e[1;{Math.Max(1, h - 1)}r\e[2J\e[H");
            if (_helpLines is not null)
            {
                if (_helpWidth != Width)
                {
                    _helpLines = RenderHistoryLines();
                    _helpWidth = Width;
                }

                _helpOffset = Math.Min(_helpOffset, Math.Max(0, _helpLines.Count - h + 1));
                AnsiConsole.Write(Align.Center(new HelpViewport(_helpLines, _helpOffset, Math.Max(1, h - 1), Width),
                    VerticalAlignment.Middle));
            }
            else
            {
                foreach (IRenderable item in History)
                    AnsiConsole.Write(Wrap(item));
            }

            if (_view is not null)
                AnsiConsole.Write(Wrap(_view()));
            if (_progressActive)
                DrawProgress(w, h);
            Bar(w, h);
            Ctl("\e[?2026l");
        }
    }

    private static IReadOnlyList<Segment[]> RenderHistoryLines()
    {
        var lines = new List<Segment[]>();
        RenderOptions options = RenderOptions.Create(AnsiConsole.Console, null);
        foreach (IRenderable item in History)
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

        return lines;
    }

    private static void ScrollHelp(ConsoleKeyInfo key)
    {
        lock (Gate)
        {
            if (_helpLines is null)
                return;

            int page = Math.Max(1, _size.H - 3);
            int maxOffset = Math.Max(0, _helpLines.Count - _size.H + 1);
            int next = key.Key switch
            {
                ConsoleKey.UpArrow or ConsoleKey.K => _helpOffset - 1,
                ConsoleKey.DownArrow or ConsoleKey.J => _helpOffset + 1,
                ConsoleKey.PageUp or ConsoleKey.B => _helpOffset - page,
                ConsoleKey.PageDown or ConsoleKey.Spacebar or ConsoleKey.F => _helpOffset + page,
                ConsoleKey.Home => 0,
                ConsoleKey.End => maxOffset,
                _ => key.KeyChar switch
                {
                    'g' => 0,
                    'G' => maxOffset,
                    _ => _helpOffset
                }
            };

            next = Math.Clamp(next, 0, maxOffset);
            if (next != _helpOffset)
            {
                _helpOffset = next;
                Paint();
            }
        }
    }

    private static void RefreshProgress()
    {
        lock (Gate)
        {
            if (!Active || !_progressActive)
                return;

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
        Ctl($"\e7\e[{row};1H\e[2K\e[{row};{column}H");
        AnsiConsole.Write(content);
        Ctl("\e8");
    }

    private static void Bar(int w, int h)
    {
        string left = $" OCR · {State}";
        string right = $"{Hint}  {w}×{h} ";
        string text = (left + right.PadLeft(Math.Max(0, w - left.Length))).PadRight(w)[..w];
        Ctl($"\e7\e[{h};1H");
        AnsiConsole.Markup($"[#000000 on {ConsoleHelper.Ember}]{Markup.Escape(text)}[/]");
        Ctl("\e8");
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

            RunStty("-echo");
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

    private sealed class HelpViewport(IReadOnlyList<Segment[]> lines, int offset, int height, int width) : IRenderable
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
