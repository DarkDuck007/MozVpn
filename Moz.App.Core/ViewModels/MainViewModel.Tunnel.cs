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
    [RelayCommand]
    private async Task ToggleVpnModeAsync(ConnectionViewModel? connection)
    {
        if (connection is null || AppServices.VpnManager is null) return;
        using var work = Easy.ConnectedWork.Begin("Switching the system-wide tunnel");

        // Case 1: Tapping a running profile -> Disconnect only the OS tunnel, keep backend connection alive
        if (AppServices.VpnManager.IsVpnRunning && AppServices.VpnManager.ActiveProfileName == connection.Name)
        {
            StatusMessage = "Stopping TUN tunnel...";
            if (AppServices.VpnManager is Services.DesktopVpnServiceManager desktopVpn)
            {
                await desktopVpn.StopVpnAsync();
            }
            else
            {
                AppServices.VpnManager.StopVpn();
            }
            IsVpnActive = false;
            foreach (var c in Connections) c.RefreshVpnButtonText();
            StatusMessage = "TUN device tunnel stopped.";
            return;
        }

        // Case 2: Connection is not connected to the backend yet -> Prompt user to connect first
        if (!connection.IsConnected)
        {
            await ShowMessageAsync(
                "Not Connected",
                $"You must connect to the Moz server for '{connection.Name}' first before enabling VPN Mode."
            );
            return;
        }

        // Case 3: Switch tunnels with confirmation dialog if another profile's tunnel is active
        if (AppServices.VpnManager.IsVpnRunning && AppServices.VpnManager.ActiveProfileName != connection.Name)
        {
            bool confirm = await ConfirmAsync(
                "Switch VPN Tunnel?",
                $"VPN tunnel is currently active for '{AppServices.VpnManager.ActiveProfileName}'. Do you want to switch the tunnel to '{connection.Name}'?",
                "Switch"
            );

            if (!confirm) return;

            // Stop the previous tunnel
            if (AppServices.VpnManager is Services.DesktopVpnServiceManager desktopVpnSwitch)
            {
                await desktopVpnSwitch.StopVpnAsync();
            }
            else
            {
                AppServices.VpnManager.StopVpn();
            }
            foreach (var c in Connections) c.RefreshVpnButtonText();
        }

        // Start the OS VPN Service (pointing to this connection's SocksPort and server address)
        if (!await EnsureWindowsAdminForTunAsync())
            return;

        StatusMessage = $"Activating TUN Tunnel for {connection.Name}...";
        try
        {
            if (AppServices.VpnManager is Services.DesktopVpnServiceManager desktopVpn)
            {
                await desktopVpn.StartVpnAsync(connection.Name, connection.TunUpstreamPort, connection.ServerAddress, _settings.SplitTunnel, connection.ConnectedRemoteIp, connection.VlessOutbound);
            }
            else
            {
                AppServices.VpnManager.UpdateNotificationStatus(connection.VpnNotificationText(connection.IsConnected));
                AppServices.VpnManager.StartVpn(connection.Name, connection.TunUpstreamPort, connection.ServerAddress, _settings.SplitTunnel, connection.ConnectedRemoteIp, connection.VlessOutbound,
                    connection.IsVoM ? connection.SocksPort : 0, connection.IsVoM ? connection.HttpPort : 0);
            }

            SyncVpnState();
            if (IsVpnActive)
            {
                StatusMessage = $"TUN Tunnel active: {connection.Name}";
            }
            else
            {
                StatusMessage = "TUN tunnel is off.";
                await ShowErrorAsync("VPN tunnel did not start",
                    $"The system-wide tunnel for '{connection.Name}' stopped right after starting.",
                    hint: "Your Moz connection is still up. Try again; if it keeps failing, check the log.");
            }
        }
        catch (Exception ex)
        {
            SyncVpnState();
            StatusMessage = "TUN tunnel is off.";
            var (what, hint) = DescribeTunFailure(ex);
            await ShowErrorAsync("VPN tunnel could not start", what, ex, hint);
        }
    }

    public async Task<bool> EnsureWindowsAdminForTunAsync()
    {
        if (!OperatingSystem.IsWindows())
            return true;

        if (Services.Vpn.WindowsVpnBackend.IsAdministrator())
            return true;

        bool relaunch = await ConfirmAsync(
            "Administrator Rights Required",
            $"TUN mode on Windows requires administrator privileges to create the virtual network adapter.\n\nWould you like to relaunch {AppIdentity.DisplayName} as Administrator?",
            "Relaunch as Admin");

        if (!relaunch)
        {
            StatusMessage = "TUN requires administrator rights on Windows.";
            return false;
        }

        if (Services.Vpn.WindowsVpnBackend.TryRelaunchAsAdministrator(out var error))
        {
            StatusMessage = $"Relaunching {AppIdentity.DisplayName} as Administrator…";
            if (RequestExitAsync is not null)
                await RequestExitAsync();
            return false;
        }

        StatusMessage = "TUN requires administrator rights on Windows.";
        await ShowErrorAsync("Could not restart as administrator",
            error ?? $"{AppIdentity.DisplayName} could not relaunch itself with administrator rights.",
            hint: $"Right-click {AppIdentity.DisplayName} and choose \"Run as administrator\", then turn the tunnel on again.");
        return false;
    }

    private bool _highJitterSuggestionShown;

    /// <summary>A connection's pings show sustained high jitter: offer the mode once per session.</summary>
    private async void OnHighJitterSuggested(string connectionName, MozUtil.Clients.JitterReport report)
    {
        if (_highJitterSuggestionShown || ConnectionTuning.HighJitterLink) return;
        _highJitterSuggestionShown = true;
        try
        {
            NotifyConnectionStatus("Unstable latency detected",
                $"{connectionName}: latency swings by about {report.SpreadMs} ms. High-jitter link mode may help.");
            bool enable = await ConfirmAsync("Unstable latency detected",
                $"The latency of “{connectionName}” keeps swinging by about {report.SpreadMs} ms " +
                $"(typical round trip {report.MedianRttMs} ms). On links like this, High-jitter link mode is usually much faster.\n\n" +
                "Turn it on for all connections now? It applies without reconnecting, and you can turn it off again in " +
                "Settings → Connection settings.",
                "Turn on");
            if (!enable) return;
            _settings.ConnectionTuning.HighJitterLink = true;
            await SaveAsync();
            ConnectionTuning.SetHighJitterLink(true);
            StatusMessage = "High-jitter link mode is on for all connections.";
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[MainViewModel] High-jitter prompt failed: {ex}");
        }
    }

    /// <summary>Plain-language explanation and next step for a TUN start/restart failure.</summary>
    internal static (string What, string Hint) DescribeTunFailure(Exception ex)
    {
        if (ex is Services.Vpn.TunnelStartException known)
            return (known.WhatHappened, known.Hint);

        string msg = ex.Message;
        if (msg.Contains("administrator", StringComparison.OrdinalIgnoreCase))
            return ($"The system-wide tunnel needs administrator rights, and {AppIdentity.DisplayName} is not running as administrator.",
                $"Close {AppIdentity.DisplayName}, then right-click it and choose \"Run as administrator\".");
        if (msg.Contains("Application Control", StringComparison.OrdinalIgnoreCase) || msg.Contains("blocked", StringComparison.OrdinalIgnoreCase))
            return ("Windows blocked the tunnel helper (sing-box.exe) from running.",
                $"Smart App Control or antivirus software is blocking it. Allow {AppIdentity.DisplayName} in your security software, or use a signed {AppIdentity.DisplayName} build.");
        if (ex is TimeoutException)
            return ("The virtual network adapter did not come up in time.",
                "Another VPN, or security software, may be holding the network stack. Try again; if it keeps failing, disconnect other VPNs and check the log.");
        if (msg.Contains("exited with code", StringComparison.OrdinalIgnoreCase))
            return ("The tunnel helper (sing-box) stopped while setting up the tunnel.",
                "The details below show its last output. Another VPN adapter or leftover tunnel can cause this; try again after closing other VPN software.");
        return ("The system-wide tunnel could not be started.",
            "Your Moz connection is still up, and its proxy keeps working. Try turning the tunnel on again; if it keeps failing, check the log.");
    }

    /// <summary>The tunnel died on its own (sing-box crashed, adapter removed): fix the toggles and tell the user.</summary>
    public void OnTunnelStoppedUnexpectedly(string? profileName, string reason)
    {
        UiDispatcher.Post(() =>
        {
            SyncVpnState();
            StatusMessage = "TUN tunnel is off.";
            _ = ShowErrorAsync("VPN tunnel stopped unexpectedly",
                $"The system-wide tunnel{(string.IsNullOrEmpty(profileName) ? "" : $" for '{profileName}'")} stopped on its own, so traffic now goes directly to the internet. {reason}",
                hint: "Your Moz connection may still be up. Turn the tunnel on again; if it keeps stopping, check the log.");
        });
    }

    /// <summary>Re-reads whether the tunnel really runs and updates every toggle and button to match.</summary>
    public void SyncVpnState()
    {
        IsVpnActive = AppServices.VpnManager?.IsVpnRunning ?? false;
        foreach (var c in Connections) c.RefreshVpnButtonText();
        Easy.SyncTunState();
    }
}
