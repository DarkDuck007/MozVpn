#!/usr/bin/env bash
# Build minimal size-optimized sing-box binaries for MozVpn desktop (linux-x64 and win-x64)
# from the local sing-box git submodule, with the MozVpn patches in patches/ applied.
# Includes ONLY: tun (gvisor), direct, socks/http inbounds, socks/vless(+ws)/direct/block outbounds,
# and local/udp/tcp/tls/https DNS.
#
# The submodule stays clean: its HEAD is exported to .patched-sing-box (git-ignored), the patches are
# applied there, and the build uses a temporary go.mod that points the sing-box module at that copy.
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$script_dir/../.." && pwd)"
cd "$script_dir"

version="$(git -C "$repo/sing-box" describe --tags --always 2>/dev/null || echo '1.15.0-moz')"
ldflags="-X 'github.com/sagernet/sing-box/constant.Version=${version}-moz' -X runtime.godebugDefault=multipathtcp=0,tlssha1=1 -checklinkname=0 -s -w -buildid="
tags="with_gvisor"

patched="$script_dir/.patched-sing-box"
modfile="$script_dir/.patched-go.mod"
cleanup() { rm -rf "$patched" "$modfile" "${modfile%.mod}.sum"; }
trap cleanup EXIT
cleanup
mkdir -p "$patched"
git -C "$repo/sing-box" archive HEAD | tar -x -C "$patched"
for patch in "$script_dir"/patches/*.patch; do
  [ -e "$patch" ] || continue
  echo "Applying $(basename "$patch")"
  git -C "$patched" apply "$patch"
done
sed 's#^replace github.com/sagernet/sing-box => .*#replace github.com/sagernet/sing-box => ./.patched-sing-box#' go.mod > "$modfile"
cp go.sum "${modfile%.mod}.sum"

if [ "${SKIP_TESTS:-0}" != "1" ]; then
  echo "Testing patched Linux process search..."
  (cd "$patched" && GOTOOLCHAIN=local go test ./common/process/ -count=1)
fi

mkdir -p "$repo/Moz_Avalonia/Resources/Binaries/linux-x64"
mkdir -p "$repo/Moz_Avalonia/Resources/Binaries/win-x64"

echo "Building linux/amd64 sing-box (${version}-moz)..."
CGO_ENABLED=0 GOTOOLCHAIN=local GOOS=linux GOARCH=amd64 \
  go build -modfile "$modfile" -trimpath -tags "$tags" -ldflags "$ldflags" \
  -o "$repo/Moz_Avalonia/Resources/Binaries/linux-x64/sing-box" .

echo "Building windows/amd64 sing-box.exe (${version}-moz)..."
CGO_ENABLED=0 GOTOOLCHAIN=local GOOS=windows GOARCH=amd64 \
  go build -modfile "$modfile" -trimpath -tags "$tags" -ldflags "$ldflags" \
  -o "$repo/Moz_Avalonia/Resources/Binaries/win-x64/sing-box.exe" .

ls -lh "$repo/Moz_Avalonia/Resources/Binaries/linux-x64/sing-box" \
       "$repo/Moz_Avalonia/Resources/Binaries/win-x64/sing-box.exe"
