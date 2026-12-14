using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;

namespace MozUtil
{
   internal class MozLiteNetReliableConnection : IMozConnection, IDisposable
   {
      private readonly int CopyBufferLength = 4094;
      private readonly NetworkStream tcpClientToClientStream;
      private int _closed;

      public MozLiteNetReliableConnection(ushort _ConnectionID, byte _ChannelID, TcpClient _Client, NetPeer peer,
         int MaxOutPackets)
      {
         BoundChannelID = _ChannelID;
         ConnectionID = _ConnectionID;
         TcpClientToClient = _Client;
         Peer = peer;
         tcpClientToClientStream = TcpClientToClient.GetStream();
         MaxOutboundPackets = MaxOutPackets;
      }

      private int MaxOutboundPackets { get; set; }
      public ushort ConnectionID { get; set; }
      public TcpClient TcpClientToClient { get; set; }
      public byte BoundChannelID { get; set; }
      /// <summary>The peer that carries this stream for its whole life; it is closed when the peer is lost.</summary>
      internal NetPeer Peer { get; }
      /// <summary>When it last moved data; it counts as active from the start.</summary>
      internal long LastActiveMs = Environment.TickCount64;
      /// <summary>It moves a lot of data at the moment (a download rather than a page request).</summary>
      internal bool IsHeavy(long now) => now < Volatile.Read(ref _heavyUntilMs);
      private long _heavyUntilMs, _windowStartMs, _windowBytes;

      /// <summary>Both directions call this without a lock; a lost update does not matter.</summary>
      internal void NoteTraffic(int bytes)
      {
         long now = Environment.TickCount64;
         LastActiveMs = now;
         if (now - _windowStartMs >= 1000)
            (_windowStartMs, _windowBytes) = (now, 0);
         _windowBytes += bytes;
         if (_windowBytes >= 128 * 1024)
            Volatile.Write(ref _heavyUntilMs, now + 2000);
      }

      public void Dispose()
      {
         Close();
      }

      public event EventHandler<ushort>? ConnectionClosed;
      public event EventHandler<MozPacket>? DataAvailable;

      public async Task StartConnectionAsync()
      {
         TcpClientToClient.NoDelay = true;
         var RentedArray = MozStatic.BufferByteArrayPool.Rent(CopyBufferLength + 2);
         MozPacket MPacket = new MozPacket { RawData = RentedArray };
         MPacket.ChannelID = BoundChannelID;
         BitConverter.GetBytes(ConnectionID).CopyTo(MPacket.RawData, 0);
         try
         {
            int i = 0;
            while ((i = await tcpClientToClientStream.ReadAsync(MPacket.RawData, 2, CopyBufferLength)) > 0)
               try
               {
                  MPacket.StartIndex = 0;
                  MPacket.Length = i + 2;
                  if (PeerLost)
                     break;
                  await WaitForSendRoomAsync();
                  DataAvailable?.Invoke(this, MPacket);
               }
               catch (Exception ex)
               {
                  Logger.Log(ex.StackTrace);
                  break;
               }
            //Console.WriteLine("Server is sending {0} bytes to a client Con ID {1}", i + 2, ConnectionID);
            //Logger.Log($"Server is sending {i + 2} bytes to a client Con ID {ConnectionID}");
         }
         catch (Exception ex)
         {
            Console.WriteLine(ex.Message);
            //Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
         }

         if (PeerLost)
            Abort();
         byte[] CloseConReqBuffer = new byte[4];
         BitConverter.GetBytes(ConnectionID).CopyTo(CloseConReqBuffer, 2);
         MPacket.Length = CloseConReqBuffer.Length;
         MPacket.RawData = CloseConReqBuffer;
         DataAvailable?.Invoke(this, MPacket);
         Close();
         try
         {
            MozStatic.BufferByteArrayPool.Return(RentedArray);
         }
         catch (Exception ex)
         {
            Logger.Log(ex.Message + Environment.NewLine + ex.StackTrace);
         }
      }

      /// <summary>
      /// Upload backpressure without holding a thread: this loop runs on the thread pool, and sleeping in it kept one pool
      /// thread per busy upload until nothing else (local writes, new connections) could run.
      /// </summary>
      private async Task WaitForSendRoomAsync()
      {
         while (Volatile.Read(ref _closed) == 0)
         {
            if (PeerLost ||
                Peer.GetPacketsCountInReliableQueue(BoundChannelID, true) <= MaxOutboundPackets)
               return;
            await Task.Delay(1);
         }
      }

