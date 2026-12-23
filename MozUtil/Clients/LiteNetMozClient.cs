using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using MihaZupan;
using MozUtil.NatUtils;
using MozUtil.Types;
using STUN;

namespace MozUtil.Clients
{
    //public static class NMHolder
    //{
    //   volatile public static List<NetManager> _NetManagers = new List<NetManager>();
    //   //volatile public static List<NetPeer> _Peers = new List<NetPeer>();
    //   //volatile public static List<NetPeer> _Peers = new List<NetPeer>();
    //}
    public partial class LiteNetMozClient : INetEventListener, IMozClient, IDisposable
    {
        internal readonly Dictionary<ushort, MozLiteNetReliableConnection> Connections =
           new Dictionary<ushort, MozLiteNetReliableConnection>();

        internal readonly ConcurrentDictionary<ushort, RelayManager> UdpRelaySessionsByConID = new();
        private ushort _nextConnectionID = 1;

        private readonly object _orphanTrafficLock = new object();
        private readonly Dictionary<ushort, long> _lastOrphanCloseRequest = new Dictionary<ushort, long>();
        // Streams closed locally (or by the server) keep receiving whatever was already in flight in the
        // reliable window. That tail is expected and must not count as a server-side flood.
        private readonly Dictionary<ushort, long> _recentlyClosedStreams = new Dictionary<ushort, long>();
        private static readonly TimeSpan OrphanDrainGrace = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ClosedStreamMemory = TimeSpan.FromSeconds(75);
        private long _orphanPrunedAt;
        private DateTime _orphanTrafficWindowStart = DateTime.UtcNow;
        private long _orphanTrafficBytes;
        private int _orphanFloodStopped;
        private int _protocolIncompatible;
        private const long OrphanTrafficLimitBytes = 1024 * 1024;
        private static readonly TimeSpan OrphanTrafficWindow = TimeSpan.FromSeconds(5);

        private readonly ConcurrentDictionary<byte, SubTunInfo> udpRelaysDictionary = new ConcurrentDictionary<byte, SubTunInfo>();//key is ID.
        private HttpToSocks5Proxy HttpProxy;
        internal NetManager LiteNetManager;
        private volatile bool _reorderTolerantPath;

        // Payload bytes per LiteNet channel (both directions), for the live link table.
        private readonly long[] _channelTx = new long[256];
        private readonly long[] _channelRx = new long[256];

        /// <summary>Left column for direct (non-roaming) LiteNet: one row per connection, with its interface when there are several.</summary>
        public void CollectPeerStats(List<LinkStat> into)
        {
            ReliableLink[] links = _links;
            foreach (ReliableLink link in links)
                into.Add(DescribeLink(link, (links.Length > 1 || link.Socket.Bound ? link.Path?.Name : null) + ":" + link.Peer.EndPoint.Port, links.Length > 1));
            if (links.Length > 0 || LiteNetManager is not { } manager)
                return;
            var peers = new List<NetPeer>(2);
            manager.GetPeersNonAlloc(peers, ConnectionState.Any);
            foreach (NetPeer peer in peers)
            {
                string text = peer.ConnectionState == ConnectionState.Outgoing ? "connect" : "down";
                into.Add(new LinkStat("o" + peer.Id, ":" + peer.EndPoint.Port, text,
                    peer.Statistics.BytesSent, peer.Statistics.BytesReceived, false, new[]
                    {
                        ("Status", text == "connect" ? "Connecting" : "Not connected"),
                        ("Server IP", LinkStat.DescribeEndPoint(peer.EndPoint)),
                        ("Protocol", "UDP")
                    }));
            }
        }

