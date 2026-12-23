using System;
using MozUtil.Types;

namespace MozUtil.Clients
{
    /// <summary>
    /// A connection on a phone whose screen is off. It stays connected and reachable for notifications, but every packet wakes
    /// the phone, and a mobile radio then stays at full power for about 10 s: with a ping every 5 s it never rests, which
    /// emptied a battery in one night. In standby the server pings rarely (the phone only answers), MPRoam keeps two stream
    /// connections instead of eight and no UDP, and nothing is rotated or tested. Part of <see cref="ConnectionActivity"/>.
    /// </summary>
    public sealed class Standby
    {
        /// <summary>NATs forget a TCP connection after some minutes at the earliest, but a UDP one after 30 s or so.</summary>
        private const int StreamPingSeconds = 180;
        private const int UdpPingSeconds = 25;
        /// <summary>A session inside another one, whose pings say enough about both.</summary>
        internal static readonly KeepAliveTimes InsideAnother = new KeepAliveTimes(KeepAliveTimes.MaxPingSeconds, KeepAliveTimes.MaxTimeoutSeconds);

        internal int SampleMs { get; init; } = 5000;
        /// <summary>Quiet for this many samples in a row before standby begins.</summary>
        private const int QuietSamples = 4;
        // Between the two it stays as it is.
        private const int QuietBytesPerSecond = 16 * 1024;
        private const int BusyBytesPerSecond = 64 * 1024;

        private readonly object _lock = new object();
        private volatile bool _wanted, _on;
        private long _sampledAt = -1, _sampledBytes;
        private int _quietSamples;
        private int _streamPingSeconds = StreamPingSeconds;
        private KeepAliveTimes _keepAlive;

        /// <summary>The host's wish: the screen is off. Standby begins once there is little traffic, and is over at once without it.</summary>
        public bool Wanted
        {
            get => _wanted;
            set
            {
                if (_wanted == value)
                    return;
                _wanted = value;
                WantedChanged?.Invoke();
            }
        }

        internal event Action? WantedChanged;

        public bool IsOn => _on;

        /// <summary>What was agreed with the server; the default outside standby, and with servers that cannot do it.</summary>
        public KeepAliveTimes KeepAlive
        {
            get { lock (_lock) return _keepAlive; }
            internal set
            {
                bool agreed = !value.IsDefault, changed;
                lock (_lock)
                {
                    _keepAlive = value;
                    changed = _agreed != agreed;
                    _agreed = agreed;
                }
                if (changed)
                    AgreedChanged?.Invoke();
            }
        }

        private volatile bool _agreed;
        /// <summary>The server keeps quiet too, so this end does not have to do anything on its own.</summary>
        public bool IsAgreed => _agreed;
        internal event Action? AgreedChanged;

        /// <summary>Raised by <see cref="Update"/> with the new state.</summary>
        public event Action<bool>? Changed;

        /// <summary>Called now and then; <paramref name="nowMs"/> only advances while the phone is awake. Returns <see cref="IsOn"/>.</summary>
        internal bool Update(long nowMs, long deliveredBytes)
        {
            bool on;
            lock (_lock)
            {
                on = _on;
                if (!_wanted)
                {
                    on = false;
                    _sampledAt = -1;
                }
                else if (_sampledAt < 0)
                {
                    (_sampledAt, _sampledBytes, _quietSamples) = (nowMs, deliveredBytes, 0);
                }
                else if (nowMs - _sampledAt >= SampleMs)
                {
                    double rate = (deliveredBytes - _sampledBytes) * 1000.0 / (nowMs - _sampledAt);
                    (_sampledAt, _sampledBytes) = (nowMs, deliveredBytes);
                    _quietSamples = rate < QuietBytesPerSecond ? _quietSamples + 1 : 0;
                    on = _on ? rate < BusyBytesPerSecond : _quietSamples >= QuietSamples;
                }
                if (on == _on)
                    return on;
                _on = on;
                _quietSamples = 0;
            }
            Changed?.Invoke(on);
            return on;
        }

        /// <summary>The times to ask the server for.</summary>
        internal KeepAliveTimes TimesFor(bool overStreams)
        {
            lock (_lock)
                return KeepAliveTimes.Every(overStreams ? _streamPingSeconds : UdpPingSeconds);
        }

        /// <summary>A way that worked was dead when it was needed: some NAT here forgets sooner, so ping more often from now on.</summary>
        internal void NotePathDied()
        {
            lock (_lock)
                if (_on && _keepAlive.PingSeconds == _streamPingSeconds) // several that die together count once
                    _streamPingSeconds = Math.Max(UdpPingSeconds, _streamPingSeconds / 2);
        }

        /// <summary>Another network, another NAT.</summary>
        internal void ForgetNetwork()
        {
            lock (_lock)
                _streamPingSeconds = StreamPingSeconds;
        }
    }
}
