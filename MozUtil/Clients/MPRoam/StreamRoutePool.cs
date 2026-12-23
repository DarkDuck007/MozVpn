using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using MozUtil.NatUtils;
using MozUtil.Net;
using MozUtil.Types;

namespace MozUtil.Clients.MPRoam
{
    public sealed class StreamRoutePoolOptions
    {
        /// <summary>
        /// Connections per interface (or in total without <see cref="Paths"/>). Per interface, because networks often limit
        /// a single connection: one Wi-Fi gave 30-70 Mbit/s each and 340 Mbit/s over eight.
        /// Half of them carry upstream data only, the other half downstream data only; a direction that they limit gets
        /// more (<see cref="StreamRouteGrowth"/>). A single connection carries both.
        /// </summary>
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
        /// <summary>The interfaces to spread the connections over; null = the system's routing.</summary>
        public NetworkPathSet? Paths { get; init; }
    }

    /// <summary>
    /// The client's stream routes: a number of connection slots, every other one for upstream data and the rest for
    /// downstream data (<see cref="MPRoamDirection"/>; with older servers all of them carry both). The endpoints (route types, see
    /// <see cref="MPRoamRouteTypes"/>) form one rotation: every dial takes the next endpoint after the previous dial's,
    /// whether that one failed or connected, for the first connections, retries, lifetime rotations and too-slow
    /// replacements alike, so the slots end up spread over every way that works. An endpoint that failed is skipped
    /// while it backs off. Each slot keeps one connection up, replaces it make-before-break when it reaches its lifetime,
    /// pings it to find dead connections, and drains it when it carries far less than its share. Data is scheduled
    /// on the ready connection where it should arrive first (<see cref="StreamRouteScheduler"/>).
    /// With several network interfaces (<see cref="StreamRoutePoolOptions.Paths"/>) the slots are spread evenly over them
    /// and each interface has its own rotation, back-off and too-slow judgement, since what works or is fast on one says
    /// nothing about another. See Planning/MultiInterface.
    /// Endpoints can be for one direction only (<see cref="MPRoamEndpoint.Direction"/>: a server with one address for each way).
    /// Each direction then rotates through its own.
    /// </summary>
    public sealed class StreamRoutePool : IDisposable
    {
        /// <summary>A draining connection is closed once no data has arrived on it for this long (or 2 RTTs)...</summary>
        private const int DrainQuietMs = 500;
        /// <summary>...but not before this long after the Drain (or 4 RTTs), and at the latest after <see cref="DrainMaxMs"/>.</summary>
        private const int DrainMinMs = 1000;
        private const int DrainMaxMs = 15000;

        private readonly IReadOnlyList<MPRoamEndpoint> _endpoints;
        private readonly bool _splitEndpoints;
        private readonly StreamRoutePoolOptions _options;
        private readonly byte _typeMask;
        private readonly Func<MPRoamDirection, byte[]> _helloFactory;
        private readonly HelloAckVerifier _verifyAck;
        private readonly DataHandler _onData;
        private readonly Slot[] _slots;
        /// <summary>Connections per interface: how many there are of each direction. A pool of one has a single kind, Both.</summary>
        private readonly DirectionState[] _directions;
        /// <summary>With more interfaces than this they share the slots.</summary>
        private const int MaxFilledPaths = 3;
        /// <summary>Per interface (<see cref="NetworkPath.Key"/>, "" = system routed): its rotation and back-off state.</summary>
        private readonly Dictionary<string, PathState> _pathStates = new(StringComparer.Ordinal);
        private volatile NetworkPathSelection _selection = NetworkPathSelection.System;
        private volatile int _readyPathCount;
        private readonly List<StreamRouteConnection> _draining = new();
        /// <summary>Recently failed dials and retired connections, kept for the link table for <see cref="RecentRowMs"/>.</summary>
        private readonly List<(LinkStat Row, long Until)> _recent = new();
        private const int RecentRowMs = 10000;
        private const int MaxRecentRows = 12;
        private const int SlowSkipMs = 30000;
        private const int SlowSkipMaxMs = 300000;
        /// <summary>An interface with no working connection is left alone after this many failed dials in a row...</summary>
        private const int PathFailureLimit = 3;
        /// <summary>...for this long, doubling up to the maximum; then a single dial tests it.</summary>
        private const int PathBackoffMs = 5000;
        private const int PathBackoffMaxMs = 60000;
        /// <summary>A connection on an interface the user turned off may wait this long for its replacement.</summary>
        private const int MisplacedGraceMs = 10000;
        private long _lastRateSample;
        private bool _readyDirty;
        /// <summary>LiteNet bytes over all connections so far, and at the last <see cref="AdjustDirections"/>.</summary>
        private long _dataSent, _dataReceived, _lastDataSent, _lastDataReceived;
        /// <summary>The server's last Limited frame.</summary>
        private int _downLimitedPercent;
        private long _downLimitedTimestamp;
        private long _nextSlowEviction;
        /// <summary>Connections drained for carrying too little (see MPRoamProtocol.SlowFraction).</summary>
        private long _slowEvictions;
        private readonly object _lock = new();
        private volatile StreamRouteConnection[] _ready = Array.Empty<StreamRouteConnection>();
        private readonly ManualResetEventSlim _sessionReady = new(false);
        private int _nextConnectionId;
        /// <summary>Packets dropped because every ready connection's queue was full (LiteNet resends them).</summary>
        private long _queueFullDrops;
        private int _mode = (int)MPRoamRouteClass.Udp;
        private uint _sessionId;
        private int _disposed;
        private static readonly bool DebugLog = Environment.GetEnvironmentVariable("MOZ_ROAM_DEBUG") == "1";

