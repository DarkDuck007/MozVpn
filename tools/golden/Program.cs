// Golden equivalence harness: prints deterministic results of the client logic that moved from Moz_Avalonia into
// Moz.App.Core. Built twice (GoldenTarget=old / new) from this one file; compare.sh diffs the two outputs.
// Only API present in both versions is used (nothing from Moz.App.Core.Hosting).
//
// Usage: Moz.Golden <output dir>
// Required environment (compare.sh sets it): GOLDEN_SANDBOX = a scratch directory that HOME and XDG_DATA_HOME
// point into, so nothing here touches the user's real data folder. GOLDEN_SETTINGS_COPY = optional copy of a real
// avalonia-settings.json, only read.
#if GOLDEN_OLD
using Moz_Avalonia.Models;
using Moz_Avalonia.Services;
using Moz_Avalonia.Services.Vpn;
using Moz_Avalonia.ViewModels;
#else
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using Moz.App.Core.Services.Vpn;
using Moz.App.Core.ViewModels;
#endif
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using MozUtil.NatUtils;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: Moz.Golden <output dir>");
    return 2;
}

string sandbox = Environment.GetEnvironmentVariable("GOLDEN_SANDBOX") ?? string.Empty;
string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
if (sandbox.Length == 0 || !localData.StartsWith(sandbox, StringComparison.Ordinal) ||
    !home.StartsWith(sandbox, StringComparison.Ordinal))
{
    Console.Error.WriteLine($"Refusing to run: HOME ({home}) and the data folder ({localData}) must be inside GOLDEN_SANDBOX ({sandbox}).");
    return 3;
}

G.Sandbox = sandbox;
Directory.CreateDirectory(args[0]);

Sections.Paths(new Out(args[0], "paths.txt"));
Sections.Transports(new Out(args[0], "transports.txt"));
Sections.SplitRules(new Out(args[0], "split.txt"));
Sections.SingBox(new Out(args[0], "singbox.txt"));
Sections.Json(new Out(args[0], "json.txt"));
Sections.Catalogs(new Out(args[0], "catalogs.txt"));
Sections.Resolver(new Out(args[0], "resolver.txt"));
await Sections.ViewModelHelpers(new Out(args[0], "helpers.txt"));
Console.WriteLine("golden output written to " + args[0]);
return 0;

static class G
{
    public static string Sandbox = string.Empty;

    /// <summary>Removes run-specific values: the sandbox path and random 32-hex GUIDs.</summary>
    public static string Norm(string? s)
    {
        if (s is null) return "<null>";
        s = s.Replace(Sandbox, "$SANDBOX", StringComparison.Ordinal);
        return Regex.Replace(s, @"\b[0-9a-f]{32}\b", "<guid>");
    }

    public static string Try(Func<object?> f)
    {
        try { return Show(f()); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null) { return "EXCEPTION " + ex.InnerException.GetType().Name; }
        catch (Exception ex) { return "EXCEPTION " + ex.GetType().Name; }
    }

    public static string Show(object? value) => value switch
    {
        null => "<null>",
        string s => Norm(s),
        bool b => b ? "true" : "false",
        System.Collections.IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Show)) + "]",
        _ => Norm(Convert.ToString(value, CultureInfo.InvariantCulture))
    };

    public static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public static string Sha(string text) => Sha(Encoding.UTF8.GetBytes(text));

    public static string Props(object? o)
    {
        if (o is null) return "<null>";
        return string.Join(" | ", o.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Name + "=" + Try(() => p.GetValue(o))));
    }
}

sealed class Out
{
    private readonly string _path;
    private readonly StringBuilder _sb = new();
    public Out(string dir, string name) => _path = Path.Combine(dir, name);
    public Out L(string line) { _sb.Append(G.Norm(line)).Append('\n'); Flush(); return this; }
    public Out H(string title) => L("").L("=== " + title + " ===");
    private void Flush() => File.WriteAllText(_path, _sb.ToString());
}

static class Js
{
    private static object Context()
    {
        var ns = typeof(SettingsStore).Namespace!;
        var type = typeof(SettingsStore).Assembly.GetType(ns + ".SettingsJsonContext", throwOnError: true)!;
        return type.GetProperty("Default", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
    }

    public static JsonTypeInfo<T> Info<T>()
    {
        var ctx = Context();
        return (JsonTypeInfo<T>)ctx.GetType().GetProperty(typeof(T).Name)!.GetValue(ctx)!;
    }

    public static string Ser<T>(T value) => JsonSerializer.Serialize(value, Info<T>());
    public static T? De<T>(string json) => JsonSerializer.Deserialize(json, Info<T>());
}

static class Fixtures
{
    public static readonly DateTimeOffset When = new(2026, 12, 10, 12, 34, 56, TimeSpan.Zero);

    public static SplitAppRule App(string platform, string id, string? path = null, bool enabled = true, string? flatpak = null) => new()
    {
        Platform = platform,
        DisplayName = "App " + (id.Length > 0 ? id : path ?? flatpak ?? "?"),
        Identifier = id,
        ExecutablePath = path,
        FlatpakAppId = flatpak,
        Enabled = enabled
    };

    public static SplitRuleDictionary Dict(string id, bool enabled, IEnumerable<string> domains, IEnumerable<string> ips) => new()
    {
        Id = id,
        Name = "Dict " + id,
        Enabled = enabled,
        Domains = domains.ToList(),
        IpCidrs = ips.ToList()
    };

    public static readonly string[] Domains =
    [
        "example.com", "WWW.Example.ORG", ".suffix.net", "*.wild.io", "keyword:tracker", "domain_keyword:ads",
        "domain_suffix:corp.example", "domain:full.example", "full:exact.example", "https://url.example/path?q=1",
        "  spaced.example  ", "# comment", "", "bad domain", "under_score.example", "xn--bcher-kva.example", "localhost",
        "example.com", "1.2.3.4", "trailing.dot.example."
    ];

