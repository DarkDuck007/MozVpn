using System;
using System.Linq;
using System.Threading.Tasks;
using MozUtil.Clients;
using MozUtil.Net;

namespace Moz.App.Core.Services;

/// <summary>
/// App-wide connection tuning shared by every <c>ConnectionViewModel</c> (simple-view race candidates included), so the
/// settings page can change live connections and a connection can ask the UI to suggest a setting.
/// </summary>
public static class ConnectionTuning
{
    private static bool _highJitterLink;

    /// <summary>Settings page switch: high-jitter link mode for all connections.</summary>
    public static bool HighJitterLink => _highJitterLink;

    /// <summary>Settings page: which network interfaces connections may use.</summary>
    public static NetworkPathPolicy PathPolicy { get; private set; } = NetworkPathPolicy.Default;

    /// <summary>The device's screen is off: connections only do what keeps them reachable (MozUtil.Clients.Standby).</summary>
    public static bool Standby { get; private set; }

    /// <summary>A live connection's <c>MozManager.CheckAliveAsync</c>, see <see cref="CheckAliveAsync"/>.</summary>
    public static event Func<TimeSpan, TimeSpan, Task<bool>>? AliveChecks;

    /// <summary>Raised on the caller's thread when a setting changes; live connections re-apply it.</summary>
    public static event Action? Changed;

    /// <summary>A connection's pings show sustained high jitter while the mode is off: (connection name, report).</summary>
    public static event Action<string, JitterReport>? HighJitterSuggested;

    public static void SetHighJitterLink(bool value)
    {
        if (_highJitterLink == value) return;
        _highJitterLink = value;
        Changed?.Invoke();
    }

    public static void SetStandby(bool value)
    {
        if (Standby == value) return;
        Standby = value;
        Changed?.Invoke();
    }

    /// <summary>
    /// For a device that has woken up in standby: whether every connection works, after replacing those that do not. One whose
    /// server was heard within <paramref name="heardWithin"/> is left alone.
    /// </summary>
    public static async Task<bool> CheckAliveAsync(TimeSpan timeout, TimeSpan heardWithin)
    {
        if (AliveChecks is not { } checks) return true;
        bool[] alive = await Task.WhenAll(checks.GetInvocationList().Cast<Func<TimeSpan, TimeSpan, Task<bool>>>().Select(c => c(timeout, heardWithin)));
        return alive.All(a => a);
    }

    public static void SetPathPolicy(NetworkPathPolicy value)
    {
        if (PathPolicy.Mode == value.Mode &&
            PathPolicy.AllowMeteredWithUnmetered == value.AllowMeteredWithUnmetered &&
            PathPolicy.Excluded.SetEquals(value.Excluded))
            return;
        PathPolicy = value;
        Changed?.Invoke();
    }

    public static void SuggestHighJitter(string connectionName, JitterReport report) =>
        HighJitterSuggested?.Invoke(connectionName, report);
}
