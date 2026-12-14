using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace MozUtil.Net
{
    /// <summary>
    /// The current interfaces, rescanned at most every <see cref="MaxAgeMs"/> when somebody asks: live connections ask
    /// from their maintenance threads and the settings page from its refresh, so nothing runs while nobody cares.
    /// </summary>
    public sealed class NetworkPathMonitor
    {
        public const int MaxAgeMs = 1000;
        public static NetworkPathMonitor Shared { get; } = new(NetworkPathScanner.Scan, DropRule.FromEnvironment());

        private readonly Func<IReadOnlyList<NetworkPath>> _scan;
        private readonly DropRule[] _drops;
        private readonly int _maxAgeMs;
        private readonly object _lock = new();
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _scannedAt;
        private string _fingerprint = string.Empty;
        private volatile NetworkPathSnapshot _snapshot = NetworkPathSnapshot.Empty;

        public NetworkPathMonitor(Func<IReadOnlyList<NetworkPath>> scan, DropRule[]? drops = null, int maxAgeMs = MaxAgeMs)
        {
            _scan = scan;
            _drops = drops ?? Array.Empty<DropRule>();
            _maxAgeMs = maxAgeMs;
        }

        public NetworkPathSnapshot Current
        {
            get
            {
                if (_scannedAt != 0 && ElapsedMs(Volatile.Read(ref _scannedAt)) < _maxAgeMs)
                    return _snapshot;
                // Only the very first caller has to wait; later ones keep the old snapshot while another thread scans.
                if (_scannedAt == 0) Monitor.Enter(_lock);
                else if (!Monitor.TryEnter(_lock)) return _snapshot;
                try
                {
                    if (_scannedAt == 0 || ElapsedMs(_scannedAt) >= _maxAgeMs)
                        Rescan();
                }
                finally
                {
                    Monitor.Exit(_lock);
                }
                return _snapshot;
            }
        }

        /// <summary>Marks the cached snapshot stale so the next <see cref="Current"/> read rescans immediately.</summary>
        public void Invalidate() => Volatile.Write(ref _scannedAt, 0);

        private void Rescan()
        {
            IReadOnlyList<NetworkPath> found;
            try
            {
                found = _scan();
            }
            catch (Exception ex)
            {
                Logger.Log($"[Net] Reading the network interfaces failed: {ex.Message}");
                Volatile.Write(ref _scannedAt, Stopwatch.GetTimestamp());
                return;
            }
            double seconds = ElapsedMs(_started) / 1000.0;
            if (_drops.Length > 0)
                found = found.Where(p => !_drops.Any(d => d.Hides(p.Name, seconds))).ToArray();

            string fingerprint = string.Join(";", found.Select(p =>
                $"{p.Key},{p.Address6 != null},{p.HasDefaultRoute4},{p.HasDefaultRoute6},{p.Metric},{p.Kind},{p.IsMetered},{p.PlatformHandle}").OrderBy(s => s, StringComparer.Ordinal));
            if (fingerprint != _fingerprint)
            {
                _fingerprint = fingerprint;
                _snapshot = new NetworkPathSnapshot(_snapshot.Version + 1, found);
            }
            Volatile.Write(ref _scannedAt, Stopwatch.GetTimestamp());
        }

        private static long ElapsedMs(long since) => (Stopwatch.GetTimestamp() - since) * 1000 / Stopwatch.Frequency;

        /// <summary>
        /// Test knob <c>MOZ_PATHS_DROP=wlan1@20</c> or <c>wlan1@20-40</c> (comma separated): pretend the interface is gone from
        /// 20 s after start (until 40 s), to test failover without touching the real network.
        /// </summary>
        public sealed class DropRule
        {
            public DropRule(string name, double from, double until)
            {
                Name = name;
                From = from;
                Until = until;
            }

            public string Name { get; }
            public double From { get; }
            public double Until { get; }

            public bool Hides(string name, double seconds) => name == Name && seconds >= From && seconds < Until;

            public static DropRule[] FromEnvironment() => Parse(Environment.GetEnvironmentVariable("MOZ_PATHS_DROP"));

            public static DropRule[] Parse(string? text)
            {
                var rules = new List<DropRule>();
                foreach (string entry in (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    int at = entry.LastIndexOf('@');
                    if (at <= 0)
                        continue;
                    string[] range = entry.Substring(at + 1).Split('-');
                    if (!double.TryParse(range[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double from))
                        continue;
                    double until = double.PositiveInfinity;
                    if (range.Length > 1 && !double.TryParse(range[1], NumberStyles.Float, CultureInfo.InvariantCulture, out until))
                        continue;
                    rules.Add(new DropRule(entry.Substring(0, at), from, until));
                }
                return rules.ToArray();
            }
        }
    }
}
