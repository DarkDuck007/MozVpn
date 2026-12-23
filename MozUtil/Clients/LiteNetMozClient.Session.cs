using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using MihaZupan;
using MozUtil.NatUtils;
using MozUtil.Net;
using MozUtil.Types;
using STUN;

namespace MozUtil.Clients
{
    // The connection's life: one loop (RunSessionAsync) connects, notices a lost server, reconnects and gives up. The local
    // SOCKS/HTTP listeners belong to the client, not to a peer, and stay open meanwhile.
    public partial class LiteNetMozClient
    {
        private static readonly TimeSpan FirstConnectTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ConnectAttemptTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan NewSessionConnectTimeout = TimeSpan.FromSeconds(10);
        /// <summary>How long a new local connection waits for a lost server to come back before it is refused.</summary>
        internal static TimeSpan NewStreamPatience = TimeSpan.FromSeconds(10);

        /// <summary>Shortened by tests.</summary>
        internal TimeSpan SameSessionWindow { get; set; } = ReconnectPolicy.SameSessionWindow;

        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly SemaphoreSlim _peerLost = new SemaphoreSlim(0);
        /// <summary>How long the server had not been heard when the last peer was lost: hours after a night's sleep.</summary>
        private int _lostAfterSilenceMs;
        private int _ended;
        private int _serverStatsInterval;

        /// <summary>
        /// Asks for a new server session when the old one is gone; null means that it failed and may be tried again. Without
        /// it the client gives up when the old session can no longer be resumed. With a path the session is
        /// an additional one over that interface.
        /// </summary>
        public Func<NetworkPath?, CancellationToken, Task<ReliableSessionInfo?>>? RenewSession { get; set; }

        /// <summary>A peer for a new stream, or the next one if it arrives within <see cref="NewStreamPatience"/>; null otherwise.</summary>
        internal async Task<NetPeer?> WaitForPeerAsync()
        {
            Activity.Note(); // a program is waiting for it
            long deadline = Environment.TickCount64 + (long)NewStreamPatience.TotalMilliseconds;
            while (true)
            {
                if (ChoosePeer() is { } peer)
                    return peer;
                if (_stop.IsCancellationRequested || Environment.TickCount64 >= deadline)
                    return null;
                await Task.Delay(50).ConfigureAwait(false);
            }
        }

        /// <summary>Connects and keeps the connection until it is disposed or cannot be recovered.</summary>
        public async Task Start(udpConnectionInfo udpInfo, STUNNATType NatType, NetworkPath? path = null, bool bound = false)
        {
            try
            {
                StatusUpdate?.Invoke(this, StatusResult.UDPConnecting);
                if (udpInfo.ConnectionKey == null) throw new ArgumentException("No connection key was supplied.");
                ReliableLink? link = await OpenSessionAsync(new ReliableSessionInfo(LocalEndPoint, ServerEndPoint,
                    udpInfo.ConnectionKey, NatType, path, bound), FirstConnectTimeout);
                if (_stop.IsCancellationRequested)
                    return;
                if (link == null)
                {
                    Logger.Log("The server did not answer over UDP.");
                    StatusUpdate?.Invoke(this, StatusResult.UDPError);
                    return;
                }
                Logger.Log("Connection Established");
                StartCongestionDebugLog();
                StartListeners();
                if (_stop.IsCancellationRequested)
                {
                    // Disposed meanwhile: End may have run before the listeners existed.
                    StopListeners();
                    return;
                }
                AddLink(link);
                _stop.Token.ThrowIfCancellationRequested();
                StatusUpdate?.Invoke(this, StatusResult.UDPConnected);
                StatusUpdate?.Invoke(this, StatusResult.InternalServerStarted);
                Activity.IdleChanged += OnIdleChanged;
                _ = AcceptLoopAsync();
                _ = StandbyLoopAsync();
                if (Paths != null)
                    _ = LinkLoopAsync();
                if (DirectSessions != null)
                    _ = DirectLoopAsync();
                await RunSessionAsync();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                if (!_stop.IsCancellationRequested)
                    StatusUpdate?.Invoke(this, StatusResult.UDPError);
            }
            finally
            {
                End();
            }
        }

