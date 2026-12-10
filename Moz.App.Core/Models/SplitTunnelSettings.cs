using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Moz.App.Core.Models;

public enum SplitTunnelMode
{
    Exclude = 0, // Everything uses VPN except listed apps/IPs/domains
    Include = 1  // Only listed apps/IPs/domains use VPN
}

public sealed class SplitTunnelSettings
{
    public bool Enabled { get; set; }
    // Legacy unified mode retained only for one-time migration of existing settings files.
    public SplitTunnelMode? Mode { get; set; }
    public SplitTunnelMode AppMode { get; set; } = SplitTunnelMode.Exclude;
    public SplitTunnelMode DomainMode { get; set; } = SplitTunnelMode.Exclude;
    public bool BypassLan { get; set; } = true;
    public bool KillSwitch { get; set; } = true;
    public bool BlockIpv6Leaks { get; set; } = true;
    public bool BlockWebRtcLeaks { get; set; } = true;
    public List<SplitAppRule> Apps { get; set; } = [];
    public List<SplitRuleDictionary> Dictionaries { get; set; } = [];

    /// <summary>Migrates legacy single Mode into independent AppMode and DomainMode.</summary>
    public void MigrateLegacyMode()
    {
        if (Mode.HasValue)
        {
            AppMode = Mode.Value;
            DomainMode = Mode.Value;
            Mode = null;
        }
    }

    public static string CurrentPlatformKey
    {
        get
        {
            if (OperatingSystem.IsAndroid()) return "android";
            if (OperatingSystem.IsWindows()) return "windows";
            if (OperatingSystem.IsLinux()) return "linux";
            return "other";
        }
    }

    public IReadOnlyList<SplitAppRule> GetActiveAppsForCurrentPlatform()
    {
        string platform = CurrentPlatformKey;
        return Apps
            .Where(a => a.Enabled &&
                        string.Equals(a.Platform, platform, StringComparison.OrdinalIgnoreCase) &&
                        (!string.IsNullOrWhiteSpace(a.Identifier) || !string.IsNullOrWhiteSpace(a.ExecutablePath)))
            .ToList();
    }

    public IReadOnlyList<SplitRuleDictionary> GetActiveDictionaries()
    {
        return Dictionaries.Where(d => d.Enabled).ToList();
    }

    public bool HasActiveNetworkRules()
    {
        foreach (var dict in Dictionaries)
        {
            if (!dict.Enabled) continue;
            var domains = SplitRuleParser.ParseDomains(dict.Domains);
            if (domains.Exact.Count > 0 || domains.Suffix.Count > 0 || domains.Keyword.Count > 0)
                return true;
            var ips = SplitRuleParser.ParseIpCidrs(dict.IpCidrs);
            if (ips.ValidCidrs.Count > 0)
                return true;
        }
        return false;
    }

    public string GetSummary()
    {
        if (!Enabled)
            return "Off (Full tunnel)";

        MigrateLegacyMode();
        int appCount = GetActiveAppsForCurrentPlatform().Count;
        int dictCount = Dictionaries.Count(d => d.Enabled && (d.Domains.Count > 0 || d.IpCidrs.Count > 0));

        if (appCount == 0 && dictCount == 0)
            return "On (no rules)";

        var parts = new List<string>(2);
        if (appCount > 0)
        {
            string appModeLabel = AppMode == SplitTunnelMode.Exclude ? "Bypass" : "VPN only";
            parts.Add($"Apps {appModeLabel} ({appCount})");
        }
        if (dictCount > 0)
        {
            string domainModeLabel = DomainMode == SplitTunnelMode.Exclude ? "Bypass" : "VPN only";
            parts.Add($"Domains {domainModeLabel} ({dictCount})");
        }
        return string.Join(" · ", parts);
    }