        /// <param name="several">There are other links, so that silence means something (see ReliableLink.IsResponding).</param>
        private static LinkStat DescribeLink(ReliableLink link, string label, bool several = true)
        {
            NetPeer peer = link.Peer;
            bool silent = several && !link.IsResponding;
            string text = link.Relay != null ? "relayed" : link.Draining ? "closing" : silent ? "silent"
                : peer.RoundTripTime > 0 ? peer.RoundTripTime + "ms" : "<1ms";
            int streams = 0;
            lock (link.Channels)
                foreach (short count in link.Channels)
                    streams += count;
            string status = link.Relay != null ? "Lost. Its open connections go on over the MPRoam session" : link.Draining ? "Closing once its open connections end"
                : silent ? "No answer at the moment" : $"Connected, {text} round trip";
            return new LinkStat("p" + link.Id, label, text, peer.Statistics.BytesSent, peer.Statistics.BytesReceived,
                link.IsUp && !link.Draining && link.Relay == null, new[]
                {
                    ("Status", status),
                    ("Server IP", LinkStat.DescribeEndPoint(peer.EndPoint)),
                    ("Protocol", link.IsDirect ? "UDP, straight to one server port" : "UDP"),
                    ("Network", LinkStat.DescribeNetwork(link.Path, peer.EndPoint.AddressFamily)),
                    ("Carries", streams == 1 ? "1 open connection" : streams + " open connections")
                });
        }

        private static LinkStat DescribeChannel(string keyPrefix, int channel, int streams, int queued, long tx, long rx, string? belongsTo)
        {
            var details = new List<(string, string)>(3);
            if (belongsTo != null)
                details.Add(("Part of", belongsTo));
            details.Add(("Carries", streams == 1 ? "1 open connection" : streams + " open connections"));
            details.Add(("Waiting", queued == 1 ? "1 packet to send" : queued + " packets to send"));
            return new LinkStat(keyPrefix + channel, "ch" + channel, queued > 0 ? $"{streams}c q{queued}" : $"{streams}c", tx, rx,
                streams > 0 || queued > 0, details.ToArray());
        }

        /// <summary>Right column for Reliable/MZRoam: one row per LiteNet channel (open streams, send queue, payload bytes).</summary>
        public void CollectChannelStats(List<LinkStat> into)
        {
            var streams = new int[ChannelsCount];
            var queued = new int[ChannelsCount];
            foreach (ReliableLink link in _links)
            {
                lock (link.Channels)
                    for (int ch = 0; ch < ChannelsCount; ch++)
                        streams[ch] += link.Channels[ch];
                for (int ch = 0; ch < ChannelsCount; ch++)
                    queued[ch] += link.Peer.GetPacketsCountInReliableQueue((byte)ch, true);
            }
            for (int ch = 0; ch < ChannelsCount; ch++)
                into.Add(DescribeChannel("c", ch, streams[ch], queued[ch], Interlocked.Read(ref _channelTx[ch]),
                    Interlocked.Read(ref _channelRx[ch]), belongsTo: null));
        }

        /// <summary>Application bytes moved over the main session's channels in both directions, without resends.</summary>
        public long DeliveredBytes
        {
            get
            {
                long total = 0;
                for (int ch = 0; ch < _channelRx.Length; ch++)
                    total += Interlocked.Read(ref _channelRx[ch]) + Interlocked.Read(ref _channelTx[ch]);
                return total;
            }
        }

        /// <summary>MPRoam: the server peer is reached over striped stream routes (see NetPeer.ReorderTolerantPath).</summary>
        public void SetReorderTolerantPath(bool tolerant)
        {
            _reorderTolerantPath = tolerant;
            foreach (NetPeer peer in ConnectedPeers())
                peer.ReorderTolerantPath = tolerant;
        }

        private volatile bool _highJitterPath;

