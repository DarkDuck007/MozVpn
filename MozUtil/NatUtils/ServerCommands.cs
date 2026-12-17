using MozUtil.Types;
using System.Runtime.InteropServices;
using System;
using System.Net;

namespace MozUtil.NatUtils
{
   public enum ServerCommands
   {
      BeginHolePunching = 0,
      PunchResult = 1,
      BeginUdpClient = 2,
      ServerStatusUpdate = 3,
      EndToEndPipeCreationResult = 4,
      AttemptReconnectLiteNet = 5,
      UdpRelayResult = 6,
      // Optional response to ClientCommands.ProtocolHello. Legacy clients ignore it.
      ProtocolHello = 7,
      // Answer to ClientCommands.OpenDirectSession: request id (2 bytes), and unless the server refused, the UDP port
      // (2 bytes), the connection key (16 bytes) and the server's public address (4 or 16 bytes; missing when it does not
      // know it). The host the client uses may be a CDN in front of the server, which forwards no UDP.
      DirectSession = 8,
      KeepAlive = 255
   }

   public class ServerCommand
   {
      public ServerCommands CommandType { get; set; }
      public byte[]? CommandValue { get; set; }
   }
   public class ServerCommandUtils
   {
      public static byte[] BuildProtocolHelloCommand(MozProtocolCapabilities capabilities)
      {
         return MozProtocol.BuildHello((ushort)ServerCommands.ProtocolHello, capabilities);
      }

      public static byte[] BuildDirectSessionCommand(ushort requestId, int port, byte[]? key, IPAddress? address = null)
      {
         byte[] ip = address?.GetAddressBytes() ?? Array.Empty<byte>();
         byte[] packet = new byte[key == null ? 8 : 10 + key.Length + ip.Length];
         BitConverter.GetBytes((ushort)ServerCommands.DirectSession).CopyTo(packet, 4);
         BitConverter.GetBytes(requestId).CopyTo(packet, 6);
         if (key != null)
         {
            BitConverter.GetBytes((ushort)port).CopyTo(packet, 8);
            key.CopyTo(packet, 10);
            ip.CopyTo(packet, 10 + key.Length);
         }
         return packet;
      }

      /// <summary>False when the packet is malformed; <paramref name="key"/> is null when the server refused.</summary>
      public static bool TryReadDirectSession(byte[] packet, out ushort requestId, out int port, out string? key, out IPAddress? address)
      {
         const int keyLength = 16;
         address = null;
         requestId = 0;
         port = 0;
         key = null;
         if (packet.Length < 8)
            return false;
         requestId = BitConverter.ToUInt16(packet, 6);
         if (packet.Length >= 10 + keyLength)
         {
            port = BitConverter.ToUInt16(packet, 8);
            key = Convert.ToBase64String(packet, 10, keyLength);
            if (packet.Length - 10 - keyLength is 4 or 16)
               address = new IPAddress(packet[(10 + keyLength)..]);
         }
         return true;
      }

      public static byte[] BuildServerStatusInformation(ServerStatusInformation ServerStatusInfo, int offset = 0)
      {
         int size = Marshal.SizeOf<ServerStatusInformation>();
         byte[] arr = new byte[size + offset];

         IntPtr ptr = IntPtr.Zero;
         try
         {
            ptr = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(ServerStatusInfo, ptr, false);
            Marshal.Copy(ptr, arr, offset, size);
         }
         finally
         {
            Marshal.FreeHGlobal(ptr);
         }
         return arr;
      }

      public static ServerStatusInformation ServerStatusInformationFromBytes(byte[] ByteData, int Offset)
      {
         ServerStatusInformation str = new ServerStatusInformation();
         int size = Marshal.SizeOf<ServerStatusInformation>();
         IntPtr ptr = IntPtr.Zero;
         try
         {
            ptr = Marshal.AllocHGlobal(size);

            Marshal.Copy(ByteData, Offset, ptr, size);

            str = Marshal.PtrToStructure<ServerStatusInformation>(ptr);
         }
         finally
         {
            Marshal.FreeHGlobal(ptr);
         }
         return str;
      }
   }
}