        private async Task RunSessionAsync()
        {
            while (true)
            {
                await WaitForLossAsync();
                if (Volatile.Read(ref _protocolIncompatible) != 0 || Volatile.Read(ref _orphanFloodStopped) != 0)
                    return;
                if (ActivePeer != null)
                    continue;
                // Programs can still work over MPRoam's direct connection, so there is nothing to report while it lasts.
                if (!IsDirectUp)
                    ReportReconnecting();
                if (!await ReconnectAsync())
                {
                    if (!IsDirectUp)
                        return;
                    Logger.Log("[MPRoam] Going on with the direct UDP connection alone.");
                    while (IsDirectUp && ActivePeer == null)
                        await Task.Delay(250, _stop.Token);
                    if (ActivePeer == null)
                        return;
                }
                if (Interlocked.Exchange(ref _reconnectingReported, 0) != 0)
                    StatusUpdate?.Invoke(this, StatusResult.UDPConnected);
            }
        }

        /// <summary>
        /// Returns when the last peer is lost. LiteNet measures the server's silence in real time, but only looks at it when its
        /// thread runs; after a suspend it is woken here, so that a dead connection is replaced at once.
        /// </summary>
        private async Task WaitForLossAsync()
        {
            long suspended = RealTime.SuspendedMs;
            while (!await _peerLost.WaitAsync(WakeCheckMs, _stop.Token))
            {
                long now = RealTime.SuspendedMs;
                if (now - suspended >= SuspendNoticeMs)
                {
                    if (!Activity.Standby.IsOn) // a phone sleeps between any two packets
                        Logger.Log($"[Net] The computer was asleep for {(now - suspended) / 1000} s.");
                    NetManager[] managers;
                    lock (_linkLock) managers = _managers.ToArray();
                    foreach (NetManager manager in managers)
                        manager.TriggerUpdate();
                }
                suspended = now;
            }
        }

        private const int WakeCheckMs = 2000;
        private const int SuspendNoticeMs = 5000;

        private int _reconnectingReported;

        private void ReportReconnecting()
        {
            if (Interlocked.Exchange(ref _reconnectingReported, 1) == 0)
                StatusUpdate?.Invoke(this, StatusResult.UDPReconnecting);
        }

        private async Task<bool> ReconnectAsync()
        {
            long lostAt = RealTime.NowMs, suspended = RealTime.SuspendedMs;
            TimeSpan Lost() => TimeSpan.FromMilliseconds(RealTime.NowMs - lostAt);
            bool expired = Volatile.Read(ref _lostAfterSilenceMs) > ReconnectPolicy.SessionLifetime.TotalMilliseconds;
            var policy = new ReconnectPolicy(RenewSession != null, sameSessionWindow: expired && RenewSession != null ? TimeSpan.Zero : SameSessionWindow);
            int networks = NetworkPathMonitor.Shared.Current.Version;
            while (true)
            {
                (ReconnectAction action, TimeSpan delay) = policy.Next(Lost());
                if (action == ReconnectAction.GiveUp)
                {
                    Logger.Log($"The server could not be reached again for {Lost().TotalSeconds:0} s; giving up.");
                    return false;
                }

                // A changed network ends the wait: the old attempts failed for a reason that may be gone now.
                var waited = Stopwatch.StartNew();
                bool changed = false;
                while (waited.Elapsed < delay && !changed && ActivePeer == null) // a join under way may get through
                {
                    TimeSpan left = delay - waited.Elapsed;
                    await Task.Delay(left < TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250), _stop.Token);
                    int now = NetworkPathMonitor.Shared.Current.Version;
                    changed = now != networks;
                    networks = now;
                    long asleep = RealTime.SuspendedMs - suspended;
                    suspended += asleep;
                    if (asleep >= SuspendNoticeMs)
                    {
                        policy.Resumed(Lost());
                        (action, _) = policy.Next(Lost());
                        break;
                    }
                }
                if (changed)
                {
                    Logger.Log("The network interfaces changed; reconnecting now.");
                    policy.NetworkChanged(Lost());
                    (action, _) = policy.Next(Lost());
                    if (action == ReconnectAction.GiveUp)
                        return false;
                }

                try
                {
                    if (ActivePeer == null)
                    {
                        if (action == ReconnectAction.SameSession)
                            await ResumeAsync();
                        else
                            await ReplaceSessionAsync();
                    }
                    _stop.Token.ThrowIfCancellationRequested();
                    if (ActivePeer != null)
                    {
                        Logger.Log($"Reconnected after {Lost().TotalSeconds:0.0} s ({action}).");
                        return true;
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.Log($"Reconnect attempt failed: {ex.Message}");
                }
            }
        }

        /// <summary>Tries the known session over every allowed interface at once; returns when one works or all have failed.</summary>
        private async Task ResumeAsync()
        {
            ReliableSessionInfo session = _session!;
            NetworkPathSelection? selection = Paths?.Current;
            var attempts = new List<Task<bool>>();
            foreach (NetworkPath? path in WantedPaths(selection, session.Server))
                attempts.Add(ResumeOverAsync(session, path, selection?.Bind == true));
            while (attempts.Count > 0)
            {
                Task<bool> done = await Task.WhenAny(attempts);
                if (await done)
                    return; // the others still join when they get through
                attempts.Remove(done);
            }
        }

