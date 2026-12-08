#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
PROJECT_PATH="${REPO_ROOT}/src/Custodia.Desktop/Custodia.Desktop.csproj"
ASSETS_DIR="$(dirname "${PROJECT_PATH}")/Assets"

VERSION="${CUSTODIA_VERSION:-${TUNDRA_VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "${PROJECT_PATH}" | head -n 1)}}"
VERSION="${VERSION:-4.0.0}"
ARCH="amd64"

BUILD_ROOT="${REPO_ROOT}/packaging/linux/build"
PUBLISH_DIR="${BUILD_ROOT}/publish"
DEB_STAGE="${BUILD_ROOT}/deb-stage"
DIST_DIR="${REPO_ROOT}/dist"
OUT_DEB="${DIST_DIR}/Custodia-${VERSION}_${ARCH}.deb"

mkdir -p "${PUBLISH_DIR}" "${DIST_DIR}"

if [[ ! -x "${PUBLISH_DIR}/Custodia" ]] || [[ "${FORCE_PUBLISH:-1}" == "1" ]]; then
  echo "==> [Custódia by TundraLab] Publicando Custódia ${VERSION} (linux-x64 self-contained)..."
  rm -rf "${PUBLISH_DIR}"
  mkdir -p "${PUBLISH_DIR}"
  dotnet publish "${PROJECT_PATH}" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -o "${PUBLISH_DIR}"
fi

rm -rf "${DEB_STAGE}"
mkdir -p "${DEB_STAGE}/opt/custodia" \
         "${DEB_STAGE}/usr/bin" \
         "${DEB_STAGE}/usr/share/applications" \
         "${DEB_STAGE}/usr/share/icons/hicolor/256x256/apps" \
         "${DEB_STAGE}/usr/share/icons/hicolor/scalable/apps" \
         "${DEB_STAGE}/usr/share/icons/hicolor/scalable/emblems" \
         "${DEB_STAGE}/usr/share/nautilus-python/extensions" \
         "${DEB_STAGE}/usr/share/kio/servicemenus" \
         "${DEB_STAGE}/usr/share/kservices5/ServiceMenus" \
         "${DEB_STAGE}/usr/share/licenses/custodia"

cp -a "${PUBLISH_DIR}/." "${DEB_STAGE}/opt/custodia/"
chmod 755 "${DEB_STAGE}/opt/custodia/Custodia"

cat > "${DEB_STAGE}/usr/bin/custodia" <<'EOF'
#!/usr/bin/env bash
exec "/opt/custodia/Custodia" "$@"
EOF
chmod 755 "${DEB_STAGE}/usr/bin/custodia"

cp "${ASSETS_DIR}/logo_c.png" "${DEB_STAGE}/usr/share/icons/hicolor/256x256/apps/custodia.png"
cp "${ASSETS_DIR}/logo_c.svg" "${DEB_STAGE}/usr/share/icons/hicolor/scalable/apps/custodia.svg"
cp "${ASSETS_DIR}/Emblems/"*.svg "${DEB_STAGE}/usr/share/icons/hicolor/scalable/emblems/"
cp "${ASSETS_DIR}/Integrations/custodia_nautilus.py" "${DEB_STAGE}/usr/share/nautilus-python/extensions/custodia_nautilus.py"
chmod 644 "${DEB_STAGE}/usr/share/nautilus-python/extensions/custodia_nautilus.py"
cp "${REPO_ROOT}/LICENSE" "${DEB_STAGE}/usr/share/licenses/custodia/LICENSE"

