using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using MozUtil.NatUtils;
using MozUtil.Net;

namespace MozUtil.Clients.MPRoam
{
    /// <summary>What a session needs from one of its stream route connections, on either end.</summary>
    public interface IStreamRoute
    {
        int Id { get; }
        bool IsClosed { get; }
        /// <summary>Draining routes take no new data (rotation: the client is about to close it).</summary>
        bool IsDraining { get; }
        /// <summary>
        /// Whether this end may send data on it (see <see cref="MPRoamDirection"/>). Control frames are always fine, and so
        /// is data while no connection of the right direction is open (StreamRouteScheduler).
        /// </summary>
        bool SendsData { get; }
        int QueuedBytes { get; }
        /// <summary><see cref="Stopwatch"/> timestamp of the last frame received (the client pings every route each second).</summary>
        long LastReceiveTimestamp { get; }
        /// <summary>Queues a data frame. False when closed, draining, or past the hard cap.</summary>
        bool TrySendData(ReadOnlySpan<byte> liteNetPacket);
        bool TrySendControl(MPRoamControlKind kind, long value = 0);
        /// <summary>Delivery model of this connection: window, rate, RTT, stalls.</summary>
        StreamRouteProbe Probe { get; }
        void Close(string reason);
    }

    /// <summary>
    /// One stream route connection after its Hello/HelloAck: a writer thread that drains a bounded queue of encoded
    /// frames, coalescing them into one write (one WebSocket message), and a reader thread that hands received frames
    /// to the owner. Used by the client for every route and by the server for raw TCP routes.
    /// </summary>
    public sealed class StreamRouteConnection : IStreamRoute, IDisposable
    {
        public delegate void ControlHandler(StreamRouteConnection connection, MPRoamControlKind kind, long value);

        private readonly StreamRouteChannel _channel;
        private readonly byte _typeMask;
        private readonly StreamRoutePool.DataHandler _onData;
        private readonly ControlHandler? _onControl;
        private readonly Action<StreamRouteConnection, string> _onClosed;
        private readonly ConcurrentQueue<(byte[] Buffer, int Length)> _queue = new();
        private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
        private int _queuedBytes;
        private int _closed;
        private volatile bool _draining;
        private volatile bool _sendsData = true;

        public StreamRouteConnection(int id, string description, StreamRouteChannel channel, byte typeMask,
            StreamRoutePool.DataHandler onData, Action<StreamRouteConnection, string> onClosed, ControlHandler? onControl = null)
        {
            Id = id;
            Description = description;
            _channel = channel;
            _typeMask = typeMask;
            _onData = onData;
            _onClosed = onClosed;
            _onControl = onControl;
            long now = Stopwatch.GetTimestamp();
            OpenedTimestamp = now;
            LastReceiveTimestamp = now;
        }

        public int Id { get; }
        public string Description { get; }
        public System.Net.IPEndPoint? RemoteEndPoint => _channel.RemoteEndPoint;
        public long OpenedTimestamp { get; }
        public long LastReceiveTimestamp;
        /// <summary>Last data frame received (pings excluded): when a draining connection has gone quiet.</summary>
        public long LastDataTimestamp;
        long IStreamRoute.LastReceiveTimestamp => Volatile.Read(ref LastReceiveTimestamp);
        public long LastPingTimestamp;
        /// <summary>The first ping since something was last received; 0 when nothing is outstanding.</summary>
        public long FirstUnansweredPing;
        public StreamRouteProbe Probe { get; } = new();
        /// <summary>Smoothed ping RTT in milliseconds (0 until the first pong).</summary>
        public double RttMs;
        public bool IsDraining => _draining;
        public bool SendsData { get => _sendsData; set => _sendsData = value; }
        /// <summary>What it was opened for.</summary>
        public MPRoamDirection Direction { get; init; }
        /// <summary>Client pool: the server keeps to <see cref="Direction"/> too; until it says so, both ways are used.</summary>
        public bool DirectionConfirmed { get => _directionConfirmed; set => _directionConfirmed = value; }
        private volatile bool _directionConfirmed;
        /// <summary>The direction in force.</summary>
        public MPRoamDirection ActiveDirection => _directionConfirmed ? Direction : MPRoamDirection.Both;
        public long DrainStartedTimestamp { get; private set; }
        /// <summary>When this connection should be replaced (rotation); 0 = never.</summary>
        public long ReplaceAtTimestamp { get; set; }
        /// <summary>Bytes the receiver of the data frames has not processed yet.</summary>
        public Func<int>? InboundBacklog { get; init; }
        public bool IsClosed => Volatile.Read(ref _closed) != 0;
        public int QueuedBytes => Volatile.Read(ref _queuedBytes);
        public long BytesSent;
        public long BytesReceived;
        /// <summary>LiteNet payload carried as data frames, both directions (pings and other control frames excluded).</summary>
        public long DataBytes;
        /// <summary>Client pool: data rate window for the too-slow check.</summary>
        public StreamRouteRate DataRate { get; } = new();
        /// <summary>Client pool: index of the route type (endpoint) this connection was dialled with; -1 = unknown.</summary>
        public int RouteIndex { get; set; } = -1;
        /// <summary>Client pool: the interface it was dialled through; null = wherever the system routed it. Set before Start.</summary>
        public NetworkPath? Path { get; init; }
        /// <summary>The socket is bound to <see cref="Path"/> (labels name the interface then).</summary>
        public bool ShowPath { get; init; }
        public string PathKey => Path?.Key ?? string.Empty;
        /// <summary>Client pool: since when the interface is no longer one this connection should use (0 = it is fine).</summary>
        public long MisplacedSinceTimestamp { get; set; }
        private NetworkPathTraffic.Counter? _traffic;
        /// <summary>Client pool: why it was taken out of service (closed with this reason once drained); null = rotation.</summary>
        public string? RetireReason { get; set; }
        public string CloseReason { get; private set; } = string.Empty;

