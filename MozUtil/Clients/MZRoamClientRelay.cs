using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;
using MozUtil.Net;
using MozUtil.Types;

namespace MozUtil.Clients
{
    public sealed partial class MZRoamClientRelay : IDisposable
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

        // MPRoam: stream routes (TCP / WebSocket) attached to the same session. See Planning/MPRoam/DESIGN.md.
        private readonly ulong _clientNonce;
        private readonly StreamRoutePool? _pool;
        private readonly MozProtocolCapabilities _helloCapabilities;
        private readonly MPRoamRouteClass? _forcedClass;
        private readonly UdpBlackhole _udpBlackhole;
        /// <summary>The route class carrying upstream data and requested for downstream (MPRoamRouteClass).</summary>
        private int _routeClass = (int)MPRoamRouteClass.Udp;
        /// <summary>Since when the UDP port has answered without a failure (0 = not answering).</summary>
        private long _udpAnsweredSinceTicks;
        private long _lastStreamUdpOpenTicks;
        private long _lastSwitchToUdpTicks;
        private long _returnHoldTicks = InitialReturnHoldTicks;
        private long _lastStatsLogTicks;
        /// <summary>A send to the UDP port unanswered this long moves data to the stream routes.</summary>
        private static readonly long FailoverTicks = TimeSpan.FromMilliseconds(1200).Ticks;
        private static readonly long InitialReturnHoldTicks = TimeSpan.FromSeconds(3).Ticks;
        private static readonly long MaxReturnHoldTicks = TimeSpan.FromSeconds(60).Ticks;
        private static readonly long FlapWindowTicks = TimeSpan.FromSeconds(30).Ticks;
        /// <summary>While on stream routes, how often a route Open tests the UDP port.</summary>
        private static readonly long StreamUdpOpenIntervalTicks = TimeSpan.FromMilliseconds(250).Ticks;
        /// <summary>The same once UDP is known to be blocked on this network (see <see cref="UdpNetworkState.IsBlocked"/>).</summary>
        private static readonly long BlockedUdpOpenIntervalTicks = TimeSpan.FromSeconds(10).Ticks;
        private const int BlockedHelloIntervalMs = 2000;
        private long _lastUdpAnswerTicks;
        private long _notedUdpAnswerTicks; // route control thread only

