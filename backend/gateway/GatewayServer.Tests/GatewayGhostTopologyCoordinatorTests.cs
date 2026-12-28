using System.Text.Json;
using GatewayServer;
using StackExchange.Redis;

namespace GatewayServer.Tests;

[Collection(RedisCollection.Name)]
public sealed class GatewayGhostTopologyCoordinatorTests
{
    private readonly RedisContainerFixture _fixture;
    public GatewayGhostTopologyCoordinatorTests(RedisContainerFixture fixture) => _fixture = fixture;
    public static IEnumerable<object[]> RedisCases() { if (DockerAvailability.IsAvailable) yield return [true]; }

    [Theory, MemberData(nameof(RedisCases))]
    public void AuthoritativeEpochEnrichesPacketsAndAllDeliveryUsesTheBus(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));

        var update = new EntityGhostUpdatePacket
        {
            SourceZoneId = 999,
            SourceZoneManagerId = "spoofed",
            SourceZoneGeneration = 999,
            StreamGeneration = 999,
            StreamSequence = 999,
            EntityId = 42,
            EntityType = "Entity/Player",
        };
        Assert.True(coordinator.PublishUpdate(update, 7, "source-manager", [8], now));
        var delivered = new List<GhostBusEnvelope>();
        coordinator.Tick(now, (target, batch) => { Assert.Equal(8, target); delivered.AddRange(batch); return true; });

        GhostBusEnvelope routed = Assert.Single(delivered);
        Assert.Equal(GhostEnvelopeKind.Update, routed.Kind);
        Assert.Equal(10, routed.SourceZoneGeneration);
        EntityGhostUpdatePacket payload = JsonSerializer.Deserialize<EntityGhostUpdatePacket>(routed.Payload)!;
        Assert.Equal(7, payload.SourceZoneId);
        Assert.Equal("source-manager", payload.SourceZoneManagerId);
        Assert.Equal(10, payload.SourceZoneGeneration);
        Assert.Equal(routed.StreamGeneration, payload.StreamGeneration);
        Assert.Equal(routed.StreamSequence, payload.StreamSequence);

        Assert.True(coordinator.PublishRemove(new EntityGhostRemovePacket { EntityId = 42 },
            7, "source-manager", [8], now.AddMilliseconds(1)));
        coordinator.Tick(now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(2, delivered.Count);
        Assert.Equal(GhostEnvelopeKind.Remove, delivered[1].Kind);
        Assert.True(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 43, EntityType = "Entity/Npc" },
            7, "source-manager", [8], now.AddMilliseconds(2)));
        coordinator.Tick(now.AddMilliseconds(2), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(3, delivered.Count);
        Assert.Equal(43, JsonSerializer.Deserialize<EntityGhostUpdatePacket>(delivered[2].Payload)!.EntityId);
        coordinator.Dispose();
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void NonFiniteUpdateIsRejectedWithoutPoisoningTheNextValidUpdate(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));

        Assert.False(coordinator.PublishUpdate(new EntityGhostUpdatePacket
        {
            EntityId = 42, EntityType = "Entity/Player", VelocityX = float.NaN,
        }, 7, "source-manager", [8], now));
        var delivered = new List<GhostBusEnvelope>();
        coordinator.Tick(now, (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Empty(delivered);

        Assert.True(coordinator.PublishUpdate(new EntityGhostUpdatePacket
        {
            EntityId = 42, EntityType = "Entity/Player", X = 1, Y = 2, Z = 3, VelocityX = 4, VelocityY = 5, VelocityZ = 6,
        }, 7, "source-manager", [8], now.AddMilliseconds(1)));
        coordinator.Tick(now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        GhostBusEnvelope routed = Assert.Single(delivered);
        EntityGhostUpdatePacket payload = JsonSerializer.Deserialize<EntityGhostUpdatePacket>(routed.Payload)!;
        Assert.Equal(42, payload.EntityId);
        Assert.True(float.IsFinite(payload.VelocityX));
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void MissingExpiredOrMismatchedRegistryEpochFailsClosed(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        Assert.False(coordinator.RegisterZone(7, "missing", "source", DateTime.UtcNow));
        PutZone(connection, prefix, "expired", 1, DateTime.UtcNow.AddSeconds(-1));
        Assert.False(coordinator.RegisterZone(7, "expired", "target", DateTime.UtcNow));
        PutZone(connection, prefix, "current", 2);
        Assert.False(coordinator.RegisterZone(7, "other", "target", DateTime.UtcNow));
        PutZone(connection, prefix, "source-current", 3);
        Assert.False(coordinator.RegisterZone(8, "source-current", "source", DateTime.UtcNow));
        Assert.True(coordinator.RegisterZone(7, "source-current", "source", new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.False(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 1 },
            7, "other", [8], DateTime.UtcNow));
        coordinator.Dispose();
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void UnavailableRegistryPreservesConnectedZonesUntilAuthorityCanBeRechecked(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix), "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));

        IDatabase database = connection.GetDatabase();
        string registry = prefix + ":{zone-registry}:zones";
        string savedRegistry = registry + ":backup";
        Assert.True(database.KeyRename(registry, savedRegistry));
        // A Redis command error makes the registry unreadable without changing its authoritative entries.
        Assert.True(database.StringSet(registry, "unavailable"));
        var delivered = new List<GhostBusEnvelope>();
        coordinator.Tick(now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Empty(delivered);
        Assert.False(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 71002 },
            7, "source-manager", [8], now.AddMilliseconds(2)));

        Assert.True(database.KeyRename(savedRegistry, registry));
        coordinator.Tick(now.AddMilliseconds(3), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.True(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 71003 },
            7, "source-manager", [8], now.AddMilliseconds(4)));
        coordinator.Tick(now.AddMilliseconds(5), (_, batch) => { delivered.AddRange(batch); return true; });
        EntityGhostUpdatePacket update = JsonSerializer.Deserialize<EntityGhostUpdatePacket>(Assert.Single(delivered).Payload)!;
        Assert.Equal(71003, update.EntityId);
        Assert.Equal(10, update.SourceZoneGeneration);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void MissingRegistryEntryStillRemovesTheConnectedZone(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix), "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));

        IDatabase database = connection.GetDatabase();
        Assert.True(database.HashDelete(prefix + ":{zone-registry}:zones", "source-manager"));
        var delivered = new List<GhostBusEnvelope>();
        coordinator.Tick(now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        PutZone(connection, prefix, "source-manager", 10);
        Assert.False(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 71003 },
            7, "source-manager", [8], now.AddMilliseconds(2)));
        coordinator.Tick(now.AddMilliseconds(3), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Empty(delivered);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void DeliveryFailureRetriesTheSameBufferedSnapshot(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));
        Assert.True(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player" },
            7, "source-manager", [8], now));

        int attempts = 0;
        coordinator.Tick(now, (_, batch) => { attempts++; Assert.Single(batch); return false; });
        coordinator.Tick(now.AddMilliseconds(1), (_, batch) => { attempts++; Assert.Single(batch); return true; });
        Assert.Equal(2, attempts);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public async Task DeliveryLeaseFailoverMovesDrainToTheNewGateway(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(firstConnection, prefix, "source-manager", 10);
        PutZone(firstConnection, prefix, "target-manager", 20);
        TimeSpan ttl = TimeSpan.FromSeconds(1);
        using var first = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(firstConnection, prefix), new RedisGatewayZoneEpochStore(firstConnection, prefix), "gateway-a", ttl);
        using var second = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(secondConnection, prefix), new RedisGatewayZoneEpochStore(secondConnection, prefix), "gateway-b", ttl);
        DateTime now = DateTime.UtcNow;
        Assert.True(first.RegisterZone(7, "source-manager", "source", now));
        Assert.True(first.RegisterZone(8, "target-manager", "target", now));
        Assert.True(second.RegisterZone(7, "source-manager", "source", now));
        Assert.True(second.RegisterZone(8, "target-manager", "target", now));
        Assert.True(first.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 1, EntityType = "Entity/Player" },
            7, "source-manager", [8], now));
        int firstDeliveries = 0;
        var secondDelivered = new List<GhostBusEnvelope>();
        second.Tick(now, (_, batch) => { secondDelivered.AddRange(batch); return true; });
        first.Tick(now, (_, _) => { firstDeliveries++; return true; });
        Assert.Equal(1, firstDeliveries);
        Assert.Empty(secondDelivered);

        await Task.Delay(1200);
        DateTime afterExpiry = DateTime.UtcNow;
        second.Tick(afterExpiry, (_, batch) => { secondDelivered.AddRange(batch); return true; });
        Assert.True(second.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 2, EntityType = "Entity/Npc" },
            7, "source-manager", [8], afterExpiry));
        second.Tick(afterExpiry.AddMilliseconds(1), (_, batch) => { secondDelivered.AddRange(batch); return true; });
        Assert.Equal(1, firstDeliveries);
        Assert.Contains(secondDelivered, envelope => envelope.Kind == GhostEnvelopeKind.Update &&
            JsonSerializer.Deserialize<EntityGhostUpdatePacket>(envelope.Payload)?.EntityId == 2);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void SequenceGapRequestsAndAppliesAnAuthoritativeSnapshot(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer sourceConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer targetConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(sourceConnection, prefix, "source-manager", 10);
        PutZone(sourceConnection, prefix, "target-manager", 20);
        var sourceTopology = new RedisGhostTopology(sourceConnection, prefix);
        var targetTopology = new RedisGhostTopology(targetConnection, prefix);
        using var source = new GatewayGhostTopologyCoordinator(sourceTopology,
            new RedisGatewayZoneEpochStore(sourceConnection, prefix), "gateway-source");
        using var target = new GatewayGhostTopologyCoordinator(targetTopology,
            new RedisGatewayZoneEpochStore(targetConnection, prefix), "gateway-target");
        DateTime now = DateTime.UtcNow;
        Assert.True(target.RegisterZone(8, "target-manager", "target", now));
        Assert.True(source.RegisterZone(7, "source-manager", "source", now));
        Assert.True(source.RegisterZone(8, "target-manager", "target", now));
        Assert.True(target.RegisterZone(7, "source-manager", "source", now));
        Assert.True(source.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player" },
            7, "source-manager", [8], now));
        var delivered = new List<GhostBusEnvelope>();
        target.Tick(now, (_, batch) => { delivered.AddRange(batch); return true; });
        GhostBusEnvelope initial = Assert.Single(delivered);
        Assert.True(sourceTopology.TryGetLease(GhostLeaseRole.Relay, 7, out GhostTopologyLease? relay));
        Assert.True(targetTopology.TryGetLease(GhostLeaseRole.Delivery, 8, out GhostTopologyLease? delivery));

        ulong skippedSequence = initial.StreamSequence + 3;
        EntityGhostUpdatePacket skippedPacket = JsonSerializer.Deserialize<EntityGhostUpdatePacket>(initial.Payload)!;
        skippedPacket.StreamSequence = skippedSequence;
        byte[] skippedPayload = JsonSerializer.SerializeToUtf8Bytes(skippedPacket);
        sourceTopology.Publish(initial with
        {
            MessageId = Guid.NewGuid().ToString("N"),
            StreamSequence = skippedSequence,
            Payload = skippedPayload,
            CreatedUtc = now.AddMilliseconds(1),
            ExpiresUtc = now.AddMinutes(1)
        });
        target.Tick(now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Single(delivered);

        int controls = 0;
        source.Tick(now.AddMilliseconds(2), (_, _) => true, _ => { controls++; return true; });
        target.Tick(now.AddMilliseconds(3), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(1, controls);
        Assert.Equal(2, delivered.Count);
        Assert.All(delivered, envelope => Assert.Equal(42,
            JsonSerializer.Deserialize<EntityGhostUpdatePacket>(envelope.Payload)!.EntityId));
        Assert.NotNull(relay);
        Assert.NotNull(delivery);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void GlobalTopologyRoutesToARemoteOnlyTargetWithoutTakingItsLease(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer sourceConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer targetConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(sourceConnection, prefix, "source-manager", 10);
        PutZone(sourceConnection, prefix, "target-manager", 20);
        var sourceTopology = new RedisGhostTopology(sourceConnection, prefix);
        var targetTopology = new RedisGhostTopology(targetConnection, prefix);
        using var source = new GatewayGhostTopologyCoordinator(sourceTopology,
            new RedisGatewayZoneEpochStore(sourceConnection, prefix), "gateway-source");
        using var target = new GatewayGhostTopologyCoordinator(targetTopology,
            new RedisGatewayZoneEpochStore(targetConnection, prefix), "gateway-target");
        DateTime now = DateTime.UtcNow;
        GhostRuntimeZoneTopologyEntry[] global = TopologyEntries(now.AddMinutes(1));
        Assert.True(source.ReplaceGlobalTopology(global, now));
        Assert.True(target.ReplaceGlobalTopology(global, now));
        Assert.True(target.RegisterZone(8, "target-manager", "target", now));
        Assert.True(source.RegisterZone(7, "source-manager", "source", now));

        int remoteTarget = Assert.Single(source.GetAdjacentZoneIds(7, now));
        Assert.Equal(8, remoteTarget);
        Assert.True(source.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 501, EntityType = "Entity/Player" },
            7, "source-manager", [remoteTarget], now));
        var delivered = new List<GhostBusEnvelope>();
        target.Tick(now, (zoneId, batch) => { Assert.Equal(8, zoneId); delivered.AddRange(batch); return true; });
        GhostBusEnvelope envelope = Assert.Single(delivered);
        Assert.Equal(501, JsonSerializer.Deserialize<EntityGhostUpdatePacket>(envelope.Payload)!.EntityId);
        Assert.True(sourceTopology.TryGetLease(GhostLeaseRole.Relay, 7, out GhostTopologyLease? relay));
        Assert.Equal("gateway-source", relay!.GatewayId);
        Assert.True(targetTopology.TryGetLease(GhostLeaseRole.Delivery, 8, out GhostTopologyLease? delivery));
        Assert.Equal("gateway-target", delivery!.GatewayId);
    }

    private static GhostBusEnvelope CreateGameplayEnvelope(GhostTopologyLease relay, GhostTopologyLease delivery,
        int entityId, DateTime now) => new(Guid.NewGuid().ToString("N"), GhostEnvelopeKind.Update,
        relay.GatewayId, relay.Zone.ZoneId, relay.Zone.ZoneManagerId, relay.Zone.Generation, relay.FencingToken,
        delivery.Zone.ZoneId, delivery.Zone.ZoneManagerId, delivery.Zone.Generation, delivery.FencingToken,
        1, 1, JsonSerializer.SerializeToUtf8Bytes(new EntityGhostUpdatePacket
        {
            SourceZoneId = relay.Zone.ZoneId,
            SourceZoneManagerId = relay.Zone.ZoneManagerId,
            SourceZoneGeneration = relay.Zone.Generation,
            StreamGeneration = 1,
            StreamSequence = 1,
            EntityId = entityId,
            EntityType = "Entity/Npc",
        }), now, now.AddMinutes(1));

    private static GhostBusEnvelope CreateSnapshotRequest(GhostTopologyLease relay, GhostTopologyLease delivery,
        ulong streamGeneration, DateTime now) => new(Guid.NewGuid().ToString("N"), GhostEnvelopeKind.SnapshotRequest,
        relay.GatewayId, relay.Zone.ZoneId, relay.Zone.ZoneManagerId, relay.Zone.Generation, relay.FencingToken,
        delivery.Zone.ZoneId, delivery.Zone.ZoneManagerId, delivery.Zone.Generation, delivery.FencingToken,
        streamGeneration, 1, [], now, now.AddMinutes(1));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedSnapshotRequestsRecovery(bool timeout)
    {
        if (!DockerAvailability.IsAvailable) return;
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer sourceConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer targetConnection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(sourceConnection, prefix, "source-manager", 10);
        PutZone(sourceConnection, prefix, "target-manager", 20);
        var sourceTopology = new RedisGhostTopology(sourceConnection, prefix);
        var targetTopology = new RedisGhostTopology(targetConnection, prefix);
        using var source = new GatewayGhostTopologyCoordinator(sourceTopology,
            new RedisGatewayZoneEpochStore(sourceConnection, prefix), "gateway-source");
        using var target = new GatewayGhostTopologyCoordinator(targetTopology,
            new RedisGatewayZoneEpochStore(targetConnection, prefix), "gateway-target");
        DateTime now = DateTime.UtcNow;
        Assert.True(target.RegisterZone(8, "target-manager", "target", now));
        Assert.True(source.RegisterZone(7, "source-manager", "source", now));
        Assert.True(source.RegisterZone(8, "target-manager", "target", now));
        Assert.True(target.RegisterZone(7, "source-manager", "source", now));
        Assert.False(source.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 77, EntityType = "Entity/Npc" },
            7, "source-manager", [], now));
        Assert.True(sourceTopology.TryGetLease(GhostLeaseRole.Relay, 7, out GhostTopologyLease? relay));
        Assert.True(targetTopology.TryGetLease(GhostLeaseRole.Delivery, 8, out GhostTopologyLease? delivery));
        Assert.NotNull(relay);
        Assert.NotNull(delivery);
        DateTime snapshotExpiry = timeout ? now.AddMilliseconds(100) : now.AddMinutes(1);
        GhostBusEnvelope begin = new(Guid.NewGuid().ToString("N"), GhostEnvelopeKind.SnapshotBegin,
            relay.GatewayId, 7, "source-manager", 10, relay.FencingToken,
            8, "target-manager", 20, delivery.FencingToken, 100, 1, [], now, snapshotExpiry);
        sourceTopology.Publish(begin);
        target.Tick(now, (_, _) => true);

        DateTime recoveryTime;
        if (timeout)
        {
            await Task.Delay(150);
            recoveryTime = DateTime.UtcNow;
            target.Tick(recoveryTime, (_, _) => true);
        }
        else
        {
            recoveryTime = now.AddMilliseconds(1);
            var mismatchedPacket = new EntityGhostUpdatePacket
            {
                SourceZoneId = 7,
                SourceZoneManagerId = "source-manager",
                SourceZoneGeneration = 10,
                StreamGeneration = 101,
                StreamSequence = 2,
                EntityId = 88,
                EntityType = "Entity/Npc",
            };
            sourceTopology.Publish(begin with
            {
                MessageId = Guid.NewGuid().ToString("N"),
                Kind = GhostEnvelopeKind.Update,
                StreamGeneration = 101,
                StreamSequence = 2,
                Payload = JsonSerializer.SerializeToUtf8Bytes(mismatchedPacket),
                CreatedUtc = recoveryTime,
                ExpiresUtc = recoveryTime.AddMinutes(1),
            });
            target.Tick(recoveryTime, (_, _) => true);
        }

        int controls = 0;
        source.Tick(recoveryTime.AddMilliseconds(1), (_, _) => true, _ => { controls++; return true; });
        var delivered = new List<GhostBusEnvelope>();
        target.Tick(recoveryTime.AddMilliseconds(2), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(1, controls);
        GhostBusEnvelope recovered = Assert.Single(delivered);
        Assert.Equal(77, JsonSerializer.Deserialize<EntityGhostUpdatePacket>(recovered.Payload)!.EntityId);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void QueuedUpdatesAreCoalescedAndPublishedOnlyOnFlush(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));
        var frame = new Seamless.Networking.ZoneCoordinateFrame(0d, 0d, 0d);
        var delivered = new List<GhostBusEnvelope>();

        // 初回 route は snapshot で開くため、まず一件流して以後を通常 update にする。
        Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player", X = 1 },
            7, "source-manager", frame));
        coordinator.Tick(now, (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Empty(delivered);
        Assert.Equal(1, coordinator.FlushPendingUpdates(now, TimeSpan.FromSeconds(1)));
        coordinator.Tick(now, (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(1f, JsonSerializer.Deserialize<EntityGhostUpdatePacket>(Assert.Single(delivered).Payload)!.X);

        delivered.Clear();
        for (int i = 2; i <= 5; i++)
            Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player", X = i },
                7, "source-manager", frame));
        Assert.Equal(1, coordinator.PendingUpdateCount);
        Assert.Equal(1, coordinator.FlushPendingUpdates(now.AddMilliseconds(1), TimeSpan.FromSeconds(1)));
        Assert.Equal(0, coordinator.PendingUpdateCount);
        coordinator.Tick(now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        GhostBusEnvelope routed = Assert.Single(delivered);
        EntityGhostUpdatePacket payload = JsonSerializer.Deserialize<EntityGhostUpdatePacket>(routed.Payload)!;
        Assert.Equal(5f, payload.X);
        Assert.Equal(10, payload.SourceZoneGeneration);

        Assert.False(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 43, X = float.NaN }, 7, "source-manager", frame));
        Assert.False(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 43 }, 7, "spoofed-manager", frame));
        Assert.False(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 43 }, 99, "source-manager", frame));
        Assert.Equal(0, coordinator.PendingUpdateCount);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void RemoveDropsAnEarlierQueuedUpdateSoTheGhostIsNotResurrected(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));
        var frame = new Seamless.Networking.ZoneCoordinateFrame(0d, 0d, 0d);
        var delivered = new List<GhostBusEnvelope>();

        Assert.True(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player" },
            7, "source-manager", [8], now));
        coordinator.Tick(now, (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Single(delivered);

        Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player", X = 9 },
            7, "source-manager", frame));
        Assert.True(coordinator.PublishRemove(new EntityGhostRemovePacket { EntityId = 42 }, 7, "source-manager", [8],
            now.AddMilliseconds(1)));
        Assert.Equal(0, coordinator.FlushPendingUpdates(now.AddMilliseconds(1), TimeSpan.FromSeconds(1)));
        coordinator.Tick(now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(GhostEnvelopeKind.Remove, delivered[^1].Kind);
        Assert.DoesNotContain(delivered.Skip(1), x => x.Kind == GhostEnvelopeKind.Update);

        // remove の後に受けた update（再出現）は remove より後に発行される。
        int beforeRespawn = delivered.Count;
        Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player", X = 7 },
            7, "source-manager", frame));
        Assert.Equal(1, coordinator.FlushPendingUpdates(now.AddMilliseconds(2), TimeSpan.FromSeconds(1)));
        coordinator.Tick(now.AddMilliseconds(2), (_, batch) => { delivered.AddRange(batch); return true; });
        GhostBusEnvelope respawn = Assert.Single(delivered.Skip(beforeRespawn));
        Assert.Equal(GhostEnvelopeKind.Update, respawn.Kind);
        Assert.Equal(7f, JsonSerializer.Deserialize<EntityGhostUpdatePacket>(respawn.Payload)!.X);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void FlushBudgetLeavesTheUnpublishedRemainderQueuedInOrder(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));
        var frame = new Seamless.Networking.ZoneCoordinateFrame(0d, 0d, 0d);
        var delivered = new List<GhostBusEnvelope>();
        // route を開いておき、以降の flush を通常の update 発行にする。
        Assert.True(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 1, EntityType = "Entity/Player" },
            7, "source-manager", [8], now));
        coordinator.Tick(now, (_, batch) => { delivered.AddRange(batch); return true; });
        delivered.Clear();

        for (int id = 1; id <= 100; id++)
            Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = id, EntityType = "Entity/Npc", X = id },
                7, "source-manager", frame));
        int first = coordinator.FlushPendingUpdates(now.AddMilliseconds(1), TimeSpan.Zero);
        Assert.InRange(first, 1, 99);
        Assert.Equal(100 - first, coordinator.PendingUpdateCount);
        Assert.Equal(100 - first, coordinator.FlushPendingUpdates(now.AddMilliseconds(2), TimeSpan.FromSeconds(5)));
        Assert.Equal(0, coordinator.PendingUpdateCount);

        coordinator.Tick(now.AddMilliseconds(2), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(Enumerable.Range(1, 100),
            delivered.Select(x => JsonSerializer.Deserialize<EntityGhostUpdatePacket>(x.Payload)!.EntityId));
        Assert.Equal(delivered.Select(x => x.StreamSequence).OrderBy(x => x), delivered.Select(x => x.StreamSequence));
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void ReplacedZoneGenerationRequiresReregistrationBeforePublishing(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        PutZone(connection, prefix, "target-manager", 20);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        DateTime now = DateTime.UtcNow;
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now));
        Assert.True(coordinator.RegisterZone(8, "target-manager", "target", now));
        var frame = new Seamless.Networking.ZoneCoordinateFrame(0d, 0d, 0d);

        Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 42, EntityType = "Entity/Player" },
            7, "source-manager", frame));
        PutZone(connection, prefix, "source-manager", 11);
        Assert.Equal(0, coordinator.FlushPendingUpdates(now.AddMilliseconds(1), TimeSpan.FromSeconds(1)));
        Assert.Equal(0, coordinator.PendingUpdateCount);
        Assert.False(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 43 },
            7, "source-manager", [8], now.AddMilliseconds(2)));
        var delivered = new List<GhostBusEnvelope>();
        coordinator.Tick(now.AddMilliseconds(3), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.DoesNotContain(delivered, x => x.Kind == GhostEnvelopeKind.Update);

        Assert.False(coordinator.RegisterZone(7, "source-manager", "source", now.AddMilliseconds(4), expectedGeneration: 10));
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", now.AddMilliseconds(4), expectedGeneration: 11));
        Assert.True(coordinator.PublishUpdate(new EntityGhostUpdatePacket { EntityId = 44 },
            7, "source-manager", [8], now.AddMilliseconds(5)));
        coordinator.Tick(now.AddMilliseconds(6), (_, batch) => { delivered.AddRange(batch); return true; });
        GhostBusEnvelope accepted = Assert.Single(delivered, x => x.Kind == GhostEnvelopeKind.Update);
        Assert.Equal(11, accepted.SourceZoneGeneration);
        Assert.Equal(44, JsonSerializer.Deserialize<EntityGhostUpdatePacket>(accepted.Payload)!.EntityId);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void PendingUpdatesAreBoundedPerDistinctEntity(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-integration-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(connection, prefix, "source-manager", 10);
        using var coordinator = new GatewayGhostTopologyCoordinator(
            new RedisGhostTopology(connection, prefix),
            new RedisGatewayZoneEpochStore(connection, prefix),
            "gateway-a");
        Assert.True(coordinator.RegisterZone(7, "source-manager", "source", DateTime.UtcNow));
        var frame = new Seamless.Networking.ZoneCoordinateFrame(0d, 0d, 0d);
        for (int id = 1; id <= GatewayGhostTopologyCoordinator.MaxPendingUpdates; id++)
            Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = id }, 7, "source-manager", frame));
        Assert.False(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 0 }, 7, "source-manager", frame));
        Assert.True(coordinator.QueueUpdate(new EntityGhostUpdatePacket { EntityId = 1, X = 2 }, 7, "source-manager", frame));
        Assert.Equal(GatewayGhostTopologyCoordinator.MaxPendingUpdates, coordinator.PendingUpdateCount);
        Assert.Equal(1, coordinator.DroppedPendingUpdates);
    }

    private static void PutZone(ConnectionMultiplexer connection, string prefix, string managerId,
        int runtimeZoneId, long generation, string zoneName, DateTime? expiresUtc = null)
    {
        long expiry = new DateTimeOffset(expiresUtc ?? DateTime.UtcNow.AddMinutes(1)).ToUnixTimeMilliseconds();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { id = managerId, z = runtimeZoneId, g = generation,
            n = zoneName, ip = "127.0.0.1", p = 9000 + runtimeZoneId, e = expiry });
        connection.GetDatabase().HashSet(prefix + ":{zone-registry}:zones", managerId, json);
    }

    private static void PutZone(ConnectionMultiplexer connection, string prefix, string managerId,
        long generation, DateTime? expiresUtc = null)
    {
        int runtimeZoneId = managerId.StartsWith("source", StringComparison.Ordinal) ? 7 : 8;
        string zoneName = runtimeZoneId == 7 ? "source" : "target";
        PutZone(connection, prefix, managerId, runtimeZoneId, generation, zoneName, expiresUtc);
    }

    private static GhostRuntimeZoneTopologyEntry[] TopologyEntries(DateTime expiresUtc) =>
    [
        new(new GhostZoneEpoch(7, "source-manager", 10), "source", "127.0.0.1", 9007, expiresUtc),
        new(new GhostZoneEpoch(8, "target-manager", 20), "target", "127.0.0.1", 9008, expiresUtc),
    ];
}
