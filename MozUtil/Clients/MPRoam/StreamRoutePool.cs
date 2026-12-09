using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using MozUtil.NatUtils;
using MozUtil.Types;

namespace MozUtil.Clients.MPRoam
{
    public sealed class StreamRoutePoolOptions
    {
        public int ConnectionCount { get; init; } = MPRoamProtocol.DefaultConnectionCount;
        /// <summary>
        /// Each connection's lifetime before a make-before-break replacement is drawn uniformly from
        /// [<see cref="RotateMinSeconds"/>, <see cref="RotateMaxSeconds"/>]; max 0 = never rotate.
        /// </summary>
        public int RotateMinSeconds { get; init; } = MPRoamProtocol.DefaultRotateMinSeconds;
        public int RotateMaxSeconds { get; init; } = MPRoamProtocol.DefaultRotateMaxSeconds;
        public int ConnectTimeoutMs { get; init; } = MPRoamProtocol.HelloTimeoutMs;
    }

    /// <summary>
    /// The client's stream routes: a fixed number of connection slots spread over the endpoints. Each slot keeps one
    /// connection up (reconnecting with per-endpoint backoff), optionally replaces it make-before-break when it reaches
    /// its lifetime, and pings it to find dead connections. Data is scheduled round-robin in short bursts over ready
    /// connections whose queues have room.
    /// </summary>
    public sealed class StreamRoutePool : IDisposable
    {
        private const int Burst = 4;
        /// <summary>A draining connection is closed once no data has arrived on it for this long (or 2 RTTs)...</summary>
        private const int DrainQuietMs = 500;
        /// <summary>...but not before this long after the Drain (or 4 RTTs), and at the latest after <see cref="DrainMaxMs"/>.</summary>
        private const int DrainMinMs = 1000;
        private const int DrainMaxMs = 15000;

        private readonly IReadOnlyList<MPRoamEndpoint> _endpoints;
        private readonly StreamRoutePoolOptions _options;
        private readonly byte _typeMask;
        private readonly Func<byte[]> _helloFactory;
        private readonly HelloAckVerifier _verifyAck;
        private readonly DataHandler _onData;
        private readonly Slot[] _slots;
        private readonly EndpointState[] _endpointStates;
        private readonly List<StreamRouteConnection> _draining = new();
        private readonly object _lock = new();
        private volatile StreamRouteConnection[] _ready = Array.Empty<StreamRouteConnection>();
        private readonly ManualResetEventSlim _sessionReady = new(false);
        private int _nextConnectionId;
        private int _rrIndex;
        private int _burstLeft;
        /// <summary>Packets dropped because every ready connection's queue was full (LiteNet resends them).</summary>
        private long _queueFullDrops;
        private int _mode = (int)MPRoamRouteClass.Udp;
        private uint _sessionId;
        private int _disposed;
        private static readonly bool DebugLog = Environment.GetEnvironmentVariable("MOZ_ROAM_DEBUG") == "1";

        public delegate bool HelloAckVerifier(ReadOnlySpan<byte> frame, out uint sessionId, out string connectionKey);
        public delegate void DataHandler(ReadOnlySpan<byte> liteNetPacket);

        public StreamRoutePool(IReadOnlyList<MPRoamEndpoint> endpoints, StreamRoutePoolOptions options, byte typeMask,
            Func<byte[]> helloFactory, HelloAckVerifier verifyAck, DataHandler onData)
        {
            if (endpoints.Count == 0)
                throw new ArgumentException("At least one stream route endpoint is required.", nameof(endpoints));
            _endpoints = endpoints;
            _options = options;
            _typeMask = typeMask;
            _helloFactory = helloFactory;
            _verifyAck = verifyAck;
            _onData = onData;
            _endpointStates = endpoints.Select(_ => new EndpointState()).ToArray();
            _slots = Enumerable.Range(0, Math.Clamp(options.ConnectionCount, 1, 64))
                .Select(i => new Slot(i % endpoints.Count)).ToArray();
        }