        /// <summary>
        /// "High-jitter link" switch: the sender congestion control tolerates hundreds of ms of delay jitter
        /// (NetPeer.HighJitterPath) for uploads, and the hello asks the server to do the same for downloads.
        /// Setting it while connected applies at once: the peer flag changes and the hello is sent again (servers
        /// re-read the capabilities on every hello; older servers ignore the bit).
        /// </summary>
        public bool HighJitterPath
        {
            get => _highJitterPath;
            set
            {
                if (_highJitterPath == value)
                    return;
                _highJitterPath = value;
                List<NetPeer> peers = ConnectedPeers();
                if (peers.Count == 0)
                    return;
                foreach (NetPeer peer in peers)
                {
                    peer.HighJitterPath = value;
                    SendProtocolHello(peer);
                }
                Logger.Log($"High-jitter link mode {(value ? "on" : "off")}.");
            }
        }

        /// <summary>Raised once per connection when the ping RTTs show sustained high jitter while the mode is off.</summary>
        public event EventHandler<JitterReport>? HighJitterSuggested;

        private void SendProtocolHello(NetPeer peer)
        {
            // Safe for legacy servers: command switches use a default branch for unknown values.
            peer.Send(ClientCommandUtils.BuildProtocolHelloCommand(
                (IsDirect(peer) ? _directHighJitter : _highJitterPath) ? MozProtocolCapabilities.HighJitterPath : MozProtocolCapabilities.None),
                DeliveryMethod.ReliableUnordered);
        }
        private System.Threading.Timer? _ccDebugTimer;
        private long _ccDebugLastBytes;

        /// <summary>MOZ_CC_DEBUG=1: log the server peer's sender congestion state every 500 ms while data flows (uploads).</summary>
        private void StartCongestionDebugLog()
        {
            if (Environment.GetEnvironmentVariable("MOZ_CC_DEBUG") != "1")
                return;
            _ccDebugTimer = new System.Threading.Timer(_ =>
            {
                if (_stop.IsCancellationRequested) { _ccDebugTimer?.Dispose(); return; }
                long bytes = NetStats.BytesSent;
                long delta = bytes - _ccDebugLastBytes;
                _ccDebugLastBytes = bytes;
                if (delta <= 0) return;
                foreach (NetPeer p in ConnectedPeers())
                    Logger.Log($"[CC] {LinkOf(p)?.Path?.Name} t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} sent={delta * 2 / 1024}KB/s state={p.CongestionState} cwnd={p.CongestionWindow:F0} inflight={p.CongestionInFlight} " +
                               $"bw={p.CongestionBandwidthMbit:F1}Mbit minrtt={p.CongestionMinRtt:F1} srtt={p.SmoothedAckRtt:F1} pkts={p.NetManager.Statistics.PacketsSent} rtx={p.CongestionRetransmits} fast={p.CongestionFastRetransmits} reo={p.CongestionReorderWindowMs:F0}ms mtu={p.Mtu}");
            }, null, 500, 500);
        }
        private TcpListener TcpServer;

        public LiteNetMozClient(IPEndPoint LocalEP, IPEndPoint ServerEP, byte MaxChannelCount,
           int TcpListenPort = 64900, int HttpProxyListenPort = 63899, int maxConRetires = 5, int MtProxyListenPort = -1)
        {
            LocalEndPoint = LocalEP;
            ServerEndPoint = ServerEP;
            _TcpListenPort = TcpListenPort;
            _HttpListenPort = HttpProxyListenPort;
            MaxConnectionRetries = maxConRetires;
            ChannelsCount = MaxChannelCount;
            if (MtProxyListenPort == -1)
            {
                MtProxyListenPort = TcpListenPort - 50;
            }
            _MtSrvPort = MtProxyListenPort;
            //MaxOutboundPackets = (int)Math.Ceiling((double)(32 / ChannelsCount));
            MaxOutboundPackets = 50;
        }

        public int DisconnectTimeout { get; set; } = 20000;
        public int symmetricConnectionClientCount { get; set; } = 100;
        public byte ChannelsCount { get; } = 16;

        private int _HttpListenPort;
        public int HttpListenPort { get { return _HttpListenPort; } }