    public static readonly string[] Ips =
    [
        "10.0.0.0/8", "192.168.1.7", "192.168.1.7/24", "2001:db8::/32", "2001:db8::1", "::1/128", "0.0.0.0/0",
        "300.1.1.1", "10.0.0.0/33", "fe80::/129", "not-an-ip", "", "# comment", " 172.16.0.0/12 ", "10.0.0.0/8"
    ];

    public static List<SplitAppRule> Apps() =>
    [
        App("linux", "chromium", "/usr/lib/chromium/chromium"),
        App("linux", "firefox"),
        App("linux", "", "/opt/tool/Tool"),
        App("linux", "disabled-app", "/usr/bin/disabled", enabled: false),
        App("linux", " ", " "),
        App("linux", "Chromium", "/usr/lib/chromium/chromium"),
        App("windows", "Chrome.EXE", @"C:\Program Files\Google\Chrome\Application\chrome.exe"),
        App("android", "org.mozilla.firefox"),
    ];

    public static List<SplitRuleDictionary> Dicts() =>
    [
        Dict("d1", true, Domains, Ips),
        Dict("d2", true, ["second.example", "keyword:video"], ["203.0.113.0/24"]),
        Dict("d3", false, ["disabled.example"], ["198.51.100.0/24"]),
    ];

    public static readonly (string Name, Func<SplitTunnelSettings?> Make)[] Splits =
    [
        ("null", () => null),
        ("default-object", () => new SplitTunnelSettings()),
        ("disabled-with-rules", () => new SplitTunnelSettings { Enabled = false, Apps = Apps(), Dictionaries = Dicts() }),
        ("enabled-empty", () => new SplitTunnelSettings { Enabled = true }),
        ("apps-exclude", () => new SplitTunnelSettings { Enabled = true, AppMode = SplitTunnelMode.Exclude, Apps = Apps() }),
        ("apps-include", () => new SplitTunnelSettings { Enabled = true, AppMode = SplitTunnelMode.Include, Apps = Apps() }),
        ("domains-exclude", () => new SplitTunnelSettings { Enabled = true, DomainMode = SplitTunnelMode.Exclude, Dictionaries = Dicts() }),
        ("domains-include", () => new SplitTunnelSettings { Enabled = true, DomainMode = SplitTunnelMode.Include, Dictionaries = Dicts() }),
        ("apps-include+domains-exclude", () => new SplitTunnelSettings { Enabled = true, AppMode = SplitTunnelMode.Include, DomainMode = SplitTunnelMode.Exclude, Apps = Apps(), Dictionaries = Dicts() }),
        ("apps-exclude+domains-include", () => new SplitTunnelSettings { Enabled = true, AppMode = SplitTunnelMode.Exclude, DomainMode = SplitTunnelMode.Include, Apps = Apps(), Dictionaries = Dicts() }),
        ("apps-include+domains-include", () => new SplitTunnelSettings { Enabled = true, AppMode = SplitTunnelMode.Include, DomainMode = SplitTunnelMode.Include, Apps = Apps(), Dictionaries = Dicts() }),
        ("legacy-mode-include", () => new SplitTunnelSettings { Enabled = true, Mode = SplitTunnelMode.Include, Apps = Apps(), Dictionaries = Dicts() }),
        ("all-protections-off", () => new SplitTunnelSettings { Enabled = true, BypassLan = false, KillSwitch = false, BlockIpv6Leaks = false, BlockWebRtcLeaks = false, Apps = Apps(), Dictionaries = Dicts() }),
        ("only-disabled-dict", () => new SplitTunnelSettings { Enabled = true, DomainMode = SplitTunnelMode.Include, Dictionaries = [Dict("off", false, ["x.example"], ["10.1.0.0/16"])] }),
        ("builtin-defaults", () => { var s = new SplitTunnelSettings { Enabled = true }; s.EnsureDefaultDictionaries(); return s; }),
    ];

    public static readonly VlessOutboundConfig Vless = new("11111111-2222-3333-4444-555555555555", "/ws?ed=2048");

