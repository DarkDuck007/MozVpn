using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using static Moz.App.Core.Tests.LiteNetIdleTests;

namespace Moz.App.Core.Tests;

/// <summary>
/// The LiteNet logic thread sleeps while there is nothing to do (2026-12-23). At UpdateTime = 1 it woke 1000 times a second
/// for every connection, idle or not. What it must not cost: delay, lost wakeups, late timeouts or a burst after idling.
/// </summary>
public class LiteNetIdleTests
{
    /// <summary>Two managers, connected directly or through <see cref="Link"/>.</summary>
    internal sealed class Pair : IDisposable
    {
        public readonly NetManager Client, Server;
        public readonly NetPeer Peer;
        public NetPeer ServerPeer = null!;
        public Action<NetPeer, byte[], byte>? OnServer, OnClient;
        /// <summary>Pings of the client that the server has answered.</summary>
        public int ClientPings;

        public Pair(bool sleep = true, int pingInterval = 5000, int timeout = 20000, Func<int, Link>? link = null, bool congestionControl = true)
        {
            (Client, EventBasedNetListener clientListener) = Make((p, d, c) => OnClient?.Invoke(p, d, c));
            clientListener.NetworkLatencyUpdateEvent += (_, _) => Interlocked.Increment(ref ClientPings);
            (Server, EventBasedNetListener listener) = Make((p, d, c) => OnServer?.Invoke(p, d, c));
            listener.ConnectionRequestEvent += r => r.AcceptIfKey("k");
            listener.PeerConnectedEvent += p => ServerPeer = p;
            Assert.True(Server.Start(0));
            Assert.True(Client.Start(0));
            Peer = Client.Connect(new IPEndPoint(IPAddress.Loopback, link?.Invoke(Server.LocalPort).Port ?? Server.LocalPort), "k");
            Assert.True(SpinWait.SpinUntil(() => Peer.ConnectionState == ConnectionState.Connected && ServerPeer != null, 5000));

            (NetManager, EventBasedNetListener) Make(Action<NetPeer, byte[], byte> receive)
            {
                var events = new EventBasedNetListener();
                events.NetworkReceiveEvent += (p, r, c, _) => receive(p, r.GetRemainingBytes(), c);
                return (new NetManager(events)
                {
                    ChannelsCount = 16, UnsyncedEvents = true, AutoRecycle = true, UpdateTime = 1, SleepWhenIdle = sleep, EnableStatistics = true,
                    PingInterval = pingInterval, DisconnectTimeout = timeout, SenderCongestionControl = congestionControl
                }, events);
            }
        }

        public void Dispose()
        {
            Client.Stop(false);
            Server.Stop(false);
        }
    }

    /// <summary>A UDP path with delay and random loss, both ways.</summary>
    internal sealed class Link : IDisposable
    {
        private readonly Socket _front = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly Socket _back = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly EndPoint _server;
        private EndPoint? _client;
        private readonly double _loss;
        private readonly int _delayMs;
        public volatile bool Cut;
        public int Port { get; }

        public Link(int serverPort, double loss, int delayMs)
        {
            (_loss, _delayMs, _server) = (loss, delayMs, new IPEndPoint(IPAddress.Loopback, serverPort));
            _front.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _back.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_front.LocalEndPoint!).Port;
            Run(_front, from => { _client = from; return (_back, _server); });
            Run(_back, _ => (_front, _client!));
        }