        private int _MtSrvPort;

        public int MtServerPort
        {
            get { return _MtSrvPort; }
            set { _MtSrvPort = value; }
        }

        public bool isRunning => _links.Length > 0 || LiteNetManager?.IsRunning == true;
        public int ConnectiounsCount => Connections.Count;
        public int MaxOutboundPackets { get; set; }
        public ushort ServerProtocolVersion { get; private set; } = MozProtocol.LegacyVersion;
        public ushort ServerMinimumProtocolVersion { get; private set; } = MozProtocol.LegacyVersion;
        public MozProtocolCapabilities ServerCapabilities { get; private set; } = MozProtocolCapabilities.None;
        /// <summary>The server's LiteNet protocol hello arrived (LiteNet's receive thread).</summary>
        public event EventHandler<MozProtocolCapabilities>? ServerCapabilitiesReceived;
        /// <summary>MPRoam: LiteNet's direct way onto the stream routes. Set before Start.</summary>
        public INetOutboundPath? OutboundPath { get; set; }
        public event EventHandler<int>? LatencyUpdate;
        public event EventHandler<StatusResult>? StatusUpdate;
        public event EventHandler<Tuple<int, int, int>>? PortsChanged;
        public event EventHandler<ServerStatusInformation>? ServerStatusInformationUpdated;
        public event EventHandler? HttpKeepAliveRequested;
        public event EventHandler<SubTunInfo>? SubTunCreated;//only newly created ones.
        public bool EnableServerStatusInformationStreamingForPeer(int PeerID = -1, int interval = 1000)
        {
            try
            {
                _serverStatsInterval = interval; // asked for again after a reconnect
                if (ActivePeer == null)
                    throw new InvalidOperationException("The server is not connected.");
                if (interval > 0)
                    RequestServerStats();
                else if (_statsLink is { IsUp: true } asked)
                    asked.Peer.Send(ClientCommandUtils.BuildServerStatsRequestCommand(interval), DeliveryMethod.ReliableUnordered);
                if (interval <= 0)
                    _statsLink = null;
            }
            catch (Exception ex)
            {
                Logger.LogException(ex);
                return false;
            }
            return true;
        }
        public bool RequestNewRelayFromServer(SubTunInfo TunInformation)
        {
            try
            {
                NetPeer peer = ActivePeer ??
                               throw new InvalidOperationException("The server is not connected.");
                byte[] SendBuffer = ClientCommandUtils.BuildRelayRequestCommand(TunInformation);
                peer.Send(SendBuffer, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                Logger.LogException(ex);
                return false;
            }
            return true;
        }
        public IPEndPoint LocalEndPoint { get; private set; }

        public IPEndPoint ServerEndPoint { get; private set; }

        private int _TcpListenPort;
        public int TcpListenPort
        {
            get { return _TcpListenPort; }
        }

        //public int UdpListenPort { get; }

        public int MaxConnectionRetries { get; set; } = 20;

        public ushort AllocateConnectionId()
        {
            lock (Connections)
            {
                ushort id = _nextConnectionID;
                if (id == ushort.MaxValue) id = 1;
                while (Connections.ContainsKey(id) || UdpRelaySessionsByConID.ContainsKey(id))
                {
                    id++;
                    if (id == ushort.MaxValue) id = 1;
                }
                _nextConnectionID = (ushort)(id + 1);
                return id;
            }
        }

        public SubTunInfo CreateNewUdpRelay(string DestEp, ushort DestPort, int LPort)
        {
            return CreateNewRelay(DestEp, DestPort, LPort, TunType.CustomUdpTun);
        }

        public SubTunInfo CreateNewRelay(string DestEp, ushort DestPort, int LPort, TunType relayType)
        {
            SubTunInfo inf = new SubTunInfo();
            byte id = 1;
            for (int i = 1; i < 256; i++)
            {
                if (udpRelaysDictionary.Keys.Contains(id))
                {
                    id++;
                }
                else
                {
                    break;
                }
                if (i >= 255)
                {
                    inf.Status = TunStatus.Failed;
                    Logger.Log("Can't make any more tunnels, consider killing one.");
                    return inf;
                }
            }
            inf.DestinationHostName = DestEp;
            inf.DestinationPort = DestPort;
            inf.LocalEndpoint = new IPEndPoint(IPAddress.Loopback, LPort);
            inf.Status = TunStatus.Requesting;
            inf.Type = relayType;
            inf.ID = id;

            RelayManager manager = new RelayManager(this, inf);
            inf.RelayManager = manager;

            // Start the local listener loop
            manager.Start();

            udpRelaysDictionary[id] = inf;
            SubTunCreated?.Invoke(this, inf);
            return inf;
        }
        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber,
           DeliveryMethod deliveryMethod)
        {
            // An exception that reached LiteNet would leave the packet undelivered, and the channel silent from then on.
            try
            {
                HandleReceived(peer, reader, channelNumber, deliveryMethod);
            }
            catch (Exception ex)
            {
                Logger.LogException(ex);
            }
        }

