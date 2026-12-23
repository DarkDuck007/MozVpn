using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MozUtil;
using MozUtil.NatUtils;
using MozUtil.Net;

namespace Moz.App.Core.Tests;

/// <summary>MZRoam gave up for good when the server had dropped its session, as after a night's sleep (2026-12-23).</summary>
public sealed class RoamRenewalTests
{
    private static readonly string Seed = "renewal-" + Guid.NewGuid(); // the ports follow from it
    private const int Ports = 2, Interval = 3600;

    /// <summary>A roam server without route confirmation (as before 2026-12-08), in front of a LiteNet server.</summary>
    private sealed class FakeRoamServer : IDisposable
    {
        private readonly List<Socket> _ports = new();
        private readonly ConcurrentDictionary<uint, (Socket ToLiteNet, Func<(Socket, EndPoint)> Client)> _sessions = new();
        private readonly ConcurrentDictionary<ulong, uint> _byNonce = new();
        private readonly byte _type;
        private readonly uint _mask;
        private readonly byte[] _hmac;
        private int _lastSession = 1000;
        public ReliableReconnectTests.FakeServer LiteNet = new();
        public volatile bool Silent;
        public int Hellos;
        public int Sessions => _lastSession - 1000;

        public FakeRoamServer()
        {
            MZRoamProtocol.DeriveSeedMasks(Seed, out _type, out _mask, out _hmac);
            long bucket = MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, Interval);
            foreach (int port in MZRoamProtocol.GetPortsForBucket(Seed, bucket, Ports, MZRoamProtocol.DefaultMinPort, MZRoamProtocol.DefaultMaxPort)
                         .Concat(MZRoamProtocol.GetPortsForBucket(Seed, bucket + 1, Ports, MZRoamProtocol.DefaultMinPort, MZRoamProtocol.DefaultMaxPort)))
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                _ports.Add(socket);
                new Thread(() => Listen(socket)) { IsBackground = true }.Start();
            }
        }

        /// <summary>Drops the client's peer and forgets every session, without a chance to come back in between.</summary>
        public async Task RestartAsync(bool silent = false)
        {
            _closed = true;
            LiteNet.Manager.DisconnectAll();
            await Task.Delay(150);
            Forget();
            Silent = silent;
            _closed = false;
        }

        private volatile bool _closed;

        private void Forget()
        {
            _byNonce.Clear();
            foreach (var session in _sessions.Values) session.ToLiteNet.Dispose();
            _sessions.Clear();
        }

        private void Listen(Socket socket)
        {
            var buffer = new byte[65536];
            while (true)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int length;
                try { length = socket.ReceiveFrom(buffer, ref from); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
                if (Silent) continue;
                ReadOnlySpan<byte> packet = buffer.AsSpan(0, length);
                if (MZRoamProtocol.TryReadDataHeader(packet, _type, _mask, out uint id))
                {
                    if (_sessions.TryGetValue(id, out var session))
                        try { session.ToLiteNet.SendTo(packet[MZRoamProtocol.DataHeaderLength..], LiteNet.EndPoint); } catch (ObjectDisposedException) { }
                    continue;
                }
                if (_closed || !MZRoamProtocol.TryParseAndVerifyHello(packet, _type, _hmac,
                        MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, Interval), 1, out ulong nonce, out _, out _, out _))
                    continue;
                Interlocked.Increment(ref Hellos);
                uint made;
                lock (_byNonce) // the same hello comes in through several ports
                    made = _byNonce.GetOrAdd(nonce, _ => Open(socket, from));
                socket.SendTo(MZRoamProtocol.BuildHelloAckPacket(_type, _mask, _hmac, nonce, made, Convert.FromBase64String(ReliableReconnectTests.Key)), from);
            }
        }

        private uint Open(Socket port, EndPoint client)
        {
            uint id = (uint)Interlocked.Increment(ref _lastSession);
            var inner = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            inner.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _sessions[id] = (inner, () => (port, client));
            new Thread(() =>
            {
                var buffer = new byte[65536];
                MZRoamProtocol.WriteDataHeader(buffer, _type, _mask, id);
                try
                {
                    while (true)
                    {
                        int length = inner.Receive(buffer, MZRoamProtocol.DataHeaderLength, buffer.Length - MZRoamProtocol.DataHeaderLength, SocketFlags.None);
                        if (!Silent) port.SendTo(buffer, 0, MZRoamProtocol.DataHeaderLength + length, SocketFlags.None, client);
                    }
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            }) { IsBackground = true }.Start();
            return id;
        }

        public void Dispose()
        {
            Forget();
            foreach (Socket port in _ports) port.Dispose();
            LiteNet.Dispose();
        }
    }

    private static MozManager Connect(List<StatusResult> statuses, string host = "127.0.0.1")
    {
        var manager = new MozManager($"http://{host}/", 4, "127.0.0.1:1", SocksPort: 41870, HttpPort: 0, ConnectionMode: TransportMode.MZRoam,
            roamSeed: Seed, roamPortCount: Ports, roamIntervalSeconds: Interval);
        manager.StatusUpdated += (_, status) => { lock (statuses) statuses.Add(status); };
        _ = manager.InitiateConnection();
        return manager;
    }

    private static int Count(List<StatusResult> statuses, StatusResult status) { lock (statuses) return statuses.Count(s => s == status); }

    private static async Task<string> SayHelloAsync(int port)
    {
        using var program = new TcpClient();
        await program.ConnectAsync(IPAddress.Loopback, port);
        await program.GetStream().WriteAsync("x"u8.ToArray());
        return await ReliableReconnectTests.HelloAsync(program);
    }

    [Fact]
    public async Task A_dropped_session_is_replaced_and_the_proxy_stays_open()
    {
        using var server = new FakeRoamServer();
        var statuses = new List<StatusResult>();
        MozManager manager = Connect(statuses);
        try
        {
            await ReliableReconnectTests.Until(() => Count(statuses, StatusResult.InternalServerStarted) == 1);
            int port = manager.SocksPort;
            Assert.Equal("hello", await SayHelloAsync(port));

            for (int round = 1; round <= 3; round++)
            {
                await server.RestartAsync();
                await ReliableReconnectTests.Until(() => Count(statuses, StatusResult.UDPConnected) == round + 1);
                Assert.Equal("hello", await SayHelloAsync(port));
            }
            Assert.Equal(port, manager.SocksPort);
            Assert.Equal(4, server.Sessions);
            Assert.Equal(0, Count(statuses, StatusResult.UDPDisconnected));
            Assert.Equal(3, Count(statuses, StatusResult.UDPReconnecting));
        }
        finally { manager.Dispose(); }
        await ReliableReconnectTests.Until(() => Count(statuses, StatusResult.UDPDisconnected) == 1);
    }

    [Fact]
    public async Task It_keeps_trying_while_the_server_is_away_also_without_dns()
    {
        var lookup = HostResolver.SystemLookup;
        HostResolver.ForgetAll();
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { IPAddress.Loopback });
        using var server = new FakeRoamServer();
        var statuses = new List<StatusResult>();
        MozManager manager = Connect(statuses, "moz.example");
        try
        {
            await ReliableReconnectTests.Until(() => Count(statuses, StatusResult.InternalServerStarted) == 1);
            HostResolver.SystemLookup = _ => throw new SocketException((int)SocketError.TryAgain);
            await server.RestartAsync(silent: true);
            await Task.Delay(9500); // longer than one attempt
            Assert.Equal(0, Count(statuses, StatusResult.UDPDisconnected));
            Assert.Equal(1, Count(statuses, StatusResult.UDPConnected));
            server.Silent = false;
            await ReliableReconnectTests.Until(() => Count(statuses, StatusResult.UDPConnected) == 2, 10);
            Assert.Equal("hello", await SayHelloAsync(manager.SocksPort));
        }
        finally
        {
            manager.Dispose();
            HostResolver.SystemLookup = lookup;
            HostResolver.ForgetAll();
        }
    }

    [Fact]
    public async Task Disposing_during_a_renewal_ends_it()
    {
        using var server = new FakeRoamServer();
        var statuses = new List<StatusResult>();
        MozManager manager = Connect(statuses);
        await ReliableReconnectTests.Until(() => Count(statuses, StatusResult.InternalServerStarted) == 1);
        await server.RestartAsync(silent: true);
        await ReliableReconnectTests.Until(() => Count(statuses, StatusResult.UDPReconnecting) == 1);
        manager.Dispose();
        await Task.Delay(500);
        int hellos = server.Hellos;
        server.Silent = false;
        await Task.Delay(1500);
        Assert.Equal(hellos, server.Hellos); // nothing goes on in the background
        Assert.Equal(1, Count(statuses, StatusResult.UDPDisconnected));
    }
}
