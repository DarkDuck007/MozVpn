using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using MozUtil.Types;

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
        Drain = 4,
        /// <summary>
        /// Server to client, first frame after the HelloAck: the server keeps to the <see cref="MPRoamDirection"/> that the
        /// Hello asked for. Older servers never send it and use every connection both ways.
        /// </summary>
        Direction = 5,
        /// <summary>
        /// Server to client, once a second while it applies: the share of that second (percent) in which downstream data
        /// waited because every downstream connection was busy. The client opens the connections, so it decides.
        /// </summary>
        Limited = 6
    }

    /// <summary>Which way a stream connection carries data, as seen by the client. Control frames go both ways on every one.</summary>
    public enum MPRoamDirection : byte
    {
        /// <summary>Older client or server, or a pool of one connection.</summary>
        Both = 0,
        Up = 1,
        Down = 2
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
        /// <summary>
        /// Up or Down: only connections of that direction are opened here (a server with two addresses, one for each way).
        /// </summary>
        public MPRoamDirection Direction { get; init; }

        public bool Serves(MPRoamDirection direction) =>
            Direction == MPRoamDirection.Both || direction == MPRoamDirection.Both || Direction == direction;

        /// <summary>
        /// Splits every endpoint that serves both directions into one for upstream and one for downstream connections, dialled
        /// at <paramref name="upHost"/> and <paramref name="downHost"/>. An empty host keeps the endpoint's own. Port, path, Host
        /// header and SNI stay, so a certificate for the original name still matches.
        /// </summary>
        public static List<MPRoamEndpoint> SplitByDirection(IEnumerable<MPRoamEndpoint> endpoints, string? upHost, string? downHost)
        {
            var result = new List<MPRoamEndpoint>();
            bool split = !string.IsNullOrWhiteSpace(upHost) || !string.IsNullOrWhiteSpace(downHost);
            foreach (MPRoamEndpoint endpoint in endpoints)
            {
                if (!split || endpoint.Direction != MPRoamDirection.Both)
                {
                    result.Add(endpoint);
                    continue;
                }
                result.Add(endpoint.For(MPRoamDirection.Up, upHost));
                result.Add(endpoint.For(MPRoamDirection.Down, downHost));
            }
            return result;
        }

        private MPRoamEndpoint For(MPRoamDirection direction, string? host) => new MPRoamEndpoint
        {
            Kind = Kind,
            Tls = Tls,
            ConnectHost = string.IsNullOrWhiteSpace(host) ? ConnectHost : host!.Trim().Trim('[', ']'),
            Port = Port,
            HostHeader = HostHeader,
            Sni = Sni,
            Path = Path,
            AllowInsecureTls = AllowInsecureTls,
            Direction = direction
        };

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
        /// <item>either kind followed by <c>@dir=up</c> or <c>@dir=down</c>: only for connections of that direction</item>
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

            if (key is not ("tcp" or "ws"))
                return false;

            string[] parts = value.Split('@');
            value = parts[0];
            MPRoamDirection direction = MPRoamDirection.Both;
            for (int i = 1; i < parts.Length; i++)
            {
                if (!parts[i].StartsWith("dir=", StringComparison.OrdinalIgnoreCase))
                    continue;
                string way = parts[i][4..].Trim();
                if (way.Equals("up", StringComparison.OrdinalIgnoreCase)) direction = MPRoamDirection.Up;
                else if (way.Equals("down", StringComparison.OrdinalIgnoreCase)) direction = MPRoamDirection.Down;
                else return false;
            }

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
                endpoint = new MPRoamEndpoint { Kind = MPRoamRouteKind.Tcp, ConnectHost = host, Port = port, Direction = direction };
                return true;
            }

            string? hostOverride = null, sniOverride = null;
            bool insecure = false;
            string url = value;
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
                    AllowInsecureTls = insecure,
                    Direction = direction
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
                AllowInsecureTls = insecure,
                Direction = direction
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
        /// Every other connection carries upstream data only, the rest downstream data only (<see cref="MPRoamDirection"/>).
        /// A direction limited by the speed of its connections gets more of them, up to this many per interface
        /// (StreamRouteGrowth).
        /// </summary>
        public const int MaxConnectionsPerDirection = 16;
        /// <summary>
        /// Too-slow check: a connection whose data rate (both directions) over the last <see cref="SlowWindowSeconds"/>
        /// is below <see cref="SlowFraction"/> of the fair share (total of the judged connections / their count) of its direction is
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
        /// <summary>
        /// Hard cap on the bytes waiting in one connection's send queue. What is queued normally is bounded by the route's
        /// window (StreamRouteProbe, at most 4 MiB); dropping a packet here costs LiteNet a backed-off timeout.
        /// </summary>
        public const int ConnectionQueueLimitBytes = 6 * 1024 * 1024;
        /// <summary>
        /// Stream routes are not read while LiteNet has this much left to process. Otherwise a slow reader behind the
        /// tunnel stayed invisible to the sender (Pongs came back at once) while seconds of data piled up.
        /// </summary>
        public const int InboundBacklogLimitBytes = 1024 * 1024;
        public const int PingIntervalMs = 1000;
        /// <summary>While no program uses the connection. Servers close a connection they have not heard for 10 s.</summary>
        public const int IdlePingIntervalMs = 3000;
        /// <summary>A route whose ping is unanswered longer than this and StallRttFactor x the RTT is skipped (StreamRouteProbe).</summary>
        public const double StallFloorMs = 200;
        public const double StallRttFactor = 4;
        /// <summary>A connection that has heard nothing from its peer for this long is closed and replaced.</summary>
        public const int DeadAfterMs = 5000;
        public const int HelloTimeoutMs = 10000;

        /// <summary>How a stream connection's Hello asks for its direction.</summary>
        public static MozProtocolCapabilities DirectionCapability(MPRoamDirection direction) => direction switch
        {
            MPRoamDirection.Up => MozProtocolCapabilities.StreamRouteUpOnly,
            MPRoamDirection.Down => MozProtocolCapabilities.StreamRouteDownOnly,
            _ => MozProtocolCapabilities.None
        };

        public static MPRoamDirection ReadDirection(MozProtocolCapabilities helloCapabilities) =>
            (helloCapabilities & (MozProtocolCapabilities.StreamRouteUpOnly | MozProtocolCapabilities.StreamRouteDownOnly)) switch
            {
                MozProtocolCapabilities.StreamRouteUpOnly => MPRoamDirection.Up,
                MozProtocolCapabilities.StreamRouteDownOnly => MPRoamDirection.Down,
                _ => MPRoamDirection.Both
            };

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
                case MPRoamControlKind.Direction:
                case MPRoamControlKind.Limited:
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
                case MPRoamControlKind.Direction:
                case MPRoamControlKind.Limited:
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
