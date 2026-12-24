#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 4 ]]; then
  echo "Usage: $0 <version> <osx-x64|osx-arm64> <aot-binary> <output-directory>" >&2
  exit 2
fi

version=$1
rid=$2
binary=$3
output=$4
version_pattern='^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$'
[[ "$version" =~ $version_pattern ]] || { echo 'Invalid release version.' >&2; exit 2; }
case "$rid" in
  osx-x64|osx-arm64) ;;
  *) echo "Unsupported macOS RID $rid." >&2; exit 2 ;;
esac
[[ $(uname -s) == Darwin ]] || { echo 'macOS packaging requires macOS.' >&2; exit 2; }
[[ -f "$binary" && -s "$binary" && ! -L "$binary" ]] || { echo 'The AOT binary must be a nonempty regular file.' >&2; exit 2; }
architecture=x86_64
if [[ "$rid" == osx-arm64 ]]; then architecture=arm64; fi
lipo "$binary" -verify_arch "$architecture"

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)
icon="$repo_root/artifacts/package-assets/NestDeck.png"
[[ -s "$icon" ]] || { echo 'The shared packaging icon has not been generated.' >&2; exit 2; }
mkdir -p "$output"
output=$(cd "$output" && pwd -P)
[[ -s "$output/LICENSES.txt" ]] || { echo 'The output directory must contain LICENSES.txt.' >&2; exit 2; }
work=$(mktemp -d "$output/.macos-$rid.XXXXXX")
[[ "$work" == "$output"/.macos-"$rid".* ]] || { echo 'Invalid packaging workspace.' >&2; exit 2; }
mounted=''
detach_dmg() {
  local delay status
  for delay in 0 1 2 4; do
    if (( delay > 0 )); then
      echo "DMG is busy, retrying in ${delay}s." >&2
      sleep "$delay"
    fi
    hdiutil detach "$mounted" && return 0
    status=$?
    if (( status != 16 )); then return "$status"; fi
  done
  echo 'DMG is still busy, forcing detach of the read-only image.' >&2
  hdiutil detach -force "$mounted"
}
cleanup() {
  if [[ -n "$mounted" ]]; then
    detach_dmg || exit $?
  fi
  rm -rf -- "$work"
}
trap cleanup EXIT
smoke_package() {
  python3 - "$1" "$2" <<'PY'
import os
from pathlib import Path
import subprocess
import sys

environment = os.environ.copy()
environment["REMOTE_NATIVE_CACHE"] = sys.argv[2]
subprocess.run(
    [sys.argv[1], "--smoke-test"],
    cwd=Path(sys.argv[1]).parent,
    env=environment,
    check=True,
    timeout=60,
)
PY
}

name="NestDeck-$version-$rid"
executable="NestDeck-$rid"
stage="$work/stage"
app="$stage/NestDeck.app"
resources="$app/Contents/Resources"
iconset="$work/NestDeck.iconset"
mkdir -p "$app/Contents/MacOS" "$resources" "$iconset"
cp -- "$binary" "$app/Contents/MacOS/$executable"
chmod 755 "$app/Contents/MacOS/$executable"
cp "$output/LICENSES.txt" "$resources/LICENSES.txt"
cp "$output/LICENSES.txt" "$stage/LICENSES.txt"

for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$icon" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  sips -z "$((size * 2))" "$((size * 2))" "$icon" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$resources/NestDeck.icns"

numeric_version=${version%%-*}
cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>NestDeck</string>
  <key>CFBundleDisplayName</key><string>NestDeck</string>
  <key>CFBundleIdentifier</key><string>io.github.NNNNolan.Remote</string>
  <key>CFBundleVersion</key><string>$numeric_version</string>
  <key>CFBundleShortVersionString</key><string>$numeric_version</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleExecutable</key><string>$executable</string>
  <key>CFBundleIconFile</key><string>NestDeck</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
EOF
printf 'APPL????' > "$app/Contents/PkgInfo"
plutil -lint "$app/Contents/Info.plist"
codesign --force --sign - --timestamp=none "$app/Contents/MacOS/$executable"
codesign --force --sign - --timestamp=none "$app"
codesign --verify --strict --verbose=2 "$app"

COPYFILE_DISABLE=1 tar -czf "$output/$name.tar.gz" -C "$stage" NestDeck.app LICENSES.txt
mkdir "$work/extracted"
tar -xzf "$output/$name.tar.gz" -C "$work/extracted"
extracted="$work/extracted/NestDeck.app"
codesign --verify --strict --verbose=2 "$extracted"
cmp "$resources/LICENSES.txt" "$extracted/Contents/Resources/LICENSES.txt"
cmp "$stage/LICENSES.txt" "$work/extracted/LICENSES.txt"
smoke_package "$extracted/Contents/MacOS/$executable" "$work/cache-tar"
ln -s /Applications "$stage/Applications"
hdiutil create -volname "NestDeck $version" -srcfolder "$stage" -fs HFS+ -format UDZO -ov "$output/$name.dmg"
hdiutil verify "$output/$name.dmg"
mountpoint="$work/mounted"
mkdir "$mountpoint"
hdiutil attach -readonly -nobrowse -mountpoint "$mountpoint" "$output/$name.dmg"
mounted=$mountpoint
[[ -d "$mounted/NestDeck.app" && $(readlink "$mounted/Applications") == /Applications ]] || {
  echo 'DMG layout verification failed.' >&2
  exit 1
}
codesign --verify --strict --verbose=2 "$mounted/NestDeck.app"
cmp "$app/Contents/MacOS/$executable" "$mounted/NestDeck.app/Contents/MacOS/$executable"
cmp "$stage/LICENSES.txt" "$mounted/LICENSES.txt"
cp -R "$mounted/NestDeck.app" "$work/NestDeck.app"
smoke_package "$work/NestDeck.app/Contents/MacOS/$executable" "$work/cache-dmg"
trap - EXIT
cleanup

printf '%s\n' "$output/$name.dmg" "$output/$name.tar.gz"
