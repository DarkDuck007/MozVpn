using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moz_Avalonia.Models;
using Moz_Avalonia.Services.Vpn;

namespace Moz_Avalonia.WinTests;

/// <summary>Builds sing-box configs for every split-tunnel shape, asserts rule semantics and validates each with sing-box check.</summary>
public static class UnitTests
{
    private const string SelfPath = @"C:\Program Files\MozVPN\Moz_Avalonia.exe";
    private const string PeerIp = "203.0.113.7";
    private const string ServerIp = "198.51.100.20";

    public static IEnumerable<TestCase> All()
    {
        yield return new("config: full tunnel (SOCKS) routes everything to proxy with anti-loop + leak guards", FullTunnelSocks);
        yield return new("config: full tunnel (VLESS/VoM) carries UDP, no UDP reject", FullTunnelVless);
        yield return new("config: app exclude sends listed apps direct before leak guards", AppExclude);
        yield return new("config: app include defaults to direct, only listed apps to proxy", AppInclude);
        yield return new("config: domain/IP include defaults to direct", DomainInclude);
        yield return new("config: domain/IP exclude sends matches direct", DomainExclude);
        yield return new("config: mixed app-include + domain-exclude ordering", MixedAppIncludeDomainExclude);
        yield return new("config: BypassLan=false omits private-IP bypass", BypassLanOff);
        yield return new("config: split disabled ignores configured rules", SplitDisabledIgnoresRules);
        yield return new("config: split enabled with no rules == full tunnel", SplitEnabledNoRules);
        yield return new("config: other-platform app rules ignored on Windows", OtherPlatformAppsIgnored);
        yield return new("config: Windows process matching is case-insensitive", ProcessMatchCaseInsensitive);
        yield return new("config: Moz server hostname resolves via direct DNS (reconnect anti-loop)", ServerHostnameDirectDns);
        yield return new("config: Windows IPv6 TCP decided before sniff (clean refusal -> IPv4 fallback)", Ipv6TcpBeforeSniff);
        yield return new("parser: domain formats", ParserDomains);
        yield return new("parser: IP/CIDR formats", ParserCidrs);
        yield return new("parser: plain-text import/export round trip", ParserImportExport);
        yield return new("backend: bypass IP resolution for server address formats", BypassIpResolution);
        yield return new("sing-box check: every generated config is accepted by the bundled binary", SingBoxCheckAll);
    }

    // ---------- helpers ----------

    private static readonly List<(string Name, string Json)> GeneratedConfigs = [];