        private void HandleReceived(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            ReliableLink? from = LinkOf(peer);
            var packet = new ReadOnlySpan<byte>(reader.RawData, reader.UserDataOffset, reader.UserDataSize);
            if (deliveryMethod != DeliveryMethod.Unreliable && packet.Length >= 2 && BitConverter.ToUInt16(packet) is var stream && stream != 0)
            {
                Interlocked.Add(ref (from is { IsDirect: true } ? from.ChannelRx : _channelRx)[channelNumber], packet.Length);
                from?.AddRx(packet.Length);
                HandleStreamData(peer, stream, channelNumber, packet.Slice(2));
                return;
            }
            byte[] RecData = packet.ToArray();
            if (deliveryMethod == DeliveryMethod.Unreliable && DirectRelay.TryReadPort(RecData, out int directPort))
            {
                from?.AddRx(RecData.Length);
                foreach (ReliableLink relayed in _relayedLinks)
                    if (relayed.Session.Server.Port == directPort)
                        relayed.Relay?.Receive(RecData);
                return;
            }
            Interlocked.Add(ref (from is { IsDirect: true } ? from.ChannelRx : _channelRx)[channelNumber], RecData.Length);
            from?.AddRx(RecData.Length);
            if (RecData.Length < 2)
            {
                Logger.Log($"Discarded malformed LiteNet packet ({RecData.Length} byte(s)).");
                return;
            }
            if (deliveryMethod == DeliveryMethod.Unreliable)
            {
                if (RecData.Length >= 2)
                {
                    ushort conID = BitConverter.ToUInt16(RecData, 0);
                    if (UdpRelaySessionsByConID.TryGetValue(conID, out var relayManager))
                    {
                        Activity.Note();
                        relayManager.HandleIncomingUnreliablePacket(conID, RecData[2..]);
                    }
                }
                return;
            }
            //Logger.Log($"Client received {RecData.Length - 2} ({RecData.Length}) bytes of data from the server");
            ushort ConID = BitConverter.ToUInt16(RecData, 0);
            if (ConID == 0)
            {
                if (RecData.Length < 4)
                {
                    Logger.Log($"Discarded malformed LiteNet control packet ({RecData.Length} byte(s)).");
                    return;
                }
                ConID = BitConverter.ToUInt16(RecData, 2);
                if (ConID == 0)//Server commands over UDP
                {
                    if (RecData.Length < 6)
                    {
                        Logger.Log($"Discarded malformed LiteNet server command ({RecData.Length} byte(s)).");
                        return;
                    }
                    ushort ServerCommandValue = BitConverter.ToUInt16(RecData, 4);
                    ServerCommands ServerCommand = (ServerCommands)((int)ServerCommandValue);
                    switch (ServerCommand)
                    {
                        case ServerCommands.ServerStatusUpdate:
                            ServerStatusInformation SSI = ServerCommandUtils.ServerStatusInformationFromBytes(RecData, 6);
                            ServerStatusInformationUpdated?.Invoke(this, SSI);
                            break;
                        case ServerCommands.EndToEndPipeCreationResult:
                            if (RecData[6] == 255)//MtProtoDesu
                            {
                                MREForMtProtoCreation.Set();
                                //Console.Beep(2500, 100);

                                //Console.Beep();
                            }
                            break;
                        case ServerCommands.KeepAlive:
                            HttpKeepAliveRequested?.Invoke(this, EventArgs.Empty);
                            break;
                        case ServerCommands.UdpRelayResult:
                            //key is the next byte.
                            byte RelayKey = RecData[6];
                            //and result is the next. 0 for rejection and 255 for acceptance.
                            byte ResultVal = RecData[7];
                            if (!udpRelaysDictionary.TryGetValue(RelayKey, out SubTunInfo? tunnel))
                                break;
                            if (ResultVal == 0)
                                tunnel.Status = TunStatus.Rejected;
                            else if (ResultVal == 255)
                                tunnel.Status = TunStatus.Connected;
                            else
                            {
                                //Unknown so far
                                Logger.Log($"Unknown relay creation result: {ResultVal}");
                                tunnel.Status = TunStatus.Failed;
                            }

                            break;
                        case ServerCommands.DirectSession:
                            HandleDirectSession(RecData);
                            break;
                        case ServerCommands.ProtocolHello:
                            if (MozProtocol.TryReadHello(RecData, 6, out var version, out var minimumVersion,
                                out var capabilities))
                            {
                                if (!MozProtocol.IsCompatible(version, minimumVersion))
                                {
                                    Logger.Log($"Server protocol range v{minimumVersion}-v{version} is incompatible " +
                                               $"with client range v{MozProtocol.MinimumVersion}-v{MozProtocol.CurrentVersion}.");
                                    Interlocked.Exchange(ref _protocolIncompatible, 1);
                                    StatusUpdate?.Invoke(this, StatusResult.UDPError);
                                    peer.Disconnect();
                                    break;
                                }

                                if (IsDirect(peer))
                                    break; // the same server, and its routes are the roam session's business

                                ServerProtocolVersion = version;
                                ServerMinimumProtocolVersion = minimumVersion;
                                ServerCapabilities = capabilities;
                                Logger.Log($"Negotiated Moz protocol v{version} (minimum v{minimumVersion}); " +
                                           $"server capabilities: {capabilities}.");
                                ServerCapabilitiesReceived?.Invoke(this, capabilities);
                            }
                            else
                            {
                                Logger.Log("Ignored malformed Moz protocol hello from server.");
                            }
                            break;
                        default:
                            break;
                    }
                }
                else
                {
                    // One lookup: the local program may close the connection at the same moment, and an exception here would
                    // leave the packet undelivered in LiteNet, which then delivers nothing on this channel any more.
                    MozLiteNetReliableConnection? closing;
                    lock (Connections) Connections.TryGetValue(ConID, out closing);
                    if (closing != null)
                    {
                        // Over another peer it is about a stream whose own peer the server has lost: not an orderly end.
                        if (ReferenceEquals(closing.Peer, peer))
                            closing.CloseAfterPendingData();
                        else
                            closing.Abort();
                        Logger.Log($"Connection {ConID} Closed by the server.");
                    }
                }
            }
        }

