using System.Net;
using Logger = MozUtil.Logger;

namespace DirtySocksASP
{
   /// <summary>Who is where, seen from outside: needed for UDP, because HTTP may come through nginx or a CDN.</summary>
   public static class PublicAddresses
   {
      private static int _asking;

      /// <summary>This server's public address; null while it is not known (then it is asked for in the background).</summary>
      public static IPAddress? Server
      {
         get
         {
            if (IPAddress.TryParse(StaticData.CurrentServerAddress, out IPAddress? address))
               return address;
            if (!StaticServers.LocalServerMode && Interlocked.Exchange(ref _asking, 1) == 0)
               _ = AskAsync();
            return null;
         }
      }

      private static async Task AskAsync()
      {
         try
         {
            string? address = await StunHelpers.GetPublicIPAsync();
            if (IPAddress.TryParse(address, out _))
               StaticData.CurrentServerAddress ??= address;
         }
         catch (Exception ex)
         {
            Logger.Log($"Could not find out this server's public address: {ex.Message}");
         }
         finally
         {
            Volatile.Write(ref _asking, 0);
         }
      }

      /// <summary>
      /// The client's address. Proxy headers can be forged, so this is only for punching, where a client may name any address
      /// anyway; never for access decisions.
      /// </summary>
      public static IPAddress? OfClient(HttpContext context)
      {
         foreach (string header in new[] { "CF-Connecting-IP", "X-Real-IP", "X-Forwarded-For" })
            if (IPAddress.TryParse(context.Request.Headers[header].ToString().Split(',')[0].Trim(), out IPAddress? named) && !IPAddress.IsLoopback(named))
               return Plain(named);
         return context.Connection.RemoteIpAddress is { } remote ? Plain(remote) : null;
      }

      private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
   }
}