    public static readonly (string Name, Func<SingBoxPlatform, SplitTunnelSettings?, SingBoxBuildOptions> Make)[] Options =
    [
        ("minimal", (p, s) => new SingBoxBuildOptions(p, 1080, null, s)),
        ("ipv4-server", (p, s) => new SingBoxBuildOptions(p, 20800, "203.0.113.5", s,
            BypassIps: ["198.51.100.7", "2001:db8::7", "bogus"], ServerHostnames: ["moz.example.com", "MOZ.example.com"])),
        ("ipv6-server", (p, s) => new SingBoxBuildOptions(p, 20800, "2001:db8::5", s)),
        ("self-process", (p, s) => new SingBoxBuildOptions(p, 1080, "203.0.113.5", s,
            SelfProcessPath: p == SingBoxPlatform.Windows ? @"C:\Program Files\MozVPN\Moz_Avalonia.exe" : "/opt/mozvpn/Moz_Avalonia",
            SelfProcessName: p == SingBoxPlatform.Windows ? "Moz_Avalonia.exe" : "Moz_Avalonia",
            SingBoxProcessPath: p == SingBoxPlatform.Windows ? @"C:\Users\u\AppData\Local\MozVpn\bin\sing-box.exe" : "/home/u/.local/share/MozVpn/bin/sing-box")),
        ("dns", (p, s) => new SingBoxBuildOptions(p, 1080, "203.0.113.5", s,
            AndroidDirectDnsServer: "9.9.9.9", LinuxDnsListenPort: 5353, LinuxDnsListenIpv6: true)),
        ("vless", (p, s) => new SingBoxBuildOptions(p, 1080, "203.0.113.5", s,
            VlessOutbound: Vless, ProxySocksInboundPort: 21000, ProxyHttpInboundPort: 21001)),
        ("everything", (p, s) => new SingBoxBuildOptions(p, 20800, "203.0.113.5", s,
            SelfProcessPath: "/opt/mozvpn/Moz_Avalonia", SelfProcessName: "Moz_Avalonia", AndroidDirectDnsServer: "1.1.1.1",
            BypassIps: ["198.51.100.7"], LinuxDnsListenPort: 53, LinuxDnsListenIpv6: false, VlessOutbound: Vless,
            ProxySocksInboundPort: 21000, ProxyHttpInboundPort: 21001, ServerHostnames: ["moz.example.com"],
            SingBoxProcessPath: "/opt/sing-box")),
    ];
}

static class Sections
{
    public static void Paths(Out o)
    {
        var sep = Path.DirectorySeparatorChar;
        string folder = $"{sep}MozVpn{sep}";
        string settings = new SettingsStore().Path;
        string bin = BinaryExtractorService.GetBinDirectory();
        string run = BinaryExtractorService.GetRunDirectory();
        string browserRoot = DesktopIntegrationService.BrowserProfileRoot;
        o.H("paths");
        o.L("settings=" + settings);
        o.L("bin=" + bin);
        o.L("run=" + run);
        o.L("browser-profiles=" + browserRoot);
        foreach (var (name, p) in new[] { ("settings", settings), ("bin", bin + sep), ("run", run + sep), ("browser-profiles", browserRoot + sep) })
            o.L($"{name} under MozVpn: {G.Show(p.Contains(folder, StringComparison.Ordinal))}");
        o.L("bin exists=" + G.Show(Directory.Exists(bin)) + " run exists=" + G.Show(Directory.Exists(run)));

        o.H("browser profiles");
        const string id = "0123456789abcdef0123456789abcdef";
        o.L("path(valid)=" + G.Try(() => DesktopIntegrationService.GetBrowserProfilePath(id)));
        o.L("path(upper)=" + G.Try(() => DesktopIntegrationService.GetBrowserProfilePath(id.ToUpperInvariant())));
        o.L("path(dashed)=" + G.Try(() => DesktopIntegrationService.GetBrowserProfilePath("01234567-89ab-cdef-0123-456789abcdef")));
        o.L("path(traversal)=" + G.Try(() => DesktopIntegrationService.GetBrowserProfilePath("../../etc")));
        o.L("list(before)=" + G.Try(() => DesktopIntegrationService.ListBrowserProfileFolders().Select(x => x.Id).OrderBy(x => x).ToArray()));
        var profileDir = DesktopIntegrationService.GetBrowserProfilePath(id);
        Directory.CreateDirectory(Path.Combine(profileDir, "Default"));
        File.WriteAllBytes(Path.Combine(profileDir, "Default", "Cookies"), new byte[1234]);
        File.WriteAllBytes(Path.Combine(profileDir, "Local State"), new byte[100]);
        Directory.CreateDirectory(Path.Combine(browserRoot, "not-a-guid"));
        o.L("list(after)=" + G.Try(() => DesktopIntegrationService.ListBrowserProfileFolders().Select(x => x.Id).OrderBy(x => x).ToArray()));
        o.L("size=" + G.Try(() => DesktopIntegrationService.GetBrowserProfileSize(id)));
        o.L("size(missing)=" + G.Try(() => DesktopIntegrationService.GetBrowserProfileSize("fedcba9876543210fedcba9876543210")));
        o.L("in-use=" + G.Try(() => DesktopIntegrationService.IsBrowserProfileInUse(id, out var pid) + "/" + G.Show(pid)));
        o.L("delete=" + G.Try(() => { DesktopIntegrationService.DeleteBrowserProfile(id); return Directory.Exists(profileDir); }));

        o.H("extracted binaries");
        o.L("supervisor=" + G.Try(() =>
        {
            var p = BinaryExtractorService.EnsureLinuxSupervisorScript();
            return p + " sha256=" + G.Sha(File.ReadAllBytes(p)) + " mode=" + File.GetUnixFileMode(p);
        }));
        o.L("sing-box=" + G.Try(() =>
        {
            var p = BinaryExtractorService.EnsureLinuxSingBoxExtracted();
            return p + " size=" + new FileInfo(p).Length + " sha256=" + G.Sha(File.ReadAllBytes(p)) + " mode=" + File.GetUnixFileMode(p);
        }));
        o.L("sing-box(again)=" + G.Try(BinaryExtractorService.EnsureLinuxSingBoxExtracted));
    }

    public static void Transports(Out o)
    {
        o.H("TransportNames");
        o.L($"VoMOverMZRoam={TransportNames.VoMOverMZRoam} VoMOverMPRoam={TransportNames.VoMOverMPRoam}");
        string?[] inputs = [null, "", "Reliable", "VoM", "vom", "VOM", "MZRoam", "mzroam", "MPRoam", "mproam", "VoM-MZRoam",
            "vom-mzroam", "VoM-MPRoam", "VOM-MPROAM", "Unreliable", "TCP", "BALETUN", "VoM MZRoam", " VoM", "MPRoam ", "Roam"];
        foreach (var t in inputs)
            o.L($"{G.Show(t),-12} IsVoM={G.Show(TransportNames.IsVoM(t))} IsMPRoam={G.Show(TransportNames.IsMPRoam(t))} IsRoam={G.Show(TransportNames.IsRoam(t))}");
    }