        public uint SessionId => Volatile.Read(ref _sessionId);
        public string? ConnectionKey { get; private set; }
        /// <summary>Set once the first connection completed its Hello (the session exists on the server).</summary>
        public WaitHandle SessionReadyHandle => _sessionReady.WaitHandle;
        public bool IsSessionReady => _sessionReady.IsSet;
        public bool HasReadyConnection => _ready.Length > 0;
        public int ReadyConnectionCount => _ready.Length;
        public MPRoamRouteClass Mode => (MPRoamRouteClass)Volatile.Read(ref _mode);

        /// <summary>The session was established over UDP: stream connections must attach to this session ID.</summary>
        public void SetSession(uint sessionId, string connectionKey)
        {
            lock (_lock)
            {
                if (_sessionId == 0)
                {
                    _sessionId = sessionId;
                    ConnectionKey = connectionKey;
                }
            }
            _sessionReady.Set();
        }

        public void Start()
        {
            var thread = new Thread(MaintenanceLoop, 256 * 1024) { IsBackground = true, Name = "MPRoam pool" };
            thread.Start();
        }

        /// <summary>Called on the relay's upstream thread only.</summary>
        public bool TrySendData(ReadOnlySpan<byte> liteNetPacket)
        {
            StreamRouteConnection[] ready = _ready;
            int count = ready.Length;
            if (count == 0)
                return false;
            if (liteNetPacket.Length > MPRoamProtocol.MaxLiteNetPacket)
                return true; // MTU guard: see MPRoamProtocol.MaxLiteNetPacket. Dropped on purpose.

            if (StreamRouteScheduler.TrySend(ready, liteNetPacket, ref _rrIndex, ref _burstLeft, Burst))
                return true;
            Interlocked.Increment(ref _queueFullDrops);
            return false;
        }

        public void SetMode(MPRoamRouteClass mode)
        {
            Volatile.Write(ref _mode, (int)mode);
            foreach (StreamRouteConnection connection in _ready)
                connection.TrySendControl(MPRoamControlKind.Mode, (long)mode);
        }

