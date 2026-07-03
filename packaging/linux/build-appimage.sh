#!/usr/bin/env bash
# Builds DVDMaker-x86_64.AppImage from a linux-x64 dotnet publish output.
# Usage: PUBLISH_DIR=out/linux VERSION=1.2.3 packaging/linux/build-appimage.sh
set -euo pipefail

PUBLISH_DIR="${PUBLISH_DIR:-out/linux}"
VERSION="${VERSION:-0.0.0}"
APPDIR=DVDMaker.AppDir

rm -rf "$APPDIR" DVDMaker-x86_64.AppImage
mkdir -p "$APPDIR/usr/bin" \
         "$APPDIR/usr/share/applications" \
         "$APPDIR/usr/share/icons/hicolor/256x256/apps"

cp -r "$PUBLISH_DIR"/. "$APPDIR/usr/bin/"
chmod +x "$APPDIR/usr/bin/DVDMaker"

cp packaging/linux/dvdmaker.desktop "$APPDIR/dvdmaker.desktop"
cp packaging/linux/dvdmaker.desktop "$APPDIR/usr/share/applications/"
cp packaging/linux/dvdmaker-256.png "$APPDIR/dvdmaker.png"
cp packaging/linux/dvdmaker-256.png "$APPDIR/usr/share/icons/hicolor/256x256/apps/dvdmaker.png"

ln -sf usr/bin/DVDMaker "$APPDIR/AppRun"
ln -sf dvdmaker.png "$APPDIR/.DirIcon"

# Current appimagetool (AppImageKit is deprecated).
if [ ! -x appimagetool-x86_64.AppImage ]; then
    wget -q https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage
    chmod +x appimagetool-x86_64.AppImage
fi

# ubuntu-latest runners have no libfuse2 -> extract-and-run.
ARCH=x86_64 VERSION="$VERSION" APPIMAGE_EXTRACT_AND_RUN=1 \
  ./appimagetool-x86_64.AppImage "$APPDIR" DVDMaker-x86_64.AppImage

ls -lh DVDMaker-x86_64.AppImage
