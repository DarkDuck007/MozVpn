#!/usr/bin/env bash
# Build Moz_Avalonia.Android and install/launch it on the connected adb device.
#
#   tools/android/deploy.sh debug   # Debug, ARM64, debug-signed, full logging, fast deploy
#   tools/android/deploy.sh aot     # Release, ARM64 NativeAOT, full trimming, R8, release-signed
#   tools/android/deploy.sh r2r     # Release, ReadyToRun (all ABIs), partial trimming, release-signed
#
# Options (environment):
#   MOZVPN_DOTNET      dotnet to use. Default: the system dotnet if it has the android workload,
#                      otherwise the isolated SDK in artifacts/Moz_Avalonia/net11/build-sdk.
#   MOZVPN_ANDROID_SDK Android SDK (default ~/Android/Sdk)
#   MOZVPN_JAVA_SDK    JDK 21 (default /opt/android-studio/jbr)
#   MOZVPN_LIBCORE_AAR sing-box libcore.aar (default: the bindings project's path)
#   ADB_SERIAL         device serial when several are connected
#   NO_LAUNCH=1        install only
#   NO_INSTALL=1       build only
#   CLEAN_INSTALL=1    uninstall first (wipes app data); done automatically on a signature mismatch
set -euo pipefail

mode="${1:-debug}"
repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$repo"

pkg=com.duckyvpn.mozvpn
project=Moz_Avalonia.Android/Moz_Avalonia.Android.csproj
android_sdk="${MOZVPN_ANDROID_SDK:-$HOME/Android/Sdk}"
java_sdk="${MOZVPN_JAVA_SDK:-/opt/android-studio/jbr}"
adb=(adb); [[ -n "${ADB_SERIAL:-}" ]] && adb=(adb -s "$ADB_SERIAL")

if [[ -n "${MOZVPN_DOTNET:-}" ]]; then
  dotnet="$MOZVPN_DOTNET"
elif dotnet workload list 2>/dev/null | grep -q '^android '; then
  dotnet=dotnet
else
  sdk="$repo/artifacts/Moz_Avalonia/net11/build-sdk"
  [[ -x "$sdk/dotnet" ]] || { echo "No .NET Android workload: run 'sudo dotnet workload install android' or see BUILD_INSTRUCTIONS.md" >&2; exit 1; }
  export DOTNET_ROOT="$sdk" DOTNET_HOST_PATH="$sdk/dotnet" PATH="$sdk:$PATH"
  export MSBuildSDKsPath="$sdk/sdk/$("$sdk/dotnet" --version)/Sdks"
  dotnet="$sdk/dotnet"
fi

# Android packaging can exhaust a small tmpfs; keep temp files on the workspace disk.
work_tmp="$repo/artifacts/Moz_Avalonia/tmp"
mkdir -p "$work_tmp"
export TMPDIR="$work_tmp" JAVA_TOOL_OPTIONS="-Djava.io.tmpdir=$work_tmp"

args=(--disable-build-servers -p:AndroidSdkDirectory="$android_sdk" -p:JavaSdkDirectory="$java_sdk" -p:NuGetAudit=false)
[[ -n "${MOZVPN_LIBCORE_AAR:-}" ]] && args+=(-p:LibcoreAarPath="$MOZVPN_LIBCORE_AAR")

out="$repo/artifacts/Moz_Avalonia/device/$mode"
case "$mode" in
  debug)
    "$dotnet" build "$project" -c Debug -f net11.0-android -r android-arm64 "${args[@]}" \
      -p:EmbedAssembliesIntoApk=true --artifacts-path "$out/build" -o "$out"
    ;;
  aot)
    "$dotnet" publish "$project" -c Release -r android-arm64 -p:MozVpnNativeAot=true \
      -p:AndroidPackageFormats=apk "${args[@]}" --artifacts-path "$out/build" -o "$out"
    ;;
  r2r)
    "$dotnet" publish "$project" -c Release -p:AndroidPackageFormats=apk "${args[@]}" \
      --artifacts-path "$out/build" -o "$out"
    ;;
  *) echo "usage: $0 debug|aot|r2r" >&2; exit 2 ;;
esac

apk="$(ls -t "$out"/*-Signed.apk | head -n1)"
echo "APK: $apk ($(du -h "$apk" | cut -f1))"

[[ "${NO_INSTALL:-0}" == 1 ]] && exit 0

if [[ "${CLEAN_INSTALL:-0}" == 1 ]]; then "${adb[@]}" uninstall "$pkg" >/dev/null 2>&1 || true; fi
if ! "${adb[@]}" install -r "$apk"; then
  echo "Install failed (probably a different signing key); uninstalling the old build and retrying." >&2
  "${adb[@]}" uninstall "$pkg" >/dev/null 2>&1 || true
  "${adb[@]}" install "$apk"
fi

if [[ "${NO_LAUNCH:-0}" != 1 ]]; then
  launcher="$("${adb[@]}" shell cmd package resolve-activity --brief "$pkg" | tr -d '\r' | tail -n1)"
  "${adb[@]}" shell am start -S -W -n "$launcher"
fi
