using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using MozUtil.Net;
using MozUtil.Types;

namespace MozUtil.Clients
{
    // Several connections to one server session, normally one per network interface. New streams are shared out between them
    // (LinkChooser); a stream never moves. MZRoam and MPRoam always have exactly one and share interfaces below LiteNet.
    public partial class LiteNetMozClient
    {
        private const int LinkCheckMs = 500;
        private const int IdleLinkCheckMs = 1000;
        /// <summary>How long streams may go on over an interface the user has just turned off.</summary>
        private const int DrainMs = 30_000;
        /// <summary>An interface missing for this long does not come back with its connections intact.</summary>
        private const int GoneMs = 3_000;
        private const int SeveralLinksPingMs = 1000;
        private const int SingleLinkPingMs = 5000;
        /// <summary>Several links while no program uses them.</summary>
        private const int IdleLinksPingMs = 5000;
        private static readonly int[] JoinRetrySeconds = { 1, 5, 10, 20, 60, 120 };

        private readonly object _linkLock = new object();
        private volatile ReliableLink[] _links = Array.Empty<ReliableLink>();
        /// <summary>Sockets whose traffic is not in the totals yet; locked on <see cref="_linkLock"/>.</summary>
        private readonly List<NetManager> _managers = new List<NetManager>();
        private long _retiredSent, _retiredReceived;
        /// <summary>The last link that was lost, with its socket still open: resuming over it keeps the port.</summary>
        private ReliableLink? _idle;
        private ReliableSessionInfo? _session;
        private ReliableLink? _statsLink;
        private readonly Dictionary<string, Joiner> _joiners = new Dictionary<string, Joiner>(StringComparer.Ordinal);
        private NetworkPathSelection? _joinedSelection;
        private IDisposable? _secondaryDemand;

        private sealed class Joiner
        {
            public bool Running;
            public int Failures;
            public long NextAt;
        }

        /// <summary>The interfaces to use; null (MZRoam, MPRoam) keeps one connection that follows the system's routing.</summary>
        public NetworkPathSet? Paths { get; set; }

        internal IReadOnlyList<ReliableLink> Links => _links;

        /// <summary>The nearest connected peer, for everything that is not a stream; null while the server is lost.</summary>
        internal NetPeer? ActivePeer => NearestLink()?.Peer;

        private ReliableLink? NearestLink()
        {
            ReliableLink? best = null;
            foreach (ReliableLink link in _links)
            {
                if (!link.IsUp)
                    continue;
                if (best == null || Rank(link) < Rank(best))
                    best = link;
            }
            return best;

            static long Rank(ReliableLink link) =>
                link.RttMs + (link.IsResponding ? 0 : 1_000_000) + (link.Draining ? 10_000_000 : 0);
        }

        /// <summary>The peer for a new stream; null while the server is lost.</summary>
        internal NetPeer? ChoosePeer()
        {
            ReliableLink[] links = _links;
            // Not before its distance is known, about a second after connecting.
            if (_directSlots.Length > 0)
                links = links.Concat(UsableDirectLinks()).ToArray();
            if (links.Length < 2)
                return links.Length == 1 && links[0].IsUp ? links[0].Peer : null;
            ReliableLink[] usable = links.Where(l => l.IsUp && !l.Draining).ToArray();
            if (usable.Length < 2)
                return usable.Length == 1 ? usable[0].Peer : ActivePeer;

            lock (_pickLock) // streams opened at the same moment have to see each other
                return Choose(usable).Peer;
        }

        private readonly object _pickLock = new object();

        private ReliableLink Choose(ReliableLink[] usable)
        {
            var light = new int[usable.Length];
            var heavy = new int[usable.Length];
            long now = Environment.TickCount64;
            lock (Connections)
            {
                foreach (MozLiteNetReliableConnection stream in Connections.Values)
                {
                    if (now - stream.LastActiveMs >= 2000)
                        continue;
                    int i = Array.FindIndex(usable, l => ReferenceEquals(l.Peer, stream.Peer));
                    if (i >= 0)
                        (stream.IsHeavy(now) ? heavy : light)[i]++;
                }
            }
            var loads = new LinkLoad[usable.Length];
            for (int i = 0; i < usable.Length; i++)
                loads[i] = new LinkLoad(usable[i].RttMs, usable[i].Rate.BestBytesPerSecond, usable[i].Rate.IsMeasured,
                    light[i] + usable[i].PendingPicks(now), heavy[i], usable[i].IsResponding);
            ReliableLink chosen = usable[LinkChooser.Choose(loads)];
            chosen.NotePick(now);
            return chosen;
        }

