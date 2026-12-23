using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace MozUtil.Clients
{
    /// <summary>
    /// Whether programs use a Moz connection at the moment. While they do not, its loops look after it less often and its
    /// pings are further apart: an idle connection used to wake the processor about 2000 times a second. The first byte of a
    /// program ends that at once. One per connection, shared by everything that keeps it going.
    /// </summary>
    public sealed class ConnectionActivity
    {
        /// <summary>Without program data for this long the connection is idle.</summary>
        public const int IdleAfterMs = 5000;

        private readonly object _lock = new object();
        private readonly List<Waiter> _waiters = new List<Waiter>();
        private readonly long _idleAfter;
        // Stopwatch, because Environment.TickCount64 only moves every few milliseconds: a use could look older than it is.
        private long _lastUse = Stopwatch.GetTimestamp();
        private volatile bool _idle;

        public ConnectionActivity(int idleAfterMs = IdleAfterMs) => _idleAfter = idleAfterMs * Stopwatch.Frequency / 1000;

        public bool IsIdle => _idle;

        /// <summary>The phone's screen is off and there is little to do.</summary>
        public Standby Standby { get; internal init; } = new Standby();

        /// <summary>Raised on the thread that noticed: a loop when it becomes idle, whoever has data when it ends.</summary>
        public event Action<bool>? IdleChanged;

        /// <summary>Program data passed through, or somebody is waiting for the connection. Cheap; called for every packet.</summary>
        public void Note()
        {
            // A full fence, as in BecomeIdle: of a use and a change to idle at the same moment, one has to see the other.
            Interlocked.Exchange(ref _lastUse, Stopwatch.GetTimestamp());
            if (_idle)
                EndIdle();
        }

        /// <summary>Called by the loops: becomes idle here, since nothing else runs while nothing happens.</summary>
        public void Check()
        {
            if (!_idle && Stopwatch.GetTimestamp() - Volatile.Read(ref _lastUse) >= _idleAfter)
                BecomeIdle();
        }

        private void BecomeIdle()
        {
            long lastUse;
            lock (_lock)
            {
                lastUse = Volatile.Read(ref _lastUse);
                if (_idle || Stopwatch.GetTimestamp() - lastUse < _idleAfter)
                    return;
                _idle = true;
            }
            IdleChanged?.Invoke(true);
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _lastUse) != lastUse)
                EndIdle();
        }

        private void EndIdle()
        {
            lock (_lock)
            {
                if (!_idle)
                    return;
                _idle = false;
                foreach (Waiter waiter in _waiters)
                    waiter.Wake();
            }
            IdleChanged?.Invoke(false);
        }

        /// <summary>One per loop; dispose it when the loop ends.</summary>
        public Waiter CreateWaiter()
        {
            var waiter = new Waiter(this);
            lock (_lock)
                _waiters.Add(waiter);
            return waiter;
        }

        /// <summary>The pause of a loop: short while the connection is used, long while idle, but over when that ends.</summary>
        public sealed class Waiter : IDisposable
        {
            private readonly ConnectionActivity _activity;
            private readonly SemaphoreSlim _woken = new SemaphoreSlim(0, 1);

            internal Waiter(ConnectionActivity activity) => _activity = activity;

            private long _seenUse;

            /// <summary>After every use the loop gets one more round, also when it was held up until the connection was idle again.</summary>
            private bool MayPause()
            {
                _activity.Check();
                long use = Volatile.Read(ref _activity._lastUse);
                bool seen = use == _seenUse;
                _seenUse = use;
                return seen && _activity.IsIdle;
            }

            public void Wait(int activeMs, int idleMs)
            {
                if (MayPause())
                    _woken.Wait(idleMs);
                else
                    Thread.Sleep(activeMs);
            }

            public Task WaitAsync(int activeMs, int idleMs, CancellationToken token) =>
                MayPause() ? _woken.WaitAsync(idleMs, token) : Task.Delay(activeMs, token);

            /// <summary>Ends an idle pause early. Called under the activity's lock or by the loop's owner.</summary>
            public void Wake()
            {
                try { _woken.Release(); }
                catch (SemaphoreFullException) { } // it has not taken the last one yet
            }

            public void Dispose()
            {
                lock (_activity._lock)
                    _activity._waiters.Remove(this);
            }
        }
    }
}
