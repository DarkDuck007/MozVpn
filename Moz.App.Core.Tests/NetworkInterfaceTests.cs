using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Moz.App.Core.Models;
using Moz.App.Core.ViewModels;
using MozUtil.Clients.MPRoam;
using MozUtil.Net;

namespace Moz.App.Core.Tests;

/// <summary>Several network interfaces per connection: discovery, selection, when MPRoam combines them, settings.</summary>
public sealed class NetworkInterfaceTests
{
    private static readonly IPAddress Server = IPAddress.Parse("203.0.113.9");
    private static readonly NetworkPath Wifi = Path("wlan0", "192.168.0.120", NetworkPathKind.WiFi, 600);
    private static readonly NetworkPath Wifi2 = Path("wlan1", "192.168.0.119", NetworkPathKind.WiFi, 601);
    private static readonly NetworkPath Phone = Path("wwan0", "10.20.0.2", NetworkPathKind.Cellular, 700);

    private static NetworkPath Path(string name, string address, NetworkPathKind kind, int metric, bool route = true) => new()
    {
        Name = name, Address4 = IPAddress.Parse(address), Kind = kind, HasDefaultRoute4 = route, Metric = metric
    };

    /// <summary>A path set over a list the test can change; the system prefers <c>System</c>.</summary>
    private sealed class World
    {
        public List<NetworkPath> Interfaces = [];
        public NetworkPath? System;
        public bool Supported = true;
        public NetworkPathSet Set(NetworkPathMode mode, params string[] excluded) =>
            new(new NetworkPathPolicy(mode, excluded), new NetworkPathMonitor(() => Interfaces.ToArray(), null, 0),
                _ => System?.Address4, () => Supported) { Server = Server };
    }

    private static string Names(NetworkPathSet set) => string.Join(",", set.Current.Paths.Select(p => p.Name));

    [Fact]
    public void All_uses_every_usable_interface_system_choice_first_and_adds_new_ones()
    {
        var world = new World { Interfaces = [Wifi], System = Wifi };
        var set = world.Set(NetworkPathMode.All);
        Assert.Equal("wlan0", Names(set));
        Assert.False(set.Current.Bind); // one interface: exactly the old behaviour

        world.Interfaces = [Wifi, Phone, Path("eth9", "10.0.0.5", NetworkPathKind.Ethernet, 1, route: false)];
        world.System = Phone;
        Thread.Sleep(5);
        Assert.Equal("wwan0,wlan0", Names(world.Set(NetworkPathMode.All)));
        Assert.Equal(2, set.Current.Paths.Count);
        Assert.True(set.Current.Bind);
    }

    [Fact]
    public void Single_stays_on_the_first_interface_until_it_is_gone()
    {
        var world = new World { Interfaces = [Wifi, Wifi2], System = Wifi2 };
        var set = world.Set(NetworkPathMode.Single);
        Assert.Equal("wlan1", Names(set));
        Assert.True(set.Current.Bind);

        world.System = Wifi; // the system changed its mind: we do not
        world.Interfaces = [Wifi, Wifi2, Phone];
        Thread.Sleep(5);
        Assert.Equal("wlan1", Names(set));

        world.Interfaces = [Wifi, Phone];
        Thread.Sleep(5);
        Assert.Equal("wlan0", Names(set));
    }

    [Fact]
    public void Turned_off_interfaces_are_never_used_not_even_as_the_last_resort()
    {
        var world = new World { Interfaces = [Wifi, Phone], System = Wifi };
        var set = world.Set(NetworkPathMode.All, "wwan0");
        Assert.Equal("wlan0", Names(set));
        Assert.True(set.Current.Bind); // or the system could still send it over the phone

        set.Policy = new NetworkPathPolicy(NetworkPathMode.All, ["wwan0", "wlan0"]);
        Assert.True(set.Current.IsBlocked);
        Assert.False(set.Current.IsSystemRouted);
    }

