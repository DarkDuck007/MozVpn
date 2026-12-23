using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using MozUtil.NatUtils;
using MozUtil.Net;
using MozUtil.Types;

namespace MozUtil.Clients
{
    internal enum DirectPathUse
    {
        Allowed,
        /// <summary>It works, but is not to be used any more: streams on it may finish.</summary>
        TurnedOff,
        Gone
    }

    /// <summary>Provides sessions for the direct UDP connections that MPRoam keeps beside its roam session.</summary>
    internal interface IDirectSessionSource
    {
        /// <summary>The interfaces to use now, each for a connection of its own; a null path is the system's routing.</summary>
        IReadOnlyList<(NetworkPath? Path, bool Bind)> CurrentPaths { get; }
        DirectPathUse Check(NetworkPath? path);
        /// <summary>UDP is known not to work there; nothing is tried until that changes.</summary>
        bool IsUdpBlocked(NetworkPath? path);
        /// <summary>Asks the server for a session; null when that failed.</summary>
        /// <param name="failures">Attempts in a row that have failed on this network.</param>
        /// <param name="activity">Told what is being done, for the link table.</param>
        Task<ReliableSessionInfo?> OpenAsync(NetworkPath? path, bool bind, int failures, Action<string> activity, CancellationToken token);
        /// <summary>The connection was made, or could not be made, or was lost.</summary>
        void Report(NetworkPath? path, bool worked);
        /// <summary>Goes up when UDP works again after an outage.</summary>
        int UdpReturns { get; }
    }

    // MPRoam's direct UDP connections ("Reliable" beside the roam session): one more LiteNet connection per network interface,
    // each with a server session of its own, straight to one server port. New streams are shared out between them and the roam
    // session by LinkChooser, and like everywhere else a stream stays where it started. They come and go without affecting
    // the roam session, so they are deliberately not among _links. When one stops working while the roam session goes on, its
    // open streams go on as well: its packets travel inside the roam session then (DirectRelay) until the last stream has
    // ended, and a new direct connection is made for new streams.
    public partial class LiteNetMozClient
    {
        /// <summary>MOZ_CC_DEBUG=1: the state of every link each round.</summary>
        private static readonly bool DebugLinks = Environment.GetEnvironmentVariable("MOZ_CC_DEBUG") == "1";
        private const int DirectCheckMs = 250;
        private const int IdleDirectCheckMs = 1000;
        /// <summary>Without an answer for this long it is lost, whatever the roam session does.</summary>
        private const int DirectDisconnectMs = 10_000;
        // All of these come on top of two round trips; a ping goes out every second.
        /// <summary>No new streams after this long without an answer to the pings.</summary>
        private const int DirectSilentMs = 1_600;
        /// <summary>Nothing has arrived at all although the roam session answers: the streams move over.</summary>
        private const int DirectLostMs = 2_200;
        /// <summary>The same when that means losing the streams (older servers), or when something still arrives.</summary>
        private const int DirectSurelyLostMs = 4_500;
        /// <summary>The roam session counts as answering while something arrived this recently, and has for a moment.</summary>
        private const int RoamSilentMs = 2_000;
        private const int RoamSteadyMs = 1_500;
        /// <summary>A connection that ended sooner than this counts as a failed attempt.</summary>
        private const int DirectStableMs = 60_000;
        private static readonly TimeSpan DirectConnectTimeout = TimeSpan.FromSeconds(6);
        private static readonly int[] DirectRetrySeconds = { 2, 5, 10, 20, 30, 60, 120, 300 };

        /// <summary>Marks the peer of a direct connection until its link is known.</summary>
        private static readonly object DirectTag = new object();

        /// <summary>The direct connection of one interface, or the attempts to get one.</summary>
        private sealed class DirectSlot
        {
            public DirectSlot(NetworkPath? path) => Path = path;

            public NetworkPath? Path { get; }
            public volatile ReliableLink? Link;
            public Task<bool>? Attempt;
            public long NextAttempt;
            public long UpSince;
            public int Failures;
            public bool Blocked;
            public int UdpReturns;
            public volatile string State = "waiting";
            public volatile string Activity = "Connecting";

            public long RetryMs() =>
                (long)(DirectRetrySeconds[Math.Min(Failures, DirectRetrySeconds.Length - 1)] * 1000 * (0.8 + Random.Shared.NextDouble() * 0.4));
        }

