using System;

namespace MozUtil.Types
{
   /// <summary>
   /// How a session is kept alive: how often the server pings, and how long either end waits for a sign of the other. The
   /// server's ping wakes a sleeping phone, which answers it, and that also keeps the way through NATs open.
   /// </summary>
   public readonly record struct KeepAliveTimes(int PingSeconds, int TimeoutSeconds)
   {
      /// <summary>The usual times: a ping every 5 s, given up after 20 s.</summary>
      public static readonly KeepAliveTimes Default = default;

      // An hour of silence would keep the session of every phone that ran out of battery for that long.
      public const int MaxPingSeconds = 600;
      public const int MaxTimeoutSeconds = 1800;

      public bool IsDefault => PingSeconds <= 0;

      /// <summary>Two pings may get lost before the third decides.</summary>
      public static KeepAliveTimes Every(int pingSeconds) => new KeepAliveTimes(pingSeconds, 3 * pingSeconds + 30);

      /// <summary>What a server makes of a client's request: within bounds, or the usual times if it makes no sense.</summary>
      public static KeepAliveTimes Read(byte[] packet, int offset)
      {
         if (packet.Length - offset < 4)
            return Default;
         int ping = BitConverter.ToUInt16(packet, offset), timeout = BitConverter.ToUInt16(packet, offset + 2);
         if (ping <= 0)
            return Default;
         ping = Math.Clamp(ping, 5, MaxPingSeconds);
         return new KeepAliveTimes(ping, Math.Clamp(timeout, Math.Max(20, 2 * ping), MaxTimeoutSeconds));
      }
   }
}
