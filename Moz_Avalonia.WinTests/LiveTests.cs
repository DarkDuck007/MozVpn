using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Moz_Avalonia.Models;
using Moz_Avalonia.Services;
using Moz_Avalonia.Services.Vpn;

namespace Moz_Avalonia.WinTests;

/// <summary>
/// Live Wintun tests (administrator). The harness plays MozVPN: it runs the local SOCKS5 "Moz" port that sing-box
/// forwards to, and that SOCKS server dials out directly, so the machine keeps internet even in full-tunnel tests.
/// Its own outbound sockets must bypass the TUN through the self anti-loop rule, so that rule is exercised for real.
/// Safety: every test stops the tunnel in finally, helpers sit in a kill-on-close job, and run-live.ps1 adds a watchdog.
/// </summary>
public static class LiveTests
{
    private static readonly string Curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
    private static string Curl2 => Path.Combine(Paths.Scratch, "curl2.exe"); // same binary, different name: "another app"
    private const string PeerIp = "203.0.113.7"; // TEST-NET-3: stands in for the Moz UDP peer
    private const string UrlA = "https://www.example.com/";
    private const string UrlB = "https://www.wikipedia.org/";

    public static IEnumerable<TestCase> All()
    {
        yield return new("live: preflight (admin, no stale MozTun, direct baseline works)", Preflight);
        yield return new("live: full tunnel routes apps + DNS through Moz, blocks UDP leaks, keeps peer route direct", FullTunnel);
        yield return new("live: app INCLUDE (rule typed 'CURL.EXE') tunnels only curl.exe", AppInclude);
        yield return new("live: app EXCLUDE bypasses curl.exe, tunnels other apps", AppExclude);
        yield return new("live: domain INCLUDE tunnels only listed domain", DomainInclude);
        yield return new("live: domain EXCLUDE bypasses listed domain", DomainExclude);
        yield return new("live: domain EXCLUDE works for a real browser (Edge, large post-quantum ClientHello)", BrowserDomainExclude);
        yield return new("live: applying split settings while connected (restart x4) keeps app alive + tunnel working", RestartWhileRunning);
        yield return new("live: stop restores routing (adapter gone, direct internet works)", StopRestores);
        yield return new("live: app crash with TUN up -> sing-box + adapter removed, internet restored", CrashRestoresInternet);
    }

    // ------------------------------------------------------------------ infrastructure

    private sealed class FakeMozSocks : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        public readonly ConcurrentQueue<string> Destinations = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public FakeMozSocks()
        {
            _listener.Start();
            _ = AcceptLoop();
        }

