using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using MozUtil;
using MozUtil.Clients;
using MozUtil.NatUtils;
using MozUtil.Net;
using MozUtil.Types;
using STUN;

namespace Moz.App.Core.Tests;

/// <summary>A lost server must reset its streams (never continue them with a gap) and come back by itself (2026-12-14).</summary>
public sealed class ReliableReconnectTests
{
    internal const string Key = "keys"; // also valid Base64, as roam servers send it

    /// <summary>Sends the stream id and "hello" back to every stream that says something.</summary>
    internal sealed class FakeServer : IDisposable
    {
        private readonly EventBasedNetListener _listener = new();
        public NetManager Manager { get; }
        public List<(ushort Stream, NetPeer Peer)> Data { get; } = new();
        public List<ushort> Closes { get; } = new();
        public Action<NetPeer, byte[]>? Unreliable;
        /// <summary>What it says it can do; without it says nothing, like the oldest servers.</summary>
        public MozProtocolCapabilities? Capabilities;
        public List<(ClientCommands Command, byte[] Packet)> Commands { get; } = new();

        public FakeServer(int port = 0, int maxPeers = int.MaxValue)
        {
            _listener.ConnectionRequestEvent += request =>
            {
                if (Manager!.ConnectedPeersCount < maxPeers) request.AcceptIfKey(Key);
                else request.Reject();
            };
            _listener.NetworkReceiveEvent += (peer, reader, channel, method) =>
            {
                byte[] data = reader.GetRemainingBytes();
                if (method == DeliveryMethod.Unreliable)
                {
                    Unreliable?.Invoke(peer, data);
                    return;
                }
                ushort id = BitConverter.ToUInt16(data, 0);
                if (id == 0)
                {
                    if (data.Length == 4) lock (Closes) Closes.Add(BitConverter.ToUInt16(data, 2));
                    else if (data.Length >= 6)
                    {
                        var command = (ClientCommands)BitConverter.ToUInt16(data, 4);
                        lock (Commands) Commands.Add((command, data));
                        if (command == ClientCommands.ProtocolHello && Capabilities is { } able)
                            peer.Send(MozProtocol.BuildHello((ushort)ServerCommands.ProtocolHello, able), DeliveryMethod.ReliableUnordered);
                    }
                    return;
                }
                lock (Data) Data.Add((id, peer));
                peer.Send(BitConverter.GetBytes(id).Concat("hello"u8.ToArray()).ToArray(), channel, DeliveryMethod.ReliableOrdered);
            };
            Manager = new NetManager(_listener) { ChannelsCount = 4, UnsyncedEvents = true, AutoRecycle = true, DisconnectTimeout = 1500 };
            Assert.True(Manager.Start(port));
        }

        public IPEndPoint EndPoint => new(IPAddress.Loopback, Manager.LocalPort);
        public void Dispose() => Manager.Stop(false);
    }

    internal sealed class Session : IDisposable
    {
        public LiteNetMozClient Client { get; }
        public List<StatusResult> Statuses { get; } = new();

        public Session(FakeServer server, Func<NetworkPath?, CancellationToken, Task<ReliableSessionInfo?>>? renew = null,
            NetworkPathSet? paths = null, IDirectSessionSource? direct = null, int disconnectTimeout = 1500,
            ConnectionActivity? activity = null, STUNNATType nat = STUNNATType.OpenInternet)
        {
            Client = new LiteNetMozClient(new IPEndPoint(IPAddress.Any, 0), server.EndPoint, 4, FreePort(), 0)
            {
                DisconnectTimeout = disconnectTimeout,
                RenewSession = renew,
                Paths = paths,
                DirectSessions = direct,
                Activity = activity ?? new ConnectionActivity(),
                SameSessionWindow = renew == null ? ReconnectPolicy.SameSessionWindow : TimeSpan.FromSeconds(1)
            };
            Client.StatusUpdate += (_, status) => { lock (Statuses) Statuses.Add(status); };
            _ = Client.Start(new udpConnectionInfo { ConnectionKey = Key }, nat,
                paths?.Current.Paths.FirstOrDefault(), paths?.Current.Bind == true);
        }

        public int Count(StatusResult status) { lock (Statuses) return Statuses.Count(s => s == status); }

        public async Task<TcpClient> OpenAsync()
        {
            var program = new TcpClient();
            await program.ConnectAsync(IPAddress.Loopback, Client.TcpListenPort);
            await program.GetStream().WriteAsync("x"u8.ToArray());
            return program;
        }

        public void Dispose() => Client.Dispose();
    }

    internal static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    internal static async Task Until(Func<bool> condition, int seconds = 15)
    {
        for (int i = 0; i < seconds * 50; i++)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("Timed out.");
    }

    internal static async Task<string> HelloAsync(TcpClient program)
    {
        var buffer = new byte[5];
        await program.GetStream().ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        return System.Text.Encoding.ASCII.GetString(buffer);
    }

