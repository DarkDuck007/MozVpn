using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace MozUtil.NatUtils
{
    public enum MPRoamRouteKind : byte
    {
        Tcp,
        WebSocket
    }

    /// <summary>Which route class carries a session's data.</summary>
    public enum MPRoamRouteClass : byte
    {
        Udp = 0,
        Stream = 1
    }

    public enum MPRoamControlKind : byte
    {
        Mode = 1,
        Ping = 2,
        Pong = 3,
        Drain = 4
    }

    /// <summary>
    /// One place a stream route connection can be opened to. The dialled address, the TLS SNI and the HTTP Host header
    /// are independent so that a WebSocket endpoint can be reached through any CDN edge IP or front domain.
    /// </summary>
    public sealed class MPRoamEndpoint
    {
        public MPRoamRouteKind Kind { get; init; }
        public bool Tls { get; init; }
        /// <summary>Host name or IP address that is dialled.</summary>
        public string ConnectHost { get; init; } = string.Empty;
        public int Port { get; init; }
        /// <summary>WebSocket only: the HTTP Host header.</summary>
        public string HostHeader { get; init; } = string.Empty;
        /// <summary>TLS only: the server name sent in the ClientHello (and checked against the certificate).</summary>
        public string Sni { get; init; } = string.Empty;
        /// <summary>WebSocket only: the request path (with query).</summary>
        public string Path { get; init; } = "/mproam";
        /// <summary>TLS only: accept any certificate (self-signed test servers, IP-only edges).</summary>
        public bool AllowInsecureTls { get; init; }

        public override string ToString()
        {
            if (Kind == MPRoamRouteKind.Tcp)
                return $"tcp://{ConnectHost}:{Port}";
            string scheme = Tls ? "wss" : "ws";
            string host = HostHeader != ConnectHost ? $" (Host {HostHeader})" : string.Empty;
            string sni = Tls && Sni != HostHeader ? $" (SNI {Sni})" : string.Empty;
            return $"{scheme}://{ConnectHost}:{Port}{Path}{host}{sni}";
        }

        /// <summary>
        /// Parses a route spec from the server line:
        /// <list type="bullet">
        /// <item><c>tcp=6890</c> or <c>tcp=host:6890</c> (host defaults to <paramref name="defaultHost"/>)</item>
        /// <item><c>ws=ws://host[:port]/path</c> or <c>ws=wss://...</c>, optionally followed by
        /// <c>@host=&lt;Host header&gt;</c>, <c>@sni=&lt;SNI&gt;</c> and <c>@insecure</c></item>
        /// <item><c>ws=/path</c>: WebSocket on the server's own host and HTTP port</item>
        /// </list>
        /// </summary>
        public static bool TryParse(string spec, string defaultHost, int defaultHttpPort, bool defaultTls, out MPRoamEndpoint endpoint)
        {
            endpoint = null!;
            if (string.IsNullOrWhiteSpace(spec))
                return false;

            int eq = spec.IndexOf('=');
            if (eq <= 0)
                return false;
            string key = spec[..eq].Trim().ToLowerInvariant();
            string value = spec[(eq + 1)..].Trim();

            if (key == "tcp")
            {
                string host = defaultHost;
                string portText = value;
                int colon = value.LastIndexOf(':');
                if (colon > 0)
                {
                    host = value[..colon].Trim('[', ']');
                    portText = value[(colon + 1)..];
                }
                if (!int.TryParse(portText, out int port) || port is <= 0 or > 65535 || string.IsNullOrWhiteSpace(host))
                    return false;
                endpoint = new MPRoamEndpoint { Kind = MPRoamRouteKind.Tcp, ConnectHost = host, Port = port };
                return true;
            }

            if (key != "ws")
                return false;

            string? hostOverride = null, sniOverride = null;
            bool insecure = false;
            string[] parts = value.Split('@');
            string url = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string opt = parts[i];
                if (opt.StartsWith("host=", StringComparison.OrdinalIgnoreCase)) hostOverride = opt[5..];
                else if (opt.StartsWith("sni=", StringComparison.OrdinalIgnoreCase)) sniOverride = opt[4..];
                else if (opt.Equals("insecure", StringComparison.OrdinalIgnoreCase)) insecure = true;
            }

            if (url.StartsWith("/", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(defaultHost))
                    return false;
                endpoint = new MPRoamEndpoint
                {
                    Kind = MPRoamRouteKind.WebSocket,
                    Tls = defaultTls,
                    ConnectHost = defaultHost,
                    Port = defaultHttpPort,
                    HostHeader = hostOverride ?? defaultHost,
                    Sni = sniOverride ?? hostOverride ?? defaultHost,
                    Path = url,
                    AllowInsecureTls = insecure
                };
                return true;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
                return false;
            bool tls = uri.Scheme == "wss";
            string dialHost = uri.Host.Trim('[', ']');
            string hostHeader = hostOverride ?? (uri.IsDefaultPort ? dialHost : $"{dialHost}:{uri.Port}");
            endpoint = new MPRoamEndpoint
            {
                Kind = MPRoamRouteKind.WebSocket,
                Tls = tls,
                ConnectHost = dialHost,
                Port = uri.Port > 0 ? uri.Port : (tls ? 443 : 80),
                HostHeader = hostHeader,
                Sni = sniOverride ?? StripPort(hostOverride) ?? dialHost,
                Path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery,
                AllowInsecureTls = insecure
            };
            return true;
        }

        private static string? StripPort(string? host)
        {
            if (host == null) return null;
            int colon = host.LastIndexOf(':');
            return colon > 0 && host.IndexOf(':') == colon ? host[..colon] : host;
        }
    }

    /// <summary>
    /// MPRoam stream route framing. On raw TCP every frame is <c>[length u16 BE][frame]</c>; on WebSocket every frame is
    /// one binary message. Frames start with a type byte XORed with the seed's type mask, like MZRoam's UDP packets.
    /// The first frame each way is the unchanged MZRoam Hello / HelloAck, which binds the connection to its session.
    /// See Planning/MPRoam/DESIGN.md.
    /// </summary>
    public static class MPRoamProtocol
    {
        private const byte RawTypeStreamData = 0x57;
        private const byte RawTypeStreamControl = 0x58;

        public const int DataHeaderLength = 1;
        public const int TcpLengthPrefix = 2;
        public const int MaxFrameLength = 65535;

        /// <summary>
        /// Largest LiteNet packet a stream route carries: the 1500-byte Ethernet entry of LiteNet's MTU table. Stream
        /// routes would carry LiteNet's 9000-byte MTU probe, and the session would then break once it returned to UDP.
        /// </summary>
        public const int MaxLiteNetPacket = 1500 - 68;

        /// <summary>Stream connections kept up, spread over the route types in rotation (MPRoamRouteTypes).</summary>
        public const int DefaultConnectionCount = 8;
        /// <summary>
        /// Too-slow check: a connection whose data rate (both directions) over the last <see cref="SlowWindowSeconds"/>
        /// is below <see cref="SlowFraction"/> of the fair share (total of the judged connections / their count) is
        /// drained and replaced by the next route type. Judged only once it is that old, with at least two judged
        /// connections and a fair share of at least <see cref="SlowMinShareBytesPerSecond"/> (idle sessions say nothing).
        /// </summary>
        public const int SlowWindowSeconds = 30;
        public const double SlowFraction = 0.2;
        public const int SlowMinShareBytesPerSecond = 16 * 1024;
        /// <summary>At most one too-slow eviction this often, so the pool never drops several connections at once.</summary>
        public const int SlowEvictionSpacingMs = 5000;
        /// <summary>TCP connect timeout per dial: a filtered port should not hold a slot for long before the next type.</summary>
        public const int ConnectTimeoutMs = 5000;
        /// <summary>Default stream connection lifetime range (seconds) before a make-before-break replacement.</summary>
        public const int DefaultRotateMinSeconds = 30;
        public const int DefaultRotateMaxSeconds = 120;
        /// <summary>Queued bytes per connection before the scheduler skips it.</summary>
        public const int ConnectionQueueLimitBytes = 256 * 1024;
        /// <summary>
        /// Hard cap per connection, used only when every connection is past <see cref="ConnectionQueueLimitBytes"/>. Right
        /// after idle or a rotation the TCP connections are cold and drain slowly; dropping there made LiteNet resend whole
        /// windows on its backed-off timer (3-7 s stalls when parallel downloads started). A short delay recovers at once.
        /// </summary>
        public const int ConnectionOverflowLimitBytes = 1024 * 1024;
        public const int PingIntervalMs = 1000;
        /// <summary>Data-driven head-of-line probes per route: at most one outstanding, at most this often (StreamRouteProbe).</summary>
        public const int ProbeIntervalMs = 50;
        /// <summary>A route whose probe is unanswered longer than this and StallRttFactor x the best route's RTT is skipped.</summary>
        public const double StallFloorMs = 200;
        public const double StallRttFactor = 4;
        /// <summary>A connection that has heard nothing from its peer for this long is closed and replaced.</summary>
        public const int DeadAfterMs = 5000;
        public const int HelloTimeoutMs = 10000;

        public static void WriteDataHeader(Span<byte> destination, byte typeMask)
        {
            destination[0] = (byte)(RawTypeStreamData ^ typeMask);
        }

        public static bool IsData(ReadOnlySpan<byte> frame, byte typeMask) =>
            frame.Length > DataHeaderLength && (byte)(frame[0] ^ typeMask) == RawTypeStreamData;

        public static int WriteControl(Span<byte> destination, byte typeMask, MPRoamControlKind kind, long value = 0)
        {
            destination[0] = (byte)(RawTypeStreamControl ^ typeMask);
            destination[1] = (byte)kind;
            switch (kind)
            {
                case MPRoamControlKind.Mode:
                    destination[2] = (byte)value;
                    return 3;
                case MPRoamControlKind.Ping:
                case MPRoamControlKind.Pong:
                    BinaryPrimitives.WriteInt64LittleEndian(destination.Slice(2, 8), value);
                    return 10;
                default:
                    return 2;
            }
        }

        public static bool TryReadControl(ReadOnlySpan<byte> frame, byte typeMask, out MPRoamControlKind kind, out long value)
        {
            kind = 0;
            value = 0;
            if (frame.Length < 2 || (byte)(frame[0] ^ typeMask) != RawTypeStreamControl)
                return false;
            kind = (MPRoamControlKind)frame[1];
            switch (kind)
            {
                case MPRoamControlKind.Mode:
                    if (frame.Length < 3) return false;
                    value = frame[2];
                    return true;
                case MPRoamControlKind.Ping:
                case MPRoamControlKind.Pong:
                    if (frame.Length < 10) return false;
                    value = BinaryPrimitives.ReadInt64LittleEndian(frame.Slice(2, 8));
                    return true;
                case MPRoamControlKind.Drain:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Socket options for stream route connections: no Nagle (LiteNet already batches), and on Linux a
        /// TCP_USER_TIMEOUT so a connection whose peer vanished errors out instead of queueing for minutes.
        /// </summary>
        /// <summary>Unsent bytes the kernel may hold per stream connection beyond what TCP has in flight.</summary>
        public const int NotSentLowatBytes = 32 * 1024;

        public static void ConfigureStreamSocket(Socket socket)
        {
            try { socket.NoDelay = true; } catch (SocketException) { }
            try { socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch (SocketException) { }
            // No fixed SO_SNDBUF (the UDP relays' 1 MiB, doubled by the kernel, held up to ~170 ms of packets at
            // 12 MB/s): queued data belongs in our per-connection queue, where the scheduler can see it and move new
            // packets to a connection with room, not in the kernel where LiteNet's RTO fires on it. Autotuning plus
            // TCP_NOTSENT_LOWAT keeps the kernel to roughly what TCP has in flight.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                const int IpProtoTcp = 6;
                const int TcpUserTimeout = 18;
                const int TcpNotSentLowat = 25;
                Span<byte> value = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(value, 15000);
                try { socket.SetRawSocketOption(IpProtoTcp, TcpUserTimeout, value); } catch (Exception) { }
                BinaryPrimitives.WriteInt32LittleEndian(value, NotSentLowatBytes);
                try { socket.SetRawSocketOption(IpProtoTcp, TcpNotSentLowat, value); } catch (Exception) { }
            }
            else
            {
                try { socket.SendBufferSize = 256 * 1024; } catch (SocketException) { }
            }
        }
    }
}
