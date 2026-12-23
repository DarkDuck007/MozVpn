using System.Net;
using System.Net.Sockets;
using MozUtil;
using MozUtil.NatUtils;
using MozUtil.Net;

namespace Moz.App.Core.Tests;

/// <summary>
/// The tunnel's own names must be found while DNS is dead: with a local DNS proxy (WARP) DNS needs the tunnel (2026-12-23).
/// </summary>
public sealed class HostResolverTests : IDisposable
{
    private readonly Func<string, Task<IPAddress[]>> _system = HostResolver.SystemLookup;
    private static readonly IPAddress A = IPAddress.Parse("12.0.0.1"), B = IPAddress.Parse("12.0.0.2"), V6 = IPAddress.Parse("2001:db8::1");

    public HostResolverTests()
    {
        HostResolver.ForgetAll();
        HostResolver.Grace = TimeSpan.FromMilliseconds(300);
    }

    public void Dispose()
    {
        HostResolver.SystemLookup = _system;
        HostResolver.Grace = TimeSpan.FromSeconds(1);
        HostResolver.ForgetAll();
    }

    private static Task<IPAddress[]> Dead(string _) => throw new SocketException((int)SocketError.TryAgain);

    private static async Task<(IPAddress, bool)> FindOneAsync(string host)
    {
        (IPAddress[] addresses, bool fromMemory) = await HostResolver.FindAsync(host);
        return (Assert.Single(addresses), fromMemory);
    }

    [Fact]
    public async Task A_known_host_is_found_while_dns_fails()
    {
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { A });
        Assert.Equal(new[] { A }, await HostResolver.ResolveAsync("moz.example"));
        HostResolver.SystemLookup = Dead;
        Assert.Equal((A, true), await FindOneAsync("MOZ.example"));
        await Assert.ThrowsAsync<SocketException>(() => HostResolver.ResolveAsync("other.example"));
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { B }); // it is back, and the server has moved
        Assert.Equal((B, false), await FindOneAsync("moz.example"));
    }

    [Fact]
    public async Task A_hanging_lookup_costs_the_grace_once_and_only_one_thread()
    {
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { A });
        await HostResolver.ResolveAsync("moz.example");
        int lookups = 0;
        var hang = new TaskCompletionSource<IPAddress[]>();
        HostResolver.SystemLookup = _ => { Interlocked.Increment(ref lookups); return hang.Task; };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async _ => Assert.Equal(new[] { A }, await HostResolver.ResolveAsync("moz.example"))));
        Assert.InRange(clock.ElapsedMilliseconds, 200, 1500);
        clock.Restart();
        await HostResolver.ResolveAsync("moz.example"); // the same lookup has had its time
        Assert.InRange(clock.ElapsedMilliseconds, 0, 150);
        Assert.Equal(1, lookups);
        hang.SetResult(new[] { B });
        await ReliableReconnectTests.Until(() => HostResolver.FindAsync("moz.example").Result.Addresses[0].Equals(B), 3);
    }

    [Fact]
    public async Task A_waiting_caller_can_leave()
    {
        HostResolver.SystemLookup = _ => new TaskCompletionSource<IPAddress[]>().Task;
        using var leave = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HostResolver.ResolveAsync("moz.example", leave.Token).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task One_networks_answer_helps_when_anothers_resolver_is_dead()
    {
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { A });
        await HostResolver.ResolveAsync("moz.example");
        IPAddress[] found = HostResolver.Resolve("moz.example", () => throw new SocketException((int)SocketError.HostNotFound), "wlan0");
        Assert.Equal(new[] { A }, found);
        Assert.Equal(new[] { B }, HostResolver.Resolve("moz.example", () => new[] { B }, "wlan0"));
        Assert.Equal(new[] { A }, await HostResolver.ResolveAsync("moz.example")); // each its own
    }

    [Fact]
    public async Task Endpoints_get_an_address_of_the_right_family()
    {
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { V6, A });
        Assert.Equal(new IPEndPoint(A, 3478), await HostResolver.ResolveEndPointAsync("stun.example:3478", AddressFamily.InterNetwork));
        Assert.Equal(new IPEndPoint(V6, 3478), await HostResolver.ResolveEndPointAsync("stun.example:3478", AddressFamily.InterNetworkV6));
        Assert.Equal(new IPEndPoint(V6, 5), await HostResolver.ResolveEndPointAsync("[2001:db8::1]:5", AddressFamily.InterNetworkV6));
        Assert.Null(await HostResolver.ResolveEndPointAsync("[2001:db8::1]:5", AddressFamily.InterNetwork));
        foreach (string bad in new[] { "stun.example", "a:b:c", ":5", "stun.example:99999" })
            Assert.Null(await HostResolver.ResolveEndPointAsync(bad, AddressFamily.InterNetwork));
    }

    [Theory]
    [InlineData("https://moz.example/x/InitLN?5", "https://12.0.0.1/x/InitLN?5", "moz.example")]
    [InlineData("http://moz.example:6889/InitLN?5", "http://12.0.0.1:6889/InitLN?5", "moz.example:6889")]
    public async Task Http_goes_to_the_known_address_and_keeps_the_name(string url, string expected, string host)
    {
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { V6, A });
        Assert.Equal((new Uri(url), (string?)null), await MozManager.WithoutDnsAsync(new Uri(url), default)); // DNS works: nothing special
        HostResolver.SystemLookup = Dead;
        Assert.Equal((new Uri(expected), (string?)host), await MozManager.WithoutDnsAsync(new Uri(url), default));
        Assert.Equal((new Uri("http://1.2.3.4/"), (string?)null), await MozManager.WithoutDnsAsync(new Uri("http://1.2.3.4/"), default));
        var unknown = new Uri("http://unknown.example/");
        Assert.Equal((unknown, (string?)null), await MozManager.WithoutDnsAsync(unknown, default));
    }

    [Fact]
    public async Task Stun_works_while_dns_is_dead()
    {
        using var stun = new FakeStunServer(0);
        string server = $"stun.example:{stun.Port}";
        HostResolver.SystemLookup = _ => Task.FromResult(new[] { IPAddress.Loopback });
        Assert.NotNull(await NatProbe.SweepStunAsync(new[] { server }, null, false, default));
        HostResolver.SystemLookup = Dead;
        Assert.NotNull(await NatProbe.SweepStunAsync(new[] { server }, null, false, default));
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Assert.NotNull(MozStun.IPDiscoverOnly(socket, server, 1000).PublicEndPoint);
    }
}