    public static void SplitRules(Out o)
    {
        o.H("ParseDomains");
        var d = SplitRuleParser.ParseDomains(Fixtures.Domains);
        o.L("exact=" + G.Show(d.Exact)).L("suffix=" + G.Show(d.Suffix)).L("keyword=" + G.Show(d.Keyword)).L("invalid=" + G.Show(d.Invalid));
        o.L("empty=" + G.Show(SplitRuleParser.ParseDomains([]).Exact));

        o.H("ParseIpCidrs");
        var ips = SplitRuleParser.ParseIpCidrs(Fixtures.Ips);
        o.L("valid=" + G.Show(ips.ValidCidrs)).L("invalid=" + G.Show(ips.Invalid));

        o.H("TryNormalizeCidr");
        foreach (var input in Fixtures.Ips.Concat(["10.1.2.3/8", "2001:db8:1::5/48", "1.2.3.4/32", "1.2.3.4/0", "/24", "1.2.3.4/", " 8.8.8.8 "]))
        {
            bool ok = SplitRuleParser.TryNormalizeCidr(input, out var normalized);
            o.L($"'{input}' -> {G.Show(ok)} '{normalized}'");
        }

        o.H("ImportPlainText / ExportPlainText");
        string[] texts =
        [
            "",
            "# header\nexample.com\n10.0.0.0/8\n\n.suffix.org\nkeyword:foo\n2001:db8::/32\nnot valid\n",
            "a.example\r\nb.example\r\n192.168.0.1\r\n",
            "   \n\t\n",
            "dup.example\ndup.example\n1.1.1.1\n1.1.1.1/32\n",
        ];
        string?[] names = ["My list", "", "  padded  ", null];
        for (int i = 0; i < texts.Length; i++)
        {
            var name = names[i % names.Length];
            var dict = G.Try(() =>
            {
                var imported = SplitRuleParser.ImportPlainText(name!, texts[i]);
                var exported = SplitRuleParser.ExportPlainText(imported);
                var again = SplitRuleParser.ImportPlainText(imported.Name, exported);
                return $"name={imported.Name} enabled={G.Show(imported.Enabled)} builtin={G.Show(imported.IsBuiltIn)} id={imported.Id}\n" +
                       $"domains={G.Show(imported.Domains)}\nips={G.Show(imported.IpCidrs)}\nexport:\n{exported}" +
                       $"roundtrip-equal={G.Show(again.Domains.SequenceEqual(imported.Domains) && again.IpCidrs.SequenceEqual(imported.IpCidrs))}";
            });
            o.L($"--- text {i} ---").L(dict);
        }

        o.H("SplitTunnelSettings behaviour");
        o.L("CurrentPlatformKey=" + SplitTunnelSettings.CurrentPlatformKey);
        foreach (var (name, make) in Fixtures.Splits)
        {
            var s = make();
            if (s is null) { o.L($"{name}: null, ShouldUseAndroidAllowedApps={G.Show(SingBoxConfigBuilder.ShouldUseAndroidAllowedApps(null))}"); continue; }
            o.L($"{name}: summary='{s.GetSummary()}' hasNetworkRules={G.Show(s.HasActiveNetworkRules())} " +
                $"activeApps={G.Show(s.GetActiveAppsForCurrentPlatform().Select(a => a.Identifier + "@" + a.ExecutablePath))} " +
                $"activeDicts={G.Show(s.GetActiveDictionaries().Select(x => x.Id))} androidAllowedApps={G.Show(SingBoxConfigBuilder.ShouldUseAndroidAllowedApps(make()))}");
            var clone = s.Clone();
            o.L($"  clone={Js.Ser(clone)}");
            o.L($"  after-clone mode={G.Show(s.Mode)} app={s.AppMode} domain={s.DomainMode}");
            var fresh = make()!;
            fresh.EnsureDefaultDictionaries();
            o.L($"  ensure-defaults={G.Show(fresh.Dictionaries.Select(x => x.Id + ":" + x.Name + ":" + x.Enabled + ":" + x.IsBuiltIn + ":" + string.Join(",", x.Domains)))}");
        }
    }

    public static void SingBox(Out o)
    {
        foreach (var platform in Enum.GetValues<SingBoxPlatform>())
            foreach (var (splitName, makeSplit) in Fixtures.Splits)
                foreach (var (optName, makeOptions) in Fixtures.Options)
                {
                    o.H($"Build platform={platform} split={splitName} options={optName}");
                    var split = makeSplit();
                    o.L(G.Try(() => SingBoxConfigBuilder.Build(makeOptions(platform, split))));
                    if (split is not null)
                        o.L($"split after build: mode={G.Show(split.Mode)} app={split.AppMode} domain={split.DomainMode}");
                }

        o.H("BuildVoMProxyOnly");
        o.L(G.Try(() => SingBoxConfigBuilder.BuildVoMProxyOnly(20900, 21000, 21001, Fixtures.Vless)));
        o.L(G.Try(() => SingBoxConfigBuilder.BuildVoMProxyOnly(1, 65535, 0, new VlessOutboundConfig("", ""))));

        o.H("constants");
        o.L($"{SingBoxConfigBuilder.DesktopTunIpv4} {SingBoxConfigBuilder.AndroidTunIpv4} {SingBoxConfigBuilder.TunIpv6}");

        o.H("internal helpers");
        var hostnames = typeof(SingBoxConfigBuilder).GetMethod("GetServerHostnames", BindingFlags.NonPublic | BindingFlags.Static);
        foreach (var server in new[] { "", "http://203.0.113.5:6889/", "https://moz.example.com/", "moz.example.com:6889", "wss://a.example/x",
                     "moz.example.com#seed=abc", "[2001:db8::1]:80", "http://localhost/", "garbage value" })
            o.L($"GetServerHostnames('{server}')=" + G.Try(() => hostnames!.Invoke(null, [server])));
        var regexes = typeof(SingBoxConfigBuilder).GetMethod("WindowsProcessRegexes", BindingFlags.NonPublic | BindingFlags.Static);
        o.L("WindowsProcessRegexes=" + G.Try(() => regexes!.Invoke(null, [
            new[] { @"C:\Program Files\App (x86)\a+b.exe", @"c:\tools\Tool.EXE", @"C:\Program Files\App (x86)\a+b.exe" },
            new[] { "Chrome.EXE", "chrome.exe", "weird[name].exe", "" } ])));
    }

