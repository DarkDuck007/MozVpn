using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Android.Content;
using Android.Net;
using Android.Util;
using Moz.App.Core.Hosting;
using MozUtil;
using MozUtil.Net;

namespace Moz_Avalonia.Android;

/// <summary>
/// Android multi-interface implementation backed by <see cref="ConnectivityManager"/> and NDK
/// <c>android_setsocknetwork</c>. Keeps a live map of physical internet networks, tracks the system default
/// network and third-party VPNs, and requests cellular alongside Wi-Fi only while <see cref="NetworkPathDemand"/> is held.
/// </summary>
internal sealed class AndroidNetworkPathPlatform : INetworkPathPlatform
{
    private const string LogTag = "MozVpnNet";

    private sealed class TrackedNetwork(Network network)
    {
        public Network Network { get; } = network;
        public NetworkCapabilities? Capabilities { get; set; }
        public LinkProperties? LinkProperties { get; set; }
    }

    private readonly ConnectivityManager? _cm;
    private readonly object _lock = new();
    private readonly object _demandLock = new();
    private readonly Dictionary<long, TrackedNetwork> _networks = new();
    private readonly HashSet<long> _vpnHandles = new();
    private long _defaultPhysicalHandle;
    private ConnectivityManager.NetworkCallback? _cellularCallback;

    // Keep strong references to registered callbacks for the lifetime of the process.
    private readonly ConnectivityManager.NetworkCallback? _allNetworksCallback;
    private readonly ConnectivityManager.NetworkCallback? _defaultCallback;
    private readonly ConnectivityManager.NetworkCallback? _vpnCallback;

    public AndroidNetworkPathPlatform(Context context)
    {
        _cm = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        if (_cm is null)
        {
            Log.Warn(LogTag, "ConnectivityManager unavailable; multi-interface disabled.");
            return;
        }

        try
        {
            _allNetworksCallback = new PhysicalNetworkCallback(this);
            var physicalRequest = new NetworkRequest.Builder()
                .AddCapability(NetCapability.Internet)!
                .AddCapability(NetCapability.NotVpn)!
                .Build()!;
            _cm.RegisterNetworkCallback(physicalRequest, _allNetworksCallback);
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Could not register physical network callback: {ex.Message}");
            _allNetworksCallback = null;
        }

        try
        {
            _defaultCallback = new DefaultNetworkCallback(this);
            _cm.RegisterDefaultNetworkCallback(_defaultCallback);
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Could not register default network callback: {ex.Message}");
            _defaultCallback = null;
        }

        try
        {
            _vpnCallback = new VpnNetworkCallback(this);
            var vpnRequest = new NetworkRequest.Builder()
                .RemoveCapability(NetCapability.NotVpn)!
                .AddTransportType(TransportType.Vpn)!
                .Build()!;
            _cm.RegisterNetworkCallback(vpnRequest, _vpnCallback);
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Could not register VPN watcher callback: {ex.Message}");
            _vpnCallback = null;
        }
    }

    public bool ReportsChanges => _allNetworksCallback is not null && _defaultCallback is not null;

    public bool IsBindingSupported => _cm is not null && _allNetworksCallback is not null;

    public bool IsThirdPartyVpnActive
    {
        get
        {
            if (AppServices.VpnManager?.IsVpnRunning == true)
                return false;
            lock (_lock)
                return _vpnHandles.Count > 0;
        }
    }

    public IReadOnlyList<NetworkPath> Scan()
    {
        var result = new List<NetworkPath>();
        lock (_lock)
        {
            foreach (var (handle, entry) in _networks)
            {
                var caps = entry.Capabilities;
                var lp = entry.LinkProperties;
                if (caps is null || lp is null)
                    continue;
                if (caps.HasTransport(TransportType.Vpn))
                    continue;
                string? name = lp.InterfaceName;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                IPAddress? v4 = null, v6 = null;
                bool default4 = false, default6 = false;
                ExtractAddressesAndRoutes(lp, ref v4, ref v6, ref default4, ref default6);

                var kind = Classify(caps);
                bool metered = !caps.HasCapability(NetCapability.NotMetered);
                int metric = handle == _defaultPhysicalHandle ? 0 : TransportMetric(kind);

                result.Add(new NetworkPath
                {
                    Name = name,
                    Description = name,
                    Kind = kind,
                    Address4 = v4,
                    Address6 = v6,
                    HasDefaultRoute4 = default4,
                    HasDefaultRoute6 = default6,
                    Metric = metric,
                    IsMetered = metered,
                    PlatformHandle = handle
                });
            }
        }
        return result;
    }

    public void Bind(Socket socket, NetworkPath path)
    {
        if (path.PlatformHandle == 0)
            throw new SocketException((int)SocketError.NetworkUnreachable);

        bool addedRef = false;
        var safeHandle = socket.SafeHandle;
        try
        {
            safeHandle.DangerousAddRef(ref addedRef);
            int fd = (int)safeHandle.DangerousGetHandle();
            int rc = AndroidSetSockNetwork(path.PlatformHandle, fd);
            if (rc != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                throw new SocketException(errno != 0 ? errno : (int)SocketError.NetworkUnreachable);
            }
        }
        finally
        {
            if (addedRef)
                safeHandle.DangerousRelease();
        }
    }

