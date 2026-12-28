#!/bin/bash
# Build the game for the iOS simulator on an Apple Silicon Mac, install it and start it.
#
#   ios/run_simulator.sh ["iPhone 17 Pro"] [game arguments...]
#
# Needs Xcode, and Godot's .NET iOS export template. Set QG_GODOT if Godot is not in /Applications.
#
# Godot 4.7.1's template only has an x86_64 engine library for the simulator, while current simulator runtimes
# are arm64 only. So this takes the arm64 device library and relabels it as a simulator one. That is a workaround
# for local testing: never ship anything built here. Drop it once the template has an arm64 simulator library.
#
# Godot's Metal and Vulkan renderers do not start on the simulator's GPU, so the app gets an override.cfg that
# selects OpenGL (in software: slow, and not how a real device will look). A device build does not use it.
set -euo pipefail

DEVICE="${1:-iPhone 17 Pro}"; shift || true
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GODOT="${QG_GODOT:-/Applications/Godot_mono.app/Contents/MacOS/Godot}"
OUT="$ROOT/Builds/ios-simulator"
BUNDLE_ID="com.example.qg"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

rm -rf "$OUT"
mkdir -p "$OUT"
touch "$OUT/.gdignore"

echo "== Exporting (log: Builds/ios-simulator/export.log)"
"$GODOT" --headless --path "$ROOT" --export-debug iOS "$OUT/qg.ipa" > "$OUT/export.log" 2>&1 \
  || { tail -40 "$OUT/export.log"; exit 1; }
[ -d "$OUT/qg.xcodeproj" ] || { echo "No Xcode project was exported"; tail -40 "$OUT/export.log"; exit 1; }

echo "== Making an arm64 simulator engine library"
python3 "$ROOT/ios/retag_for_simulator.py" \
  "$OUT/qg.xcframework/ios-arm64/libgodot.a" "$OUT/qg.xcframework/ios-arm64_x86_64-simulator/libgodot.a"
# Two Metal constants the device library refers to and the simulator SDK does not have.
cat >> "$OUT/qg/dummy.cpp" <<'C'

#include <CoreFoundation/CoreFoundation.h>
extern "C" {
extern const CFStringRef MTLIOErrorDomain, MTLTensorDomain;
const CFStringRef MTLIOErrorDomain = CFSTR("MTLIOErrorDomain");
const CFStringRef MTLTensorDomain = CFSTR("MTLTensorDomain");
}
C

echo "== Building (log: Builds/ios-simulator/xcodebuild.log)"
xcodebuild -project "$OUT/qg.xcodeproj" -scheme qg -configuration Debug -sdk iphonesimulator \
  -destination 'generic/platform=iOS Simulator' -derivedDataPath "$OUT/DerivedData" \
  ARCHS=arm64 ONLY_ACTIVE_ARCH=NO CODE_SIGNING_ALLOWED=NO build > "$OUT/xcodebuild.log" 2>&1 \
  || { grep -E "error:|^Undefined|^  \"" "$OUT/xcodebuild.log"; exit 1; }

APP="$OUT/DerivedData/Build/Products/Debug-iphonesimulator/qg.app"
cat > "$APP/override.cfg" <<'C'
[rendering]
renderer/rendering_method="gl_compatibility"
renderer/rendering_method.mobile="gl_compatibility"
C
codesign -s - --deep --force "$APP" 2>/dev/null

echo "== Starting on $DEVICE"
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl install "$DEVICE" "$APP"
xcrun simctl launch --terminate-running-process "$DEVICE" "$BUNDLE_ID" "$@"
echo "Game log: $(xcrun simctl get_app_container "$DEVICE" "$BUNDLE_ID" data)/Documents/logs/godot.log"
