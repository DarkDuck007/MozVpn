using System.Net.Sockets;
using System.Net;
using MozUtil;
using System.Buffers;
using LiteNetLib;

namespace DirtySocksASP
{
   public class LNConnection : IDisposable
   {
      int _closed;
      int MaxOutboundPackets { get; set; }
      int CopyBufferLength = 4094;
      public ushort ConnectionID { get; set; }
      /// <summary>The peer that carries this stream for its whole life; it is closed when the peer is lost.</summary>
      public NetPeer Peer { get; }
      public TcpClient TcpClientToServer { get; set; }
      public byte BoundChannelID { get; set; }
      NetworkStream tcpClientToServerStream;
      public event EventHandler<ushort>? ConnectionClosed;
      public event EventHandler<MozPacket>? DataAvailable;
      public LNConnection(ushort _ConnectionID, byte _ChannelID, TcpClient _Client, NetPeer peer, int MaxOutPackets)
      {
         BoundChannelID = _ChannelID;
         ConnectionID = _ConnectionID;
         TcpClientToServer = _Client;
         TcpClientToServer.NoDelay = true;
         Peer = peer;
         tcpClientToServerStream = TcpClientToServer.GetStream();
         MaxOutboundPackets = MaxOutPackets;
      }
      public async Task StartConnectionAsync()
      {

         var RentedArray = MozStatic.BufferByteArrayPool.Rent(CopyBufferLength + 2);
         MozPacket MPacket = new MozPacket() { RawData = RentedArray };
         MPacket.ChannelID = BoundChannelID;
         BitConverter.GetBytes(ConnectionID).CopyTo(MPacket.RawData, 0);
         try
         {
            int i = 0;
            while ((i = await tcpClientToServerStream.ReadAsync(MPacket.RawData, 2, CopyBufferLength)) > 0)
            {
               try
               {
                  //Console.WriteLine($"Server is sending {i} ({i+2}) bytes to a client Con ID {ConnectionID} channel {BoundChannelID}");
                  MPacket.StartIndex = 0; MPacket.Length = i + 2;
                  await WaitForSendRoomAsync().ConfigureAwait(false);
                  DataAvailable?.Invoke(this, MPacket);
               }
               catch (Exception)
               {
                  //Logger.Log(ex.StackTrace);
                  break;
               }
               //Logger.Log($"Server is sending {i + 2} bytes to a client Con ID {ConnectionID}");
            }
         }
         catch (Exception)
         {
            //Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
         }
         byte[] CloseConReqBuffer = new byte[4];
         BitConverter.GetBytes(ConnectionID).CopyTo(CloseConReqBuffer, 2);
         try
         {
            ArrayPool<byte>.Shared.Return(RentedArray);
         }
         catch (Exception ex)
         {
            Logger.Log(ex.Message);
         }
         MPacket.Length = CloseConReqBuffer.Length;
         MPacket.RawData = CloseConReqBuffer;
         DataAvailable?.Invoke(this, MPacket);
         this.Close();
      }
      /// <summary>Packets a stream may have waiting in its LiteNet reliable queue before its reader stops reading.</summary>
      internal const int SendQueueLimit = 100;

      /// <summary>
      /// Backpressure without holding a thread: this loop runs on the thread pool, and the old blocking wait
      /// (Thread.Sleep while the queue was full) held one pool thread per busy download. On a 2-core server eight
      /// parallel downloads starved the pool, so the Kestrel WebSocket writers of MPRoam stream routes could not run,
      /// no ACKs came back, and the queues never drained: 2-6 s stalls until the pool grew (and slow new connections
      /// on any transport, since connects and request writes wait for the same pool).
      /// </summary>
      private async ValueTask WaitForSendRoomAsync()
      {
         while (true)
         {
            if (Peer.ConnectionState != ConnectionState.Connected ||
                Peer.GetPacketsCountInReliableQueue(BoundChannelID, true) <= SendQueueLimit)
               return;
            await Task.Delay(2).ConfigureAwait(false);
         }
      }

      public async Task SendDataToServerAsync(ArraySegment<byte> Data) //Send data from client to server
      {
         try
         {
            //Console.WriteLine($"Server received {Data.Length} ({Data.Length + 2}) bytes from a client Con ID {ConnectionID} on channel {BoundChannelID}");
            await tcpClientToServerStream.WriteAsync(Data);
         }
         catch (Exception)
         {
            //Logger.Log(ex.Message + ex.StackTrace);
            this.Close();
         }
      }
      /// <summary>
      /// Closes the backend connection with a reset: data is missing, and an orderly close would look like a complete upload.
      /// </summary>
      public void Abort()
      {
         try
         {
            if (Volatile.Read(ref _closed) == 0)
               TcpClientToServer.Client.Close(0); // TcpClient.Close would send an orderly end first
         }
         catch (Exception)
         {
            // Already closed.
         }
         Close();
      }

      public void Close()
      {
         if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
         ConnectionClosed?.Invoke(this, ConnectionID);
         ConnectionClosed = null;
         DataAvailable = null;
         TcpClientToServer.Close();
         tcpClientToServerStream.Close();
      }
      public void Dispose()
      {
         this.Close();
      }
   }
}
