using System.Net;
using System.Net.Sockets;

namespace Moz.App.Core.Tests;

/// <summary>
/// A loopback RFC 3489 binding responder. It answers every request with MAPPED-ADDRESS = 0.0.0.0:&lt;client port&gt;,
/// which equals an unbound client socket's local endpoint, so the classic NAT test sees "no NAT" and classifies the
/// path as OpenInternet after one change-request round trip. Each answer is delayed by <c>delayMs</c>.
/// </summary>
internal sealed class FakeStunServer : IDisposable
{
    private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly CancellationTokenSource _cts = new();
    private readonly int _delayMs;
    private int _requests;

    public FakeStunServer(int delayMs)
    {
        _delayMs = delayMs;
        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _ = Task.Run(LoopAsync);
    }

    public int Port { get; }
    public string Address => $"127.0.0.1:{Port}";
    public int Requests => Volatile.Read(ref _requests);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult request;
            try { request = await _udp.ReceiveAsync(_cts.Token); }
            catch { return; }
            Interlocked.Increment(ref _requests);
            if (request.Buffer.Length < 20) continue;
            _ = RespondAsync(request);
        }
    }

    private async Task RespondAsync(UdpReceiveResult request)
    {
        try
        {
            if (_delayMs > 0) await Task.Delay(_delayMs, _cts.Token);
            var response = new byte[32];
            response[0] = 0x01; response[1] = 0x01;      // Binding Response
            response[3] = 12;                             // attributes length
            Array.Copy(request.Buffer, 4, response, 4, 16); // transaction id
            response[21] = 0x01;                          // MAPPED-ADDRESS
            response[23] = 8;
            response[25] = 0x01;                          // IPv4
            response[26] = (byte)(request.RemoteEndPoint.Port >> 8);
            response[27] = (byte)request.RemoteEndPoint.Port;
            // 0.0.0.0: bytes 28..31 stay zero.
            await _udp.SendAsync(response, request.RemoteEndPoint, _cts.Token);
        }
        catch
        {
            // The server is shutting down or the client went away.
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _udp.Dispose();
        _cts.Dispose();
    }
}
