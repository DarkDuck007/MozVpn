using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using Moz.App.Core.Models;

namespace Moz.App.Core.Services.Vpn;

public enum SingBoxPlatform
{
    Linux,
    Windows,
    Android
}

public sealed record SingBoxBuildOptions(
    SingBoxPlatform Platform,
    int SocksPort,
    string? ServerIp,
    SplitTunnelSettings? SplitTunnel,
    string? SelfProcessPath = null,
    string? SelfProcessName = null,
    string? AndroidDirectDnsServer = null,
    IReadOnlyList<string>? BypassIps = null,
    int LinuxDnsListenPort = 0,
    bool LinuxDnsListenIpv6 = false,
    VlessOutboundConfig? VlessOutbound = null,
    int ProxySocksInboundPort = 0,
    int ProxyHttpInboundPort = 0,
    IReadOnlyList<string>? ServerHostnames = null,
    string? SingBoxProcessPath = null);

/// <summary>
/// Generates sing-box 1.12+ JSON configurations using Utf8JsonWriter (zero reflection, NativeAOT/R8 trim-safe).
/// Handles per-app, IP/CIDR, and domain split tunneling, plus IPv6 and WebRTC UDP leak protection.
/// </summary>
public static class SingBoxConfigBuilder
{
    public const string DesktopTunIpv4 = "198.18.0.1/30";
    public const string AndroidTunIpv4 = "172.19.0.1/30";
    public const string TunIpv6 = "fdfe:dcba:9876::1/126";

    /// <summary>
    /// On Android when apps are in Include mode and domains/IPs are NOT in Include mode,
    /// VpnService.Builder.AddAllowedApplication() enforces app inclusion at the kernel level
    /// (zero TUN overhead for non-selected apps), while sing-box still applies any Exclude domain/IP rules.
    /// </summary>
    public static bool ShouldUseAndroidAllowedApps(SplitTunnelSettings? split)
    {
        if (split is null || !split.Enabled)
            return false;
        split.MigrateLegacyMode();
        if (split.AppMode != SplitTunnelMode.Include)
            return false;
        bool hasDomainInclude = split.DomainMode == SplitTunnelMode.Include && split.HasActiveNetworkRules();
        return split.GetActiveAppsForCurrentPlatform().Count > 0 && !hasDomainInclude;
    }

