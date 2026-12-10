using Moz.App.Core.Hosting;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using MozUtil.NatUtils;

namespace Moz.App.Core.ViewModels;

public partial class MainViewModel
{
    private readonly Dictionary<string, int> _browserSessionPorts = new(StringComparer.Ordinal);

    [RelayCommand]
    private async Task UseAsSystemProxyAsync(ConnectionViewModel? connection)
    {
        if (!IsWindows)
        {
            await ShowErrorAsync("System proxy not available", "Automatic system proxy configuration is available only on Windows.");
            return;
        }
        if (connection is null || !connection.IsConnected)
        {
            await ShowErrorAsync("Not connected", "Connect that profile before using it as the system proxy.");
            return;
        }
        try
        {
            if (connection.IsSystemProxy)
            {
                StatusMessage = await _desktop.ClearSystemProxyAsync();
                connection.IsSystemProxy = false;
                return;
            }
            StatusMessage = await _desktop.SetSystemProxyAsync(connection.HttpPort, connection.SocksPort);
            // The simple view's connection is not a saved profile, so flag it explicitly: its disconnect
            // path clears the Windows proxy only when IsSystemProxy is set.
            ClearSystemProxyFlags();
            connection.IsSystemProxy = true;
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("System proxy could not be changed",
                "Windows did not accept the proxy setting change.", ex,
                "Your connection is unaffected. You can set the proxy manually in Windows Settings > Network > Proxy.");
        }
    }

    /// <summary>Opens the last used browser session (the desktop views open the sessions popup instead).</summary>
    [RelayCommand]
    private async Task LaunchBrowserAsync(ConnectionViewModel? connection)
    {
        var session = BrowserSessions.LastUsedSession();
        if (session is null)
        {
            await ShowMessageAsync("No browser session", "Create a browser session first.");
            return;
        }
        await LaunchBrowserSessionAsync(connection, session);
    }

    private async Task LaunchBrowserSessionAsync(ConnectionViewModel? connection, BrowserSession session)
    {
        if (connection is null || !connection.IsConnected)
        {
            await ShowMessageAsync("Not Connected", "Connect before opening a proxied browser.");
            return;
        }
        var browser = Browsers.FirstOrDefault(b => b.Executable == session.BrowserExecutable);
        if (browser is null && string.IsNullOrWhiteSpace(session.BrowserExecutable))
            browser = Browsers.FirstOrDefault(b => b.Executable == _settings.PreferredBrowser) ?? Browsers.FirstOrDefault();
        if (browser is null)
        {
            if (Browsers.Count == 0)
                await ShowErrorAsync("No supported browser found", "No Chromium-family browser was detected.",
                    hint: "Install Chromium, Chrome, Brave, Edge, or Vivaldi, then try again.");
            else
                await ShowErrorAsync("Browser not found", $"{session.BrowserName} ({session.BrowserExecutable}) is no longer installed.",
                    hint: $"Edit \"{session.Name}\" with the pencil button and choose another browser.");
            return;
        }

        var via = connection.NotificationName ?? connection.Name;
        if (DesktopIntegrationService.IsBrowserProfileInUse(session.Id, out _) &&
            (!_browserSessionPorts.TryGetValue(session.Id, out var port) || port != connection.HttpPort))
        {
            // A running Chromium ignores --proxy-server from a second launch and opens the window in its existing
            // process, which still uses the proxy it started with.
            bool reopen = await ConfirmAsync($"\"{session.Name}\" is already open",
                $"That browser window is not using {via}. A running browser keeps the proxy it started with. " +
                $"Close it and reopen it through {via}? Your tabs are restored if the browser is set to continue where you left off.",
                "Close and reopen");
            if (!reopen) return;
            if (!await _desktop.CloseBrowserProfileAsync(session.Id, TimeSpan.FromSeconds(10)))
            {
                await ShowErrorAsync("Browser is still open", $"\"{session.Name}\" did not close.",
                    hint: "Close that browser window yourself, then open the session again.");
                return;
            }
        }

        try
        {
            if (session.BrowserExecutable != browser.Executable)
            {
                session.BrowserExecutable = browser.Executable;
                session.BrowserName = browser.Name;
            }
            StatusMessage = $"{session.Name}: {_desktop.LaunchBrowser(browser, connection.HttpPort, session.Id, BrowserUrl)}";
            _browserSessionPorts[session.Id] = connection.HttpPort;
            session.LastUsedUtc = DateTimeOffset.UtcNow;
            _settings.LastBrowserSessionId = session.Id;
            _settings.PreferredBrowser = browser.Executable;
            SelectedBrowser = browser;
            await SaveAsync();
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Browser could not be opened", $"{browser.Name} could not be started with the proxy settings.", ex);
        }
    }

    [RelayCommand]
    private async Task CopyProxyAsync(ConnectionViewModel? connection)
    {
        if (connection is null || !connection.IsConnected) return;
        if (await AppServices.SetClipboardTextAsync($"{connection.HttpAddress}{Environment.NewLine}{connection.SocksAddress}"))
            StatusMessage = "Proxy addresses copied to the clipboard.";
    }

    private async Task ClearSystemProxyForConnectionAsync(ConnectionViewModel connection)
    {
        if (!connection.IsSystemProxy) return;
        StatusMessage = await _desktop.ClearSystemProxyAsync();
        ClearSystemProxyFlags();
        connection.IsSystemProxy = false;
    }

    private void ClearSystemProxyFlags()
    {
        foreach (var item in Connections) item.IsSystemProxy = false;
        if (Easy.ActiveConnection is { } easy) easy.IsSystemProxy = false;
    }
}