    public SplitTunnelSettings Clone()
    {
        MigrateLegacyMode();
        return new SplitTunnelSettings
        {
            Enabled = Enabled,
            Mode = null,
            AppMode = AppMode,
            DomainMode = DomainMode,
            BypassLan = BypassLan,
            KillSwitch = KillSwitch,
            BlockIpv6Leaks = BlockIpv6Leaks,
            BlockWebRtcLeaks = BlockWebRtcLeaks,
            Apps = Apps.Select(a => new SplitAppRule
            {
                Platform = a.Platform,
                DisplayName = a.DisplayName,
                Identifier = a.Identifier,
                ExecutablePath = a.ExecutablePath,
                FlatpakAppId = a.FlatpakAppId,
                Enabled = a.Enabled
            }).ToList(),
            Dictionaries = Dictionaries.Select(d => new SplitRuleDictionary
            {
                Id = d.Id,
                Name = d.Name,
                Enabled = d.Enabled,
                IsBuiltIn = d.IsBuiltIn,
                Domains = [.. d.Domains],
                IpCidrs = [.. d.IpCidrs]
            }).ToList()
        };
    }

    public void EnsureDefaultDictionaries()
    {
        if (Dictionaries.Count > 0) return;

        Dictionaries.Add(new SplitRuleDictionary
        {
            Id = "builtin-local-domains",
            Name = "Local & Intranet Domains",
            Enabled = false,
            IsBuiltIn = true,
            Domains = [".local", ".lan", ".home", ".arpa", ".internal"],
            IpCidrs = []
        });
        Dictionaries.Add(new SplitRuleDictionary
        {
            Id = "builtin-custom",
            Name = "Custom Rules",
            Enabled = true,
            IsBuiltIn = false,
            Domains = [],
            IpCidrs = []
        });
    }
}

public sealed class SplitAppRule
{
    public string Platform { get; set; } = string.Empty; // "android" | "linux" | "windows"
    public string DisplayName { get; set; } = string.Empty;
    public string Identifier { get; set; } = string.Empty; // Android packageName or desktop process name
    public string? ExecutablePath { get; set; } // Optional full path for desktop
    public string? FlatpakAppId { get; set; } // Linux: Flatpak app id; its processes are found by cgroup at tunnel start
    public bool Enabled { get; set; } = true;
}

public sealed class SplitRuleDictionary
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Custom";
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; set; }
    public List<string> Domains { get; set; } = [];
    public List<string> IpCidrs { get; set; } = [];
}

public sealed record ParsedDomainRules(
    List<string> Exact,
    List<string> Suffix,
    List<string> Keyword,
    List<string> Invalid);

public sealed record ParsedIpRules(
    List<string> ValidCidrs,
    List<string> Invalid);