        public delegate bool HelloAckVerifier(ReadOnlySpan<byte> frame, out uint sessionId, out string connectionKey);
        public delegate void DataHandler(ReadOnlySpan<byte> liteNetPacket);

        public StreamRoutePool(IReadOnlyList<MPRoamEndpoint> endpoints, StreamRoutePoolOptions options, byte typeMask,
            Func<MPRoamDirection, byte[]> helloFactory, HelloAckVerifier verifyAck, DataHandler onData)
        {
            if (endpoints.Count == 0)
                throw new ArgumentException("At least one stream route endpoint is required.", nameof(endpoints));
            _endpoints = endpoints;
            _options = options;
            _typeMask = typeMask;
            _helloFactory = helloFactory;
            _verifyAck = verifyAck;
            _onData = onData;
            _splitEndpoints = endpoints.Any(e => e.Direction != MPRoamDirection.Both);
            // One connection cannot use an address for each direction.
            int connections = Math.Clamp(options.ConnectionCount, _splitEndpoints ? 2 : 1, 64);
            _directions = connections == 1
                ? new[] { new DirectionState(MPRoamDirection.Both, 1, 1) }
                : new[]
                {
                    new DirectionState(MPRoamDirection.Up, (connections + 1) / 2, MPRoamProtocol.MaxConnectionsPerDirection),
                    new DirectionState(MPRoamDirection.Down, connections / 2, MPRoamProtocol.MaxConnectionsPerDirection)
                };
            _slots = Enumerable.Range(0, _directions.Sum(d => d.MaxCount) * (options.Paths == null ? 1 : MaxFilledPaths))
                .Select(_ => new Slot()).ToArray();
        }

        public uint SessionId => Volatile.Read(ref _sessionId);
        public string? ConnectionKey { get; private set; }
        /// <summary>Set once the first connection completed its Hello (the session exists on the server).</summary>
        public WaitHandle SessionReadyHandle => _sessionReady.WaitHandle;
        public bool IsSessionReady => _sessionReady.IsSet;
        public bool HasReadyConnection => _ready.Length > 0;
        public int ReadyConnectionCount => _ready.Length;
        /// <summary>How many different interfaces have a ready connection.</summary>
        public int ReadyPathCount => _readyPathCount;
        /// <summary>RTT difference in ms between the nearest and the farthest interface with a ready connection.</summary>
        public double PathRttSpreadMs
        {
            get
            {
                List<double> rtts = _ready.Where(c => c.Path != null && c.RttMs > 0)
                    .GroupBy(c => c.Path!.Name, c => c.RttMs).Select(g => g.Min()).ToList();
                return rtts.Count < 2 ? 0 : rtts.Max() - rtts.Min();
            }
        }
        /// <summary>Upstream data waiting for a connection with room, reported by <see cref="StreamRouteOutboundPath"/>.</summary>
        public StreamRouteDemand UpstreamDemand { get; } = new();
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

        /// <summary>See <see cref="StreamRouteConnection.InboundBacklog"/>. Set before the first connection is made.</summary>
        public Func<int>? InboundBacklog { get; set; }

        /// <summary>The ready connections, for <see cref="StreamRouteOutboundPath"/>.</summary>
        public IStreamRoute[] ReadyRoutes => _ready;

        /// <summary>Thread-safe. Called from the relay's upstream thread and from LiteNet directly.</summary>
        public bool TrySendData(ReadOnlySpan<byte> liteNetPacket) => TrySendData(liteNetPacket, out _);

        /// <param name="carrier">The connection that carries the packet; null if it was dropped.</param>
        public bool TrySendData(ReadOnlySpan<byte> liteNetPacket, out StreamRouteProbe? carrier)
        {
            carrier = null;
            StreamRouteConnection[] ready = _ready;
            int count = ready.Length;
            if (count == 0)
                return false;
            if (liteNetPacket.Length > MPRoamProtocol.MaxLiteNetPacket)
                return true; // MTU guard: see MPRoamProtocol.MaxLiteNetPacket. Dropped on purpose.

            if (StreamRouteScheduler.TrySend(ready, liteNetPacket, out carrier))
            {
                // The first words after a silence: a NAT may have forgotten the connections meanwhile, also the one the answer takes.
                if (_standby && Stopwatch.GetTimestamp() - Volatile.Read(ref _pingedAll) > MsToTicks(10_000))
                    PingAll();
                Interlocked.Add(ref _dataSent, liteNetPacket.Length);
                return true;
            }
            Interlocked.Increment(ref _queueFullDrops);
            return false;
        }

        public void SetMode(MPRoamRouteClass mode)
        {
            Volatile.Write(ref _mode, (int)mode);
            foreach (StreamRouteConnection connection in _ready)
                connection.TrySendControl(MPRoamControlKind.Mode, (long)mode);
        }

        /// <summary>Set before Start: how closely the connections are looked after.</summary>
        public ConnectionActivity Activity { get; set; } = new ConnectionActivity();

        private void MaintenanceLoop()
        {
            using ConnectionActivity.Waiter pause = Activity.CreateWaiter();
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
                pause.Wait(100, IdleMaintenanceMs);
            }
        }

