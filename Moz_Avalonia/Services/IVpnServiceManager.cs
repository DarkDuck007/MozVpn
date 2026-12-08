using System.Threading.Tasks;
using Moz_Avalonia.Models;

namespace Moz_Avalonia.Services;

public interface IVpnServiceManager
{
    bool IsVpnRunning { get; }
    string? ActiveProfileName { get; }
    int ActiveSocksPort { get; }
    string? ActiveServerAddress { get; }
    void StartVpn(string profileName, int socksPort, string? serverAddress = null, SplitTunnelSettings? splitTunnel = null, string? remotePeerIp = null, VlessOutboundConfig? vlessOutbound = null, int proxySocksInboundPort = 0, int proxyHttpInboundPort = 0);
    Task RestartIfRunningAsync(SplitTunnelSettings splitTunnel);
    void StopVpn();
    void UpdateNotificationStatus(string status);
}
