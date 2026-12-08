using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MozUtil.NatUtils;
using MozUtil.Types;

namespace MozUtil.Clients
{
    public sealed class MZRoamClientRelay : IDisposable
    {
        private readonly string _serverHost;
        private readonly string _seed;
        private readonly int _portCount;
        private readonly int _intervalSeconds;
        private readonly int _minPort;
        private readonly int _maxPort;
        private readonly byte _typeMask;
        private readonly uint _sessionMask;
        private readonly CancellationTokenSource _cts = new();

        private IPAddress? _serverIp;
        private Socket? _localSocket;
        private Socket? _remoteSocket;
#if NET8_0_OR_GREATER
        private volatile SocketAddress? _liteNetClientAddress;
        private SocketAddress? _currentTargetAddress;
#else
        private volatile EndPoint? _liteNetClientEndPoint;
#endif
        private IPEndPoint? _currentTarget;

        private long _cachedBucketIndex = long.MinValue;
        private int[] _cachedBucketPorts = Array.Empty<int>();
        // Port state. Data goes to the proven port; a pending port is being opened (route open -> probe -> confirm) and
        // only takes over the data once the server's probe came back through it. Written by the upstream thread except
        // _probedPort / _serverConfirmsRoutes, which the downstream thread sets when a probe arrives.
        private long _currentBucket = long.MinValue;
        private int _portIndex;
        private int _currentPort;
        private int _pendingPort;
        private long _pendingSinceTicks;
        private long _lastOpenSentTicks;
        private int _probedPort;
        private int _serverConfirmsRoutes;
        /// <summary>When the oldest send not yet followed by a packet from the current port happened (0 = answered).</summary>
        private long _firstUnansweredSendTicks;
        private static readonly bool DebugLog = Environment.GetEnvironmentVariable("MOZ_ROAM_DEBUG") == "1";

        private int _disposed;

        public MZRoamClientRelay(
            string serverHost,
            string seed,
            int portCount = MZRoamProtocol.DefaultPortCount,
            int intervalSeconds = MZRoamProtocol.DefaultIntervalSeconds,
            int minPort = MZRoamProtocol.DefaultMinPort,
            int maxPort = MZRoamProtocol.DefaultMaxPort)
        {
            if (string.IsNullOrWhiteSpace(serverHost))
                throw new ArgumentException("Server host is required for MZRoam.", nameof(serverHost));
            if (string.IsNullOrWhiteSpace(seed))
                throw new ArgumentException("Seed is required for MZRoam.", nameof(seed));

            _serverHost = serverHost;
            _seed = seed;
            _portCount = Math.Clamp(portCount, 1, 256);
            _intervalSeconds = Math.Max(1, intervalSeconds);
            _minPort = minPort;
            _maxPort = maxPort;

            MZRoamProtocol.DeriveSeedMasks(_seed, out _typeMask, out _sessionMask, out _);
        }

        public IPEndPoint? LocalRelayEndPoint { get; private set; }
        public IPAddress? ServerIp => _serverIp;
        public uint SessionId { get; private set; }
        public string? ConnectionKey { get; private set; }

