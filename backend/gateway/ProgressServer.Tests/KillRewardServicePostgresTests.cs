using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using Xunit;
using Microsoft.AspNetCore.Http;

namespace Seamless.ProgressTests;

public sealed class KillRewardServicePostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private UserCommandDispatcher _dispatcher = null!;
    private TradeService _trade = null!;
    private KillRewardService _rewards = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await _database.InitializeAsync(CancellationToken.None);
        _dispatcher = new UserCommandDispatcher();
        _trade = new TradeService(_database, _dispatcher);
        _rewards = new KillRewardService(_database, _dispatcher, TestCatalog(), isolatedProofMode: true);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task CorruptStoredRewardLatchesFailureAndStopsFurtherRewards()
    {
        var session = await Register("alice", "gateway-a");
        var request = Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01");
        Assert.True((await _rewards.ExecuteAsync(request, default)).Recorded);
        await ExecuteSql("UPDATE trade_proof.reward_event_result SET payload='{}'::jsonb;");
        Assert.Equal("Unavailable", (await _rewards.ExecuteAsync(request, default)).Outcome);
        Assert.True(_database.HasSchemaFailure);
        request.EventId = Guid.NewGuid().ToString();
        Assert.Equal("Unavailable", (await _rewards.ExecuteAsync(request, default)).Outcome);
    }

    [Fact]
    public async Task StoredRewardUserMismatchLatchesSchemaFailure()
    {
        var session = await Register("alice", "gateway-a");
        await Register("bob", "gateway-b");
        var request = Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01");
        Assert.True((await _rewards.ExecuteAsync(request, default)).Recorded);
        await ExecuteSql("UPDATE trade_proof.reward_event_result SET user_id='bob';");
        Assert.Equal("Unavailable", (await _rewards.ExecuteAsync(request, default)).Outcome);
        Assert.True(_database.HasSchemaFailure);
    }

    [Fact]
    public async Task MissingCanonicalStatusLatchesSchemaFailureWithoutRepairingTheRow()
    {
        var session = await Register("alice", "gateway-a");
        await ExecuteSql("DELETE FROM trade_proof.player_status WHERE user_id='alice';");
        KillRewardResponse response = await _rewards.ExecuteAsync(Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01"), default);
        Assert.Equal("Unavailable", response.Outcome);
        Assert.True(_database.HasSchemaFailure);
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.player_status WHERE user_id='alice';"));
    }

    [Fact]
    public async Task EquivalentGuidSpellingsReplayTheSameStoredReward()
    {
        var session = await Register("alice", "gateway-a");
        Guid eventId = Guid.NewGuid();
        KillRewardRequest request = Request("{" + eventId + "}", "alice", session.SessionEpoch, "enemy01");
        KillRewardResponse recorded = await _rewards.ExecuteAsync(request, default);
        request.EventId = eventId.ToString("B").ToUpperInvariant();
        KillRewardResponse replay = await _rewards.ExecuteAsync(request, default);
        Assert.Equal(recorded.EventId, replay.EventId); Assert.Equal(recorded.Outcome, replay.Outcome); Assert.False(_database.HasSchemaFailure);
    }

    [Fact]
    public async Task RewardPreservesCanonicalCharacterClassAcrossReplay()
    {
        SessionRegistrationResponse session = await Register("alice", "class-one");
        await ExecuteSql("UPDATE trade_proof.player_status SET character_class=1 WHERE user_id='alice';");
        KillRewardRequest request = Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01");
        KillRewardResponse recorded = await _rewards.ExecuteAsync(request, default);
        KillRewardResponse replay = await _rewards.ExecuteAsync(request, default);
        Assert.Equal("Applied", recorded.Outcome); Assert.Equal(1, recorded.Status!.CharacterClass);
        Assert.Equal(1, replay.Status!.CharacterClass);
    }

    [Fact]
    public async Task KillCountScalarTypeMismatchLatchesSchemaFailureAfterRepair()
    {
        SessionRegistrationResponse session = await Register("alice", "kill-count-type");
        await ExecuteSql("INSERT INTO trade_proof.enemy_kill_count(user_id,enemy_id,kill_count) VALUES('alice','enemy01',1); ALTER TABLE trade_proof.enemy_kill_count DROP CONSTRAINT enemy_kill_count_kill_count_check; ALTER TABLE trade_proof.enemy_kill_count ALTER COLUMN kill_count TYPE text USING kill_count::text;");
        Assert.Equal("Unavailable", (await _rewards.ExecuteAsync(Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01"), default)).Outcome);
        Assert.True(_database.HasSchemaFailure);
        await ExecuteSql("ALTER TABLE trade_proof.enemy_kill_count ALTER COLUMN kill_count TYPE integer USING kill_count::integer;");
        Assert.Equal("Unavailable", (await _rewards.ExecuteAsync(Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01"), default)).Outcome);
    }

    [Fact]
    public async Task Apply_CommitsStatusKillInventoryAndResult_ThenReplaysExactlyOnce()
    {
        SessionRegistrationResponse session = await Register("alice", "gateway-a");
        string eventId = Guid.NewGuid().ToString();
        KillRewardRequest request = Request(eventId, "alice", session.SessionEpoch, "enemy01");

        KillRewardResponse applied = await _rewards.ExecuteAsync(request, CancellationToken.None);
        KillRewardResponse replay = await _rewards.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal("Applied", applied.Outcome);
        Assert.True(applied.Recorded);
        Assert.True(applied.DropGranted);
        Assert.Equal(1, applied.ProgressRevision);
        Assert.Equal(10, applied.ExperienceGranted);
        Assert.Equal(1, applied.EnemyKillCount);
        Assert.Equal("slime_jelly", applied.DropItemId);
        Assert.Equal(10, applied.Status!.Experience);
        Assert.Equal(applied.ProgressRevision, replay.ProgressRevision);
        Assert.Equal(applied.Inventory.Select(x => (x.StackId, x.ItemId, x.Quantity)), replay.Inventory.Select(x => (x.StackId, x.ItemId, x.Quantity)));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM trade_proof.reward_event_result;"));
        Assert.Equal(1, await Scalar("SELECT kill_count FROM trade_proof.enemy_kill_count WHERE user_id='alice' AND enemy_id='enemy01';"));
        Assert.Equal(1, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='slime_jelly';"));

        KillRewardResponse conflict = await _rewards.ExecuteAsync(Request(eventId, "alice", session.SessionEpoch, "enemy02"), CancellationToken.None);
        Assert.Equal("IdempotencyConflict", conflict.Outcome);
        Assert.False(conflict.Recorded);
        Assert.Equal(10, await Scalar("SELECT experience_within_level FROM trade_proof.player_status WHERE user_id='alice';"));
    }

    [Fact]
    public async Task LengthPrefixedInputHashCannotReplayAnotherUsersResult()
    {
        SessionRegistrationResponse first = await Register("u", "first");
        await Register("u\n1", "superseded");
        SessionRegistrationResponse second = await Register("u\n1", "current");
        string eventId = Guid.NewGuid().ToString();

        KillRewardResponse applied = await _rewards.ExecuteAsync(
            Request(eventId, "u", first.SessionEpoch, "2\nx"), CancellationToken.None);
        KillRewardResponse conflict = await _rewards.ExecuteAsync(
            Request(eventId, "u\n1", second.SessionEpoch, "x"), CancellationToken.None);

        Assert.Equal("Applied", applied.Outcome);
        Assert.Equal("IdempotencyConflict", conflict.Outcome);
        Assert.Null(conflict.Status);
        Assert.Empty(conflict.Inventory);
        Assert.Equal(0, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='u\n1';"));
    }

    [Fact]
    public async Task DatabaseFailure_RollsBackEveryMutationAndDoesNotRecordSuccess()
    {
        SessionRegistrationResponse session = await Register("alice", "gateway-a");
        await ExecuteSql("CREATE FUNCTION trade_proof.fail_reward_result_for_test() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced reward result failure'; END $$; CREATE TRIGGER fail_reward_result_for_test BEFORE INSERT ON trade_proof.reward_event_result FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_reward_result_for_test();");

        KillRewardResponse response = await _rewards.ExecuteAsync(
            Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01"), CancellationToken.None);

        Assert.Equal("Unavailable", response.Outcome);
        Assert.False(response.Recorded);
        Assert.Equal(0, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM trade_proof.player_status WHERE user_id='alice';"));
        Assert.Equal(0, await Scalar("SELECT experience_within_level FROM trade_proof.player_status WHERE user_id='alice';"));
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.enemy_kill_count WHERE user_id='alice';"));
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='slime_jelly';"));
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.reward_event_result;"));
    }

    [Fact]
    public async Task OldSessionAndSupersededServiceGenerationCannotMutate()
    {
        SessionRegistrationResponse old = await Register("alice", "gateway-a");
        SessionRegistrationResponse current = await Register("alice", "gateway-b");
        KillRewardResponse fencedSession = await _rewards.ExecuteAsync(
            Request(Guid.NewGuid().ToString(), "alice", old.SessionEpoch, "enemy01"), CancellationToken.None);
        Assert.Equal("SessionExpired", fencedSession.Outcome);

        await using var newerDatabase = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await newerDatabase.InitializeAsync(CancellationToken.None);
        KillRewardResponse fencedGeneration = await _rewards.ExecuteAsync(
            Request(Guid.NewGuid().ToString(), "alice", current.SessionEpoch, "enemy01"), CancellationToken.None);
        Assert.Equal("Unavailable", fencedGeneration.Outcome);
        Assert.False(fencedGeneration.Recorded);
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.reward_event_result;"));
    }

    [Fact]
    public async Task ReadinessReturns503WhenThisServiceGenerationIsSuperseded()
    {
        Assert.True(await CatalogStateValidation.CheckAsync(_database,
            ProgressItemCatalog.Load(Path.Combine(AppContext.BaseDirectory, "items.json")), CancellationToken.None));
        IResult readyResult = await ProgressReadiness.CheckAsync(_database, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, Assert.IsAssignableFrom<IStatusCodeHttpResult>(readyResult).StatusCode);

        await using var newerDatabase = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await newerDatabase.InitializeAsync(CancellationToken.None);

        IResult staleResult = await ProgressReadiness.CheckAsync(_database, CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<IStatusCodeHttpResult>(staleResult).StatusCode);
    }

    [Fact]
    public async Task ReadinessReturns503WhenItsDataSourceIsUnavailable()
    {
        await using var unavailable = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await unavailable.InitializeAsync(CancellationToken.None);
        Assert.True(await CatalogStateValidation.CheckAsync(unavailable,
            ProgressItemCatalog.Load(Path.Combine(AppContext.BaseDirectory, "items.json")), CancellationToken.None));
        await unavailable.DisposeAsync();

        IResult result = await ProgressReadiness.CheckAsync(unavailable, CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task RewardAndTradeObserveTheSameCanonicalInventoryRows()
    {
        SessionRegistrationResponse alice = await Register("alice", "gateway-a");
        SessionRegistrationResponse bob = await Register("bob", "gateway-b");
        KillRewardResponse firstReward = await _rewards.ExecuteAsync(
            Request(Guid.NewGuid().ToString(), "alice", alice.SessionEpoch, "enemy01"), CancellationToken.None);
        Assert.Contains(firstReward.Inventory, stack => stack.ItemId == "slime_jelly" && stack.Quantity == 1);

        TradeResponse tradeView = await TradeCommand("alice", alice.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        Assert.Contains(tradeView.Player!.Stacks, stack => stack.ItemId == "slime_jelly" && stack.Quantity == 1);

        long epochA = await Epoch("alice", alice.SessionEpoch);
        long epochB = await Epoch("bob", bob.SessionEpoch);
        TradeResponse created = await TradeCommand("alice", alice.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        string potionStack = tradeView.Player.Stacks.Single(stack => stack.ItemId == "potion_small").StackId;
        TradeResponse offered = await TradeCommand("alice", alice.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochA, Sequence = 2, TradeId = created.Trade!.TradeId, OfferVersion = 0, Lines = [new TradeLine { StackId = potionStack, Quantity = 2 }] });
        await TradeCommand("alice", alice.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = created.Trade.TradeId, OfferVersion = offered.Trade!.OfferVersion, OfferHash = offered.Trade.OfferHash });
        TradeResponse completed = await TradeCommand("bob", bob.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochB, Sequence = 1, TradeId = created.Trade.TradeId, OfferVersion = offered.Trade.OfferVersion, OfferHash = offered.Trade.OfferHash });
        Assert.Equal("Completed", completed.Outcome);

        KillRewardResponse secondReward = await _rewards.ExecuteAsync(
            Request(Guid.NewGuid().ToString(), "alice", alice.SessionEpoch, "enemy01"), CancellationToken.None);
        Assert.Contains(secondReward.Inventory, stack => stack.ItemId == "potion_small" && stack.Quantity == 3);
        Assert.Contains(secondReward.Inventory, stack => stack.ItemId == "slime_jelly" && stack.Quantity == 2);
        Assert.Equal(3, secondReward.ProgressRevision);
    }

    [Fact]
    public async Task FullInventoryRecordsXpAndKillWithoutCreatingAPartialDrop()
    {
        SessionRegistrationResponse session = await Register("alice", "gateway-a");
        await ExecuteSql("INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) SELECT gen_random_uuid(),'alice',n,'blocked-'||n,1,1 FROM generate_series(1,23) n;");

        KillRewardResponse response = await _rewards.ExecuteAsync(
            Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01"), CancellationToken.None);

        Assert.Equal("AppliedWithoutDrop", response.Outcome);
        Assert.True(response.Recorded);
        Assert.False(response.DropGranted);
        Assert.Equal(10, response.Status!.Experience);
        Assert.Equal(1, response.EnemyKillCount);
        Assert.Equal(24, response.Inventory.Length);
        Assert.DoesNotContain(response.Inventory, stack => stack.ItemId == "slime_jelly");
    }

    [Fact]
    public async Task SupportedLimitsRejectWithoutOverflowOrPartialMutation()
    {
        SessionRegistrationResponse session = await Register("alice", "gateway-a");
        await ExecuteSql("UPDATE trade_proof.player_status SET level=1,experience_within_level=1000000000000,unspent_skill_points=0 WHERE user_id='alice'; INSERT INTO trade_proof.enemy_kill_count(user_id,enemy_id,kill_count) VALUES('alice','enemy01',1000000000);");

        KillRewardResponse response = await _rewards.ExecuteAsync(
            Request(Guid.NewGuid().ToString(), "alice", session.SessionEpoch, "enemy01"), CancellationToken.None);

        Assert.Equal("LimitReached", response.Outcome);
        Assert.False(response.Recorded);
        Assert.Equal(0, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.reward_event_result;"));
    }

    private static RewardCatalog TestCatalog() => RewardCatalog.From([
        new KillRewardDefinition { EnemyId = "enemy01", Experience = 10, DropItemId = "slime_jelly", DropDefinitionVersion = 1, DropMaxStack = 20 },
        new KillRewardDefinition { EnemyId = "enemy02", Experience = 15, DropItemId = "archer_feather", DropDefinitionVersion = 1, DropMaxStack = 20 },
        new KillRewardDefinition { EnemyId = "2\nx", Experience = 1, DropItemId = "slime_jelly", DropDefinitionVersion = 1, DropMaxStack = 20 },
        new KillRewardDefinition { EnemyId = "x", Experience = 1, DropItemId = "slime_jelly", DropDefinitionVersion = 1, DropMaxStack = 20 },
    ]);

    private Task<SessionRegistrationResponse> Register(string user, string session) =>
        _trade.RegisterSessionAsync(new SessionRegistrationRequest { UserId = user, SessionId = session }, CancellationToken.None);

    private static KillRewardRequest Request(string eventId, string user, long sessionEpoch, string enemy) => new()
    {
        EventId = eventId, UserId = user, SessionEpoch = sessionEpoch, EnemyId = enemy,
    };

    private Task<TradeResponse> TradeCommand(string user, long session, TradeRequest request) =>
        _trade.ExecuteAsync(new ProgressCommandRequest { UserId = user, SessionEpoch = session, Command = request }, CancellationToken.None);

    private async Task<long> Epoch(string user, long session)
    {
        TradeResponse response = await TradeCommand(user, session, new TradeRequest { Operation = "GetOrOpenCommandEpoch" });
        Assert.Equal("Ok", response.Outcome);
        return response.CommandEpoch;
    }

    private async Task ExecuteSql(string sql)
    {
        await using var connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> Scalar(string sql)
    {
        await using var connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
