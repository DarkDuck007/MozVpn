using System;
using System.Collections.Generic;

namespace Moz.App.Core.Models;

public sealed class AppSettings
{
    public string ServerAddress { get; set; } = "https://noisy-tree-58ff.topolly84.workers.dev/";
    public string StunServer { get; set; } = "Auto";
    public string HttpProxy { get; set; } = string.Empty;
    public string Transport { get; set; } = "Reliable";
    public int MaxChannels { get; set; } = 32;
    public string RoamSeed { get; set; } = string.Empty;
    public int RoamPortCount { get; set; } = 10;
    public int RoamIntervalSeconds { get; set; } = 10;
    /// <summary>MPRoam stream connection lifetime range (seconds); max 0 = never rotate.</summary>
    public int StreamRotateMinSeconds { get; set; } = 30;
    public int StreamRotateMaxSeconds { get; set; } = 120;
    /// <summary>MPRoam WebSocket route path on the server's HTTP port (empty = none).</summary>
    public string StreamWsPath { get; set; } = "/mproam";
    /// <summary>MPRoam raw TCP route port (0 = none).</summary>
    public int StreamTcpPort { get; set; }
    /// <summary>
    /// MPRoam stream route types to rotate through (MozUtil MPRoamRouteTypes): empty or "default" = the built-in list
    /// (wss, then raw TCP 993/123/554/4381/5004/7070/8554); otherwise type names or raw specs, e.g. "wss tcp=8443".
    /// "up=host" / "down=host" give the server's address for each direction, e.g. "default down=203.0.113.7".
    /// </summary>
    public string StreamRoutes { get; set; } = string.Empty;
    public string VlessUuid { get; set; } = VlessDefaults.DefaultUuid;
    public string VlessPath { get; set; } = VlessDefaults.DefaultWsPath;
    public bool UseHttpProxy { get; set; }
    public bool ForceSymmetric { get; set; }
    public bool AggressivePortScan { get; set; }
    /// <summary>Tune congestion control for links with hundreds of ms of delay jitter (see NetPeer.HighJitterPath).</summary>
    public bool HighJitterLink { get; set; }
    public bool SkipStun { get; set; }
    // Legacy global setting retained only for one-time migration to per-profile startup.
    public bool AutoConnectSavedProfiles { get; set; }
    public bool IsEditorOpen { get; set; } = true;
    public int StunTestBatchSize { get; set; } = 12;
    public int StunTestTimeoutMs { get; set; } = 1800;
    public string PreferredBrowser { get; set; } = string.Empty;
    // Desktop: named, persistent isolated browser profiles, independent of the connection used to open them.
    public List<BrowserSession> BrowserSessions { get; set; } = [];
    public bool BrowserSessionsInitialized { get; set; }
    public string? LastBrowserSessionId { get; set; }
    public List<string> CustomServers { get; set; } = [];
    public List<string> CustomStunServers { get; set; } = [];
    public List<string> CustomHttpProxies { get; set; } = [];
    public List<ConnectionProfile> SavedProfiles { get; set; } = [];
    public List<string> SuccessfulStuns { get; set; } = [];
    // Legacy: the app now always opens in the simple view, so this is no longer read or written.
    public bool? IsSimpleMode { get; set; }
    // Easy mode: null = automatic (fastest-first race), otherwise the EasyServer.Key the user picked.
    public string? EasySelectedServerKey { get; set; }
    // Desktop only: route the whole system through TUN after an easy-mode connect (needs admin rights).
    public bool EasyUseTun { get; set; } = true;
    public Dictionary<string, EasyServerStats> EasyServerStats { get; set; } = new();
    public bool AndroidTunRecoveryNoticeSeen { get; set; }
    public SplitTunnelSettings SplitTunnel { get; set; } = new();
    /// <summary>Settings page "Connection settings": client-side tuning that applies to every connection.</summary>
    public ConnectionTuningSettings ConnectionTuning { get; set; } = new();
    /// <summary>Name of the frontend's visual theme (Moz_Avalonia: "Classic" or "Paper"). The core only stores it.</summary>
    public string Theme { get; set; } = "Classic";

    /// <summary>"Light" or "Dark" within <see cref="Theme"/>; empty means the theme's own default.</summary>
    public string ThemeMode { get; set; } = string.Empty;
}

/// <summary>Client-side connection tuning from the settings page (applies to every connection, simple and advanced).</summary>
public sealed class ConnectionTuningSettings
{
    /// <summary>
    /// High-jitter link mode for all connections (a profile can also turn it on just for itself). On by default: it only
    /// acts while packets really overtake each other.
    /// </summary>
    public bool HighJitterLink { get; set; } = true;

    /// <summary>False in settings written while the mode was off by default; see <see cref="ApplyNewDefaults"/>.</summary>
    public bool HighJitterDefaultApplied { get; set; }

    /// <summary>
    /// Turns the mode on once for settings from before it became the default (their "off" was the default, not a choice).
    /// Turning it off afterwards sticks. Returns whether anything changed.
    /// </summary>
    public bool ApplyNewDefaults()
    {
        if (HighJitterDefaultApplied)
            return false;
        HighJitterDefaultApplied = true;
        HighJitterLink = true;
        return true;
    }

