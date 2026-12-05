using System;
using System.IO;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Util;
using Libcore;

namespace Moz_Avalonia.Android;

[Service(Name = "com.duckyvpn.mozvpn.MozVpnService", Permission = "android.permission.BIND_VPN_SERVICE", Exported = false, ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeSpecialUse)]
public class MozVpnService : VpnService, IBoxPlatformInterface, INB4AInterface
{
    private static MozVpnService? _instance;
    private static Task _coreWork = Task.CompletedTask;
    private string? _sessionId;
    private const string ChannelId = "mozvpn_service_channel";
    private const string LogTag = "MozVpnTun";
    private const string TunAddress = "172.19.0.1";
    private const string TunDnsAddress = "172.19.0.2";
    private const int NotificationId = 1001;

    private ParcelFileDescriptor? _tunInterface;
    private BoxInstance? _singBoxInstance;

    public override void OnCreate()
    {
        base.OnCreate();
        _instance = this;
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

            // The Moz server's built-in SOCKS exit supports TCP CONNECT. Intercept
            // Android's DNS queries and resolve them over HTTPS through that exit.
            string configJson = $$"""
            {
              "log": {
                "level": "info"
              },
              "dns": {
                "servers": [
                  {
                    "type": "https",
                    "tag": "tunnel-dns",
                    "server": "8.8.8.8",
                    "tls": { "server_name": "dns.google" },
                    "detour": "proxy"
                  }
                ],
                "final": "tunnel-dns"
              },
              "inbounds": [
                {
                  "type": "tun",
                  "tag": "tun-in",
                  "stack": "gvisor",
                  "auto_route": true,
                  "strict_route": true,
                  "address": ["{{TunAddress}}/30"]
                }
              ],
              "outbounds": [
                {
                  "type": "socks",
                  "tag": "proxy",
                  "server": "127.0.0.1",
                  "server_port": {{socksPort}}
                }
              ],
              "route": {
                "rules": [
                  {
                    "inbound": "tun-in",
                    "port": 53,
                    "action": "hijack-dns"
                  }
                ],
                "final": "proxy"
              }
            }
            """;

            _singBoxInstance = Libcore.Libcore.NewSingBoxInstance(configJson, new DummyLocalDNSTransport());
            _singBoxInstance.Start();
            if (!AndroidVpnServiceManager.IsRequested(sessionId))
            {
                CloseTunnel();
                return;
            }
            Log.Info(LogTag, $"sing-box started with tunneled DNS on SOCKS port {socksPort}.");
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, $"Could not start sing-box TUN: {ex}");
            CloseTunnel();
            AndroidVpnServiceManager.ForgetSession(sessionId);
            StopSelf(startId);
        }
    }

    private void CloseTunnel()
    {
        try
        {
            _singBoxInstance?.Close();
        }
        catch {}
        _singBoxInstance = null;
        
        try
        {
            _tunInterface?.Close();
        }
        catch {}
        _tunInterface = null;
    }

    public override void OnDestroy()
    {
        _instance = null;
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

    public int FindConnectionOwner(int proto, string? srcIp, int srcPort, string? destIp, int destPort) => 0;

    public long OpenTun(string? singTunOptionsJson, string? tunPlatformOptionsJson)
    {
        var builder = new Builder(this);
        builder.SetSession("MozVPN");
        builder.AddAddress(TunAddress, 30);
        builder.AddRoute("0.0.0.0", 0);
        builder.AddDnsServer(TunDnsAddress);

        // Prevent loopback routing of this app's own sockets
        builder.AddDisallowedApplication(PackageName!);

        _tunInterface = builder.Establish()
            ?? throw new InvalidOperationException("Android did not establish the TUN interface.");
        return _tunInterface.Fd;
    }

    public string PackageNameByUid(int uid) => "android";
    public int UidByPackageName(string? pkg) => 0;
    public bool UseProcFS() => false;
    public string WifiState() => "";

    // --- INB4AInterface implementation ---

    public bool UseOfficialAssets() => true;
    public void Selector_OnProxySelected(string? selectorTag, string? tag) {}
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
