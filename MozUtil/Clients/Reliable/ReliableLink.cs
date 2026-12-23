using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;
using MozUtil.Net;
using STUN;

namespace MozUtil.Clients
{
    /// <summary>Where and how a server session is reached.</summary>
    public sealed class ReliableSessionInfo
    {
        public ReliableSessionInfo(IPEndPoint local, IPEndPoint server, string key, STUNNATType natType,
            NetworkPath? path = null, bool bound = false)
        {
            Local = local;
            Server = server;
            Key = key;
            NatType = natType;
            Path = path;
            Bound = bound;
        }

        public IPEndPoint Local { get; }
        public IPEndPoint Server { get; }
        public string Key { get; }
        public STUNNATType NatType { get; }
        /// <summary>The interface the session was opened over; null when that is unknown or left to the system.</summary>
        public NetworkPath? Path { get; }
        /// <summary>Sockets must be tied to <see cref="Path"/>; otherwise it is only a label.</summary>
        public bool Bound { get; }
        /// <summary>Asked for over the roam session: the server can carry it over that as well (<see cref="NatUtils.DirectRelay"/>).</summary>
        public bool OpenedInBand { get; init; }
    }

    /// <summary>
    /// One LiteNet connection of a Reliable client: its own socket, normally on its own network interface, joined to the
    /// server session by the session's key. A stream stays on one link for its whole life.
    /// </summary>
    internal sealed class ReliableLink
    {
        private static int _lastId;
        private long _tx;
        private long _rx;
        private int _closed;

        public ReliableLink(ReliableSessionInfo session, ReliableSocket socket, NetPeer peer, int channels)
        {
            Session = session;
            Socket = socket;
            Peer = peer;
            Channels = new short[channels];
            if (socket.Path != null)
                Traffic = NetworkPathTraffic.For(socket.Path.Name);
        }

        /// <summary>LiteNet numbers the peers of every socket from 0, so this identifies them.</summary>
        public int Id { get; } = Interlocked.Increment(ref _lastId);
        public ReliableSessionInfo Session { get; }
        public ReliableSocket Socket { get; }
        public NetPeer Peer { get; }
        public NetworkPath? Path => Socket.Path;
        public string Name => Path?.Name ?? "the system's route";
        /// <summary>Streams per LiteNet channel; locked on itself.</summary>
        public short[] Channels { get; }
        /// <summary>MPRoam's connection beside the roam session (see LiteNetMozClient.Direct.cs).</summary>
        public bool IsDirect { get; init; }
        /// <summary>Payload bytes per channel; only counted here for a direct link.</summary>
        public long[] ChannelTx { get; } = new long[256];
        public long[] ChannelRx { get; } = new long[256];
        public JitterDetector Jitter { get; } = new JitterDetector();
        public LinkRateMeter Rate { get; } = new LinkRateMeter();
        public NetworkPathTraffic.Counter? Traffic { get; }

        /// <summary>No new streams; closes when the last one ends or at <see cref="DrainUntil"/>.</summary>
        public volatile bool Draining;
        public long DrainUntil;
        /// <summary>Since when the interface has been missing; 0 while it is there.</summary>
        public long GoneSince;

        public bool IsUp => Volatile.Read(ref _closed) == 0 && Peer.ConnectionState == ConnectionState.Connected;
        public long Tx => Interlocked.Read(ref _tx);
        public long Rx => Interlocked.Read(ref _rx);

        private long _reportedTx, _reportedRx;

        /// <summary>Called by one thread, about twice a second.</summary>
        public void SampleTraffic(long nowMs)
        {
            Rate.Sample(nowMs, Tx, Rx);
            if (Traffic == null)
                return;
            long tx = Peer.Statistics.BytesSent, rx = Peer.Statistics.BytesReceived;
            Traffic.AddTx(tx - _reportedTx);
            Traffic.AddRx(rx - _reportedRx);
            (_reportedTx, _reportedRx) = (tx, rx);
        }

