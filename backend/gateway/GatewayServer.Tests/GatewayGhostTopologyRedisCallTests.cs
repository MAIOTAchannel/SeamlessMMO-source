using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using GatewayServer;
using StackExchange.Redis;

namespace GatewayServer.Tests;

/// <summary>
/// Counts the Redis commands one gateway issues, by call kind. Wraps IConnectionMultiplexer/IDatabase so the real
/// coordinator and RedisGhostTopology run unchanged against the real Redis container.
/// </summary>
internal class RedisCallCounter : DispatchProxy
{
    private object _inner = null!;
    private RedisCallCounter? _owner;
    private bool _isDatabase;
    private readonly Dictionary<string, int> _counts = [];
    private readonly object _gate = new();

    /// <summary>Runs just before the n-th (1-based) matching call is forwarded: (kind, ordinal).</summary>
    public Action<string, int>? BeforeCall { get; set; }

    public static (IConnectionMultiplexer Connection, RedisCallCounter Counter) Wrap(IConnectionMultiplexer inner)
    {
        IConnectionMultiplexer proxy = Create<IConnectionMultiplexer, RedisCallCounter>();
        var counter = (RedisCallCounter)(object)proxy;
        counter._inner = inner;
        return (proxy, counter);
    }

    public int Count(string kind) { lock (_gate) return _counts.GetValueOrDefault(kind); }
    public void Reset() { lock (_gate) _counts.Clear(); }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        RedisCallCounter root = _owner ?? this;
        if (_isDatabase) root.Record(Classify(targetMethod.Name, args));
        try
        {
            object? result = targetMethod.Invoke(_inner, args);
            if (!_isDatabase && targetMethod.Name == nameof(IConnectionMultiplexer.GetDatabase))
            {
                IDatabase proxy = Create<IDatabase, RedisCallCounter>();
                var child = (RedisCallCounter)(object)proxy;
                child._inner = result!;
                child._isDatabase = true;
                child._owner = root;
                return proxy;
            }
            return result;
        }
        catch (TargetInvocationException ex)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
            throw;
        }
    }

    private void Record(string kind)
    {
        int ordinal;
        lock (_gate) { _counts[kind] = ordinal = _counts.GetValueOrDefault(kind) + 1; }
        BeforeCall?.Invoke(kind, ordinal);
    }

    private static string Classify(string method, object?[]? args)
    {
        bool isScript = method is "ScriptEvaluate" or "ScriptEvaluateAsync";
        string suffix = method.EndsWith("Async", StringComparison.Ordinal) ? ".async" : ".sync";
        if (isScript && args is { Length: > 0 } && args[0] is string script)
        {
            if (script.Contains("return {owner,manager,generation,fence,expiry}", StringComparison.Ordinal)) return "GetLease" + suffix;
            if (script.Contains("'XADD',KEYS[4],'MAXLEN'", StringComparison.Ordinal)) return "Publish" + suffix;
            return "OtherScript" + suffix;
        }
        if (method.StartsWith("HashGet", StringComparison.Ordinal) && args is { Length: > 0 } &&
            args[0]?.ToString()?.Contains(":lease:", StringComparison.Ordinal) == true)
            return "OwnerGet" + suffix; // RedisGhostTopology.GetRequiredOwner (the epoch registry reads are not counted here)
        return method.Replace("Async", "", StringComparison.Ordinal) + suffix;
    }
}

[Collection(RedisCollection.Name)]
public sealed class GatewayGhostTopologyRedisCallTests
{
    private readonly RedisContainerFixture _fixture;
    public GatewayGhostTopologyRedisCallTests(RedisContainerFixture fixture) => _fixture = fixture;
    public static IEnumerable<object[]> RedisCases() { if (DockerAvailability.IsAvailable) yield return [true]; }

