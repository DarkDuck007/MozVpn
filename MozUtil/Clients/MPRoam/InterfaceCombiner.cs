using System;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>
    /// Decides when an MPRoam session puts its data on stream routes of several interfaces at once although UDP works.
    /// Combining is for bulk transfers only: the server hands packets to all routes in turn, so every request also waits
    /// for the interface with the longest path (bench: 10 ms + 60 ms RTT doubled the time of a small request, 10 ms +
    /// 200 ms RTT made it five times as long). So it starts with a sustained transfer, ends with it, and is given up when
    /// it turns out no faster than the single interface was. Not thread-safe; times are in milliseconds.
    /// </summary>
    public sealed class InterfaceCombiner
    {
        public const double StartBytesPerSecond = 250_000;
        public const double IdleBytesPerSecond = 64_000;
        /// <summary>Interfaces further apart than this do not add up: the window fills with packets waiting for the far one.</summary>
        public const double MaxRttSpreadMs = 100;
        private const int WindowMs = 1000;
        private const int StartWindows = 3;
        private const int MaxStartWindows = 10;
        private const int IdleWindows = 5;
        /// <summary>The first windows after the switch do not count (TCP and the congestion control ramp up).</summary>
        private const int SettleWindows = 3;
        private const int JudgedWindows = 4;
        /// <summary>Combining also costs latency, so it has to be faster, not just as fast.</summary>
        private const double WorthKeeping = 1.05;
        /// <summary>A window that is this much faster than the last one means the transfer is still speeding up.</summary>
        private const double StillGrowing = 1.1;
        private const long FirstPauseMs = 2 * 60_000;
        private const long MaxPauseMs = 15 * 60_000;

        private long _windowStart = -1;
        private long _windowBytes;
        private int _busyWindows;
        private int _idleWindows;
        private double _lastRate;
        private double _baseline;
        private int _combinedWindows;
        private double _judgedSum;
        private bool _judged;
        private long _pausedUntil;
        private long _pauseMs = FirstPauseMs;

        public bool IsCombining { get; private set; }
        /// <summary>Why <see cref="IsCombining"/> last changed, for the log.</summary>
        public string Reason { get; private set; } = string.Empty;

        /// <param name="totalBytes">Running total of the session's application bytes in both directions.</param>
        /// <param name="readyInterfaces">Interfaces that have a working stream route.</param>
        /// <param name="rttSpreadMs">Longest minus shortest RTT among those interfaces.</param>
        public bool Update(long nowMs, long totalBytes, int readyInterfaces, double rttSpreadMs)
        {
            if (IsCombining && readyInterfaces < 2)
                Stop("only one interface left");
            if (_windowStart < 0)
            {
                _windowStart = nowMs;
                _windowBytes = totalBytes;
            }
            long elapsed = nowMs - _windowStart;
            if (elapsed < WindowMs)
                return IsCombining;
            double rate = (totalBytes - _windowBytes) * 1000.0 / elapsed;
            _windowStart = nowMs;
            _windowBytes = totalBytes;

            if (IsCombining)
                JudgeWindow(nowMs, rate);
            else if (rate < StartBytesPerSecond || readyInterfaces < 2 || rttSpreadMs > MaxRttSpreadMs || nowMs < _pausedUntil)
                (_busyWindows, _lastRate) = (0, 0);
            else
            {
                bool steady = rate < _lastRate * StillGrowing;
                double previous = _lastRate;
                _lastRate = rate;
                if (++_busyWindows >= StartWindows && (steady || _busyWindows >= MaxStartWindows))
                {
                    _baseline = (previous + rate) / 2;
                    (_combinedWindows, _idleWindows, _judgedSum, _judged) = (0, 0, 0, false);
                    IsCombining = true;
                    Reason = $"transfer at {Mbit(_baseline)}, combining {readyInterfaces} interfaces";
                }
            }
            return IsCombining;
        }

        private void JudgeWindow(long nowMs, double rate)
        {
            _idleWindows = rate < IdleBytesPerSecond ? _idleWindows + 1 : 0;
            if (_idleWindows >= IdleWindows)
            {
                Stop("transfer ended");
                return;
            }
            if (_judged || ++_combinedWindows <= SettleWindows)
                return;
            if (rate < IdleBytesPerSecond)
            {
                _judged = true; // The transfer ended or paused: says nothing about the interfaces.
                return;
            }
            _judgedSum += rate;
            if (_combinedWindows < SettleWindows + JudgedWindows)
                return;
            _judged = true;
            double combined = _judgedSum / JudgedWindows;
            if (combined >= _baseline * WorthKeeping)
            {
                _pauseMs = FirstPauseMs;
                return;
            }
            Stop($"combined {Mbit(combined)} is no faster than {Mbit(_baseline)} on one interface, next try in {_pauseMs / 1000} s");
            _pausedUntil = nowMs + _pauseMs;
            _pauseMs = Math.Min(MaxPauseMs, _pauseMs * 2);
        }

        private void Stop(string reason)
        {
            IsCombining = false;
            Reason = reason;
            (_busyWindows, _lastRate) = (0, 0);
        }

        private static string Mbit(double bytesPerSecond) => $"{bytesPerSecond * 8 / 1e6:0.0} Mbit/s";
    }
}