public static class SplitRuleParser
{
    public static ParsedDomainRules ParseDomains(IEnumerable<string> rawLines)
    {
        var exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var suffix = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyword = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();

        foreach (var raw in rawLines)
        {
            string line = StripComment(raw);
            if (string.IsNullOrEmpty(line)) continue;

            if (line.StartsWith("keyword:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("domain_keyword:", StringComparison.OrdinalIgnoreCase))
            {
                string kw = line[(line.IndexOf(':') + 1)..].Trim().ToLowerInvariant();
                if (kw.Length > 0 && !kw.Any(char.IsWhiteSpace))
                    keyword.Add(kw);
                else
                    invalid.Add(line);
                continue;
            }

            bool isSuffix = false;
            string candidate = line;
            if (candidate.StartsWith("domain_suffix:", StringComparison.OrdinalIgnoreCase))
            {
                isSuffix = true;
                candidate = candidate["domain_suffix:".Length..].Trim();
            }
            else if (candidate.StartsWith("domain:", StringComparison.OrdinalIgnoreCase) ||
                     candidate.StartsWith("full:", StringComparison.OrdinalIgnoreCase))
            {
                candidate = candidate[(candidate.IndexOf(':') + 1)..].Trim();
            }
            else if (candidate.StartsWith("*.", StringComparison.Ordinal))
            {
                isSuffix = true;
                candidate = candidate[2..].Trim();
            }
            else if (candidate.StartsWith(".", StringComparison.Ordinal))
            {
                isSuffix = true;
                candidate = candidate[1..].Trim();
            }

            candidate = NormalizeHost(candidate);
            if (!IsValidDomain(candidate))
            {
                invalid.Add(line);
                continue;
            }

            if (isSuffix)
                suffix.Add(candidate);
            else
                exact.Add(candidate);
        }

        return new ParsedDomainRules(
            exact.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            suffix.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            keyword.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            invalid);
    }

    public static ParsedIpRules ParseIpCidrs(IEnumerable<string> rawLines)
    {
        var valid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();

        foreach (var raw in rawLines)
        {
            string line = StripComment(raw);
            if (string.IsNullOrEmpty(line)) continue;

            if (TryNormalizeCidr(line, out string normalized))
                valid.Add(normalized);
            else
                invalid.Add(line);
        }

        return new ParsedIpRules(valid.OrderBy(x => x, StringComparer.Ordinal).ToList(), invalid);
    }

    public static bool TryNormalizeCidr(string input, out string normalized)
    {
        normalized = string.Empty;
        string trimmed = input.Trim();
        if (string.IsNullOrEmpty(trimmed)) return false;

        int slash = trimmed.IndexOf('/');
        if (slash < 0)
        {
            if (!IPAddress.TryParse(trimmed, out var addr)) return false;
            int bits = addr.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            normalized = $"{addr}/{bits}";
            return true;
        }

        string ipPart = trimmed[..slash];
        string prefixPart = trimmed[(slash + 1)..];
        if (!IPAddress.TryParse(ipPart, out var ip)) return false;
        if (!int.TryParse(prefixPart, out int prefix)) return false;

        int maxBits = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefix < 0 || prefix > maxBits) return false;

        normalized = $"{ip}/{prefix}";
        return true;
    }

    public static SplitRuleDictionary ImportPlainText(string name, string content)
    {
        var dict = new SplitRuleDictionary
        {
            Name = string.IsNullOrWhiteSpace(name) ? "Imported" : name.Trim(),
            Enabled = true,
            IsBuiltIn = false
        };

        foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = StripComment(rawLine);
            if (string.IsNullOrEmpty(line)) continue;

            if (TryNormalizeCidr(line, out string cidr))
                dict.IpCidrs.Add(cidr);
            else
                dict.Domains.Add(line);
        }

        dict.Domains = dict.Domains.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        dict.IpCidrs = dict.IpCidrs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return dict;
    }

    public static string ExportPlainText(SplitRuleDictionary dict)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {Moz.App.Core.Hosting.AppIdentity.DisplayName} Split-Tunnel Dictionary: {dict.Name}");
        if (dict.Domains.Count > 0)
        {
            sb.AppendLine("# Domains (exact, .suffix / *.suffix, keyword:text)");
            foreach (var d in dict.Domains)
                sb.AppendLine(d);
        }
        if (dict.IpCidrs.Count > 0)
        {
            sb.AppendLine("# IPs and CIDRs");
            foreach (var ip in dict.IpCidrs)
                sb.AppendLine(ip);
        }
        return sb.ToString();
    }

    private static string StripComment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        int hash = raw.IndexOf('#');
        string s = hash >= 0 ? raw[..hash] : raw;
        return s.Trim();
    }

    private static string NormalizeHost(string input)
    {
        string s = input.Trim();
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            s = s[7..];
        else if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            s = s[8..];

        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        int colon = s.IndexOf(':');
        if (colon >= 0) s = s[..colon];

        return s.TrimEnd('.').ToLowerInvariant();
    }

    private static bool IsValidDomain(string candidate)
    {
        if (string.IsNullOrEmpty(candidate) || candidate.Length > 253) return false;
        if (IPAddress.TryParse(candidate, out _)) return false;

        foreach (char c in candidate)
        {
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.' || c == '_';
            if (!ok) return false;
        }

        if (candidate.StartsWith('-') || candidate.EndsWith('-') || candidate.Contains("..", StringComparison.Ordinal))
            return false;

        return true;
    }
}
