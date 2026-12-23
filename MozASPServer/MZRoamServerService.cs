using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MozUtil;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;
using MozUtil.Types;

namespace DirtySocksASP
{
    public sealed partial class MZRoamServerService : IDisposable
    {
        private readonly string _seed;
        private readonly int _portCount;
        private readonly int _intervalSeconds;
        private readonly int _windowSize;
        private readonly int _minPort;
        private readonly int _maxPort;
        private readonly byte _typeMask;
        private readonly uint _sessionMask;
        private readonly byte[] _hmacKey;

        private readonly object _windowLock = new();
        private readonly Dictionary<long, int[]> _activeBuckets = new();
        private readonly ConcurrentDictionary<int, WindowPortListener> _listenersByPort = new();
        private readonly ConcurrentDictionary<uint, MZRoamSession> _sessionsById = new();
        private readonly ConcurrentDictionary<ulong, MZRoamSession> _sessionsByNonce = new();
        private readonly CancellationTokenSource _cts = new();
        private Task? _maintenanceTask;
        private int _disposed;

        /// <summary>A retired window port stays open at most this long for sessions still routed through it.</summary>
        private static readonly long ListenerDrainGraceTicks = TimeSpan.FromSeconds(30).Ticks;

        public MZRoamServerService(
            string seed,
            int portCount = MZRoamProtocol.DefaultPortCount,
            int intervalSeconds = MZRoamProtocol.DefaultIntervalSeconds,
            int windowSize = MZRoamProtocol.DefaultWindowSize,
            int minPort = MZRoamProtocol.DefaultMinPort,
            int maxPort = MZRoamProtocol.DefaultMaxPort)
        {
            if (string.IsNullOrWhiteSpace(seed))
                throw new ArgumentException("MZRoam seed cannot be empty.", nameof(seed));

            _seed = seed;
            _portCount = Math.Clamp(portCount, 1, 256);
            _intervalSeconds = Math.Max(1, intervalSeconds);
            _windowSize = Math.Clamp(windowSize, 1, 21);
            _minPort = minPort;
            _maxPort = maxPort;

            MZRoamProtocol.DeriveSeedMasks(_seed, out _typeMask, out _sessionMask, out _hmacKey);
        }

        public int ActiveListenerCount => _listenersByPort.Count;
        public int ActiveSessionCount => _sessionsById.Count;

        public static MZRoamServerService? TryStartFromEnvironment()
        {
            string? enabledRaw = Environment.GetEnvironmentVariable("MOZ_ROAM_ENABLED");
            if (!bool.TryParse(enabledRaw, out bool enabled) || !enabled)
            {
                return null;
            }

            string? seed = Environment.GetEnvironmentVariable("MOZ_ROAM_SEED");
            if (string.IsNullOrWhiteSpace(seed))
            {
                Logger.Log("[MZRoam] MOZ_ROAM_ENABLED is true, but MOZ_ROAM_SEED is not set. MZRoam service will not start.");
                return null;
            }

            int portCount = ParseEnvInt("MOZ_ROAM_PORT_COUNT", MZRoamProtocol.DefaultPortCount);
            int intervalSeconds = ParseEnvInt("MOZ_ROAM_INTERVAL_SECONDS", MZRoamProtocol.DefaultIntervalSeconds);
            int windowSize = ParseEnvInt("MOZ_ROAM_WINDOW_SIZE", MZRoamProtocol.DefaultWindowSize);
            int minPort = ParseEnvInt("MOZ_ROAM_MIN_PORT", MZRoamProtocol.DefaultMinPort);
            int maxPort = ParseEnvInt("MOZ_ROAM_MAX_PORT", MZRoamProtocol.DefaultMaxPort);

            var service = new MZRoamServerService(seed.Trim(), portCount, intervalSeconds, windowSize, minPort, maxPort);
            service.Start();
            service.StartStreamRoutesFromEnvironment();
            return service;
        }

        private static int ParseEnvInt(string name, int defaultValue)
        {
            string? raw = Environment.GetEnvironmentVariable(name);
            return int.TryParse(raw, out int parsed) && parsed > 0 ? parsed : defaultValue;
        }

