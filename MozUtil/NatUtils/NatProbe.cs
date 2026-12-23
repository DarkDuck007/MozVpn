using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MozUtil.Net;

namespace MozUtil.NatUtils
{
    /// <summary>
    /// Finds out how a socket looks from outside and whether the NAT is symmetric, with one socket and two answers: the same
    /// port for two destinations means that it is not.
    /// </summary>
    public static class NatProbe
    {
        private const int BatchSize = 10;
        private const int BatchIntervalMs = 200;
        /// <summary>After the last request, how long answers are waited for.</summary>
        private const int LastAnswerMs = 3000;
        /// <summary>After the first answer, how long the second one is waited for.</summary>
        private const int SecondAnswerMs = 1500;
        private const uint MagicCookie = 0x2112A442;

        /// <summary>A UDP socket on <paramref name="path"/>; on any free port when <paramref name="port"/> is taken.</summary>
        public static Socket OpenSocket(NetworkPath? path, bool bind, AddressFamily family = AddressFamily.InterNetwork, int port = 0)
        {
            var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                MZRoamProtocol.ConfigureRelaySocket(socket, internetFacing: false); // for Windows' ICMP errors
                if (bind && path != null)
                    NetworkPathBinder.Restrict(socket, path);
                IPAddress any = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
                try
                {
                    socket.Bind(new IPEndPoint(any, port));
                }
                catch (SocketException) when (port != 0)
                {
                    socket.Bind(new IPEndPoint(any, 0));
                }
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Asks STUN servers, in the order given and a batch at a time, until two have answered. Null when the whole list
        /// stayed silent.
        /// </summary>
        public static async Task<NatObservation?> SweepStunAsync(IReadOnlyList<string> servers, NetworkPath? path, bool bind, CancellationToken token)
        {
            using Socket socket = OpenSocket(path, bind);
            byte[] transaction = RandomNumberGenerator.GetBytes(12);
            var names = new Dictionary<IPEndPoint, string>();
            int asked = 0;
            var clock = Stopwatch.StartNew();

            async Task AskAsync(string server)
            {
                try
                {
                    if (await ResolveAsync(server, token).ConfigureAwait(false) is not { } endPoint)
                        return;
                    lock (names)
                    {
                        if (!names.TryAdd(endPoint, server))
                            return;
                        socket.SendTo(BuildStunRequest(transaction), endPoint);
                        asked++;
                    }
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException or ArgumentException)
                {
                }
            }

            int next = 0;
            long lastBatchAt = 0;
            var answers = new List<(IPEndPoint From, IPEndPoint Seen)>();
            long firstAnswerAt = 0;
            var buffer = new byte[2048];
            while (!token.IsCancellationRequested)
            {
                long now = clock.ElapsedMilliseconds;
                if (answers.Count == 0 && next < servers.Count && (next == 0 || now - lastBatchAt >= BatchIntervalMs))
                {
                    lastBatchAt = now;
                    foreach (string server in servers.Skip(next).Take(BatchSize))
                        _ = Task.Run(() => AskAsync(server), token);
                    next += BatchSize;
                }
                if (answers.Count > 0 ? now - firstAnswerAt > SecondAnswerMs : next >= servers.Count && now - lastBatchAt > LastAnswerMs)
                    break;

                while (socket.Available > 0)
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int length;
                    try { length = socket.ReceiveFrom(buffer, ref from); }
                    catch (SocketException) { break; }
                    // Two names can be one server, which says nothing new.
                    if (!TryReadStunAnswer(buffer.AsSpan(0, length), transaction, out IPEndPoint seen) ||
                        answers.Any(a => a.From.Address.Equals(((IPEndPoint)from).Address)))
                        continue;
                    if (answers.Count == 0)
                        firstAnswerAt = now;
                    answers.Add(((IPEndPoint)from, seen));
                }
                if (answers.Count >= 2)
                    break;
                await Task.Delay(20, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();

            string where = path == null ? string.Empty : " on " + path.Name;
            if (answers.Count == 0)
            {
                lock (names)
                    Logger.Log($"[NAT] None of {servers.Count} STUN servers answered{where} ({asked} could be asked).");
                return null;
            }
            bool symmetric = answers.Any(a => !a.Seen.Equals(answers[0].Seen));
            string source;
            lock (names)
                source = names.TryGetValue(answers[0].From, out string? name) ? name : answers[0].From.ToString();
            Logger.Log($"[NAT] STUN{where}: {(symmetric ? "symmetric" : "not symmetric")}, {answers.Count} answer(s) after {clock.ElapsedMilliseconds} ms and {asked} request(s).");
            return new NatObservation(answers[0].Seen, ((IPEndPoint)socket.LocalEndPoint!).Port, symmetric, source);
        }

        /// <summary>
        /// Asks the Moz server through a few of its roam ports (servers with
        /// <see cref="MozUtil.Types.MozProtocolCapabilities.DirectUdpSession"/>). Null when nothing came back.
        /// </summary>
        public static async Task<NatObservation?> AskServerAsync(Socket socket, IPAddress server, IReadOnlyList<int> ports, string seed, CancellationToken token)
        {
            const int rounds = 4, roundMs = 350;
            ulong nonce = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8), 0);
            var answers = new Dictionary<int, IPEndPoint>();
            var buffer = new byte[2048];
            for (int round = 0; round < rounds && answers.Count < 2; round++)
            {
                foreach (int port in ports.Skip(round * 3 % Math.Max(1, ports.Count)).Take(4))
                {
                    try { socket.SendTo(MZRoamProtocol.BuildAddressQuery(seed, nonce), new IPEndPoint(server, port)); }
                    catch (SocketException) { }
                }
                for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < roundMs && answers.Count < 2;)
                {
                    while (socket.Available > 0)
                    {
                        EndPoint from = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                        int length;
                        try { length = socket.ReceiveFrom(buffer, ref from); }
                        catch (SocketException) { break; }
                        if (MZRoamProtocol.TryReadAddressReport(buffer.AsSpan(0, length), seed, nonce, out IPEndPoint seen))
                            answers[((IPEndPoint)from).Port] = seen;
                    }
                    await Task.Delay(10, token).ConfigureAwait(false);
                }
            }
            if (answers.Count == 0)
                return null;
            IPEndPoint first = answers.Values.First();
            bool symmetric = answers.Values.Any(a => !a.Equals(first));
            return new NatObservation(first, ((IPEndPoint)socket.LocalEndPoint!).Port, symmetric, null);
        }