        private void Run(Socket socket, Func<EndPoint, (Socket, EndPoint)> next)
        {
            var queue = new BlockingCollection<(long Due, byte[] Data, Socket Out, EndPoint To)>();
            new Thread(() =>
            {
                var random = new Random(7);
                var buffer = new byte[65536];
                try
                {
                    while (true)
                    {
                        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                        int length = socket.ReceiveFrom(buffer, ref from);
                        (Socket to, EndPoint address) = next(from);
                        if (!Cut && random.NextDouble() >= _loss)
                            queue.Add((Environment.TickCount64 + _delayMs, buffer[..length], to, address));
                    }
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { queue.CompleteAdding(); }
            }) { IsBackground = true }.Start();
            new Thread(() =>
            {
                foreach (var packet in queue.GetConsumingEnumerable())
                {
                    long wait = packet.Due - Environment.TickCount64;
                    if (wait > 0) Thread.Sleep((int)wait);
                    try { packet.Out.SendTo(packet.Data, packet.To); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
                }
            }) { IsBackground = true }.Start();
        }

        public void Dispose()
        {
            _front.Dispose();
            _back.Dispose();
        }
    }

    private static long RunsWithin(NetManager manager, int ms)
    {
        long before = manager.LogicRuns;
        Thread.Sleep(ms);
        return manager.LogicRuns - before;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_idle_connection_hardly_wakes_the_cpu(bool sleep)
    {
        using var pair = new Pair(sleep);
        Thread.Sleep(5000); // MTU discovery ends
        long client = RunsWithin(pair.Client, 2000), server = RunsWithin(pair.Server, 1000);
        if (sleep)
        {
            Assert.InRange(client, 0, 6);
            Assert.InRange(server, 0, 6);
        }
        else
        {
            Assert.True(client > 500, $"{client} runs: the comparison is broken");
        }
        Assert.Equal(ConnectionState.Connected, pair.Peer.ConnectionState);
    }

    [Fact]
    public void An_idle_connection_answers_at_once()
    {
        using var pair = new Pair();
        var back = new BlockingCollection<byte[]>();
        pair.OnServer = (p, d, c) => p.Send(d, c, DeliveryMethod.ReliableOrdered);
        pair.OnClient = (_, d, _) => back.Add(d);
        Thread.Sleep(300);
        var times = new List<double>();
        for (int i = 0; i < 60; i++)
        {
            Thread.Sleep(25); // idle again on both sides
            var clock = Stopwatch.StartNew();
            pair.Peer.Send(new byte[] { 1 }, (byte)(i % 16), DeliveryMethod.ReliableOrdered);
            Assert.True(back.TryTake(out _, 2000));
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        Assert.True(times[30] < 3, $"median {times[30]:0.0} ms");
        Assert.True(times[54] < 15, $"90% {times[54]:0.0} ms");
    }

    [Fact]
    public void Waiting_for_acks_needs_few_updates()
    {
        Link? link = null;
        using var pair = new Pair(link: port => link = new Link(port, 0, 60));
        using Link owned = link!;
        Thread.Sleep(5000);
        for (int i = 0; i < 5; i++) { pair.Peer.Send(new byte[100], 0, DeliveryMethod.ReliableOrdered); Thread.Sleep(200); } // learns the RTT
        long before = pair.Client.LogicRuns;
        for (int i = 0; i < 10; i++) { pair.Peer.Send(new byte[100], 0, DeliveryMethod.ReliableOrdered); Thread.Sleep(200); }
        Assert.InRange(pair.Client.LogicRuns - before, 10, 10 * 25); // 120 ms each until the ACK: 1200 runs at 1 ms
        Assert.Equal(0, pair.Peer.CongestionRetransmits);
    }

    [Fact]
    public async Task A_peer_told_to_leave_the_pings_to_the_other_side_pings_only_once_those_stop()
    {
        using var pair = new Pair(pingInterval: 300);
        pair.Client.PingOnlyWhenNotPinged = true;
        pair.Client.PingInterval = 700;
        await Task.Delay(400);
        int before = Volatile.Read(ref pair.ClientPings);
        await Task.Delay(3000); // four intervals of its own: before this option it pinged in each of them
        Assert.Equal(before, Volatile.Read(ref pair.ClientPings));

        pair.Server.PingInterval = 60_000;
        long stopped = Environment.TickCount64;
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref pair.ClientPings) > before, 5000), "It never pinged by itself.");
        Assert.InRange(Environment.TickCount64 - stopped, 300, 1500);
        Assert.Equal(ConnectionState.Connected, pair.Peer.ConnectionState);
    }

    [Fact]
    public async Task A_silent_server_is_noticed_in_time()
    {
        Link? link = null;
        using var pair = new Pair(pingInterval: 5000, timeout: 3000, link: port => link = new Link(port, 0, 1));
        using Link owned = link!;
        pair.Client.PingInterval = pair.Server.PingInterval = 1000; // wakes a thread that waits for the old interval
        await Task.Delay(4000);
        Assert.Equal(ConnectionState.Connected, pair.Peer.ConnectionState);
        Assert.InRange(pair.Peer.TimeSinceLastPacket, 0, 1300);
        owned.Cut = true;
        var clock = Stopwatch.StartNew();
        await ReliableReconnectTests.Until(() => pair.Peer.ConnectionState == ConnectionState.Disconnected, 8);
        Assert.InRange(clock.ElapsedMilliseconds, 1500, 3700);
    }

    [Fact]
    public void Connecting_on_a_sleeping_manager_is_not_slower()
    {
        using var pair = new Pair();
        Thread.Sleep(500);
        for (int i = 0; i < 10; i++)
        {
            using var server = new Pair();
            var clock = Stopwatch.StartNew();
            NetPeer peer = pair.Client.Connect(new IPEndPoint(IPAddress.Loopback, server.Server.LocalPort), "k");
            Assert.True(SpinWait.SpinUntil(() => peer.ConnectionState == ConnectionState.Connected, 3000));
            Assert.True(clock.ElapsedMilliseconds < 400, $"{clock.ElapsedMilliseconds} ms: the first request was not answered");
        }
    }
}