        /// <summary>When the server last answered over UDP (UTC ticks; 0 = never).</summary>
        public long LastUdpAnswerTicks => Volatile.Read(ref _lastUdpAnswerTicks);
        private long _udpFailingSinceTicks;
        private int _udpReturns;
        /// <summary>Longer than it takes to leave a single dead port.</summary>
        private static readonly long UdpOutageTicks = TimeSpan.FromSeconds(2).Ticks;
        /// <summary>How often UDP has come back after an outage.</summary>
        internal int UdpReturns => Volatile.Read(ref _udpReturns);
        internal string Seed => _seed;
        /// <summary>The server's roam ports at this moment.</summary>
        internal int[] CurrentPorts() => MZRoamProtocol.GetPortsForBucket(_seed,
            MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, _intervalSeconds), _portCount, _minPort, _maxPort);
        /// <summary>UDP is blocked here and streams carry the session, so UDP is only tried now and then.</summary>
        private bool UdpGivenUp => _pool != null && UdpNetworkState.For(_link?.Path).IsBlocked;

        public MZRoamClientRelay(
            string serverHost,
            string seed,
            int portCount = MZRoamProtocol.DefaultPortCount,
            int intervalSeconds = MZRoamProtocol.DefaultIntervalSeconds,
            int minPort = MZRoamProtocol.DefaultMinPort,
            int maxPort = MZRoamProtocol.DefaultMaxPort,
            IReadOnlyList<MPRoamEndpoint>? streamEndpoints = null,
            StreamRoutePoolOptions? streamOptions = null,
            NetworkPathSet? paths = null)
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

            byte[] nonceBytes = new byte[8];
            RandomNumberGenerator.Fill(nonceBytes);
            _clientNonce = BitConverter.ToUInt64(nonceBytes, 0);

            _paths = paths ?? new NetworkPathSet(NetworkPathPolicy.FromEnvironment());
            _helloCapabilities = MZRoamProtocol.ClientHelloCapabilities;
            _udpBlackhole = UdpBlackhole.FromEnvironment();
            string? forced = Environment.GetEnvironmentVariable("MOZ_MPROAM_FORCE");
            if (string.Equals(forced, "stream", StringComparison.OrdinalIgnoreCase)) _forcedClass = MPRoamRouteClass.Stream;
            else if (string.Equals(forced, "udp", StringComparison.OrdinalIgnoreCase)) _forcedClass = MPRoamRouteClass.Udp;

            if (streamEndpoints is { Count: > 0 })
            {
                _helloCapabilities |= MozProtocolCapabilities.MPRoamStreamRoutes;
                _pool = new StreamRoutePool(streamEndpoints, streamOptions ?? new StreamRoutePoolOptions(), _typeMask,
                    direction => MZRoamProtocol.BuildHelloPacket(_seed, _clientNonce,
                        MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, _intervalSeconds),
                        capabilities: _helloCapabilities | MPRoamProtocol.DirectionCapability(direction)),
                    VerifyStreamHelloAck,
                    StreamPacketToLiteNet);
                _pool.InboundBacklog = () => LiteNetBacklog?.Invoke() ?? 0;
                OutboundPath = new StreamRouteOutboundPath(ActiveStreamRoutes, (ReadOnlySpan<byte> packet, out StreamRouteProbe? carrier) =>
                {
                    // Dropped when oversized (MTU guard) or past the hard cap: LiteNet's problem, never the UDP path's.
                    _pool.TrySendData(packet, out carrier);
                    return true;
                }, _pool.UpstreamDemand);
            }
        }

        /// <summary>Set before the handshake; the loops slow down while it is idle.</summary>
        public ConnectionActivity Activity
        {
            get => _activity;
            set
            {
                _activity = value;
                if (_pool != null)
                    _pool.Activity = value;
            }
        }
        private ConnectionActivity _activity = new ConnectionActivity();
        private const int IdleControlMs = 500;
        private static readonly long IdleStreamUdpOpenIntervalTicks = TimeSpan.FromSeconds(2).Ticks;

        public bool HasStreamRoutes => _pool != null;
        public bool HasReadyStreamRoute => _pool is { HasReadyConnection: true };
        public void PingStreamRoutes() => _pool?.PingAll();
        public MPRoamRouteClass RouteClass => (MPRoamRouteClass)Volatile.Read(ref _routeClass);
        /// <summary>Raised on the relay's control thread when upstream moves to another route class.</summary>
        public event Action<MPRoamRouteClass>? RouteClassChanged;

        private volatile bool _combinesInterfaces;

        /// <summary>
        /// Data is striped over stream routes on two or more interfaces. LiteNet's congestion control then has to size its
        /// window by the typical RTT: the minimum is the fastest interface's, and the slower ones starve (50 Mbit/s at
        /// 10 ms plus 20 Mbit/s at 60 ms gave 32 Mbit/s, less than the first alone).
        /// </summary>
        public bool CombinesInterfaces => _combinesInterfaces;

        /// <summary>
        /// The server schedules each packet onto the route where it arrives first (capability
        /// <see cref="MozProtocolCapabilities.StreamRouteScheduling"/>), so streams on several interfaces can carry
        /// everything, not only bulk transfers: small requests still use the nearest interface.
        /// </summary>
        public bool ServerSchedulesRoutes { get => _serverSchedulesRoutes; set => _serverSchedulesRoutes = value; }
        private volatile bool _serverSchedulesRoutes;

        /// <summary>LiteNet's direct way onto the stream routes; null without any.</summary>
        public LiteNetLib.INetOutboundPath? OutboundPath { get; }
        /// <summary>LiteNet's counters for the debug log.</summary>
        public Func<string>? DescribeLiteNet { get; set; }

        /// <summary>
        /// The stream routes while LiteNet may use them directly: they carry the session, and the relay has already seen
        /// where LiteNet listens (its first packets come through the loopback socket), or no answer could reach it.
        /// </summary>
        private IStreamRoute[]? ActiveStreamRoutes()
        {
            if (_pool == null || Volatile.Read(ref _routeClass) != (int)MPRoamRouteClass.Stream || Volatile.Read(ref _disposed) != 0)
                return null;
#if NET8_0_OR_GREATER
            if (_liteNetClientAddress == null)
                return null;
#else
            if (_liteNetClientEndPoint == null)
                return null;
#endif
            IStreamRoute[] routes = _pool.ReadyRoutes;
            return routes.Length > 0 ? routes : null;
        }
        public event Action? CombinesInterfacesChanged;

        /// <summary>
        /// Running total of application bytes, without LiteNet's resends: what combining interfaces is judged by. (Packets
        /// seen here will not do: up to 20% of a combined download were duplicates.) Null = never combine.
        /// </summary>
        public Func<long>? DeliveredBytes { get; set; }

        private bool VerifyStreamHelloAck(ReadOnlySpan<byte> frame, out uint sessionId, out string connectionKey) =>
            MZRoamProtocol.TryParseAndVerifyHelloAck(frame, _seed, _clientNonce, out sessionId, out connectionKey);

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
            _paths.Server = serverIp;
            UpdateSecondaryNetworkDemand();

            _localSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            MZRoamProtocol.ConfigureRelaySocket(_localSocket, internetFacing: false);
            _localSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            LocalRelayEndPoint = (IPEndPoint)_localSocket.LocalEndPoint!;

            UdpLink? link = OpenFirstLink(after: null);
            if (link == null)
            {
                Logger.Log(_paths.Current.IsBlocked
                    ? "[MZRoam] Every network interface is turned off in Settings; not connecting."
                    : "[MZRoam] No network interface could be opened.");
                return false;
            }
            _link = link;

            ulong clientNonce = _clientNonce;

            Logger.Log($"[MZRoam] Resolved '{_serverHost}' -> {serverIp}. Starting UDP handshake (ports={_portCount}, interval={_intervalSeconds}s{(_pool != null ? ", with MPRoam stream routes" : string.Empty)})...");
            // Stream routes handshake in parallel: whichever route answers first creates the session (the server keys
            // sessions by the client nonce, so every later route attaches to the same one).
            _pool?.Start();

            var sw = Stopwatch.StartNew();
            byte[] receiveBuffer = new byte[2048];
            int probeCursor = 0;
            long linkOpenedMs = 0;
            long lastHelloMs = -1;

            while (sw.ElapsedMilliseconds < timeoutMs && !ct.IsCancellationRequested)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                long bucketIndex = MZRoamProtocol.GetBucketIndex(nowTicks, _intervalSeconds);
                int[] ports = GetOrUpdateBucketPorts(bucketIndex);

                if (_pool is { IsSessionReady: true })
                    return CompleteStreamFirstHandshake(bucketIndex, ports);

                // Nothing through this interface: give the next one a turn before the timeout is used up.
                if (sw.ElapsedMilliseconds - linkOpenedMs > HandshakeLinkTurnMs && UdpPaths().Count > 1 &&
                    OpenFirstLink(after: link) is { } nextLink)
                {
                    link.Close();
                    _link = link = nextLink;
                    linkOpenedMs = sw.ElapsedMilliseconds;
                }

                byte[] helloPacket = MZRoamProtocol.BuildHelloPacket(_seed, clientNonce, bucketIndex, capabilities: _helloCapabilities);

                // Probe up to 4 ports per tick (or all if fewer) so we quickly cover the bucket without flooding
                bool rest = UdpGivenUp && lastHelloMs >= 0 && sw.ElapsedMilliseconds - lastHelloMs < BlockedHelloIntervalMs;
                int batch = _udpBlackhole.IsActive || rest ? 0 : Math.Min(ports.Length, 4);
                if (batch > 0)
                    lastHelloMs = sw.ElapsedMilliseconds;
                for (int i = 0; i < batch; i++)
                {
                    int port = ports[(probeCursor + i) % ports.Length];
                    try
                    {
                        link.Socket.SendTo(helloPacket, SocketFlags.None, new IPEndPoint(serverIp, port));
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
                    if (remaining <= 0 || _pool is { IsSessionReady: true })
                        break;

                    int received;
                    EndPoint from = new IPEndPoint(remoteFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                    try
                    {
                        link.Socket.ReceiveTimeout = remaining;
                        received = link.Socket.ReceiveFrom(receiveBuffer, 0, receiveBuffer.Length, SocketFlags.None, ref from);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        break; // Retransmit on next tick
                    }
                    catch (SocketException)
                    {
                        continue;
                    }

                    if (_udpBlackhole.IsActive)
                        continue;

                    if (MZRoamProtocol.TryParseAndVerifyHelloAck(
                        receiveBuffer.AsSpan(0, received),
                        _seed,
                        clientNonce,
                        out uint sessionId,
                        out string connKey))
                    {
                        Volatile.Write(ref _lastUdpAnswerTicks, DateTime.UtcNow.Ticks);
                        UdpNetworkState.For(link.Path).NoteAnswer();
                        SessionId = sessionId;
                        ConnectionKey = connKey;
                        _pool?.SetSession(sessionId, connKey);

                        int ackPort = ((IPEndPoint)from).Port;
                        int idx = Array.IndexOf(ports, ackPort);
                        if (idx >= 0) _portIndex = idx;
                        _currentBucket = bucketIndex;
                        UsePort(ackPort);
                        Logger.Log($"[MZRoam] Handshake succeeded via {link.Label}port {ackPort} (SessionId=0x{sessionId:X8}).");
                        // Ask for a probe on the proven port right away: an answer tells us this server confirms routes.
                        SendRouteOpen(ackPort, DateTime.UtcNow.Ticks);

                        if (_forcedClass == MPRoamRouteClass.Stream)
                            SwitchRouteClass(MPRoamRouteClass.Stream, "forced by MOZ_MPROAM_FORCE");
                        StartRelayThreads();
                        return true;
                    }
                }
            }

            if (_pool is { IsSessionReady: true })
                return CompleteStreamFirstHandshake(MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, _intervalSeconds),
                    GetOrUpdateBucketPorts(MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, _intervalSeconds)));

            Logger.Log("[MZRoam] Handshake timed out.");
            return false;
        }

        /// <summary>
        /// A stream route created the session before UDP answered (UDP blocked or slow): data starts on the streams, and
        /// the relay keeps opening the bucket's UDP ports. The server probes a route Open for a session without a UDP route,
        /// and our Confirm makes that port the session's UDP route; traffic moves to UDP once it has answered long enough.
        /// </summary>
        private bool CompleteStreamFirstHandshake(long bucketIndex, int[] ports)
        {
            SessionId = _pool!.SessionId;
            ConnectionKey = _pool.ConnectionKey;
            _currentBucket = bucketIndex;
            _portIndex = 0;
            UsePort(ports[0]);
            Logger.Log($"[MPRoam] Session 0x{SessionId:X8} established over a stream route; UDP port {ports[0]} is still unproven.");
            SwitchRouteClass(MPRoamRouteClass.Stream, "session started on a stream route");
            StartRelayThreads();
            return true;
        }

        private void StartRelayThreads()
        {
            _localSocket!.ReceiveTimeout = RelayReceiveTimeoutMs;
            StartRelayThread("MZRoam client upstream", LoopLocalToRemote);
            StartLink(_link!);
            StartRelayThread("MZRoam route control", RouteControlLoop);
        }

        /// <summary>
        /// Chooses the route class (failover, milestone 1): UDP until a send to its port stays unanswered for
        /// <see cref="FailoverTicks"/>, then the stream routes. While on streams, route Opens keep testing UDP, and data
        /// returns once UDP has answered for the hold time (3 s, doubled on each flap within 30 s, at most 60 s).
        /// During bulk transfers streams on two or more interfaces carry the data even though UDP works (only streams can use
        /// several interfaces at once; see <see cref="InterfaceCombiner"/>). Also runs <see cref="ManageLinks"/> for the UDP side.
        /// </summary>
        private void RouteControlLoop()
        {
            using ConnectionActivity.Waiter pause = Activity.CreateWaiter();
            while (Volatile.Read(ref _disposed) == 0)
            {
                pause.Wait(50, IdleControlMs);
                long now = DateTime.UtcNow.Ticks;
                try { ManageLinks(now); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { Logger.Log($"[MZRoam] Switching interfaces failed: {ex.Message}"); }
                long answered = LastUdpAnswerTicks;
                if (answered - _notedUdpAnswerTicks > TimeSpan.TicksPerSecond)
                {
                    _notedUdpAnswerTicks = answered;
                    UdpNetworkState.For(_link?.Path).NoteAnswer();
                }
                if (_pool == null)
                    continue;

                bool severalInterfaces = _pool.ReadyPathCount > 1;
                if (severalInterfaces)
                    _lastSeveralInterfacesTicks = now;
                bool wasCombining = _combiner.IsCombining;
                bool combine = _combiner.Update(now / TimeSpan.TicksPerMillisecond,
                    DeliveredBytes?.Invoke() ?? 0,
                    _serverSchedulesRoutes ? 0 : _pool.ReadyPathCount, wasCombining ? 0 : _pool.PathRttSpreadMs);
                string combineReason = _combiner.Reason;
                if (_serverSchedulesRoutes)
                {
                    wasCombining = false;
                    combine = severalInterfaces || (RouteClass == MPRoamRouteClass.Stream && _lastSeveralInterfacesTicks != 0 &&
                                                    now - _lastSeveralInterfacesTicks < CombineLingerTicks);
                    combineReason = $"using {_pool.ReadyPathCount} interfaces";
                }
                if (wasCombining && !combine)
                    Logger.Log($"[MPRoam] Stopped combining interfaces: {_combiner.Reason}.");
                bool combines = RouteClass == MPRoamRouteClass.Stream &&
                                (severalInterfaces || (_combinesInterfaces && now - _lastSeveralInterfacesTicks < CombineLingerTicks));
                if (combines != _combinesInterfaces)
                {
                    _combinesInterfaces = combines;
                    CombinesInterfacesChanged?.Invoke();
                }
                long firstUnanswered = Volatile.Read(ref _firstUnansweredSendTicks);
                bool udpFailing = firstUnanswered != 0 && now - firstUnanswered > FailoverTicks;
                if (udpFailing)
                {
                    Volatile.Write(ref _udpAnsweredSinceTicks, 0);
                    Interlocked.CompareExchange(ref _udpFailingSinceTicks, now, 0);
                }

                // In standby streams carry everything (they need a sign of life far less often than UDP), and UDP is left alone.
                bool quiet = Activity.Standby.IsAgreed;
                MPRoamRouteClass current = RouteClass;
                if (_forcedClass is { } forced)
                {
                    if (current != forced)
                        SwitchRouteClass(forced, "forced by MOZ_MPROAM_FORCE");
                }
                else if (current == MPRoamRouteClass.Udp)
                {
                    if (quiet && _pool.HasReadyConnection)
                        SwitchRouteClass(MPRoamRouteClass.Stream, "standby");
                    else if (combine)
                        SwitchRouteClass(MPRoamRouteClass.Stream, combineReason);
                    else if (udpFailing && _pool.HasReadyConnection)
                        SwitchRouteClass(MPRoamRouteClass.Stream, $"UDP port {Volatile.Read(ref _currentPort)} unanswered for {(now - firstUnanswered) / TimeSpan.TicksPerMillisecond} ms");
                }
                else if (!_pool.HasReadyConnection)
                {
                    SwitchRouteClass(MPRoamRouteClass.Udp, "no stream route left");
                }
                else if (!combine && !quiet)
                {
                    long answeredSince = Volatile.Read(ref _udpAnsweredSinceTicks);
                    if (answeredSince != 0 && now - answeredSince >= _returnHoldTicks)
                        SwitchRouteClass(MPRoamRouteClass.Udp, $"UDP answered for {(now - answeredSince) / TimeSpan.TicksPerMillisecond} ms");
                }

                // On streams no data goes to UDP, so route Opens keep testing the port (and drive port rotation).
                if (RouteClass == MPRoamRouteClass.Stream && !quiet &&
                    now - _lastStreamUdpOpenTicks >= (Activity.IsIdle ? IdleStreamUdpOpenIntervalTicks : StreamUdpOpenIntervalTicks) &&
                    (now - _lastStreamUdpOpenTicks >= BlockedUdpOpenIntervalTicks || !UdpGivenUp))
                {
                    _lastStreamUdpOpenTicks = now;
                    int port = Volatile.Read(ref _currentPort);
                    if (port != 0)
                    {
                        SendRouteOpen(port, now);
                        if (Volatile.Read(ref _firstUnansweredSendTicks) == 0)
                            Volatile.Write(ref _firstUnansweredSendTicks, now);
                    }
                }

                if (DebugLog && now - _lastStatsLogTicks >= TimeSpan.TicksPerSecond * 10)
                {
                    _lastStatsLogTicks = now;
                    Logger.Log($"[MPRoam] class={RouteClass} udpPort={Volatile.Read(ref _currentPort)} {DescribeLiteNet?.Invoke()} {_pool.DescribeState()}");
                }
            }
        }

        private void SwitchRouteClass(MPRoamRouteClass next, string reason)
        {
            long now = DateTime.UtcNow.Ticks;
            MPRoamRouteClass previous = (MPRoamRouteClass)Interlocked.Exchange(ref _routeClass, (int)next);
            if (previous == next)
            {
                _pool?.SetMode(next);
                return;
            }

            if (next == MPRoamRouteClass.Udp)
            {
                _lastSwitchToUdpTicks = now;
                Volatile.Write(ref _firstUnansweredSendTicks, 0);
            }
            else if (_lastSwitchToUdpTicks != 0)
            {
                // Back on streams soon after returning to UDP: UDP is flapping, so wait longer before the next return.
                _returnHoldTicks = now - _lastSwitchToUdpTicks < FlapWindowTicks
                    ? Math.Min(MaxReturnHoldTicks, _returnHoldTicks * 2)
                    : InitialReturnHoldTicks;
            }
            Volatile.Write(ref _udpAnsweredSinceTicks, 0);
            _pool?.SetMode(next);
            RouteClassChanged?.Invoke(next);
            Logger.Log($"[MPRoam] Route class {previous} -> {next}: {reason} (return hold {_returnHoldTicks / TimeSpan.TicksPerMillisecond} ms).");
        }

        /// <summary>
        /// Whether the server answers this LiteNet packet (its first byte's low 5 bits are LiteNet's PacketProperty).
        /// Pongs and ACKs get no answer: counting them made an idle connection look like failing UDP whenever the
        /// client's Pong to a server ping happened to leave ~1 s of silence before the next server packet.
        /// </summary>
        private static bool ExpectsAnswer(byte liteNetFirstByte)
        {
            const int Ack = 2, Pong = 4;
            int property = liteNetFirstByte & 0x1F;
            return property != Ack && property != Pong;
        }

        /// <summary>Gives a packet to the LiteNet client directly (data, start, length); false = use the loopback socket.</summary>
        public Func<byte[], int, int, bool>? InjectToLiteNet { get; set; }

        /// <summary>Bytes given to <see cref="InjectToLiteNet"/> that LiteNet has not processed yet.</summary>
        public Func<int>? LiteNetBacklog { get; set; }

        private void StreamPacketToLiteNet(ReadOnlySpan<byte> liteNetPacket)
        {
            if (InjectToLiteNet is { } inject)
            {
                byte[] copy = ArrayPool<byte>.Shared.Rent(liteNetPacket.Length);
                liteNetPacket.CopyTo(copy);
                bool taken = inject(copy, 0, liteNetPacket.Length);
                ArrayPool<byte>.Shared.Return(copy);
                if (taken)
                    return;
            }
            SendToLiteNet(liteNetPacket);
        }

        /// <summary>Hands a packet that arrived on any route to the local LiteNet client.</summary>
        private void SendToLiteNet(ReadOnlySpan<byte> liteNetPacket)
        {
            Socket? local = _localSocket;
            if (local == null)
                return;
            try
            {
#if NET8_0_OR_GREATER
                SocketAddress? clientAddress = _liteNetClientAddress;
                if (clientAddress != null)
                    local.SendTo(liteNetPacket, SocketFlags.None, clientAddress);
#else
                EndPoint? clientEp = _liteNetClientEndPoint;
                if (clientEp != null)
                    local.SendTo(liteNetPacket.ToArray(), SocketFlags.None, clientEp);
#endif
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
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
            if (_link is { } link)
                SendRouteOpen(link, port, nowTicks);
        }

        private void SendRouteOpen(UdpLink link, int port, long nowTicks)
        {
            if (_udpBlackhole.IsActive || link.Muted)
                return;
            Span<byte> open = stackalloc byte[MZRoamProtocol.RouteControlLength];
            MZRoamProtocol.WriteRouteControl(open, RouteControlKind.Open, _typeMask, _sessionMask, SessionId, 0);
            try
            {
                link.Socket.SendTo(open.ToArray(), SocketFlags.None, new IPEndPoint(_serverIp!, port));
                CountControlTx(link, port, open.Length, nowTicks);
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

            // A new port would cost a sleeping phone more packets than its pings, and the server keeps the old one open.
            bool quiet = Activity.Standby.IsAgreed;
            if (quiet && RouteClass == MPRoamRouteClass.Stream)
            {
                Volatile.Write(ref _pendingPort, 0);
                Volatile.Write(ref _firstUnansweredSendTicks, 0);
                return;
            }

            long bucketIndex = MZRoamProtocol.GetBucketIndex(nowTicks, _intervalSeconds);
            if (bucketIndex != _currentBucket && !quiet)
            {
                _currentBucket = bucketIndex;
                int[] ports = GetOrUpdateBucketPorts(bucketIndex);
                if (RouteClass == MPRoamRouteClass.Stream && UdpGivenUp)
                    UsePort(ports[(int)((uint)_portIndex % (uint)ports.Length)]); // nothing to move over, and no Opens for it
                else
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
                Interlocked.Increment(ref _unansweredRotations);
            }
        }

        private void LoopLocalToRemote()
        {
            Socket local = _localSocket!;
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
                    // Receive timeout: on stream routes LiteNet bypasses this socket, but the UDP port still has to rotate.
                    if (Volatile.Read(ref _disposed) == 0 && RouteClass == MPRoamRouteClass.Stream)
                        SelectTargetPort(DateTime.UtcNow.Ticks);
                    continue;
                }

                if (received <= 0)
                    continue;

                long now = DateTime.UtcNow.Ticks;
                SelectTargetPort(now);

                if (_pool != null)
                {
                    // Same MTU on every route (see MPRoamProtocol.MaxLiteNetPacket): LiteNet's jumbo probe must fail on
                    // UDP too, or a switch to a stream route blackholes every full-size packet.
                    if (received > MPRoamProtocol.MaxLiteNetPacket)
                        continue;
                    // On streams a packet that finds every queue full is dropped (LiteNet resends it), never sent on
                    // the UDP path the client left. UDP is used only while no stream connection is ready.
                    if (Volatile.Read(ref _routeClass) == (int)MPRoamRouteClass.Stream && _pool.HasReadyConnection)
                    {
                        _pool.TrySendData(buffer.AsSpan(headerLength, received));
                        continue;
                    }
                }

                if (ExpectsAnswer(buffer[headerLength]) && Volatile.Read(ref _firstUnansweredSendTicks) == 0)
                    Volatile.Write(ref _firstUnansweredSendTicks, now);
                UdpLink link = _link!;
                if (_udpBlackhole.IsActive || link.Muted)
                    continue;

                try
                {
#if NET8_0_OR_GREATER
                    link.Socket.SendTo(buffer.AsSpan(0, headerLength + received), SocketFlags.None, _currentTargetAddress!);
#else
                    link.Socket.SendTo(buffer, 0, headerLength + received, SocketFlags.None, _currentTarget!);
#endif
                    int sentPort = Volatile.Read(ref _currentPort);
                    PortCounter? tx = link.TxCounter;
                    if (tx == null || tx.Port != sentPort)
                        link.TxCounter = tx = GetPortCounter(link, sentPort);
                    Interlocked.Add(ref tx.Tx, headerLength + received);
                    Volatile.Write(ref tx.LastTxTicks, now);
                    link.Traffic?.AddTx(headerLength + received);
                }
                catch (ObjectDisposedException)
                {
                    // The link was replaced between reading it and sending; the packet is lost like any other.
                }
                catch (SocketException)
                {
                    // EMSGSIZE for LiteNet MTU probes above the path MTU (DontFragment) is expected and must stay a drop.
                }
            }
        }

        private void LoopRemoteToLocal(UdpLink link)
        {
            Socket local = _localSocket!;
            Socket remote = link.Socket;
            byte[] buffer = new byte[RelayBufferSize];
            byte[] confirm = new byte[MZRoamProtocol.RouteControlLength];
            const int headerLength = MZRoamProtocol.DataHeaderLength;
            bool v6 = _serverIp?.AddressFamily == AddressFamily.InterNetworkV6;
#if NET8_0_OR_GREATER
            var from = new SocketAddress(v6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
#endif
            while (Volatile.Read(ref _disposed) == 0 && !link.IsClosed)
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

                if (_udpBlackhole.IsActive)
                    continue;

                PortCounter? rx = link.RxCounter;
                if (rx == null || rx.Port != sourcePort)
                    link.RxCounter = rx = GetPortCounter(link, sourcePort);
                Interlocked.Add(ref rx.Rx, received);
                link.Traffic?.AddRx(received);
                Volatile.Write(ref rx.LastRxTicks, DateTime.UtcNow.Ticks);

                ReadOnlySpan<byte> packet = buffer.AsSpan(0, received);
                if (MZRoamProtocol.TryReadDataHeader(packet, _typeMask, _sessionMask, out uint sessionId))
                {
                    if (sessionId != SessionId)
                        continue;

                    Volatile.Write(ref _lastUdpAnswerTicks, DateTime.UtcNow.Ticks);
                    if (ReferenceEquals(link, _link) && sourcePort == Volatile.Read(ref _currentPort))
                        MarkUdpAnswered();
                    _pool?.NoteReceived(packet.Slice(headerLength));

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
                    Volatile.Write(ref _lastUdpAnswerTicks, DateTime.UtcNow.Ticks);
                    if (!ReferenceEquals(link, _link))
                    {
                        // Only the interface being tried for a return may answer; a retired one must not win the route back.
                        if (!ReferenceEquals(link, _trialLink) || sourcePort != Volatile.Read(ref _currentPort))
                            continue;
                        link.Proven = true;
                    }
                    else if (sourcePort == Volatile.Read(ref _pendingPort))
                        Volatile.Write(ref _probedPort, sourcePort);
                    else if (sourcePort == Volatile.Read(ref _currentPort))
                        MarkUdpAnswered();
                    else
                        continue;

                    MZRoamProtocol.WriteRouteControl(confirm, RouteControlKind.Confirm, _typeMask, _sessionMask, SessionId, probeId);
                    if (DebugLog && _pool != null && sourcePort == Volatile.Read(ref _pendingPort))
                        Logger.Log($"[MPRoam] Probe from UDP port {sourcePort}; confirming.");
                    try
                    {
                        remote.SendTo(confirm, SocketFlags.None, new IPEndPoint(_serverIp!, sourcePort));
                        CountControlTx(link, sourcePort, confirm.Length, DateTime.UtcNow.Ticks);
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

        private void MarkUdpAnswered()
        {
            Volatile.Write(ref _firstUnansweredSendTicks, 0);
            if (Volatile.Read(ref _unansweredRotations) != 0)
                Volatile.Write(ref _unansweredRotations, 0);
            if (_deadLinkSwitches != 0)
                _deadLinkSwitches = 0;
            if (Volatile.Read(ref _udpFailingSinceTicks) != 0 && Interlocked.Exchange(ref _udpFailingSinceTicks, 0) is var failed &&
                failed != 0 && DateTime.UtcNow.Ticks - failed >= UdpOutageTicks)
                Interlocked.Increment(ref _udpReturns);
            if (Volatile.Read(ref _udpAnsweredSinceTicks) == 0)
                Volatile.Write(ref _udpAnsweredSinceTicks, DateTime.UtcNow.Ticks);
        }

        // Traffic per interface and server port for the live link table. Each link caches the counters of the port it last
        // sent to and received from, so the data path pays one compare + Interlocked.Add per packet; lookups (and the lock)
        // happen only when the port changes, or for control packets.
        private sealed class PortCounter
        {
            public PortCounter(string label, int port, long nowTicks)
            {
                Label = label;
                Port = port;
                FirstTicks = nowTicks;
            }

            /// <summary>The link's <see cref="UdpLink.Label"/>.</summary>
            public readonly string Label;
            public readonly int Port;
            public readonly long FirstTicks;
            public long Tx;
            public long Rx;
            public long LastTxTicks;
            public long LastRxTicks;
        }

        private readonly Dictionary<(string Label, int Port), PortCounter> _portCounters = new();
        private static readonly long PortStatRetainTicks = TimeSpan.FromSeconds(90).Ticks;
        private static readonly long PortStatActiveTicks = TimeSpan.FromSeconds(3).Ticks;

        private PortCounter GetPortCounter(UdpLink link, int port)
        {
            lock (_portCounters)
            {
                if (!_portCounters.TryGetValue((link.Label, port), out PortCounter? counter))
                {
                    counter = new PortCounter(link.Label, port, DateTime.UtcNow.Ticks);
                    _portCounters[(link.Label, port)] = counter;
                }
                return counter;
            }
        }

        private void CountControlTx(UdpLink link, int port, int bytes, long nowTicks)
        {
            if (port == 0)
                return;
            PortCounter counter = GetPortCounter(link, port);
            Interlocked.Add(ref counter.Tx, bytes);
            link.Traffic?.AddTx(bytes);
            Volatile.Write(ref counter.LastTxTicks, nowTicks);
        }

        /// <summary>
        /// Appends one row per server UDP port seen recently: the data port first, then the one being opened, then older
        /// ports by recency. Ports unused for 90 s are forgotten.
        /// </summary>
        public void CollectPortStats(List<LinkStat> into)
        {
            UdpLink? link = _link;
            if (link == null)
                return;
            long now = DateTime.UtcNow.Ticks;
            int current = Volatile.Read(ref _currentPort);
            int pending = Volatile.Read(ref _pendingPort);
            int probed = Volatile.Read(ref _probedPort);
            bool onStreams = _pool != null && RouteClass == MPRoamRouteClass.Stream;
            bool unanswered = Volatile.Read(ref _firstUnansweredSendTicks) is long first && first != 0 &&
                              now - first > TimeSpan.TicksPerSecond;
            var rows = new List<(int Order, long Recent, LinkStat Stat)>();
            // The data port and the one being opened are always listed, even before their first packet.
            if (current != 0)
                GetPortCounter(link, current);
            if (pending != 0)
                GetPortCounter(link, pending);
            lock (_portCounters)
            {
                List<(string, int)>? stale = null;
                foreach (PortCounter c in _portCounters.Values)
                {
                    long last = Math.Max(Math.Max(Volatile.Read(ref c.LastTxTicks), Volatile.Read(ref c.LastRxTicks)), c.FirstTicks);
                    bool isCurrent = c.Port == current && c.Label == link.Label;
                    bool isPending = c.Port == pending && c.Label == link.Label;
                    if (!isCurrent && !isPending && now - last > PortStatRetainTicks)
                    {
                        (stale ??= new List<(string, int)>()).Add((c.Label, c.Port));
                        continue;
                    }

                    int order;
                    string state;
                    bool active = true;
                    if (_udpBlackhole.IsActive)
                    {
                        order = isCurrent ? 0 : 2;
                        state = "blocked";
                        active = isCurrent;
                    }
                    else if (isCurrent)
                    {
                        order = 0;
                        state = onStreams ? (unanswered ? "dead" : "standby") : unanswered ? "no ans" : "data";
                    }
                    else if (isPending)
                    {
                        order = 1;
                        state = probed == pending ? "ready" : "opening";
                    }
                    else
                    {
                        order = 2;
                        bool recent = now - Volatile.Read(ref c.LastRxTicks) < PortStatActiveTicks;
                        state = recent ? "drain" : "idle";
                        active = recent;
                    }
                    rows.Add((order, last, new LinkStat("u" + c.Label + c.Port, c.Label + ":" + c.Port, state,
                        Interlocked.Read(ref c.Tx), Interlocked.Read(ref c.Rx), active, new[]
                        {
                            ("Status", state switch
                            {
                                "blocked" => "UDP is blocked",
                                "dead" => "Standing by, but the server does not answer over UDP",
                                "standby" => "Standing by; data goes over TCP",
                                "no ans" => "No answer at the moment",
                                "data" => "Carrying data",
                                "ready" => "Tested, about to be used",
                                "opening" => "Being opened",
                                "drain" => "Replaced, receiving the rest",
                                _ => "No longer used"
                            }),
                            ("Server IP", LinkStat.DescribeEndPoint(new IPEndPoint(_serverIp!, c.Port))),
                            ("Protocol", "UDP"),
                            // Counters outlive their link; of an earlier one only the interface name is left.
                            ("Network", c.Label == link.Label ? LinkStat.DescribeNetwork(link.Path, _serverIp!.AddressFamily)
                                : c.Label.Length > 0 ? c.Label.TrimEnd() : LinkStat.DescribeNetwork(null))
                        })));
                }
                if (stale != null)
                    foreach (var key in stale)
                        _portCounters.Remove(key);
            }
            rows.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : b.Recent.CompareTo(a.Recent));
            foreach (var row in rows)
                into.Add(row.Stat);
        }

        /// <summary>MPRoam only: one row per stream connection (empty for plain MZRoam).</summary>
        public void CollectStreamStats(List<LinkStat> into) => _pool?.CollectStats(into);

        /// <summary>Test knob: drops all UDP (both ways), to simulate a network that blocks or loses UDP.</summary>
        private readonly struct UdpBlackhole
        {
            private readonly long _startTicks;
            private readonly long _endTicks;

            private UdpBlackhole(long startTicks, long endTicks)
            {
                _startTicks = startTicks;
                _endTicks = endTicks;
            }

            public bool IsActive
            {
                get
                {
                    if (_startTicks == 0)
                        return false;
                    long now = DateTime.UtcNow.Ticks;
                    return now >= _startTicks && (_endTicks == 0 || now < _endTicks);
                }
            }

            public static UdpBlackhole FromEnvironment()
            {
                long now = DateTime.UtcNow.Ticks;
                if (Environment.GetEnvironmentVariable("MOZ_MPROAM_UDP_OFF") == "1")
                    return new UdpBlackhole(1, 0);
                if (!double.TryParse(Environment.GetEnvironmentVariable("MOZ_MPROAM_UDP_BLACKHOLE_AFTER"),
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double after))
                    return default;
                double.TryParse(Environment.GetEnvironmentVariable("MOZ_MPROAM_UDP_BLACKHOLE_FOR"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double duration);
                long start = now + (long)(after * TimeSpan.TicksPerSecond);
                Logger.Log($"[MPRoam] Test: UDP blackholed {after} s after start{(duration > 0 ? $" for {duration} s" : string.Empty)}.");
                return new UdpBlackhole(start, duration > 0 ? start + (long)(duration * TimeSpan.TicksPerSecond) : 0);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _pool?.Dispose(); } catch { }
            try { _cts.Cancel(); } catch { }
            try { _localSocket?.Dispose(); } catch { }
            CloseLinks();
            _cts.Dispose();
        }
    }
}
