#!/usr/bin/env bash
set -euo pipefail

VERSION="${SINGBOX_VERSION:-1.14.7}"
EXPECTED_LINUX_SHA256="${SINGBOX_LINUX_SHA256:-9e78e52b356858f8175d60277010067b0962c85d80b07a9e641e9653153c3649}"
EXPECTED_WIN_SHA256="${SINGBOX_WIN_SHA256:-314ef85ceff7a847c8c44d99cbfabfb906b1c00e227655ad38b1dbbb2aa563a3}"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
BIN_ROOT="$REPO_ROOT/Moz_Avalonia/Resources/Binaries"

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

echo "Fetching sing-box v${VERSION} for linux-x64 and win-x64..."

LINUX_TAR="sing-box-${VERSION}-linux-amd64.tar.gz"
WIN_ZIP="sing-box-${VERSION}-windows-amd64.zip"
BASE_URL="https://github.com/SagerNet/sing-box/releases/download/v${VERSION}"

curl -fL --retry 3 -o "$TMP_DIR/$LINUX_TAR" "$BASE_URL/$LINUX_TAR"
curl -fL --retry 3 -o "$TMP_DIR/$WIN_ZIP" "$BASE_URL/$WIN_ZIP"

mkdir -p "$BIN_ROOT/linux-x64" "$BIN_ROOT/win-x64"

tar -xzf "$TMP_DIR/$LINUX_TAR" -C "$TMP_DIR"
install -m 755 "$TMP_DIR/sing-box-${VERSION}-linux-amd64/sing-box" "$BIN_ROOT/linux-x64/sing-box"

unzip -qo "$TMP_DIR/$WIN_ZIP" -d "$TMP_DIR"
cp "$TMP_DIR/sing-box-${VERSION}-windows-amd64/sing-box.exe" "$BIN_ROOT/win-x64/sing-box.exe"

echo "Verifying SHA-256 checksums..."
echo "${EXPECTED_LINUX_SHA256}  $BIN_ROOT/linux-x64/sing-box" | sha256sum -c -
echo "${EXPECTED_WIN_SHA256}  $BIN_ROOT/win-x64/sing-box.exe" | sha256sum -c -
"$BIN_ROOT/linux-x64/sing-box" version
