using System;
using System.Diagnostics;
using System.Threading;
using MozUtil.NatUtils;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>
    /// Head-of-line delay of one stream route, measured with Ping frames queued behind its data. Whichever end is
    /// sending data probes each route it uses (at most every <see cref="MPRoamProtocol.ProbeIntervalMs"/>, one probe
    /// outstanding); the peer echoes it as a Pong on the same connection. Every MPRoam build answers Ping, so this needs
    /// no capability. A connection whose probe stays unanswered much longer than the best route's RTT is stalled (cold
    /// TCP after idle, waiting on TCP's retransmit timer) and gets no new packets until it answers; see
    /// <see cref="IsStalled"/>. Without this LiteNet's resends followed the round-robin into the stalled connections.
    /// </summary>
    public sealed class StreamRouteProbe
    {
        private static readonly long ProbeIntervalTicks = Stopwatch.Frequency * MPRoamProtocol.ProbeIntervalMs / 1000;
        private long _lastPingTicks;
        private long _unansweredSince;
        private double _rttMs;

        /// <summary>Smoothed probe RTT in milliseconds (0 until the first pong).</summary>
        public double RttMs => Volatile.Read(ref _rttMs);

        /// <summary>True when a data-driven probe is due (none outstanding and the interval has passed).</summary>
        public bool ShouldProbe(long now) =>
            Volatile.Read(ref _unansweredSince) == 0 && now - Volatile.Read(ref _lastPingTicks) >= ProbeIntervalTicks;

        public void OnPingSent(long now)
        {
            Volatile.Write(ref _lastPingTicks, now);
            Interlocked.CompareExchange(ref _unansweredSince, now, 0);
        }

        /// <summary>Records a pong carrying the echoed ping timestamp; returns the RTT sample in ms (negative if invalid).</summary>
        public double OnPong(long echoed, long now)
        {
            double sample = (now - echoed) * 1000.0 / Stopwatch.Frequency;
            if (sample < 0)
                return -1;
            // Several pings may be outstanding (the client also pings every second); a pong for an older one leaves the
            // newest unanswered, which is then counted from its own send time (slightly optimistic, never too eager).
            long last = Volatile.Read(ref _lastPingTicks);
            Volatile.Write(ref _unansweredSince, echoed >= last ? 0 : last);
            double rtt = Volatile.Read(ref _rttMs);
            Volatile.Write(ref _rttMs, rtt <= 0 ? sample : rtt * 0.875 + sample * 0.125);
            return sample;
        }

        /// <summary>How long the oldest outstanding probe has waited, in ms (0 when none is outstanding).</summary>
        public double UnansweredMs(long now)
        {
            long since = Volatile.Read(ref _unansweredSince);
            return since == 0 ? 0 : (now - since) * 1000.0 / Stopwatch.Frequency;
        }

        /// <summary>
        /// Stalled: the outstanding probe is older than <see cref="MPRoamProtocol.StallFloorMs"/> and
        /// <see cref="MPRoamProtocol.StallRttFactor"/> times the best route's RTT. Comparing routes keeps a shared slow
        /// bottleneck (all routes equally delayed) from excluding anything.
        /// </summary>
        public bool IsStalled(long now, double bestRttMs) =>
            UnansweredMs(now) > Math.Max(MPRoamProtocol.StallFloorMs, MPRoamProtocol.StallRttFactor * bestRttMs);

        /// <summary>Lowest smoothed probe RTT among the usable routes (0 if none has one yet).</summary>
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

        /// <summary>Sends a probe on <paramref name="route"/> if one is due (TrySendControl records the ping).</summary>
        public static void MaybeProbe(IStreamRoute route, long now)
        {
            if (route.Probe.ShouldProbe(now))
                route.TrySendControl(MPRoamControlKind.Ping, now);
        }
    }

    /// <summary>Data scheduling over a session's stream routes, shared by the client pool and the server session.</summary>
    public static class StreamRouteScheduler
    {
        /// <summary>Packets sent elsewhere because a route was stalled (process-wide; shown on the server's /Status).</summary>
        public static long StalledSkips;

        /// <summary>
        /// Round-robin in short bursts over the routes that are open, not draining, not stalled (see
        /// <see cref="StreamRouteProbe.IsStalled"/>) and have queue room. If none qualifies, stalled routes are used too;
        /// if every queue is past the normal limit, the least loaded route takes the packet up to the hard cap (cold
        /// connections after idle or a rotation drain slowly, and a drop costs LiteNet a backed-off timeout).
        /// </summary>
        public static bool TrySend<T>(T[] routes, ReadOnlySpan<byte> packet, ref int index, ref int burstLeft, int burst)
            where T : class, IStreamRoute
        {
            int count = routes.Length;
            if (count == 0)
                return false;
            long now = Stopwatch.GetTimestamp();
            double best = StreamRouteProbe.BestRtt(routes);
            int start = index % count;
            if (burstLeft <= 0)
            {
                start = (start + 1) % count;
                burstLeft = burst;
            }
            bool skipped = false;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < count; i++)
                {
                    int candidate = (start + i) % count;
                    T route = routes[candidate];
                    if (route.IsClosed || route.IsDraining)
                        continue;
                    if (pass == 0 && route.Probe.IsStalled(now, best))
                    {
                        skipped = true;
                        continue;
                    }
                    if (!route.TrySendData(packet))
                        continue;
                    if (skipped && pass == 0)
                        Interlocked.Increment(ref StalledSkips);
                    if (candidate != index % count)
                        burstLeft = burst; // the burst continues on the connection that took the packet
                    index = candidate;
                    burstLeft--;
                    StreamRouteProbe.MaybeProbe(route, now);
                    return true;
                }
            }
            T? least = null;
            bool leastStalled = true;
            foreach (T route in routes)
            {
                if (route.IsClosed || route.IsDraining)
                    continue;
                bool stalled = route.Probe.IsStalled(now, best);
                if (least == null || (leastStalled && !stalled) ||
                    (stalled == leastStalled && route.QueuedBytes < least.QueuedBytes))
                {
                    least = route;
                    leastStalled = stalled;
                }
            }
            if (least == null || !least.TrySendData(packet, overflow: true))
                return false;
            StreamRouteProbe.MaybeProbe(least, now);
            return true;
        }
    }
}
