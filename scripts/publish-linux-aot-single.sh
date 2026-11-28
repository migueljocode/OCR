#!/bin/sh
set -eu

repo_root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
output_dir="$repo_root/Ocr/publish/linux-x64-aot"
staging_dir=$(mktemp -d)
trap 'rm -rf "$staging_dir"' EXIT

mkdir -p "$output_dir"
dotnet publish "$repo_root/Ocr/Ocr.csproj" \
    -c Release \
    -r linux-x64 \
    -p:PublishAot=true \
    -p:PublishDir="$output_dir/"

tar -cf "$staging_dir/payload.tar" -C "$output_dir" Ocr libSkiaSharp.so libpdfium.so
gzip -9 -c "$staging_dir/payload.tar" > "$staging_dir/payload.tar.gz"

cat > "$output_dir/OCR" <<'LAUNCHER'
#!/bin/sh
set -eu

runtime_dir=$(mktemp -d "${TMPDIR:-/tmp}/ocr-aot.XXXXXXXX")
trap 'rm -rf "$runtime_dir"' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

archive_line=$(awk '/^__OCR_AOT_ARCHIVE_BELOW__$/ { print NR + 1; exit }' "$0")
if [ -z "$archive_line" ]; then
    echo "Missing embedded OCR payload." >&2
    exit 1
fi

tail -n +"$archive_line" "$0" | tar -xz -C "$runtime_dir"
set +e
LD_LIBRARY_PATH="$runtime_dir${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}" \
    "$runtime_dir/Ocr" "$@"
status=$?
set -e
exit "$status"
__OCR_AOT_ARCHIVE_BELOW__
LAUNCHER

cat "$staging_dir/payload.tar.gz" >> "$output_dir/OCR"
chmod +x "$output_dir/OCR"
rm "$output_dir/Ocr" "$output_dir/libSkiaSharp.so" "$output_dir/libpdfium.so"
rm -f "$output_dir/Ocr.run"

unexpected=$(find "$output_dir" -maxdepth 1 -type f ! -name OCR -print -quit)
if [ -n "$unexpected" ]; then
    echo "Unexpected publish output remains: $unexpected" >&2
    exit 1
fi

printf 'Single-file Native AOT publish: %s\n' "$output_dir/OCR"
du -h "$output_dir/OCR"
