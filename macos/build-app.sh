#!/bin/sh
# Builds "Syft Notes.app": one universal bundle (D1: macos/launcher.c hosts .NET in-process, so the same running
# executable works on Apple silicon and Intel), then the one download, Syft-Notes.dmg. The app has no role of its own:
# setup asks what the computer is for, and Settings can change it later (docs/one-download.md).
#   sh macos/build-app.sh [--test-helpers] [out-dir]      default: dist/mac
# What it makes is a student's copy: no self-test, no demo libraries, no STUDYSTASH_* test switches (TestHelpers=false,
# engine/Directory.Build.props), and the build stops if the self-test is in it anyway. --test-helpers makes the copy
# CI self-tests instead; that one is never shipped (windows/build.ps1 does the same with -TestHelpers).
# STUDYSTASH_SKIP_WEB=1 uses web/dist as it is (CI builds it in a step of its own, with no secret in reach of npm).
# Needs the .NET 10 SDK and the Xcode command line tools (clang, lipo, codesign, hdiutil, PlistBuddy, iconutil,
# xcrun swift, vtool, ditto, SetFile, osascript). Publishing both architectures downloads their runtime packs on first use.
# What this makes is signed ad hoc. A release that has an Apple Developer ID then signs it properly, notarizes it and
# makes the DMG again, with macos/sign-release.sh (docs/signing.md); nothing here depends on that.
set -eu

HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(cd "$HERE/.." && pwd)
HELPERS=false
if [ "${1:-}" = --test-helpers ]; then HELPERS=true; shift; fi
OUT=${1:-"$ROOT/dist/mac"}
VERSION=$(sed -n 's:.*<StudyStashVersion>\(.*\)</StudyStashVersion>.*:\1:p' "$ROOT/engine/Directory.Build.props")
[ -n "$VERSION" ] || { echo "build-app.sh: no StudyStashVersion in engine/Directory.Build.props" >&2; exit 1; }

APP="$OUT/Syft Notes.app"
MACOS="$APP/Contents/MacOS"
RES="$APP/Contents/Resources"

rm -rf "$OUT"
mkdir -p "$MACOS" "$RES"

# The phone app (web/) is built first, so each publish carries it beside the app as web/ (the library serves it at
# /app/). It needs Node and npm; without them the build stops rather than ship a library whose Add a phone leads
# nowhere.
if [ "${STUDYSTASH_SKIP_WEB:-}" != 1 ]; then
  command -v npm >/dev/null || { echo "build-app.sh: npm is needed to build the phone app (web/)" >&2; exit 1; }
  (cd "$ROOT/web" && npm ci --no-audit --no-fund --silent && npm run build --silent)
fi
[ -f "$ROOT/web/dist/index.html" ] || { echo "build-app.sh: the phone app didn't build (web/dist)" >&2; exit 1; }