        public void Start()
        {
            if (Path != null)
            {
                _traffic = NetworkPathTraffic.For(Path.Name);
                _traffic.SocketOpened();
            }
            StartThread($"MPRoam conn {Id} writer", WriteLoop);
            StartThread($"MPRoam conn {Id} reader", () =>
            {
                // A reader that dies must take the connection with it: a half-dead route keeps getting data that
                // never arrives (found when a handler threw on the server).
                try { ReadLoop(); }
                finally { Close("reader stopped"); }
            });
        }

        private static void StartThread(string name, Action loop)
        {
            var thread = new Thread(() =>
            {
                try { loop(); }
                catch (Exception ex) { Logger.Log($"[MPRoam] {name} stopped: {ex.Message}"); }
            }, 256 * 1024)
            {
                IsBackground = true,
                Name = name
            };
            thread.Start();
        }

        /// <summary>Queues a LiteNet packet as a data frame. False when the connection is closed, draining or its queue is full.</summary>
        public bool TrySendData(ReadOnlySpan<byte> liteNetPacket)
        {
            if (_draining)
                return false;
            Span<byte> header = stackalloc byte[MPRoamProtocol.DataHeaderLength];
            MPRoamProtocol.WriteDataHeader(header, _typeMask);
            if (!TryEnqueue(header, liteNetPacket, MPRoamProtocol.ConnectionQueueLimitBytes))
                return false;
            Interlocked.Add(ref DataBytes, liteNetPacket.Length);
            return true;
        }

        /// <summary>Control frames ignore the drain flag and get extra queue room so data cannot starve them.</summary>
        public bool TrySendControl(MPRoamControlKind kind, long value = 0)
        {
            // Before it is queued: the answer can be here before this thread goes on.
            if (kind == MPRoamControlKind.Ping)
                Interlocked.CompareExchange(ref FirstUnansweredPing, Stopwatch.GetTimestamp(), 0);
            Span<byte> frame = stackalloc byte[16];
            int length = MPRoamProtocol.WriteControl(frame, _typeMask, kind, value);
            if (!TryEnqueue(frame.Slice(0, length), ReadOnlySpan<byte>.Empty, MPRoamProtocol.ConnectionQueueLimitBytes + 4096))
                return false;
            if (kind == MPRoamControlKind.Ping)
                Probe.OnPingSent(value);
            return true;
        }

        private bool TryEnqueue(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> body, int limit)
        {
            if (IsClosed)
                return false;
            int encodedLength = StreamRouteChannel.MaxFrameOverhead + prefix.Length + body.Length;
            if (Volatile.Read(ref _queuedBytes) + encodedLength > limit)
                return false;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(encodedLength);
            StreamRouteChannel.EncodeFrame(prefix, body, buffer);
            if (body.Length > 0)
                Probe.OnDataQueued(encodedLength);
            Interlocked.Add(ref _queuedBytes, encodedLength);
            _queue.Enqueue((buffer, encodedLength));
            _signal.Release();
            return true;
        }

