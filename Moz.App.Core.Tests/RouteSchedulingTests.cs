using System.Diagnostics;
using System.Text.Json;
using Moz.App.Core.Models;
using MozUtil.Clients.MPRoam;
using MozUtil.NatUtils;

namespace Moz.App.Core.Tests;

/// <summary>Scheduling over stream routes of different networks, and the high-jitter default.</summary>
public sealed class RouteSchedulingTests
{
    private sealed class FakeRoute : IStreamRoute
    {
        public int Id { get; init; }
        public bool IsClosed { get; set; }
        public bool IsDraining { get; set; }
        public bool SendsData { get; set; } = true;
        public int QueuedBytes => 0;
        public long LastReceiveTimestamp => 0;
        public int DataPackets;
        public StreamRouteProbe Probe { get; } = new();

        public bool TrySendData(ReadOnlySpan<byte> packet)
        {
            if (IsClosed || IsDraining) return false;
            Probe.OnDataQueued(packet.Length);
            DataPackets++;
            return true;
        }

        public bool TrySendControl(MPRoamControlKind kind, long value = 0)
        {
            if (kind == MPRoamControlKind.Ping) Probe.OnPingSent(value);
            return true;
        }

        public void Close(string reason) => IsClosed = true;
    }

    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    /// <summary>A route that has answered a few pings with this RTT and has nothing in flight.</summary>
    private static FakeRoute Route(int id, double rttMs)
    {
        var route = new FakeRoute { Id = id };
        long now = Stopwatch.GetTimestamp();
        for (int i = 10; i > 0; i--)
        {
            long sent = now - Ticks(rttMs + i);
            route.Probe.OnPingSent(sent);
            route.Probe.OnPong(sent, sent + Ticks(rttMs));
        }
        return route;
    }

    private static readonly byte[] Packet = new byte[1400];

    [Fact]
    public void Small_requests_use_the_nearest_route()
    {
        FakeRoute far = Route(1, 90), near = Route(2, 15);
        FakeRoute[] routes = [far, near];
        Assert.True(StreamRouteScheduler.TrySend(routes, Packet, out StreamRouteProbe? carrier));
        Assert.Same(near.Probe, carrier);
    }

    [Fact]
    public void A_transfer_spills_over_to_the_far_route_then_waits()
    {
        FakeRoute far = Route(1, 60), near = Route(2, 15);
        FakeRoute[] routes = [far, near];
        int sent = 0;
        while (StreamRouteScheduler.HasRoom(routes) && sent < 10_000)
        {
            Assert.True(StreamRouteScheduler.TrySend(routes, Packet, out _));
            sent++;
        }
        Assert.InRange(sent, 2, 9_999); // full, so LiteNet is held back instead of packets piling up
        Assert.True(near.DataPackets > 0);
        Assert.True(far.DataPackets > 0);
        Assert.True(StreamRouteScheduler.TrySend(routes, Packet, out _)); // ACKs are never refused for a full window
    }

    [Fact]
    public void Closed_draining_and_far_too_late_routes_get_nothing()
    {
        FakeRoute closed = Route(1, 5), draining = Route(2, 5), late = Route(3, 1500), good = Route(4, 20);
        closed.IsClosed = true;
        draining.IsDraining = true;
        FakeRoute[] routes = [closed, draining, late, good];
        for (int i = 0; i < 200 && StreamRouteScheduler.HasRoom(routes); i++)
            StreamRouteScheduler.TrySend(routes, Packet, out _);
        Assert.True(good.DataPackets > 0);
        Assert.Equal(0, closed.DataPackets + draining.DataPackets + late.DataPackets);
    }

    [Fact]
    public void A_stalled_route_is_avoided_unless_it_is_the_only_one()
    {
        FakeRoute stalled = Route(1, 10), other = Route(2, 40);
        stalled.Probe.OnDataQueued(1400);
        stalled.Probe.OnPingSent(Stopwatch.GetTimestamp() - Ticks(5000));
        StreamRouteScheduler.TrySend([stalled, other], Packet, out StreamRouteProbe? carrier);
        Assert.Same(other.Probe, carrier);
        Assert.True(StreamRouteScheduler.TrySend([stalled], Packet, out carrier));
        Assert.Same(stalled.Probe, carrier);
    }

    [Fact]
    public void Data_borrows_the_other_direction_once_its_own_connections_went_silent()
    {
        FakeRoute up = Route(1, 80), down = Route(2, 5);
        down.SendsData = false;
        up.Probe.OnDataQueued(1400);
        up.Probe.OnPingSent(Stopwatch.GetTimestamp() - Ticks(1000)); // a stall, not an end
        Assert.True(StreamRouteScheduler.TrySend([up, down], Packet, out _));
        Assert.Equal((1, 0), (up.DataPackets, down.DataPackets));

        FakeRoute dead = Route(3, 80);
        dead.Probe.OnDataQueued(1400);
        dead.Probe.OnPingSent(Stopwatch.GetTimestamp() - Ticks(2500));
        Assert.True(StreamRouteScheduler.HasRoom<IStreamRoute>([dead, down]));
        Assert.True(StreamRouteScheduler.TrySend([dead, down], Packet, out _));
        Assert.Equal((0, 1), (dead.DataPackets, down.DataPackets));
    }

    [Fact]
    public void Data_stays_on_the_connections_of_its_direction_while_one_is_open()
    {
        FakeRoute up = Route(1, 80), down = Route(2, 5);
        down.SendsData = false;
        FakeRoute[] routes = [up, down];
        for (int i = 0; i < 100; i++)
            Assert.True(StreamRouteScheduler.TrySend(routes, Packet, out _)); // also past the window
        Assert.Equal((100, 0), (up.DataPackets, down.DataPackets));
        Assert.False(StreamRouteScheduler.HasRoom(routes));
        up.IsClosed = true; // nothing else left: better there than nowhere
        Assert.True(StreamRouteScheduler.HasRoom(routes));
        Assert.True(StreamRouteScheduler.TrySend(routes, Packet, out _));
        Assert.Equal(1, down.DataPackets);
    }

    [Fact]
    public void A_pong_confirms_only_what_was_queued_before_its_ping()
    {
        var probe = new StreamRouteProbe();
        long now = Stopwatch.GetTimestamp();
        probe.OnDataQueued(1000);
        long first = probe.QueuedPosition;
        probe.OnPingSent(now);
        probe.OnDataQueued(500);
        Assert.False(probe.HasDelivered(first));
        Assert.True(probe.OnPong(now, now + Ticks(20)) > 0);
        Assert.True(probe.HasDelivered(first));
        Assert.False(probe.HasDelivered(probe.QueuedPosition));
        Assert.Equal(500, probe.InFlightBytes);
    }

    [Fact]
    public void High_jitter_mode_is_on_by_default_once_and_off_sticks()
    {
        Assert.True(new ConnectionTuningSettings().HighJitterLink);

        var old = JsonSerializer.Deserialize<ConnectionTuningSettings>("""{"HighJitterLink":false}""")!;
        Assert.True(old.ApplyNewDefaults());
        Assert.True(old.HighJitterLink);

        old.HighJitterLink = false;
        var reloaded = JsonSerializer.Deserialize<ConnectionTuningSettings>(JsonSerializer.Serialize(old.Clone()))!;
        Assert.False(reloaded.ApplyNewDefaults());
        Assert.False(reloaded.HighJitterLink);
    }
}
