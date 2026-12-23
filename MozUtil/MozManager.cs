using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        private string _StunServerAddress;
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
        private readonly TransportMode _configuredMode;
        /// <summary>MPRoam that reaches neither roam ports nor stream routes goes on as Reliable (see ConnectAsReliableAsync).</summary>
        private volatile bool _asReliable;
        /// <summary>STUN has said so, whatever the one server asked for the punch says.</summary>
        private volatile bool _natIsSymmetric;
        /// <summary>No STUN server answers; the Moz server takes our address from the HTTP request.</summary>
        private volatile bool _withoutStun;
        private TransportMode uMode => _asReliable ? TransportMode.LiteNet : _configuredMode;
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
            _activity.Standby.Changed += on =>
            {
                if (_paths is { } paths)
                    paths.PowerSaving = on;
            };
            _activity.Standby.AgreedChanged += () => HoldHttpOpen(replaceOnly: true);
            ServerURL = descriptor?.Address ?? ServerHost;
            ChannelCount = MaxChannels;
            _SocksPort = SocksPort;
            _HttpPort = HttpPort;
            HolePunchingTimeout = HolePunchTimeout;
            LocalMode = IsServerLocal;
            _configuredMode = ConnectionMode;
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
            return MPRoamEndpoint.SplitByDirection(endpoints, _descriptor.StreamUpHost, _descriptor.StreamDownHost);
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
            client.DirectHighJitterPath = _highJitterLink;
            client.HighJitterPath = relay?.CombinesInterfaces == true || (_highJitterLink && !unscheduledStreams);
        }

        /// <summary>
        /// The device's screen is off. Once there is little traffic the connection then only does what keeps it reachable, see
        /// <see cref="Clients.Standby"/>. Can be changed at any time.
        /// </summary>
        public bool Standby
        {
            get => _activity.Standby.Wanted;
            set => _activity.Standby.Wanted = value;
        }

        /// <summary>
        /// For a device that wakes up now and then in standby: whether the connection works, after replacing it if necessary.
        /// </summary>
        /// <param name="heardWithin">No need to ask when the server was heard within this time.</param>
        public Task<bool> CheckAliveAsync(TimeSpan timeout, TimeSpan heardWithin = default) =>
            MClient?.CheckAliveAsync(timeout, heardWithin) ?? Task.FromResult(false);

        private volatile MozUtil.Net.NetworkPathPolicy _pathPolicy = MozUtil.Net.NetworkPathPolicy.FromEnvironment() ?? MozUtil.Net.NetworkPathPolicy.Default;
        private volatile MozUtil.Net.NetworkPathSet? _paths;

        /// <summary>
        /// Which network interfaces connections use (the HTTP requests of Reliable always follow the system's routing). Can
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

        /// <summary>
        /// MPRoam keeps a direct UDP connection beside its roam session. MOZ_MPROAM_DIRECT=0 turns it off (tests).
        /// </summary>
        public bool DirectUdp { get; set; } = Environment.GetEnvironmentVariable("MOZ_MPROAM_DIRECT") != "0";

        /// <summary>STUN servers for that connection, best first. Only asked when the Moz server cannot say how we look from
        /// outside; without a list UDP counts as blocked as soon as the server's roam ports are silent.</summary>
        public IReadOnlyList<string> StunServers { get; set; } = Array.Empty<string>();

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
                    client?.CollectDirectPeerStats(snapshot.Left);
                    client?.CollectDirectChannelStats(snapshot.Right);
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
            Logger.OnNewLogArrived -= ForwardLog;
            NewLogArrived = null;
            LatencyUpdated = null;
        }

        private event EventHandler<byte[]>? ServerCommandOverHTTP;
        public event EventHandler<string>? NewLogArrived;
        public event EventHandler<int>? LatencyUpdated;
        public event EventHandler<StatusResult>? StatusUpdated;
        public event EventHandler<SubTunInfo>? SubTunCreated;
        private bool _subscribed;
        private TaskCompletionSource<udpConnectionInfo?>? _sessionRequest;
        private volatile bool _renewing;

        private void ForwardLog(object? sender, string message) => NewLogArrived?.Invoke(sender, message);

        /// <summary>
        /// While a lost connection is being replaced the caller keeps seeing "reconnecting"; the steps in between (STUN, HTTP)
        /// and their failures are repeated until it works and would only flicker.
        /// </summary>
        private void RaiseStatus(StatusResult status)
        {
            if (!_renewing)
                StatusUpdated?.Invoke(this, status);
        }

        /// <summary>Our side of a session request: the socket's public address, as STUN saw it, packed for /InitLN.</summary>
        private sealed class PunchPreparation
        {
            public UdpClient? Socket;
            public STUNQueryResult Stun = null!;
            public byte[] Request = null!;
            public MozUtil.Net.NetworkPath? Path;
            /// <summary>Sockets are tied to <see cref="Path"/>.</summary>
            public bool Bound;
        }

        /// <summary>Asks the STUN server, with longer and longer timeouts; null when it never answers.</summary>
        private async Task<PunchPreparation?> QueryStunAsync(MozUtil.Net.NetworkPath? path, bool bind, bool quiet, int MaxTimeout = 6000)
        {
            const int StunStartTimeout = 400, StunTimeoutIncrementor = 1000;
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
                return new PunchPreparation
                {
                    Stun = new STUNQueryResult
                    {
                        LocalEndPoint = new IPEndPoint(IPAddress.Parse(stunLIP), LPort),
                        PublicEndPoint = new IPEndPoint(IPAddress.Parse(stunPIP), LPort),
                        NATType = stunNatType,
                    }
                };
            }
            int StunTimeout = StunStartTimeout;
            while (true)
            {
                if (CTS.IsCancellationRequested) return null;
                var socket = new UdpClient(AddressFamily.InterNetwork);
                if (LocalMode)
                {
                    await socket.SendAsync(new byte[] { 0 }, 1, new IPEndPoint(IPAddress.Loopback, 65535));
                    return new PunchPreparation
                    {
                        Socket = socket,
                        Stun = new STUNQueryResult
                        {
                            LocalEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 0),
                            PublicEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), 0)
                        }
                    };
                }

                STUNQueryResult result;
                try
                {
                    if ((bind || _paths?.Current.BindProbes == true) && path != null)
                        MozUtil.Net.NetworkPathBinder.Restrict(socket.Client, path);
                    result = MozStun.GetStunResult(socket.Client, _StunServerAddress, StunTimeout);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
                if (result.QueryError == STUNQueryError.Success)
                {
                    if (!quiet) RaiseStatus(StatusResult.StunSuccess);
                    return new PunchPreparation { Socket = socket, Stun = result };
                }

                socket.Dispose();
                if (result.QueryError == STUNQueryError.Timedout)
                {
                    Logger.Log("Stun query timed out after :" + StunTimeout + (bind && path != null ? " on " + path.Name : string.Empty));
                    StunTimeout += StunTimeoutIncrementor;
                    if (StunTimeout > MaxTimeout)
                    {
                        Logger.Log("Stun query failed due to timeouts");
                        if (!quiet) RaiseStatus(StatusResult.StunFailed);
                        return null;
                    }
                }
                else
                {
                    if (!quiet) RaiseStatus(StatusResult.StunFailed);
                    throw new Exception("StunQueryError: " + result.QueryError + result.ServerErrorPhrase);
                }
            }
        }
        public async Task<bool> InitiateConnection()
        {
            // This runs again after a failed attempt; subscribing again handled every server answer twice.
            if (!_subscribed)
            {
                _subscribed = true;
                Logger.OnNewLogArrived += ForwardLog;
                ServerCommandOverHTTP += Program_ServerCommandOverHTTP;
            }
            _asReliable = _natIsSymmetric = _withoutStun = false; // the next attempt tries everything again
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
                    var paths = new MozUtil.Net.NetworkPathSet(PathPolicy) { PowerSaving = _activity.Standby.IsOn };
                    _paths = paths;
                    MZRoamClientRelay relay = CreateRoamRelay(host, paths);
                    _roamRelay = relay;

                    bool mayBeReliable = DirectUdp && relay.HasStreamRoutes && !LocalMode;
                    Task<NatObservation?>? nat = null;
                    bool handshaked = false;
                    try
                    {
                        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(CTS.Token);
                        Task<bool> handshake = relay.InitializeAndHandshakeAsync(HolePunchingTimeout, giveUp.Token);
                        if (mayBeReliable && await Task.WhenAny(handshake, Task.Delay(PrepareReliableAfter, CTS.Token)) != handshake)
                        {
                            nat = FindStunServerAsync(paths);
                            // UDP works here, yet no roam port answers, and no stream has got through either: no need to wait
                            // for the whole timeout. Without STUN the stream routes are the better bet and get all of it.
                            Task wait = Task.WhenAll(nat, Task.Delay(PrepareReliableAfter, CTS.Token));
                            if (await Task.WhenAny(handshake, wait) != handshake && wait.IsCompletedSuccessfully && nat.Result != null)
                                giveUp.Cancel();
                        }
                        handshaked = await handshake;
                    }
                    catch (Exception ex) when (mayBeReliable && !CTS.IsCancellationRequested)
                    {
                        Logger.Log($"[MPRoam] {ex.Message}");
                    }
                    if (mayBeReliable && !handshaked && !CTS.IsCancellationRequested)
                    {
                        relay.Dispose();
                        if (ReferenceEquals(_roamRelay, relay)) _roamRelay = null;
                        return await ConnectAsReliableAsync(nat ?? FindStunServerAsync(paths));
                    }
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
                    return await ConnectWithPunchAsync();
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

                        _ = RequestFirstSessionAsync(new PunchPreparation { Socket = stunClient, Stun = stunResult, Request = PunchInfoBytes });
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

        /// <summary>Whether programs use the connection; everything that keeps it going slows down while they do not.</summary>
        internal readonly ConnectionActivity _activity = new ConnectionActivity();

        private MZRoamClientRelay CreateRoamRelay(string host, MozUtil.Net.NetworkPathSet paths)
        {
            var relay = new MZRoamClientRelay(host, _roamSeed!, _roamPortCount, _roamIntervalSeconds,
                streamEndpoints: BuildStreamRouteEndpoints(host),
                streamOptions: new MozUtil.Clients.MPRoam.StreamRoutePoolOptions
                {
                    ConnectionCount = _descriptor?.StreamConnectionCount > 0 ? _descriptor.StreamConnectionCount : MPRoamProtocol.DefaultConnectionCount,
                    RotateMinSeconds = _streamRotateMin,
                    RotateMaxSeconds = _streamRotateMax,
                    Paths = paths
                },
                paths: paths);
            relay.Activity = _activity;
            relay.CombinesInterfacesChanged += ApplyJitterMode;
            relay.DeliveredBytes = () => MClient?.DeliveredBytes ?? 0;
            relay.RouteClassChanged += routeClass =>
            {
                if (!ReferenceEquals(relay, _roamRelay))
                    return; // replaced, or not in use yet
                MClient?.SetReorderTolerantPath(routeClass == MPRoamRouteClass.Stream);
                ApplyJitterMode();
            };
            return relay;
        }

        /// <summary>Lets <paramref name="client"/>'s next LiteNet socket talk through <paramref name="relay"/>.</summary>
        private void UseRoamRelay(LiteNetMozClient client, MZRoamClientRelay relay)
        {
            _roamRelay = relay;
            client.OutboundPath = relay.OutboundPath;
            client.HasStreamRoutes = () => relay.HasReadyStreamRoute;
            client.PingStreamRoutes = relay.PingStreamRoutes;
            client.SetReorderTolerantPath(relay.RouteClass == MPRoamRouteClass.Stream);
            IPEndPoint relayEndPoint = relay.LocalRelayEndPoint!;
            relay.InjectToLiteNet = (data, start, length) =>
                client.LiteNetManager?.InjectReceived(data, start, length, relayEndPoint) ?? false;
            relay.LiteNetBacklog = () => client.LiteNetManager?.InjectedBacklogBytes ?? 0;
            relay.DescribeLiteNet = () => client.LiteNetManager?.FirstPeer is { } peer
                ? $"sent={client.LiteNetManager.Statistics.PacketsSent} resent={peer.CongestionRetransmits} (lost {peer.CongestionFastRetransmits}) srtt={peer.SmoothedAckRtt:0}ms"
                : string.Empty;
            relay.ServerSchedulesRoutes = (client.ServerCapabilities & MozProtocolCapabilities.StreamRouteScheduling) != 0;
            ApplyJitterMode();
        }

        private const int RoamRenewalTimeoutMs = 8_000;

        /// <summary>
        /// A new roam session in place of one that is lost. A relay's nonce stands for one server session, which the server has
        /// dropped after a long outage or sleep, or with a restart, so it takes a new relay. Before 2026-12-23 MZRoam and MPRoam
        /// gave up instead and stayed disconnected until the user reconnected.
        /// </summary>
        private async Task<ReliableSessionInfo?> RenewRoamSessionAsync(MozUtil.Net.NetworkPath? additional, CancellationToken token)
        {
            if (additional != null || MClient is not { } client || _paths is not { } paths)
                return null;
            _roamRelay?.Dispose(); // its ports and connections belong to the lost session
            MZRoamClientRelay relay = CreateRoamRelay(LocalMode ? "127.0.0.1" : MZRoamProtocol.ExtractHost(ServerURL), paths);
            bool ready = false;
            try
            {
                ready = await relay.InitializeAndHandshakeAsync(Math.Min(HolePunchingTimeout, RoamRenewalTimeoutMs), token) &&
                        relay.LocalRelayEndPoint != null && !string.IsNullOrEmpty(relay.ConnectionKey) && !token.IsCancellationRequested;
                if (!ready)
                    return null;
                UseRoamRelay(client, relay);
                if (CTS.IsCancellationRequested)
                    relay.Dispose(); // Dispose has not seen this one
                if (relay.ServerIp != null && !IPAddress.IsLoopback(relay.ServerIp))
                    ConnectedRemoteIp = relay.ServerIp;
                return new ReliableSessionInfo(new IPEndPoint(IPAddress.Loopback, 0), relay.LocalRelayEndPoint!, relay.ConnectionKey!,
                    STUNNATType.OpenInternet, null, false);
            }
            finally
            {
                if (!ready)
                    relay.Dispose();
            }
        }

        private async Task<bool> ConnectWithPunchAsync()
        {
            StatusUpdated?.Invoke(this, StatusResult.SendingStun);
            _paths = uMode == TransportMode.LiteNet ? new MozUtil.Net.NetworkPathSet(PathPolicy) { Server = await FindServerAsync(), PowerSaving = _activity.Standby.IsOn } : null;
            PunchPreparation? prepared = await PreparePunchAsync(null);
            if (prepared == null)
                return false;
            UsePreparation(prepared);
            _ = RequestFirstSessionAsync(prepared);
            return true;
        }

        /// <summary>When neither a roam port nor a stream route has answered after this long, STUN is asked meanwhile; after
        /// twice as long MPRoam goes on as Reliable if it answers.</summary>
        private static readonly TimeSpan PrepareReliableAfter = TimeSpan.FromSeconds(3);

        private string[] StunList() => new[] { _StunServerAddress }.Concat(StunServers).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToArray();

        /// <summary>
        /// MPRoam, but only the server's HTTP endpoint can be reached, for example a server behind a NAT with its HTTP side
        /// behind a CDN. /InitLN names the server's UDP address and makes it send first, so from here on this is Reliable in
        /// every respect: several interfaces, resuming, new sessions. The next connection starts with MPRoam again.
        /// </summary>
        private async Task<bool> ConnectAsReliableAsync(Task<NatObservation?> stun)
        {
            NatObservation? nat = await stun;
            CTS.Token.ThrowIfCancellationRequested();
            Logger.Log("[MPRoam] No roam port and no stream route answers; asking the server over HTTP for a direct UDP connection" +
                       (nat == null ? ", without STUN." : "."));
            _asReliable = true;
            _withoutStun = nat == null;
            _natIsSymmetric = nat is { IsSymmetric: true };
            if (nat?.Source != null)
                _StunServerAddress = nat.Source;
            if (await ConnectWithPunchAsync())
                return true;
            StatusUpdated?.Invoke(this, StatusResult.UDPError);
            return false;
        }

        /// <summary>A STUN server that answers here, over the first allowed interface where one does.</summary>
        private async Task<NatObservation?> FindStunServerAsync(MozUtil.Net.NetworkPathSet paths)
        {
            MozUtil.Net.NetworkPathSelection selection = paths.Current;
            MozUtil.Net.NetworkPath?[] candidates = selection.Bind ? selection.Paths.Where(p => p.CanReach4).ToArray()
                : new[] { selection.IsSystemRouted ? null : selection.Paths.FirstOrDefault() };
            foreach (MozUtil.Net.NetworkPath? path in candidates)
            {
                UdpNetworkState state = UdpNetworkState.For(path);
                // What a Moz server has told us does not name a STUN server, but ours is as good as any then.
                if (await state.FindNatAsync(() => NatProbe.SweepStunAsync(StunList(), path, selection.BindProbes, CancellationToken.None)) is { } nat)
                    return nat;
            }
            return null;
        }

        /// <summary>Without STUN: the server sees our address in the HTTP request, and most NATs keep the port number.</summary>
        private PunchPreparation PrepareBlindPunch(MozUtil.Net.NetworkPath? path, bool bind)
        {
            var socket = new UdpClient(AddressFamily.InterNetwork);
            if (bind && path != null)
                MozUtil.Net.NetworkPathBinder.Restrict(socket.Client, path);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
            var local = (IPEndPoint)socket.Client.LocalEndPoint!;
            var stun = new STUNQueryResult { LocalEndPoint = local, PublicEndPoint = new IPEndPoint(IPAddress.Any, local.Port), NATType = STUNNATType.PortRestricted };
            return new PunchPreparation
            {
                Socket = socket, Stun = stun, Path = path, Bound = bind && path != null,
                Request = MozStatic.SerializePunchInfo(stun, HolePunchingTimeout)
            };
        }

        private async Task<IPAddress?> FindServerAsync()
        {
            if (LocalMode)
                return IPAddress.Loopback;
            try
            {
                string host = MZRoamProtocol.ExtractHost(ServerURL);
                if (IPAddress.TryParse(host, out IPAddress? address))
                    return address;
                IPAddress[] found = await MozUtil.Net.HostResolver.ResolveAsync(host);
                return found.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? found.FirstOrDefault();
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                return null; // for example only the HTTP proxy can resolve it
            }
        }

        /// <summary>
        /// STUN (and the port range of a symmetric NAT). Over <paramref name="only"/>, or over the first allowed interface where
        /// STUN works; null when it failed.
        /// </summary>
        private async Task<PunchPreparation?> PreparePunchAsync(MozUtil.Net.NetworkPath? only)
        {
            if (only != null)
            {
                // The public address would have to be given by hand, and only one can be.
                return _SkipStun || !only.CanReach4 ? null : await PreparePunchOverAsync(only, bind: true, quiet: true, 1400);
            }
            MozUtil.Net.NetworkPathSelection selection = _paths?.Current ?? MozUtil.Net.NetworkPathSelection.System;
            if (selection.IsBlocked)
            {
                Logger.Log("Every network interface is turned off in the settings.");
                return null;
            }
            MozUtil.Net.NetworkPath[] candidates = selection.Paths.Where(p => p.CanReach4).ToArray();
            if (_withoutStun)
                return PrepareBlindPunch(candidates.FirstOrDefault(), selection.Bind);
            for (int i = 0; i < candidates.Length - 1 && selection.Bind; i++)
            {
                try
                {
                    if (await PreparePunchOverAsync(candidates[i], bind: true, quiet: true, 1400) is { } prepared)
                        return prepared;
                }
                catch (Exception ex)
                {
                    Logger.Log($"STUN over {candidates[i].Name} failed: {ex.Message}");
                }
            }
            return await PreparePunchOverAsync(selection.Bind ? candidates.LastOrDefault() : candidates.FirstOrDefault(),
                selection.Bind, quiet: false, 6000);
        }

        private async Task<PunchPreparation?> PreparePunchOverAsync(MozUtil.Net.NetworkPath? path, bool bind, bool quiet, int maxTimeout)
        {
            PunchPreparation? prepared = await QueryStunAsync(path, bind, quiet, maxTimeout);
            if (prepared == null)
                return null;
            prepared.Path = path;
            prepared.Bound = bind && path != null;
            STUNQueryResult stun = prepared.Stun;
            if (LocalMode)
            {
                stun.PublicEndPoint.Address = IPAddress.Parse("127.0.0.1");
                stun.PublicEndPoint.Port = stun.LocalEndPoint.Port;
            }

            if (_ForceSymmetric || _natIsSymmetric) stun.NATType = STUNNATType.Symmetric;
            Logger.Log(
               $"Nat type: {stun.NATType} Local EP{stun.LocalEndPoint} Pub EP: {stun.PublicEndPoint}{(prepared.Bound ? " on " + path!.Name : string.Empty)}");
            if ((int)stun.NATType <= 4)
            {
                prepared.Request = MozStatic.SerializePunchInfo(stun, HolePunchingTimeout);
                return prepared;
            }

            //it is symmetric.
            PortRange PRange;
            try
            {
                PRange = await MozStun.GetPortRangeCachedAsync(stun, 10, _StunServerAddress, 2000, prepared.Bound || _paths?.Current.BindProbes == true ? path : null);
            }
            catch
            {
                prepared.Socket?.Dispose();
                throw;
            }
            int multiplyer = 1;
            if (symmetricConnectionClientCount > 1000) multiplyer = symmetricConnectionClientCount / 1000;
            prepared.Request = MozStatic.SerializePunchInfo(stun,
               PRange.PortStart - 500 * multiplyer, PRange.PortsCount + 1000 * multiplyer, HolePunchingTimeout);
            return prepared;
        }

        /// <summary>
        /// For a new session after an outage. The first connection took its time to find the NAT type (17 s when the STUN server
        /// is silent); now somebody is waiting, so after 2 s it goes on without STUN, and the next attempt asks another server.
        /// </summary>
        private async Task<PunchPreparation?> PrepareRenewalAsync()
        {
            if (LocalMode || _SkipStun || _withoutStun)
                return await PreparePunchAsync(null);
            MozUtil.Net.NetworkPathSelection selection = _paths?.Current ?? MozUtil.Net.NetworkPathSelection.System;
            if (selection.IsBlocked)
                return await PreparePunchAsync(null);
            MozUtil.Net.NetworkPath? path = selection.Paths.FirstOrDefault(p => p.CanReach4);
            try
            {
                if (await PreparePunchOverAsync(path, selection.Bind, quiet: true, 1400) is { } prepared)
                    return prepared;
            }
            catch (Exception ex)
            {
                Logger.Log($"STUN failed: {ex.Message}");
            }
            string[] others = StunServers.Where(server => !string.IsNullOrWhiteSpace(server)).ToArray();
            if (others.Length > 0)
                _StunServerAddress = others[(Array.IndexOf(others, _StunServerAddress) + 1) % others.Length];
            Logger.Log("No answer from the STUN server; asking for a session without it.");
            return PrepareBlindPunch(path, selection.Bind);
        }

        private void UsePreparation(PunchPreparation prepared)
        {
            stunClient = prepared.Socket;
            stunResult = prepared.Stun;
        }

        /// <summary>Ends the HTTP requests kept open for the current session.</summary>
        private CancellationTokenSource? _sessionHttp;

        /// <summary>How long the server may take to answer /InitLN.</summary>
        private static readonly TimeSpan SessionRequestTimeout = TimeSpan.FromSeconds(20);

        /// <summary>Asks for a session and returns what the server offers; null when it refused, failed or did not answer in time.</summary>
        /// <param name="additional">For one more interface; the current session and its HTTP requests stay.</param>
        private async Task<udpConnectionInfo?> RequestSessionAsync(byte[] punchInfo, bool additional, CancellationToken token)
        {
            await _sessionRequests.WaitAsync(token); // answers carry nothing that tells which request they belong to
            try
            {
                return await RequestSessionCoreAsync(punchInfo, additional, token);
            }
            finally
            {
                _sessionRequests.Release();
            }
        }

        private readonly SemaphoreSlim _sessionRequests = new SemaphoreSlim(1, 1);

        private async Task<udpConnectionInfo?> RequestSessionCoreAsync(byte[] punchInfo, bool additional, CancellationToken token)
        {
            var answer = new TaskCompletionSource<udpConnectionInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _sessionRequest, answer)?.TrySetResult(null);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
            var http = CancellationTokenSource.CreateLinkedTokenSource(CTS.Token);
            Task poll = Task.Run(() => PollHttpServer(punchInfo, uMode is TransportMode.BaleTun or TransportMode.MZRoam ? TransportMode.LiteNet : uMode, false, http.Token,
                abortUnanswered: request.Token, additional: additional));
            // The request stays open after the answer, and ends early when it failed.
            _ = poll.ContinueWith(_ => answer.TrySetResult(null), TaskScheduler.Default);
            Task first = await Task.WhenAny(answer.Task, Task.Delay(SessionRequestTimeout, token));
            if (first != answer.Task)
            {
                Logger.Log("The server did not answer the session request.");
                answer.TrySetResult(null);
                request.Cancel();
            }
            Interlocked.CompareExchange(ref _sessionRequest, null, answer);
            udpConnectionInfo? session = await answer.Task;
            if (additional && session != null)
                return session; // the server ends that request by itself
            // The request that brought the new session replaces the old session's; a failed one ends here.
            (session != null ? Interlocked.Exchange(ref _sessionHttp, http) : http)?.Cancel();
            return session;
        }

        private async Task RequestFirstSessionAsync(PunchPreparation prepared)
        {
            udpConnectionInfo? session = await RequestSessionAsync(prepared.Request, additional: false, CTS.Token);
            if (CTS.IsCancellationRequested)
                return;
            if (session != null)
            {
                await StartUdpTun(session, prepared);
                return;
            }
            StatusUpdated?.Invoke(this, StatusResult.UDPError);
            StatusUpdated?.Invoke(this, StatusResult.UDPDisconnected);
            await RestartLaterAsync();
        }

        /// <summary>A replacement for a session that can no longer be resumed (see LiteNetMozClient.RenewSession).</summary>
        private async Task<ReliableSessionInfo?> RenewSessionAsync(MozUtil.Net.NetworkPath? additional, CancellationToken token)
        {
            PunchPreparation? prepared = null;
            if (additional == null)
                _renewing = true;
            try
            {
                prepared = additional == null ? await PrepareRenewalAsync() : await PreparePunchAsync(additional);
                if (prepared == null)
                    return null;
                if (additional == null)
                    UsePreparation(prepared);
                udpConnectionInfo? session = await RequestSessionAsync(prepared.Request, additional != null, token);
                if (session?.ConnectionKey == null)
                    return null;
                if (additional == null)
                    UseServerAddress(session.ipAddress);
                return new ReliableSessionInfo(prepared.Stun.LocalEndPoint, new IPEndPoint(session.ipAddress, session.Port),
                    session.ConnectionKey, prepared.Stun.NATType, prepared.Path, prepared.Bound);
            }
            finally
            {
                prepared?.Socket?.Dispose(); // LiteNet takes over its port
                if (additional == null)
                    _renewing = false;
            }
        }

        private void UseServerAddress(IPAddress? address)
        {
            if (address == null || IPAddress.IsLoopback(address))
                return;
            ConnectedRemoteIp = address;
            if (uMode == TransportMode.LiteNet && _paths is { } paths)
                paths.Server = address; // the HTTP host may be another machine
        }

        private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(5);

        /// <summary>For callers that leave the manager running after it reported a failure (the CLI does; the app disposes it).</summary>
        private async Task RestartLaterAsync()
        {
            try
            {
                while (!CTS.IsCancellationRequested)
                {
                    await Task.Delay(RestartDelay, CTS.Token);
                    if (await InitiateConnection())
                        return;
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task StartUdpTun(udpConnectionInfo udpInfo, PunchPreparation? prepared = null)
        {
            try
            {
                //Normal for now, hardcoded
                Logger.WriteLineWithColor("Disposed old udp client.", ConsoleColor.Yellow);
                IPEndPoint LocalEP = stunResult.LocalEndPoint;
                IPEndPoint ServerEP = new IPEndPoint(udpInfo.ipAddress, udpInfo.Port);
                UseServerAddress(udpInfo.ipAddress);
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
                    MClient = new LiteNetMozClient(LocalEP, ServerEP, ChannelCount, SocksPort, HTTPPort) { Activity = _activity };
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
                    if (uMode == TransportMode.LiteNet)
                    {
                        MClient.RenewSession = RenewSessionAsync;
                        MClient.Paths = _paths;
                    }
                    else if (udpInfo.udpMode == TransportMode.MZRoam)
                    {
                        MClient.RenewSession = RenewRoamSessionAsync;
                        MClient.SameSessionWindow = TimeSpan.Zero; // a new one works in every case, and costs as little
                    }
                    MClient.symmetricConnectionClientCount = symmetricConnectionClientCount;
                    ApplyJitterMode();
                    MClient.HighJitterSuggested += (sender, e) => HighJitterSuggested?.Invoke(this, e);
                    MClient.SetReorderTolerantPath(_roamRelay?.RouteClass == MPRoamRouteClass.Stream);
                    if (udpInfo.udpMode == TransportMode.MZRoam && _roamRelay is { } roamRelay)
                    {
                        LiteNetMozClient roamClient = MClient;
                        UseRoamRelay(roamClient, roamRelay);
                        MClient.ServerCapabilitiesReceived += (sender, capabilities) =>
                        {
                            if (_roamRelay is { } current)
                                current.ServerSchedulesRoutes = (capabilities & MozProtocolCapabilities.StreamRouteScheduling) != 0;
                            ApplyJitterMode();
                        };
                        if (DirectUdp && roamRelay.HasStreamRoutes && _paths is { } paths)
                        {
                            roamClient.DirectSessions = new MozUtil.Clients.MPRoam.DirectSessionSource(() => _roamRelay!, roamClient, paths, StunList(),
                                (punch, token) => RequestSessionAsync(punch, additional: true, token));
                        }
                    }
                    await MClient.Start(udpInfo, stunResult.NATType, prepared?.Path, prepared?.Bound == true);
                    //StatusUpdated?.Invoke(this, StatusResult.Disconnected);
                }
                else if (uMode == TransportMode.BaleTun)
                {
                    GoLangBaleTunProcess.StandardInput.WriteLine(ServerEP.ToString());
                    Logger.Log(GoLangBaleTunProcess.StandardError.ReadLine());
                    MClient = new LiteNetMozClient(new IPEndPoint(IPAddress.Any, 0), new IPEndPoint(IPAddress.Any, 8185),
                       ChannelCount, SocksPort, HTTPPort) { Activity = _activity };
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
                if (!CTS.IsCancellationRequested) _ = RestartLaterAsync();
            }
        }

        private void MClient_HttpKeepAliveRequested(object? sender, EventArgs e)
        {
            HoldHttpOpen();
        }

        private readonly object _heldHttpLock = new object();
        private CancellationTokenSource? _heldHttp;

        /// <summary>
        /// Keeps a request open at the server, which writes to it every 30 s. Each of these would wake a phone in standby, so
        /// the request is replaced by one with a long interval then (<paramref name="replaceOnly"/>: if there is one at all).
        /// </summary>
        internal void HoldHttpOpen(bool replaceOnly = false, byte[]? data = null)
        {
            CancellationTokenSource held;
            lock (_heldHttpLock)
            {
                if ((replaceOnly && _heldHttp == null) || CTS.IsCancellationRequested)
                    return;
                held = CancellationTokenSource.CreateLinkedTokenSource(_sessionHttp?.Token ?? CTS.Token);
                _heldHttp?.Cancel();
                _heldHttp = held;
            }
            _ = Task.Run(() => PollHttpServer(data ?? new byte[] { 0, 0, 0, 0 }, uMode, true, held.Token)).ContinueWith(_ =>
            {
                lock (_heldHttpLock)
                {
                    if (_heldHttp == held) _heldHttp = null;
                    held.Dispose();
                }
            }, TaskScheduler.Default);
        }

        private void MClient_PortsChanged(object? sender, Tuple<int, int, int> e)
        {
            this._SocksPort = e.Item1;
            this._HttpPort = e.Item2;
            this._MtProtoPort = e.Item3;
        }

        private void Program_ServerCommandOverHTTP(object? sender, byte[] e)
        {
            if (e[0] == 255 && uMode != TransportMode.MZRoam)
                //Http connection Closed.
                try
                {
                    if (!ReferenceEquals(MClient, null))
                        if (!CTS.IsCancellationRequested && MClient.isRunning)
                            HoldHttpOpen(data: e);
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
                        if (Interlocked.Exchange(ref _sessionRequest, null) is { } request)
                            request.TrySetResult(udpInfo);
                        else
                            Logger.Log("Ignored a session offer that nobody waits for any more.");
                        break;
                    case ServerCommands.KeepAlive:
                        //Do nothing
                        break;
                }
            }
        }

        private bool IsOwnProxy(Uri? proxy) => proxy is { IsLoopback: true } && (proxy.Port == HTTPPort || proxy.Port == SocksPort);

        /// <summary>
        /// While DNS does not answer, the URL with the address from before in it, and the Host header it needs then
        /// (see <see cref="MozUtil.Net.HostResolver"/>).
        /// </summary>
        internal static async Task<(Uri Url, string? Host)> WithoutDnsAsync(Uri url, CancellationToken token)
        {
            if (url.HostNameType != UriHostNameType.Dns)
                return (url, null);
            try
            {
                (IPAddress[] addresses, bool fromMemory) = await MozUtil.Net.HostResolver.FindAsync(url.DnsSafeHost, token);
                if (!fromMemory)
                    return (url, null);
                IPAddress address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
                string host = url.IsDefaultPort ? url.Host : url.Host + ":" + url.Port;
                return (new UriBuilder(url) { Host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString() }.Uri, host);
            }
            catch (SocketException)
            {
                return (url, null); // it will fail with the usual message, or a proxy of the system knows the name
            }
        }

        public async Task PollHttpServer(byte[] SendData, TransportMode Mode, bool isConnected = false,
           CancellationToken CT = default, bool IsReconnect = false, string ReconConnectionKey = "",
           CancellationToken abortUnanswered = default, bool additional = false)
        {
            void Report(StatusResult status)
            {
                if (!additional) RaiseStatus(status);
            }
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

                Report(StatusResult.HTTPConnecting);
                var target = new Uri(url + "?" + RandomGen.Next().ToString());
                (Uri reached, string? hostHeader) = _UseProxy ? (target, null) : await WithoutDnsAsync(target, CT);
                HttpWebRequest WebReq = WebRequest.CreateHttp(reached);
                if (hostHeader != null) WebReq.Host = hostHeader; // also the name for TLS
                if (!additional) this.WebReq = WebReq;
                using CancellationTokenRegistration abort = abortUnanswered.Register(WebReq.Abort);
                ServicePointManager.ServerCertificateValidationCallback = delegate { return true; };
                //WebReq.Timeout = 5000;
                if (_UseProxy)
                {
                    if (_ProxyAddress != null)
                        WebReq.Proxy = new WebProxy(_ProxyAddress);
                    else
                        Logger.Log("Proxy address was null, connecting with default proxy...");
                }
                else if (IsOwnProxy(WebReq.Proxy?.GetProxy(target)))
                    WebReq.Proxy = null; // MozVPN is the system's proxy, and this is about bringing its connection back

                //WebReq.Proxy = new WebProxy("127.0.0.1", 2081);
                WebReq.Headers.Add("isConnected", isConnected.ToString());
                WebReq.Headers.Add("KeepAlive", "false");
                if (isConnected && _activity.Standby.IsAgreed)
                    WebReq.Headers.Add(MozProtocol.HoldIntervalHeader, KeepAliveTimes.MaxPingSeconds.ToString());
                WebReq.Headers.Add(MozProtocol.VersionHeader, MozProtocol.CurrentVersion.ToString());
                WebReq.Headers.Add(MozProtocol.MinimumVersionHeader, MozProtocol.MinimumVersion.ToString());
                WebReq.Headers.Add(MozProtocol.CapabilitiesHeader,
                    ((uint)MozProtocol.ClientCapabilities).ToString());

                if (IsReconnect)
                {
                    WebReq.Headers.Add("KeepAlive", "false");
                    WebReq.Headers.Add("ConKey", ReconConnectionKey);
                }

                int padding = RandomGen.Next(20, 1000); // several requests can be open at once
                DataPadding = padding;
                WebReq.Headers.Add("PD", padding.ToString());
                //WebReq.KeepAlive = false;
                WebReq.Method = "POST";
                using (Stream S = WebReq.GetRequestStream())
                {
                    byte[] PaddBytes = new byte[padding];
                    RandomGen.NextBytes(PaddBytes);
                    S.Write(PaddBytes, 0, padding);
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
                            Report(StatusResult.HTTPConnected);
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
                                if (BytesRead > padding)
                                {
                                    ServerCommandOverHTTP?.Invoke(this, ReadBuffer[padding..BytesRead]);
                                }
                                else
                                {
                                    ServerCommandOverHTTP?.Invoke(this, ReadBuffer[..BytesRead]);
                                }
                            }
                        }
                        catch (Exception) when (CT.IsCancellationRequested && !CTS.IsCancellationRequested)
                        {
                            // Replaced by a newer session's request.
                        }
                        catch (Exception ex)
                        {
                            Logger.Log(ex.Message + ex.StackTrace);
                            Report(StatusResult.HTTPDisconnected);
                        }
                        //throw new Exception("Http connection closed.");

                        //Client.Dispose();
                        resp?.Dispose();
                    }
                }

                // Another session's request has taken over, or this one brought none: nothing to report or to continue.
                if (additional || (!CTS.IsCancellationRequested &&
                    (isConnected ? CT.IsCancellationRequested : _sessionHttp is { } current && CT != current.Token)))
                    return;
                Report(StatusResult.HTTPDisconnected);
                if (CTS.IsCancellationRequested) StatusUpdated = null;
                ServerCommandOverHTTP?.Invoke(this, new byte[] { 255, 255, 0, 0 });
                Logger.Log("HttpConnection Closed.");
            }
            catch (Exception ex)
            {
                Report(StatusResult.HTTPError);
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
