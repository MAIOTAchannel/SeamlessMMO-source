using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;
using GatewayServer.ZoneManager.V1;
using Google.Protobuf;
using Zone.ZoneManager.V1;

public sealed class ZoneRegistryStoreTests : IAsyncLifetime
{
    private RedisContainer? _container;
    private string ConnectionString => _container!.GetConnectionString();
    public async Task InitializeAsync() { _container = new RedisBuilder("redis:7-alpine").Build(); await _container.StartAsync(); }
    public async Task DisposeAsync() { if (_container != null) await _container.DisposeAsync(); }

    [Fact]
    public void MemorySnapshotIsImmutableAndGenerationGuardsMutations()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryZoneRegistryStore(() => now);
        Assert.Equal(ZoneRegistryWriteResult.Committed, store.Register("z1", 10, "field", "127.0.0.1", 9001, TimeSpan.FromSeconds(10), out ZoneRegistryEntry? zone));
        ZoneRegistrySnapshot old = store.GetSnapshot();
        Assert.Equal(ZoneRegistryWriteResult.Stale, store.Heartbeat("z1", 9, 5, TimeSpan.FromSeconds(10), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed, store.Heartbeat("z1", 10, 5, TimeSpan.FromSeconds(10), out _));
        Assert.Equal(0, old.Zones[0].PlayerCount);
        Assert.Equal(ZoneRegistryWriteResult.Stale, store.SetDrain("z1", 10, zone!.Revision, true, out _));
    }

    [Fact]
    public void MemoryRuntimeZoneIdIsUniqueExpiresAndRejectsOldGeneration()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryZoneRegistryStore(() => now);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("first", 10, "field", "10.0.0.1", 9001, 7, TimeSpan.FromSeconds(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.DuplicateRuntimeZoneId,
            store.Register("collision", 11, "field", "10.0.0.2", 9002, 7, TimeSpan.FromSeconds(1), out _));
        now = now.AddSeconds(2);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("replacement", 12, "field", "10.0.0.2", 9002, 7, TimeSpan.FromMinutes(1), out ZoneRegistryEntry? replacement));
        Assert.Equal(7, replacement!.RuntimeZoneId);
        Assert.Equal(ZoneRegistryWriteResult.NotFound,
            store.Heartbeat("first", 10, 0, TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.Stale,
            store.Heartbeat("replacement", 11, 0, TimeSpan.FromMinutes(1), out _));
        Assert.True(ZoneRuntimeTopology.IsDistributedGhostEligible(replacement));
    }