    public static void Json(Out o)
    {
        o.H("defaults");
        o.L("AppSettings=" + Js.Ser(new AppSettings()));
        o.L("ConnectionProfile=" + Js.Ser(new ConnectionProfile()));
        o.L("SplitTunnelSettings=" + Js.Ser(new SplitTunnelSettings()));

        o.H("populated round trip");
        var full = Populated();
        var text = Js.Ser(full);
        o.L(text);
        var back = Js.De<AppSettings>(text)!;
        var again = Js.Ser(back);
        o.L("stable=" + G.Show(again == text));
        if (again != text) o.L(again);
        o.L("profile=" + Js.Ser(full.SavedProfiles[0]));
        o.L("split=" + Js.Ser(full.SplitTunnel));
        o.L("profile-roundtrip=" + Js.Ser(Js.De<ConnectionProfile>(Js.Ser(full.SavedProfiles[1]))));
        o.L("split-roundtrip=" + Js.Ser(Js.De<SplitTunnelSettings>(Js.Ser(full.SplitTunnel))));

        o.H("legacy and odd input");
        string[] inputs =
        [
            "{}",
            "{\"ServerAddress\":\"http://x/\",\"AutoConnectSavedProfiles\":true,\"IsSimpleMode\":false,\"UnknownField\":42," +
            "\"SplitTunnel\":{\"Enabled\":true,\"Mode\":1,\"Apps\":[{\"Platform\":\"linux\",\"Identifier\":\"x\"}]," +
            "\"Dictionaries\":[{\"Id\":\"d1\",\"Name\":\"n\",\"Domains\":[\"a.com\"]}]}," +
            "\"SavedProfiles\":[{\"Name\":\"p\",\"BrowserProfileId\":\"0123456789abcdef0123456789abcdef\",\"Transport\":\"MZRoam\"}]," +
            "\"EasyServerStats\":{\"MZRoam|http://a\":{\"Successes\":3,\"AverageConnectMs\":12.5,\"LastSuccessUtc\":\"2026-01-02T03:04:05+00:00\"}}}",
            "{\"SplitTunnel\":null,\"SavedProfiles\":null,\"CustomServers\":null,\"ConnectionTuning\":null,\"BrowserSessions\":null}",
            "{\"SplitTunnel\":{\"Mode\":\"Include\"}}",
            "{\"serveraddress\":\"lowercase-key\"}",
            "{\"MaxChannels\":\"32\"}",
            "[]",
            "not json",
            "",
        ];
        foreach (var input in inputs)
            o.L($"in : {input}").L("out: " + G.Try(() => Js.Ser(Js.De<AppSettings>(input))));

        o.H("SettingsStore file round trip (sandbox)");
        var store = new SettingsStore();
        o.L("load(missing)=" + G.Try(() => Js.Ser(store.LoadAsync().GetAwaiter().GetResult())));
        store.SaveAsync(full).GetAwaiter().GetResult();
        var fileText = File.ReadAllText(store.Path);
        o.L("file=" + fileText);
        o.L("load(saved) equal=" + G.Show(Js.Ser(store.LoadAsync().GetAwaiter().GetResult()) == Js.Ser(full)));
        o.L("tmp left=" + G.Show(File.Exists(store.Path + ".tmp")));
        File.WriteAllText(store.Path, "{ broken");
        o.L("load(corrupt)=" + G.Try(() => Js.Ser(store.LoadAsync().GetAwaiter().GetResult())));
        File.Delete(store.Path);

        o.H("real settings (read-only copy)");
        var copy = Environment.GetEnvironmentVariable("GOLDEN_SETTINGS_COPY");
        if (string.IsNullOrEmpty(copy) || !File.Exists(copy))
        {
            o.L("not provided");
        }
        else
        {
            var original = File.ReadAllText(copy);
            o.L("original sha256=" + G.Sha(original));
            o.L(G.Try(() =>
            {
                var settings = Js.De<AppSettings>(original)!;
                var reser = Js.Ser(settings);
                var twice = Js.Ser(Js.De<AppSettings>(reser)!);
                return $"profiles={settings.SavedProfiles.Count} sessions={settings.BrowserSessions.Count} dicts={settings.SplitTunnel?.Dictionaries.Count} " +
                       $"reserialized sha256={G.Sha(reser)} length={reser.Length} stable={G.Show(twice == reser)}";
            }));
        }
    }