write_dolphin_servicemenus() {
  local target_dir="$1"
  local is_kf5="$2"
  local service_type_line=""
  if [[ "${is_kf5}" == "1" ]]; then
    service_type_line=$'ServiceTypes=KonqPopupMenu/Plugin\n'
  fi

  cat > "${target_dir}/custodia.desktop" <<EOF
[Desktop Entry]
Type=Service
${service_type_line}MimeType=all/all;
Actions=sync;open_drive;copy_link;toggle_pause;show_in_app;
X-KDE-Submenu=Custódia
Icon=custodia

[Desktop Action sync]
Name=Sync now
Name[pt_BR]=Sincronizar agora
Name[pt]=Sincronizar agora
Icon=view-refresh
Exec=/usr/bin/custodia --shell-action sync %F

[Desktop Action open_drive]
Name=Open in Google Drive
Name[pt_BR]=Abrir no Google Drive
Name[pt]=Abrir no Google Drive
Icon=internet-web-browser
Exec=/usr/bin/custodia --shell-action open_drive %f

[Desktop Action copy_link]
Name=Copy share link
Name[pt_BR]=Copiar link de compartilhamento
Name[pt]=Copiar link de compartilhamento
Icon=edit-copy
Exec=/usr/bin/custodia --shell-action copy_link %f

[Desktop Action toggle_pause]
Name=Pause or resume sync
Name[pt_BR]=Pausar ou retomar sincronização
Name[pt]=Pausar ou retomar sincronização
Icon=media-playback-pause
Exec=/usr/bin/custodia --shell-action toggle_pause %F

[Desktop Action show_in_app]
Name=Show in Custódia
Name[pt_BR]=Mostrar no Custódia
Name[pt]=Mostrar no Custódia
Icon=custodia
Exec=/usr/bin/custodia --shell-action show_in_app %F
EOF

  cat > "${target_dir}/custodia-folder.desktop" <<EOF
[Desktop Entry]
Type=Service
${service_type_line}MimeType=inode/directory;
Actions=add_folder;
X-KDE-Submenu=Custódia
Icon=custodia

[Desktop Action add_folder]
Name=Sync folder with Custódia
Name[pt_BR]=Sincronizar pasta com o Custódia
Name[pt]=Sincronizar pasta com o Custódia
Icon=folder-sync
Exec=/usr/bin/custodia --shell-action add_folder %F
EOF

  cat > "${target_dir}/custodia-file.desktop" <<EOF
[Desktop Entry]
Type=Service
${service_type_line}MimeType=all/allfiles;
Actions=upload;
X-KDE-Submenu=Custódia
Icon=custodia

[Desktop Action upload]
Name=Upload to Google Drive
Name[pt_BR]=Enviar para o Google Drive
Name[pt]=Enviar para o Google Drive
Icon=cloud-upload
Exec=/usr/bin/custodia --shell-action upload %F
EOF

  chmod 755 "${target_dir}/custodia.desktop" "${target_dir}/custodia-folder.desktop" "${target_dir}/custodia-file.desktop"
}

write_dolphin_servicemenus "${DEB_STAGE}/usr/share/kio/servicemenus" 0
write_dolphin_servicemenus "${DEB_STAGE}/usr/share/kservices5/ServiceMenus" 1

cat > "${DEB_STAGE}/usr/share/applications/custodia.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Version=1.0
Name=Custódia
GenericName=Native Google Drive Client for Linux
GenericName[pt_BR]=Cliente do Google Drive para Linux
Comment=Cloud sync, virtual drive, and file hub for Linux by TundraLab
Comment[pt_BR]=Custódia by TundraLab - Seus arquivos. Sempre seguros.
Exec=/usr/bin/custodia
Icon=custodia
Terminal=false
Categories=Network;Utility;
StartupWMClass=Custodia
X-TundraLab-Vendor=TundraLab
EOF

cat > "${BUILD_ROOT}/postinstall-deb.sh" <<'EOF'
#!/bin/sh
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -f -t -q /usr/share/icons/hicolor || true
fi
if command -v kbuildsycoca6 >/dev/null 2>&1; then
  kbuildsycoca6 --noincremental >/dev/null 2>&1 || true
elif command -v kbuildsycoca5 >/dev/null 2>&1; then
  kbuildsycoca5 --noincremental >/dev/null 2>&1 || true
fi
exit 0
EOF

NFPM_BIN=""
if command -v nfpm >/dev/null 2>&1; then
  NFPM_BIN="nfpm"
else
  CACHE_DIR="${HOME}/.cache/tundradrive-build"
  mkdir -p "${CACHE_DIR}"
  NFPM_VERSION="2.41.1"
  NFPM_BIN="${CACHE_DIR}/nfpm-${NFPM_VERSION}"
  if [[ ! -x "${NFPM_BIN}" ]]; then
    echo "==> [Custódia by TundraLab] Baixando empacotador DEB nfpm v${NFPM_VERSION}..."
    TMP_TAR="${CACHE_DIR}/nfpm.tar.gz"
    curl -fsSL -L -o "${TMP_TAR}" \
      "https://github.com/goreleaser/nfpm/releases/download/v${NFPM_VERSION}/nfpm_${NFPM_VERSION}_Linux_x86_64.tar.gz"
    tar -xzf "${TMP_TAR}" -C "${CACHE_DIR}" nfpm
    mv "${CACHE_DIR}/nfpm" "${NFPM_BIN}"
    chmod +x "${NFPM_BIN}"
    rm -f "${TMP_TAR}"
  fi
fi

cat > "${BUILD_ROOT}/nfpm-deb.yaml" <<EOF
name: "custodia"
arch: "${ARCH}"
platform: "linux"
version: "${VERSION}"
section: "utils"
priority: "optional"
maintainer: "TundraLab <Gustavo Henrique Novaes Gomes>"
vendor: "TundraLab"
homepage: "https://github.com/TundraLab/Custodia"
license: "Proprietary"
replaces:
  - tundradrive
