using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MozUtil.Net
{
    /// <summary>
    /// DNS for the names the tunnel itself needs (Moz server, STUN servers, wss hosts). While the tunnel is down, the system's
    /// resolver may be down with it: a local DNS proxy (Cloudflare WARP, dnscrypt, ...) is one more program whose traffic goes
    /// into the tunnel. Moz then could not find its own server again, and stayed disconnected until the tunnel was taken down
    /// by hand. So the last good answer is kept and used when a lookup fails or takes long.
    /// </summary>
    public static class HostResolver
    {
        /// <summary>How long a lookup may take before the last good answer is used instead.</summary>
        internal static TimeSpan Grace = TimeSpan.FromSeconds(1);
        /// <summary>Replaced by tests.</summary>
        internal static Func<string, Task<IPAddress[]>> SystemLookup = host => Dns.GetHostAddressesAsync(host);

        private sealed class Entry
        {
            public IPAddress[] Good = Array.Empty<IPAddress>();
            public Task<IPAddress[]>? Running;
            public long StartedAt;
            public long LoggedAt = long.MinValue / 2;
        }

        private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The host's addresses. <paramref name="lookup"/> asks another resolver, <paramref name="scope"/> names it.</summary>
        /// <exception cref="SocketException">The host has never been found, and is not now.</exception>
        public static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token = default,
            Func<IPAddress[]>? lookup = null, string scope = "") =>
            (await FindAsync(host, token, lookup, scope).ConfigureAwait(false)).Addresses;

        /// <summary>For code on threads of its own.</summary>
        public static IPAddress[] Resolve(string host, Func<IPAddress[]>? lookup = null, string scope = "") =>
            Task.Run(() => ResolveAsync(host, default, lookup, scope)).GetAwaiter().GetResult();

        /// <summary>FromMemory: DNS does not answer at the moment, and other code that asks it will fail.</summary>
        internal static async Task<(IPAddress[] Addresses, bool FromMemory)> FindAsync(string host, CancellationToken token = default,
            Func<IPAddress[]>? lookup = null, string scope = "")
        {
            host = host.Trim();
            if (IPAddress.TryParse(host, out IPAddress? literal))
                return (new[] { literal }, false);
            Entry entry = Entries.GetOrAdd(scope.Length == 0 ? host : host + "|" + scope, _ => new Entry());
            Task<IPAddress[]> running;
            long startedAt;
            lock (entry)
            {
                // One at a time: failing lookups hold a thread each for many seconds.
                if (entry.Running == null)
                {
                    entry.StartedAt = Environment.TickCount64;
                    entry.Running = Task.Run(() => LookUpAsync(entry, host, lookup), CancellationToken.None);
                }
                (running, startedAt) = (entry.Running, entry.StartedAt);
            }

            IPAddress[] remembered = Remembered(entry, host);
            if (remembered.Length > 0)
            {
                TimeSpan left = Grace - TimeSpan.FromMilliseconds(Environment.TickCount64 - startedAt);
                if (left > TimeSpan.Zero)
                    await Task.WhenAny(running, Task.Delay(left, token)).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!running.IsCompletedSuccessfully)
                {
                    _ = running.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted); // observed
                    if (Environment.TickCount64 - Interlocked.Read(ref entry.LoggedAt) > 60_000)
                    {
                        Interlocked.Exchange(ref entry.LoggedAt, Environment.TickCount64);
                        Logger.Log($"[Net] DNS does not answer for {host}; using {remembered[0]} from before.");
                    }
                    return (remembered, true);
                }
            }
            return (await running.WaitAsync(token).ConfigureAwait(false), false);
        }

        /// <summary>"host:port" or "[v6]:port"; null when it is malformed or has no address of that family.</summary>
        public static async Task<IPEndPoint?> ResolveEndPointAsync(string hostAndPort, AddressFamily family, CancellationToken token = default)
        {
            hostAndPort = hostAndPort.Trim();
            int colon = hostAndPort.LastIndexOf(':');
            if (colon < 1 || !ushort.TryParse(hostAndPort.AsSpan(colon + 1), out ushort port))
                return null;
            string host = hostAndPort[..colon];
            if (host[0] == '[' && host[^1] == ']')
                host = host[1..^1];
            else if (host.Contains(':'))
                return null;
            IPAddress[] found = await ResolveAsync(host, token).ConfigureAwait(false);
            IPAddress? address = family == AddressFamily.Unspecified ? found.FirstOrDefault() : found.FirstOrDefault(a => a.AddressFamily == family);
            return address == null ? null : new IPEndPoint(address, port);
        }

        private static IPAddress[] Remembered(Entry entry, string host)
        {
            IPAddress[] good = Volatile.Read(ref entry.Good);
            if (good.Length > 0)
                return good;
            // Another resolver may have found it.
            foreach (KeyValuePair<string, Entry> other in Entries)
                if ((other.Key.Equals(host, StringComparison.OrdinalIgnoreCase) || other.Key.StartsWith(host + "|", StringComparison.OrdinalIgnoreCase)) &&
                    Volatile.Read(ref other.Value.Good) is { Length: > 0 } found)
                    return found;
            return good;
        }

        private static async Task<IPAddress[]> LookUpAsync(Entry entry, string host, Func<IPAddress[]>? lookup)
        {
            try
            {
                IPAddress[] found = lookup != null ? lookup() : await SystemLookup(host).ConfigureAwait(false);
                if (found.Length == 0)
                    throw new SocketException((int)SocketError.HostNotFound);
                Volatile.Write(ref entry.Good, found);
                return found;
            }
            finally
            {
                lock (entry)
                    entry.Running = null;
            }
        }

        internal static void ForgetAll() => Entries.Clear();
    }
}
