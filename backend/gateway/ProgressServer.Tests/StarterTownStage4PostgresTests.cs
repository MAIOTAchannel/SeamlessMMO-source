using System.Text.Json;
using GatewayServer;
using Npgsql;
using Seamless.Gameplay;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

[CollectionDefinition("StarterTown Stage4 PostgreSQL", DisableParallelization = true)]
public sealed class StarterTownStage4PostgresCollection;

[Collection("StarterTown Stage4 PostgreSQL")]
public sealed class StarterTownStage4PostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private const string Tree = "startertown-forest-tree-01";
    private const string Herb = "startertown-herb-patch-01";
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private readonly string? _previousGameplayFlag = Environment.GetEnvironmentVariable(StarterTownGameplayCatalog.EnableEnvironmentVariable);
    private ProgressDatabase _database = null!;
    private NormalProgressService _normal = null!;
    private ServerEventService _events = null!;
    private ItemCatalog _items = null!;
    private QuestCatalog _quests = null!;
    private UserCommandDispatcher _dispatcher = null!;

    public async Task InitializeAsync()
    {
        Environment.SetEnvironmentVariable(StarterTownGameplayCatalog.EnableEnvironmentVariable, "true");
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        await CanonicalCutoverFixture.ReadyAsync(_database);
        Assert.True(ItemCatalog.TryParse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "items.json")),
            out _items, out string itemError), itemError);
        Assert.True(QuestCatalog.TryParse("""{"maxActiveQuests":1,"quests":[]}""", out _quests, out string questError), questError);
        _dispatcher = new UserCommandDispatcher();
        _normal = new NormalProgressService(_database, _dispatcher, _items, _quests, SkillCatalog.Empty);
        _events = new ServerEventService(_database, _dispatcher,
            RewardCatalog.Load(Path.Combine(AppContext.BaseDirectory, RewardCatalog.DefaultFileName)),
            _items, _quests, SkillCatalog.Empty);
    }

    public async Task DisposeAsync()
    {
        if (_database is not null) await _database.DisposeAsync();
        await _postgres.DisposeAsync();
        Environment.SetEnvironmentVariable(StarterTownGameplayCatalog.EnableEnvironmentVariable, _previousGameplayFlag);
    }

    [Fact]
    public async Task RealQuestCatalog_GatherHerbAfterAcceptanceCommitsInventoryAndObjective()
    {
        Assert.True(QuestCatalog.TryParse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "quests.json")),
            out QuestCatalog actualQuests, out string questError), questError);
        NormalProgressService normal = new(_database, new UserCommandDispatcher(), _items, actualQuests, SkillCatalog.Empty);
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(normal, "alice", "stage4", default);
        Assert.Equal("Ok", session.Outcome);
        await ActivePlacement("alice", session, "StarterTown", 21);

        NormalProgressResponse accepted = await normal.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand
        {
            Operation = "AcceptQuest", QuestId = "q_startertown_exploration", CommandEpoch = session.CommandEpoch,
            Sequence = 1, ExpectedProgressRevision = 0,
        }), default);
        Assert.Equal("Ok", accepted.Outcome);
        Assert.True(accepted.Recorded);

        NormalProgressCommandEnvelope gather = Gather(session, "alice", 2, accepted.ProgressRevision, "startertown-herb-patch-03");
        NormalProgressResponse result = await normal.ExecuteAsync(gather, default);
        Assert.Equal("Ok", result.Outcome);
        Assert.True(result.Recorded);
        Assert.Contains("Inventory", result.ChangedDomains);
        Assert.Contains("Quest", result.ChangedDomains);
        Assert.Equal(new long[] { 1, 0, 0 }, Assert.Single(result.Player!.Quests, quest => quest.QuestId == "q_startertown_exploration").ObjectiveCounts);
        Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='material_herb';"));
        Assert.Equal(1L, await Scalar("SELECT objective_count FROM trade_proof.player_quest_objective WHERE user_id='alice' AND quest_id='q_startertown_exploration' AND objective_index=0;"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id='alice' AND operation='Gather';"));
    }

    [Fact]
    public async Task GatherCommittedBeforeResponseLossReplaysOnceAndChangedNodeConflicts()
    {
        NormalSessionResponse session = await Register("alice");
        await ActivePlacement("alice", session, "StarterTown", 21);
        NormalProgressCommandEnvelope gather = Gather(session, "alice", 1, 0, Tree);

        // The caller can lose a committed response and retry the same key through a recreated service.
        NormalProgressResponse applied = await _normal.ExecuteAsync(gather, default);
        Assert.Equal("Ok", applied.Outcome);
        NormalProgressResponse immediateReplay = await _normal.ExecuteAsync(gather, default);
        Assert.Equal(JsonSerializer.Serialize(applied), JsonSerializer.Serialize(immediateReplay));
        NormalProgressService restarted = new(_database, new UserCommandDispatcher(), _items, _quests, SkillCatalog.Empty);
        NormalProgressResponse replay = await restarted.ExecuteAsync(gather, default);
        Assert.Equal(JsonSerializer.Serialize(applied), JsonSerializer.Serialize(replay));
        Assert.True(replay.Recorded);
        Assert.Equal(1, replay.ProgressRevision);
        Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='material_wood';"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id='alice' AND operation='Gather';"));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.player_gather_cooldown WHERE user_id='alice' AND gather_node_id='startertown-forest-tree-01';"));

        NormalProgressResponse conflict = await restarted.ExecuteAsync(Gather(session, "alice", 1, 0, Herb), default);
        Assert.Equal("IdempotencyConflict", conflict.Outcome);
        Assert.False(conflict.Recorded);
        Assert.Equal(1L, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='material_herb';"));
    }

    [Fact]
    public async Task SameNodeCooldownIsPerUserAndDoesNotBlockAnotherOwner()
    {
        NormalSessionResponse alice = await Register("alice");
        NormalSessionResponse bob = await Register("bob");
        await ActivePlacement("alice", alice, "StarterTown", 21);
        await ActivePlacement("bob", bob, "StarterTown", 21);

        DateTime before = await Timestamp();
        Assert.Equal("Ok", (await _normal.ExecuteAsync(Gather(alice, "alice", 1, 0, Tree), default)).Outcome);
        DateTime after = await Timestamp();
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.player_gather_cooldown WHERE user_id='alice' AND gather_node_id='startertown-forest-tree-01' AND next_available_at>=@before + interval '2 seconds' AND next_available_at<=@after + interval '2 seconds';",
            ("before", before), ("after", after)));
        // Fix the test clock boundary after checking the production two-second deadline.
        await Sql("UPDATE trade_proof.player_gather_cooldown SET next_available_at=clock_timestamp()+interval '1 hour' WHERE user_id='alice';");
        NormalProgressResponse cooling = await _normal.ExecuteAsync(Gather(alice, "alice", 2, 1, Tree), default);
        Assert.Equal("Cooldown", cooling.Outcome);
        Assert.True(cooling.Recorded);
        Assert.Equal("Ok", (await _normal.ExecuteAsync(Gather(bob, "bob", 1, 0, Tree), default)).Outcome);
        Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='material_wood';"));
        Assert.Equal(1L, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='bob' AND item_definition_id='material_wood';"));
        Assert.Equal(2L, await Scalar("SELECT count(*) FROM trade_proof.player_gather_cooldown WHERE gather_node_id='startertown-forest-tree-01';"));
    }

    [Fact]
    public async Task GatherRequiresTheExactActiveStarterTownOwner()
    {
        NormalSessionResponse session = await Register("alice");
        await ActivePlacement("alice", session, "StarterTownWest", 22);
        NormalProgressResponse wrongOwner = await _normal.ExecuteAsync(Gather(session, "alice", 1, 0, Tree), default);
        Assert.Equal("InvalidState", wrongOwner.Outcome);
        Assert.True(wrongOwner.Recorded);
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='material_wood';"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.player_gather_cooldown WHERE user_id='alice';"));
        Assert.Equal(0L, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));
    }

    [Theory]
    [InlineData("startertown_slime", "StarterTownEast", 23, 12, 1)]
    [InlineData("startertown_horn_rabbit", "StarterTownSouth", 24, 18, 0)]
    [InlineData("startertown_wild_boar", "StarterTownWest", 22, 26, 0)]
    public async Task EnemyEventRetryGrantsTheCatalogRewardsExactlyOnce(string enemy, string zoneName, int zoneNumber, int experience, int slimeJelly)
    {
        NormalSessionResponse session = await Register("alice");
        string placement = await ActivePlacement("alice", session, zoneName, zoneNumber);
        string zoneId = "startertown-instance-" + zoneNumber;
        ProgressServerEventEnvelope killed = new()
        {
            EventId = Guid.NewGuid().ToString("D"), EventKind = "EnemyKilled", UserId = "alice",
            SessionEpoch = session.SessionEpoch, PlacementId = placement, EventSequence = 1,
            ZoneId = zoneId, EnemyId = enemy,
        };

        ProgressServerEventResponse applied = await _events.ExecuteAsync(killed, zoneId, default);
        ProgressServerEventResponse replay = await _events.ExecuteAsync(killed, zoneId, default);
        Assert.Equal("Ok", applied.Outcome);
        Assert.True(applied.Recorded);
        Assert.Equal(experience, applied.Player!.Status!.Experience);
        Assert.Equal(slimeJelly, applied.Player.Inventory.Where(stack => stack.ItemId == "slime_jelly").Sum(stack => stack.Quantity));
        Assert.Equal(JsonSerializer.Serialize(applied), JsonSerializer.Serialize(replay));
        Assert.Equal(1L, await Scalar("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id='alice' AND event_kind='EnemyKilled';"));
        Assert.Equal(1L, await Scalar("SELECT kill_count FROM trade_proof.enemy_kill_count WHERE user_id='alice' AND enemy_id=@enemy;", ("enemy", enemy)));
        Assert.Equal(experience, await Scalar("SELECT experience_within_level FROM trade_proof.player_status WHERE user_id='alice';"));
        Assert.Equal(slimeJelly, await Scalar("SELECT COALESCE(SUM(quantity), 0) FROM trade_proof.inventory_stack WHERE user_id='alice' AND item_definition_id='slime_jelly';"));
        Assert.Equal(1L, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));
    }

    private async Task<NormalSessionResponse> Register(string user)
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_normal, user, "stage4", default);
        Assert.Equal("Ok", session.Outcome);
        return session;
    }

    private async Task<string> ActivePlacement(string user, NormalSessionResponse session, string zoneName, int zoneNumber)
    {
        string placement = Guid.NewGuid().ToString("D");
        await Sql("INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES(@user,@placement,@session,@zoneId,@zoneName,'Active');",
            ("user", user), ("placement", Guid.Parse(placement)), ("session", session.SessionEpoch),
            ("zoneId", "startertown-instance-" + zoneNumber), ("zoneName", zoneName));
        return placement;
    }

    private static NormalProgressCommandEnvelope Gather(NormalSessionResponse session, string user, long sequence, long revision, string node) =>
        CanonicalCutoverFixture.Command(session, user, new NormalProgressCommand
        {
            Operation = "Gather", GatherNodeId = node, CommandEpoch = session.CommandEpoch,
            Sequence = sequence, ExpectedProgressRevision = revision,
        });

    private async Task Sql(string sql, params (string Name, object Value)[] values)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> Scalar(string sql, params (string Name, object Value)[] values)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task<DateTime> Timestamp()
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new("SELECT clock_timestamp();", connection);
        return (DateTime)(await command.ExecuteScalarAsync())!;
    }
}
