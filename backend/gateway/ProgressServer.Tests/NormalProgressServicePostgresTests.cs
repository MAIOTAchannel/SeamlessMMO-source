using GatewayServer;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class NormalProgressServicePostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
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
        _service = new NormalProgressService(_database, new UserCommandDispatcher(), Catalog());
    }

    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task EightInventoryOperationsPersistCanonicalRowsAndStackIdentity()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        Assert.Equal("Ok", session.Outcome); Assert.Equal(100, session.Player!.Gold); Assert.Equal(3, session.Player.Inventory.Single().Quantity);
        long epoch = session.CommandEpoch; long revision = 0;
        long sequence = 0;
        async Task<NormalProgressResponse> Command(string operation, Action<NormalProgressCommand> fill)
        {
            var command = new NormalProgressCommand { Operation = operation, CommandEpoch = epoch, Sequence = ++sequence, ExpectedProgressRevision = revision };
            fill(command); NormalProgressResponse response = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), CancellationToken.None);
            Assert.Equal("Ok", response.Outcome); revision = response.ProgressRevision; return response;
        }
        await Command("UseItem", c => c.SlotIndex = 0);
        await Command("Craft", c => c.RecipeId = "recipe_large");
        NormalProgressResponse discard = await Command("DiscardItem", c => { c.SlotIndex = 0; c.Count = 1; });
        NormalProgressResponse bought = await Command("Buy", c => { c.ItemId = "sword_basic"; c.Count = 1; });
        await Task.Delay(2000);
        ProgressInventoryStack sword = bought.Player!.Inventory.Single(x => x.ItemId == "sword_basic");
        NormalProgressResponse equipped = await Command("Equip", c => c.SlotIndex = sword.Slot);
        Assert.Equal(sword.StackId, equipped.Player!.Equipment.Single().StackId);
        NormalProgressResponse unequipped = await Command("Unequip", c => c.EquipmentSlot = 0);
        Assert.Equal(sword.StackId, unequipped.Player!.Inventory.Single(x => x.ItemId == "sword_basic").StackId);
        NormalProgressResponse gathered = await Command("Gather", c => c.GatherNodeId = "forest-tree");
        int woodSlot = gathered.Player!.Inventory.Single(x => x.ItemId == "material_wood").Slot;
        await Command("Sell", c => { c.SlotIndex = woodSlot; c.Count = 1; });
        Assert.Equal(8, revision);
        Assert.DoesNotContain(discard.Player!.Inventory, x => x.ItemId == "potion_large");
    }

    [Fact]
    public async Task ReplaysNormalResultAndKeepsRejectedCommandDurable()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        var command = new NormalProgressCommand { Operation = "Buy", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, ItemId = "sword_basic", Count = 99 };
        NormalProgressResponse rejected = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), CancellationToken.None);
        NormalProgressResponse replay = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), CancellationToken.None);
        Assert.Equal("NotEnoughGold", rejected.Outcome); Assert.True(rejected.Recorded); Assert.Equal(rejected.Outcome, replay.Outcome);
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var query = new Npgsql.NpgsqlCommand("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id='alice' AND sequence=1;", connection);
        Assert.Equal(1L, Convert.ToInt64(await query.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task CrossUserStoredNormalSnapshotLatchesSchemaFailure()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        var envelope = CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0 });
        Assert.Equal("Ok", (await _service.ExecuteAsync(envelope, CancellationToken.None)).Outcome);
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using (var corrupt = new Npgsql.NpgsqlCommand("UPDATE trade_proof.normal_command_result SET payload=jsonb_set(payload,'{Player,UserId}','\"bob\"'::jsonb);", connection))
            await corrupt.ExecuteNonQueryAsync();
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(envelope, CancellationToken.None)).Outcome);
        Assert.True(_database.HasSchemaFailure);
    }

    [Theory]
    [InlineData("Buy", "[\"Wallet\",\"Inventory\"]")]
    [InlineData("Equip", "[\"Inventory\",\"Equipment\"]")]
    public async Task StoredNormalChangedDomainsRequireCanonicalOrder(string operation, string reversedDomains)
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "changed-domains", default);
        NormalProgressCommand command;
        if (operation == "Buy")
        {
            command = new NormalProgressCommand { Operation = "Buy", ItemId = "sword_basic", Count = 1, CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0 };
            Assert.Equal("Ok", (await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default)).Outcome);
        }
        else
        {
            var buy = new NormalProgressCommand { Operation = "Buy", ItemId = "sword_basic", Count = 1, CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0 };
            NormalProgressResponse bought = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", buy), default);
            ProgressInventoryStack sword = bought.Player!.Inventory.Single(stack => stack.ItemId == "sword_basic");
            command = new NormalProgressCommand { Operation = "Equip", SlotIndex = sword.Slot, CommandEpoch = session.CommandEpoch, Sequence = 2, ExpectedProgressRevision = 1 };
            Assert.Equal("Ok", (await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default)).Outcome);
        }
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using (var corrupt = new Npgsql.NpgsqlCommand("UPDATE trade_proof.normal_command_result SET payload=jsonb_set(payload,'{ChangedDomains}',CAST(@domains AS jsonb)) WHERE user_id='alice' AND epoch=@epoch AND sequence=@sequence;", connection))
        {
            corrupt.Parameters.AddWithValue("domains", reversedDomains); corrupt.Parameters.AddWithValue("epoch", command.CommandEpoch); corrupt.Parameters.AddWithValue("sequence", command.Sequence);
            await corrupt.ExecuteNonQueryAsync();
        }
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default)).Outcome);
        Assert.True(_database.HasSchemaFailure);
    }

    [Fact]
    public async Task CanonicalReaderTypeMismatchLatchesSchemaFailureDuringWrite()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using (var corrupt = new Npgsql.NpgsqlCommand("ALTER TABLE trade_proof.inventory_stack ALTER COLUMN definition_version TYPE text USING definition_version::text;", connection))
            await corrupt.ExecuteNonQueryAsync();
        NormalProgressResponse result = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0 }), CancellationToken.None);
        Assert.Equal("Unavailable", result.Outcome);
        Assert.True(_database.HasSchemaFailure);
    }

    [Theory]
    [InlineData("wallet", "ALTER TABLE trade_proof.wallet DROP CONSTRAINT wallet_balance_check; ALTER TABLE trade_proof.wallet ALTER COLUMN balance TYPE text USING balance::text;", true)]
    [InlineData("claimed", "ALTER TABLE trade_proof.player_quest_summary DROP CONSTRAINT player_quest_summary_claimed_experience_check; ALTER TABLE trade_proof.player_quest_summary ALTER COLUMN claimed_experience TYPE text USING claimed_experience::text;", false)]
    public async Task CanonicalScalarTypeMismatchLatchesQueryOrCommandAndPersistsAfterRepair(string _, string damageSql, bool queryFirst)
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "scalar-type", default);
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using (var damage = new Npgsql.NpgsqlCommand(damageSql, connection)) await damage.ExecuteNonQueryAsync();
        if (queryFirst)
            Assert.Equal("Unavailable", (await _service.QueryAsync(CanonicalCutoverFixture.Query(session, "alice"), default)).Outcome);
        else
            Assert.Equal("Unavailable", (await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "UseItem", SlotIndex = 0, CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0 }), default)).Outcome);
        Assert.True(_database.HasSchemaFailure);
        string repair = queryFirst
            ? "ALTER TABLE trade_proof.wallet ALTER COLUMN balance TYPE bigint USING balance::bigint;"
            : "ALTER TABLE trade_proof.player_quest_summary ALTER COLUMN claimed_experience TYPE bigint USING claimed_experience::bigint;";
        await using (var repairCommand = new Npgsql.NpgsqlCommand(repair, connection)) await repairCommand.ExecuteNonQueryAsync();
        Assert.Equal("Unavailable", (await _service.QueryAsync(CanonicalCutoverFixture.Query(session, "alice"), default)).Outcome);
    }

    [Fact]
    public async Task MissingGenerationLatchesTheRuntimeAndStaysUnavailableAfterRepair()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        var envelope = CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0 });
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using (var damage = new Npgsql.NpgsqlCommand("DELETE FROM trade_proof.service_state WHERE id=1;", connection)) await damage.ExecuteNonQueryAsync();
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(envelope, default)).Outcome); Assert.True(_database.HasSchemaFailure); Assert.False(await _database.IsRuntimeReadyAsync(default));
        await using (var repair = new Npgsql.NpgsqlCommand("INSERT INTO trade_proof.service_state(id,generation) VALUES(1,@generation);", connection)) { repair.Parameters.AddWithValue("generation", _database.Generation); await repair.ExecuteNonQueryAsync(); }
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(envelope, default)).Outcome); Assert.False(await _database.IsRuntimeReadyAsync(default));
    }

    [Fact]
    public async Task DifferentLongGenerationRejectsAStaleWorkerWithoutLatchingSchema()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using (var stale = new Npgsql.NpgsqlCommand("UPDATE trade_proof.service_state SET generation=generation+1 WHERE id=1;", connection)) await stale.ExecuteNonQueryAsync();
        var envelope = CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0 });
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(envelope, default)).Outcome); Assert.False(_database.HasSchemaFailure);
    }

    [Fact]
    public async Task NormalAndTradeCannotConsumeTheSameEpochSequence()
    {
        ItemCatalog catalog = Catalog();
        var trade = new TradeService(_database, new UserCommandDispatcher(), catalog);
        NormalSessionResponse alice = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "normal-gateway", CancellationToken.None);
        Assert.Equal("Ok", (await CanonicalCutoverFixture.RegisterNormalAsync(_service, "bob", "trade-gateway", CancellationToken.None)).Outcome);
        NormalProgressResponse normal = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(alice, "alice", new NormalProgressCommand { Operation = "UseItem", CommandEpoch = alice.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0 }), CancellationToken.None);
        Assert.Equal("Ok", normal.Outcome);
        TradeResponse conflict = await trade.ExecuteAsync(new ProgressCommandRequest
        {
            UserId = "alice", SessionEpoch = alice.SessionEpoch,
            Command = new TradeRequest { Operation = "CreateTrade", CommandEpoch = alice.CommandEpoch, Sequence = 1, PeerUserId = "bob" },
        }, CancellationToken.None);
        Assert.Equal("IdempotencyConflict", conflict.Outcome);
    }

    [Fact]
    public async Task ResultInsertFailureRollsBackInventoryRevisionAndCommand()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using (var command = new Npgsql.NpgsqlCommand("CREATE FUNCTION trade_proof.fail_normal_result_for_test() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced normal result failure'; END $$; CREATE TRIGGER fail_normal_result_for_test BEFORE INSERT ON trade_proof.normal_command_result FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_normal_result_for_test();", connection))
            await command.ExecuteNonQueryAsync();
        NormalProgressResponse failed = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", new NormalProgressCommand { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0 }), CancellationToken.None);
        Assert.Equal("Unavailable", failed.Outcome); Assert.False(failed.Recorded);
        PlayerQueryResponse reread = await _service.QueryAsync(CanonicalCutoverFixture.Query(session, "alice"), CancellationToken.None);
        Assert.Equal("Ok", reread.Outcome); Assert.Equal(0, reread.Player!.ProgressRevision); Assert.Equal(3, reread.Player.Inventory.Single().Quantity);
        await using var count = new Npgsql.NpgsqlCommand("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id='alice';", connection);
        Assert.Equal(0L, Convert.ToInt64(await count.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task RecordedGatherQueryReturnsOnlyTheExactStoredResultAfterConsumerReplacement()
    {
        NormalSessionResponse originalSession = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gather-recorded-original", default);
        NormalProgressCommand command = new() { Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = originalSession.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0 };
        NormalProgressCommandEnvelope original = CanonicalCutoverFixture.Command(originalSession, "alice", command);
        NormalProgressResponse recorded = await _service.ExecuteAsync(original, default);
        Assert.Equal("Ok", recorded.Outcome); Assert.True(recorded.Recorded);
        await using (Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default))
        await using (Npgsql.NpgsqlCommand hash = new("SELECT input_hash FROM trade_proof.normal_command_result WHERE user_id=@u AND epoch=@e AND sequence=@s;", connection))
        {
            hash.Parameters.AddWithValue("u", original.UserId); hash.Parameters.AddWithValue("e", original.Command.CommandEpoch); hash.Parameters.AddWithValue("s", original.Command.Sequence);
            Assert.Equal(NormalProgressCommandHash.Compute(original.Command), (string?)await hash.ExecuteScalarAsync());
        }
        NormalProgressRecordedQueryResponse sameConsumer = await _service.ReplayRecordedAsync(
            RecordedQuery(original, originalSession, original.ConsumerClaimId, original.RoutingOwnerFencingToken), default);
        Assert.Equal("ConsumerSuperseded", sameConsumer.Outcome); Assert.Null(sameConsumer.RecordedResponse);

        NormalSessionResponse currentSession = await ReplaceConsumerAsync(original, "00000000-0000-0000-0000-000000000701", original.RoutingOwnerFencingToken + 1);
        Assert.Equal(originalSession.SessionEpoch, currentSession.SessionEpoch);
        Assert.Equal(originalSession.ConsumerEpoch + 1, currentSession.ConsumerEpoch);
        NormalProgressRecordedQueryRequest query = RecordedQuery(original, currentSession, "00000000-0000-0000-0000-000000000701", original.RoutingOwnerFencingToken + 1);
        string baseline = await QueryRowsAsync();

        NormalProgressRecordedQueryResponse replay = await _service.ReplayRecordedAsync(query, default);
        Assert.Equal("Recorded", replay.Outcome); Assert.NotNull(replay.RecordedResponse); Assert.True(replay.RecordedResponse!.Recorded);
        Assert.Equal(recorded.Outcome, replay.RecordedResponse.Outcome); Assert.Equal(recorded.ProgressRevision, replay.RecordedResponse.ProgressRevision);

        NormalProgressRecordedQueryRequest conflict = Clone(query); conflict.Command.GatherNodeId = "other-tree";
        Assert.Equal("IdempotencyConflict", (await _service.ReplayRecordedAsync(conflict, default)).Outcome);
        NormalProgressRecordedQueryRequest missing = Clone(query); missing.Command.Sequence = 2;
        Assert.Equal("NotRecorded", (await _service.ReplayRecordedAsync(missing, default)).Outcome);
        foreach (NormalProgressRecordedQueryRequest fenced in new[]
        {
            WithCurrentEpoch(Clone(query), original.ConsumerEpoch),
            WithCurrentEpoch(Clone(query), query.CurrentConsumerEpoch + 1),
            WithCurrentClaim(Clone(query), "00000000-0000-0000-0000-000000000702"),
            WithCurrentToken(Clone(query), query.CurrentRoutingOwnerFencingToken + 1),
        })
        {
            NormalProgressRecordedQueryResponse rejected = await _service.ReplayRecordedAsync(fenced, default);
            Assert.Equal("ConsumerSuperseded", rejected.Outcome); Assert.Null(rejected.RecordedResponse);
        }
        Assert.Equal(baseline, await QueryRowsAsync());
    }

    [Fact]
    public async Task RecoveredGatherQueryUsesTheExactActivePlacementAndNeverReexecutesTheStoredCommand()
    {
        NormalSessionResponse originalSession = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "recovered-gather-original", default);
        NormalProgressCommandEnvelope original = CanonicalCutoverFixture.Command(originalSession, "alice", new()
        {
            Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = originalSession.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0,
        });
        ZonePlacementService placements = new(_database, new UserCommandDispatcher());
        string placementId = "00000000-0000-0000-0000-000000000741";
        ZonePlacementRequest placement = new()
        {
            ProtocolVersion=2, UserId=original.UserId, SessionEpoch=original.SessionEpoch, AuthSessionId=original.AuthSessionId,
            ConsumerEpoch=original.ConsumerEpoch, ConsumerClaimId=original.ConsumerClaimId, GatewayInstanceId=original.GatewayInstanceId,
            RoutingOwnerFencingToken=original.RoutingOwnerFencingToken, PlacementId=placementId, ZoneId="zone-recovery", ZoneName="recovery-zone",
        };
        Assert.Equal("Ok", (await placements.PrepareAsync(placement, default)).Outcome);
        Assert.Equal("Ok", (await placements.ActivateAsync(placement, default)).Outcome);
        NormalProgressResponse recorded = await _service.ExecuteAsync(original, default);
        Assert.Equal("Ok", recorded.Outcome); Assert.True(recorded.Recorded);

        string currentClaim = "00000000-0000-0000-0000-000000000742";
        long currentToken = original.RoutingOwnerFencingToken + 1;
        NormalSessionResponse current = await ReplaceConsumerAsync(original, currentClaim, currentToken);
        Assert.Equal("Ok", current.Outcome); Assert.Equal(placementId, current.RecoveryPlacementHint!.PlacementId);
        NormalProgressRecoveredGatherQueryRequest query = new()
        {
            ProtocolVersion=2, UserId=original.UserId, CurrentSessionEpoch=current.SessionEpoch, CurrentAuthSessionId=original.AuthSessionId,
            CurrentConsumerEpoch=current.ConsumerEpoch, CurrentConsumerClaimId=currentClaim, CurrentGatewayInstanceId=original.GatewayInstanceId,
            CurrentRoutingOwnerFencingToken=currentToken, OriginalSessionEpoch=original.SessionEpoch, OriginalAuthSessionId=original.AuthSessionId,
            OriginalConsumerEpoch=original.ConsumerEpoch, OriginalConsumerClaimId=original.ConsumerClaimId, OriginalGatewayInstanceId=original.GatewayInstanceId,
            OriginalRoutingOwnerFencingToken=original.RoutingOwnerFencingToken, PlacementId=placementId, ZoneId=placement.ZoneId, ZoneName=placement.ZoneName,
            PlacementSessionEpoch=original.SessionEpoch, CommandEpoch=original.Command.CommandEpoch, Sequence=original.Command.Sequence,
            Operation="Gather", CommandInputHash=NormalProgressCommandHash.Compute(original.Command),
        };
        string baseline = await QueryRowsAsync();
        NormalProgressRecordedQueryResponse replay = await _service.ReplayRecoveredGatherAsync(query, default);
        Assert.Equal("Recorded", replay.Outcome); Assert.True(replay.RecordedResponse!.Recorded);
        Assert.Equal(recorded.ProgressRevision, replay.RecordedResponse.ProgressRevision);

        NormalProgressRecoveredGatherQueryRequest conflict = CloneRecovered(query); conflict.CommandInputHash = new string('A', 64);
        Assert.Equal("IdempotencyConflict", (await _service.ReplayRecoveredGatherAsync(conflict, default)).Outcome);
        NormalProgressRecoveredGatherQueryRequest missing = CloneRecovered(query); missing.Sequence++;
        Assert.Equal("NotRecorded", (await _service.ReplayRecoveredGatherAsync(missing, default)).Outcome);
        NormalProgressRecoveredGatherQueryRequest wrongPlacement = CloneRecovered(query); wrongPlacement.ZoneName = "other-zone";
        Assert.Equal("InvalidPlacement", (await _service.ReplayRecoveredGatherAsync(wrongPlacement, default)).Outcome);
        NormalProgressRecoveredGatherQueryRequest emptyPlacement = CloneRecovered(query); emptyPlacement.PlacementId = Guid.Empty.ToString("D");
        Assert.Equal("InvalidInput", (await _service.ReplayRecoveredGatherAsync(emptyPlacement, default)).Outcome);
        NormalProgressRecoveredGatherQueryRequest nonCanonicalPlacement = CloneRecovered(query); nonCanonicalPlacement.PlacementId = "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA";
        Assert.Equal("InvalidInput", (await _service.ReplayRecoveredGatherAsync(nonCanonicalPlacement, default)).Outcome);
        Assert.Equal(baseline, await QueryRowsAsync());
    }

    [Fact]
    public async Task NewConsumerFencesLateOldGatherAndRecordedQueryCanOnlyReturnNotRecorded()
    {
        NormalSessionResponse originalSession = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gather-late-old", default);
        NormalProgressCommandEnvelope original = CanonicalCutoverFixture.Command(originalSession, "alice", new()
        {
            Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = originalSession.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0,
        });
        NormalSessionResponse currentSession = await ReplaceConsumerAsync(original, "00000000-0000-0000-0000-000000000711", original.RoutingOwnerFencingToken + 1);
        string baseline = await QueryRowsAsync();

        NormalProgressResponse lateOld = await _service.ExecuteAsync(original, default);
        Assert.Equal("ConsumerSuperseded", lateOld.Outcome); Assert.False(lateOld.Recorded);
        NormalProgressRecordedQueryResponse result = await _service.ReplayRecordedAsync(
            RecordedQuery(original, currentSession, "00000000-0000-0000-0000-000000000711", original.RoutingOwnerFencingToken + 1), default);
        Assert.Equal("NotRecorded", result.Outcome); Assert.Null(result.RecordedResponse);
        Assert.Equal(baseline, await QueryRowsAsync());
    }

    [Fact]
    public async Task OldGatherUserLockMakesRecordedQueryWaitUntilTheCommittedResultIsVisible()
    {
        NormalSessionResponse originalSession = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gather-lock-order", default);
        NormalProgressCommandEnvelope original = CanonicalCutoverFixture.Command(originalSession, "alice", new()
        {
            Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = originalSession.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0,
        });
        await using (Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default))
        await using (Npgsql.NpgsqlCommand pause = new("""
            CREATE FUNCTION trade_proof.pause_gather_recorded_query() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_sleep(0.6); RETURN NEW; END $$;
            CREATE TRIGGER pause_gather_recorded_query BEFORE INSERT ON trade_proof.normal_command_result
            FOR EACH ROW EXECUTE FUNCTION trade_proof.pause_gather_recorded_query();
            """, connection))
            await pause.ExecuteNonQueryAsync();

        NormalProgressService oldPost = new(_database, new UserCommandDispatcher(), Catalog());
        NormalProgressService newOwner = new(_database, new UserCommandDispatcher(), Catalog());
        NormalProgressService recordedQuery = new(_database, new UserCommandDispatcher(), Catalog());
        Task<NormalProgressResponse> oldTask = oldPost.ExecuteAsync(original, default);
        await WaitForInsertAsync();
        string currentClaim = "00000000-0000-0000-0000-000000000731";
        long currentToken = original.RoutingOwnerFencingToken + 1;
        Task<NormalSessionResponse> replacementTask = newOwner.RegisterSessionAsync(new()
        {
            ProtocolVersion = 2, UserId = original.UserId, SessionId = string.Empty, AuthSessionId = original.AuthSessionId,
            ConsumerClaimId = currentClaim, GatewayInstanceId = original.GatewayInstanceId, RoutingOwnerFencingToken = currentToken,
        }, default);
        await WaitForUserLockWaitAsync();
        NormalSessionResponse anticipated = new() { SessionEpoch = original.SessionEpoch, ConsumerEpoch = original.ConsumerEpoch + 1 };
        Task<NormalProgressRecordedQueryResponse> queryTask = recordedQuery.ReplayRecordedAsync(RecordedQuery(original, anticipated, currentClaim, currentToken), default);
        await Task.Delay(50);
        Assert.False(queryTask.IsCompleted);

        Assert.Equal("Ok", (await oldTask).Outcome);
        NormalSessionResponse current = await replacementTask;
        Assert.Equal("Ok", current.Outcome); Assert.Equal(anticipated.ConsumerEpoch, current.ConsumerEpoch);
        NormalProgressRecordedQueryResponse replay = await queryTask;
        Assert.Equal("Recorded", replay.Outcome); Assert.NotNull(replay.RecordedResponse); Assert.True(replay.RecordedResponse!.Recorded);
    }

    [Fact]
    public async Task RecordedGatherQueryNeverUsesNotRecordedWhenTheRuntimeGateFails()
    {
        NormalSessionResponse originalSession = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gather-gate", default);
        NormalProgressCommandEnvelope original = CanonicalCutoverFixture.Command(originalSession, "alice", new()
        {
            Operation = "Gather", GatherNodeId = "forest-tree", CommandEpoch = originalSession.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0,
        });
        NormalSessionResponse currentSession = await ReplaceConsumerAsync(original, "00000000-0000-0000-0000-000000000721", original.RoutingOwnerFencingToken + 1);
        string baseline = await QueryRowsAsync();
        await using (Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default))
        await using (Npgsql.NpgsqlCommand freeze = new("UPDATE trade_proof.progress_cutover_operation SET phase='Frozen' WHERE id=1;", connection))
            await freeze.ExecuteNonQueryAsync();

        NormalProgressRecordedQueryResponse result = await _service.ReplayRecordedAsync(
            RecordedQuery(original, currentSession, "00000000-0000-0000-0000-000000000721", original.RoutingOwnerFencingToken + 1), default);
        Assert.Equal("Unavailable", result.Outcome); Assert.Null(result.RecordedResponse);
        Assert.Equal(baseline, await QueryRowsAsync());
    }

    private async Task<NormalSessionResponse> ReplaceConsumerAsync(NormalProgressCommandEnvelope original, string claim, long token) =>
        await _service.RegisterSessionAsync(new()
        {
            ProtocolVersion = 2, UserId = original.UserId, SessionId = string.Empty, AuthSessionId = original.AuthSessionId,
            ConsumerClaimId = claim, GatewayInstanceId = original.GatewayInstanceId, RoutingOwnerFencingToken = token,
        }, default);

    private static NormalProgressRecordedQueryRequest RecordedQuery(NormalProgressCommandEnvelope original, NormalSessionResponse current, string claim, long token) => new()
    {
        ProtocolVersion = 2, UserId = original.UserId,
        CurrentSessionEpoch = current.SessionEpoch, CurrentAuthSessionId = original.AuthSessionId,
        CurrentConsumerEpoch = current.ConsumerEpoch, CurrentConsumerClaimId = claim,
        CurrentGatewayInstanceId = original.GatewayInstanceId, CurrentRoutingOwnerFencingToken = token,
        OriginalSessionEpoch = original.SessionEpoch, OriginalAuthSessionId = original.AuthSessionId,
        OriginalConsumerEpoch = original.ConsumerEpoch, OriginalConsumerClaimId = original.ConsumerClaimId,
        OriginalGatewayInstanceId = original.GatewayInstanceId, OriginalRoutingOwnerFencingToken = original.RoutingOwnerFencingToken,
        Command = new()
        {
            CommandEpoch = original.Command.CommandEpoch, Sequence = original.Command.Sequence,
            ExpectedProgressRevision = original.Command.ExpectedProgressRevision, Operation = original.Command.Operation,
            SlotIndex = original.Command.SlotIndex, Count = original.Command.Count, ItemId = original.Command.ItemId,
            RecipeId = original.Command.RecipeId, EquipmentSlot = original.Command.EquipmentSlot, QuestId = original.Command.QuestId,
            SkillId = original.Command.SkillId, LoadoutSlot = original.Command.LoadoutSlot, CharacterClass = original.Command.CharacterClass,
            GatherNodeId = original.Command.GatherNodeId,
        },
    };

    private static NormalProgressRecoveredGatherQueryRequest CloneRecovered(NormalProgressRecoveredGatherQueryRequest value) => new()
    {
        ProtocolVersion=value.ProtocolVersion, UserId=value.UserId, CurrentSessionEpoch=value.CurrentSessionEpoch, CurrentAuthSessionId=value.CurrentAuthSessionId,
        CurrentConsumerEpoch=value.CurrentConsumerEpoch, CurrentConsumerClaimId=value.CurrentConsumerClaimId, CurrentGatewayInstanceId=value.CurrentGatewayInstanceId,
        CurrentRoutingOwnerFencingToken=value.CurrentRoutingOwnerFencingToken, OriginalSessionEpoch=value.OriginalSessionEpoch, OriginalAuthSessionId=value.OriginalAuthSessionId,
        OriginalConsumerEpoch=value.OriginalConsumerEpoch, OriginalConsumerClaimId=value.OriginalConsumerClaimId, OriginalGatewayInstanceId=value.OriginalGatewayInstanceId,
        OriginalRoutingOwnerFencingToken=value.OriginalRoutingOwnerFencingToken, PlacementId=value.PlacementId, ZoneId=value.ZoneId, ZoneName=value.ZoneName,
        PlacementSessionEpoch=value.PlacementSessionEpoch, CommandEpoch=value.CommandEpoch, Sequence=value.Sequence, Operation=value.Operation,
        CommandInputHash=value.CommandInputHash,
    };
    private static NormalProgressRecordedQueryRequest Clone(NormalProgressRecordedQueryRequest request) => new()
    {
        ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, CurrentSessionEpoch = request.CurrentSessionEpoch,
        CurrentAuthSessionId = request.CurrentAuthSessionId, CurrentConsumerEpoch = request.CurrentConsumerEpoch,
        CurrentConsumerClaimId = request.CurrentConsumerClaimId, CurrentGatewayInstanceId = request.CurrentGatewayInstanceId,
        CurrentRoutingOwnerFencingToken = request.CurrentRoutingOwnerFencingToken, OriginalSessionEpoch = request.OriginalSessionEpoch,
        OriginalAuthSessionId = request.OriginalAuthSessionId, OriginalConsumerEpoch = request.OriginalConsumerEpoch,
        OriginalConsumerClaimId = request.OriginalConsumerClaimId, OriginalGatewayInstanceId = request.OriginalGatewayInstanceId,
        OriginalRoutingOwnerFencingToken = request.OriginalRoutingOwnerFencingToken, Command = new()
        {
            CommandEpoch=request.Command.CommandEpoch,Sequence=request.Command.Sequence,ExpectedProgressRevision=request.Command.ExpectedProgressRevision,
            Operation=request.Command.Operation,SlotIndex=request.Command.SlotIndex,Count=request.Command.Count,ItemId=request.Command.ItemId,
            RecipeId=request.Command.RecipeId,EquipmentSlot=request.Command.EquipmentSlot,QuestId=request.Command.QuestId,
            SkillId=request.Command.SkillId,LoadoutSlot=request.Command.LoadoutSlot,CharacterClass=request.Command.CharacterClass,GatherNodeId=request.Command.GatherNodeId,
        },
    };
    private static NormalProgressRecordedQueryRequest WithCurrentEpoch(NormalProgressRecordedQueryRequest request, long epoch) { request.CurrentConsumerEpoch = epoch; return request; }
    private static NormalProgressRecordedQueryRequest WithCurrentClaim(NormalProgressRecordedQueryRequest request, string claim) { request.CurrentConsumerClaimId = claim; return request; }
    private static NormalProgressRecordedQueryRequest WithCurrentToken(NormalProgressRecordedQueryRequest request, long token) { request.CurrentRoutingOwnerFencingToken = token; return request; }
    private async Task<string> QueryRowsAsync()
    {
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using Npgsql.NpgsqlCommand query = new("""
            SELECT jsonb_build_object(
              'root',(SELECT to_jsonb(r) FROM trade_proof.player_root r WHERE r.user_id='alice'),
              'epoch',(SELECT to_jsonb(e) FROM trade_proof.command_epoch e WHERE e.user_id='alice'),
              'result',(SELECT COALESCE(jsonb_agg(to_jsonb(n) ORDER BY n.epoch,n.sequence),'[]'::jsonb) FROM trade_proof.normal_command_result n WHERE n.user_id='alice'),
              'cooldown',(SELECT COALESCE(jsonb_agg(to_jsonb(g) ORDER BY g.gather_node_id),'[]'::jsonb) FROM trade_proof.player_gather_cooldown g WHERE g.user_id='alice'),
              'outbox',(SELECT COALESCE(jsonb_agg(to_jsonb(o) ORDER BY o.outbox_id),'[]'::jsonb) FROM trade_proof.player_progress_outbox o WHERE o.user_id='alice'))::text;
            """, connection);
        return (string)(await query.ExecuteScalarAsync())!;
    }
    private async Task WaitForInsertAsync()
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
            await using Npgsql.NpgsqlCommand active = new("SELECT count(*) FROM pg_catalog.pg_stat_activity WHERE pid <> pg_catalog.pg_backend_pid() AND state='active' AND query LIKE '%INSERT INTO trade_proof.normal_command_result%';", connection);
            if (Convert.ToInt64(await active.ExecuteScalarAsync()) > 0) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("The old Gather POST did not reach its result insert.");
    }
    private async Task WaitForUserLockWaitAsync()
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
            await using Npgsql.NpgsqlCommand waiting = new("SELECT count(*) FROM pg_catalog.pg_stat_activity WHERE wait_event_type='Lock' AND query LIKE '%pg_advisory_xact_lock%';", connection);
            if (Convert.ToInt64(await waiting.ExecuteScalarAsync()) > 0) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("The replacement consumer did not wait for the old Gather user lock.");
    }

    private static ItemCatalog Catalog()
    {
        const string json = """{"startingGold":100,"startingItems":[{"itemId":"potion_small","count":3}],"items":[{"id":"potion_small","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":10,"sellPrice":3},{"id":"potion_large","category":"consumable","definitionVersion":1,"tradable":false,"maxStack":10,"buyPrice":30,"sellPrice":10},{"id":"sword_basic","category":"equipment","equipSlot":"weapon","definitionVersion":1,"tradable":false,"maxStack":1,"buyPrice":50,"sellPrice":15},{"id":"material_wood","category":"material","definitionVersion":1,"tradable":false,"maxStack":99,"buyPrice":0,"sellPrice":1}],"recipes":[{"id":"recipe_large","ingredients":[{"itemId":"potion_small","count":2}],"resultItemId":"potion_large","resultCount":1}]}""";
        Assert.True(ItemCatalog.TryParse(json, out ItemCatalog catalog, out string error), error); return catalog;
    }
}