    /// <summary>"All" (use every network interface, also ones that appear later) or "Single" (stay on the first one).</summary>
    public string InterfaceMode { get; set; } = AllInterfaces;
    /// <summary>Names of network interfaces that are never used.</summary>
    public List<string> ExcludedInterfaces { get; set; } = [];
    /// <summary>
    /// Whether metered interfaces (e.g. Android cellular) may be used alongside an unmetered interface (Wi-Fi).
    /// Off by default to avoid unexpected mobile data usage; metered interfaces still connect when no unmetered one exists.
    /// </summary>
    public bool AllowMeteredWithUnmetered { get; set; }

    public const string AllInterfaces = "All";
    public const string SingleInterface = "Single";

    public MozUtil.Net.NetworkPathPolicy BuildPathPolicy() => new(
        InterfaceMode == SingleInterface ? MozUtil.Net.NetworkPathMode.Single : MozUtil.Net.NetworkPathMode.All,
        ExcludedInterfaces ?? [],
        AllowMeteredWithUnmetered);

    public ConnectionTuningSettings Clone() => new()
    {
        HighJitterLink = HighJitterLink,
        HighJitterDefaultApplied = HighJitterDefaultApplied,
        InterfaceMode = InterfaceMode,
        ExcludedInterfaces = [.. ExcludedInterfaces ?? []],
        AllowMeteredWithUnmetered = AllowMeteredWithUnmetered
    };
}

public sealed class ConnectionProfile
{
    public string BrowserProfileId { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Connection";
    public string ServerAddress { get; set; } = string.Empty;
    public string StunServer { get; set; } = "Auto";
    public string HttpProxy { get; set; } = string.Empty;
    public string Transport { get; set; } = "Reliable";
    public int MaxChannels { get; set; } = 32;
    public string RoamSeed { get; set; } = string.Empty;
    public int RoamPortCount { get; set; } = 10;
    public int RoamIntervalSeconds { get; set; } = 10;
    /// <summary>MPRoam stream connection lifetime range (seconds); max 0 = never rotate.</summary>
    public int StreamRotateMinSeconds { get; set; } = 30;
    public int StreamRotateMaxSeconds { get; set; } = 120;
    /// <summary>MPRoam WebSocket route path on the server's HTTP port (empty = none).</summary>
    public string StreamWsPath { get; set; } = "/mproam";
    /// <summary>MPRoam raw TCP route port (0 = none).</summary>
    public int StreamTcpPort { get; set; }
    /// <summary>
    /// MPRoam stream route types to rotate through (MozUtil MPRoamRouteTypes): empty or "default" = the built-in list
    /// (wss, then raw TCP 993/123/554/4381/5004/7070/8554); otherwise type names or raw specs, e.g. "wss tcp=8443".
    /// </summary>
    public string StreamRoutes { get; set; } = string.Empty;
    public string VlessUuid { get; set; } = string.Empty;
    public string VlessPath { get; set; } = string.Empty;
    public bool UseHttpProxy { get; set; }
    public bool ForceSymmetric { get; set; }
    public bool AggressivePortScan { get; set; }
    /// <summary>Tune congestion control for links with hundreds of ms of delay jitter (see NetPeer.HighJitterPath).</summary>
    public bool HighJitterLink { get; set; }
    public bool SkipStun { get; set; }
    public bool AutoConnectAtLaunch { get; set; }
    public string? ServerAlias { get; set; }
    public string? StunSpoofLocalAddr { get; set; }
    public string? StunSpoofPublicAddr { get; set; }
    public string? StunSpoofNatType { get; set; }
}

public sealed class BrowserSession
{
    // Also the folder name under browser-profiles/.
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Default";
    public string BrowserExecutable { get; set; } = string.Empty;
    public string BrowserName { get; set; } = string.Empty;
    public DateTimeOffset? LastUsedUtc { get; set; }
}

public sealed class EasyServerStats
{
    public int Successes { get; set; }
    public int Failures { get; set; }
    public int ConsecutiveFailures { get; set; }
    // Exponentially weighted moving average of time-to-connected, in milliseconds.
    public double AverageConnectMs { get; set; }
    public double LastConnectMs { get; set; }
    public DateTimeOffset? LastSuccessUtc { get; set; }
    public DateTimeOffset? LastFailureUtc { get; set; }
}

public static class VlessDefaults
{
    public const string DefaultUuid = "58667c21-6a0e-4ab7-ada2-3cc57ae9aaec";
    public const string DefaultWsPath = "/fl?ed=2560";
}

public sealed record VlessOutboundConfig(string Uuid, string WsPath)
{
    public static VlessOutboundConfig FromProfile(ConnectionProfile profile) => new(
        string.IsNullOrWhiteSpace(profile.VlessUuid) ? VlessDefaults.DefaultUuid : profile.VlessUuid.Trim(),
        string.IsNullOrWhiteSpace(profile.VlessPath) ? VlessDefaults.DefaultWsPath : profile.VlessPath.Trim());
}
