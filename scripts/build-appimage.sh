#!/usr/bin/env bash
set -euo pipefail

# Builds a self-contained Linux AppImage (Type 2) for Zoon IDE (.NET 10 / Avalonia 12 / SkiaSharp 3)
# Usage: ./scripts/build-appimage.sh [x86_64|aarch64]

ARCH="${1:-$(uname -m)}"
case "${ARCH}" in
  x86_64|amd64)
    RID="linux-x64"
    APPIMAGE_ARCH="x86_64"
    ;;
  aarch64|arm64)
    RID="linux-arm64"
    APPIMAGE_ARCH="aarch64"
    ;;
  *)
    echo "Unsupported architecture: ${ARCH} (use x86_64 or aarch64)" >&2
    exit 1
    ;;
esac

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APPDIR="${ROOT_DIR}/artifacts/appimage/Zoon.AppDir"
OUT_DIR="${ROOT_DIR}/artifacts/release"
TOOLS_DIR="${ROOT_DIR}/artifacts/tools"
OUTPUT_APPIMAGE="${OUT_DIR}/Zoon-IDE-${APPIMAGE_ARCH}.AppImage"

mkdir -p "${OUT_DIR}" "${TOOLS_DIR}"
rm -rf "${APPDIR}"
mkdir -p "${APPDIR}/usr/bin" \
         "${APPDIR}/usr/share/applications" \
         "${APPDIR}/usr/share/icons/hicolor/256x256/apps" \
         "${APPDIR}/usr/share/icons/hicolor/512x512/apps" \
         "${APPDIR}/usr/bin/toolchains/${RID}"

echo "[zoon-appimage] 1/4 Publishing self-contained Release (${RID})..."
dotnet publish "${ROOT_DIR}/src/Zoon.App/Zoon.App.csproj" \
  -c Release \
  -r "${RID}" \
  --self-contained true \
  -p:PublishSingleFile=false \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  -o "${APPDIR}/usr/bin"

# Bundle any locally installed portable toolchains (Zig CC / Bun) if available
USER_TOOLCHAINS="${HOME}/.config/Zoon/toolchains/${RID}"
if [ -d "${USER_TOOLCHAINS}" ] && [ "$(ls -A "${USER_TOOLCHAINS}" 2>/dev/null)" ]; then
  echo "[zoon-appimage] Bundling portable compilers from ${USER_TOOLCHAINS}..."
  cp -R "${USER_TOOLCHAINS}/." "${APPDIR}/usr/bin/toolchains/${RID}/"
fi

echo "[zoon-appimage] 2/4 Creating AppDir metadata (AppRun, .desktop, icons)..."
cp "${ROOT_DIR}/src/Zoon.App/Assets/zoon-ide-256.png" "${APPDIR}/zoon-ide.png"
cp "${ROOT_DIR}/src/Zoon.App/Assets/zoon-ide-256.png" "${APPDIR}/.DirIcon"
cp "${ROOT_DIR}/src/Zoon.App/Assets/zoon-ide-256.png" "${APPDIR}/usr/share/icons/hicolor/256x256/apps/zoon-ide.png"
cp "${ROOT_DIR}/src/Zoon.App/Assets/zoon-ide.png" "${APPDIR}/usr/share/icons/hicolor/512x512/apps/zoon-ide.png"

cat > "${APPDIR}/zoon-ide.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=Zoon IDE
GenericName=Polyglot Code Editor
Comment=Dark Monochrome Liquid Glass IDE for C#, C++, C, and Full Web (.NET 10)
Exec=Zoon.App %F
Icon=zoon-ide
Terminal=false
Categories=Development;IDE;
StartupNotify=true
StartupWMClass=Zoon.App
MimeType=text/plain;text/x-csharp;text/x-c++src;text/x-csrc;text/html;text/css;application/javascript;application/json;
DESKTOP

cp "${APPDIR}/zoon-ide.desktop" "${APPDIR}/usr/share/applications/zoon-ide.desktop"

cat > "${APPDIR}/AppRun" <<'APPRUN'
#!/usr/bin/env bash
set -euo pipefail

HERE="$(dirname "$(readlink -f "$0")")"
export APPDIR="${HERE}"
export PATH="${HERE}/usr/bin:${PATH}"
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT="${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT:-0}"

exec "${HERE}/usr/bin/Zoon.App" "$@"
APPRUN

chmod -R a+rX "${APPDIR}"
chmod 0755 "${APPDIR}/AppRun" "${APPDIR}/usr/bin/Zoon.App"

echo "[zoon-appimage] 3/4 Locating appimagetool..."
APPIMAGETOOL=""
if command -v appimagetool >/dev/null 2>&1; then
  APPIMAGETOOL="$(command -v appimagetool)"
else
  LOCAL_TOOL="${TOOLS_DIR}/appimagetool-${APPIMAGE_ARCH}.AppImage"
  if [ ! -x "${LOCAL_TOOL}" ]; then
    echo "[zoon-appimage] Downloading official appimagetool-${APPIMAGE_ARCH}.AppImage..."
    curl -fSL "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-${APPIMAGE_ARCH}.AppImage" -o "${LOCAL_TOOL}"
    chmod +x "${LOCAL_TOOL}"
  fi
  APPIMAGETOOL="${LOCAL_TOOL}"
fi

echo "[zoon-appimage] 4/4 Packaging ${OUTPUT_APPIMAGE}..."
rm -f "${OUTPUT_APPIMAGE}"
ARCH="${APPIMAGE_ARCH}" APPIMAGE_EXTRACT_AND_RUN=1 "${APPIMAGETOOL}" --no-appstream "${APPDIR}" "${OUTPUT_APPIMAGE}"
chmod +x "${OUTPUT_APPIMAGE}"

echo "[zoon-appimage] Done!"
ls -lh "${OUTPUT_APPIMAGE}"
file "${OUTPUT_APPIMAGE}"
