#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
case "$(uname -m)" in
  arm64) cpu=arm64 ;;
  x86_64) cpu=x64 ;;
  *) exit 2 ;;
esac
host_cpu=$cpu
if [[ "${1:-}" == "--cross-arm64" ]]; then cpu=arm64; fi
version=0.2.6
out="$PWD/artifacts"
mkdir -p "$out"
temp=$(mktemp -d)
app="$temp/dist/Verso.app"
bin="$app/Contents/MacOS"
resources="$app/Contents/Resources"
icons="$temp/Verso.iconset"
mkdir -p "$bin" "$resources" "$icons"
dotnet publish src/Verso.Mac -c Release --self-contained true -r "osx-$cpu" -p:DebugType=None -p:PublishSingleFile=true -o "$bin"
for file in "$bin"/*.txt; do
  if [[ -f "$file" ]]; then mv "$file" "$resources/"; fi
done
for size in 16 32 128 256 512; do
  for scale in 1 2; do
    suffix=""
    if [[ "$scale" == 2 ]]; then suffix="@2x"; fi
    px=$((size*scale))
    sips -z "$px" "$px" src/Verso.App/Assets/Verso.png --out "$icons/icon_${size}x${size}${suffix}.png" >/dev/null
  done
done
iconutil -c icns "$icons" -o "$resources/Verso.icns"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleName</key><string>Verso</string>
<key>CFBundleExecutable</key><string>Verso.Mac</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleIdentifier</key><string>com.smash64.verso</string>
<key>CFBundleIconFile</key><string>Verso.icns</string>
<key>CFBundleShortVersionString</key><string>$version</string>
<key>CFBundleVersion</key><string>$version</string>
<key>LSMinimumSystemVersion</key><string>14.0</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST
plutil -lint "$app/Contents/Info.plist"
for lib in "$bin"/*.dylib; do codesign --force --sign - "$lib"; done
codesign --force --sign - "$app"
codesign --verify --strict --deep "$app"
ln -s /Applications "$temp/dist/Applications"
dmg="$out/Verso-$version-macOS-$cpu.dmg"
hdiutil create -ov -volname Verso -srcfolder "$temp/dist" -format UDZO "$dmg"
hdiutil verify "$dmg"
dotnet run -c Release --project tests/Verso.OfflineChecks -- --fixture "$temp/test.epub"
mount="$temp/volume"
hdiutil attach -readonly -nobrowse -mountpoint "$mount" "$dmg"
detach_volume() {
  # Spotlight and the window server can briefly hold the app after exit.
  for delay in 1 2 4 8 12; do
    sleep "$delay"
    if hdiutil detach "$mount"; then return 0; fi
  done
  return 1
}
trap detach_volume EXIT
codesign --verify --strict --deep "$mount/Verso.app"
exe="$mount/Verso.app/Contents/MacOS/Verso.Mac"
if [[ "$cpu" == "arm64" ]]; then
  for binary in "$exe" "$mount/Verso.app/Contents/MacOS/"*.dylib; do
    lipo -verify_arch arm64 "$binary"
  done
fi
if [[ "$host_cpu" == "$cpu" ]]; then
  "$exe" --smoke-test "$temp/test.epub" "$out/Verso-macOS-$cpu.png"
  test -s "$out/Verso-macOS-$cpu.png"
else
  echo "::notice::Cross-built disk image verified. Native UI test still required."
fi
trap - EXIT
detach_volume