public sealed class LiteNetWakeupTests
{
    /// <summary>
    /// Nothing else would wake the threads (pings every minute), so one lost wakeup shows up as a message that never comes.
    /// </summary>
    [Theory]
    [InlineData(DeliveryMethod.ReliableOrdered)]
    [InlineData(DeliveryMethod.ReliableUnordered)]
    [InlineData(DeliveryMethod.ReliableSequenced)]
    [InlineData(DeliveryMethod.Unreliable)]
    public async Task No_wakeup_is_lost(DeliveryMethod method)
    {
        using var pair = new Pair(pingInterval: 60_000, timeout: 120_000);
        var waiting = new ConcurrentDictionary<int, TaskCompletionSource>();
        pair.OnServer = (p, d, c) => p.Send(d, c, method);
        pair.OnClient = (_, d, _) => { if (waiting.TryRemove(BitConverter.ToInt32(d), out var done)) done.SetResult(); };
        await Task.Delay(4500); // the MTU probes would hide it
        int id = 0;
        long worst = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var random = new Random(worker);
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 6000)
            {
                int mine = Interlocked.Increment(ref id);
                var done = waiting[mine] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var sent = Stopwatch.StartNew();
                pair.Peer.Send(BitConverter.GetBytes(mine), (byte)(method == DeliveryMethod.ReliableOrdered ? worker % 2 : worker), method);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(3));
                InterlockedMax(ref worst, sent.ElapsedMilliseconds);
                if (random.Next(3) > 0) await Task.Delay(random.Next(0, 4));
                else Thread.SpinWait(random.Next(1, 3000));
            }
        })));
        Assert.True(id > 3000, $"only {id} exchanges");
        Assert.True(worst < 1000, $"one took {worst} ms");

        static void InterlockedMax(ref long target, long value)
        {
            long seen;
            while (value > (seen = Interlocked.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }
    }
}

public sealed class LiteNetLossyPathTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Everything_arrives_in_order_over_a_lossy_path(bool congestionControl)
    {
        Link? link = null;
        using var pair = new Pair(congestionControl: congestionControl, link: port => link = new Link(port, loss: 0.08, delayMs: 15));
        using Link owned = link!;
        var next = new int[16];
        int received = 0, wrong = 0;
        pair.OnServer = (_, d, c) =>
        {
            if (BitConverter.ToInt32(d) != next[c]++) Interlocked.Increment(ref wrong);
            Interlocked.Increment(ref received);
        };
        // Bursts with pauses: every pause lets the thread fall asleep with packets still unacknowledged.
        var random = new Random(3);
        var sent = new int[16];
        int total = 0;
        for (int burst = 0; burst < 120; burst++)
        {
            for (int i = random.Next(1, 25); i > 0; i--, total++)
            {
                byte channel = (byte)random.Next(16);
                byte[] data = new byte[random.Next(4, 900)];
                BitConverter.GetBytes(sent[channel]++).CopyTo(data, 0);
                pair.Peer.Send(data, channel, DeliveryMethod.ReliableOrdered);
            }
            await Task.Delay(random.Next(0, 60));
        }
        await ReliableReconnectTests.Until(() => Volatile.Read(ref received) == total, 10);
        Assert.Equal(0, wrong);
    }

    /// <summary>The time without data must not come back as pacing credit: a burst would overflow the first small buffer.</summary>
    [Fact]
    public async Task A_transfer_after_idling_works_as_with_ticks()
    {
        (long slowest, long resends)[] results = await Task.WhenAll(TransfersAsync(sleep: true), TransfersAsync(sleep: false));
        string text = string.Join(" / ", results.Select(r => $"{r.slowest} ms, {r.resends} resends"));
        Assert.True(results[0].slowest < results[1].slowest * 2 + 500, text);
        Assert.True(results[0].resends < results[1].resends * 1.5 + 600, text);

        static async Task<(long, long)> TransfersAsync(bool sleep)
        {
            Link? link = null;
            using var pair = new Pair(sleep, link: port => link = new Link(port, 0, 5));
            using Link owned = link!;
            long received = 0, slowest = 0, before = 0;
            pair.OnServer = (_, d, _) => Interlocked.Add(ref received, d.Length);
            for (int round = 0; round < 5; round++)
            {
                long target = Interlocked.Read(ref received) + 2000 * 1000;
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < 2000; i++) pair.Peer.Send(new byte[1000], (byte)(i % 4), DeliveryMethod.ReliableOrdered);
                await ReliableReconnectTests.Until(() => Interlocked.Read(ref received) >= target, 20);
                if (round == 0) before = pair.Peer.CongestionRetransmits; // both search for the rate at first
                else slowest = Math.Max(slowest, clock.ElapsedMilliseconds);
                await Task.Delay(1000);
            }
            return (slowest, pair.Peer.CongestionRetransmits - before);
        }
    }
}
