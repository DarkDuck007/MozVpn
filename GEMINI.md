# MozVPN Project

## Project Overview

This is the repository for MozVPN, a peer-to-peer VPN solution designed to circumvent internet censorship. The project is written in C# and consists of multiple components, including a central ASP.NET signaling server, a shared utility library (`MozUtil`), and several client applications for different platforms (WPF, MAUI, and console).

The core of MozVPN's architecture revolves around UDP hole punching for establishing direct peer-to-peer connections, minimizing reliance on a central server for data transfer.

### Key Components

*   **MozASPServer:** An ASP.NET Core web application that acts as a signaling server. Clients connect to this server to discover each other and initiate the connection process.
*   **MozUtil:** A shared library containing the core logic for networking, NAT traversal (using STUN), connection management, and data transfer.
*   **MozVpnWPF:** A Windows Presentation Foundation (WPF) client application providing a graphical user interface for connecting to the VPN.
*   **MozVpnMAUI:** A .NET Multi-platform App UI (MAUI) client for cross-platform support (Android, iOS, macOS, and Windows).
*   **MozClientConsole / MozVPN_CLI:** Console-based client applications for scripting and headless operation.

### Connection Flow

1.  **STUN Check:** The client application uses a STUN server to determine its public IP address, port, and NAT type.
2.  **Signaling:** The client sends its STUN information to the `MozASPServer` via an HTTP long-polling request.
3.  **Peer Matching:** The signaling server matches two clients that want to connect and sends each client the other's connection information.
4.  **UDP Hole Punching:** The clients use the received information to perform UDP hole punching, creating a direct communication path through their NATs.
5.  **Direct Connection:** Once the hole punching is successful, the clients establish a direct peer-to-peer connection using the LiteNetLib library for reliable UDP communication. Local TCP traffic is then tunneled over this connection.

## Building and Running

The project is a standard Visual Studio solution (`MozVpn.sln`). To build and run the project:

1.  Open `MozVpn.sln` in Visual Studio.
2.  Build the solution to restore NuGet packages and compile all projects.
3.  **Running the Server:** Set `MozASPServer` as the startup project and run it. This will start the signaling server.
4.  **Running a Client:** Set one of the client projects (e.g., `MozVpnWPF` or `MozClientConsole`) as the startup project and run it.

### TODO: Configuration

The specific configuration for the signaling server URL and STUN server addresses needs to be documented. It appears to be hardcoded in the client applications for now.

## Development Conventions

*   **Asynchronous Programming:** The codebase makes extensive use of `async`/`await` for non-blocking network operations.
*   **Networking:** The project uses low-level networking with `UdpClient`, `TcpClient`, and `HttpWebRequest`. For the primary data transport, it relies on the `LiteNetLib` library.
*   **Dependency Management:** NuGet is used for package management.
*   **Logging:** A simple, custom `Logger` class is used for logging throughout the `MozUtil` library.


## Windows notes (Moz_Avalonia)

