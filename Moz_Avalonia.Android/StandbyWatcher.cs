using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Util;
using Moz.App.Core.Services;

namespace Moz_Avalonia.Android;

/// <summary>
/// While the VPN runs: tells the connections when the screen goes off, so that they let the phone sleep
/// (see MozUtil.Clients.Standby), and checks on them now and then. A sleeping phone only notices what arrives, never that
/// nothing arrives any more, so without the check a lost connection would mean no notifications until the screen comes on.
/// </summary>
internal sealed class StandbyWatcher : BroadcastReceiver
{
    private const string LogTag = "MozVpnStandby";
    private const string CheckAction = "com.duckyvpn.mozvpn.STANDBY_CHECK";
    /// <summary>Android lets an app wake up about every 9 minutes in Doze at the most.</summary>
    private const long CheckIntervalMs = 15 * 60 * 1000;
    /// <summary>A receiver has to be done within a minute, or Android takes the app for hung.</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(25);
    /// <summary>In standby the server is heard at least every 3 minutes.</summary>
    private static readonly TimeSpan HeardRecently = TimeSpan.FromMinutes(4);

    private Context? _context;

    public void Start(Context context)
    {
        if (_context is not null) return;
        _context = context;
        try
        {
            var filter = new IntentFilter();
            filter.AddAction(Intent.ActionScreenOff);
            filter.AddAction(Intent.ActionScreenOn);
            filter.AddAction(CheckAction);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                context.RegisterReceiver(this, filter, ReceiverFlags.NotExported);
            else
                context.RegisterReceiver(this, filter);
            bool screenOn = (context.GetSystemService(Context.PowerService) as PowerManager)?.IsInteractive != false;
            Apply(screenOff: !screenOn);
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Cannot watch the screen: {ex.Message}");
            _context = null;
        }
    }

    public void Stop()
    {
        if (_context is not { } context) return;
        Apply(screenOff: false);
        _context = null;
        try { context.UnregisterReceiver(this); }
        catch (Java.Lang.IllegalArgumentException) { } // Android has done so already
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        switch (intent?.Action)
        {
            case Intent.ActionScreenOff:
                Apply(screenOff: true);
                break;
            case Intent.ActionScreenOn:
                Apply(screenOff: false);
                break;
            case CheckAction when _context is not null && ConnectionTuning.Standby:
                // The phone stays awake until Finish.
                if (GoAsync() is { } pending)
                    _ = CheckAsync(pending);
                break;
        }
    }

    private void Apply(bool screenOff)
    {
        ConnectionTuning.SetStandby(screenOff);
        if (screenOff) ScheduleCheck();
        else CancelCheck();
    }

    private async Task CheckAsync(PendingResult pending)
    {
        try
        {
            if (!await Task.Run(() => ConnectionTuning.CheckAliveAsync(CheckTimeout, HeardRecently)))
                Log.Info(LogTag, "No connection to the server at the moment.");
        }
        catch (Exception ex)
        {
            Log.Warn(LogTag, $"Standby check failed: {ex.Message}");
        }
        finally
        {
            if (_context is not null && ConnectionTuning.Standby) ScheduleCheck();
            pending.Finish();
        }
    }

    // Not an exact alarm: that needs a permission, and this may well wait for the next time the phone is awake anyway.
    private void ScheduleCheck()
    {
        if (_context is { } context && AlarmIntent(context) is { } check)
            (context.GetSystemService(Context.AlarmService) as AlarmManager)?.SetAndAllowWhileIdle(AlarmType.ElapsedRealtimeWakeup,
                SystemClock.ElapsedRealtime() + CheckIntervalMs, check);
    }

    private void CancelCheck()
    {
        if (_context is { } context && AlarmIntent(context) is { } check)
            (context.GetSystemService(Context.AlarmService) as AlarmManager)?.Cancel(check);
    }

    private static PendingIntent? AlarmIntent(Context context) =>
        PendingIntent.GetBroadcast(context, 0, new Intent(CheckAction).SetPackage(context.PackageName),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
}