        /// <summary>Replaced as a whole, only by DirectLoopAsync.</summary>
        private volatile DirectSlot[] _directSlots = Array.Empty<DirectSlot>();
        private volatile bool _directHighJitter;
        private readonly ConcurrentDictionary<ushort, TaskCompletionSource<(int Port, string Key, IPAddress? Address)?>> _directRequests = new();
        private int _lastDirectRequest;

        /// <summary>Set before Start to keep a direct UDP connection beside the roam session.</summary>
        internal IDirectSessionSource? DirectSessions { get; set; }

        /// <summary>Lost ones whose streams go on over the roam session; changed under _linkLock.</summary>
        private volatile ReliableLink[] _relayedLinks = Array.Empty<ReliableLink>();
        private long _roamAnswersSince;

        internal ReliableLink[] DirectLinks => _directSlots.Select(s => s.Link).OfType<ReliableLink>().Concat(_relayedLinks).ToArray();
        private bool IsDirectUp => _directSlots.Any(s => s.Link is { IsUp: true });

        /// <summary>Those that may get new streams: their distance is known, and they answer.</summary>
        private IEnumerable<ReliableLink> UsableDirectLinks()
        {
            foreach (DirectSlot slot in _directSlots)
                if (slot.Link is { IsUp: true, RttKnown: true } link && Interlocked.Read(ref link.GoneSince) == 0 &&
                    Environment.TickCount64 - Volatile.Read(ref link.LastPongMs) < DirectSilentMs + PingSlackMs + 2 * link.RttMs)
                    yield return link;
        }

        private static bool IsDirect(NetPeer peer) =>
            ReferenceEquals(peer.Tag, DirectTag) || LinkOf(peer) is { IsDirect: true };

        /// <summary>The user's jitter setting. The roam session's own flag also depends on its routes.</summary>
        internal bool DirectHighJitterPath
        {
            set
            {
                if (_directHighJitter == value)
                    return;
                _directHighJitter = value;
                foreach (ReliableLink link in DirectLinks)
                {
                    link.Peer.HighJitterPath = value;
                    SendProtocolHello(link.Peer);
                }
            }
        }

        /// <summary>The same client, but LiteNet events of the direct connection must not be taken for the roam session's.</summary>
        private sealed class DirectListener : INetEventListener
        {
            private readonly LiteNetMozClient _client;
            public DirectListener(LiteNetMozClient client) => _client = client;

            public void OnPeerConnected(NetPeer peer)
            {
                peer.Tag ??= DirectTag;
                peer.HighJitterPath = _client._directHighJitter;
                _client.SendProtocolHello(peer);
            }

            public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
            {
                if (_client._stop.IsCancellationRequested)
                    return;
                try
                {
                    _client.LoseDirect(peer, disconnectInfo.Reason.ToString());
                }
                catch (Exception ex)
                {
                    Logger.LogException(ex); // never into LiteNet
                }
            }

            public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod) =>
                _client.OnNetworkReceive(peer, reader, channelNumber, deliveryMethod);

            public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
            {
                if (LinkOf(peer) is not { } link)
                    return;
                Volatile.Write(ref link.LastPongMs, Environment.TickCount64);
                link.RttKnown = true;
            }

