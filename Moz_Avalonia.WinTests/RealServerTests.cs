using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Moz.App.Core.Models;
using Moz.App.Core.Services.Vpn;
using MozUtil;
using MozUtil.NatUtils;

namespace Moz_Avalonia.WinTests;

/// <summary>
/// End-to-end against real Moz servers (JP-Mirai, falling back to JP-Oracle): a real MozManager runs inside this
/// process, exactly like inside the app, so the TUN anti-loop rules (self process, peer/server route exclusion) are
/// exercised with the actual LiteNetLib / MZRoam UDP sockets. Requires administrator for the TUN parts.
/// </summary>
public static class RealServerTests
{
    private static readonly string Curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
    private static string Curl2 => Path.Combine(Paths.Scratch, "curl2.exe");
    private const string TraceUrl = "https://www.cloudflare.com/cdn-cgi/trace";

    private sealed record Server(string Name, string Url, TransportMode Mode, string? RoamSeed = null, bool VoM = false);

    // From Moz.App.Core/Resources/EasyServers.json
    private static readonly Server[] Reliable =
    [
        new("JP-Mirai-R", "http://27.133.128.207:6889/", TransportMode.LiteNet),
        new("JP-Oracle-R", "http://168.110.52.213:6889/", TransportMode.LiteNet),
    ];
    private static readonly Server[] Roam =
    [
        new("JP-Mirai-MZR", "http://27.133.128.207:6889/", TransportMode.MZRoam, "mirai-roam-seed-27133"),
        new("JP-Oracle-MZR", "http://168.110.52.213:6889/", TransportMode.MZRoam, "oracle-roam-seed-168110"),
    ];
    private static readonly Server[] VoM =
    [
        new("JP-Mirai-VoM", "http://27.133.128.207:6888/", TransportMode.LiteNet, VoM: true),
        new("JP-Oracle-VoM", "http://168.110.52.213:6888/", TransportMode.LiteNet, VoM: true),
    ];

    private static string? _directIp;
    private static string? _stun;

    public static IEnumerable<TestCase> All()
    {
        yield return new("real: preflight (admin, direct egress IP, STUN)", Preflight);
        yield return new("real: Reliable (LiteNet) SOCKS works, then full TUN + app-include split over it", ReliableFlow);
        yield return new("real: MZRoam survives 40 s of port roaming under full TUN", RoamFlow);
        yield return new("real: VoM (VLESS over Moz) proxy mode, then TUN carrying TCP + UDP", VoMFlow);
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<(bool Ok, string Ip, string Err)> EgressAsync(string exe, params string[] extra)
    {
        var args = new List<string> { "-sS", "--max-time", "15" };
        args.AddRange(extra);
        args.Add(TraceUrl);
        var (code, output) = await Exec.RunAsync(exe, args, TimeSpan.FromSeconds(25));
        string ip = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ip="))?[3..] ?? "";
        return (code == 0 && ip.Length > 0, ip, code == 0 ? "" : $"curl exit {code}: {output.Trim()}");
    }

    private static async Task<string> PickStunAsync()
    {
        string list = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\MozVpnWPF\StunList.txt"));
        var candidates = new List<string> { "stun.l.google.com:19302", "stun.cloudflare.com:3478" };
        if (File.Exists(list))
            candidates.AddRange(File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).Take(30));
        foreach (var s in candidates.Distinct())
        {
            try
            {
                using var u = new UdpClient(0);
                var r = MozStun.GetStunResult(u.Client, s, 1500);
                if (r.QueryError == STUN.STUNQueryError.Success)
                {
                    Console.WriteLine($"      [stun] using {s} (NAT {r.NATType}, public {r.PublicEndPoint})");
                    return s;
                }
            }
            catch { }
        }
        throw new AssertException("no STUN server reachable");
    }

    private sealed class MozSession : IDisposable
    {
        public required MozManager Manager { get; init; }
        public required Server Server { get; init; }
        public int Port => Manager.SocksPort;
        public volatile bool Connected;
        public volatile int Reconnects;
        public volatile int LatencySamples;
        public void Dispose() => Manager.Dispose();
    }

