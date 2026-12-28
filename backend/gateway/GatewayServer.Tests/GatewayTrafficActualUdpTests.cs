extern alias gatewayapp;

using System.Text;
using GatewayServer;
using LiteNetLib;
using LiteNetLib.Utils;
using Production = gatewayapp::GatewayServer;
using Prometheus;

namespace GatewayServer.Tests;

[Collection(RedisCollection.Name)]
public sealed class GatewayTrafficActualUdpTests(RedisContainerFixture redis)
{
    [Fact]
    public async Task ActualUdpClientTraffic_IncrementsMovementAndCombatRouteMetrics()
    {
        const string connectionKey = "traffic-loopback-key";
        string prefix = "traffic-loopback-" + Guid.NewGuid().ToString("N");
        Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
        {
            "GATEWAY_ENVIRONMENT" => "Development",
            "AUTH_TOKEN_SECRET" => "traffic-loopback-auth",
            "GATEWAY_SERVER_SECRET" => "traffic-loopback-server",
            "GATEWAY_CONNECTION_KEY" => connectionKey,
            "GATEWAY_PROGRESS_MODE" => "Remote",
            "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET" => "traffic-loopback-progress",
            "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => "traffic-loopback-validator",
            "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE" => "redis",
            "GATEWAY_REDIS_CONNECTION_STRING" => redis.ConnectionString,
            "GATEWAY_REDIS_PREFIX" => prefix,
            _ => null,
        });

        using Production.GatewayRunHandle host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
            security,
            Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? "traffic-loopback-gateway" : null, "host"),
            new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, redis.ConnectionString, prefix),
            DateTime.UtcNow,
            new Uri("http://127.0.0.1:1"),
            Production.GatewayProgressStartupPath.Remote,
            0,
            0,
            2,
            CoordinatorOptions: new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 1),
            BridgeMaximumTrackedUsers: 1,
            ZoneOutboxMaximumActivePlacements: 2,
            GatewayMaximumRegisteredZones: 2));

        var listener = new EventBasedNetListener();
        listener.NetworkReceiveEvent += (_, reader, _, _) => reader.Recycle();
        var client = new NetManager(listener) { AutoRecycle = true, ChannelsCount = 3 };
        try
        {
            Assert.True(client.Start());
            NetPeer peer = Assert.IsType<NetPeer>(client.Connect("127.0.0.1", host.ClientPort, connectionKey));
            await PumpUntilAsync(() => peer.ConnectionState == ConnectionState.Connected, client, host);

            string before = await CollectMetricsAsync();
            SendGameplayPackets(peer);

            string after = await PumpForRouteMetricsAsync(before, client, host);
            bool recordedMovement = MetricValue(after, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"movement\"", "outcome=\"ok\"")
                > MetricValue(before, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"movement\"", "outcome=\"ok\"");
            bool recordedCombat = MetricValue(after, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"combat\"", "outcome=\"ok\"")
                > MetricValue(before, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"combat\"", "outcome=\"ok\"");
            Assert.True(recordedMovement && recordedCombat, RouteMetricLines(after));
            Assert.True(MetricValue(after, "gateway_route_bytes_total", "from=\"client\"", "to=\"gateway\"", "category=\"movement\"", "outcome=\"ok\"")
                > MetricValue(before, "gateway_route_bytes_total", "from=\"client\"", "to=\"gateway\"", "category=\"movement\"", "outcome=\"ok\""));

            string beforeMalformed = after;
            peer.Send(new byte[] { 0 }, NetChannels.Control, DeliveryMethod.ReliableOrdered);
            string afterMalformed = await PumpForMetricAsync(
                beforeMalformed,
                metrics => MetricValue(metrics, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"other\"", "outcome=\"error\"")
                    > MetricValue(beforeMalformed, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"other\"", "outcome=\"error\""),
                client,
                host);
            Assert.Equal(
                MetricValue(beforeMalformed, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"other\"", "outcome=\"ok\""),
                MetricValue(afterMalformed, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"other\"", "outcome=\"ok\""));
            Assert.Equal(
                MetricValue(beforeMalformed, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"other\"", "outcome=\"error\"") + 1,
                MetricValue(afterMalformed, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"other\"", "outcome=\"error\""));

            await StreamVisualTrafficWhenRequestedAsync(peer, client, host);
        }
        finally
        {
            client.Stop();
        }
    }

    private static void SendGameplayPackets(NetPeer peer)
    {
        var writer = new NetDataWriter();
        var processor = new NetPacketProcessor();
        processor.Write(writer, new gatewayapp::NetworkPackets.Movement.MoveInputPacket());
        peer.Send(writer, DeliveryMethod.Unreliable);
        writer.Reset();
        processor.Write(writer, new gatewayapp::NetworkPackets.Combat.AttackRequestPacket());
        peer.Send(writer, DeliveryMethod.ReliableOrdered);
    }

    private static async Task StreamVisualTrafficWhenRequestedAsync(
        NetPeer peer,
        NetManager client,
        Production.GatewayRunHandle host)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CP_TRAFFIC_VISUAL_SECONDS"), out int seconds) || seconds <= 0)
            return;
        seconds = Math.Min(seconds, 60);
        using var server = new KestrelMetricServer(hostname: "127.0.0.1", port: 9090);
        server.Start();
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            SendGameplayPackets(peer);
            client.PollEvents();
            host.Tick();
            await Task.Delay(15);
        }
    }

    private static async Task PumpUntilAsync(Func<bool> condition, NetManager client, Production.GatewayRunHandle host)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            client.PollEvents();
            host.Tick();
            await Task.Delay(2);
        }
        Assert.True(condition());
    }

    private static async Task<string> PumpForRouteMetricsAsync(string before, NetManager client, Production.GatewayRunHandle host)
    {
        string after = before;
        for (int i = 0; i < 500; i++)
        {
            client.PollEvents();
            host.Tick();
            after = await CollectMetricsAsync();
            bool movement = MetricValue(after, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"movement\"", "outcome=\"ok\"")
                > MetricValue(before, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"movement\"", "outcome=\"ok\"");
            bool combat = MetricValue(after, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"combat\"", "outcome=\"ok\"")
                > MetricValue(before, "gateway_route_packets_total", "from=\"client\"", "to=\"gateway\"", "category=\"combat\"", "outcome=\"ok\"");
            if (movement && combat) return after;
            await Task.Delay(2);
        }
        return after;
    }

    private static async Task<string> PumpForMetricAsync(
        string before,
        Func<string, bool> recorded,
        NetManager client,
        Production.GatewayRunHandle host)
    {
        string after = before;
        for (int i = 0; i < 500; i++)
        {
            client.PollEvents();
            host.Tick();
            after = await CollectMetricsAsync();
            if (recorded(after)) return after;
            await Task.Delay(2);
        }
        return after;
    }

    private static async Task<string> CollectMetricsAsync()
    {
        await using var stream = new MemoryStream();
        await Metrics.DefaultRegistry.CollectAndExportAsTextAsync(stream);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static double MetricValue(string metrics, string metric, params string[] labels)
    {
        string? line = metrics.Split('\n').FirstOrDefault(candidate =>
            candidate.StartsWith(metric + "{", StringComparison.Ordinal) &&
            labels.All(label => candidate.Contains(label, StringComparison.Ordinal)));
        if (line is null) return 0;
        return double.Parse(line[(line.LastIndexOf(' ') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string RouteMetricLines(string metrics) => string.Join(Environment.NewLine,
        metrics.Split('\n').Where(line => line.StartsWith("gateway_route_", StringComparison.Ordinal)));
}