        public void AddTx(int bytes) => Interlocked.Add(ref _tx, bytes);
        public void AddRx(int bytes) => Interlocked.Add(ref _rx, bytes);
        /// <summary>True for the first caller only.</summary>
        public bool MarkClosed() => Interlocked.Exchange(ref _closed, 1) == 0;

        /// <summary>Set by the first answered ping, about a second after connecting.</summary>
        public volatile bool RttKnown;
        /// <summary>What was asked of the server for this link, see LiteNetMozClient.Standby.cs.</summary>
        public Types.KeepAliveTimes KeepAlive;
        /// <summary>Standby has ended, and the server has not been heard yet.</summary>
        public volatile bool WakingUp;
        /// <summary>When the peer last answered a ping (direct connections only; they are pinged every second).</summary>
        public long LastPongMs;
        /// <summary>Set once a direct connection goes over the roam session, for the streams it still has.</summary>
        public volatile NatUtils.DirectRelay? Relay;
        private const int UnknownRttMs = 500;
        /// <summary>A new link counts as far away until it is measured: LiteNet reports 0 before that, and a distant network
        /// then looked like the nearest one and got the small requests and UDP relays.</summary>
        public int RttMs => RttKnown ? Math.Max(1, Peer.RoundTripTime) : UnknownRttMs;
        /// <summary>Pings go out every second while there are several links in use, so silence means trouble.</summary>
        public bool IsResponding => Interlocked.Read(ref GoneSince) == 0 &&
                                    Peer.TimeSinceLastPacket < 2200 + (PingSlack?.Invoke() ?? 0) + 2 * Peer.RoundTripTime;
        /// <summary>By how much its pings are further apart at the moment (idle connection).</summary>
        public Func<int>? PingSlack { get; init; }

        /// <summary>When streams were sent here that are not among the open ones yet; locked on itself.</summary>
        private readonly Queue<long> _picks = new Queue<long>();

        public void NotePick(long now)
        {
            lock (_picks) _picks.Enqueue(now);
        }

        public void PickArrived()
        {
            lock (_picks) _picks.TryDequeue(out _);
        }

        public int PendingPicks(long now)
        {
            lock (_picks)
            {
                while (_picks.TryPeek(out long at) && now - at >= 500)
                    _picks.Dequeue(); // came to nothing
                return _picks.Count;
            }
        }
    }

    /// <summary>A LiteNet socket and the interface it uses.</summary>
    internal sealed class ReliableSocket
    {
        private Socket? _socket;
        private bool _pinFailed;

        public ReliableSocket(NetManager manager, NetworkPath? path, bool bound)
        {
            Manager = manager;
            Path = path;
            Bound = bound && path != null;
            manager.PrepareSocket = socket =>
            {
                if (Bound)
                    NetworkPathBinder.Restrict(socket, Path!);
                if (socket.AddressFamily == AddressFamily.InterNetwork)
                    _socket = socket;
            };
            if (Bound && !path!.CanReach6)
                manager.IPv6Enabled = false;
        }

        public NetManager Manager { get; }
        /// <summary>For a socket that is not tied to it this is only a label: the interface the system was using.</summary>
        public NetworkPath? Path { get; set; }
        public bool Bound { get; private set; }

        /// <summary>
        /// With one interface the socket follows the system's routing. When a second one appears it is tied to the one it
        /// has been using; otherwise it could move over and lose its connection.
        /// </summary>
        public void Pin()
        {
            if (Bound || _pinFailed || Path == null || _socket is not { } socket)
                return;
            try
            {
                NetworkPathBinder.Restrict(socket, Path);
                Bound = true;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or PlatformNotSupportedException)
            {
                _pinFailed = true;
                Logger.Log($"[Reliable] Could not tie the connection to {Path.Name}: {ex.Message}");
            }
        }
    }

