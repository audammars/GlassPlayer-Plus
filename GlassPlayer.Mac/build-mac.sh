#!/bin/bash
# Builds the Mac app and puts it in a .dmg. Run on a Mac with the .NET 10 SDK:
#   ./build-mac.sh arm64    (Apple silicon: M1 and newer)
#   ./build-mac.sh x64      (Intel)
set -euo pipefail
cd "$(dirname "$0")"
ARCH="${1:-$([ "$(uname -m)" = arm64 ] && echo arm64 || echo x64)}"
VLC_VERSION=3.0.24
VERSION=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' GlassPlayer.Mac.csproj)
OUT="$PWD/bin/mac-$ARCH"
APP="$OUT/dmg/GlassPlayer+.app"
rm -rf "$OUT"; mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources/vlc"

# 1. The app, with .NET inside so nothing has to be installed.
dotnet publish GlassPlayer.Mac.csproj -c Release -r "osx-$ARCH" --self-contained -p:PublishSingleFile=true -p:DebugType=none -o "$OUT/publish"
cp "$OUT"/publish/* "$APP/Contents/MacOS/"
cp GlassPlayer.icns ../LICENSE "$APP/Contents/Resources/"

# 2. VLC's audio engine (GPL), straight from videolan.org and checked against their checksum.
VLC="vlc-$VLC_VERSION-$([ "$ARCH" = arm64 ] && echo arm64 || echo intel64).dmg"
URL="https://get.videolan.org/vlc/$VLC_VERSION/macosx/$VLC"
curl -fsSL --retry 3 -o "$OUT/$VLC" "$URL"
curl -fsSL --retry 3 -o "$OUT/$VLC.sha256" "$URL.sha256"
echo "$(awk '{print $1}' "$OUT/$VLC.sha256")  $OUT/$VLC" | shasum -a 256 -c -
MOUNT="$OUT/vlc-mount"; mkdir "$MOUNT"
hdiutil attach -quiet -nobrowse -readonly -mountpoint "$MOUNT" "$OUT/$VLC"
cp -Rp "$MOUNT/VLC.app/Contents/MacOS/lib" "$MOUNT/VLC.app/Contents/MacOS/plugins" "$APP/Contents/Resources/vlc/"
hdiutil detach -quiet "$MOUNT"

# 3. What macOS needs to know about the app.
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>GlassPlayer+</string>
  <key>CFBundleDisplayName</key><string>GlassPlayer+</string>
  <key>CFBundleIdentifier</key><string>io.github.audammars.glassplayer</string>
  <key>CFBundleExecutable</key><string>GlassPlayer</string>
  <key>CFBundleIconFile</key><string>GlassPlayer</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$VERSION</string>
  <key>CFBundleVersion</key><string>$VERSION</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.music</string>
  <key>NSHighResolutionCapable</key><true/>
</dict></plist>
PLIST

# 4. Sign it "ad hoc" (Apple silicon won't run unsigned code). There's no paid Apple Developer
#    ID behind it, so macOS asks people to confirm the first time they open it.
#    VLC's files keep VideoLAN's own signature.
find "$APP/Contents/MacOS" -name '*.dylib' -exec codesign --force --sign - {} +
codesign --force --sign - "$APP"
codesign --verify --strict --verbose=2 "$APP"

# 5. The download.
ln -s /Applications "$OUT/dmg/Applications"
DMG="$PWD/bin/GlassPlayer-v$VERSION-mac-$([ "$ARCH" = arm64 ] && echo apple-silicon || echo intel).dmg"
rm -f "$DMG"
hdiutil create -quiet -volname "GlassPlayer+" -srcfolder "$OUT/dmg" -format UDZO -ov "$DMG"
echo "Made $DMG ($(du -h "$DMG" | cut -f1))"
