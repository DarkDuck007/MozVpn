using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using MozUtil;
using MozUtil.Clients;
using MozUtil.Clients.MPRoam;
using MozUtil.Net;
using MozUtil.NatUtils;
using MozUtil.Types;
using STUN;
using static Moz.App.Core.Tests.ReliableReconnectTests;

namespace Moz.App.Core.Tests;

/// <summary>MPRoam's direct UDP connection, and what is remembered about NAT and blocked UDP.</summary>
public sealed class DirectUdpTests
{
    private static NatObservation Seen(int port, bool symmetric = false) =>
        new(new IPEndPoint(IPAddress.Parse("203.0.113.7"), port), port, symmetric, "stun.example:3478");

    private static NetworkPath Wifi(string address) => new()
    {
        Name = "wlan0", Address4 = IPAddress.Parse(address), HasDefaultRoute4 = true, Kind = NetworkPathKind.WiFi
    };

    [Fact]
    public async Task Stun_is_asked_once_and_its_result_ends_ten_minutes_after_a_failure()
    {
        long now = 1000;
        int sweeps = 0;
        var state = new UdpNetworkState(() => now);
        Task<NatObservation?> Sweep() { Interlocked.Increment(ref sweeps); return Task.FromResult<NatObservation?>(Seen(4000)); }

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => state.FindNatAsync(Sweep)));
        Assert.Equal(1, sweeps);
        now += (long)TimeSpan.FromHours(5).TotalMilliseconds;
        Assert.NotNull(state.Nat); // no failure, no end

        state.ConnectionFailed();
        now += (long)TimeSpan.FromMinutes(9).TotalMilliseconds;
        state.ConnectionFailed(); // does not extend it
        Assert.NotNull(state.Nat);
        now += (long)TimeSpan.FromMinutes(1).TotalMilliseconds;
        Assert.Null(state.Nat);
        await state.FindNatAsync(Sweep);
        Assert.Equal(2, sweeps);

        state.ConnectionFailed();
        state.ConnectionWorked();
        now += (long)TimeSpan.FromHours(1).TotalMilliseconds;
        Assert.NotNull(state.Nat);
    }

    [Fact]
    public async Task Udp_counts_as_blocked_until_a_server_answers_the_network_changes_or_it_is_time_to_look_again()
    {
        long now = 1000;
        int sweeps = 0;
        var state = new UdpNetworkState(() => now);
        Task<NatObservation?> Silence() { sweeps++; return Task.FromResult<NatObservation?>(null); }
        Assert.False(state.IsBlocked);
        Assert.Null(await state.FindNatAsync(Silence));
        Assert.True(state.IsBlocked);
        // It used to stay blocked for ever when no roam port could tell that UDP is back.
        foreach (int seconds in new[] { 30, 60, 120, 300, 300, 300 })
        {
            int before = sweeps;
            now += seconds * 1000 - 1;
            Assert.True(state.IsBlocked);
            Assert.Null(await state.FindNatAsync(Silence));
            Assert.Equal(before, sweeps);
            now++;
            Assert.False(state.IsBlocked);
            Assert.Null(await state.FindNatAsync(Silence));
            Assert.Equal(before + 1, sweeps);
        }

        state.NoteAnswer();
        Assert.False(state.IsBlocked);
        Assert.False(state.StunFailed);

        // STUN alone is blocked: the server has answered just before, so UDP is not.
        Assert.Null(await state.FindNatAsync(Silence));
        Assert.False(state.IsBlocked);

        UdpNetworkState.ForgetAll();
        try
        {
            NetworkPath home = Wifi("192.168.1.5"), cafe = Wifi("10.1.1.5");
            var tunnel = new NetworkPath { Name = "moz-tun", Address4 = IPAddress.Parse("172.19.0.1") };
            UdpNetworkState first = UdpNetworkState.For(home, new NetworkPathSnapshot(0, new[] { home }));
            first.Learn(Seen(1));
            Assert.Same(first, UdpNetworkState.For(home, new NetworkPathSnapshot(0, new[] { home, tunnel }))); // our own
            UdpNetworkState second = UdpNetworkState.For(cafe, new NetworkPathSnapshot(0, new[] { cafe }));
            Assert.NotSame(first, second);
            Assert.Null(UdpNetworkState.For(home, new NetworkPathSnapshot(0, new[] { home })).Nat); // forgotten for good
        }
        finally { UdpNetworkState.ForgetAll(); }
    }

    /// <summary>Answers STUN like a server behind a NAT would see us: every server another port when symmetric.</summary>
    private static Socket Stun(string ip, int shift, List<Task> loops)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Parse(ip), 0));
        loops.Add(Task.Run(() =>
        {
            var buffer = new byte[1500];
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (true)
                {
                    int length = socket.ReceiveFrom(buffer, ref from);
                    if (length < 20) continue;
                    int port = ((IPEndPoint)from).Port + shift;
                    byte[] answer = new byte[32];
                    answer[0] = 1; answer[1] = 1; answer[3] = 12;
                    Array.Copy(buffer, 4, answer, 4, 16);
                    answer[21] = 1; answer[23] = 8; answer[25] = 1;
                    answer[26] = (byte)(port >> 8); answer[27] = (byte)port;
                    answer[28] = 203; answer[30] = 113; answer[31] = 7;
                    socket.SendTo(answer, from);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }));
        return socket;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(5, true)]
    public async Task A_stun_sweep_tells_symmetric_from_other_nats(int shift, bool symmetric)
    {
        if (!OperatingSystem.IsLinux()) return; // needs 127.0.0.2
        var loops = new List<Task>();
        using (Socket a = Stun("127.0.0.1", 0, loops))
        using (Socket b = Stun("127.0.0.2", shift, loops))
        {
            NatObservation? nat = await NatProbe.SweepStunAsync(
                new[] { "no-such-host.invalid:3478", a.LocalEndPoint!.ToString()!, "https://" + b.LocalEndPoint }, null, false, CancellationToken.None);
            Assert.NotNull(nat);
            Assert.Equal(symmetric, nat!.IsSymmetric);
            Assert.Equal("203.0.113.7", nat.Public.Address.ToString());
        }
        await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_silent_stun_list_gives_nothing()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.Null(await NatProbe.SweepStunAsync(new[] { silent.Client.LocalEndPoint!.ToString()! }, null, false, CancellationToken.None));
        Assert.Null(await NatProbe.SweepStunAsync(Array.Empty<string>(), null, false, CancellationToken.None));
    }

    [Fact]
    public void An_address_report_is_only_accepted_for_its_query_and_never_larger()
    {
        MZRoamProtocol.DeriveSeedMasks("seed", out byte mask, out _, out byte[] hmac);
        foreach (string text in new[] { "203.0.113.7:41234", "[2001:db8::7]:41234" })
        {
            IPEndPoint from = IPEndPoint.Parse(text);
            byte[] query = MZRoamProtocol.BuildAddressQuery("seed", 77);
            byte[]? answer = MZRoamProtocol.TryAnswerAddressQuery(query, mask, hmac, from);
            Assert.NotNull(answer);
            Assert.True(answer!.Length <= query.Length);
            Assert.True(MZRoamProtocol.TryReadAddressReport(answer, "seed", 77, out IPEndPoint seen));
            Assert.Equal(from, seen);
            Assert.False(MZRoamProtocol.TryReadAddressReport(answer, "seed", 78, out _));
            Assert.False(MZRoamProtocol.TryReadAddressReport(answer, "other", 77, out _));
            query[^1] ^= 1;
            answer[^1] ^= 1;
            Assert.False(MZRoamProtocol.TryReadAddressReport(answer, "seed", 77, out _));
            Assert.Null(MZRoamProtocol.TryAnswerAddressQuery(MZRoamProtocol.BuildAddressQuery("other", 77), mask, hmac, from));
            Assert.Null(MZRoamProtocol.TryAnswerAddressQuery(query.AsSpan(0, 12), mask, hmac, from));
        }
    }

    [Fact]
    public void Direct_session_packets_survive_the_trip()
    {
        byte[] key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        Assert.True(ServerCommandUtils.TryReadDirectSession(ServerCommandUtils.BuildDirectSessionCommand(9, 61234, key), out ushort id, out int port, out string? text, out IPAddress? address));
        Assert.Equal((9, 61234, Convert.ToBase64String(key)), (id, port, text));
        Assert.True(ServerCommandUtils.TryReadDirectSession(ServerCommandUtils.BuildDirectSessionCommand(10, 0, null), out id, out _, out text, out _));
        Assert.Equal((10, null), (id, text));
        Assert.Null(address);
        foreach (string ip in new[] { "203.0.113.9", "2001:db8::9" })
        {
            Assert.True(ServerCommandUtils.TryReadDirectSession(ServerCommandUtils.BuildDirectSessionCommand(9, 61234, key, IPAddress.Parse(ip)), out _, out port, out text, out address));
            Assert.Equal((61234, Convert.ToBase64String(key), ip), (port, text, address!.ToString()));
        }
        Assert.Equal((26500, 2000), DirectSessionSource.RangeOf(new[] { 27010, 27900, 51000 }));
        Assert.Null(DirectSessionSource.RangeOf(Array.Empty<int>()));
    }

    internal sealed class Source : IDirectSessionSource
    {
        public FakeServer? Server;
        public bool Blocked;
        public int Opened;
        public bool InBand;
        public int UdpReturns { get; set; }
        public List<bool> Reports { get; } = new();
        /// <summary>Interfaces in use, each with its server; empty = the system's routing to <see cref="Server"/>.</summary>
        public Dictionary<NetworkPath, FakeServer> Paths = new();
        public HashSet<string> TurnedOff = new();
        public IReadOnlyList<(NetworkPath? Path, bool Bind)> CurrentPaths => Paths.Count == 0 ? new[] { ((NetworkPath?)null, false) }
            : Paths.Keys.Where(p => !TurnedOff.Contains(p.Name)).Select(p => ((NetworkPath?)p, false)).ToArray();
        public DirectPathUse Check(NetworkPath? path) => path != null && TurnedOff.Contains(path.Name) ? DirectPathUse.TurnedOff : DirectPathUse.Allowed;
        public bool IsUdpBlocked(NetworkPath? path) => Blocked;
        public Task<ReliableSessionInfo?> OpenAsync(NetworkPath? path, bool bind, int failures, Action<string> activity, CancellationToken token)
        {
            Interlocked.Increment(ref Opened);
            FakeServer? server = path == null ? Server : Paths[path];
            return Task.FromResult(server == null ? null
                : new ReliableSessionInfo(new IPEndPoint(IPAddress.Any, 0), server.EndPoint, Key, STUNNATType.OpenInternet, path) { OpenedInBand = InBand });
        }
        public void Report(NetworkPath? path, bool worked) { lock (Reports) Reports.Add(worked); }
    }

    [Fact]
    public async Task The_direct_connection_shares_the_streams_and_its_loss_leaves_the_roam_session_alone()
    {
        using var roam = new FakeServer();
        using var other = new FakeServer();
        var source = new Source { Server = other, Blocked = true };
        using var session = new Session(roam, direct: source);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        await Task.Delay(1200);
        Assert.Equal(0, source.Opened); // nothing is tried while UDP is blocked
        Assert.Equal("blocked", Assert.Single(Peers(session)).State);
        Assert.Empty(Channels(session));

        source.Blocked = false;
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }]);
        Assert.Equal(new[] { true }, source.Reports);
        var programs = new List<TcpClient>();
        for (int i = 0; i < 6; i++)
        {
            programs.Add(await session.OpenAsync());
            Assert.Equal("hello", await HelloAsync(programs[^1]));
        }
        Assert.NotEmpty(roam.Data);
        Assert.NotEmpty(other.Data);
        Assert.StartsWith("Direct:", Assert.Single(Peers(session)).Label);
        List<LinkStat> channels = Channels(session);
        Assert.True(channels[0].IsSeparator);
        Assert.Equal(5, channels.Count);

        other.Manager.DisconnectAll();
        await Until(() => session.Client.DirectLinks.Length == 0);
        Assert.Contains(false, source.Reports);
        using TcpClient late = await session.OpenAsync();
        Assert.Equal("hello", await HelloAsync(late));
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
        programs.ForEach(p => p.Dispose());
    }

    [Fact]
    public async Task An_idle_direct_connection_stays_and_takes_the_first_streams_afterwards()
    {
        using var roam = new FakeServer();
        using var other = new FakeServer();
        var source = new Source { Server = other };
        var activity = new ConnectionActivity(idleAfterMs: 300);
        using var session = new Session(roam, direct: source, disconnectTimeout: 20_000, activity: activity);
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }] && activity.IsIdle);
        NetManager manager = session.Client.DirectLinks[0].Socket.Manager;
        await Until(() => manager.PingInterval == 5000);
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(1700 + i * 1100); // every phase of the 5 s between pings
            var programs = new List<TcpClient>();
            int before = other.Data.Count;
            for (int k = 0; k < 6; k++)
            {
                programs.Add(await session.OpenAsync());
                Assert.Equal("hello", await HelloAsync(programs[^1]));
            }
            Assert.True(other.Data.Count > before); // it did not count as silent
            Assert.Equal(1000, manager.PingInterval);
            programs.ForEach(p => p.Dispose());
            if (i == 0) // and later on, while it is used, it is judged by quick pings again without being lost
                for (int k = 0; k < 40; k++)
                {
                    activity.Note();
                    await Task.Delay(50);
                }
            await Until(() => activity.IsIdle);
        }
        Assert.Equal(new[] { true }, source.Reports);
        Assert.Equal(1, source.Opened);
    }

    [Fact]
    public async Task An_idle_direct_connection_that_dies_is_still_noticed()
    {
        using var roam = new FakeServer();
        using var other = new FakeServer();
        var source = new Source { Server = other };
        var activity = new ConnectionActivity(idleAfterMs: 300);
        using var session = new Session(roam, direct: source, disconnectTimeout: 20_000, activity: activity);
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }] && activity.IsIdle);
        await Task.Delay(1000);
        source.Server = null;
        other.Manager.SendOverride = (_, _, _) => true; // nothing arrives any more
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Until(() => session.Client.DirectLinks.Length == 0, 16);
        Assert.InRange(clock.Elapsed.TotalSeconds, 3, 15);
        using TcpClient program = await session.OpenAsync();
        Assert.Equal("hello", await HelloAsync(program));
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
    }

    [Fact]
    public async Task Behind_a_symmetric_nat_the_connection_is_as_quick_as_any_other()
    {
        using var server = new FakeServer();
        server.Manager.UpdateTime = 1; // as on the real server
        using var session = new Session(server, nat: STUNNATType.Symmetric, disconnectTimeout: 20_000);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        using (TcpClient warm = await session.OpenAsync())
            Assert.Equal("hello", await HelloAsync(warm));
        var times = new List<double>();
        for (int i = 0; i < 40; i++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using TcpClient program = await session.OpenAsync();
            Assert.Equal("hello", await HelloAsync(program));
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        Assert.True(times[20] < 6, $"median {times[20]:0.0} ms"); // about 12 ms while it was polled every 10 ms
        long runs = session.Client.LiteNetManager.LogicRuns;
        await Task.Delay(2000);
        Assert.InRange(session.Client.LiteNetManager.LogicRuns - runs, 0, 100); // it sleeps when there is nothing to do
    }

    [Fact]
    public async Task Programs_go_on_over_the_direct_connection_when_the_roam_session_is_lost()
    {
        using var other = new FakeServer();
        var roam = new FakeServer();
        using var session = new Session(roam, direct: new Source { Server = other });
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }]);
        roam.Dispose();
        await Until(() => session.Client.Links.Count == 0);
        using TcpClient program = await session.OpenAsync();
        Assert.Equal("hello", await HelloAsync(program));
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
        Assert.Equal(0, session.Count(StatusResult.UDPDisconnected));

        other.Manager.DisconnectAll(); // now it shows
        await Until(() => session.Count(StatusResult.UDPReconnecting) == 1);
    }

    [Fact]
    public async Task Every_interface_gets_a_direct_connection_of_its_own()
    {
        using var roam = new FakeServer();
        using var first = new FakeServer();
        using var second = new FakeServer();
        NetworkPath wifi = Wifi("192.168.1.5");
        var lte = new NetworkPath { Name = "wwan0", Address4 = IPAddress.Parse("10.4.4.4"), HasDefaultRoute4 = true, Kind = NetworkPathKind.Cellular };
        var source = new Source { Paths = { [wifi] = first, [lte] = second } };
        using var session = new Session(roam, direct: source);
        await Until(() => session.Client.DirectLinks.Count(l => l.RttKnown) == 2);
        Assert.Equal(new[] { "Direct wlan0", "Direct wwan0" }, Peers(session).Select(p => p.Label));
        Assert.Equal(2, Channels(session).Count(c => c.IsSeparator));
        Assert.Equal(Channels(session).Count, Channels(session).Select(c => c.Key).Distinct().Count());
        var programs = new List<TcpClient>();
        for (int i = 0; i < 9; i++)
        {
            programs.Add(await session.OpenAsync());
            Assert.Equal("hello", await HelloAsync(programs[^1]));
        }
        Assert.NotEmpty(first.Data);
        Assert.NotEmpty(second.Data);

        // One is lost: the other stays, and the first comes back.
        int opened = source.Opened;
        first.Manager.DisconnectAll();
        await Until(() => session.Client.DirectLinks.Length == 1);
        Assert.Equal("wwan0", session.Client.DirectLinks[0].Path!.Name);
        await Until(() => session.Client.DirectLinks.Length == 2, 12);
        Assert.Equal(opened + 1, source.Opened);

        // An interface that is turned off finishes its streams and goes, with its row.
        programs.ForEach(p => p.Dispose());
        source.TurnedOff.Add("wwan0");
        await Until(() => Peers(session).Count == 1);
        Assert.Equal("wlan0", Assert.Single(session.Client.DirectLinks).Path!.Name);
    }

    [Fact]
    public async Task The_streams_of_a_silent_direct_connection_go_on_over_the_roam_session()
    {
        using var roam = new FakeServer();
        using var other = new FakeServer();
        other.Manager.DisconnectTimeout = 20_000;
        var source = new Source { Server = other, InBand = true };
        using var session = new Session(roam, direct: source, disconnectTimeout: 20_000);
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }]);
        var programs = new List<TcpClient>();
        while (other.Data.Count == 0)
        {
            programs.Add(await session.OpenAsync());
            Assert.Equal("hello", await HelloAsync(programs[^1]));
        }
        // Its answers get lost from now on. As on the real server, messages with its port lead to it.
        int port = other.EndPoint.Port;
        DirectRelay? relay = null;
        IPEndPoint client = other.Data[0].Peer.EndPoint;
        roam.Unreliable = (peer, message) =>
        {
            Assert.True(DirectRelay.TryReadPort(message, out int to));
            Assert.Equal(port, to);
            if (relay == null)
            {
                relay = new DirectRelay(port, () => peer, (data, start, length) => other.Manager.InjectReceived(data, start, length, client));
                other.Manager.SendOverride = relay.Send;
            }
            relay.Receive(message);
        };
        other.Manager.SendOverride = (_, _, _) => true;
        source.Server = null; // and no new one for now
        TcpClient program = programs[^1];
        int before = other.Data.Count;
        await program.GetStream().WriteAsync(new byte[4000]); // larger than one packet
        Assert.Equal("hello", await HelloAsync(program));
        Assert.True(other.Data.Count > before);
        await Until(() => Peers(session).Any(p => p.State == "relayed"));

        // New streams do not go there, and it ends with the last one it has.
        int streams = other.Data.Select(d => d.Stream).Distinct().Count();
        for (int i = 0; i < 4; i++)
        {
            programs.Add(await session.OpenAsync());
            Assert.Equal("hello", await HelloAsync(programs[^1]));
        }
        Assert.Equal(streams, other.Data.Select(d => d.Stream).Distinct().Count());
        programs.ForEach(p => p.Dispose());
        await Until(() => session.Client.DirectLinks.Length == 0);
        await Until(() => other.Manager.ConnectedPeersCount == 0); // told over the roam session as well
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
    }

    [Fact]
    public async Task Data_held_up_by_an_outage_is_sent_as_soon_as_the_path_works_again()
    {
        var arrived = new TaskCompletionSource();
        var listener = new EventBasedNetListener();
        listener.ConnectionRequestEvent += r => r.AcceptIfKey(Key);
        listener.NetworkReceiveEvent += (_, _, _, _) => arrived.TrySetResult();
        var server = new NetManager(listener) { UnsyncedEvents = true, AutoRecycle = true, PingInterval = 100, DisconnectTimeout = 20_000, SenderCongestionControl = true };
        var client = new NetManager(new EventBasedNetListener()) { UnsyncedEvents = true, PingInterval = 10_000, DisconnectTimeout = 20_000, SenderCongestionControl = true };
        try
        {
            Assert.True(server.Start() && client.Start());
            NetPeer peer = client.Connect(new IPEndPoint(IPAddress.Loopback, server.LocalPort), Key);
            await Until(() => peer.ConnectionState == ConnectionState.Connected);
            client.SendOverride = server.SendOverride = (_, _, _) => true; // lost
            await Task.Delay(50);
            peer.Send(new byte[100], DeliveryMethod.ReliableOrdered);
            await Task.Delay(5500); // resent after 0.3, 0.9, 2.1 and 4.5 s: the next time would be at 7.5 s
            client.SendOverride = server.SendOverride = null;
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            client.Stop();
            server.Stop();
        }
    }

    private static List<LinkStat> Peers(Session session) { var list = new List<LinkStat>(); session.Client.CollectDirectPeerStats(list); return list; }
    private static List<LinkStat> Channels(Session session) { var list = new List<LinkStat>(); session.Client.CollectDirectChannelStats(list); return list; }
}
