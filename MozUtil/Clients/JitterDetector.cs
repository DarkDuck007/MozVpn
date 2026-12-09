using System;
using System.Collections.Generic;

namespace MozUtil.Clients
{
    /// <summary>What the jitter detector saw when it suggested the high-jitter link mode.</summary>
    public readonly record struct JitterReport(int MedianRttMs, int SpreadMs, int Samples);

    /// <summary>
    /// Suggests the "High-jitter link" mode from LiteNet ping round trips (one per second, each an independent sample,
    /// unlike data RTTs that the congestion controller filters). Over the last 30 pings it needs both
    /// <list type="bullet">
    /// <item>a spread (10th to 90th percentile) of at least max(<see cref="MinSpreadMs"/>, half the median RTT), and</item>
    /// <item>a median change between consecutive pings of at least <see cref="MinStepMs"/>: real jitter jumps from one
    /// ping to the next, while queueing during a download (bufferbloat) rises and drains smoothly.</item>
    /// </list>
    /// It fires once when both hold for three evaluations in a row (about 15 s), so a single spike or a burst of queueing
    /// does not trigger it. Not thread-safe: feed it from one thread (LiteNet's latency callback).
    /// </summary>
    public sealed class JitterDetector
    {
        public const int MinSpreadMs = 150;
        public const int MinStepMs = 75;
        private const int WindowSize = 30;
        private const int MinSamples = 20;
        private const int EvaluateEvery = 5;
        private const int RequiredHits = 3;

        private readonly Queue<int> _samples = new Queue<int>(WindowSize);
        private readonly List<int> _sorted = new List<int>(WindowSize);
        private readonly List<int> _steps = new List<int>(WindowSize);
        private int _sinceEvaluation;
        private int _hits;
        private bool _fired;

        /// <summary>Adds one round-trip sample (ms). Returns a report the first time sustained high jitter is seen.</summary>
        public JitterReport? Add(int rttMs)
        {
            if (rttMs < 0 || _fired)
                return null;
            if (_samples.Count == WindowSize)
                _samples.Dequeue();
            _samples.Enqueue(rttMs);
            if (_samples.Count < MinSamples || ++_sinceEvaluation < EvaluateEvery)
                return null;
            _sinceEvaluation = 0;

            _sorted.Clear();
            _sorted.AddRange(_samples);
            _sorted.Sort();
            int p10 = _sorted[_sorted.Count / 10];
            int p50 = _sorted[_sorted.Count / 2];
            int p90 = _sorted[_sorted.Count * 9 / 10];
            int spread = p90 - p10;

            _steps.Clear();
            int previous = -1;
            foreach (int sample in _samples)
            {
                if (previous >= 0)
                    _steps.Add(Math.Abs(sample - previous));
                previous = sample;
            }
            _steps.Sort();
            int medianStep = _steps[_steps.Count / 2];

            if (spread >= Math.Max(MinSpreadMs, p50 / 2) && medianStep >= MinStepMs)
                _hits++;
            else
                _hits = 0;
            if (_hits < RequiredHits)
                return null;
            _fired = true;
            return new JitterReport(p50, spread, _samples.Count);
        }

        /// <summary>Forget all samples and allow another suggestion (new connection).</summary>
        public void Reset()
        {
            _samples.Clear();
            _sinceEvaluation = 0;
            _hits = 0;
            _fired = false;
        }
    }
}