        private static ReliableLink? LinkOf(NetPeer? peer) => peer?.Tag as ReliableLink;

        /// <summary>
        /// Takes a connected link into use. False when it is not needed (another one uses the interface) or already lost.
        /// </summary>
        private bool AddLink(ReliableLink link)
        {
            link.Peer.Tag = link;
            bool first;
            lock (_linkLock)
            {
                if (_stop.IsCancellationRequested ||
                    _links.Any(l => l.IsUp && !l.Draining && l.Path?.Key == link.Path?.Key))
                {
                    RetireLocked(link.Socket.Manager);
                    return false;
                }
                first = _links.Length == 0;
                // Before any new stream: ids are reused sooner or later.
                if (first && ReferenceEquals(link.Session, _session))
                    CloseForgottenStreams(link.Peer);
                _session = link.Session;
                if (first)
                {
                    LiteNetManager = link.Socket.Manager;
                    if (_idle != null && !ReferenceEquals(_idle.Socket.Manager, link.Socket.Manager))
                        RetireLocked(_idle.Socket.Manager);
                    _idle = null;
                }
                _links = _links.Append(link).ToArray();
                UpdatePingInterval();
            }
            link.Traffic?.SocketOpened();

            // Settings that changed while it was connecting.
            NetPeer peer = link.Peer;
            peer.ReorderTolerantPath = _reorderTolerantPath;
            if (peer.HighJitterPath != _highJitterPath)
            {
                peer.HighJitterPath = _highJitterPath;
                SendProtocolHello(peer);
            }
            RequestServerStats();
            if (!first)
                Logger.Log($"[Reliable] Also connected over {link.Name}.");
            // It may have been lost again before it was registered; OnPeerDisconnected ignored it then.
            if (!link.IsUp)
            {
                LosePeer(peer);
                return false;
            }
            return true;
        }

        private void UpdatePingInterval()
        {
            ReliableLink[] direct = DirectLinks;
            bool several = _links.Length > 1 || direct.Length > 0;
            int interval = !several ? SingleLinkPingMs : Activity.IsIdle ? IdleLinksPingMs : SeveralLinksPingMs;
            int longest = interval;
            foreach (ReliableLink link in _links.Concat(direct))
            {
                // In standby the server's pings are enough. Ours only help when those get lost, while there is time left.
                int own = link.KeepAlive.IsDefault ? interval : link.KeepAlive.TimeoutSeconds * 1000 * 2 / 3;
                link.Socket.Manager.PingOnlyWhenNotPinged = !link.KeepAlive.IsDefault;
                link.Socket.Manager.PingInterval = own;
                if (link.Relay == null)
                    longest = Math.Max(longest, own);
            }
            int slack = Math.Max(0, longest - SeveralLinksPingMs);
            // The first quick ping goes out now, so the last answer may still be an old one for a moment.
            Volatile.Write(ref _pingSlackUntilMs, slack > 0 ? long.MaxValue : Environment.TickCount64 + PingSlackLingerMs);
            if (slack > 0)
                Volatile.Write(ref _pingSlackMs, slack);
        }

        private const int PingSlackLingerMs = 1500;
        private int _pingSlackMs;
        private long _pingSlackUntilMs;

        /// <summary>How much longer than usual a working link may be silent, because it is pinged less often while idle.</summary>
        internal int PingSlackMs => Environment.TickCount64 < Volatile.Read(ref _pingSlackUntilMs) ? Volatile.Read(ref _pingSlackMs) : 0;

        /// <summary>Whether programs use this connection. Set before Start.</summary>
        public ConnectionActivity Activity { get; set; } = new ConnectionActivity();

        private void OnIdleChanged(bool idle)
        {
            lock (_linkLock)
                UpdatePingInterval();
        }