    private static AppSettings Populated() => new()
    {
        ServerAddress = "http://203.0.113.5:6889/",
        StunServer = "stun.example.com:3478",
        HttpProxy = "http://127.0.0.1:8080",
        Transport = "MPRoam",
        MaxChannels = 7,
        RoamSeed = "seed-1",
        RoamPortCount = 33,
        RoamIntervalSeconds = 44,
        StreamRotateMinSeconds = 11,
        StreamRotateMaxSeconds = 22,
        StreamWsPath = "wss://a.example/mproam@sni=b.example",
        StreamTcpPort = 8443,
        VlessUuid = "uuid",
        VlessPath = "/vless",
        UseHttpProxy = true,
        ForceSymmetric = true,
        AggressivePortScan = true,
        HighJitterLink = true,
        SkipStun = true,
        AutoConnectSavedProfiles = true,
        IsEditorOpen = false,
        StunTestBatchSize = 5,
        StunTestTimeoutMs = 999,
        PreferredBrowser = "/usr/bin/chromium",
        BrowserSessions = [new BrowserSession { Id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Name = "Work", BrowserExecutable = "/usr/bin/chromium", BrowserName = "Chromium", LastUsedUtc = Fixtures.When }],
        BrowserSessionsInitialized = true,
        LastBrowserSessionId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        CustomServers = ["http://custom.example/", "roam.example#seed=x&ports=5"],
        CustomStunServers = ["stun.custom.example:19302"],
        CustomHttpProxies = ["http://p.example:3128"],
        SavedProfiles =
        [
            new ConnectionProfile
            {
                BrowserProfileId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", Name = "Röam ✓", ServerAddress = "roam.example", StunServer = "Auto",
                Transport = "MZRoam", MaxChannels = 64, RoamSeed = "s", RoamPortCount = 256, RoamIntervalSeconds = 3600,
                StreamRotateMinSeconds = 0, StreamRotateMaxSeconds = 0, StreamWsPath = "", StreamTcpPort = 0, AutoConnectAtLaunch = true,
                ServerAlias = "alias", StunSpoofLocalAddr = "10.0.0.2:5000", StunSpoofPublicAddr = "203.0.113.9:6000", StunSpoofNatType = "FullCone"
            },
            new ConnectionProfile
            {
                BrowserProfileId = "cccccccccccccccccccccccccccccccc", Name = "VoM", ServerAddress = "http://v.example/", Transport = "VoM",
                VlessUuid = "u", VlessPath = "/p", HighJitterLink = true, SkipStun = true, ForceSymmetric = true, AggressivePortScan = true,
                UseHttpProxy = true, HttpProxy = "http://proxy:1"
            },
        ],
        SuccessfulStuns = ["stun1.example:3478", "stun2.example:3478"],
        IsSimpleMode = true,
        EasySelectedServerKey = "MZRoam|http://a.example",
        EasyUseTun = false,
        EasyServerStats = new()
        {
            ["MZRoam|http://a.example"] = new EasyServerStats { Successes = 4, Failures = 2, ConsecutiveFailures = 1, AverageConnectMs = 1234.5, LastConnectMs = 999.25, LastSuccessUtc = Fixtures.When, LastFailureUtc = Fixtures.When.AddDays(-1) },
            ["Reliable|http://b.example"] = new EasyServerStats(),
        },
        AndroidTunRecoveryNoticeSeen = true,
        SplitTunnel = new SplitTunnelSettings
        {
            Enabled = true, Mode = SplitTunnelMode.Include, AppMode = SplitTunnelMode.Exclude, DomainMode = SplitTunnelMode.Include,
            BypassLan = false, KillSwitch = false, BlockIpv6Leaks = false, BlockWebRtcLeaks = false,
            Apps = [Fixtures.App("linux", "chromium", "/usr/bin/chromium", flatpak: "org.chromium.Chromium"), Fixtures.App("android", "pkg", enabled: false)],
            Dictionaries = [Fixtures.Dict("x1", true, ["a.example", ".b.example"], ["10.0.0.0/8"]), Fixtures.Dict("x2", false, [], [])],
        },
        ConnectionTuning = new ConnectionTuningSettings { HighJitterLink = true },
    };

    public static void Catalogs(Out o)
    {
        o.H("EasyServerCatalog.Load");
        foreach (var server in EasyServerCatalog.Load())
            DumpEasy(o, server);

        o.H("EasyServerCatalog.Parse edge cases");
        string[] inputs =
        [
            "{\"servers\":[]}",
            "{}",
            "// leading comment\n{\"servers\":[{\"name\":\"A\",\"url\":\"http://a/\",},],} // trailing",
            "{\"servers\":[{\"name\":\"B\",\"url\":\" b.example/ \",\"protocol\":\"MPRoam\",\"maxChannels\":999,\"roamPorts\":0,\"roamIntervalSeconds\":99999,\"tcpPort\":70000,\"httpProxy\":\"http://p:1\"}]}",
            "{\"servers\":[{\"name\":\"C\",\"url\":\"c\",\"protocol\":\"VoM-MPRoam\",\"wsPath\":\"\",\"stun\":\"\",\"maxChannels\":-5,\"tcpPort\":-1,\"vlessUuid\":\"u\",\"vlessPath\":\"/v\"}]}",
            "{\"servers\":[{\"name\":\"D\",\"url\":\"d\",\"protocol\":\"VoM-MZRoam\",\"roamSeed\":\"seed\",\"stunSpoofNatType\":\"Symmetric\",\"stunSpoofLocalAddr\":\"1.1.1.1:1\",\"stunSpoofPublicAddr\":\"2.2.2.2:2\"}]}",
            "{\"servers\":null}",
            "{\"servers\":[null]}",
            "{\"Servers\":[{\"Name\":\"case\"}]}",
            "{\"servers\":[{\"name\":\"E\",\"url\":\"e\",\"unknown\":true,\"skipStun\":true,\"forceSymmetric\":true}]}",
            "not json",
            "",
        ];
        foreach (var input in inputs)
        {
            o.L("in : " + input.Replace("\n", "\\n"));
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
                var servers = EasyServerCatalog.Parse(stream);
                o.L("count=" + servers.Count);
                foreach (var server in servers) DumpEasy(o, server);
            }
            catch (Exception ex) { o.L("EXCEPTION " + ex.GetType().Name); }
        }

        o.H("ResourceCatalog");
        foreach (var name in new[] { "StunList.txt", "ServerList.txt" })
        {
            var lines = ResourceCatalog.Load(name);
            o.L($"{name}: {lines.Count} lines");
            foreach (var line in lines) o.L("  " + line);
        }
        o.L("missing: " + G.Try(() => ResourceCatalog.Load("NoSuchResource.txt")));
        o.L("LoadServers:");
        foreach (var server in ResourceCatalog.LoadServers()) o.L("  " + G.Props(server));
    }

    private static void DumpEasy(Out o, EasyServer server)
    {
        o.L($"  {G.Props(server)}");
        o.L($"    profile={Js.Ser(server.ToProfile())}");
    }

    public static void Resolver(Out o)
    {
        var fx = Path.Combine(G.Sandbox, "fx", "bin");
        Directory.CreateDirectory(fx);
        string Elf(string path, int size)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = new byte[size];
            bytes[0] = 0x7F; bytes[1] = (byte)'E'; bytes[2] = (byte)'L'; bytes[3] = (byte)'F';
            File.WriteAllBytes(path, bytes);
            File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
            return path;
        }
        string Script(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
            return path;
        }

