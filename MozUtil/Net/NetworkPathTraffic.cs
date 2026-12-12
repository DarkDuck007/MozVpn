using System;
using System.Collections.Concurrent;
using System.Threading;

namespace MozUtil.Net
{
    /// <summary>Process-wide traffic per interface, summed over all connections (the settings table shows the rates).</summary>
    public static class NetworkPathTraffic
    {
        public sealed class Counter
        {
            private long _tx;
            private long _rx;
            private int _sockets;

            public long Tx => Interlocked.Read(ref _tx);
            public long Rx => Interlocked.Read(ref _rx);
            /// <summary>Sockets to Moz servers currently open through this interface.</summary>
            public int Sockets => Volatile.Read(ref _sockets);

            public void AddTx(long bytes) => Interlocked.Add(ref _tx, bytes);
            public void AddRx(long bytes) => Interlocked.Add(ref _rx, bytes);
            public void SocketOpened() => Interlocked.Increment(ref _sockets);
            public void SocketClosed() => Interlocked.Decrement(ref _sockets);
        }

        private static readonly ConcurrentDictionary<string, Counter> Counters = new(StringComparer.Ordinal);

        public static Counter For(string interfaceName) => Counters.GetOrAdd(interfaceName, _ => new Counter());
    }
}
