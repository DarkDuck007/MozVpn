using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using MozUtil;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;
using MozUtil.Types;

namespace DirtySocksASP
{
    /// <summary>
    /// MPRoam: TCP and WebSocket "stream routes" attached to MZRoam sessions. Every connection starts with the session's
    /// MZRoam Hello (same client nonce, so it attaches to the session the nonce already has, or creates it); after the
    /// HelloAck it carries LiteNet packets as data frames. The client chooses the route class with Mode frames.
    /// See Planning/MPRoam/DESIGN.md.
    /// </summary>
    public sealed partial class MZRoamServerService
    {
        private readonly System.Collections.Generic.List<Socket> _streamTcpListeners = new();
        private int _nextStreamRouteId;

        /// <summary>WebSocket route path (null = disabled). <c>MOZ_MPROAM_WS_PATH</c>, default <c>/mproam</c>, <c>off</c> disables.</summary>
        public string? StreamWebSocketPath { get; private set; }
        /// <summary>Raw TCP route ports being listened on (<c>MOZ_MPROAM_TCP_PORTS</c> and/or <c>MOZ_MPROAM_TCP_PORT</c>).</summary>
        public System.Collections.Generic.List<int> StreamTcpPorts { get; } = new();
        public int ActiveStreamRouteCount => _sessionsById.Values.Sum(s => s.StreamCount);
        /// <summary>Downstream packets dropped because every stream connection's queue was full (LiteNet resends them).</summary>
        public static long StreamFullDrops;

        private void StartStreamRoutesFromEnvironment()
        {
            string? wsPath = Environment.GetEnvironmentVariable("MOZ_MPROAM_WS_PATH");
            if (string.IsNullOrWhiteSpace(wsPath))
                StreamWebSocketPath = "/mproam";
            else if (!wsPath.Trim().Equals("off", StringComparison.OrdinalIgnoreCase))
                StreamWebSocketPath = "/" + wsPath.Trim().TrimStart('/');

            // MOZ_MPROAM_TCP_PORTS: comma/space separated list, or "default" for the clients' built-in rotation
            // (MPRoamRouteTypes.Default). MOZ_MPROAM_TCP_PORT (one port) still works and is added to the list.
            var ports = new System.Collections.Generic.List<int>();
            string? portList = Environment.GetEnvironmentVariable("MOZ_MPROAM_TCP_PORTS");
            if (!string.IsNullOrWhiteSpace(portList))
            {
                foreach (string item in portList.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (item.Equals("default", StringComparison.OrdinalIgnoreCase))
                        ports.AddRange(MPRoamRouteTypes.DefaultTcpPorts());
                    else if (int.TryParse(item, out int listed) && listed is > 0 and <= 65535)
                        ports.Add(listed);
                    else
                        Logger.Log($"[MPRoam] Ignoring invalid TCP route port '{item}'.");
                }
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("MOZ_MPROAM_TCP_PORT"), out int tcpPort) && tcpPort is > 0 and <= 65535)
                ports.Add(tcpPort);
            foreach (int port in ports.Distinct())
                StartStreamTcpListener(port);

            Logger.Log($"[MPRoam] Stream routes: WebSocket {(StreamWebSocketPath ?? "off")}, TCP {(StreamTcpPorts.Count > 0 ? string.Join(",", StreamTcpPorts) : "off")}.");
        }

        private void StartStreamTcpListener(int port)
        {
            try
            {
                var listener = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                listener.DualMode = true;
                listener.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                listener.Listen(256);
                _streamTcpListeners.Add(listener);
                StreamTcpPorts.Add(port);
                var thread = new Thread(() => AcceptLoop(listener), 256 * 1024) { IsBackground = true, Name = $"MPRoam TCP :{port}" };
                thread.Start();
            }
            catch (SocketException ex)
            {
                // Ports below 1024 need root or CAP_NET_BIND_SERVICE; the other ports keep working.
                Logger.Log($"[MPRoam] Could not listen on TCP port {port} ({ex.SocketErrorCode}); skipping it.");
            }
        }

        private void AcceptLoop(Socket listener)
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                Socket client;
                try
                {
                    client = listener.Accept();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    continue;
                }

