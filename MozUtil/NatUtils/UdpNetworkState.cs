using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MozUtil.Net;

namespace MozUtil.NatUtils
{
    /// <summary>How a UDP socket of ours looked from outside.</summary>
    /// <param name="IsSymmetric">Every destination sees another port, so an address one server saw is no use to another.</param>
    /// <param name="Source">The STUN server that was asked, or null when the Moz server itself said it.</param>
    public sealed record NatObservation(IPEndPoint Public, int LocalPort, bool IsSymmetric, string? Source);

    /// <summary>
    /// What is known about UDP on one network (an interface with its address), shared by all connections so that STUN is not
    /// repeated for each of them. Everything is forgotten when the interfaces or their addresses change. The NAT observation
    /// also ends <see cref="KeepAfterFailure"/> after a connection that relied on it failed.
    /// </summary>
    public sealed class UdpNetworkState
    {
        public static readonly TimeSpan KeepAfterFailure = TimeSpan.FromMinutes(10);
        /// <summary>A server that answered this recently proves that UDP is not blocked.</summary>
        private const long RecentAnswerMs = 60_000;

        private static readonly object AllLock = new();
        private static readonly Dictionary<string, UdpNetworkState> All = new(StringComparer.Ordinal);
        private static NetworkPathSnapshot? _seenSnapshot;
        private static string _networks = string.Empty;

        private readonly object _lock = new();
        private readonly Func<long> _clock;
        private NatObservation? _nat;
        private long _failedAt = -1;
        private long _answeredAt = -1;
        /// <summary>
        /// How long a failed sweep counts, longer after each. Without an end UDP stayed off for good when it had come back, but
        /// no roam port could tell (a server behind a NAT, filtered ports), until the user reconnected.
        /// </summary>
        internal static readonly TimeSpan[] SweepAgainAfter =
            { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5) };
        private long _stunFailedAt = -1;
        private int _failedSweeps;
        private Task<NatObservation?>? _sweep;

        internal UdpNetworkState(Func<long>? clock = null) => _clock = clock ?? (() => LiteNetLib.RealTime.NowMs);

        /// <summary>The state for sockets on <paramref name="path"/> (null = wherever the system routes them).</summary>
        public static UdpNetworkState For(NetworkPath? path) => For(path, NetworkPathMonitor.Shared.Current);

        internal static UdpNetworkState For(NetworkPath? path, NetworkPathSnapshot snapshot)
        {
            lock (AllLock)
            {
                if (!ReferenceEquals(snapshot, _seenSnapshot))
                {
                    _seenSnapshot = snapshot;
                    string networks = Fingerprint(snapshot);
                    if (networks != _networks)
                    {
                        if (All.Count > 0)
                            Logger.Log("[Net] The network changed; forgetting what was known about NAT and UDP.");
                        _networks = networks;
                        All.Clear();
                    }
                }
                string key = path?.Key ?? string.Empty;
                if (!All.TryGetValue(key, out UdpNetworkState? state))
                    All[key] = state = new UdpNetworkState();
                return state;
            }
        }

        /// <summary>Interfaces and addresses. Our own tunnel comes and goes with the connection and says nothing about the network.</summary>
        internal static string Fingerprint(NetworkPathSnapshot snapshot) => string.Join(";", snapshot.Interfaces
            .Where(p => !NetworkPathSet.IsOwnTunnel(p.Name))
            .Select(p => $"{p.Key},{p.HasDefaultRoute4},{p.HasDefaultRoute6}").OrderBy(s => s, StringComparer.Ordinal));

        /// <summary>The last observation while it may still be used; null otherwise.</summary>
        public NatObservation? Nat
        {
            get
            {
                lock (_lock)
                {
                    if (_nat != null && _failedAt >= 0 && _clock() - _failedAt >= (long)KeepAfterFailure.TotalMilliseconds)
                        _nat = null;
                    return _nat;
                }
            }
        }

        /// <summary>
        /// No STUN server of the whole list answered and neither does any Moz server: more attempts are pointless until the
        /// network changes, a Moz server does answer, or it is time to look again (<see cref="SweepAgainAfter"/>).
        /// </summary>
        public bool IsBlocked
        {
            get { lock (_lock) return StunFailedLocked && !AnsweredRecently(); }
        }

        /// <summary>The whole STUN list was tried in vain a short time ago.</summary>
        public bool StunFailed
        {
            get { lock (_lock) return StunFailedLocked; }
        }

        private bool StunFailedLocked => _failedSweeps > 0 &&
            _clock() - _stunFailedAt < (long)SweepAgainAfter[Math.Min(_failedSweeps, SweepAgainAfter.Length) - 1].TotalMilliseconds;

        private bool AnsweredRecently() => _answeredAt >= 0 && _clock() - _answeredAt < RecentAnswerMs;

        /// <summary>A Moz server answered over UDP.</summary>
        public void NoteAnswer()
        {
            lock (_lock)
            {
                if (_failedSweeps > 0 && !AnsweredRecently())
                {
                    Logger.Log("[Net] UDP works on this network after all.");
                    _failedSweeps = 0;
                }
                _answeredAt = _clock();
            }
        }

        public void Learn(NatObservation nat)
        {
            lock (_lock)
            {
                _nat = nat;
                _failedAt = -1;
                _failedSweeps = 0;
            }
        }

        public void ConnectionWorked()
        {
            lock (_lock)
            {
                _failedAt = -1;
                _answeredAt = _clock();
            }
        }

        /// <summary>Starts the time the observation has left; more failures do not extend it.</summary>
        public void ConnectionFailed()
        {
            lock (_lock)
            {
                if (_failedAt < 0)
                    _failedAt = _clock();
            }
        }

        /// <summary>
        /// The cached observation, or one from the STUN servers. Callers at the same time share one sweep. Null when none
        /// answered, now or earlier on this network.
        /// </summary>
        public async Task<NatObservation?> FindNatAsync(Func<Task<NatObservation?>> sweep)
        {
            Task<NatObservation?> running;
            lock (_lock)
            {
                if (Nat is { } known)
                    return known;
                if (StunFailedLocked)
                    return null;
                running = _sweep ??= Task.Run(sweep);
            }
            try
            {
                NatObservation? found = await running.ConfigureAwait(false);
                lock (_lock)
                {
                    if (!ReferenceEquals(_sweep, running))
                        return found; // another caller has recorded it
                    if (found != null)
                        Learn(found);
                    else
                    {
                        _failedSweeps++;
                        _stunFailedAt = _clock();
                    }
                }
                return found;
            }
            finally
            {
                lock (_lock)
                    if (ReferenceEquals(_sweep, running))
                        _sweep = null;
            }
        }

        /// <summary>For tests.</summary>
        internal static void ForgetAll()
        {
            lock (AllLock)
            {
                All.Clear();
                _seenSnapshot = null;
                _networks = string.Empty;
            }
        }
    }
}