        public void Clear() { while (Destinations.TryDequeue(out _)) { } }
        public bool Saw(string hostOrIp, int port) => Destinations.Contains($"{hostOrIp}:{port}");

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
                _ = Handle(c);
            }
        }

        private async Task Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var s = client.GetStream();
                    var buf = new byte[512];
                    await s.ReadExactlyAsync(buf, 0, 2);
                    await s.ReadExactlyAsync(buf, 0, buf[1]);
                    await s.WriteAsync(new byte[] { 5, 0 });
                    await s.ReadExactlyAsync(buf, 0, 4); // VER CMD RSV ATYP
                    if (buf[1] != 1) return; // CONNECT only, like Moz
                    string host;
                    switch (buf[3])
                    {
                        case 1: await s.ReadExactlyAsync(buf, 0, 4); host = new IPAddress(buf.AsSpan(0, 4)).ToString(); break;
                        case 4: await s.ReadExactlyAsync(buf, 0, 16); host = new IPAddress(buf.AsSpan(0, 16)).ToString(); break;
                        case 3: await s.ReadExactlyAsync(buf, 0, 1); int n = buf[0]; await s.ReadExactlyAsync(buf, 0, n); host = System.Text.Encoding.ASCII.GetString(buf, 0, n); break;
                        default: return;
                    }
                    await s.ReadExactlyAsync(buf, 0, 2);
                    int port = buf[0] << 8 | buf[1];
                    Destinations.Enqueue($"{host}:{port}");

                    using var upstream = new TcpClient();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try { await upstream.ConnectAsync(host, port, cts.Token); }
                    catch { await s.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 }); return; }
                    await s.WriteAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
                    var u = upstream.GetStream();
                    await Task.WhenAny(s.CopyToAsync(u), u.CopyToAsync(s));
                }
                catch { }
            }
        }

        public void Dispose() { _cts.Cancel(); _listener.Stop(); }
    }

    private static FakeMozSocks? _socks;
    private static FakeMozSocks Socks => _socks ??= new FakeMozSocks();

    private static string _lastCurlError = "";

    private static async Task<(bool Ok, string RemoteIp)> CurlAsync(string exe, string url)
    {
        var sw = Stopwatch.StartNew();
        var (code, output) = await Exec.RunAsync(exe, ["-sS", "-o", "NUL", "--max-time", "12", "-w", "\n%{http_code} %{remote_ip}", url], TimeSpan.FromSeconds(20));
        var lines = output.Trim().Split('\n');
        var parts = lines[^1].Trim().Split(' ');
        bool ok = code == 0 && parts.Length == 2 && (parts[0].StartsWith('2') || parts[0].StartsWith('3'));
        _lastCurlError = ok ? "" : $"curl exit {code} after {sw.ElapsedMilliseconds} ms: {output.Trim().Replace('\n', ' ')}";
        return (ok, parts.Length == 2 ? parts[1] : "");
    }

    /// <summary>NTP query from powershell.exe: real UDP from a non-self process. True if a reply came back.</summary>
    private static async Task<bool> UdpNtpWorksAsync()
    {
        const string script = "$u=New-Object Net.Sockets.UdpClient;$u.Client.ReceiveTimeout=4000;$b=New-Object byte[] 48;$b[0]=0x1B;" +
                              "[void]$u.Send($b,48,'time.cloudflare.com',123);$ep=New-Object Net.IPEndPoint([Net.IPAddress]::Any,0);" +
                              "try{[void]$u.Receive([ref]$ep);'REPLY'}catch{'NOREPLY'}";
        var (_, output) = await Exec.RunAsync(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-Command", script], TimeSpan.FromSeconds(20));
        return output.Contains("REPLY") && !output.Contains("NOREPLY");
    }

    /// <summary>
    /// True while a MozTun adapter is up or any route still points at it. (After teardown Windows can briefly list a
    /// non-present ghost with OperationalStatus Unknown; that carries no traffic and is not a leak.)
    /// </summary>
    private static bool MozTunExists()
    {
        var nics = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.Name == "MozTun").ToList();
        if (nics.Any(n => n.OperationalStatus == OperationalStatus.Up))
            return true;
        var (_, routes) = Exec.RunAsync(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-Command", "@(Get-NetRoute -InterfaceAlias MozTun -ErrorAction SilentlyContinue).Count"], TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        return int.TryParse(routes.Trim(), out int n2) && n2 > 0;
    }

    private static async Task<string> InterfaceForAsync(string ip)
    {
        var (_, o) = await Exec.RunAsync(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-Command", $"(Find-NetRoute -RemoteIPAddress {ip} | Select-Object -First 1).InterfaceAlias"], TimeSpan.FromSeconds(20));
        return o.Trim();
    }

    private static async Task WithTunnelAsync(SplitTunnelSettings? split, Func<Task> body, string server = "https://198.51.100.20/")
    {
        await using var backend = new WindowsVpnBackend();
        try
        {
            Socks.Clear();
            await backend.StartAsync(server, Socks.Port, split, PeerIp);
            Assert.True(backend.IsRunning, "backend not running after StartAsync");
            Assert.True(MozTunExists(), "MozTun adapter missing");
            await Task.Delay(1500); // let Windows settle routes/DNS on the new adapter
            await body();
        }
        finally
        {
            await backend.StopAsync();
        }
    }

    private static SplitTunnelSettings Split(Action<SplitTunnelSettings> f)
    {
        var s = new SplitTunnelSettings { Enabled = true };
        f(s);
        return s;
    }

    private static async Task AssertTunneled(string exe, string url, bool expectTunneled)
    {
        var (ok, ip) = await CurlAsync(exe, url);
        Assert.True(ok, $"{Path.GetFileName(exe)} {url} failed ({_lastCurlError}); destinations seen: {string.Join(", ", Socks.Destinations.Take(20))}");
        bool tunneled = Socks.Saw(ip, 443);
        Assert.True(tunneled == expectTunneled,
            $"{Path.GetFileName(exe)} -> {url} ({ip}) expected {(expectTunneled ? "THROUGH Moz" : "DIRECT")} but was {(tunneled ? "through Moz" : "direct")}");
    }

    // ------------------------------------------------------------------ tests

    private static async Task Preflight()
    {
        using var id = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
            throw new SkipException("not elevated");
        Assert.True(!MozTunExists(), "a MozTun adapter already exists (stale sing-box?)");
        Assert.True(Process.GetProcessesByName("sing-box").Length == 0, "sing-box.exe already running");
        File.Copy(Curl, Curl2, overwrite: true);
        Assert.True((await CurlAsync(Curl, UrlA)).Ok, "direct baseline curl failed: no internet before tests?");
        Assert.True(await UdpNtpWorksAsync(), "direct UDP (NTP) baseline failed");
    }

    private static Task FullTunnel() => WithTunnelAsync(null, async () =>
    {
        await AssertTunneled(Curl, UrlA, true);
        await AssertTunneled(Curl2, UrlB, true);
        // DNS: hijacked into sing-box, DoH to 8.8.8.8 through Moz
        Assert.True(Socks.Saw("8.8.8.8", 443), "tunnel DNS (DoH 8.8.8.8:443) never went through Moz");
        // Anti-loop: the SOCKS server (this process) dialed upstream directly; otherwise curl would have looped/timed out.
        Assert.True(!await UdpNtpWorksAsync(), "UDP (NTP) leaked outside the tunnel; Moz SOCKS cannot carry UDP so it must be rejected");
        string peerIf = await InterfaceForAsync(PeerIp);
        Assert.True(peerIf != "MozTun" && peerIf.Length > 0, $"Moz UDP peer {PeerIp} routed via '{peerIf}', must bypass MozTun");
    });

    private static Task AppInclude() => WithTunnelAsync(Split(s =>
    {
        s.AppMode = SplitTunnelMode.Include;
        s.Apps.Add(new SplitAppRule { Platform = "windows", Identifier = "CURL.EXE", DisplayName = "curl" });
    }), async () =>
    {
        await AssertTunneled(Curl, UrlA, true);
        await AssertTunneled(Curl2, UrlB, false);
        Assert.True(await UdpNtpWorksAsync(), "UDP from a non-included app must go direct");
    });

    private static Task AppExclude() => WithTunnelAsync(Split(s =>
    {
        s.AppMode = SplitTunnelMode.Exclude;
        s.Apps.Add(new SplitAppRule { Platform = "windows", Identifier = "curl.exe", ExecutablePath = Curl.ToUpperInvariant(), DisplayName = "curl" });
    }), async () =>
    {
        await AssertTunneled(Curl, UrlA, false);
        await AssertTunneled(Curl2, UrlB, true);
    });

    private static Task DomainInclude() => WithTunnelAsync(Split(s =>
    {
        s.DomainMode = SplitTunnelMode.Include;
        s.Dictionaries.Add(new SplitRuleDictionary { Name = "t", Domains = [".example.com"] });
    }), async () =>
    {
        await AssertTunneled(Curl2, UrlA, true);
        await AssertTunneled(Curl2, UrlB, false);
    });

    private static Task DomainExclude() => WithTunnelAsync(Split(s =>
    {
        s.DomainMode = SplitTunnelMode.Exclude;
        s.Dictionaries.Add(new SplitRuleDictionary { Name = "t", Domains = ["www.example.com"] });
    }), async () =>
    {
        await AssertTunneled(Curl2, UrlA, false);
        await AssertTunneled(Curl2, UrlB, true);
    });

    private const string EdgePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";

    /// <summary>Headless Edge fetch with a throwaway profile; returns the dumped page (api.ipify.org = egress IP).</summary>
    private static async Task<string> EdgeFetchAsync(string url)
    {
        string profile = Path.Combine(Paths.Scratch, "edge-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (_, output) = await Exec.RunAsync(EdgePath,
                ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
                 "--disable-extensions", "--user-data-dir=" + profile, "--dump-dom", url], TimeSpan.FromSeconds(40));
            return output;
        }
        finally
        {
            await Task.Delay(1000);
            try { Directory.Delete(profile, true); } catch { }
        }
    }

    private static async Task BrowserDomainExclude()
    {
        if (!File.Exists(EdgePath)) throw new SkipException("Edge not installed");
        var ipifyIps = (await Dns.GetHostAddressesAsync("api.ipify.org")).Select(a => a.ToString()).ToHashSet();
        await WithTunnelAsync(Split(s =>
        {
            s.DomainMode = SplitTunnelMode.Exclude;
            s.Dictionaries.Add(new SplitRuleDictionary { Name = "t", Domains = ["api.ipify.org"] });
        }), async () =>
        {
            // Headless Edge's --dump-dom output cannot be captured on Windows, so judge by sing-box's own routing log.
            var lines = new ConcurrentQueue<string>();
            void OnLog(object? _, string line) => lines.Enqueue(System.Text.RegularExpressions.Regex.Replace(line, @"\x1B\[[0-9;]*m", ""));
            MozUtil.Logger.OnNewLogArrived += OnLog;
            try { await EdgeFetchAsync("https://api.ipify.org/"); }
            finally { MozUtil.Logger.OnNewLogArrived -= OnLog; }

            var seen = Socks.Destinations.ToArray();
            bool tunneled = seen.Any(d => d.StartsWith("api.ipify.org:") || ipifyIps.Any(ip => d == ip + ":443"));
            Assert.True(!tunneled,
                $"Edge -> api.ipify.org went THROUGH Moz although the domain is excluded. Seen: {string.Join(", ", seen.Take(25))}");

            var log = lines.ToArray();
            bool direct = log.Any(l => l.Contains("outbound/direct[direct]: outbound connection to") && ipifyIps.Any(ip => l.Contains(ip + ":443")));
            Assert.True(direct, "Edge's api.ipify.org connection never reached the direct outbound (Edge did not use the tunnel, or sniffing failed).");
            var errors = log.Where(l => l.Contains("ERROR") && ipifyIps.Any(ip => l.Contains(ip))).Take(3).ToArray();
            Assert.True(errors.Length == 0, "direct connection to api.ipify.org failed: " + string.Join(" | ", errors));
        });
    }

    private static async Task RestartWhileRunning()
    {
        var mgr = new DesktopVpnServiceManager();
        try
        {
            Socks.Clear();
            await mgr.StartVpnAsync("live", Socks.Port, "https://198.51.100.20/", null, PeerIp);
            var variants = new[]
            {
                Split(s => { s.AppMode = SplitTunnelMode.Include; s.Apps.Add(new SplitAppRule { Platform = "windows", Identifier = "curl.exe" }); }),
                Split(s => { s.DomainMode = SplitTunnelMode.Exclude; s.Dictionaries.Add(new SplitRuleDictionary { Domains = ["www.wikipedia.org"] }); }),
                new SplitTunnelSettings { Enabled = false },
                Split(s => s.BypassLan = false),
            };
            foreach (var v in variants)
            {
                await mgr.RestartIfRunningAsync(v);
                Assert.True(mgr.IsVpnRunning, "tunnel not running after restart");
                await Task.Delay(1500);
                Socks.Clear();
                await AssertTunneled(Curl, UrlA, true); // curl is tunneled in all four variants
            }
            // If the stop path still broadcast CTRL_C we would not be alive to get here.
        }
        finally
        {
            await mgr.StopVpnAsync();
        }
    }

    private static async Task StopRestores()
    {
        await WithTunnelAsync(null, () => Task.CompletedTask);
        await Task.Delay(1000);
        Assert.True(!MozTunExists(), "MozTun still present after stop");
        Assert.True(Process.GetProcessesByName("sing-box").Length == 0, "sing-box still running after stop");
        Assert.True((await CurlAsync(Curl, UrlA)).Ok, "no direct internet after stop");
        Assert.True(await UdpNtpWorksAsync(), "no direct UDP after stop");
    }

    private static async Task CrashRestoresInternet()
    {
        string result = Path.Combine(Paths.Scratch, $"livecrash-{Guid.NewGuid():N}.txt");
        await LifecycleTests.RunChildAsync(TimeSpan.FromSeconds(60), "live-child", "crash", result, Socks.Port.ToString());
        string text = File.Exists(result) ? await File.ReadAllTextAsync(result) : "";
        Assert.True(text.Contains("UP"), "child never brought the tunnel up: " + text);

        var sw = Stopwatch.StartNew();
        while ((MozTunExists() || Process.GetProcessesByName("sing-box").Length > 0) && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(250);
        Assert.True(Process.GetProcessesByName("sing-box").Length == 0, "sing-box survived the app crash");
        Assert.True(!MozTunExists(), "MozTun adapter survived the app crash");
        await Task.Delay(1000);
        Assert.True((await CurlAsync(Curl, UrlA)).Ok, "internet not restored after the app crashed with TUN up");
    }

    // ------------------------------------------------------------------ child

    public static async Task<int> ChildMainAsync(string[] args)
    {
        if (args[0] == "crash")
        {
            var backend = new WindowsVpnBackend();
            await backend.StartAsync("https://198.51.100.20/", int.Parse(args[2]), null, PeerIp);
            await File.WriteAllTextAsync(args[1], "UP");
            Environment.FailFast("simulated MozVPN crash with TUN active");
        }
        return 2;
    }
}
