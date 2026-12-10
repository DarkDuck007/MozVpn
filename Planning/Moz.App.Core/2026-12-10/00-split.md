# Moz.App.Core split (2026-12-10)

Branch `app-core-split`, off `MPRoam` at 7d1c7ea; the tree and all four submodules were clean and pushed before the split.

## Why

`MozUtil` was meant to be the core, but `Moz_Avalonia` had grown to do most of the client's work: view models,
settings, the easy-server race, the sing-box TUN backends and split tunnel. None of that could be reused by another
frontend. The split makes the app logic a UI-free library, so a differently branded skin can share it and every
fix lands once.

## What moved

- `Moz_Avalonia/{Models,ViewModels,Resources}` and `Moz_Avalonia/Services/**` (except `EmbeddedNativeLibraries.cs`,
  which loads Skia/HarfBuzz for the Avalonia NativeAOT build) moved to `Moz.App.Core/` with `git mv`.
- Namespaces `Moz_Avalonia.{Models,Services,ViewModels}` became `Moz.App.Core.{Models,Services,ViewModels}`
  (C#, XAML `using:` and the Android host).
- `RingActivity` moved from `Controls/ActivityRing.cs` to `Moz.App.Core.Models`.

## What changed to make the core UI-free

- `Dispatcher.UIThread` became `Hosting.UiDispatcher` (Avalonia implementation: `Moz_Avalonia/Services/AvaloniaUiDispatcher.cs`).
- The dialogs that `MainViewModel` built from Avalonia controls moved to `Moz_Avalonia/Services/DialogHostDialogService.cs`
  behind `IDialogService`. The text, layout and error queueing are unchanged. The one difference: the STUN prompt's
  accept button now has the shared 80 px minimum width instead of 110 px.
- The clipboard (`CopyProxyAsync`) goes through `AppServices.SetClipboardTextAsync`; it now works in single-view
  (Android) too, not only in the desktop window.
- `App.VpnManager`, `App.AppDiscovery` and the Android startup progress event live in `Hosting.AppServices`;
  `App` keeps forwarding properties so `Moz_Avalonia.Android` is unchanged.
- `ConnectionViewModel`'s brushes became roles: `StatusTone`, `LatencyTone`, and `IsTunActive` for the TUN button.
  `Moz_Avalonia/Controls/ToneBrushes.cs` maps them to the same colours as before.
- Brand strings (data folder, display name, update repository, user agent, version, brand resources) come from
  `Hosting.AppIdentity`, with Moz's previous values as defaults. The data folder is still `MozVpn`, so settings,
  browser sessions and extracted binaries stay where they were.
- The app version for update checks now comes from `AppIdentity.Version`, which `App.Initialize` sets from
  `Moz_Avalonia`'s assembly. Reading the executing assembly would have given the core's 1.0.0.0.
- `tools/sing-box-lite/build.sh` and `tools/vpn/fetch_singbox.sh` write to `Moz.App.Core/Resources/Binaries/`.
- `Moz_Avalonia.WinTests` links the moved files from their new paths (plus `Hosting/AppIdentity.cs`).
- Also removed: a duplicated `AppDiscovery` assignment block in `App.OnFrameworkInitializationCompleted`.

## Verification

- Desktop `dotnet build Moz_Avalonia -c Release -p:EnableAndroidTarget=false`: 0 errors, the same 2 warnings as before.
- `Moz_Avalonia.WinTests` builds (`-p:EnableWindowsTargeting=true` on Linux); the tests were not run (they need Windows).
- Linux GUI smoke test on Wayland: ran 25 s with no errors (timeout exit 124).
- Android debug APK (`tools/android/deploy.sh debug`, NO_INSTALL): builds, 0 errors; no warnings from Moz.App.Core or Moz_Avalonia (the 56 are pre-existing MozUtil/SDK ones). Not tested on a device.

## Not done yet (next steps)

- `MainViewModel` is still 2,000 lines and mixes desktop and Android paths; splitting it (profiles, STUN tests,
  updates, TUN control) is the next refactor, independent of the frontend.
- Android-specific code paths in the core (`#if ANDROID`, `global::Android.App`) could move behind hooks so a
  non-Android core build never needs them.
- The core still compiles `DesktopIntegrationService` (Windows proxy/Win32, browser launching) for every target;
  it could become a platform service the frontend provides.
