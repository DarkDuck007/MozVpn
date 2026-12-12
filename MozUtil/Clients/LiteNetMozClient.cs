using System;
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
    public class LiteNetMozClient : INetEventListener, IMozClient, IDisposable
    {
        private Task _EventCaller;
        internal volatile Dictionary<byte, short> ChannelConnectionCount = new Dictionary<byte, short>();

        internal volatile Dictionary<ushort, MozLiteNetReliableConnection> Connections =
           new Dictionary<ushort, MozLiteNetReliableConnection>();

        internal readonly Dictionary<ushort, RelayManager> UdpRelaySessionsByConID = new();
        private ushort _nextConnectionID = 1;

        private readonly object _orphanTrafficLock = new object();
        private readonly Dictionary<ushort, long> _lastOrphanCloseRequest = new Dictionary<ushort, long>();
        // Streams closed locally (or by the server) keep receiving whatever was already in flight in the
        // reliable window. That tail is expected and must not count as a server-side flood.
        private readonly Dictionary<ushort, long> _recentlyClosedStreams = new Dictionary<ushort, long>();
        private static readonly TimeSpan OrphanDrainGrace = TimeSpan.FromSeconds(15);
        private DateTime _orphanTrafficWindowStart = DateTime.UtcNow;
        private long _orphanTrafficBytes;
        private int _orphanFloodStopped;
        private int _protocolIncompatible;
        private const long OrphanTrafficLimitBytes = 1024 * 1024;
        private static readonly TimeSpan OrphanTrafficWindow = TimeSpan.FromSeconds(5);

        private volatile Dictionary<byte, SubTunInfo> udpRelaysDictionary = new Dictionary<byte, SubTunInfo>();//key is ID.
        private HttpToSocks5Proxy HttpProxy;
        internal NetManager LiteNetManager;
        private volatile bool _reorderTolerantPath;

        // Payload bytes per LiteNet channel (both directions), for the live link table.
        private readonly long[] _channelTx = new long[256];
        private readonly long[] _channelRx = new long[256];

        /// <summary>Left column for direct (non-roaming) LiteNet: the server peer itself.</summary>
        public void CollectPeerStats(List<LinkStat> into)
        {
            NetManager? manager = LiteNetManager;
            if (manager == null)
                return;
            var peers = new List<NetPeer>(2);
            manager.GetPeersNonAlloc(peers, ConnectionState.Any);
            foreach (NetPeer peer in peers)
            {
                ConnectionState state = peer.ConnectionState;
                string text = state switch
                {
                    ConnectionState.Connected => peer.RoundTripTime > 0 ? peer.RoundTripTime + "ms" : "<1ms",
                    ConnectionState.Outgoing => "connect",
                    ConnectionState.ShutdownRequested => "closing",
                    ConnectionState.EndPointChange => "moving",
                    _ => "down"
                };
                into.Add(new LinkStat("p" + peer.Id, ":" + peer.EndPoint.Port, text,
                    peer.Statistics.BytesSent, peer.Statistics.BytesReceived, state == ConnectionState.Connected));
            }
        }

        /// <summary>Right column for Reliable/MZRoam: one row per LiteNet channel (open streams, send queue, payload bytes).</summary>
        public void CollectChannelStats(List<LinkStat> into)
        {
            NetManager? manager = LiteNetManager;
            NetPeer? peer = null;
            if (manager != null)
            {
                var peers = new List<NetPeer>(1);
                manager.GetPeersNonAlloc(peers, ConnectionState.Connected);
                if (peers.Count > 0)
                    peer = peers[0];
            }
            var streams = new short[ChannelsCount];
            lock (ChannelConnectionCount)
            {
                foreach (var pair in ChannelConnectionCount)
                    if (pair.Key < streams.Length)
                        streams[pair.Key] = pair.Value;
            }
            for (int ch = 0; ch < ChannelsCount; ch++)
            {
                int queued = peer?.GetPacketsCountInReliableQueue((byte)ch, true) ?? 0;
                string state = queued > 0 ? $"{streams[ch]}c q{queued}" : $"{streams[ch]}c";
                into.Add(new LinkStat("c" + ch, "ch" + ch, state, Interlocked.Read(ref _channelTx[ch]),
                    Interlocked.Read(ref _channelRx[ch]), streams[ch] > 0 || queued > 0));
            }
        }

        /// <summary>Application bytes moved over all channels in both directions, without resends.</summary>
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
            NetManager? manager = LiteNetManager;
            if (manager == null)
                return;
            // Not ConnectedPeerList: it refills one shared list that the LiteNet thread also uses.
            var peers = new List<NetPeer>(1);
            manager.GetPeersNonAlloc(peers, ConnectionState.Connected);
            foreach (NetPeer peer in peers)
                peer.ReorderTolerantPath = tolerant;
        }

        private volatile bool _highJitterPath;
        private readonly JitterDetector _jitterDetector = new JitterDetector();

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
                NetManager? manager = LiteNetManager;
                if (manager == null)
                    return;
                var peers = new List<NetPeer>(1);
                manager.GetPeersNonAlloc(peers, ConnectionState.Connected);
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
                _highJitterPath ? MozProtocolCapabilities.HighJitterPath : MozProtocolCapabilities.None),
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
                NetManager? manager = LiteNetManager;
                if (manager == null || !manager.IsRunning) { _ccDebugTimer?.Dispose(); return; }
                long bytes = manager.Statistics.BytesSent;
                long delta = bytes - _ccDebugLastBytes;
                _ccDebugLastBytes = bytes;
                if (delta <= 0) return;
                var peers = new List<NetPeer>(1);
                manager.GetPeersNonAlloc(peers, ConnectionState.Connected);
                NetManager srv = manager;
                foreach (NetPeer p in peers)
                    Logger.Log($"[CC] t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} sent={delta * 2 / 1024}KB/s state={p.CongestionState} cwnd={p.CongestionWindow:F0} inflight={p.CongestionInFlight} " +
                               $"bw={p.CongestionBandwidthMbit:F1}Mbit minrtt={p.CongestionMinRtt:F1} srtt={p.SmoothedAckRtt:F1} pkts={srv.Statistics.PacketsSent} rtx={p.CongestionRetransmits} fast={p.CongestionFastRetransmits} reo={p.CongestionReorderWindowMs:F0}ms mtu={p.Mtu}");
            }, null, 500, 500);
        }
        private string LNConnectionKey;
        private int ReconRetries;
        private TcpListener TcpServer;
        private TcpListener MtServer;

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
        private bool _isDisposing;

        private int _MtSrvPort;

        public int MtServerPort
        {
            get { return _MtSrvPort; }
            set { _MtSrvPort = value; }
        }

        public bool isRunning => LiteNetManager.IsRunning;
        public NetStatistics NetStats => LiteNetManager.Statistics;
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
                if (PeerID == -1)
                {
                    List<NetPeer> ConnectedPeers = new List<NetPeer>();
                    LiteNetManager.GetPeersNonAlloc(ConnectedPeers, ConnectionState.Connected);
                    PeerID = ConnectedPeers[0].Id;
                }
                byte[] SendBuffer = ClientCommandUtils.BuildServerStatsRequestCommand(interval);
                LiteNetManager.GetPeerById(PeerID).Send(SendBuffer, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                Logger.LogException(ex);
                return false;
            }
            return true;
        }
        public bool RequestNewRelayFromServer(SubTunInfo TunInformation, int PeerID = -1)
        {
            try
            {
                if (PeerID == -1)
                {
                    List<NetPeer> ConnectedPeers = new List<NetPeer>();
                    LiteNetManager.GetPeersNonAlloc(ConnectedPeers, ConnectionState.Connected);
                    PeerID = ConnectedPeers[0].Id;
                }
                byte[] SendBuffer = ClientCommandUtils.BuildRelayRequestCommand(TunInformation);
                LiteNetManager.GetPeerById(PeerID).Send(SendBuffer, DeliveryMethod.ReliableUnordered);
            }
            catch (Exception ex)
            {
                Logger.LogException(ex);
                return false;
            }
            return true;
        }
        public void Dispose()
        {
            _isDisposing = true;
            Task.Run(() =>
            {
                for (int i = 0; i < LiteNetManager.ConnectedPeersCount; i++) LiteNetManager.GetPeerById(i).Disconnect();
                LiteNetManager.Stop();
            });
            MozLiteNetReliableConnection[] open;
            lock (Connections) open = Connections.Values.ToArray();
            foreach (var item in open) item.Close();
            foreach (var item in udpRelaysDictionary.Values)
            {
                try
                {
                    item.RelayManager?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.LogException(ex);
                }
            }
            if (HttpProxy != null) HttpProxy.StopInternalServer();
            if (TcpServer is not null)
                TcpServer.Stop();
            if (MtServer is not null)
                MtServer.Stop();

            StatusUpdate?.Invoke(this, StatusResult.UDPDisconnected);
        }

        public IPEndPoint LocalEndPoint { get; }

        public IPEndPoint ServerEndPoint { get; }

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

            udpRelaysDictionary.Add(id, inf);
            SubTunCreated?.Invoke(this, inf);
            return inf;
        }
        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber,
           DeliveryMethod deliveryMethod)
        {
            byte[] RecData = reader.RawData[reader.UserDataOffset..(reader.UserDataSize + reader.UserDataOffset)];
            Interlocked.Add(ref _channelRx[channelNumber], RecData.Length);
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
                            if (ResultVal == 0)
                                udpRelaysDictionary[RelayKey].Status = TunStatus.Rejected;
                            else if (ResultVal == 255)
                                udpRelaysDictionary[RelayKey].Status = TunStatus.Connected;
                            else
                            {
                                //Unknown so far
                                Logger.Log($"Unknown relay creation result: {ResultVal}");
                                udpRelaysDictionary[RelayKey].Status = TunStatus.Failed;
                            }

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
                else if (Connections.ContainsKey(ConID))
                {
                    Connections[ConID].CloseAfterPendingData();
                    Logger.Log($"Connection {ConID} Closed by the server.");
                }
                return;
            }
            if (!Connections.ContainsKey(ConID))
            {
                HandleOrphanedPayload(peer, ConID, channelNumber, RecData.Length - 2);
                return;
            }
            // Only queued here: this is LiteNet's receive thread, and waiting for one local program to take its data
            // would stop every other connection, the ACKs and the pings (see MozLiteNetReliableConnection.QueueToClient).
            MozLiteNetReliableConnection? target;
            lock (Connections) Connections.TryGetValue(ConID, out target);
            if (target == null)
                HandleOrphanedPayload(peer, ConID, channelNumber, RecData.Length - 2);
            else
                target.QueueToClient(new ArraySegment<byte>(RecData, 2, RecData.Length - 2));
            //throw new NotImplementedException();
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
            _ = Task.Run(() =>
            {
                try
                {
                    LiteNetManager.Stop();
                }
                catch (Exception ex)
                {
                    Logger.LogException(ex);
                }
                finally
                {
                    StatusUpdate?.Invoke(this, StatusResult.UDPDisconnected);
                }
            });
        }
        private void PruneOrphanBookkeeping(long nowTicks)
        {
            // Caller holds _orphanTrafficLock.
            if (_recentlyClosedStreams.Count > 256)
            {
                foreach (var key in _recentlyClosedStreams.Where(x => nowTicks - x.Value >= OrphanDrainGrace.Ticks)
                             .Select(x => x.Key).ToList())
                    _recentlyClosedStreams.Remove(key);
            }

            if (_lastOrphanCloseRequest.Count > 256)
            {
                foreach (var key in _lastOrphanCloseRequest.Where(x => nowTicks - x.Value >= OrphanDrainGrace.Ticks)
                             .Select(x => x.Key).ToList())
                    _lastOrphanCloseRequest.Remove(key);
            }
        }

        public async void AttemptReconnect(udpConnectionInfo ReconInfo, STUNNATType NatType)
        {
            if (LiteNetManager.ConnectedPeersCount == 0) StatusUpdate?.Invoke(this, StatusResult.UDPReconnecting);
            await Start(ReconInfo, NatType, true);
        }
        public void OnPeerConnected(NetPeer peer)
        {
            Logger.Log("Peer con");
            peer.ReorderTolerantPath = _reorderTolerantPath;
            peer.HighJitterPath = _highJitterPath;
            _jitterDetector.Reset();
            SendProtocolHello(peer);
            //if (!NMHolder._Peers.Contains(peer))
            //{
            //NMHolder._Peers.Add(peer);
            //}
            ReconRetries = 0;
            //Logger.Log($"Connected to the server: {peer.Id} MTU: {peer.Mtu.ToString()}");
            StatusUpdate?.Invoke(this, StatusResult.UDPConnected);
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            if (ReferenceEquals(LiteNetManager, null)) return;
            if (_isDisposing) return;
            if (Interlocked.CompareExchange(ref _protocolIncompatible, 0, 0) != 0)
            {
                StatusUpdate?.Invoke(this, StatusResult.UDPDisconnected);
                return;
            }
            if (LiteNetManager.IsRunning)
            {
                if (ReconRetries < MaxConnectionRetries)
                {
                    if (LiteNetManager.ConnectedPeersCount == 0) StatusUpdate?.Invoke(this, StatusResult.UDPReconnecting);

                    LiteNetManager.Connect(ServerEndPoint, LNConnectionKey);
                    ReconRetries++;
                }

                ////NMHolder._Peers.Remove(peer);
                Logger.Log($"Disconnecter from the server: {peer.Id} {disconnectInfo.Reason}");
                if (LiteNetManager.ConnectedPeersCount == 0) StatusUpdate?.Invoke(this, StatusResult.UDPDisconnected);
                //throw new NotImplementedException();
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
            LatencyUpdate?.Invoke(peer.Id, latency);
            // LiteNet reports half the ping round trip.
            if (!_highJitterPath && _jitterDetector.Add(latency * 2) is JitterReport report)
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

        public async Task Start(udpConnectionInfo udpInfo, STUNNATType NatType, bool IsReconnect = false)
        {
            try
            {
                StatusUpdate?.Invoke(this, StatusResult.UDPConnecting);
                if (udpInfo.ConnectionKey == null) throw new ArgumentException("No connection key was supplied.");
                if (NatType == STUNNATType.Symmetric)
                    await StartSymmetric(udpInfo, IsReconnect);
                //throw new NotImplementedException();
                else
                    await StartNonSymmetric(udpInfo, IsReconnect);
            }
            catch (Exception ex)
            {
                Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
            }
        }

        private async Task StartSymmetric(udpConnectionInfo udpInfo, bool isReconnect = false)
        {
            if (udpInfo.ConnectionKey == null) throw new ArgumentException("No connection key was supplied.");
            LNConnectionKey = udpInfo.ConnectionKey;
            List<NetManager> ManagerPool = new List<NetManager>();
            for (int i = 0; i < symmetricConnectionClientCount; i++)
            {
                NetManager LNManager = new NetManager(this)
                {
                    ChannelsCount = ChannelsCount,
                    UnsyncedEvents = true,
                    AutoRecycle = true,
                    UpdateTime = 50,
                    SimulatePacketLoss = false,
                    SimulateLatency = false,
                    //SimulationPacketLossChance = 5,
                    SimulationMinLatency = 200,
                    SimulationMaxLatency = 300,
                    EnableStatistics = true,
                    SenderCongestionControl = MozStatic.SenderCongestionControl,
                    DisconnectTimeout = DisconnectTimeout,
                    PingInterval = 3000,
                    MaxConnectAttempts = MaxConnectionRetries //Change later
                };
                ManagerPool.Add(LNManager);
                //if (i % 10 == 0)
                //{
                //   await Task.Delay(10);
                //}
            }

            List<Task> TasksList = new List<Task>();
            //int k = 0;
            foreach (NetManager manager in ManagerPool)
                //k++;
                //if (k % 10 == 0)
                //{
                //   await Task.Delay(10);
                //}
                TasksList.Add(Task.Run(async () =>
                {
                    try
                    {
                        manager.StartInManualMode(0);
                        //manager.Start();
                        //Logger.Log("Starting manager");
                        manager.Connect(ServerEndPoint, LNConnectionKey);
                        //manager.PollEvents();
                        //manager.ManualUpdate(0);
                        manager.PollEvents();
                        manager.ManualUpdate(20);

                        //for (int i = 0; i < 4; i++)
                        //{
                        //   await Task.Delay(200);
                        //   manager.PollEvents();
                        //   manager.ManualUpdate(200);
                        //}
                        while (manager.GetPeersCount(ConnectionState.Outgoing) > 0) await Task.Delay(100);
                        //manager.PollEvents();
                        //manager.ManualUpdate(50);
                        //for (int i = 0; i < 1; i++)
                        //{
                        //   await Task.Delay(200);
                        //   manager.PollEvents();
                        //   manager.ManualUpdate(200);
                        //}
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                    }
                    //if (manager.ConnectedPeersCount == 0)
                    //{
                    //   await Task.Delay(DisconnectTimeout);
                    //}
                }));

            Stopwatch ST = new Stopwatch();
            int WaitTime = 0;
            bool isWaiting = true;
            Task T = Task.Run(async () =>
            {
                while (isWaiting)
                {
                    ST.Restart();
                    foreach (NetManager manager in ManagerPool)
                    {
                        manager.PollEvents();
                        manager.ManualUpdate(WaitTime);
                    }

                    if (WaitTime < 16) await Task.Delay(16);
                    ST.Stop();
                    WaitTime = (int)ST.ElapsedMilliseconds;
                }
            });
            Task.WaitAny(TasksList.ToArray());
            isWaiting = false;
            await T;
            T.Dispose();

            int ConnectedManagers = 0;
            foreach (NetManager item in ManagerPool)
                if (item.ConnectedPeersCount == 0)
                {
                    //_ = Task.Run(() =>
                    //{
                    //   try
                    //   {
                    //      item.Stop();
                    //   }
                    //   catch (Exception)
                    //   {
                    //   }
                    //});
                }
                else
                {
                    ConnectedManagers++;
                }

            if (ConnectedManagers == 0)
            {
                Task.WaitAll(TasksList.ToArray());
                foreach (NetManager item in ManagerPool)
                    if (item.ConnectedPeersCount > 0)
                        ConnectedManagers++;
                //_ = Task.Run(() => item.Stop());
            }

            if (ConnectedManagers == 0) throw new TimeoutException("Could not connect to the server");

            //NetManager? LiteNetManager = null;
            for (int i = 0; i < ManagerPool.Count; i++)
                if (ManagerPool[i].ConnectedPeersCount != 0)
                {
                    LiteNetManager = ManagerPool[i];
                    _EventCaller = Task.Run(async () =>
                    {
                        while (LiteNetManager.IsRunning)
                        {
                            ST.Stop();
                            LiteNetManager.PollEvents();
                            LiteNetManager.ManualUpdate((int)ST.ElapsedMilliseconds);
                            ST.Restart();
                            await Task.Delay(10);
                        }
                    });
                    //LiteNetManager.Stop();
                    //int p = LiteNetManager.LocalPort;
                    //await Task.Delay(10);
                    //LiteNetManager.Start(p);
                    //LiteNetManager.Connect(ServerEndPoint, LNConnectionKey);
                    ManagerPool.Remove(LiteNetManager);
                    break;
                }

            _ = Task.Run(() =>
            {
                Task.WaitAll(TasksList.ToArray(), 20000);
                ConnectedManagers = 0;
                foreach (NetManager item in ManagerPool)
                    if (item.ConnectedPeersCount > 0)
                    {
                        ConnectedManagers++;
                        _ = Task.Run(() => item.Stop());
                    }
            });
            //await Task.Delay(10000);
            //if (LiteNetManager.ConnectedPeersCount == 0)
            //{
            //   for (int i = 0; i < ManagerPool.Count; i++)
            //   {
            //      if (ManagerPool[i].ConnectedPeersCount != 0)
            //      {
            //         LiteNetManager = ManagerPool[i];
            //         ManagerPool.RemoveAt(i);
            //         break;
            //      }
            //   }
            //}
            foreach (var item in ManagerPool)
                _ = Task.Run(() =>
                {
                    try
                    {
                        if (item.IsRunning) item.Stop();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                    }
                });
            _ = Task.Run(() =>
            {
                foreach (var item in ManagerPool)
                    try
                    {
                        if (item.IsRunning) item.Stop();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                    }

                ManagerPool.Clear();
            });
            TasksList.Clear();
            GC.Collect();
            GC.Collect(int.MaxValue, GCCollectionMode.Forced);
            if (ReferenceEquals(LiteNetManager, null))
            {
                throw new Exception("Connection Failed.");
            }

            if (LiteNetManager.ConnectedPeersCount > 0)
            {
                Logger.Log("Starting internal server...");
                await RunInternalServerAsync();
            }
        }

        private async Task StartNonSymmetric(udpConnectionInfo udpInfo, bool isReconnect = false)
        {
            if (udpInfo.ConnectionKey == null) throw new ArgumentException("No connection key was supplied.");
            LNConnectionKey = udpInfo.ConnectionKey;

            if (!isReconnect)
            {
                LiteNetManager = new NetManager(this)
                {
                    ChannelsCount = ChannelsCount,
                    UnsyncedEvents = true,
                    AutoRecycle = true,
                    UpdateTime = 1,
                    SimulatePacketLoss = false,
                    SimulateLatency = false,
                    SimulationPacketLossChance = 5,
                    SimulationMinLatency = 200,
                    SimulationMaxLatency = 300,
                    EnableStatistics = true,
                    SenderCongestionControl = MozStatic.SenderCongestionControl,
                    DisconnectTimeout = 20000,
                    PingInterval = 5000,
                    MaxConnectAttempts = MaxConnectionRetries,
                    OutboundPath = OutboundPath
                };
                LiteNetManager.Start(LocalEndPoint.Port);
                StartCongestionDebugLog();
            }
            //NMHolder._NetManagers.Add(NM1);
            //NM1.Start(LocalEndPoint.Address, IPAddress.IPv6Any, LocalEndPoint.DestPort);
            //byte[] UnconMes = new byte[2] { 255, 255 };
            //for (int i = 0; i < 3; i++)
            //{
            //   NM1.SendUnconnectedMessage(UnconMes, ServerEndPoint);
            //}
            LiteNetManager.Connect(ServerEndPoint, LNConnectionKey);
            while (LiteNetManager.ConnectedPeersCount == 0) await Task.Delay(100);
            if (!isReconnect)
            {
                await RunInternalServerAsync();
            }
        }
        ManualResetEvent MREForMtProtoCreation = new ManualResetEvent(false);
        private async Task RunInternalServerAsync()
        {
            for (int i = 0; i < ChannelsCount; i++) ChannelConnectionCount.Add((byte)i, 0);
            Logger.Log("Connection Established");


            for (int i = 0; i <= 50; i++)
            {
                if (i == 50)
                {
                    Logger.Log("Couldn't bind the socks server");
                    throw new Exception("Couldn't bind the socks server");
                }
                try
                {
                    TcpServer = new TcpListener(IPAddress.Any, TcpListenPort);
                    TcpServer.Server.NoDelay = true;
                    TcpServer.Start();
                    break;
                }
                catch (SocketException ex)
                {
                    _TcpListenPort++;
                    try
                    {
                        TcpServer.Stop();
                        TcpServer.Server.Dispose();
                    }
                    catch (Exception ex2)
                    {
                        Logger.Log(ex2.Message + Environment.NewLine + ex2.StackTrace);
                    }
                    Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                }
            }
            Logger.WriteLineWithColor($"Socks5 server started on {IPAddress.Any}:{TcpListenPort}", ConsoleColor.Green);
            Logger.WriteLineWithColor($"socks5://127.0.0.1:{TcpListenPort}", ConsoleColor.Green);
            //for (int i = 0; i <= 50; i++)
            //{
            //   if (i == 50)
            //   {
            //      Logger.Log("Couldn't bind the MtProto server");
            //      throw new Exception("Couldn't bind the MtProto server");
            //   }
            //   try
            //   {
            //      MtServer = new TcpListener(IPAddress.Any, _MtSrvPort);
            //      MtServer.Server.NoDelay = true;
            //      MtServer.Start();
            //      break;
            //   }
            //   catch (SocketException ex)
            //   {
            //      _MtSrvPort++;
            //      try
            //      {
            //         MtServer.Stop();
            //         MtServer.Server.Dispose();
            //      }
            //      catch (Exception ex2)
            //      {
            //         Logger.Log(ex2.Message + Environment.NewLine + ex2.StackTrace);
            //      }
            //      Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
            //   }
            //}
            //Logger.WriteLineWithColor($"MTP server started on {IPAddress.Any}:{_MtSrvPort}", ConsoleColor.Green);
            //Logger.WriteLineWithColor($"mtproto://127.0.0.1:{_MtSrvPort} secret: 437574654C6F63616C50726F78792121", ConsoleColor.Green);

            if (HttpListenPort == 0)
            {
                Logger.Log("Skipping http listen");
            }
            else
            {
                for (int i = 0; i <= 50; i++)
                {
                    if (i == 50)
                    {
                        Logger.Log("Couldn't bind the HTTP server");
                        throw new Exception("Couldn't bind the HTTP server");
                    }
                    try
                    {
                        HttpProxy = new HttpToSocks5Proxy("127.0.0.1", TcpListenPort, HttpListenPort);
                        break;
                    }
                    catch (SocketException)
                    {
                        _HttpListenPort++;
                    }

                }
                Logger.WriteLineWithColor($"HTTP server started on {IPAddress.Any}:{HttpListenPort}", ConsoleColor.Green);
                Logger.WriteLineWithColor($"Http://127.0.0.1:{HttpProxy.InternalServerPort}", ConsoleColor.Green);
            }
            //Logger.Log(HttpProxy.ToString());
            PortsChanged?.Invoke(this, new Tuple<int, int, int>(TcpListenPort, HttpListenPort, MtServerPort));
            ushort ConnectionID = 1;
            object _LockObj = new object();
            Task MtProxyTask = Task.Run(async () =>
            {
                while (LiteNetManager.ConnectedPeersCount != 0 || ReconRetries < MaxConnectionRetries)
                {
                    if (object.ReferenceEquals(MtServer, null))
                    {
                        break;
                    }
                    var cli = await MtServer.AcceptTcpClientAsync();
                    ushort MyConnectionID = 0;
                    lock (_LockObj)
                    {
                        if (ConnectionID == ushort.MaxValue)
                        {
                            ConnectionID = 1;
                        }
                        while (Connections.ContainsKey((ushort)ConnectionID)) ConnectionID++;

                        MyConnectionID = ConnectionID;
                        ConnectionID++;
                    }
                    _ = Task.Run(async () =>
                   {
                        try
                        {
                            List<NetPeer> ConnectedPeers = new List<NetPeer>();
                            LiteNetManager.GetPeersNonAlloc(ConnectedPeers, ConnectionState.Connected);
                            int PeerID = ConnectedPeers[0].Id;
                            byte[] SendBuffer = new byte[8];
                            byte[] CMDB = BitConverter.GetBytes((int)ClientCommands.NewMtProtoPipe);
                            Array.Copy(CMDB, 0, SendBuffer, 4, CMDB.Length);
                            byte[] ConID = BitConverter.GetBytes(ConnectionID);
                            Array.Copy(ConID, 0, SendBuffer, 6, ConID.Length);
                            LiteNetManager.GetPeerById(PeerID).Send(SendBuffer, DeliveryMethod.ReliableUnordered);
                            byte SelectedChannel = 0;
                            lock (ChannelConnectionCount)
                            {
                                short Lowest = ChannelConnectionCount.Values.Min();
                                SelectedChannel = ChannelConnectionCount.FirstOrDefault(x => x.Value == Lowest).Key;
                            }
                           //Console.Beep(1000, 100);
                            LiteNetManager.GetPeerById(PeerID).Send(SendBuffer, SelectedChannel, DeliveryMethod.ReliableOrdered);
                            MREForMtProtoCreation.Reset();
                            bool res = MREForMtProtoCreation.WaitOne(5000);
                           //Console.Beep(5000, 100);

                           //if (res == false)
                           //{
                           //   cli.Dispose();
                           //   continue;
                           //}
                        }
                        catch (Exception ex)
                        {
                            Logger.LogException(ex);
                        }
                        HandleClientAsync(cli, (ushort)MyConnectionID);
                    });
                    //Interlocked.Increment(ref ConnectionID);
                    //HandleClient(await Srv.AcceptTcpClientAsync());
                }
            });
            StatusUpdate?.Invoke(this, StatusResult.InternalServerStarted);
            //while (!CTS.IsCancellationRequested)
            try
            {
                while (LiteNetManager.ConnectedPeersCount != 0 || ReconRetries < MaxConnectionRetries)
                {
                    var cli = await TcpServer.AcceptTcpClientAsync();
                    lock (_LockObj)
                    {
                        if (ConnectionID == ushort.MaxValue)
                        {
                            ConnectionID = 1;
                        }
                        while (Connections.ContainsKey((ushort)ConnectionID)) ConnectionID++;
                        HandleClientAsync(cli, (ushort)ConnectionID);
                        ConnectionID++;
                    }
                    //Interlocked.Increment(ref ConnectionID);
                    //HandleClient(await Srv.AcceptTcpClientAsync());
                }
            }
            catch (Exception)
            {
            }
            StatusUpdate?.Invoke(this, StatusResult.InternalServerStopped);
            Logger.Log("Internal server stopped.");
            StatusUpdate?.Invoke(this, StatusResult.UDPDisconnected);
        }

        private void HandleClientAsync(TcpClient Client, ushort id)
        {
            byte SelectedChannel = 0;
            lock (ChannelConnectionCount)
            {
                short Lowest = ChannelConnectionCount.Values.Min();
                SelectedChannel = ChannelConnectionCount.FirstOrDefault(x => x.Value == Lowest).Key;
                ChannelConnectionCount[SelectedChannel]++;
            }

            Task.Run(async () =>
            {
                MozLiteNetReliableConnection Con = new MozLiteNetReliableConnection(id, SelectedChannel, Client, 0,
                ref LiteNetManager, MaxOutboundPackets);
                //Con.PeerID = 0;
                Con.DataAvailable += Con_DataAvailable;
                Con.ConnectionClosed += Con_ConnectionClosed;
                lock (Connections)
                {
                    try
                    {
                        Connections.Add(id, Con);
                    }
                    catch (Exception)
                    {
                        Logger.Log($"Could not add new connection {id}");
                    }
                }

                await Con.StartConnectionAsync();
            });
        }
        //AutoResetEvent ResetEvent = new AutoResetEvent(true);
        private void Con_SendUnconnected(object sender, MozPacket e)
        {
            //if (LiteNetManager.IsRunning)
            //   try
            //   {
            //      LiteNetManager.GetPeerById(e.PeerID).Send(e.RawData, e.StartIndex, e.Length, DeliveryMethod.Unreliable);
            //      while (LiteNetManager.GetPeerById(e.PeerID).GetPacketsCountInReliableQueue(e.ChannelID, true) >
            //             MaxOutboundPackets) Thread.Sleep(1);
            //      //Logger.Log($"Client is sending ({e.Length - 2}) {e.Length} bytes to server Con ID {((MozLiteNetReliableConnection)sender).ConnectionID} channel {e.ChannelID}");
            //      LiteNetManager.GetPeerById(e.PeerID).Send(e.RawData, e.StartIndex, e.Length, e.ChannelID,
            //         DeliveryMethod.ReliableOrdered);
            //      //ResetEvent.Set();
            //   }
            //   catch (Exception ex)
            //   {
            //      Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
            //   }
        }
        internal void Con_DataAvailable(object sender, MozPacket e)
        {
            if (LiteNetManager.IsRunning)
                try
                {
                    var rawData = e.RawData;
                    if (rawData == null)
                        return;

                    // A stream-close frame is control traffic. Sending it through the ordered
                    // payload lane can leave cancellation stuck behind queued application data.
                    if (e.Length == 4 && BitConverter.ToUInt16(rawData, e.StartIndex) == 0 &&
                        BitConverter.ToUInt16(rawData, e.StartIndex + 2) != 0)
                    {
                        LiteNetManager.GetPeerById(e.PeerID).Send(rawData, e.StartIndex, e.Length,
                            e.ChannelID, DeliveryMethod.ReliableUnordered);
                        Interlocked.Add(ref _channelTx[e.ChannelID], e.Length);
                        return;
                    }

                    //Logger.Log($"Client is sending ({e.Length - 2}) {e.Length} bytes to server Con ID {((MozLiteNetReliableConnection)sender).ConnectionID} channel {e.ChannelID}");
                    LiteNetManager.GetPeerById(e.PeerID).Send(rawData, e.StartIndex, e.Length, e.ChannelID,
                       DeliveryMethod.ReliableOrdered);
                    Interlocked.Add(ref _channelTx[e.ChannelID], e.Length);
                    //ResetEvent.Set();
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

            lock (_orphanTrafficLock)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                _recentlyClosedStreams[e] = nowTicks;
                PruneOrphanBookkeeping(nowTicks);
            }

            lock (ChannelConnectionCount)
            {
                ChannelConnectionCount[((MozLiteNetReliableConnection)sender).BoundChannelID]--;
            }
        }
    }
}
