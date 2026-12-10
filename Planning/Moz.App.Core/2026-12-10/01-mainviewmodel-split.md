# MainViewModel split and Android hooks (2026-12-10)

Follow-up to `00-split.md`.

## MainViewModel

`Moz.App.Core/ViewModels/MainViewModel.cs` (about 2,000 lines) is now one partial class in eight files:

| File | Concern |
| --- | --- |
| `MainViewModel.cs` | state, collections, startup (`InitializeAsync`), view mode, visibility, disposal |
| `MainViewModel.Profiles.cs` | profile editor, add/edit/remove, drafts, server/STUN/proxy option sync |
| `MainViewModel.Stun.cs` | STUN tests, fastest-server selection, auto STUN, the STUN recommendation |
| `MainViewModel.Tunnel.cs` | system-wide TUN toggle, Windows admin check, tunnel failures, high-jitter suggestion |
| `MainViewModel.Browser.cs` | isolated browser sessions, Windows system proxy, copy proxy |
| `MainViewModel.SettingsPage.cs` | settings page open/close, split tunnel apply, saving settings |
| `MainViewModel.Dialogs.cs` | dialog and error-report helpers |
| `MainViewModel.Updates.cs` | update check, version, opening links |

Members moved verbatim (a script checked that every line landed in exactly one file); no logic changed.

## Android hooks

The core no longer calls the Android SDK. Two small pieces moved to the host (`Moz_Avalonia/App.axaml.cs`,
`ConfigureAndroidHost`, Android only):

- `AppIdentity.Version` is set from the Android package version (used by the update check).
- `AppServices.OpenUrl` opens links with an `ACTION_VIEW` intent. The desktop default uses the shell.

The `#if ANDROID` branches left in the core are startup-flow differences (parallel catalogue loading, restoring
profiles, the startup STUN dialog), not SDK calls.

## Verification

- Desktop Release build: 0 errors; no warnings from Moz.App.Core or Moz_Avalonia.
- Android debug APK: 0 errors, the same 56 pre-existing warnings (MozUtil and SDK).
- Behaviour tests and golden comparisons against 7d1c7ea: see `02-tests.md`.