        private void MaintenanceLoop()
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    Maintain();
                }
                catch (Exception ex)
                {
                    Logger.Log($"[MPRoam] Pool maintenance error: {ex.Message}");
                }
                Thread.Sleep(100);
            }
        }

        private void Maintain()
        {
            long now = Stopwatch.GetTimestamp();
            long pingTicks = MsToTicks(MPRoamProtocol.PingIntervalMs);
            long deadTicks = MsToTicks(MPRoamProtocol.DeadAfterMs);
            bool readyChanged = false;

            lock (_lock)
            {
                foreach (Slot slot in _slots)
                {
                    StreamRouteConnection? current = slot.Current;
                    if (current != null && current.IsClosed)
                    {
                        slot.Current = current = null;
                        readyChanged = true;
                    }
                    if (slot.Pending != null && slot.Pending.IsClosed)
                        slot.Pending = null;

                    if (current != null)
                    {
                        if (now - Volatile.Read(ref current.LastReceiveTimestamp) > deadTicks)
                        {
                            current.Close($"nothing received for {MPRoamProtocol.DeadAfterMs} ms");
                            slot.Current = current = null;
                            readyChanged = true;
                        }
                        else if (now - current.LastPingTimestamp >= pingTicks)
                        {
                            current.LastPingTimestamp = now;
                            current.TrySendControl(MPRoamControlKind.Ping, now);
                        }
                    }

                    // A replacement takes over only once a Ping/Pong went through it (its framing works end to end, not
                    // just the handshake); until then the old connection keeps carrying everything. A replacement that
                    // never answers is dropped and tried again later.
                    if (slot.Pending is { IsClosed: false } unanswered && slot.PendingReady && unanswered.RttMs <= 0)
                    {
                        if (now - unanswered.OpenedTimestamp > deadTicks)
                        {
                            unanswered.Close($"replacement never answered a ping in {MPRoamProtocol.DeadAfterMs} ms");
                            slot.Pending = null;
                            slot.PendingReady = false;
                            if (current != null)
                                current.ReplaceAtTimestamp = now + MsToTicks(30000);
                        }
                        else if (now - unanswered.LastPingTimestamp >= pingTicks)
                        {
                            unanswered.LastPingTimestamp = now;
                            unanswered.TrySendControl(MPRoamControlKind.Ping, now);
                        }
                    }
                    if (slot.Pending is { IsClosed: false } pending && slot.PendingReady && pending.RttMs > 0)
                    {
                        if (current != null)
                        {
                            current.BeginDrain();
                            _draining.Add(current);
                            if (DebugLog)
                                Logger.Log($"[MPRoam] Rotated conn {current.Id} -> {pending.Id} ({_endpoints[slot.EndpointIndex]}).");
                        }
                        slot.Current = current = pending;
                        slot.Pending = null;
                        slot.PendingReady = false;
                        readyChanged = true;
                    }

                    bool wantsReplacement = current != null && current.ReplaceAtTimestamp != 0 && now >= current.ReplaceAtTimestamp;
                    if ((current == null || wantsReplacement) && slot.Pending == null && !slot.Connecting)
                    {
                        EndpointState endpointState = _endpointStates[slot.EndpointIndex];
                        if (now >= endpointState.NextAttemptTimestamp)
                            BeginConnect(slot);
                    }
                }

                for (int i = _draining.Count - 1; i >= 0; i--)
                {
                    StreamRouteConnection draining = _draining[i];
                    // Close once the server's in-flight data has arrived: it stops scheduling here when the Drain
                    // reaches it, so the connection goes quiet about one RTT plus its queue after the Drain.
                    long sinceDrain = now - draining.DrainStartedTimestamp;
                    long sinceData = now - Volatile.Read(ref draining.LastDataTimestamp);
                    double rtt = draining.RttMs;
                    bool settled = sinceDrain > MsToTicks((long)Math.Max(DrainMinMs, 4 * rtt)) &&
                                   sinceData > MsToTicks((long)Math.Max(DrainQuietMs, 2 * rtt));
                    if (draining.IsClosed || settled || sinceDrain > MsToTicks(DrainMaxMs))
                    {
                        if (DebugLog && !draining.IsClosed)
                            Logger.Log($"[MPRoam] Closing drained conn {draining.Id} after {sinceDrain * 1000 / Stopwatch.Frequency} ms ({(settled ? "quiet" : "timeout")}).");
                        draining.Close("rotated");
                        _draining.RemoveAt(i);
                    }
                    else if (now - draining.LastPingTimestamp >= pingTicks)
                    {
                        draining.LastPingTimestamp = now;
                        draining.TrySendControl(MPRoamControlKind.Ping, now);
                    }
                }

                if (readyChanged)
                    RebuildReady();
            }
        }

        private void RebuildReady()
        {
            _ready = _slots.Select(s => s.Current).OfType<StreamRouteConnection>().Where(c => !c.IsClosed && !c.IsDraining).ToArray();
        }

        private void BeginConnect(Slot slot)
        {
            slot.Connecting = true;
            int endpointIndex = slot.EndpointIndex;
            MPRoamEndpoint endpoint = _endpoints[endpointIndex];
            int id = Interlocked.Increment(ref _nextConnectionId);
            var thread = new Thread(() => Connect(slot, endpoint, endpointIndex, id), 256 * 1024)
            {
                IsBackground = true,
                Name = $"MPRoam connect {id}"
            };
            thread.Start();
        }

        private void Connect(Slot slot, MPRoamEndpoint endpoint, int endpointIndex, int id)
        {
            StreamRouteChannel? channel = null;
            StreamRouteConnection? connection = null;
            try
            {
                var sw = Stopwatch.StartNew();
                channel = StreamRouteChannel.Open(endpoint, _options.ConnectTimeoutMs);

                // Hello / HelloAck bind the connection to the session.
                channel.WriteFrame(_helloFactory());

                byte[] frame = new byte[MPRoamProtocol.MaxFrameLength];
                int ackLength = channel.ReadFrame(frame);
                if (ackLength < 0)
                    throw new System.IO.IOException("closed before the HelloAck");
                if (!_verifyAck(frame.AsSpan(0, ackLength), out uint sessionId, out string connectionKey))
                    throw new System.IO.IOException("invalid HelloAck (wrong seed?)");

                lock (_lock)
                {
                    if (_sessionId == 0)
                    {
                        _sessionId = sessionId;
                        ConnectionKey = connectionKey;
                    }
                    else if (_sessionId != sessionId)
                    {
                        throw new System.IO.IOException($"server attached it to session 0x{sessionId:X8}, expected 0x{_sessionId:X8}");
                    }
                }

                channel.ClearReadTimeout();
                connection = new StreamRouteConnection(id, endpoint.ToString(), channel, _typeMask,
                    _onData, OnConnectionClosed);
                channel = null;
                if (_options.RotateMaxSeconds > 0)
                {
                    int min = Math.Clamp(_options.RotateMinSeconds, 1, _options.RotateMaxSeconds);
                    double lifetimeMs = (min + Random.Shared.NextDouble() * (_options.RotateMaxSeconds - min)) * 1000;
                    connection.ReplaceAtTimestamp = connection.OpenedTimestamp + MsToTicks((long)lifetimeMs);
                }
                connection.Start();
                connection.LastPingTimestamp = Stopwatch.GetTimestamp();
                connection.TrySendControl(MPRoamControlKind.Ping, connection.LastPingTimestamp);
                connection.TrySendControl(MPRoamControlKind.Mode, Volatile.Read(ref _mode));

                Logger.Log($"[MPRoam] Stream route {id} up via {endpoint} in {sw.ElapsedMilliseconds} ms (session 0x{sessionId:X8}).");

                lock (_lock)
                {
                    _endpointStates[endpointIndex].Failures = 0;
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        connection.Close("pool disposed");
                    }
                    else if (slot.Current == null || slot.Current.IsClosed)
                    {
                        slot.Current = connection;
                        RebuildReady();
                    }
                    else
                    {
                        // Rotation: the maintenance loop swaps it in and drains the old one.
                        slot.Pending = connection;
                        slot.PendingReady = true;
                    }
                    slot.Connecting = false;
                }
                _sessionReady.Set();
            }
            catch (Exception ex)
            {
                try { channel?.Dispose(); } catch { }
                try { connection?.Close("handshake failed"); } catch { }
                lock (_lock)
                {
                    EndpointState state = _endpointStates[endpointIndex];
                    state.Failures++;
                    double backoffMs = Math.Min(30000, 1000 * Math.Pow(2, Math.Min(state.Failures - 1, 5)));
                    backoffMs *= 0.8 + Random.Shared.NextDouble() * 0.4;
                    state.NextAttemptTimestamp = Stopwatch.GetTimestamp() + MsToTicks((long)backoffMs);
                    slot.Connecting = false;
                    if (state.Failures <= 3 || DebugLog)
                        Logger.Log($"[MPRoam] Stream route {id} via {endpoint} failed: {ex.Message} (retry in {backoffMs / 1000:0.0} s).");
                }
            }
        }

        private void OnConnectionClosed(StreamRouteConnection connection, string reason)
        {
            if (!connection.IsDraining && Volatile.Read(ref _disposed) == 0)
                Logger.Log($"[MPRoam] Stream route {connection.Id} via {connection.Description} closed: {reason}.");
            lock (_lock)
            {
                RebuildReady();
            }
        }

        /// <summary>
        /// Appends one row per stream connection: each slot's live connection, its replacement while it is being brought
        /// up, a dial in progress, then connections still draining after a rotation.
        /// </summary>
        public void CollectStats(List<LinkStat> into)
        {
            long now = Stopwatch.GetTimestamp();
            lock (_lock)
            {
                StreamRouteConnection[] ready = _ready;
                double bestRtt = StreamRouteProbe.BestRtt(ready);
                for (int i = 0; i < _slots.Length; i++)
                {
                    Slot slot = _slots[i];
                    MPRoamEndpoint endpoint = _endpoints[slot.EndpointIndex];
                    if (slot.Current is { } current)
                    {
                        string state = current.IsClosed ? "closed"
                            : current.Probe.IsStalled(now, bestRtt) ? "stall"
                            : Array.IndexOf(ready, current) < 0 ? "wait"
                            : current.RttMs > 0 ? $"{current.RttMs:0}ms" : "up";
                        into.Add(Row(current, endpoint, state, !current.IsClosed));
                    }
                    if (slot.Pending is { } pending)
                        into.Add(Row(pending, endpoint, slot.PendingReady ? "swap" : "hello", true));
                    else if (slot.Connecting)
                        into.Add(new LinkStat("d" + i, ShortKind(endpoint) + " …", "dial", 0, 0, true));
                    else if (slot.Current == null)
                        into.Add(new LinkStat("d" + i, ShortKind(endpoint) + " …", "retry", 0, 0, false));
                }
                foreach (StreamRouteConnection draining in _draining)
                {
                    if (!draining.IsClosed)
                        into.Add(Row(draining, null, "drain", false));
                }
            }

            LinkStat Row(StreamRouteConnection c, MPRoamEndpoint? endpoint, string state, bool active) =>
                new LinkStat("s" + c.Id, (endpoint != null ? ShortKind(endpoint) : ShortKind(c.Description)) + "#" + c.Id, state,
                    Interlocked.Read(ref c.BytesSent), Interlocked.Read(ref c.BytesReceived), active);
        }

        private static string ShortKind(MPRoamEndpoint endpoint) =>
            endpoint.Kind == MPRoamRouteKind.Tcp ? "tcp" : endpoint.Tls ? "wss" : "ws";

        private static string ShortKind(string description)
        {
            int colon = description.IndexOf("://", StringComparison.Ordinal);
            return colon > 0 ? description.Substring(0, colon) : "conn";
        }

        public string DescribeState()
        {
            StreamRouteConnection[] ready = _ready;
            return $"mode={Mode} ready={ready.Length}/{_slots.Length} fullDrops={Interlocked.Read(ref _queueFullDrops)} " +
                   string.Join(" ", ready.Select(c => $"[{c.Id} rtt={c.RttMs:0}ms hol={c.Probe.UnansweredMs(System.Diagnostics.Stopwatch.GetTimestamp()):0}ms q={c.QueuedBytes / 1024}KiB tx={c.BytesSent / 1024}KiB rx={c.BytesReceived / 1024}KiB]"));
        }

        private static long MsToTicks(long ms) => ms * Stopwatch.Frequency / 1000;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            lock (_lock)
            {
                foreach (Slot slot in _slots)
                {
                    slot.Current?.Close("pool disposed");
                    slot.Pending?.Close("pool disposed");
                }
                foreach (StreamRouteConnection draining in _draining)
                    draining.Close("pool disposed");
                _draining.Clear();
                _ready = Array.Empty<StreamRouteConnection>();
            }
        }

        private sealed class Slot
        {
            public Slot(int endpointIndex) => EndpointIndex = endpointIndex;
            public int EndpointIndex { get; }
            public StreamRouteConnection? Current;
            public StreamRouteConnection? Pending;
            public bool PendingReady;
            public bool Connecting;
        }

        private sealed class EndpointState
        {
            public int Failures;
            public long NextAttemptTimestamp;
        }
    }
}