        var real = Elf(Path.Combine(fx, "realprog"), 4096);
        var link = Path.Combine(fx, "link-to-real");
        if (!File.Exists(link)) File.CreateSymbolicLink(link, "realprog");
        var wrap = Script(Path.Combine(fx, "wrap.sh"), "#!/bin/sh\nHERE=\"$(dirname \"$(readlink -f \"$0\")\")\"\nexec \"$HERE/realprog\" \"$@\"\n");
        var wrap2 = Script(Path.Combine(fx, "wrap2.sh"), $"#!/bin/bash\n# second hop\nexec -a foo \"{wrap}\" --flag \"$@\"\n");
        var brave = Script(Path.Combine(fx, "brave.sh"), $"#!/bin/bash\nAPP='{fx}'\n\"$APP/realprog\" \"$@\" || true\n");
        var selfLoop = Path.Combine(fx, "loop.sh");
        Script(selfLoop, $"#!/bin/sh\nexec \"{selfLoop}\"\n");
        var noExec = Script(Path.Combine(fx, "noexec.sh"), "#!/bin/sh\necho hello\n");
        var text = Path.Combine(fx, "plain.txt");
        File.WriteAllText(text, "just text");
        var envWrap = Script(Path.Combine(fx, "env.sh"), $"#!/usr/bin/env bash\nexport X=1\nexec env X=2 \"{real}\"\n");
        var varChain = Script(Path.Combine(fx, "vars.sh"), $"#!/bin/sh\nBASE=\"{G.Sandbox}/fx\"\nBIN=\"$BASE/bin\"\nexec \"${{BIN}}/realprog\" \"$@\"\n");

        o.H("FollowLauncher");
        foreach (var p in new[] { null, "", "   ", real, link, wrap, wrap2, brave, selfLoop, noExec, text, envWrap, varChain,
                     Path.Combine(fx, "missing"), "relative/path" })
            o.L($"{G.Show(p)} -> {G.Try(() => LinuxExecutableResolver.FollowLauncher(p))}");

        // Fake Flatpak installations under the sandbox HOME (~/.local/share/flatpak/app/<id>/current/active).
        var flatpakRoot = Path.Combine(G.Sandbox, "home", ".local", "share", "flatpak", "app");
        string App(string id) => Path.Combine(flatpakRoot, id, "current", "active");
        Elf(Path.Combine(App("org.golden.App"), "files", "bin", "app"), 8192);
        Elf(Path.Combine(App("org.golden.App"), "files", "bin", "helper"), 2048);
        Elf(Path.Combine(App("org.golden.App"), "files", "lib", "huge"), 65536);
        Elf(Path.Combine(App("org.golden.App"), "files", "bin", "libfoo.so.1"), 32768);
        Script(Path.Combine(App("org.golden.App"), "files", "bin", "launch.sh"), "#!/bin/sh\nexec /app/bin/app \"$@\"\n");
        File.WriteAllText(Path.Combine(App("org.golden.App"), "metadata"), "[Application]\nname=org.golden.App\ncommand=launch.sh\n");
        Elf(Path.Combine(App("org.golden.NoCmd"), "files", "extra", "deep", "main"), 16384);
        Elf(Path.Combine(App("org.golden.NoCmd"), "files", "bin", "small"), 1024);
        Script(Path.Combine(App("org.golden.Zypak"), "files", "bin", "zypak-wrapper"), "#!/bin/sh\nexec zypak-helper host - \"$@\"\n");
        Elf(Path.Combine(App("org.golden.Zypak"), "files", "chrome", "chrome"), 20000);
        File.WriteAllText(Path.Combine(App("org.golden.Zypak"), "metadata"), "[Application]\ncommand=zypak-wrapper\n");

        o.H("ResolveFlatpak");
        foreach (var (id, cmd) in new (string, string?)[]
                 {
                     ("org.golden.App", null), ("org.golden.App", "app"), ("org.golden.App", "/app/bin/launch.sh"), ("org.golden.App", "missing"),
                     ("org.golden.NoCmd", null), ("org.golden.Zypak", null), ("org.golden.Zypak", "zypak-wrapper"),
                     ("org.none.Installed", null), ("../escape", null), ("a/b", null), ("", null)
                 })
            o.L($"{id} {G.Show(cmd)} -> {G.Try(() => LinuxExecutableResolver.ResolveFlatpak(id, cmd))}");
        o.L("FindRunningFlatpakExecutables(org.golden.App)=" + G.Try(() => LinuxExecutableResolver.FindRunningFlatpakExecutables("org.golden.App")));
        var filesDir = typeof(LinuxExecutableResolver).GetMethod("FlatpakFilesDir", BindingFlags.NonPublic | BindingFlags.Static);
        foreach (var id in new[] { "org.golden.App", "org.none.Installed", "..", "x/y", " " })
            o.L($"FlatpakFilesDir({id})=" + G.Try(() => filesDir!.Invoke(null, [id])));

