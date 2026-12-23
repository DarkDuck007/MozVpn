using LiteNetLib;
using LiteNetLib.Utils;
using Microsoft.AspNetCore.Hosting.Server;
using MozUtil;
using MozUtil.NatUtils;
using MozUtil.Types;
using MTProtoProxy;
using STUN;
using System.Collections.Concurrent;
using System;
using System.Buffers.Text;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Net;
using System.Net.Sockets;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Timers;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace DirtySocksASP
{
   public class LNClient : INetEventListener, IDisposable
   {
      int _disposed;
      int IdlingTImer = 1;
      int SrvLocalPort { get; set; }
      private byte MaxChannels = 64;
      NetManager? _Server;
      private volatile bool _reorderTolerantPath;

      /// <summary>MPRoam: downstream goes over striped stream routes (see NetPeer.ReorderTolerantPath).</summary>
      public void SetReorderTolerantPath(bool tolerant)
      {
         _reorderTolerantPath = tolerant;
         NetManager? server = _Server;
         if (server == null)
            return;
         // Not ConnectedPeerList: it refills one shared list, and stream reader threads call this concurrently.
         var peers = new List<NetPeer>(1);
         server.GetPeersNonAlloc(peers, ConnectionState.Connected);
         foreach (NetPeer peer in peers)
            peer.ReorderTolerantPath = tolerant;
      }
      public NetManager? LiteNetManager { get { return _Server; } }

      /// <summary>MPRoam: sends LiteNet's packets straight onto the session's stream routes (after StartRoamSession).</summary>
      public void SetOutboundPath(INetOutboundPath path)
      {
         if (_Server != null)
            _Server.OutboundPath = path;
      }

      public int InjectedBacklogBytes => _Server?.InjectedBacklogBytes ?? 0;

      /// <summary>MPRoam: a packet from a stream route, handed to LiteNet without the loopback socket. False = not taken.</summary>
      public bool InjectReceived(byte[] data, int start, int length, IPEndPoint relay) =>
         _Server?.InjectReceived(data, start, length, relay) ?? false;

      readonly List<NetPeer> _Peers = new List<NetPeer>();
      HttpContext? _context;
      STUNQueryResult? _StunResult;
      string? LNConnectionKey;
      public string? ConnectionKey { get { return LNConnectionKey; } }
      readonly Dictionary<int, int> PeerLatencies = new Dictionary<int, int>();
      readonly ConcurrentDictionary<ushort, LNConnection> connections = new ConcurrentDictionary<ushort, LNConnection>();
      System.Timers.Timer ServerStatsUpdateTimer = new System.Timers.Timer();
      readonly System.Timers.Timer IdleTransportGuardTimer = new(5000) { AutoReset = true };
      List<int> ServerStatsUpdatePeers = new List<int>();
      ServerStatusInformation SSI = new ServerStatusInformation();
      readonly ConcurrentDictionary<int, (ushort Version, ushort Minimum, MozProtocolCapabilities Capabilities)> PeerProtocols = new();
      readonly bool HttpProtocolCompatible;
      public ushort HttpClientProtocolVersion { get; }
      public ushort HttpClientMinimumProtocolVersion { get; }
      public MozProtocolCapabilities HttpClientCapabilities { get; }
      MTProtoProxyServer? _mtProtoServer;
      long _lastTransportBytesSent;
      long _idleTransportBytesSent;
      int _idleTransportGuardRunning;
      long _lastStreamClosedTicks;
      // Connection IDs closed recently. Clients allocate IDs incrementally (wrapping at 65535), so data that
      // arrives for one of these is a late packet of the closed stream (client closes travel on channel 0 and
      // can overtake data on the stream channel), not a new stream: opening a backend connection for it would
      // feed mid-stream bytes to the SOCKS server and leak a connection.
      readonly ConcurrentDictionary<ushort, long> _recentlyClosedIds = new ConcurrentDictionary<ushort, long>();
      static readonly long RecentlyClosedWindowTicks = TimeSpan.FromSeconds(30).Ticks;
      // After a stream closes, LiteNet may still be draining its reliable window (up to thousands of packets).
      // That traffic is legitimate and must not trip the idle-flood guard.
      static readonly TimeSpan IdleGuardDrainGrace = TimeSpan.FromSeconds(15);
      const long MinSuspiciousIdleBytesPerSample = 64L * 1024;
      const long MaxIdleTransportBytesPerSample = 2L * 1024 * 1024;
      const long MaxIdleTransportBytesTotal = 4L * 1024 * 1024;
      private readonly bool _isRoamSession;
      public int LocalListenPort => SrvLocalPort;
      public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
      public event EventHandler? Disposed;
      readonly CancellationTokenSource _disposeCts = new();
      // UTC ticks since which this client has had no connected LiteNet peer; 0 while one is connected.
      long _noPeerSinceTicks = DateTime.UtcNow.Ticks;

      int PeerCount
      {
         get { lock (_Peers) return _Peers.Count; }
      }

      /// <summary>
      /// True when the transport is gone or no peer has been connected for longer than <paramref name="grace"/>.
      /// Uses the NetManager's own peer count rather than <see cref="_Peers"/>, which can hold stale entries.
      /// </summary>
      public bool IsAbandoned(long nowTicks, TimeSpan grace)
      {
         if (IsDisposed)
            return true;
         NetManager? server = _Server;
         if (server != null && !server.IsRunning)
            return true;
         if (server != null && server.ConnectedPeersCount > 0)
         {
            Interlocked.Exchange(ref _noPeerSinceTicks, 0);
            return false;
         }
         long since = Interlocked.Read(ref _noPeerSinceTicks);
         if (since == 0)
         {
            Interlocked.CompareExchange(ref _noPeerSinceTicks, nowTicks, 0);
            return false;
         }
         return nowTicks - since > grace.Ticks;
      }

      public LNClient(HttpContext context)
      {
         _context = context;
         ServerStatsUpdateTimer.Elapsed += ServerStatsUpdateTimer_Elapsed;
         IdleTransportGuardTimer.Elapsed += IdleTransportGuardTimer_Elapsed;

         HttpProtocolCompatible = ReadHttpProtocolHeaders(context.Request.Headers,
            out ushort version, out ushort minimum, out MozProtocolCapabilities capabilities);
         HttpClientProtocolVersion = version;
         HttpClientMinimumProtocolVersion = minimum;
         HttpClientCapabilities = capabilities;
         context.Response.Headers[MozProtocol.VersionHeader] = MozProtocol.CurrentVersion.ToString();
         context.Response.Headers[MozProtocol.MinimumVersionHeader] = MozProtocol.MinimumVersion.ToString();
         context.Response.Headers[MozProtocol.CapabilitiesHeader] = ((uint)MozProtocol.ServerCapabilities).ToString();
      }

      public LNClient(ushort version, ushort minimumVersion, MozProtocolCapabilities capabilities)
      {
         _isRoamSession = true;
         ServerStatsUpdateTimer.Elapsed += ServerStatsUpdateTimer_Elapsed;
         IdleTransportGuardTimer.Elapsed += IdleTransportGuardTimer_Elapsed;
         HttpProtocolCompatible = MozProtocol.IsCompatible(version, minimumVersion);
         HttpClientProtocolVersion = version;
         HttpClientMinimumProtocolVersion = minimumVersion;
         HttpClientCapabilities = capabilities;
      }

      public (int LocalPort, byte[] ConnectionKeyBytes) StartRoamSession() => StartSession(direct: false);

      /// <summary>
      /// A UDP session that a client asked for over its roam session (ClientCommands.OpenDirectSession): reached on a public
      /// port of its own, as after /InitLN, but without HTTP or STUN. Independent of the roam session from here on.
      /// </summary>
      private static (int LocalPort, byte[] ConnectionKeyBytes) StartDirectSession(LNClient roamSession, HolePunchPeerInfo client)
      {
         var session = new LNClient(roamSession.HttpClientProtocolVersion, roamSession.HttpClientMinimumProtocolVersion,
            roamSession.HttpClientCapabilities);
         var started = session.StartSession(direct: true);
         roamSession._directSessions[started.LocalPort] = session;
         session.Disposed += (_, _) => roamSession._directSessions.TryRemove(started.LocalPort, out LNClient? _);
         // As after /InitLN the server sends first. A client that does not know its public address is punched at every address
         // its routes come from, at its local port, which most NATs keep.
         IPAddress[] targets = client.ipAddress.Equals(IPAddress.Any) || client.ipAddress.Equals(IPAddress.IPv6Any)
            ? roamSession.KnownClientAddresses?.Invoke().Take(MaxPunchedAddresses).ToArray() ?? Array.Empty<IPAddress>()
            : new[] { client.ipAddress };
         Logger.Log($"Direct session on port {started.LocalPort}: punching {string.Join(", ", targets.Select(t => t.ToString()))} " +
                    $"port {client.Port}{(client.PortsCount > 1 ? "-" + (client.Port + client.PortsCount - 1) : string.Empty)}.");
         foreach (IPAddress target in targets)
         {
            var at = new HolePunchPeerInfo
            {
               NatType = client.NatType, addressFamily = target.AddressFamily, ipAddress = target,
               HolePunchTimeout = client.HolePunchTimeout, Port = client.Port, PortsCount = client.PortsCount
            };
            _ = Task.Run(async () =>
            {
               try { await session.AttemptHolePunchingAsync(at); }
               catch (Exception ex) { Logger.LogException(ex); }
            });
         }
         return started;
      }

      /// <summary>Addresses the client of a roam session is seen at now (UDP route, TCP and WebSocket connections).</summary>
      public Func<IReadOnlyList<IPAddress>>? KnownClientAddresses { get; set; }
      private const int MaxPunchedAddresses = 4;

      // Every session costs a socket, two threads and up to 10 s of punching. A client asks for one per network interface.
      private const int DirectSessionBurst = 6;
      private static readonly long DirectSessionWindowTicks = TimeSpan.FromSeconds(3).Ticks;
      private readonly Queue<long> _directSessionTimes = new();

      private bool MayOpenDirectSession()
      {
         long now = DateTime.UtcNow.Ticks;
         lock (_directSessionTimes)
         {
            while (_directSessionTimes.TryPeek(out long at) && now - at >= DirectSessionWindowTicks)
               _directSessionTimes.Dequeue();
            if (_directSessionTimes.Count >= DirectSessionBurst)
               return false;
            _directSessionTimes.Enqueue(now);
            return true;
         }
      }

      private void OpenDirectSession(NetPeer peer, byte[] packet)
      {
         if (packet.Length < 8)
            return;
         ushort requestId = BitConverter.ToUInt16(packet, 6);
         int port = 0;
         byte[]? key = null;
         if (_isRoamSession && MayOpenDirectSession())
         {
            try
            {
               HolePunchPeerInfo client = MozStatic.DeserializePunchInfo(packet, 8);
               client.PortsCount = Math.Clamp(client.PortsCount, 1, MaxPunchedPorts);
               (port, key) = StartDirectSession(this, client);
            }
            catch (Exception ex)
            {
               Logger.Log($"Could not open a direct session: {ex.Message}");
            }
         }
         peer.Send(ServerCommandUtils.BuildDirectSessionCommand(requestId, port, key, PublicAddresses.Server), DeliveryMethod.ReliableUnordered);
      }

      // The direct sessions opened over this roam session, by port.
      private readonly ConcurrentDictionary<int, LNClient> _directSessions = new();
      /// <summary>Sent for direct sessions whose own way has failed; not this session's traffic.</summary>
      private long _relayedBytes;
      // Of a direct session: the roam session's peer its packets go over, once the client has asked for that.
      private DirectRelay? _relay;
      private volatile NetPeer? _relayCarrier;

      private void ReceiveRelayed(LNClient roamSession, NetPeer carrier, byte[] message)
      {
         NetManager? server = _Server;
         NetPeer? own;
         lock (_Peers)
            own = _Peers.FirstOrDefault(p => p.ConnectionState == ConnectionState.Connected);
         if (server == null || own == null)
            return;
         _relayCarrier = carrier; // the roam session may have got another peer
         if (_relay == null)
         {
            System.Net.IPEndPoint address = own.EndPoint;
            _relay = new DirectRelay(SrvLocalPort, () => _relayCarrier, (data, start, length) => server.InjectReceived(data, start, length, address))
            {
               Sent = bytes => Interlocked.Add(ref roamSession._relayedBytes, bytes)
            };
            server.SendOverride = _relay.Send;
            own.NotePathChange();
            Logger.Log($"Direct session on port {SrvLocalPort}: its packets go over the roam session now.");
         }
         _relay.Receive(message);
      }

      /// <summary>A symmetric client asks for the 1000 ports around those it was given, plus 1000.</summary>
      private const int MaxPunchedPorts = 4000;

      private const int DefaultPingIntervalMs = 5000;
      private const int DefaultDisconnectTimeoutMs = 20000;
      private long _keepAliveTimeoutMs;

      /// <summary>
      /// The client has asked to be left alone (a phone in standby): how long it may be silent; 0 as long as it has not.
      /// Everything that ends quiet sessions, routes and ports has to respect this.
      /// </summary>
      public long QuietTimeoutMs => Interlocked.Read(ref _keepAliveTimeoutMs);

      private void SetKeepAlive(KeepAliveTimes times)
      {
         NetManager? server = _Server;
         if (server == null)
            return;
         Interlocked.Exchange(ref _keepAliveTimeoutMs, times.IsDefault ? 0 : times.TimeoutSeconds * 1000L);
         // Its request has just arrived, so a shorter limit starts from now.
         server.DisconnectTimeout = times.IsDefault ? DefaultDisconnectTimeoutMs : times.TimeoutSeconds * 1000;
         server.PingInterval = times.IsDefault ? DefaultPingIntervalMs : times.PingSeconds * 1000;
      }

      private (int LocalPort, byte[] ConnectionKeyBytes) StartSession(bool direct)
      {
         if (!HttpProtocolCompatible)
            throw new InvalidOperationException("Incompatible Moz protocol version for MZRoam session.");

         byte[] connKeyBytes = new byte[16];
         System.Security.Cryptography.RandomNumberGenerator.Fill(connKeyBytes);
         LNConnectionKey = Convert.ToBase64String(connKeyBytes);

         _Server = new NetManager(this)
         {
            ChannelsCount = MaxChannels,
            AutoRecycle = true,
            UpdateTime = 1,
            SimulatePacketLoss = false,
            SimulateLatency = false,
            EnableStatistics = true,
            UnsyncedEvents = true,
            DisconnectTimeout = DefaultDisconnectTimeoutMs,
            PingInterval = DefaultPingIntervalMs,
            SenderCongestionControl = StaticServers.SenderCongestionControl,
         };
         if (!(direct ? _Server.Start(0) : _Server.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0)))
            throw new InvalidOperationException("No UDP port could be opened.");
         StartCongestionDebugLog();
         _lastTransportBytesSent = _Server.Statistics.BytesSent;
         IdleTransportGuardTimer.Start();

         SrvLocalPort = _Server.LocalPort;
         ClientManager.AddReliableClient(SrvLocalPort, this);

         _ = Task.Run(async () =>
         {
            while (IdlingTImer >= 0 && Volatile.Read(ref _disposed) == 0)
            {
               IdlingTImer++;
               if (IdlingTImer > 30)
               {
                  this.Dispose();
                  IdlingTImer = -60;
                  break;
               }
               await Task.Delay(1000);
            }
         });

         return (SrvLocalPort, connKeyBytes);
      }

      System.Threading.Timer? _ccDebugTimer;
      long _ccDebugLastBytes;
      /// <summary>MOZ_CC_DEBUG=1: log each peer's congestion-control state every 500 ms while data flows.</summary>
      void StartCongestionDebugLog()
      {
         if (Environment.GetEnvironmentVariable("MOZ_CC_DEBUG") != "1" || _Server == null)
            return;
         _ccDebugTimer = new System.Threading.Timer(_ =>
         {
            var srv = _Server;
            if (srv == null || !srv.IsRunning) { _ccDebugTimer?.Dispose(); return; }
            long bytes = srv.Statistics.BytesSent;
            long delta = bytes - _ccDebugLastBytes;
            _ccDebugLastBytes = bytes;
            if (delta <= 0) return;
            var peers = new List<NetPeer>(1);
            srv.GetPeersNonAlloc(peers, ConnectionState.Connected);
            foreach (var p in peers)
               Logger.Log($"[CC] t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} sent={delta * 2 / 1024}KB/s state={p.CongestionState} cwnd={p.CongestionWindow:F0} inflight={p.CongestionInFlight} " +
                          $"bw={p.CongestionBandwidthMbit:F1}Mbit minrtt={p.CongestionMinRtt:F1} srtt={p.SmoothedAckRtt:F1} pkts={srv.Statistics.PacketsSent} rtx={p.CongestionRetransmits} fast={p.CongestionFastRetransmits} reo={p.CongestionReorderWindowMs:F0}ms hj={(p.HighJitterPath ? p.HighJitterEngaged ? "engaged" : "idle" : "off")} mtu={p.Mtu}");
         }, null, 500, 500);
      }

      private void IdleTransportGuardTimer_Elapsed(object? sender, ElapsedEventArgs e)
      {
         if (Interlocked.Exchange(ref _idleTransportGuardRunning, 1) != 0)
            return;

         try
         {
            NetManager? server = _Server;
            if (server == null || !server.IsRunning)
               return;

            long bytesSent = server.Statistics.BytesSent - Interlocked.Read(ref _relayedBytes);
            long delta = Math.Max(0, bytesSent - Interlocked.Exchange(ref _lastTransportBytesSent, bytesSent));
            bool draining = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastStreamClosedTicks) <
                            IdleGuardDrainGrace.Ticks;
            if (connections.Count != 0 || draining || delta < MinSuspiciousIdleBytesPerSample)
            {
               // Do not accumulate normal transport keep-alives forever. Only consecutive
               // samples containing meaningful idle traffic contribute to the guard.
               Interlocked.Exchange(ref _idleTransportBytesSent, 0);
               return;
            }

            long idleTotal = Interlocked.Add(ref _idleTransportBytesSent, delta);
            if (delta < MaxIdleTransportBytesPerSample && idleTotal < MaxIdleTransportBytesTotal)
               return;

            foreach (NetPeer peer in server.ConnectedPeerList.ToArray())
            {
               int orderedQueued = 0;
               int unorderedQueued = 0;
               for (byte channel = 0; channel < MaxChannels; channel++)
               {
                  orderedQueued += peer.GetPacketsCountInReliableQueue(channel, true);
                  unorderedQueued += peer.GetPacketsCountInReliableQueue(channel, false);
               }

               Logger.Log($"Disconnecting idle peer {peer.Id}: transport sent {delta} bytes in 5 seconds " +
                          $"with zero proxy connections ({orderedQueued} ordered and {unorderedQueued} unordered queued packets).");
               peer.Disconnect();
            }
            Interlocked.Exchange(ref _idleTransportBytesSent, 0);
         }
         finally
         {
            Volatile.Write(ref _idleTransportGuardRunning, 0);
         }
      }

      private static bool ReadHttpProtocolHeaders(IHeaderDictionary headers, out ushort version, out ushort minimum,
         out MozProtocolCapabilities capabilities)
      {
         version = MozProtocol.LegacyVersion;
         minimum = MozProtocol.LegacyVersion;
         capabilities = MozProtocolCapabilities.None;
         if (!headers.ContainsKey(MozProtocol.VersionHeader))
            return true; // No advertisement means a legacy v1 client.

         if (!ushort.TryParse(headers[MozProtocol.VersionHeader], out version) ||
             !ushort.TryParse(headers[MozProtocol.MinimumVersionHeader], out minimum))
            return false;

         if (uint.TryParse(headers[MozProtocol.CapabilitiesHeader], out uint capabilityMask))
            capabilities = (MozProtocolCapabilities)capabilityMask;

         bool compatible = MozProtocol.IsCompatible(version, minimum);
         Logger.Log($"HTTP client advertised Moz protocol v{version} (minimum v{minimum}); " +
                    $"capabilities={capabilities}; compatible={compatible}.");
         return compatible;
      }

      private async Task<DisconnectionReason?> AttemptHolePunchingAsync(HolePunchPeerInfo PeerInfo)
      {
         byte[] PunchPacket = new byte[2] { 255, 255 };
         if (PeerInfo.ipAddress.ToString() == "0.0.0.0")
         {
            PeerInfo.ipAddress = PublicAddresses.OfClient(_context) ?? throw new NullReferenceException("Remote IP Address was null.");
         }
         IPEndPoint ClientEndpoint = new IPEndPoint(PeerInfo.ipAddress, PeerInfo.Port);
         if (_StunResult?.NATType == STUNNATType.Symmetric && PeerInfo.NatType == STUNNATType.Symmetric)
         {
            return DisconnectionReason.ServerException;
         }
         if (PeerInfo.NatType == STUNNATType.Symmetric)
         {
            IPEndPoint TempEP;
            for (int j = 0; j < 100; j++)
            {
               for (int i = PeerInfo.Port; i < PeerInfo.PortsCount + PeerInfo.Port; i++)
               {
                  TempEP = new IPEndPoint(PeerInfo.ipAddress, i);
                  _Server.SendUnconnectedMessage(PunchPacket, TempEP);
               }
               if (PeerCount == 0 && !IsDisposed)
               {
                  await Task.Delay(100);
               }
               else
               {
                  break;
               }
            }
         }
         else
         {
            for (int i = 0; i < 100; i++)
            {
               for (int j = 0; j < 5; j++)
               {
                  _Server.SendUnconnectedMessage(PunchPacket, ClientEndpoint);
               }
               if (PeerCount == 0 && !IsDisposed)
               {
                  await Task.Delay(100);
               }
               else
               {
                  break;
               }
            }
         }
         return null;
      }
      private void ServerStatsUpdateTimer_Elapsed(object? sender, ElapsedEventArgs? e)
      {
         if (ReferenceEquals(_Server, null))
         {
            ServerStatsUpdateTimer.Stop();
            return;
         }
         GCMemoryInfo inf = GC.GetGCMemoryInfo();
         SSI.LastTcpSocketCreationLatency = (int)StaticData.LastTcpClientMakeDelayTicks;
         SSI.AverageTcpSocketCreationLatency = (int)StaticData.GetAvgTcpClientCreationDelayTicks();
         SSI.TotalTcpSocketCreations = (int)StaticData.TotalLocalTcpClientsMade;
         SSI.ActiveTcpSockets = (int)StaticData.TotalActiveConnections;
         SSI.TotalLNServers = ClientManager.ReliableClients.Count();
         SSI.TotalThreads = Process.GetCurrentProcess().Threads.Count;
         SSI.GCTotalMemory = GC.GetTotalMemory(false);
         SSI.GCMemoryLoadBytes = inf.MemoryLoadBytes;
         SSI.GCHeapSizeBytes = inf.HeapSizeBytes;
         SSI.GCTotalCommittedBytes = inf.TotalCommittedBytes;
         SSI.TotalUpstreamBytes = -999;
         SSI.TotalDownstreamBytes = -999;
         SSI.Uptime = DateTime.UtcNow.Ticks - StaticData.ServerStartDateTime.Ticks;
         SSI.TotalKeepAliveHttpConnections = StaticData.HttpKeepAliveConnectionsCount;
         foreach (int item in ServerStatsUpdatePeers)
         {
            NetPeer? Peer = _Server.GetPeerById(item);
            if (Peer != null)
            {
               SSI.CurrentClientChannelsCount = Peer.NetManager.ChannelsCount;
               SSI.CurrentClientConnectionsCount = (ushort)connections.Count;
               SSI.CurrentClientTotalUpstream = Peer.NetManager.Statistics.BytesSent;
               SSI.CurrentClientTotalDownstream = Peer.NetManager.Statistics.BytesReceived;
               SSI.CurrentClientPacketLossPercent = Peer.NetManager.Statistics.PacketLossPercent;
               int latencyMs;
               lock (PeerLatencies)
               {
                  if (!PeerLatencies.TryGetValue(Peer.Id, out latencyMs))
                     latencyMs = -999;
               }
               SSI.CurrentClientLatencyMiliseconds = latencyMs;
               byte[] Packet = ServerCommandUtils.BuildServerStatusInformation(SSI, 6);
               byte[] ServerCommandBytes = BitConverter.GetBytes((ushort)ServerCommands.ServerStatusUpdate);
               Array.Copy(ServerCommandBytes, 0, Packet, 4, ServerCommandBytes.Length);
               Peer.Send(Packet, DeliveryMethod.ReliableUnordered);
            }
         }
      }
      public async Task AttemptReconnectAsync(HttpContext context)
      {
         if (context.Request.Headers.Keys.Contains("newcontext"))//Discard Old Context
         {
            if (context.Request.Headers["newcontext"].ToString().ToLower() == "true")
            {
               _context?.Abort();
               _context = context;
               await StartAsync();
            }
            else
            {
               context.Response.StatusCode = (int)HttpStatusCode.NotImplemented;
               return;
            }
         }
         else
         {
            context.Response.StatusCode = (int)HttpStatusCode.NotImplemented;
            return;
         }
      }
      public async Task<DisconnectionReason> StartAsync(bool Reconnect = false)
      {
         int padding = 0;
         if (_context == null)
         {
            return DisconnectionReason.ServerException;
         }
         if (!HttpProtocolCompatible)
         {
            _context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            await _context.Response.WriteAsync("Incompatible Moz protocol version.");
            return DisconnectionReason.ServerException;
         }
         if (_context.Request.Headers.ContainsKey("isConnected"))
         {
            if (_context.Request.Headers["isConnected"] == "True")
            {
               await KeepAliveAsync();
               return DisconnectionReason.UserDisconnected;
            }
         }
         if (_context.Request.Headers.ContainsKey("PD"))
         {
            if (int.TryParse(_context.Request.Headers["PD"], out int PD))
            {
               padding = PD;
            }
            else
            {
               Logger.Log($"Invalid value in padding header {_context.Request.Headers["PD"]}");
            }
         }
         try
         {
            Random RND = new Random();
            if (Reconnect)
            {
               byte[] PBuffer = new byte[1024];
               int PRead = await _context.Request.Body.ReadAsync(PBuffer);
               HolePunchPeerInfo ReconPeerInfo = MozStatic.DeserializePunchInfo(PBuffer[0..PRead], padding);

               var PRes = await AttemptHolePunchingAsync(ReconPeerInfo);
               if (PRes != null)
                  return (DisconnectionReason)PRes;

               using (MemoryStream Mem = new MemoryStream())
               {
                  if (padding != 0)
                  {
                     byte[] PaddingBytes = new byte[padding];
                     RND.NextBytes(PaddingBytes);
                     await Mem.WriteAsync(PaddingBytes);
                  }
                  byte[] ConnKeyBytes2 = new byte[16];
                  if (LNConnectionKey == null)
                  {
                     Logger.Log("We're fucked again. why indeed...");
                     RND.NextBytes(ConnKeyBytes2);
                     LNConnectionKey = Convert.ToBase64String(ConnKeyBytes2);
                  }
                  byte[] ConnKeyBytes = Convert.FromBase64String(LNConnectionKey);
                  Mem.WriteByte((byte)((int)ServerCommands.BeginUdpClient));
                  byte[] ConInfo = MozStatic.SerializeUdpConnectionInfo(TransportMode.LiteNet, _StunResult.PublicEndPoint.Address,
                  _StunResult.PublicEndPoint.Port, ConnKeyBytes);
                  await Mem.WriteAsync(ConInfo);
                  await Mem.FlushAsync();
                  await _context.Response.Body.WriteAsync(Mem.ToArray());
               }
            }
            else
            {
               byte[] Buffer = new byte[1024];
               Logger.Log("Reading request body...");
               int Read = await _context.Request.Body.ReadAsync(Buffer);
               HolePunchPeerInfo PeerInfo = MozStatic.DeserializePunchInfo(Buffer[0..Read], padding);
               UdpClient stunClient = new UdpClient();
               if (StaticServers.LocalServerMode)
               {
                  await stunClient.SendAsync(new byte[] { 0 }, 1, new IPEndPoint(IPAddress.Loopback, 65535));
                  _StunResult = new STUNQueryResult() { LocalEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), (stunClient.Client.LocalEndPoint as IPEndPoint).Port), PublicEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), (stunClient.Client.LocalEndPoint as IPEndPoint).Port) };

               }
               else if (StaticData.CurrentServerAddress is not null)
               {
                  await stunClient.SendAsync(new byte[] { 0 }, 1, new IPEndPoint(IPAddress.Loopback, 65535));
                  _StunResult = new()
                  {
                     LocalEndPoint = new IPEndPoint(IPAddress.Parse("0.0.0.0"),
                       (stunClient.Client.LocalEndPoint as IPEndPoint).Port),
                     PublicEndPoint = new IPEndPoint(IPAddress.Parse(StaticData.CurrentServerAddress),
                       (stunClient.Client.LocalEndPoint as IPEndPoint).Port),
                     NATType = STUNNATType.PortRestricted
                  };
               }
               else
               {
                  Logger.Log("Doing alternative stun result manipulation method.");
                  if (string.IsNullOrWhiteSpace(StaticData.CurrentServerAddress))
                  {
                     StaticData.CurrentServerAddress = await StunHelpers.GetPublicIPAsync();
                  }
                  await stunClient.SendAsync(new byte[] { 0 }, 1, new IPEndPoint(IPAddress.Loopback, 65535));
                  _StunResult = new()
                  {
                     LocalEndPoint = new IPEndPoint(IPAddress.Parse("0.0.0.0"),
                       (stunClient.Client.LocalEndPoint as IPEndPoint).Port),
                     PublicEndPoint = new IPEndPoint(IPAddress.Parse(StaticData.CurrentServerAddress),
                       (stunClient.Client.LocalEndPoint as IPEndPoint).Port),
                     NATType = STUNNATType.PortRestricted
                  };
                  Logger.Log($"Alternative stun result: {_StunResult.PublicEndPoint}");

                  //_StunResult = await StunHelpers.ForceStunAsync(stunClient.Client);
               }
               //if (StaticServers.LocalServerMode)
               //   _StunResult.PublicEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.1"), _StunResult.LocalEndPoint.Port);


               byte[] ConnKeyBytes = new byte[16];
               RND.NextBytes(ConnKeyBytes);
               LNConnectionKey = Convert.ToBase64String(ConnKeyBytes);
               //if (PeerInfo.NatType == STUNNATType.Symmetric)
               //{
               //   throw new NotImplementedException();
               //}
               using (MemoryStream Mem = new MemoryStream())
               {
                  if (padding != 0)
                  {
                     byte[] PaddingBytes = new byte[padding];
                     RND.NextBytes(PaddingBytes);
                     await Mem.WriteAsync(PaddingBytes);
                  }
                  Mem.WriteByte((byte)((int)ServerCommands.BeginUdpClient));
                  byte[] ConInfo = MozStatic.SerializeUdpConnectionInfo(TransportMode.LiteNet, _StunResult.PublicEndPoint.Address,
                  _StunResult.PublicEndPoint.Port, ConnKeyBytes);
                  await Mem.WriteAsync(ConInfo);
                  await Mem.FlushAsync();
                  await _context.Response.Body.WriteAsync(Mem.ToArray());
               }
               await _context.Response.Body.FlushAsync();
               int ListenPort = _StunResult.LocalEndPoint.Port;
               stunClient.Dispose();
               _Server = new NetManager(this)
               {
                  ChannelsCount = MaxChannels,
                  AutoRecycle = true,
                  UpdateTime = 1,
                  SimulatePacketLoss = false,
                  SimulateLatency = false,
                  EnableStatistics = true,
                  UnsyncedEvents = true,
                  DisconnectTimeout = 20000,
                  PingInterval = 5000,
                  SenderCongestionControl = StaticServers.SenderCongestionControl,
               };
               _Server.Start(ListenPort);
               StartCongestionDebugLog();
               _lastTransportBytesSent = _Server.Statistics.BytesSent;
               IdleTransportGuardTimer.Start();

               ClientManager.AddReliableClient(_Server.LocalPort, this);
               SrvLocalPort = _Server.LocalPort;
               Logger.Log("Beginning hole punching");
               var res = await AttemptHolePunchingAsync(PeerInfo);
               if (res != null)
                  return (DisconnectionReason)res;
            }
            // Wait at least 2 s, and for a late peer up to 30 s, but never forever: the old `||` condition
            // spun until a peer appeared, so a client that gave up during hole punching left this request
            // and its registered NetManager (receive + 1 ms logic threads) alive for the life of the process.
            int LooperI = 0;
            CancellationToken requestAborted = _context.RequestAborted;
            while (((PeerCount == 0 && LooperI < 600) || LooperI < 40) &&
                   !IsDisposed && !requestAborted.IsCancellationRequested)
            {
               LooperI++;
               await Task.Delay(50);
            }
            NetPeer[] peers;
            lock (_Peers) peers = _Peers.ToArray();
            Logger.Log($"Peers = {peers.Length}");
            if (peers.Length != 0 && !IsDisposed)
            {
               NetPeer connectedPeer = peers.FirstOrDefault(p => p.ConnectionState == ConnectionState.Connected) ?? peers[0];
               if (connectedPeer.ConnectionState == ConnectionState.Connected)
               {
                  Logger.Log($"PeerStatus: {connectedPeer.ConnectionState.ToString()}, Keeping alive...");
                  if (_context.Request.Headers.ContainsKey("KeepAlive"))
                  {
                     if (_context.Request.Headers["KeepAlive"] == "true")
                     {
                        await KeepAliveAsync();

                        Logger.Log($"PeerStatus: {connectedPeer.ConnectionState.ToString()}, KeepAlive loop broke.");
                     }
                     else
                     {
                        //await _context.Response.Body.WriteAsync(new byte[4096].ToArray());
                     }
                  }
                  else
                  {
                     //await _context.Response.Body.WriteAsync(new byte[4096].ToArray());
                  }

                  Logger.Log($"PeerStatus: {connectedPeer.ConnectionState.ToString()}, KeepAlive was disabled.");
               }
            }
            else if (!IsDisposed)
            {
               _ = Task.Run(async () =>
               {
                  while (IdlingTImer >= 0 && !IsDisposed)
                  {
                     IdlingTImer++;
                     if (IdlingTImer > 30)
                     {
                        this.Dispose();
                        IdlingTImer = -60;
                        break;
                     }
                     await Task.Delay(1000);
                  }
               });
            }

            return DisconnectionReason.UserDisconnected;
         }
         catch (Exception ex)
         {
            this.Dispose();
            return DisconnectionReason.ServerException;
         }
      }

      public void Dispose()
      {
         if (Interlocked.Exchange(ref _disposed, 1) == 0)
         {
            try
            {
               _disposeCts.Cancel();
               _Server?.Stop();
               IdleTransportGuardTimer.Stop();
               ServerStatsUpdateTimer.Stop();
               _context?.Connection.RequestClose();
               foreach (var item in connections.Values)
               {
                  item?.Close();
               }
               _mtProtoServer?.Dispose();
            }
            catch (Exception)
            {

            }
            finally
            {
               ClientManager.RemoveReliableClient(SrvLocalPort, this);
               lock (_Peers) _Peers.Clear();
               IdleTransportGuardTimer.Dispose();
               ServerStatsUpdateTimer.Dispose();
               try { Disposed?.Invoke(this, EventArgs.Empty); } catch { }
            }
         }
      }

      public void OnConnectionRequest(ConnectionRequest request)
      {
         Logger.Log("Connection request received.");
         var peer = request.AcceptIfKey(LNConnectionKey);
         if (peer == null)
            return;
         lock (_Peers)
         {
            if (!_Peers.Contains(peer))
               _Peers.Add(peer);
         }
      }

      public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
      {
         Logger.Log(socketError.ToString());
      }

      public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
      {
         lock (PeerLatencies) PeerLatencies[peer.Id] = latency * 2;
         if (!_isRoamSession && (DateTime.UtcNow - StaticData.ServerStartDateTime).Minutes % 5 == 0)
         {
            if (StaticData.HttpKeepAliveConnectionsCount == 0)
            {
               try
               {
                  byte[] SendBuffer = new byte[6];
                  byte[] CommandBytes = BitConverter.GetBytes((ushort)ServerCommands.KeepAlive);
                  Array.Copy(CommandBytes, 0, SendBuffer, 4, CommandBytes.Length);
                  peer.Send(SendBuffer, DeliveryMethod.ReliableUnordered);
               }
               catch (Exception ex)
               {
                  Logger.LogException(ex);
                  throw;
               }
            }
         }
         //throw new NotImplementedException();
      }
      //ArraySegment<byte> ReceiveBuffer = new ArraySegment<byte>();
      public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
      {
         if (deliveryMethod == DeliveryMethod.Unreliable)
         {
            byte[] RecDataUnrel = reader.RawData[reader.UserDataOffset..(reader.UserDataSize + reader.UserDataOffset)];
            if (RecDataUnrel.Length >= 2)
            {
               ushort conID = BitConverter.ToUInt16(RecDataUnrel, 0);
               if (conID == 0)
               {
                  if (DirectRelay.TryReadPort(RecDataUnrel, out int directPort) &&
                      _directSessions.TryGetValue(directPort, out LNClient? direct))
                     direct.ReceiveRelayed(this, peer, RecDataUnrel);
                  return;
               }
               LNUdpConnection? udpCon;
               lock (udpConnections)
               {
                  udpConnections.TryGetValue(conID, out udpCon);
               }
               if (udpCon != null)
               {
                  _ = udpCon.SendDataToTargetAsync(RecDataUnrel[2..]);
               }
            }
            return;
         }
         //System.Threading.Thread.Sleep(10);
         //Process packets here, assign channels, etc...
         //ReceiveBuffer = reader.RawData;
         byte[] RecData = reader.RawData[reader.UserDataOffset..(reader.UserDataSize + reader.UserDataOffset)];
         if (RecData.Length < 2)
         {
            Logger.Log("Ignored malformed LiteNet packet shorter than a connection id.");
            return;
         }
         //Console.WriteLine($"Server received {RecData.Length - 2} ({RecData.Length}) on chan {channelNumber}");
         ushort ConnectionID = BitConverter.ToUInt16(RecData, 0);
         try
         {
            //if (ConnectionID == ushort.MaxValue)
            //{
            //   ConnectionID = BitConverter.ToUInt16(RecData, 2);
            //   long StopwatchTicks = Stopwatch.GetTimestamp();
            //   TcpClient Cli = new TcpClient("127.0.0.1", StaticServers.MTServerPort);
            //   long StopwatchAfterTicks = Stopwatch.GetTimestamp();
            //   StaticData.AddTcpClientCreationDelayTick(StopwatchAfterTicks - StopwatchTicks);
            //   //ReliableConnection Con = new ReliableConnection(ConnectionID, Cli, ClientEP, RufConm, KeyHol);
            //   LNConnection Con = new LNConnection(ConnectionID, channelNumber, Cli, peer.Id, ref _Server, 100);
            //   //Logger.Log($"Peer ID: {PeerID}, Connection ID: {ConnectionID}, ChannelID {ChannelID}");
            //   //Con.PeerID = PeerID;
            //   Con.BoundChannelID = channelNumber;
            //   Con.ConnectionClosed += Con_ConnectionClosed;
            //   Con.DataAvailable += Con_DataAvailable;
            //   connections.Add(ConnectionID, Con);
            //   Interlocked.Increment(ref StaticData._TotalActiveConnections);
            //   _ = Con.StartConnectionAsync();
            //   _ = Con.SendDataToServerAsync(Data);
            //   return;
            //}
            if (ConnectionID == 0)
            {
               if (RecData.Length < 4)
                  return;
               ushort ConIDToRemove = BitConverter.ToUInt16(RecData, 2);
               if (ConIDToRemove == 0)//Custom client commands over udp
               {
                  if (RecData.Length < 6)
                     return;
                  ushort Command = BitConverter.ToUInt16(RecData, 4);
                  ClientCommands CommandType = (ClientCommands)((int)Command);
                  switch (CommandType)
                  {
                     case ClientCommands.RequestServerStats:
                        int interval = ClientCommandUtils.ReadServerStatsRequestCommand(RecData, 6);
                        if (interval > 0)
                        {
                           if (!ServerStatsUpdatePeers.Contains(peer.Id)) // clients ask again after a reconnect
                              ServerStatsUpdatePeers.Add(peer.Id);
                           ServerStatsUpdateTimer.Interval = interval;
                           ServerStatsUpdateTimer_Elapsed(this, null);
                           ServerStatsUpdateTimer.Start();
                        }
                        else
                        {
                           ServerStatsUpdatePeers.Remove(peer.Id);
                           ServerStatsUpdateTimer.Stop();
                        }
                        break;
                     case ClientCommands.OpenEndToEndCustomPipe:
                        {
                           var pipeInfo = ClientCommandUtils.ReadPipeInfo(RecData, 6);
                            if (pipeInfo.SockProto == ProtocolType.Tcp)
                            {
                               var tcs = new TaskCompletionSource<LNConnection>();
                               lock (pendingConnections)
                               {
                                  pendingConnections[pipeInfo.ConnectionID] = tcs;
                               }
                               _ = Task.Run(async () =>
                               {
                                  try
                                  {
                                     TcpClient tcpCli = new TcpClient();
                                     await tcpCli.ConnectAsync(pipeInfo.IPAddress!, pipeInfo.DestinationPort);
 
                                     LNConnection Con = new LNConnection(pipeInfo.ConnectionID, pipeInfo.Channel, tcpCli, peer, 100);
                                     Con.BoundChannelID = pipeInfo.Channel;
                                     Con.ConnectionClosed += Con_ConnectionClosed;
                                     Con.DataAvailable += Con_DataAvailable;
                                     AddStream(Con);
                                     tcs.TrySetResult(Con);
                                  }
                                  catch (Exception ex)
                                  {
                                     Logger.Log($"Failed to open custom TCP pipe to {pipeInfo.IPAddress}:{pipeInfo.DestinationPort}: {ex.Message}");
                                     tcs.TrySetException(ex);
                                     byte[] CloseConReqBuffer = new byte[4];
                                     BitConverter.GetBytes(pipeInfo.ConnectionID).CopyTo(CloseConReqBuffer, 2);
                                     peer.Send(CloseConReqBuffer, DeliveryMethod.ReliableUnordered);
                                  }
                                  finally
                                  {
                                     lock (pendingConnections)
                                     {
                                        pendingConnections.Remove(pipeInfo.ConnectionID);
                                     }
                                  }
                               });
                            }
                           else if (pipeInfo.SockProto == ProtocolType.Udp)
                           {
                              try
                              {
                                 UdpClient udpCli = new UdpClient();
                                 udpCli.Connect(pipeInfo.IPAddress!, pipeInfo.DestinationPort);

                                 var udpCon = new LNUdpConnection(pipeInfo.ConnectionID, pipeInfo.Channel, udpCli, peer);
                                 udpCon.ConnectionClosed += (s, cid) =>
                                 {
                                    lock (udpConnections)
                                    {
                                       udpConnections.Remove(cid);
                                    }
                                 };
                                 lock (udpConnections)
                                 {
                                    udpConnections[pipeInfo.ConnectionID] = udpCon;
                                 }
                                 _ = udpCon.StartReceiveAsync();
                              }
                              catch (Exception ex)
                              {
                                 Logger.Log($"Failed to open custom UDP pipe to {pipeInfo.IPAddress}:{pipeInfo.DestinationPort}: {ex.Message}");
                              }
                           }
                        }
                        break;
                     case ClientCommands.NewMtProtoPipe:
                        if (RecData.Length < 8)
                        {
                           SendMtProtoResult(peer, false);
                           break;
                        }

                        try
                        {
                           _mtProtoServer ??= StaticServers.StartMtProtoServer();
                        }
                        catch (Exception ex)
                        {
                           Logger.Log($"Unable to start MTProto server: {ex.Message}");
                           SendMtProtoResult(peer, false);
                           break;
                        }

                        ConnectionID = BitConverter.ToUInt16(RecData, 6);
                        if (connections.ContainsKey(ConnectionID))
                        {
                           SendMtProtoResult(peer, false);
                           break;
                        }

                        long StopwatchTicks = Stopwatch.GetTimestamp();
                        TcpClient Cli = new("127.0.0.1", _mtProtoServer.Port);
                        long StopwatchAfterTicks = Stopwatch.GetTimestamp();
                        StaticData.AddTcpClientCreationDelayTick(StopwatchAfterTicks - StopwatchTicks);
                        LNConnection Con = new(ConnectionID, channelNumber, Cli, peer, 100);
                        Con.ConnectionClosed += Con_ConnectionClosed;
                        Con.DataAvailable += Con_DataAvailable;
                        AddStream(Con);
                        SendMtProtoResult(peer, true);
                        break;
                     case ClientCommands.OpenDirectSession:
                        OpenDirectSession(peer, RecData);
                        break;
                     case ClientCommands.SetKeepAlive:
                        SetKeepAlive(KeepAliveTimes.Read(RecData, 6));
                        break;
                     case ClientCommands.CustomUdpRelay:
                        _ = CreateNewUdpRelayAsync(RecData, peer.Id);

                        break;
                     case ClientCommands.ProtocolHello:
                        if (!MozProtocol.TryReadHello(RecData, 6, out ushort version, out ushort minimum,
                            out MozProtocolCapabilities capabilities))
                        {
                           Logger.Log("Ignored malformed Moz protocol hello from client.");
                           break;
                        }
                        if (!MozProtocol.IsCompatible(version, minimum))
                        {
                           Logger.Log($"Rejected incompatible client protocol range v{minimum}-v{version}.");
                           peer.Disconnect();
                           break;
                        }

                        PeerProtocols[peer.Id] = (version, minimum, capabilities);
                        peer.HighJitterPath = (capabilities & MozProtocolCapabilities.HighJitterPath) != 0;
                        peer.Send(ServerCommandUtils.BuildProtocolHelloCommand(MozProtocol.ServerCapabilities),
                           DeliveryMethod.ReliableUnordered);
                        Logger.Log($"Negotiated Moz protocol v{version} with client {peer.Id}; capabilities: {capabilities}.");
                        break;
                     default:
                        break;
                  }
                  return;
               }
               else if (RecData.Length == 4)
               {
                  // Also covers a close that overtakes the stream's first data packet.
                  _recentlyClosedIds[ConIDToRemove] = DateTime.UtcNow.Ticks;
                  if (connections.TryGetValue(ConIDToRemove, out LNConnection? closing))
                  {
                     // From another peer: the client lost the one this stream belongs to. An orderly end would make a
                     // truncated upload look complete.
                     if (ReferenceEquals(closing.Peer, peer))
                        closing.Close();
                     else
                        closing.Abort();
                  }
                  lock (udpConnections)
                  {
                     if (udpConnections.TryGetValue(ConIDToRemove, out var udpCon))
                     {
                        udpCon.Close();
                     }
                  }
                  if (PeerSupports(peer.Id, MozProtocolCapabilities.StreamCloseAcknowledgement))
                     peer.Send(RecData, DeliveryMethod.ReliableUnordered);
                  return;
               }

            }
            else
            {
               _ = HandlePacketAsync(ConnectionID, channelNumber, RecData[2..], peer);
            }
         }
         catch (Exception ex)
         {
            Logger.LogException(ex);
         }

         //throw new NotImplementedException();
      }

      private static void SendMtProtoResult(NetPeer peer, bool succeeded)
      {
         byte[] SendBuffer = new byte[7];
         byte[] OutCmd = BitConverter.GetBytes((ushort)ServerCommands.EndToEndPipeCreationResult);
         Array.Copy(OutCmd, 0, SendBuffer, 4, OutCmd.Length);
         SendBuffer[6] = succeeded ? (byte)255 : (byte)0;
         peer.Send(SendBuffer, DeliveryMethod.ReliableUnordered);
      }

      private bool PeerSupports(int peerId, MozProtocolCapabilities capability)
      {
         return PeerProtocols.TryGetValue(peerId, out var protocol) &&
                (protocol.Capabilities & capability) == capability;
      }

      private volatile Dictionary<byte, SubTunInfo> UdpRelaysDictionary = new Dictionary<byte, SubTunInfo>();//key is ID.
      private readonly Dictionary<ushort, LNUdpConnection> udpConnections = new Dictionary<ushort, LNUdpConnection>();
      private readonly Dictionary<ushort, TaskCompletionSource<LNConnection>> pendingConnections = new Dictionary<ushort, TaskCompletionSource<LNConnection>>();

      private async Task CreateNewUdpRelayAsync(byte[] CommandBytes, int PeerID, int CommandOffset = 6)
      {
         SubTunInfo TunInformation = ClientCommandUtils.ReadRelayRequestCommand(CommandBytes, CommandOffset);
         TunInformation.PeerID = PeerID;
         bool res = UdpRelaysDictionary.TryAdd(TunInformation.ID, TunInformation);
         byte[] SendPacket = new byte[CommandOffset + 2];
         if (res)
         {
            //from 4 to 5 is command
            BitConverter.GetBytes((ushort)ServerCommands.UdpRelayResult).CopyTo(SendPacket, 4);
            //byte 6 is relay ID
            SendPacket[6] = TunInformation.ID;
            //Byte 7 is result. 255 for success.
            SendPacket[7] = 255;
            _Server.GetPeerById(PeerID).Send(SendPacket, DeliveryMethod.ReliableUnordered);
         }
         else
         {
            //Byte 7 0 for failure
            SendPacket[7] = 0;
         }
      }
      private async Task HandlePacketAsync(ushort ConnectionID, byte ChannelID, ArraySegment<byte> Data, NetPeer peer)
      {
          try
          {
             if (connections.TryGetValue(ConnectionID, out var con) && con != null)
             {
                if (!ReferenceEquals(con.Peer, peer))
                {
                   con.Abort(); // what the old peer had not delivered is lost, so the stream cannot continue here
                   return;
                }
                await con.SendDataToServerAsync(Data);
             }
             else
             {
                TaskCompletionSource<LNConnection>? pendingTcs = null;
                lock (pendingConnections)
                {
                   pendingConnections.TryGetValue(ConnectionID, out pendingTcs);
                }
                if (pendingTcs != null)
                {
                   try
                   {
                      LNConnection pendingCon = await pendingTcs.Task;
                      await pendingCon.SendDataToServerAsync(Data);
                   }
                   catch
                   {
                      // Ignore if target connection failed
                   }
                   return;
                }

                if (_recentlyClosedIds.TryGetValue(ConnectionID, out long closedAt))
                {
                   if (DateTime.UtcNow.Ticks - closedAt < RecentlyClosedWindowTicks)
                      return; // late data of a closed stream
                   _recentlyClosedIds.TryRemove(ConnectionID, out _);
                }

                //IPEndPoint DestinationIPEndPoint = new IPEndPoint(IPAddress.Loopback)
                long StopwatchTicks = Stopwatch.GetTimestamp();
                //if (ConnectionID == ushort.MaxValue)
                //{
                //   DestinationPort = StaticServers.MTServerPort;
                //}
                (string destHost, int destPort) = StaticServers.StreamDestination(Data);
                TcpClient Cli = new TcpClient(destHost, destPort);
                long StopwatchAfterTicks = Stopwatch.GetTimestamp();
                StaticData.AddTcpClientCreationDelayTick(StopwatchAfterTicks - StopwatchTicks);
                //ReliableConnection Con = new ReliableConnection(ConnectionID, Cli, ClientEP, RufConm, KeyHol);
                LNConnection Con = new LNConnection(ConnectionID, ChannelID, Cli, peer, 100);
                Con.BoundChannelID = ChannelID;
                Con.ConnectionClosed += Con_ConnectionClosed;
                Con.DataAvailable += Con_DataAvailable;
                AddStream(Con);
                await Con.SendDataToServerAsync(Data);
             }
          }
          catch (ObjectDisposedException)
          {
             Logger.Log($"ObjectDisposedException {ConnectionID}");
             if (connections.TryGetValue(ConnectionID, out var conToClose) && conToClose != null)
             {
                conToClose.Close();
             }
          }
      }

      private void AddStream(LNConnection stream)
      {
         connections[stream.ConnectionID] = stream;
         Interlocked.Increment(ref StaticData._TotalActiveConnections);
         // The peer may have been lost while the backend connection was being opened.
         if (stream.Peer.ConnectionState != ConnectionState.Connected)
            stream.Abort();
         else
            _ = stream.StartConnectionAsync();
      }

      // Streams of lost peers that the client has not been told about yet.
      private readonly ConcurrentQueue<(ushort Id, byte Channel)> _streamsOfLostPeers = new();

      /// <summary>
      /// A lost peer takes its streams with it. LiteNet forgets what was not acknowledged, and the next peer gets the same
      /// id, so streams used to continue there with bytes missing in the middle.
      /// </summary>
      private void CloseStreamsOf(NetPeer peer)
      {
         int closed = 0;
         foreach (LNConnection stream in connections.Values)
         {
            if (!ReferenceEquals(stream.Peer, peer))
               continue;
            _streamsOfLostPeers.Enqueue((stream.ConnectionID, stream.BoundChannelID));
            stream.Abort();
            closed++;
         }
         LNUdpConnection[] pipes;
         lock (udpConnections)
            pipes = udpConnections.Values.Where(p => ReferenceEquals(p.Peer, peer)).ToArray();
         foreach (LNUdpConnection pipe in pipes)
            pipe.Close();
         if (closed > 0)
            Logger.Log($"Closed {closed} stream(s) of a lost peer.");
         NetPeer? other;
         lock (_Peers)
            other = _Peers.FirstOrDefault(p => p.ConnectionState == ConnectionState.Connected);
         if (other != null)
            AnnounceLostStreams(other);
      }

      /// <summary>Clients built before 2026-12-14 keep their end open across a reconnect and have to be told.</summary>
      private void AnnounceLostStreams(NetPeer peer)
      {
         while (_streamsOfLostPeers.TryDequeue(out var stream))
         {
            byte[] close = new byte[4];
            BitConverter.GetBytes(stream.Id).CopyTo(close, 2);
            peer.Send(close, stream.Channel, DeliveryMethod.ReliableOrdered);
         }
      }

      private void Con_DataAvailable(object? sender, MozPacket e)
      {
         NetPeer peer = ((LNConnection)sender!).Peer;

         bool isClose = e.Length == 4 && BitConverter.ToUInt16(e.RawData, e.StartIndex) == 0;
         if (isClose)
         {
            // End-of-stream must stay behind the stream's data on the same ordered lane. Sending it
            // reliable-unordered (the retired ReliableUnorderedStreamClose behaviour) let it overtake
            // in-flight data: the client truncated the response and then received the tail as orphan traffic.
            peer.Send(e.RawData, e.StartIndex, e.Length, e.ChannelID, DeliveryMethod.ReliableOrdered);
            return;
         }

         // The reader already waited (asynchronously) for queue room; see LNConnection.WaitForSendRoomAsync.
         if (peer.ConnectionState == ConnectionState.Connected)
            peer.Send(e.RawData, e.StartIndex, e.Length, e.ChannelID, DeliveryMethod.ReliableOrdered);
      }

      private void Con_ConnectionClosed(object? sender, ushort e)
      {
         long closedTicks = DateTime.UtcNow.Ticks;
         Interlocked.Exchange(ref _lastStreamClosedTicks, closedTicks);
         _recentlyClosedIds[e] = closedTicks;
         if (_recentlyClosedIds.Count > 4096)
         {
            foreach (var kv in _recentlyClosedIds)
               if (closedTicks - kv.Value >= RecentlyClosedWindowTicks)
                  _recentlyClosedIds.TryRemove(kv.Key, out _);
         }
         try
         {
            if (connections.TryRemove(e, out _))
               Interlocked.Decrement(ref StaticData._TotalActiveConnections);
         }
         catch (Exception ex)
         {
            Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
         }
      }

      public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
      {

         //throw new NotImplementedException();
         //Packet is true udp, for shadowsocks, etc.
      }

      public void OnPeerConnected(NetPeer peer)
      {
         //if (peer == _Peer)
         //{
         IdlingTImer = -60;
         Interlocked.Exchange(ref _noPeerSinceTicks, 0);
         Logger.Log("LN Peer connected.");
         peer.ReorderTolerantPath = _reorderTolerantPath;
         AnnounceLostStreams(peer);
         //}
      }
      public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
      {
         int remainingPeers;
         lock (_Peers)
         {
            // RemoveAll: a duplicate entry used to keep the count above zero forever, so the client was never disposed.
            _Peers.RemoveAll(p => ReferenceEquals(p, peer) || p.ConnectionState == ConnectionState.Disconnected);
            remainingPeers = _Peers.Count;
         }
         if (remainingPeers == 0)
            Interlocked.CompareExchange(ref _noPeerSinceTicks, DateTime.UtcNow.Ticks, 0);
         lock (PeerLatencies) PeerLatencies.Remove(peer.Id);
         PeerProtocols.TryRemove(peer.Id, out _);
         try
         {
            CloseStreamsOf(peer);
         }
         catch (Exception ex)
         {
            Logger.LogException(ex); // never into LiteNet
         }
         if (!_isRoamSession)
         {
            _ = Task.Run(async () =>
            {
               byte[] PunchPacket = new byte[2] { 255, 255 };
               IPEndPoint PeerEndpoint = peer.EndPoint;
               try
               {
                  for (int i = 0; i < 20 * 20 && !IsDisposed; i++)//20 20-second Recon attempts?
                  {
                     NetManager? server = _Server;
                     if (server == null || !server.IsRunning)
                        break;
                     server.SendUnconnectedMessage(PunchPacket, PeerEndpoint);
                     await Task.Delay(1000, _disposeCts.Token);
                     if (server.ConnectedPeerList.Any(x => x.EndPoint.Equals(PeerEndpoint) && x.ConnectionState == ConnectionState.Connected))
                     {
                        break;
                     }
                  }
               }
               catch (OperationCanceledException) { }
               catch (ObjectDisposedException) { }
            });
         }
         if (remainingPeers == 0 && !IsDisposed)
         {
            IdlingTImer = 0;
            if (disconnectInfo.Reason == DisconnectReason.DisconnectPeerCalled)
            {
               this.Dispose();
            }
            else
            {
               _ = Task.Run(async () =>
               {
                  while (IdlingTImer >= 0 && !IsDisposed)
                  {
                     IdlingTImer++;
                     if (IdlingTImer > 45)
                     {
                        this.Dispose();
                        break;
                     }
                     await Task.Delay(1000);
                  }
               });
            }
            Logger.Log($"LN Peer disconnected: {disconnectInfo.Reason.ToString()}");
         }
      }

      public async Task<DisconnectionReason> KeepAliveAsync()
      {
         if (_context == null)
         {
            return DisconnectionReason.ServerException;
         }
         // Was Thread.Sleep(30000): that parked a thread-pool thread per connected client and never noticed disposal.
         CancellationToken disposeToken;
         try
         {
            disposeToken = _disposeCts.Token;
         }
         catch (ObjectDisposedException)
         {
            return DisconnectionReason.UserDisconnected;
         }
         using var stop = CancellationTokenSource.CreateLinkedTokenSource(_context.RequestAborted, disposeToken);
         // A phone in standby would be woken by each write, and asks for few of them.
         int interval = int.TryParse(_context.Request.Headers[MozProtocol.HoldIntervalHeader], out int seconds)
            ? Math.Clamp(seconds, 10, KeepAliveTimes.MaxPingSeconds) * 1000 : 30000;
         while (!stop.IsCancellationRequested)
         {
            try
            {
               await BodyWriter.WriteStringAsync(_context.Response.Body, "KAP");
               await Task.Delay(interval, stop.Token);
            }
            catch (OperationCanceledException)
            {
               break;
            }
            catch (Exception)
            {
               return DisconnectionReason.ServerException;
            }
         }
         return DisconnectionReason.UserDisconnected;
      }
   }
}
