using System.Diagnostics;
using System.Reflection;
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using Moz.App.Core.ViewModels;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;

namespace Moz.App.Core.Tests;

public sealed class StreamRouteTests
{
    private static readonly string[] DefaultTcp = ["tcp=993", "tcp=123", "tcp=554", "tcp=4381", "tcp=5004", "tcp=7070", "tcp=8554"];

    [Fact]
    public void Default_selection_is_wss_then_the_tcp_ports_in_order()
    {
        var specs = MPRoamRouteTypes.ExpandSpecs(null, "wss://h.example/mproam");
        Assert.Equal(["ws=wss://h.example/mproam", .. DefaultTcp], specs);
        Assert.Equal(specs, MPRoamRouteTypes.ExpandSpecs("default", "wss://h.example/mproam"));
        Assert.Equal([993, 123, 554, 4381, 5004, 7070, 8554], MPRoamRouteTypes.DefaultTcpPorts());
    }

    [Fact]
    public void Websocket_types_are_skipped_without_a_websocket()
    {
        Assert.Equal(DefaultTcp, MPRoamRouteTypes.ExpandSpecs("", null));
        Assert.Empty(MPRoamRouteTypes.ExpandSpecs("wss", " "));
    }

    [Fact]
    public void Names_raw_specs_and_duplicates()
    {
        var specs = MPRoamRouteTypes.ExpandSpecs("tcp554, wss tcp=8443;TCP554 ws={ws}@sni=x bogus", "/mproam");
        Assert.Equal(["tcp=554", "ws=/mproam", "tcp=8443", "ws=/mproam@sni=x"], specs);
    }

    [Fact]
    public void Custom_type_lists_and_host_placeholder()
    {
        var types = new List<MPRoamRouteType> { new("alt", "ws=ws://{host}:8080/mp"), new("t", "tcp=9000") };
        Assert.Equal(["ws=ws://srv:8080/mp", "tcp=9000"], MPRoamRouteTypes.ExpandSpecs(null, null, "srv", types));
        Assert.Equal(["tcp=9000"], MPRoamRouteTypes.ExpandSpecs(null, null, null, types));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("default", null)]
    [InlineData("wss tcp993,tcp=8443 ws=wss://e.example/p@sni=s", null)]
    [InlineData("wss nope", "nope")]
    [InlineData("tcp=99999", "tcp=99999")]
    [InlineData("default up=1.2.3.4 down=h.example", null)]
    [InlineData("tcp=993@dir=down ws={ws}@dir=up", null)]
    [InlineData("tcp=993@dir=left", "tcp=993@dir=left")]
    [InlineData("wss down=", "down=")]
    public void Invalid_route_entries_are_reported(string? selection, string? expected) =>
        Assert.Equal(expected, ConnectionViewModel.FindInvalidStreamRoute(selection));

    [Fact]
    public async Task Server_line_lists_every_route_in_rotation_order()
    {
        var profile = new ConnectionProfile
        {
            Transport = "MPRoam", ServerAddress = "http://1.2.3.4:6889/", RoamSeed = "s",
            StreamWsPath = "wss://h.example/mproam", StreamTcpPort = 9000
        };
        var vm = new ConnectionViewModel(profile, 0, () => Task.FromResult("Auto"), _ => Task.CompletedTask, () => true,
            (_, _) => { }, (43011, 43012));
        try
        {
            var build = typeof(ConnectionViewModel).GetMethod("BuildMPRoamServerLine", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var line = (string)build.Invoke(vm, [profile.ServerAddress])!;
            var descriptor = MZRoamProtocol.ParseServerLine(line)!;
            Assert.Equal(["ws=wss://h.example/mproam", .. DefaultTcp, "tcp=9000"], descriptor.StreamRouteSpecs);

            profile.StreamRoutes = "wss";
            line = (string)build.Invoke(vm, [profile.ServerAddress])!;
            Assert.Equal(["ws=wss://h.example/mproam", "tcp=9000"], MZRoamProtocol.ParseServerLine(line)!.StreamRouteSpecs);
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }

    [Fact]
    public void A_server_line_can_give_each_direction_its_own_address()
    {
        // Addresses alone keep the default routes.
        Assert.Equal(["ws=/mproam", .. DefaultTcp, "down=5.6.7.8"], MPRoamRouteTypes.ExpandSpecs("down=5.6.7.8", "/mproam"));

        var line = MZRoamProtocol.ParseServerLine("http://1.2.3.4:6889/#seed=s&ws=wss%3A%2F%2Fh.example%2Fmproam&tcp=993&tcp=9.9.9.9:7%40dir%3Dup&down=5.6.7.8")!;
        var endpoints = line.StreamRouteSpecs.Select(s =>
        {
            Assert.True(MPRoamEndpoint.TryParse(s, "1.2.3.4", 6889, false, out MPRoamEndpoint e));
            return e;
        }).ToList();
        var split = MPRoamEndpoint.SplitByDirection(endpoints, line.StreamUpHost, line.StreamDownHost);
        Assert.Equal([(MPRoamDirection.Up, "h.example", 443), (MPRoamDirection.Down, "5.6.7.8", 443), (MPRoamDirection.Up, "1.2.3.4", 993),
            (MPRoamDirection.Down, "5.6.7.8", 993), (MPRoamDirection.Up, "9.9.9.9", 7)], split.Select(e => (e.Direction, e.ConnectHost, e.Port)));
        Assert.Equal(("h.example", "h.example", "/mproam", true), (split[1].Sni, split[1].HostHeader, split[1].Path, split[1].Tls));
        Assert.Equal(endpoints, MPRoamEndpoint.SplitByDirection(endpoints, null, " "));
    }

    [Fact]
    public void Catalogue_VoM_MPRoam_entries_use_wss_only()
    {
        var servers = EasyServerCatalog.Load();
        Assert.All(servers.Where(s => s.Protocol == TransportNames.VoMOverMPRoam), s =>
            Assert.All(MPRoamRouteTypes.ExpandSpecs(s.StreamRoutes, "wss://h/p").Where(r => !MPRoamRouteTypes.IsDirectionHost(r)), r => Assert.StartsWith("ws=wss://", r)));
        Assert.All(servers.Where(s => s.Protocol == "MPRoam"), s => Assert.Null(ConnectionViewModel.FindInvalidStreamRoute(s.StreamRoutes)));
    }

    [Fact]
    public void Rate_window_needs_a_full_window()
    {
        var rate = new StreamRouteRate(8);
        long f = Stopwatch.Frequency;
        rate.Sample(0, 0);
        Assert.False(rate.TryGetRate(2 * f, out _));
        rate.Sample(f, 1000);
        Assert.False(rate.TryGetRate(2 * f, out _));
        rate.Sample(2 * f, 5000);
        Assert.True(rate.TryGetRate(2 * f, out double bps));
        Assert.Equal(2500, bps, 3);
        for (int i = 3; i < 20; i++)
            rate.Sample(i * f, 5000 + (i - 2) * 100L);
        Assert.True(rate.TryGetRate(2 * f, out bps));
        Assert.Equal(100, bps, 3);
    }
}
