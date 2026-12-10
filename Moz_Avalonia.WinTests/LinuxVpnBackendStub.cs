using System;
using System.Threading;
using System.Threading.Tasks;
using Moz.App.Core.Models;

namespace Moz.App.Core.Services.Vpn;

// DesktopVpnServiceManager references LinuxVpnBackend; the Windows harness never constructs it.
public sealed class LinuxVpnBackend : IVpnBackend
{
#pragma warning disable CS0067 // never raised in the Windows harness
    public event Action<int>? HelperExitedUnexpectedly;
#pragma warning restore CS0067
    public bool IsRunning => false;
    public Task StartAsync(string serverAddress, int socksPort, SplitTunnelSettings? splitTunnel = null, string? remotePeerIp = null,
        VlessOutboundConfig? vlessOutbound = null, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException();
    public Task StopAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
