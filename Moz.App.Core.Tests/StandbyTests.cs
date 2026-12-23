using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using MozUtil;
using MozUtil.Clients;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;
using MozUtil.Net;
using MozUtil.Types;
using STUN;
using static Moz.App.Core.Tests.ReliableReconnectTests;

namespace Moz.App.Core.Tests;

/// <summary>
/// A phone with its screen off: almost nothing may be sent, but what somebody else sends has to arrive at once, and the
/// connection has to be there when the screen comes on (2026-12-23).
/// </summary>
public sealed class StandbyTests
{
    private const MozProtocolCapabilities Able = MozProtocol.ServerCapabilities;

    /// <summary>Standby after 4 s. With shorter samples a single MTU probe of LiteNet would count as heavy traffic.</summary>
    private static ConnectionActivity Quick() => new(idleAfterMs: 300) { Standby = new Standby { SampleMs = 1000 } };

    private static KeepAliveTimes[] Asked(FakeServer server)
    {
        lock (server.Commands)
            return server.Commands.Where(c => c.Command == ClientCommands.SetKeepAlive).Select(c => KeepAliveTimes.Read(c.Packet, 6)).ToArray();
    }

    [Fact]
    public void Standby_needs_the_screen_off_and_little_traffic_and_ends_with_either()
    {
        var standby = new Standby { SampleMs = 5000 };
        var changes = new List<bool>();
        standby.Changed += changes.Add;
        long now = 0, bytes = 0;
        bool After(int seconds, int bytesPerSecond)
        {
            bool on = false;
            for (int i = 0; i < seconds; i++)
                on = standby.Update(now += 1000, bytes += bytesPerSecond);
            return on;
        }

        Assert.False(After(60, 0)); // the screen is on
        standby.Wanted = true;
        Assert.False(After(60, 100_000)); // music, a download
        Assert.False(After(15, 1000));
        Assert.True(After(10, 1000));
        Assert.True(After(60, 30_000)); // a mail arrives
        Assert.False(After(6, 200_000));
        Assert.True(After(26, 0));
        standby.Wanted = false;
        Assert.False(After(1, 0)); // at once
        Assert.Equal([true, false, true, false], changes);
    }

    [Fact]
    public void Connections_that_die_shorten_the_pings_until_the_network_changes()
    {
        var standby = new Standby { SampleMs = 1, Wanted = true };
        for (int i = 0; i < 20; i++) standby.Update(i, 0);
        Assert.True(standby.IsOn);
        var seen = new List<int>();
        for (int i = 0; i < 5; i++)
        {
            standby.KeepAlive = standby.TimesFor(overStreams: true);
            seen.Add(standby.KeepAlive.PingSeconds);
            standby.NotePathDied();
            standby.NotePathDied(); // two at once are one event
        }
        Assert.Equal([180, 90, 45, 25, 25], seen);
        Assert.Equal(25, standby.TimesFor(overStreams: false).PingSeconds);
        standby.ForgetNetwork();
        Assert.Equal(180, standby.TimesFor(overStreams: true).PingSeconds);
    }

