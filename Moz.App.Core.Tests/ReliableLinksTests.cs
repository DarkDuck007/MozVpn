using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using MozUtil;
using MozUtil.Clients;
using MozUtil.Net;
using MozUtil.NatUtils;
using MozUtil.Types;
using STUN;
using static Moz.App.Core.Tests.ReliableReconnectTests;

namespace Moz.App.Core.Tests;

/// <summary>Reliable over several network interfaces: one LiteNet peer per interface in one server session.</summary>
public sealed class ReliableLinksTests
{
    /// <summary>Interfaces that are all the loopback device, so that sockets can really be tied to them.</summary>
    private sealed class World
    {
        public static NetworkPath Lo(int n) => new()
        {
            Name = "lo", Address4 = IPAddress.Parse("127.0.0." + n), HasDefaultRoute4 = true, Kind = NetworkPathKind.Ethernet, Metric = n
        };

        public volatile NetworkPath[] Interfaces = { Lo(1), Lo(2) };
        public NetworkPathSet Paths { get; }

        public World(params NetworkPath[] interfaces)
        {
            if (interfaces.Length > 0) Interfaces = interfaces;
            Paths = new NetworkPathSet(null, new NetworkPathMonitor(() => Interfaces, null, 0), _ => null, () => true);
        }
    }

    private static int Peers(FakeServer server) => server.Manager.ConnectedPeersCount;

    [Fact]
    public async Task Every_interface_gets_a_peer_and_streams_are_shared_out()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = new FakeServer();
        using var session = new Session(server, paths: new World().Paths);
        await Until(() => Peers(server) == 2 && session.Client.Links.Count == 2);
        Assert.All(session.Client.Links, link => Assert.True(link.Socket.Bound));