# One self-contained publish per architecture; the two trees can't be lipo-merged (System.Private.CoreLib and the
# R2R framework assemblies differ), so both ship whole and macos/launcher.c picks its tree at run time (D1). Each tree
# lives in Contents/Resources/<arch>, with Contents/MacOS/<arch> a link to it, so the launcher finds it where it always
# did: a file in Resources is sealed in the bundle's signature by its hash, where one in MacOS that isn't a Mach-O (the
# .dll files) keeps its signature in extended attributes, which Velopack's update packages don't carry (the Velopack
# trial, docs/LIBRARIES.md phase 5: the bundle stays valid after an update only this way).
for arch in arm64 x64; do
  dotnet publish "$ROOT/engine/src/StudyStash.App" -c Release -r "osx-$arch" --self-contained true \
    -p:DebugType=None -p:TestHelpers=$HELPERS -o "$RES/$arch" --nologo -v quiet
  # A student's copy has no self-test in it: its selftest.txt is the one thing only the self-test writes (the assembly
  # holds it as UTF-16).
  [ "$HELPERS" = true ] || [ "$(perl -0777 -ne 'print /s\0e\0l\0f\0t\0e\0s\0t\0\.\0t\0x\0t/ ? "self-test" : "clean"' "$RES/$arch/StudyStash.dll")" = clean ] \
    || { echo "build-app.sh: the student's copy ($arch) has the self-test in it" >&2; exit 1; }
  # Whisper.net ships every platform's native libraries; each tree keeps only its own.
  for d in "$RES/$arch"/runtimes/*; do
    [ "$(basename "$d")" = "macos-$arch" ] || rm -rf "$d"
  done
  ln -s "../Resources/$arch" "$MACOS/$arch"
done
rm -f "$RES/x64/ggml-metal.metal"   # no Metal on Intel

# D6: the transcription model is never bundled. The one model file that is: the live words' small Whisper in the
# Intel tree (models/live-whisper-*.bin, 43.5 MB), so an Intel Mac shows the first words with no download.
big=$(find "$OUT" \( -name '*.bin' -size +1M -o -iname 'ggml-*.bin' \) ! -name 'live-whisper-*.bin')
if [ -n "$big" ]; then
  echo "build-app.sh: a model file ended up in the bundle:" >&2
  echo "$big" >&2
  exit 1
fi

# LSMinimumSystemVersion: the highest minos any Mach-O in either tree asks for (today .NET says 12.0, Avalonia's
# native libraries say less, and Whisper's dylibs decide). vtool -show-build reports every arch slice's
# LC_BUILD_VERSION (modern) or LC_VERSION_MIN_MACOSX (older) load command.
tree_minos() {
  find "$1" -type f \( -perm -u+x -o -name '*.dylib' \) 2>/dev/null | while IFS= read -r f; do
    file "$f" | grep -q 'Mach-O' || continue
    vtool -show-build "$f" 2>/dev/null
  done | awk '
    /cmd LC_BUILD_VERSION/     { mode = "build"; next }
    /cmd LC_VERSION_MIN_MACOSX/ { mode = "min"; next }
    mode == "build" && /minos/     { print $2; mode = ""; next }
    mode == "min"   && /^ *version/ { print $2; mode = ""; next }
  '
}
MINOS=$( { tree_minos "$RES/arm64"; tree_minos "$RES/x64"; } | sort -t. -k1,1n -k2,2n | tail -1)
[ -n "$MINOS" ] || MINOS=12.0

# The launcher: the one universal binary in the bundle, built for both trees' minimum OS (D1).
clang -O2 -Wall -Werror -arch arm64 -arch x86_64 -mmacosx-version-min="$MINOS" -o "$MACOS/StudyStash" "$HERE/launcher.c"

# Icon: Joey's pixel s on its dark tile (macos/make_icon.swift draws every size through tools/syft/make_art.swift). One look
# only: an asset catalog's dark appearance is dropped for Mac app icons (macOS 26's dark and tinted icons need an Icon Composer file).
xcrun swift "$HERE/make_icon.swift" "$OUT/AppIcon.iconset"
iconutil -c icns "$OUT/AppIcon.iconset" -o "$APP/Contents/Resources/AppIcon.icns"
rm -rf "$OUT/AppIcon.iconset"

# Info.plist, PkgInfo.
sed -e "s/__VERSION__/$VERSION/g" -e "s/__MINOS__/$MINOS/g" \
  "$HERE/Info.plist" > "$APP/Contents/Info.plist"
printf 'APPL????' > "$APP/Contents/PkgInfo"
# The name Finder and the Dock show (see Info.plist).
mkdir -p "$APP/Contents/Resources/en.lproj"
printf '"CFBundleDisplayName" = "Syft Notes";\n"CFBundleName" = "Syft Notes";\n' > "$APP/Contents/Resources/en.lproj/InfoPlist.strings"

# Sign inside-out (D1): every file in each per-arch tree first, ad hoc with the hardened runtime, then the launcher,
# then the bundle itself with its entitlements. `codesign --deep` alone can skip a Mach-O with no executable bit, so
# every one is found and signed explicitly — and not only the ones `file` calls Mach-O: some of .NET's own managed
# assemblies (the runtime's R2R-compiled framework dlls) embed native code for their target architecture inside what
# is otherwise a PE container, which recent macOS's --deep verification also treats as nested code needing its own
# signature. `codesign` signs those too (falling back to its generic, non-Mach-O signing format), so the simplest
# correct rule is to sign every regular file, not just the ones that look like a Mach-O from the outside.
# A signature a file came with is taken off first. Microsoft's own on .NET 10.0.16's libclrgc.dylib has a signing time
# and a timestamp 182 seconds apart, and macOS 26's codesign, replacing it, fails with "timestamps differ by 182 seconds -
# check your system clock", whatever the clock says.
sign_tree() {
  find "$1" -type f | while IFS= read -r f; do
    if codesign -d "$f" 2>/dev/null; then codesign --remove-signature "$f"; fi
    codesign --force --options runtime --timestamp=none --sign - "$f"
  done
}
sign_tree "$RES/arm64"
sign_tree "$RES/x64"
codesign --force --options runtime --timestamp=none --sign - "$MACOS/StudyStash"
codesign --force --options runtime --timestamp=none --entitlements "$HERE/StudyStash.entitlements" --sign - "$APP"
codesign --verify --deep --strict --verbose=2 "$APP"

echo "Built Syft Notes $VERSION (universal, min $MINOS):"
du -sh "$APP"

# The DMG (macos/dmg.sh): a stage folder with the app plus a link to /Applications, with the app's icon on the disk.
# shellcheck source=macos/dmg.sh
. "$HERE/dmg.sh"
stage_dmg "$APP" "Syft Notes" "$OUT/Syft-Notes.dmg"

echo "DMG:"
du -sh "$OUT/Syft-Notes.dmg"
