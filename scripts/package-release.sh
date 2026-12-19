#!/usr/bin/env bash
set -euo pipefail

# Cross-platform Zoon IDE Release Packager (Linux / macOS / Windows RIDs)
# Usage: ./scripts/package-release.sh [linux-x64|linux-arm64|osx-arm64|osx-x64|win-x64|win-arm64]

RID="${1:-linux-x64}"
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_DIR="${ROOT_DIR}/artifacts/release/zoon-${RID}"

echo "[zoon-release] Publishing Zoon IDE (.NET 10) for ${RID}..."
rm -rf "${OUT_DIR}"
mkdir -p "${OUT_DIR}/toolchains/${RID}"

dotnet publish "${ROOT_DIR}/src/Zoon.App/Zoon.App.csproj" \
  -c Release \
  -r "${RID}" \
  --self-contained true \
  -p:PublishSingleFile=false \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  -o "${OUT_DIR}"

# Copy bundled portable compilers if present in local toolchains/<rid>/
USER_TOOLCHAINS="${HOME}/.config/Zoon/toolchains/${RID}"
if [ -d "${USER_TOOLCHAINS}" ]; then
  echo "[zoon-release] Bundling portable compilers from ${USER_TOOLCHAINS}..."
  cp -R "${USER_TOOLCHAINS}/." "${OUT_DIR}/toolchains/${RID}/"
fi

echo "[zoon-release] Package ready at: ${OUT_DIR}"
