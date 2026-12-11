using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moz.App.Core.Models;

/// <summary>One user-facing server/protocol pair from Resources/EasyServers.json.</summary>
public sealed class EasyServer
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("protocol")] public string Protocol { get; set; } = "Reliable";
    [JsonPropertyName("maxChannels")] public int MaxChannels { get; set; } = 32;
    [JsonPropertyName("stun")] public string Stun { get; set; } = "Auto";
    [JsonPropertyName("skipStun")] public bool SkipStun { get; set; }
    [JsonPropertyName("forceSymmetric")] public bool ForceSymmetric { get; set; }
    [JsonPropertyName("roamSeed")] public string? RoamSeed { get; set; }
    [JsonPropertyName("roamPorts")] public int RoamPorts { get; set; } = 10;
    [JsonPropertyName("roamIntervalSeconds")] public int RoamIntervalSeconds { get; set; } = 10;
    [JsonPropertyName("vlessUuid")] public string? VlessUuid { get; set; }
    [JsonPropertyName("vlessPath")] public string? VlessPath { get; set; }
    [JsonPropertyName("httpProxy")] public string? HttpProxy { get; set; }
    /// <summary>MPRoam WebSocket route path (defaults to /mproam for MPRoam entries).</summary>
    [JsonPropertyName("wsPath")] public string? WsPath { get; set; }
    /// <summary>MPRoam raw TCP route port (0 = none).</summary>
    [JsonPropertyName("tcpPort")] public int TcpPort { get; set; }
    /// <summary>MPRoam route types to rotate through (empty = the built-in default list); see AppSettings.StreamRoutes.</summary>
    [JsonPropertyName("streamRoutes")] public string? StreamRoutes { get; set; }
    [JsonPropertyName("stunSpoofLocalAddr")] public string? StunSpoofLocalAddr { get; set; }
    [JsonPropertyName("stunSpoofPublicAddr")] public string? StunSpoofPublicAddr { get; set; }
    [JsonPropertyName("stunSpoofNatType")] public string? StunSpoofNatType { get; set; }

    /// <summary>Stable identity used for persisted timing statistics and the user's pick.</summary>
    [JsonIgnore] public string Key => $"{Protocol}|{Url.Trim().TrimEnd('/')}";

    [JsonIgnore] public string ProtocolLabel => Moz.App.Core.Hosting.AppIdentity.TransportLabel?.Invoke(Protocol) ?? DefaultProtocolLabel;

    private string DefaultProtocolLabel => Protocol switch
    {
        "Reliable" => "UDP",
        "MZRoam" => "Roam",
        "MPRoam" => "MPRoam",
        TransportNames.VoMOverMZRoam => "VoM Roam",
        TransportNames.VoMOverMPRoam => "VoM MPRoam",
        _ => Protocol
    };

    public ConnectionProfile ToProfile() => new()
    {
        Name = $"{Name} ({ProtocolLabel})",
        ServerAddress = Url,
        Transport = Protocol,
        MaxChannels = Math.Clamp(MaxChannels, 1, 64),
        StunServer = string.IsNullOrWhiteSpace(Stun) ? "Auto" : Stun,
        SkipStun = SkipStun,
        ForceSymmetric = ForceSymmetric,
        RoamSeed = RoamSeed ?? string.Empty,
        RoamPortCount = Math.Clamp(RoamPorts, 1, 256),
        RoamIntervalSeconds = Math.Clamp(RoamIntervalSeconds, 1, 3600),
        VlessUuid = VlessUuid ?? string.Empty,
        VlessPath = VlessPath ?? string.Empty,
        StreamWsPath = WsPath ?? (TransportNames.IsMPRoam(Protocol) ? "/mproam" : string.Empty),
        StreamTcpPort = Math.Clamp(TcpPort, 0, 65535),
        StreamRoutes = StreamRoutes ?? string.Empty,
        HttpProxy = HttpProxy ?? string.Empty,
        UseHttpProxy = !string.IsNullOrWhiteSpace(HttpProxy),
        StunSpoofLocalAddr = StunSpoofLocalAddr,
        StunSpoofPublicAddr = StunSpoofPublicAddr,
        StunSpoofNatType = StunSpoofNatType
    };
}

internal sealed class EasyServerCatalogFile
{
    [JsonPropertyName("servers")] public List<EasyServer> Servers { get; set; } = [];
}

// Source-generated so the catalogue survives trimming and NativeAOT (Android Release).
[JsonSourceGenerationOptions(ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(EasyServerCatalogFile))]
internal partial class EasyServerJsonContext : JsonSerializerContext
{
}

public static class EasyServerCatalog
{

    private static readonly string[] KnownProtocols = ["Reliable", "VoM", "MZRoam", "MPRoam", TransportNames.VoMOverMZRoam, TransportNames.VoMOverMPRoam, "TCP", "Unreliable", "BALETUN"];

    public static IReadOnlyList<EasyServer> Load()
    {
        using var stream = Moz.App.Core.Hosting.BrandResources.Open("EasyServers.json");
        if (stream is null) return [];
        return Parse(stream);
    }

    public static IReadOnlyList<EasyServer> Parse(Stream json)
    {
        var file = JsonSerializer.Deserialize(json, EasyServerJsonContext.Default.EasyServerCatalogFile);
        return (file?.Servers ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x.Name) && !string.IsNullOrWhiteSpace(x.Url))
            .Where(x => KnownProtocols.Contains(x.Protocol, StringComparer.Ordinal))
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First())
            .ToArray();
    }
}