    private sealed class Rig : IDisposable
    {
        public required ConnectionMultiplexer SourceRaw { get; init; }
        public required ConnectionMultiplexer TargetRaw { get; init; }
        public required RedisCallCounter SourceCalls { get; init; }
        public required RedisCallCounter TargetCalls { get; init; }
        public required RedisGhostTopology SourceTopology { get; init; }
        public required GatewayGhostTopologyCoordinator Source { get; init; }
        public required GatewayGhostTopologyCoordinator Target { get; init; }
        public required string Prefix { get; init; }
        public required DateTime Now { get; init; }
        public RedisKey Lease(GhostLeaseRole role, int zoneId) => $"{Prefix}:{{zone-registry}}:ghost-topology:lease:{role}:{zoneId}";
        public RedisKey Bus(int zoneId) => $"{Prefix}:{{zone-registry}}:ghost-topology:bus:{zoneId}";

        public GhostBusEnvelope[] ReadBus(int zoneId) => new RedisGhostTopology(SourceRaw, Prefix).Read(zoneId, "0-0", 100000)
            .Select(RedisGhostTopology.Parse).Select(x => x!).ToArray();

        public void Dispose()
        {
            Source.Dispose();
            Target.Dispose();
            SourceRaw.Dispose();
            TargetRaw.Dispose();
        }
    }

    /// <summary>Zone 7 (relay, gateway-source) -> zone 8 (delivery, gateway-target); both gateways count their Redis calls.</summary>
    private Rig CreateRig()
    {
        string prefix = "ghost-calls-" + Guid.NewGuid().ToString("N");
        ConnectionMultiplexer sourceRaw = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        ConnectionMultiplexer targetRaw = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(sourceRaw, prefix, "source-manager", 7, 10, "source");
        PutZone(sourceRaw, prefix, "target-manager", 8, 20, "target");
        (IConnectionMultiplexer sourceConnection, RedisCallCounter sourceCalls) = RedisCallCounter.Wrap(sourceRaw);
        (IConnectionMultiplexer targetConnection, RedisCallCounter targetCalls) = RedisCallCounter.Wrap(targetRaw);
        var sourceTopology = new RedisGhostTopology(sourceConnection, prefix);
        var source = new GatewayGhostTopologyCoordinator(sourceTopology, new RedisGatewayZoneEpochStore(sourceConnection, prefix), "gateway-source");
        var target = new GatewayGhostTopologyCoordinator(new RedisGhostTopology(targetConnection, prefix),
            new RedisGatewayZoneEpochStore(targetConnection, prefix), "gateway-target");
        DateTime now = DateTime.UtcNow;
        GhostRuntimeZoneTopologyEntry[] global =
        [
            new(new GhostZoneEpoch(7, "source-manager", 10), "source", "127.0.0.1", 9007, now.AddMinutes(1)),
            new(new GhostZoneEpoch(8, "target-manager", 20), "target", "127.0.0.1", 9008, now.AddMinutes(1)),
        ];
        Assert.True(source.ReplaceGlobalTopology(global, now));
        Assert.True(target.ReplaceGlobalTopology(global, now));
        Assert.True(target.RegisterZone(8, "target-manager", "target", now));
        Assert.True(source.RegisterZone(7, "source-manager", "source", now));
        return new Rig
        {
            SourceRaw = sourceRaw, TargetRaw = targetRaw, SourceCalls = sourceCalls, TargetCalls = targetCalls,
            SourceTopology = sourceTopology, Source = source, Target = target, Prefix = prefix, Now = now,
        };
    }

    private static EntityGhostUpdatePacket Entity(int id) => new() { EntityId = id, EntityType = "Entity/Player", X = id };

    // ---- change 2: lease lookups are memoized per public call only ----