    [Fact]
    public void Leaves_routing_to_the_system_where_binding_would_be_wrong()
    {
        var vpn = Path("wg0", "10.8.0.2", NetworkPathKind.Tunnel, 1);
        var own = Path("moz-tun", "198.18.0.1", NetworkPathKind.Tunnel, 1);
        Assert.True(new World { Interfaces = [Wifi, Wifi2, vpn], System = vpn }.Set(NetworkPathMode.All).Current.IsSystemRouted);
        Assert.Equal(2, new World { Interfaces = [Wifi, Wifi2, own], System = own }.Set(NetworkPathMode.All).Current.Paths.Count);
        Assert.True(new World { Interfaces = [Wifi, Wifi2], Supported = false }.Set(NetworkPathMode.All).Current.IsSystemRouted);
        Assert.True(new World().Set(NetworkPathMode.All).Current.IsSystemRouted);
        var local = new World { Interfaces = [Wifi, Wifi2], System = Wifi }.Set(NetworkPathMode.All);
        local.Server = IPAddress.Loopback;
        Assert.True(local.Current.IsSystemRouted);
    }

    /// <summary>Through the tunnel program STUN sees that program's port, not ours.</summary>
    [Fact]
    public void Stun_goes_around_our_own_tunnel_but_not_around_another_vpn()
    {
        var vpn = Path("wg0", "10.8.0.2", NetworkPathKind.Tunnel, 1);
        var own = Path("moz-tun", "198.18.0.1", NetworkPathKind.Tunnel, 1);
        NetworkPathSelection Of(params NetworkPath[] interfaces) => new World { Interfaces = [.. interfaces], System = Wifi }.Set(NetworkPathMode.All).Current;
        Assert.False(Of(Wifi).BindProbes);
        Assert.True(Of(Wifi, own).BindProbes);
        Assert.False(Of(Wifi, own).Bind); // the connection's sockets follow the system's routing as before
        Assert.False(Of(Wifi, own, vpn).BindProbes);
        Assert.True(Of(Wifi, Wifi2).BindProbes);
    }

    [Fact]
    public void Reads_default_routes_with_the_lowest_metric()
    {
        var routes = NetworkPathScanner.ParseRoutes4(
        [
            "Iface\tDestination\tGateway \tFlags\tRefCnt\tUse\tMetric\tMask\t\tMTU\tWindow\tIRTT",
            "wlan0\t00000000\t0100A8C0\t0003\t0\t0\t600\t00000000\t0\t0\t0",
            "wlan0\t00000000\t0100A8C0\t0003\t0\t0\t50\t00000000\t0\t0\t0",
            "wlan1\t0000A8C0\t00000000\t0001\t0\t0\t601\t00FFFFFF\t0\t0\t0",
            "ppp0\t00000000\t00000000\t0001\t0\t0\t700\t00000000\t0\t0\t0"
        ]);
        Assert.Equal(50, routes["wlan0"]);
        Assert.Equal(700, routes["ppp0"]);
        Assert.False(routes.ContainsKey("wlan1"));
    }

