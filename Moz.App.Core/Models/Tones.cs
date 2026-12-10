namespace Moz.App.Core.Models;

/// <summary>Connection state as a colour role. Each frontend maps it to its own palette.</summary>
public enum StatusTone { Bad, Pending, Good }

/// <summary>Round-trip latency band: Unknown (not measured), then &lt;= 100, &lt;= 175, &lt;= 250 and above 250 ms.</summary>
public enum LatencyTone { Unknown, Great, Good, Fair, Poor }