        o.H("ExpandForTunnel");
        o.L("null=" + G.Try(() => LinuxExecutableResolver.ExpandForTunnel(null)));
        var disabled = new SplitTunnelSettings { Enabled = false, Apps = [Fixtures.App("linux", "w", wrap)] };
        o.L("disabled same instance=" + G.Show(ReferenceEquals(LinuxExecutableResolver.ExpandForTunnel(disabled), disabled)));
        var split = new SplitTunnelSettings
        {
            Enabled = true,
            Mode = SplitTunnelMode.Include,
            Apps =
            [
                Fixtures.App("linux", "wrap.sh", wrap),
                Fixtures.App("linux", "wrap2.sh", wrap2),
                Fixtures.App("linux", "realprog", real),
                Fixtures.App("linux", "", null, flatpak: "org.golden.App"),
                Fixtures.App("linux", "nocmd", null, flatpak: "org.golden.NoCmd"),
                Fixtures.App("linux", "off", brave, enabled: false),
                Fixtures.App("windows", "w.exe", @"C:\w.exe"),
                Fixtures.App("linux", "firefox"),
            ],
            Dictionaries = [Fixtures.Dict("k", true, ["keep.example"], [])]
        };
        var before = Js.Ser(split);
        var expanded = LinuxExecutableResolver.ExpandForTunnel(split);
        o.L("expanded=" + Js.Ser(expanded));
        o.L("input unchanged=" + G.Show(Js.Ser(split) == before) + " new instance=" + G.Show(!ReferenceEquals(expanded, split)));
    }

    public static async Task ViewModelHelpers(Out o)
    {
        o.H("ConnectionViewModel");
        var mpLine = typeof(ConnectionViewModel).GetMethod("BuildMPRoamServerLine", BindingFlags.NonPublic | BindingFlags.Instance)!;
        string[] servers = ["roam.example", "roam.example#seed=lineSeed&ports=12", "http://roam.example:6889/", "  roam.example  ", "roam.example#seed=a%20b"];
        string[] seeds = ["", "  mySeed  ", "seed with space&=?"];
        string[] wsPaths = ["", "/mproam", "mproam", "//double", "ws://h.example/p", "WSS://H.example/p@sni=s.example@host=h2@insecure", "  /padded  "];
        int[] tcpPorts = [0, 443, 65535, 65536, -1];
        int ordinal = 0;
        foreach (var transport in new[] { "MPRoam", "VoM-MPRoam" })
            foreach (var server in servers)
                foreach (var seed in seeds)
                    foreach (var ws in wsPaths)
                        foreach (var tcp in tcpPorts)
                        {
                            if (ordinal++ % 3 != 0 && tcp != 0 && ws.Length > 0) continue; // keep the matrix readable
                            var profile = new ConnectionProfile { Transport = transport, ServerAddress = server, RoamSeed = seed, StreamWsPath = ws, StreamTcpPort = tcp };
                            var vm = Make(profile, 0);
                            o.L($"{transport} '{server}' seed='{seed}' ws='{ws}' tcp={tcp} -> {G.Try(() => mpLine.Invoke(vm, [server]))}");
                            await Dispose(vm);
                        }

        foreach (var (profile, ord) in new (ConnectionProfile, int)[]
                 {
                     (new ConnectionProfile { Name = "", Transport = "Reliable", BrowserProfileId = "not-a-guid" }, 0),
                     (new ConnectionProfile { Name = "  ", Transport = "VoM", BrowserProfileId = "dddddddddddddddddddddddddddddddd" }, 4),
                     (new ConnectionProfile { Name = "Named", Transport = "VoM-MZRoam", VlessUuid = " u ", VlessPath = " /p " }, 1),
                     (new ConnectionProfile { Name = "Roam", Transport = "MZRoam" }, 2),
                 })
        {
            var vm = Make(profile, ord);
            o.L($"name='{vm.Name}' transport={vm.Transport} server='{vm.ServerAddress}' vom={G.Show(vm.IsVoM)} mproam={G.Show(vm.IsMPRoam)} roam={G.Show(vm.IsRoam)} " +
                $"vless={G.Show(vm.VlessOutbound)} socks={vm.SocksPort} http={vm.HttpPort} socksAddr={vm.SocksAddress} httpAddr={vm.HttpAddress} " +
                $"browserId={vm.Profile.BrowserProfileId} connected={G.Show(vm.IsConnected)} background={G.Show(vm.IsBackgroundAttempt)}");
            await Dispose(vm);
        }

        o.H("VlessOutboundConfig.FromProfile");
        foreach (var p in new[] { new ConnectionProfile(), new ConnectionProfile { VlessUuid = "  x  ", VlessPath = " /y " }, new ConnectionProfile { VlessUuid = " ", VlessPath = "" } })
            o.L(G.Show(VlessOutboundConfig.FromProfile(p)));
        o.L($"defaults {VlessDefaults.DefaultUuid} {VlessDefaults.DefaultWsPath}");

        o.H("LinkStatRow.Compact");
        foreach (var v in new double[] { 0, 1, 999, 1000, 1023, 1024, 1536, 10_000, 1_048_575, 1_048_576, 5.5e6, 1e9, 1.5e12, -1, double.NaN })
            o.L($"{v.ToString(CultureInfo.InvariantCulture)} -> {G.Try(() => LinkStatRow.Compact(v))}");

        o.H("StunProbeService.IsCandidate");
        foreach (var s in new[] { null, "", " ", "Auto", "auto", "AUTO", "stun.example:3478", "Auto " })
            o.L($"{G.Show(s)} -> {G.Show(StunProbeService.IsCandidate(s))}");

        o.H("BrowserSessionsViewModel.FormatSize");
        var format = typeof(BrowserSessionsViewModel).GetMethod("FormatSize", BindingFlags.NonPublic | BindingFlags.Static);
        foreach (var v in new long[] { 0, 1, 1023, 1024, 1_048_575, 1_048_576, 1_073_741_824, 5_368_709_120, -5 })
            o.L($"{v} -> {G.Try(() => format!.Invoke(null, [v]))}");

        o.H("MainViewModel.DescribeTunFailure");
        var describe = typeof(MainViewModel).GetMethod("DescribeTunFailure", BindingFlags.NonPublic | BindingFlags.Static);
        foreach (var ex in new Exception[]
                 {
                     new InvalidOperationException("TUN needs Administrator rights"), new Exception("blocked by Application Control policy"),
                     new TimeoutException("adapter"), new Exception("sing-box exited with code 1"), new Exception("something else")
                 })
            o.L($"{ex.GetType().Name}: {ex.Message} -> {G.Try(() => describe!.Invoke(null, [ex]))}");

        o.H("EasyServer keys and labels");
        foreach (var proto in new[] { "Reliable", "MZRoam", "MPRoam", "VoM", "VoM-MZRoam", "VoM-MPRoam", "TCP", "" })
        {
            var e = new EasyServer { Name = "N", Url = " http://k.example/ ", Protocol = proto };
            o.L($"{proto}: key={e.Key} label={e.ProtocolLabel} profile={Js.Ser(e.ToProfile())}");
        }
    }

    private static ConnectionViewModel Make(ConnectionProfile profile, int ordinal) =>
        new(profile, ordinal, () => Task.FromResult("Auto"), _ => Task.CompletedTask, () => true, (_, _) => { }, (41000 + ordinal, 42000 + ordinal));

    private static async Task Dispose(ConnectionViewModel vm)
    {
        if (vm is IAsyncDisposable d) await d.DisposeAsync();
    }
}
