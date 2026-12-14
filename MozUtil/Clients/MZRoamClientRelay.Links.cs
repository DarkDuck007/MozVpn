using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using MozUtil.Clients.MPRoam;
using MozUtil.Net;

namespace MozUtil.Clients
{
    /// <summary>
    /// The relay's UDP side across network interfaces: one link (socket + receive thread) carries data at a time. To the
    /// server a change of interface looks like a NAT giving the client a new address, which the route
    /// Open / Probe / Confirm exchange already handles, so this works with every deployed server.
    /// </summary>
    public sealed partial class MZRoamClientRelay
    {
        /// <summary>One UDP socket towards the server, bound to an interface unless the system routes it.</summary>
        private sealed class UdpLink
        {
            private int _closed;

            public UdpLink(Socket socket, NetworkPath? path, bool bound)
            {
                Socket = socket;
                Path = path;
                Label = bound ? path!.Name + " " : string.Empty;
                Traffic = path == null ? null : NetworkPathTraffic.For(path.Name);
                Traffic?.SocketOpened();
            }

            public Socket Socket { get; }
            public NetworkPath? Path { get; }
            /// <summary>"wlan1 " when bound, else empty: prefix for logs and the link table.</summary>
            public string Label { get; }
            public NetworkPathTraffic.Counter? Traffic { get; }
            /// <summary>The user turned its interface off and there is no other: send nothing.</summary>
            public volatile bool Muted;
            /// <summary>The server's route probe came back through this link while it was on trial.</summary>
            public volatile bool Proven;
            public long CloseAtTicks;
            public PortCounter? TxCounter; // upstream thread only
            public PortCounter? RxCounter; // this link's receive thread only
            public bool IsClosed => Volatile.Read(ref _closed) != 0;

            public void Close()
            {
                if (Interlocked.Exchange(ref _closed, 1) != 0)
                    return;
                Traffic?.SocketClosed();
                try { Socket.Dispose(); } catch { }
            }
        }

        /// <summary>During the handshake, how long one interface is tried before the next gets a turn.</summary>
        private const int HandshakeLinkTurnMs = 2500;
        /// <summary>UDP moves to another interface after this many port changes in a row without an answer (about 3 s).</summary>
        private const int UnansweredRotationsBeforeSwitch = 2;
        private static readonly long DeadSwitchIntervalTicks = TimeSpan.FromSeconds(3).Ticks;
        private static readonly long DeadSwitchIntervalMaxTicks = TimeSpan.FromSeconds(60).Ticks;
        /// <summary>A replaced link keeps receiving this long, for packets already on their way to it.</summary>
        private static readonly long LingerTicks = TimeSpan.FromSeconds(3).Ticks;
        private static readonly long TrialTimeoutTicks = TimeSpan.FromSeconds(2).Ticks;
        private static readonly long TrialOpenIntervalTicks = TimeSpan.FromMilliseconds(200).Ticks;
        private static readonly long TrialHoldTicks = TimeSpan.FromSeconds(10).Ticks;
        private static readonly long TrialHoldMaxTicks = TimeSpan.FromMinutes(5).Ticks;

        /// <summary>Short gaps (one interface reconnecting) do not change the congestion model.</summary>
        private static readonly long CombineLingerTicks = TimeSpan.FromSeconds(5).Ticks;

        private readonly NetworkPathSet _paths;
        /// <summary>The link that carries data. Replaced only by the handshake and then the route control thread.</summary>
        private volatile UdpLink? _link;
        /// <summary>The preferred interface while it is being tested for a return.</summary>
        private volatile UdpLink? _trialLink;
        private readonly List<UdpLink> _retiredLinks = new();
        private readonly object _linksLock = new();
        private int _unansweredRotations;
        private volatile int _deadLinkSwitches;
        private long _nextDeadSwitchTicks;
        private long _trialDeadlineTicks;
        private long _lastTrialOpenTicks;
        private long _nextTrialTicks;
        private long _trialHoldTicks = TrialHoldTicks;
        private long _returnedToPreferredTicks;
        private readonly InterfaceCombiner _combiner = new(); // route control thread only
        private long _lastSeveralInterfacesTicks;
        private IDisposable? _secondaryDemand;