provides:
  - tundradrive
conflicts:
  - tundradrive
suggests:
  - python3-nautilus
  - fuse3
description: |
  Custodia by TundraLab - Seus arquivos. Sempre seguros.
  Cliente nativo do Google Drive para Linux com sincronizacao bidirecional, backup unidirecional, gerenciador multimidia e API REST local.
contents:
  - src: "${DEB_STAGE}/opt/custodia"
    dst: "/opt/custodia"
  - src: "${DEB_STAGE}/usr/bin/custodia"
    dst: "/usr/bin/custodia"
    file_info:
      mode: 0755
  - src: "${DEB_STAGE}/usr/share/applications/custodia.desktop"
    dst: "/usr/share/applications/custodia.desktop"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/icons/hicolor/256x256/apps/custodia.png"
    dst: "/usr/share/icons/hicolor/256x256/apps/custodia.png"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/icons/hicolor/scalable/apps/custodia.svg"
    dst: "/usr/share/icons/hicolor/scalable/apps/custodia.svg"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-synced.svg"
    dst: "/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-synced.svg"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-syncing.svg"
    dst: "/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-syncing.svg"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-paused.svg"
    dst: "/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-paused.svg"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-error.svg"
    dst: "/usr/share/icons/hicolor/scalable/emblems/emblem-custodia-error.svg"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/nautilus-python/extensions/custodia_nautilus.py"
    dst: "/usr/share/nautilus-python/extensions/custodia_nautilus.py"
    file_info:
      mode: 0644
  - src: "${DEB_STAGE}/usr/share/kio/servicemenus/custodia.desktop"
    dst: "/usr/share/kio/servicemenus/custodia.desktop"
    file_info:
      mode: 0755
  - src: "${DEB_STAGE}/usr/share/kio/servicemenus/custodia-folder.desktop"
    dst: "/usr/share/kio/servicemenus/custodia-folder.desktop"
    file_info:
      mode: 0755
  - src: "${DEB_STAGE}/usr/share/kio/servicemenus/custodia-file.desktop"
    dst: "/usr/share/kio/servicemenus/custodia-file.desktop"
    file_info:
      mode: 0755
  - src: "${DEB_STAGE}/usr/share/kservices5/ServiceMenus/custodia.desktop"
    dst: "/usr/share/kservices5/ServiceMenus/custodia.desktop"
    file_info:
      mode: 0755
  - src: "${DEB_STAGE}/usr/share/kservices5/ServiceMenus/custodia-folder.desktop"
    dst: "/usr/share/kservices5/ServiceMenus/custodia-folder.desktop"
    file_info:
      mode: 0755
  - src: "${DEB_STAGE}/usr/share/kservices5/ServiceMenus/custodia-file.desktop"
    dst: "/usr/share/kservices5/ServiceMenus/custodia-file.desktop"
    file_info:
      mode: 0755
  - src: "${DEB_STAGE}/usr/share/licenses/custodia/LICENSE"
    dst: "/usr/share/licenses/custodia/LICENSE"
    file_info:
      mode: 0644
scripts:
  postinstall: "${BUILD_ROOT}/postinstall-deb.sh"
  postremove: "${BUILD_ROOT}/postinstall-deb.sh"
EOF

if [[ -n "${CUSTODIA_GPG_KEY_FILE:-}" ]] && [[ -f "${CUSTODIA_GPG_KEY_FILE}" ]]; then
  cat >> "${BUILD_ROOT}/nfpm-deb.yaml" <<EOF
deb:
  signature:
    key_file: "${CUSTODIA_GPG_KEY_FILE}"
EOF
  if [[ -n "${CUSTODIA_GPG_PASSPHRASE:-}" ]]; then
    printf '    key_passphrase: "%s"\n' "${CUSTODIA_GPG_PASSPHRASE}" >> "${BUILD_ROOT}/nfpm-deb.yaml"
  fi
  echo "==> [Custódia] Assinatura OpenPGP habilitada via nFPM (${CUSTODIA_GPG_KEY_FILE})."
fi

echo "==> [Custódia by TundraLab] Gerando pacote DEB: ${OUT_DEB}..."
rm -f "${OUT_DEB}" "${OUT_DEB}.asc"
"${NFPM_BIN}" package --config "${BUILD_ROOT}/nfpm-deb.yaml" --packager deb --target "${OUT_DEB}"

echo "==> Pacote DEB pronto: ${OUT_DEB} ($(du -h "${OUT_DEB}" | cut -f1))"