    private static async Task<MozSession> ConnectAsync(Server[] candidates)
    {
        var errors = new List<string>();
        foreach (var server in candidates)
        {
            int socks = LifecycleTests.FreePort();
            int http = server.VoM ? 0 : LifecycleTests.FreePort();
            string stun = server.Mode == TransportMode.MZRoam ? "" : (_stun ??= await PickStunAsync());
            var m = new MozManager(server.Url, 32, stun, socks, http, 10000, false, server.Mode,
                false, null, false, false, null, null, null,
                server.RoamSeed, server.RoamSeed is null ? 0 : 10, server.RoamSeed is null ? 0 : 10);
            m.symmetricConnectionClientCount = 100;
            var s = new MozSession { Manager = m, Server = server };
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            m.StatusUpdated += (_, st) =>
            {
                if (st == StatusResult.UDPConnected) { s.Connected = true; connected.TrySetResult(); }
                else if (st == StatusResult.UDPReconnecting) s.Reconnects++;
                else if (st is StatusResult.UDPDisconnected or StatusResult.UDPError) s.Connected = false;
            };
            m.LatencyUpdated += (_, _) => s.LatencySamples++;

            var sw = Stopwatch.StartNew();
            _ = Task.Run(m.InitiateConnection);
            if (await Task.WhenAny(connected.Task, Task.Delay(TimeSpan.FromSeconds(60))) == connected.Task)
            {
                await Task.Delay(1000);
                Console.WriteLine($"      [moz] {server.Name} connected in {sw.ElapsedMilliseconds} ms, peer {m.ConnectedRemoteIp}, local port {socks}");
                return s;
            }
            errors.Add($"{server.Name}: not connected after 60 s");
            m.Dispose();
        }
        throw new AssertException("could not connect to any server: " + string.Join("; ", errors));
    }

