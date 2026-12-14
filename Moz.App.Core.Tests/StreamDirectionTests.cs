using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;
using MozUtil.Types;

namespace Moz.App.Core.Tests;

/// <summary>One-way MPRoam stream connections and how many of them each direction gets.</summary>
public sealed class StreamDirectionTests
{
    private const string Seed = "direction-test";

    [Theory]
    [InlineData(MPRoamDirection.Both)]
    [InlineData(MPRoamDirection.Up)]
    [InlineData(MPRoamDirection.Down)]
    public void Direction_travels_in_the_hello(MPRoamDirection direction)
    {
        MZRoamProtocol.DeriveSeedMasks(Seed, out byte mask, out _, out byte[] key);
        byte[] hello = MZRoamProtocol.BuildHelloPacket(Seed, 7, 100,
            capabilities: MZRoamProtocol.ClientHelloCapabilities | MPRoamProtocol.DirectionCapability(direction));
        Assert.True(MZRoamProtocol.TryParseAndVerifyHello(hello, mask, key, 100, 2, out _, out _, out _, out MozProtocolCapabilities caps));
        Assert.Equal(direction, MPRoamProtocol.ReadDirection(caps));
        Assert.Equal(MZRoamProtocol.ClientHelloCapabilities, caps & MZRoamProtocol.ClientHelloCapabilities);
    }

    [Theory]
    [InlineData(MPRoamControlKind.Direction, 2)]
    [InlineData(MPRoamControlKind.Limited, 100)]
    public void New_control_frames_round_trip(MPRoamControlKind kind, long value)
    {
        Span<byte> frame = stackalloc byte[16];
        int length = MPRoamProtocol.WriteControl(frame, 0x5A, kind, value);
        Assert.True(MPRoamProtocol.TryReadControl(frame[..length], 0x5A, out MPRoamControlKind read, out long readValue));
        Assert.Equal((kind, value), (read, readValue));
    }

    private const double Mb = 1e6;

    /// <summary>Runs the controller against a link where each connection carries at most 1 MB/s and all together <paramref name="capacity"/>.</summary>
    private static List<int> Run(StreamRouteGrowth growth, double capacity, int seconds, double demand = double.MaxValue, long from = 0)
    {
        var targets = new List<int>();
        for (int i = 1; i <= seconds; i++)
        {
            double possible = Math.Min(capacity, growth.Target * Mb);
            growth.Update((from + i) * 1000, Math.Min(demand, possible), demand > possible, open: true);
            targets.Add(growth.Target);
        }
        return targets;
    }

    [Fact]
    public void Grows_while_each_connection_is_the_limit()
    {
        var growth = new StreamRouteGrowth(4, 16);
        List<int> targets = Run(growth, 100 * Mb, 40);
        Assert.Equal(16, targets[^1]);
        Assert.Contains(8, targets);
        Assert.True(targets.IndexOf(8) < 5);
    }

    [Fact]
    public void Goes_back_when_the_network_is_full_and_waits_longer_each_time()
    {
        var growth = new StreamRouteGrowth(4, 16);
        List<int> targets = Run(growth, 4 * Mb, 240);
        Assert.Equal(4, targets[^1]);
        Assert.DoesNotContain(16, targets);
        int tries = targets.Zip(targets.Skip(1)).Count(x => x is { First: 4, Second: 8 });
        Assert.Equal(3, tries); // at once, after 60 s, after 120 s more
    }

    [Fact]
    public void Stops_growing_where_it_no_longer_helps()
    {
        var growth = new StreamRouteGrowth(4, 16);
        Assert.Equal(8, Run(growth, 8 * Mb, 60)[^1]);
    }

    [Fact]
    public void Light_load_never_grows_and_extra_connections_go_when_idle()
    {
        var growth = new StreamRouteGrowth(4, 16);
        Assert.All(Run(growth, 100 * Mb, 60, demand: 2 * Mb), t => Assert.Equal(4, t));
        Assert.False(growth.MostlyLimited);
        Run(growth, 100 * Mb, 40, from: 60);
        Assert.Equal(16, growth.Target);
        Assert.True(growth.MostlyLimited);
        List<int> idle = Run(growth, 100 * Mb, 70, demand: 0, from: 100);
        Assert.Equal(16, idle[30]);
        Assert.Equal(4, idle[^1]);
    }