    [Fact]
    public async Task A_lost_peer_resets_its_streams_and_new_ones_wait_for_the_next_peer()
    {
        using var server = new FakeServer();
        using var session = new Session(server);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        using TcpClient old = await session.OpenAsync();
        Assert.Equal("hello", await HelloAsync(old));

        server.Manager.DisconnectAll(); // the client's peer is lost, the session can be resumed
        var reset = await Assert.ThrowsAsync<IOException>(() => old.GetStream().ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(SocketError.ConnectionReset, Assert.IsType<SocketException>(reset.InnerException).SocketErrorCode);

        using TcpClient next = await session.OpenAsync(); // before the reconnect: waits, is not refused
        Assert.Equal("hello", await HelloAsync(next));
        await Until(() => session.Count(StatusResult.UDPConnected) == 2);
        Assert.Equal(1, session.Count(StatusResult.UDPReconnecting));
        Assert.Equal(0, session.Count(StatusResult.UDPDisconnected));
        Assert.Equal(2, server.Data.Select(d => d.Stream).Distinct().Count()); // a fresh id
        await Until(() => { lock (server.Closes) return server.Closes.Contains(server.Data[0].Stream); }); // older servers need to be told
    }

    [Fact]
    public async Task A_dead_session_is_replaced_by_a_new_one_with_the_listener_still_open()
    {
        using var second = new FakeServer();
        int renewals = 0;
        var first = new FakeServer();
        using var session = new Session(first, (_, _) => Task.FromResult<ReliableSessionInfo?>(
            ++renewals == 1 ? null : new ReliableSessionInfo(new IPEndPoint(IPAddress.Any, 0), second.EndPoint, Key, STUNNATType.OpenInternet)));
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        int port = session.Client.TcpListenPort;
        first.Dispose();
        await Until(() => session.Count(StatusResult.UDPConnected) == 2, 25);
        Assert.Equal(2, renewals);
        Assert.Equal(port, session.Client.TcpListenPort);
        using TcpClient program = await session.OpenAsync();
        Assert.Equal("hello", await HelloAsync(program));
        Assert.Equal(0, session.Count(StatusResult.UDPDisconnected));
    }

    [Fact]
    public async Task Disposing_while_reconnecting_ends_once()
    {
        var server = new FakeServer();
        var session = new Session(server);
        await Until(() => session.Count(StatusResult.UDPConnected) == 1);
        server.Dispose();
        await Until(() => session.Count(StatusResult.UDPReconnecting) == 1);
        session.Dispose();
        await Task.Delay(1000);
        Assert.Equal(1, session.Count(StatusResult.UDPDisconnected));
        Assert.Equal(1, session.Count(StatusResult.UDPConnected));
    }

    [Fact]
    public void The_same_session_is_tried_first_then_new_ones_without_end()
    {
        var policy = new ReconnectPolicy(canRenew: true, new Random(1));
        double same = Enumerable.Range(0, 4).Sum(_ => policy.Next(TimeSpan.FromSeconds(1)).Delay.TotalSeconds);
        Assert.InRange(same, 7.5 * 0.8, 7.5 * 1.2); // 0.5 + 1 + 2 + 4
        Assert.Equal(ReconnectAction.SameSession, policy.Next(TimeSpan.FromSeconds(11)).Action);
        Assert.Equal((ReconnectAction.NewSession, TimeSpan.Zero), policy.Next(TimeSpan.FromSeconds(12)));
        for (int i = 0; i < 50; i++)
        {
            var (action, delay) = policy.Next(TimeSpan.FromMinutes(9));
            Assert.Equal(ReconnectAction.NewSession, action);
            Assert.InRange(delay.TotalSeconds, 2.4, 12 * 1.2); // somebody is waiting
        }
        for (int i = 0; i < 50; i++)
            Assert.InRange(policy.Next(TimeSpan.FromHours(1)).Delay.TotalSeconds, 30 * 0.8, 30 * 1.2);
    }

    [Fact]
    public void A_changed_network_shortens_the_wait_for_the_old_session()
    {
        var policy = new ReconnectPolicy(canRenew: true, new Random(1));
        policy.NetworkChanged(TimeSpan.FromSeconds(2));
        Assert.Equal(ReconnectAction.SameSession, policy.Next(TimeSpan.FromSeconds(2)).Action);
        Assert.Equal(ReconnectAction.NewSession, policy.Next(TimeSpan.FromSeconds(6)).Action);

        var single = new ReconnectPolicy(canRenew: false);
        single.NetworkChanged(TimeSpan.FromSeconds(2));
        Assert.Equal(ReconnectAction.SameSession, single.Next(TimeSpan.FromSeconds(11)).Action);
        Assert.Equal(ReconnectAction.GiveUp, single.Next(TimeSpan.FromSeconds(41)).Action);
    }

    [Fact]
    public void After_a_sleep_a_new_session_comes_at_once()
    {
        var policy = new ReconnectPolicy(canRenew: true, new Random(1));
        policy.Next(TimeSpan.FromSeconds(1));
        policy.Resumed(TimeSpan.FromHours(8));
        Assert.Equal((ReconnectAction.NewSession, TimeSpan.Zero), policy.Next(TimeSpan.FromHours(8)));

        policy = new ReconnectPolicy(canRenew: true, new Random(1)); // asleep while the renewals had long pauses
        for (int i = 0; i < 9; i++) policy.Next(TimeSpan.FromMinutes(20));
        policy.Resumed(TimeSpan.FromHours(8));
        Assert.Equal((ReconnectAction.NewSession, TimeSpan.Zero), policy.Next(TimeSpan.FromHours(8)));
    }

    [Fact]
    public void Time_goes_on_while_the_computer_sleeps()
    {
        long now = RealTime.NowMs, suspended = RealTime.SuspendedMs;
        Thread.Sleep(300);
        Assert.InRange(RealTime.NowMs - now, 295, 1500);
        Assert.InRange(RealTime.SuspendedMs - suspended, -2, 2); // awake
        if (OperatingSystem.IsLinux())
        {
            double uptime = double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(RealTime.NowMs / 1000.0 - uptime, -2, 2); // /proc/uptime counts suspended time, like CLOCK_BOOTTIME
        }
    }
}
