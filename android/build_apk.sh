#!/bin/bash
# Build the signed Android APK: one file you can send to people to install on their phone.
#
#   android/build_apk.sh
#
# The first run creates the signing key and asks you for a password for it. Android only accepts an update that is
# signed with the same key as the installed game, so keep a copy of the key file and its password somewhere safe.
# Neither is part of this repository: the key lives next to it, the password in your macOS keychain.
#
# Needs: Godot's .NET Android export templates, the Android SDK (platform-tools, build-tools, platform 36) and
# Java 17, with both paths set in Godot's editor settings. Override the defaults with QG_GODOT, QG_ANDROID_KEY,
# ANDROID_HOME and JAVA_HOME. Do not run two Android exports at the same time: they share Godot's temporary files.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GODOT="${QG_GODOT:-/Applications/Godot_mono.app/Contents/MacOS/Godot}"
SDK="${ANDROID_HOME:-$HOME/Library/Android/sdk}"
export JAVA_HOME="${JAVA_HOME:-$HOME/Library/Android/jdk-17/Contents/Home}"
KEY="${QG_ANDROID_KEY:-$(dirname "$ROOT")/android-signing/quartermaster-general.keystore}"
ALIAS="quartermaster"
KEYCHAIN_ITEM="Quartermaster General Android signing key"
OUT="$ROOT/Builds/android"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

password() { security find-generic-password -a "$ALIAS" -s "$KEYCHAIN_ITEM" -w 2>/dev/null; }

if [ ! -f "$KEY" ]; then
  [ -t 0 ] || { echo "No signing key yet. Run android/build_apk.sh in a terminal once to create it."; exit 1; }
  echo "== Creating your signing key: $KEY"
  echo "Choose a password: letters and digits only, 8 or more. You will not see it while you type."
  while true; do
    read -rsp "Password: " first; echo
    read -rsp "Again: " second; echo
    [ "$first" = "$second" ] || { echo "Those are not the same."; continue; }
    [[ "$first" =~ ^[A-Za-z0-9]{8,}$ ]] || { echo "Use 8 or more letters and digits."; continue; }
    break
  done
  mkdir -p "$(dirname "$KEY")"
  QG_PASS="$first" "$JAVA_HOME/bin/keytool" -genkeypair -keystore "$KEY" -alias "$ALIAS" -keyalg RSA -keysize 4096 \
    -validity 10000 -storepass:env QG_PASS -keypass:env QG_PASS -dname "CN=Quartermaster General WW2" 2>/dev/null
  chmod 600 "$KEY"
  # -i reads the command from stdin, so the password is never visible in the process list.
  printf 'add-generic-password -U -a "%s" -s "%s" -w "%s"\n' "$ALIAS" "$KEYCHAIN_ITEM" "$first" | security -i
  unset first second
fi
PASS="$(password)" || { echo "The key's password is not in the keychain, under \"$KEYCHAIN_ITEM\""; exit 1; }

VERSION="$(sed -n 's/^config\/version="\(.*\)"$/\1/p' "$ROOT/project.godot" | tr -d '\r')"
# 0.9.14 -> 914. Android refuses to install a lower code over a higher one.
IFS=. read -r major minor patch <<< "$VERSION"
CODE=$((10#$major * 10000 + 10#$minor * 100 + 10#$patch))
grep -q "^version/code=$CODE" "$ROOT/export_presets.cfg" || {
  echo "== Setting the Android version code to $CODE in export_presets.cfg"
  sed -i '' "s/^version\/code=[0-9]*/version\/code=$CODE/" "$ROOT/export_presets.cfg"
}

mkdir -p "$OUT"; touch "$OUT/.gdignore"
APK="$OUT/QuartermasterGeneral-$VERSION.apk"
rm -f "$APK"
echo "== Building version $VERSION (log: Builds/android/export.log)"
GODOT_ANDROID_KEYSTORE_RELEASE_PATH="$KEY" GODOT_ANDROID_KEYSTORE_RELEASE_USER="$ALIAS" \
GODOT_ANDROID_KEYSTORE_RELEASE_PASSWORD="$PASS" \
  "$GODOT" --headless --path "$ROOT" --export-release Android "$APK" > "$OUT/export.log" 2>&1 \
  || { rm -f "$APK"; grep -vE "savepack|^ADDING" "$OUT/export.log" | tail -30; exit 1; }
rm -f "$APK.idsig"

echo "== Checking the signature"
BUILD_TOOLS="$(ls -d "$SDK"/build-tools/* | sort -V | tail -1)"
"$BUILD_TOOLS/apksigner" verify --print-certs "$APK" | grep -E "DN|SHA-256"
echo "Done: $APK ($(du -h "$APK" | cut -f1 | tr -d ' '))"