    /// <summary>The best one-second rate of the last minute, from cumulative byte counters sampled by one thread.</summary>
    internal sealed class LinkRateMeter
    {
        private const int Seconds = 60;
        /// <summary>A second with less than this is chatter, which says nothing about what the link can do.</summary>
        internal const double BusyBytesPerSecond = 32 * 1024;

        private readonly double[] _rates = new double[Seconds];
        private readonly bool[] _busy = new bool[Seconds];
        private int _next;
        private long _since = -1;
        private long _lastTx, _lastRx;

        public double BestBytesPerSecond { get; private set; }
        /// <summary>The link moved data for three seconds in a row, so its rate is more than a lower bound.</summary>
        public bool IsMeasured { get; private set; }

        public void Sample(long nowMs, long tx, long rx)
        {
            if (_since < 0)
            {
                (_since, _lastTx, _lastRx) = (nowMs, tx, rx);
                return;
            }
            double elapsed = (nowMs - _since) / 1000.0;
            if (elapsed < 1)
                return;
            double rate = Math.Max(tx - _lastTx, rx - _lastRx) / elapsed;
            (_since, _lastTx, _lastRx) = (nowMs, tx, rx);
            _rates[_next] = rate;
            _busy[_next] = rate >= BusyBytesPerSecond;
            _next = (_next + 1) % Seconds;
            BestBytesPerSecond = _rates.Max();
            int run = 0;
            bool measured = false;
            for (int i = 0; i < Seconds && !measured; i++)
            {
                run = _busy[(_next + i) % Seconds] ? run + 1 : 0;
                measured = run >= 3;
            }
            IsMeasured = measured;
        }
    }

    /// <summary>What is known about a link when a new stream needs one.</summary>
    internal readonly record struct LinkLoad(double RttMs, double BestBytesPerSecond, bool IsMeasured, int LightStreams,
        int HeavyStreams, bool IsResponding);

    internal static class LinkChooser
    {
        /// <summary>
        /// The size of a new stream is unknown, and the client does not see the server's queue, so links are compared by the
        /// time a typical request would take on them: a few round trips (connect, TLS, request), its own bytes, and what the
        /// streams already there will still send. An idle near link therefore wins, and a loaded one does not.
        /// </summary>
        private const double TypicalRoundTrips = 3;
        private const double TypicalBytes = 256 * 1024;
        private const double LightStreamBytes = 1024 * 1024;
        private const double HeavyStreamBytes = 4 * 1024 * 1024;
        private const double UntriedCaution = 8;
        private const double UnknownBytesPerSecond = 1024 * 1024;

        /// <summary>The index of the link a new stream should use.</summary>
        public static int Choose(ReadOnlySpan<LinkLoad> links)
        {
            // An unmeasured link counts as average: too low a guess would keep it from ever being tried. It is tried with one
            // stream, though: it may be far slower, and streams cannot move away again.
            double sum = 0;
            int measured = 0;
            bool anyResponding = false;
            foreach (LinkLoad link in links)
            {
                anyResponding |= link.IsResponding;
                if (!link.IsMeasured)
                    continue;
                sum += link.BestBytesPerSecond;
                measured++;
            }
            double average = measured > 0 ? sum / measured : UnknownBytesPerSecond;

            int best = 0;
            double bestScore = double.PositiveInfinity;
            for (int i = 0; i < links.Length; i++)
            {
                LinkLoad link = links[i];
                if (anyResponding && !link.IsResponding)
                    continue;
                double rate = Math.Max(1, link.IsMeasured ? link.BestBytesPerSecond : Math.Max(link.BestBytesPerSecond, average));
                double ahead = LightStreamBytes * link.LightStreams + HeavyStreamBytes * link.HeavyStreams;
                if (measured > 0 && !link.IsMeasured)
                    ahead *= UntriedCaution;
                double score = TypicalRoundTrips * link.RttMs + 1000 * (TypicalBytes + ahead) / rate;
                if (score >= bestScore)
                    continue;
                bestScore = score;
                best = i;
            }
            return best;
        }
    }
}
