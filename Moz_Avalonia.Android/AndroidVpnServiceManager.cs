using Android.App;
using Android.Content;
using Moz_Avalonia.Services;

namespace Moz_Avalonia.Android;

public class AndroidVpnServiceManager(Activity activity) : IVpnServiceManager
{
    // A TUN and its SOCKS listener belong to this process. Android backups and
    // in-place updates cannot restore either from a saved "running" flag.
    private sealed record Session(string Id, string ProfileName, int SocksPort);
    private static Session? _session;

    public bool IsVpnRunning => Volatile.Read(ref _session) is not null;
    public string? ActiveProfileName => Volatile.Read(ref _session)?.ProfileName;
    public int ActiveSocksPort => Volatile.Read(ref _session)?.SocksPort ?? 0;

    public void StartVpn(string profileName, int socksPort, string? serverAddress = null)
    {
        if (TryRenameSession(profileName, socksPort)) return;
        if (activity is MainActivity mainActivity)
            mainActivity.StartVpnWithPermission(profileName, socksPort);
    }

    public void StartServiceDirectly(string profileName, int socksPort)
    {
        if (TryRenameSession(profileName, socksPort)) return;

        var session = new Session(Guid.NewGuid().ToString("N"), profileName, socksPort);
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

    private static bool TryRenameSession(string profileName, int socksPort)
    {
        var current = Volatile.Read(ref _session);
        return current is not null && current.SocksPort == socksPort &&
            ReferenceEquals(Interlocked.CompareExchange(ref _session, current with { ProfileName = profileName }, current), current);
    }

    public void UpdateNotificationStatus(string status) => MozVpnService.UpdateNotificationStatus(status);
}
