using System;

namespace Moz_Avalonia.Models;

/// <summary>
/// Transport names stored in profiles and the easy-server catalogue. VoM (VLESS over Moz) is a layer
/// on top of a Moz transport: plain "VoM" rides LiteNet Reliable, "VoM-MZRoam"/"VoM-MPRoam" ride the
/// roaming transports (the server's VoM instance then needs MZRoam enabled with its own seed).
/// </summary>
public static class TransportNames
{
    public const string VoMOverMZRoam = "VoM-MZRoam";
    public const string VoMOverMPRoam = "VoM-MPRoam";

    private static bool Is(string? transport, string name) =>
        string.Equals(transport, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>VLESS over Moz, on any Moz transport.</summary>
    public static bool IsVoM(string? transport) =>
        Is(transport, "VoM") || Is(transport, VoMOverMZRoam) || Is(transport, VoMOverMPRoam);

    /// <summary>MZRoam plus TCP/WebSocket stream routes.</summary>
    public static bool IsMPRoam(string? transport) => Is(transport, "MPRoam") || Is(transport, VoMOverMPRoam);

    /// <summary>Any transport that runs on MZRoam (seed, port count and interval apply; no STUN).</summary>
    public static bool IsRoam(string? transport) =>
        Is(transport, "MZRoam") || Is(transport, VoMOverMZRoam) || IsMPRoam(transport);
}