    [Theory, MemberData(nameof(RedisCases))]
    public void OneTickLooksUpTheSourceRelayLeaseOnceNoMatterHowManyEnvelopesItReads(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        const int entities = 60;
        for (int id = 1; id <= entities; id++)
            Assert.True(rig.Source.PublishUpdate(Entity(id), 7, "source-manager", [8], rig.Now.AddMilliseconds(id)));
        // 1 snapshot (Begin, Update 1, End) + 59 plain updates.
        var delivered = new List<GhostBusEnvelope>();
        rig.TargetCalls.Reset();
        rig.Target.Tick(rig.Now.AddMilliseconds(100), (_, batch) => { delivered.AddRange(batch); return true; });

        Assert.True(delivered.Count >= entities);
        Assert.Equal(1, rig.TargetCalls.Count("GetLease.sync"));
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void LeaseLookupsAreNotCarriedOverToTheNextCall(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        Assert.True(rig.Source.PublishUpdate(Entity(1), 7, "source-manager", [8], rig.Now));
        var delivered = new List<GhostBusEnvelope>();
        rig.Target.Tick(rig.Now, (_, batch) => { delivered.AddRange(batch); return true; });

        Assert.True(rig.Source.PublishUpdate(Entity(2), 7, "source-manager", [8], rig.Now.AddMilliseconds(1)));
        rig.TargetCalls.Reset();
        rig.Target.Tick(rig.Now.AddMilliseconds(1), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(1, rig.TargetCalls.Count("GetLease.sync")); // looked up again, not remembered from the previous Tick

        rig.TargetCalls.Reset();
        rig.Target.Tick(rig.Now.AddMilliseconds(2), (_, _) => true); // nothing to read -> nothing to look up
        Assert.Equal(0, rig.TargetCalls.Count("GetLease.sync"));
        Assert.Contains(delivered, x => x.Kind == GhostEnvelopeKind.Update &&
            JsonSerializer.Deserialize<EntityGhostUpdatePacket>(x.Payload)!.EntityId == 2);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void NextCallFollowsARelayLeaseThatChangedBetweenCalls(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        Assert.True(rig.Source.PublishUpdate(Entity(1), 7, "source-manager", [8], rig.Now));
        var delivered = new List<GhostBusEnvelope>();
        rig.Target.Tick(rig.Now, (_, batch) => { delivered.AddRange(batch); return true; });
        GhostTopologyLease before = Lease(rig.SourceTopology, GhostLeaseRole.Relay, 7);

        // The relay lease disappears (expired / taken over); once the source's cached lease is due for renewal it
        // fails to renew, takes a new lease and gets a higher fence.
        DateTime later = rig.Now.AddSeconds(3); // past half of the 5 s lease ttl, still inside the new lease's validity
        Assert.True(rig.SourceRaw.GetDatabase().KeyDelete(rig.Lease(GhostLeaseRole.Relay, 7)));
        rig.Source.Tick(later, (_, _) => true);
        GhostTopologyLease after = Lease(rig.SourceTopology, GhostLeaseRole.Relay, 7);
        Assert.True(after.FencingToken > before.FencingToken);
        Assert.True(rig.Source.PublishUpdate(Entity(2), 7, "source-manager", [8], later.AddMilliseconds(1)));

        delivered.Clear();
        rig.Target.Tick(later.AddMilliseconds(2), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Contains(delivered, x => JsonSerializer.Deserialize<EntityGhostUpdatePacket>(x.Payload)!.EntityId == 2);
        Assert.All(delivered, x => Assert.Equal(after.FencingToken, x.SourceRelayFence));
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void FlushOfManyEntitiesLooksUpTheDeliveryLeaseOncePerFlush(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        var frame = new Seamless.Networking.ZoneCoordinateFrame(0d, 0d, 0d);
        // Create the route first so the flush below publishes plain update batches (32 entities per chunk).
        Assert.True(rig.Source.PublishUpdate(Entity(1000), 7, "source-manager", [8], rig.Now));
        for (int id = 1; id <= 100; id++)
            Assert.True(rig.Source.QueueUpdate(Entity(id), 7, "source-manager", frame));

        rig.SourceCalls.Reset();
        int published = rig.Source.FlushPendingUpdates(rig.Now.AddMilliseconds(1), TimeSpan.FromSeconds(5));

        Assert.Equal(100, published);
        Assert.Equal(1, rig.SourceCalls.Count("GetLease.sync")); // 4 chunks, one lookup
        Assert.Equal(100, rig.SourceCalls.Count("Publish.async"));
        Assert.Equal(0, rig.SourceCalls.Count("Publish.sync"));

        // A second flush is a new call and looks the lease up again.
        for (int id = 1; id <= 3; id++)
            Assert.True(rig.Source.QueueUpdate(Entity(id), 7, "source-manager", frame));
        rig.SourceCalls.Reset();
        Assert.Equal(3, rig.Source.FlushPendingUpdates(rig.Now.AddMilliseconds(2), TimeSpan.FromSeconds(5)));
        Assert.Equal(1, rig.SourceCalls.Count("GetLease.sync"));
    }

    // ---- change 3: snapshots are published as pipelined batches ----

    [Theory, MemberData(nameof(RedisCases))]
    public void SnapshotIsOneBatchKeepingOrderAndSequences(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        const int entities = 50;
        // Entities known to the relay but not yet sent anywhere (no targets), so the next publish builds a snapshot of them.
        for (int id = 1; id <= entities; id++)
            rig.Source.PublishUpdate(Entity(id), 7, "source-manager", [], rig.Now); // no target: only remembered as latest state
        rig.SourceCalls.Reset();
        Assert.True(rig.Source.PublishUpdate(Entity(entities + 1), 7, "source-manager", [8], rig.Now.AddMilliseconds(1)));

        Assert.Equal(entities + 3, rig.SourceCalls.Count("Publish.async")); // Begin + 51 updates + End
        Assert.Equal(0, rig.SourceCalls.Count("Publish.sync"));
        Assert.Equal(1, rig.SourceCalls.Count("OwnerGet.sync")); // owner lookup: once per batch, not per envelope

        GhostBusEnvelope[] bus = rig.ReadBus(8);
        Assert.Equal(entities + 3, bus.Length);
        Assert.Equal(GhostEnvelopeKind.SnapshotBegin, bus[0].Kind);
        Assert.Equal(GhostEnvelopeKind.SnapshotEnd, bus[^1].Kind);
        Assert.All(bus[1..^1], x => Assert.Equal(GhostEnvelopeKind.Update, x.Kind));
        Assert.Equal(Enumerable.Range(1, entities + 1),
            bus[1..^1].Select(x => JsonSerializer.Deserialize<EntityGhostUpdatePacket>(x.Payload)!.EntityId));
        Assert.Equal(Enumerable.Range(1, bus.Length).Select(x => (ulong)x), bus.Select(x => x.StreamSequence));
        Assert.Single(bus.Select(x => x.StreamGeneration).Distinct());
        // Each update's embedded sequence equals the envelope's.
        Assert.All(bus[1..^1], x => Assert.Equal(x.StreamSequence,
            JsonSerializer.Deserialize<EntityGhostUpdatePacket>(x.Payload)!.StreamSequence));

        var delivered = new List<GhostBusEnvelope>();
        rig.Target.Tick(rig.Now.AddMilliseconds(2), (_, batch) => { delivered.AddRange(batch); return true; });
        Assert.Equal(entities + 1, delivered.Count(x => x.Kind == GhostEnvelopeKind.Update));
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void RemoveSnapshotPutsTheRemoveBetweenTheUpdatesAndTheEnd(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        for (int id = 1; id <= 5; id++)
            rig.Source.PublishUpdate(Entity(id), 7, "source-manager", [], rig.Now); // no target: only remembered as latest state
        Assert.True(rig.Source.PublishRemove(new EntityGhostRemovePacket { EntityId = 3 }, 7, "source-manager", [8], rig.Now.AddMilliseconds(1)));

        GhostBusEnvelope[] bus = rig.ReadBus(8);
        Assert.Equal([GhostEnvelopeKind.SnapshotBegin, GhostEnvelopeKind.Update, GhostEnvelopeKind.Update, GhostEnvelopeKind.Update,
            GhostEnvelopeKind.Update, GhostEnvelopeKind.Remove, GhostEnvelopeKind.SnapshotEnd], bus.Select(x => x.Kind));
        Assert.Equal([1, 2, 4, 5], bus.Where(x => x.Kind == GhostEnvelopeKind.Update)
            .Select(x => JsonSerializer.Deserialize<EntityGhostUpdatePacket>(x.Payload)!.EntityId));
        Assert.Equal(Enumerable.Range(1, 7).Select(x => (ulong)x), bus.Select(x => x.StreamSequence));
        Assert.Equal(3, JsonSerializer.Deserialize<EntityGhostRemovePacket>(bus[5].Payload)!.EntityId);
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void RejectionInTheMiddleFailsTheWholeSnapshotAndTheRouteIsStartedOver(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        for (int id = 1; id <= 9; id++)
            rig.Source.PublishUpdate(Entity(id), 7, "source-manager", [], rig.Now); // no target: only remembered as latest state

        // The delivery lease changes hands right after the 3rd envelope of the batch was sent (same connection, so
        // Redis sees it in order): envelopes 1..3 are accepted and 4.. are rejected by the lease fence in the Lua.
        IDatabase raw = rig.SourceRaw.GetDatabase();
        RedisKey deliveryLease = rig.Lease(GhostLeaseRole.Delivery, 8);
        rig.SourceCalls.BeforeCall = (kind, ordinal) =>
        {
            if (kind == "Publish.async" && ordinal == 4) raw.HashSet(deliveryLease, "owner", "someone-else");
        };
        Assert.False(rig.Source.PublishUpdate(Entity(10), 7, "source-manager", [8], rig.Now.AddMilliseconds(1)));
        rig.SourceCalls.BeforeCall = null;
        GhostBusEnvelope[] partial = rig.ReadBus(8);
        Assert.Equal(3, partial.Length);
        Assert.Equal(GhostEnvelopeKind.SnapshotBegin, partial[0].Kind);
        ulong failedGeneration = partial[0].StreamGeneration;

        // Same lease back: the route was thrown away, so the next publish starts a fresh snapshot (new generation, sequence 1).
        raw.HashSet(deliveryLease, "owner", "gateway-target");
        Assert.True(rig.Source.PublishUpdate(Entity(11), 7, "source-manager", [8], rig.Now.AddMilliseconds(2)));
        GhostBusEnvelope[] all = rig.ReadBus(8);
        GhostBusEnvelope restart = all[3];
        Assert.Equal(GhostEnvelopeKind.SnapshotBegin, restart.Kind);
        Assert.Equal(1UL, restart.StreamSequence);
        Assert.NotEqual(failedGeneration, restart.StreamGeneration);
        Assert.Equal(GhostEnvelopeKind.SnapshotEnd, all[^1].Kind);
        Assert.Equal(11 + 2, all.Length - 3); // Begin + 11 updates + End
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void LargeSnapshotIsSplitIntoBatchesAndStopsAtTheFirstFailedBatch(bool docker)
    {
        Assert.True(docker);
        using Rig rig = CreateRig();
        const int entities = 600; // 602 envelopes -> 256 + 256 + 90
        for (int id = 1; id <= entities; id++)
            rig.Source.PublishUpdate(Entity(id), 7, "source-manager", [], rig.Now); // no target: only remembered as latest state

        rig.SourceCalls.Reset();
        Assert.True(rig.Source.PublishUpdate(Entity(entities + 1), 7, "source-manager", [8], rig.Now.AddMilliseconds(1)));
        Assert.Equal(entities + 3, rig.SourceCalls.Count("Publish.async"));
        Assert.Equal(0, rig.SourceCalls.Count("Publish.sync"));
        Assert.Equal(3, rig.SourceCalls.Count("OwnerGet.sync"));
        GhostBusEnvelope[] bus = rig.ReadBus(8);
        Assert.Equal(entities + 3, bus.Length);
        Assert.Equal(Enumerable.Range(1, bus.Length).Select(x => (ulong)x), bus.Select(x => x.StreamSequence));
        Assert.Equal(GhostEnvelopeKind.SnapshotEnd, bus[^1].Kind);

        // A rejection inside the first batch means the second and third batches are never sent.
        using Rig failing = CreateRig();
        for (int id = 1; id <= entities; id++)
            failing.Source.PublishUpdate(Entity(id), 7, "source-manager", [], failing.Now); // no target: only remembered as latest state
        IDatabase raw = failing.SourceRaw.GetDatabase();
        RedisKey deliveryLease = failing.Lease(GhostLeaseRole.Delivery, 8);
        failing.SourceCalls.Reset();
        failing.SourceCalls.BeforeCall = (kind, ordinal) =>
        {
            if (kind == "Publish.async" && ordinal == 11) raw.HashSet(deliveryLease, "owner", "someone-else");
        };
        Assert.False(failing.Source.PublishUpdate(Entity(entities + 1), 7, "source-manager", [8], failing.Now.AddMilliseconds(1)));
        failing.SourceCalls.BeforeCall = null;
        Assert.Equal(GatewayGhostTopologyCoordinator.SnapshotBatchSize, failing.SourceCalls.Count("Publish.async"));
        Assert.Equal(1, failing.SourceCalls.Count("OwnerGet.sync"));
        Assert.Equal(10, failing.ReadBus(8).Length);
    }

    // ---- lease changes inside ONE call must not make the call drop the new owner's envelopes / requests ----

    private static void PutZone3(ConnectionMultiplexer connection, string prefix)
    {
        PutZone(connection, prefix, "source-manager", 7, 10, "source");
        PutZone(connection, prefix, "target-manager", 8, 20, "target");
        PutZone(connection, prefix, "target2-manager", 9, 30, "target2");
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void RelayTakenOverBetweenTwoBusReadsInOneTickStillDeliversTheNewRelaysSnapshot(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-takeover-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer sourceRaw = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer targetRaw = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone3(sourceRaw, prefix);
        (IConnectionMultiplexer targetConnection, RedisCallCounter targetCalls) = RedisCallCounter.Wrap(targetRaw);
        var sourceTopology = new RedisGhostTopology(sourceRaw, prefix);
        using var source = new GatewayGhostTopologyCoordinator(sourceTopology, new RedisGatewayZoneEpochStore(sourceRaw, prefix), "gateway-source");
        using var target = new GatewayGhostTopologyCoordinator(new RedisGhostTopology(targetConnection, prefix),
            new RedisGatewayZoneEpochStore(targetConnection, prefix), "gateway-target");
        DateTime now = DateTime.UtcNow;
        GhostRuntimeZoneTopologyEntry[] global =
        [
            new(new GhostZoneEpoch(7, "source-manager", 10), "source", "127.0.0.1", 9007, now.AddMinutes(1)),
            new(new GhostZoneEpoch(8, "target-manager", 20), "target", "127.0.0.1", 9008, now.AddMinutes(1)),
            new(new GhostZoneEpoch(9, "target2-manager", 30), "target2", "127.0.0.1", 9009, now.AddMinutes(1)),
        ];
        Assert.True(source.ReplaceGlobalTopology(global, now));
        Assert.True(target.ReplaceGlobalTopology(global, now));
        Assert.True(target.RegisterZone(8, "target-manager", "target", now));
        Assert.True(target.RegisterZone(9, "target2-manager", "target2", now));
        Assert.True(source.RegisterZone(7, "source-manager", "source", now));
        Assert.True(source.PublishUpdate(Entity(1), 7, "source-manager", [8, 9], now));
        var delivered = new List<(int Zone, GhostBusEnvelope E)>();
        target.Tick(now.AddMilliseconds(1), (z, batch) => { delivered.AddRange(batch.Select(e => (z, e))); return true; });
        Assert.Contains(delivered, x => x.Zone == 9);
        GhostTopologyLease before = Lease(sourceTopology, GhostLeaseRole.Relay, 7);

        // Target Tick stream reads: ReadControl(8), ReadControl(9), Read(8), Read(9). Bus 8 holds a new envelope of the
        // old relay, so the lease memo is filled with the old fence while bus 8 is processed. Before the 4th read
        // (bus 9) the relay is taken over: the new relay publishes recovery snapshots to bus 8 and 9.
        DateTime later = now.AddSeconds(3);
        int streamReads = 0;
        targetCalls.BeforeCall = (kind, _) =>
        {
            if (!kind.StartsWith("StreamRead", StringComparison.Ordinal) || ++streamReads != 4) return;
            Assert.True(sourceRaw.GetDatabase().KeyDelete($"{prefix}:{{zone-registry}}:ghost-topology:lease:Relay:7"));
            source.Tick(later, (_, _) => true);
        };
        Assert.True(source.PublishUpdate(Entity(1), 7, "source-manager", [8], now.AddMilliseconds(2)));
        delivered.Clear();
        target.Tick(later.AddMilliseconds(1), (z, batch) => { delivered.AddRange(batch.Select(e => (z, e))); return true; });
        targetCalls.BeforeCall = null;
        GhostTopologyLease after = Lease(sourceTopology, GhostLeaseRole.Relay, 7);
        Assert.True(after.FencingToken > before.FencingToken);

        string summary = string.Join(",", delivered.Select(x => $"{x.Zone}:{x.E.Kind}:f{x.E.SourceRelayFence}"));
        Assert.True(delivered.Any(x => x.Zone == 9 && x.E.SourceRelayFence == after.FencingToken),
            $"zone 9 never received the new relay's recovery snapshot in the same Tick; delivered={summary}");
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void DeliveryTakenOverBetweenTwoSnapshotRequestsInOneTickStillAnswersTheNewOwnersRequest(bool docker)
    {
        Assert.True(docker);
        string prefix = "ghost-request-" + Guid.NewGuid().ToString("N");
        using ConnectionMultiplexer raw = ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(raw, prefix, "source-manager", 7, 10, "source");
        PutZone(raw, prefix, "source6-manager", 6, 11, "source6");
        PutZone(raw, prefix, "target-manager", 8, 20, "target");
        var topology = new RedisGhostTopology(raw, prefix);
        using var source = new GatewayGhostTopologyCoordinator(topology, new RedisGatewayZoneEpochStore(raw, prefix), "gateway-source");
        DateTime now = DateTime.UtcNow;
        GhostRuntimeZoneTopologyEntry[] global =
        [
            new(new GhostZoneEpoch(7, "source-manager", 10), "source", "127.0.0.1", 9007, now.AddMinutes(1)),
            new(new GhostZoneEpoch(6, "source6-manager", 11), "source6", "127.0.0.1", 9006, now.AddMinutes(1)),
            new(new GhostZoneEpoch(8, "target-manager", 20), "target", "127.0.0.1", 9008, now.AddMinutes(1)),
        ];
        Assert.True(source.ReplaceGlobalTopology(global, now));
        // Relay leases are walked in registration order: zone 7 first, then zone 6.
        Assert.True(source.RegisterZone(7, "source-manager", "source", now));
        Assert.True(source.RegisterZone(6, "source6-manager", "source6", now));
        GhostTopologyLease relay7 = Lease(topology, GhostLeaseRole.Relay, 7);
        GhostTopologyLease relay6 = Lease(topology, GhostLeaseRole.Relay, 6);
        var targetEpoch = new GhostZoneEpoch(8, "target-manager", 20);
        GhostTopologyLease first = topology.TryAcquire(GhostLeaseRole.Delivery, targetEpoch, "gateway-b", TimeSpan.FromSeconds(30))!;
        Assert.NotNull(first);
        Assert.True(PublishRequest(topology, relay7, first, now));

        var requests = new List<GhostBusEnvelope>();
        GhostTopologyLease? second = null;
        source.Tick(now.AddMilliseconds(1), (_, _) => true, request =>
        {
            requests.Add(request);
            if (second is null)
            {
                // The target's delivery lease changes hands while the first request is being handled; the new owner
                // asks the second source zone (handled later in the same Tick) for its snapshot.
                Assert.True(raw.GetDatabase().KeyDelete($"{prefix}:{{zone-registry}}:ghost-topology:lease:Delivery:8"));
                second = topology.TryAcquire(GhostLeaseRole.Delivery, targetEpoch, "gateway-c", TimeSpan.FromSeconds(30));
                Assert.NotNull(second);
                Assert.True(second!.FencingToken > first.FencingToken);
                Assert.True(PublishRequest(topology, relay6, second, now.AddMilliseconds(1)));
            }
            return true;
        });

        Assert.NotNull(second);
        Assert.Contains(requests, x => x.SourceZoneId == 6 && x.TargetDeliveryFence == second!.FencingToken);
        GhostBusEnvelope[] bus = new RedisGhostTopology(raw, prefix).Read(8, "0-0", 1000)
            .Select(RedisGhostTopology.Parse).Select(x => x!).ToArray();
        Assert.Contains(bus, x => x.Kind == GhostEnvelopeKind.SnapshotBegin && x.SourceZoneId == 6 && x.TargetDeliveryFence == second!.FencingToken);
    }

    private static bool PublishRequest(RedisGhostTopology topology, GhostTopologyLease relay, GhostTopologyLease delivery, DateTime nowUtc) =>
        topology.TryPublishSnapshotRequest(new GhostBusEnvelope(Guid.NewGuid().ToString("N"), GhostEnvelopeKind.SnapshotRequest,
            relay.GatewayId, relay.Zone.ZoneId, relay.Zone.ZoneManagerId, relay.Zone.Generation, relay.FencingToken,
            delivery.Zone.ZoneId, delivery.Zone.ZoneManagerId, delivery.Zone.Generation, delivery.FencingToken,
            1, 1, [], nowUtc, nowUtc.AddMinutes(1)), delivery, TimeSpan.FromMilliseconds(500));

    // ---- the re-read is bounded when many envelopes do not match the memoized lease ----

    private static void AddForeignEnvelopes(Rig rig, long relayFence, Func<int, long> fenceFor, string gatewayId, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var envelope = new GhostBusEnvelope(Guid.NewGuid().ToString("N"), GhostEnvelopeKind.Update, gatewayId,
                7, "source-manager", 10, fenceFor(i), 8, "target-manager", 20, 1, 1, (ulong)(i + 1),
                JsonSerializer.SerializeToUtf8Bytes(Entity(i + 1)), rig.Now, rig.Now.AddMinutes(1));
            rig.TargetRaw.GetDatabase().StreamAdd(rig.Bus(8), "data", JsonSerializer.SerializeToUtf8Bytes(envelope));
        }
    }

    [Theory, MemberData(nameof(RedisCases))]
    public void ManyEnvelopesThatDoNotMatchTheRelayLeaseCostAtMostOneExtraRead(bool docker)
    {
        Assert.True(docker);
        foreach (string variant in new[] { "same-fence-wrong-gateway", "older-fence", "newer-fence-same-value", "ascending-newer-fences" })
        {
            using Rig rig = CreateRig();
            long real = Lease(rig.SourceTopology, GhostLeaseRole.Relay, 7).FencingToken;
            int count = 60;
            switch (variant)
            {
                case "same-fence-wrong-gateway": AddForeignEnvelopes(rig, real, _ => real, "someone-else", count); break;
                case "older-fence": AddForeignEnvelopes(rig, real, _ => real - 1, "gateway-source", count); break;
                case "newer-fence-same-value": AddForeignEnvelopes(rig, real, _ => real + 100, "gateway-source", count); break;
                default: AddForeignEnvelopes(rig, real, i => real + 1 + i, "gateway-source", count); break;
            }
            rig.TargetCalls.Reset();
            rig.Target.Tick(rig.Now.AddMilliseconds(1), (_, _) => true);
            int reads = rig.TargetCalls.Count("GetLease.sync");
            switch (variant)
            {
                case "older-fence": Assert.Equal(1, reads); break; // older than the lease: stale, never re-read
                case "ascending-newer-fences":
                    Assert.Equal(1 + GatewayGhostTopologyCoordinator.MaxLeaseRereadsPerCall, reads); break; // capped
                default: Assert.Equal(2, reads); break; // one memo fill + one re-read, however many envelopes follow
            }
        }
    }

    private static GhostTopologyLease Lease(RedisGhostTopology topology, GhostLeaseRole role, int zoneId)
    {
        Assert.True(topology.TryGetLease(role, zoneId, out GhostTopologyLease? lease));
        return lease!;
    }

    private static void PutZone(ConnectionMultiplexer connection, string prefix, string managerId, int runtimeZoneId,
        long generation, string zoneName)
    {
        long expiry = new DateTimeOffset(DateTime.UtcNow.AddMinutes(1)).ToUnixTimeMilliseconds();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { id = managerId, z = runtimeZoneId, g = generation,
            n = zoneName, ip = "127.0.0.1", p = 9000 + runtimeZoneId, e = expiry });
        connection.GetDatabase().HashSet(prefix + ":{zone-registry}:zones", managerId, json);
    }
}
