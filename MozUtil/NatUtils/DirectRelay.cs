using System;
using System.Buffers;
using System.Collections.Generic;
using LiteNetLib;

namespace MozUtil.NatUtils
{
    /// <summary>
    /// Carries the LiteNet packets of a direct UDP connection over the roam session once the direct way has stopped working.
    /// The connection itself does not notice, so its streams go on. Used by both ends. The packets travel as unreliable
    /// messages, in pieces where they do not fit: 00 00, port of the direct session (2), packet number (2), piece number in
    /// the upper and number of pieces in the lower half of a byte, data. A message without data only says "use this way now".
    /// </summary>
    public sealed class DirectRelay
    {
        private const int HeaderLength = 7;
        private const int MaxPieces = 15;
        /// <summary>Incomplete packets remembered; pieces of one packet are sent together, so few are ever waiting.</summary>
        private const int MaxIncomplete = 256;
        /// <summary>Packet numbers repeat after 65536 packets; an old piece must never end up in a new packet.</summary>
        private const int PieceLifetimeMs = 1000;

        private readonly int _port;
        private readonly Func<NetPeer?> _carrier;
        private readonly Action<byte[], int, int> _deliver;
        private readonly Dictionary<ushort, (byte[]?[] Parts, long Since)> _incomplete = new Dictionary<ushort, (byte[]?[], long)>();
        private readonly Queue<ushort> _order = new Queue<ushort>();
        private int _lastNumber;

        /// <param name="carrier">The roam session's peer; null while it is lost.</param>
        /// <param name="deliver">Given every complete packet (data, start, length); valid only during the call.</param>
        public DirectRelay(int port, Func<NetPeer?> carrier, Action<byte[], int, int> deliver)
        {
            _port = port;
            _carrier = carrier;
            _deliver = deliver;
        }

        /// <summary>Told the bytes of every message sent.</summary>
        public Action<int>? Sent { get; set; }

        public static bool TryReadPort(byte[] message, out int port)
        {
            port = message.Length >= HeaderLength && message[0] == 0 && message[1] == 0 ? BitConverter.ToUInt16(message, 2) : 0;
            return port != 0;
        }

        /// <summary>For <see cref="NetManager.SendOverride"/>.</summary>
        public bool Send(byte[] data, int start, int length)
        {
            NetPeer? peer = _carrier();
            if (peer == null || peer.ConnectionState != ConnectionState.Connected)
                return false;
            int room = peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable) - HeaderLength;
            int pieces = Math.Max(1, (length + room - 1) / room);
            if (pieces > MaxPieces)
                return true; // LiteNet looking for a larger MTU: it must not find one here
            ushort number = (ushort)System.Threading.Interlocked.Increment(ref _lastNumber);
            byte[] message = ArrayPool<byte>.Shared.Rent(HeaderLength + room);
            try
            {
                message[0] = message[1] = 0;
                BitConverter.TryWriteBytes(message.AsSpan(2), (ushort)_port);
                BitConverter.TryWriteBytes(message.AsSpan(4), number);
                for (int i = 0; i < pieces; i++)
                {
                    int size = Math.Min(room, length - i * room);
                    message[6] = (byte)(i << 4 | pieces);
                    Buffer.BlockCopy(data, start + i * room, message, HeaderLength, size);
                    peer.Send(message, 0, HeaderLength + size, DeliveryMethod.Unreliable);
                    Sent?.Invoke(HeaderLength + size);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(message);
            }
            return true;
        }

        public void SendEmpty() => Send(Array.Empty<byte>(), 0, 0);

        public void Receive(byte[] message)
        {
            int index = message[6] >> 4, pieces = message[6] & 15;
            if (message.Length == HeaderLength || index >= pieces)
                return;
            if (pieces == 1)
            {
                _deliver(message, HeaderLength, message.Length - HeaderLength);
                return;
            }
            ushort number = BitConverter.ToUInt16(message, 4);
            long now = Environment.TickCount64;
            byte[]?[] parts;
            lock (_incomplete)
            {
                bool known = _incomplete.TryGetValue(number, out var waiting);
                parts = waiting.Parts;
                if (!known || parts.Length != pieces || now - waiting.Since > PieceLifetimeMs)
                {
                    if (!known)
                        _order.Enqueue(number);
                    parts = new byte[]?[pieces];
                    _incomplete[number] = (parts, now);
                    while (_order.Count > MaxIncomplete)
                        _incomplete.Remove(_order.Dequeue());
                }
                parts[index] = message;
                if (Array.IndexOf(parts, null) >= 0)
                    return;
                _incomplete.Remove(number); // its entry in _order goes when its turn comes
            }
            int total = 0;
            foreach (byte[]? part in parts)
                total += part!.Length - HeaderLength;
            byte[] packet = ArrayPool<byte>.Shared.Rent(total);
            int at = 0;
            foreach (byte[]? part in parts)
            {
                Buffer.BlockCopy(part!, HeaderLength, packet, at, part!.Length - HeaderLength);
                at += part.Length - HeaderLength;
            }
            _deliver(packet, 0, total);
            ArrayPool<byte>.Shared.Return(packet);
        }
    }
}