        private void UpdateSecondaryNetworkDemand()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            NetworkPathPolicy policy = _paths.Policy;
            bool want = policy.Mode == NetworkPathMode.All && policy.AllowMeteredWithUnmetered;
            lock (_linksLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    want = false;
                if (want && _secondaryDemand == null)
                    _secondaryDemand = NetworkPathDemand.Acquire();
                else if (!want && _secondaryDemand != null)
                {
                    _secondaryDemand.Dispose();
                    _secondaryDemand = null;
                }
            }
        }

        /// <summary>Interfaces UDP may use that can reach the server's address family, preferred first.</summary>
        private List<NetworkPath> UdpPaths() =>
            _paths.Current.Paths.Where(p => p.CanReach(_serverIp!.AddressFamily)).ToList();

        /// <summary>Opens a link on the next interface after <paramref name="after"/> that works, or on the first; null = none.</summary>
        private UdpLink? OpenFirstLink(UdpLink? after)
        {
            NetworkPathSelection selection = _paths.Current;
            if (selection.IsBlocked)
                return null;
            List<NetworkPath> paths = UdpPaths();
            int start = after?.Path == null ? 0 : paths.FindIndex(p => p.Key == after.Path.Key) + 1;
            for (int i = 0; i < paths.Count; i++)
            {
                NetworkPath path = paths[(start + i) % paths.Count];
                if (TryOpenLink(path, selection.Bind) is { } link)
                    return link;
            }
            // Nothing to choose from (or the system refuses binding): its own routing, as always.
            return paths.Count == 0 && selection.IsSystemRouted || !NetworkPathBinder.IsSupported ? TryOpenLink(null, false) : null;
        }