        private async Task<bool> ResumeOverAsync(ReliableSessionInfo session, NetworkPath? path, bool bind)
        {
            // The old socket keeps the port that a NAT or firewall already knows.
            if (_idle is { } idle && idle.Socket.Manager.IsRunning &&
                (idle.Socket.Bound ? bind && idle.Path!.Key == path?.Key : !bind))
            {
                if (!idle.Socket.Bound)
                    idle.Socket.Path = path; // it follows the system's routing, which may have changed
                NetPeer? peer = await ConnectAsync(idle.Socket.Manager, session.Server, session.Key, ConnectAttemptTimeout);
                return peer != null && AddLink(new ReliableLink(session, idle.Socket, peer, ChannelsCount) { PingSlack = () => PingSlackMs });
            }
            ReliableLink? link = await ConnectLinkAsync(session, path, bind, ConnectAttemptTimeout);
            return link != null && AddLink(link);
        }

        private async Task ReplaceSessionAsync()
        {
            // The server has dropped that session by now.
            if (Interlocked.Exchange(ref _idle, null) is { } idle)
                Retire(idle.Socket.Manager);
            if (LiteNetManager is { } old)
                Retire(old);
            ReliableSessionInfo? session = await RenewSession!(null, _stop.Token);
            _stop.Token.ThrowIfCancellationRequested();
            ReliableLink? link = session == null ? null : await OpenSessionAsync(session, NewSessionConnectTimeout);
            if (link != null)
                AddLink(link);
        }

        /// <summary>
        /// Servers built before 2026-12-14 keep a lost peer's streams and go on sending them to the next peer. Everything that
        /// was closed since shortly before the loss (its close may have been lost too) is closed again here.
        /// </summary>
        private void CloseForgottenStreams(NetPeer peer)
        {
            ushort[] closed;
            lock (_orphanTrafficLock)
            {
                closed = _recentlyClosedStreams.Keys.ToArray();
                // What is still on its way for them now is expected and is not a flood.
                long now = DateTime.UtcNow.Ticks;
                foreach (ushort id in closed)
                    _recentlyClosedStreams[id] = now;
            }
            foreach (ushort id in closed)
                SendStreamClose(peer, id);
        }

        /// <summary>Connects to a session made for this client; null when the server does not answer.</summary>
        private async Task<ReliableLink?> OpenSessionAsync(ReliableSessionInfo session, TimeSpan timeout, bool direct = false)
        {
            if (_links.Length == 0 && !direct)
            {
                LocalEndPoint = session.Local;
                ServerEndPoint = session.Server;
            }
            if (session.NatType == STUNNATType.Symmetric)
                return await OpenSymmetricAsync(session, timeout, direct);

            ReliableSocket? socket = OpenSocket(session.Path, session.Bound, session.Local.Port, direct);
            if (socket == null)
                return null;
            // Before connecting: MPRoam hands the server's answer to this manager.
            if (_links.Length == 0 && !direct)
                LiteNetManager = socket.Manager;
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
            return peer == null ? null : new ReliableLink(session, socket, peer, ChannelsCount) { IsDirect = direct, PingSlack = () => PingSlackMs };
        }

        private ReliableSocket? OpenSocket(NetworkPath? path, bool bind, int port, bool direct = false)
        {
            NetManager manager = CreateManager(direct);
            manager.UpdateTime = 1;
            manager.PingInterval = direct || _links.Length > 0 ? SeveralLinksPingMs : SingleLinkPingMs;
            if (!direct)
                manager.OutboundPath = OutboundPath;
            var socket = new ReliableSocket(manager, path, bind);
            if (!manager.Start(port))
            {
                Logger.Log($"Could not open UDP port {port}{(socket.Bound ? " on " + path!.Name : string.Empty)}.");
                return null;
            }
            Track(manager);
            return socket;
        }

        private NetManager CreateManager(bool direct) => new NetManager(direct ? new DirectListener(this) : this)
        {
            ChannelsCount = ChannelsCount,
            UnsyncedEvents = true,
            AutoRecycle = true,
            EnableStatistics = true,
            SenderCongestionControl = MozStatic.SenderCongestionControl,
            DisconnectTimeout = DisconnectTimeout, // direct connections are usually given up before, see DirectDropReason
            MaxConnectAttempts = MaxConnectionRetries
        };

