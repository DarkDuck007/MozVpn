using System;
using System.Diagnostics;
using System.Threading;
using LiteNetLib;
using MozUtil.NatUtils;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>
    /// The sender's model of one stream route. Ping frames queued behind the data act as end-to-end acknowledgements: a
    /// Pong says that everything queued before its Ping has arrived, wherever it was buffered on the way (our queue, the
    /// kernel, nginx, the network). From that come the bytes in flight, the RTT and the delivery rate, and a window of
    /// about two bandwidth-delay products: enough for TCP to keep growing, small enough that a connection never hides
    /// seconds of data. Every MPRoam build answers Ping, so this needs no capability.
    /// A connection whose Ping stays unanswered much longer than expected is stalled (cold TCP after idle, waiting on
    /// TCP's retransmit timer) and gets no new packets until it answers; see <see cref="IsStalled"/>.
    /// </summary>
    public sealed class StreamRouteProbe : INetOutboundRoute
    {
        public const int MinWindowBytes = 32 * 1024;
        public const int MaxWindowBytes = 4 * 1024 * 1024;
        private const double StartupGain = 3.0;
        private const double SteadyGain = 2.0;
        /// <summary>RTTs below this are dominated by scheduling and Wi-Fi aggregation, not by the path.</summary>
        private const double MinModelRttMs = 15;
        private const int AggregationBytes = 48 * 1024;
        private const double AggregationMs = 8;
        /// <summary>
        /// Once measured, a slow route may go lower: eight connections with 64 KiB each put 150 ms of queue on a
        /// 27 Mbit/s cellular uplink.
        /// </summary>
        private const int MinMeasuredWindowBytes = 16 * 1024;
        private const int PingEveryBytesMin = 8 * 1024;
        private const int MaxOutstandingPings = 64;
        private const int RateSlots = 10;
        private const double RateSlotMs = 100;

        private struct PingRecord
        {
            public long Value;
            public long Sent;
            public long QueuedBytes;
            public long DeliveredBytes;
            public long DeliveredTime;
            public bool AppLimited;
        }

        private readonly object _lock = new();
        private readonly PingRecord[] _pings = new PingRecord[MaxOutstandingPings];
        private int _pingHead;
        private int _pingCount;

        private long _queuedBytes;
        private long _pingedBytes;
        private long _deliveredBytes;
        private long _deliveredTime = Stopwatch.GetTimestamp();
        private long _oldestPing;
        private double _rttMs;
        private double _minRttMs;
        private long _minRttStamp;
        private double _rate; // bytes per ms
        private readonly double[] _rates = new double[RateSlots];
        private int _rateSlot;
        private long _rateSlotStamp;
        private bool _startup = true;
        private double _fullRate;
        private int _fullRateRounds;
        private long _roundDelivered;
        private int _window = MinWindowBytes;

        /// <summary>Smoothed ping RTT in milliseconds (0 until the first pong).</summary>
        public double RttMs => Volatile.Read(ref _rttMs);
        public double MinRttMs => Volatile.Read(ref _minRttMs);
        /// <summary>Recent maximum delivery rate in bytes per second (0 until measured).</summary>
        public double BytesPerSecond => Volatile.Read(ref _rate) * 1000;
        public int WindowBytes => Volatile.Read(ref _window);
        public long InFlightBytes => Math.Max(0, Interlocked.Read(ref _queuedBytes) - Interlocked.Read(ref _deliveredBytes));
        public bool HasRoom => InFlightBytes < WindowBytes;
        /// <summary>All data queued so far; a packet queued by now has arrived once <see cref="HasDelivered"/> this.</summary>
        public long QueuedPosition => Interlocked.Read(ref _queuedBytes);
        public bool HasDelivered(long position) => Interlocked.Read(ref _deliveredBytes) >= position;
        /// <summary>The connection is gone, with everything not delivered yet.</summary>
        public bool IsClosed { get => _closed; set => _closed = value; }
        private volatile bool _closed;
        public bool IsStuck => UnansweredMs(Stopwatch.GetTimestamp()) >
                               Math.Max(MPRoamProtocol.StallFloorMs, Math.Max(MPRoamProtocol.StallRttFactor * MinRttMs, 2.5 * RttMs));

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        /// <summary>Counts data about to be queued on the route.</summary>
        public void OnDataQueued(int bytes)
        {
            if (Interlocked.Add(ref _queuedBytes, bytes) - bytes <= Interlocked.Read(ref _deliveredBytes))
            {
                // Restarting from idle: the delivery clock starts with this flight.
                lock (_lock)
                    _deliveredTime = Stopwatch.GetTimestamp();
            }
        }

        /// <summary>True when data is waiting for a Ping: the first after idle at once, then one per eighth of the window.</summary>
        public bool ShouldProbe()
        {
            long unpinged = Interlocked.Read(ref _queuedBytes) - Interlocked.Read(ref _pingedBytes);
            if (unpinged <= 0)
                return false;
            int outstanding = Volatile.Read(ref _pingCount);
            return outstanding == 0 ||
                   (outstanding < MaxOutstandingPings && unpinged >= Math.Max(PingEveryBytesMin, WindowBytes / 8));
        }

        public void OnPingSent(long now)
        {
            lock (_lock)
            {
                if (_pingCount == MaxOutstandingPings)
                    return; // its pong is ignored then
                long queued = Interlocked.Read(ref _queuedBytes);
                Interlocked.Exchange(ref _pingedBytes, queued);
                _pings[(_pingHead + _pingCount) % MaxOutstandingPings] = new PingRecord
                {
                    Value = now,
                    Sent = now,
                    QueuedBytes = queued,
                    DeliveredBytes = _deliveredBytes,
                    DeliveredTime = _deliveredTime,
                    AppLimited = queued - _deliveredBytes < _window / 2
                };
                if (_pingCount == 0)
                    Volatile.Write(ref _oldestPing, now);
                Volatile.Write(ref _pingCount, _pingCount + 1);
            }
        }

        /// <summary>Records a pong carrying the echoed ping timestamp; returns the RTT sample in ms (negative if invalid).</summary>
        public double OnPong(long echoed, long now)
        {
            lock (_lock)
            {
                int found = -1;
                for (int i = 0; i < _pingCount; i++)
                {
                    if (_pings[(_pingHead + i) % MaxOutstandingPings].Value == echoed)
                    {
                        found = i;
                        break;
                    }
                }
                if (found < 0)
                    return -1;
                PingRecord ping = _pings[(_pingHead + found) % MaxOutstandingPings];
                _pingHead = (_pingHead + found + 1) % MaxOutstandingPings;
                Volatile.Write(ref _pingCount, _pingCount - found - 1);
                Volatile.Write(ref _oldestPing, _pingCount == 0 ? 0 : _pings[_pingHead].Sent);

                double sample = Math.Max(0.01, Ms(now - ping.Sent));
                Volatile.Write(ref _rttMs, _rttMs <= 0 ? sample : _rttMs * 0.875 + sample * 0.125);
                // The minimum may creep up by 2% a second: a path that became longer is noticed, while the route's own
                // queue (which a windowed minimum would learn as the new RTT, doubling the window each time) is not.
                double min = _minRttMs <= 0 ? sample
                    : Math.Min(sample, _minRttMs * (1 + 0.02 * Math.Min(1, Ms(now - _minRttStamp) / 1000)));
                _minRttStamp = now;
                Volatile.Write(ref _minRttMs, min);

                if (ping.QueuedBytes > _deliveredBytes)
                {
                    Interlocked.Exchange(ref _deliveredBytes, ping.QueuedBytes);
                    _deliveredTime = now;
                }
                double interval = Math.Max(1, Ms(now - ping.DeliveredTime));
                double rate = (_deliveredBytes - ping.DeliveredBytes) / interval;
                if (!ping.AppLimited || rate > _rate)
                    AddRate(rate, now, Math.Max(RateSlotMs, min));
                if (ping.DeliveredBytes >= _roundDelivered)
                {
                    _roundDelivered = _deliveredBytes;
                    if (_startup && !ping.AppLimited)
                    {
                        if (_rate >= _fullRate * 1.25)
                            (_fullRate, _fullRateRounds) = (_rate, 0);
                        else if (++_fullRateRounds >= 3)
                            _startup = false;
                    }
                }
                double window = (_startup ? StartupGain : SteadyGain) * _rate * Math.Max(min, MinModelRttMs) +
                                4096 + Math.Min(AggregationBytes, AggregationMs * _rate);
                Volatile.Write(ref _window, (int)Math.Clamp(window, _startup ? MinWindowBytes : MinMeasuredWindowBytes, MaxWindowBytes));
                return sample;
            }
        }

        private void AddRate(double rate, long now, double slotMs)
        {
            if (Ms(now - _rateSlotStamp) >= slotMs)
            {
                _rateSlot = (_rateSlot + 1) % RateSlots;
                _rates[_rateSlot] = rate;
                _rateSlotStamp = now;
            }
            else if (rate > _rates[_rateSlot])
            {
                _rates[_rateSlot] = rate;
            }
            double max = 0;
            foreach (double r in _rates)
                max = Math.Max(max, r);
            Volatile.Write(ref _rate, max);
        }

        /// <summary>How long the oldest outstanding ping has waited, in ms (0 when none is outstanding).</summary>
        public double UnansweredMs(long now)
        {
            long since = Volatile.Read(ref _oldestPing);
            return since == 0 ? 0 : Math.Max(0, Ms(now - since));
        }

        /// <summary>
        /// Stalled: the oldest outstanding ping is older than <see cref="MPRoamProtocol.StallFloorMs"/> and
        /// <see cref="MPRoamProtocol.StallRttFactor"/> times the RTT of the best route, or of this one if it is a longer path.
        /// </summary>
        public bool IsStalled(long now, double bestRttMs) =>
            UnansweredMs(now) > Math.Max(MPRoamProtocol.StallFloorMs, MPRoamProtocol.StallRttFactor * Math.Max(bestRttMs, MinRttMs));

        /// <summary>Estimated time until a packet queued now arrives: half the path's RTT plus what is ahead of it.</summary>
        public double EstimateArrivalMs(int bytes, long now)
        {
            double rtt = MinRttMs;
            if (rtt <= 0)
                rtt = 100; // not measured yet: behind every measured route of ordinary length
            double rate = Volatile.Read(ref _rate);
            // Few bytes were ever sent on a quiet route, so its measured rate is only a lower bound.
            int known = Volatile.Read(ref _startup) ? MinWindowBytes : MinMeasuredWindowBytes;
            rate = Math.Max(rate, known / Math.Max(rtt, MinModelRttMs));
            // A ping that is overdue says the route is slower than measured so far.
            double overdue = Math.Max(0, UnansweredMs(now) - 1.5 * Math.Max(rtt, MinModelRttMs));
            return rtt / 2 + (InFlightBytes + bytes) / rate + overdue;
        }

        /// <summary>Lowest smoothed RTT among the usable routes (0 if none has one yet).</summary>
        public static double BestRtt<T>(T[] routes) where T : IStreamRoute
        {
            double best = 0;
            foreach (T route in routes)
            {
                if (route.IsClosed || route.IsDraining)
                    continue;
                double rtt = route.Probe.RttMs;
                if (rtt > 0 && (best <= 0 || rtt < best))
                    best = rtt;
            }
            return best;
        }

        /// <summary>Sends a ping on <paramref name="route"/> if its data waits for one (TrySendControl records it).</summary>
        public static void MaybeProbe(IStreamRoute route)
        {
            if (route.Probe.ShouldProbe())
                route.TrySendControl(MPRoamControlKind.Ping, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>
    /// Data scheduling over a session's stream routes, shared by the client pool and the server session. Each packet takes
    /// the route on which it should arrive first, so a small request uses the nearest interface, and a transfer fills the
    /// near routes' windows, then the far ones': together they carry the sum of what each can. Routes are not given equal
    /// turns: that made every transfer as slow as the slowest route times their number.
    /// </summary>
    public static class StreamRouteScheduler
    {
        /// <summary>Packets sent elsewhere because a route was stalled (process-wide; shown on the server's /Status).</summary>
        public static long StalledSkips;

        /// <summary>
        /// LiteNet delivers each stream in order, so a packet that arrives much later than the others holds them all up.
        /// A route whose next packet would arrive this much after the best route's gets none, even if it has room: a
        /// cellular uplink that had dropped to 6 Mbit/s delayed small requests by 1-2 s beside a 290 Mbit/s Wi-Fi upload.
        /// </summary>
        private const double MaxLatenessMs = 200;
        private const int FullPacket = 1432;

        /// <summary>
        /// Own connections that have answered nothing for this long count as gone. When the server's address for one direction
        /// died in the middle of a download, the server kept sending there for 10 s, until it closed the silent connections.
        /// </summary>
        private const double OwnLostMs = 2000;

        /// <summary>Whether a connection meant for this end's data is open and answering; only without one are the others used.</summary>
        private static bool HasOwn<T>(T[] routes, long now) where T : class, IStreamRoute
        {
            foreach (T route in routes)
                if (route.SendsData && !route.IsClosed && !route.IsDraining &&
                    route.Probe.UnansweredMs(now) < Math.Max(OwnLostMs, MPRoamProtocol.StallRttFactor * route.Probe.RttMs))
                    return true;
            return false;
        }

        private static bool IsUsable(IStreamRoute route, bool hasOwn) =>
            !route.IsClosed && !route.IsDraining && (route.SendsData || !hasOwn);

        private static double LatestUseful(double bestArrivalMs) => bestArrivalMs + Math.Max(MaxLatenessMs, bestArrivalMs);

        /// <summary>Earliest arrival over the routes that are not stalled (whether or not they have room).</summary>
        private static double BestArrival<T>(T[] routes, int bytes, long now, double bestRtt, bool hasOwn) where T : class, IStreamRoute
        {
            double best = double.MaxValue;
            foreach (T route in routes)
                if (IsUsable(route, hasOwn) && !route.Probe.IsStalled(now, bestRtt))
                    best = Math.Min(best, route.Probe.EstimateArrivalMs(bytes, now));
            return best;
        }

        /// <summary>Whether any useful route has window left. LiteNet holds new data back otherwise (INetOutboundPath.HasRoom).</summary>
        public static bool HasRoom<T>(T[] routes) where T : class, IStreamRoute
        {
            long now = Stopwatch.GetTimestamp();
            double bestRtt = StreamRouteProbe.BestRtt(routes);
            bool hasOwn = HasOwn(routes, now);
            double best = BestArrival(routes, FullPacket, now, bestRtt, hasOwn);
            foreach (T route in routes)
            {
                if (!IsUsable(route, hasOwn) || !route.Probe.HasRoom)
                    continue;
                if (best == double.MaxValue) // all stalled: better there than nowhere
                    return true;
                if (!route.Probe.IsStalled(now, bestRtt) && route.Probe.EstimateArrivalMs(FullPacket, now) <= LatestUseful(best))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Queues one packet. Packets that LiteNet sends without asking for room (ACKs, pings, requests) are never refused
        /// for a full window, only at the hard cap; stalled routes are used only when nothing else is left.
        /// </summary>
        public static bool TrySend<T>(T[] routes, ReadOnlySpan<byte> packet, out StreamRouteProbe? carrier) where T : class, IStreamRoute
        {
            carrier = null;
            long now = Stopwatch.GetTimestamp();
            double bestRtt = StreamRouteProbe.BestRtt(routes);
            double latest = LatestUseful(BestArrival(routes, packet.Length, now, bestRtt, HasOwn(routes, now)));
            // A route can close or start draining between the choice and the send; then choose again.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                bool hasOwn = HasOwn(routes, now);
                T? chosen = null;
                double chosenCost = double.MaxValue;
                bool skipped = false;
                foreach (T route in routes)
                {
                    if (!IsUsable(route, hasOwn))
                        continue;
                    double cost = route.Probe.EstimateArrivalMs(packet.Length, now);
                    if (!route.Probe.HasRoom && cost <= latest)
                        cost += 1e3; // full, but still better than one that is far too late
                    else if (cost > latest)
                        cost += 1e6;
                    if (route.Probe.IsStalled(now, bestRtt))
                    {
                        cost += 1e9;
                        skipped = true;
                    }
                    if (cost < chosenCost)
                        (chosen, chosenCost) = (route, cost);
                }
                if (chosen == null)
                    return false;
                if (!chosen.TrySendData(packet))
                    continue;
                if (skipped && chosenCost < 1e9)
                    Interlocked.Increment(ref StalledSkips);
                carrier = chosen.Probe;
                StreamRouteProbe.MaybeProbe(chosen);
                return true;
            }
            return false;
        }
    }

    /// <summary>LiteNet's way onto the stream routes, bypassing the loopback socket while they carry the session.</summary>
    public sealed class StreamRouteOutboundPath : INetOutboundPath
    {
        public delegate bool SendHandler(ReadOnlySpan<byte> liteNetPacket, out StreamRouteProbe? carrier);

        private readonly Func<IStreamRoute[]?> _activeRoutes;
        private readonly SendHandler _send;
        private readonly StreamRouteDemand? _demand;

        /// <param name="activeRoutes">The routes while they carry the session's data; null otherwise.</param>
        /// <param name="send">Sends one packet; false = use UDP instead.</param>
        /// <param name="demand">Told when data has to wait because no route has room.</param>
        public StreamRouteOutboundPath(Func<IStreamRoute[]?> activeRoutes, SendHandler send, StreamRouteDemand? demand = null)
        {
            _demand = demand;
            _activeRoutes = activeRoutes;
            _send = send;
        }

        public bool IsActive => _activeRoutes() != null;
        public bool HasRoom
        {
            get
            {
                if (_activeRoutes() is not { } routes)
                    return false;
                if (StreamRouteScheduler.HasRoom(routes))
                    return true;
                _demand?.OnBlocked();
                return false;
            }
        }

        public bool TrySend(byte[] data, int start, int length, out INetOutboundRoute? route, out long position)
        {
            bool taken = _send(data.AsSpan(start, length), out StreamRouteProbe? carrier);
            route = carrier;
            position = carrier?.QueuedPosition ?? 0;
            return taken;
        }
    }
}
