using System;
using System.Diagnostics;
using System.Threading;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>
    /// How much of the time a sender had data that no stream route would take: LiteNet asks the outbound path for room only
    /// when a packet is waiting, so a refusal means every connection of that direction is busy with a full window, waiting
    /// for its Pongs. Counted in slices of <see cref="SliceMs"/>, so that the number of refusals does not matter.
    /// </summary>
    public sealed class StreamRouteDemand
    {
        private const int SliceMs = 50;
        private long _lastSlice;
        private int _blockedSlices;
        private long _takenAt = Stopwatch.GetTimestamp();

        public void OnBlocked()
        {
            long slice = Stopwatch.GetTimestamp() / (SliceMs * Stopwatch.Frequency / 1000);
            if (Volatile.Read(ref _lastSlice) != slice && Interlocked.Exchange(ref _lastSlice, slice) != slice)
                Interlocked.Increment(ref _blockedSlices);
        }

        /// <summary>Share of the time since the last call that was blocked, in percent. One caller at a time.</summary>
        public int TakePercent()
        {
            long now = Stopwatch.GetTimestamp();
            double slices = (now - _takenAt) * 1000.0 / Stopwatch.Frequency / SliceMs;
            _takenAt = now;
            int blocked = Interlocked.Exchange(ref _blockedSlices, 0);
            return slices < 1 ? 0 : (int)Math.Min(100, 100 * blocked / slices);
        }
    }

    /// <summary>
    /// Decides how many stream connections one direction gets per interface. More connections help when each one is limited
    /// by itself (its window over a long path, a per-connection rate limit) and not when the network is full, and both look
    /// the same from here: data waits while every connection waits for its answers. So it tries: when the direction has been
    /// limited for a few seconds it doubles the connections, and keeps them only if the direction got clearly faster.
    /// Otherwise it goes back and waits longer before the next try. Connections that are no longer needed go after a minute.
    /// Not thread-safe; called about once a second.
    /// </summary>
    public sealed class StreamRouteGrowth
    {
        /// <summary>Share of a second (percent) that counts as limited.</summary>
        public const int LimitedPercent = 50;
        private const int StartWindows = 3;
        /// <summary>A transfer that keeps speeding up on its own gets this long before it is measured.</summary>
        private const int MaxStartWindows = 10;
        private const double StillGrowing = 1.1;
        /// <summary>The first seconds with the new connections do not count: TCP has to find their speed.</summary>
        private const int SettleWindows = 3;
        private const int JudgedWindows = 3;
        private const double WorthKeeping = 1.1;
        /// <summary>The new connections may take this long to open (filtered ports) before judging starts anyway.</summary>
        private const long MaxOpenMs = 10_000;
        /// <summary>A trial ends after this many seconds without limit: the demand is met, or the transfer is over.</summary>
        private const int UnlimitedWindows = 3;
        private const long IdleMs = 60_000;
        private const long FirstPauseMs = 60_000;
        private const long MaxPauseMs = 15 * 60_000;
        private const int HistoryWindows = 30;
        private const int MostlyLimitedWindows = 10;

        private readonly int _baseCount;
        private readonly int _maxCount;
        private readonly bool[] _history = new bool[HistoryWindows];
        private int _historyIndex;
        private int _historyLimited;
        private int _limitedRun;
        private double _lastRate;
        private long _lastLimitedMs;
        private int _previous; // target before the trial; 0 = no trial
        private double _baseline;
        private long _trialStartMs;
        private int _trialWindows;
        private int _trialUnlimited;
        private double _judgedSum;
        private long _pausedUntilMs;
        private long _pauseMs = FirstPauseMs;

        public StreamRouteGrowth(int baseCount, int maxCount)
        {
            _baseCount = Math.Max(0, baseCount);
            _maxCount = Math.Max(_baseCount, maxCount);
            Target = _baseCount;
        }

        /// <summary>Connections wanted per interface.</summary>
        public int Target { get; private set; }
        public bool IsTrying => _previous != 0;
        /// <summary>Why <see cref="Target"/> last changed, for the log.</summary>
        public string Reason { get; private set; } = string.Empty;
        /// <summary>
        /// The direction was limited for a good part of the last 30 s. Only then do the connections' shares say anything
        /// about their speed: a light load (the ACKs of a download) all goes over the nearest one.
        /// </summary>
        public bool MostlyLimited => _historyLimited >= MostlyLimitedWindows;

        /// <param name="bytesPerSecond">What the direction carried since the last call.</param>
        /// <param name="limited">Data was waiting for a connection with room for most of that time.</param>
        /// <param name="open">The connections asked for are (mostly) up.</param>
        /// <returns>True when <see cref="Target"/> changed.</returns>
        public bool Update(long nowMs, double bytesPerSecond, bool limited, bool open)
        {
            if (_history[_historyIndex]) _historyLimited--;
            if (limited) _historyLimited++;
            _history[_historyIndex] = limited;
            _historyIndex = (_historyIndex + 1) % HistoryWindows;
            if (limited)
                _lastLimitedMs = nowMs;

            return IsTrying ? Judge(nowMs, bytesPerSecond, limited, open) : MaybeStart(nowMs, bytesPerSecond, limited, open);
        }

        private bool MaybeStart(long nowMs, double rate, bool limited, bool open)
        {
            if (!limited)
            {
                (_limitedRun, _lastRate) = (0, 0);
                if (Target > _baseCount && nowMs - _lastLimitedMs >= IdleMs)
                    return Change(_baseCount, $"not needed for {IdleMs / 1000} s");
                return false;
            }
            double previous = _lastRate;
            _lastRate = rate;
            if (++_limitedRun < StartWindows || Target >= _maxCount || nowMs < _pausedUntilMs || !open)
                return false;
            if (rate >= previous * StillGrowing && _limitedRun < MaxStartWindows)
                return false;

            _baseline = (previous + rate) / 2;
            _previous = Target;
            _trialStartMs = nowMs;
            (_trialWindows, _trialUnlimited, _judgedSum) = (0, 0, 0);
            return Change(Math.Min(_maxCount, Math.Max(Target + 1, Target * 2)), $"limited at {Mbit(_baseline)}, trying more connections");
        }

        private bool Judge(long nowMs, double rate, bool limited, bool open)
        {
            if (!limited)
            {
                // Unknown whether they helped: they stay until the direction has been idle for a while.
                if (++_trialUnlimited >= UnlimitedWindows)
                    EndTrial();
                return false;
            }
            _trialUnlimited = 0;
            if (_trialWindows == 0 && !open && nowMs - _trialStartMs < MaxOpenMs)
                return false;
            if (++_trialWindows <= SettleWindows)
                return false;
            _judgedSum += rate;
            if (_trialWindows < SettleWindows + JudgedWindows)
                return false;

            double now = _judgedSum / JudgedWindows;
            int previous = _previous;
            EndTrial();
            if (now >= _baseline * WorthKeeping)
            {
                _pauseMs = FirstPauseMs;
                Reason = $"{Mbit(_baseline)} -> {Mbit(now)}";
                return false;
            }
            _pausedUntilMs = nowMs + _pauseMs;
            string next = $"next try in {_pauseMs / 1000} s";
            _pauseMs = Math.Min(MaxPauseMs, _pauseMs * 2);
            return Change(previous, $"{Mbit(now)} is no faster than {Mbit(_baseline)}, {next}");
        }

        private void EndTrial() => (_previous, _limitedRun, _lastRate) = (0, 0, 0);

        private bool Change(int target, string reason)
        {
            Reason = reason;
            if (Target == target)
                return false;
            Target = target;
            return true;
        }

        private static string Mbit(double bytesPerSecond) => $"{bytesPerSecond * 8 / 1e6:0.0} Mbit/s";
    }
}