        public async Task<bool> InitializeAndHandshakeAsync(int timeoutMs = 10000, CancellationToken cancellationToken = default)
        {
            _serverIp = await MZRoamProtocol.ResolveServerAddressAsync(_serverHost).ConfigureAwait(false);
            // The relay sockets are only ever used with blocking calls on dedicated threads: on Unix a socket that has seen
            // one async operation stays non-blocking and its synchronous calls are emulated, which costs per packet.
            return await Task.Run(() => Handshake(timeoutMs, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        private bool Handshake(int timeoutMs, CancellationToken cancellationToken)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
            CancellationToken ct = linkedCts.Token;
            IPAddress serverIp = _serverIp!;
            AddressFamily remoteFamily = serverIp.AddressFamily;

            _localSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            MZRoamProtocol.ConfigureRelaySocket(_localSocket, internetFacing: false);
            _localSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            LocalRelayEndPoint = (IPEndPoint)_localSocket.LocalEndPoint!;

            _remoteSocket = new Socket(remoteFamily, SocketType.Dgram, ProtocolType.Udp);
            MZRoamProtocol.ConfigureRelaySocket(_remoteSocket, internetFacing: true);
            _remoteSocket.Bind(new IPEndPoint(remoteFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));

            byte[] nonceBytes = new byte[8];
            RandomNumberGenerator.Fill(nonceBytes);
            ulong clientNonce = BitConverter.ToUInt64(nonceBytes, 0);

            Logger.Log($"[MZRoam] Resolved '{_serverHost}' -> {serverIp}. Starting UDP handshake (ports={_portCount}, interval={_intervalSeconds}s)...");

            var sw = Stopwatch.StartNew();
            byte[] receiveBuffer = new byte[2048];
            int probeCursor = 0;

            while (sw.ElapsedMilliseconds < timeoutMs && !ct.IsCancellationRequested)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                long bucketIndex = MZRoamProtocol.GetBucketIndex(nowTicks, _intervalSeconds);
                int[] ports = GetOrUpdateBucketPorts(bucketIndex);

                byte[] helloPacket = MZRoamProtocol.BuildHelloPacket(_seed, clientNonce, bucketIndex);

                // Probe up to 4 ports per tick (or all if fewer) so we quickly cover the bucket without flooding
                int batch = Math.Min(ports.Length, 4);
                for (int i = 0; i < batch; i++)
                {
                    int port = ports[(probeCursor + i) % ports.Length];
                    try
                    {
                        _remoteSocket.SendTo(helloPacket, SocketFlags.None, new IPEndPoint(serverIp, port));
                    }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                    {
                        Logger.Log($"[MZRoam] Handshake send error on port {port}: {ex.Message}");
                    }
                }
                probeCursor = (probeCursor + batch) % Math.Max(1, ports.Length);

                long waitUntil = sw.ElapsedMilliseconds + 220;
                while (!ct.IsCancellationRequested)
                {
                    int remaining = (int)(waitUntil - sw.ElapsedMilliseconds);
                    if (remaining <= 0)
                        break;

                    int received;
                    EndPoint from = new IPEndPoint(remoteFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                    try
                    {
                        _remoteSocket.ReceiveTimeout = remaining;
                        received = _remoteSocket.ReceiveFrom(receiveBuffer, 0, receiveBuffer.Length, SocketFlags.None, ref from);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        break; // Retransmit on next tick
                    }
                    catch (SocketException)
                    {
                        continue;
                    }

                    if (MZRoamProtocol.TryParseAndVerifyHelloAck(
                        receiveBuffer.AsSpan(0, received),
                        _seed,
                        clientNonce,
                        out uint sessionId,
                        out string connKey))
                    {
                        SessionId = sessionId;
                        ConnectionKey = connKey;

                        int ackPort = ((IPEndPoint)from).Port;
                        int idx = Array.IndexOf(ports, ackPort);
                        if (idx >= 0) _portIndex = idx;
                        _currentBucket = bucketIndex;
                        UsePort(ackPort);
                        Logger.Log($"[MZRoam] Handshake succeeded via port {ackPort} (SessionId=0x{sessionId:X8}).");
                        // Ask for a probe on the proven port right away: an answer tells us this server confirms routes.
                        SendRouteOpen(ackPort, DateTime.UtcNow.Ticks);

                        _remoteSocket.ReceiveTimeout = RelayReceiveTimeoutMs;
                        _localSocket.ReceiveTimeout = RelayReceiveTimeoutMs;
                        StartRelayThread("MZRoam client upstream", LoopLocalToRemote);
                        StartRelayThread("MZRoam client downstream", LoopRemoteToLocal);
                        return true;
                    }
                }
            }

            Logger.Log("[MZRoam] Handshake timed out.");
            return false;
        }

        private const int RelayReceiveTimeoutMs = 1000;
        private const int RelayBufferSize = 65536;
        /// <summary>
        /// Something was sent to the current port this long ago and nothing (data or route probe) has come back from it:
        /// treat the port as unusable from this network and move to the next port of the bucket.
        /// </summary>
        private static readonly long UnansweredRotateTicks = TimeSpan.FromMilliseconds(1500).Ticks;
        /// <summary>How long a pending port may stay unconfirmed before the client gives up on it (or, for servers that never probe, commits to it).</summary>
        private static readonly long PendingTimeoutTicks = TimeSpan.FromMilliseconds(1000).Ticks;
        private static readonly long OpenIntervalTicks = TimeSpan.FromMilliseconds(50).Ticks;

        private static void StartRelayThread(string name, Action loop)
        {
            var thread = new Thread(() =>
            {
                try { loop(); }
                catch (Exception ex) { Logger.Log($"[MZRoam] {name} stopped: {ex.Message}"); }
            }, 256 * 1024)
            {
                IsBackground = true,
                Name = name
            };
            thread.Start();
        }

        private int[] GetOrUpdateBucketPorts(long bucketIndex)
        {
            if (bucketIndex != Interlocked.Read(ref _cachedBucketIndex) || _cachedBucketPorts.Length == 0)
            {
                int[] nextPorts = MZRoamProtocol.GetPortsForBucket(_seed, bucketIndex, _portCount, _minPort, _maxPort);
                _cachedBucketPorts = nextPorts;
                Interlocked.Exchange(ref _cachedBucketIndex, bucketIndex);
            }
            return _cachedBucketPorts;
        }

        /// <summary>Makes <paramref name="port"/> the data port (proven, or committed without proof).</summary>
        private void UsePort(int port)
        {
            Volatile.Write(ref _currentPort, port);
            Volatile.Write(ref _pendingPort, 0);
            Volatile.Write(ref _probedPort, 0);
            Volatile.Write(ref _firstUnansweredSendTicks, 0);
            _currentTarget = new IPEndPoint(_serverIp!, port);
#if NET8_0_OR_GREATER
            _currentTargetAddress = _currentTarget.Serialize();
#endif
        }

        private void BeginPending(int port, long nowTicks)
        {
            if (port == _currentPort)
            {
                Volatile.Write(ref _pendingPort, 0);
                return;
            }
            Volatile.Write(ref _probedPort, 0);
            Volatile.Write(ref _pendingPort, port);
            _pendingSinceTicks = nowTicks;
            SendRouteOpen(port, nowTicks);
        }

        private void SendRouteOpen(int port, long nowTicks)
        {
            _lastOpenSentTicks = nowTicks;
            Span<byte> open = stackalloc byte[MZRoamProtocol.RouteControlLength];
            MZRoamProtocol.WriteRouteControl(open, RouteControlKind.Open, _typeMask, _sessionMask, SessionId, 0);
            try
            {
                _remoteSocket?.SendTo(open.ToArray(), SocketFlags.None, new IPEndPoint(_serverIp!, port));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }

        private int NextPortInBucket()
        {
            int[] ports = GetOrUpdateBucketPorts(_currentBucket);
            _portIndex++;
            return ports[(int)((uint)_portIndex % (uint)ports.Length)];
        }

        /// <summary>
        /// One data port at a time, switched make-before-break. At each bucket boundary the same index of the new bucket
        /// becomes pending: data stays on the proven port while route opens go to the new one, and moves only once the
        /// server's probe has come back through it (the server moves its downstream when our confirm arrives). This covers
        /// both NAT/firewall warm-up and ports that are filtered outright on the client's network.
        /// Servers that do not confirm routes never probe; for them the pending port is committed after a short wait.
        /// Only called from the upstream thread.
        /// </summary>
        private void SelectTargetPort(long nowTicks)
        {
            int pending = Volatile.Read(ref _pendingPort);
            if (pending != 0 && Volatile.Read(ref _probedPort) == pending)
            {
                if (DebugLog)
                    Logger.Log($"[MZRoam] Port {pending} confirmed after {(nowTicks - _pendingSinceTicks) / TimeSpan.TicksPerMillisecond} ms; moving data from {_currentPort}.");
                UsePort(pending);
                pending = 0;
            }

            long bucketIndex = MZRoamProtocol.GetBucketIndex(nowTicks, _intervalSeconds);
            if (bucketIndex != _currentBucket)
            {
                _currentBucket = bucketIndex;
                int[] ports = GetOrUpdateBucketPorts(bucketIndex);
                BeginPending(ports[(int)((uint)_portIndex % (uint)ports.Length)], nowTicks);
                pending = Volatile.Read(ref _pendingPort);
            }

            if (pending != 0)
            {
                if (nowTicks - _pendingSinceTicks > PendingTimeoutTicks)
                {
                    if (Volatile.Read(ref _serverConfirmsRoutes) != 0)
                    {
                        // The server probes, so silence means this port does not work from here: try another, keep data where it is.
                        int next = NextPortInBucket();
                        if (DebugLog)
                            Logger.Log($"[MZRoam] Port {pending} never answered; trying {next} (data stays on {_currentPort}).");
                        BeginPending(next, nowTicks);
                    }
                    else
                    {
                        UsePort(pending);
                    }
                }
                else if (nowTicks - _lastOpenSentTicks >= OpenIntervalTicks)
                {
                    SendRouteOpen(pending, nowTicks);
                }
            }

            long firstUnanswered = Volatile.Read(ref _firstUnansweredSendTicks);
            if (firstUnanswered != 0 && nowTicks - firstUnanswered > UnansweredRotateTicks)
            {
                // The proven port itself went dead (nothing, not even a probe answer, for a while): data is being lost
                // anyway, so move it right away rather than make-before-break.
                int next = Volatile.Read(ref _pendingPort);
                if (next == 0)
                    next = NextPortInBucket();
                if (DebugLog)
                    Logger.Log($"[MZRoam] No answer from port {_currentPort} for {(nowTicks - firstUnanswered) / TimeSpan.TicksPerMillisecond} ms; moving to {next}.");
                UsePort(next);
            }
        }

        private void LoopLocalToRemote()
        {
            Socket local = _localSocket!;
            Socket remote = _remoteSocket!;
            // Receive each LiteNet packet right after the constant data header, then send header + packet in one go.
            byte[] buffer = new byte[RelayBufferSize];
            MZRoamProtocol.WriteDataHeader(buffer, _typeMask, _sessionMask, SessionId);
            const int headerLength = MZRoamProtocol.DataHeaderLength;
#if NET8_0_OR_GREATER
            var from = new SocketAddress(AddressFamily.InterNetwork);
#endif
            while (Volatile.Read(ref _disposed) == 0)
            {
                int received;
                try
                {
#if NET8_0_OR_GREATER
                    received = local.ReceiveFrom(buffer.AsSpan(headerLength), SocketFlags.None, from);
                    if (received > 0 && (_liteNetClientAddress == null || !_liteNetClientAddress.Equals(from)))
                    {
                        var copy = new SocketAddress(from.Family, from.Size);
                        from.Buffer.Span.Slice(0, from.Size).CopyTo(copy.Buffer.Span);
                        _liteNetClientAddress = copy;
                    }
#else
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    received = local.ReceiveFrom(buffer, headerLength, buffer.Length - headerLength, SocketFlags.None, ref from);
                    if (received > 0)
                        _liteNetClientEndPoint = from;
#endif
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    continue;
                }

                if (received <= 0)
                    continue;

                long now = DateTime.UtcNow.Ticks;
                SelectTargetPort(now);
                if (Volatile.Read(ref _firstUnansweredSendTicks) == 0)
                    Volatile.Write(ref _firstUnansweredSendTicks, now);

                try
                {
#if NET8_0_OR_GREATER
                    remote.SendTo(buffer.AsSpan(0, headerLength + received), SocketFlags.None, _currentTargetAddress!);
#else
                    remote.SendTo(buffer, 0, headerLength + received, SocketFlags.None, _currentTarget!);
#endif
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    // EMSGSIZE for LiteNet MTU probes above the path MTU (DontFragment) is expected and must stay a drop.
                }
            }
        }

        private void LoopRemoteToLocal()
        {
            Socket local = _localSocket!;
            Socket remote = _remoteSocket!;
            byte[] buffer = new byte[RelayBufferSize];
            byte[] confirm = new byte[MZRoamProtocol.RouteControlLength];
            const int headerLength = MZRoamProtocol.DataHeaderLength;
            bool v6 = _serverIp?.AddressFamily == AddressFamily.InterNetworkV6;
#if NET8_0_OR_GREATER
            var from = new SocketAddress(v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
#endif
            while (Volatile.Read(ref _disposed) == 0)
            {
                int received;
                int sourcePort;
                try
                {
#if NET8_0_OR_GREATER
                    received = remote.ReceiveFrom(buffer, SocketFlags.None, from);
                    // sockaddr_in / sockaddr_in6 both carry the port in network order right after the 2-byte family.
                    Span<byte> raw = from.Buffer.Span;
                    sourcePort = (raw[2] << 8) | raw[3];
#else
                    EndPoint from = new IPEndPoint(v6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                    received = remote.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref from);
                    sourcePort = ((IPEndPoint)from).Port;
#endif
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    continue;
                }

                ReadOnlySpan<byte> packet = buffer.AsSpan(0, received);
                if (MZRoamProtocol.TryReadDataHeader(packet, _typeMask, _sessionMask, out uint sessionId))
                {
                    if (sessionId != SessionId)
                        continue;

                    if (sourcePort == Volatile.Read(ref _currentPort))
                        Volatile.Write(ref _firstUnansweredSendTicks, 0);

                    try
                    {
#if NET8_0_OR_GREATER
                        SocketAddress? clientAddress = _liteNetClientAddress;
                        if (clientAddress != null)
                            local.SendTo(packet.Slice(headerLength), SocketFlags.None, clientAddress);
#else
                        EndPoint? clientEp = _liteNetClientEndPoint;
                        if (clientEp != null)
                            local.SendTo(buffer, headerLength, received - headerLength, SocketFlags.None, clientEp);
#endif
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                    }
                    continue;
                }

                // Route probe: the server is checking that its packets reach us through a port. Answer through that same port
                // when it is our data port or the one we are opening; the server then moves its downstream to it.
                if (MZRoamProtocol.TryReadRouteControl(packet, _typeMask, _sessionMask, out RouteControlKind kind, out uint probeSessionId, out uint probeId) &&
                    kind == RouteControlKind.Probe && probeSessionId == SessionId)
                {
                    Volatile.Write(ref _serverConfirmsRoutes, 1);
                    if (sourcePort == Volatile.Read(ref _pendingPort))
                        Volatile.Write(ref _probedPort, sourcePort);
                    else if (sourcePort == Volatile.Read(ref _currentPort))
                        Volatile.Write(ref _firstUnansweredSendTicks, 0);
                    else
                        continue;

                    MZRoamProtocol.WriteRouteControl(confirm, RouteControlKind.Confirm, _typeMask, _sessionMask, SessionId, probeId);
                    try
                    {
                        remote.SendTo(confirm, SocketFlags.None, new IPEndPoint(_serverIp!, sourcePort));
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                    }
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _cts.Cancel(); } catch { }
            try { _localSocket?.Dispose(); } catch { }
            try { _remoteSocket?.Dispose(); } catch { }
            _cts.Dispose();
        }
    }
}
