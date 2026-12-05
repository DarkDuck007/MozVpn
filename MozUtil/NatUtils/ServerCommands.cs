using MozUtil.Types;
using System.Runtime.InteropServices;
using System;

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
