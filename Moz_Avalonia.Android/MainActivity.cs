using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using Android.Util;
using Avalonia.Android;
using Moz.App.Core.Models;
using Moz.App.Core.Services;

namespace Moz_Avalonia.Android;

[Activity(
    Label = "MozVPN",
    Theme = "@style/AvaloniaTheme",
    Icon = "@mipmap/ic_launcher",
    RoundIcon = "@mipmap/ic_launcher_round",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    private int _pendingSocksPort = 64900;
    private string? _pendingProfileName;
    private string? _pendingServerAddress;
    private string? _pendingRemotePeerIp;
    private SplitTunnelSettings? _pendingSplitTunnel;
    private VlessOutboundConfig? _pendingVlessOutbound;
    private int _pendingProxySocksInboundPort;
    private int _pendingProxyHttpInboundPort;
    private long _activityStart;
    private bool _reportedFullyDrawn;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        _activityStart = SystemClock.ElapsedRealtime();
        Moz_Avalonia.App.AndroidStartupProgress += OnStartupProgress;
        // Register the Android implementations of our VPN controller and app discovery with this Activity context
        Moz_Avalonia.App.VpnManager = new AndroidVpnServiceManager(this);
        Moz_Avalonia.App.AppDiscovery = new AndroidAppDiscoveryService(this);

        base.OnCreate(savedInstanceState);

        if (global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.Tiramisu)
        {
            if (CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != global::Android.Content.PM.Permission.Granted)
            {
                OnStartupProgress("notification-permission-requested");
                RequestPermissions(new[] { global::Android.Manifest.Permission.PostNotifications }, 101);
            }
        }

        var intent = VpnService.Prepare(this);
        if (intent != null)
        {
            OnStartupProgress("vpn-permission-requested");
            StartActivityForResult(intent, 99);
        }
    }

    private void OnStartupProgress(string stage)
    {
        Log.Info("MozVpnStartup", $"{stage} {SystemClock.ElapsedRealtime() - _activityStart} ms since Activity.OnCreate");
        if (stage == "profiles-fully-drawn" && !_reportedFullyDrawn)
        {
            _reportedFullyDrawn = true;
            ReportFullyDrawn();
        }
    }

    protected override void OnStart()
    {
        base.OnStart();
        Moz_Avalonia.App.SetUiVisible(true);
    }

    protected override void OnStop()
    {
        // Another app is in front or the screen is off: the graph, counters and animations rest.
        Moz_Avalonia.App.SetUiVisible(false);
        base.OnStop();
    }

    protected override void OnDestroy()
    {
        Moz_Avalonia.App.AndroidStartupProgress -= OnStartupProgress;
        base.OnDestroy();
    }

    public void StartVpnWithPermission(string profileName, int socksPort, string? serverAddress = null, SplitTunnelSettings? splitTunnel = null, string? remotePeerIp = null, VlessOutboundConfig? vlessOutbound = null, int proxySocksInboundPort = 0, int proxyHttpInboundPort = 0)
    {
        var intent = VpnService.Prepare(this);
        if (intent != null)
        {
            _pendingProfileName = profileName;
            _pendingSocksPort = socksPort;
            _pendingServerAddress = serverAddress;
            _pendingRemotePeerIp = remotePeerIp;
            _pendingSplitTunnel = splitTunnel;
            _pendingVlessOutbound = vlessOutbound;
            _pendingProxySocksInboundPort = proxySocksInboundPort;
            _pendingProxyHttpInboundPort = proxyHttpInboundPort;
            StartActivityForResult(intent, 0);
            return;
        }

        // Already has permission, start service directly
        var manager = Moz_Avalonia.App.VpnManager as AndroidVpnServiceManager;
        manager?.StartServiceDirectly(profileName, socksPort, serverAddress, splitTunnel, remotePeerIp, vlessOutbound, proxySocksInboundPort, proxyHttpInboundPort);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == 0 && resultCode == Result.Ok && _pendingProfileName != null)
        {
            var manager = Moz_Avalonia.App.VpnManager as AndroidVpnServiceManager;
            manager?.StartServiceDirectly(_pendingProfileName, _pendingSocksPort, _pendingServerAddress, _pendingSplitTunnel, _pendingRemotePeerIp, _pendingVlessOutbound, _pendingProxySocksInboundPort, _pendingProxyHttpInboundPort);
            _pendingProfileName = null;
            _pendingServerAddress = null;
            _pendingRemotePeerIp = null;
            _pendingSplitTunnel = null;
            _pendingVlessOutbound = null;
            _pendingProxySocksInboundPort = 0;
            _pendingProxyHttpInboundPort = 0;
        }
    }
}
