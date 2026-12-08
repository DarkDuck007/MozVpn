using System;
using System.Threading;
using System.Threading.Tasks;
using Moz_Avalonia.Models;

namespace Moz_Avalonia.Services.Vpn;

public interface IVpnBackend : IAsyncDisposable
{
    bool IsRunning { get; }
    Task StartAsync(string serverAddress, int socksPort, SplitTunnelSettings? splitTunnel = null, string? remotePeerIp = null, VlessOutboundConfig? vlessOutbound = null, CancellationToken cancellationToken = default);
    Task StopAsync();
}