        private void RequestServerStats()
        {
            if (_serverStatsInterval <= 0 || Activity.Standby.IsOn || _statsLink is { IsUp: true })
                return;
            ReliableLink? link = NearestLink();
            _statsLink = link;
            link?.Peer.Send(ClientCommandUtils.BuildServerStatsRequestCommand(_serverStatsInterval), DeliveryMethod.ReliableUnordered);
        }

        /// <summary>
        /// A lost peer takes its streams with it: LiteNet forgets what was not acknowledged, so continuing them on another
        /// peer leaves a hole in the data. Programs retry a connection that was reset; they cannot see missing bytes.
        /// </summary>
        private void LosePeer(NetPeer peer)
        {
            ReliableLink? lost;
            ReliableLink? survivor;
            bool last;
            int silentMs = peer.TimeSinceLastPacket;
            lock (_linkLock)
            {
                lost = _links.FirstOrDefault(l => ReferenceEquals(l.Peer, peer));
                if (lost != null)
                {
                    lost.MarkClosed();
                    _links = _links.Where(l => !ReferenceEquals(l, lost)).ToArray();
                    UpdatePingInterval();
                }
                last = lost != null && _links.Length == 0;
                survivor = lost == null ? null : _links.FirstOrDefault(l => l.IsUp && ReferenceEquals(l.Session, lost.Session));
                if (last)
                    _idle = lost;
                else if (lost != null)
                    RetireLocked(lost.Socket.Manager);
            }

            MozLiteNetReliableConnection[] streams;
            lock (Connections)
                streams = Connections.Values.Where(c => ReferenceEquals(c.Peer, peer)).ToArray();
            foreach (MozLiteNetReliableConnection stream in streams)
            {
                stream.Abort();
                // The server needs up to 20 s to notice; until then it would keep the other ends open.
                if (survivor != null)
                    SendStreamClose(survivor.Peer, stream.ConnectionID);
            }
            if (streams.Length > 0)
                Logger.Log($"Closed {streams.Length} stream(s) of the lost connection.");
            foreach (SubTunInfo relay in udpRelaysDictionary.Values)
                relay.RelayManager?.ForgetUdpSessions(peer);
            if (lost == null)
                return;
            lost.Traffic?.SocketClosed();
            if (last)
            {
                Volatile.Write(ref _lostAfterSilenceMs, silentMs);
                _peerLost.Release();
            }
            else
            {
                Logger.Log($"[Reliable] The connection over {lost.Name} is gone; {_links.Length} left.");
                RequestServerStats();
            }
        }

        private static void SendStreamClose(NetPeer peer, ushort id)
        {
            var close = new byte[4];
            BitConverter.GetBytes(id).CopyTo(close, 2);
            peer.Send(close, DeliveryMethod.ReliableUnordered);
        }

        private void Track(NetManager manager)
        {
            lock (_linkLock)
            {
                _managers.Add(manager);
                if (_stop.IsCancellationRequested)
                    RetireLocked(manager); // Dispose ran before this socket existed
            }
        }

        private void Retire(NetManager manager)
        {
            lock (_linkLock)
                RetireLocked(manager);
        }

        /// <summary>Closes a socket; its traffic stays in the totals. Never waits: this may be the socket's own thread.</summary>
        private void RetireLocked(NetManager manager)
        {
            if (!_managers.Remove(manager))
                return;
            _retiredSent += manager.Statistics.BytesSent;
            _retiredReceived += manager.Statistics.BytesReceived;
            Task.Run(() =>
            {
                try { manager.Stop(); }
                catch (Exception ex) { Logger.LogException(ex); }
            });
        }

        /// <summary>Traffic of all sockets since the client started, including closed ones.</summary>
        public NetStatistics NetStats
        {
            get
            {
                lock (_linkLock)
                {
                    if (_retiredSent == 0 && _retiredReceived == 0 && _managers.Count < 2)
                        return LiteNetManager.Statistics;
                    var total = new NetStatistics();
                    total.AddBytesSent(_retiredSent);
                    total.AddBytesReceived(_retiredReceived);
                    foreach (NetManager manager in _managers)
                    {
                        total.AddBytesSent(manager.Statistics.BytesSent);
                        total.AddBytesReceived(manager.Statistics.BytesReceived);
                        total.AddPacketLoss(manager.Statistics.PacketLoss);
                    }
                    return total;
                }
            }
        }

