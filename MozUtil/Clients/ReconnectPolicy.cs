using System;

namespace MozUtil.Clients
{
    internal enum ReconnectAction
    {
        /// <summary>Connect again to the session the server still holds (it keeps one for 45 s after its last peer left).</summary>
        SameSession,
        /// <summary>Ask the server for a new session (STUN and /InitLN again).</summary>
        NewSession,
        /// <summary>Nothing is left to try.</summary>
        GiveUp
    }

    /// <summary>What to try next, and when, after the server was lost. One instance per outage.</summary>
    internal sealed class ReconnectPolicy
    {
        /// <summary>
        /// Streams never survive the loss, so the old session is only worth the STUN and HTTP requests it saves. It works or
        /// fails within a few attempts; after an outage longer than the server's patience it cannot work.
        /// </summary>
        internal static readonly TimeSpan SameSessionWindow = TimeSpan.FromSeconds(12);
        /// <summary>The server has dropped a session after this long without a word from us (20 s for the peer, 45 for the rest).</summary>
        internal static readonly TimeSpan SessionLifetime = TimeSpan.FromSeconds(65);
        internal const double MaxSameSessionDelay = 4;
        /// <summary>The user may be waiting for it.</summary>
        internal const double MaxNewSessionDelay = 12;
        /// <summary>Nobody has for this long.</summary>
        internal static readonly TimeSpan LongOutage = TimeSpan.FromMinutes(10);
        internal const double MaxNewSessionDelayLater = 30;

        private readonly bool _canRenew;
        private readonly Random _random;
        private TimeSpan _sameSessionUntil;
        private int _sameSession;
        private int _renewals;

        public ReconnectPolicy(bool canRenew, Random? random = null, TimeSpan? sameSessionWindow = null)
        {
            _sameSessionUntil = sameSessionWindow ?? SameSessionWindow;
            _canRenew = canRenew;
            _random = random ?? new Random();
        }

        /// <param name="elapsed">Time since the server was lost.</param>
        public (ReconnectAction Action, TimeSpan Delay) Next(TimeSpan elapsed)
        {
            if (elapsed < _sameSessionUntil)
                return (ReconnectAction.SameSession, Spread(Math.Min(0.5 * Math.Pow(2, _sameSession++), MaxSameSessionDelay)));
            if (!_canRenew)
                return (ReconnectAction.GiveUp, TimeSpan.Zero);
            int renewal = _renewals++;
            return (ReconnectAction.NewSession,
                renewal == 0 ? TimeSpan.Zero : Spread(Math.Min(3 * Math.Pow(2, Math.Min(renewal, 10) - 1),
                    elapsed < LongOutage ? MaxNewSessionDelay : MaxNewSessionDelayLater)));
        }

        /// <summary>The computer was asleep: whatever failed before says nothing any more, and the session is most likely gone.</summary>
        public void Resumed(TimeSpan elapsed)
        {
            _sameSession = 0;
            _renewals = 0;
            if (_canRenew)
                _sameSessionUntil = elapsed;
        }

        /// <summary>
        /// The computer's networks changed. The old session may not be reachable from the new address (NAT), so it gets one
        /// more attempt instead of the rest of its window, and the waiting times start over.
        /// </summary>
        public void NetworkChanged(TimeSpan elapsed)
        {
            _sameSession = 0;
            _renewals = 0;
            if (_canRenew && elapsed + TimeSpan.FromSeconds(3) < _sameSessionUntil)
                _sameSessionUntil = elapsed + TimeSpan.FromSeconds(3);
        }

        /// <summary>±20%, so that clients of a restarted server do not all come back in the same moment.</summary>
        private TimeSpan Spread(double seconds) => TimeSpan.FromSeconds(seconds * (0.8 + 0.4 * _random.NextDouble()));
    }
}
