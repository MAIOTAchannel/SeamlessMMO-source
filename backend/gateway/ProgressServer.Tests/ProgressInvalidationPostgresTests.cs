using System.Text.Json;
using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressInvalidationPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private NormalProgressService _normal = null!;
    private ProgressInvalidationService _outbox = null!;
    private NormalSessionResponse _session = null!;
    private string _auth = null!;
    private string _claim = null!;
    private long _token;
    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        await CanonicalCutoverFixture.ReadyAsync(_database);
        Assert.True(ItemCatalog.TryParse("""{"startingGold":100,"startingItems":[],"items":[{"id":"potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":1,"sellPrice":1}],"recipes":[]}""", out ItemCatalog items, out _));
        var dispatcher = new UserCommandDispatcher();
        _normal = new NormalProgressService(_database, dispatcher, items);
        _outbox = new ProgressInvalidationService(_database, dispatcher);
        _session = await Register("00000000-0000-0000-0000-000000000111", "00000000-0000-0000-0000-000000000112", 1);
        Assert.Equal("Ok", _session.Outcome);
    }
    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task NormalMutationAndReplayEnqueueOnceAndAckOnlyAfterSnapshot()
    {
        NormalProgressCommandEnvelope request = Buy();
        NormalProgressResponse response = await _normal.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal("Ok", response.Outcome);
        ProgressInvalidationResponse read = await Read();
        ProgressInvalidation item = Assert.Single(read.Events);
        Assert.Equal(response.ProgressRevision, item.ProgressRevision); Assert.Equal("Buy", item.EventKind);
        Assert.Empty(item.EventId); Assert.False(read.Remaining);
        Assert.Equal(JsonSerializer.Serialize(response), JsonSerializer.Serialize(await _normal.ExecuteAsync(request, CancellationToken.None)));
        Assert.Single((await Read()).Events);
        Assert.Equal("Ok", (await Ack(response.Player!.ProgressRevision)).Outcome);
        Assert.Empty((await Read()).Events);
        Assert.Equal("Ok", (await Ack(response.Player.ProgressRevision)).Outcome);
    }

    [Fact]
    public async Task IncompleteOperationBlocksReadAckAndDeliveredCleanup()
    {
        await Seed(2);
        await Sql("UPDATE trade_proof.player_progress_outbox SET delivered_at=clock_timestamp()-interval '2 days' WHERE progress_revision=1; UPDATE trade_proof.progress_cutover_operation SET phase='RecoveryRequired';");
        Assert.Equal("Unavailable", (await Read()).Outcome);
        Assert.Equal("Unavailable", (await Ack(2)).Outcome);
        Assert.Equal(2, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox;"));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NULL;"));
    }

    [Fact]
    public async Task OutboxInsertFailureRollsBackAssetsResultAndSequence()
    {
        await Sql("CREATE FUNCTION trade_proof.fail_invalidation() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced'; END $$; CREATE TRIGGER fail_invalidation BEFORE INSERT ON trade_proof.player_progress_outbox FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_invalidation();");
        NormalProgressResponse failed = await _normal.ExecuteAsync(Buy(), CancellationToken.None);
        Assert.Equal("Unavailable", failed.Outcome); Assert.False(failed.Recorded);
        PlayerQueryResponse snapshot = await _normal.QueryAsync(Query(), CancellationToken.None);
        Assert.Equal(100, snapshot.Player!.Gold); Assert.Empty(snapshot.Player.Inventory); Assert.Equal(0, snapshot.Player.ProgressRevision);
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result;"));
        Assert.Equal(0, await Scalar("SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id='alice';"));
        Assert.Empty((await Read()).Events);
    }

    [Fact]
    public async Task PendingCapRejectsWithoutConsumingCommandAndSnapshotAckAllowsRetry()
    {
        await Seed(1024);
        NormalProgressCommandEnvelope request = Buy(1024);
        NormalProgressResponse blocked = await _normal.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal("OutboxBackpressure", blocked.Outcome); Assert.False(blocked.Recorded); Assert.Equal(1, blocked.NextSequence);
        Assert.Equal("OutboxBackpressure", (await _normal.ExecuteAsync(Buy(0), CancellationToken.None)).Outcome);
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result;"));
        Assert.Equal(100, await Scalar("SELECT balance FROM trade_proof.wallet WHERE user_id='alice';"));
        Assert.True((await Ack(1024)).Remaining);
        Assert.Equal("Ok", (await _normal.ExecuteAsync(request, CancellationToken.None)).Outcome);
        Assert.Equal(769, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NULL;"));
    }

    [Fact]
    public async Task ReadAndAckAreBoundedAndSupersededSessionCannotConsumeNotifications()
    {
        await Seed(700);
        ProgressInvalidationResponse read = await Read();
        Assert.Equal(64, read.Events.Length); Assert.True(read.Remaining);
        Assert.Equal(Enumerable.Range(1, 64).Select(x => (long)x), read.Events.Select(e => e.ProgressRevision));
        Assert.Equal("InvalidInput", (await Ack(701)).Outcome);
        Assert.True((await Ack(600)).Remaining);
        Assert.Equal(256, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NOT NULL;"));
        Assert.True((await Ack(600)).Remaining);
        Assert.False((await Ack(600)).Remaining);
        Assert.Equal(100, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NULL;"));
        NormalSessionResponse next = await Register("00000000-0000-0000-0000-000000000113", "00000000-0000-0000-0000-000000000114", 2);
        Assert.Equal("Ok", next.Outcome);
        Assert.Equal("SessionExpired", (await Ack(700)).Outcome);
        Assert.Equal("SessionExpired", (await Read()).Outcome);
        _session = next;
        Assert.Equal("Ok", (await _outbox.AckAsync(Invalidation(next.Player!.ProgressRevision), CancellationToken.None)).Outcome);
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NULL;"));
    }

    [Fact]
    public async Task CleanupDeletesAtMost256OldDeliveredRowsAndNeverPendingRows()
    {
        await Seed(700);
        await Sql("UPDATE trade_proof.player_progress_outbox SET created_at=clock_timestamp()-interval '2 days'; UPDATE trade_proof.player_progress_outbox SET delivered_at=clock_timestamp()-interval '2 days' WHERE progress_revision<=300;");
        Assert.Equal("Ok", (await Ack(0)).Outcome);
        Assert.Equal(444, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox;"));
        Assert.Equal(400, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NULL;"));
        Assert.Equal("Ok", (await Ack(0)).Outcome);
        Assert.Equal(400, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox;"));
    }

    [Fact]
    public async Task StaleGenerationCannotReadOrAcknowledge()
    {
        await Seed(1);
        await using var successor = new ProgressDatabase(_postgres.GetConnectionString());
        await successor.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(), CancellationToken.None);
        Assert.Equal("Unavailable", (await Read()).Outcome); Assert.Equal("Unavailable", (await Ack(1)).Outcome);
        Assert.Equal(1, await Scalar("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NULL;"));
    }

    private Task Seed(int count) => Sql("INSERT INTO trade_proof.player_progress_outbox(outbox_id,user_id,progress_revision,event_kind) SELECT gen_random_uuid(),'alice',n,'test' FROM generate_series(1,@count) n; UPDATE trade_proof.player_root SET progress_revision=@count WHERE user_id='alice';", ("count", count));
    private NormalProgressCommandEnvelope Buy(long revision = 0) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = _session.SessionEpoch, AuthSessionId = _auth, ConsumerEpoch = _session.ConsumerEpoch,
        ConsumerClaimId = _claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = _token,
        Command = new() { Operation = "Buy", ItemId = "potion", Count = 1, CommandEpoch = _session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = revision },
    };
    private Task<ProgressInvalidationResponse> Read() => _outbox.ReadAsync(Invalidation(), CancellationToken.None);
    private Task<ProgressInvalidationResponse> Ack(long revision) => _outbox.AckAsync(Invalidation(revision), CancellationToken.None);
    private async Task<NormalSessionResponse> Register(string auth, string claim, long token)
    {
        NormalSessionResponse response = await _normal.RegisterSessionAsync(new()
        {
            ProtocolVersion = 2, UserId = "alice", SessionId = string.Empty, AuthSessionId = auth, ConsumerClaimId = claim,
            GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = token,
        }, CancellationToken.None);
        if (response.Outcome == "Ok") (_auth, _claim, _token) = (auth, claim, token);
        return response;
    }
    private PlayerQueryRequest Query() => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = _session.SessionEpoch, AuthSessionId = _auth,
        ConsumerEpoch = _session.ConsumerEpoch, ConsumerClaimId = _claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = _token,
    };
    private ProgressInvalidationRequest Invalidation(long revision = 0) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = _session.SessionEpoch, AckThroughRevision = revision,
        AuthSessionId = _auth, ConsumerEpoch = _session.ConsumerEpoch, ConsumerClaimId = _claim,
        GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = _token,
    };
    private async Task Sql(string sql, params (string Name, object Value)[] values)
    {
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlCommand q = new(sql, c);
        foreach (var value in values) q.Parameters.AddWithValue(value.Name, value.Value);
        await q.ExecuteNonQueryAsync();
    }
    private async Task<long> Scalar(string sql)
    {
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlCommand q = new(sql, c);
        return Convert.ToInt64(await q.ExecuteScalarAsync());
    }
}
