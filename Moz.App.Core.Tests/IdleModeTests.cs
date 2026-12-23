using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MozUtil.Clients;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;

namespace Moz.App.Core.Tests;

/// <summary>An unused connection is looked after less often, and nothing may get lost or late because of it.</summary>
public sealed class IdleModeTests
{
    private const string Seed = "idle-seed";

    [Fact]
    public async Task The_first_use_ends_a_long_pause_at_once()
    {
        var activity = new ConnectionActivity(idleAfterMs: 50);
        var changes = new List<bool>();
        activity.IdleChanged += idle => { lock (changes) changes.Add(idle); };
        using ConnectionActivity.Waiter blocking = activity.CreateWaiter();
        using ConnectionActivity.Waiter waiting = activity.CreateWaiter();
        Assert.False(activity.IsIdle);
        blocking.Wait(60, 10_000);
        blocking.Wait(0, 0);
        await waiting.WaitAsync(0, 0, CancellationToken.None);
        Assert.True(activity.IsIdle);

        var clock = Stopwatch.StartNew();
        Task first = Task.Run(() => blocking.Wait(1, 10_000));
        Task second = waiting.WaitAsync(1, 10_000, CancellationToken.None);
        await Task.Delay(200);
        Assert.False(first.IsCompleted || second.IsCompleted);
        activity.Note();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.InRange(clock.ElapsedMilliseconds, 190, 1000);
        Assert.False(activity.IsIdle);
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public void Use_is_never_missed_while_it_becomes_idle()
    {
        // Idle almost at once, against a thread that uses it again at every possible moment.
        var activity = new ConnectionActivity(idleAfterMs: 2);
        using ConnectionActivity.Waiter pause = activity.CreateWaiter();
        long used = 0, seen = 0;
        var stop = false;
        var user = new Thread(() =>
        {
            var random = new Random(1);
            while (!Volatile.Read(ref stop))
            {
                Interlocked.Increment(ref used);
                activity.Note();
                var clock = Stopwatch.StartNew();
                while (Volatile.Read(ref seen) != Volatile.Read(ref used))
                    if (clock.ElapsedMilliseconds > 2000)
                        return; // the loop slept through it
                var gap = Stopwatch.StartNew(); // around the 2 ms at which it becomes idle
                while (gap.Elapsed.TotalMilliseconds < 1.9 + random.NextDouble() * 0.2) { }
            }
        });
        user.Start();
        var total = Stopwatch.StartNew();
        while (total.ElapsedMilliseconds < 3000)
        {
            pause.Wait(0, 5000);
            Volatile.Write(ref seen, Volatile.Read(ref used));
        }
        bool alive = user.IsAlive;
        Volatile.Write(ref stop, true);
        Volatile.Write(ref seen, long.MaxValue);
        Assert.True(alive, $"use {used} was only noticed after the pause");
        Assert.True(used > 200, $"only {used} rounds");
    }

    /// <summary>Stream routes on loopback whose server can go silent without closing anything.</summary>
    internal sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<StreamRouteConnection> _connections = new();
        public int Accepted, Pings;
        public readonly HashSet<StreamRouteConnection> Pinged = new();
        public volatile StreamRouteConnection? Silent;
        /// <summary>As if a NAT between had forgotten them.</summary>
        public volatile StreamRouteConnection[] Forgotten = [];
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Server()
        {
            _listener.Start();
            new Thread(() =>
            {
                try { while (true) { Socket s = _listener.AcceptSocket(); new Thread(() => Serve(s)) { IsBackground = true }.Start(); } }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { }
            }) { IsBackground = true }.Start();
        }

        public StreamRouteConnection[] Open { get { lock (_connections) return _connections.Where(c => !c.IsClosed).ToArray(); } }

        private void Serve(Socket socket)
        {
            try
            {
                MZRoamProtocol.DeriveSeedMasks(Seed, out byte mask, out uint sessionMask, out byte[] key);
                StreamRouteChannel channel = StreamRouteChannel.ForAcceptedTcp(socket);
                byte[] frame = new byte[MPRoamProtocol.MaxFrameLength];
                int length = channel.ReadFrame(frame);
                MZRoamProtocol.TryParseAndVerifyHello(frame.AsSpan(0, length), mask, key, 100, 2, out ulong nonce, out _, out _, out _);
                channel.WriteFrame(MZRoamProtocol.BuildHelloAckPacket(mask, sessionMask, key, nonce, 77, "key"u8));
                channel.ClearReadTimeout();
                Interlocked.Increment(ref Accepted);
                var connection = new StreamRouteConnection(0, "test", channel, mask, _ => { }, (_, _) => { }, (c, kind, _) =>
                {
                    if (kind == MPRoamControlKind.Ping)
                    {
                        Interlocked.Increment(ref Pings);
                        lock (Pinged) Pinged.Add(c);
                    }
                    while (ReferenceEquals(Silent, c) || Forgotten.Contains(c)) Thread.Sleep(20); // reads and answers nothing more
                });
                lock (_connections) _connections.Add(connection);
                connection.Start();
            }
            catch (Exception) { socket.Dispose(); }
        }

        public void Dispose()
        {
            Silent = null;
            Forgotten = [];
            _listener.Stop();
            lock (_connections) foreach (StreamRouteConnection connection in _connections) connection.Close("test over");
        }
    }