    internal static JsonElement Build(string name, SplitTunnelSettings? split, VlessOutboundConfig? vless = null,
        string? serverHost = null)
    {
        string json = SingBoxConfigBuilder.Build(new SingBoxBuildOptions(
            Platform: SingBoxPlatform.Windows,
            SocksPort: 6375,
            ServerIp: ServerIp,
            SplitTunnel: split,
            SelfProcessPath: SelfPath,
            SelfProcessName: Path.GetFileName(SelfPath),
            BypassIps: [PeerIp, ServerIp],
            VlessOutbound: vless,
            ServerHostnames: serverHost is null ? null : [serverHost]));
        GeneratedConfigs.Add((name, json));
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    internal static List<JsonElement> RouteRules(JsonElement cfg) =>
        cfg.GetProperty("route").GetProperty("rules").EnumerateArray().ToList();

    internal static List<JsonElement> DnsRules(JsonElement cfg) =>
        cfg.GetProperty("dns").GetProperty("rules").EnumerateArray().ToList();

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static List<string> Arr(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : [];

    private static int IndexOf(List<JsonElement> rules, Func<JsonElement, bool> pred)
    {
        for (int i = 0; i < rules.Count; i++)
            if (pred(rules[i])) return i;
        return -1;
    }

    /// <summary>Simulates sing-box first-match routing for a connection with the given attributes.</summary>
    internal static string Route(JsonElement cfg, string? process = null, string? path = null, string? domain = null,
        string? ip = null, string network = "tcp", int ipVersion = 4, bool isPrivate = false, bool isDns = false)
    {
        foreach (var r in RouteRules(cfg))
        {
            string? action = Str(r, "action");
            if (action == "sniff") continue;
            if (!Matches(r, process, path, domain, ip, network, ipVersion, isPrivate, isDns)) continue;
            if (action == "hijack-dns") return "hijack-dns";
            if (action == "reject") return "reject";
            return Str(r, "outbound") ?? throw new AssertException("rule without outbound: " + r);
        }
        return cfg.GetProperty("route").GetProperty("final").GetString()!;
    }

    private static bool Matches(JsonElement r, string? process, string? path, string? domain, string? ip,
        string network, int ipVersion, bool isPrivate, bool isDns)
    {
        bool any = false;
        foreach (var p in r.EnumerateObject())
        {
            switch (p.Name)
            {
                case "action": case "outbound": continue;
                case "protocol": any = true; if (!(isDns && p.Value.GetString() == "dns")) return false; break;
                case "inbound": any = true; return false; // harness traffic always comes from tun-in
                case "network": any = true; if (p.Value.GetString() != network) return false; break;
                case "ip_version": any = true; if (p.Value.GetInt32() != ipVersion) return false; break;
                case "ip_is_private": any = true; if (!isPrivate) return false; break;
                case "process_name": any = true; if (process is null || !Arr(r, p.Name).Contains(process)) return false; break;
                case "process_path": any = true; if (path is null || !Arr(r, p.Name).Contains(path)) return false; break;
                case "process_path_regex":
                    any = true;
                    if (path is null || !Arr(r, p.Name).Any(rx => System.Text.RegularExpressions.Regex.IsMatch(path, GoToDotNetRegex(rx)))) return false;
                    break;
                case "domain": any = true; if (domain is null || !Arr(r, p.Name).Contains(domain)) return false; break;
                case "domain_suffix":
                    any = true;
                    if (domain is null || !Arr(r, p.Name).Any(s => domain == s || domain.EndsWith("." + s.TrimStart('.')))) return false;
                    break;
                case "domain_keyword": any = true; if (domain is null || !Arr(r, p.Name).Any(domain.Contains)) return false; break;
                case "ip_cidr":
                    any = true;
                    if (ip is null || !Arr(r, p.Name).Any(c => CidrContains(c, ip))) return false;
                    break;
                default: throw new AssertException($"simulator does not understand rule field '{p.Name}'");
            }
        }
        return any;
    }

    private static string GoToDotNetRegex(string rx) => rx; // (?i) and anchors are compatible

    private static bool CidrContains(string cidr, string ip)
    {
        var parts = cidr.Split('/');
        var net = System.Net.IPAddress.Parse(parts[0]).GetAddressBytes();
        var addr = System.Net.IPAddress.Parse(ip).GetAddressBytes();
        if (net.Length != addr.Length) return false;
        int bits = int.Parse(parts[1]);
        for (int i = 0; i < net.Length && bits > 0; i++, bits -= 8)
        {
            int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((net[i] & mask) != (addr[i] & mask)) return false;
        }
        return true;
    }

    private static SplitTunnelSettings Split(Action<SplitTunnelSettings> configure)
    {
        var s = new SplitTunnelSettings { Enabled = true };
        configure(s);
        return s;
    }

    private static SplitAppRule WinApp(string exe, string? path = null) =>
        new() { Platform = "windows", DisplayName = exe, Identifier = exe, ExecutablePath = path };

    private static SplitRuleDictionary Dict(string[] domains, string[] ips) =>
        new() { Name = "t", Enabled = true, Domains = [.. domains], IpCidrs = [.. ips] };

    private const string ChromePath = @"C:\Program Files\Google\Chrome\Application\chrome.exe";

    // ---------- tests ----------

    private static Task FullTunnelSocks()
    {
        var cfg = Build("full-socks", null);
        var tun = cfg.GetProperty("inbounds")[0];
        Assert.Equal("tun", Str(tun, "type"), "inbound type");
        Assert.Equal("MozTun", Str(tun, "interface_name"), "interface_name");
        Assert.True(tun.GetProperty("auto_route").GetBoolean(), "auto_route must be on");
        var excl = Arr(tun, "route_exclude_address");
        Assert.True(excl.Contains(PeerIp + "/32") && excl.Contains(ServerIp + "/32"),
            "peer + server IPs must be excluded from TUN routes: " + string.Join(",", excl));

        Assert.Equal("proxy", cfg.GetProperty("route").GetProperty("final").GetString(), "route.final");
        Assert.Equal("tunnel-dns", cfg.GetProperty("dns").GetProperty("final").GetString(), "dns.final");
        Assert.True(cfg.GetProperty("route").GetProperty("auto_detect_interface").GetBoolean(), "auto_detect_interface");

        Assert.Equal("proxy", Route(cfg, process: "firefox.exe", path: @"C:\ff\firefox.exe", ip: "93.184.216.34"), "random app");
        Assert.Equal("direct", Route(cfg, process: "Moz_Avalonia.exe", path: SelfPath, ip: "93.184.216.34"), "self (anti-loop)");
        Assert.Equal("direct", Route(cfg, process: "Moz_Avalonia.exe", path: SelfPath, ip: "93.184.216.34", network: "udp"), "self UDP (anti-loop)");
        Assert.Equal("direct", Route(cfg, ip: PeerIp, network: "udp"), "peer IP");
        Assert.Equal("reject", Route(cfg, process: "chrome.exe", ip: "142.250.1.1", network: "udp"), "WebRTC/QUIC over SOCKS must be rejected");
        Assert.Equal("reject", Route(cfg, process: "chrome.exe", ip: "2a00::1", ipVersion: 6), "IPv6 leak guard");
        Assert.Equal("direct", Route(cfg, ip: "192.168.1.10", isPrivate: true), "LAN bypass");
        Assert.Equal("hijack-dns", Route(cfg, ip: "8.8.8.8", network: "udp", isDns: true), "DNS hijack");

        var proxy = cfg.GetProperty("outbounds")[0];
        Assert.Equal("socks", Str(proxy, "type"), "proxy outbound type");
        Assert.Equal(6375, proxy.GetProperty("server_port").GetInt32(), "proxy port");
        return Task.CompletedTask;
    }

    private static Task FullTunnelVless()
    {
        var cfg = Build("full-vless", null, new VlessOutboundConfig("58667c21-6a0e-4ab7-ada2-3cc57ae9aaec", "/fl?ed=2560"));
        Assert.Equal("proxy", Route(cfg, process: "chrome.exe", ip: "142.250.1.1", network: "udp"), "UDP via VLESS");
        var proxy = cfg.GetProperty("outbounds")[0];
        Assert.Equal("vless", Str(proxy, "type"), "type");
        var tr = proxy.GetProperty("transport");
        Assert.Equal("/fl", Str(tr, "path"), "ws path");
        Assert.Equal(2560, tr.GetProperty("max_early_data").GetInt32(), "max_early_data");
        return Task.CompletedTask;
    }

    private static Task AppExclude()
    {
        var cfg = Build("app-exclude", Split(s =>
        {
            s.AppMode = SplitTunnelMode.Exclude;
            s.Apps.Add(WinApp("chrome.exe", ChromePath));
        }));
        Assert.Equal("proxy", cfg.GetProperty("route").GetProperty("final").GetString(), "final");
        Assert.Equal("direct", Route(cfg, process: "chrome.exe", path: ChromePath, ip: "1.1.1.1"), "excluded app TCP");
        Assert.Equal("direct", Route(cfg, process: "chrome.exe", path: ChromePath, ip: "1.1.1.1", network: "udp"), "excluded app UDP must not be rejected");
        Assert.Equal("direct", Route(cfg, process: "chrome.exe", path: ChromePath, ip: "2a00::1", ipVersion: 6), "excluded app IPv6 must not be rejected");
        Assert.Equal("proxy", Route(cfg, process: "firefox.exe", path: @"C:\ff\firefox.exe", ip: "1.1.1.1"), "other app");
        return Task.CompletedTask;
    }

    private static Task AppInclude()
    {
        var cfg = Build("app-include", Split(s =>
        {
            s.AppMode = SplitTunnelMode.Include;
            s.Apps.Add(WinApp("chrome.exe", ChromePath));
        }));
        Assert.Equal("direct", cfg.GetProperty("route").GetProperty("final").GetString(), "final");
        Assert.Equal("direct-dns", cfg.GetProperty("dns").GetProperty("final").GetString(), "dns final");
        Assert.Equal("proxy", Route(cfg, process: "chrome.exe", path: ChromePath, ip: "1.1.1.1"), "included app");
        Assert.Equal("reject", Route(cfg, process: "chrome.exe", path: ChromePath, ip: "1.1.1.1", network: "udp"), "included app UDP");
        Assert.Equal("direct", Route(cfg, process: "firefox.exe", path: @"C:\ff\firefox.exe", ip: "1.1.1.1"), "other app TCP");
        Assert.Equal("direct", Route(cfg, process: "firefox.exe", path: @"C:\ff\firefox.exe", ip: "1.1.1.1", network: "udp"), "other app UDP");
        Assert.Equal("direct", Route(cfg, process: "Moz_Avalonia.exe", path: SelfPath, ip: "1.1.1.1"), "self");
        return Task.CompletedTask;
    }

    private static Task DomainInclude()
    {
        var cfg = Build("domain-include", Split(s =>
        {
            s.DomainMode = SplitTunnelMode.Include;
            s.Dictionaries.Add(Dict([".example.com", "exact.org", "keyword:tube"], ["9.9.9.0/24"]));
        }));
        Assert.Equal("direct", cfg.GetProperty("route").GetProperty("final").GetString(), "final");
        Assert.Equal("proxy", Route(cfg, domain: "www.example.com", ip: "1.2.3.4"), "suffix match");
        Assert.Equal("proxy", Route(cfg, domain: "example.com", ip: "1.2.3.4"), "suffix apex match");
        Assert.Equal("proxy", Route(cfg, domain: "exact.org", ip: "1.2.3.4"), "exact match");
        Assert.Equal("direct", Route(cfg, domain: "sub.exact.org", ip: "1.2.3.4"), "exact must not match subdomain");
        Assert.Equal("proxy", Route(cfg, domain: "youtube.com", ip: "1.2.3.4"), "keyword");
        Assert.Equal("proxy", Route(cfg, ip: "9.9.9.9"), "CIDR");
        Assert.Equal("direct", Route(cfg, domain: "other.net", ip: "1.2.3.4"), "unmatched");
        return Task.CompletedTask;
    }

    private static Task DomainExclude()
    {
        var cfg = Build("domain-exclude", Split(s =>
        {
            s.DomainMode = SplitTunnelMode.Exclude;
            s.Dictionaries.Add(Dict([".example.com"], ["9.9.9.0/24"]));
        }));
        Assert.Equal("proxy", cfg.GetProperty("route").GetProperty("final").GetString(), "final");
        Assert.Equal("direct", Route(cfg, domain: "a.example.com", ip: "1.2.3.4"), "excluded suffix");
        Assert.Equal("direct", Route(cfg, domain: "a.example.com", ip: "1.2.3.4", network: "udp"), "excluded suffix UDP");
        Assert.Equal("direct", Route(cfg, ip: "9.9.9.9"), "excluded CIDR");
        Assert.Equal("proxy", Route(cfg, domain: "other.net", ip: "1.2.3.4"), "unmatched");
        return Task.CompletedTask;
    }

    private static Task MixedAppIncludeDomainExclude()
    {
        var cfg = Build("mixed", Split(s =>
        {
            s.AppMode = SplitTunnelMode.Include;
            s.DomainMode = SplitTunnelMode.Exclude;
            s.Apps.Add(WinApp("chrome.exe", ChromePath));
            s.Dictionaries.Add(Dict([".bank.example"], []));
        }));
        Assert.Equal("direct", Route(cfg, process: "chrome.exe", path: ChromePath, domain: "my.bank.example", ip: "1.2.3.4"), "excluded domain wins over included app");
        Assert.Equal("proxy", Route(cfg, process: "chrome.exe", path: ChromePath, domain: "news.example", ip: "1.2.3.4"), "included app");
        Assert.Equal("direct", Route(cfg, process: "notepad.exe", domain: "news.example", ip: "1.2.3.4"), "non-included app");
        return Task.CompletedTask;
    }

    private static Task BypassLanOff()
    {
        var cfg = Build("bypass-lan-off", Split(s => s.BypassLan = false));
        Assert.True(IndexOf(RouteRules(cfg), r => r.TryGetProperty("ip_is_private", out _)) < 0, "ip_is_private rule should be absent");
        Assert.Equal("proxy", Route(cfg, ip: "192.168.1.10", isPrivate: true), "LAN goes through tunnel");

        var on = Build("bypass-lan-on", Split(s => s.BypassLan = true));
        Assert.True(IndexOf(RouteRules(on), r => r.TryGetProperty("ip_is_private", out _)) >= 0, "ip_is_private rule should be present");
        return Task.CompletedTask;
    }

    private static Task SplitDisabledIgnoresRules()
    {
        var s = new SplitTunnelSettings { Enabled = false, AppMode = SplitTunnelMode.Include };
        s.Apps.Add(WinApp("chrome.exe", ChromePath));
        s.Dictionaries.Add(Dict([".example.com"], []));
        var cfg = Build("split-disabled", s);
        Assert.Equal("proxy", cfg.GetProperty("route").GetProperty("final").GetString(), "final");
        Assert.Equal("proxy", Route(cfg, process: "notepad.exe", ip: "1.2.3.4"), "app not in list still tunneled");
        Assert.Equal("proxy", Route(cfg, domain: "a.example.com", ip: "1.2.3.4"), "domain rules ignored");
        return Task.CompletedTask;
    }

    private static Task SplitEnabledNoRules()
    {
        var cfg = Build("split-no-rules", Split(s => s.EnsureDefaultDictionaries()));
        Assert.Equal("proxy", cfg.GetProperty("route").GetProperty("final").GetString(), "final");
        Assert.Equal("reject", Route(cfg, ip: "1.2.3.4", network: "udp"), "udp guard");
        return Task.CompletedTask;
    }

    private static Task OtherPlatformAppsIgnored()
    {
        var cfg = Build("other-platform", Split(s =>
        {
            s.AppMode = SplitTunnelMode.Include;
            s.Apps.Add(new SplitAppRule { Platform = "linux", Identifier = "firefox", ExecutablePath = "/usr/bin/firefox" });
            s.Apps.Add(new SplitAppRule { Platform = "android", Identifier = "com.android.chrome" });
        }));
        Assert.Equal("proxy", cfg.GetProperty("route").GetProperty("final").GetString(),
            "Include list with only foreign-platform apps must not silently turn the tunnel off");
        return Task.CompletedTask;
    }

    private static Task ProcessMatchCaseInsensitive()
    {
        // Windows paths/names are case-insensitive, but sing-box's process_name / process_path compare byte-for-byte.
        // The Start-menu scan or a user-typed rule can easily differ in case from what the kernel reports.
        var cfg = Build("case", Split(s =>
        {
            s.AppMode = SplitTunnelMode.Include;
            s.Apps.Add(WinApp("Chrome.EXE", @"c:\program files\google\chrome\application\chrome.exe"));
        }));
        Assert.Equal("proxy", Route(cfg, process: "chrome.exe", path: ChromePath, ip: "1.1.1.1"),
            "rule 'Chrome.EXE' must match process chrome.exe");
        Assert.Equal("direct", Route(cfg, process: "notchrome.exe", path: @"C:\x\notchrome.exe", ip: "1.1.1.1"),
            "must not over-match other executables");
        Assert.Equal("direct", Route(cfg, process: "Moz_Avalonia.exe", path: SelfPath.ToUpperInvariant(), ip: "1.1.1.1"),
            "self anti-loop must match regardless of case");
        return Task.CompletedTask;
    }

    private static Task ServerHostnameDirectDns()
    {
        var cfg = Build("server-host", null, serverHost: "noisy-tree-58ff.example.workers.dev");
        var rules = DnsRules(cfg);
        int i = IndexOf(rules, r => Arr(r, "domain").Contains("noisy-tree-58ff.example.workers.dev") && Str(r, "server") == "direct-dns");
        Assert.True(i >= 0, "signaling/server hostname must resolve via direct-dns, otherwise reconnect after a drop can never resolve it " +
                            "(on Windows all DNS comes from the Dnscache svchost, so the process-based self rule never matches)");
        return Task.CompletedTask;
    }

    private static Task Ipv6TcpBeforeSniff()
    {
        static int SniffIndex(JsonElement cfg) => IndexOf(RouteRules(cfg), r => Str(r, "action") == "sniff");
        static int V6TcpRejectIndex(JsonElement cfg) => IndexOf(RouteRules(cfg),
            r => Str(r, "action") == "reject" && r.TryGetProperty("ip_version", out var v) && v.GetInt32() == 6 && Str(r, "network") == "tcp");

        var full = Build("v6-full", null);
        Assert.True(V6TcpRejectIndex(full) >= 0 && V6TcpRejectIndex(full) < SniffIndex(full), "full tunnel: IPv6 TCP reject must precede sniff");
        Assert.Equal("reject", Route(full, process: "chrome.exe", path: ChromePath, ip: "2606:4700::1", ipVersion: 6), "full tunnel v6");
        Assert.Equal("direct", Route(full, process: "Moz_Avalonia.exe", path: SelfPath, ip: "2606:4700::1", ipVersion: 6), "self v6 stays direct");
        Assert.Equal("direct", Route(full, ip: "fd00::5", ipVersion: 6, isPrivate: true), "LAN v6 stays direct");
        Assert.Equal("hijack-dns", Route(full, ip: "fd00::53", network: "udp", ipVersion: 6, isDns: true, isPrivate: true), "DNS to a private v6 resolver is still hijacked");

        var inc = Build("v6-include", Split(s => { s.AppMode = SplitTunnelMode.Include; s.Apps.Add(WinApp("curl.exe")); }));
        Assert.True(V6TcpRejectIndex(inc) >= 0 && V6TcpRejectIndex(inc) < SniffIndex(inc), "app include: per-app IPv6 TCP reject must precede sniff");
        Assert.Equal("reject", Route(inc, process: "curl.exe", path: @"C:\Windows\System32\curl.exe", ip: "2606:4700::1", ipVersion: 6), "included app v6");
        Assert.Equal("direct", Route(inc, process: "other.exe", path: @"C:\x\other.exe", ip: "2606:4700::1", ipVersion: 6), "other app v6 untouched");

        var exc = Build("v6-exclude", Split(s => { s.AppMode = SplitTunnelMode.Exclude; s.Apps.Add(WinApp("curl.exe")); }));
        Assert.Equal("direct", Route(exc, process: "curl.exe", path: @"C:\Windows\System32\curl.exe", ip: "2606:4700::1", ipVersion: 6), "excluded app v6 stays direct");
        return Task.CompletedTask;
    }

    private static Task ParserDomains()
    {
        var p = SplitRuleParser.ParseDomains([
            "example.com", ".suffix.com", "*.star.com", "keyword:tube", "full:Exact.ORG", "domain_suffix:ds.com",
            "https://url.com/path?x", "host.com:8443", "# comment", "", "bad domain", "-bad.com", "a..b", "1.2.3.4", "foo.com # trailing"
        ]);
        Assert.True(p.Exact.SequenceEqual(["exact.org", "example.com", "foo.com", "host.com", "url.com"]), "exact: " + string.Join(",", p.Exact));
        Assert.True(p.Suffix.SequenceEqual(["ds.com", "star.com", "suffix.com"]), "suffix: " + string.Join(",", p.Suffix));
        Assert.True(p.Keyword.SequenceEqual(["tube"]), "keyword");
        Assert.Equal(4, p.Invalid.Count, "invalid count (" + string.Join("|", p.Invalid) + ")");
        return Task.CompletedTask;
    }

    private static Task ParserCidrs()
    {
        var p = SplitRuleParser.ParseIpCidrs(["1.2.3.4", "10.0.0.0/8", "2001:db8::/32", "::1", "1.2.3.4/33", "x", "10.0.0.0/8"]);
        Assert.True(p.ValidCidrs.SequenceEqual(["1.2.3.4/32", "10.0.0.0/8", "2001:db8::/32", "::1/128"], StringComparer.Ordinal), "valid: " + string.Join(",", p.ValidCidrs));
        Assert.Equal(2, p.Invalid.Count, "invalid");
        return Task.CompletedTask;
    }

    private static Task ParserImportExport()
    {
        var d = SplitRuleParser.ImportPlainText("x", "# hdr\r\nexample.com\r\n1.2.3.0/24\n.foo.com\nexample.com\n");
        Assert.True(d.Domains.SequenceEqual(["example.com", ".foo.com"]), "domains");
        Assert.True(d.IpCidrs.SequenceEqual(["1.2.3.0/24"]), "ips");
        var again = SplitRuleParser.ImportPlainText("x", SplitRuleParser.ExportPlainText(d));
        Assert.True(again.Domains.SequenceEqual(d.Domains) && again.IpCidrs.SequenceEqual(d.IpCidrs), "round trip");
        return Task.CompletedTask;
    }

    private static async Task BypassIpResolution()
    {
        var m = typeof(WindowsVpnBackend).GetMethod("ResolveBypassIpsAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        async Task<List<string>> Resolve(string server, string? peer) =>
            (List<string>)await (dynamic)m.Invoke(null, [server, peer, CancellationToken.None])!;

        var r = await Resolve("https://198.51.100.20:8443/", "203.0.113.7");
        Assert.True(r.Contains("198.51.100.20") && r.Contains("203.0.113.7"), "url+peer: " + string.Join(",", r));
        r = await Resolve("198.51.100.20:5000", null);
        Assert.True(r.SequenceEqual(["198.51.100.20"]), "host:port: " + string.Join(",", r));
        r = await Resolve("http://127.0.0.1:5209/", "127.0.0.1");
        Assert.Equal(0, r.Count, "loopback must be dropped");
        r = await Resolve("", "not-an-ip");
        Assert.Equal(0, r.Count, "garbage");
    }

    private static async Task SingBoxCheckAll()
    {
        // Ensure every test above has produced a config (when run with a filter).
        if (GeneratedConfigs.Count == 0)
            foreach (var t in All().Where(t => t.Name.StartsWith("config:"))) { try { await t.Body(); } catch { } }

        var (singBox, _) = BinaryExtractorService.EnsureWindowsSingBoxExtracted();
        var errors = new List<string>();
        foreach (var (name, json) in GeneratedConfigs.DistinctBy(c => c.Name))
        {
            string path = Path.Combine(Paths.Scratch, $"check-{name}.json");
            await File.WriteAllTextAsync(path, json);
            var (code, output) = await Exec.RunAsync(singBox, ["check", "-c", path], TimeSpan.FromSeconds(20));
            if (code != 0) errors.Add($"{name}: exit {code}: {output.Trim()}");
        }
        Assert.True(errors.Count == 0, "sing-box rejected configs:\n" + string.Join("\n", errors));
    }
}

public static class Exec
{
    public static async Task<(int Code, string Output)> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { p.Kill(true); throw new TimeoutException($"{file} {string.Join(' ', args)} timed out"); }
        // A grandchild that outlives the process (e.g. an orphaned sing-box) keeps the inherited pipes open,
        // so never block on stream EOF after exit.
        var streams = Task.WhenAll(o, e);
        await Task.WhenAny(streams, Task.Delay(2000));
        string output = streams.IsCompletedSuccessfully ? o.Result + e.Result : "(output pipes still held open by a surviving child process)";
        return (p.ExitCode, output);
    }
}
