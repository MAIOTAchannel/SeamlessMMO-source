using System.Globalization;
using System.Text;
using GatewayServer;
using LiteNetLib;
using LiteNetLib.Utils;
using Prometheus;

namespace GatewayServer.Tests;

public sealed class GatewayMetricsTests
{
    private sealed class TestControlPacket { public TestControlPacket() { } }
    private sealed class TestMovementPacket { public TestMovementPacket() { } }
    private sealed class TestCombatPacket { public TestCombatPacket() { } }
    private sealed class TestPartyPacket { public TestPartyPacket() { } }
    private sealed class TestZonePacket { public TestZonePacket() { } }
    private sealed class TestSessionPacket { public TestSessionPacket() { } }
    private sealed class TestProgressPacket { public TestProgressPacket() { } }

    [Fact]
    public async Task PacketTypeRecorder_CachesChildrenAndExportsBoundedLabels()
    {
        GatewayPacketTypeRecorder first =
            GatewayMetrics.GetInboundPacketTypeRecorder<TestControlPacket>();
        GatewayPacketTypeRecorder second =
            GatewayMetrics.GetInboundPacketTypeRecorder<TestControlPacket>();

        Assert.Same(first.Client, second.Client);
        Assert.Same(first.Zone, second.Zone);

        double clientBefore = first.Client.Value;
        double zoneBefore = first.Zone.Value;
        first.Record(GatewayMetricSocket.Client);
        first.Record(GatewayMetricSocket.Client);
        first.Record(GatewayMetricSocket.Zone);

        Assert.Equal(clientBefore + 2, first.Client.Value);
        Assert.Equal(zoneBefore + 1, first.Zone.Value);

        string metrics = await CollectMetricsAsync();
        string[] packetTypeLines = metrics.Split('\n')
            .Where(line => line.StartsWith("gateway_control_packets_total{", StringComparison.Ordinal))
            .ToArray();

        Assert.Contains(packetTypeLines, line =>
            line.Contains("packet_type=\"TestControlPacket\"", StringComparison.Ordinal)
            && line.Contains("direction=\"in\"", StringComparison.Ordinal)
            && line.Contains("socket=\"client\"", StringComparison.Ordinal));
        Assert.DoesNotContain(packetTypeLines, line =>
            line.Contains("packet_type=\"TestControlPacket\"", StringComparison.Ordinal)
            && line.Contains("direction=\"out\"", StringComparison.Ordinal));
        Assert.All(packetTypeLines, line => Assert.DoesNotContain("channel=", line, StringComparison.Ordinal));
    }


