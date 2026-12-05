using System;
using System.Collections.Generic;

namespace Moz_Avalonia.Models;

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
    public bool UseHttpProxy { get; set; }
    public bool ForceSymmetric { get; set; }
    public bool AggressivePortScan { get; set; }
    public bool SkipStun { get; set; }
    // Legacy global setting retained only for one-time migration to per-profile startup.
    public bool AutoConnectSavedProfiles { get; set; }
    public bool IsEditorOpen { get; set; } = true;
    public int StunTestBatchSize { get; set; } = 12;
    public int StunTestTimeoutMs { get; set; } = 1800;
    public string PreferredBrowser { get; set; } = string.Empty;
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
    public bool EasyUseTun { get; set; }
    public Dictionary<string, EasyServerStats> EasyServerStats { get; set; } = new();
    public bool AndroidTunRecoveryNoticeSeen { get; set; }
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
    public bool UseHttpProxy { get; set; }
    public bool ForceSymmetric { get; set; }
    public bool AggressivePortScan { get; set; }
    public bool SkipStun { get; set; }
    public bool AutoConnectAtLaunch { get; set; }
    public string? ServerAlias { get; set; }
    public string? StunSpoofLocalAddr { get; set; }
    public string? StunSpoofPublicAddr { get; set; }
    public string? StunSpoofNatType { get; set; }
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