    /// <summary>
    /// The real pool against a minimal server on loopback: half of the connections ask for each direction, and after the
    /// server confirmed them the client sends data only on the upstream ones. An older server changes nothing.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pool_alternates_and_sends_only_upstream(bool serverKnowsDirections)
    {
        MZRoamProtocol.DeriveSeedMasks(Seed, out byte mask, out uint sessionMask, out byte[] key);
        var data = new Dictionary<int, int>();
        var asked = new List<MPRoamDirection>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accept = new Thread(() =>
        {
            try { while (true) { Socket s = listener.AcceptSocket(); new Thread(() => Serve(s)) { IsBackground = true }.Start(); } }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { }
        }) { IsBackground = true };
        accept.Start();

        void Serve(Socket socket)
        {
            try
            {
                StreamRouteChannel channel = StreamRouteChannel.ForAcceptedTcp(socket);
                byte[] frame = new byte[MPRoamProtocol.MaxFrameLength];
                int length = channel.ReadFrame(frame);
                Assert.True(MZRoamProtocol.TryParseAndVerifyHello(frame.AsSpan(0, length), mask, key, 100, 2, out ulong nonce, out _, out _, out var caps));
                MPRoamDirection direction = MPRoamProtocol.ReadDirection(caps);
                int index;
                lock (asked) { index = asked.Count; asked.Add(direction); data[index] = 0; }
                channel.WriteFrame(MZRoamProtocol.BuildHelloAckPacket(mask, sessionMask, key, nonce, 77, "key"u8));
                channel.ClearReadTimeout();
                var connection = new StreamRouteConnection(index, "test", channel, mask,
                    _ => { lock (asked) data[index]++; }, (_, _) => { });
                if (serverKnowsDirections)
                    connection.TrySendControl(MPRoamControlKind.Direction, (long)direction);
                connection.Start();
            }
            catch (Exception) { socket.Dispose(); }
        }

        Assert.True(MPRoamEndpoint.TryParse($"tcp=127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", "x", 80, false, out MPRoamEndpoint endpoint));
        using var pool = new StreamRoutePool([endpoint], new StreamRoutePoolOptions { ConnectionCount = 6, RotateMaxSeconds = 0 }, mask,
            d => MZRoamProtocol.BuildHelloPacket(Seed, 7, 100, capabilities: MZRoamProtocol.ClientHelloCapabilities | MPRoamProtocol.DirectionCapability(d)),
            (ReadOnlySpan<byte> f, out uint id, out string k) => MZRoamProtocol.TryParseAndVerifyHelloAck(f, Seed, 7, out id, out k), _ => { });
        pool.Start();
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 8000 && (pool.ReadyConnectionCount < 6 || pool.ReadyRoutes.Count(r => !r.SendsData) < (serverKnowsDirections ? 3 : 0)))
            Thread.Sleep(20);
        Assert.Equal(6, pool.ReadyConnectionCount);
        Assert.Equal(serverKnowsDirections ? 3 : 6, pool.ReadyRoutes.Count(r => r.SendsData));
        for (int i = 0; i < 400; i++)
            Assert.True(pool.TrySendData(new byte[1400]));
        Thread.Sleep(500);
        lock (asked)
        {
            Assert.Equal(3, asked.Count(d => d == MPRoamDirection.Up));
            Assert.Equal(3, asked.Count(d => d == MPRoamDirection.Down));
            Assert.Equal(400, data.Values.Sum());
            if (serverKnowsDirections)
                Assert.All(data.Where(d => asked[d.Key] == MPRoamDirection.Down), d => Assert.Equal(0, d.Value));
        }
    }

    /// <summary>A server on 127.0.0.1 and 127.0.0.2 that counts data packets and hellos per address.</summary>
    private sealed class TwoAddressServer : IDisposable
    {
        private readonly TcpListener[] _listeners;
        private readonly bool _knowsDirections;
        private readonly List<StreamRouteConnection> _connections = new();
        public readonly int[] Data = new int[2];
        public readonly List<MPRoamDirection>[] Asked = { new(), new() };
        public int Port { get; }

        public TwoAddressServer(bool secondListens = true, bool knowsDirections = true)
        {
            _knowsDirections = knowsDirections;
            var first = new TcpListener(IPAddress.Loopback, 0);
            first.Start();
            Port = ((IPEndPoint)first.LocalEndpoint).Port;
            _listeners = secondListens ? new[] { first, new TcpListener(IPAddress.Parse("127.0.0.2"), Port) } : new[] { first };
            if (secondListens) _listeners[1].Start();
            for (int i = 0; i < _listeners.Length; i++)
            {
                int address = i;
                new Thread(() =>
                {
                    try { while (true) { Socket s = _listeners[address].AcceptSocket(); new Thread(() => Serve(s, address)) { IsBackground = true }.Start(); } }
                    catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { }
                }) { IsBackground = true }.Start();
            }
        }

        private void Serve(Socket socket, int address)
        {
            try
            {
                MZRoamProtocol.DeriveSeedMasks(Seed, out byte mask, out uint sessionMask, out byte[] key);
                StreamRouteChannel channel = StreamRouteChannel.ForAcceptedTcp(socket);
                byte[] frame = new byte[MPRoamProtocol.MaxFrameLength];
                int length = channel.ReadFrame(frame);
                Assert.True(MZRoamProtocol.TryParseAndVerifyHello(frame.AsSpan(0, length), mask, key, 100, 2, out ulong nonce, out _, out _, out var caps));
                MPRoamDirection direction = MPRoamProtocol.ReadDirection(caps);
                channel.WriteFrame(MZRoamProtocol.BuildHelloAckPacket(mask, sessionMask, key, nonce, 77, "key"u8));
                channel.ClearReadTimeout();
                var connection = new StreamRouteConnection(0, "test", channel, mask, _ => Interlocked.Increment(ref Data[address]), (_, _) => { });
                lock (_connections) { Asked[address].Add(direction); _connections.Add(connection); }
                if (_knowsDirections) connection.TrySendControl(MPRoamControlKind.Direction, (long)direction);
                connection.Start();
            }
            catch (Exception) { socket.Dispose(); }
        }

        public void Dispose()
        {
            foreach (TcpListener listener in _listeners) listener.Stop();
            lock (_connections) foreach (StreamRouteConnection connection in _connections) connection.Close("test over");
        }
    }

    private static StreamRoutePool PoolTo(int port, int connections)
    {
        MZRoamProtocol.DeriveSeedMasks(Seed, out byte mask, out _, out _);
        string[] specs = { $"tcp=127.0.0.1:{port}@dir=up", $"tcp=127.0.0.2:{port}@dir=down" };
        var endpoints = specs.Select(s => { Assert.True(MPRoamEndpoint.TryParse(s, "x", 80, false, out MPRoamEndpoint e)); return e; }).ToList();
        var pool = new StreamRoutePool(endpoints, new StreamRoutePoolOptions { ConnectionCount = connections, RotateMaxSeconds = 0 }, mask,
            d => MZRoamProtocol.BuildHelloPacket(Seed, 7, 100, capabilities: MZRoamProtocol.ClientHelloCapabilities | MPRoamProtocol.DirectionCapability(d)),
            (ReadOnlySpan<byte> f, out uint id, out string k) => MZRoamProtocol.TryParseAndVerifyHelloAck(f, Seed, 7, out id, out k), _ => { });
        pool.Start();
        return pool;
    }

    private static void WaitFor(Func<bool> condition)
    {
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 8000 && !condition()) Thread.Sleep(20);
        Assert.True(condition());
    }

    [Theory]
    [InlineData(6, 3, true)]
    [InlineData(6, 3, false)] // an older server: what the client sends still keeps to the upstream address
    [InlineData(1, 1, true)] // one connection cannot use both addresses: it becomes one for each direction
    public void Each_direction_uses_only_its_own_address(int connections, int perDirection, bool serverKnowsDirections)
    {
        using var server = new TwoAddressServer(knowsDirections: serverKnowsDirections);
        using StreamRoutePool pool = PoolTo(server.Port, connections);
        WaitFor(() => pool.ReadyConnectionCount == 2 * perDirection && pool.ReadyRoutes.Count(r => !r.SendsData) == perDirection);
        for (int i = 0; i < 400; i++)
            Assert.True(pool.TrySendData(new byte[1400]));
        WaitFor(() => Volatile.Read(ref server.Data[0]) == 400);
        Assert.Equal(0, server.Data[1]);
        Assert.Equal(Enumerable.Repeat(MPRoamDirection.Up, perDirection), server.Asked[0]);
        Assert.Equal(Enumerable.Repeat(MPRoamDirection.Down, perDirection), server.Asked[1]);
    }

    [Fact]
    public void A_blocked_address_does_not_hold_up_the_other_direction()
    {
        using var server = new TwoAddressServer(secondListens: false);
        using StreamRoutePool pool = PoolTo(server.Port, 6);
        WaitFor(() => pool.ReadyConnectionCount == 3);
        Assert.True(pool.TrySendData(new byte[1400]));
        WaitFor(() => Volatile.Read(ref server.Data[0]) == 1);
    }

    [Fact]
    public void The_link_table_says_which_server_address_each_connection_reached()
    {
        using var server = new TwoAddressServer();
        using StreamRoutePool pool = PoolTo(server.Port, 2);
        WaitFor(() => pool.ReadyConnectionCount == 2 && pool.ReadyRoutes.Count(r => !r.SendsData) == 1);

        var stats = new List<MozUtil.Types.LinkStat>();
        pool.CollectStats(stats);
        foreach ((string direction, string address) in new[] { ("Upload only", "127.0.0.1"), ("Download only", "127.0.0.2") })
        {
            MozUtil.Types.LinkStat stat = Assert.Single(stats, s => s.Details!.Contains(("Direction", direction)));
            Assert.Contains(("Server IP", $"{address}:{server.Port}"), stat.Details!);
            var row = new Moz.App.Core.Models.LinkStatRow(stat.Key);
            row.Update(stat, 1);
            Assert.Equal($"{address}:{server.Port}", row.Details.Single(d => d.Name == "Server IP").Value);
            Assert.Equal(["Received", "Sent"], row.Details.TakeLast(2).Select(d => d.Name));
        }
    }
}