        private UdpLink? TryOpenLink(NetworkPath? path, bool bind)
        {
            AddressFamily family = _serverIp!.AddressFamily;
            var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                MozUtil.NatUtils.MZRoamProtocol.ConfigureRelaySocket(socket, internetFacing: true);
                if (bind)
                    NetworkPathBinder.Bind(socket, path!);
                if (!socket.IsBound)
                    socket.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                return new UdpLink(socket, path, bind);
            }
            catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
            {
                socket.Dispose();
                Logger.Log($"[MZRoam] Could not open a UDP socket on {path?.Name ?? "any interface"}: {ex.Message}");
                return null;
            }
        }

        private void StartLink(UdpLink link)
        {
            link.Socket.ReceiveTimeout = RelayReceiveTimeoutMs;
            StartRelayThread("MZRoam client downstream " + link.Label, () => LoopRemoteToLocal(link));
        }

        /// <summary>Route control thread, every 50 ms: keeps UDP on an allowed, answering interface, the preferred one if possible.</summary>
        private void ManageLinks(long now)
        {
            UpdateSecondaryNetworkDemand();
            lock (_linksLock)
            {
                for (int i = _retiredLinks.Count - 1; i >= 0; i--)
                {
                    if (now < _retiredLinks[i].CloseAtTicks)
                        continue;
                    _retiredLinks[i].Close();
                    _retiredLinks.RemoveAt(i);
                }
            }

            UdpLink? link = _link;
            if (link == null)
                return;
            NetworkPathSelection selection = _paths.Current;
            link.Muted = selection.IsBlocked;
            List<NetworkPath> paths = UdpPaths();
            // No interface information (or none left): keep the socket, it works again once the network is back.
            if (paths.Count == 0)
            {
                EndTrial();
                return;
            }

            if (!selection.Contains(link.Path))
            {
                EndTrial();
                string reason = link.Path == null ? "interfaces are known now"
                    : _paths.IsPresent(link.Path) ? $"{link.Path.Name} is no longer allowed" : $"{link.Path.Name} is gone";
                if (OpenFirstLink(after: null) is { } next)
                    MoveTo(next, now, reason);
                return;
            }

            if (paths.Count > 1 && Volatile.Read(ref _unansweredRotations) >= UnansweredRotationsBeforeSwitch && now >= _nextDeadSwitchTicks)
            {
                EndTrial();
                // Once every interface had a turn without an answer UDP is probably blocked altogether: slow down.
                int laps = ++_deadLinkSwitches / paths.Count;
                _nextDeadSwitchTicks = now + Math.Min(DeadSwitchIntervalMaxTicks, DeadSwitchIntervalTicks << Math.Min(laps, 5));
                if (OpenFirstLink(after: link) is { } next)
                    MoveTo(next, now, $"no answer through {link.Path!.Name}");
                return;
            }

            ManageReturn(link, paths[0], now);
        }

        /// <summary>
        /// Goes back to the preferred interface make-before-break: route Opens go out through it while data stays where it
        /// is, and data moves once the server's probe came back that way. A failed try, or having to leave again soon after a
        /// return, doubles the wait (10 s to 5 min).
        /// </summary>
        private void ManageReturn(UdpLink link, NetworkPath preferred, long now)
        {
            bool wanted = link.Path!.Key != preferred.Key && Volatile.Read(ref _serverConfirmsRoutes) != 0 &&
                          Volatile.Read(ref _firstUnansweredSendTicks) is var first && (first == 0 || now - first < TimeSpan.TicksPerSecond);
            UdpLink? trial = _trialLink;
            if (trial != null)
            {
                if (trial.Proven && link.Path.Key != preferred.Key)
                {
                    _trialLink = null;
                    _returnedToPreferredTicks = now;
                    MoveTo(trial, now, $"{preferred.Name} works again", started: true);
                }
                else if (!wanted || trial.Path!.Key != preferred.Key || now > _trialDeadlineTicks)
                {
                    EndTrial();
                    _trialHoldTicks = Math.Min(TrialHoldMaxTicks, _trialHoldTicks * 2);
                    _nextTrialTicks = now + Jitter(_trialHoldTicks);
                }
                else if (now - _lastTrialOpenTicks >= TrialOpenIntervalTicks && Volatile.Read(ref _pendingPort) == 0)
                {
                    // Not while a port change is pending: the server keeps a single route candidate.
                    _lastTrialOpenTicks = now;
                    SendRouteOpen(trial, Volatile.Read(ref _currentPort), now);
                }
                return;
            }

            if (wanted && now >= _nextTrialTicks && TryOpenLink(preferred, _paths.Current.Bind) is { } opened)
            {
                _trialDeadlineTicks = now + TrialTimeoutTicks;
                _lastTrialOpenTicks = 0;
                _trialLink = opened;
                StartLink(opened);
            }
        }

        private void MoveTo(UdpLink next, long now, string reason, bool started = false)
        {
            UdpLink previous = _link!;
            if (!started)
            {
                // Leaving an interface that failed: wait before trying to return, longer if the last return did not last.
                if (_returnedToPreferredTicks != 0)
                    _trialHoldTicks = now - _returnedToPreferredTicks < TimeSpan.TicksPerMinute
                        ? Math.Min(TrialHoldMaxTicks, _trialHoldTicks * 2) : TrialHoldTicks;
                _returnedToPreferredTicks = 0;
                _nextTrialTicks = now + Jitter(_trialHoldTicks);
                StartLink(next);
            }
            _link = next;
            // Opens to two ports from a new address would keep replacing each other as the server's route candidate.
            Volatile.Write(ref _pendingPort, 0);
            Volatile.Write(ref _firstUnansweredSendTicks, 0);
            Volatile.Write(ref _unansweredRotations, 0);
            Volatile.Write(ref _udpAnsweredSinceTicks, 0);
            SendRouteOpen(next, Volatile.Read(ref _currentPort), now);
            lock (_linksLock)
            {
                previous.CloseAtTicks = now + LingerTicks;
                _retiredLinks.Add(previous);
            }
            Logger.Log($"[MZRoam] UDP moved from {previous.Path?.Name ?? "system routing"} to {next.Path?.Name ?? "system routing"}: {reason}.");
            if (Volatile.Read(ref _disposed) != 0)
                CloseLinks();
        }

        private void EndTrial()
        {
            UdpLink? trial = _trialLink;
            _trialLink = null;
            trial?.Close();
        }

        /// <summary>So that tries do not stay in step with the 10 s port buckets.</summary>
        private static long Jitter(long ticks) => (long)(ticks * (0.8 + Random.Shared.NextDouble() * 0.4));

        private void CloseLinks()
        {
            _link?.Close();
            EndTrial();
            lock (_linksLock)
            {
                _secondaryDemand?.Dispose();
                _secondaryDemand = null;
                foreach (UdpLink link in _retiredLinks)
                    link.Close();
                _retiredLinks.Clear();
            }
        }
    }
}