    public static string Build(SingBoxBuildOptions options)
    {
        var split = options.SplitTunnel ?? new SplitTunnelSettings();
        split.MigrateLegacyMode();
        bool splitEnabled = split.Enabled;
        bool androidKernelAllowedApps = options.Platform == SingBoxPlatform.Android && ShouldUseAndroidAllowedApps(split);

        var activeApps = splitEnabled ? split.GetActiveAppsForCurrentPlatform() : [];
        var processNames = new List<string>();
        var processPaths = new List<string>();
        var androidPackages = new List<string>();

        bool hasApps = activeApps.Count > 0;
        bool appInclude = splitEnabled && hasApps && split.AppMode == SplitTunnelMode.Include && !androidKernelAllowedApps;
        bool appExclude = splitEnabled && hasApps && split.AppMode == SplitTunnelMode.Exclude && options.Platform != SingBoxPlatform.Android;

        if (options.Platform == SingBoxPlatform.Android)
        {
            if (appInclude)
            {
                androidPackages.AddRange(activeApps
                    .Select(a => a.Identifier.Trim())
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
            }
        }
        else if (splitEnabled && hasApps)
        {
            foreach (var app in activeApps)
            {
                if (!string.IsNullOrWhiteSpace(app.ExecutablePath))
                    processPaths.Add(app.ExecutablePath.Trim());
                if (!string.IsNullOrWhiteSpace(app.Identifier))
                    processNames.Add(app.Identifier.Trim());
            }
            processPaths = processPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            processNames = processNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // Windows file names are case-insensitive but sing-box compares process_name/process_path byte-for-byte, so a
        // rule for "Chrome.EXE" (Start-menu scan, typed by hand) silently never matched chrome.exe. Use (?i) regexes.
        var processRegexes = new List<string>();
        var selfRegexes = new List<string>();
        if (options.Platform == SingBoxPlatform.Windows)
        {
            processRegexes = WindowsProcessRegexes(processPaths, processNames);
            processPaths = [];
            processNames = [];
            selfRegexes = WindowsProcessRegexes(
                string.IsNullOrWhiteSpace(options.SelfProcessPath) ? [] : [options.SelfProcessPath.Trim()],
                string.IsNullOrWhiteSpace(options.SelfProcessName) ? [] : [options.SelfProcessName.Trim()]);
        }

        var allDomainsRaw = new List<string>();
        var allIpsRaw = new List<string>();
        if (splitEnabled)
        {
            foreach (var dict in split.GetActiveDictionaries())
            {
                allDomainsRaw.AddRange(dict.Domains);
                allIpsRaw.AddRange(dict.IpCidrs);
            }
        }

        var domains = SplitRuleParser.ParseDomains(allDomainsRaw);
        var ips = SplitRuleParser.ParseIpCidrs(allIpsRaw);

        bool hasDomainsOrIps = domains.Exact.Count > 0 || domains.Suffix.Count > 0 || domains.Keyword.Count > 0 || ips.ValidCidrs.Count > 0;
        bool domainInclude = splitEnabled && hasDomainsOrIps && split.DomainMode == SplitTunnelMode.Include;
        bool domainExclude = splitEnabled && hasDomainsOrIps && split.DomainMode == SplitTunnelMode.Exclude;

        // If either apps (not handled by Android kernel allowlist) or domains/IPs are in Include mode,
        // non-matching traffic defaults to direct; otherwise non-matching traffic defaults to proxy.
        bool useDirectFinal = appInclude || domainInclude;

        var bypassCidrs = CollectBypassCidrs(options);

        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();

            w.WriteStartObject("log");
            w.WriteString("level", "info");
            w.WriteEndObject();

            WriteDns(w, options, split, useDirectFinal, appInclude, appExclude, domainInclude, domainExclude,
                processNames, processPaths, androidPackages, processRegexes, selfRegexes, domains);

            WriteInbounds(w, options, split, bypassCidrs);
            WriteOutbounds(w, options);

            WriteRoute(w, options, split, useDirectFinal, appInclude, appExclude, domainInclude, domainExclude,
                processNames, processPaths, androidPackages, processRegexes, selfRegexes, domains, ips, bypassCidrs);

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Builds a lightweight proxy-only sing-box config (no TUN, no privileges needed) for desktop VoM mode:
    /// exposes local SOCKS5 and HTTP inbounds routed through the VLESS+WS outbound over Moz's local tunnel port.
    /// </summary>
    public static string BuildVoMProxyOnly(
        int mozTunnelPort,
        int socksInboundPort,
        int httpInboundPort,
        VlessOutboundConfig vless)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();

            w.WriteStartObject("log");
            w.WriteString("level", "info");
            w.WriteEndObject();

            w.WriteStartArray("inbounds");
            WriteProxyInbounds(w, socksInboundPort, httpInboundPort);
            w.WriteEndArray();

            w.WriteStartArray("outbounds");
            WriteVlessProxyOutbound(w, mozTunnelPort, vless);
            w.WriteStartObject();
            w.WriteString("type", "direct");
            w.WriteString("tag", "direct");
            w.WriteEndObject();
            w.WriteEndArray();

            w.WriteStartObject("route");
            w.WriteString("final", "proxy");
            w.WriteEndObject();

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static List<string> CollectBypassCidrs(SingBoxBuildOptions options)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("127.", StringComparison.Ordinal) ||
                string.Equals(trimmed, "::1", StringComparison.Ordinal) ||
                string.Equals(trimmed, "::1/128", StringComparison.Ordinal))
                return;

            if (SplitRuleParser.TryNormalizeCidr(trimmed, out string cidr))
                result.Add(cidr);
        }

        TryAdd(options.ServerIp);
        if (options.BypassIps is not null)
        {
            foreach (string ip in options.BypassIps)
                TryAdd(ip);
        }

        return result.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    private static void WriteDns(
        Utf8JsonWriter w,
        SingBoxBuildOptions options,
        SplitTunnelSettings split,
        bool useDirectFinal,
        bool appInclude,
        bool appExclude,
        bool domainInclude,
        bool domainExclude,
        List<string> processNames,
        List<string> processPaths,
        List<string> androidPackages,
        List<string> processRegexes,
        List<string> selfRegexes,
        ParsedDomainRules domains)
    {
        w.WriteStartObject("dns");

        w.WriteStartArray("servers");

        // Tunneled DoH DNS through Moz SOCKS5 proxy
        w.WriteStartObject();
        w.WriteString("type", "https");
        w.WriteString("tag", "tunnel-dns");
        w.WriteString("server", "8.8.8.8");
        w.WriteStartObject("tls");
        w.WriteString("server_name", "dns.google");
        w.WriteEndObject();
        w.WriteString("detour", "proxy");
        w.WriteEndObject();

        // Direct DNS for bypassed apps/domains and internal direct resolution
        w.WriteStartObject();
        if (options.Platform == SingBoxPlatform.Android)
        {
            w.WriteString("type", "udp");
            w.WriteString("tag", "direct-dns");
            w.WriteString("server", string.IsNullOrWhiteSpace(options.AndroidDirectDnsServer)
                ? "1.1.1.1"
                : options.AndroidDirectDnsServer);
        }
        else
        {
            w.WriteString("type", "local");
            w.WriteString("tag", "direct-dns");
        }
        w.WriteEndObject();

        w.WriteEndArray(); // servers

        w.WriteStartArray("rules");

        // 0. Anti-loop: the Moz server hostname always resolves directly, or a reconnect after the tunnel drops would need
        //    the (dead) tunnel to find the server. Required on Windows, where the Dnscache service sends every query.
        var serverHosts = (options.ServerHostnames ?? []).Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim().TrimEnd('.').ToLowerInvariant()).Distinct().ToList();
        WriteSingleCriterionDnsRule(w, "domain", serverHosts, "direct-dns", ipv4Only: false);

        // 0b. Anti-loop: ALWAYS resolve MozVpn's own DNS lookups directly (Desktop)
        WriteSingleCriterionDnsRule(w, "process_path_regex", selfRegexes, "direct-dns", ipv4Only: false);
        if (options.Platform != SingBoxPlatform.Android && selfRegexes.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(options.SelfProcessPath))
                WriteSingleCriterionDnsRule(w, "process_path", [options.SelfProcessPath.Trim()], "direct-dns", ipv4Only: false);
            if (!string.IsNullOrWhiteSpace(options.SelfProcessName))
                WriteSingleCriterionDnsRule(w, "process_name", [options.SelfProcessName.Trim()], "direct-dns", ipv4Only: false);
        }

