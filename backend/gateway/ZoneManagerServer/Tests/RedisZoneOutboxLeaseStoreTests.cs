using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

public sealed class RedisZoneOutboxLeaseStoreTests : IAsyncLifetime
{
    private RedisContainer? _container;
    private string ConnectionString => _container!.GetConnectionString();
    public async Task InitializeAsync() { _container = new RedisBuilder("redis:7-alpine").Build(); await _container.StartAsync(); }
    public async Task DisposeAsync() { if (_container is not null) await _container.DisposeAsync(); }

    [Fact]
    public async Task ActiveIsExclusive_ReplayIsStable_AndTupleCasGuardsRenewRelease()
    {
        using ConnectionMultiplexer a = ConnectionMultiplexer.Connect(ConnectionString); using ConnectionMultiplexer b = ConnectionMultiplexer.Connect(ConnectionString);
        string prefix = "lease-" + Guid.NewGuid().ToString("N"); Seed(a, prefix, "zone-a", 11);
        var first = new RedisZoneOutboxLeaseStore(a, prefix); var second = new RedisZoneOutboxLeaseStore(b, prefix); ZoneOutboxLeaseIdentity id = Identity("zone-a", 11);
        string holder = Guid.NewGuid().ToString("N"), request = Guid.NewGuid().ToString("N");
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, first.Acquire(holder, request, id, ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(2), out ZoneOutboxLease? lease));
        Assert.Equal(ZoneOutboxLeaseResult.Replay, second.Acquire(holder, request, id, ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(2), out ZoneOutboxLease? replay));
        Assert.Equal(lease!.FencingToken, replay!.FencingToken);
        Assert.Equal(ZoneOutboxLeaseResult.Conflict, second.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), id, ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(2), out _));
        Assert.False(first.Renew(lease with { FencingToken = lease.FencingToken + 1 }, TimeSpan.FromSeconds(2), out _));
        Assert.False(first.Release(lease with { RequestId = Guid.NewGuid().ToString("N") }));
        Assert.True(first.Renew(lease, TimeSpan.FromSeconds(2), out ZoneOutboxLease? renewed));
        Assert.True(first.Release(renewed!));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task LiveGenerationRejectsRecovery_ExpiryAllowsRecoveryAndFencesOldActive()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N"); Seed(connection, prefix, "zone-b", 22, TimeSpan.FromMilliseconds(120));
        var store = new RedisZoneOutboxLeaseStore(connection, prefix); ZoneOutboxLeaseIdentity old = Identity("zone-b", 22);
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), old, ZoneOutboxLeaseMode.Active, TimeSpan.FromMilliseconds(100), out ZoneOutboxLease? active));
        Assert.Equal(ZoneOutboxLeaseResult.Conflict, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), old, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(1), out _));
        await Task.Delay(180);
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), old, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(1), out _));
        Assert.False(store.Renew(active!, TimeSpan.FromSeconds(1), out _));
    }

    [Fact]
    public async Task RecoveryReplaysItsOwnTupleConflictsForForeignHolderAndOnlyFencesNonLiveActive()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N"); Seed(connection, prefix, "zone-recovery", 51, TimeSpan.FromMilliseconds(120));
        RedisZoneOutboxLeaseStore store = new(connection, prefix); ZoneOutboxLeaseIdentity identity = Identity("zone-recovery", 51);
        string activeHolder = Guid.NewGuid().ToString("N"), activeRequest = Guid.NewGuid().ToString("N");
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(activeHolder, activeRequest, identity, ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(1), out ZoneOutboxLease? active));
        Assert.Equal(ZoneOutboxLeaseResult.Conflict, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), identity, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(1), out _));
        await Task.Delay(180);
        Assert.Equal(ZoneOutboxLeaseResult.Replay, store.Acquire(activeHolder, activeRequest, identity, ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(1), out ZoneOutboxLease? activeReplay));
        Assert.Equal(active!.FencingToken, activeReplay!.FencingToken);
        string recoveryHolder = Guid.NewGuid().ToString("N"), recoveryRequest = Guid.NewGuid().ToString("N");
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(recoveryHolder, recoveryRequest, identity, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(1), out ZoneOutboxLease? recovered));
        Assert.Equal(ZoneOutboxLeaseResult.Replay, store.Acquire(recoveryHolder, recoveryRequest, identity, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(1), out ZoneOutboxLease? replay));
        Assert.Equal(recovered!.FencingToken, replay!.FencingToken);
        Assert.Equal(ZoneOutboxLeaseResult.Conflict, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), identity, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(1), out _));
        Assert.False(store.Renew(active!, TimeSpan.FromSeconds(1), out _));
    }

    [Fact]
    public async Task RenewRequiresItsModeSpecificRegistryStateAtTheRedisTimeOfCas()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N");
        RedisZoneOutboxLeaseStore store = new(connection, prefix); RedisZoneRegistryStore registry = new(connection, prefix);
        ZoneOutboxLeaseIdentity activeIdentity = Identity("zone-renew-active", 61);
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(activeIdentity.ZoneId, 61, "field", "127.0.0.1", 9101, TimeSpan.FromMilliseconds(120), out _));
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), activeIdentity, ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(2), out ZoneOutboxLease? active));
        await Task.Delay(180);
        Assert.False(store.Renew(active!, TimeSpan.FromSeconds(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(activeIdentity.ZoneId, 62, "field", "127.0.0.1", 9101, TimeSpan.FromMinutes(1), out _));
        Assert.False(store.Renew(active!, TimeSpan.FromSeconds(1), out _));

        ZoneOutboxLeaseIdentity recoveryIdentity = Identity("zone-renew-recovery", 71);
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(recoveryIdentity.ZoneId, 71, "field", "127.0.0.1", 9102, TimeSpan.FromMilliseconds(120), out _));
        await Task.Delay(180);
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), recoveryIdentity, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(2), out ZoneOutboxLease? recovery));
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(recoveryIdentity.ZoneId, 71, "field", "127.0.0.1", 9102, TimeSpan.FromMinutes(1), out _));
        Assert.False(store.Renew(recovery!, TimeSpan.FromSeconds(1), out _));
    }

    [Fact]
    public void IdentityFieldIsUnambiguousAndValidatesStrictUtf8ByteBounds()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N"); RedisZoneRegistryStore registry = new(connection, prefix); RedisZoneOutboxLeaseStore store = new(connection, prefix);
        ZoneOutboxLeaseIdentity first = new("a|1", 2, "u", 1, "11111111-1111-1111-1111-111111111111");
        ZoneOutboxLeaseIdentity second = new("a", 1, "2|u", 1, "11111111-1111-1111-1111-111111111111");
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(first.ZoneId, first.RuntimeGeneration, "field", "127.0.0.1", 9201, TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(second.ZoneId, second.RuntimeGeneration, "field", "127.0.0.1", 9202, TimeSpan.FromMinutes(1), out _));
        string holder = Guid.NewGuid().ToString("N"), request = Guid.NewGuid().ToString("N");
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(holder, request, first, ZoneOutboxLeaseMode.Active, TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(holder, request, second, ZoneOutboxLeaseMode.Active, TimeSpan.FromMinutes(1), out _));

        string bytes128 = new string('あ', 42) + "ab";
        ZoneOutboxLeaseIdentity multibyte = new(bytes128, 3, bytes128, 1, "22222222-2222-2222-2222-222222222222");
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(multibyte.ZoneId, multibyte.RuntimeGeneration, "field", "127.0.0.1", 9203, TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), multibyte, ZoneOutboxLeaseMode.Active, TimeSpan.FromMinutes(1), out _));
        ZoneOutboxLeaseIdentity overlong = new(new string('あ', 43), 4, "user", 1, "33333333-3333-3333-3333-333333333333");
        Assert.Equal(ZoneOutboxLeaseResult.Invalid, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), overlong, ZoneOutboxLeaseMode.Active, TimeSpan.FromMinutes(1), out _));
        ZoneOutboxLeaseIdentity invalidSurrogate = new("\ud800", 5, "user", 1, "44444444-4444-4444-4444-444444444444");
        Assert.Equal(ZoneOutboxLeaseResult.Invalid, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), invalidSurrogate, ZoneOutboxLeaseMode.Active, TimeSpan.FromMinutes(1), out _));
        ZoneOutboxLeaseIdentity lossyGeneration = new("zone-lossy", 9_007_199_254_740_993L, "user", 1, "55555555-5555-5555-5555-555555555555");
        Assert.Equal(ZoneOutboxLeaseResult.Invalid, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), lossyGeneration, ZoneOutboxLeaseMode.Active, TimeSpan.FromMinutes(1), out _));
    }

    [Fact]
    public void CounterKeepsIntegerPrecisionAboveTwoToThe53AndOverflowFailsClosed()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N"); Seed(connection, prefix, "zone-c", 33);
        IDatabase db = connection.GetDatabase(); db.StringSet(prefix + ":{zone-registry}:outbox-fencing-counter", "9007199254740992");
        var store = new RedisZoneOutboxLeaseStore(connection, prefix);
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Identity("zone-c", 33), ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(1), out ZoneOutboxLease? large));
        Assert.Equal(9007199254740993L, large!.FencingToken);
        Assert.True(store.Release(large)); db.StringSet(prefix + ":{zone-registry}:outbox-fencing-counter", long.MaxValue.ToString());
        ZoneOutboxLeaseResult overflow = store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Identity("zone-c", 33), ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(1), out _);
        Assert.NotEqual(ZoneOutboxLeaseResult.Acquired, overflow);
    }

    [Fact]
    public async Task ValidatorReadsExactTupleAtRedisTimeWithoutRenewingAndFencesRegistryFlips()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N");
        RedisZoneRegistryStore registry = new(connection, prefix); RedisZoneOutboxLeaseStore store = new(connection, prefix); ZoneOutboxLeaseIdentity identity = Identity("zone-validator", 81);
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(identity.ZoneId, 81, "field", "127.0.0.1", 9301, TimeSpan.FromMilliseconds(120), out _));
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), identity, ZoneOutboxLeaseMode.Active, TimeSpan.FromSeconds(2), out ZoneOutboxLease? active));
        Assert.Equal(ZoneOutboxLeaseValidationResult.Valid, store.Validate(active!, out DateTime expiry)); Assert.Equal(active!.ExpiresUtc, expiry);
        Assert.Equal(ZoneOutboxLeaseValidationResult.Invalid, store.Validate(active! with { FencingToken = active.FencingToken + 1 }, out _));
        Assert.Equal(ZoneOutboxLeaseValidationResult.Invalid, store.Validate(active! with { ExpiresUtc = active.ExpiresUtc.AddMilliseconds(1) }, out _));
        foreach (ZoneOutboxLease altered in new[]
        {
            active! with { HolderId = Guid.NewGuid().ToString("N") }, active! with { RequestId = Guid.NewGuid().ToString("N") }, active! with { Mode = ZoneOutboxLeaseMode.Recovery },
            active! with { Identity = active.Identity with { ZoneId = "zone-validator-other" } }, active! with { Identity = active.Identity with { RuntimeGeneration = 82 } },
            active! with { Identity = active.Identity with { UserId = "user-other" } }, active! with { Identity = active.Identity with { SessionEpoch = 2 } },
            active! with { Identity = active.Identity with { PlacementId = "22222222-2222-2222-2222-222222222222" } },
        }) Assert.Equal(ZoneOutboxLeaseValidationResult.Invalid, store.Validate(altered, out _));
        await Task.Delay(180);
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(identity.ZoneId, 82, "field", "127.0.0.1", 9301, TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneOutboxLeaseValidationResult.Invalid, store.Validate(active!, out _));
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), identity, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(1), out ZoneOutboxLease? recovery));
        Assert.Equal(ZoneOutboxLeaseValidationResult.Valid, store.Validate(recovery!, out _));
    }

    [Fact]
    public async Task RecoveryValidatorRejectsWhenItsOldGenerationBecomesLiveAgain()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N"); RedisZoneRegistryStore registry = new(connection, prefix); RedisZoneOutboxLeaseStore store = new(connection, prefix); ZoneOutboxLeaseIdentity identity = Identity("zone-recovery-relive", 83);
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(identity.ZoneId, identity.RuntimeGeneration, "field", "127.0.0.1", 9302, TimeSpan.FromMilliseconds(100), out _));
        await Task.Delay(160);
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), identity, ZoneOutboxLeaseMode.Recovery, TimeSpan.FromSeconds(2), out ZoneOutboxLease? recovery));
        Assert.Equal(ZoneOutboxLeaseValidationResult.Valid, store.Validate(recovery!, out _));
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(identity.ZoneId, identity.RuntimeGeneration, "field", "127.0.0.1", 9302, TimeSpan.FromMinutes(1), out _));
        Assert.Equal(ZoneOutboxLeaseValidationResult.Invalid, store.Validate(recovery!, out _));
    }

    [Fact]
    public void ValidatorKeepsTokenPrecisionAboveTwoToThe53()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N"); Seed(connection, prefix, "zone-validator-large", 91);
        connection.GetDatabase().StringSet(prefix + ":{zone-registry}:outbox-fencing-counter", "9007199254740992"); RedisZoneOutboxLeaseStore store = new(connection, prefix);
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Identity("zone-validator-large", 91), ZoneOutboxLeaseMode.Active, TimeSpan.FromMinutes(1), out ZoneOutboxLease? lease));
        Assert.Equal(9007199254740993L, lease!.FencingToken); Assert.Equal(ZoneOutboxLeaseValidationResult.Valid, store.Validate(lease, out _));
    }

    [Fact]
    public async Task ValidatorRejectsAnExpiredLeaseWithoutExtendingIt()
    {
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(ConnectionString); string prefix = "lease-" + Guid.NewGuid().ToString("N"); Seed(connection, prefix, "zone-validator-expired", 92, TimeSpan.FromMinutes(1));
        RedisZoneOutboxLeaseStore store = new(connection, prefix);
        Assert.Equal(ZoneOutboxLeaseResult.Acquired, store.Acquire(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Identity("zone-validator-expired", 92), ZoneOutboxLeaseMode.Active, TimeSpan.FromMilliseconds(80), out ZoneOutboxLease? lease));
        ZoneOutboxLease actual = Assert.IsType<ZoneOutboxLease>(lease);
        Assert.Equal(ZoneOutboxLeaseValidationResult.Valid, store.Validate(actual, out DateTime firstExpiry)); Assert.Equal(actual.ExpiresUtc, firstExpiry);
        await Task.Delay(140);
        Assert.Equal(ZoneOutboxLeaseValidationResult.Invalid, store.Validate(actual, out _));
    }

    private void Seed(ConnectionMultiplexer connection, string prefix, string zoneId, long generation, TimeSpan? ttl = null)
    { var registry = new RedisZoneRegistryStore(connection, prefix); Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register(zoneId, generation, "field", "127.0.0.1", 9001, ttl ?? TimeSpan.FromMinutes(1), out _)); }
    private static ZoneOutboxLeaseIdentity Identity(string zone, long generation) => new(zone, generation, "user-a", 1, "11111111-1111-1111-1111-111111111111");
}