        /// <summary>Client side of rotation: tell the server to stop scheduling here, then take no new data.</summary>
        public void BeginDrain()
        {
            if (_draining)
                return;
            TrySendControl(MPRoamControlKind.Drain);
            DrainStartedTimestamp = Stopwatch.GetTimestamp();
            _draining = true;
        }

        private void WriteLoop()
        {
            int reserve = StreamRouteChannel.BatchHeaderReserve;
            byte[] batch = new byte[reserve + StreamRouteChannel.MaxBatchBytes];
            while (!IsClosed)
            {
                _signal.Wait(); // Close signals too

                int used = 0;
                while (_queue.TryPeek(out var item))
                {
                    if (used > 0 && used + item.Length > StreamRouteChannel.MaxBatchBytes)
                        break;
                    _queue.TryDequeue(out item);
                    // The semaphore counts frames; the first one was taken by Wait above.
                    if (used > 0)
                        _signal.Wait(0);
                    Buffer.BlockCopy(item.Buffer, 0, batch, reserve + used, item.Length);
                    used += item.Length;
                    Interlocked.Add(ref _queuedBytes, -item.Length);
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }

                if (used == 0)
                    continue;
                try
                {
                    _channel.WriteBatch(batch, reserve, used);
                    Interlocked.Add(ref BytesSent, used);
                    _traffic?.AddTx(used);
                }
                catch (Exception ex)
                {
                    Close($"write failed: {ex.Message}");
                    break;
                }
            }

            while (_queue.TryDequeue(out var left))
                ArrayPool<byte>.Shared.Return(left.Buffer);
        }

        private void ReadLoop()
        {
            byte[] frame = new byte[MPRoamProtocol.MaxFrameLength];
            while (!IsClosed)
            {
                int length;
                try
                {
                    length = _channel.ReadFrame(frame);
                }
                catch (Exception ex)
                {
                    Close($"read failed: {ex.Message}");
                    break;
                }
                if (length < 0)
                {
                    Close("closed by the peer");
                    break;
                }

                Volatile.Write(ref LastReceiveTimestamp, Stopwatch.GetTimestamp());
                Volatile.Write(ref FirstUnansweredPing, 0);
                Interlocked.Add(ref BytesReceived, length);
                _traffic?.AddRx(length);
                ReadOnlySpan<byte> span = frame.AsSpan(0, length);

                if (MPRoamProtocol.IsData(span, _typeMask))
                {
                    Volatile.Write(ref LastDataTimestamp, LastReceiveTimestamp);
                    Interlocked.Add(ref DataBytes, length - MPRoamProtocol.DataHeaderLength);
                    _onData(span.Slice(MPRoamProtocol.DataHeaderLength));
                    // This thread is the connection's own, so it may wait.
                    while (InboundBacklog != null && InboundBacklog() > MPRoamProtocol.InboundBacklogLimitBytes && !IsClosed)
                    {
                        Thread.Sleep(1);
                        Volatile.Write(ref LastReceiveTimestamp, Stopwatch.GetTimestamp()); // paused by us, not silent
                        Volatile.Write(ref FirstUnansweredPing, 0);
                    }
                    continue;
                }

                if (MPRoamProtocol.TryReadControl(span, _typeMask, out MPRoamControlKind kind, out long value))
                {
                    switch (kind)
                    {
                        case MPRoamControlKind.Ping:
                            TrySendControl(MPRoamControlKind.Pong, value);
                            break;
                        case MPRoamControlKind.Pong:
                            double sample = Probe.OnPong(value, Stopwatch.GetTimestamp());
                            if (sample >= 0)
                                RttMs = RttMs <= 0 ? sample : RttMs * 0.875 + sample * 0.125;
                            StreamRouteProbe.MaybeProbe(this);
                            break;
                        case MPRoamControlKind.Drain:
                            // The peer is rotating this connection away: stop scheduling on it.
                            _draining = true;
                            break;
                    }
                    _onControl?.Invoke(this, kind, value);
                }
            }
        }

        public void Close(string reason) => Close(reason, abort: false);

        /// <param name="abort">It has stopped working: nothing it still holds may arrive later.</param>
        public void Close(string reason, bool abort)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
                return;
            Probe.IsClosed = true;
            CloseReason = reason;
            _traffic?.SocketClosed();
            try { if (abort) _channel.Abort(); else _channel.Dispose(); } catch { }
            try { _signal.Release(); } catch { }
            _onClosed(this, reason);
        }

        public void Dispose() => Close("disposed");
    }
}
