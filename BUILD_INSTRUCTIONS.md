# Build MozVPN v1.2

> **Current release builds:** see [Final v1.2 release builds](#final-v12-release-builds-current) at the end of this guide. Sections marked **(obsolete)** describe earlier v1.2 build attempts and are kept for reference only.

This guide covers the Avalonia releases built from Linux with .NET SDK 11.0.100. The release targets are Linux x64, Windows x64, and Android. Windows x64 was cross-published from Linux. The desktop commands also work from PowerShell when run from the repository root.

## Prerequisites

- Install .NET SDK 11.0.100 and check that `dotnet --version` selects it. Running the desktop app needs the desktop environment and its native libraries. Desktop publish requires the .NET runtime packs for the target RID.
- Initialize the source submodules with `git submodule update --init --recursive` on a fresh checkout. The release used the local STUN and LiteNetLib AOT compatibility changes and the existing HttpToSocks5Proxy source dependency. Use a checkout that contains those changes in the submodules.
- For Android, install the .NET Android workload, JDK 21, and the Android SDK. The release used Android workload pack 37.2.29 and Android build tools 37.0.0. The project compiles against API 37, targets API 36, and supports devices starting at API 29.
- Android also needs the compiled DuckyVPN `libcore.aar` that contains sing-box and the JNI bindings. Pass its absolute path as `LibcoreAarPath`. Signed Android releases need the existing release keystore and alias configured in the Android project. App updates require the same signing identity.

The desktop and Android display version is `1.2.0`. Android uses package ID `com.duckyvpn.mozvpn` and version code `4`. The desktop assembly version is in [Moz_Avalonia.csproj](Moz_Avalonia/Moz_Avalonia.csproj), the Windows manifest version is in [app.manifest](Moz_Avalonia/app.manifest), and the Android versions are in [Moz_Avalonia.Android.csproj](Moz_Avalonia.Android/Moz_Avalonia.Android.csproj).

## Linux and Windows desktop

Build or run the desktop app locally without installing the Android workload.

```sh
dotnet build Moz_Avalonia/Moz_Avalonia.csproj -c Release -p:EnableAndroidTarget=false
dotnet run --project Moz_Avalonia/Moz_Avalonia.csproj -c Release -f net11.0 -p:EnableAndroidTarget=false
```

### Desktop publish (obsolete)

> **Obsolete:** these untrimmed JIT single-file builds were replaced by the Linux NativeAOT, Windows trimmed and Windows framework-dependent builds in [Final v1.2 release builds](#final-v12-release-builds-current). Note that this untrimmed Linux build aborts at startup with `free(): invalid pointer` when the user's fontconfig cache is empty (see [Linux single-file NativeAOT](#linux-x64-single-file-nativeaot)).

Publish both self-contained x64 release executables. Separate artifact paths keep each RID's build intermediates separate.

```sh
dotnet publish Moz_Avalonia/Moz_Avalonia.csproj -c Release -r linux-x64 -f net11.0 --self-contained true --artifacts-path artifacts/Moz_Avalonia/v1.2/build-linux-x64 -o artifacts/Moz_Avalonia/v1.2/linux-x64
dotnet publish Moz_Avalonia/Moz_Avalonia.csproj -c Release -r win-x64 -f net11.0 --self-contained true --artifacts-path artifacts/Moz_Avalonia/v1.2/build-win-x64 -o artifacts/Moz_Avalonia/v1.2/win-x64
```

| Target | Deliverable |
| --- | --- |
| Linux x64 | `artifacts/Moz_Avalonia/v1.2/linux-x64/Moz_Avalonia` |
| Windows x64 | `artifacts/Moz_Avalonia/v1.2/win-x64/Moz_Avalonia.exe` |

The desktop project enables `PublishSingleFile`, `IncludeNativeLibrariesForSelfExtract`, and `EnableCompressionInSingleFile`. Release disables debug symbols and excludes PDB and XML documentation files from the publish payload. Desktop trimming, ReadyToRun, and NativeAOT are disabled by default; they are now enabled per build with the opt-in switches described in [Final v1.2 release builds](#final-v12-release-builds-current).

## Android setup

These commands use Bash. Set the paths for your machine. The JDK path shown is the Android Studio JBR used for the release. Another JDK 21 installation can be selected by changing that path.

```bash
mozvpn_android_sdk="$HOME/Android/Sdk"
mozvpn_java_sdk=/opt/android-studio/jbr
mozvpn_libcore_aar=/absolute/path/to/DuckyVPN/libcore/libcore.aar
mozvpn_dotnet=dotnet
```

If the workload needs an external NDK, pass its installation directory via `-p:AndroidNdkDirectory=/absolute/path/to/ndk`. The release publish commands did not pass an explicit NDK override.

### Isolated .NET SDK on Linux

The release used an isolated SDK because the system .NET 11 installation had no Android workload. If you can install the workload into your system SDK, skip this subsection and continue with `mozvpn_dotnet=dotnet`. To reproduce the isolated setup, copy the existing SDK into a writable directory before installing the workload. Set `mozvpn_system_dotnet` to the directory containing the system `dotnet` executable.

```bash
mozvpn_system_dotnet=/usr/share/dotnet
mozvpn_sdk="$PWD/artifacts/Moz_Avalonia/net11/build-sdk"
mkdir -p "$mozvpn_sdk"
cp -a "$mozvpn_system_dotnet/." "$mozvpn_sdk/"

export DOTNET_ROOT="$mozvpn_sdk"
export DOTNET_HOST_PATH="$mozvpn_sdk/dotnet"
export MSBuildSDKsPath="$mozvpn_sdk/sdk/11.0.100/Sdks"
export PATH="$mozvpn_sdk:$PATH"
mozvpn_dotnet="$mozvpn_sdk/dotnet"
"$mozvpn_dotnet" --version
```

The Linux release build also put temporary files on the workspace disk after the system temporary filesystem filled during Android packaging. The short symlink keeps temporary socket paths short for the MSBuild task host. Set this before building if your system temporary filesystem has limited space.

```bash
mozvpn_work_temp="$PWD/artifacts/Moz_Avalonia/v1.2/tmp"
mozvpn_short_temp=$(mktemp -d /tmp/mozvpn-build.XXXXXX)
mkdir -p "$mozvpn_work_temp"
ln -s "$mozvpn_work_temp" "$mozvpn_short_temp/tmp"
export TMPDIR="$mozvpn_short_temp/tmp"
export JAVA_TOOL_OPTIONS="-Djava.io.tmpdir=$TMPDIR"
```

### Install the workload and Android tools

```bash
"$mozvpn_dotnet" workload install android --version 11.0.100
"$mozvpn_dotnet" build Moz_Avalonia.Android/Moz_Avalonia.Android.csproj \
  -t:InstallAndroidDependencies \
  "-p:AndroidSdkDirectory=$mozvpn_android_sdk" \
  "-p:JavaSdkDirectory=$mozvpn_java_sdk" \
  "-p:LibcoreAarPath=$mozvpn_libcore_aar" \
  -p:AcceptAndroidSdkLicenses=true
```

## Android release packages

Set up the shared publish arguments. The empty signing array uses the project's Release signing configuration, as the v1.2 release builds did.

```bash
mozvpn_release=artifacts/Moz_Avalonia/v1.2
mozvpn_signing_args=()
mozvpn_android_args=(
  --disable-build-servers
  -c Release
  "-p:AndroidSdkDirectory=$mozvpn_android_sdk"
  "-p:JavaSdkDirectory=$mozvpn_java_sdk"
  "-p:LibcoreAarPath=$mozvpn_libcore_aar"
)
```

To supply a signing configuration from outside the project, set the array to the following arguments before publishing. Use the same keystore and alias used by prior releases when producing an update. Keep the password files private. The file form works for APK and AAB signing. [Android signing properties](https://learn.microsoft.com/dotnet/android/building-apps/build-properties#androidsigningkeypass)

```bash
mozvpn_signing_args=(
  -p:AndroidKeyStore=true
  '-p:AndroidSigningKeyStore=/secure/path/release.keystore'
  '-p:AndroidSigningKeyAlias=your-release-alias'
  '-p:AndroidSigningStorePass=file:/secure/path/store-password.txt'
  '-p:AndroidSigningKeyPass=file:/secure/path/key-password.txt'
)
```

For a local debug-signed test package, use `mozvpn_signing_args=(-p:AndroidKeyStore=false)` and a test device that can accept that signing identity.

The artifact builds also passed `-p:NuGetAudit=false` on the build host. Add it to the publish command to reproduce that invocation. The commands above and below leave NuGet audit enabled by default.

### ReadyToRun APK and AAB (obsolete)

> **Obsolete for the v1.2 release:** the published Android package is the NativeAOT ARM64 APK built by `tools/android/deploy.sh aot` (see [Final v1.2 release builds](#final-v12-release-builds-current)). The ReadyToRun commands still work for comparison builds.

The standard Release build uses CoreCLR ReadyToRun and packages `armeabi-v7a`, `arm64-v8a`, and `x86_64`. It uses partial managed trimming, Android assembly compression, and R8 shrinking. AOT and trim analyzers are enabled. The `%3B` passes the format separator through MSBuild so one publish produces both artifacts. Pass `-p:AndroidPackageFormats=apk` or `-p:AndroidPackageFormats=aab` for a single format. [Android build properties](https://learn.microsoft.com/dotnet/android/building-apps/build-properties#androidpackageformats)

```bash
"$mozvpn_dotnet" publish Moz_Avalonia.Android/Moz_Avalonia.Android.csproj \
  "${mozvpn_android_args[@]}" "${mozvpn_signing_args[@]}" \
  '-p:AndroidPackageFormats=apk%3Baab' \
  --artifacts-path "$mozvpn_release/build-android" \
  -o "$mozvpn_release/android"
```

For ARM64-only comparison with the NativeAOT APK, publish a ReadyToRun APK using the same RID and separate output.

```bash
"$mozvpn_dotnet" publish Moz_Avalonia.Android/Moz_Avalonia.Android.csproj \
  "${mozvpn_android_args[@]}" "${mozvpn_signing_args[@]}" \
  -r android-arm64 -p:AndroidPackageFormats=apk \
  --artifacts-path "$mozvpn_release/build-readytorun-arm64" \
  -o "$mozvpn_release/android-readytorun-arm64"
```

### NativeAOT ARM64 APK

`MozVpnNativeAot=true` enables `PublishAot` in the Android application project and leaves the legacy library target frameworks on their standard build path. The NativeAOT build uses full trimming. `TrimmerSingleWarn=false` expands trim diagnostics for review. Android NativeAOT is experimental under .NET 11. ReadyToRun and NativeAOT both use the .NET 11 Android toolchain. The legacy `RunAOTCompilation` and `AndroidEnableProfiledAot` flags belong to Mono. [Microsoft's mobile compilation guidance](https://learn.microsoft.com/dotnet/core/compatibility/maui/11/mobile-code-generation)

```bash
"$mozvpn_dotnet" publish Moz_Avalonia.Android/Moz_Avalonia.Android.csproj \
  "${mozvpn_android_args[@]}" "${mozvpn_signing_args[@]}" \
  -r android-arm64 -p:MozVpnNativeAot=true -p:TrimmerSingleWarn=false \
  -p:AndroidPackageFormats=apk \
  --artifacts-path "$mozvpn_release/build-native" \
  -o "$mozvpn_release/android-nativeaot-arm64"
```

> **Obsolete paths:** the v1.2 release APK is at `artifacts/Moz_Avalonia/v1.2/MozVPN-1.2-android-arm64.apk`; see [Final v1.2 release builds](#final-v12-release-builds-current).

| Variant | Signed deliverable |
| --- | --- |
| ReadyToRun APK | `artifacts/Moz_Avalonia/v1.2/android/com.duckyvpn.mozvpn-Signed.apk` |
| ReadyToRun AAB | `artifacts/Moz_Avalonia/v1.2/android/com.duckyvpn.mozvpn-Signed.aab` |
| NativeAOT ARM64 APK | `artifacts/Moz_Avalonia/v1.2/android-nativeaot-arm64/com.duckyvpn.mozvpn-Signed.apk` |

## Verify the release artifacts

On Linux, run the desktop smoke test from the actual KDE/Wayland session. A timeout exit of `124` means the app stayed running for the allotted time.

```bash
file artifacts/Moz_Avalonia/v1.2/linux-x64/Moz_Avalonia artifacts/Moz_Avalonia/v1.2/win-x64/Moz_Avalonia.exe
mozvpn_test_data=$(mktemp -d /tmp/mozvpn-smoke.XXXXXX)
XDG_DATA_HOME="$mozvpn_test_data" timeout 8s artifacts/Moz_Avalonia/v1.2/linux-x64/Moz_Avalonia
```

This smoke test reuses your real `~/.cache`, so it misses the cold-font-cache crash. The [final release verification](#verify-the-final-builds) also tests with an empty `XDG_CACHE_HOME`.

Check the Android signatures, versions, and native libraries. Compare the APK certificate SHA-256 digest with the previous release before testing an in-place upgrade.

```bash
mozvpn_tools="$mozvpn_android_sdk/build-tools/37.0.0"
mozvpn_r2r="$mozvpn_release/android/com.duckyvpn.mozvpn-Signed.apk"
mozvpn_aot="$mozvpn_release/android-nativeaot-arm64/com.duckyvpn.mozvpn-Signed.apk"
mozvpn_aab="$mozvpn_release/android/com.duckyvpn.mozvpn-Signed.aab"

for apk in "$mozvpn_r2r" "$mozvpn_aot"; do
  "$mozvpn_tools/apksigner" verify --min-sdk-version 29 --verbose --print-certs "$apk"
  "$mozvpn_tools/aapt2" dump badging "$apk"
  "$mozvpn_tools/aapt2" dump xmltree --file AndroidManifest.xml "$apk" | grep -E 'minSdkVersion|targetSdkVersion'
  unzip -Z1 "$apk" | grep -E '/(libgojni|libcoreclr|libMoz_Avalonia\.Android)\.so$'
done
"$mozvpn_java_sdk/bin/jarsigner" -verify "$mozvpn_aab"
unzip -Z1 "$mozvpn_aab" | grep -E '^base/lib/.*/(libgojni|libcoreclr)\.so$'
```

`libgojni.so` is the bundled sing-box library. The ReadyToRun build includes `libcoreclr.so` for each packaged ABI. The ARM64 NativeAOT build includes `libMoz_Avalonia.Android.so`. Compare the ARM64 slice of sing-box across variants with:

```bash
unzip -p "$mozvpn_r2r" lib/arm64-v8a/libgojni.so | sha256sum
unzip -p "$mozvpn_aot" lib/arm64-v8a/libgojni.so | sha256sum
```

For device smoke testing, use a signed build on a test device. Set `mozvpn_apk` to the ReadyToRun or ARM64 NativeAOT APK. Installing with `-r` performs an in-place update and keeps app data when the signing identity matches. Verify saved profiles, then connect a profile, enable TUN, and load a website from another app. The device smoke test and timing procedure are documented in the [Avalonia README](Moz_Avalonia/README.md#android-cold-start-verification).

```bash
mozvpn_apk="$mozvpn_aot"
adb devices -l
adb install -r "$mozvpn_apk"
mozvpn_launcher=$(adb shell cmd package resolve-activity --brief com.duckyvpn.mozvpn | tr -d '\r' | tail -n 1)
adb shell am start -S -W -n "$mozvpn_launcher"
adb logcat -d -s MozVpnTun MozVpnStartup AndroidRuntime
```

## Final v1.2 release builds (current)

These are the commands that produced the published v1.2 artifacts. All desktop builds run from Linux at the repository root with the system .NET SDK 11.0.100 (no Android workload needed). Publish into fresh `--artifacts-path` folders so no stale intermediates from another configuration are reused.

The project has two desktop opt-in switches. Pass them on the command line rather than a global `-p:PublishAot=true`: a global `PublishAot` also reaches the net6.0/netstandard source dependencies and fails with NETSDK1207.

| Switch | Effect |
| --- | --- |
| `-p:MozVpnNativeAot=true` | NativeAOT, full trimming, stripped symbols. Linux x64 desktop and Android ARM64. |
| `-p:MozVpnTrimmed=true` | Full-trimmed self-contained single file (no AOT). Used for Windows x64, because Windows NativeAOT needs a Windows host with the MSVC linker and cannot be built from Linux. |

All three desktop builds below produced 0 errors and 0 trim/AOT warnings.

```bash
mozvpn_release=artifacts/Moz_Avalonia/v1.2
mozvpn_build=artifacts/Moz_Avalonia/tmp/release-build
rm -rf "$mozvpn_build"
```

### Linux x64 single-file NativeAOT

```bash
dotnet publish Moz_Avalonia/Moz_Avalonia.csproj -c Release -r linux-x64 -f net11.0 --self-contained true \
  -p:MozVpnNativeAot=true \
  --artifacts-path "$mozvpn_build/linux" -o "$mozvpn_release/linux-x64"
tar -C "$mozvpn_release/linux-x64" -czf "$mozvpn_release/MozVPN-1.2-linux-x64.tar.gz" Moz_Avalonia
```

The output is one file, `Moz_Avalonia` (about 56 MB; 24 MB as `.tar.gz`). A NativeAOT executable cannot `dlopen` a library from inside itself, so for linux-x64 NativeAOT the `EmbedLinuxNativeLibrariesForAot` target in [Moz_Avalonia.csproj](Moz_Avalonia/Moz_Avalonia.csproj) embeds `libSkiaSharp.so` and `libHarfBuzzSharp.so` as resources and removes them from the publish folder. At startup [EmbeddedNativeLibraries.cs](Moz_Avalonia/Services/EmbeddedNativeLibraries.cs) unpacks them to `$XDG_CACHE_HOME/MozVpn/native/<content-hash>/` (default `~/.cache`, about 14 MB, written once and reused) and loads them with `RTLD_DEEPBIND`.

`RTLD_DEEPBIND` is required. With an empty fontconfig cache the distro's `libharfbuzz` gets loaded first, the bundled `libHarfBuzzSharp` then binds to it and the app aborts in `hb_font_create` with `free(): invalid pointer`. Builds that ship the `.so` files next to the executable, including the plain JIT build, still have this crash.

If the publish folder contains `libSkiaSharp.so` or `libHarfBuzzSharp.so`, the embedding did not run; the build fails with an error if the two libraries cannot be found in the package assets.

### Windows x64 trimmed self-contained (size-optimized)

```bash
dotnet publish Moz_Avalonia/Moz_Avalonia.csproj -c Release -r win-x64 -f net11.0 --self-contained true \
  -p:MozVpnTrimmed=true \
  --artifacts-path "$mozvpn_build/win-sc" -o "$mozvpn_release/win-x64"
cp "$mozvpn_release/win-x64/Moz_Avalonia.exe" "$mozvpn_release/MozVPN-1.2-win-x64.exe"
```

This is a compressed single file of about 29 MB, compared with 78 MB untrimmed. It needs no installed .NET.

### Windows x64 framework-dependent ReadyToRun

```bash
dotnet publish Moz_Avalonia/Moz_Avalonia.csproj -c Release -r win-x64 -f net11.0 --self-contained false \
  -p:PublishReadyToRun=true -p:EnableCompressionInSingleFile=false \
  --artifacts-path "$mozvpn_build/win-fd" -o "$mozvpn_release/win-x64-framework-dependent"
cp "$mozvpn_release/win-x64-framework-dependent/Moz_Avalonia.exe" "$mozvpn_release/MozVPN-1.2-win-x64-framework-dependent.exe"
```

Users need the .NET 11 Desktop Runtime installed. `EnableCompressionInSingleFile=false` is required because single-file compression is only allowed for self-contained builds. The file is about 63 MB. ReadyToRun precompiled code roughly doubles the size of the managed assemblies, and the 12 MB Windows TUN helper is embedded. Drop `-p:PublishReadyToRun=true` for a much smaller file that starts more slowly.

Neither Windows build has been run on Windows from this pipeline. Check the system-proxy toggle and the TUN helper there before publishing.

### Android ARM64 NativeAOT APK

Use [tools/android/deploy.sh](tools/android/deploy.sh). It selects the isolated SDK in `artifacts/Moz_Avalonia/net11/build-sdk` when the system SDK has no Android workload, and it keeps temporary files on the workspace disk.

```bash
NO_INSTALL=1 tools/android/deploy.sh aot
mkdir -p "$mozvpn_release/android-arm64"
cp artifacts/Moz_Avalonia/device/aot/com.duckyvpn.mozvpn-Signed.apk "$mozvpn_release/android-arm64/"
cp artifacts/Moz_Avalonia/device/aot/com.duckyvpn.mozvpn-Signed.apk "$mozvpn_release/MozVPN-1.2-android-arm64.apk"
```

Omit `NO_INSTALL=1` to also install the APK and launch it on the connected device. `CLEAN_INSTALL=1` wipes app data first. To run the automated device suite afterwards, use `tools/android/device_test.py`. The suite writes its results under `artifacts/Moz_Avalonia/device-tests/`.

### Release artifacts

| File | Build |
| --- | --- |
| `MozVPN-1.2-linux-x64.tar.gz` | Linux NativeAOT single file (`linux-x64/Moz_Avalonia`) |
| `MozVPN-1.2-win-x64.exe` | Windows trimmed self-contained single file |
| `MozVPN-1.2-win-x64-framework-dependent.exe` | Windows framework-dependent ReadyToRun single file (needs .NET 11) |
| `MozVPN-1.2-android-arm64.apk` | Android ARM64 NativeAOT, release-signed |

All paths are under `artifacts/Moz_Avalonia/v1.2/`. Versions: desktop `1.2.0`; Android `versionName` `1.2.0`, `versionCode` `4`. The in-app update check compares these with the GitHub release tag (`v1.2` → `1.2.0.0`), so tag the release `v1.2` or `1.2`.

### Verify the final builds

Run this on the real KDE/Wayland session, not inside a sandbox. Exit code `124` means the app was still running when `timeout` stopped it. To check for trim/AOT warnings, redirect each publish to a log and run `grep -cE "warning (IL|AOT)"` on it; the count should be 0. The empty `XDG_CACHE_HOME` reproduces a first launch with no font cache; that case crashed before the `RTLD_DEEPBIND` fix.

```bash
mozvpn_smoke=$(mktemp -d /tmp/mozvpn-smoke.XXXXXX)
mkdir -p "$mozvpn_smoke/cache" "$mozvpn_smoke/data"
XDG_CACHE_HOME="$mozvpn_smoke/cache" XDG_DATA_HOME="$mozvpn_smoke/data" \
  timeout 12s "$mozvpn_release/linux-x64/Moz_Avalonia"; echo "exit=$?"   # expect 124
ls "$mozvpn_smoke/cache/MozVpn/native/"*/                              # libHarfBuzzSharp.so libSkiaSharp.so
tar -tzf "$mozvpn_release/MozVPN-1.2-linux-x64.tar.gz"                   # only Moz_Avalonia
```
