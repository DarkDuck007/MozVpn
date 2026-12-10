using System;
using System.Threading.Tasks;
using Moz.App.Core.Models;
using Moz.App.Core.Services.Vpn;

namespace Moz.App.Core.Services;

public class DesktopVpnServiceManager : IVpnServiceManager
{
    private readonly IVpnBackend? _backend;

    public bool IsVpnRunning => _backend?.IsRunning ?? false;
    public string? ActiveProfileName { get; private set; }
    public int ActiveSocksPort { get; private set; }
    public string? ActiveServerAddress { get; private set; }
    public string? ActiveRemotePeerIp { get; private set; }
    public VlessOutboundConfig? ActiveVlessOutbound { get; private set; }

    public DesktopVpnServiceManager()
    {
        if (OperatingSystem.IsLinux())
        {
            var linux = new LinuxVpnBackend();
            linux.HelperExitedUnexpectedly += OnHelperExitedUnexpectedly;
            _backend = linux;
        }
        else if (OperatingSystem.IsWindows())
        {
            var windows = new WindowsVpnBackend();
            windows.HelperExitedUnexpectedly += OnHelperExitedUnexpectedly;
            _backend = windows;
        }
    }

    private void OnHelperExitedUnexpectedly(int code)
    {
        string? profile = ActiveProfileName;
        ActiveProfileName = null;
        ActiveSocksPort = 0;
        ActiveServerAddress = null;
        ActiveRemotePeerIp = null;
        ActiveVlessOutbound = null;
        TunnelStoppedUnexpectedly?.Invoke(profile, $"The tunnel helper (sing-box) exited with code {code}.");
    }

    /// <summary>Raised on a worker thread when the tunnel stops without being asked to (profile name, reason).</summary>
    public event Action<string?, string>? TunnelStoppedUnexpectedly;

    public async Task StartVpnAsync(string profileName, int socksPort, string? serverAddress = null, SplitTunnelSettings? splitTunnel = null, string? remotePeerIp = null, VlessOutboundConfig? vlessOutbound = null)
    {
        if (_backend == null)
        {
            throw new PlatformNotSupportedException("No supported VPN backend on this OS.");
        }

        ActiveProfileName = profileName;
        ActiveSocksPort = socksPort;
        ActiveServerAddress = serverAddress;
        ActiveRemotePeerIp = remotePeerIp;
        ActiveVlessOutbound = vlessOutbound;

        try
        {
            await _backend.StartAsync(serverAddress ?? string.Empty, socksPort, splitTunnel, remotePeerIp, vlessOutbound);
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[DesktopVpn] Failed starting VPN tunnel: {ex.Message}");
            ActiveProfileName = null;
            ActiveSocksPort = 0;
            ActiveServerAddress = null;
            ActiveRemotePeerIp = null;
            ActiveVlessOutbound = null;
            throw;
        }
    }

    public async Task RestartIfRunningAsync(SplitTunnelSettings splitTunnel)
    {
        if (!IsVpnRunning || string.IsNullOrEmpty(ActiveProfileName) || ActiveSocksPort <= 0)
            return;

        string profileName = ActiveProfileName;
        int socksPort = ActiveSocksPort;
        string? serverAddress = ActiveServerAddress;
        string? remotePeerIp = ActiveRemotePeerIp;
        VlessOutboundConfig? vlessOutbound = ActiveVlessOutbound;

        await StopVpnAsync();
        await StartVpnAsync(profileName, socksPort, serverAddress, splitTunnel, remotePeerIp, vlessOutbound);
    }

    public void RestartIfRunning(SplitTunnelSettings splitTunnel)
    {
        _ = RestartIfRunningAsync(splitTunnel);
    }

    public void StartVpn(string profileName, int socksPort, string? serverAddress = null, SplitTunnelSettings? splitTunnel = null, string? remotePeerIp = null, VlessOutboundConfig? vlessOutbound = null, int proxySocksInboundPort = 0, int proxyHttpInboundPort = 0)
    {
        _ = StartVpnAsync(profileName, socksPort, serverAddress, splitTunnel, remotePeerIp, vlessOutbound);
    }

    public async Task StopVpnAsync()
    {
        ActiveProfileName = null;
        ActiveSocksPort = 0;
        ActiveServerAddress = null;
        ActiveRemotePeerIp = null;
        ActiveVlessOutbound = null;

        if (_backend != null)
        {
            try
            {
                await _backend.StopAsync();
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[DesktopVpn] Error stopping VPN tunnel: {ex.Message}");
            }
        }
    }

    public void StopVpn()
    {
        ActiveProfileName = null;
        ActiveSocksPort = 0;
        ActiveServerAddress = null;
        ActiveRemotePeerIp = null;
        ActiveVlessOutbound = null;

        if (_backend != null)
        {
            try
            {
                _backend.StopAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[DesktopVpn] Error stopping VPN tunnel: {ex.Message}");
            }
        }
    }

    public void UpdateNotificationStatus(string status)
    {
    }
}
