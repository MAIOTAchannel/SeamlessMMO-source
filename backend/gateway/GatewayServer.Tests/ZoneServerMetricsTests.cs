using System.Diagnostics;
using Xunit;

namespace GatewayServer.Tests;

public class ZoneServerMetricsTests
{
    [Fact]
    public void Metrics_RecordValues_AndOutputValidPrometheusText()
    {
        ZoneServerMetrics.ResetForTesting();

        ZoneServerMetrics.RecordTick(Stopwatch.Frequency / 100); // 10ms
        ZoneServerMetrics.RecordInterestRefresh(Stopwatch.Frequency / 200, 42); // 5ms, 42 pairs
        ZoneServerMetrics.RecordGhostBroadcast(Stopwatch.Frequency / 500, 5, 10); // 2ms, 5 players, 10 npcs
        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Capsule);
        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Capsule);
        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Check);
        ZoneServerMetrics.RecordGatewayEgress(1024);
        ZoneServerMetrics.UpdateGauges(2, 8, 15);
        ZoneServerMetrics.UpdateBoundedEventNetwork(1, 3, 70000, 210000, 68000, 136000, 4, 2);

        string text = ZoneServerMetrics.GetPrometheusText();

        Assert.Contains("zoneserver_ticks_total 1", text);
        Assert.Contains("zoneserver_interest_pairs 42", text);
        Assert.Contains("zoneserver_ghost_entities{type=\"player\"} 5", text);
        Assert.Contains("zoneserver_ghost_entities{type=\"npc\"} 10", text);
        Assert.Contains("zoneserver_physics_casts_total{type=\"capsule\"} 2", text);
        Assert.Contains("zoneserver_physics_casts_total{type=\"check\"} 1", text);
        Assert.Contains("zoneserver_physics_casts_total{type=\"ray\"} 0", text);
        Assert.Contains("zoneserver_gateway_packets_total 1", text);
        Assert.Contains("zoneserver_gateway_bytes_total 1024", text);
        Assert.Contains("zoneserver_connected_gateways 2", text);
        Assert.Contains("zoneserver_active_players 8", text);
        Assert.Contains("zoneserver_active_npcs 15", text);
        Assert.Contains("zoneserver_zone_event_assemblies{state=\"current\"} 1", text);
        Assert.Contains("zoneserver_zone_event_assemblies{state=\"peak\"} 3", text);
        Assert.Contains("zoneserver_zone_event_assembly_bytes{state=\"current\"} 70000", text);
        Assert.Contains("zoneserver_zone_event_reorder_bytes{state=\"peak\"} 136000", text);
        Assert.Contains("zoneserver_zone_event_rejects 4", text);
        Assert.Contains("zoneserver_zone_event_expiries 2", text);
        Assert.Contains("# TYPE zoneserver_tick_duration_seconds gauge", text);
    }
}