            public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
            public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) { }
            public void OnConnectionRequest(ConnectionRequest request) => request.Reject();
        }

        /// <summary>
        /// Asks the server over the roam session for a direct one; the punch information is the body of /InitLN. Null when it
        /// refused or did not answer.
        /// </summary>
        internal async Task<(int Port, string Key, IPAddress? Address)?> RequestDirectSessionAsync(byte[] punchInfo, TimeSpan timeout, CancellationToken token)
        {
            if (ActivePeer is not { } peer)
                return null;
            ushort id = (ushort)Interlocked.Increment(ref _lastDirectRequest);
            var answer = new TaskCompletionSource<(int, string, IPAddress?)?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _directRequests[id] = answer;
            try
            {
                peer.Send(ClientCommandUtils.BuildOpenDirectSessionCommand(id, punchInfo), DeliveryMethod.ReliableUnordered);
                return await Task.WhenAny(answer.Task, Task.Delay(timeout, token)) == answer.Task ? await answer.Task : null;
            }
            finally
            {
                _directRequests.TryRemove(id, out _);
            }
        }

        private void HandleDirectSession(byte[] packet)
        {
            if (ServerCommandUtils.TryReadDirectSession(packet, out ushort id, out int port, out string? key, out IPAddress? address) &&
                _directRequests.TryGetValue(id, out var waiting))
                waiting.TrySetResult(key == null || port == 0 ? null : (port, key, address));
        }

        private async Task DirectLoopAsync()
        {
            IDirectSessionSource source = DirectSessions!;
            using ConnectionActivity.Waiter pause = Activity.CreateWaiter();
            try
            {
                while (true)
                {
                    await pause.WaitAsync(DirectCheckMs, IdleDirectCheckMs, _stop.Token);
                    long now = Environment.TickCount64;
                    foreach (ReliableLink link in _links)
                        link.SampleTraffic(now);

                    if (DebugLinks)
                        foreach (ReliableLink link in _links.Concat(DirectLinks))
                        {
                            NetPeer p = link.Peer;
                            Logger.Log($"[CC] {(link.Relay != null ? "relayed" : link.IsDirect ? "direct" : "roam")} {p.CongestionState} cwnd={p.CongestionWindow:F0} inflight={p.CongestionInFlight} " +
                                $"bw={p.CongestionBandwidthMbit:F2}Mbit srtt={p.SmoothedAckRtt:F0} rtx={p.CongestionRetransmits} reorder={p.ReorderTolerantPath} heard={p.TimeSinceLastPacket}ms pong={now - Volatile.Read(ref link.LastPongMs)}ms " +
                                $"queues={string.Join(",", Enumerable.Range(0, ChannelsCount).Select(ch => p.GetPacketsCountInReliableQueue((byte)ch, true)))}");
                        }
                    if (ActivePeer is not { } roam || roam.TimeSinceLastPacket >= RoamSilentMs + PingSlackMs)
                        _roamAnswersSince = 0;
                    else if (_roamAnswersSince == 0)
                        _roamAnswersSince = now;
                    foreach (ReliableLink link in _relayedLinks)
                    {
                        link.SampleTraffic(now);
                        if (CountStreams(link) == 0)
                            LoseDirect(link.Peer, "its last stream has ended");
                    }

                    IReadOnlyList<(NetworkPath? Path, bool Bind)> paths = source.CurrentPaths;
                    List<DirectSlot> slots = _directSlots.Where(s => s.Link != null || s.Attempt != null ||
                        paths.Any(p => p.Path?.Key == s.Path?.Key)).ToList();
                    foreach ((NetworkPath? path, bool _) in paths)
                        if (!slots.Any(s => s.Path?.Key == path?.Key))
                            slots.Add(new DirectSlot(path));
                    lock (_linkLock)
                    {
                        // Not after End has collected the links.
                        _stop.Token.ThrowIfCancellationRequested();
                        _directSlots = slots.ToArray();
                    }
                    foreach (DirectSlot slot in slots)
                    {
                        int at = -1;
                        for (int i = 0; i < paths.Count && at < 0; i++)
                            at = paths[i].Path?.Key == slot.Path?.Key ? i : -1;
                        CheckDirect(source, slot, wanted: at >= 0, bind: at >= 0 && paths[at].Bind, now);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.LogException(ex);
            }
        }

        private void CheckDirect(IDirectSessionSource source, DirectSlot slot, bool wanted, bool bind, long now)
        {
            if (slot.Link is { } link)
            {
                link.SampleTraffic(now);
                if (now - slot.UpSince >= DirectStableMs)
                    slot.Failures = 0;
                slot.UdpReturns = source.UdpReturns;
                if (DirectDropReason(source, slot, link, now) is { } reason)
                {
                    if (!TryRelay(slot, link, reason, now))
                        LoseDirect(link.Peer, reason);
                }
                else if (bind)
                {
                    link.Socket.Pin(); // a second interface has appeared
                }
                slot.NextAttempt = now + slot.RetryMs();
                return;
            }

            if (slot.Attempt is { IsCompleted: false })
                return;
            if (slot.Attempt is { } attempt)
            {
                // Faulted attempts are logged where they happen.
                slot.Attempt = null;
                if (attempt is { IsCompletedSuccessfully: true, Result: true })
                    return; // and lost again already
                slot.NextAttempt = now + slot.RetryMs();
                slot.Failures++;
            }
            if (!wanted || Activity.Standby.IsAgreed)
                return; // the slot goes in the next round

            bool blocked = source.IsUdpBlocked(slot.Path);
            int returns = source.UdpReturns;
            if (slot.Blocked && !blocked || returns != slot.UdpReturns)
                (slot.Failures, slot.NextAttempt) = (0, 0); // UDP has come back: what failed before says nothing about it
            slot.UdpReturns = returns;
            slot.Blocked = blocked;
            if (blocked || now < slot.NextAttempt)
            {
                slot.State = blocked ? "blocked" : "waiting";
                return;
            }
            slot.State = "connect";
            slot.Attempt = ConnectDirectAsync(source, slot, bind);
        }

        private string? DirectDropReason(IDirectSessionSource source, DirectSlot slot, ReliableLink link, long now)
        {
            DirectPathUse use = source.Check(link.Path);
            if (use != DirectPathUse.Gone)
                link.GoneSince = 0;
            else if (link.GoneSince == 0)
                link.GoneSince = now; // no new streams from now on
            bool relayable = link.Session.OpenedInBand;
            bool roamAnswers = _roamAnswersSince != 0 && now - _roamAnswersSince >= RoamSteadyMs;
            if (link.GoneSince != 0 && (now - link.GoneSince >= GoneMs || relayable && roamAnswers))
                return "the interface is gone";
            // Answers to our pings count, not just anything that arrives: the server's own pings would otherwise keep a
            // connection over which nothing of ours gets through. When everything is silent, waiting may still save the streams.
            int slack = PingSlackMs;
            long silent = now - Math.Max(slot.UpSince, Volatile.Read(ref link.LastPongMs)) - 2 * link.RttMs - slack;
            if (roamAnswers && (silent >= DirectSurelyLostMs ||
                                relayable && silent >= DirectLostMs && link.Peer.TimeSinceLastPacket >= DirectLostMs + slack))
                return $"no answer for {silent / 1000.0:0.0} s while the roam session goes on";
            if (silent >= DirectDisconnectMs && !relayable)
                return "nothing of ours gets through";
            if (use == DirectPathUse.TurnedOff)
                return DrainReason(link, now + DrainMs, now);
            link.Draining = false;
            return null;
        }

        private async Task<bool> ConnectDirectAsync(IDirectSessionSource source, DirectSlot slot, bool bind)
        {
            var clock = Stopwatch.StartNew();
            ReliableSessionInfo? session = null;
            try
            {
                session = await source.OpenAsync(slot.Path, bind, slot.Failures, text => slot.Activity = text, _stop.Token);
                _stop.Token.ThrowIfCancellationRequested();
                if (session == null)
                    return false;
                ReliableLink? link = await OpenSessionAsync(session, DirectConnectTimeout, direct: true);
                if (link == null)
                {
                    Logger.Log($"[MPRoam] No direct UDP connection to {session.Server} over {session.Path?.Name ?? "the system's route"}.");
                    source.Report(session.Path, worked: false);
                    return false;
                }
                link.Peer.Tag = link;
                slot.UpSince = Environment.TickCount64;
                lock (_linkLock)
                {
                    if (_stop.IsCancellationRequested)
                    {
                        RetireLocked(link.Socket.Manager);
                        return false;
                    }
                    slot.Link = link;
                    UpdatePingInterval();
                }
                link.Traffic?.SocketOpened();
                source.Report(session.Path, worked: true);
                Logger.Log($"[MPRoam] Direct UDP connection to {session.Server} over {link.Name} after {clock.ElapsedMilliseconds} ms.");
                // Lost before it was registered: OnPeerDisconnected could not find it.
                if (!link.IsUp)
                    LoseDirect(link.Peer, "lost at once");
                return true;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                Logger.Log($"[MPRoam] The direct UDP connection failed: {ex.Message}");
                if (session != null)
                    source.Report(session.Path, worked: false);
                return false;
            }
        }

        private int CountStreams(ReliableLink link)
        {
            lock (Connections)
                return Connections.Values.Count(c => ReferenceEquals(c.Peer, link.Peer));
        }

        /// <summary>Lets the streams of a lost connection go on over the roam session. False when that is not possible.</summary>
        private bool TryRelay(DirectSlot slot, ReliableLink link, string reason, long now, bool failed = true)
        {
            int streams = CountStreams(link);
            if (!link.Session.OpenedInBand || streams == 0 || !link.IsUp || ActivePeer == null)
                return false;
            NetManager manager = link.Socket.Manager;
            IPEndPoint server = link.Peer.EndPoint;
            var relay = new DirectRelay(link.Session.Server.Port, () => ActivePeer, (data, start, length) => manager.InjectReceived(data, start, length, server));
            lock (_linkLock)
            {
                if (!ReferenceEquals(slot.Link, link))
                    return false;
                link.Relay = relay;
                _relayedLinks = _relayedLinks.Append(link).ToArray();
                slot.Link = null;
            }
            manager.SendOverride = relay.Send;
            relay.SendEmpty(); // the server may have more to send again than we do
            link.Peer.NotePathChange();
            if (failed && now - slot.UpSince < DirectStableMs)
                slot.Failures++;
            Logger.Log($"[MPRoam] The direct UDP connection over {link.Name} is gone ({reason}); its {streams} stream(s) go on over the roam session.");
            if (failed)
                DirectSessions?.Report(link.Path, worked: false);
            return true;
        }

        /// <summary>Its streams end with it, as in <see cref="LosePeer"/>; the roam session does not notice.</summary>
        private void LoseDirect(NetPeer peer, string reason, bool failed = true)
        {
            DirectSlot? slot;
            ReliableLink? lost;
            lock (_linkLock)
            {
                slot = _directSlots.FirstOrDefault(s => ReferenceEquals(s.Link?.Peer, peer));
                lost = slot?.Link ?? _relayedLinks.FirstOrDefault(l => ReferenceEquals(l.Peer, peer));
                if (lost == null || !lost.MarkClosed())
                    return;
                if (slot != null)
                    slot.Link = null;
                else
                    _relayedLinks = _relayedLinks.Where(l => !ReferenceEquals(l, lost)).ToArray();
                UpdatePingInterval();
            }
            MozLiteNetReliableConnection[] streams;
            lock (Connections)
                streams = Connections.Values.Where(c => ReferenceEquals(c.Peer, peer)).ToArray();
            foreach (MozLiteNetReliableConnection stream in streams)
                stream.Abort();
            lost.Traffic?.SocketClosed();
            if (slot != null && failed)
            {
                if (Environment.TickCount64 - slot.UpSince < DirectStableMs)
                    slot.Failures++;
                DirectSessions?.Report(lost.Path, worked: false);
            }
            Logger.Log($"[MPRoam] The {(slot == null ? "relayed" : "direct UDP")} connection over {lost.Name} is gone ({reason}); closed {streams.Length} stream(s).");
            Retire(lost.Socket.Manager); // also tells the server, if it can still hear us
            if (_links.Length == 0 && !IsDirectUp)
                ReportReconnecting(); // until now this connection has hidden that the roam session is lost
        }

        /// <summary>One row per direct connection, also while there is none.</summary>
        public void CollectDirectPeerStats(List<LinkStat> into)
        {
            DirectSlot[] slots = _directSlots;
            foreach (DirectSlot slot in slots)
            {
                string label = slots.Length > 1 && slot.Path != null ? "Direct " + slot.Path.Name : "Direct";
                if (slot.Link is { } link)
                {
                    // With several, the interface says more than the port, which is in the details.
                    into.Add(DescribeLink(link, label + (slots.Length > 1 ? string.Empty : ":" + link.Peer.EndPoint.Port)));
                    continue;
                }
                string state = slot.State;
                into.Add(new LinkStat("direct" + slot.Path?.Key, label, state, 0, 0, false, new[]
                {
                    ("Status", state switch
                    {
                        "blocked" => "UDP seems to be blocked on this network. Tried again when the network changes or the server answers over UDP",
                        "connect" => slot.Activity,
                        _ => "Not connected; tried again later"
                    }),
                    ("Protocol", "UDP, straight to one server port"),
                    ("Network", slot.Path?.ToString() ?? "The system's route")
                }));
            }
            foreach (ReliableLink link in _relayedLinks)
                into.Add(DescribeLink(link, "Direct " + (slots.Length > 1 ? link.Name : ":" + link.Peer.EndPoint.Port)));
        }

        /// <summary>The direct connections' channels, each connection's below a separator; nothing while there is none.</summary>
        public void CollectDirectChannelStats(List<LinkStat> into)
        {
            foreach (ReliableLink link in DirectLinks)
            {
                into.Add(LinkStat.Separator("direct-separator" + link.Id));
                for (int ch = 0; ch < ChannelsCount; ch++)
                {
                    int streams;
                    lock (link.Channels)
                        streams = link.Channels[ch];
                    into.Add(DescribeChannel($"d{link.Id}-", ch, streams, link.Peer.GetPacketsCountInReliableQueue((byte)ch, true),
                        Interlocked.Read(ref link.ChannelTx[ch]), Interlocked.Read(ref link.ChannelRx[ch]), $"Direct UDP connection over {link.Name}"));
                }
            }
        }
    }
}