*   **Code-sign every Windows release.** Windows 11 Smart App Control (on by default on clean installs) blocks unsigned executables and DLLs that have no reputation, so an unsigned MozVPN build will not start on those machines. Sign the published `.exe` **and** the bundled `Moz.App.Core/Resources/Binaries/win-x64/sing-box.exe` (it is extracted and run separately). Use a certificate that chains to a Microsoft-trusted CA (OV/EV or Azure Trusted Signing), with an RFC 3161 timestamp; self-signed certificates do not count. Never tell users to disable SAC: it cannot be re-enabled without resetting Windows. See `BUILD_INSTRUCTIONS.md` → "Windows code signing".
*   **Developing on Windows with SAC on fails.** The unsigned Avalonia source generator is blocked (missing `InitializeComponent`, `CS0103`), and so are freshly built test assemblies. Use a machine with SAC off, a VM, or Windows Sandbox.
*   **TUN / split-tunnel tests:** `Moz_Avalonia.WinTests` (`unit` needs no admin; `run-live.ps1` is elevated, with a watchdog; `run-live.ps1 -Mode real` uses a real Moz server). Run `unit` and `live` after any change to `SingBoxConfigBuilder`, `SplitTunnelSettings`, `WindowsVpnBackend`, `WindowsChildProcess`, `VoMProxyRunner` or `MozUtil/Logger.cs`. See `BUILD_INSTRUCTIONS.md` → "Windows TUN tests".
*   **sing-box helper lifetime on Windows** goes through `WindowsChildProcess`: a kill-on-close Job Object, plus CTRL_BREAK sent to the helper's own process group. Never send CTRL_C to process group 0; it terminates MozVPN itself.
*   **Standard handles in the GUI process.** To send CTRL_BREAK, `WindowsChildProcess` briefly attaches to the helper's console. A process launched from Explorer has no standard handles; `AttachConsole` fills them in and `FreeConsole` leaves them dangling. They are saved and restored around the attach; keep that. Without it, every tunnel start after the first stop failed with "The handle is invalid". Child processes always get redirected stdin/stdout/stderr (`WindowsChildProcess.Prepare`), and `Logger.Log` must never throw on console errors.
*   **Windows process rules** must be case-insensitive (`process_path_regex` with `(?i)`), and IPv6 TCP decisions must come **before** the `sniff` route action. Otherwise gVisor accepts the handshake first, and apps never fall back to IPv4.

## UI conventions (Moz_Avalonia)

*   **Errors are popups; the status bar is for information.** Report failures the user must know about with `MainViewModel.ShowErrorAsync(title, whatHappened, ex?, hint?)`: plain-language cause, what to do next, and technical detail in a separate box. Dialogs are queued and the full exception is logged. `StatusMessage` (bottom left) carries progress and informational messages only, such as the chosen STUN server or "Settings saved". For TUN failures, `MainViewModel.DescribeTunFailure(ex)` gives the cause and hint text. In `EasyModeViewModel`, use its `showError` callback.
*   **Never trust the toggle; re-read the tunnel.** After any tunnel start, stop or restart, whether it succeeded or failed, call `MainViewModel.SyncVpnState()` (`EasyModeViewModel.SyncTunState()` in the simple view). A failed restart leaves the tunnel off, and a toggle still showing "on" can then be neither stopped nor started. A helper that exits on its own raises `DesktopVpnServiceManager.TunnelStoppedUnexpectedly`, which resets the toggles and shows a popup.
*   **Busy indicators.** `Moz_Avalonia/Controls/ActivityRing` is a reusable rotating comet ring. `RingActivity.Connecting` is a green comet with no visible track (the ring background matches the UI), shown while a connection is being established. `RingActivity.Working` is yellow on green, for slow work while the Moz connection stays up. `RingActivity.Reconnecting` is yellow on red, for re-establishing a dropped connection. Colors live in `RingPalette`; a transparent track draws the comet only. Wrap slow work in `using (Easy.ConnectedWork.Begin("…"))` (`Moz.App.Core/ViewModels/ActivityTracker`) to show the ring around the connect button. Automatic reconnection, which is not implemented yet, should set `EasyModeViewModel.IsReconnecting`, which already drives the red ring.
*   **Split-tunnel dictionaries can be switched off.** Rules in a disabled dictionary are ignored (the built-in "Local & Intranet Domains" one is off by default). The editor opens on an enabled dictionary, switches a disabled one on when rules are added to it, and labels disabled ones. When a domain rule "does not work", check the dictionary's `Enabled` flag in `%LOCALAPPDATA%\MozVpn\avalonia-settings.json` first.

## Open Linux follow-ups

Fixes made during the Windows pass have not been verified on Linux. That covers IPv6 reject-after-sniff, process-name case handling, direct DNS for the server hostname, helper cleanup after a crash, restart leftovers, and resetting the tunnel toggle when the helper exits on its own. Details and test steps are in `BUILD_INSTRUCTIONS.md` → "Linux follow-ups (verify on the Linux machine)". Work through them on the Linux machine. Status (2026-12-08): items 2, 3 and 6 fixed in code on Linux; items 1, 4 and 5 still need a live TUN test.
