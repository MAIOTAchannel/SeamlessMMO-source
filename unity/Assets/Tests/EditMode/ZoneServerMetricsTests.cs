using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;
using NUnit.Framework;

[TestFixture]
public class ZoneServerMetricsTests
{
    [SetUp]
    public void SetUp()
    {
        ZoneServerMetrics.ResetForTesting();
    }

    [Test]
    public void Metrics_RecordValues_AndOutputValidPrometheusText()
    {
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

        Assert.IsTrue(text.Contains("zoneserver_ticks_total 1"));
        Assert.IsTrue(text.Contains("zoneserver_interest_pairs 42"));
        Assert.IsTrue(text.Contains("zoneserver_ghost_entities{type=\"player\"} 5"));
        Assert.IsTrue(text.Contains("zoneserver_ghost_entities{type=\"npc\"} 10"));
        Assert.IsTrue(text.Contains("zoneserver_physics_casts_total{type=\"capsule\"} 2"));
        Assert.IsTrue(text.Contains("zoneserver_physics_casts_total{type=\"check\"} 1"));
        Assert.IsTrue(text.Contains("zoneserver_physics_casts_total{type=\"ray\"} 0"));
        Assert.IsTrue(text.Contains("zoneserver_gateway_packets_total 1"));
        Assert.IsTrue(text.Contains("zoneserver_gateway_bytes_total 1024"));
        Assert.IsTrue(text.Contains("zoneserver_connected_gateways 2"));
        Assert.IsTrue(text.Contains("zoneserver_active_players 8"));
        Assert.IsTrue(text.Contains("zoneserver_active_npcs 15"));
        Assert.IsTrue(text.Contains("zoneserver_zone_event_assemblies{state=\"current\"} 1"));
        Assert.IsTrue(text.Contains("zoneserver_zone_event_assembly_bytes{state=\"peak\"} 210000"));
        Assert.IsTrue(text.Contains("zoneserver_zone_event_reorder_bytes{state=\"current\"} 68000"));
        Assert.IsTrue(text.Contains("zoneserver_zone_event_rejects 4"));
        Assert.IsTrue(text.Contains("zoneserver_zone_event_expiries 2"));
    }

    [Test]
    public async Task HttpServer_RespondsToMetricsAndHealthz()
    {
        int testPort = 19182;
        using var server = new ZoneServerMetricsHttpServer(testPort);
        Assert.IsTrue(server.IsRunning);

        using var client = new HttpClient();
        string metricsUrl = $"http://localhost:{testPort}/metrics";
        var metricsResponse = await client.GetAsync(metricsUrl);
        Assert.AreEqual(System.Net.HttpStatusCode.OK, metricsResponse.StatusCode);
        Assert.AreEqual("text/plain", metricsResponse.Content.Headers.ContentType?.MediaType);
        string body = await metricsResponse.Content.ReadAsStringAsync();
        Assert.IsTrue(body.Contains("zoneserver_ticks_total"));

        string healthUrl = $"http://localhost:{testPort}/healthz";
        var healthResponse = await client.GetAsync(healthUrl);
        Assert.AreEqual(System.Net.HttpStatusCode.OK, healthResponse.StatusCode);
        string healthBody = await healthResponse.Content.ReadAsStringAsync();
        Assert.AreEqual("OK\n", healthBody);
    }
}
