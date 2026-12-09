using System;
using MozUtil.Clients;

namespace Moz_Avalonia.Services;

/// <summary>
/// App-wide connection tuning shared by every <c>ConnectionViewModel</c> (simple-view race candidates included), so the
/// settings page can change live connections and a connection can ask the UI to suggest a setting.
/// </summary>
public static class ConnectionTuning
{
    private static bool _highJitterLink;

    /// <summary>Settings page switch: high-jitter link mode for all connections.</summary>
    public static bool HighJitterLink => _highJitterLink;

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

    public static void SuggestHighJitter(string connectionName, JitterReport report) =>
        HighJitterSuggested?.Invoke(connectionName, report);
}
