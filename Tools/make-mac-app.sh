#!/bin/sh
# Builds Lightspeed.app from a Release publish and, with --install, puts it in /Applications.
#
#   Tools/make-mac-app.sh            artifacts/Lightspeed.app
#   Tools/make-mac-app.sh --install  and copies it to /Applications, replacing what is there
#
# The app is the self-contained osx publish (the Lightspeed binary and the native libraries
# beside it) in Contents/MacOS, signed ad hoc as a whole. Programs are not inside it: the app
# loads what is installed in ~/.lightspeed/programs, as any Lightspeed does, and a Release
# build watches no folder of its own (Settings, the install folder, names one).
set -e
cd "$(dirname "$0")/.."
install=0
[ "$1" = "--install" ] && install=1

dotnet publish Lightspeed -c Release
rid="osx-$(uname -m | sed 's/x86_64/x64/')"
publish="Lightspeed/bin/Release/net10.0/$rid/publish"
version="$(git describe --tags --always 2>/dev/null || echo 0)"

app="artifacts/Lightspeed.app"
rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp -R "$publish/" "$app/Contents/MacOS/"
# The natives the single-file publish leaves beside the binary. A publish that found nothing to
# do has been seen to leave them out, so each is taken from the build output where it is missing.
build="Lightspeed/bin/Release/net10.0/$rid"
for native in libprism.dylib libSDL3.dylib libcosmos.dylib libphonon.dylib libonnxruntime.dylib; do
    [ -f "$app/Contents/MacOS/$native" ] || cp "$build/$native" "$app/Contents/MacOS/"
done
cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key><string>Lightspeed</string>
    <key>CFBundleDisplayName</key><string>Lightspeed</string>
    <key>CFBundleIdentifier</key><string>com.calmcomputers.lightspeed</string>
    <key>CFBundleExecutable</key><string>Lightspeed</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>1.0</string>
    <key>CFBundleVersion</key><string>$version</string>
    <key>LSMinimumSystemVersion</key><string>12.0</string>
    <key>LSApplicationCategoryType</key><string>public.app-category.productivity</string>
    <key>NSHighResolutionCapable</key><true/>
    <key>NSSupportsAutomaticGraphicsSwitching</key><true/>
    <key>NSMicrophoneUsageDescription</key><string>Programs in Lightspeed, such as the Terminal and Music Editor, may record from the microphone.</string>
    <key>NSAppleEventsUsageDescription</key><string>Lightspeed opens files and folders in other apps.</string>
</dict>
</plist>
EOF
codesign --force --deep --sign - "$app"
echo "Built $app."

if [ "$install" = 1 ]; then
    rm -rf "/Applications/Lightspeed.app"
    cp -R "$app" /Applications/
    echo "Installed /Applications/Lightspeed.app."
fi
