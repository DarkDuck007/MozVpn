using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using Android.Util;
using Java.Net;
using Libcore;
using Moz.App.Core.Models;
using Moz.App.Core.Services.Vpn;

namespace Moz_Avalonia.Android;

[Service(Name = "com.duckyvpn.mozvpn.MozVpnService", Permission = "android.permission.BIND_VPN_SERVICE", Exported = false, ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeSpecialUse)]
public class MozVpnService : VpnService, IBoxPlatformInterface, INB4AInterface
{
    private static MozVpnService? _instance;
    private static Task _coreWork = Task.CompletedTask;
    private string? _sessionId;
    private SplitTunnelSettings? _activeSplitTunnel;
    private const string ChannelId = "mozvpn_service_channel";
    private const string LogTag = "MozVpnTun";
    private const string TunAddress = "172.19.0.1";
    private const string TunIpv6Address = "fdfe:dcba:9876::1";
    private const string TunDnsAddress = "172.19.0.2";
    private const int NotificationId = 1001;

    private ParcelFileDescriptor? _tunInterface;
    private BoxInstance? _singBoxInstance;
    private readonly StandbyWatcher _standby = new();

    public override void OnCreate()
    {
        base.OnCreate();
        _instance = this;
        _standby.Start(this);
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var sessionId = intent?.GetStringExtra("SESSION_ID");
        var socksPort = intent?.GetIntExtra("SOCKS_PORT", 0) ?? 0;
        if (sessionId is null || socksPort is < 1 or > 65535 || !AndroidVpnServiceManager.IsRequested(sessionId))
        {
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }

        _sessionId = sessionId;
        // Android requires the foreground notification before any blocking startup work.
        CreateNotificationChannel();
        var notification = BuildNotification();
        if (Build.VERSION.SdkInt >= (BuildVersionCodes)34)
        {
            StartForeground(NotificationId, notification, global::Android.Content.PM.ForegroundService.TypeSpecialUse);
        }
        else
        {
            StartForeground(NotificationId, notification);
        }

        QueueCoreWork(() => StartVpn(sessionId, socksPort, startId));
        return StartCommandResult.NotSticky;
    }

    // Calls come from the service lifecycle on Android's main thread. Keep native
    // startup and teardown ordered across service instances without blocking that thread.
    private static void QueueCoreWork(Action operation) =>
        _coreWork = _coreWork.ContinueWith(_ => operation(), TaskScheduler.Default);