                // The handshake blocks (up to the Hello timeout), so it gets its own short-lived thread.
                var thread = new Thread(() => HandleTcpRoute(client), 256 * 1024) { IsBackground = true, Name = "MPRoam TCP handshake" };
                thread.Start();
            }
        }

        private void HandleTcpRoute(Socket socket)
        {
            StreamRouteChannel channel = StreamRouteChannel.ForAcceptedTcp(socket);
            string remote = socket.RemoteEndPoint?.ToString() ?? "?";
            try
            {
                channel.SetHandshakeTimeout(MPRoamProtocol.HelloTimeoutMs);
                byte[] frame = new byte[MPRoamProtocol.MaxFrameLength];
                int length = channel.ReadFrame(frame);
                if (length < 0 || !TryAcceptStreamHello(frame.AsSpan(0, length), out MZRoamSession? session, out byte[]? ack, out MPRoamDirection direction))
                {
                    channel.Dispose();
                    return;
                }
                channel.WriteFrame(ack);
                channel.ClearReadTimeout();

                int id = Interlocked.Increment(ref _nextStreamRouteId);
                StreamRouteConnection? connection = null;
                connection = new StreamRouteConnection(id, $"tcp {remote}", channel, _typeMask,
                    packet => session.OnStreamData(packet),
                    (c, reason) => session.DetachStream(c, reason),
                    (c, kind, value) => session.OnStreamControl(c, kind, value))
                {
                    Direction = direction,
                    SendsData = direction != MPRoamDirection.Up
                };
                if (direction != MPRoamDirection.Both)
                    connection.TrySendControl(MPRoamControlKind.Direction, (long)direction);
                session.AttachStream(connection, (socket.RemoteEndPoint as IPEndPoint)?.Address);
                connection.Start();
            }
            catch (Exception ex)
            {
                if (DebugStreams)
                    Logger.Log($"[MPRoam] TCP route from {remote} failed: {ex.Message}");
                channel.Dispose();
            }
        }

        /// <summary>Runs one WebSocket stream route until it closes (Kestrel endpoint).</summary>
        public async Task RunWebSocketRouteAsync(WebSocket webSocket, string remote, IPAddress? clientAddress, CancellationToken cancellationToken)
        {
            byte[] message = new byte[StreamRouteChannel.MaxBatchBytes + 1024];
            int messageLength;
            using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                helloTimeout.CancelAfter(MPRoamProtocol.HelloTimeoutMs);
                try
                {
                    messageLength = await ReceiveMessageAsync(webSocket, message, helloTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }
            }

            int position = 0;
            if (messageLength < 0 || StreamRouteChannel.ParseFrame(message.AsSpan(0, messageLength), ref position, out ReadOnlySpan<byte> helloFrame) < 0 ||
                !TryAcceptStreamHello(helloFrame, out MZRoamSession? session, out byte[]? ack, out MPRoamDirection direction))
            {
                return;
            }

            var route = new WebSocketStreamRoute(Interlocked.Increment(ref _nextStreamRouteId), $"ws {remote}", webSocket, _typeMask) { Direction = direction };
            await route.SendFrameNowAsync(ack, cancellationToken).ConfigureAwait(false);
            if (direction != MPRoamDirection.Both)
                route.TrySendControl(MPRoamControlKind.Direction, (long)direction);
            session.AttachStream(route, clientAddress);
            Task writer = route.RunWriterAsync();
            try
            {
                // Frames that arrived in the Hello's message after the Hello itself.
                route.HandleFrames(message.AsSpan(position, messageLength - position), session);
                await session.WaitForInboundRoomAsync(route).ConfigureAwait(false);
                while (!route.IsClosed)
                {
                    messageLength = await ReceiveMessageAsync(webSocket, message, cancellationToken).ConfigureAwait(false);
                    if (messageLength < 0)
                        break;
                    route.HandleFrames(message.AsSpan(0, messageLength), session);
                    await session.WaitForInboundRoomAsync(route).ConfigureAwait(false);
                }
                route.Close("closed by the peer");
            }
            catch (Exception ex)
            {
                route.Close($"read failed: {ex.Message}");
            }
            finally
            {
                session.DetachStream(route, route.CloseReason);
            }
            try { await writer.ConfigureAwait(false); } catch { }
        }

        /// <summary>Receives one whole binary message; -1 on close.</summary>
        private static async Task<int> ReceiveMessageAsync(WebSocket webSocket, byte[] buffer, CancellationToken cancellationToken)
        {
            int length = 0;
            while (true)
            {
                if (length >= buffer.Length)
                    throw new WebSocketException("Stream route message too large.");
                ValueWebSocketReceiveResult result = await webSocket.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return -1;
                length += result.Count;
                if (result.EndOfMessage)
                {
                    if (result.MessageType == WebSocketMessageType.Binary)
                        return length;
                    length = 0; // text: ignore
                }
            }
        }

        private static readonly bool DebugStreams = Environment.GetEnvironmentVariable("MOZ_ROAM_DEBUG") == "1";

        /// <summary>Verifies a stream route's Hello and returns its session (created if the nonce is new) and the HelloAck.</summary>
        private bool TryAcceptStreamHello(ReadOnlySpan<byte> frame, out MZRoamSession session, out byte[] ack, out MPRoamDirection direction)
        {
            session = null!;
            ack = null!;
            direction = MPRoamDirection.Both;
            long currentBucket = MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, _intervalSeconds);
            int maxSkew = Math.Max(2, (_windowSize + 1) / 2);
            if (!MZRoamProtocol.TryParseAndVerifyHello(frame, _typeMask, _hmacKey, currentBucket, maxSkew,
                    out ulong clientNonce, out ushort protoVer, out ushort minVer, out MozProtocolCapabilities caps))
            {
                if (DebugStreams)
                    Logger.Log("[MPRoam] Rejected a stream route with an invalid Hello.");
                return false;
            }
            if (!MozProtocol.IsCompatible(protoVer, minVer))
            {
                Logger.Log($"[MPRoam] Rejected incompatible client protocol range v{minVer}-v{protoVer}.");
                return false;
            }

            // The direction belongs to this connection, not to the session.
            direction = MPRoamProtocol.ReadDirection(caps);
            caps &= ~(MozProtocolCapabilities.StreamRouteUpOnly | MozProtocolCapabilities.StreamRouteDownOnly);
            MZRoamSession? found = GetOrCreateSession(clientNonce, protoVer, minVer, caps, null, null);
            if (found == null)
                return false;
            session = found;
            ack = MZRoamProtocol.BuildHelloAckPacket(_typeMask, _sessionMask, _hmacKey, clientNonce, session.SessionId, session.ConnectionKeyBytes);
            return true;
        }

        private void StopStreamRoutes()
        {
            foreach (Socket listener in _streamTcpListeners)
            {
                try { listener.Dispose(); } catch { }
            }
        }

        private sealed partial class MZRoamSession
        {
            private readonly object _streamLock = new();
            private IStreamRoute[] _streams = Array.Empty<IStreamRoute>();
            /// <summary>Route class the client asked for (Mode frames): MPRoamRouteClass.</summary>
            private int _downstreamClass = (int)MPRoamRouteClass.Udp;

            public int StreamCount => Volatile.Read(ref _streams).Length;

            /// <summary>
            /// MPRoam sessions drop LiteNet packets above <see cref="MPRoamProtocol.MaxLiteNetPacket"/> on UDP as well, so
            /// LiteNet's MTU discovery settles on the same MTU on every route: a 9000-byte probe that passes on a jumbo or
            /// loopback UDP path would otherwise raise the MTU and blackhole full-size packets after a switch to a stream route.
            /// </summary>
            public volatile bool CapLiteNetMtu;

            /// <summary>Where the stream routes come from, by route id; locked on <see cref="_streamLock"/>.</summary>
            private readonly Dictionary<int, IPAddress> _streamAddresses = new();

            /// <summary>The client's public addresses as far as its routes show them.</summary>
            public IReadOnlyList<IPAddress> KnownClientAddresses()
            {
                var found = new List<IPAddress>();
                if (_route is { } route)
                    found.Add(((IPEndPoint)ToEndPoint(route.Address)).Address);
                lock (_streamLock)
                    found.AddRange(_streamAddresses.Values);
                return found.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Where(a => !IPAddress.IsLoopback(a)).Distinct().ToArray();
            }

            public void AttachStream(IStreamRoute route, IPAddress? clientAddress)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    route.Close("session closed");
                    return;
                }
                lock (_streamLock)
                {
                    _streams = _streams.Append(route).ToArray();
                    if (clientAddress != null)
                        _streamAddresses[route.Id] = clientAddress;
                }
                Volatile.Write(ref LastActivityTicks, DateTime.UtcNow.Ticks);
                if (DebugLog)
                    Logger.Log($"[MPRoam] Session 0x{SessionId:X8}: stream route {route.Id} attached ({StreamCount} total).");
            }

            public void DetachStream(IStreamRoute route, string reason)
            {
                bool removed;
                lock (_streamLock)
                {
                    int before = _streams.Length;
                    _streams = _streams.Where(r => !ReferenceEquals(r, route)).ToArray();
                    removed = _streams.Length != before;
                    _streamAddresses.Remove(route.Id);
                }
                if (removed && DebugLog)
                    Logger.Log($"[MPRoam] Session 0x{SessionId:X8}: stream route {route.Id} detached ({reason}; {StreamCount} left).");
            }

            /// <summary>See <see cref="MPRoamProtocol.InboundBacklogLimitBytes"/>.</summary>
            public async ValueTask WaitForInboundRoomAsync(WebSocketStreamRoute route)
            {
                while (LNClient.InjectedBacklogBytes > MPRoamProtocol.InboundBacklogLimitBytes &&
                       !route.IsClosed && Volatile.Read(ref _disposed) == 0)
                {
                    await Task.Delay(1).ConfigureAwait(false);
                    route.TouchReceive(); // paused by us, not silent
                }
            }

            public void OnStreamData(ReadOnlySpan<byte> liteNetPacket)
            {
                Volatile.Write(ref LastActivityTicks, DateTime.UtcNow.Ticks);
                if (liteNetPacket.Length > MPRoamProtocol.MaxLiteNetPacket)
                    return;
                byte[] copy = ArrayPool<byte>.Shared.Rent(liteNetPacket.Length);
                liteNetPacket.CopyTo(copy);
                bool taken = LNClient.InjectReceived(copy, 0, liteNetPacket.Length, _loopbackEndPoint);
                ArrayPool<byte>.Shared.Return(copy);
                if (!taken)
                    ForwardToLNClient(liteNetPacket);
            }

            public void OnStreamControl(IStreamRoute route, MPRoamControlKind kind, long value)
            {
                Volatile.Write(ref LastActivityTicks, DateTime.UtcNow.Ticks);
                if (kind != MPRoamControlKind.Mode || value is not ((long)MPRoamRouteClass.Udp or (long)MPRoamRouteClass.Stream))
                    return;
                int previous = Interlocked.Exchange(ref _downstreamClass, (int)value);
                if (previous == (int)value)
                    return;
                LNClient.SetReorderTolerantPath(value == (long)MPRoamRouteClass.Stream);
                Logger.Log($"[MPRoam] Session 0x{SessionId:X8}: downstream {(MPRoamRouteClass)previous} -> {(MPRoamRouteClass)value} (client request via route {route.Id}).");
            }

            /// <summary>See <see cref="StreamRouteScheduler.TrySend"/>.</summary>
            private bool TrySendStream(ReadOnlySpan<byte> liteNetPacket) =>
                StreamRouteScheduler.TrySend(Volatile.Read(ref _streams), liteNetPacket, out _);

            /// <summary>The stream routes while they carry downstream traffic, else null (StreamRouteOutboundPath).</summary>
            public IStreamRoute[]? ActiveStreams()
            {
                IStreamRoute[] streams = Volatile.Read(ref _streams);
                return streams.Length > 0 && Volatile.Read(ref _disposed) == 0 &&
                       (_route == null || Volatile.Read(ref _downstreamClass) == (int)MPRoamRouteClass.Stream)
                    ? streams
                    : null;
            }

            /// <summary>
            /// One LiteNet packet straight from LiteNet's threads. Always taken: oversized packets (MTU guard, see
            /// MPRoamProtocol.MaxLiteNetPacket) and packets that find every queue at its cap are dropped, never sent on a
            /// UDP route the client has left.
            /// </summary>
            public bool SendOnStreams(ReadOnlySpan<byte> liteNetPacket, out StreamRouteProbe? carrier)
            {
                carrier = null;
                Volatile.Write(ref LastActivityTicks, DateTime.UtcNow.Ticks);
                if (liteNetPacket.Length <= MPRoamProtocol.MaxLiteNetPacket &&
                    !StreamRouteScheduler.TrySend(Volatile.Read(ref _streams), liteNetPacket, out carrier))
                    Interlocked.Increment(ref StreamFullDrops);
                return true;
            }

            /// <summary>
            /// Closes routes the client has stopped pinging. A connection that died without a FIN or RST (NAT timeout,
            /// lost path) would otherwise keep taking downstream data until its queue filled.
            /// </summary>
            public void CloseSilentStreams()
            {
                if (LogStreamModels && ActiveStreams() != null)
                    Logger.Log($"[MPRoam] Session 0x{SessionId:X8}: {DescribeStreams()}");
                long now = Stopwatch.GetTimestamp();
                long seconds = Math.Max(SilentRouteSeconds, LNClient.QuietTimeoutMs / 1000);
                long limit = Stopwatch.Frequency * seconds;
                foreach (IStreamRoute route in Volatile.Read(ref _streams))
                {
                    if (!route.IsClosed && now - route.LastReceiveTimestamp > limit)
                    {
                        route.Close($"silent for over {seconds} s");
                        DetachStream(route, $"silent for over {seconds} s");
                    }
                }
            }

            private const int SilentRouteSeconds = 10;

            /// <summary>Downstream data that had to wait for a stream route with room.</summary>
            public StreamRouteDemand DownstreamDemand { get; } = new();

            /// <summary>
            /// Called once a second: tells a client with one-way connections that downstream is limited by them, so that it
            /// can try more (StreamRouteGrowth). Nothing is sent while there is nothing to say.
            /// </summary>
            public void ReportDemand()
            {
                int percent = DownstreamDemand.TakePercent();
                if (percent == 0)
                    return;
                foreach (IStreamRoute route in Volatile.Read(ref _streams))
                {
                    if (!route.SendsData && !route.IsClosed && !route.IsDraining)
                    {
                        route.TrySendControl(MPRoamControlKind.Limited, percent);
                        return;
                    }
                }
            }

            /// <summary>MOZ_CC_DEBUG=1 also logs each stream route's model every second.</summary>
            private static readonly bool LogStreamModels = Environment.GetEnvironmentVariable("MOZ_CC_DEBUG") == "1";

            private string DescribeStreams()
            {
                long now = Stopwatch.GetTimestamp();
                return string.Join(" ", Volatile.Read(ref _streams).Select(r =>
                    $"[{r.Id}{(r.SendsData ? "" : " up-only")} rtt={r.Probe.RttMs:0}/{r.Probe.MinRttMs:0}ms hol={r.Probe.UnansweredMs(now):0}ms q={r.QueuedBytes / 1024} win={r.Probe.InFlightBytes / 1024}/{r.Probe.WindowBytes / 1024}KiB bw={r.Probe.BytesPerSecond * 8 / 1e6:0}Mbit]"));
            }

            private void CloseStreams()
            {
                IStreamRoute[] routes;
                lock (_streamLock)
                {
                    routes = _streams;
                    _streams = Array.Empty<IStreamRoute>();
                }
                foreach (IStreamRoute route in routes)
                {
                    try { route.Close("session closed"); } catch { }
                }
            }
        }

        /// <summary>
        /// Server side of a WebSocket stream route on Kestrel. Frames are queued like <see cref="StreamRouteConnection"/>
        /// and the writer sends everything queued as one binary message. Kestrel's WebSocket is async-only; its CPU per
        /// byte still has to be measured on the 1-vCPU servers.
        /// </summary>
        private sealed class WebSocketStreamRoute : IStreamRoute
        {
            private readonly WebSocket _webSocket;
            private readonly byte _typeMask;
            private readonly ConcurrentQueue<(byte[] Buffer, int Length)> _queue = new();
            private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
            private readonly CancellationTokenSource _cts = new();
            private int _queuedBytes;
            private int _closed;
            private volatile bool _draining;

            public WebSocketStreamRoute(int id, string description, WebSocket webSocket, byte typeMask)
            {
                Id = id;
                Description = description;
                _webSocket = webSocket;
                _typeMask = typeMask;
            }

            public int Id { get; }
            public string Description { get; }
            public bool IsClosed => Volatile.Read(ref _closed) != 0;
            public bool IsDraining => _draining;
            public MPRoamDirection Direction { get; init; }
            public bool SendsData => Direction != MPRoamDirection.Up;
            public int QueuedBytes => Volatile.Read(ref _queuedBytes);
            public string CloseReason { get; private set; } = "closed";
            private long _lastReceiveTimestamp = Stopwatch.GetTimestamp();
            public long LastReceiveTimestamp => Volatile.Read(ref _lastReceiveTimestamp);
            public StreamRouteProbe Probe { get; } = new();

            public bool TrySendData(ReadOnlySpan<byte> liteNetPacket)
            {
                if (_draining)
                    return false;
                Span<byte> header = stackalloc byte[MPRoamProtocol.DataHeaderLength];
                MPRoamProtocol.WriteDataHeader(header, _typeMask);
                return TryEnqueue(header, liteNetPacket, MPRoamProtocol.ConnectionQueueLimitBytes);
            }

            public bool TrySendControl(MPRoamControlKind kind, long value = 0)
            {
                Span<byte> frame = stackalloc byte[16];
                int length = MPRoamProtocol.WriteControl(frame, _typeMask, kind, value);
                if (!TryEnqueue(frame.Slice(0, length), ReadOnlySpan<byte>.Empty, MPRoamProtocol.ConnectionQueueLimitBytes + 4096))
                    return false;
                if (kind == MPRoamControlKind.Ping)
                    Probe.OnPingSent(value);
                return true;
            }

            private bool TryEnqueue(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> body, int limit)
            {
                if (IsClosed)
                    return false;
                int encodedLength = StreamRouteChannel.MaxFrameOverhead + prefix.Length + body.Length;
                if (Volatile.Read(ref _queuedBytes) + encodedLength > limit)
                    return false;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(encodedLength);
                StreamRouteChannel.EncodeFrame(prefix, body, buffer);
                if (body.Length > 0)
                    Probe.OnDataQueued(encodedLength);
                Interlocked.Add(ref _queuedBytes, encodedLength);
                _queue.Enqueue((buffer, encodedLength));
                _signal.Release();
                return true;
            }

            public async Task SendFrameNowAsync(byte[] frame, CancellationToken cancellationToken)
            {
                byte[] buffer = new byte[StreamRouteChannel.MaxFrameOverhead + frame.Length];
                int length = StreamRouteChannel.EncodeFrame(frame, ReadOnlySpan<byte>.Empty, buffer);
                await _webSocket.SendAsync(buffer.AsMemory(0, length), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            }

            public void TouchReceive() => Volatile.Write(ref _lastReceiveTimestamp, Stopwatch.GetTimestamp());

            public void HandleFrames(ReadOnlySpan<byte> message, MZRoamSession session)
            {
                Volatile.Write(ref _lastReceiveTimestamp, Stopwatch.GetTimestamp());
                int position = 0;
                while (StreamRouteChannel.ParseFrame(message, ref position, out ReadOnlySpan<byte> frame) >= 0)
                {
                    if (MPRoamProtocol.IsData(frame, _typeMask))
                    {
                        session.OnStreamData(frame.Slice(MPRoamProtocol.DataHeaderLength));
                    }
                    else if (MPRoamProtocol.TryReadControl(frame, _typeMask, out MPRoamControlKind kind, out long value))
                    {
                        if (kind == MPRoamControlKind.Ping)
                            TrySendControl(MPRoamControlKind.Pong, value);
                        else if (kind == MPRoamControlKind.Pong)
                        {
                            Probe.OnPong(value, Stopwatch.GetTimestamp()); // everything queued before that ping has arrived
                            StreamRouteProbe.MaybeProbe(this);
                        }
                        else if (kind == MPRoamControlKind.Drain)
                            _draining = true;
                        session.OnStreamControl(this, kind, value);
                    }
                }
                if (position != message.Length)
                    throw new WebSocketException("Stream route message ended inside a frame.");
            }

            public async Task RunWriterAsync()
            {
                byte[] batch = new byte[StreamRouteChannel.MaxBatchBytes];
                try
                {
                    while (!IsClosed)
                    {
                        await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
                        int used = 0;
                        while (_queue.TryPeek(out var item))
                        {
                            if (used > 0 && used + item.Length > batch.Length)
                                break;
                            _queue.TryDequeue(out item);
                            if (used > 0)
                                _signal.Wait(0);
                            Buffer.BlockCopy(item.Buffer, 0, batch, used, item.Length);
                            used += item.Length;
                            Interlocked.Add(ref _queuedBytes, -item.Length);
                            ArrayPool<byte>.Shared.Return(item.Buffer);
                        }
                        if (used > 0)
                            await _webSocket.SendAsync(batch.AsMemory(0, used), WebSocketMessageType.Binary, true, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Close($"write failed: {ex.Message}");
                }
                finally
                {
                    while (_queue.TryDequeue(out var left))
                        ArrayPool<byte>.Shared.Return(left.Buffer);
                }
            }

            public void Close(string reason)
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0)
                    return;
                Probe.IsClosed = true;
                CloseReason = reason;
                try { _cts.Cancel(); } catch { }
                try { _webSocket.Abort(); } catch { }
            }
        }
    }
}
