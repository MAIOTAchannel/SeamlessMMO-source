using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class NormalProgressStage3PostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private NormalProgressService _service = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        await CanonicalCutoverFixture.ReadyAsync(_database);
        _service = new NormalProgressService(_database, new UserCommandDispatcher(), Items(), Quests(), Skills());
    }
    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task NewOperationsPersistAllSnapshotsReplayAndEnforceSkillPointRules()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "stage3", CancellationToken.None);
        Assert.Equal("Ok", session.Outcome);
        Assert.Equal(1, session.Player!.Status!.Level);
        Assert.Equal(new[] { "root" }, session.Player.LearnedSkillIds);
        Assert.Equal(6, session.Player.SkillLoadout.Length);

        long revision = 0; long sequence = 0;
        async Task<NormalProgressResponse> Run(string operation, Action<NormalProgressCommand>? fill = null)
        {
            NormalProgressCommand command = new() { Operation = operation, CommandEpoch = session.CommandEpoch, Sequence = ++sequence, ExpectedProgressRevision = revision };
            fill?.Invoke(command);
            NormalProgressResponse response = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), CancellationToken.None);
            Assert.Equal("Ok", response.Outcome); revision = response.ProgressRevision; return response;
        }
        await Run("SetCharacterClass", command => command.CharacterClass = 1);
        await Run("AcceptQuest", command => command.QuestId = "q1");
        await Run("AbandonQuest", command => command.QuestId = "q1");
        await Run("AcceptQuest", command => command.QuestId = "q1");
        await Task.Delay(550);
        await using (NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None))
        await using (NpgsqlCommand completed = new("UPDATE trade_proof.player_quest SET status=2 WHERE user_id='alice' AND quest_id='q1'; UPDATE trade_proof.player_quest_objective SET objective_count=1 WHERE user_id='alice' AND quest_id='q1';", c))
            await completed.ExecuteNonQueryAsync();
        NormalProgressResponse claimed = await Run("ClaimQuestReward", command => command.QuestId = "q1");
        Assert.Equal(2, claimed.Player!.Status!.Level); Assert.Equal(100, claimed.Player.Status.Experience); Assert.Equal(1, claimed.Player.Status.UnspentSkillPoints);
        await Task.Delay(550);
        await Run("UnlockSkill", command => command.SkillId = "child");
        await Task.Delay(550);
        NormalProgressResponse assigned = await Run("AssignSkillLoadout", command => { command.SkillId = "child"; command.LoadoutSlot = 0; });
        Assert.Equal("child", assigned.Player!.SkillLoadout[0]); Assert.Equal(200, assigned.Player.ClaimedExperience);
        Assert.Equal(new[] { "child", "root" }, assigned.Player.LearnedSkillIds);
        Assert.Equal(new[] { "q1" }, assigned.Player.Quests.Select(q => q.QuestId).ToArray());
        NormalProgressCommand replayCommand = new() { Operation = "AssignSkillLoadout", SkillId = "child", LoadoutSlot = 0, CommandEpoch = session.CommandEpoch, Sequence = sequence, ExpectedProgressRevision = revision - 1 };
        NormalProgressResponse replay = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", replayCommand), CancellationToken.None);
        Assert.Equal("Ok", replay.Outcome); Assert.Equal(assigned.ProgressRevision, replay.ProgressRevision);

        await Task.Delay(550);
        NormalProgressResponse noPoints = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "UnlockSkill", SkillId = "child2", CommandEpoch = session.CommandEpoch, Sequence = ++sequence, ExpectedProgressRevision = revision }), CancellationToken.None);
        Assert.Equal("NotEnoughPoints", noPoints.Outcome); Assert.True(noPoints.Recorded);
    }

    [Fact]
    public async Task FailedResultInsertRollsBackQuestAndStatusTogether()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "atomic", CancellationToken.None);
        await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "AcceptQuest", QuestId = "q1", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0 }), CancellationToken.None);
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        await using (NpgsqlCommand completed = new("UPDATE trade_proof.player_quest SET status=2 WHERE user_id='alice' AND quest_id='q1'; UPDATE trade_proof.player_quest_objective SET objective_count=1 WHERE user_id='alice' AND quest_id='q1'; INSERT INTO trade_proof.player_learned_skill(user_id,skill_id) VALUES('alice','child'); UPDATE trade_proof.player_skill_loadout SET skill_id='child' WHERE user_id='alice' AND slot_no=0; INSERT INTO trade_proof.player_discovered_item(user_id,item_definition_id,definition_version) VALUES('alice','potion',1); INSERT INTO trade_proof.enemy_kill_count(user_id,enemy_id,kill_count) VALUES('alice','wolf',1);", c))
            await completed.ExecuteNonQueryAsync();
        string before = await CanonicalRowsAsync(c);
        await using (NpgsqlCommand fail = new("CREATE FUNCTION trade_proof.fail_stage3_result() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced'; END $$; CREATE TRIGGER fail_stage3_result BEFORE INSERT ON trade_proof.normal_command_result FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_stage3_result();", c))
            await fail.ExecuteNonQueryAsync();
        NormalProgressResponse failed = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "ClaimQuestReward", QuestId = "q1", CommandEpoch = session.CommandEpoch, Sequence = 2, ExpectedProgressRevision = 1 }), CancellationToken.None);
        Assert.Equal("Unavailable", failed.Outcome);
        Assert.Equal(before, await CanonicalRowsAsync(c));
    }

    [Fact]
    public async Task ClaimedExperienceBeyondIntMaxPersistsAndReplaysExactly()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "claim-limit", CancellationToken.None);
        Assert.Equal("Ok", (await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "AcceptQuest", QuestId = "q1", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0 }), default)).Outcome);
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(default);
        await using (NpgsqlCommand prepared = new("UPDATE trade_proof.player_quest SET status=2 WHERE user_id='alice' AND quest_id='q1'; UPDATE trade_proof.player_quest_objective SET objective_count=1 WHERE user_id='alice' AND quest_id='q1'; UPDATE trade_proof.player_quest_summary SET claimed_experience=2147483647 WHERE user_id='alice';", c))
            await prepared.ExecuteNonQueryAsync();
        var command = new NormalProgressCommand { Operation = "ClaimQuestReward", QuestId = "q1", CommandEpoch = session.CommandEpoch, Sequence = 2, ExpectedProgressRevision = 1 };
        NormalProgressResponse applied = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default);
        NormalProgressResponse replay = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default);
        Assert.Equal("Ok", applied.Outcome); Assert.True(applied.Recorded); Assert.Equal(2_147_483_847L, applied.Player!.ClaimedExperience);
        Assert.Equal("Ok", replay.Outcome); Assert.True(replay.Recorded); Assert.Equal(2_147_483_847L, replay.Player!.ClaimedExperience);
        await using NpgsqlCommand persisted = new("SELECT claimed_experience FROM trade_proof.player_quest_summary WHERE user_id='alice';", c);
        Assert.Equal(2_147_483_847L, (long)(await persisted.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ClaimedExperienceLongOverflowRejectsWithoutChangingCanonicalState()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "claim-overflow", CancellationToken.None);
        Assert.Equal("Ok", (await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "AcceptQuest", QuestId = "q1", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0 }), default)).Outcome);
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(default);
        await using (NpgsqlCommand prepared = new("UPDATE trade_proof.player_quest SET status=2 WHERE user_id='alice' AND quest_id='q1'; UPDATE trade_proof.player_quest_objective SET objective_count=1 WHERE user_id='alice' AND quest_id='q1'; UPDATE trade_proof.player_quest_summary SET claimed_experience=9223372036854775608 WHERE user_id='alice';", c))
            await prepared.ExecuteNonQueryAsync();
        string before = await CanonicalRowsAsync(c);
        var command = new NormalProgressCommand { Operation = "ClaimQuestReward", QuestId = "q1", CommandEpoch = session.CommandEpoch, Sequence = 2, ExpectedProgressRevision = 1 };
        NormalProgressResponse rejected = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default);
        NormalProgressResponse replay = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default);
        Assert.Equal("LimitReached", rejected.Outcome); Assert.True(rejected.Recorded); Assert.Null(rejected.Player);
        Assert.Equal("LimitReached", replay.Outcome); Assert.True(replay.Recorded); Assert.Null(replay.Player);
        Assert.Equal(before, await CanonicalRowsAsync(c));
    }

    [Theory]
    [InlineData("wallet", "DELETE FROM trade_proof.wallet WHERE user_id='alice';")]
    [InlineData("status", "DELETE FROM trade_proof.player_status WHERE user_id='alice';")]
    [InlineData("summary", "DELETE FROM trade_proof.player_quest_summary WHERE user_id='alice';")]
    [InlineData("learned", "DELETE FROM trade_proof.player_learned_skill WHERE user_id='alice' AND skill_id='root';")]
    [InlineData("loadout", "DELETE FROM trade_proof.player_skill_loadout WHERE user_id='alice' AND slot_no=5;")]
    public async Task CanonicalImportFailureMakesQueryAndSessionUnavailableWithoutRepairingRows(string missingRow, string deleteSql)
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "invalid", CancellationToken.None);
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        await using (NpgsqlCommand damage = new(deleteSql, c))
            await damage.ExecuteNonQueryAsync();
        PlayerQueryResponse query = await _service.QueryAsync(CanonicalCutoverFixture.Query(session, "alice"), CancellationToken.None);
        Assert.Equal("Unavailable", query.Outcome); Assert.True(_database.HasCatalogFailure);
        NormalSessionResponse retry = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "invalid", CancellationToken.None);
        Assert.Equal("Unavailable", retry.Outcome);
        string countSql = missingRow switch
        {
            "wallet" => "SELECT count(*) FROM trade_proof.wallet WHERE user_id='alice';",
            "status" => "SELECT count(*) FROM trade_proof.player_status WHERE user_id='alice';",
            "summary" => "SELECT count(*) FROM trade_proof.player_quest_summary WHERE user_id='alice';",
            "learned" => "SELECT count(*) FROM trade_proof.player_learned_skill WHERE user_id='alice' AND skill_id='root';",
            _ => "SELECT count(*) FROM trade_proof.player_skill_loadout WHERE user_id='alice';",
        };
        await using NpgsqlCommand count = new(countSql, c);
        Assert.Equal(missingRow == "loadout" ? 5L : 0L, Convert.ToInt64(await count.ExecuteScalarAsync()));
    }

    private static async Task<string> CanonicalRowsAsync(NpgsqlConnection c)
    {
        const string sql = """
            SELECT jsonb_build_object(
              'status',(SELECT to_jsonb(s) FROM trade_proof.player_status s WHERE s.user_id='alice'),
              'summary',(SELECT claimed_experience FROM trade_proof.player_quest_summary WHERE user_id='alice'),
              'quests',COALESCE((SELECT jsonb_agg(to_jsonb(q) ORDER BY q.quest_id) FROM trade_proof.player_quest q WHERE q.user_id='alice'),'[]'::jsonb),
              'objectives',COALESCE((SELECT jsonb_agg(to_jsonb(o) ORDER BY o.quest_id,o.objective_index) FROM trade_proof.player_quest_objective o WHERE o.user_id='alice'),'[]'::jsonb),
              'learned',COALESCE((SELECT jsonb_agg(to_jsonb(s) ORDER BY s.skill_id) FROM trade_proof.player_learned_skill s WHERE s.user_id='alice'),'[]'::jsonb),
              'loadout',COALESCE((SELECT jsonb_agg(to_jsonb(l) ORDER BY l.slot_no) FROM trade_proof.player_skill_loadout l WHERE l.user_id='alice'),'[]'::jsonb),
              'discoveries',COALESCE((SELECT jsonb_agg(to_jsonb(d) ORDER BY d.item_definition_id,d.definition_version) FROM trade_proof.player_discovered_item d WHERE d.user_id='alice'),'[]'::jsonb),
              'kills',COALESCE((SELECT jsonb_agg(to_jsonb(k) ORDER BY k.enemy_id) FROM trade_proof.enemy_kill_count k WHERE k.user_id='alice'),'[]'::jsonb))::text;
            """;
        await using NpgsqlCommand snapshot = new(sql, c);
        return (string)(await snapshot.ExecuteScalarAsync())!;
    }

    private static ItemCatalog Items()
    {
        Assert.True(ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[{"id":"potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":1,"sellPrice":1}],"recipes":[]}""", out ItemCatalog catalog, out string error), error); return catalog;
    }
    private static QuestCatalog Quests()
    {
        Assert.True(QuestCatalog.TryParse("""{"maxActiveQuests":2,"quests":[{"id":"q1","objectives":[{"kind":"Kill","targetId":"wolf","requiredCount":1}],"rewardExperience":200}]}""", out QuestCatalog catalog, out string error), error); return catalog;
    }
    private static SkillCatalog Skills()
    {
        Assert.True(SkillCatalog.TryParse("""{"skills":[{"id":"root","requiredLevel":1,"pointCost":0,"effectKind":"Heal","valuePercent":1},{"id":"child","requiredLevel":2,"pointCost":1,"parentSkillId":"root","effectKind":"Heal","valuePercent":1},{"id":"child2","requiredLevel":2,"pointCost":1,"parentSkillId":"root","effectKind":"Heal","valuePercent":1}]}""", out SkillCatalog catalog, out string error), error); return catalog;
    }
}
