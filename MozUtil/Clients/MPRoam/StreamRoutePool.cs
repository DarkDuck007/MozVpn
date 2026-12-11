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
        /// <summary>TLS / WebSocket / Hello handshake timeout.</summary>
        public int HandshakeTimeoutMs { get; init; } = MPRoamProtocol.HelloTimeoutMs;
        /// <summary>TCP connect timeout per dial.</summary>
        public int ConnectTimeoutMs { get; init; } = MPRoamProtocol.ConnectTimeoutMs;
        /// <summary>Drain and replace connections far below the fair share of throughput (see MPRoamProtocol.SlowFraction).</summary>
        public bool ReplaceSlowConnections { get; init; } = true;
    }

    /// <summary>
    /// The client's stream routes: a fixed number of connection slots. The endpoints (route types, see
    /// <see cref="MPRoamRouteTypes"/>) form one rotation: every dial takes the next endpoint after the previous dial's,
    /// whether that one failed or connected, for the first connections, retries, lifetime rotations and too-slow
    /// replacements alike, so the slots end up spread over every way that works. An endpoint that failed is skipped
    /// while it backs off. Each slot keeps one connection up, replaces it make-before-break when it reaches its lifetime,
    /// pings it to find dead connections, and drains it when it carries far less than its share. Data is scheduled
    /// round-robin in short bursts over ready connections whose queues have room.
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
        /// <summary>Recently failed dials and retired connections, kept for the link table for <see cref="RecentRowMs"/>.</summary>
        private readonly List<(LinkStat Row, long Until)> _recent = new();
        private const int RecentRowMs = 10000;
        private const int MaxRecentRows = 12;
        private const int SlowSkipMs = 30000;
        private const int SlowSkipMaxMs = 300000;
        /// <summary>Next endpoint in the rotation.</summary>
        private int _routeCursor;
        private long _lastRateSample;
        private long _nextSlowEviction;
        /// <summary>Connections drained for carrying too little (see MPRoamProtocol.SlowFraction).</summary>
        private long _slowEvictions;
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
                .Select(_ => new Slot()).ToArray();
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
                            // The next try takes the next route type, so there is no need to wait long.
                            if (current != null)
                                current.ReplaceAtTimestamp = now + MsToTicks(5000);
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
                                Logger.Log($"[MPRoam] Rotated conn {current.Id} ({current.Description}) -> {pending.Id} ({pending.Description}).");
                        }
                        slot.Current = current = pending;
                        slot.Pending = null;
                        slot.PendingReady = false;
                        readyChanged = true;
                    }

                    bool wantsReplacement = current != null && current.ReplaceAtTimestamp != 0 && now >= current.ReplaceAtTimestamp;
                    if ((current == null || wantsReplacement) && slot.Pending == null && !slot.Connecting)
                    {
                        int route = PickRoute(now);
                        if (route >= 0)
                            BeginConnect(slot, route);
                    }
                }

                if (now - _lastRateSample >= MsToTicks(1000))
                {
                    _lastRateSample = now;
                    if (SampleRatesAndRetireSlow(now))
                        readyChanged = true;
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
                        draining.Close(draining.RetireReason ?? "rotated");
                        _draining.RemoveAt(i);
                    }
                    else if (now - draining.LastPingTimestamp >= pingTicks)
                    {
                        draining.LastPingTimestamp = now;
                        draining.TrySendControl(MPRoamControlKind.Ping, now);
                    }
                }

                for (int i = _recent.Count - 1; i >= 0; i--)
                {
                    if (now > _recent[i].Until)
                        _recent.RemoveAt(i);
                }

                if (readyChanged)
                    RebuildReady();
            }
        }

        /// <summary>
        /// The next endpoint in the rotation that is not backing off after a failure, advancing the cursor past it;
        /// -1 when every endpoint is backing off. Called under the lock.
        /// </summary>
        private int PickRoute(long now)
        {
            int count = _endpoints.Count;
            for (int i = 0; i < count; i++)
            {
                int index = _routeCursor;
                _routeCursor = (_routeCursor + 1) % count;
                if (now >= _endpointStates[index].NextAttemptTimestamp)
                    return index;
            }
            return -1;
        }

        /// <summary>
        /// Samples every slot's data counter and drains the one connection (at most one per
        /// <see cref="MPRoamProtocol.SlowEvictionSpacingMs"/>) that carried less than
        /// <see cref="MPRoamProtocol.SlowFraction"/> of the fair share over the window. Its slot then dials the next route
        /// type. A slow connection gets even less over time (the schedulers on both ends prefer connections with queue
        /// room and short head-of-line delay), so the share test separates it clearly. Called under the lock.
        /// </summary>
        private bool SampleRatesAndRetireSlow(long now)
        {
            long windowTicks = MsToTicks(MPRoamProtocol.SlowWindowSeconds * 1000L);
            double total = 0;
            int judged = 0;
            Slot? slowestSlot = null;
            double slowestRate = double.MaxValue;
            var rates = new List<(StreamRouteConnection Connection, double Rate)>();
            foreach (Slot slot in _slots)
            {
                StreamRouteConnection? connection = slot.Current;
                if (connection == null || connection.IsClosed || connection.IsDraining)
                    continue;
                connection.DataRate.Sample(now, Interlocked.Read(ref connection.DataBytes));
                if (!connection.DataRate.TryGetRate(windowTicks, out double rate))
                    continue;
                rates.Add((connection, rate));
                total += rate;
                judged++;
                if (rate < slowestRate)
                {
                    slowestRate = rate;
                    slowestSlot = slot;
                }
            }

            if (!_options.ReplaceSlowConnections || judged < 2 || slowestSlot?.Current == null)
                return false;
            double share = total / judged;
            if (share < MPRoamProtocol.SlowMinShareBytesPerSecond)
                return false;
            // A route type that keeps up again is forgiven its earlier too-slow verdicts.
            foreach (var (connection, rate) in rates)
            {
                if (rate >= share * MPRoamProtocol.SlowFraction && connection.RouteIndex >= 0)
                    _endpointStates[connection.RouteIndex].SlowStrikes = 0;
            }
            if (now < _nextSlowEviction || slowestRate >= share * MPRoamProtocol.SlowFraction)
                return false;

            StreamRouteConnection slow = slowestSlot.Current;
            _nextSlowEviction = now + MsToTicks(MPRoamProtocol.SlowEvictionSpacingMs);
            Interlocked.Increment(ref _slowEvictions);
            Logger.Log($"[MPRoam] Stream route {slow.Id} via {slow.Description} is too slow: {slowestRate / 1024:0.0} KiB/s " +
                       $"over {MPRoamProtocol.SlowWindowSeconds} s, fair share {share / 1024:0.0} KiB/s; replacing it with the next route type.");
            // The rotation would bring the same route type back on its next lap; skip it for a while (30 s, doubling
            // with each verdict in a row up to 5 min) so the slot goes to types that keep up.
            if (slow.RouteIndex >= 0)
            {
                EndpointState state = _endpointStates[slow.RouteIndex];
                state.SlowStrikes++;
                double skipMs = Math.Min(SlowSkipMaxMs, SlowSkipMs * Math.Pow(2, Math.Min(state.SlowStrikes - 1, 4)));
                state.NextAttemptTimestamp = Math.Max(state.NextAttemptTimestamp, now + MsToTicks((long)skipMs));
            }
            slow.RetireReason = "too slow";
            slow.BeginDrain();
            _draining.Add(slow);
            slowestSlot.Current = null;
            return true;
        }

        private void RebuildReady()
        {
            _ready = _slots.Select(s => s.Current).OfType<StreamRouteConnection>().Where(c => !c.IsClosed && !c.IsDraining).ToArray();
        }

        private void BeginConnect(Slot slot, int endpointIndex)
        {
            slot.Connecting = true;
            slot.ConnectingRoute = endpointIndex;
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
                channel = StreamRouteChannel.Open(endpoint, _options.HandshakeTimeoutMs, _options.ConnectTimeoutMs);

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
                    _onData, OnConnectionClosed) { RouteIndex = endpointIndex };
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
                    AddRecent(new LinkStat("f" + id, RouteLabel(endpoint) + "#" + id, "fail", 0, 0, false));
                    if (state.Failures <= 3 || DebugLog)
                        Logger.Log($"[MPRoam] Stream route {id} via {endpoint} failed: {ex.Message} (next route type; this one again in {backoffMs / 1000:0.0} s or later).");
                }
            }
        }

        private void OnConnectionClosed(StreamRouteConnection connection, string reason)
        {
            bool disposed = Volatile.Read(ref _disposed) != 0;
            if (!connection.IsDraining && !disposed)
                Logger.Log($"[MPRoam] Stream route {connection.Id} via {connection.Description} closed: {reason}.");
            lock (_lock)
            {
                // Rotations are routine; anything else (too slow, dead, reset) stays in the table for a while.
                if (!disposed && reason != "rotated")
                {
                    string state = connection.RetireReason ?? (reason.StartsWith("nothing received", StringComparison.Ordinal) ? "dead" : "closed");
                    AddRecent(new LinkStat("x" + connection.Id, Label(connection), state,
                        Interlocked.Read(ref connection.BytesSent), Interlocked.Read(ref connection.BytesReceived), false));
                }
                RebuildReady();
            }
        }

        /// <summary>Called under the lock.</summary>
        private void AddRecent(LinkStat row)
        {
            _recent.RemoveAll(r => r.Row.Key == row.Key);
            _recent.Add((row, Stopwatch.GetTimestamp() + MsToTicks(RecentRowMs)));
            if (_recent.Count > MaxRecentRows)
                _recent.RemoveAt(0);
        }

        /// <summary>
        /// Appends one row per stream connection: each slot's live connection, its replacement while it is being brought
        /// up, a dial in progress, then connections still draining (after a rotation, or "slow" when retired for being
        /// too slow), then recently failed dials and closed connections with the reason ("too slow", "dead", ...).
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
                    if (slot.Current is { } current)
                    {
                        string state = current.IsClosed ? "closed"
                            : current.Probe.IsStalled(now, bestRtt) ? "stall"
                            : Array.IndexOf(ready, current) < 0 ? "wait"
                            : current.RttMs > 0 ? $"{current.RttMs:0}ms" : "up";
                        into.Add(Row(current, state, !current.IsClosed));
                    }
                    if (slot.Pending is { } pending)
                        into.Add(Row(pending, slot.PendingReady ? "swap" : "hello", true));
                    else if (slot.Connecting)
                        into.Add(new LinkStat("d" + i, RouteLabel(_endpoints[slot.ConnectingRoute]) + " …", "dial", 0, 0, true));
                    else if (slot.Current == null)
                        into.Add(new LinkStat("d" + i, "…", "retry", 0, 0, false));
                }
                foreach (StreamRouteConnection draining in _draining)
                {
                    if (!draining.IsClosed)
                        into.Add(Row(draining, draining.RetireReason != null ? "slow" : "drain", false));
                }
                for (int i = _recent.Count - 1; i >= 0; i--)
                    into.Add(_recent[i].Row);
            }

            LinkStat Row(StreamRouteConnection c, string state, bool active) =>
                new LinkStat("s" + c.Id, Label(c), state,
                    Interlocked.Read(ref c.BytesSent), Interlocked.Read(ref c.BytesReceived), active);
        }

        private string Label(StreamRouteConnection c) =>
            (c.RouteIndex >= 0 && c.RouteIndex < _endpoints.Count ? RouteLabel(_endpoints[c.RouteIndex]) : ShortKind(c.Description)) + "#" + c.Id;

        /// <summary>"wss:443", "tcp:993".</summary>
        private static string RouteLabel(MPRoamEndpoint endpoint) =>
            (endpoint.Kind == MPRoamRouteKind.Tcp ? "tcp" : endpoint.Tls ? "wss" : "ws") + ":" + endpoint.Port;

        private static string ShortKind(string description)
        {
            int colon = description.IndexOf("://", StringComparison.Ordinal);
            return colon > 0 ? description.Substring(0, colon) : "conn";
        }

        public string DescribeState()
        {
            StreamRouteConnection[] ready = _ready;
            return $"mode={Mode} ready={ready.Length}/{_slots.Length} fullDrops={Interlocked.Read(ref _queueFullDrops)} slowEvictions={Interlocked.Read(ref _slowEvictions)} " +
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
            public StreamRouteConnection? Current;
            /// <summary>Endpoint of the dial in progress (valid while <see cref="Connecting"/>).</summary>
            public int ConnectingRoute;
            public StreamRouteConnection? Pending;
            public bool PendingReady;
            public bool Connecting;
        }

        private sealed class EndpointState
        {
            public int Failures;
            /// <summary>Too-slow verdicts in a row on this route type (reset when one of its connections keeps up).</summary>
            public int SlowStrikes;
            public long NextAttemptTimestamp;
        }
    }
}
