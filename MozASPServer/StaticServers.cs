using System.Net;
using MTProtoProxy;
using MozUtil;

namespace DirtySocksASP;

public static class StaticServers
{
   public static bool LocalServerMode { get; set; } =
      Convert.ToBoolean(Environment.GetEnvironmentVariable("IsLocal") ?? "false");

   public static string DestServerIP = Environment.GetEnvironmentVariable("DestIP") ?? "127.0.0.1";
   private static int _socks5ServerPort = int.Parse(Environment.GetEnvironmentVariable("Socks5Port") ?? "36567");
   private static int _mtProtoServerPort = 6577;
   public static bool UseInternalSocks5Proxy =
      Convert.ToBoolean(Environment.GetEnvironmentVariable("UseInternalSocks5Proxy") ?? "true");

   /// <summary>
   /// LiteNet sender-side congestion control (ACK-based RTO, RACK, BBR-style pacing). Server-local and wire
   /// compatible with every client; set MOZ_SENDER_CC=false to fall back to stock LiteNet resend behavior.
   /// </summary>
   public static bool SenderCongestionControl =
      Convert.ToBoolean(Environment.GetEnvironmentVariable("MOZ_SENDER_CC") ?? "true");

   public static int Socks5ServerPort => _socks5ServerPort;
   public static int DestServerPort => Socks5ServerPort;

   /// <summary>
   /// <c>MOZ_AUTH_SOCKS=host:port</c>: a stream whose SOCKS5 greeting offers username/password (method 2) is sent here
   /// instead of to <c>DestIP:Socks5Port</c>. This lets a SOCKS5 server that wants logins (Minerva's gate) share a host
   /// with the open exit: Moz clients offer only "no authentication", and neither the internal exit nor the VLESS
   /// upstream accepts logins, so no Moz client is affected. Unset (the default): every stream goes to
   /// <c>DestIP:Socks5Port</c> as before.
   /// </summary>
   public static readonly (string Host, int Port)? AuthSocks = ParseEndpoint(Environment.GetEnvironmentVariable("MOZ_AUTH_SOCKS"));

   /// <summary>Where a new stream goes, from the first bytes the client sent on it.</summary>
   public static (string Host, int Port) StreamDestination(ReadOnlySpan<byte> first) =>
      AuthSocks is { } auth && OffersSocksLogin(first) ? auth : (DestServerIP, DestServerPort);

   /// <summary>A SOCKS5 greeting (<c>05 n methods…</c>) that lists username/password among its methods.</summary>
   public static bool OffersSocksLogin(ReadOnlySpan<byte> first) =>
      first.Length >= 3 && first[0] == 5 && first[1] > 0 && first.Length >= 2 + first[1] && first.Slice(2, first[1]).Contains((byte)2);

   private static (string Host, int Port)? ParseEndpoint(string? value)
   {
      if (string.IsNullOrWhiteSpace(value))
         return null;
      string text = value.Trim().Trim('"');
      int colon = text.LastIndexOf(':');
      if (colon <= 0 || !int.TryParse(text[(colon + 1)..], out int port) || port is <= 0 or > 65535)
      {
         Logger.Log($"MOZ_AUTH_SOCKS '{text}' is not host:port; ignored.");
         return null;
      }
      return (text[..colon].Trim('[', ']'), port);
   }
   public static int MTServerPort => _mtProtoServerPort;

   private static readonly object Sync = new();
   private static SimpleSocks5Server _socks5Server = CreateSocksServer();
   private static bool _serverStarted;

   public static bool StartSocksServer()
   {
      if (!UseInternalSocks5Proxy || Socks5ServerPort == 2080)
         return false;

      lock (Sync)
      {
         if (_serverStarted)
         {
            Logger.Log("Socks server is already running.");
            return false;
         }

         _serverStarted = true;
         _ = Task.Run(RunSocksServerAsync);
         return true;
      }
   }

   private static async Task RunSocksServerAsync()
   {
      Logger.Log($"SOCKS5 server starting on 127.0.0.1:{Socks5ServerPort}.");
      try
      {
         await _socks5Server.StartAsync();
      }
      catch (Exception ex)
      {
         Logger.LogException(ex);
      }
      finally
      {
         lock (Sync)
         {
            _serverStarted = false;
         }
         Logger.Log("SOCKS5 server stopped.");
      }
   }

   private static SimpleSocks5Server CreateSocksServer() =>
      new(new IPEndPoint(IPAddress.Loopback, Socks5ServerPort));

   public static MTProtoProxyServer StartMtProtoServer()
   {
      int nextPort = Interlocked.Increment(ref _mtProtoServerPort);
      if (nextPort > ushort.MaxValue)
         throw new InvalidOperationException("No MTProto listener ports remain.");
      ushort port = (ushort)nextPort;
      MTProtoProxyServer server = new("437574654C6F63616C50726F78792121", port);
      server.Start();
      return server;
   }
}