    private static void RequireAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
            throw new SkipException("not elevated");
    }

    // ------------------------------------------------------------------ tests

    private static async Task Preflight()
    {
        RequireAdmin();
        Assert.True(Process.GetProcessesByName("sing-box").Length == 0, "sing-box.exe already running");
        File.Copy(Curl, Curl2, overwrite: true);
        var d = await EgressAsync(Curl);
        Assert.True(d.Ok, "direct egress check failed: " + d.Err);
        _directIp = d.Ip;
        Console.WriteLine($"      [net] direct egress {_directIp}");
        _stun = await PickStunAsync();
    }

    private static async Task ReliableFlow()
    {
        RequireAdmin();
        using var s = await ConnectAsync(Reliable);

        var viaSocks = await EgressAsync(Curl, "--socks5-hostname", $"127.0.0.1:{s.Port}");
        Assert.True(viaSocks.Ok, "Moz SOCKS5 proxy (no TUN) failed: " + viaSocks.Err);
        Assert.True(viaSocks.Ip != _directIp, $"Moz SOCKS egress {viaSocks.Ip} equals direct egress");
        Console.WriteLine($"      [moz] egress through {s.Server.Name}: {viaSocks.Ip}");

        await using (var tun = new WindowsVpnBackend())
        {
            try
            {
                await tun.StartAsync(s.Server.Url, s.Port, null, s.Manager.ConnectedRemoteIp?.ToString());
                await Task.Delay(2000);
                for (int i = 0; i < 3; i++)
                {
                    var t = await EgressAsync(Curl);
                    Assert.True(t.Ok, $"full TUN request {i + 1} failed: {t.Err}");
                    Assert.Equal(viaSocks.Ip, t.Ip, "full-TUN egress");
                }
                int lat = s.LatencySamples;
                await Task.Delay(12000);
                Assert.True(s.Connected, "Moz connection dropped while the full TUN was up (routing loop?)");
                Assert.True(s.LatencySamples > lat, "no Moz keep-alive/latency samples while TUN up: UDP to the peer is looping into the TUN");
                Assert.True((await EgressAsync(Curl)).Ok, "full TUN stopped working after 12 s");
            }
            finally { await tun.StopAsync(); }
        }

        await using (var tun = new WindowsVpnBackend())
        {
            try
            {
                var split = new SplitTunnelSettings { Enabled = true, AppMode = SplitTunnelMode.Include };
                split.Apps.Add(new SplitAppRule { Platform = "windows", Identifier = "Curl.exe" });
                await tun.StartAsync(s.Server.Url, s.Port, split, s.Manager.ConnectedRemoteIp?.ToString());
                await Task.Delay(2000);
                var a = await EgressAsync(Curl);
                Assert.True(a.Ok && a.Ip == viaSocks.Ip, $"included curl.exe should exit via Moz ({viaSocks.Ip}), got {a.Ip} {a.Err}");
                var b = await EgressAsync(Curl2);
                Assert.True(b.Ok && b.Ip == _directIp, $"non-included curl2.exe should exit directly ({_directIp}), got {b.Ip} {b.Err}");
            }
            finally { await tun.StopAsync(); }
        }

        Assert.True(s.Connected, "stopping TUN must not drop the Moz connection");
        var after = await EgressAsync(Curl);
        Assert.True(after.Ok && after.Ip == _directIp, "direct internet not restored after TUN stop");
    }

    private static async Task RoamFlow()
    {
        RequireAdmin();
        using var s = await ConnectAsync(Roam);
        var viaSocks = await EgressAsync(Curl, "--socks5-hostname", $"127.0.0.1:{s.Port}");
        Assert.True(viaSocks.Ok, "MZRoam SOCKS5 failed: " + viaSocks.Err);

        await using var tun = new WindowsVpnBackend();
        try
        {
            await tun.StartAsync(s.Server.Url, s.Port, null, s.Manager.ConnectedRemoteIp?.ToString());
            await Task.Delay(2000);
            int failures = 0, total = 0;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(40))
            {
                total++;
                var t = await EgressAsync(Curl);
                if (!t.Ok || t.Ip != viaSocks.Ip) { failures++; Console.WriteLine($"      [roam] t={sw.Elapsed.TotalSeconds:F0}s failed: {t.Ip} {t.Err}"); }
                await Task.Delay(4000);
            }
            Console.WriteLine($"      [roam] {total - failures}/{total} requests OK over {sw.Elapsed.TotalSeconds:F0} s, reconnects={s.Reconnects}");
            Assert.True(failures <= 1, $"{failures}/{total} requests failed across roam intervals under TUN");
            Assert.True(s.Connected, "MZRoam connection dropped under TUN");
        }
        finally { await tun.StopAsync(); }
    }

    private static async Task VoMFlow()
    {
        RequireAdmin();
        using var s = await ConnectAsync(VoM);
        var vless = new VlessOutboundConfig(VlessDefaults.DefaultUuid, VlessDefaults.DefaultWsPath);

        // Proxy mode (what the app starts for VoM profiles without TUN)
        int socks = LifecycleTests.FreePort(), http = LifecycleTests.FreePort();
        string vomIp;
        await using (var runner = new VoMProxyRunner())
        {
            await runner.StartAsync(s.Port, socks, http, vless);
            var p = await EgressAsync(Curl, "--socks5-hostname", $"127.0.0.1:{socks}");
            Assert.True(p.Ok && p.Ip != _directIp, $"VoM SOCKS5 failed or not tunneled: {p.Ip} {p.Err}");
            var h = await EgressAsync(Curl, "--proxy", $"http://127.0.0.1:{http}");
            Assert.True(h.Ok && h.Ip == p.Ip, $"VoM HTTP proxy failed: {h.Ip} {h.Err}");
            vomIp = p.Ip;
            Console.WriteLine($"      [vom] egress {vomIp}");
        }

        await using var tun = new WindowsVpnBackend();
        try
        {
            await tun.StartAsync(s.Server.Url, s.Port, null, s.Manager.ConnectedRemoteIp?.ToString(), vless);
            await Task.Delay(2000);
            var t = await EgressAsync(Curl);
            Assert.True(t.Ok && t.Ip == vomIp, $"VoM TUN egress expected {vomIp}, got {t.Ip} {t.Err}");
            // VLESS carries UDP, so unlike the SOCKS transport UDP must work (and go through the tunnel).
            const string ntp = "$u=New-Object Net.Sockets.UdpClient;$u.Client.ReceiveTimeout=6000;$b=New-Object byte[] 48;$b[0]=0x1B;" +
                               "[void]$u.Send($b,48,'time.cloudflare.com',123);$ep=New-Object Net.IPEndPoint([Net.IPAddress]::Any,0);" +
                               "try{[void]$u.Receive([ref]$ep);'REPLY'}catch{'NOREPLY'}";
            var (_, o) = await Exec.RunAsync(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                ["-NoProfile", "-Command", ntp], TimeSpan.FromSeconds(20));
            Assert.True(o.Contains("REPLY") && !o.Contains("NOREPLY"), "UDP (NTP) through VoM TUN got no reply");
        }
        finally { await tun.StopAsync(); }
    }
}