      /// <summary>Data waiting for the local program before the tunnel has to wait for it.</summary>
      internal const int ToClientLimitBytes = 32 * 1024 * 1024;
      /// <summary>A local program that takes nothing at all for this long while its buffer is full loses its connection.</summary>
      internal static int ToClientStallMs = 5000;

      private readonly object _toClientLock = new object();
      private readonly Queue<ArraySegment<byte>> _toClient = new Queue<ArraySegment<byte>>();
      private long _toClientBytes;
      private long _toClientWritten;
      private bool _toClientPumping;

      /// <summary>
      /// Queues data from the server for the local program, in order, and returns at once. The protocol has no flow control
      /// per connection, so when more than <see cref="ToClientLimitBytes"/> are waiting the caller (LiteNet's receive thread)
      /// is held back, which slows the whole tunnel down to this reader. If the reader then takes nothing for
      /// <see cref="ToClientStallMs"/>, the connection is closed, so that it cannot hold the tunnel forever.
      /// </summary>
      public void QueueToClient(ArraySegment<byte> data)
      {
         NoteTraffic(data.Count);
         lock (_toClientLock)
         {
            long written = _toClientWritten;
            long stalledSince = Environment.TickCount64;
            while (_toClientBytes > ToClientLimitBytes && Volatile.Read(ref _closed) == 0)
            {
               Monitor.Wait(_toClientLock, 500);
               if (_toClientWritten != written)
               {
                  written = _toClientWritten;
                  stalledSince = Environment.TickCount64;
               }
               else if (Environment.TickCount64 - stalledSince > ToClientStallMs)
               {
                  break;
               }
            }
            if (Volatile.Read(ref _closed) != 0)
               return;
            if (_toClientBytes <= ToClientLimitBytes)
            {
               _toClient.Enqueue(data);
               _toClientBytes += data.Count;
               if (!_toClientPumping)
               {
                  _toClientPumping = true;
                  _ = Task.Run(PumpToClientAsync);
               }
               return;
            }
         }
         Logger.Log($"Connection {ConnectionID}: the local program has not read anything for {ToClientStallMs / 1000} s with {ToClientLimitBytes / 1024 / 1024} MiB waiting; closing it.");
         Close();
      }

      private async Task PumpToClientAsync()
      {
         while (true)
         {
            ArraySegment<byte> data;
            lock (_toClientLock)
            {
               if (_toClient.Count == 0 || Volatile.Read(ref _closed) != 0)
               {
                  _toClientPumping = false;
                  _toClient.Clear();
                  _toClientBytes = 0;
                  Monitor.PulseAll(_toClientLock);
                  if (!_closeWhenWritten)
                     return;
                  break;
               }
               data = _toClient.Dequeue();
            }
            try
            {
               await tcpClientToClientStream.WriteAsync(data);
            }
            catch (Exception)
            {
               Close();
               continue;
            }
            lock (_toClientLock)
            {
               _toClientBytes -= data.Count;
               _toClientWritten += data.Count;
               Monitor.PulseAll(_toClientLock);
            }
         }
         Close();
      }

      private bool _closeWhenWritten;

      /// <summary>The server ended the connection: everything it sent before still goes to the local program first.</summary>
      public void CloseAfterPendingData()
      {
         lock (_toClientLock)
         {
            _closeWhenWritten = true;
            if (_toClientPumping)
               return;
         }
         Close();
      }

      private bool PeerLost => Peer.ConnectionState != ConnectionState.Connected;

      /// <summary>
      /// Closes the local connection with a reset. An orderly close would look like the end of the data to a program that
      /// was never told how much to expect.
      /// </summary>
      public void Abort()
      {
         lock (_toClientLock)
            if (_closeWhenWritten)
               return; // the server had already sent everything; the local program still gets the rest
         try
         {
            if (Volatile.Read(ref _closed) == 0)
               TcpClientToClient.Client.Close(0); // TcpClient.Close would send an orderly end first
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

         lock (_toClientLock)
            Monitor.PulseAll(_toClientLock);
         try
         {
            ConnectionClosed?.Invoke(this, ConnectionID);
         }
         catch (Exception ex)
         {
            Logger.Log(ex.StackTrace + ex.Message);
         }
         try
         {
            TcpClientToClient.Close();
            tcpClientToClientStream.Close();
         }
         catch (Exception ex)
         {
            Logger.Log(ex.StackTrace + ex.Message);
         }
      }
   }
}