        private void Maintain()
        {
            long now = Stopwatch.GetTimestamp();
            bool idle = Activity.IsIdle;
            _standby = Activity.Standby.IsOn;
            long newPingTicks = MsToTicks(idle ? MPRoamProtocol.IdlePingIntervalMs : MPRoamProtocol.PingIntervalMs);
            // In standby they follow the server's pings (PingAll). An older server drops a connection that is silent for 10 s.
            long pingTicks = !_standby ? newPingTicks
                : Activity.Standby.KeepAlive is { IsDefault: false } agreed ? MsToTicks((agreed.PingSeconds + 10) * 1000L) : MsToTicks(6000);
            long deadTicks = MsToTicks(MPRoamProtocol.DeadAfterMs);
            // By the ping that got no answer, not by the silence: idle connections are pinged less often.
            long unansweredTicks = MsToTicks(_standby ? StandbyDeadAfterMs : MPRoamProtocol.DeadAfterMs - MPRoamProtocol.PingIntervalMs);
            bool readyChanged = false;
            // Read outside the lock: it may rescan the system's interfaces.
            NetworkPathSelection selection = _options.Paths?.Current ?? NetworkPathSelection.System;

            lock (_lock)
            {
                _selection = selection;
                if (RetireMisplaced(selection, now))
                    readyChanged = true;
                if (_wasIdle && !idle)
                    SpreadRotation(now);
                _wasIdle = idle;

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
                        if (Volatile.Read(ref current.FirstUnansweredPing) is var asked && asked != 0 && now - asked > unansweredTicks)
                        {
                            current.Close($"nothing received for {MPRoamProtocol.DeadAfterMs} ms", abort: true);
                            if (_standby)
                                Activity.Standby.NotePathDied();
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
                            unanswered.Close($"replacement never answered a ping in {MPRoamProtocol.DeadAfterMs} ms", abort: true);
                            slot.Pending = null;
                            slot.PendingReady = false;
                            // The next try takes the next route type, so there is no need to wait long.
                            if (current != null)
                                current.ReplaceAtTimestamp = now + MsToTicks(5000);
                        }
                        else if (now - unanswered.LastPingTimestamp >= newPingTicks)
                        {
                            unanswered.LastPingTimestamp = now;
                            unanswered.TrySendControl(MPRoamControlKind.Ping, now);
                        }
                    }
                    if (slot.Pending is { IsClosed: false } pending && slot.PendingReady && pending.RttMs > 0)
                    {
                        if (current != null && _standby && IsDoubtful(current, now))
                        {
                            current.Close("no answer, and its replacement works", abort: true); // what it carried is sent again
                            Activity.Standby.NotePathDied();
                        }
                        else if (current != null)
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

                    // Rotation is for connections that carry something; each one costs a handshake.
                    bool wantsReplacement = current != null && (current.MisplacedSinceTimestamp != 0 || (_standby && IsDoubtful(current, now)) ||
                        !idle && !_standby && current.ReplaceAtTimestamp != 0 && now >= current.ReplaceAtTimestamp);
                    if ((current == null || wantsReplacement) && slot.Pending == null && !slot.Connecting &&
                        PickDial(slot, now, out NetworkPath? path, out int route))
                        BeginConnect(slot, path, route);
                }
                Rebalance(now);
                TrimExcess();

                if (now - _lastRateSample >= MsToTicks(1000))
                {
                    AdjustDirections(now, (now - _lastRateSample) / (double)Stopwatch.Frequency);
                    _lastRateSample = now;
                    if (SampleRatesAndRetireSlow(now))
                        readyChanged = true;
                }

                for (int i = _draining.Count - 1; i >= 0; i--)
                {
                    StreamRouteConnection draining = _draining[i];
                    // Close once the server's in-flight data has arrived: it stops scheduling here when the Drain
                    // reaches it, so the connection goes quiet about one RTT plus its queue after the Drain. Our own data
                    // must have arrived too; on an upstream connection there is nothing else to go by.
                    long sinceDrain = now - draining.DrainStartedTimestamp;
                    long sinceData = now - Volatile.Read(ref draining.LastDataTimestamp);
                    double rtt = draining.RttMs;
                    bool settled = sinceDrain > MsToTicks((long)Math.Max(DrainMinMs, 4 * rtt)) &&
                                   sinceData > MsToTicks((long)Math.Max(DrainQuietMs, 2 * rtt)) &&
                                   draining.Probe.InFlightBytes == 0;
                    if (draining.IsClosed || settled || sinceDrain > MsToTicks(DrainMaxMs))
                    {
                        if (DebugLog && !draining.IsClosed)
                            Logger.Log($"[MPRoam] Closing drained conn {draining.Id} after {sinceDrain * 1000 / Stopwatch.Frequency} ms ({(settled ? "quiet" : "timeout")}).");
                        draining.Close(draining.RetireReason ?? "rotated");
                        _draining.RemoveAt(i);
                    }
                    else if (now - draining.LastPingTimestamp >= newPingTicks)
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

                if (readyChanged || _readyDirty)
                    RebuildReady();
                _readyDirty = false;
            }
        }

        /// <summary>
        /// The connections a direction should have per interface. In standby one for each is enough, and more would each have
        /// to be kept alive.
        /// </summary>
        private int TargetOf(DirectionState direction) => _standby ? 1 : direction.Growth.Target;
        private volatile bool _standby;
        /// <summary>A mobile radio takes a while to come out of its rest.</summary>
        private const int StandbyDeadAfterMs = 8000;
        /// <summary>By then a second connection is worth trying beside it: somebody is waiting for the first one.</summary>
        private const int StandbyDoubtfulAfterMs = 2500;

        private static bool IsDoubtful(StreamRouteConnection connection, long now) =>
            Volatile.Read(ref connection.FirstUnansweredPing) is var asked && asked != 0 && now - asked > MsToTicks(StandbyDoubtfulAfterMs);

        private long _pingedAll;

