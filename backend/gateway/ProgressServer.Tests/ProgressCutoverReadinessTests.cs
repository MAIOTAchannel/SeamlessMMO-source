using Npgsql;
using GatewayServer;
using Seamless.Progression;
using System.Text.Json;
using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressCutoverReadinessTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await _database.InitializeAsync(CancellationToken.None);
    }

    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task MissingTablesAndRowsAreUnavailableWithoutCreatingThem()
    {
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        Assert.False(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
        await using (var q = new NpgsqlCommand("SELECT to_regclass('trade_proof.progress_cutover_state')::text;", c))
            Assert.Equal(DBNull.Value, await q.ExecuteScalarAsync());
        await ExecuteAsync(c, ProgressCutoverSchema.Sql);
        Assert.False(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
        await SeedCompletedAsync(c);
        Assert.True(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
        await ExecuteAsync(c, "DELETE FROM trade_proof.progress_cutover_operation;");
        Assert.False(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
        await SeedCompletedAsync(c);
        await ExecuteAsync(c, "DELETE FROM trade_proof.progress_cutover_state;");
        Assert.False(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
    }

    [Fact]
    public async Task ProofProtocolRejectsEveryV2ConsumerFieldWithoutMutation()
    {
        var service = new NormalProgressService(_database, new UserCommandDispatcher(), CanonicalCutoverFixture.EmptyCatalog());
        NormalSessionResponse session = await service.RegisterSessionAsync(Registration(proof: true), default);
        Assert.Equal("Ok", session.Outcome);
        Assert.Equal("InvalidInput", (await service.QueryAsync(new() { ProtocolVersion = 1, UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = "00000000-0000-0000-0000-000000000123" }, default)).Outcome);
        Assert.Equal("InvalidInput", (await service.ExecuteAsync(new()
        {
            ProtocolVersion = 1, UserId = "alice", SessionEpoch = session.SessionEpoch, ConsumerEpoch = 1,
            Command = new() { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, SlotIndex = 0 },
        }, default)).Outcome);
        var invalidations = new ProgressInvalidationService(_database, new UserCommandDispatcher());
        Assert.Equal("InvalidInput", (await invalidations.ReadAsync(new() { ProtocolVersion = 1, UserId = "alice", SessionEpoch = session.SessionEpoch, GatewayInstanceId = "gateway-a" }, default)).Outcome);
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(default);
        await using var results = new NpgsqlCommand("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id='alice';", c);
        Assert.Equal(0L, await results.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("Freezing")]
    [InlineData("Frozen")]
    [InlineData("Applying")]
    [InlineData("RollingBack")]
    [InlineData("RecoveryRequired")]
    [InlineData("RolledBack")]
    public async Task NonCompletedOperationIsUnavailable(string phase)
    {
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        await ExecuteAsync(c, ProgressCutoverSchema.Sql);
        await SeedCompletedAsync(c);
        await using var update = new NpgsqlCommand("UPDATE trade_proof.progress_cutover_operation SET phase=@phase;", c);
        update.Parameters.AddWithValue("phase", phase);
        await update.ExecuteNonQueryAsync();
        Assert.False(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
    }

    [Fact]
    public async Task ReadyRequiresMatchingBatchAndNeverWaitsForImporterRowLock()
    {
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        await ExecuteAsync(c, ProgressCutoverSchema.Sql);
        await SeedCompletedAsync(c);
        await ExecuteAsync(c, "UPDATE trade_proof.progress_cutover_operation SET batch_manifest_sha256=repeat('b',64);");
        Assert.False(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
        await ExecuteAsync(c, "UPDATE trade_proof.progress_cutover_state SET state='Legacy',source_manifest_sha256=NULL;");
        await using NpgsqlConnection importer = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlTransaction transaction = await importer.BeginTransactionAsync();
        await using var pending = new NpgsqlCommand("UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('b',64);", importer, transaction);
        await pending.ExecuteNonQueryAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.False(await ProgressCutoverReadiness.IsReadyAsync(c, null, deadline.Token));
        await transaction.CommitAsync();
        Assert.True(await ProgressCutoverReadiness.IsReadyAsync(c, null, CancellationToken.None));
    }

    [Fact]
    public async Task NormalEndpointsRequireCutoverButExactRecordedResultCanReplay()
    {
        Assert.True(ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[]}""", out ItemCatalog items, out _));
        await using var database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(database, _postgres.GetConnectionString());
        await using NpgsqlConnection c = await database.OpenConnectionAsync(default);
        var service = new NormalProgressService(database, new UserCommandDispatcher(), items);
        var registration = Registration();
        await using (var roots = new NpgsqlCommand("SELECT count(*) FROM trade_proof.player_root;", c))
            Assert.Equal(0L, await roots.ExecuteScalarAsync());
        await CanonicalCutoverFixture.ReadyAsync(_database);
        NormalSessionResponse session = await service.RegisterSessionAsync(registration, default);
        Assert.Equal("Ok", session.Outcome);
        var command = Envelope(session, new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, SlotIndex = 0 });
        NormalProgressResponse recorded = await service.ExecuteAsync(command, default);
        Assert.True(recorded.Recorded);
        string expected = JsonSerializer.Serialize(recorded);
        await ExecuteAsync(c, "UPDATE trade_proof.progress_cutover_operation SET phase='Frozen';");
        Assert.Equal("Unavailable", (await service.RegisterSessionAsync(registration, default)).Outcome);
        Assert.Equal("Unavailable", (await service.QueryAsync(Query(session), default)).Outcome);
        Assert.Equal(expected, JsonSerializer.Serialize(await service.ExecuteAsync(command, default)));
        command.Command.Sequence = 2;
        NormalProgressResponse blocked = await service.ExecuteAsync(command, default);
        Assert.Equal("Unavailable", blocked.Outcome); Assert.False(blocked.Recorded);
        await using (var sequence = new NpgsqlCommand("SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id='alice';", c))
            Assert.Equal(1L, await sequence.ExecuteScalarAsync());
        await ExecuteAsync(c, "DROP TABLE trade_proof.progress_cutover_state;");
        command.Command.Sequence = 1;
        Assert.Equal(expected, JsonSerializer.Serialize(await service.ExecuteAsync(command, default)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExclusiveCutoverRejectsNewCommandsButPreservesRecordedReplay(bool proofMode, bool hostileSearchPath)
    {
        var settings = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString());
        if (hostileSearchPath)
        {
            settings.SearchPath = "public,pg_catalog";
            await using var setup = await _database.OpenConnectionAsync(default);
            await ExecuteAsync(setup, "CREATE EXTENSION hstore; CREATE FUNCTION public.hashtextextended(text,bigint) RETURNS bigint LANGUAGE sql IMMUTABLE AS 'SELECT 0::bigint'; ALTER EXTENSION hstore ADD FUNCTION public.hashtextextended(text,bigint);");
        }
        await using var database = new ProgressDatabase(settings.ConnectionString,
            proofMode ? ProgressRuntimeMode.IsolatedProof : ProgressRuntimeMode.Canonical);
        if (proofMode) await database.InitializeAsync(default);
        else await CanonicalCutoverFixture.BootstrapAsync(database, _postgres.GetConnectionString());
        Assert.True(ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[]}""", out ItemCatalog items, out _));
        var service = new NormalProgressService(database, new UserCommandDispatcher(), items);
        var registration = Registration(proofMode);
        NormalSessionResponse session = await service.RegisterSessionAsync(registration, default);
        Assert.Equal("Ok", session.Outcome);
        var command = Envelope(session, new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, SlotIndex = 0 }, proofMode);
        NormalProgressResponse result = await service.ExecuteAsync(command, default);
        Assert.True(result.Recorded);
        string expected = JsonSerializer.Serialize(result);
        await using NpgsqlConnection c = await database.OpenConnectionAsync(default);
        await using var fence = await c.BeginTransactionAsync();
        await using (var acquire = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@name,0));", c, fence))
        {
            acquire.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            await acquire.ExecuteNonQueryAsync();
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("Unavailable", (await service.RegisterSessionAsync(registration, deadline.Token)).Outcome);
        Assert.Equal("Unavailable", (await service.QueryAsync(Query(session, proofMode), deadline.Token)).Outcome);
        Assert.Equal(expected, JsonSerializer.Serialize(await service.ExecuteAsync(command, deadline.Token)));
        command.Command.Sequence = 2;
        NormalProgressResponse blocked = await service.ExecuteAsync(command, deadline.Token);
        Assert.Equal("Unavailable", blocked.Outcome);
        Assert.False(blocked.Recorded);
        await fence.RollbackAsync();
        Assert.Equal("Ok", (await service.QueryAsync(Query(session, proofMode), default)).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureLatchStopsNewWorkButValidStoredNormalResultRemainsReplayable(bool corruptPayload)
    {
        await using var database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(database, _postgres.GetConnectionString());
        var service = new NormalProgressService(database, new UserCommandDispatcher(), CanonicalCutoverFixture.EmptyCatalog());
        NormalSessionResponse session = await service.RegisterSessionAsync(Registration(), default);
        Assert.Equal("Ok", session.Outcome);
        var command = Envelope(session, new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, SlotIndex = 0 });
        var recorded = await service.ExecuteAsync(command, default);
        Assert.True(recorded.Recorded);
        string expected = JsonSerializer.Serialize(recorded);
        if (corruptPayload)
        {
            await using var c = await database.OpenConnectionAsync(default);
            await ExecuteAsync(c, "UPDATE trade_proof.normal_command_result SET payload='{}'::jsonb WHERE user_id='alice';");
            Assert.Equal("Unavailable", (await service.ExecuteAsync(command, default)).Outcome);
            Assert.True(database.HasSchemaFailure);
            await using var restore = new NpgsqlCommand("UPDATE trade_proof.normal_command_result SET payload=@payload::jsonb WHERE user_id='alice';", c);
            restore.Parameters.AddWithValue("payload", expected);
            await restore.ExecuteNonQueryAsync();
        }
        else database.MarkCatalogInvalid();
        Assert.Equal(expected, JsonSerializer.Serialize(await service.ExecuteAsync(command, default)));
        Assert.False(await database.IsRuntimeReadyAsync(default));
        command.Command.Sequence = 2;
        Assert.Equal("Unavailable", (await service.ExecuteAsync(command, default)).Outcome);
        Assert.Equal("Unavailable", (await service.QueryAsync(Query(session), default)).Outcome);
    }

    internal static Task SeedCompletedAsync(NpgsqlConnection c) => ExecuteAsync(c, """
        UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('a',64) WHERE id=1;
        INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256)
        VALUES(1,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','Completed',repeat('c',64),repeat('a',64),repeat('d',64));
        """);

    private static NormalSessionRequest Registration(bool proof = false) => proof
        ? new() { ProtocolVersion = 1, UserId = "alice", SessionId = "gateway-a" }
        : new() { ProtocolVersion = 2, UserId = "alice", SessionId = string.Empty, AuthSessionId = "00000000-0000-0000-0000-000000000121", ConsumerClaimId = "00000000-0000-0000-0000-000000000122", GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 1 };
    private static NormalProgressCommandEnvelope Envelope(NormalSessionResponse session, NormalProgressCommand command, bool proof = false) => proof
        ? new() { ProtocolVersion = 1, UserId = "alice", SessionEpoch = session.SessionEpoch, Command = command }
        : new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = "00000000-0000-0000-0000-000000000121", ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = "00000000-0000-0000-0000-000000000122", GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 1, Command = command };
    private static PlayerQueryRequest Query(NormalSessionResponse session, bool proof = false) => proof
        ? new() { ProtocolVersion = 1, UserId = "alice", SessionEpoch = session.SessionEpoch }
        : new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = "00000000-0000-0000-0000-000000000121", ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = "00000000-0000-0000-0000-000000000122", GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 1 };

    private static async Task ExecuteAsync(NpgsqlConnection c, string sql)
    {
        await using var command = new NpgsqlCommand(sql, c);
        await command.ExecuteNonQueryAsync();
    }
}