        private void HandleStreamData(NetPeer peer, ushort ConID, byte channelNumber, ReadOnlySpan<byte> data)
        {
            // Only queued here: this is LiteNet's receive thread, and waiting for one local program to take its data
            // would stop every other connection, the ACKs and the pings (see MozLiteNetReliableConnection.QueueToClient).
            MozLiteNetReliableConnection? target;
            lock (Connections) Connections.TryGetValue(ConID, out target);
            if (target != null && !ReferenceEquals(target.Peer, peer))
            {
                target.Abort(); // an old server moved it to another peer, and what was under way is missing
                target = null;
            }
            if (target == null)
                HandleOrphanedPayload(peer, ConID, channelNumber, data.Length);
            else
            {
                Activity.Note();
                target.QueueToClient(data);
            }
        }

        private void HandleOrphanedPayload(NetPeer peer, ushort connectionId, byte channelNumber, int payloadBytes)
        {
            var now = DateTime.UtcNow;
            var nowTicks = now.Ticks;
            var shouldSendClose = false;
            var shouldStopTunnel = false;
            long windowBytes;

            lock (_orphanTrafficLock)
            {
                if (now - _orphanTrafficWindowStart >= OrphanTrafficWindow)
                {
                    _orphanTrafficWindowStart = now;
                    _orphanTrafficBytes = 0;
                }

                PruneOrphanBookkeeping(nowTicks);
                bool draining = _recentlyClosedStreams.TryGetValue(connectionId, out var closedAt) &&
                                nowTicks - closedAt < OrphanDrainGrace.Ticks;
                if (!draining)
                    _orphanTrafficBytes += Math.Max(0, payloadBytes);
                windowBytes = _orphanTrafficBytes;

                if (!_lastOrphanCloseRequest.TryGetValue(connectionId, out var lastRequest) ||
                    nowTicks - lastRequest >= TimeSpan.TicksPerSecond)
                {
                    _lastOrphanCloseRequest[connectionId] = nowTicks;
                    shouldSendClose = true;
                }

                shouldStopTunnel = Connections.Count == 0 &&
                    windowBytes >= OrphanTrafficLimitBytes &&
                    Interlocked.CompareExchange(ref _orphanFloodStopped, 1, 0) == 0;
            }

            if (shouldSendClose)
            {
                var closeRequest = new byte[4];
                BitConverter.GetBytes(connectionId).CopyTo(closeRequest, 2);
                peer.Send(closeRequest, channelNumber, DeliveryMethod.ReliableUnordered);
            }

            if (!shouldStopTunnel)
                return;

            Logger.Log($"Stopped tunnel after receiving {windowBytes} bytes for closed connection(s) " +
                       $"within {OrphanTrafficWindow.TotalSeconds:0} seconds while no local proxy connections were active. " +
                       "The server did not stop the closed stream.");
            StatusUpdate?.Invoke(this, StatusResult.UDPError);
            _peerLost.Release(); // RunSessionAsync ends the connection
        }
        private void PruneOrphanBookkeeping(long nowTicks)
        {
            // Caller holds _orphanTrafficLock. Streams stay listed long enough for CloseForgottenStreams: LiteNet needs 20 s
            // to notice a lost server, and the same session is tried for 40 s more.
            if (nowTicks - _orphanPrunedAt < 5 * TimeSpan.TicksPerSecond)
                return;
            _orphanPrunedAt = nowTicks;
            foreach (ushort key in _recentlyClosedStreams.Where(x => nowTicks - x.Value >= ClosedStreamMemory.Ticks)
                         .Select(x => x.Key).ToList())
                _recentlyClosedStreams.Remove(key);
            foreach (ushort key in _lastOrphanCloseRequest.Where(x => nowTicks - x.Value >= OrphanDrainGrace.Ticks)
                         .Select(x => x.Key).ToList())
                _lastOrphanCloseRequest.Remove(key);
        }

