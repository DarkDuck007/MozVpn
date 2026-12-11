using System;
using System.Diagnostics;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>
    /// Sliding window over a connection's cumulative data byte count, sampled about once a second by the pool's
    /// maintenance loop: the rate over the last N seconds, available once the connection has been sampled that long.
    /// Not thread safe (the pool samples and reads it under its lock).
    /// </summary>
    public sealed class StreamRouteRate
    {
        private readonly long[] _timestamps;
        private readonly long[] _bytes;
        private int _count;
        private int _head;

        public StreamRouteRate(int capacity = 64)
        {
            _timestamps = new long[capacity];
            _bytes = new long[capacity];
        }

        public long LastSampleTimestamp => _count == 0 ? 0 : _timestamps[(_head - 1 + _timestamps.Length) % _timestamps.Length];

        public void Sample(long timestamp, long cumulativeBytes)
        {
            _timestamps[_head] = timestamp;
            _bytes[_head] = cumulativeBytes;
            _head = (_head + 1) % _timestamps.Length;
            if (_count < _timestamps.Length)
                _count++;
        }

        /// <summary>
        /// Bytes per second between the newest sample and the newest sample at least <paramref name="windowTicks"/>
        /// older; false while no sample is that old.
        /// </summary>
        public bool TryGetRate(long windowTicks, out double bytesPerSecond)
        {
            bytesPerSecond = 0;
            if (_count < 2)
                return false;
            int newest = (_head - 1 + _timestamps.Length) % _timestamps.Length;
            for (int i = 1; i < _count; i++)
            {
                int index = (newest - i + _timestamps.Length) % _timestamps.Length;
                long span = _timestamps[newest] - _timestamps[index];
                if (span >= windowTicks)
                {
                    bytesPerSecond = (_bytes[newest] - _bytes[index]) * (double)Stopwatch.Frequency / span;
                    return true;
                }
            }
            return false;
        }
    }
}
