using Android.App;
using Android.Content;
using Moz_Avalonia.Models;
using Moz_Avalonia.Services;

namespace Moz_Avalonia.Android;

public class AndroidVpnServiceManager(Activity activity) : IVpnServiceManager
{
    // A TUN and its SOCKS listener belong to this process. Android backups and
    // in-place updates cannot restore either from a saved "running" flag.
    private sealed record Session(
        string Id,
        string ProfileName,
        int SocksPort,
        string? ServerAddress,
        SplitTunnelSettings? SplitTunnel,
        string? RemotePeerIp,
        VlessOutboundConfig? VlessOutbound = null,
        int ProxySocksInboundPort = 0,
        int ProxyHttpInboundPort = 0);

    private static Session? _session;

    public bool IsVpnRunning => Volatile.Read(ref _session) is not null;
    public string? ActiveProfileName => Volatile.Read(ref _session)?.ProfileName;
    public int ActiveSocksPort => Volatile.Read(ref _session)?.SocksPort ?? 0;
    public string? ActiveServerAddress => Volatile.Read(ref _session)?.ServerAddress;

    public void StartVpn(string profileName, int socksPort, string? serverAddress = null, SplitTunnelSettings? splitTunnel = null, string? remotePeerIp = null, VlessOutboundConfig? vlessOutbound = null, int proxySocksInboundPort = 0, int proxyHttpInboundPort = 0)
    {
        if (TryRenameSession(profileName, socksPort, serverAddress, remotePeerIp, vlessOutbound, proxySocksInboundPort, proxyHttpInboundPort)) return;
        if (activity is MainActivity mainActivity)
            mainActivity.StartVpnWithPermission(profileName, socksPort, serverAddress, splitTunnel?.Clone(), remotePeerIp, vlessOutbound, proxySocksInboundPort, proxyHttpInboundPort);
    }

    public Task RestartIfRunningAsync(SplitTunnelSettings splitTunnel)
    {
        var current = Volatile.Read(ref _session);
        if (current is null) return Task.CompletedTask;
        StartServiceDirectly(current.ProfileName, current.SocksPort, current.ServerAddress, splitTunnel.Clone(), current.RemotePeerIp, current.VlessOutbound, current.ProxySocksInboundPort, current.ProxyHttpInboundPort, forceRestart: true);
        return Task.CompletedTask;
    }

    public void StartServiceDirectly(
        string profileName,
        int socksPort,
        string? serverAddress = null,
        SplitTunnelSettings? splitTunnel = null,
        string? remotePeerIp = null,
        VlessOutboundConfig? vlessOutbound = null,
        int proxySocksInboundPort = 0,
        int proxyHttpInboundPort = 0,
        bool forceRestart = false)
    {
        if (!forceRestart && TryRenameSession(profileName, socksPort, serverAddress, remotePeerIp, vlessOutbound, proxySocksInboundPort, proxyHttpInboundPort)) return;

        var session = new Session(Guid.NewGuid().ToString("N"), profileName, socksPort, serverAddress, splitTunnel?.Clone(), remotePeerIp, vlessOutbound, proxySocksInboundPort, proxyHttpInboundPort);
        var intent = new Intent(activity, typeof(MozVpnService));
        intent.PutExtra("SESSION_ID", session.Id);
        intent.PutExtra("SOCKS_PORT", socksPort);
        var previous = Interlocked.Exchange(ref _session, session);
        try
        {
            activity.StartForegroundService(intent);
        }
        catch
        {
            Interlocked.CompareExchange(ref _session, previous, session);
            throw;
        }
    }

    public void StopVpn()
    {
        Interlocked.Exchange(ref _session, null);
        // The running service must close its own TUN; StopService cannot destroy a bound VpnService.
        if (!MozVpnService.RequestStop())
            activity.StopService(new Intent(activity, typeof(MozVpnService)));
    }

    internal static bool IsRequested(string sessionId) => Volatile.Read(ref _session)?.Id == sessionId;

    internal static (string? ServerAddress, SplitTunnelSettings? SplitTunnel, string? RemotePeerIp, VlessOutboundConfig? VlessOutbound, int ProxySocksInboundPort, int ProxyHttpInboundPort) GetSessionConfig(string sessionId)
    {
        var current = Volatile.Read(ref _session);
        return current is not null && current.Id == sessionId
            ? (current.ServerAddress, current.SplitTunnel, current.RemotePeerIp, current.VlessOutbound, current.ProxySocksInboundPort, current.ProxyHttpInboundPort)
            : (null, null, null, null, 0, 0);
    }

    internal static void ForgetSession(string? sessionId)
    {
        var current = Volatile.Read(ref _session);
        while (current is not null && current.Id == sessionId)
        {
            var previous = Interlocked.CompareExchange(ref _session, null, current);
            if (ReferenceEquals(previous, current)) return;
            current = previous;
        }
    }

    private static bool TryRenameSession(
        string profileName,
        int socksPort,
        string? serverAddress,
        string? remotePeerIp,
        VlessOutboundConfig? vlessOutbound,
        int proxySocksInboundPort,
        int proxyHttpInboundPort)
    {
        var current = Volatile.Read(ref _session);
        return current is not null &&
            current.SocksPort == socksPort &&
            string.Equals(current.ServerAddress, serverAddress, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.RemotePeerIp, remotePeerIp, StringComparison.OrdinalIgnoreCase) &&
            Equals(current.VlessOutbound, vlessOutbound) &&
            current.ProxySocksInboundPort == proxySocksInboundPort &&
            current.ProxyHttpInboundPort == proxyHttpInboundPort &&
            ReferenceEquals(Interlocked.CompareExchange(ref _session, current with { ProfileName = profileName }, current), current);
    }

    public void UpdateNotificationStatus(string status) => MozVpnService.UpdateNotificationStatus(status);
}
