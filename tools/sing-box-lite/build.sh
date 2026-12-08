#!/usr/bin/env bash
# Build minimal size-optimized sing-box binaries for MozVpn desktop (linux-x64 and win-x64)
# from the local sing-box git submodule.
# Includes ONLY: tun (gvisor), direct, socks/http inbounds, socks/vless(+ws)/direct/block outbounds,
# and local/udp/tcp/tls/https DNS.
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$script_dir/../.." && pwd)"
cd "$script_dir"

version="$(git -C "$repo/sing-box" describe --tags --always 2>/dev/null || echo '1.15.0-moz')"
ldflags="-X 'github.com/sagernet/sing-box/constant.Version=${version}-moz' -X runtime.godebugDefault=multipathtcp=0,tlssha1=1 -checklinkname=0 -s -w -buildid="
tags="with_gvisor"

mkdir -p "$repo/Moz_Avalonia/Resources/Binaries/linux-x64"
mkdir -p "$repo/Moz_Avalonia/Resources/Binaries/win-x64"

echo "Building linux/amd64 sing-box (${version}-moz)..."
CGO_ENABLED=0 GOTOOLCHAIN=local GOOS=linux GOARCH=amd64 \
  go build -trimpath -tags "$tags" -ldflags "$ldflags" \
  -o "$repo/Moz_Avalonia/Resources/Binaries/linux-x64/sing-box" .

echo "Building windows/amd64 sing-box.exe (${version}-moz)..."
CGO_ENABLED=0 GOTOOLCHAIN=local GOOS=windows GOARCH=amd64 \
  go build -trimpath -tags "$tags" -ldflags "$ldflags" \
  -o "$repo/Moz_Avalonia/Resources/Binaries/win-x64/sing-box.exe" .

ls -lh "$repo/Moz_Avalonia/Resources/Binaries/linux-x64/sing-box" \
       "$repo/Moz_Avalonia/Resources/Binaries/win-x64/sing-box.exe"