        public void Start()
        {
            StaticServers.StartSocksServer();
            ReconcileWindow();
            _maintenanceTask = Task.Run(() => RunMaintenanceLoopAsync(_cts.Token));
            Logger.Log($"[MZRoam] Server started (ports/bucket={_portCount}, interval={_intervalSeconds}s, windowSize={_windowSize}, activePorts={_listenersByPort.Count}).");
        }

        private async Task RunMaintenanceLoopAsync(CancellationToken ct)
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        ReconcileWindow();
                        CleanupStaleSessions();
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException(ex);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }

        private void ReconcileWindow()
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long currentBucket = MZRoamProtocol.GetBucketIndex(nowTicks, _intervalSeconds);
            int halfBefore = (_windowSize - 1) / 2;
            int halfAfter = _windowSize - 1 - halfBefore;

            var desiredBuckets = new HashSet<long>();
            for (long offset = -halfBefore; offset <= halfAfter; offset++)
            {
                desiredBuckets.Add(currentBucket + offset);
            }

            lock (_windowLock)
            {
                // 1. Add new buckets first so shared ports increment their ref count before old buckets are removed
                foreach (long bucket in desiredBuckets)
                {
                    if (_activeBuckets.ContainsKey(bucket))
                        continue;

                    int[] ports = MZRoamProtocol.GetPortsForBucket(_seed, bucket, _portCount, _minPort, _maxPort);
                    _activeBuckets[bucket] = ports;

                    foreach (int port in ports)
                    {
                        if (_listenersByPort.TryGetValue(port, out var existing))
                        {
                            existing.IncrementRef();
                        }
                        else
                        {
                            var listener = TryCreateListener(port);
                            if (listener != null)
                            {
                                _listenersByPort[port] = listener;
                                listener.Start();
                            }
                        }
                    }
                }

                // 2. Expire old buckets. A port that leaves the window is not closed while a session still sends its
                //    downstream through it: that session's client NAT mapping is bound to this port, and closing it
                //    before the session confirms a newer route would black-hole the download.
                long[] expired = _activeBuckets.Keys.Where(b => !desiredBuckets.Contains(b)).ToArray();
                foreach (long bucket in expired)
                {
                    if (_activeBuckets.Remove(bucket, out int[]? ports) && ports != null)
                    {
                        foreach (int port in ports)
                        {
                            if (_listenersByPort.TryGetValue(port, out var listener))
                                listener.DecrementRef(nowTicks);
                        }
                    }
                }

                // 3. Close retired ports once no session routes through them, or after the drain grace period.
                foreach (var kvp in _listenersByPort)
                {
                    WindowPortListener listener = kvp.Value;
                    long retiredTicks = listener.RetiredSinceTicks;
                    if (retiredTicks == 0)
                        continue;

                    // A phone in standby does not move to newer ports: it would have to wake up for each. Its port stays.
                    bool drainExpired = nowTicks - retiredTicks > ListenerDrainGraceTicks;
                    if (_sessionsById.Values.Any(s => (!drainExpired || s.LNClient.QuietTimeoutMs > 0) && s.IsRoutedThrough(listener)))
                        continue;

                    if (_listenersByPort.TryRemove(kvp.Key, out var removed))
                        removed.Dispose();
                }
            }
        }

        private WindowPortListener? TryCreateListener(int port)
        {
            try
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                // DontFragment is what keeps every client's LiteNet MTU discovery honest through the relay (see
                // MZRoamProtocol.ConfigureRelaySocket); it also stops the server echoing an old client's jumbo probe.
                MZRoamProtocol.ConfigureRelaySocket(socket, internetFacing: true);
                socket.Bind(new IPEndPoint(IPAddress.Any, port));
                return new WindowPortListener(port, socket, HandleIncomingWindowPacket);
            }
            catch (SocketException ex)
            {
                Logger.Log($"[MZRoam] Could not bind window UDP port {port} ({ex.SocketErrorCode}); skipping port.");
                return null;
            }
        }

        private void CleanupStaleSessions()
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long maxIdleTicks = TimeSpan.FromSeconds(60).Ticks;

            foreach (var kvp in _sessionsById)
            {
                var session = kvp.Value;
                long quietTicks = session.LNClient.QuietTimeoutMs * TimeSpan.TicksPerMillisecond;
                if (session.LNClient.IsDisposed || (nowTicks - Volatile.Read(ref session.LastActivityTicks)) > maxIdleTicks + quietTicks)
                {
                    RemoveSession(session);
                }
                else if (session.StreamCount > 0)
                {
                    session.CloseSilentStreams();
                    session.ReportDemand();
                }
            }
        }

        private void RemoveSession(MZRoamSession session)
        {
            _sessionsById.TryRemove(session.SessionId, out _);
            _sessionsByNonce.TryRemove(session.ClientNonce, out _);
            session.Dispose();
        }

        /// <summary>Runs on the listener's receive thread; <paramref name="from"/> is reused, so copy it before keeping it.</summary>
        private void HandleIncomingWindowPacket(WindowPortListener listener, ReadOnlySpan<byte> packet, SocketAddress from)
        {
            if (MZRoamProtocol.TryReadDataHeader(packet, _typeMask, _sessionMask, out uint sessionId))
            {
                if (_sessionsById.TryGetValue(sessionId, out var session) && !session.LNClient.IsDisposed)
                {
                    session.OnClientPacket(listener, from);
                    session.ForwardToLNClient(packet.Slice(MZRoamProtocol.DataHeaderLength));
                }
                return;
            }

            if (MZRoamProtocol.TryReadRouteControl(packet, _typeMask, _sessionMask, out RouteControlKind kind, out uint controlSessionId, out uint probeId))
            {
                if (_sessionsById.TryGetValue(controlSessionId, out var session) && !session.LNClient.IsDisposed)
                {
                    if (kind == RouteControlKind.Confirm)
                        session.OnRouteConfirm(listener, from, probeId);
                    else if (kind == RouteControlKind.Open)
                        session.OnRouteOpen(listener, from);
                }
                return;
            }

            if (MZRoamProtocol.TryAnswerAddressQuery(packet, _typeMask, _hmacKey, (IPEndPoint)AnyEndPoint.Create(from)) is { } report)
            {
                try { listener.Socket.SendTo(report, SocketFlags.None, from); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
                return;
            }

            long currentBucket = MZRoamProtocol.GetBucketIndex(DateTime.UtcNow.Ticks, _intervalSeconds);
            int maxSkew = Math.Max(2, (_windowSize + 1) / 2);

            if (MZRoamProtocol.TryParseAndVerifyHello(
                packet,
                _typeMask,
                _hmacKey,
                currentBucket,
                maxSkew,
                out ulong clientNonce,
                out ushort protoVer,
                out ushort minVer,
                out MozProtocolCapabilities caps))
            {
                if (!MozProtocol.IsCompatible(protoVer, minVer))
                {
                    Logger.Log($"[MZRoam] Rejected incompatible client protocol range v{minVer}-v{protoVer}.");
                    return;
                }

                MZRoamSession? session = GetOrCreateSession(clientNonce, protoVer, minVer, caps, from, listener);
                if (session == null)
                    return;

                session.OnClientPacket(listener, from);

                byte[] ackPacket = MZRoamProtocol.BuildHelloAckPacket(
                    _typeMask,
                    _sessionMask,
                    _hmacKey,
                    clientNonce,
                    session.SessionId,
                    session.ConnectionKeyBytes);

                try
                {
                    listener.Socket.SendTo(ackPacket, SocketFlags.None, from);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
            }
        }

        private static readonly IPEndPoint AnyEndPoint = new(IPAddress.Any, 0);

        private MZRoamSession? GetOrCreateSession(
            ulong clientNonce,
            ushort protoVer,
            ushort minVer,
            MozProtocolCapabilities caps,
            SocketAddress? clientAddress,
            WindowPortListener? listener)
        {
            if (_sessionsByNonce.TryGetValue(clientNonce, out var existing) && !existing.LNClient.IsDisposed)
            {
                return existing;
            }

            lock (_windowLock)
            {
                if (_sessionsByNonce.TryGetValue(clientNonce, out existing) && !existing.LNClient.IsDisposed)
                {
                    return existing;
                }

                uint sessionId = AllocateSessionId();
                StaticServers.StartSocksServer();

                var lnClient = new LNClient(protoVer, minVer, caps);
                var (lnPort, connKeyBytes) = lnClient.StartRoamSession();
                bool confirmsRoutes = (caps & MozProtocolCapabilities.MZRoamRouteConfirmation) != 0;

                var session = new MZRoamSession(
                    sessionId,
                    clientNonce,
                    lnClient,
                    new IPEndPoint(IPAddress.Loopback, lnPort),
                    connKeyBytes,
                    clientAddress,
                    listener,
                    _typeMask,
                    _sessionMask,
                    confirmsRoutes,
                    GetFallbackListener);

                session.CapLiteNetMtu = (caps & MozProtocolCapabilities.MPRoamStreamRoutes) != 0;
                if (session.CapLiteNetMtu)
                    lnClient.SetOutboundPath(new StreamRouteOutboundPath(session.ActiveStreams, session.SendOnStreams, session.DownstreamDemand));
                lnClient.Disposed += (_, _) => RemoveSession(session);

                _sessionsById[sessionId] = session;
                _sessionsByNonce[clientNonce] = session;
                session.Start();

                string origin = clientAddress != null ? ToEndPoint(clientAddress).ToString() ?? "?" : "a stream route";
                bool streamRoutes = (caps & MozProtocolCapabilities.MPRoamStreamRoutes) != 0;
                Logger.Log($"[MZRoam] Created session 0x{sessionId:X8} for {origin} -> LNClient 127.0.0.1:{lnPort} (route confirmation: {(confirmsRoutes ? "yes" : "legacy")}{(streamRoutes ? ", MPRoam stream routes" : string.Empty)}).");
                return session;
            }
        }

        private static EndPoint ToEndPoint(SocketAddress address) => new IPEndPoint(IPAddress.Any, 0).Create(address);

        private static SocketAddress CloneAddress(SocketAddress address)
        {
            var copy = new SocketAddress(address.Family, address.Size);
            address.Buffer.Span.Slice(0, address.Size).CopyTo(copy.Buffer.Span);
            return copy;
        }

        private WindowPortListener? GetFallbackListener()
        {
            foreach (var kvp in _listenersByPort)
            {
                if (!kvp.Value.IsDisposed && kvp.Value.RetiredSinceTicks == 0)
                    return kvp.Value;
            }
            return null;
        }

        private uint AllocateSessionId()
        {
            Span<byte> buf = stackalloc byte[4];
            while (true)
            {
                RandomNumberGenerator.Fill(buf);
                uint id = BitConverter.ToUInt32(buf);
                if (id != 0 && !_sessionsById.ContainsKey(id))
                    return id;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _cts.Cancel(); } catch { }
            StopStreamRoutes();
            foreach (var kvp in _listenersByPort)
            {
                kvp.Value.Dispose();
            }
            _listenersByPort.Clear();

            foreach (var kvp in _sessionsById)
            {
                kvp.Value.Dispose();
            }
            _sessionsById.Clear();
            _sessionsByNonce.Clear();
            _cts.Dispose();
        }

        /// <summary>
        /// Relay threads use blocking socket calls on dedicated threads rather than async loops: every LiteNet packet
        /// crosses the relay, and the async receive/send pair (plus per-packet allocations) tripled the server's CPU
        /// per byte compared with a direct LiteNet session, capping MZRoam throughput on small VPSes.
        /// A receive timeout lets the threads notice disposal.
        /// </summary>
        private static Thread StartRelayThread(string name, Action loop)
        {
            var thread = new Thread(() =>
            {
                try { loop(); }
                catch (Exception ex) { Logger.LogException(ex); }
            }, RelayThreadStackSize)
            {
                IsBackground = true,
                Name = name
            };
            thread.Start();
            return thread;
        }

        private const int RelayThreadStackSize = 256 * 1024;
        private const int RelayReceiveTimeoutMs = 1000;
        private const int RelayBufferSize = 65536;

        internal sealed class WindowPortListener : IDisposable
        {
            internal delegate void PacketHandler(WindowPortListener listener, ReadOnlySpan<byte> packet, SocketAddress from);

            private readonly PacketHandler _onPacket;
            private int _refCount = 1;
            private long _retiredSinceTicks;
            private int _disposed;

            public WindowPortListener(int port, Socket socket, PacketHandler onPacket)
            {
                Port = port;
                Socket = socket;
                _onPacket = onPacket;
                socket.ReceiveTimeout = RelayReceiveTimeoutMs;
            }

            public int Port { get; }
            public Socket Socket { get; }
            public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
            /// <summary>Non-zero once the port has left the bucket window; it is then only kept to drain sessions.</summary>
            public long RetiredSinceTicks => Volatile.Read(ref _retiredSinceTicks);

            public void IncrementRef()
            {
                if (Interlocked.Increment(ref _refCount) > 0)
                    Volatile.Write(ref _retiredSinceTicks, 0);
            }

            public void DecrementRef(long nowTicks)
            {
                if (Interlocked.Decrement(ref _refCount) <= 0)
                    Volatile.Write(ref _retiredSinceTicks, nowTicks);
            }

            public void Start()
            {
                StartRelayThread($"MZRoam window :{Port}", ReceiveLoop);
            }

            private void ReceiveLoop()
            {
                byte[] buffer = new byte[RelayBufferSize];
                var from = new SocketAddress(AddressFamily.InterNetwork);
                while (!IsDisposed)
                {
                    int received;
                    try
                    {
                        received = Socket.ReceiveFrom(buffer, SocketFlags.None, from);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                        // Timeouts (disposal check) and ICMP-reported errors from earlier sends.
                        continue;
                    }

                    if (received <= 0)
                        continue;

                    try
                    {
                        _onPacket(this, buffer.AsSpan(0, received), from);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogException(ex);
                    }
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                try { Socket.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Downstream path to the client: the client endpoint (its NAT mapping) together with the window port the client
        /// sent to. They are only valid as a pair: replying from port A to the mapping learned via port B is dropped by
        /// symmetric and port-restricted NATs.
        /// </summary>
        private sealed class ClientRoute
        {
            public ClientRoute(WindowPortListener listener, SocketAddress address, long nowTicks)
            {
                Listener = listener;
                Address = address;
                LastInboundTicks = nowTicks;
            }

            public WindowPortListener Listener { get; }
            public SocketAddress Address { get; }
            public long LastInboundTicks;
            public int Packets;
            public uint ProbeId;
            public long LastProbeTicks;

            public bool Matches(WindowPortListener listener, SocketAddress address) =>
                ReferenceEquals(Listener, listener) && Address.Equals(address);
        }

        private sealed partial class MZRoamSession : IDisposable
        {
            /// <summary>Re-send a probe over an unconfirmed route at most this often while the client keeps using it.</summary>
            private static readonly long ProbeIntervalTicks = TimeSpan.FromMilliseconds(100).Ticks;
            /// <summary>
            /// Clients that confirm routes: if the proven route has been silent this long, move to the newest route even
            /// unconfirmed (e.g. the client's network changed and the old mapping is gone). Far below NAT mapping lifetimes,
            /// so the old route is still deliverable while we wait for a confirmation.
            /// </summary>
            private static readonly long ConfirmFallbackSilenceTicks = TimeSpan.FromSeconds(3).Ticks;
            /// <summary>Legacy clients cannot confirm: move once the current route has gone quiet (the client roamed away).</summary>
            private static readonly long LegacySwitchSilenceTicks = TimeSpan.FromSeconds(1).Ticks;
            private static readonly bool DebugLog = Environment.GetEnvironmentVariable("MOZ_ROAM_DEBUG") == "1";

            private readonly Socket _loopbackSocket;
            private readonly SocketAddress _lnClientLoopbackAddress;
            private readonly byte _typeMask;
            private readonly uint _sessionMask;
            private readonly bool _confirmsRoutes;
            private readonly Func<WindowPortListener?> _fallbackListener;
            private readonly object _routeLock = new();

            /// <summary>The UDP route for downstream; null while a session that started on a stream route has no proven UDP route.</summary>
            private volatile ClientRoute? _route;
            private ClientRoute? _candidate;
            private int _routeSwitches;
            public long LastActivityTicks;
            private int _disposed;

            public MZRoamSession(
                uint sessionId,
                ulong clientNonce,
                LNClient lnClient,
                IPEndPoint lnClientLoopbackEp,
                byte[] connectionKeyBytes,
                SocketAddress? initialClientAddress,
                WindowPortListener? initialListener,
                byte typeMask,
                uint sessionMask,
                bool confirmsRoutes,
                Func<WindowPortListener?> fallbackListener)
            {
                SessionId = sessionId;
                ClientNonce = clientNonce;
                LNClient = lnClient;
                _lnClientLoopbackAddress = lnClientLoopbackEp.Serialize();
                ConnectionKeyBytes = connectionKeyBytes;
                long now = DateTime.UtcNow.Ticks;
                _route = initialListener != null && initialClientAddress != null
                    ? new ClientRoute(initialListener, CloneAddress(initialClientAddress), now)
                    : null;
                _typeMask = typeMask;
                _sessionMask = sessionMask;
                _confirmsRoutes = confirmsRoutes;
                _fallbackListener = fallbackListener;
                LastActivityTicks = now;

                _loopbackSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                MZRoamProtocol.ConfigureRelaySocket(_loopbackSocket, internetFacing: false);
                _loopbackSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                _loopbackEndPoint = (IPEndPoint)_loopbackSocket.LocalEndPoint!;
                _loopbackSocket.ReceiveTimeout = RelayReceiveTimeoutMs;
                lnClient.KnownClientAddresses = KnownClientAddresses;
            }

            public uint SessionId { get; }
            public ulong ClientNonce { get; }
            public LNClient LNClient { get; }
            public byte[] ConnectionKeyBytes { get; }

            public void Start()
            {
                StartRelayThread($"MZRoam session 0x{SessionId:X8}", LoopbackToClientLoop);
            }

            public bool IsRoutedThrough(WindowPortListener listener) => _route is { } route && ReferenceEquals(route.Listener, listener);

            /// <summary>Any authenticated client packet: keeps the session alive and drives the route state machine.</summary>
            public void OnClientPacket(WindowPortListener listener, SocketAddress from)
            {
                long now = DateTime.UtcNow.Ticks;
                Volatile.Write(ref LastActivityTicks, now);

                ClientRoute? current = _route;
                if (current != null && current.Matches(listener, from))
                {
                    Volatile.Write(ref current.LastInboundTicks, now);
                    return;
                }

                lock (_routeLock)
                {
                    current = _route;
                    if (current != null && current.Matches(listener, from))
                    {
                        current.LastInboundTicks = now;
                        return;
                    }

                    ClientRoute? candidate = _candidate;
                    if (candidate == null || !candidate.Matches(listener, from))
                    {
                        candidate = new ClientRoute(listener, CloneAddress(from), now);
                        _candidate = candidate;
                    }
                    candidate.LastInboundTicks = now;
                    candidate.Packets++;

                    if (current == null)
                    {
                        // MPRoam session that started on a stream route: the first UDP route still has to prove its
                        // return path (probe -> confirm) before it carries anything.
                        if (!_confirmsRoutes)
                            PromoteCandidate(candidate, now, "first UDP route");
                        else if (now - candidate.LastProbeTicks >= ProbeIntervalTicks)
                            SendProbe(candidate, now);
                        return;
                    }

                    long currentSilence = now - Volatile.Read(ref current.LastInboundTicks);
                    if (current.Listener.IsDisposed)
                    {
                        PromoteCandidate(candidate, now, "current port closed");
                    }
                    else if (_confirmsRoutes ? currentSilence >= ConfirmFallbackSilenceTicks
                                             : currentSilence >= LegacySwitchSilenceTicks && candidate.Packets >= 2)
                    {
                        PromoteCandidate(candidate, now, _confirmsRoutes ? "unconfirmed, current route silent" : "legacy, current route silent");
                    }
                    else if (_confirmsRoutes && now - candidate.LastProbeTicks >= ProbeIntervalTicks)
                    {
                        SendProbe(candidate, now);
                    }
                }
            }

            /// <summary>
            /// The client wants to move to this route and keeps its data on the proven one until we probe it back. An open
            /// on the current route still gets a probe: that is how the client learns this server confirms routes.
            /// </summary>
            public void OnRouteOpen(WindowPortListener listener, SocketAddress from)
            {
                OnClientPacket(listener, from);
                ClientRoute? current = _route;
                if (current == null || !current.Matches(listener, from))
                    return;

                long now = DateTime.UtcNow.Ticks;
                lock (_routeLock)
                {
                    if (now - current.LastProbeTicks >= ProbeIntervalTicks)
                        SendProbe(current, now);
                }
            }

            public void OnRouteConfirm(WindowPortListener listener, SocketAddress from, uint probeId)
            {
                long now = DateTime.UtcNow.Ticks;
                Volatile.Write(ref LastActivityTicks, now);
                lock (_routeLock)
                {
                    ClientRoute? candidate = _candidate;
                    if (candidate != null && probeId != 0 && candidate.ProbeId == probeId && candidate.Matches(listener, from))
                        PromoteCandidate(candidate, now, "confirmed");
                }
            }

            private void SendProbe(ClientRoute candidate, long now)
            {
                candidate.ProbeId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
                candidate.LastProbeTicks = now;
                Span<byte> probe = stackalloc byte[MZRoamProtocol.RouteControlLength];
                MZRoamProtocol.WriteRouteControl(probe, RouteControlKind.Probe, _typeMask, _sessionMask, SessionId, candidate.ProbeId);
                try
                {
                    candidate.Listener.Socket.SendTo(probe, SocketFlags.None, candidate.Address);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
            }

            private void PromoteCandidate(ClientRoute candidate, long now, string reason)
            {
                ClientRoute? previous = _route;
                candidate.LastInboundTicks = now;
                _route = candidate;
                _candidate = null;
                int switches = ++_routeSwitches;
                if (DebugLog)
                    Logger.Log($"[MZRoam] Session 0x{SessionId:X8} downstream :{previous?.Listener.Port.ToString() ?? "none"} -> :{candidate.Listener.Port} {ToEndPoint(candidate.Address)} ({reason}, switch #{switches}, {candidate.Packets} pkts seen).");
            }

            /// <summary>Where LiteNet sees this session's client.</summary>
            private readonly IPEndPoint _loopbackEndPoint;

            public void ForwardToLNClient(ReadOnlySpan<byte> rawLiteNetPacket)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                try
                {
                    _loopbackSocket.SendTo(rawLiteNetPacket, SocketFlags.None, _lnClientLoopbackAddress);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
            }

            private void LoopbackToClientLoop()
            {
                // The data header is constant for the session: write it once and receive each LiteNet packet right after it.
                byte[] buffer = new byte[RelayBufferSize];
                MZRoamProtocol.WriteDataHeader(buffer, _typeMask, _sessionMask, SessionId);
                Span<byte> payloadArea = buffer.AsSpan(MZRoamProtocol.DataHeaderLength);
                var from = new SocketAddress(AddressFamily.InterNetwork);

                while (Volatile.Read(ref _disposed) == 0)
                {
                    int received;
                    try
                    {
                        received = _loopbackSocket.ReceiveFrom(payloadArea, SocketFlags.None, from);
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

                    Volatile.Write(ref LastActivityTicks, DateTime.UtcNow.Ticks);

                    ClientRoute? route = _route;
                    if (_streams.Length > 0 && (route == null || Volatile.Read(ref _downstreamClass) == (int)MPRoamRouteClass.Stream))
                    {
                        // MTU guard: see MPRoamProtocol.MaxLiteNetPacket. Never fall back to a UDP route the client left.
                        // A packet that finds every queue full is dropped (LiteNet resends it).
                        if (received <= MPRoamProtocol.MaxLiteNetPacket && !TrySendStream(payloadArea.Slice(0, received)))
                            Interlocked.Increment(ref StreamFullDrops);
                        continue;
                    }
                    if (route == null || (CapLiteNetMtu && received > MPRoamProtocol.MaxLiteNetPacket))
                        continue;

                    WindowPortListener? listener = route.Listener;
                    if (listener.IsDisposed)
                    {
                        listener = _fallbackListener();
                    }

                    if (listener == null || listener.IsDisposed)
                        continue;

                    try
                    {
                        listener.Socket.SendTo(buffer.AsSpan(0, MZRoamProtocol.DataHeaderLength + received), SocketFlags.None, route.Address);
                    }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                    {
                        // EMSGSIZE for LiteNet MTU probes above the path MTU (DontFragment) is expected and must stay a drop.
                    }
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                try { _loopbackSocket.Dispose(); } catch { }
                CloseStreams();
                try { LNClient.Dispose(); } catch { }
            }
        }
    }
}
