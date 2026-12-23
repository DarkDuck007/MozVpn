using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MozUtil.NatUtils;
using MozUtil.Net;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>
    /// The wire side of one stream route connection: a TCP socket, optionally TLS, optionally a WebSocket, and the
    /// frame encoding for it. Only blocking calls are used (dedicated threads): on Unix one async operation leaves a
    /// socket non-blocking for good, and its synchronous calls are then emulated per call.
    /// Reading and writing are independent, so a later half-duplex variant (separate upload and download HTTP
    /// requests) can implement the same two halves over two sockets.
    /// </summary>
    public abstract class StreamRouteChannel : IDisposable
    {
        private readonly Socket _socket;
        private readonly byte[] _readBuffer = new byte[64 * 1024];
        private int _readStart;
        private int _readEnd;
        private int _disposed;

        protected StreamRouteChannel(Socket socket, Stream stream)
        {
            _socket = socket;
            Stream = stream;
            try { RemoteEndPoint = socket.RemoteEndPoint as IPEndPoint; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }

        /// <summary>The address it is connected to, also after it closed.</summary>
        public IPEndPoint? RemoteEndPoint { get; }

        protected Stream Stream { get; }

        /// <summary>Bytes <see cref="EncodeFrame"/> adds to a frame (the length prefix).</summary>
        public const int MaxFrameOverhead = MPRoamProtocol.TcpLengthPrefix;

        /// <summary>Room a batch buffer must leave in front of its first frame for <see cref="WriteBatch"/>'s own header.</summary>
        public const int BatchHeaderReserve = 14;

        /// <summary>Largest batch payload: one WebSocket message, or one write on raw TCP.</summary>
        public const int MaxBatchBytes = 64 * 1024;

        /// <summary>
        /// Encodes the frame <c>prefix + body</c> as <c>[length u16 BE][frame]</c>, the framing every stream route uses
        /// (raw TCP writes these back to back; a WebSocket message carries one or more of them).
        /// </summary>
        public static int EncodeFrame(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> body, Span<byte> destination)
        {
            int length = prefix.Length + body.Length;
            BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)length);
            prefix.CopyTo(destination.Slice(2));
            body.CopyTo(destination.Slice(2 + prefix.Length));
            return 2 + length;
        }

        /// <summary>Reads the next frame into <paramref name="buffer"/>. Returns its length, or -1 when the connection ended.</summary>
        public abstract int ReadFrame(byte[] buffer);

        /// <summary>
        /// Writes encoded frames <c>buffer[offset..offset+length]</c> in one go. <paramref name="offset"/> must be at least
        /// <see cref="BatchHeaderReserve"/>: a WebSocket channel writes its message header in front of the frames.
        /// </summary>
        public virtual void WriteBatch(byte[] buffer, int offset, int length) => Stream.Write(buffer, offset, length);

        /// <summary>Encodes and writes a single frame (handshake frames).</summary>
        public void WriteFrame(ReadOnlySpan<byte> frame)
        {
            byte[] buffer = new byte[BatchHeaderReserve + MaxFrameOverhead + frame.Length];
            int length = EncodeFrame(frame, ReadOnlySpan<byte>.Empty, buffer.AsSpan(BatchHeaderReserve));
            WriteBatch(buffer, BatchHeaderReserve, length);
        }

        /// <summary>Server side of a raw TCP stream route (same framing as the client's).</summary>
        public static StreamRouteChannel ForAcceptedTcp(Socket socket)
        {
            MPRoamProtocol.ConfigureStreamSocket(socket);
            return new LengthPrefixedChannel(socket, new NetworkStream(socket, ownsSocket: true));
        }

        /// <summary>Reads one <c>[length][frame]</c> from <paramref name="source"/> at <paramref name="position"/>; -1 if incomplete.</summary>
        public static int ParseFrame(ReadOnlySpan<byte> source, ref int position, out ReadOnlySpan<byte> frame)
        {
            frame = default;
            if (source.Length - position < 2)
                return -1;
            int length = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(position));
            if (source.Length - position - 2 < length)
                return -1;
            frame = source.Slice(position + 2, length);
            position += 2 + length;
            return length;
        }

        public void SetHandshakeTimeout(int timeoutMs)
        {
            _socket.ReceiveTimeout = timeoutMs;
            _socket.SendTimeout = timeoutMs;
        }

        /// <summary>After the handshake reads block indefinitely (the owner closes dead connections, which unblocks them).</summary>
        public void ClearReadTimeout() => _socket.ReceiveTimeout = 0;

        /// <param name="timeoutMs">Read/write timeout for the TLS, WebSocket and Hello handshakes.</param>
        /// <param name="connectTimeoutMs">TCP connect timeout (0 = <paramref name="timeoutMs"/>).</param>
        /// <param name="bindTo">Interface to dial through; null = the system's routing.</param>
        public static StreamRouteChannel Open(MPRoamEndpoint endpoint, int timeoutMs, int connectTimeoutMs = 0, NetworkPath? bindTo = null)
        {
            IPAddress[] addresses = IPAddress.TryParse(endpoint.ConnectHost, out IPAddress? literal)
                ? new[] { literal }
                : (bindTo != null && NetworkPathPlatform.Current is { } platform
                    ? HostResolver.Resolve(endpoint.ConnectHost, () => platform.ResolveHost(endpoint.ConnectHost, bindTo), bindTo.Name)
                    : HostResolver.Resolve(endpoint.ConnectHost));
            if (bindTo != null)
                addresses = addresses.Where(a => IPAddress.IsLoopback(a) || bindTo.CanReach(a.AddressFamily)).ToArray();
            IPAddress? address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            if (address == null)
                throw new IOException(bindTo == null ? $"Could not resolve {endpoint.ConnectHost}." : $"{endpoint.ConnectHost} has no address reachable through {bindTo.Name}.");

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                MPRoamProtocol.ConfigureStreamSocket(socket);
                if (bindTo != null && !IPAddress.IsLoopback(address))
                    NetworkPathBinder.Bind(socket, bindTo);
                ConnectWithTimeout(socket, new IPEndPoint(address, endpoint.Port), connectTimeoutMs > 0 ? connectTimeoutMs : timeoutMs);
                socket.ReceiveTimeout = timeoutMs;
                socket.SendTimeout = timeoutMs;

                Stream stream = new NetworkStream(socket, ownsSocket: true);
                if (endpoint.Tls)
                {
                    var ssl = new SslStream(stream, false,
                        endpoint.AllowInsecureTls ? (_, _, _, _) => true : null);
                    ssl.AuthenticateAsClient(string.IsNullOrEmpty(endpoint.Sni) ? endpoint.ConnectHost : endpoint.Sni);
                    stream = ssl;
                }

                StreamRouteChannel channel = endpoint.Kind == MPRoamRouteKind.WebSocket
                    ? new WebSocketChannel(socket, stream)
                    : new LengthPrefixedChannel(socket, stream);
                if (channel is WebSocketChannel ws)
                    ws.Upgrade(endpoint);

                // The read timeout stays until the HelloAck is in; the owner then calls ClearReadTimeout (a read timeout
                // on an SslStream would corrupt it, and dead connections are found by pings instead).
                return channel;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private static void ConnectWithTimeout(Socket socket, IPEndPoint target, int timeoutMs)
        {
            // Non-blocking connect + poll keeps the socket out of the async engine (see the class remarks).
            socket.Blocking = false;
            try
            {
                socket.Connect(target);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
            {
                if (!socket.Poll(timeoutMs * 1000, SelectMode.SelectWrite))
                    throw new IOException($"Connecting to {target} timed out.");
                int error = (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
                if (error != 0)
                    throw new SocketException(error);
            }
            socket.Blocking = true;
        }

        /// <summary>Reads exactly <paramref name="count"/> bytes; false at end of stream.</summary>
        protected bool ReadExactly(Span<byte> destination)
        {
            int filled = 0;
            while (filled < destination.Length)
            {
                if (_readStart == _readEnd)
                {
                    _readStart = 0;
                    _readEnd = Stream.Read(_readBuffer, 0, _readBuffer.Length);
                    if (_readEnd <= 0)
                    {
                        _readEnd = 0;
                        return false;
                    }
                }
                int n = Math.Min(destination.Length - filled, _readEnd - _readStart);
                _readBuffer.AsSpan(_readStart, n).CopyTo(destination.Slice(filled));
                _readStart += n;
                filled += n;
            }
            return true;
        }

        /// <summary>Reads one CRLF-terminated line of an HTTP header (ASCII).</summary>
        protected string? ReadHeaderLine(int maxLength = 8192)
        {
            var sb = new StringBuilder();
            Span<byte> one = stackalloc byte[1];
            while (sb.Length < maxLength)
            {
                if (!ReadExactly(one))
                    return null;
                if (one[0] == (byte)'\n')
                    return sb.ToString().TrimEnd('\r');
                sb.Append((char)one[0]);
            }
            throw new IOException("HTTP header line too long.");
        }

        /// <summary>
        /// Closes a connection that has stopped working, with a reset. An orderly close would leave what it still holds to the
        /// system, which goes on resending it: a server got the mode of seconds ago that way and changed its route class.
        /// </summary>
        public void Abort()
        {
            if (System.Threading.Volatile.Read(ref _disposed) == 0)
                try { _socket.Close(0); } catch { }
            Dispose();
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { Stream.Dispose(); } catch { }
            try { _socket.Dispose(); } catch { }
        }

        private sealed class LengthPrefixedChannel : StreamRouteChannel
        {
            public LengthPrefixedChannel(Socket socket, Stream stream) : base(socket, stream) { }

            public override int ReadFrame(byte[] buffer)
            {
                Span<byte> header = stackalloc byte[2];
                if (!ReadExactly(header))
                    return -1;
                int length = BinaryPrimitives.ReadUInt16BigEndian(header);
                if (length > buffer.Length)
                    throw new IOException($"Stream route frame of {length} bytes exceeds the buffer.");
                return ReadExactly(buffer.AsSpan(0, length)) ? length : -1;
            }
        }

        /// <summary>
        /// Minimal RFC 6455 client: binary messages only, client frames masked, server pings are ignored (Kestrel's
        /// keep-alive sends unsolicited pongs, which need no answer). The upgrade request is written by hand so that the
        /// dialled address, Host header and SNI can all differ (CDN fronting).
        /// </summary>
        private sealed class WebSocketChannel : StreamRouteChannel
        {
            private const string AcceptGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

            public WebSocketChannel(Socket socket, Stream stream) : base(socket, stream) { }

            private readonly byte[] _message = new byte[MaxBatchBytes + 1024];
            private int _messageLength;
            private int _messagePosition;

            public void Upgrade(MPRoamEndpoint endpoint)
            {
                byte[] keyBytes = new byte[16];
                RandomNumberGenerator.Fill(keyBytes);
                string key = Convert.ToBase64String(keyBytes);
                string request =
                    $"GET {endpoint.Path} HTTP/1.1\r\n" +
                    $"Host: {endpoint.HostHeader}\r\n" +
                    "User-Agent: Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Key: {key}\r\n" +
                    "Sec-WebSocket-Version: 13\r\n" +
                    "\r\n";
                byte[] requestBytes = Encoding.ASCII.GetBytes(request);
                Stream.Write(requestBytes, 0, requestBytes.Length);
                Stream.Flush();

                string? status = ReadHeaderLine();
                if (status == null || !status.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
                    throw new IOException($"WebSocket upgrade refused: {status ?? "connection closed"}.");

                string expectedAccept;
                using (var sha1 = SHA1.Create())
                    expectedAccept = Convert.ToBase64String(sha1.ComputeHash(Encoding.ASCII.GetBytes(key + AcceptGuid)));
                bool acceptOk = false;
                string? line;
                while (!string.IsNullOrEmpty(line = ReadHeaderLine()))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0 && line[..colon].Trim().Equals("Sec-WebSocket-Accept", StringComparison.OrdinalIgnoreCase))
                        acceptOk = line[(colon + 1)..].Trim() == expectedAccept;
                }
                if (line == null)
                    throw new IOException("Connection closed during the WebSocket upgrade.");
                if (!acceptOk)
                    throw new IOException("WebSocket upgrade answered with a wrong Sec-WebSocket-Accept.");
            }

            /// <summary>The whole batch becomes one masked binary message: one header, one TLS record per 16 KiB.</summary>
            public override void WriteBatch(byte[] buffer, int offset, int length)
            {
                int headerLength = length < 126 ? 6 : length <= ushort.MaxValue ? 8 : 14;
                int pos = offset - headerLength;
                if (pos < 0)
                    throw new ArgumentException("No room for the WebSocket header in front of the batch.");
                buffer[pos] = 0x82; // FIN + binary
                if (length < 126)
                {
                    buffer[pos + 1] = (byte)(0x80 | length);
                }
                else if (length <= ushort.MaxValue)
                {
                    buffer[pos + 1] = 0x80 | 126;
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(pos + 2), (ushort)length);
                }
                else
                {
                    buffer[pos + 1] = 0x80 | 127;
                    BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(pos + 2), (ulong)length);
                }
                uint mask = (uint)Random.Shared.Next() | ((uint)Random.Shared.Next(2) << 31);
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset - 4), mask);
                ApplyMask(buffer.AsSpan(offset, length), mask);
                Stream.Write(buffer, pos, headerLength + length);
            }

            public override int ReadFrame(byte[] buffer)
            {
                while (true)
                {
                    int position = _messagePosition;
                    int length = ParseFrame(_message.AsSpan(0, _messageLength), ref position, out ReadOnlySpan<byte> frame);
                    if (length >= 0)
                    {
                        if (length > buffer.Length)
                            throw new IOException($"Stream route frame of {length} bytes exceeds the buffer.");
                        frame.CopyTo(buffer);
                        _messagePosition = position;
                        return length;
                    }
                    if (_messagePosition != _messageLength)
                        throw new IOException("WebSocket message ended inside a frame.");
                    _messagePosition = 0;
                    _messageLength = ReadMessage(_message);
                    if (_messageLength < 0)
                    {
                        _messageLength = 0;
                        return -1;
                    }
                }
            }

            private int ReadMessage(byte[] buffer)
            {
                int assembled = 0;
                Span<byte> header = stackalloc byte[8];
                while (true)
                {
                    if (!ReadExactly(header.Slice(0, 2)))
                        return -1;
                    bool fin = (header[0] & 0x80) != 0;
                    int opcode = header[0] & 0x0F;
                    bool masked = (header[1] & 0x80) != 0;
                    long length = header[1] & 0x7F;
                    if (length == 126)
                    {
                        if (!ReadExactly(header.Slice(0, 2))) return -1;
                        length = BinaryPrimitives.ReadUInt16BigEndian(header);
                    }
                    else if (length == 127)
                    {
                        if (!ReadExactly(header.Slice(0, 8))) return -1;
                        length = (long)BinaryPrimitives.ReadUInt64BigEndian(header);
                    }
                    uint mask = 0;
                    if (masked)
                    {
                        if (!ReadExactly(header.Slice(0, 4))) return -1;
                        mask = BinaryPrimitives.ReadUInt32LittleEndian(header);
                    }

                    if (opcode == 0x8)
                        return -1;
                    bool isData = opcode is 0x0 or 0x2;
                    if (isData)
                    {
                        if (assembled + length > buffer.Length)
                            throw new IOException($"WebSocket message of {assembled + length}+ bytes exceeds the buffer.");
                        Span<byte> target = buffer.AsSpan(assembled, (int)length);
                        if (!ReadExactly(target)) return -1;
                        if (masked) ApplyMask(target, mask);
                        assembled += (int)length;
                        if (fin)
                            return assembled;
                    }
                    else
                    {
                        // Ping, pong, text: skip the payload.
                        if (length > 64 * 1024) throw new IOException("Oversized WebSocket control frame.");
                        byte[] skip = new byte[length];
                        if (!ReadExactly(skip)) return -1;
                    }
                }
            }

            private static void ApplyMask(Span<byte> data, uint mask)
            {
                if (mask == 0)
                    return;
                ulong wide = mask | ((ulong)mask << 32);
                int words = data.Length / 8;
                Span<ulong> asWords = MemoryMarshal.Cast<byte, ulong>(data.Slice(0, words * 8));
                if (!BitConverter.IsLittleEndian)
                    wide = BinaryPrimitives.ReverseEndianness(wide);
                for (int i = 0; i < asWords.Length; i++)
                    asWords[i] ^= wide;
                Span<byte> maskBytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(maskBytes, mask);
                for (int i = words * 8; i < data.Length; i++)
                    data[i] ^= maskBytes[i & 3];
            }
        }
    }
}