        /// <summary>
        /// Pings every connection. In standby it follows the server's ping, so that the phone wakes up once for everything; its own
        /// timers do not run while it sleeps.
        /// </summary>
        public void PingAll()
        {
            long now = Stopwatch.GetTimestamp();
            Volatile.Write(ref _pingedAll, now);
            foreach (StreamRouteConnection connection in _ready)
            {
                connection.LastPingTimestamp = now;
                connection.TrySendControl(MPRoamControlKind.Ping, now);
            }
        }

        /// <summary>Called for every packet of the session, over whichever route.</summary>
        public void NoteReceived(ReadOnlySpan<byte> liteNetPacket)
        {
            const int LiteNetPing = 3; // its PacketProperty, in the low 5 bits
            if (Activity.Standby.IsOn && liteNetPacket.Length > 0 && (liteNetPacket[0] & 0x1F) == LiteNetPing)
                PingAll();
        }

        private const int IdleMaintenanceMs = 1000;
        private bool _wasIdle;

        /// <summary>After an idle time many connections are due for replacement: not all at the moment they are needed.</summary>
        private void SpreadRotation(long now)
        {
            long delay = MsToTicks(5000);
            foreach (Slot slot in _slots)
            {
                if (slot.Current is not { } current || current.ReplaceAtTimestamp == 0 || current.ReplaceAtTimestamp > now + delay)
                    continue;
                current.ReplaceAtTimestamp = now + delay;
                delay += MsToTicks(2000 + Random.Shared.Next(2000));
            }
        }

        /// <summary>
        /// Deals with connections whose interface is gone or no longer allowed. Gone: closed at once (nothing can arrive any
        /// more), unless there is no other interface, where the connection may still survive a short interruption. Turned
        /// off: replaced make-before-break through another interface. Called under the lock.
        /// </summary>
        private bool RetireMisplaced(NetworkPathSelection selection, long now)
        {
            NetworkPathSet? paths = _options.Paths;
            if (paths == null)
                return false;
            bool changed = false;
            foreach (Slot slot in _slots)
            {
                if (Check(slot.Pending))
                {
                    slot.Pending = null;
                    slot.PendingReady = false;
                }
                if (Check(slot.Current))
                {
                    slot.Current = null;
                    changed = true;
                }
            }
            return changed;

            bool Check(StreamRouteConnection? connection)
            {
                if (connection == null || connection.IsClosed)
                    return false;
                if (selection.IsBlocked)
                {
                    connection.Close("interface turned off");
                    return true;
                }
                if (selection.IsSystemRouted || selection.Contains(connection.Path))
                {
                    connection.MisplacedSinceTimestamp = 0;
                    return false;
                }
                if (connection.Path != null && !paths.IsPresent(connection.Path))
                {
                    connection.Close("interface gone", abort: true);
                    return true;
                }
                if (connection.MisplacedSinceTimestamp == 0)
                    connection.MisplacedSinceTimestamp = now;
                // A system-routed connection (no path) only moves onto an interface; it is not a forbidden one.
                if (connection.Path == null || now - connection.MisplacedSinceTimestamp < MsToTicks(MisplacedGraceMs))
                    return false;
                connection.Close("interface turned off");
                return true;
            }
        }

        private PathState StateOf(string pathKey)
        {
            if (!_pathStates.TryGetValue(pathKey, out PathState? state))
                _pathStates[pathKey] = state = new PathState(_endpoints.Count);
            return state;
        }

        /// <summary>The interface a slot is on, or will be on once the dial or replacement in progress completes; null = none.</summary>
        private static string? FuturePathKey(Slot slot) =>
            slot.Connecting ? slot.ConnectingPath?.Key ?? string.Empty
            : slot.Pending != null ? slot.Pending.PathKey
            : slot.Current is { MisplacedSinceTimestamp: 0 } ? slot.Current.PathKey
            : null;

        private int CountSlotsOn(string pathKey, Slot? except = null, DirectionState? direction = null) =>
            _slots.Count(s => !ReferenceEquals(s, except) && (direction == null || s.Direction == direction) && FuturePathKey(s) == pathKey);

        /// <summary>
        /// Which direction an interface needs next: the one furthest below its number, and in turns when they are equally
        /// far, so that the connections alternate. One without an endpoint to dial now is passed over: its address may be
        /// blocked, and the other direction must not wait for it. Null when there is nothing to dial.
        /// </summary>
        private DirectionState? NeededDirection(string pathKey, Slot except, long now)
        {
            DirectionState? last = StateOf(pathKey).LastDirection;
            return _directions.Where(d => HasRoute(pathKey, d, now)).Select(d => (Direction: d, Share: CountSlotsOn(pathKey, except, d) / (double)TargetOf(d)))
                .Where(x => x.Share < 1)
                .OrderBy(x => x.Share).ThenBy(x => x.Direction == last)
                .Select(x => x.Direction).FirstOrDefault();
        }

        private bool HasRoute(string pathKey, DirectionState direction, long now)
        {
            EndpointState[] states = StateOf(pathKey).Endpoints;
            for (int i = 0; i < states.Length; i++)
                if (_endpoints[i].Serves(direction.Direction) && now >= states[i].NextAttemptTimestamp)
                    return true;
            return false;
        }

        /// <summary>
        /// Whether a dial may go through this interface now. One that failed several times in a row with nothing working on
        /// it backs off as a whole and is then tested by one dial at a time, so a Wi-Fi without internet does not keep
        /// slots busy that the other interface could use.
        /// </summary>
        private bool CanDial(string pathKey, long now)
        {
            PathState state = StateOf(pathKey);
            if (_selection.Paths.Count > 1 && state.Failures >= PathFailureLimit &&
                (now < state.NextAttemptTimestamp || _slots.Any(s => s.Connecting && s.ConnectingPath?.Key == pathKey)))
                return false;
            return state.Endpoints.Any(e => now >= e.NextAttemptTimestamp);
        }

