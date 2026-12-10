# Moz.App.Core

Everything a Moz client app does except drawing: the view models (`MainViewModel`, `ConnectionViewModel`,
`EasyModeViewModel`, split tunnel, browser sessions), settings and profiles, the easy-server race, STUN tests,
the sing-box TUN backends for Linux and Windows, and the embedded server lists and binaries. It references
`MozUtil` and CommunityToolkit.Mvvm, and no UI framework.

`Moz_Avalonia` is a frontend over it: views, controls, styles, brand art, the tray and window handling.
Another frontend (a differently branded skin) can reuse the core the same way.

## What a frontend provides

Set these at startup, before creating `MainViewModel` (Moz_Avalonia does it in `App.Initialize`):

| Hook | Purpose | Default when not set |
| --- | --- | --- |
| `Hosting.UiDispatcher.Current` | UI-thread marshalling (`IUiDispatcher`) | runs work inline |
| `Hosting.AppServices.Dialogs` | modal dialogs and error reports (`IDialogService`) | shows nothing, declines |
| `Hosting.AppServices.SetClipboardTextAsync` | clipboard | no clipboard |
| `Hosting.AppServices.OpenUrl` | open a link (update downloads) | shell `Process.Start`; Android sets an intent |
| `Hosting.AppIdentity.ConnectHint`, `ReadyMessage` | simple-view idle hint and connected notification text | Moz's wording |
| `Hosting.AppIdentity.Version` | installed version for update checks | entry assembly version; Android sets the package version |
| `Hosting.AppServices.VpnManager` | system-wide tunnel (`IVpnServiceManager`) | none |
| `Hosting.AppServices.AppDiscovery` | installed/running apps for split tunnel | none |
| `MainViewModel.ConfirmAsync`, `ChooseStunNatGroupAsync`, `RequestExitAsync` | desktop window dialogs and exit | see `MainViewModel` |

## Brand

`Hosting.AppIdentity` holds everything brand-specific; Moz keeps the defaults:

- `DataFolderName` (`MozVpn`): settings, browser sessions, extracted binaries.
- `DisplayName` (`MozVPN`): user-facing messages and notifications.
- `UpdateRepository` (`DarkDuck007/MozVpn`, or null to turn the update check off) and `UserAgent`.
- `Version`: the frontend's own assembly version. Set it, since the core's assembly version is not the product's.
- `BrandResources`: an assembly searched first for `EasyServers.json`, `ServerList.txt` and `StunList.txt`.
  Resources not found there come from the core's own copies.

## State colours

View models expose state as roles, not brushes: `ConnectionViewModel.StatusTone` (`StatusTone`),
`LatencyTone` (`LatencyTone`), `IsTunActive`, and `EasyModeViewModel.ConnectRingActivity` (`RingActivity`).
The frontend maps them to its palette (Moz_Avalonia: `Controls/ToneBrushes.cs`, `Controls/ActivityRing.cs`).

## Rules

- No `Avalonia.*` (or any other UI framework) in this project. If a view model needs something from the UI,
  add a hook under `Hosting/`.
- Embedded binaries: `Resources/Binaries/<rid>/` (written by `tools/sing-box-lite/build.sh` and
  `tools/vpn/fetch_singbox.sh`).
