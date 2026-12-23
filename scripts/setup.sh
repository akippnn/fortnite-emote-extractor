#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
FP_DIR="$ROOT_DIR/external/FortnitePorting"
CUE_DIR="$FP_DIR/external/CUE4Parse"
NATIVES_BUILD="$CUE_DIR/CUE4Parse-Natives/builddir"

echo "[1/4] Initializing git submodules (FortnitePorting, CUE4Parse, UEFormat, ACL)..."
git -C "$ROOT_DIR" submodule update --init --depth 1 external/FortnitePorting
git -C "$FP_DIR" submodule update --init --depth 1 external/CUE4Parse external/UEFormat
git -C "$CUE_DIR" submodule update --init --recursive --depth 1 CUE4Parse-Natives/ACL/external/acl

echo "[2/4] Building CUE4Parse-Natives (ACL animation decompression)..."
mkdir -p "$NATIVES_BUILD"
CMAKE_EXTRA=()
if [[ "$(uname -s)" == "Darwin" ]]; then
  CMAKE_EXTRA+=("-DCMAKE_CXX_FLAGS=-Wno-missing-template-arg-list-after-template-kw")
fi
cmake -S "$CUE_DIR/CUE4Parse-Natives" -B "$NATIVES_BUILD" -DCMAKE_BUILD_TYPE=Release "${CMAKE_EXTRA[@]}"
cmake --build "$NATIVES_BUILD" --config Release --target CUE4Parse-Natives

echo "[3/4] Checking optional vgmstream-cli for ADPCM audio..."
if [[ "$(uname -s)" == "Darwin" ]] && [[ ! -x "$ROOT_DIR/external/audio-tools/vgmstream/vgmstream-cli" ]]; then
  mkdir -p "$ROOT_DIR/external/audio-tools/vgmstream"
  echo "  Downloading latest macOS vgmstream-cli release..."
  URL="$(curl -sS https://api.github.com/repos/vgmstream/vgmstream/releases/latest | grep -o 'https://[^"]*vgmstream-mac\.zip' | head -n 1 || true)"
  if [[ -n "$URL" ]]; then
    curl -fSL -o "$ROOT_DIR/external/audio-tools/vgmstream-mac.zip" "$URL"
    unzip -oq "$ROOT_DIR/external/audio-tools/vgmstream-mac.zip" -d "$ROOT_DIR/external/audio-tools/vgmstream"
    chmod +x "$ROOT_DIR/external/audio-tools/vgmstream/vgmstream-cli"
    rm -f "$ROOT_DIR/external/audio-tools/vgmstream-mac.zip"
  fi
fi

echo "[4/4] Building EmoteExtractor (Release)..."
export CUE4PARSE_SKIP_NATIVE=true
dotnet build "$ROOT_DIR/src/EmoteExtractor/EmoteExtractor.csproj" -c Release

echo ""
echo "Setup complete! Binary:"
echo "  $ROOT_DIR/src/EmoteExtractor/bin/Release/net10.0/EmoteExtractor"