        private static async Task<IPEndPoint?> ResolveAsync(string server, CancellationToken token)
        {
            string host = server.Trim();
            int scheme = host.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
                host = host[(scheme + 3)..].TrimEnd('/');
            int port = 3478;
            int colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon && int.TryParse(host.AsSpan(colon + 1), out int given))
                (host, port) = (host[..colon], given);
            if (host.Length == 0 || port is < 1 or > 65535)
                return null;
            if (IPAddress.TryParse(host, out IPAddress? address))
                return address.AddressFamily == AddressFamily.InterNetwork ? new IPEndPoint(address, port) : null;
            IPAddress[] found = await HostResolver.ResolveAsync(host, token).ConfigureAwait(false);
            address = found.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            return address == null ? null : new IPEndPoint(address, port);
        }

        internal static byte[] BuildStunRequest(ReadOnlySpan<byte> transaction)
        {
            var request = new byte[20];
            request[1] = 0x01; // binding request, no attributes
            BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), MagicCookie);
            transaction.CopyTo(request.AsSpan(8));
            return request;
        }

        internal static bool TryReadStunAnswer(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> transaction, out IPEndPoint seen)
        {
            seen = new IPEndPoint(IPAddress.Any, 0);
            if (packet.Length < 20 || packet[0] != 0x01 || packet[1] != 0x01 || !packet.Slice(8, 12).SequenceEqual(transaction))
                return false;
            int end = Math.Min(packet.Length, 20 + BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2)));
            for (int at = 20; at + 4 <= end;)
            {
                int type = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at));
                int length = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(at + 2));
                ReadOnlySpan<byte> value = packet.Slice(at + 4, Math.Min(length, end - at - 4));
                bool xor = type is 0x0020 or 0x8020;
                // MAPPED-ADDRESS may have been rewritten by the NAT, so the XOR form wins when both are there.
                if ((xor || (type == 0x0001 && seen.Port == 0)) && value.Length >= 8 && value[1] == 0x01)
                {
                    uint ip = BinaryPrimitives.ReadUInt32BigEndian(value.Slice(4));
                    int port = BinaryPrimitives.ReadUInt16BigEndian(value.Slice(2));
                    if (xor)
                    {
                        ip ^= MagicCookie;
                        port ^= (int)(MagicCookie >> 16);
                    }
                    var bytes = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(bytes, ip);
                    seen = new IPEndPoint(new IPAddress(bytes), port);
                    if (xor)
                        break;
                }
                at += 4 + (length + 3) / 4 * 4;
            }
            return seen.Port != 0;
        }
    }
}
