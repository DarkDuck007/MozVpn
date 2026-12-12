using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using MozUtil.Clients;
using MozUtil.NatUtils;
using MozUtil.Types;
using STUN;

namespace MozUtil
{
    public class MozManager : IDisposable
    {
        public int DataPadding { get; set; } = 0;
        private readonly Random RandomGen = new Random();
        private readonly string? _ProxyAddress;
        private readonly string _StunServerAddress;
        private readonly bool _UseProxy;
        private readonly byte ChannelCount;
        private readonly CancellationTokenSource CTS;
        private readonly Process GoLangBaleTunProcess = new Process();

        private readonly int HolePunchingTimeout = 10000;
        private bool isPunchInProgress;
        private readonly byte[] KeepAlivePacket = { 255, 255 };
        private readonly bool LocalMode;
        public LiteNetMozClient? MClient;
        private readonly string ServerURL;
        private UdpClient? stunClient;
        private STUNQueryResult stunResult;
        private int[] SymPunchedPorts;
        private readonly TransportMode uMode;
        private HttpWebRequest WebReq;
        private bool _SkipStun;
        private string? _stunSpoofLocalAddr;
        private string? _stunSpoofPublicAddr;
        private STUNNATType? _stunSpoofNatType;
        private readonly string? _roamSeed;
        private readonly int _roamPortCount;
        private readonly int _roamIntervalSeconds;
        private MZRoamClientRelay? _roamRelay;
        private readonly MozServerDescriptor? _descriptor;

        public MozManager(string ServerHost, byte MaxChannels, string StunServerAddress, int SocksPort = 63600,
           int HttpPort = 63700,
           int HolePunchTimeout = 10000, bool IsServerLocal = false, TransportMode ConnectionMode = TransportMode.LiteNet,
           bool useProxy = false, string? proxyAddress = null, bool ForceActSymmetric = false, bool SkipStun = false,
           string? stunSpoofLocalAddr = null, string? stunSpoofPublicAddr = null, STUNNATType? stunSpoofNatType = null,
           string? roamSeed = null, int roamPortCount = 0, int roamIntervalSeconds = 0,
           int streamRotateMinSeconds = -1, int streamRotateMaxSeconds = -1)
        {
            var descriptor = MZRoamProtocol.ParseServerLine(ServerHost);
            _descriptor = descriptor;
            ServerURL = descriptor?.Address ?? ServerHost;
            ChannelCount = MaxChannels;
            _SocksPort = SocksPort;
            _HttpPort = HttpPort;
            HolePunchingTimeout = HolePunchTimeout;
            LocalMode = IsServerLocal;
            uMode = ConnectionMode;
            _StunServerAddress = StunServerAddress;
            CTS = new CancellationTokenSource();
            _UseProxy = useProxy;
            _ProxyAddress = proxyAddress;
            _ForceSymmetric = ForceActSymmetric;
            _SkipStun = SkipStun;
            _stunSpoofLocalAddr = stunSpoofLocalAddr;
            _stunSpoofPublicAddr = stunSpoofPublicAddr;
            _stunSpoofNatType = stunSpoofNatType;
            _roamSeed = !string.IsNullOrWhiteSpace(roamSeed) ? roamSeed.Trim() : descriptor?.RoamSeed;
            _roamPortCount = roamPortCount > 0 ? roamPortCount : (descriptor?.RoamPortCount ?? MZRoamProtocol.DefaultPortCount);
            _roamIntervalSeconds = roamIntervalSeconds > 0 ? roamIntervalSeconds : (descriptor?.RoamIntervalSeconds ?? MZRoamProtocol.DefaultIntervalSeconds);

            // MPRoam connection rotation: the server line's rotate= wins, then the caller's setting, then 30-120 s.
            if (descriptor is { StreamRotateMaxSeconds: >= 0 })
                (_streamRotateMin, _streamRotateMax) = (descriptor.StreamRotateMinSeconds, descriptor.StreamRotateMaxSeconds);
            else if (streamRotateMaxSeconds >= 0)
                (_streamRotateMin, _streamRotateMax) = (Math.Max(0, streamRotateMinSeconds), streamRotateMaxSeconds);
            else
                (_streamRotateMin, _streamRotateMax) = (MPRoamProtocol.DefaultRotateMinSeconds, MPRoamProtocol.DefaultRotateMaxSeconds);
        }