    [Fact]
    public async Task RouteMetrics_ClassifyFixedCategoriesAndExportOnlyBoundedLabels()
    {
        Assert.Equal(GatewayRouteCategory.Movement, GatewayMetrics.CategoryForControlPacket<TestMovementPacket>());
        Assert.Equal(GatewayRouteCategory.Combat, GatewayMetrics.CategoryForControlPacket<TestCombatPacket>());
        Assert.Equal(GatewayRouteCategory.Combat, GatewayMetrics.CategoryForControlPacket<NetworkPackets.Combat.DodgeRequestPacket>());
        Assert.Equal(GatewayRouteCategory.Social, GatewayMetrics.CategoryForControlPacket<TestPartyPacket>());
        Assert.Equal(GatewayRouteCategory.Zone, GatewayMetrics.CategoryForControlPacket<TestZonePacket>());
        Assert.Equal(GatewayRouteCategory.Auth, GatewayMetrics.CategoryForControlPacket<TestSessionPacket>());
        Assert.Equal(GatewayRouteCategory.Progress, GatewayMetrics.CategoryForControlPacket<TestProgressPacket>());

        var writer = new NetDataWriter();
        var processor = new NetPacketProcessor();
        processor.Write(writer, new TestMovementPacket());
        Assert.Equal(GatewayRouteCategory.Movement,
            GatewayMetrics.CategoryForControlPayload(writer.CopyData()));

        // Route counters are process-wide and other tests drive real Gateway traffic, so compare deltas.
        string before = await CollectMetricsAsync();
        GatewayMetrics.RecordRoutePacket(
            GatewayMetricDirection.In, GatewayMetricSocket.Client, GatewayRouteCategory.Movement,
            GatewayRouteOutcome.Ok, 42);
        GatewayMetrics.RecordRoutePacket(
            GatewayMetricDirection.Out, GatewayMetricSocket.Zone, GatewayRouteCategory.Combat,
            GatewayRouteOutcome.Error, 7);
        GatewayMetrics.RecordRouteOperation(
            GatewayRouteEndpoint.Progress, GatewayRouteCategory.Progress, GatewayRouteOutcome.Ok, 0.125);
        GatewayMetrics.RecordRouteOperation(
            GatewayRouteEndpoint.Redis, GatewayRouteCategory.Other, GatewayRouteOutcome.Error, 0.025);

        string metrics = await CollectMetricsAsync();

        Assert.Contains("gateway_route_metrics_version 1", metrics);
        AssertMetricDelta(before, metrics, 1, "gateway_route_packets_total", "category=\"movement\"", "from=\"client\"", "to=\"gateway\"", "outcome=\"ok\"");
        AssertMetricDelta(before, metrics, 42, "gateway_route_bytes_total", "category=\"movement\"", "from=\"client\"", "to=\"gateway\"", "outcome=\"ok\"");
        AssertMetricDelta(before, metrics, 1, "gateway_route_packets_total", "category=\"combat\"", "from=\"gateway\"", "to=\"zone\"", "outcome=\"error\"");
        AssertMetricDelta(before, metrics, 1, "gateway_route_operations_total", "category=\"progress\"", "from=\"gateway\"", "to=\"progress\"", "outcome=\"ok\"");
        AssertMetricDelta(before, metrics, 1, "gateway_route_operation_duration_seconds_count", "category=\"progress\"", "from=\"gateway\"", "to=\"progress\"");

        string[] routeLines = metrics.Split('\n')
            .Where(line => line.StartsWith("gateway_route_", StringComparison.Ordinal))
            .ToArray();
        Assert.All(routeLines, line => Assert.DoesNotContain("session", line, StringComparison.Ordinal));
        Assert.All(routeLines, line => Assert.DoesNotContain("token", line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task BoundedEventMetricsExportCurrentPeakRejectAndExpiryGauges()
    {
        GatewayMetrics.EventAssemblies.WithLabels("current").Set(2);
        GatewayMetrics.EventAssemblies.WithLabels("peak").Set(5);
        GatewayMetrics.EventAssemblyBytes.WithLabels("current").Set(1234);
        GatewayMetrics.EventReorderBytes.WithLabels("peak").Set(5678);
        GatewayMetrics.EventRejects.Set(7);
        GatewayMetrics.EventExpiries.Set(3);

        string metrics = await CollectMetricsAsync();

        Assert.Contains("gateway_zone_event_assemblies{state=\"current\"} 2", metrics);
        Assert.Contains("gateway_zone_event_assemblies{state=\"peak\"} 5", metrics);
        Assert.Contains("gateway_zone_event_assembly_bytes{state=\"current\"} 1234", metrics);
        Assert.Contains("gateway_zone_event_reorder_bytes{state=\"peak\"} 5678", metrics);
        Assert.Contains("gateway_zone_event_rejects 7", metrics);
        Assert.Contains("gateway_zone_event_expiries 3", metrics);
    }

    private static void AssertMetricDelta(string before, string after, double expected, string metric, params string[] fragments)
    {
        Assert.Contains(after.Split('\n'), line => IsSeries(line, metric, fragments));
        // Concurrent tests may add their own traffic; this test's writes must be at least the expected delta.
        Assert.True(MetricValue(after, metric, fragments) - MetricValue(before, metric, fragments) >= expected,
            $"{metric} did not grow by {expected}");
    }

    private static double MetricValue(string metrics, string metric, string[] fragments)
    {
        string? line = metrics.Split('\n').FirstOrDefault(line => IsSeries(line, metric, fragments));
        return line is null ? 0 : double.Parse(line[(line.LastIndexOf(' ') + 1)..].Trim(), CultureInfo.InvariantCulture);
    }

    private static bool IsSeries(string line, string metric, string[] fragments) =>
        line.StartsWith(metric + "{", StringComparison.Ordinal)
        && fragments.All(fragment => line.Contains(fragment, StringComparison.Ordinal));

    private static async Task<string> CollectMetricsAsync()
    {
        await using var stream = new MemoryStream();
        await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