        /// <summary>The peers of the main session, without a direct one beside it.</summary>
        private List<NetPeer> ConnectedPeers()
        {
            NetManager[] managers;
            lock (_linkLock)
                managers = _managers.ToArray();
            var all = new List<NetPeer>();
            var peers = new List<NetPeer>(1);
            foreach (NetManager manager in managers)
            {
                // Not ConnectedPeerList: it refills one shared list that the LiteNet thread also uses.
                manager.GetPeersNonAlloc(peers, ConnectionState.Connected);
                all.AddRange(peers.Where(p => !IsDirect(p)));
            }
            return all;
        }

        /// <summary>The interfaces to connect over; a null entry leaves the route to the system.</summary>
        private static IReadOnlyList<NetworkPath?> WantedPaths(NetworkPathSelection? selection, IPEndPoint server)
        {
            if (selection == null || selection.IsSystemRouted)
                return new NetworkPath?[] { null };
            return selection.Paths.Where(p => p.CanReach(server.AddressFamily)).ToArray();
        }

        private async Task LinkLoopAsync()
        {
            using ConnectionActivity.Waiter pause = Activity.CreateWaiter();
            try
            {
                while (true)
                {
                    await pause.WaitAsync(LinkCheckMs, IdleLinkCheckMs, _stop.Token);
                    try { CheckLinks(Environment.TickCount64); }
                    catch (Exception ex) { Logger.LogException(ex); }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _secondaryDemand?.Dispose();
                _secondaryDemand = null;
            }
        }

        private void CheckLinks(long now)
        {
            NetworkPathSet paths = Paths!;
            UpdateSecondaryDemand(paths.WantsSecondary);
            ReliableLink[] links = _links;
            foreach (ReliableLink link in links)
                link.SampleTraffic(now);
            if (links.Length == 0)
                return; // ReconnectAsync is at work

            NetworkPathSelection selection = paths.Current;
            if (!ReferenceEquals(selection, _joinedSelection))
            {
                _joinedSelection = selection;
                lock (_joiners)
                    foreach (Joiner joiner in _joiners.Values)
                        (joiner.Failures, joiner.NextAt) = (0, 0);
            }

            foreach (ReliableLink link in links)
            {
                if (DropReason(link, links, selection, paths, now) is { } reason)
                {
                    Logger.Log($"[Reliable] Closing the connection over {link.Name}: {reason}.");
                    LosePeer(link.Peer);
                    // Otherwise a resume over the same socket would find the dead peer still "connected".
                    link.Socket.Manager.DisconnectPeerForce(link.Peer);
                }
                else if (selection.Bind)
                {
                    link.Socket.Pin();
                }
            }

            links = _links;
            if (links.Length == 0)
                return;
            bool foreignRoute = selection.IsSystemRouted && paths.HasInterfaces && links.Any(l => l.Socket.Bound);
            if (selection.IsSystemRouted && !foreignRoute)
                return;
            ReliableSessionInfo session = (NearestLink() ?? links[0]).Session;
            foreach (NetworkPath? path in WantedPaths(selection, session.Server))
            {
                if (links.Any(l => !l.Draining && (path == null ? !l.Socket.Bound : l.Path?.Key == path.Key)))
                    continue;
                Joiner joiner;
                lock (_joiners)
                {
                    string key = path?.Key ?? string.Empty;
                    if (!_joiners.TryGetValue(key, out joiner!))
                        _joiners[key] = joiner = new Joiner();
                    if (joiner.Running || now < joiner.NextAt)
                        continue;
                    joiner.Running = true;
                }
                _ = JoinAsync(joiner, session, path, selection.Bind);
            }
        }

        /// <summary>Why <paramref name="link"/> has to go now; null to keep it. Also starts and ends its draining.</summary>
        private string? DropReason(ReliableLink link, ReliableLink[] links, NetworkPathSelection selection, NetworkPathSet paths, long now)
        {
            if (link.Path is not { } path)
            {
                // It follows the system's routing, for example through a VPN that has ended since. It may still work, so its
                // streams may finish in their own time.
                if (selection.IsSystemRouted)
                    link.Draining = false;
                else if (links.Any(l => l.IsUp && !l.Draining && l.Path != null))
                    return DrainReason(link, long.MaxValue, now);
                return null;
            }
            NetworkPath[] usable = selection.Paths.Where(p => p.CanReach(link.Session.Server.AddressFamily)).ToArray();
            bool otherWay = usable.Any(p => p.Key != path.Key);
            if (paths.IsPresent(path))
            {
                link.GoneSince = 0;
            }
            else
            {
                if (link.GoneSince == 0)
                    link.GoneSince = now;
                if (usable.Any(p => p.Name == path.Name))
                    return "the interface is on another network now";
                return otherWay && now - link.GoneSince >= GoneMs ? "the interface is gone" : null;
            }

            // Another VPN took over the route: change over once there is a connection that follows it. An interface that was
            // turned off is left in any case.
            bool unwanted = selection.IsSystemRouted
                ? link.Socket.Bound && paths.HasInterfaces && links.Any(l => l.IsUp && !l.Socket.Bound)
                : !selection.Contains(path);
            if (!unwanted)
            {
                link.Draining = false;
                return null;
            }
            return DrainReason(link, now + DrainMs, now);
        }

        private string? DrainReason(ReliableLink link, long until, long now)
        {
            if (!link.Draining)
            {
                link.DrainUntil = until;
                link.Draining = true;
                Logger.Log($"[Reliable] {link.Name} is not to be used any more; its streams may still finish.");
            }
            if (now >= link.DrainUntil)
                return "its streams had long enough to finish";
            lock (Connections)
                return Connections.Values.Any(c => ReferenceEquals(c.Peer, link.Peer)) ? null : "it has no streams left";
        }

        private async Task JoinAsync(Joiner joiner, ReliableSessionInfo session, NetworkPath? path, bool bind)
        {
            bool joined = false;
            string name = path?.Name ?? "the system's route";
            try
            {
                ReliableLink? link = await ConnectLinkAsync(session, path, bind, ConnectAttemptTimeout);
                if (link == null && path != null && RenewSession != null && _links.Length > 0)
                {
                    Logger.Log($"[Reliable] The session cannot be joined over {name}; asking for one of its own.");
                    ReliableSessionInfo? own = await RenewSession(path, _stop.Token);
                    _stop.Token.ThrowIfCancellationRequested();
                    if (own != null)
                        link = await OpenSessionAsync(own, NewSessionConnectTimeout);
                }
                joined = link != null && AddLink(link);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.Log($"[Reliable] Connecting over {name} failed: {ex.Message}");
            }
            finally
            {
                lock (_joiners)
                {
                    joiner.Running = false;
                    // Also after success, so that a link which dies at once does not come back in a tight loop.
                    int wait = JoinRetrySeconds[Math.Min(joiner.Failures, JoinRetrySeconds.Length - 1)];
                    joiner.Failures = joined ? 0 : joiner.Failures + 1;
                    joiner.NextAt = Environment.TickCount64 + wait * 1000L;
                }
            }
        }

        /// <summary>Connects a new socket to a session that already exists; null when the server does not answer.</summary>
        private async Task<ReliableLink?> ConnectLinkAsync(ReliableSessionInfo session, NetworkPath? path, bool bind, TimeSpan timeout)
        {
            ReliableSocket? socket = OpenSocket(path, bind, 0);
            if (socket == null)
                return null;
            NetPeer? peer = null;
            try
            {
                peer = await ConnectAsync(socket.Manager, session.Server, session.Key, timeout);
            }
            finally
            {
                if (peer == null)
                    Retire(socket.Manager);
            }
            return peer == null ? null : new ReliableLink(session, socket, peer, ChannelsCount) { PingSlack = () => PingSlackMs };
        }

        /// <summary>On Android a second network (cellular beside Wi-Fi) is only kept up while somebody asks for it.</summary>
        private void UpdateSecondaryDemand(bool want)
        {
            if (want && _secondaryDemand == null)
                _secondaryDemand = NetworkPathDemand.Acquire();
            else if (!want && _secondaryDemand != null)
            {
                _secondaryDemand.Dispose();
                _secondaryDemand = null;
            }
        }
    }
}