    [Theory]
    [InlineData(180, 570, 180, 570)]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 900, 0, 0)]
    [InlineData(1, 1, 5, 20)]
    [InlineData(65535, 65535, 600, 1800)]
    [InlineData(300, 10, 300, 600)]
    public void A_server_keeps_requested_times_within_bounds(int ping, int timeout, int expectedPing, int expectedTimeout)
    {
        byte[] packet = ClientCommandUtils.BuildSetKeepAliveCommand(new KeepAliveTimes(ping, timeout));
        Assert.Equal((ushort)ClientCommands.SetKeepAlive, BitConverter.ToUInt16(packet, 4));
        Assert.Equal(new KeepAliveTimes(expectedPing, expectedTimeout), KeepAliveTimes.Read(packet, 6));
        Assert.True(KeepAliveTimes.Read(packet[..8], 6).IsDefault);
    }

    [Fact]
    public async Task Nothing_is_sent_in_standby_but_data_passes_at_once_and_silence_is_no_loss()
    {
        using var server = new FakeServer { Capabilities = Able };
        ConnectionActivity activity = Quick();
        using var session = new Session(server, activity: activity);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        using TcpClient push = await session.OpenAsync(); // stays open for notifications
        Assert.Equal("hello", await HelloAsync(push));
        NetManager client = session.Client.LiteNetManager;

        activity.Standby.Wanted = true;
        await Until(() => Asked(server).Length == 1);
        Assert.Equal(new KeepAliveTimes(25, 105), Asked(server)[0]);
        await Until(() => client.DisconnectTimeout == 105_000);
        server.Manager.DisconnectTimeout = 105_000;
        server.Manager.PingInterval = 25_000;
        await Task.Delay(8000); // LiteNet is still looking for the largest packet size
        long sent = client.Statistics.PacketsSent, received = client.Statistics.PacketsReceived;
        await Task.Delay(6000); // 4 times the usual time after which a silent server is lost
        Assert.InRange(client.Statistics.PacketsSent - sent, 0, 1);
        Assert.InRange(client.Statistics.PacketsReceived - received, 0, 1);

        (ushort stream, NetPeer peer) = server.Data[0];
        for (int i = 0; i < 3; i++)
        {
            var clock = Stopwatch.StartNew();
            peer.Send(BitConverter.GetBytes(stream).Concat("hello"u8.ToArray()).ToArray(), 0, DeliveryMethod.ReliableOrdered);
            Assert.Equal("hello", await HelloAsync(push));
            Assert.InRange(clock.ElapsedMilliseconds, 0, 150);
            await Task.Delay(400);
        }
        using (TcpClient program = await session.OpenAsync())
            Assert.Equal("hello", await HelloAsync(program));
        Assert.True(activity.Standby.IsOn);

        activity.Standby.Wanted = false; // the screen comes on
        await Until(() => Asked(server).Length == 2);
        Assert.True(Asked(server)[1].IsDefault);
        await Until(() => client.DisconnectTimeout == 1500, 5);
        Assert.False(activity.Standby.IsAgreed);
        await Task.Delay(500);
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
        await push.GetStream().WriteAsync("x"u8.ToArray());
        Assert.Equal("hello", await HelloAsync(push));
    }

    [Fact]
    public async Task An_older_server_is_not_asked_and_keeps_its_times()
    {
        using var server = new FakeServer { Capabilities = Able & ~MozProtocolCapabilities.AdjustableKeepAlive };
        ConnectionActivity activity = Quick();
        using var session = new Session(server, activity: activity);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        activity.Standby.Wanted = true;
        await Until(() => activity.Standby.IsOn);
        await Task.Delay(2500);
        Assert.Empty(Asked(server));
        Assert.False(activity.Standby.IsAgreed);
        Assert.Equal(1500, session.Client.LiteNetManager.DisconnectTimeout);
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_lost_in_standby_is_replaced_when_the_phone_wakes_up(bool byWatchdog)
    {
        using var second = new FakeServer { Capabilities = Able };
        var first = new FakeServer { Capabilities = Able };
        ConnectionActivity activity = Quick();
        using var session = new Session(first, (_, _) => Task.FromResult<ReliableSessionInfo?>(
            new ReliableSessionInfo(new IPEndPoint(IPAddress.Any, 0), second.EndPoint, Key, STUNNATType.OpenInternet)), activity: activity);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        activity.Standby.Wanted = true;
        await Until(() => activity.Standby.IsAgreed);
        Assert.True(await session.Client.CheckAliveAsync(TimeSpan.FromSeconds(5)));
        first.Dispose();
        await Task.Delay(3000);
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting)); // it sleeps

        var clock = Stopwatch.StartNew();
        if (byWatchdog)
        {
            Assert.True(await session.Client.CheckAliveAsync(TimeSpan.FromSeconds(12)));
            Assert.Equal(1, session.Count(StatusResult.UDPReconnecting));
            await Until(() => Asked(second).Length == 1); // the new one is asked to keep quiet as well
            Assert.True(activity.Standby.IsAgreed);
        }
        else
        {
            activity.Standby.Wanted = false;
            await Until(() => session.Count(StatusResult.UDPConnected) == 2, 14);
        }
        Assert.InRange(clock.Elapsed.TotalSeconds, 1, 13);
        using TcpClient program = await session.OpenAsync();
        Assert.Equal("hello", await HelloAsync(program));
        Assert.Equal(0, session.Count(StatusResult.UDPDisconnected));
    }

    [Fact]
    public async Task The_request_held_open_at_the_server_asks_for_few_packets_in_standby()
    {
        using var listener = new HttpListener();
        int port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var held = new List<string?>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext request = await listener.GetContextAsync();
                lock (held) held.Add(request.Request.Headers["isConnected"] + " " + request.Request.Headers[MozProtocol.HoldIntervalHeader]);
                request.Response.SendChunked = true; // and stays open
                await request.Response.OutputStream.WriteAsync("KAP"u8.ToArray());
                await request.Response.OutputStream.FlushAsync();
            }
        });
        int Held() { lock (held) return held.Count; }

        var statuses = new List<StatusResult>();
        var manager = new MozManager($"http://127.0.0.1:{port}/", 4, "127.0.0.1:1");
        manager.StatusUpdated += (_, status) => { lock (statuses) statuses.Add(status); };
        int Connected() { lock (statuses) return statuses.Count(s => s == StatusResult.HTTPConnected); }
        try
        {
            manager._activity.Standby.KeepAlive = KeepAliveTimes.Every(25); // nothing is held open: nothing to replace
            manager._activity.Standby.KeepAlive = default;
            await Task.Delay(300);
            Assert.Equal(0, Held());

            manager.HoldHttpOpen();
            await Until(() => Connected() == 1);
            for (int round = 1; round <= 2; round++)
            {
                manager._activity.Standby.KeepAlive = KeepAliveTimes.Every(25);
                manager._activity.Standby.KeepAlive = KeepAliveTimes.Every(50); // still standby
                await Until(() => Connected() == round * 2);
                manager._activity.Standby.KeepAlive = default;
                await Until(() => Connected() == round * 2 + 1);
            }
            await Task.Delay(500);
            lock (held) Assert.Equal(new[] { "True ", "True 600", "True ", "True 600", "True " }, held);
            // A replaced request is not a lost one, or it would be opened again by itself.
            lock (statuses) Assert.DoesNotContain(statuses, s => s is StatusResult.HTTPDisconnected or StatusResult.HTTPError);
        }
        finally { manager.Dispose(); }
    }

    [Fact]
    public async Task Server_statistics_pause()
    {
        using var server = new FakeServer { Capabilities = Able };
        ConnectionActivity activity = Quick();
        using var session = new Session(server, activity: activity);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        int[] Intervals()
        {
            lock (server.Commands)
                return server.Commands.Where(c => c.Command == ClientCommands.RequestServerStats).Select(c => ClientCommandUtils.ReadServerStatsRequestCommand(c.Packet, 6)).ToArray();
        }
        session.Client.EnableServerStatusInformationStreamingForPeer(interval: 1000);
        await Until(() => Intervals().Length == 1);
        activity.Standby.Wanted = true;
        await Until(() => Intervals().Length == 2);
        activity.Standby.Wanted = false;
        await Until(() => Intervals().Length == 3);
        Assert.Equal([1000, -1, 1000], Intervals());
    }

    [Fact]
    public async Task Streams_of_the_direct_connection_move_to_the_roam_session_without_a_reset()
    {
        using var roam = new FakeServer { Capabilities = Able };
        using var other = new FakeServer { Capabilities = Able };
        roam.Manager.DisconnectTimeout = other.Manager.DisconnectTimeout = 20_000;
        var source = new DirectUdpTests.Source { Server = other, InBand = true };
        ConnectionActivity activity = Quick();
        using var session = new Session(roam, direct: source, disconnectTimeout: 20_000, activity: activity);
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }]);
        var programs = new List<TcpClient>();
        while (other.Data.Count == 0)
        {
            programs.Add(await session.OpenAsync());
            Assert.Equal("hello", await HelloAsync(programs[^1]));
        }
        TcpClient push = programs[^1];
        DirectRelay? relay = null;
        IPEndPoint client = other.Data[0].Peer.EndPoint;
        roam.Unreliable = (peer, message) =>
        {
            if (!DirectRelay.TryReadPort(message, out int port) || port != other.EndPoint.Port) return;
            if (relay == null)
            {
                relay = new DirectRelay(port, () => peer, (data, start, length) => other.Manager.InjectReceived(data, start, length, client));
                other.Manager.SendOverride = relay.Send;
            }
            relay.Receive(message);
        };

        activity.Standby.Wanted = true;
        await Until(() => session.Client.DirectLinks is [{ Relay: not null }]);
        await Until(() => Asked(other).Length == 1);
        Assert.Equal(Standby.InsideAnother, Asked(other)[0]);
        int opened = source.Opened;
        (ushort stream, NetPeer peer) = other.Data[0];
        peer.Send(BitConverter.GetBytes(stream).Concat("hello"u8.ToArray()).ToArray(), 0, DeliveryMethod.ReliableOrdered);
        Assert.Equal("hello", await HelloAsync(push));
        await Task.Delay(1500);
        Assert.Equal(opened, source.Opened); // no new one in standby
        Assert.DoesNotContain(false, source.Reports); // nothing is wrong with UDP here

        using var next = new FakeServer { Capabilities = Able }; // the server opens a new session for a new connection
        source.Server = next;
        activity.Standby.Wanted = false;
        await Until(() => session.Client.DirectLinks.Any(l => l.Relay == null && l.IsUp));
        await push.GetStream().WriteAsync("x"u8.ToArray()); // still the same connection
        Assert.Equal("hello", await HelloAsync(push));
        await Until(() => Asked(other).Any(t => t.IsDefault));
        Assert.Equal(0, session.Count(StatusResult.UDPReconnecting));
        programs.ForEach(p => p.Dispose());
    }

    [Fact]
    public async Task An_unused_direct_connection_ends_in_standby_and_comes_back()
    {
        using var roam = new FakeServer { Capabilities = Able };
        using var other = new FakeServer { Capabilities = Able };
        var source = new DirectUdpTests.Source { Server = other, InBand = true };
        ConnectionActivity activity = Quick();
        using var session = new Session(roam, direct: source, disconnectTimeout: 20_000, activity: activity);
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }]);
        activity.Standby.Wanted = true;
        await Until(() => session.Client.DirectLinks.Length == 0 && other.Manager.ConnectedPeersCount == 0);
        await Task.Delay(1500);
        Assert.Equal(1, source.Opened);
        activity.Standby.Wanted = false;
        await Until(() => session.Client.DirectLinks is [{ RttKnown: true }]);
        Assert.Equal([true, true], source.Reports);
    }

    [Fact]
    public async Task Two_stream_connections_are_enough_and_are_pinged_when_the_server_pings()
    {
        using var server = new IdleModeTests.Server();
        ConnectionActivity activity = Quick();
        using StreamRoutePoolHandle handle = new(server, activity);
        await Until(() => handle.Pool.ReadyConnectionCount == 8);
        activity.Standby.Wanted = true;
        for (int i = 0; !activity.Standby.IsOn; i++) activity.Standby.Update(i * 1000, 0);
        activity.Standby.KeepAlive = KeepAliveTimes.Every(180);
        await Until(() => server.Open.Length == 2, 10);
        await Task.Delay(1500);
        int before = server.Pings;
        await Task.Delay(5000);
        Assert.Equal(before, server.Pings);
        Assert.Equal(2, handle.Pool.ReadyConnectionCount);

        handle.Pool.NoteReceived([0x01, 0, 0]); // data
        handle.Pool.NoteReceived([]);
        await Task.Delay(200);
        Assert.Equal(before, server.Pings);
        handle.Pool.NoteReceived([0x03, 0, 0]);
        await Until(() => server.Pings == before + 2, 1);

        // One dies: noticed with the next ping, replaced, and pinged more often from now on.
        server.Silent = server.Open[0];
        handle.Pool.NoteReceived([0x43, 0, 0]); // with a connection number in the upper bits; still answered
        await Task.Delay(300);
        handle.Pool.NoteReceived([0x43, 0, 0]);
        StreamRouteConnection dead = server.Silent;
        await Until(() => activity.Standby.TimesFor(overStreams: true).PingSeconds == 90, 6);
        Assert.Equal((9, 2), (server.Accepted, handle.Pool.ReadyConnectionCount));
        Assert.Equal(2, server.Open.Except([dead]).Count());

        activity.Standby.Wanted = false;
        activity.Standby.KeepAlive = default;
        activity.Standby.Update(1_000_000, 0);
        activity.Note();
        await Until(() => handle.Pool.ReadyConnectionCount == 8);
    }

    [Fact]
    public async Task Connections_a_nat_has_forgotten_are_replaced_together_when_the_phone_sends()
    {
        using var server = new IdleModeTests.Server();
        ConnectionActivity activity = Quick();
        using StreamRoutePoolHandle handle = new(server, activity);
        await Until(() => handle.Pool.ReadyConnectionCount == 8);
        activity.Standby.Wanted = true;
        for (int i = 0; !activity.Standby.IsOn; i++) activity.Standby.Update(i * 1000, 0);
        activity.Standby.KeepAlive = KeepAliveTimes.Every(180);
        await Until(() => server.Open.Length == 2, 10);

        // Alive: the first data has pings of its own behind it, but the connection for the answers is pinged too. All stay.
        await Task.Delay(500);
        lock (server.Pinged) server.Pinged.Clear();
        for (int i = 0; i < 5; i++) Assert.True(handle.Pool.TrySendData(new byte[100]));
        await Until(() => { lock (server.Pinged) return server.Pinged.Count == 2; }, 1);
        await Task.Delay(4000);
        Assert.Equal(8, server.Accepted);

        server.Forgotten = server.Open;
        handle.Pool.NoteReceived([0x03, 0, 0]); // the last ping this server answers
        await Task.Delay(10_200);
        var clock = Stopwatch.StartNew();
        Assert.True(handle.Pool.TrySendData(new byte[100]));
        await Until(() => server.Accepted == 10 && server.Open.Except(server.Forgotten).Count() == 2 &&
                          activity.Standby.TimesFor(overStreams: true).PingSeconds < 180, 6);
        Assert.InRange(clock.Elapsed.TotalSeconds, 2, 5.5); // before: 8 s for each, one after the other
        await Task.Delay(1500);
        Assert.Equal((2, 90), (handle.Pool.ReadyConnectionCount, activity.Standby.TimesFor(overStreams: true).PingSeconds)); // once for both
    }

    private sealed class StreamRoutePoolHandle(IdleModeTests.Server server, ConnectionActivity activity) : IDisposable
    {
        public MozUtil.Clients.MPRoam.StreamRoutePool Pool { get; } = IdleModeTests.PoolTo(server, activity, 8);
        public void Dispose() => Pool.Dispose();
    }

    [Fact]
    public void The_mobile_network_beside_wifi_is_let_go()
    {
        NetworkPath Make(string name, string address, bool metered) => new()
        {
            Name = name, Address4 = IPAddress.Parse(address), HasDefaultRoute4 = true, IsMetered = metered, PlatformHandle = 7,
            Kind = metered ? NetworkPathKind.Cellular : NetworkPathKind.WiFi, Metric = metered ? 300 : 100
        };
        NetworkPath wifi = Make("wlan0", "192.168.1.5", false), cell = Make("rmnet0", "10.2.0.2", true);
        NetworkPath[] interfaces = [wifi, cell];
        var set = new NetworkPathSet(new NetworkPathPolicy(NetworkPathMode.All, [], allowMeteredWithUnmetered: true),
            new NetworkPathMonitor(() => interfaces, null, 0), _ => wifi.Address4, () => true) { Server = IPAddress.Parse("203.0.113.1") };
        Assert.Equal(2, set.Current.Paths.Count);
        Assert.True(set.WantsSecondary);
        set.PowerSaving = true;
        Assert.Equal("wlan0", Assert.Single(set.Current.Paths).Name);
        Assert.False(set.WantsSecondary);
        interfaces = [cell];
        Thread.Sleep(5);
        Assert.Equal("rmnet0", Assert.Single(set.Current.Paths).Name); // alone it is what there is
        interfaces = [wifi, cell];
        set.PowerSaving = false;
        Thread.Sleep(5);
        Assert.Equal(2, set.Current.Paths.Count);
        Assert.True(set.WantsSecondary);
    }
}
