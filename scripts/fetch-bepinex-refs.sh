#!/usr/bin/env sh
# Downloads BepInEx 5 and keeps only the two DLLs the plugin compiles against (lib/BepInEx/core).
# They are build-time references only and are not shipped with Multi Engine.
set -eu
VER=5.4.23.6
DIR="$(cd "$(dirname "$0")/.." && pwd)/lib/BepInEx/core"
TMP="$(mktemp -d)"
curl -fsSL -o "$TMP/b.zip" "https://github.com/BepInEx/BepInEx/releases/download/v$VER/BepInEx_win_x64_$VER.zip"
mkdir -p "$DIR"
unzip -q -o -j "$TMP/b.zip" "BepInEx/core/BepInEx.dll" "BepInEx/core/0Harmony.dll" -d "$DIR"
rm -rf "$TMP"
echo "BepInEx $VER references in $DIR"
