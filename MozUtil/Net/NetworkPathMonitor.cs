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
    /// from their maintenance threads and the settings page from its refresh, so nothing runs while nobody cares. Where the
    /// system reports changes (Linux, Android) it is rescanned after one, and otherwise only every <see cref="QuietAgeMs"/>.
    /// </summary>
    public sealed class NetworkPathMonitor
    {
        public const int MaxAgeMs = 1000;
        public const int QuietAgeMs = 15_000;
        public static NetworkPathMonitor Shared { get; } = CreateShared();

        private readonly Func<IReadOnlyList<NetworkPath>> _scan;
        private readonly DropRule[] _drops;
        private readonly int _maxAgeMs;
        /// <summary>Whether something has changed since the last call; null when it cannot be known.</summary>
        private readonly Func<bool?>? _changed;
        private long _askedAt;
        private bool _stale;
        private int _invalidations;
        private readonly object _lock = new();
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _scannedAt;
        private string _fingerprint = string.Empty;
        private volatile NetworkPathSnapshot _snapshot = NetworkPathSnapshot.Empty;

        public NetworkPathMonitor(Func<IReadOnlyList<NetworkPath>> scan, DropRule[]? drops = null, int maxAgeMs = MaxAgeMs, Func<bool?>? changed = null)
        {
            _scan = scan;
            _drops = drops ?? Array.Empty<DropRule>();
            _maxAgeMs = maxAgeMs;
            _changed = changed;
        }

        private static NetworkPathMonitor CreateShared()
        {
            LinuxNetworkChanges? kernel = OperatingSystem.IsAndroid() ? null : LinuxNetworkChanges.TryOpen();
            DropRule[] drops = DropRule.FromEnvironment();
            return new NetworkPathMonitor(NetworkPathScanner.Scan, drops, MaxAgeMs, () =>
                drops.Length > 0 ? null // these change by the clock
                : NetworkPathPlatform.Current is { } platform ? platform.ReportsChanges ? false : null // it calls Invalidate
                : kernel?.Any());
        }

        public NetworkPathSnapshot Current
        {
            get
            {
                long scanned = Volatile.Read(ref _scannedAt);
                if (scanned != 0 && ElapsedMs(scanned) < _maxAgeMs ||
                    _changed != null && scanned != 0 && ElapsedMs(Volatile.Read(ref _askedAt)) < _maxAgeMs / 4)
                    return _snapshot;
                // Only the very first caller has to wait; later ones keep the old snapshot while another thread scans.
                if (_scannedAt == 0) Monitor.Enter(_lock);
                else if (!Monitor.TryEnter(_lock)) return _snapshot;
                try
                {
                    if (_scannedAt == 0 || ElapsedMs(_scannedAt) >= _maxAgeMs && IsStale())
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
        public void Invalidate()
        {
            Interlocked.Increment(ref _invalidations);
            Volatile.Write(ref _scannedAt, 0);
        }

        /// <summary>Called under the lock.</summary>
        private bool IsStale()
        {
            bool? changed = _changed?.Invoke();
            Volatile.Write(ref _askedAt, Stopwatch.GetTimestamp());
            _stale |= changed != false;
            return _stale || ElapsedMs(_scannedAt) >= QuietAgeMs;
        }

        private void Rescan()
        {
            _stale = false;
            int invalidations = Volatile.Read(ref _invalidations);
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
            Interlocked.Exchange(ref _scannedAt, Stopwatch.GetTimestamp());
            if (Volatile.Read(ref _invalidations) != invalidations)
                Volatile.Write(ref _scannedAt, 0); // while it was being read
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