    public IPAddress[] ResolveHost(string host, NetworkPath path)
    {
        Network? network = null;
        if (path.PlatformHandle != 0)
        {
            lock (_lock)
            {
                if (_networks.TryGetValue(path.PlatformHandle, out var tracked))
                    network = tracked.Network;
            }
        }

        if (network is not null)
        {
            try
            {
                Java.Net.InetAddress[]? resolved = network.GetAllByName(host);
                if (resolved is { Length: > 0 })
                {
                    var list = new List<IPAddress>(resolved.Length);
                    foreach (var inet in resolved)
                    {
                        byte[]? bytes = inet.GetAddress();
                        if (bytes is { Length: 4 or 16 })
                            list.Add(new IPAddress(bytes));
                    }
                    if (list.Count > 0)
                        return list.ToArray();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"[Net] Android per-network DNS for {host} on {path.Name} failed: {ex.Message}");
            }
        }

        return Dns.GetHostAddresses(host);
    }

    public IPAddress? FindSourceAddress(IPAddress server)
    {
        lock (_lock)
        {
            if (_defaultPhysicalHandle == 0 || !_networks.TryGetValue(_defaultPhysicalHandle, out var tracked) || tracked.LinkProperties is null)
                return null;

            IPAddress? v4 = null, v6 = null;
            bool d4 = false, d6 = false;
            ExtractAddressesAndRoutes(tracked.LinkProperties, ref v4, ref v6, ref d4, ref d6);
            return server.AddressFamily == AddressFamily.InterNetworkV6 ? (v6 ?? v4) : (v4 ?? v6);
        }
    }

    public void SetSecondaryNetworkDemand(bool active)
    {
        if (_cm is null)
            return;

        lock (_demandLock)
        {
            if (active)
            {
                if (_cellularCallback is not null)
                    return;
                try
                {
                    var request = new NetworkRequest.Builder()
                        .AddTransportType(TransportType.Cellular)!
                        .AddCapability(NetCapability.Internet)!
                        .Build()!;
                    var callback = new CellularDemandCallback(this);
                    _cm.RequestNetwork(request, callback);
                    _cellularCallback = callback;
                    Log.Info(LogTag, "Requested cellular network for multi-interface use.");
                }
                catch (Exception ex)
                {
                    Log.Warn(LogTag, $"Could not request cellular network: {ex.Message}");
                }
            }
            else
            {
                if (_cellularCallback is null)
                    return;
                try
                {
                    _cm.UnregisterNetworkCallback(_cellularCallback);
                    Log.Info(LogTag, "Released cellular network request.");
                }
                catch (Exception ex)
                {
                    Log.Warn(LogTag, $"Could not release cellular network request: {ex.Message}");
                }
                finally
                {
                    _cellularCallback = null;
                }
            }
        }
    }

    private void OnPhysicalAvailable(Network network)
    {
        long handle = network.NetworkHandle;
        NetworkCapabilities? caps = null;
        LinkProperties? lp = null;
        try
        {
            caps = _cm?.GetNetworkCapabilities(network);
            lp = _cm?.GetLinkProperties(network);
        }
        catch { }

        lock (_lock)
        {
            if (!_networks.TryGetValue(handle, out var entry))
            {
                entry = new TrackedNetwork(network);
                _networks[handle] = entry;
            }
            if (caps is not null) entry.Capabilities = caps;
            if (lp is not null) entry.LinkProperties = lp;
        }
        NetworkPathMonitor.Shared.Invalidate();
    }

    private void OnPhysicalCapabilitiesChanged(Network network, NetworkCapabilities caps)
    {
        long handle = network.NetworkHandle;
        lock (_lock)
        {
            if (!_networks.TryGetValue(handle, out var entry))
            {
                entry = new TrackedNetwork(network);
                _networks[handle] = entry;
            }
            entry.Capabilities = caps;
        }
        NetworkPathMonitor.Shared.Invalidate();
    }

    private void OnPhysicalLinkPropertiesChanged(Network network, LinkProperties lp)
    {
        long handle = network.NetworkHandle;
        lock (_lock)
        {
            if (!_networks.TryGetValue(handle, out var entry))
            {
                entry = new TrackedNetwork(network);
                _networks[handle] = entry;
            }
            entry.LinkProperties = lp;
        }
        NetworkPathMonitor.Shared.Invalidate();
    }

    private void OnPhysicalLost(Network network)
    {
        long handle = network.NetworkHandle;
        lock (_lock)
        {
            _networks.Remove(handle);
            if (_defaultPhysicalHandle == handle)
                _defaultPhysicalHandle = 0;
        }
        NetworkPathMonitor.Shared.Invalidate();
    }

