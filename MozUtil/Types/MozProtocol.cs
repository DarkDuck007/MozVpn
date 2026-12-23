using System;

namespace MozUtil.Types
{
   [Flags]
   public enum MozProtocolCapabilities : uint
   {
      None = 0,
      /// <summary>
      /// Retired. Early v2 servers used this bit to send their end-of-stream close on the reliable-unordered
      /// lane, where it overtook the stream's still-in-flight ordered data (truncated responses followed by an
      /// orphan-data storm). Clients no longer advertise it and servers ignore it; the bit stays reserved.
      /// </summary>
      ReliableUnorderedStreamClose = 1 << 0,
      OrphanFloodProtection = 1 << 1,
      StreamCloseAcknowledgement = 1 << 2,
      PerStreamFlowControl = 1 << 3,
      /// <summary>
      /// MZRoam only (advertised in the roam Hello, not the HTTP handshake): the client answers the server's
      /// route probes, so the server can keep downstream traffic on the proven route until the client confirms
      /// that packets arrive through a new port. Without it the server falls back to a silence heuristic.
      /// </summary>
      MZRoamRouteConfirmation = 1 << 4,
      /// <summary>
      /// MPRoam (advertised in the roam Hello): the client may attach TCP / WebSocket stream routes to its MZRoam
      /// session and sends Mode frames on them to choose the route class the server uses for downstream.
      /// </summary>
      MPRoamStreamRoutes = 1 << 5,
      /// <summary>
      /// Client opt-in (profile switch "High-jitter link"), advertised in the LiteNet protocol hello: the path has
      /// hundreds of ms of delay jitter, so the server's sender congestion control for this peer switches to its
      /// jitter-tolerant mode (NetPeer.HighJitterPath). Old servers ignore the bit; the client still applies the
      /// mode to its own uploads.
      /// </summary>
      HighJitterPath = 1 << 6,
      /// <summary>
      /// MPRoam (advertised in the server's LiteNet protocol hello): the server sends every downstream packet on the stream
      /// route where it should arrive first. Older servers give all routes equal turns, which makes small responses wait
      /// for the slowest interface, so the client uses several interfaces with them only during large transfers.
      /// </summary>
      StreamRouteScheduling = 1 << 7,
      /// <summary>
      /// MPRoam, in the Hello of one stream connection (not a property of the session): this connection is for upstream or
      /// for downstream data only. A server that keeps to it answers with a Direction frame; older ones ignore the bits.
      /// </summary>
      StreamRouteUpOnly = 1 << 8,
      StreamRouteDownOnly = 1 << 9,
      /// <summary>
      /// MPRoam (advertised in the server's LiteNet protocol hello): the server tells a client its public address on the
      /// roam ports (<see cref="MozUtil.NatUtils.MZRoamProtocol.BuildAddressQuery"/>), and opens a direct UDP session
      /// beside the roam session on <see cref="ClientCommands.OpenDirectSession"/>. With older servers the client uses STUN
      /// and /InitLN for the same thing.
      /// </summary>
      DirectUdpSession = 1 << 10,
      /// <summary>
      /// Advertised in the server's LiteNet protocol hello: a client may ask it on <see cref="ClientCommands.SetKeepAlive"/>
      /// to ping rarely and to put up with long silence, so that a sleeping phone is not woken every few seconds.
      /// </summary>
      AdjustableKeepAlive = 1 << 11
   }

   public static class MozProtocol
   {
      public const ushort LegacyVersion = 1;
      public const ushort CurrentVersion = 2;
      public const ushort MinimumVersion = LegacyVersion;
      public const string VersionHeader = "X-Moz-Protocol-Version";
      public const string MinimumVersionHeader = "X-Moz-Protocol-Min-Version";
      /// <summary>On a request that only stays open: write something every so many seconds, not every 30 s.</summary>
      public const string HoldIntervalHeader = "X-Moz-Hold-Interval";
      public const string CapabilitiesHeader = "X-Moz-Protocol-Capabilities";
      public const int HelloPayloadLength = 8;

      public const MozProtocolCapabilities ClientCapabilities =
         MozProtocolCapabilities.OrphanFloodProtection;

      public const MozProtocolCapabilities ServerCapabilities =
         MozProtocolCapabilities.StreamCloseAcknowledgement | MozProtocolCapabilities.StreamRouteScheduling |
         MozProtocolCapabilities.DirectUdpSession | MozProtocolCapabilities.AdjustableKeepAlive;

      public static byte[] BuildHello(ushort command, MozProtocolCapabilities capabilities)
      {
         byte[] packet = new byte[6 + HelloPayloadLength];
         BitConverter.GetBytes(command).CopyTo(packet, 4);
         BitConverter.GetBytes(CurrentVersion).CopyTo(packet, 6);
         BitConverter.GetBytes(MinimumVersion).CopyTo(packet, 8);
         BitConverter.GetBytes((uint)capabilities).CopyTo(packet, 10);
         return packet;
      }

      public static bool TryReadHello(byte[] packet, int offset, out ushort version, out ushort minimumVersion,
         out MozProtocolCapabilities capabilities)
      {
         version = LegacyVersion;
         minimumVersion = LegacyVersion;
         capabilities = MozProtocolCapabilities.None;
         if (packet == null || offset < 0 || packet.Length - offset < HelloPayloadLength)
            return false;

         version = BitConverter.ToUInt16(packet, offset);
         minimumVersion = BitConverter.ToUInt16(packet, offset + 2);
         capabilities = (MozProtocolCapabilities)BitConverter.ToUInt32(packet, offset + 4);
         return version >= minimumVersion && minimumVersion > 0;
      }

      public static bool IsCompatible(ushort remoteVersion, ushort remoteMinimumVersion)
      {
         return remoteMinimumVersion <= CurrentVersion && remoteVersion >= MinimumVersion;
      }
   }
}
