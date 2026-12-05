using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using Android.Util;
using Avalonia.Android;
using Moz_Avalonia.Services;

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
    private long _activityStart;
    private bool _reportedFullyDrawn;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        _activityStart = SystemClock.ElapsedRealtime();
        Moz_Avalonia.App.AndroidStartupProgress += OnStartupProgress;
        // Register the Android implementation of our VPN controller with this Activity context
        Moz_Avalonia.App.VpnManager = new AndroidVpnServiceManager(this);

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

    protected override void OnDestroy()
    {
        Moz_Avalonia.App.AndroidStartupProgress -= OnStartupProgress;
        base.OnDestroy();
    }

    public void StartVpnWithPermission(string profileName, int socksPort)
    {
        var intent = VpnService.Prepare(this);
        if (intent != null)
        {
            _pendingProfileName = profileName;
            _pendingSocksPort = socksPort;
            StartActivityForResult(intent, 0);
            return;
        }

        // Already has permission, start service directly
        var manager = Moz_Avalonia.App.VpnManager as AndroidVpnServiceManager;
        manager?.StartServiceDirectly(profileName, socksPort);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == 0 && resultCode == Result.Ok && _pendingProfileName != null)
        {
            var manager = Moz_Avalonia.App.VpnManager as AndroidVpnServiceManager;
            manager?.StartServiceDirectly(_pendingProfileName, _pendingSocksPort);
            _pendingProfileName = null;
        }
    }
}
