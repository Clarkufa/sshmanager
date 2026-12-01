#!/bin/bash
# Remote Manager 2.0 for macOS with the 1.x names, so installed 1.x copies update to it:
#   SSH-Manager-macOS.dmg with «SSH Manager.app» (bundle id com.clarkufa.sshmanager, version X.Y.Z), for Apple
#   Silicon and Intel: a universal launcher starts RemoteManager-arm64 or RemoteManager-x64.
#   bash app/packaging/macos.sh 2.0.0 build/app-release
set -euo pipefail
version=$1
output=${2:-build/app-release}
root="$(cd "$(dirname "$0")/../.." && pwd)"
mkdir -p "$output"
output="$(cd "$output" && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
app="$scratch/image/SSH Manager.app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$scratch/SshManager.iconset"
export MACOSX_DEPLOYMENT_TARGET=12.0

for rid in osx-arm64 osx-x64; do
    dotnet publish "$root/app/RemoteManager.App" -c Release -r "$rid" --self-contained \
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
        -p:PublishTrimmed=true -p:TrimMode=partial -p:Version="$version" -o "$scratch/$rid" -nologo
done
cp "$scratch/osx-arm64/RemoteManager" "$app/Contents/MacOS/RemoteManager-arm64"
cp "$scratch/osx-x64/RemoteManager" "$app/Contents/MacOS/RemoteManager-x64"
# Universal pty helper and launcher.
for arch in arm64 x86_64; do
    xcrun clang -arch "$arch" -mmacosx-version-min=12.0 -O2 "$root/app/native/pty-helper.c" -o "$scratch/pty-$arch"
    xcrun clang -arch "$arch" -mmacosx-version-min=12.0 -O2 "$root/app/packaging/launcher.c" -o "$scratch/launcher-$arch"
done
xcrun lipo -create "$scratch"/pty-* -output "$app/Contents/MacOS/rm-pty-helper"
xcrun lipo -create "$scratch"/launcher-* -output "$app/Contents/MacOS/SshManager"
chmod 755 "$app/Contents/MacOS/"*
"$app/Contents/MacOS/SshManager" --pty-selftest

for size in 16 32 128 256 512; do
    sips -z "$size" "$size" "$root/assets/AppMark.png" --out "$scratch/SshManager.iconset/icon_${size}x${size}.png" >/dev/null
    sips -z "$((size * 2))" "$((size * 2))" "$root/assets/AppMark.png" --out "$scratch/SshManager.iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$scratch/SshManager.iconset" -o "$app/Contents/Resources/SshManager.icns"
cp "$root/LICENSE" "$app/Contents/Resources/LICENSE"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDevelopmentRegion</key><string>ru</string>
  <key>CFBundleExecutable</key><string>SshManager</string>
  <key>CFBundleIconFile</key><string>SshManager.icns</string>
  <key>CFBundleIdentifier</key><string>com.clarkufa.sshmanager</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleName</key><string>Remote Manager</string>
  <key>CFBundleDisplayName</key><string>Remote Manager</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>${version//./}0</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST
signer="${SSH_MANAGER_SIGN_IDENTITY:--}"
if [[ "$signer" == "-" ]]; then
    codesign --force --deep --sign - "$app"
else
    codesign --force --deep --options runtime --timestamp --sign "$signer" "$app"
fi
codesign --verify --deep --strict --all-architectures "$app"
ln -s /Applications "$scratch/image/Applications"
hdiutil create -quiet -volname "Remote Manager" -srcfolder "$scratch/image" -format ULFO "$output/SSH-Manager-macOS.dmg"
ls -la "$output"
size=$(stat -f %z "$output/SSH-Manager-macOS.dmg")
if (( size > 64 * 1024 * 1024 )); then echo "The DMG is $size bytes; the 1.x updater takes at most 64 MB."; exit 1; fi