    [Theory]
    [InlineData(NetworkInterfaceType.Wireless80211, "Wi-Fi", "Intel(R) Wi-Fi 6E AX211", NetworkPathKind.WiFi)]
    [InlineData(NetworkInterfaceType.Wwanpp, "Cellular", "Quectel Mobile Broadband", NetworkPathKind.Cellular)]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet", "Realtek PCIe GbE", NetworkPathKind.Ethernet)]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet 3", "Remote NDIS based Internet Sharing Device", NetworkPathKind.UsbTethering)]
    [InlineData(NetworkInterfaceType.Tunnel, "wg", "WireGuard Tunnel", NetworkPathKind.Tunnel)]
    public void Recognises_windows_adapters(NetworkInterfaceType type, string name, string description, NetworkPathKind kind) =>
        Assert.Equal(kind, NetworkPathScanner.ClassifyByType(type, name, description));

    /// <summary>Feeds one rate per second; returns whether it combines after each.</summary>
    private sealed class Traffic(InterfaceCombiner combiner, double spread = 20)
    {
        private long _now = 1000, _total;
        public bool Run(int seconds, double mbit, int interfaces = 2)
        {
            bool result = combiner.IsCombining;
            for (int i = 0; i < seconds; i++)
            {
                result = combiner.Update(_now, _total, interfaces, spread);
                _now += 1000;
                _total += (long)(mbit * 125_000);
            }
            return combiner.Update(_now, _total, interfaces, spread) || (result && combiner.IsCombining);
        }
    }

    [Fact]
    public void Combines_for_a_steady_transfer_and_ends_with_it()
    {
        var traffic = new Traffic(new InterfaceCombiner());
        Assert.False(traffic.Run(20, 0.5)); // browsing
        Assert.True(traffic.Run(5, 40));
        Assert.True(traffic.Run(60, 70));
        Assert.True(traffic.Run(3, 0));
        Assert.False(traffic.Run(4, 0));
    }

    [Fact]
    public void Gives_up_when_combining_is_no_faster_and_waits_before_the_next_try()
    {
        var combiner = new InterfaceCombiner();
        var traffic = new Traffic(combiner);
        Assert.True(traffic.Run(5, 40));
        Assert.False(traffic.Run(9, 38));
        Assert.Contains("no faster", combiner.Reason);
        Assert.False(traffic.Run(100, 40));
        Assert.True(traffic.Run(20, 40)); // two minutes after giving up
    }

    [Fact]
    public void Does_not_combine_one_interface_or_very_different_ones()
    {
        Assert.False(new Traffic(new InterfaceCombiner()).Run(30, 40, interfaces: 1));
        Assert.False(new Traffic(new InterfaceCombiner(), spread: 190).Run(30, 40));
        var traffic = new Traffic(new InterfaceCombiner());
        Assert.True(traffic.Run(5, 40));
        Assert.False(traffic.Run(1, 40, interfaces: 1));
    }

    private static NetworkInterfacesViewModel Table(ConnectionTuningSettings saved, params NetworkPath[] interfaces) =>
        new(saved, () => new NetworkPathSnapshot(1, interfaces));

    [Fact]
    public void Settings_table_lists_cards_and_keeps_absent_turned_off_ones()
    {
        if (!NetworkPathBinder.IsSupported) return;
        var saved = new ConnectionTuningSettings { ExcludedInterfaces = ["wwan0"] };
        var table = Table(saved, Wifi, Path("eth9", "10.0.0.5", NetworkPathKind.Ethernet, 1, route: false),
            Path("br0", "172.17.0.1", NetworkPathKind.Other, 1, route: false), Path("tun5", "10.1.1.1", NetworkPathKind.Tunnel, 1));
        Assert.Equal(["wlan0", "eth9", "wwan0"], table.Rows.Select(r => r.Name));
        Assert.Equal(["Available", "No internet route", "Off"], table.Rows.Select(r => r.State));
        Assert.Equal("Wi-Fi · 192.168.0.120", table.Rows[0].Details);
        Assert.False(table.HasChanges);

        table.Rows[0].IsUsed = false;
        table.UseOne = true;
        Assert.False(table.UseAll);
        Assert.True(table.HasChanges);
        table.Refresh();
        var result = saved.Clone();
        table.ApplyTo(result);
        Assert.Equal("Single", result.InterfaceMode);
        Assert.Equal(["wlan0", "wwan0"], result.ExcludedInterfaces.Order());
        Assert.Equal(["wwan0"], saved.ExcludedInterfaces);
    }

    [Fact]
    public void Old_settings_files_default_to_all_interfaces()
    {
        var tuning = JsonSerializer.Deserialize<ConnectionTuningSettings>("""{"HighJitterLink":true}""")!;
        Assert.True(tuning.HighJitterLink);
        Assert.Equal(NetworkPathMode.All, tuning.BuildPathPolicy().Mode);
        Assert.False(tuning.BuildPathPolicy().AllowMeteredWithUnmetered);
        Assert.Empty(tuning.BuildPathPolicy().Excluded);
    }

    [Fact]
    public void Metered_interface_waits_for_opt_in_next_to_wifi_but_still_connects_alone()
    {
        var meteredCell = new NetworkPath
        {
            Name = "rmnet_data0", Address4 = IPAddress.Parse("10.20.0.2"), Kind = NetworkPathKind.Cellular,
            HasDefaultRoute4 = true, Metric = 300, IsMetered = true, PlatformHandle = 1001
        };

        var world = new World { Interfaces = [Wifi, meteredCell], System = Wifi };
        var set = new NetworkPathSet(new NetworkPathPolicy(NetworkPathMode.All, [], allowMeteredWithUnmetered: false),
            new NetworkPathMonitor(() => world.Interfaces.ToArray(), null, 0),
            _ => world.System?.Address4, () => true) { Server = Server };

        // Metered is held back while Wi-Fi is available and opt-in is off.
        Assert.Equal("wlan0", Names(set));
        Assert.True(set.Current.Bind);

        // When Wi-Fi drops and only Cellular remains, Cellular still connects.
        world.Interfaces = [meteredCell];
        world.System = meteredCell;
        Thread.Sleep(5);
        Assert.Equal("rmnet_data0", Names(set));

        // Opting in allows both Wi-Fi and Cellular together.
        world.Interfaces = [Wifi, meteredCell];
        world.System = Wifi;
        set.Policy = new NetworkPathPolicy(NetworkPathMode.All, [], allowMeteredWithUnmetered: true);
        Assert.Equal("wlan0,rmnet_data0", Names(set));
        Assert.True(set.Current.Bind);
    }

    [Fact]
    public async Task Interfaces_are_only_listed_again_after_a_change()
    {
        int scans = 0;
        bool? change = false;
        var monitor = new NetworkPathMonitor(() => { scans++; return []; }, null, maxAgeMs: 40, changed: () => { bool? was = change; if (change == true) change = false; return was; });
        async Task Ask(int ms) { for (int i = 0; i < ms / 5; i++) { _ = monitor.Current; await Task.Delay(5); } }
        await Ask(400);
        Assert.Equal(1, scans);
        change = true;
        await Ask(400);
        Assert.Equal(2, scans);
        monitor.Invalidate();
        await Ask(100);
        Assert.Equal(3, scans);
        change = null; // cannot tell: regularly, as before
        await Ask(600);
        Assert.InRange(scans, 7, 40);
    }

    [Fact]
    public async Task A_change_during_the_listing_is_not_lost()
    {
        int scans = 0;
        NetworkPathMonitor? monitor = null;
        monitor = new NetworkPathMonitor(() => { if (++scans == 2) monitor!.Invalidate(); return []; }, null, maxAgeMs: 10, changed: () => false);
        _ = monitor.Current;
        monitor.Invalidate();
        for (int i = 0; i < 20; i++) { _ = monitor.Current; await Task.Delay(5); }
        Assert.Equal(3, scans);
    }

    [Fact]
    public void Platform_handle_distinguishes_reconnects_with_same_ip_and_monitor_invalidate_rescans()
    {
        var first = new NetworkPath
        {
            Name = "wlan0", Address4 = IPAddress.Parse("192.168.1.5"), Kind = NetworkPathKind.WiFi,
            HasDefaultRoute4 = true, Metric = 0, PlatformHandle = 42
        };
        var second = new NetworkPath
        {
            Name = "wlan0", Address4 = IPAddress.Parse("192.168.1.5"), Kind = NetworkPathKind.WiFi,
            HasDefaultRoute4 = true, Metric = 0, PlatformHandle = 99
        };
        Assert.NotEqual(first.Key, second.Key);

        NetworkPath current = first;
        var monitor = new NetworkPathMonitor(() => [current], null, maxAgeMs: 60_000);
        int v1 = monitor.Current.Version;
        current = second;
        Assert.Equal(v1, monitor.Current.Version); // cached
        monitor.Invalidate();
        Assert.True(monitor.Current.Version > v1);
        Assert.Equal(99, monitor.Current.Usable[0].PlatformHandle);
    }

    private sealed class FakePlatform : INetworkPathPlatform
    {
        public bool IsBindingSupported { get; set; } = true;
        public bool IsThirdPartyVpnActive { get; set; }
        public List<bool> DemandEvents { get; } = [];
        public IReadOnlyList<NetworkPath> Scan() => [Wifi];
        public void Bind(System.Net.Sockets.Socket socket, NetworkPath path) { }
        public IPAddress[] ResolveHost(string host, NetworkPath path) => [Server];
        public IPAddress? FindSourceAddress(IPAddress server) => Wifi.Address4;
        public void SetSecondaryNetworkDemand(bool active) => DemandEvents.Add(active);
    }

    [Fact]
    public void Platform_hook_delegates_third_party_vpn_and_secondary_demand_refcount()
    {
        var fake = new FakePlatform();
        NetworkPathPlatform.Register(fake);
        try
        {
            Assert.True(NetworkPathBinder.IsSupported);

            var world = new World { Interfaces = [Wifi, Phone], System = Wifi };
            var set = world.Set(NetworkPathMode.All);
            Assert.Equal("wlan0,wwan0", Names(set));

            fake.IsThirdPartyVpnActive = true;
            set.Server = IPAddress.Parse("203.0.113.10"); // force reselect
            Assert.True(set.Current.IsSystemRouted);

            using (var a = NetworkPathDemand.Acquire())
            {
                using (var b = NetworkPathDemand.Acquire())
                {
                    Assert.Equal([true], fake.DemandEvents);
                }
                Assert.Equal([true], fake.DemandEvents);
            }
            Assert.Equal([true, false], fake.DemandEvents);
        }
        finally
        {
            NetworkPathPlatform.Register(null);
        }
    }
}