    private void OnDefaultChanged(Network? network)
    {
        long handle = 0;
        if (network is not null)
        {
            try
            {
                var caps = _cm?.GetNetworkCapabilities(network);
                if (caps is null || !caps.HasTransport(TransportType.Vpn))
                    handle = network.NetworkHandle;
            }
            catch
            {
                handle = network.NetworkHandle;
            }
        }

        lock (_lock)
            _defaultPhysicalHandle = handle;
        NetworkPathMonitor.Shared.Invalidate();
    }

    private void OnVpnAvailable(Network network)
    {
        lock (_lock)
            _vpnHandles.Add(network.NetworkHandle);
        NetworkPathMonitor.Shared.Invalidate();
    }

    private void OnVpnLost(Network network)
    {
        lock (_lock)
            _vpnHandles.Remove(network.NetworkHandle);
        NetworkPathMonitor.Shared.Invalidate();
    }

    private static void ExtractAddressesAndRoutes(LinkProperties lp, ref IPAddress? v4, ref IPAddress? v6, ref bool default4, ref bool default6)
    {
        if (lp.LinkAddresses is { } linkAddresses)
        {
            foreach (var la in linkAddresses)
            {
                byte[]? bytes = la.Address?.GetAddress();
                if (bytes is null)
                    continue;
                if (bytes.Length == 4)
                {
                    if (v4 is null && !(bytes[0] == 169 && bytes[1] == 254))
                        v4 = new IPAddress(bytes);
                }
                else if (bytes.Length == 16 && v6 is null)
                {
                    var addr = new IPAddress(bytes);
                    if (!addr.IsIPv6LinkLocal && !addr.IsIPv6SiteLocal && !addr.IsIPv6Multicast)
                        v6 = addr;
                }
            }
        }

        if (lp.Routes is { } routes)
        {
            foreach (var route in routes)
            {
                if (!route.IsDefaultRoute)
                    continue;
                byte[]? destBytes = route.Destination?.Address?.GetAddress();
                if (destBytes is { Length: 4 })
                    default4 = true;
                else if (destBytes is { Length: 16 })
                    default6 = true;
            }
        }

        // On IPv6-only cellular carriers with NAT64/464XLAT, Android synthesizes IPv4 reachability via Nat64Prefix.
        if (!default4 && OperatingSystem.IsAndroidVersionAtLeast(30) && lp.Nat64Prefix is not null)
        {
            default4 = true;
            v4 ??= IPAddress.Any;
        }
    }

    private static NetworkPathKind Classify(NetworkCapabilities caps)
    {
        if (caps.HasTransport(TransportType.Vpn))
            return NetworkPathKind.Tunnel;
        if (caps.HasTransport(TransportType.Wifi))
            return NetworkPathKind.WiFi;
        if (caps.HasTransport(TransportType.Cellular))
            return NetworkPathKind.Cellular;
        if (caps.HasTransport(TransportType.Ethernet))
            return NetworkPathKind.Ethernet;
        if (OperatingSystem.IsAndroidVersionAtLeast(31) && caps.HasTransport(TransportType.Usb))
            return NetworkPathKind.UsbTethering;
        return NetworkPathKind.Other;
    }

    private static int TransportMetric(NetworkPathKind kind) => kind switch
    {
        NetworkPathKind.Ethernet => 100,
        NetworkPathKind.WiFi => 200,
        NetworkPathKind.UsbTethering => 250,
        NetworkPathKind.Cellular => 300,
        _ => 400
    };

    [DllImport("libandroid.so", EntryPoint = "android_setsocknetwork", SetLastError = true)]
    private static extern int AndroidSetSockNetwork(long network, int fd);

    private sealed class PhysicalNetworkCallback(AndroidNetworkPathPlatform owner) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => owner.OnPhysicalAvailable(network);
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) => owner.OnPhysicalCapabilitiesChanged(network, networkCapabilities);
        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties) => owner.OnPhysicalLinkPropertiesChanged(network, linkProperties);
        public override void OnLost(Network network) => owner.OnPhysicalLost(network);
    }

    private sealed class CellularDemandCallback(AndroidNetworkPathPlatform owner) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => owner.OnPhysicalAvailable(network);
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) => owner.OnPhysicalCapabilitiesChanged(network, networkCapabilities);
        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties) => owner.OnPhysicalLinkPropertiesChanged(network, linkProperties);
        public override void OnLost(Network network) => owner.OnPhysicalLost(network);
        public override void OnUnavailable() => Log.Info(LogTag, "Requested cellular network is currently unavailable.");
    }

    private sealed class DefaultNetworkCallback(AndroidNetworkPathPlatform owner) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => owner.OnDefaultChanged(network);
        public override void OnLost(Network network) => owner.OnDefaultChanged(null);
    }

    private sealed class VpnNetworkCallback(AndroidNetworkPathPlatform owner) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => owner.OnVpnAvailable(network);
        public override void OnLost(Network network) => owner.OnVpnLost(network);
    }
}