    [Fact]
    public void MemoryRuntimeLineageReusesIdentityAdvancesGenerationAndFailsClosedAtTheLimit()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryZoneRegistryStore(() => now, maximumRuntimeGeneration: 2);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.RegisterRuntime("first-proposal", "field", "10.0.0.1", 9001, 7,
                TimeSpan.FromSeconds(1), out ZoneRegistryEntry? first));
        Assert.Equal(1, first!.Generation);
        Assert.Equal(ZoneRegistryWriteResult.DuplicateRuntimeZoneId,
            store.RegisterRuntime("duplicate", "field", "10.0.0.2", 9002, 7,
                TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.LineageMismatch,
            store.RegisterRuntime("wrong-name", "zone_b", "10.0.0.2", 9002, 7,
                TimeSpan.FromMinutes(1), out _));

        now = now.AddSeconds(2);
        Assert.Equal(ZoneRegistryWriteResult.LineageMismatch,
            store.RegisterRuntime("wrong-name-after-expiry", "zone_b", "10.0.0.2", 9002, 7,
                TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.RegisterRuntime("ignored-successor-proposal", "field", "10.0.0.2", 9002, 7,
                TimeSpan.FromSeconds(1), out ZoneRegistryEntry? successor));
        Assert.Equal(first.ZoneId, successor!.ZoneId);
        Assert.Equal(2, successor.Generation);
        Assert.Equal(ZoneRegistryWriteResult.Stale,
            store.Heartbeat(first.ZoneId, first.Generation, 1, TimeSpan.FromMinutes(1), out _));

        now = now.AddSeconds(2);
        Assert.Equal(ZoneRegistryWriteResult.GenerationOverflow,
            store.RegisterRuntime("overflow", "field", "10.0.0.3", 9003, 7,
                TimeSpan.FromMinutes(1), out _));
        Assert.Empty(store.GetSnapshot().Zones);
        Assert.Equal(1, store.SweepExpiredZones());
    }

    [Fact]
    public async Task MemoryConcurrentRuntimeRegistrationCommitsOneLineageIncarnation()
    {
        var store = new InMemoryZoneRegistryStore();
        using var barrier = new Barrier(2);
        Task<(ZoneRegistryWriteResult Result, ZoneRegistryEntry? Entry)> left = Task.Run(() =>
        {
            barrier.SignalAndWait();
            ZoneRegistryWriteResult result = store.RegisterRuntime("left", "field", "10.0.0.1", 9001,
                31, TimeSpan.FromMinutes(1), out ZoneRegistryEntry? entry);
            return (result, entry);
        });
        Task<(ZoneRegistryWriteResult Result, ZoneRegistryEntry? Entry)> right = Task.Run(() =>
        {
            barrier.SignalAndWait();
            ZoneRegistryWriteResult result = store.RegisterRuntime("right", "field", "10.0.0.2", 9002,
                31, TimeSpan.FromMinutes(1), out ZoneRegistryEntry? entry);
            return (result, entry);
        });
        var results = await Task.WhenAll(left, right);
        Assert.Equal(1, results.Count(value => value.Result == ZoneRegistryWriteResult.Committed));
        Assert.Equal(1, results.Count(value => value.Result == ZoneRegistryWriteResult.DuplicateRuntimeZoneId));
        Assert.Equal(1, Assert.Single(store.GetSnapshot().Zones).Generation);
    }

    [Fact]
    public void MemoryExplicitSweepCountsOnceAndCleansReservationsAndReverseIndexes()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryZoneRegistryStore(() => now);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("expired", 1, "field", "10.0.0.1", 9001, 17,
                TimeSpan.FromSeconds(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.SelectAndReserve(new ZoneSelectionRequest("session", 1, 1, "field", "",
                new HashSet<string>(), TimeSpan.FromMinutes(1)), out _, out _));

        now = now.AddSeconds(2);
        Assert.Equal(1, store.SweepExpiredZones());
        Assert.Equal(0, store.SweepExpiredZones());
        Assert.Empty(store.GetSnapshot().Reservations);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("replacement", 2, "field", "10.0.0.1", 9001, 17,
                TimeSpan.FromMinutes(1), out _));
    }

    [Fact]
    public void MemorySnapshotRemainsLiveOnlyWithoutConsumingExplicitSweepCount()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryZoneRegistryStore(() => now);
        store.Register("expired", 1, "field", "10.0.0.1", 9001,
            TimeSpan.FromSeconds(1), out _);

        now = now.AddSeconds(2);
        Assert.Empty(store.GetSnapshot().Zones);
        Assert.Equal(1, store.SweepExpiredZones());
        Assert.Equal(0, store.SweepExpiredZones());
    }

    [Fact]
    public void RuntimeZoneIdRangeAndRequiredModeRejectInvalidOrMissingValues()
    {
        var memory = new InMemoryZoneRegistryStore();
        Assert.Throws<ArgumentException>(() => memory.Register("zero", 1, "field", "10.0.0.1", 9001, 0, TimeSpan.FromMinutes(1), out _));
        Assert.Throws<ArgumentException>(() => memory.Register("too-large", 2, "field", "10.0.0.2", 9002, 256, TimeSpan.FromMinutes(1), out _));

        string prefix = Prefix();
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString);
        var redis = new RedisZoneRegistryStore(connection, prefix);
        Assert.Throws<ArgumentException>(() => redis.Register("redis-zero", 3, "field", "10.0.0.3", 9003, 0, TimeSpan.FromMinutes(1), out _));
        Assert.Throws<ArgumentException>(() => redis.Register("redis-too-large", 4, "field", "10.0.0.4", 9004, 256, TimeSpan.FromMinutes(1), out _));

        var required = new ZoneRuntimeTopologyOptions(RequireRuntimeZoneId: true);
        Assert.False(required.AcceptsRegistration(runtimeZoneId: null));
        Assert.True(required.AcceptsRegistration(runtimeZoneId: 1));
        Assert.True(new ZoneRuntimeTopologyOptions(RequireRuntimeZoneId: false).AcceptsRegistration(runtimeZoneId: null));
    }

    [Fact]
    public async Task RedisRuntimeZoneIdIsAtomicAndCanBeReusedAfterExpiry()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer a = ConnectionMultiplexer.Connect(ConnectionString);
        using ConnectionMultiplexer b = ConnectionMultiplexer.Connect(ConnectionString);
        var first = new RedisZoneRegistryStore(a, prefix);
        var second = new RedisZoneRegistryStore(b, prefix);
        using var barrier = new Barrier(2);
        Task<ZoneRegistryWriteResult> left = Task.Run(() => { barrier.SignalAndWait(); return first.Register("left", 1, "field", "10.0.0.1", 9001, 31, TimeSpan.FromMilliseconds(150), out _); });
        Task<ZoneRegistryWriteResult> right = Task.Run(() => { barrier.SignalAndWait(); return second.Register("right", 2, "field", "10.0.0.2", 9002, 31, TimeSpan.FromMilliseconds(150), out _); });
        ZoneRegistryWriteResult[] results = await Task.WhenAll(left, right);
        Assert.Equal(1, results.Count(result => result == ZoneRegistryWriteResult.Committed));
        Assert.Equal(1, results.Count(result => result == ZoneRegistryWriteResult.DuplicateRuntimeZoneId));
        await Task.Delay(220);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            first.Register("reused", 3, "field", "10.0.0.3", 9003, 31, TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.Stale,
            second.Heartbeat("reused", 2, 0, TimeSpan.FromMinutes(1), out _));
    }

    [Fact]
    public async Task RedisRuntimeLineageSurvivesLiveExpiryAndASecondStoreConnection()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(ConnectionString);
        var first = new RedisZoneRegistryStore(firstConnection, prefix, maximumRuntimeGeneration: 2);
        var second = new RedisZoneRegistryStore(secondConnection, prefix, maximumRuntimeGeneration: 2);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            first.RegisterRuntime("first-proposal", "field", "10.0.0.1", 9001, 44,
                TimeSpan.FromMilliseconds(150), out ZoneRegistryEntry? original));
        Assert.Equal(1, original!.Generation);
        Assert.Equal(ZoneRegistryWriteResult.DuplicateRuntimeZoneId,
            second.RegisterRuntime("duplicate", "field", "10.0.0.2", 9002, 44,
                TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.LineageMismatch,
            second.RegisterRuntime("wrong-name", "zone_b", "10.0.0.2", 9002, 44,
                TimeSpan.FromMinutes(1), out _));

        await Task.Delay(220);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            second.RegisterRuntime("ignored-successor-proposal", "field", "10.0.0.2", 9002, 44,
                TimeSpan.FromMilliseconds(150), out ZoneRegistryEntry? successor));
        Assert.Equal(original.ZoneId, successor!.ZoneId);
        Assert.Equal(2, successor.Generation);
        Assert.Equal(ZoneRegistryWriteResult.Stale,
            first.Heartbeat(original.ZoneId, original.Generation, 1, TimeSpan.FromMinutes(1), out _));

        await Task.Delay(220);
        Assert.Equal(ZoneRegistryWriteResult.GenerationOverflow,
            first.RegisterRuntime("overflow", "field", "10.0.0.3", 9003, 44,
                TimeSpan.FromMinutes(1), out _));
        Assert.Empty(second.GetSnapshot().Zones);
        Assert.Equal(1, second.SweepExpiredZones());
    }

    [Fact]
    public async Task RedisConcurrentRuntimeLineageRegistrationCommitsOnlyOneIncarnation()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(ConnectionString);
        var first = new RedisZoneRegistryStore(firstConnection, prefix);
        var second = new RedisZoneRegistryStore(secondConnection, prefix);
        using var barrier = new Barrier(2);
        Task<ZoneRegistryWriteResult> left = Task.Run(() =>
        {
            barrier.SignalAndWait();
            return first.RegisterRuntime("left", "field", "10.0.0.1", 9001, 45,
                TimeSpan.FromMinutes(1), out _);
        });
        Task<ZoneRegistryWriteResult> right = Task.Run(() =>
        {
            barrier.SignalAndWait();
            return second.RegisterRuntime("right", "field", "10.0.0.2", 9002, 45,
                TimeSpan.FromMinutes(1), out _);
        });
        ZoneRegistryWriteResult[] results = await Task.WhenAll(left, right);
        Assert.Equal(1, results.Count(value => value == ZoneRegistryWriteResult.Committed));
        Assert.Equal(1, results.Count(value => value == ZoneRegistryWriteResult.DuplicateRuntimeZoneId));
        Assert.Equal(1, Assert.Single(first.GetSnapshot().Zones).Generation);
    }

    [Fact]
    public void RuntimeHeartbeatRequiresTheExactCallerGenerationAndNeverFallsBackByIp()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryZoneRegistryStore(() => now);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.RegisterRuntime("stable", "field", "10.0.0.1", 9001, 51,
                TimeSpan.FromSeconds(1), out ZoneRegistryEntry? first));
        Assert.False(ZoneHeartbeat.TryApply(store, first!.ZoneId, 0, first.Ip, 1, TimeSpan.FromMinutes(1)));
        Assert.False(ZoneHeartbeat.TryApply(store, first.ZoneId, first.Generation + 1,
            first.Ip, 1, TimeSpan.FromMinutes(1)));
        Assert.False(ZoneHeartbeat.TryApply(store, null, first.Generation,
            first.Ip, 1, TimeSpan.FromMinutes(1)));
        Assert.True(ZoneHeartbeat.TryApply(store, first.ZoneId, first.Generation,
            first.Ip, 1, TimeSpan.FromSeconds(1)));

        now = now.AddSeconds(2);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.RegisterRuntime("ignored", "field", "10.0.0.1", 9001, 51,
                TimeSpan.FromMinutes(1), out ZoneRegistryEntry? successor));
        Assert.Equal(first.ZoneId, successor!.ZoneId);
        Assert.False(ZoneHeartbeat.TryApply(store, first.ZoneId, first.Generation,
            first.Ip, 2, TimeSpan.FromMinutes(1)));
        Assert.True(ZoneHeartbeat.TryApply(store, successor.ZoneId, successor.Generation,
            successor.Ip, 2, TimeSpan.FromMinutes(1)));

        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("legacy", 77, "legacy", "10.0.0.1", 9002,
                TimeSpan.FromMinutes(1), out ZoneRegistryEntry? legacy));
        Assert.True(ZoneHeartbeat.TryApply(store, null, 0, legacy!.Ip, 3, TimeSpan.FromMinutes(1)));
        Assert.Equal(3, store.GetSnapshot().Zones.Single(value => value.ZoneId == legacy.ZoneId).PlayerCount);
    }

    [Fact]
    public async Task RedisConcurrentExplicitSweepCountsOnceAndCleansOwnedIndexesAndReservations()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer a = ConnectionMultiplexer.Connect(ConnectionString);
        using ConnectionMultiplexer b = ConnectionMultiplexer.Connect(ConnectionString);
        var first = new RedisZoneRegistryStore(a, prefix);
        var second = new RedisZoneRegistryStore(b, prefix);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            first.Register("expired", 1, "field", "10.0.0.1", 9001, 19,
                TimeSpan.FromMilliseconds(150), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            first.SelectAndReserve(new ZoneSelectionRequest("session", 1, 1, "field", "",
                new HashSet<string>(), TimeSpan.FromMinutes(1)), out _, out _));
        await Task.Delay(220);
        Assert.Empty(second.GetSnapshot().Zones);
        Assert.Empty(second.GetSnapshot().Reservations);

        using var barrier = new Barrier(2);
        Task<int> left = Task.Run(() => { barrier.SignalAndWait(); return first.SweepExpiredZones(); });
        Task<int> right = Task.Run(() => { barrier.SignalAndWait(); return second.SweepExpiredZones(); });
        int[] counts = await Task.WhenAll(left, right);

        Assert.Equal(1, counts.Sum());
        Assert.Equal(1, counts.Count(count => count == 0));
        Assert.Empty(first.GetSnapshot().Reservations);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            second.Register("replacement", 2, "field", "10.0.0.1", 9001, 19,
                TimeSpan.FromMinutes(1), out _));
    }

    [Fact]
    public void LegacyRuntimeZoneJsonRemainsReadableButIsNotDistributedGhostEligible()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString);
        IDatabase database = connection.GetDatabase();
        long expiry = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds();
        string root = prefix + ":{zone-registry}";
        database.HashSet(root + ":zones", "legacy", $"{{\"id\":\"legacy\",\"g\":4,\"r\":1,\"n\":\"field\",\"ip\":\"10.0.0.4\",\"p\":9004,\"pc\":0,\"d\":false,\"e\":{expiry}}}");
        database.HashSet(root + ":endpoints", "10.0.0.4:9004", "legacy");
        database.SortedSetAdd(root + ":zone-expiry", "legacy", expiry);
        var store = new RedisZoneRegistryStore(connection, prefix);
        ZoneRegistryEntry entry = Assert.Single(store.GetSnapshot().Zones);
        Assert.Null(entry.RuntimeZoneId);
        Assert.False(ZoneRuntimeTopology.IsDistributedGhostEligible(entry));
    }

    [Fact]
    public void RuntimeZoneProtoAndGatewayTopologyRoundTrip()
    {
        var request = new RegisterRequest { ZoneName = "field", Port = 9001, RuntimeZoneId = 21 };
        RegisterRequest parsedRequest = RegisterRequest.Parser.ParseFrom(request.ToByteArray());
        Assert.True(parsedRequest.HasRuntimeZoneId);
        Assert.Equal(21, parsedRequest.RuntimeZoneId);
        RegisterRequest legacy = RegisterRequest.Parser.ParseFrom(new RegisterRequest { ZoneName = "field", Port = 9001 }.ToByteArray());
        Assert.False(legacy.HasRuntimeZoneId);
        var heartbeat = new UpdateStatusRequest { PlayerCount = 3, ZoneGeneration = 17 };
        UpdateStatusRequest parsedHeartbeat = UpdateStatusRequest.Parser.ParseFrom(heartbeat.ToByteArray());
        Assert.Equal(3, parsedHeartbeat.PlayerCount);
        Assert.Equal(17, parsedHeartbeat.ZoneGeneration);
        Assert.Equal(0, UpdateStatusRequest.Parser.ParseFrom(
            new UpdateStatusRequest { PlayerCount = 4 }.ToByteArray()).ZoneGeneration);

        var reply = new RuntimeZoneTopologyReply();
        reply.Zones.Add(new RuntimeZoneTopologyEntry { ManagerZoneId = "manager", RuntimeZoneId = 21, Generation = 9, ZoneName = "field", Ip = "10.0.0.1", Port = 9001, ExpiresUnixTimeMs = 1234 });
        RuntimeZoneTopologyReply parsedReply = RuntimeZoneTopologyReply.Parser.ParseFrom(reply.ToByteArray());
        RuntimeZoneTopologyEntry entry = Assert.Single(parsedReply.Zones);
        Assert.Equal("manager", entry.ManagerZoneId);
        Assert.Equal(21, entry.RuntimeZoneId);
    }

    // drain 中のインスタンスは割当候補から外れ、undrain で戻る（deploy/README.md の drain 節）。
    // 同名ゾーンが drain 中の 1 つだけなら NoCandidate で fail-closed にし、退避転送を別 instance へ回す。
    [Fact]
    public void MemoryDrainExcludesTheZoneFromSelectionAndUndrainRestoresIt()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryZoneRegistryStore(() => now);
        AssertDrainRoundTrip(store, store);
    }

    [Fact]
    public void RedisDrainExcludesTheZoneFromSelectionAndUndrainRestoresIt()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer a = ConnectionMultiplexer.Connect(ConnectionString);
        using ConnectionMultiplexer b = ConnectionMultiplexer.Connect(ConnectionString);
        AssertDrainRoundTrip(new RedisZoneRegistryStore(a, prefix), new RedisZoneRegistryStore(b, prefix));
    }

    private static void AssertDrainRoundTrip(IZoneRegistryStore operatorStore, IZoneRegistryStore gatewayStore)
    {
        Assert.Equal(ZoneRegistryWriteResult.Committed, operatorStore.Register("draining", 10, "field", "10.0.0.1", 9001, TimeSpan.FromMinutes(1), out ZoneRegistryEntry? draining));
        Assert.Equal(ZoneRegistryWriteResult.Committed, operatorStore.Register("sibling", 11, "field", "10.0.0.2", 9002, TimeSpan.FromMinutes(1), out _));
        // sibling に既存の在席を載せ、負荷分散だけなら draining が選ばれる状態にする。
        Assert.Equal(ZoneRegistryWriteResult.Committed, operatorStore.Heartbeat("sibling", 11, 5, TimeSpan.FromMinutes(1), out _));

        Assert.Equal(ZoneRegistryWriteResult.Committed, operatorStore.SetDrain("draining", 10, draining!.Revision, true, out ZoneRegistryEntry? drained));
        Assert.True(drained!.DrainRequested);
        Assert.True(gatewayStore.TryGet("draining", out ZoneRegistryEntry? seen) && seen!.DrainRequested,
            "別接続からも drain 状態が読めること（ゾーンサーバーのポーリングと同じ経路）。");
        long queryVersion = 1;
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(ZoneRegistryWriteResult.Committed, gatewayStore.SelectAndReserve(
                new ZoneSelectionRequest("session-" + i, 1, queryVersion++, "field", "", new HashSet<string>(), TimeSpan.FromMinutes(1)), out ZoneRegistryEntry? zone, out _));
            Assert.Equal("sibling", zone!.ZoneId);
        }
        // draining を退避元として除外すると候補が無くなる: 退避先が無い drain はここで止まり、無駄な転送を出さない。
        Assert.Equal(ZoneRegistryWriteResult.NoCandidate, gatewayStore.SelectAndReserve(
            new ZoneSelectionRequest("evacuee", 1, queryVersion++, "field", "", new HashSet<string> { "sibling" }, TimeSpan.FromMinutes(1)), out _, out _));

        // 古い revision の undrain は Stale。最新 revision でだけ取り消せる。
        Assert.Equal(ZoneRegistryWriteResult.Stale, operatorStore.SetDrain("draining", 10, draining.Revision, false, out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed, operatorStore.SetDrain("draining", 10, drained.Revision, false, out ZoneRegistryEntry? restored));
        Assert.False(restored!.DrainRequested);
        Assert.Equal(ZoneRegistryWriteResult.Committed, gatewayStore.SelectAndReserve(
            new ZoneSelectionRequest("after-undrain", 1, queryVersion++, "field", "", new HashSet<string>(), TimeSpan.FromMinutes(1)), out ZoneRegistryEntry? back, out _));
        Assert.Equal("draining", back!.ZoneId);
    }

    [Fact]
    public void RedisSeparateConnectionsEnforceDuplicateRegistrationAndDrainRevision()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer a = ConnectionMultiplexer.Connect(ConnectionString);
        using ConnectionMultiplexer b = ConnectionMultiplexer.Connect(ConnectionString);
        var first = new RedisZoneRegistryStore(a, prefix); var second = new RedisZoneRegistryStore(b, prefix);
        Assert.Equal(ZoneRegistryWriteResult.Committed, first.Register("z1", 10, "field", "10.0.0.1", 9001, TimeSpan.FromSeconds(5), out ZoneRegistryEntry? z1));
        Assert.Equal(ZoneRegistryWriteResult.DuplicateZoneId, second.Register("z1", 11, "field", "10.0.0.2", 9002, TimeSpan.FromSeconds(5), out _));
        Assert.Equal(ZoneRegistryWriteResult.DuplicateEndpoint, second.Register("z2", 12, "field", "10.0.0.1", 9001, TimeSpan.FromSeconds(5), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed, second.Heartbeat("z1", 10, 3, TimeSpan.FromSeconds(5), out ZoneRegistryEntry? renewed));
        Assert.Equal(ZoneRegistryWriteResult.Stale, first.Heartbeat("z1", 9, 9, TimeSpan.FromSeconds(5), out _));
        Assert.Equal(ZoneRegistryWriteResult.Stale, first.SetDrain("z1", 10, z1!.Revision, true, out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed, first.SetDrain("z1", 10, renewed!.Revision, true, out _));
    }

    [Fact]
    public async Task RedisConcurrentReservationsBalanceAndOldReleaseCannotDeleteNewAssignment()
    {
        string prefix = Prefix();
        using ConnectionMultiplexer a = ConnectionMultiplexer.Connect(ConnectionString);
        using ConnectionMultiplexer b = ConnectionMultiplexer.Connect(ConnectionString);
        var first = new RedisZoneRegistryStore(a, prefix); var second = new RedisZoneRegistryStore(b, prefix);
        first.Register("z1", 1, "field", "10.0.0.1", 9001, TimeSpan.FromSeconds(5), out _);
        first.Register("z2", 2, "field", "10.0.0.2", 9002, TimeSpan.FromSeconds(5), out _);
        ZoneSelectionRequest Request(string session, long generation) => new(session, 0, generation, "", "", new HashSet<string>(), TimeSpan.FromSeconds(5));
        Task<(ZoneRegistryWriteResult Result, string? Zone)> left = Task.Run(() => { var r=first.SelectAndReserve(Request("s1",1),out ZoneRegistryEntry? z,out _); return (r,z?.ZoneId); });
        Task<(ZoneRegistryWriteResult Result, string? Zone)> right = Task.Run(() => { var r=second.SelectAndReserve(Request("s2",1),out ZoneRegistryEntry? z,out _); return (r,z?.ZoneId); });
        var selected = await Task.WhenAll(left, right);
        Assert.All(selected, x => Assert.Equal(ZoneRegistryWriteResult.Committed, x.Result));
        Assert.Equal(2, selected.Select(x => x.Zone).Distinct().Count());
        Assert.Equal(ZoneRegistryWriteResult.Committed, second.SelectAndReserve(Request("s1",2), out _, out _));
        Assert.False(first.ReleaseReservation("s1",0,1));
        Assert.True(second.ReleaseReservation("s1",0,2));
    }

    [Fact]
    public async Task RedisHeartbeatRenewalSurvivesOldExpiryAndExpectedExpiryProtectsCleanup()
    {
        string prefix = Prefix(); using ConnectionMultiplexer c = ConnectionMultiplexer.Connect(ConnectionString);
        var store = new RedisZoneRegistryStore(c,prefix);
        store.Register("z",1,"field","10.0.0.1",9001,TimeSpan.FromMilliseconds(400),out ZoneRegistryEntry? original);
        await Task.Delay(150);
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.Heartbeat("z",1,1,TimeSpan.FromSeconds(2),out ZoneRegistryEntry? renewed));
        await Task.Delay(350);
        Assert.False(store.RemoveExpired("z",1,original!.ExpiresUtc));
        Assert.True(store.TryGet("z",out ZoneRegistryEntry? current));
        Assert.Equal(renewed!.ExpiresUtc,current.ExpiresUtc);

        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("expired-endpoint", 2, "field", "10.0.0.2", 9002,
                TimeSpan.FromMilliseconds(100), out _));
        await Task.Delay(150);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("replacement", 3, "field", "10.0.0.2", 9002,
                TimeSpan.FromSeconds(1), out _));
    }

    [Fact]
    public async Task RedisNewZoneGenerationAndPeriodicSnapshotCleanupRemoveOldReservations()
    {
        string prefix = Prefix(); using ConnectionMultiplexer c = ConnectionMultiplexer.Connect(ConnectionString);
        var store = new RedisZoneRegistryStore(c, prefix);
        ZoneSelectionRequest Request(string session, long generation, TimeSpan ttl)
            => new(session, 0, generation, "", "", new HashSet<string>(), ttl);

        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("same-zone", 1, "field", "10.0.0.1", 9001,
                TimeSpan.FromMilliseconds(150), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.SelectAndReserve(Request("old-session", 1, TimeSpan.FromSeconds(5)), out _,
                out ZoneAssignmentReservation? oldReservation));
        Assert.Equal(1, oldReservation!.ZoneGeneration);
        await Task.Delay(200);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.Register("same-zone", 2, "field", "10.0.0.1", 9001,
                TimeSpan.FromSeconds(5), out _));
        Assert.Empty(store.GetSnapshot().Reservations);

        Assert.Equal(ZoneRegistryWriteResult.Committed,
            store.SelectAndReserve(Request("short-reservation", 2, TimeSpan.FromMilliseconds(100)), out _, out _));
        await Task.Delay(150);
        Assert.Empty(store.GetSnapshot().Reservations);
    }

    [Fact]
    public void MemoryReservationUsesOwnerFenceThenQueryVersionAndLegacyAutoVersion()
    {
        DateTime now=DateTime.UtcNow;var store=new InMemoryZoneRegistryStore(()=>now);
        store.Register("z",1,"field","10.0.0.1",9001,TimeSpan.FromMinutes(1),out _);
        ZoneSelectionRequest Request(long owner,long version,string session="session")=>new(session,owner,version,"","",new HashSet<string>(),TimeSpan.FromMinutes(1));
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(Request(10,2),out _,out ZoneAssignmentReservation? first));
        Assert.Equal(ZoneRegistryWriteResult.Stale,store.SelectAndReserve(Request(10,1),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(Request(10,2),out _,out ZoneAssignmentReservation? same));
        Assert.Equal(first,same);
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(Request(11,2),out _,out ZoneAssignmentReservation? newerOwner));
        Assert.Equal(ZoneRegistryWriteResult.Stale,store.SelectAndReserve(Request(10,999),out _,out _));
        Assert.False(store.ReleaseReservation("session",10,2));
        Assert.True(store.ReleaseReservation("session",newerOwner!.OwnerFencingToken,newerOwner.QueryVersion));

        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(Request(0,0,"legacy"),out _,out ZoneAssignmentReservation? legacy));
        Assert.True(legacy!.QueryVersion>0);Assert.Equal(0,legacy.OwnerFencingToken);
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(Request(0,0,"legacy"),out _,out ZoneAssignmentReservation? nextLegacy));
        Assert.True(nextLegacy!.QueryVersion>legacy.QueryVersion);
        Assert.True(store.ReleaseReservation("legacy",nextLegacy.OwnerFencingToken,nextLegacy.QueryVersion));
    }

    [Fact]
    public void MemoryWatermarkSurvivesReleaseAndNoCandidateUntilTtlExpires()
    {
        DateTime now=DateTime.UtcNow;var store=new InMemoryZoneRegistryStore(()=>now);
        ZoneSelectionRequest Request(long version)=>new("session",10,version,"","",new HashSet<string>(),TimeSpan.FromSeconds(10));
        Assert.Equal(ZoneRegistryWriteResult.NoCandidate,store.SelectAndReserve(Request(2),out _,out _));
        store.Register("z",1,"field","10.0.0.1",9001,TimeSpan.FromMinutes(1),out _);
        Assert.Equal(ZoneRegistryWriteResult.Stale,store.SelectAndReserve(Request(1),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Stale,store.SelectAndReserve(Request(2),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(Request(3),out _,out ZoneAssignmentReservation? current));
        Assert.Equal(3,current!.QueryVersion);
        Assert.True(store.ReleaseReservation("session",10,3));
        Assert.Equal(ZoneRegistryWriteResult.Stale,store.SelectAndReserve(Request(2),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Stale,store.SelectAndReserve(Request(3),out _,out _));
        now=now.AddSeconds(11);
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(Request(3),out _,out _));
    }

    [Fact]
    public async Task RedisOutOfOrderOwnersConvergeOnLexicographicallyNewestFence()
    {
        string prefix=Prefix();using ConnectionMultiplexer a=ConnectionMultiplexer.Connect(ConnectionString);using ConnectionMultiplexer b=ConnectionMultiplexer.Connect(ConnectionString);
        var first=new RedisZoneRegistryStore(a,prefix);var second=new RedisZoneRegistryStore(b,prefix);
        first.Register("z",1,"field","10.0.0.1",9001,TimeSpan.FromMinutes(1),out _);
        ZoneSelectionRequest Request(long owner,long version)=>new("session",owner,version,"","",new HashSet<string>(),TimeSpan.FromMinutes(1));
        using var barrier=new Barrier(2);
        Task<ZoneRegistryWriteResult> one=Task.Run(()=>{barrier.SignalAndWait();return first.SelectAndReserve(Request(20,50),out _,out _);});
        Task<ZoneRegistryWriteResult> two=Task.Run(()=>{barrier.SignalAndWait();return second.SelectAndReserve(Request(21,1),out _,out _);});
        await Task.WhenAll(one,two);
        Assert.Equal(ZoneRegistryWriteResult.Committed,await two);
        Assert.Contains(await one,new[]{ZoneRegistryWriteResult.Committed,ZoneRegistryWriteResult.Stale});
        Assert.True(first.TryGetReservation("session",out ZoneAssignmentReservation? current));
        Assert.Equal(21,current.OwnerFencingToken);Assert.Equal(1,current.QueryVersion);
        Assert.Equal(ZoneRegistryWriteResult.Stale,second.SelectAndReserve(Request(20,51),out _,out _));
        Assert.False(first.ReleaseReservation("session",20,50));
        Assert.True(second.ReleaseReservation("session",21,1));
    }

    [Fact]
    public async Task RedisWatermarkRejectsReplayAfterReleaseAndNoCandidateAcrossConnections()
    {
        string prefix=Prefix();using ConnectionMultiplexer a=ConnectionMultiplexer.Connect(ConnectionString);using ConnectionMultiplexer b=ConnectionMultiplexer.Connect(ConnectionString);
        var first=new RedisZoneRegistryStore(a,prefix);var second=new RedisZoneRegistryStore(b,prefix);
        ZoneSelectionRequest Request(long version)=>new("session",30,version,"","",new HashSet<string>(),TimeSpan.FromMinutes(1));
        Assert.Equal(ZoneRegistryWriteResult.NoCandidate,first.SelectAndReserve(Request(5),out _,out _));
        second.Register("z",1,"field","10.0.0.1",9001,TimeSpan.FromMinutes(1),out _);
        Assert.Equal(ZoneRegistryWriteResult.Stale,second.SelectAndReserve(Request(4),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Stale,second.SelectAndReserve(Request(5),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,second.SelectAndReserve(Request(6),out _,out ZoneAssignmentReservation? firstReservation));
        Assert.Equal(ZoneRegistryWriteResult.Committed,first.SelectAndReserve(Request(6),out _,out ZoneAssignmentReservation? sameReservation));
        Assert.Equal(firstReservation,sameReservation);
        Assert.True(first.ReleaseReservation("session",30,6));
        Assert.Equal(ZoneRegistryWriteResult.Stale,second.SelectAndReserve(Request(5),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Stale,second.SelectAndReserve(Request(6),out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,second.SelectAndReserve(Request(7),out _,out _));

        var almostMax=new ZoneSelectionRequest("wide-fence",long.MaxValue-1,1,"","",new HashSet<string>(),TimeSpan.FromMinutes(1));
        Assert.Equal(ZoneRegistryWriteResult.Committed,first.SelectAndReserve(almostMax,out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,second.SelectAndReserve(almostMax with { OwnerFencingToken=long.MaxValue },out _,out ZoneAssignmentReservation? maxFence));
        Assert.Equal(long.MaxValue,maxFence!.OwnerFencingToken);
        Assert.Equal(ZoneRegistryWriteResult.Stale,first.SelectAndReserve(almostMax,out _,out _));
        var almostMaxQuery=new ZoneSelectionRequest("wide-query",50,long.MaxValue-1,"","",new HashSet<string>(),TimeSpan.FromMinutes(1));
        Assert.Equal(ZoneRegistryWriteResult.Committed,first.SelectAndReserve(almostMaxQuery,out _,out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed,second.SelectAndReserve(almostMaxQuery with { QueryVersion=long.MaxValue },out _,out ZoneAssignmentReservation? maxQuery));
        Assert.Equal(long.MaxValue,maxQuery!.QueryVersion);
        Assert.Equal(ZoneRegistryWriteResult.Stale,first.SelectAndReserve(almostMaxQuery,out _,out _));

        ZoneSelectionRequest Legacy()=>new("legacy",0,0,"","",new HashSet<string>(),TimeSpan.FromMinutes(1));
        Assert.Equal(ZoneRegistryWriteResult.Committed,first.SelectAndReserve(Legacy(),out _,out ZoneAssignmentReservation? legacy));
        Assert.Equal(ZoneRegistryWriteResult.Committed,second.SelectAndReserve(Legacy(),out _,out ZoneAssignmentReservation? nextLegacy));
        Assert.True(nextLegacy!.QueryVersion>legacy!.QueryVersion);
        Assert.True(first.ReleaseReservation("legacy",nextLegacy.OwnerFencingToken,nextLegacy.QueryVersion));

        var expiring=new ZoneSelectionRequest("expiring",40,1,"missing","",new HashSet<string>(),TimeSpan.FromMilliseconds(100));
        Assert.Equal(ZoneRegistryWriteResult.NoCandidate,first.SelectAndReserve(expiring,out _,out _));
        await Task.Delay(150);
        var afterExpiry=expiring with { PreferredZoneName="", ReservationTtl=TimeSpan.FromMinutes(1) };
        Assert.Equal(ZoneRegistryWriteResult.Committed,second.SelectAndReserve(afterExpiry,out _,out _));
    }

    [Theory]
    [InlineData(null,null,true)]
    [InlineData("1","1",true)]
    [InlineData("1",null,false)]
    [InlineData(null,"1",false)]
    [InlineData("0","1",false)]
    [InlineData("1","0",false)]
    [InlineData("-1","1",false)]
    [InlineData("1","-1",false)]
    [InlineData("x","1",false)]
    [InlineData("1","9223372036854775808",false)]
    public void QueryFenceMetadataRequiresEitherNoHeadersOrTwoPositiveInt64Values(string? owner,string? version,bool expected)
    {
        Assert.Equal(expected,ZoneQueryFenceMetadata.TryParse(owner,version,out long parsedOwner,out long parsedVersion));
        if (owner is null && version is null) { Assert.Equal(0,parsedOwner);Assert.Equal(0,parsedVersion); }
    }

    [Fact]
    public void LegacyReleaseUsesCurrentAutoNumberedReservationButPartialMetadataCannotRelease()
    {
        var store=new InMemoryZoneRegistryStore();
        store.Register("z",1,"field","10.0.0.1",9001,TimeSpan.FromMinutes(1),out _);
        var request=new ZoneSelectionRequest("legacy",0,0,"","",new HashSet<string>(),TimeSpan.FromMinutes(1));
        Assert.Equal(ZoneRegistryWriteResult.Committed,store.SelectAndReserve(request,out _,out _));
        Assert.False(ZoneReservationRelease.TryRelease(store,"legacy","1",null));
        Assert.True(store.TryGetReservation("legacy",out _));
        Assert.True(ZoneReservationRelease.TryRelease(store,"legacy",null,null));
        Assert.False(store.TryGetReservation("legacy",out _));
    }

    private static string Prefix() => "zone-registry-it-" + Guid.NewGuid().ToString("N");
}