        /// <summary>Sends connection requests until the server answers; null after <paramref name="timeout"/>.</summary>
        private async Task<NetPeer?> ConnectAsync(NetManager manager, IPEndPoint server, string key, TimeSpan timeout)
        {
            var clock = Stopwatch.StartNew();
            NetPeer? peer = null;
            while (manager.IsRunning)
            {
                _stop.Token.ThrowIfCancellationRequested();
                // Null while LiteNet still handles a request from that address.
                if (peer == null || peer.ConnectionState == ConnectionState.Disconnected)
                    peer = manager.Connect(server, key);
                if (peer is { ConnectionState: ConnectionState.Connected })
                    return peer;
                if (clock.Elapsed >= timeout)
                    break;
                await Task.Delay(20, _stop.Token);
            }
            return null;
        }

        /// <summary>
        /// Symmetric NAT: every socket gets another public port, and the server punches a range of them, so many sockets try
        /// at once and the first that gets through stays.
        /// </summary>
        private async Task<ReliableLink?> OpenSymmetricAsync(ReliableSessionInfo session, TimeSpan timeout, bool direct)
        {
            var pool = new List<ReliableSocket>();
            ReliableSocket? found = null;
            try
            {
                for (int i = 0; i < symmetricConnectionClientCount; i++)
                {
                    NetManager manager = CreateManager(direct);
                    manager.UpdateTime = 50;
                    manager.PingInterval = 3000;
                    manager.MaxConnectAttempts = (int)(timeout.TotalMilliseconds / manager.ReconnectDelay) + 1;
                    var socket = new ReliableSocket(manager, session.Path, session.Bound);
                    if (!manager.StartInManualMode(0))
                        break; // out of sockets: use what there is
                    pool.Add(socket);
                    manager.Connect(session.Server, session.Key);
                }

                var clock = Stopwatch.StartNew();
                long last = 0;
                while (found == null && clock.Elapsed < timeout && pool.Count > 0)
                {
                    long now = clock.ElapsedMilliseconds;
                    foreach (ReliableSocket socket in pool)
                    {
                        NetManager manager = socket.Manager;
                        manager.PollEvents();
                        manager.ManualUpdate((int)(now - last));
                        if (manager.ConnectedPeersCount > 0)
                        {
                            found = socket;
                            break;
                        }
                    }
                    last = now;
                    if (found == null)
                        await Task.Delay(16, _stop.Token);
                }
            }
            finally
            {
                _ = Task.Run(() =>
                {
                    foreach (ReliableSocket socket in pool)
                    {
                        if (ReferenceEquals(socket, found))
                            continue;
                        try { socket.Manager.Stop(); }
                        catch (Exception ex) { Logger.LogException(ex); }
                    }
                });
            }
            if (found == null)
                return null;

            // From here on with threads of its own, like every other connection: polling it woke the processor 100 times a
            // second and delayed every packet by up to 10 ms.
            NetManager winner = found.Manager;
            winner.UpdateTime = 1;
            winner.MaxConnectAttempts = MaxConnectionRetries;
            if (direct)
                winner.PingInterval = SeveralLinksPingMs;
            Track(winner);
            winner.LeaveManualMode();
            var peers = new List<NetPeer>(1);
            winner.GetPeersNonAlloc(peers, ConnectionState.Connected);
            if (peers.Count > 0)
                return new ReliableLink(session, found, peers[0], ChannelsCount) { IsDirect = direct, PingSlack = () => PingSlackMs };
            Retire(winner);
            return null;
        }

        private void StartListeners()
        {
            const int portsToTry = 50;
            for (int i = 0; ; i++)
            {
                var listener = new TcpListener(IPAddress.Any, TcpListenPort);
                try
                {
                    listener.Server.NoDelay = true;
                    listener.Start();
                    TcpServer = listener;
                    break;
                }
                catch (SocketException ex)
                {
                    listener.Stop();
                    Logger.Log($"Socks5 port {TcpListenPort}: {ex.Message}");
                    if (i == portsToTry)
                        throw new Exception("Couldn't bind the socks server", ex);
                    _TcpListenPort++;
                }
            }
            Logger.WriteLineWithColor($"Socks5 server started on {IPAddress.Any}:{TcpListenPort}", ConsoleColor.Green);
            Logger.WriteLineWithColor($"socks5://127.0.0.1:{TcpListenPort}", ConsoleColor.Green);

            if (HttpListenPort == 0)
            {
                Logger.Log("Skipping http listen");
            }
            else
            {
                for (int i = 0; ; i++)
                {
                    try
                    {
                        HttpProxy = new HttpToSocks5Proxy("127.0.0.1", TcpListenPort, HttpListenPort);
                        break;
                    }
                    catch (SocketException ex)
                    {
                        if (i == portsToTry)
                            throw new Exception("Couldn't bind the HTTP server", ex);
                        _HttpListenPort++;
                    }
                }
                Logger.WriteLineWithColor($"HTTP server started on {IPAddress.Any}:{HttpListenPort}", ConsoleColor.Green);
                Logger.WriteLineWithColor($"Http://127.0.0.1:{HttpProxy.InternalServerPort}", ConsoleColor.Green);
            }
            PortsChanged?.Invoke(this, new Tuple<int, int, int>(TcpListenPort, HttpListenPort, MtServerPort));
        }