        // 1. Exclude rules first so explicit bypasses always take precedence
        if (appExclude)
        {
            WriteAppDnsRules(w, processNames, processPaths, androidPackages, processRegexes, "direct-dns", ipv4Only: false);
        }
        if (domainExclude)
        {
            WriteDomainDnsRules(w, domains, "direct-dns", ipv4Only: false);
        }

        // 2. Include rules route matching traffic to tunnel-dns (when default is direct-dns)
        if (useDirectFinal)
        {
            if (appInclude)
            {
                WriteAppDnsRules(w, processNames, processPaths, androidPackages, processRegexes, "tunnel-dns", ipv4Only: true);
            }
            if (domainInclude)
            {
                WriteDomainDnsRules(w, domains, "tunnel-dns", ipv4Only: true);
            }
        }

        w.WriteEndArray(); // rules

        w.WriteString("final", useDirectFinal ? "direct-dns" : "tunnel-dns");

        if (!useDirectFinal)
        {
            w.WriteString("strategy", "ipv4_only");
        }

        w.WriteEndObject(); // dns
    }

    private static void WriteAppDnsRules(
        Utf8JsonWriter w,
        List<string> processNames,
        List<string> processPaths,
        List<string> androidPackages,
        List<string> processRegexes,
        string serverTag,
        bool ipv4Only)
    {
        WriteSingleCriterionDnsRule(w, "process_path_regex", processRegexes, serverTag, ipv4Only);
        WriteSingleCriterionDnsRule(w, "process_path", processPaths, serverTag, ipv4Only);
        WriteSingleCriterionDnsRule(w, "process_name", processNames, serverTag, ipv4Only);
        WriteSingleCriterionDnsRule(w, "package_name", androidPackages, serverTag, ipv4Only);
    }

    private static void WriteDomainDnsRules(
        Utf8JsonWriter w,
        ParsedDomainRules domains,
        string serverTag,
        bool ipv4Only)
    {
        WriteSingleCriterionDnsRule(w, "domain", domains.Exact, serverTag, ipv4Only);
        WriteSingleCriterionDnsRule(w, "domain_suffix", domains.Suffix, serverTag, ipv4Only);
        WriteSingleCriterionDnsRule(w, "domain_keyword", domains.Keyword, serverTag, ipv4Only);
    }

    private static void WriteSingleCriterionDnsRule(
        Utf8JsonWriter w,
        string field,
        List<string> values,
        string serverTag,
        bool ipv4Only)
    {
        if (values.Count == 0) return;
        w.WriteStartObject();
        WriteStringArray(w, field, values);
        w.WriteString("server", serverTag);
        if (ipv4Only)
            w.WriteString("strategy", "ipv4_only");
        w.WriteEndObject();
    }

    private static void WriteInbounds(
        Utf8JsonWriter w,
        SingBoxBuildOptions options,
        SplitTunnelSettings split,
        List<string> bypassCidrs)
    {
        w.WriteStartArray("inbounds");
        w.WriteStartObject();

        w.WriteString("type", "tun");
        w.WriteString("tag", "tun-in");

        if (options.Platform == SingBoxPlatform.Linux)
            w.WriteString("interface_name", "moz-tun");
        else if (options.Platform == SingBoxPlatform.Windows)
            w.WriteString("interface_name", "MozTun");

        w.WriteString("stack", "gvisor");
        if (options.Platform != SingBoxPlatform.Android)
            w.WriteNumber("mtu", 1500);
        w.WriteBoolean("auto_route", true);
        w.WriteBoolean("strict_route", true);

        w.WriteStartArray("address");
        w.WriteStringValue(options.Platform == SingBoxPlatform.Android ? AndroidTunIpv4 : DesktopTunIpv4);
        w.WriteStringValue(TunIpv6);
        w.WriteEndArray();

        // CRITICAL (Desktop): exclude Moz's remote UDP peer IP(s) and signaling server IP(s) at the OS
        // kernel routing table level so Moz's already-open UDP sockets NEVER enter the TUN/gVisor stack
        // (gVisor would re-NAT their source port or fail process matching on unconnected UDP sockets,
        // breaking LiteNetLib/MZRoam immediately).
        if (options.Platform != SingBoxPlatform.Android && bypassCidrs.Count > 0)
        {
            WriteStringArray(w, "route_exclude_address", bypassCidrs);
        }

        w.WriteEndObject();

        // Linux DNS interception: sing-box auto_route does not intercept loopback (/etc/resolv.conf ->
        // 127.0.0.53 / 127.0.2.2) or LAN router DNS on Linux. Listen on a local direct inbound that
        // moz-tun-run.sh redirects all port 53 UDP/TCP queries into via iptables nat OUTPUT REDIRECT.
        if (options.Platform == SingBoxPlatform.Linux && options.LinuxDnsListenPort > 0)
        {
            w.WriteStartObject();
            w.WriteString("type", "direct");
            w.WriteString("tag", "dns-in");
            w.WriteString("listen", "127.0.0.1");
            w.WriteNumber("listen_port", options.LinuxDnsListenPort);
            w.WriteEndObject();

            if (options.LinuxDnsListenIpv6)
            {
                w.WriteStartObject();
                w.WriteString("type", "direct");
                w.WriteString("tag", "dns-in-v6");
                w.WriteString("listen", "::1");
                w.WriteNumber("listen_port", options.LinuxDnsListenPort);
                w.WriteEndObject();
            }
        }

        WriteProxyInbounds(w, options.ProxySocksInboundPort, options.ProxyHttpInboundPort);

        w.WriteEndArray();
    }

    private static void WriteProxyInbounds(Utf8JsonWriter w, int socksPort, int httpPort)
    {
        if (socksPort > 0)
        {
            w.WriteStartObject();
            w.WriteString("type", "socks");
            w.WriteString("tag", "socks-in");
            w.WriteString("listen", "127.0.0.1");
            w.WriteNumber("listen_port", socksPort);
            w.WriteEndObject();
        }

        if (httpPort > 0)
        {
            w.WriteStartObject();
            w.WriteString("type", "http");
            w.WriteString("tag", "http-in");
            w.WriteString("listen", "127.0.0.1");
            w.WriteNumber("listen_port", httpPort);
            w.WriteEndObject();
        }
    }

    private static void WriteOutbounds(Utf8JsonWriter w, SingBoxBuildOptions options)
    {
        w.WriteStartArray("outbounds");

        if (options.VlessOutbound is { } vless)
        {
            WriteVlessProxyOutbound(w, options.SocksPort, vless);
        }
        else
        {
            w.WriteStartObject();
            w.WriteString("type", "socks");
            w.WriteString("tag", "proxy");
            w.WriteString("server", "127.0.0.1");
            w.WriteNumber("server_port", options.SocksPort);
            w.WriteEndObject();
        }

        w.WriteStartObject();
        w.WriteString("type", "direct");
        w.WriteString("tag", "direct");
        w.WriteEndObject();

        w.WriteEndArray();
    }

    private static void WriteVlessProxyOutbound(Utf8JsonWriter w, int mozTunnelPort, VlessOutboundConfig vless)
    {
        var (wsPath, maxEarlyData) = ParseWsPathAndEarlyData(vless.WsPath);

        w.WriteStartObject();
        w.WriteString("type", "vless");
        w.WriteString("tag", "proxy");
        w.WriteString("server", "127.0.0.1");
        w.WriteNumber("server_port", mozTunnelPort);
        w.WriteString("uuid", vless.Uuid);

        w.WriteStartObject("transport");
        w.WriteString("type", "ws");
        w.WriteString("path", wsPath);
        if (maxEarlyData > 0)
        {
            w.WriteNumber("max_early_data", maxEarlyData);
            w.WriteString("early_data_header_name", "Sec-WebSocket-Protocol");
        }
        w.WriteEndObject();

        w.WriteEndObject();
    }

    private static (string Path, int MaxEarlyData) ParseWsPathAndEarlyData(string? rawPath)
    {
        string path = string.IsNullOrWhiteSpace(rawPath) ? VlessDefaults.DefaultWsPath : rawPath.Trim();
        int edIndex = path.IndexOf("?ed=", StringComparison.OrdinalIgnoreCase);
        if (edIndex >= 0)
        {
            string basePath = edIndex == 0 ? "/" : path[..edIndex];
            string edPart = path[(edIndex + 4)..];
            int ampIndex = edPart.IndexOf('&');
            if (ampIndex >= 0) edPart = edPart[..ampIndex];
            if (int.TryParse(edPart, out int ed) && ed > 0)
                return (basePath, ed);
            return (basePath, 0);
        }
        return (path, 0);
    }

    private static void WriteRoute(
        Utf8JsonWriter w,
        SingBoxBuildOptions options,
        SplitTunnelSettings split,
        bool useDirectFinal,
        bool appInclude,
        bool appExclude,
        bool domainInclude,
        bool domainExclude,
        List<string> processNames,
        List<string> processPaths,
        List<string> androidPackages,
        List<string> processRegexes,
        List<string> selfRegexes,
        ParsedDomainRules domains,
        ParsedIpRules ips,
        List<string> bypassCidrs)
    {
        w.WriteStartObject("route");

        if (options.Platform == SingBoxPlatform.Windows)
        {
            w.WriteBoolean("auto_detect_interface", true);
        }
        if (options.Platform == SingBoxPlatform.Linux)
        {
            // Mark sing-box's own outbound sockets so moz-tun-run.sh's policy rules (pref 8949-8960)
            // and MOZ_DNS iptables chain bypass moz-tun while still respecting active WireGuard tables.
            w.WriteNumber("default_mark", 2022);
        }
        w.WriteString("default_domain_resolver", "direct-dns");

        w.WriteStartArray("rules");

        // 0a. Linux anti-loop guard: sing-box's own outbound sockets carry default_mark and are routed around moz-tun by
        //     moz-tun-run.sh. If one still reaches tun-in (a routing gap), dialing it "direct" again re-enters the TUN
        //     and loops forever, so refuse it outright (before sniff, so TCP gets a clean refusal at SYN time).
        if (options.Platform == SingBoxPlatform.Linux && !string.IsNullOrWhiteSpace(options.SingBoxProcessPath))
        {
            w.WriteStartObject();
            WriteStringArray(w, "inbound", ["tun-in"]);
            WriteStringArray(w, "process_path", [options.SingBoxProcessPath.Trim()]);
            w.WriteString("action", "reject");
            w.WriteEndObject();
        }

        // 0. Windows: decide IPv6 TCP before sniffing. A reject placed after "sniff" only fires once the gVisor stack has
        //    already completed the TCP handshake, so the app sees "connected, then reset" and never falls back to IPv4
        //    (curl/browsers to dual-stack sites failed outright in app-Include mode, and in full tunnel with cached AAAA).
        //    Rules before sniff are pre-matched at SYN time, which turns the reject into a clean refusal.
        //    Only IPv6 TCP is touched here; DNS hijack and every IPv4/UDP decision below are unchanged.
        if (options.Platform == SingBoxPlatform.Windows)
        {
            WriteIpv6TcpRule(w, "process_path_regex", selfRegexes, "direct");
            WriteIpv6TcpRule(w, "ip_cidr", bypassCidrs.Where(c => c.Contains(':')).ToList(), "direct");
            if (split.BypassLan)
                WriteIpv6TcpRule(w, "ip_is_private", null, "direct");
            if (appExclude)
                WriteIpv6TcpRule(w, "process_path_regex", processRegexes, "direct");
            if (!useDirectFinal)
                WriteIpv6TcpRule(w, null, null, null);
            else if (appInclude)
                WriteIpv6TcpRule(w, "process_path_regex", processRegexes, null);
        }

        // 1. Sniff TLS SNI / HTTP Host / DNS so domain rules work reliably
        w.WriteStartObject();
        w.WriteString("action", "sniff");
        w.WriteEndObject();

        // 2. Hijack DNS traffic (Linux redirected dns-in inbound + TUN port 53) into sing-box's DNS engine
        if (options.Platform == SingBoxPlatform.Linux && options.LinuxDnsListenPort > 0)
        {
            w.WriteStartObject();
            WriteStringArray(w, "inbound", options.LinuxDnsListenIpv6 ? ["dns-in", "dns-in-v6"] : ["dns-in"]);
            w.WriteString("action", "hijack-dns");
            w.WriteEndObject();
        }
        w.WriteStartObject();
        w.WriteString("protocol", "dns");
        w.WriteString("action", "hijack-dns");
        w.WriteEndObject();

        // 2b. Explicit local SOCKS5/HTTP proxy inbounds (e.g., Android VoM) always route through proxy.
        if (options.ProxySocksInboundPort > 0 || options.ProxyHttpInboundPort > 0)
        {
            var proxyInbounds = new List<string>(2);
            if (options.ProxySocksInboundPort > 0) proxyInbounds.Add("socks-in");
            if (options.ProxyHttpInboundPort > 0) proxyInbounds.Add("http-in");
            WriteSingleCriterionOutboundRule(w, "inbound", proxyInbounds, "proxy");
        }

        // 3. Anti-loop: ALWAYS bypass MozVpn's own process (Desktop)
        WriteSingleCriterionOutboundRule(w, "process_path_regex", selfRegexes, "direct");
        if (options.Platform != SingBoxPlatform.Android && selfRegexes.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(options.SelfProcessPath))
                WriteSingleCriterionOutboundRule(w, "process_path", [options.SelfProcessPath.Trim()], "direct");
            if (!string.IsNullOrWhiteSpace(options.SelfProcessName))
                WriteSingleCriterionOutboundRule(w, "process_name", [options.SelfProcessName.Trim()], "direct");
        }

        // 4. Anti-loop: ALWAYS bypass resolved remote Moz server & UDP peer IPs
        if (bypassCidrs.Count > 0)
        {
            WriteSingleCriterionOutboundRule(w, "ip_cidr", bypassCidrs, "direct");
        }

        // 5. Optional LAN / private IP bypass
        if (split.BypassLan)
        {
            w.WriteStartObject();
            w.WriteBoolean("ip_is_private", true);
            w.WriteString("outbound", "direct");
            w.WriteEndObject();
        }

        // 6. Explicit Exclude rules FIRST (matched before Include & leak-block rules so bypassed
        //    apps/domains always go direct with UDP & IPv6 intact, even when the other section is Include).
        if (appExclude)
        {
            WriteSingleCriterionOutboundRule(w, "process_path_regex", processRegexes, "direct");
            WriteSingleCriterionOutboundRule(w, "process_path", processPaths, "direct");
            WriteSingleCriterionOutboundRule(w, "process_name", processNames, "direct");
            WriteSingleCriterionOutboundRule(w, "package_name", androidPackages, "direct");
        }

        if (domainExclude)
        {
            WriteSingleCriterionOutboundRule(w, "ip_cidr", ips.ValidCidrs, "direct");
            WriteSingleCriterionOutboundRule(w, "domain", domains.Exact, "direct");
            WriteSingleCriterionOutboundRule(w, "domain_suffix", domains.Suffix, "direct");
            WriteSingleCriterionOutboundRule(w, "domain_keyword", domains.Keyword, "direct");
        }

        // 7. Include rules (when default is direct) OR global leak guards (when default is proxy).
        // VLESS (VoM) supports full UDP tunneling (WebRTC, QUIC, etc.); Moz's internal SOCKS5 is TCP-only so
        // non-DNS UDP must be rejected for SOCKS5 to prevent WebRTC leaks.
        bool supportsUdp = options.VlessOutbound is not null;
        if (useDirectFinal)
        {
            if (appInclude)
            {
                WriteIncludedCriterionWithLeakGuards(w, split, "process_path_regex", processRegexes, supportsUdp);
                WriteIncludedCriterionWithLeakGuards(w, split, "process_path", processPaths, supportsUdp);
                WriteIncludedCriterionWithLeakGuards(w, split, "process_name", processNames, supportsUdp);
                WriteIncludedCriterionWithLeakGuards(w, split, "package_name", androidPackages, supportsUdp);
            }

            if (domainInclude)
            {
                WriteIncludedCriterionWithLeakGuards(w, split, "ip_cidr", ips.ValidCidrs, supportsUdp);
                WriteIncludedCriterionWithLeakGuards(w, split, "domain", domains.Exact, supportsUdp);
                WriteIncludedCriterionWithLeakGuards(w, split, "domain_suffix", domains.Suffix, supportsUdp);
                WriteIncludedCriterionWithLeakGuards(w, split, "domain_keyword", domains.Keyword, supportsUdp);
            }
        }
        else
        {
            // Full tunnel (or Exclude-only, or Android kernel-level Include apps): apply leak guards to all tunneled traffic
            WriteGlobalTunneledLeakGuards(w, split, supportsUdp);
        }

        w.WriteEndArray(); // rules

        w.WriteString("final", useDirectFinal ? "direct" : "proxy");
        w.WriteEndObject(); // route
    }

    private static void WriteGlobalTunneledLeakGuards(Utf8JsonWriter w, SplitTunnelSettings split, bool supportsUdp)
    {
        // Reject non-DNS UDP only when the outbound cannot carry UDP (SOCKS5) to prevent WebRTC leaks.
        // VoM (VLESS) tunnels UDP/WebRTC through the VPN.
        if (!supportsUdp)
        {
            w.WriteStartObject();
            w.WriteString("network", "udp");
            w.WriteString("action", "reject");
            w.WriteEndObject();
        }

        w.WriteStartObject();
        w.WriteNumber("ip_version", 6);
        w.WriteString("action", "reject");
        w.WriteEndObject();
    }

    private static void WriteIncludedCriterionWithLeakGuards(
        Utf8JsonWriter w,
        SplitTunnelSettings split,
        string field,
        List<string> values,
        bool supportsUdp)
    {
        if (values.Count == 0) return;

        if (!supportsUdp)
        {
            w.WriteStartObject();
            WriteStringArray(w, field, values);
            w.WriteString("network", "udp");
            w.WriteString("action", "reject");
            w.WriteEndObject();
        }

        w.WriteStartObject();
        WriteStringArray(w, field, values);
        w.WriteNumber("ip_version", 6);
        w.WriteString("action", "reject");
        w.WriteEndObject();

        WriteSingleCriterionOutboundRule(w, field, values, "proxy");
    }

    /// <summary>IPv6 TCP rule; field null = match all IPv6 TCP. outbound null = reject.</summary>
    private static void WriteIpv6TcpRule(Utf8JsonWriter w, string? field, List<string>? values, string? outbound)
    {
        if (field is not null && field != "ip_is_private" && (values is null || values.Count == 0)) return;
        w.WriteStartObject();
        if (field == "ip_is_private")
            w.WriteBoolean("ip_is_private", true);
        else if (field is not null)
            WriteStringArray(w, field, values!);
        w.WriteNumber("ip_version", 6);
        w.WriteString("network", "tcp");
        if (outbound is null)
            w.WriteString("action", "reject");
        else
            w.WriteString("outbound", outbound);
        w.WriteEndObject();
    }

    private static void WriteSingleCriterionOutboundRule(
        Utf8JsonWriter w,
        string field,
        IReadOnlyList<string> values,
        string outbound)
    {
        if (values.Count == 0) return;
        w.WriteStartObject();
        WriteStringArray(w, field, values);
        w.WriteString("outbound", outbound);
        w.WriteEndObject();
    }

    /// <summary>
    /// Hostnames Moz must resolve while the tunnel is up (reconnects, MZRoam). The OS resolver (Windows Dnscache, Linux systemd-resolved)
    /// sends the query rather than MozVPN, so the process-based self rule cannot catch them.
    /// </summary>
    internal static List<string> GetServerHostnames(string serverAddress)
    {
        var hosts = new List<string>();
        try
        {
            string host = MozUtil.NatUtils.MZRoamProtocol.ExtractHost(serverAddress);
            if (!string.IsNullOrWhiteSpace(host) && !IPAddress.TryParse(host, out _))
                hosts.Add(host.TrimEnd('.'));
        }
        catch { }
        return hosts;
    }

    /// <summary>Case-insensitive, anchored RE2 patterns: full paths match exactly, bare names match the last path segment.</summary>
    internal static List<string> WindowsProcessRegexes(IEnumerable<string> paths, IEnumerable<string> names)
    {
        var result = new List<string>();
        foreach (string path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
            result.Add("(?i)^" + EscapeRe2(path.Trim().Replace('/', '\\')) + "$");
        foreach (string name in names.Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            string exe = name.Trim().Replace('/', '\\');
            exe = exe[(exe.LastIndexOf('\\') + 1)..];
            if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                exe += ".exe";
            result.Add(@"(?i)(^|\\)" + EscapeRe2(exe) + "$");
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Go RE2 rejects escapes of non-punctuation characters (Regex.Escape emits "\ " for spaces), so escape only metacharacters.
    private static string EscapeRe2(string literal)
    {
        var sb = new StringBuilder(literal.Length + 8);
        foreach (char ch in literal)
        {
            if (@"\.+*?()|[]{}^$".IndexOf(ch) >= 0)
                sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static void WriteStringArray(Utf8JsonWriter w, string propertyName, IReadOnlyList<string> values)
    {
        w.WriteStartArray(propertyName);
        foreach (string value in values)
            w.WriteStringValue(value);
        w.WriteEndArray();
    }
}
