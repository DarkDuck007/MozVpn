# Moz VPN :banana:
While the name suggests this mainly being used for VPN connections, This is a self-made UDP-Based protocol (using LiteNetLib) as a wrapper for TCP connections (can be anything, really, but I used socks5 to simplify things)
you could theoretically point the endpoint to any TCP host (server-side) and connect to it from the local proxy address of the client.
Socks5 and vless are tested. 
Moz does NOT terminate TLS. Connection security depends on the underlying protocol of your choice.

## Classes and Libraries
Main library, MozUtil, contains all the required classes for a MozConnection, usign an instance of MozManager.

Client apps are built on `Moz.App.Core` (view models, settings, easy-server race, STUN tests, sing-box TUN backends; no UI framework, see [Moz.App.Core/README.md](Moz.App.Core/README.md)). `Moz_Avalonia` is the Avalonia frontend over it.
Avalonia version is the latest and greatest, but there are CLI, WPF and MAUI versions (half-baked, for android) exist as well.

## Moz_Avalonia
Moz with Avalonia UI supports multiple simultanious active connections, as well as openening browsers with those connections directly from Moz VPN's UI. using chromium command line arguments, it sets the proxy server for that browser instance. browser sessions for each profile keep their own site data, persistent across sessions.
![MozVPN With Multiple Connections Active](assets/Moz_Avalonia_Connected.png)
![MozVPN With Multiple Browsers Open](assets/Moz_Avalonia_Multiple_Browsers.png)

## Building Moz_Avalonia
Install the .NET 11 SDK (11.0.100), then run these commands from the repository root.

Build and run the desktop application locally:

```sh
dotnet build Moz_Avalonia/Moz_Avalonia.csproj -c Release -p:EnableAndroidTarget=false
dotnet run --project Moz_Avalonia/Moz_Avalonia.csproj -c Release -f net11.0 -p:EnableAndroidTarget=false
```

Publish a self-contained, single-file Linux x64 executable:

```sh
dotnet publish Moz_Avalonia/Moz_Avalonia.csproj -c Release -r linux-x64 -f net11.0 --self-contained true -p:PublishSingleFile=true -o artifacts/Moz_Avalonia/linux-x64
```

Publish a self-contained, single-file Windows x64 executable:

```sh
dotnet publish Moz_Avalonia/Moz_Avalonia.csproj -c Release -r win-x64 -f net11.0 --self-contained true -p:PublishSingleFile=true -o artifacts/Moz_Avalonia/win-x64
```

Android Release packages use CoreCLR ReadyToRun. The experimental NativeAOT APK is built separately. See the [Avalonia Android build and cold-start instructions](Moz_Avalonia/README.md#android-build-and-publish) for toolchain setup, APK and AAB commands, and device verification.

The desktop commands produce `artifacts/Moz_Avalonia/linux-x64/Moz_Avalonia` and `artifacts/Moz_Avalonia/win-x64/Moz_Avalonia.exe`. Desktop trimming and NativeAOT are disabled.

## License
Copyright (C) 2024-2026 DarkDuck007 and Moz VPN contributors.

Moz VPN is free software: you can redistribute it and/or modify it under the terms of the GNU Affero General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. See [`LICENSE`](LICENSE) for the full text.

In short: you may use, modify, share and even sell Moz VPN, but if you distribute a modified version, or run a modified version (for example a modified Moz server) as a network service that others use, you must make its full source code available under the same license.

SPDX-License-Identifier: `AGPL-3.0-or-later`

### Trademarks
The license covers the code, not the name. "Moz VPN", "MozVPN", "MOZ-VM" and the Moz VPN logos may not be used for paid, modified or app-store versions without permission; forks must use their own name and branding. See [`TRADEMARKS.md`](TRADEMARKS.md).

### Third-party components
These bundled submodules keep their own licenses:

- [`LiteNetLib`](LiteNetLib) — MIT, Copyright (c) 2020 Ruslan Pyrch
- [`STUN`](STUN) — MIT, Copyright (c) 2019 Moien007
- [`HttpToSocks5Proxy`](HttpToSocks5Proxy) — MIT, Copyright (c) 2018 Miha Zupan