        /// <summary>
        /// Picks the interface with the fewest slots and the next endpoint of its rotation that is not backing off, and
        /// advances that rotation. False when nothing can be dialled now. Called under the lock.
        /// </summary>
        private bool PickDial(Slot slot, long now, out NetworkPath? path, out int route)
        {
            // A replacement keeps the direction of the connection it replaces.
            DirectionState? keep = slot.Current != null ? slot.Direction : null;
            bool HasPlace(string pathKey) =>
                keep != null ? CountSlotsOn(pathKey, slot, keep) < TargetOf(keep) && HasRoute(pathKey, keep, now) : NeededDirection(pathKey, slot, now) != null;
            path = null;
            route = -1;
            NetworkPathSelection selection = _selection;
            if (selection.IsBlocked)
                return false;
            if (selection.Paths.Count > 0)
            {
                path = selection.Paths.Where(p => CanDial(p.Key, now) && HasPlace(p.Key)).OrderBy(p => CountSlotsOn(p.Key, slot)).FirstOrDefault();
                if (path == null)
                    return false;
            }
            else if (!HasPlace(string.Empty))
            {
                return false;
            }
            string key = path?.Key ?? string.Empty;
            DirectionState direction = keep ?? NeededDirection(key, slot, now)!;
            route = NextRoute(StateOf(key), direction, now);
            if (route < 0)
                return false;
            slot.Direction = direction;
            StateOf(key).LastDirection = direction;
            return true;
        }

        private int NextRoute(PathState state, DirectionState direction, long now)
        {
            int count = _endpoints.Count;
            // With a shared cursor, directions that take turns could keep skipping the same endpoints of the other.
            ref int cursor = ref state.Cursors[_splitEndpoints ? (int)direction.Direction : 0];
            for (int i = 0; i < count; i++)
            {
                int index = cursor;
                cursor = (cursor + 1) % count;
                if (_endpoints[index].Serves(direction.Direction) && now >= state.Endpoints[index].NextAttemptTimestamp)
                    return index;
            }
            return -1;
        }

        /// <summary>
        /// Moves one slot make-before-break from the interface with the most to the one with the fewest when they differ by
        /// two or more: how an interface that appeared, or works again, gets its share. Called under the lock.
        /// </summary>
        private void Rebalance(long now)
        {
            IReadOnlyList<NetworkPath> paths = _selection.Paths;
            if (paths.Count < 2)
                return;
            NetworkPath? target = paths.Where(p => CanDial(p.Key, now)).OrderBy(p => CountSlotsOn(p.Key)).FirstOrDefault();
            NetworkPath crowded = paths.OrderByDescending(p => CountSlotsOn(p.Key)).First();
            if (target == null || CountSlotsOn(crowded.Key) - CountSlotsOn(target.Key) < 2)
                return;
            Slot? slot = _slots.Where(s => s.Current != null && s.Pending == null && !s.Connecting && s.Current.PathKey == crowded.Key &&
                    HasRoute(target.Key, s.Direction, now) &&
                    // With its other direction blocked, the target stays behind; more of this one would only be trimmed again.
                    CountSlotsOn(target.Key, null, s.Direction) < TargetOf(s.Direction))
                .OrderBy(s => CountSlotsOn(target.Key, null, s.Direction) - CountSlotsOn(crowded.Key, null, s.Direction))
                .ThenBy(s => s.Current!.OpenedTimestamp).FirstOrDefault();
            if (slot == null)
                return;
            int route = NextRoute(StateOf(target.Key), slot.Direction, now);
            if (route >= 0)
                BeginConnect(slot, target, route);
        }

        /// <summary>
        /// Drains connections above their direction's number, the newest first: those a trial added in vain. Called under
        /// the lock.
        /// </summary>
        private void TrimExcess()
        {
            foreach (DirectionState direction in _directions)
            {
                foreach (var group in _slots.Where(s => s.Direction == direction && FuturePathKey(s) != null).GroupBy(FuturePathKey).ToList())
                {
                    int excess = group.Count() - TargetOf(direction);
                    if (excess <= 0)
                        continue;
                    foreach (Slot slot in group.Where(s => s.Current is { IsClosed: false } && s.Pending == null && !s.Connecting)
                                 .OrderByDescending(s => s.Current!.OpenedTimestamp).Take(excess))
                    {
                        slot.Current!.BeginDrain();
                        _draining.Add(slot.Current);
                        slot.Current = null;
                        _readyDirty = true;
                    }
                }
            }
        }

