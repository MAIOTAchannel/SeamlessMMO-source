using System.Text.Json;
using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ServerEventPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private NormalProgressService _normal = null!;
    private ServerEventService _events = null!;
    private NormalSessionResponse _session = null!;
    private readonly string _placement = Guid.NewGuid().ToString();
    private ItemCatalog _items = null!;
    private RewardCatalog _rewards = null!;
    private UserCommandDispatcher _dispatcher = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        await CanonicalCutoverFixture.ReadyAsync(_database);
        Assert.True(ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[{"id":"potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":1,"sellPrice":1}],"recipes":[]}""", out _items, out _));
        Assert.True(QuestCatalog.TryParse("""{"maxActiveQuests":2,"quests":[{"id":"kill","objectives":[{"kind":"Kill","targetId":"wolf","requiredCount":1}],"rewardExperience":200},{"id":"visit","objectives":[{"kind":"VisitZone","targetId":"Zone_2","requiredCount":1}],"rewardExperience":10}]}""", out QuestCatalog quests, out _));
        _rewards = RewardCatalog.From([new() { EnemyId = "wolf", Experience = 100, DropItemId = "potion", DropMaxStack = 10 }, new() { EnemyId = "zero", Experience = 0, DropItemId = "potion", DropMaxStack = 10 }]);
        _dispatcher = new UserCommandDispatcher();
        _normal = new NormalProgressService(_database, _dispatcher, _items, quests, SkillCatalog.Empty);
        _events = new ServerEventService(_database, _dispatcher, _rewards, _items, quests, SkillCatalog.Empty);
        _session = await CanonicalCutoverFixture.RegisterNormalAsync(_normal, "alice", "initial", CancellationToken.None);
        Assert.Equal("Ok", _session.Outcome);
        await Sql("INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES('alice',@p,@s,'instance-2','Zone_2','Active');", ("p", Guid.Parse(_placement)), ("s", _session.SessionEpoch));
    }
    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task CorruptStoredEventLatchesFailureAndStopsFurtherEvents()
    {
        var request = Event();
        Assert.True((await Run(request)).Recorded);
        await Sql("UPDATE trade_proof.reward_event_result SET outcome='NoChange';");
        Assert.Equal("Unavailable", (await Run(request)).Outcome);
        Assert.True(_database.HasSchemaFailure);
        Assert.False(await _database.IsRuntimeReadyAsync(default));
        Assert.Equal("Unavailable", (await Run(Event(2))).Outcome);
    }

    [Fact]
    public async Task StoredSuccessfulEventRequiresItsSnapshotShape()
    {
        ProgressServerEventEnvelope request = Event();
        Assert.Equal("Ok", (await Run(request)).Outcome);
        await Sql("UPDATE trade_proof.reward_event_result SET payload=payload-'Player';");
        Assert.Equal("Unavailable", (await Run(request)).Outcome);
        Assert.True(_database.HasSchemaFailure);
    }

    [Theory]
    [InlineData("UPDATE trade_proof.player_root SET progress_revision=9223372036854775807 WHERE user_id='alice';")]
    [InlineData("UPDATE trade_proof.player_status SET level=1000000,experience_within_level=99999999,unspent_skill_points=1000000 WHERE user_id='alice';")]
    public async Task LimitReachedEventsHaveNoSnapshotAndReplayExactly(string limitSql)
    {
        await Sql(limitSql);
        ProgressServerEventEnvelope request = Event();
        ProgressServerEventResponse recorded = await Run(request);
        ProgressServerEventResponse replay = await Run(request);
        Assert.Equal("LimitReached", recorded.Outcome); Assert.True(recorded.Recorded); Assert.Null(recorded.Player); Assert.Empty(recorded.ChangedDomains);
        Assert.Equal(JsonSerializer.Serialize(recorded), JsonSerializer.Serialize(replay));
    }

    [Fact]
    public async Task EquivalentGuidSpellingsReplayTheSameStoredEvent()
    {
        ProgressServerEventEnvelope request = Event();
        ProgressServerEventResponse recorded = await Run(request);
        request.EventId = "{" + request.EventId + "}";
        request.PlacementId = "{" + request.PlacementId + "}";
        ProgressServerEventResponse replay = await Run(request);
        Assert.Equal(JsonSerializer.Serialize(recorded), JsonSerializer.Serialize(replay)); Assert.False(_database.HasSchemaFailure);
    }

    [Fact]
    public async Task KillCommitsQuestStatusInventoryCompendiumAndReplaysExactly()
    {
        Assert.Equal("Ok", (await Accept("kill")).Outcome);
        ProgressServerEventEnvelope request = Event();
        ProgressServerEventResponse applied = await Run(request);
        Assert.Equal("Ok", applied.Outcome); Assert.True(applied.Recorded);
        Assert.Equal(2, applied.Player!.Status!.Level); Assert.Equal(1, applied.Player.Status.UnspentSkillPoints);
        Assert.Equal(0, applied.Player.Status.Experience);
        Assert.Equal(1, Assert.Single(applied.Player.EnemyKills).Count);
        Assert.Equal(2, Assert.Single(applied.Player.Quests).Status);
        Assert.Equal(1, Assert.Single(applied.Player.Inventory).Quantity);
        Assert.Equal("potion", Assert.Single(applied.Player.DiscoveredItems).ItemId);
        Assert.Equal(new[] { "Compendium", "Inventory", "Quest", "Status" }, applied.ChangedDomains);
        Assert.Equal(JsonSerializer.Serialize(applied), JsonSerializer.Serialize(await Run(request)));
        request.EnemyId = "zero";
        Assert.Equal("IdempotencyConflict", (await Run(request)).Outcome);
    }

    [Fact]
    public async Task ClosedPlacementAcceptsDelayedEventsAfterReconnectOnlyThroughFinalSequence()
    {
        await Sql("UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=2,close_reason='Sealed' WHERE user_id='alice';");
        Assert.Equal("Ok", (await CanonicalCutoverFixture.RegisterNormalAsync(_normal, "alice", "reconnect", CancellationToken.None)).Outcome);
        Assert.Equal("Ok", (await Run(Event(2))).Outcome);
        Assert.Equal("Ok", (await Run(Event(1))).Outcome);
        ProgressServerEventResponse pastFence = await Run(Event(3));
        Assert.Equal("PlacementInactive", pastFence.Outcome); Assert.True(pastFence.Recorded);
        ProgressServerEventEnvelope sameSequence = Event(2);
        Assert.Equal("IdempotencyConflict", (await Run(sameSequence)).Outcome);
    }

    [Fact]
    public async Task PreparedPlacementAndForeignIdentityCannotGrantRewards()
    {
        await Sql("UPDATE trade_proof.player_zone_placement SET state='Prepared' WHERE user_id='alice';");
        ProgressServerEventEnvelope request = Event();
        Assert.Equal("ZoneIdentityMismatch", (await _events.ExecuteAsync(request, "foreign", CancellationToken.None)).Outcome);
        Assert.Equal("PlacementInactive", (await Run(request)).Outcome);
        await Sql("UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id='alice';");
        Assert.Equal("PlacementInactive", (await Run(request)).Outcome);
        Assert.Empty((await Snapshot()).EnemyKills);
        request = Event(2); request.SessionEpoch++;
        Assert.Equal("PlacementMismatch", (await Run(request)).Outcome);
        var outbox = new ProgressInvalidationService(_database, _dispatcher);
        Assert.Empty((await outbox.ReadAsync(CanonicalCutoverFixture.Invalidation(_session, "alice"), default)).Events);
    }

    [Fact]
    public async Task VisitUsesStoredZoneNameAndDoesNotRunForPreparedPlacement()
    {
        Assert.Equal("Ok", (await Accept("visit")).Outcome);
        ProgressServerEventEnvelope request = Event();
        request.EventKind = "ZoneVisited"; request.EnemyId = string.Empty; request.TransferId = request.EventId;
        ProgressServerEventResponse response = await Run(request);
        Assert.Equal("Ok", response.Outcome); Assert.Equal(2, Assert.Single(response.Player!.Quests).Status);
        Assert.Equal(new[] { "Quest" }, response.ChangedDomains);
        Assert.Equal(JsonSerializer.Serialize(response), JsonSerializer.Serialize(await Run(request)));
        request.EventId = Guid.NewGuid().ToString(); request.EventSequence++;
        Assert.Equal("InvalidInput", (await Run(request)).Outcome);
        request.TransferId = request.EventId;
        Assert.Equal("NoChange", (await Run(request)).Outcome);
        var outbox = new ProgressInvalidationService(_database, _dispatcher);
        ProgressInvalidation[] notices = (await outbox.ReadAsync(CanonicalCutoverFixture.Invalidation(_session, "alice"), default)).Events;
        Assert.Equal(2, notices.Length);
        Assert.Empty(Assert.Single(notices, n => n.EventKind == "AcceptQuest").EventId);
        Assert.Equal(response.EventId, Assert.Single(notices, n => n.EventKind == "ZoneVisited").EventId);
    }

    [Fact]
    public async Task ResultInsertFailureRollsBackEveryChangedDomain()
    {
        await Accept("kill");
        string before = JsonSerializer.Serialize(await Snapshot());
        await Sql("CREATE FUNCTION trade_proof.fail_event() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced'; END $$; CREATE TRIGGER fail_event BEFORE INSERT ON trade_proof.reward_event_result FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_event();");
        ProgressServerEventEnvelope request = Event();
        ProgressServerEventResponse failed = await Run(request);
        Assert.Equal("Unavailable", failed.Outcome); Assert.False(failed.Recorded);
        Assert.Equal(before, JsonSerializer.Serialize(await Snapshot()));
        await Sql("DROP TRIGGER fail_event ON trade_proof.reward_event_result;");
        Assert.Equal("Ok", (await Run(request)).Outcome);
    }

    [Fact]
    public async Task FullInventoryStillCommitsKillsButDoesNotDiscoverAnUnreceivedDrop()
    {
        for (int slot = 0; slot < 24; slot++)
            await Sql("INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@id,'alice',@slot,'potion',1,10);", ("id", Guid.NewGuid()), ("slot", slot));
        ProgressServerEventResponse result = await Run(Event());
        Assert.Equal("Ok", result.Outcome); Assert.Equal(24, result.Player!.Inventory.Length);
        Assert.Empty(result.Player.DiscoveredItems); Assert.DoesNotContain("Inventory", result.ChangedDomains);
        Assert.Single(result.Player.EnemyKills);
    }

    [Fact]
    public async Task ZeroExperienceKillStillCountsAndGrantsDrop()
    {
        ProgressServerEventEnvelope request = Event(); request.EnemyId = "zero";
        ProgressServerEventResponse response = await Run(request);
        Assert.Equal("Ok", response.Outcome); Assert.Equal(0, response.Player!.Status!.Experience);
        Assert.Equal(1, response.Player.Status.Level); Assert.Single(response.Player.EnemyKills);
        Assert.Equal(new[] { "Compendium", "Inventory" }, response.ChangedDomains);
    }

    [Fact]
    public async Task SameSequenceConcurrentEventsCommitExactlyOnce()
    {
        ProgressServerEventResponse[] results = await Task.WhenAll(Run(Event()), Run(Event()));
        Assert.Single(results, r => r.Outcome == "Ok");
        Assert.Single(results, r => r.Outcome == "IdempotencyConflict");
        Assert.Equal(1, Assert.Single((await Snapshot()).EnemyKills).Count);
    }

    [Fact]
    public async Task VersionOneProofCannotBeAdoptedAsCanonical()
    {
        await using ProgressDatabase isolated = await IsolatedRewardDatabaseAsync();
        var proof = new KillRewardService(isolated, new UserCommandDispatcher(), _rewards, _items, isolatedProofMode: true);
        KillRewardRequest old = new() { UserId = "alice", SessionEpoch = _session.SessionEpoch, EventId = Guid.NewGuid().ToString(), EnemyId = "wolf" };
        KillRewardResponse first = await proof.ExecuteAsync(old, CancellationToken.None);
        Assert.Equal("Applied", first.Outcome);
        await CanonicalCutoverFixture.ReadyAsync(_database);
        await Assert.ThrowsAsync<NpgsqlException>(() => _database.InitializeCanonicalAsync(_items, default));
    }

    [Theory]
    [InlineData("DELETE FROM trade_proof.progress_cutover_state;")]
    [InlineData("DROP TABLE trade_proof.progress_cutover_state;")]
    [InlineData("UPDATE trade_proof.progress_cutover_state SET state='Legacy',source_manifest_sha256=NULL;")]
    [InlineData("UPDATE trade_proof.progress_cutover_state SET state='Importing';")]
    [InlineData("UPDATE trade_proof.progress_cutover_operation SET phase='Frozen';")]
    [InlineData("UPDATE trade_proof.progress_cutover_operation SET batch_manifest_sha256=repeat('b',64);")]
    [InlineData("DROP TABLE trade_proof.progress_cutover_operation;")]
    public async Task NewEventsRequireReadyButRecordedEventsStillReplay(string disable)
    {
        ProgressServerEventEnvelope recorded = Event();
        ProgressServerEventResponse before = await Run(recorded);
        Assert.Equal("Ok", before.Outcome);
        await Sql(disable);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await Run(recorded)));
        ProgressServerEventResponse blocked = await Run(Event(2));
        Assert.Equal("Unavailable", blocked.Outcome); Assert.False(blocked.Recorded);
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand count = new("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id='alice';", c);
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task CutoverReadDoesNotWaitForImporterRowLock()
    {
        await Sql("UPDATE trade_proof.progress_cutover_state SET state='Legacy',source_manifest_sha256=NULL;");
        await using NpgsqlConnection importer = await _database.OpenConnectionAsync(default);
        await using NpgsqlTransaction transaction = await importer.BeginTransactionAsync();
        await using NpgsqlCommand importing = new("UPDATE trade_proof.progress_cutover_state SET state='Importing',source_manifest_sha256=repeat('a',64) WHERE id=1;", importer, transaction);
        await importing.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.Equal("Unavailable", (await _events.ExecuteAsync(Event(), "instance-2", timeout.Token)).Outcome);
        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedRequestsUseFrozenValidatedInput(bool legacy)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<object?> blocker = _dispatcher.RunAsync<object>("alice", "test", async _ =>
        {
            entered.SetResult(); await release.Task; return new object();
        }, CancellationToken.None);
        await entered.Task;
        try
        {
            if (legacy)
            {
                await using ProgressDatabase isolated = await IsolatedRewardDatabaseAsync();
                var service = new KillRewardService(isolated, _dispatcher, _rewards, _items, isolatedProofMode: true);
                KillRewardRequest request = new() { UserId = "alice", SessionEpoch = _session.SessionEpoch, EventId = Guid.NewGuid().ToString(), EnemyId = "wolf" };
                string eventId = request.EventId;
                Task<KillRewardResponse> pending = service.ExecuteAsync(request, CancellationToken.None);
                Assert.False(pending.IsCompleted);
                request.UserId = "other"; request.EventId = "invalid"; request.EnemyId = "unknown";
                release.SetResult();
                KillRewardResponse result = await pending;
                Assert.Equal("Applied", result.Outcome); Assert.Equal(eventId, result.EventId);
            }
            else
            {
                ProgressServerEventEnvelope request = Event();
                string eventId = request.EventId;
                Task<ProgressServerEventResponse> pending = Run(request);
                Assert.False(pending.IsCompleted);
                request.UserId = "other"; request.EventId = "invalid"; request.EventSequence = -1;
                release.SetResult();
                ProgressServerEventResponse result = await pending;
                Assert.Equal("Ok", result.Outcome); Assert.Equal(eventId, result.EventId);
            }
        }
        finally { release.TrySetResult(); await blocker; }
    }

    [Fact]
    public async Task LateEventPublishesTheCommittedRevisionToTheNewSession()
    {
        await Sql("UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=1,close_reason='Sealed' WHERE user_id='alice';");
        NormalSessionResponse current = await CanonicalCutoverFixture.RegisterNormalAsync(_normal, "alice", "reconnected", default);
        Assert.Equal("Ok", current.Outcome);
        ProgressServerEventEnvelope request = Event();
        ProgressServerEventResponse committed = await Run(request);
        Assert.Equal("Ok", committed.Outcome);
        var outbox = new ProgressInvalidationService(_database, _dispatcher);
        Assert.Equal("SessionExpired", (await outbox.ReadAsync(CanonicalCutoverFixture.Invalidation(_session, "alice"), default)).Outcome);
        ProgressInvalidationResponse notice = await outbox.ReadAsync(CanonicalCutoverFixture.Invalidation(current, "alice"), default);
        ProgressInvalidation entry = Assert.Single(notice.Events);
        Assert.Equal(request.EventId, entry.EventId); Assert.Equal("EnemyKilled", entry.EventKind);
        Assert.Equal(committed.ProgressRevision, entry.ProgressRevision);
        await Run(request);
        Assert.Single((await outbox.ReadAsync(CanonicalCutoverFixture.Invalidation(current, "alice"), default)).Events);
        PlayerQueryResponse snapshot = await _normal.QueryAsync(CanonicalCutoverFixture.Query(current, "alice"), default);
        Assert.Equal(committed.ProgressRevision, snapshot.Player!.ProgressRevision);
        Assert.Equal("Ok", (await outbox.AckAsync(CanonicalCutoverFixture.Invalidation(current, "alice", snapshot.Player.ProgressRevision), default)).Outcome);
        Assert.Empty((await outbox.ReadAsync(CanonicalCutoverFixture.Invalidation(current, "alice"), default)).Events);
    }

    [Fact]
    public async Task EventOutboxInsertFailureRollsBackAllDomainsAndTheResult()
    {
        string before = JsonSerializer.Serialize(await Snapshot());
        await Sql("CREATE FUNCTION trade_proof.fail_event_outbox() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced'; END $$; CREATE TRIGGER fail_event_outbox BEFORE INSERT ON trade_proof.player_progress_outbox FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_event_outbox();");
        ProgressServerEventEnvelope request = Event();
        ProgressServerEventResponse failed = await Run(request);
        Assert.Equal("Unavailable", failed.Outcome); Assert.False(failed.Recorded);
        Assert.Equal(before, JsonSerializer.Serialize(await Snapshot()));
        await Sql("DROP TRIGGER fail_event_outbox ON trade_proof.player_progress_outbox;");
        Assert.Equal("Ok", (await Run(request)).Outcome);
        var outbox = new ProgressInvalidationService(_database, _dispatcher);
        Assert.Equal(request.EventId, Assert.Single((await outbox.ReadAsync(CanonicalCutoverFixture.Invalidation(_session, "alice"), default)).Events).EventId);
    }

    [Fact]
    public async Task EventBackpressureDoesNotRecordAndAckAllowsTheSameEvent()
    {
        await Sql("INSERT INTO trade_proof.player_progress_outbox(outbox_id,user_id,progress_revision,event_kind) SELECT gen_random_uuid(),'alice',n,'Buy' FROM generate_series(1,1024) n; UPDATE trade_proof.player_root SET progress_revision=1024 WHERE user_id='alice';");
        ProgressServerEventEnvelope request = Event();
        ProgressServerEventResponse blocked = await Run(request);
        Assert.Equal("OutboxBackpressure", blocked.Outcome); Assert.False(blocked.Recorded);
        Assert.Empty((await Snapshot()).EnemyKills);
        var outbox = new ProgressInvalidationService(_database, _dispatcher);
        Assert.True((await outbox.AckAsync(CanonicalCutoverFixture.Invalidation(_session, "alice", 1024), default)).Remaining);
        ProgressServerEventResponse committed = await Run(request);
        Assert.Equal("Ok", committed.Outcome); Assert.Equal(1025, committed.ProgressRevision);
    }

    [Theory]
    [InlineData("UnknownEnemy", "UnknownEnemy")]
    [InlineData("NoChange", "NoChange")]
    [InlineData("StatusLimit", "LimitReached")]
    [InlineData("RevisionLimit", "LimitReached")]
    public async Task FullOutboxStillRecordsTerminalEventsWithoutAddingNotifications(string scenario, string expected)
    {
        await Sql("INSERT INTO trade_proof.player_progress_outbox(outbox_id,user_id,progress_revision,event_kind) SELECT gen_random_uuid(),'alice',n,'Buy' FROM generate_series(1,1024) n; UPDATE trade_proof.player_root SET progress_revision=1024 WHERE user_id='alice';");
        ProgressServerEventEnvelope request = Event();
        if (scenario == "UnknownEnemy") request.EnemyId = "unknown";
        if (scenario == "NoChange")
        {
            request.EventKind = "ZoneVisited"; request.EnemyId = string.Empty; request.TransferId = request.EventId;
        }
        if (scenario == "StatusLimit")
            await Sql("UPDATE trade_proof.player_status SET level=1000000,experience_within_level=99999999 WHERE user_id='alice';");
        if (scenario == "RevisionLimit")
            await Sql("UPDATE trade_proof.player_root SET progress_revision=9223372036854775807 WHERE user_id='alice';");
        string before = JsonSerializer.Serialize(await Snapshot());
        ProgressServerEventResponse response = await Run(request);
        Assert.Equal(expected, response.Outcome); Assert.True(response.Recorded);
        Assert.Equal(JsonSerializer.Serialize(response), JsonSerializer.Serialize(await Run(request)));
        Assert.Equal(before, JsonSerializer.Serialize(await Snapshot()));
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand count = new("SELECT count(*) FROM trade_proof.player_progress_outbox;", c);
        Assert.Equal(1024L, await count.ExecuteScalarAsync());
    }

    private ProgressServerEventEnvelope Event(long sequence = 1) => new()
    {
        EventId = Guid.NewGuid().ToString(), EventKind = "EnemyKilled", UserId = "alice", SessionEpoch = _session.SessionEpoch,
        PlacementId = _placement, EventSequence = sequence, ZoneId = "instance-2", EnemyId = "wolf",
    };
    private async Task<ProgressDatabase> IsolatedRewardDatabaseAsync()
    {
        // Model the old proof before its target acquired a cutover operation, then reattach Canonical explicitly where needed.
        await Sql("DELETE FROM trade_proof.progress_cutover_operation; DROP TABLE trade_proof.progress_cutover_state;");
        var database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await database.InitializeAsync(default);
        return database;
    }
    private Task<ProgressServerEventResponse> Run(ProgressServerEventEnvelope request) => _events.ExecuteAsync(request, "instance-2", CancellationToken.None);
    private Task<NormalProgressResponse> Accept(string quest) => _normal.ExecuteAsync(CanonicalCutoverFixture.Command(_session, "alice", new()
    {
        Operation = "AcceptQuest", QuestId = quest, CommandEpoch = _session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0,
    }), CancellationToken.None);
    private async Task<PlayerSnapshot> Snapshot()
    {
        PlayerQueryResponse response = await _normal.QueryAsync(CanonicalCutoverFixture.Query(_session, "alice"), CancellationToken.None);
        Assert.Equal("Ok", response.Outcome); return response.Player!;
    }
    private async Task Sql(string sql, params (string Name, object Value)[] values)
    {
        await using NpgsqlConnection c = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlCommand q = new(sql, c);
        foreach (var value in values) q.Parameters.AddWithValue(value.Name, value.Value);
        await q.ExecuteNonQueryAsync();
    }
}
