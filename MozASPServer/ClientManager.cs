using System.Collections.Concurrent;
using MozUtil;

namespace DirtySocksASP
{
   public static class ClientManager
   {
      public static volatile ConcurrentDictionary<int, LNClient> ReliableClients = new ConcurrentDictionary<int, LNClient>();

      // An LNClient owns a NetManager with its own receive + 1 ms logic threads. One that is never
      // disposed keeps burning CPU forever and is still reported as an "LNServer". The per-client idle
      // timers miss several cases (a peer that never connects, stale entries in the peer list), so this
      // sweep uses LiteNet's own connected-peer count as ground truth. The grace is longer than the
      // per-client timers (30 s / 45 s), so it only ever catches clients those timers failed to dispose.
      public static readonly TimeSpan AbandonedClientGrace = TimeSpan.FromSeconds(90);
      static readonly TimeSpan ReaperInterval = TimeSpan.FromSeconds(15);
      static Timer? _reaper;
      static int _reaping;
      static long _totalReaped;
      public static long TotalReaped => Interlocked.Read(ref _totalReaped);

      public static void StartReaper()
      {
         _reaper ??= new Timer(_ => Reap(), null, ReaperInterval, ReaperInterval);
      }

      public static bool AddReliableClient(int IPEP, LNClient Cl)
      {
         if (ReliableClients.TryAdd(IPEP, Cl))
            return true;

         // The port is bound by this client now, so whatever still sits under the key is a dead client.
         if (ReliableClients.TryGetValue(IPEP, out LNClient? stale) && !ReferenceEquals(stale, Cl))
         {
            Logger.Log($"Replacing stale LNServer registration on port {IPEP}.");
            ReliableClients[IPEP] = Cl;
            if (!stale.IsDisposed)
               _ = Task.Run(stale.Dispose);
            return true;
         }
         return false;
      }

      public static bool RemoveReliableClient(int IPEP, LNClient Cl)
      {
         // Only remove our own entry: after Stop() the port can already belong to a new client.
         return ReliableClients.TryRemove(new KeyValuePair<int, LNClient>(IPEP, Cl));
      }

      static void Reap()
      {
         if (Interlocked.Exchange(ref _reaping, 1) != 0)
            return;
         try
         {
            long now = DateTime.UtcNow.Ticks;
            foreach (KeyValuePair<int, LNClient> entry in ReliableClients)
            {
               LNClient client = entry.Value;
               try
               {
                  if (client.IsDisposed)
                  {
                     ReliableClients.TryRemove(entry);
                     continue;
                  }
                  if (!client.IsAbandoned(now, AbandonedClientGrace))
                     continue;

                  Logger.Log($"Reaping abandoned LNServer on port {entry.Key}: no connected peer for over " +
                             $"{AbandonedClientGrace.TotalSeconds:0} s.");
                  Interlocked.Increment(ref _totalReaped);
                  client.Dispose();
                  ReliableClients.TryRemove(entry);
               }
               catch (Exception ex)
               {
                  Logger.Log($"LNServer reaper failed on port {entry.Key}: {ex.Message}");
               }
            }
         }
         finally
         {
            Volatile.Write(ref _reaping, 0);
         }
      }
   }
}
