using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using MozUtil.NatUtils;
using MozUtil.Net;
using MozUtil.Types;
using STUN;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>
    /// Gets server sessions for MPRoam's direct UDP connections. As with Reliable the server sends first: it needs our public
    /// address, punches there, and we connect from the same port. How it gets that address, best way first:
    /// <list type="number">
    /// <item>Its roam ports answer over UDP: it sees our address and port, and two ports tell whether the NAT is symmetric.</item>
    /// <item>They are silent, for example because the server is behind a NAT: it knows our IP from the stream connections, and
    /// most NATs keep the port number, so it punches that IP at our local port.</item>
    /// <item>STUN, as in Reliable, with a whole port range when the NAT is symmetric. The result is kept per network
    /// (<see cref="UdpNetworkState"/>), also the result that nobody answers.</item>
    /// </list>
    /// The server says which address to connect to: the host we know may be a CDN that only passes HTTP on. Over the roam session
    /// where it can, else (older servers, or while the roam session is lost) over /InitLN, which makes it punch as well. Older
    /// servers cannot do 2, but when their roam ports are open they need not punch, so the first attempt goes without an address.
    /// </summary>
    internal sealed class DirectSessionSource : IDirectSessionSource
    {
        private const int PunchTimeoutMs = 10_000;
        private const int RangeSockets = 10;
        private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);
        /// <summary>How long the roam ports are given to answer before STUN is asked, and the server's hello to arrive.</summary>
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);
        private static readonly long RecentTicks = TimeSpan.FromSeconds(10).Ticks;

        private readonly Func<MZRoamClientRelay> _currentRelay;
        private MZRoamClientRelay _relay => _currentRelay(); // replaced with a lost session
        private readonly LiteNetMozClient _client;
        private readonly NetworkPathSet _paths;
        private readonly IReadOnlyList<string> _stunServers;
        private readonly Func<byte[], CancellationToken, Task<udpConnectionInfo?>> _requestOverHttp;

        /// <param name="requestOverHttp">POSTs punch information to /InitLN, for servers without in-band sessions.</param>
        public DirectSessionSource(Func<MZRoamClientRelay> relay, LiteNetMozClient client, NetworkPathSet paths, IReadOnlyList<string> stunServers,
            Func<byte[], CancellationToken, Task<udpConnectionInfo?>> requestOverHttp)
        {
            _currentRelay = relay;
            _client = client;
            _paths = paths;
            _stunServers = stunServers;
            _requestOverHttp = requestOverHttp;
        }

        private AddressFamily Family => _relay.ServerIp!.AddressFamily;

        public IReadOnlyList<(NetworkPath? Path, bool Bind)> CurrentPaths
        {
            get
            {
                NetworkPathSelection selection = _paths.Current;
                return selection.IsSystemRouted ? new[] { ((NetworkPath?)null, false) }
                    : selection.Paths.Where(p => p.CanReach(Family)).Select(p => ((NetworkPath?)p, selection.Bind)).ToArray();
            }
        }

        public DirectPathUse Check(NetworkPath? path)
        {
            NetworkPathSelection selection = _paths.Current;
            if (path == null ? selection.IsSystemRouted : selection.Contains(path))
                return DirectPathUse.Allowed;
            return path == null || _paths.IsPresent(path) ? DirectPathUse.TurnedOff : DirectPathUse.Gone;
        }

        public bool IsUdpBlocked(NetworkPath? path) => UdpNetworkState.For(path).IsBlocked;

        public int UdpReturns => _relay.UdpReturns;

        public void Report(NetworkPath? path, bool worked)
        {
            UdpNetworkState state = UdpNetworkState.For(path);
            if (worked) state.ConnectionWorked();
            else state.ConnectionFailed();
        }

        private bool RoamAnswers => DateTime.UtcNow.Ticks - _relay.LastUdpAnswerTicks < RecentTicks;

        public async Task<ReliableSessionInfo?> OpenAsync(NetworkPath? path, bool bind, int failures, Action<string> activity, CancellationToken token)
        {
            UdpNetworkState state = UdpNetworkState.For(path);
            IPAddress server = _relay.ServerIp!;

            activity("Waiting for the server");
            await WaitAsync(() => _client.ServerCapabilities != MozProtocolCapabilities.None, token).ConfigureAwait(false);
            bool inBand = (_client.ServerCapabilities & MozProtocolCapabilities.DirectUdpSession) != 0 && _client.ActivePeer != null;

            // 1. The roam ports. If they are open, so is most likely the port of the direct session.
            NatObservation? nat = null;
            bool serverIsOpen;
            if (inBand)
            {
                activity("Asking the server for our public address");
                using Socket socket = NatProbe.OpenSocket(path, bind, Family);
                nat = await NatProbe.AskServerAsync(socket, server, _relay.CurrentPorts(), _relay.Seed, token).ConfigureAwait(false);
                serverIsOpen = nat != null;
                if (nat != null)
                {
                    state.NoteAnswer();
                    state.Learn(nat);
                    Logger.Log($"[NAT] The server sees us as {nat.Public} (local port {nat.LocalPort}{(path == null ? string.Empty : " on " + path.Name)}): " +
                               $"{(nat.IsSymmetric ? "symmetric" : "not symmetric")}.");
                }
            }
            else
            {
                activity("Waiting for an answer over UDP");
                serverIsOpen = await WaitAsync(() => RoamAnswers, token).ConfigureAwait(false);
            }

            // 2. An attempt without knowing our public port. 3. STUN.
            nat ??= state.Nat;
            bool tryWithout = failures == 0 && (inBand || serverIsOpen);
            if (nat == null && !tryWithout && Family == AddressFamily.InterNetwork && !IPAddress.IsLoopback(server))
            {
                activity("Asking STUN servers for our public address");
                nat = await state.FindNatAsync(() => NatProbe.SweepStunAsync(_stunServers, path, bind || _paths.Current.BindProbes, CancellationToken.None)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (nat == null && state.IsBlocked)
                {
                    Logger.Log($"[MPRoam] UDP seems to be blocked{(path == null ? string.Empty : " on " + path.Name)}: no STUN server and no roam port answers. " +
                               "Waiting for the network to change or for the server to answer.");
                    return null;
                }
            }

            // A symmetric NAT gives every socket another port, so the server has to punch a whole range, unless it is open
            // and needs no punching at all.
            if (nat is { IsSymmetric: true } && (!serverIsOpen || failures % 2 == 1) &&
                await FindPortRangeAsync(nat, inBand, path, bind, activity, token).ConfigureAwait(false) is { } range)
            {
                activity("Connecting through a symmetric NAT");
                byte[] wide = MozStatic.SerializePunchInfo(Describe(nat.Public, STUNNATType.Symmetric), range.Start, range.Count, PunchTimeoutMs);
                return await RequestAsync(wide, inBand, STUNNATType.Symmetric, 0, path, bind, serverIsOpen, token).ConfigureAwait(false);
            }

            int localPort;
            using (Socket socket = NatProbe.OpenSocket(path, bind, Family, nat?.LocalPort ?? 0))
                localPort = ((IPEndPoint)socket.LocalEndPoint!).Port; // LiteNet takes it over
            // Without an address the server punches every one it knows us by, at this port.
            IPEndPoint seen = nat == null ? new IPEndPoint(Family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, localPort)
                : localPort == nat.LocalPort ? nat.Public
                : new IPEndPoint(nat.Public.Address, localPort); // the port was taken; most NATs keep the number
            STUNNATType type = nat is { IsSymmetric: true } ? STUNNATType.Symmetric : STUNNATType.PortRestricted;
            byte[] punch = MozStatic.SerializePunchInfo(Describe(seen, type), PunchTimeoutMs);
            activity("Connecting");
            return await RequestAsync(punch, inBand, STUNNATType.PortRestricted, localPort, path, bind, serverIsOpen, token).ConfigureAwait(false);
        }

        private static STUNQueryResult Describe(IPEndPoint seen, STUNNATType type) => new() { PublicEndPoint = seen, NATType = type };

        private async Task<ReliableSessionInfo?> RequestAsync(byte[] punch, bool inBand, STUNNATType type, int localPort,
            NetworkPath? path, bool bind, bool serverIsOpen, CancellationToken token)
        {
            IPEndPoint server;
            string key;
            if (inBand)
            {
                if (await _client.RequestDirectSessionAsync(punch, AnswerTimeout, token).ConfigureAwait(false) is not { } offer)
                {
                    Logger.Log("[MPRoam] The server did not open a direct session.");
                    return null;
                }
                // An address that has answered us over UDP is better than the one the server believes to have.
                (server, key) = (new IPEndPoint(serverIsOpen ? _relay.ServerIp! : offer.Address ?? _relay.ServerIp!, offer.Port), offer.Key);
            }
            else
            {
                udpConnectionInfo? offer = await _requestOverHttp(punch, token).ConfigureAwait(false);
                if (offer?.ConnectionKey == null)
                {
                    Logger.Log("[MPRoam] The server did not open a direct session over HTTP.");
                    return null;
                }
                (server, key) = (new IPEndPoint(offer.ipAddress, offer.Port), offer.ConnectionKey);
            }
            return new ReliableSessionInfo(new IPEndPoint(IPAddress.Any, localPort), server, key, type, path, bind) { OpenedInBand = inBand };
        }

        /// <summary>The ports a symmetric NAT is likely to give us next: the thousand most of a few sockets fell into, and 500 around it.</summary>
        private async Task<(int Start, int Count)?> FindPortRangeAsync(NatObservation nat, bool inBand, NetworkPath? path, bool bind,
            Action<string> activity, CancellationToken token)
        {
            activity("Finding the port range of a symmetric NAT");
            if (nat.Source != null)
            {
                try
                {
                    PortRange range = await MozStun.GetPortRangeCachedAsync(Describe(nat.Public, STUNNATType.Symmetric), RangeSockets, nat.Source, 2000, bind || _paths.Current.BindProbes ? path : null).ConfigureAwait(false);
                    return (range.PortStart - 500, range.PortsCount + 1000);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.Log($"[NAT] No port range: {ex.Message}");
                    return null;
                }
            }
            if (!inBand)
                return null;
            int[] ports = _relay.CurrentPorts();
            NatObservation?[] seen = await Task.WhenAll(Enumerable.Range(0, RangeSockets).Select(async _ =>
            {
                using Socket socket = NatProbe.OpenSocket(path, bind, Family);
                return await NatProbe.AskServerAsync(socket, _relay.ServerIp!, ports, _relay.Seed, token).ConfigureAwait(false);
            })).ConfigureAwait(false);
            return RangeOf(seen.Where(s => s != null).Select(s => s!.Public.Port).ToArray());
        }

        internal static (int Start, int Count)? RangeOf(int[] ports)
        {
            if (ports.Length == 0)
                return null;
            int thousand = ports.GroupBy(p => p / 1000).OrderByDescending(g => g.Count()).First().Key * 1000;
            int start = Math.Max(1, thousand - 500);
            return (start, Math.Min(65535, thousand + 1500) - start);
        }

        private static async Task<bool> WaitAsync(Func<bool> condition, CancellationToken token)
        {
            for (var clock = Stopwatch.StartNew(); clock.Elapsed < Patience;)
            {
                if (condition())
                    return true;
                await Task.Delay(50, token).ConfigureAwait(false);
            }
            return condition();
        }
    }
}