        /// <summary>Once a second: gives a direction more connections, or takes them back. Called under the lock.</summary>
        private void AdjustDirections(long now, double seconds)
        {
            int upPercent = UpstreamDemand.TakePercent();
            long sent = Interlocked.Read(ref _dataSent), received = Interlocked.Read(ref _dataReceived);
            double up = (sent - _lastDataSent) / seconds, down = (received - _lastDataReceived) / seconds;
            (_lastDataSent, _lastDataReceived) = (sent, received);
            // With an older server every connection carries both, and nothing is known about its side.
            if (_directions.Length < 2 || !_ready.Any(c => c.DirectionConfirmed))
                return;
            int downPercent = now - Volatile.Read(ref _downLimitedTimestamp) < MsToTicks(1500) ? Volatile.Read(ref _downLimitedPercent) : 0;
            foreach (DirectionState direction in _directions)
            {
                bool isUp = direction.Direction == MPRoamDirection.Up;
                int previous = direction.Growth.Target;
                bool wasTrying = direction.Growth.IsTrying;
                bool open = _ready.Count(c => c.Direction == direction.Direction) >= 0.75 * previous * Math.Max(1, _readyPathCount);
                bool changed = direction.Growth.Update(now * 1000 / Stopwatch.Frequency, isUp ? up : down,
                    (isUp ? upPercent : downPercent) >= StreamRouteGrowth.LimitedPercent, open);
                if (changed)
                    Logger.Log($"[MPRoam] {direction.Direction} connections per interface {previous} -> {direction.Growth.Target}: {direction.Growth.Reason}.");
                else if (wasTrying && !direction.Growth.IsTrying && DebugLog)
                    Logger.Log($"[MPRoam] Keeping {previous} {direction.Direction} connections per interface ({direction.Growth.Reason}).");
            }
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
            var rates = new List<(Slot Slot, StreamRouteConnection Connection, double Rate)>();
            foreach (Slot slot in _slots)
            {
                StreamRouteConnection? connection = slot.Current;
                if (connection == null || connection.IsClosed || connection.IsDraining)
                    continue;
                connection.DataRate.Sample(now, Interlocked.Read(ref connection.DataBytes));
                if (connection.DataRate.TryGetRate(windowTicks, out double rate))
                    rates.Add((slot, connection, rate));
            }
            if (!_options.ReplaceSlowConnections)
                return false;

            // Judged against the other connections of the same interface and direction: next to fast Wi-Fi every cellular connection
            // would look too slow, and replacing it would not help.
            Slot? slowestSlot = null;
            double slowestRate = 0, slowestShare = 0, slowestFraction = MPRoamProtocol.SlowFraction;
            foreach (var group in rates.GroupBy(r => (r.Connection.PathKey, r.Connection.ActiveDirection, r.Connection.SendsData)))
            {
                if (group.Key.ActiveDirection != MPRoamDirection.Both &&
                    !_directions.Any(d => d.Direction == group.Key.ActiveDirection && d.Growth.MostlyLimited))
                    continue;
                var judged = group.ToList();
                double share = judged.Sum(r => r.Rate) / judged.Count;
                if (judged.Count < 2 || share < MPRoamProtocol.SlowMinShareBytesPerSecond)
                    continue;
                foreach (var (slot, connection, rate) in judged)
                {
                    double fraction = rate / share;
                    // A route type that keeps up again is forgiven its earlier too-slow verdicts.
                    if (fraction >= MPRoamProtocol.SlowFraction && connection.RouteIndex >= 0)
                        StateOf(connection.PathKey).Endpoints[connection.RouteIndex].SlowStrikes = 0;
                    if (fraction < slowestFraction)
                        (slowestSlot, slowestRate, slowestShare, slowestFraction) = (slot, rate, share, fraction);
                }
            }
            if (slowestSlot?.Current == null || now < _nextSlowEviction)
                return false;

            StreamRouteConnection slow = slowestSlot.Current;
            _nextSlowEviction = now + MsToTicks(MPRoamProtocol.SlowEvictionSpacingMs);
            Interlocked.Increment(ref _slowEvictions);
            Logger.Log($"[MPRoam] Stream route {slow.Id} via {slow.Description} is too slow: {slowestRate / 1024:0.0} KiB/s " +
                       $"over {MPRoamProtocol.SlowWindowSeconds} s, fair share {slowestShare / 1024:0.0} KiB/s; replacing it with the next route type.");
            // The rotation would bring the same route type back on its next lap; skip it for a while (30 s, doubling
            // with each verdict in a row up to 5 min) so the slot goes to types that keep up.
            if (slow.RouteIndex >= 0)
            {
                EndpointState state = StateOf(slow.PathKey).Endpoints[slow.RouteIndex];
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

        private void OnData(ReadOnlySpan<byte> liteNetPacket)
        {
            Interlocked.Add(ref _dataReceived, liteNetPacket.Length);
            NoteReceived(liteNetPacket);
            _onData(liteNetPacket);
        }

        /// <summary>On the connection's reader thread.</summary>
        private void OnControl(StreamRouteConnection connection, MPRoamControlKind kind, long value)
        {
            if (kind == MPRoamControlKind.Direction && connection.Direction != MPRoamDirection.Both && value == (long)connection.Direction)
            {
                connection.DirectionConfirmed = true;
                connection.SendsData = connection.Direction != MPRoamDirection.Down;
            }
            else if (kind == MPRoamControlKind.Limited)
            {
                Volatile.Write(ref _downLimitedPercent, (int)value);
                Volatile.Write(ref _downLimitedTimestamp, Stopwatch.GetTimestamp());
            }
        }

        private void RebuildReady()
        {
            _ready = _slots.Select(s => s.Current).OfType<StreamRouteConnection>().Where(c => !c.IsClosed && !c.IsDraining).ToArray();
            _readyPathCount = _ready.Where(c => c.Path != null).Select(c => c.Path!.Name).Distinct(StringComparer.Ordinal).Count();
        }

        private void BeginConnect(Slot slot, NetworkPath? path, int endpointIndex)
        {
            slot.Connecting = true;
            slot.ConnectingPath = path;
            bool bind = path != null && _selection.Bind;
            slot.ConnectingRoute = endpointIndex;
            MPRoamEndpoint endpoint = _endpoints[endpointIndex];
            MPRoamDirection direction = slot.Direction.Direction;
            int id = Interlocked.Increment(ref _nextConnectionId);
            var thread = new Thread(() => Connect(slot, path, bind, endpoint, endpointIndex, direction, id), 256 * 1024)
            {
                IsBackground = true,
                Name = $"MPRoam connect {id}"
            };
            thread.Start();
        }

        private void Connect(Slot slot, NetworkPath? path, bool bind, MPRoamEndpoint endpoint, int endpointIndex, MPRoamDirection direction, int id)
        {
            StreamRouteChannel? channel = null;
            StreamRouteConnection? connection = null;
            string via = endpoint + (bind ? " over " + path!.Name : string.Empty);
            try
            {
                var sw = Stopwatch.StartNew();
                channel = StreamRouteChannel.Open(endpoint, _options.HandshakeTimeoutMs, _options.ConnectTimeoutMs, bind ? path : null);

                // Hello / HelloAck bind the connection to the session.
                channel.WriteFrame(_helloFactory(direction));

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
                connection = new StreamRouteConnection(id, via, channel, _typeMask,
                    OnData, OnConnectionClosed, OnControl) { Direction = direction, RouteIndex = endpointIndex, Path = path, ShowPath = bind, InboundBacklog = InboundBacklog };
                // An address for downstream only gets no upstream data, whether or not the server knows directions.
                if (endpoint.Direction == MPRoamDirection.Down)
                    connection.SendsData = false;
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

                Logger.Log($"[MPRoam] Stream route {id} ({direction}) up via {via} in {sw.ElapsedMilliseconds} ms (session 0x{sessionId:X8}).");

                lock (_lock)
                {
                    PathState pathState = StateOf(path?.Key ?? string.Empty);
                    pathState.Failures = 0;
                    pathState.Endpoints[endpointIndex].Failures = 0;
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
                    string pathKey = path?.Key ?? string.Empty;
                    PathState pathState = StateOf(pathKey);
                    EndpointState state = pathState.Endpoints[endpointIndex];
                    state.Failures++;
                    // With a working connection on the interface it is the route type that failed, not the interface.
                    if (!_slots.Any(s => s.Current is { IsClosed: false } current && current.PathKey == pathKey) &&
                        ++pathState.Failures >= PathFailureLimit)
                    {
                        double pathMs = Math.Min(PathBackoffMaxMs, PathBackoffMs * Math.Pow(2, Math.Min(pathState.Failures - PathFailureLimit, 5)));
                        pathState.NextAttemptTimestamp = Stopwatch.GetTimestamp() + MsToTicks((long)pathMs);
                        if (pathState.Failures == PathFailureLimit && _selection.Paths.Count > 1)
                            Logger.Log($"[MPRoam] Nothing gets through {path?.Name}: using the other interfaces and testing it now and then.");
                    }
                    double backoffMs = Math.Min(30000, 1000 * Math.Pow(2, Math.Min(state.Failures - 1, 5)));
                    backoffMs *= 0.8 + Random.Shared.NextDouble() * 0.4;
                    state.NextAttemptTimestamp = Stopwatch.GetTimestamp() + MsToTicks((long)backoffMs);
                    slot.Connecting = false;
                    AddRecent(new LinkStat("f" + id, Arrow(direction) + PathPrefix(path, bind) + RouteLabel(endpoint) + "#" + id, "fail", 0, 0, false,
                        Details($"Failed: {ex.Message}", direction, endpoint, null, path)));
                    if (state.Failures <= 3 || DebugLog)
                        Logger.Log($"[MPRoam] Stream route {id} via {via} failed: {ex.Message} (next route type; this one again in {backoffMs / 1000:0.0} s or later).");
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
                        Interlocked.Read(ref connection.BytesSent), Interlocked.Read(ref connection.BytesReceived), false,
                        Details($"Closed: {reason}", connection)));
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
                int wanted = _directions.Sum(TargetOf) * Math.Max(1, _selection.Paths.Count);
                int used = _slots.Count(s => s.Current != null || s.Pending != null || s.Connecting);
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
                        into.Add(new LinkStat("d" + i, Arrow(slot.Direction.Direction) + PathPrefix(slot.ConnectingPath, _selection.Bind) + RouteLabel(_endpoints[slot.ConnectingRoute]) + " …", "dial", 0, 0, true,
                            Details("Connecting", slot.Direction.Direction, _endpoints[slot.ConnectingRoute], null, slot.ConnectingPath)));
                    else if (slot.Current == null && used++ < wanted)
                        into.Add(new LinkStat("d" + i, "…", "retry", 0, 0, false,
                            new[] { ("Status", "Waiting before the next attempt"), ("Direction", DirectionText(slot.Direction.Direction)) }));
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
                    Interlocked.Read(ref c.BytesSent), Interlocked.Read(ref c.BytesReceived), active, Details(StatusText(c, state), c));
        }

        private static string StatusText(StreamRouteConnection c, string state)
        {
            string text = state switch
            {
                "closed" => "Closed",
                "stall" => "Stalled: no answer for longer than usual",
                "wait" => "Connected, not in use yet",
                "swap" => "Connected, about to replace an older connection",
                "hello" => "Connecting",
                "slow" => $"Being closed ({c.RetireReason}), receiving the rest",
                "drain" => "Being replaced (rotation), receiving the rest",
                _ => "Connected"
            };
            return c.RttMs > 0 && !c.IsClosed ? $"{text}, {c.RttMs:0} ms round trip" : text;
        }

        private static string DirectionText(MPRoamDirection direction) =>
            direction switch { MPRoamDirection.Up => "Upload only", MPRoamDirection.Down => "Download only", _ => "Both ways" };

        private (string, string)[] Details(string status, StreamRouteConnection c)
        {
            MPRoamEndpoint? endpoint = c.RouteIndex >= 0 && c.RouteIndex < _endpoints.Count ? _endpoints[c.RouteIndex] : null;
            (string, string)[] details = Details(status, c.ActiveDirection, endpoint, c.RemoteEndPoint, c.Path);
            if (c.IsClosed)
                return details;
            TimeSpan age = TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - c.OpenedTimestamp) / (double)Stopwatch.Frequency);
            return details.Append(("Open for", age.TotalMinutes < 1 ? $"{age.Seconds} s" : $"{(int)age.TotalMinutes} min {age.Seconds} s")).ToArray();
        }

        /// <summary>The rows of the details card; <paramref name="remote"/> is the address actually reached, null while unknown.</summary>
        private static (string, string)[] Details(string status, MPRoamDirection direction, MPRoamEndpoint? endpoint,
            System.Net.IPEndPoint? remote, NetworkPath? path)
        {
            var details = new List<(string, string)> { ("Status", status), ("Direction", DirectionText(direction)) };
            if (remote != null)
                details.Add(("Server IP", LinkStat.DescribeEndPoint(remote)));
            if (endpoint != null)
                details.Add(("Route", endpoint.ToString()));
            details.Add(("Network", LinkStat.DescribeNetwork(path, remote?.AddressFamily ?? System.Net.Sockets.AddressFamily.InterNetwork)));
            return details.ToArray();
        }

        /// <summary>"wlan1 " in front of a link table label when connections are tied to interfaces.</summary>
        private static string PathPrefix(NetworkPath? path, bool show) => show && path != null ? path.Name + " " : string.Empty;

        /// <summary>Which way a connection carries data, in front of its link table label; nothing for both.</summary>
        private static string Arrow(MPRoamDirection direction) =>
            direction switch { MPRoamDirection.Up => "↑", MPRoamDirection.Down => "↓", _ => string.Empty };

        private string Label(StreamRouteConnection c) =>
            Arrow(c.ActiveDirection) + PathPrefix(c.Path, c.ShowPath) + (c.RouteIndex >= 0 && c.RouteIndex < _endpoints.Count ? RouteLabel(_endpoints[c.RouteIndex]) : ShortKind(c.Description)) + "#" + c.Id;

        /// <summary>"wss:443", "tcp:993"; "tcp:993 .236" when the directions have their own addresses.</summary>
        private static string RouteLabel(MPRoamEndpoint endpoint)
        {
            string label = (endpoint.Kind == MPRoamRouteKind.Tcp ? "tcp" : endpoint.Tls ? "wss" : "ws") + ":" + endpoint.Port;
            if (endpoint.Direction == MPRoamDirection.Both)
                return label;
            if (!System.Net.IPAddress.TryParse(endpoint.ConnectHost, out System.Net.IPAddress? ip))
                return label + " " + endpoint.ConnectHost.Split('.')[0];
            string address = ip.ToString(); // "2130706433" is an address too
            return label + " " + (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? address[address.LastIndexOf('.')..] : address);
        }

        private static string ShortKind(string description)
        {
            int colon = description.IndexOf("://", StringComparison.Ordinal);
            return colon > 0 ? description.Substring(0, colon) : "conn";
        }

        public string DescribeState()
        {
            StreamRouteConnection[] ready = _ready;
            return $"mode={Mode} ready={ready.Length} ({string.Join(", ", _directions.Select(d => $"{d.Direction} {d.Growth.Target}"))} per interface) fullDrops={Interlocked.Read(ref _queueFullDrops)} slowEvictions={Interlocked.Read(ref _slowEvictions)} " +
                   string.Join(" ", ready.Select(c => $"[{Arrow(c.ActiveDirection)}{PathPrefix(c.Path, c.ShowPath)}{c.Id} rtt={c.RttMs:0}ms hol={c.Probe.UnansweredMs(System.Diagnostics.Stopwatch.GetTimestamp()):0}ms q={c.QueuedBytes / 1024}KiB win={c.Probe.InFlightBytes / 1024}/{c.Probe.WindowBytes / 1024}KiB min={c.Probe.MinRttMs:0}ms bw={c.Probe.BytesPerSecond * 8 / 1e6:0}Mbit tx={c.BytesSent / 1024}KiB rx={c.BytesReceived / 1024}KiB]"));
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

        private sealed class DirectionState
        {
            public DirectionState(MPRoamDirection direction, int count, int maxCount)
            {
                Direction = direction;
                MaxCount = Math.Max(count, maxCount);
                Growth = new StreamRouteGrowth(count, MaxCount);
            }

            public readonly MPRoamDirection Direction;
            public readonly int MaxCount;
            public readonly StreamRouteGrowth Growth;
        }

        private sealed class Slot
        {
            /// <summary>What its connection is for; chosen when an empty slot dials.</summary>
            public DirectionState Direction = null!;
            public StreamRouteConnection? Current;
            /// <summary>Endpoint of the dial in progress (valid while <see cref="Connecting"/>).</summary>
            public int ConnectingRoute;
            /// <summary>Interface of the dial in progress (valid while <see cref="Connecting"/>).</summary>
            public NetworkPath? ConnectingPath;
            public StreamRouteConnection? Pending;
            public bool PendingReady;
            public bool Connecting;
        }

        private sealed class PathState
        {
            public PathState(int endpointCount) => Endpoints = Enumerable.Range(0, endpointCount).Select(_ => new EndpointState()).ToArray();

            public readonly EndpointState[] Endpoints;
            /// <summary>Next endpoint in this interface's rotation; per direction when the endpoints are.</summary>
            public readonly int[] Cursors = new int[3];
            /// <summary>What the last dial was for.</summary>
            public DirectionState? LastDirection;
            /// <summary>Failed dials in a row while nothing worked on this interface.</summary>
            public int Failures;
            public long NextAttemptTimestamp;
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