        var programs = new List<TcpClient>();
        for (int i = 0; i < 6; i++)
        {
            programs.Add(await session.OpenAsync());
            Assert.Equal("hello", await HelloAsync(programs[^1]));
        }
        Assert.Equal(new[] { 3, 3 }, server.Data.GroupBy(d => d.Peer).Select(g => g.Count()));
        programs.ForEach(p => p.Dispose());
        await Until(() => session.Client.Links.All(l => l.Channels.All(c => c == 0))); // per link, on the right one
        Assert.Equal(1, session.Count(StatusResult.UDPConnected));
    }

    [Fact]
    public async Task Losing_one_peer_resets_only_its_streams_and_it_is_joined_again()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = new FakeServer();
        using var session = new Session(server, paths: new World().Paths);
        await Until(() => session.Client.Links.Count == 2);
        using TcpClient a = await session.OpenAsync();
        await HelloAsync(a);
        using TcpClient b = await session.OpenAsync();
        await HelloAsync(b);
        Assert.NotSame(server.Data[0].Peer, server.Data[1].Peer);

        server.Manager.DisconnectPeer(server.Data[0].Peer);
        await Assert.ThrowsAsync<IOException>(() => a.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        await b.GetStream().WriteAsync("x"u8.ToArray());
        Assert.Equal("hello", await HelloAsync(b));
        // The server is told over the peer that is left.
        await Until(() => { lock (server.Closes) return server.Closes.Contains(server.Data[0].Stream); });
        await Until(() => session.Client.Links.Count == 2 && Peers(server) == 2);
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
    }

    [Fact]
    public async Task An_interface_that_is_turned_off_finishes_its_streams_first()
    {
        if (!OperatingSystem.IsLinux()) return;
        // The policy goes by name, so this one needs two names; a socket cannot be tied to a device that does not exist,
        // which also shows that a failing interface does no harm.
        NetworkPath lo = World.Lo(1);
        var ghost = new NetworkPath { Name = "moz-none0", Address4 = IPAddress.Parse("127.0.0.9"), HasDefaultRoute4 = true, Metric = 9 };
        var world = new World(lo, ghost);
        using var server = new FakeServer();
        using var session = new Session(server, paths: world.Paths);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        using TcpClient program = await session.OpenAsync();
        await HelloAsync(program);
        await Task.Delay(700);
        Assert.Single(session.Client.Links);

        world.Paths.Policy = new NetworkPathPolicy(NetworkPathMode.All, new[] { "lo" });
        await Until(() => session.Client.Links is [{ Draining: true }]);
        await program.GetStream().WriteAsync("x"u8.ToArray());
        Assert.Equal("hello", await HelloAsync(program));
        world.Paths.Policy = NetworkPathPolicy.Default; // changed their mind
        await Until(() => session.Client.Links is [{ Draining: false }]);
    }

    [Fact]
    public async Task A_second_interface_is_added_later_and_dropped_when_it_goes()
    {
        if (!OperatingSystem.IsLinux()) return;
        var world = new World(World.Lo(1));
        using var server = new FakeServer();
        using var session = new Session(server, paths: world.Paths);
        await Until(() => session.Client.Links.Count == 1);
        Assert.False(session.Client.Links[0].Socket.Bound); // one interface: the system's routing, as always
        using TcpClient program = await session.OpenAsync();
        await HelloAsync(program);

        world.Interfaces = new[] { World.Lo(1), World.Lo(2) };
        await Until(() => session.Client.Links.Count == 2);
        Assert.All(session.Client.Links, link => Assert.True(link.Socket.Bound));
        world.Interfaces = new[] { World.Lo(1) };
        await Until(() => session.Client.Links.Count == 1);
        Assert.Equal("127.0.0.1", session.Client.Links[0].Path!.Address4!.ToString());
        await program.GetStream().WriteAsync("x"u8.ToArray());
        Assert.Equal("hello", await HelloAsync(program));
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
    }

    [Fact]
    public async Task The_only_interface_moving_to_another_network_reconnects_at_once()
    {
        if (!OperatingSystem.IsLinux()) return;
        var world = new World(World.Lo(1));
        using var server = new FakeServer();
        using var session = new Session(server, paths: world.Paths);
        await Until(() => session.Client.Links.Count == 1);
        ReliableLink old = session.Client.Links[0];
        world.Interfaces = new[] { World.Lo(2) };
        await Until(() => session.Client.Links.Count == 1 && session.Client.Links[0].Id != old.Id, 5);
        Assert.Equal("127.0.0.2", session.Client.Links[0].Path!.Address4!.ToString());
        Assert.NotSame(old.Peer, session.Client.Links[0].Peer);
        await Task.Delay(2500); // stays: the kept socket must not be taken for the old network's
        Assert.Equal(2, session.Count(StatusResult.UDPConnected));
        using TcpClient program = await session.OpenAsync();
        Assert.Equal("hello", await HelloAsync(program));
    }

    [Fact]
    public async Task A_server_that_cannot_be_joined_over_an_interface_gives_it_a_session_of_its_own()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var server = new FakeServer(maxPeers: 1);
        using var own = new FakeServer();
        var asked = new List<string>();
        using var session = new Session(server, (path, _) =>
        {
            asked.Add(path!.Address4!.ToString());
            return Task.FromResult<ReliableSessionInfo?>(new ReliableSessionInfo(new IPEndPoint(IPAddress.Any, 0), own.EndPoint, Key,
                STUNNATType.OpenInternet, path, bound: true));
        }, new World().Paths);
        await Until(() => session.Client.Links.Count == 2);
        Assert.Equal(new[] { "127.0.0.2" }, asked);
        Assert.Equal(1, Peers(own));
        await Until(() => session.Client.Links.All(l => l.RttKnown)); // until then a new link counts as far away
        for (int i = 0; i < 2; i++)
        {
            TcpClient program = await session.OpenAsync();
            Assert.Equal("hello", await HelloAsync(program));
        }
        Assert.Single(server.Data);
        Assert.Single(own.Data);
    }

    [Theory]
    // rtt, best rate (MiB/s), measured, light and heavy streams, responding
    [InlineData(8, 0, false, 0, 0, true, 30, 0, false, 0, 0, true, 0)] // nothing known: the nearer one
    [InlineData(8, 0, false, 1, 0, true, 30, 0, false, 0, 0, true, 1)] // busy: the other
    [InlineData(8, 2.4, true, 0, 0, true, 30, 3.6, true, 0, 0, true, 0)] // both idle: near beats somewhat faster
    [InlineData(8, 2.4, true, 0, 1, true, 30, 3.6, true, 0, 0, true, 1)]
    [InlineData(20, 12, true, 0, 1, true, 100, 12, true, 0, 0, true, 1)] // one download outweighs distance
    [InlineData(8, 2, true, 0, 3, true, 30, 3, true, 0, 4, true, 1)] // downloads in proportion to the rates
    [InlineData(8, 2, true, 0, 2, true, 30, 3, true, 0, 4, true, 0)]
    [InlineData(8, 2, true, 0, 3, true, 30, 0.1, false, 0, 0, true, 1)] // an untried one counts as average
    [InlineData(8, 2, true, 0, 1, true, 30, 0.1, false, 1, 0, true, 0)] // but only for one stream at first
    [InlineData(8, 5, true, 0, 0, false, 300, 0.1, true, 0, 5, true, 1)] // silent
    [InlineData(8, 5, true, 0, 0, false, 300, 5, true, 0, 0, false, 0)] // both silent: choose as usual
    public void A_new_stream_goes_where_it_should_finish_first(double rttA, double rateA, bool measuredA, int lightA, int heavyA, bool upA,
        double rttB, double rateB, bool measuredB, int lightB, int heavyB, bool upB, int expected) =>
        Assert.Equal(expected, LinkChooser.Choose(new[]
        {
            new LinkLoad(rttA, rateA * 1024 * 1024, measuredA, lightA, heavyA, upA),
            new LinkLoad(rttB, rateB * 1024 * 1024, measuredB, lightB, heavyB, upB)
        }));

    [Fact]
    public void A_rate_counts_as_measured_after_three_busy_seconds_and_expires()
    {
        var meter = new LinkRateMeter();
        long rx = 0;
        meter.Sample(0, 0, rx);
        for (int s = 1; s <= 3; s++)
        {
            Assert.False(meter.IsMeasured);
            meter.Sample(s * 1000, 0, rx += 1_000_000);
        }
        Assert.True(meter.IsMeasured);
        Assert.Equal(1_000_000, meter.BestBytesPerSecond, 1.0);
        for (int s = 4; s <= 70; s++) meter.Sample(s * 1000, 0, rx);
        Assert.False(meter.IsMeasured);
        Assert.Equal(0, meter.BestBytesPerSecond);
    }
}