        internal void RememberClosedStream(ushort id)
        {
            lock (_orphanTrafficLock)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                _recentlyClosedStreams[id] = nowTicks;
                PruneOrphanBookkeeping(nowTicks);
            }
        }

        public void OnPeerConnected(NetPeer peer)
        {
            Logger.Log("Peer con");
            peer.ReorderTolerantPath = _reorderTolerantPath;
            peer.HighJitterPath = _highJitterPath;
            SendProtocolHello(peer);
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (_stop.IsCancellationRequested) return;
            try
            {
                if (_links.Length == 1 && ReferenceEquals(peer, _links[0].Peer))
                    Logger.Log($"Disconnected from the server: {disconnectInfo.Reason}");
                LosePeer(peer);
            }
            catch (Exception ex)
            {
                Logger.LogException(ex); // never into LiteNet
            }
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            if (socketError == SocketError.TimedOut) StatusUpdate?.Invoke(this, StatusResult.UDPError);
            Logger.Log($"LiteNetError: {socketError}");
            //throw new NotImplementedException();
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader,
           UnconnectedMessageType messageType)
        {
            //Unconnected channel index one byte (0-255) (Not inclusive, 255 for punch and 0 for control)
            //Unconnected channel control done over reliable channels (Creation/Destruction)
            // NAH, moved to "Connected" but using "Unreliable"
            Logger.Log("Unconmsg");

            //True udp packet (Shadowsocks, wireguard, etc)
            //throw new NotImplementedException();
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            //Logger.Log("NetLatUp "+latency);
            //Logger.Log($"Latency: {latency * 2} PL%:{peer.Statistics.PacketLossPercent}");
            //throw new NotImplementedException();
            ReliableLink? link = LinkOf(peer);
            if (link != null)
                link.RttKnown = true;
            if (link == null || ReferenceEquals(link, NearestLink()))
                LatencyUpdate?.Invoke(link?.Id ?? peer.Id, latency);
            // LiteNet reports half the ping round trip.
            if (!_highJitterPath && !Activity.Standby.Wanted && link?.Jitter.Add(latency * 2) is JitterReport report)
            {
                Logger.Log($"High jitter detected: median RTT {report.MedianRttMs} ms, spread {report.SpreadMs} ms " +
                           $"(10th-90th percentile of {report.Samples} pings).");
                HighJitterSuggested?.Invoke(this, report);
            }
        }

