using System.Net;
using System.Net.Sockets;
using System.Text;
using MozUtil;

namespace Moz.App.Core.Tests;

/// <summary>Local programs that reset, stop reading or never finish must not hang the client (2026-12-12: 100% CPU).</summary>
public sealed class LocalRelayTests
{
    private static async Task<(TcpClient Near, TcpClient Far)> PairAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var far = new TcpClient();
        await far.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        TcpClient near = await listener.AcceptTcpClientAsync();
        listener.Stop();
        return (near, far);
    }

    private static MozLiteNetReliableConnection Connection(TcpClient client)
    {
        return new MozLiteNetReliableConnection(1, 0, client, null, 100);
    }

    [Fact]
    public async Task Data_before_the_servers_close_still_arrives_in_order()
    {
        var (near, far) = await PairAsync();
        using (far)
        {
            MozLiteNetReliableConnection connection = Connection(near);
            for (int i = 0; i < 2000; i++)
                connection.QueueToClient(BitConverter.GetBytes(i).Concat(new byte[996]).ToArray());
            connection.CloseAfterPendingData();

            var received = new MemoryStream();
            await far.GetStream().CopyToAsync(received).WaitAsync(TimeSpan.FromSeconds(10));
            byte[] data = received.ToArray();
            Assert.Equal(2_000_000, data.Length);
            for (int i = 0; i < 2000; i++)
                Assert.Equal(i, BitConverter.ToInt32(data, i * 1000));
        }
    }

    /// <summary>Buffers are shared by all connections, so a mistake with one would show up as wrong bytes in another.</summary>
    [Fact]
    public async Task Every_program_gets_exactly_its_own_data_while_others_break_off()
    {
        const int Length = 3_000_000;
        static byte At(int connection, int i) => (byte)(connection * 37 + i * 7 + i / 251);
        await Task.WhenAll(Enumerable.Range(0, 24).Select(n => Task.Run(async () =>
        {
            var (near, far) = await PairAsync();
            MozLiteNetReliableConnection connection = Connection(near);
            bool breaksOff = n % 3 == 0;
            var writer = Task.Run(() =>
            {
                var random = new Random(n);
                byte[] packet = new byte[5000]; // one buffer for everything, as LiteNet's
                for (int sent = 0; sent < Length;)
                {
                    int count = Math.Min(random.Next(1, random.Next(2, packet.Length)), Length - sent);
                    for (int i = 0; i < count; i++) packet[i] = At(n, sent + i);
                    connection.QueueToClient(packet.AsSpan(0, count));
                    packet.AsSpan().Fill(0xEE);
                    sent += count;
                    if (random.Next(400) == 0) Thread.Sleep(1);
                }
                connection.CloseAfterPendingData();
            });
            using (far)
            {
                var random = new Random(100 + n);
                byte[] buffer = new byte[20000];
                int received = 0, read;
                while ((read = await far.GetStream().ReadAsync(buffer.AsMemory(0, random.Next(1, buffer.Length)))) > 0)
                {
                    for (int i = 0; i < read; i++)
                        if (buffer[i] != At(n, received + i)) Assert.Fail($"connection {n}: wrong byte at {received + i}");
                    received += read;
                    if (breaksOff && received > Length / 3) break;
                }
                if (!breaksOff) Assert.Equal(Length, received);
            }
            await writer;
        }))).WaitAsync(TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task A_program_that_stops_reading_is_closed_and_releases_the_tunnel()
    {
        int before = MozLiteNetReliableConnection.ToClientStallMs;
        MozLiteNetReliableConnection.ToClientStallMs = 600;
        try
        {
            var (near, far) = await PairAsync();
            using (far)
            {
                MozLiteNetReliableConnection connection = Connection(near);
                int closed = 0;
                connection.ConnectionClosed += (_, _) => Interlocked.Increment(ref closed);
                byte[] chunk = new byte[1 << 20];
                await Task.Run(() => { for (int i = 0; i < 80 && Volatile.Read(ref closed) == 0; i++) connection.QueueToClient(chunk); })
                    .WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(1, closed);
            }
        }
        finally { MozLiteNetReliableConnection.ToClientStallMs = before; }
    }

    /// <summary>A SOCKS5 server that accepts everything and hands over the socket after CONNECT (or never answers).</summary>
    private static async Task<Socket> AcceptSocksAsync(TcpListener listener, bool answer)
    {
        Socket socket = await listener.AcceptSocketAsync();
        if (!answer) return socket;
        byte[] buffer = new byte[512];
        await socket.ReceiveAsync(buffer);
        await socket.SendAsync(new byte[] { 5, 0 });
        await socket.ReceiveAsync(buffer);
        await socket.SendAsync(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        return socket;
    }

    private static async Task<bool> EndsAsync(Socket socket)
    {
        byte[] buffer = new byte[65536];
        try
        {
            while (await socket.ReceiveAsync(buffer).WaitAsync(TimeSpan.FromSeconds(5)) > 0) { }
            return true;
        }
        catch (SocketException) { return true; }
        catch (TimeoutException) { return false; }
    }

    /// <summary>Sends until the socket takes no more; false when the connection is gone.</summary>
    private static bool Fill(Socket socket)
    {
        socket.Blocking = false;
        try
        {
            while (true)
                socket.Send(new byte[65536]);
        }
        catch (SocketException ex) { return ex.SocketErrorCode is SocketError.WouldBlock or SocketError.IOPending; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Http_proxy_closes_the_other_side_after_a_reset(bool browserResets)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new MihaZupan.HttpToSocks5Proxy("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        try
        {
            using var browser = new Socket(SocketType.Stream, ProtocolType.Tcp);
            Task<Socket> accept = AcceptSocksAsync(listener, answer: true);
            await browser.ConnectAsync(IPAddress.Loopback, proxy.InternalServerPort);
            await browser.SendAsync(Encoding.ASCII.GetBytes("CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n"));
            using Socket server = await accept.WaitAsync(TimeSpan.FromSeconds(5));
            byte[] reply = new byte[1024];
            int n = await browser.ReceiveAsync(reply).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("200", Encoding.ASCII.GetString(reply, 0, n));

            Socket resets = browserResets ? browser : server, other = browserResets ? server : browser;
            // Both directions full and nobody reading: one relay direction waits for the surviving side, the other one's send
            // fails. It used to repeat that send forever, at 100% CPU, and kept the surviving side open.
            for (int round = 0; round < 10; round++)
            {
                Fill(resets);
                Fill(other);
                await Task.Delay(20);
            }
            resets.LingerState = new LingerOption(true, 0);
            resets.Close();
            bool ended = false;
            for (int i = 0; i < 100 && !ended; i++)
            {
                ended = !Fill(other);
                await Task.Delay(30);
            }
            Assert.True(ended);
        }
        finally { proxy.StopInternalServer(); listener.Stop(); }
    }

    [Fact]
    public async Task Stopping_the_http_proxy_ends_a_handshake_that_never_finishes()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var proxy = new MihaZupan.HttpToSocks5Proxy("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
        using var browser = new Socket(SocketType.Stream, ProtocolType.Tcp);
        Task<Socket> accept = AcceptSocksAsync(listener, answer: false);
        await browser.ConnectAsync(IPAddress.Loopback, proxy.InternalServerPort);
        await browser.SendAsync(Encoding.ASCII.GetBytes("CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n"));
        using Socket server = await accept.WaitAsync(TimeSpan.FromSeconds(5));
        proxy.StopInternalServer();
        Assert.True(await EndsAsync(browser));
        listener.Stop();
    }
}