        private async Task AcceptLoopAsync()
        {
            TcpListener listener = TcpServer;
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (Exception ex)
                {
                    if (_stop.IsCancellationRequested)
                        return;
                    // For example out of file descriptors, or the program left before it was accepted.
                    Logger.Log($"Accepting a local connection failed: {ex.Message}");
                    await Task.Delay(100);
                    continue;
                }
                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            try
            {
                NetPeer? peer = await WaitForPeerAsync();
                if (peer == null)
                {
                    client.Dispose();
                    return;
                }
                await RunStreamAsync(AllocateConnectionId(), AcquireChannel(peer), client, peer);
            }
            catch (Exception ex)
            {
                Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
                client.Dispose();
            }
        }

        /// <summary>Carries one local TCP connection over <paramref name="peer"/> until either side ends it.</summary>
        internal async Task RunStreamAsync(ushort id, byte channel, TcpClient client, NetPeer peer)
        {
            MozLiteNetReliableConnection stream;
            try
            {
                stream = new MozLiteNetReliableConnection(id, channel, client, peer, MaxOutboundPackets);
            }
            catch
            {
                ReleaseChannel(peer, channel); // the program has already left
                throw;
            }
            stream.DataAvailable += Con_DataAvailable;
            stream.ConnectionClosed += Con_ConnectionClosed;
            lock (Connections)
                Connections[id] = stream;
            LinkOf(peer)?.PickArrived();
            // A peer lost before this line did not know the stream yet.
            if (peer.ConnectionState != ConnectionState.Connected)
                stream.Abort();
            else
                await stream.StartConnectionAsync();
        }

        /// <summary>The peer's LiteNet channel with the fewest streams.</summary>
        internal byte AcquireChannel(NetPeer peer)
        {
            short[] channels = LinkOf(peer)!.Channels;
            lock (channels)
            {
                int channel = Array.IndexOf(channels, channels.Min());
                channels[channel]++;
                return (byte)channel;
            }
        }

        internal void ReleaseChannel(NetPeer peer, byte channel)
        {
            short[] channels = LinkOf(peer)!.Channels;
            lock (channels)
                channels[channel]--;
        }

        /// <summary>The end, from whichever side: stops everything once and reports it once.</summary>
        private void End()
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
                return;
            Activity.IdleChanged -= OnIdleChanged;
            _stop.Cancel();
            ReliableLink[] links;
            lock (_linkLock)
            {
                links = _links.Concat(DirectLinks).ToArray();
                _links = Array.Empty<ReliableLink>();
                _directSlots = Array.Empty<DirectSlot>();
                _relayedLinks = Array.Empty<ReliableLink>();
                foreach (NetManager manager in _managers.ToArray())
                    RetireLocked(manager);
            }
            foreach (ReliableLink link in links)
            {
                link.MarkClosed();
                link.Traffic?.SocketClosed();
            }
            MozLiteNetReliableConnection[] open;
            lock (Connections) open = Connections.Values.ToArray();
            foreach (MozLiteNetReliableConnection stream in open) stream.Close();
            foreach (SubTunInfo relay in udpRelaysDictionary.Values)
            {
                try { relay.RelayManager?.Dispose(); }
                catch (Exception ex) { Logger.LogException(ex); }
            }
            StopListeners();
            if (TcpServer != null)
            {
                StatusUpdate?.Invoke(this, StatusResult.InternalServerStopped);
                Logger.Log("Internal server stopped.");
            }
            StatusUpdate?.Invoke(this, StatusResult.UDPDisconnected);
        }

        private void StopListeners()
        {
            try { HttpProxy?.StopInternalServer(); }
            catch (Exception ex) { Logger.LogException(ex); }
            try { TcpServer?.Stop(); }
            catch (Exception ex) { Logger.LogException(ex); }
        }

        public void Dispose() => End();
    }
}