        public void OnConnectionRequest(ConnectionRequest request)
        {
            Logger.Log("ConReq");

            //throw new NotImplementedException();
        }

        ManualResetEvent MREForMtProtoCreation = new ManualResetEvent(false);
        internal void Con_DataAvailable(object sender, MozPacket e)
        {
            var stream = (MozLiteNetReliableConnection)sender;
            NetPeer? peer = stream.Peer;
            byte[]? rawData = e.RawData;
            if (rawData == null || peer == null || peer.ConnectionState != ConnectionState.Connected)
                return;
            Activity.Note();
            try
            {
                // A stream-close frame is control traffic. Sending it through the ordered
                // payload lane can leave cancellation stuck behind queued application data.
                bool isClose = e.Length == 4 && BitConverter.ToUInt16(rawData, e.StartIndex) == 0 &&
                               BitConverter.ToUInt16(rawData, e.StartIndex + 2) != 0;
                peer.Send(rawData, e.StartIndex, e.Length, e.ChannelID,
                    isClose ? DeliveryMethod.ReliableUnordered : DeliveryMethod.ReliableOrdered);
                ReliableLink? link = LinkOf(peer);
                Interlocked.Add(ref (link is { IsDirect: true } ? link.ChannelTx : _channelTx)[e.ChannelID], e.Length);
                link?.AddTx(e.Length);
                stream.NoteTraffic(e.Length);
            }
            catch (Exception ex)
            {
                Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
            }
        }

        internal void Con_ConnectionClosed(object? sender, ushort e)
        {
            lock (Connections)
            {
                Connections.Remove(e);
            }
            RememberClosedStream(e);
            var stream = (MozLiteNetReliableConnection)sender!;
            ReleaseChannel(stream.Peer, stream.BoundChannelID);
        }
    }
}