    private void CreateNotificationChannel()
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            var channel = new NotificationChannel(
                ChannelId,
                "MozVPN Service",
                NotificationImportance.Low
            )
            {
                Description = "Ongoing VPN device tunnel status"
            };
            var manager = (NotificationManager)GetSystemService(NotificationService)!;
            manager.CreateNotificationChannel(channel);
        }
    }

    // Set by the app before the tunnel starts and on every state change of the connection that owns it.
    private static string _status = "Disconnected";

    private Notification BuildNotification()
    {
        var builder = new Notification.Builder(this, ChannelId)
            .SetContentTitle("MozVPN")
            .SetContentText(Volatile.Read(ref _status))
            .SetSmallIcon(Resource.Drawable.ic_stat_moz)
            .SetOngoing(true)
            .SetCategory(Notification.CategoryService);

        var intent = new Intent(this, typeof(MainActivity));
        var pendingIntent = PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable);
        builder.SetContentIntent(pendingIntent);

        return builder.Build();
    }

    private void StartVpn(string sessionId, int socksPort, int startId)
    {
        if (!AndroidVpnServiceManager.IsRequested(sessionId)) return;
        CloseTunnel();
        try
        {
            var (serverAddress, splitTunnel, remotePeerIp, vlessOutbound, proxySocksInboundPort, proxyHttpInboundPort) = AndroidVpnServiceManager.GetSessionConfig(sessionId);
            _activeSplitTunnel = splitTunnel ?? new SplitTunnelSettings();

            string? serverIp = TryResolveServerIpv4(serverAddress);
            string? systemDns = TryGetUnderlyingDnsIpv4();
            var bypassIps = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(remotePeerIp)) bypassIps.Add(remotePeerIp);
            if (!string.IsNullOrWhiteSpace(serverIp)) bypassIps.Add(serverIp);

            // Use a dedicated cache namespace on upgrade, independent of saved
            // profiles and legacy Libcore files that may have survived an update.
            var runtimePath = Path.Combine(CacheDir!.AbsolutePath, "tun-v1");
            var cachePath = Directory.CreateDirectory(Path.Combine(runtimePath, "cache")).FullName + "/";
            var filesPath = Directory.CreateDirectory(Path.Combine(runtimePath, "assets")).FullName + "/";

            // Initialize Libcore
            Libcore.Libcore.InitCore(
                "mozvpn",
                cachePath,
                filesPath,
                filesPath,
                100,
                true,
                this,
                this,
                new DummyLocalDNSTransport()
            );

            string configJson = SingBoxConfigBuilder.Build(new SingBoxBuildOptions(
                Platform: SingBoxPlatform.Android,
                SocksPort: socksPort,
                ServerIp: serverIp,
                SplitTunnel: _activeSplitTunnel,
                AndroidDirectDnsServer: systemDns,
                BypassIps: bypassIps,
                VlessOutbound: vlessOutbound,
                ProxySocksInboundPort: proxySocksInboundPort,
                ProxyHttpInboundPort: proxyHttpInboundPort));

            _singBoxInstance = Libcore.Libcore.NewSingBoxInstance(configJson, new DummyLocalDNSTransport())
                ?? throw new InvalidOperationException("Libcore returned a null sing-box instance.");
            _singBoxInstance.Start();
            if (!AndroidVpnServiceManager.IsRequested(sessionId))
            {
                CloseTunnel();
                return;
            }
            Log.Info(LogTag, $"sing-box started on SOCKS port {socksPort} (split: {_activeSplitTunnel.GetSummary()}).");
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, $"Could not start sing-box TUN: {ex}");
            CloseTunnel();
            AndroidVpnServiceManager.ForgetSession(sessionId);
            StopSelf(startId);
        }
    }

    private string? TryGetUnderlyingDnsIpv4()
    {
        try
        {
            var cm = GetSystemService(ConnectivityService) as ConnectivityManager;
            var active = cm?.ActiveNetwork;
            var linkProps = active != null ? cm?.GetLinkProperties(active) : null;
            if (linkProps?.DnsServers != null)
            {
                foreach (var dns in linkProps.DnsServers)
                {
                    if (dns is Inet4Address && !string.IsNullOrEmpty(dns.HostAddress))
                        return dns.HostAddress;
                }
            }
        }
        catch { }
        return null;
    }

    private static string? TryResolveServerIpv4(string? serverAddress)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serverAddress)) return null;
            string host = MozUtil.NatUtils.MZRoamProtocol.ExtractHost(serverAddress);
            if (string.IsNullOrWhiteSpace(host)) return null;
            if (IPAddress.TryParse(host, out var ip))
                return ip.AddressFamily == AddressFamily.InterNetwork ? ip.ToString() : null;
            var addrs = Dns.GetHostAddresses(host);
            return Array.Find(addrs, a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private void CloseTunnel()
    {
        try
        {
            _singBoxInstance?.Close();
        }
        catch { }
        _singBoxInstance = null;

        try
        {
            _tunInterface?.Close();
        }
        catch { }
        _tunInterface = null;
    }

    public override void OnDestroy()
    {
        _instance = null;
        _standby.Stop();
        AndroidVpnServiceManager.ForgetSession(_sessionId);
        StopForeground(StopForegroundFlags.Remove);
        QueueCoreWork(CloseTunnel);
        base.OnDestroy();
    }

    /// <summary>
    /// Tears the tunnel down from inside the service. Context.StopService alone is not enough: Android keeps a
    /// VpnService bound while its TUN is established, so OnDestroy never runs and the dead TUN keeps capturing
    /// all traffic (no internet after "disconnect"). Closing the TUN releases that binding.
    /// </summary>
    /// <returns>False when no service instance is running in this process.</returns>
    public static bool RequestStop()
    {
        var service = _instance;
        if (service is null) return false;
        new Handler(Looper.MainLooper!).Post(service.StopTunnel);
        return true;
    }

    private void StopTunnel()
    {
        AndroidVpnServiceManager.ForgetSession(_sessionId);
        QueueCoreWork(CloseTunnel);
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
        Log.Info(LogTag, "Tunnel stop requested; closing TUN.");
    }

    public static void UpdateNotificationStatus(string status)
    {
        Volatile.Write(ref _status, status);
        _instance?.RefreshNotification();
    }

    private void RefreshNotification()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.Notify(NotificationId, BuildNotification());
    }

    // --- IBoxPlatformInterface implementation ---

    public void AutoDetectInterfaceControl(int fd)
    {
        Protect(fd);
    }

    public int FindConnectionOwner(int proto, string? srcIp, int srcPort, string? destIp, int destPort)
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.Q) return -1;
        try
        {
            var cm = GetSystemService(ConnectivityService) as ConnectivityManager;
            if (cm is null || string.IsNullOrEmpty(srcIp) || string.IsNullOrEmpty(destIp))
                return -1;

            var local = new InetSocketAddress(InetAddress.GetByName(srcIp), srcPort);
            var remote = new InetSocketAddress(InetAddress.GetByName(destIp), destPort);
            return cm.GetConnectionOwnerUid(proto, local, remote);
        }
        catch
        {
            return -1;
        }
    }

    public long OpenTun(string? singTunOptionsJson, string? tunPlatformOptionsJson)
    {
        var split = _activeSplitTunnel ?? new SplitTunnelSettings();

        var builder = new Builder(this);
        builder.SetSession("MozVPN");
        builder.AddAddress(TunAddress, 30);
        builder.AddRoute("0.0.0.0", 0);

        // Always capture all IPv6 into TUN so IPv6 cannot leak around the VPN via the physical interface.
        builder.AddAddress(TunIpv6Address, 126);
        builder.AddRoute("::", 0);

        builder.AddDnsServer(TunDnsAddress);

        string selfPkg = PackageName!;
        if (SingBoxConfigBuilder.ShouldUseAndroidAllowedApps(split))
        {
            // Include mode with apps only: kernel-level allow list (zero TUN overhead for non-selected apps).
            int added = 0;
            foreach (var app in split.GetActiveAppsForCurrentPlatform())
            {
                string pkg = app.Identifier.Trim();
                if (string.IsNullOrEmpty(pkg) || string.Equals(pkg, selfPkg, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    builder.AddAllowedApplication(pkg);
                    added++;
                }
                catch (PackageManager.NameNotFoundException)
                {
                    Log.Warn(LogTag, $"Skipping uninstalled allowed package: {pkg}");
                }
            }
            if (added == 0)
            {
                builder.AddDisallowedApplication(selfPkg);
            }
        }
        else
        {
            // Always disallow MozVPN itself to prevent routing loops.
            builder.AddDisallowedApplication(selfPkg);

            split.MigrateLegacyMode();
            if (split.Enabled && split.AppMode == SplitTunnelMode.Exclude)
            {
                foreach (var app in split.GetActiveAppsForCurrentPlatform())
                {
                    string pkg = app.Identifier.Trim();
                    if (string.IsNullOrEmpty(pkg) || string.Equals(pkg, selfPkg, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        builder.AddDisallowedApplication(pkg);
                    }
                    catch (PackageManager.NameNotFoundException)
                    {
                        Log.Warn(LogTag, $"Skipping uninstalled disallowed package: {pkg}");
                    }
                }
            }
        }

        _tunInterface = builder.Establish()
            ?? throw new InvalidOperationException("Android did not establish the TUN interface.");
        return _tunInterface.Fd;
    }

    public string PackageNameByUid(int uid)
    {
        try
        {
            var packages = PackageManager?.GetPackagesForUid(uid);
            return packages is { Length: > 0 } ? packages[0] : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public int UidByPackageName(string? pkg)
    {
        if (string.IsNullOrWhiteSpace(pkg)) return -1;
        try
        {
            return PackageManager?.GetPackageUid(pkg, 0) ?? -1;
        }
        catch
        {
            return -1;
        }
    }

    public bool UseProcFS() => false;
    public string WifiState() => "";

    // --- INB4AInterface implementation ---

    public bool UseOfficialAssets() => true;
    public void Selector_OnProxySelected(string? selectorTag, string? tag) { }
}

public class DummyLocalDNSTransport : Java.Lang.Object, ILocalDNSTransport
{
    public void Exchange(ExchangeContext? ctx, byte[]? message)
    {
    }

    public void Lookup(ExchangeContext? ctx, string? network, string? domain)
    {
    }

    public long NetworkHandle() => 0;

    public bool Raw() => false;
}