    internal static StreamRoutePool PoolTo(Server server, ConnectionActivity activity, int connections, int rotateSeconds = 0)
    {
        MZRoamProtocol.DeriveSeedMasks(Seed, out byte mask, out _, out _);
        Assert.True(MPRoamEndpoint.TryParse($"tcp=127.0.0.1:{server.Port}", "x", 80, false, out MPRoamEndpoint endpoint));
        var pool = new StreamRoutePool([endpoint], new StreamRoutePoolOptions { ConnectionCount = connections, RotateMinSeconds = rotateSeconds, RotateMaxSeconds = rotateSeconds }, mask,
            d => MZRoamProtocol.BuildHelloPacket(Seed, 7, 100, capabilities: MZRoamProtocol.ClientHelloCapabilities | MPRoamProtocol.DirectionCapability(d)),
            (ReadOnlySpan<byte> f, out uint id, out string k) => MZRoamProtocol.TryParseAndVerifyHelloAck(f, Seed, 7, out id, out k), _ => { }) { Activity = activity };
        pool.Start();
        return pool;
    }

    private static async Task Until(Func<bool> condition, double seconds = 8)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, "timed out");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Idle_stream_routes_are_pinged_less_often_but_often_enough_for_the_server()
    {
        using var server = new Server();
        var activity = new ConnectionActivity(idleAfterMs: 300);
        using StreamRoutePool pool = PoolTo(server, activity, 8);
        await Until(() => pool.ReadyConnectionCount == 8);
        await Until(() => activity.IsIdle);
        int before = server.Pings;
        var longestSilence = 0.0;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 9000)
        {
            foreach (StreamRouteConnection c in server.Open)
                longestSilence = Math.Max(longestSilence, (Stopwatch.GetTimestamp() - Volatile.Read(ref c.LastReceiveTimestamp)) / (double)Stopwatch.Frequency);
            await Task.Delay(50);
        }
        Assert.InRange(server.Pings - before, 8 * 2, 8 * 4); // 8 * 9 when used
        Assert.True(longestSilence < 5, $"silent for {longestSilence:0.0} s; servers close a connection after 10 s");
        Assert.Equal(8, pool.ReadyConnectionCount);
        Assert.Equal(8, server.Accepted);
    }

    [Fact]
    public async Task A_dead_stream_route_is_replaced_also_while_idle_and_waking_up_kills_none()
    {
        using var server = new Server();
        var activity = new ConnectionActivity(idleAfterMs: 300);
        using StreamRoutePool pool = PoolTo(server, activity, 4);
        await Until(() => pool.ReadyConnectionCount == 4);
        await Until(() => activity.IsIdle);
        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(700 + 250 * i); // every phase of the 3 s between pings
            activity.Note();
            await Task.Delay(350);
        }
        Assert.Equal(4, server.Accepted);

        await Until(() => activity.IsIdle);
        lock (server.Pinged) server.Pinged.Clear();
        StreamRouteConnection dead = server.Open[0];
        server.Silent = dead;
        await Until(() => { lock (server.Pinged) return server.Pinged.Contains(dead); }); // the last ping it answers
        var clock = Stopwatch.StartNew();
        await Until(() => server.Accepted == 5 && pool.ReadyConnectionCount == 4, 12);
        Assert.InRange(clock.Elapsed.TotalSeconds, 5, 10); // at most 4 s to the next ping, and 5 s without an answer
    }

    [Fact]
    public async Task Idle_connections_are_not_rotated_and_not_all_at_once_afterwards()
    {
        using var server = new Server();
        var activity = new ConnectionActivity(idleAfterMs: 300);
        using StreamRoutePool pool = PoolTo(server, activity, 6, rotateSeconds: 2);
        await Until(() => pool.ReadyConnectionCount == 6);
        await Until(() => activity.IsIdle);
        await Task.Delay(4500);
        Assert.Equal(6, server.Accepted);

        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 4000)
        {
            activity.Note();
            await Task.Delay(50);
        }
        Assert.Equal(6, server.Accepted); // the connections needed now stay as they are
        while (clock.ElapsedMilliseconds < 7500)
        {
            activity.Note();
            await Task.Delay(50);
        }
        Assert.InRange(server.Accepted, 7, 9); // one after the other
    }
}