        private readonly int _streamRotateMin;
        private readonly int _streamRotateMax;
        /// <summary>MPRoam stream route endpoints from the server line (<c>tcp=</c> / <c>ws=</c>); empty for plain MZRoam.</summary>
        private List<MPRoamEndpoint> BuildStreamRouteEndpoints(string host)
        {
            var endpoints = new List<MPRoamEndpoint>();
            if (_descriptor == null)
                return endpoints;
            bool tls = false;
            int httpPort = 80;
            if (Uri.TryCreate(ServerURL, UriKind.Absolute, out Uri? serverUri))
            {
                tls = serverUri.Scheme == Uri.UriSchemeHttps;
                httpPort = serverUri.Port;
            }
            foreach (string spec in _descriptor.StreamRouteSpecs)
            {
                if (MPRoamEndpoint.TryParse(spec, host, httpPort, tls, out MPRoamEndpoint endpoint))
                    endpoints.Add(endpoint);
                else
                    Logger.Log($"[MPRoam] Ignoring invalid stream route '{spec}'.");
            }
            return endpoints;
        }

        public NetStatistics? LiteNetStats
        {
            get
            {
                try
                {
                    if (!ReferenceEquals(MClient.NetStats, null))
                        return MClient.NetStats;
                    return null;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        //public event EventHandler<StatusUpdate>? StatusUpdated;
        public int symmetricConnectionClientCount { get; set; } = 100;
        private volatile bool _highJitterLink;

        /// <summary>
        /// Tune congestion control for links with hundreds of ms of delay jitter (both directions). Can be changed
        /// while connected; it applies at once.
        /// </summary>
        public bool HighJitterLink
        {
            get => _highJitterLink;
            set
            {
                _highJitterLink = value;
                ApplyJitterMode();
            }
        }

        /// <summary>
        /// The jitter-tolerant model is also what several interfaces of different delay need on servers without route
        /// scheduling (see CombinesInterfaces). Otherwise such servers are not asked for it on stream routes: they keep it
        /// engaged all the time, which cut a Wi-Fi MPRoam download from 160 to 20-40 Mbit/s.
        /// </summary>
        private void ApplyJitterMode()
        {
            if (MClient is not { } client)
                return;
            MZRoamClientRelay? relay = _roamRelay;
            bool unscheduledStreams = relay is { RouteClass: MPRoamRouteClass.Stream, ServerSchedulesRoutes: false };
            client.HighJitterPath = relay?.CombinesInterfaces == true || (_highJitterLink && !unscheduledStreams);
        }

        private volatile MozUtil.Net.NetworkPathPolicy _pathPolicy = MozUtil.Net.NetworkPathPolicy.FromEnvironment() ?? MozUtil.Net.NetworkPathPolicy.Default;
        private volatile MozUtil.Net.NetworkPathSet? _paths;

        /// <summary>
        /// Which network interfaces MZRoam / MPRoam connections use (the other transports follow the system's routing). Can
        /// be changed while connected; the MOZ_PATHS / MOZ_PATHS_EXCLUDE environment variables set the initial value.
        /// </summary>
        public MozUtil.Net.NetworkPathPolicy PathPolicy
        {
            get => _pathPolicy;
            set
            {
                _pathPolicy = value;
                if (_paths is { } paths)
                    paths.Policy = value;
            }
        }

        /// <summary>The connection's ping RTTs show sustained high jitter while the mode is off (once per connection).</summary>
        public event EventHandler<JitterReport>? HighJitterSuggested;

        private int _SocksPort;
        public int SocksPort { get { return _SocksPort; } }

        private int _HttpPort;
        public int HTTPPort { get { return _HttpPort; } }
        public string StunServerAddress => _StunServerAddress;
        public string NatType => stunResult.NATType.ToString();
        public STUNQueryResult StunResult => stunResult;
        public IPAddress? ConnectedRemoteIp { get; private set; }
        private int _MtProtoPort;

        public int MtProtoPort
        {
            get { return _MtProtoPort; }
            set { _MtProtoPort = value; }
        }
        private string _MtSecret = "437574654C6F63616C50726F78792121";

        public string MtProSecret
        {
            get { return _MtSecret; }
            set { _MtSecret = value; }
        }


        /// <summary>
        /// Fills the live link table. Left: the UDP side (the server peer for Reliable, every recent server port for
        /// MZRoam/MPRoam). Right: stream connections for MPRoam, LiteNet channels otherwise.
        /// </summary>
        public void CollectLinkStats(LinkStatsSnapshot snapshot)
        {
            snapshot.Clear();
            MZRoamClientRelay? relay = _roamRelay;
            LiteNetMozClient? client = MClient;
            if (relay != null)
            {
                relay.CollectPortStats(snapshot.Left);
                if (relay.HasStreamRoutes)
                {
                    snapshot.RightTitle = "TCP";
                    relay.CollectStreamStats(snapshot.Right);
                    return;
                }
            }
            else
            {
                client?.CollectPeerStats(snapshot.Left);
            }
            client?.CollectChannelStats(snapshot.Right);
        }

        public int TotalConnections => MClient.ConnectiounsCount;
        public byte TotalChannels => MClient.ChannelsCount;
        private bool _ForceSymmetric { get; }

        public void Dispose()
        {
            try
            {
                CTS.Cancel();
                //MClient?.Dispose();
                //stunClient?.Dispose();
                if (!ReferenceEquals(MClient, null)) MClient?.Dispose();
                if (!ReferenceEquals(_roamRelay, null)) _roamRelay?.Dispose();
                if (!ReferenceEquals(stunClient, null)) stunClient?.Dispose();
                if (!ReferenceEquals(WebReq, null)) WebReq.Abort();
                ConnectedRemoteIp = null;

                //StatusUpdated = null;
            }
            catch (Exception ex)
            {
                Logger.Log(ex.Message + ex.StackTrace);
            }

            ServerCommandOverHTTP = null;
            NewLogArrived = null;
            LatencyUpdated = null;
        }

        private event EventHandler<byte[]>? ServerCommandOverHTTP;
        public event EventHandler<string>? NewLogArrived;
        public event EventHandler<int>? LatencyUpdated;
        public event EventHandler<StatusResult>? StatusUpdated;
        public event EventHandler<SubTunInfo>? SubTunCreated;
        private async Task<bool> UpdateStun(int StunStartTimeout = 400, int StunTimeoutIncrementor = 1000, int MaxTimeout = 6000)
        {
            if (_SkipStun)
            {
                Socket S = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                S.Bind(new IPEndPoint(IPAddress.Any, 0));
                int LPort = (S.LocalEndPoint as IPEndPoint).Port;
                S.Dispose();
                string stunLIP = "0.0.0.0";
                string stunPIP = "0.0.0.0";
                STUNNATType stunNatType = default;
                if (_stunSpoofLocalAddr is not null)
                {
                    stunLIP = _stunSpoofLocalAddr;
                }
                if (_stunSpoofPublicAddr is not null)
                {
                    stunPIP = _stunSpoofPublicAddr;
                }
                if (_stunSpoofNatType is not null)
                {
                    stunNatType = _stunSpoofNatType.Value;
                }
                stunResult = new STUNQueryResult
                {
                    LocalEndPoint = new IPEndPoint(IPAddress.Parse(stunLIP), LPort),
                    PublicEndPoint = new IPEndPoint(IPAddress.Parse(stunPIP), LPort),
                    NATType= stunNatType,
                };
                return true;
            }
            int StunTimeout = StunStartTimeout;
            while (true)
            {
                if (CTS.IsCancellationRequested) return false;
                stunClient = new UdpClient(AddressFamily.InterNetwork);
                if (LocalMode)
                {
                    await stunClient.SendAsync(new byte[] { 0 }, 1, new IPEndPoint(IPAddress.Loopback, 65535));
                    stunResult = new STUNQueryResult
                    {
                        LocalEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 0),
                        PublicEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 0)
                    };
                    break;
                }

                stunResult = MozStun.GetStunResult(stunClient.Client, _StunServerAddress, StunTimeout);
                if (stunResult.QueryError == STUNQueryError.Success)
                {
                    StatusUpdated?.Invoke(this, StatusResult.StunSuccess);
                    break;
                }

                if (stunResult.QueryError == STUNQueryError.Timedout)
                {
                    stunClient.Dispose();
                    Logger.Log("Stun query timed out after :" + StunTimeout);
                    StunTimeout += StunTimeoutIncrementor;
                    if (StunTimeout > MaxTimeout)
                    {
                        Logger.Log("Stun query failed due to timeouts");
                        StatusUpdated?.Invoke(this, StatusResult.StunFailed);
                        return false;
                    }
                }
                else
                {
                    StatusUpdated?.Invoke(this, StatusResult.StunFailed);
                    throw new Exception("StunQueryError: " + stunResult.QueryError + stunResult.ServerErrorPhrase);
                }
            }
            return true;
        }
        public async Task<bool> InitiateConnection()
        {
            Logger.OnNewLogArrived += (Sender, e) => { NewLogArrived?.Invoke(Sender, e); };
            ServerCommandOverHTTP += Program_ServerCommandOverHTTP;
            try
            {
                //
                //if (true)
                //{
                //   PortRange PRange = new PortRange() { PortStart = 40000, PortEnd = 60000, SourcePortsCount = 20000, StunResults = new STUNQueryResult[] { new STUNQueryResult() { NATType = STUNNATType.Symmetric, PublicEndPoint = new IPEndPoint(IPAddress.Parse("2a01:5ec0:981a:13ae:59d9:89d9:7554:ff8a"), 40000) } } };
                //   byte[] PunchInfoBytes = MozStatic.SerializePunchInfo(PRange.StunResults[0], PRange.PortStart - 500, PRange.SourcePortsCount + 1000, HolePunchingTimeout);
                //   _ = PollHttpServer(PunchInfoBytes, uMode, false, CTS.Token);
                //   return true;
                //}
                //
                if (uMode == TransportMode.TCP)
                {
                    StatusUpdated?.Invoke(this, StatusResult.StunT);
                }
                else if (uMode == TransportMode.MZRoam)
                {
                    if (string.IsNullOrWhiteSpace(_roamSeed))
                    {
                        Logger.Log("[MZRoam] Cannot initiate connection: no MZRoam seed is configured for this server.");
                        StatusUpdated?.Invoke(this, StatusResult.UDPError);
                        return false;
                    }

                    StatusUpdated?.Invoke(this, StatusResult.UDPConnecting);
                    _roamRelay?.Dispose();
                    string host = LocalMode ? "127.0.0.1" : MZRoamProtocol.ExtractHost(ServerURL);
                    var streamEndpoints = BuildStreamRouteEndpoints(host);
                    var paths = new MozUtil.Net.NetworkPathSet(PathPolicy);
                    _paths = paths;
                    var relay = new MZRoamClientRelay(host, _roamSeed, _roamPortCount, _roamIntervalSeconds,
                        streamEndpoints: streamEndpoints,
                        streamOptions: new MozUtil.Clients.MPRoam.StreamRoutePoolOptions
                        {
                            ConnectionCount = _descriptor?.StreamConnectionCount > 0 ? _descriptor.StreamConnectionCount : MPRoamProtocol.DefaultConnectionCount,
                            RotateMinSeconds = _streamRotateMin,
                            RotateMaxSeconds = _streamRotateMax,
                            Paths = paths
                        },
                        paths: paths);
                    _roamRelay = relay;
                    relay.CombinesInterfacesChanged += ApplyJitterMode;
                    relay.DeliveredBytes = () => MClient?.DeliveredBytes ?? 0;
                    relay.RouteClassChanged += routeClass =>
                    {
                        MClient?.SetReorderTolerantPath(routeClass == MPRoamRouteClass.Stream);
                        ApplyJitterMode();
                    };

                    bool handshaked = await relay.InitializeAndHandshakeAsync(HolePunchingTimeout, CTS.Token);
                    if (!handshaked || relay.LocalRelayEndPoint == null || string.IsNullOrEmpty(relay.ConnectionKey))
                    {
                        relay.Dispose();
                        if (ReferenceEquals(_roamRelay, relay)) _roamRelay = null;
                        StatusUpdated?.Invoke(this, StatusResult.UDPError);
                        return false;
                    }

                    if (relay.ServerIp != null && !IPAddress.IsLoopback(relay.ServerIp))
                    {
                        ConnectedRemoteIp = relay.ServerIp;
                    }

                    stunResult = new STUNQueryResult
                    {
                        LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                        PublicEndPoint = relay.LocalRelayEndPoint,
                        NATType = STUNNATType.OpenInternet
                    };

                    var roamUdpInfo = new udpConnectionInfo
                    {
                        udpMode = TransportMode.MZRoam,
                        addressFamily = relay.LocalRelayEndPoint.AddressFamily,
                        ipAddress = relay.LocalRelayEndPoint.Address,
                        Port = relay.LocalRelayEndPoint.Port,
                        ConnectionKey = relay.ConnectionKey
                    };

                    _ = StartUdpTun(roamUdpInfo);
                    return true;
                }
                else if (uMode == TransportMode.LiteNet || uMode == TransportMode.Normal)
                {
                    StatusUpdated?.Invoke(this, StatusResult.SendingStun);
                    if (await UpdateStun() == false)
                        return false;
                    if (LocalMode)
                    {
                        stunResult.PublicEndPoint.Address = IPAddress.Parse("127.0.0.1");
                        stunResult.PublicEndPoint.Port = stunResult.LocalEndPoint.Port;
                    }

                    if (_ForceSymmetric) stunResult.NATType = STUNNATType.Symmetric;
                    Logger.Log(
                       $"Nat type: {stunResult.NATType} Local EP{stunResult.LocalEndPoint} Pub EP: {stunResult.PublicEndPoint}");
                    if ((int)stunResult.NATType <= 4)
                    {
                        //it isn't symmetric.
                        byte[] PunchInfoBytes = MozStatic.SerializePunchInfo(stunResult, HolePunchingTimeout);

                        _ = PollHttpServer(PunchInfoBytes, uMode, false, CTS.Token);
                        return true;
                        //udpPuncher Puncher = new udpPuncher();
                    }
                    else
                    {
                        //it is symmetric.
                        var PRange = await MozStun.GetPortRangeCachedAsync(
                           stunResult, 10, _StunServerAddress, 2000);
                        int multiplyer = 1;
                        if (symmetricConnectionClientCount > 1000) multiplyer = symmetricConnectionClientCount / 1000;
                        byte[] PunchInfoBytes = MozStatic.SerializePunchInfo(stunResult,
                           PRange.PortStart - 500 * multiplyer, PRange.PortsCount + 1000 * multiplyer, HolePunchingTimeout);
                        _ = PollHttpServer(PunchInfoBytes, uMode, false, CTS.Token);
                        return true;
                    }
                }
                else if (uMode == TransportMode.BaleTun)
                {
                    GoLangBaleTunProcess.StartInfo.FileName = "D:\\Programming\\Go\\main.exe";
                    GoLangBaleTunProcess.StartInfo.RedirectStandardError = true;
                    GoLangBaleTunProcess.StartInfo.RedirectStandardOutput = true;
                    GoLangBaleTunProcess.StartInfo.RedirectStandardInput = true;
                    GoLangBaleTunProcess.EnableRaisingEvents = true;
                    //p.ErrorDataReceived += P_ErrorDataReceived;
                    //p.OutputDataReceived += P_OutputDataReceived;
                    bool b = GoLangBaleTunProcess.Start();
                    string PubEP = string.Empty;
                    //Console.WriteLine(b);
                    try
                    {
                        while (!GoLangBaleTunProcess.StandardError.EndOfStream)
                        {
                            string data = GoLangBaleTunProcess.StandardError.ReadLine();
                            Console.WriteLine(data);
                            try
                            {
                                if (data.Split("=")[0].Split(" ")[2].Trim() == "relayed-address")
                                {
                                    string endpoint = data.Split("=")[1];
                                    PubEP = endpoint;
                                    Logger.Log($"EP: {endpoint}");
                                    break;
                                    //p.StandardInput.WriteLine("127.0.0.1:54545");
                                }
                            }
                            catch (Exception ex)
                            {
                                Logger.Log(ex.Message + ex.StackTrace);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(ex.Message + ex.StackTrace);
                    }

                    if (PubEP != string.Empty)
                    {
                        STUNQueryResult Stunres = new STUNQueryResult
                        {
                            NATType = STUNNATType.PortRestricted,
                            PublicEndPoint = new IPEndPoint(IPAddress.Parse(PubEP.Split(':')[0]),
                              int.Parse(PubEP.Split(':')[1]))
                        };
                        stunResult = Stunres;

                        byte[] PunchInfoBytes = MozStatic.SerializePunchInfo(stunResult, HolePunchingTimeout);

                        _ = PollHttpServer(PunchInfoBytes, TransportMode.LiteNet, false, CTS.Token);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex.StackTrace + ex.Message);
            }

            return false;
        }

        private async Task StartUdpTun(udpConnectionInfo udpInfo)
        {
            try
            {
                //Normal for now, hardcoded
                Logger.WriteLineWithColor("Disposed old udp client.", ConsoleColor.Yellow);
                IPEndPoint LocalEP = stunResult.LocalEndPoint;
                IPEndPoint ServerEP = new IPEndPoint(udpInfo.ipAddress, udpInfo.Port);
                if (udpInfo.ipAddress != null && !IPAddress.IsLoopback(udpInfo.ipAddress))
                {
                    ConnectedRemoteIp = udpInfo.ipAddress;
                }
                if (!ReferenceEquals(stunClient, null)) stunClient.Dispose();
                if (udpInfo.udpMode == TransportMode.Normal)
                {
                    if (stunResult.NATType != STUNNATType.Symmetric)
                    {
                        NormalMozClient Mclient = new NormalMozClient(LocalEP, ServerEP, _StunServerAddress);
                        await Mclient.Start();
                    }
                    else
                    {
                        while (isPunchInProgress) await Task.Delay(100);
                        if (SymPunchedPorts != null)
                            if (SymPunchedPorts.Length != 0)
                            {
                                List<NormalMozClient> MozClientCollection = new List<NormalMozClient>();
                                List<Task> MozClientTaskCollection = new List<Task>();
                                int i = 0;
                                foreach (int item in SymPunchedPorts)
                                {
                                    Task T = Task.Run(async () =>
                                    {
                                        IPEndPoint LendPoint = new IPEndPoint(LocalEP.Address, item);
                                        NormalMozClient Mclient =
                                  new NormalMozClient(LendPoint, ServerEP, _StunServerAddress, 64900 + i);
                                        await Mclient.Start();
                                        MozClientCollection.Add(Mclient);
                                    });
                                    MozClientTaskCollection.Add(T);
                                }

                                foreach (Task item in MozClientTaskCollection)
                                    try
                                    {
                                        await item;
                                    }
                                    catch (Exception ex)
                                    {
                                        Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                                    }
                            }
                    }
                }
                else if ((udpInfo.udpMode == TransportMode.LiteNet && uMode == TransportMode.LiteNet) ||
                         (udpInfo.udpMode == TransportMode.MZRoam && uMode == TransportMode.MZRoam))
                {
                    MClient = new LiteNetMozClient(LocalEP, ServerEP, ChannelCount, SocksPort, HTTPPort);
                    //MClient.StatusUpdate += (object sender, StatusResult e) => {
                    //   StatusUpdated?.Invoke(sender, e);
                    //};
                    MClient.LatencyUpdate += (sender, e) => { LatencyUpdated?.Invoke(sender, e); };
                    MClient.StatusUpdate += (sender, e) => { StatusUpdated?.Invoke(sender, e); };
                    MClient.SubTunCreated += (sender, e) => { SubTunCreated?.Invoke(sender, e); };
                    MClient.PortsChanged += MClient_PortsChanged;
                    if (uMode != TransportMode.MZRoam)
                    {
                        MClient.HttpKeepAliveRequested += MClient_HttpKeepAliveRequested;
                    }
                    MClient.symmetricConnectionClientCount = symmetricConnectionClientCount;
                    ApplyJitterMode();
                    MClient.HighJitterSuggested += (sender, e) => HighJitterSuggested?.Invoke(this, e);
                    MClient.SetReorderTolerantPath(_roamRelay?.RouteClass == MPRoamRouteClass.Stream);
                    if (udpInfo.udpMode == TransportMode.MZRoam && _roamRelay is { } roamRelay)
                    {
                        LiteNetMozClient roamClient = MClient;
                        roamClient.OutboundPath = roamRelay.OutboundPath;
                        IPEndPoint relayEndPoint = roamRelay.LocalRelayEndPoint!;
                        roamRelay.InjectToLiteNet = (data, start, length) =>
                            roamClient.LiteNetManager?.InjectReceived(data, start, length, relayEndPoint) ?? false;
                        roamRelay.LiteNetBacklog = () => roamClient.LiteNetManager?.InjectedBacklogBytes ?? 0;
                        roamRelay.DescribeLiteNet = () => roamClient.LiteNetManager?.FirstPeer is { } peer
                            ? $"sent={roamClient.LiteNetManager.Statistics.PacketsSent} resent={peer.CongestionRetransmits} (lost {peer.CongestionFastRetransmits}) srtt={peer.SmoothedAckRtt:0}ms"
                            : string.Empty;
                        MClient.ServerCapabilitiesReceived += (sender, capabilities) =>
                        {
                            roamRelay.ServerSchedulesRoutes = (capabilities & MozProtocolCapabilities.StreamRouteScheduling) != 0;
                            ApplyJitterMode();
                        };
                    }
                    await MClient.Start(udpInfo, stunResult.NATType);
                    //StatusUpdated?.Invoke(this, StatusResult.Disconnected);
                }
                else if (uMode == TransportMode.BaleTun)
                {
                    GoLangBaleTunProcess.StandardInput.WriteLine(ServerEP.ToString());
                    Logger.Log(GoLangBaleTunProcess.StandardError.ReadLine());
                    MClient = new LiteNetMozClient(new IPEndPoint(IPAddress.Any, 0), new IPEndPoint(IPAddress.Any, 8185),
                       ChannelCount, SocksPort, HTTPPort);
                    //MClient.StatusUpdate += (object sender, StatusResult e) => {
                    //   StatusUpdated?.Invoke(sender, e);
                    //};
                    MClient.LatencyUpdate += (sender, e) => { LatencyUpdated?.Invoke(sender, e); };
                    MClient.StatusUpdate += (sender, e) => { StatusUpdated?.Invoke(sender, e); };
                    MClient.symmetricConnectionClientCount = symmetricConnectionClientCount;
                    ApplyJitterMode();
                    MClient.HighJitterSuggested += (sender, e) => HighJitterSuggested?.Invoke(this, e);
                    await MClient.Start(udpInfo, stunResult.NATType);
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex.Message + ex.StackTrace);
            }
            finally
            {
                if (!CTS.IsCancellationRequested) InitiateConnection();
            }
        }

        private void MClient_HttpKeepAliveRequested(object? sender, EventArgs e)
        {
            try
            {
                _ = PollHttpServer(new byte[] { 0, 0, 0, 0 }, uMode, true, CTS.Token);
            }
            catch (Exception)
            {

                throw;
            }
        }

        private void MClient_PortsChanged(object? sender, Tuple<int, int, int> e)
        {
            this._SocksPort = e.Item1;
            this._HttpPort = e.Item2;
            this._MtProtoPort = e.Item3;
        }

        private async void Program_ServerCommandOverHTTP(object? sender, byte[] e)
        {
            if (e[0] == 255)
                //Http connection Closed.
                try
                {
                    if (!ReferenceEquals(MClient, null))
                        if (!CTS.IsCancellationRequested && MClient.isRunning)
                            _ = PollHttpServer(e, uMode, true, CTS.Token);
                }
                catch (Exception ex)
                {
                    Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                }

            ServerCommands Command = (ServerCommands)e[0];
            if (e == KeepAlivePacket || (int)Command == 58)
            {
                //yeah, no. do nothing.
            }
            else
            {
                switch (Command)
                {
                    case ServerCommands.BeginHolePunching:
                        HolePunchPeerInfo peerInfo = MozStatic.DeserializePunchInfo(e, 1);
                        _ = Task.Run(async () =>
                        {
                            Stopwatch ST = Stopwatch.StartNew();
                            await BeginHolePunching(peerInfo);
                            ST.Stop();
                            Logger.WriteLineWithColor(
                         $"Punching took {ST.ElapsedTicks.ToString()} Ticks ({ST.ElapsedMilliseconds.ToString()} ms)",
                         ConsoleColor.Green);
                        });
                        break;
                    case ServerCommands.PunchResult:
                        if (e[1] == 0xaa)
                        {
                            //Failed
                        }
                        else if (e[1] == 0xbb)
                        {
                            Logger.WriteLineWithColor("Punched! ", ConsoleColor.Green);
                            if (e.Length > 2) Program_ServerCommandOverHTTP(sender, e[2..]);
                            //Success
                        }
                        else
                        {
                            throw new Exception("Unknown punch status received from the server.");
                        }

                        break;
                    case ServerCommands.BeginUdpClient:
                        Logger.WriteLineWithColor("Starting udp client...", ConsoleColor.Magenta);
                        udpConnectionInfo udpInfo = MozStatic.DeserializeUdpConnectionInfo(e, 1);
                        _ = StartUdpTun(udpInfo);
                        break;
                    case ServerCommands.AttemptReconnectLiteNet:
                        udpConnectionInfo udpReconInfo = MozStatic.DeserializeUdpConnectionInfo(e, 1);
                        await UpdateStun(500, 1000, 1000);
                        if (MClient is not null)
                        {
                            MClient.AttemptReconnect(udpReconInfo, stunResult.NATType);
                        }
                        else
                        {
                            Logger.Log("We're fucked.");
                        }
                        break;
                    case ServerCommands.KeepAlive:
                        //Do nothing
                        break;
                }
            }
        }

        public async Task PollHttpServer(byte[] SendData, TransportMode Mode, bool isConnected = false,
           CancellationToken CT = default, bool IsReconnect = false, string ReconConnectionKey = "")
        {
            try
            {
                string url = ServerURL;
                if (!IsReconnect)
                {
                    switch (Mode)
                    {
                        case TransportMode.Normal:
                            url += "INIT";
                            break;
                        case TransportMode.LiteNet:
                            url += "InitLN";
                            break;
                    }
                }
                else
                {
                    url += "ReconLN";
                }

                StatusUpdated?.Invoke(this, StatusResult.HTTPConnecting);
                WebReq = WebRequest.CreateHttp(url + "?" + RandomGen.Next().ToString());
                ServicePointManager.ServerCertificateValidationCallback = delegate { return true; };
                //WebReq.Timeout = 5000;
                if (_UseProxy)
                {
                    if (_ProxyAddress != null)
                        WebReq.Proxy = new WebProxy(_ProxyAddress);
                    else
                        Logger.Log("Proxy address was null, connecting with default proxy...");
                }

                //WebReq.Proxy = new WebProxy("127.0.0.1", 2081);
                WebReq.Headers.Add("isConnected", isConnected.ToString());
                WebReq.Headers.Add("KeepAlive", "false");
                WebReq.Headers.Add(MozProtocol.VersionHeader, MozProtocol.CurrentVersion.ToString());
                WebReq.Headers.Add(MozProtocol.MinimumVersionHeader, MozProtocol.MinimumVersion.ToString());
                WebReq.Headers.Add(MozProtocol.CapabilitiesHeader,
                    ((uint)MozProtocol.ClientCapabilities).ToString());

                if (IsReconnect)
                {
                    WebReq.Headers.Add("KeepAlive", "false");
                    WebReq.Headers.Add("ConKey", ReconConnectionKey);
                }

                DataPadding = RandomGen.Next(20, 1000);
                WebReq.Headers.Add("PD", DataPadding.ToString());
                //WebReq.KeepAlive = false;
                WebReq.Method = "POST";
                using (Stream S = WebReq.GetRequestStream())
                {
                    byte[] PaddBytes = new byte[DataPadding];
                    RandomGen.NextBytes(PaddBytes);
                    S.Write(PaddBytes, 0, DataPadding);
                    S.Write(SendData);
                    S.Flush();
                }

                var resp = await WebReq.GetResponseAsync();
                //HttpClient Client = new HttpClient();
                //HttpContent Cont = new HttpContent(SendData);
                //var httpResult = await Client.PostAsync(ServerURL,);
                using (var stream = resp.GetResponseStream())
                {
                    using (CT.Register(() => stream.Close()))
                    {
                        try
                        {
                            StatusUpdated?.Invoke(this, StatusResult.HTTPConnected);
                            byte[] ReadBuffer = new byte[4096];
                            int BytesRead;
                            while ((BytesRead = await stream.ReadAsync(ReadBuffer, 0, ReadBuffer.Length, CT)) > 0 &&
                                   !CT.IsCancellationRequested)
                            {
                                CTS.Token.ThrowIfCancellationRequested();
                                if (BytesRead == 0)
                                    //Stream closed
                                    break;

                                string ServerMessage = Encoding.UTF8.GetString(ReadBuffer, 0, BytesRead);
                                if (ServerMessage.Trim() != "KAP") Logger.Log(ServerMessage);
                                if (BytesRead > DataPadding)
                                {
                                    ServerCommandOverHTTP?.Invoke(this, ReadBuffer[DataPadding..BytesRead]);
                                }
                                else
                                {
                                    ServerCommandOverHTTP?.Invoke(this, ReadBuffer[..BytesRead]);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.Log(ex.Message + ex.StackTrace);
                            StatusUpdated?.Invoke(this, StatusResult.HTTPDisconnected);
                        }
                        //throw new Exception("Http connection closed.");

                        //Client.Dispose();
                        resp?.Dispose();
                    }
                }

                StatusUpdated?.Invoke(this, StatusResult.HTTPDisconnected);
                if (CTS.IsCancellationRequested) StatusUpdated = null;
                ServerCommandOverHTTP?.Invoke(this, new byte[] { 255, 255, 0, 0 });
                Logger.Log("HttpConnection Closed.");
            }
            catch (Exception ex)
            {
                StatusUpdated?.Invoke(this, StatusResult.HTTPError);
                Logger.Log(ex.Message + ex.StackTrace);
            }
        }

        private async Task BeginHolePunching(HolePunchPeerInfo PeerInfo)
        {
            if ((int)PeerInfo.NatType == 5 && (int)stunResult.NATType == 5)
                //throw new NotSupportedException("Symmetric To Symmetric hole punching isn't supported. at least one peer must be non-symmetric.");
                Logger.Log(
                   "Symmetric To Symmetric hole punching isn't supported. at least one peer must be non-symmetric.");
            udpPuncher Puncher = new udpPuncher();
            if ((int)stunResult.NATType <= 4 && (int)PeerInfo.NatType <= 4)
            {
                await Puncher.PR2PRPunch(stunClient, new IPEndPoint(PeerInfo.ipAddress, PeerInfo.Port),
                   PeerInfo.HolePunchTimeout);
            }
            else if ((int)stunResult.NATType == 5 && (int)PeerInfo.NatType != 5)
            {
                isPunchInProgress = true;
                SymPunchedPorts = await Puncher.Symmetric2PRPunch(new IPEndPoint(PeerInfo.ipAddress, PeerInfo.Port));
                //SymPunchedPorts = await Puncher.SymmetricNatPunchToPR(new IPEndPoint(PeerInfo.SourceipAddress, PeerInfo.DestPort));
                isPunchInProgress = false;
            }
            else
            {
                isPunchInProgress = true;
                SymPunchedPorts = await Puncher.Symmetric2PRPunch(new IPEndPoint(PeerInfo.ipAddress, PeerInfo.Port));
                //SymPunchedPorts = await Puncher.SymmetricNatPunchToPR(new IPEndPoint(PeerInfo.SourceipAddress, PeerInfo.DestPort));
                isPunchInProgress = false;
            }
        }
    }
}
