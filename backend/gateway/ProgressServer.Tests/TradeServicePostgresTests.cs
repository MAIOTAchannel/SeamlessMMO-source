using Seamless.Progress;
using Seamless.Trading;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class TradeServicePostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private TradeService _service = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await _database.InitializeAsync(CancellationToken.None);
        _service = new TradeService(_database, new UserCommandDispatcher());
    }
    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CutoverBlocksReadSideEffectsButAllowsStoredResultLookup(bool exclusive)
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        await Register("bob", "gateway-b");
        long epoch = await Epoch("alice", a.SessionEpoch);
        TradeResponse created = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epoch, Sequence = 1, PeerUserId = "bob" });
        Assert.True(created.Recorded);
        TradeResponse notice = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "ReadOutbox" });
        Assert.Equal("Notification", notice.Outcome);
        await CanonicalCutoverFixture.ReadyAsync(_database);
        Assert.True(GatewayServer.ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[{"id":"potion_small","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":99}]}""", out var catalog, out _));
        await using var canonical = new ProgressDatabase(_postgres.GetConnectionString());
        await canonical.InitializeCanonicalAsync(catalog, default);
        _service = new TradeService(canonical, new UserCommandDispatcher(), catalog);
        await using var connection = await _database.OpenConnectionAsync(default);
        await using (var expire = new Npgsql.NpgsqlCommand("UPDATE trade_proof.trade SET expires_at=clock_timestamp()-interval '1 second'; UPDATE trade_proof.command_epoch SET expires_at=clock_timestamp()-interval '1 second';", connection))
            await expire.ExecuteNonQueryAsync();
        if (!exclusive)
        {
            await using var nonReady = new Npgsql.NpgsqlCommand("UPDATE trade_proof.progress_cutover_operation SET phase='Frozen';", connection);
            await nonReady.ExecuteNonQueryAsync();
        }
        await using var fence = await connection.BeginTransactionAsync();
        if (exclusive)
        {
            await using var acquire = new Npgsql.NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@name,0));", connection, fence);
            acquire.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            await acquire.ExecuteNonQueryAsync();
        }
        async Task<string> Snapshot()
        {
            await using var query = new Npgsql.NpgsqlCommand("""
                SELECT jsonb_build_object(
                  'epochs',(SELECT jsonb_agg(to_jsonb(x) ORDER BY user_id,epoch) FROM trade_proof.command_epoch x),
                  'trades',(SELECT jsonb_agg(to_jsonb(x) ORDER BY trade_id) FROM trade_proof.trade x),
                  'outbox',(SELECT jsonb_agg(to_jsonb(x) ORDER BY event_id) FROM trade_proof.progress_outbox x),
                  'roots',(SELECT jsonb_agg(to_jsonb(x) ORDER BY user_id) FROM trade_proof.player_root x))::text;
                """, connection, fence);
            return (string)(await query.ExecuteScalarAsync())!;
        }
        string before = await Snapshot();
        foreach (var request in new[]
        {
            new TradeRequest { Operation = "GetOrOpenCommandEpoch" },
            new TradeRequest { Operation = "AckOutbox", EventId = notice.NotificationEventId },
            new TradeRequest { Operation = "GetTrade", TradeId = created.Trade!.TradeId },
            new TradeRequest { Operation = "GetActiveTrade" },
        })
            Assert.Equal("Unavailable", (await Command("alice", a.SessionEpoch, request)).Outcome);
        TradeResponse replay = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetCommandResult", CommandEpoch = epoch, Sequence = 1 });
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(created), System.Text.Json.JsonSerializer.Serialize(replay));
        Assert.Equal(before, await Snapshot());
    }

    [Fact]
    public async Task CorruptStoredTradeResultLatchesFailureButRestoredResultCanReplay()
    {
        var session = await Register("alice", "gateway-a");
        await Register("bob", "gateway-b");
        long epoch = await Epoch("alice", session.SessionEpoch);
        var created = await Command("alice", session.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epoch, Sequence = 1, PeerUserId = "bob" });
        Assert.True(created.Recorded);
        string expected = System.Text.Json.JsonSerializer.Serialize(created);
        await using var connection = await _database.OpenConnectionAsync(default);
        await using (var corrupt = new Npgsql.NpgsqlCommand("UPDATE trade_proof.command_result SET payload='{}'::jsonb;", connection)) await corrupt.ExecuteNonQueryAsync();
        var lookup = new TradeRequest { Operation = "GetCommandResult", CommandEpoch = epoch, Sequence = 1 };
        Assert.Equal("Unavailable", (await Command("alice", session.SessionEpoch, lookup)).Outcome);
        Assert.True(_database.HasSchemaFailure);
        await using (var restore = new Npgsql.NpgsqlCommand("UPDATE trade_proof.command_result SET payload=@payload::jsonb;", connection))
        {
            restore.Parameters.AddWithValue("payload", expected);
            await restore.ExecuteNonQueryAsync();
        }
        Assert.Equal(expected, System.Text.Json.JsonSerializer.Serialize(await Command("alice", session.SessionEpoch, lookup)));
        Assert.Equal("Unavailable", (await Command("alice", session.SessionEpoch, new TradeRequest { Operation = "GetPlayer" })).Outcome);
    }

    [Fact]
    public async Task StoredTradeOperationMismatchLatchesSchemaFailure()
    {
        var session = await Register("alice", "gateway-a");
        await Register("bob", "gateway-b");
        long epoch = await Epoch("alice", session.SessionEpoch);
        var command = new TradeRequest { Operation = "CreateTrade", CommandEpoch = epoch, Sequence = 1, PeerUserId = "bob" };
        Assert.True((await Command("alice", session.SessionEpoch, command)).Recorded);
        await using var connection = await _database.OpenConnectionAsync(default);
        await using (var corrupt = new Npgsql.NpgsqlCommand("UPDATE trade_proof.command_result SET operation='CancelTrade';", connection))
            await corrupt.ExecuteNonQueryAsync();
        Assert.Equal("Unavailable", (await Command("alice", session.SessionEpoch, command)).Outcome);
        Assert.True(_database.HasSchemaFailure);
    }

    [Theory]
    [InlineData("UPDATE trade_proof.command_result SET trade_id=NULL;")]
    [InlineData("UPDATE trade_proof.command_result SET trade_id='00000000-0000-0000-0000-000000000001';")]
    [InlineData("UPDATE trade_proof.command_result SET payload=payload-'Player';")]
    [InlineData("UPDATE trade_proof.command_result SET payload=jsonb_set(payload,'{Trade,State}','\"Completed\"'::jsonb);")]
    public async Task StoredCreateResultRequiresMatchingTradeAndPlayerShape(string corruption)
    {
        var session = await Register("alice", "gateway-a");
        await Register("bob", "gateway-b");
        long epoch = await Epoch("alice", session.SessionEpoch);
        Assert.True((await Command("alice", session.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epoch, Sequence = 1, PeerUserId = "bob" })).Recorded);
        await ExecuteSql(corruption);
        Assert.Equal("Unavailable", (await Command("alice", session.SessionEpoch, new TradeRequest { Operation = "GetCommandResult", CommandEpoch = epoch, Sequence = 1 })).Outcome);
        Assert.True(_database.HasSchemaFailure);
    }

    [Fact]
    public async Task ConcurrentAcceptAndRetry_MoveAssetsExactlyOnce()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        Assert.Equal(100, a.Response.Player!.Gold); Assert.Equal(5, a.Response.Player.Stacks.Single().Quantity);
        long epochA = await Epoch("alice", a.SessionEpoch); long epochB = await Epoch("bob", b.SessionEpoch);
        TradeResponse create = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        Assert.Equal("Created", create.Outcome); string tradeId = create.Trade!.TradeId;
        TradeResponse bOffer = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochB, Sequence = 1, TradeId = tradeId, OfferVersion = 0, Gold = 30 });
        TradeResponse aOffer = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochA, Sequence = 2, TradeId = tradeId, OfferVersion = bOffer.Trade!.OfferVersion, Gold = 0, Lines = [new TradeLine { StackId = a.Response.Player.Stacks.Single().StackId, Quantity = 2 }] });
        TradeView offer = aOffer.Trade!;
        Task<TradeResponse> acceptA = Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = tradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        Task<TradeResponse> acceptB = Command("bob", b.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochB, Sequence = 2, TradeId = tradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        TradeResponse[] accepted = await Task.WhenAll(acceptA, acceptB);
        Assert.Contains(accepted, static r => r.Outcome == "Completed");
        bool aCompleted = accepted[0].Outcome == "Completed";
        TradeResponse replay = aCompleted
            ? await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = tradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash })
            : await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochB, Sequence = 2, TradeId = tradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        Assert.True(replay.Recorded); Assert.Equal("Completed", replay.Outcome);
        TradeResponse alice = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        TradeResponse bob = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        Assert.Equal(130, alice.Player!.Gold); Assert.Equal(70, bob.Player!.Gold);
        Assert.Equal(3, alice.Player.Stacks.Single().Quantity); Assert.Equal(7, bob.Player.Stacks.Single().Quantity);
    }

    [Fact]
    public async Task ReconnectingFencesOldSession_WithoutReactivatingIt()
    {
        SessionRegistrationResponse oldSession = await Register("alice", "original");
        long epoch = await Epoch("alice", oldSession.SessionEpoch);
        SessionRegistrationResponse newerSession = await Register("alice", "newer");
        SessionRegistrationResponse replayOriginal = await Register("alice", "original");
        Assert.Equal(0, replayOriginal.SessionEpoch); Assert.Equal("SessionExpired", replayOriginal.Response.Outcome);
        Assert.Equal("SessionExpired", (await Command("alice", oldSession.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epoch, Sequence = 1, PeerUserId = "nobody" })).Outcome);
        Assert.True(newerSession.SessionEpoch > oldSession.SessionEpoch);
    }

    [Fact]
    public async Task RestartGenerationRejectsOldWorker_AndNewWorkerRecoversState()
    {
        SessionRegistrationResponse session = await Register("alice", "gateway-a");
        var restartedDatabase = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await restartedDatabase.InitializeAsync(CancellationToken.None);
        var restartedService = new TradeService(restartedDatabase, new UserCommandDispatcher());
        TradeResponse stale = await _service.ExecuteAsync(new ProgressCommandRequest { UserId = "alice", SessionEpoch = session.SessionEpoch, Command = new TradeRequest { Operation = "GetPlayer" } }, CancellationToken.None);
        Assert.Equal("Unavailable", stale.Outcome); Assert.False(stale.Recorded);
        TradeResponse recovered = await restartedService.ExecuteAsync(new ProgressCommandRequest { UserId = "alice", SessionEpoch = session.SessionEpoch, Command = new TradeRequest { Operation = "GetPlayer" } }, CancellationToken.None);
        Assert.Equal("Ok", recovered.Outcome); Assert.Equal(100, recovered.Player!.Gold);
        await restartedDatabase.DisposeAsync();
    }

    [Fact]
    public async Task ExpiredTradeIsTerminalAndInvisibleToNonParticipant()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        SessionRegistrationResponse c = await Register("charlie", "gateway-c");
        long epochA = await Epoch("alice", a.SessionEpoch);
        TradeResponse create = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        string id = create.Trade!.TradeId;
        await using (var connection = await _database.OpenConnectionAsync(CancellationToken.None))
        await using (var command = new Npgsql.NpgsqlCommand("UPDATE trade_proof.trade SET expires_at=clock_timestamp()-interval '1 second' WHERE trade_id=@id;", connection))
        { command.Parameters.AddWithValue("id", Guid.Parse(id)); await command.ExecuteNonQueryAsync(); }
        TradeResponse expired = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetActiveTrade" });
        Assert.Equal("Ok", expired.Outcome); Assert.Equal("Expired", expired.Trade!.State);
        TradeResponse privateTrade = await Command("charlie", c.SessionEpoch, new TradeRequest { Operation = "GetTrade", TradeId = id });
        Assert.Equal("NotParticipant", privateTrade.Outcome);
        var freshDispatcherService = new TradeService(_database, new UserCommandDispatcher());
        TradeResponse replacement = await freshDispatcherService.ExecuteAsync(new ProgressCommandRequest { UserId = "alice", SessionEpoch = a.SessionEpoch, Command = new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 2, PeerUserId = "bob" } }, CancellationToken.None);
        Assert.Equal("Created", replacement.Outcome);
    }

    [Fact]
    public async Task OfferChangeClearsBothAcceptances_AndRejectsOldOfferAccept()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        long epochA = await Epoch("alice", a.SessionEpoch); long epochB = await Epoch("bob", b.SessionEpoch);
        TradeResponse created = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        TradeView original = created.Trade!;
        TradeResponse accepted = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 2, TradeId = original.TradeId, OfferVersion = original.OfferVersion, OfferHash = original.OfferHash });
        Assert.True(accepted.Trade!.AcceptedA);
        TradeResponse changed = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochB, Sequence = 1, TradeId = original.TradeId, OfferVersion = original.OfferVersion, Gold = 30 });
        Assert.False(changed.Trade!.AcceptedA); Assert.False(changed.Trade.AcceptedB);
        TradeResponse stale = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = original.TradeId, OfferVersion = original.OfferVersion, OfferHash = original.OfferHash });
        Assert.Equal("OfferChanged", stale.Outcome); Assert.True(stale.Recorded); Assert.False(stale.Trade!.AcceptedA); Assert.False(stale.Trade.AcceptedB);
    }

    [Fact]
    public async Task CancelRacingFinalAcceptHasOneTerminalState_AndConservesAssets()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        long epochA = await Epoch("alice", a.SessionEpoch); long epochB = await Epoch("bob", b.SessionEpoch);
        TradeResponse create = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        TradeResponse bOffer = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochB, Sequence = 1, TradeId = create.Trade!.TradeId, OfferVersion = 0, Gold = 30 });
        TradeResponse aOffer = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochA, Sequence = 2, TradeId = create.Trade.TradeId, OfferVersion = bOffer.Trade!.OfferVersion, Lines = [new TradeLine { StackId = a.Response.Player!.Stacks.Single().StackId, Quantity = 2 }] });
        TradeView offer = aOffer.Trade!;
        Assert.Equal("AcceptedAwaitingPeer", (await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochB, Sequence = 2, TradeId = offer.TradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash })).Outcome);
        Task<TradeResponse> finalAccept = Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = offer.TradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        Task<TradeResponse> cancel = Command("bob", b.SessionEpoch, new TradeRequest { Operation = "CancelTrade", CommandEpoch = epochB, Sequence = 3, TradeId = offer.TradeId });
        await Task.WhenAll(finalAccept, cancel);
        TradeResponse current = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetTrade", TradeId = offer.TradeId });
        Assert.Contains(current.Trade!.State, new[] { "Completed", "Cancelled" });
        TradeResponse alice = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        TradeResponse bob = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        Assert.Equal(200, alice.Player!.Gold + bob.Player!.Gold); Assert.Equal(10, alice.Player.Stacks.Sum(x => x.Quantity) + bob.Player.Stacks.Sum(x => x.Quantity));
    }

    [Fact]
    public async Task LedgerConstraintFailureRollsBackBothAssetsAndFinalCommand()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        long epochA = await Epoch("alice", a.SessionEpoch); long epochB = await Epoch("bob", b.SessionEpoch);
        TradeResponse create = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        TradeResponse bOffer = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochB, Sequence = 1, TradeId = create.Trade!.TradeId, OfferVersion = 0, Gold = 30 });
        TradeResponse aOffer = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochA, Sequence = 2, TradeId = create.Trade.TradeId, OfferVersion = bOffer.Trade!.OfferVersion, Lines = [new TradeLine { StackId = a.Response.Player!.Stacks.Single().StackId, Quantity = 2 }] });
        TradeView offer = aOffer.Trade!;
        await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochB, Sequence = 2, TradeId = offer.TradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        await ExecuteSql("CREATE FUNCTION trade_proof.fail_ledger_for_test() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'forced ledger failure'; END $$; CREATE TRIGGER fail_ledger_for_test BEFORE INSERT ON trade_proof.asset_ledger FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_ledger_for_test();");
        TradeResponse failed = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = offer.TradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        Assert.Equal("Unavailable", failed.Outcome); Assert.False(failed.Recorded);
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.asset_ledger;"));
        Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.command_result WHERE user_id='alice' AND sequence=3;"));
        Assert.Equal(0L, await Scalar($"SELECT count(*) FROM trade_proof.progress_outbox WHERE trade_id='{offer.TradeId}' AND progress_revision IS NOT NULL;"));
        TradeResponse alice = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        TradeResponse bob = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        Assert.Equal(100, alice.Player!.Gold); Assert.Equal(100, bob.Player!.Gold); Assert.Equal(5, alice.Player.Stacks.Single().Quantity); Assert.Equal(5, bob.Player.Stacks.Single().Quantity);
    }

    [Fact]
    public async Task ParallelCreateOnParticipantAndFinalAcceptRemainDeadlockFree()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        await Register("charlie", "gateway-c");
        long epochA = await Epoch("alice", a.SessionEpoch); long epochB = await Epoch("bob", b.SessionEpoch);
        TradeResponse create = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        TradeResponse bOffer = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochB, Sequence = 1, TradeId = create.Trade!.TradeId, OfferVersion = 0, Gold = 30 });
        TradeResponse aOffer = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochA, Sequence = 2, TradeId = create.Trade.TradeId, OfferVersion = bOffer.Trade!.OfferVersion, Lines = [new TradeLine { StackId = a.Response.Player!.Stacks.Single().StackId, Quantity = 2 }] });
        TradeView offer = aOffer.Trade!;
        await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochB, Sequence = 2, TradeId = offer.TradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        Task<TradeResponse> finalAccept = Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = offer.TradeId, OfferVersion = offer.OfferVersion, OfferHash = offer.OfferHash });
        Task<TradeResponse> competingCreate = Command("bob", b.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochB, Sequence = 3, PeerUserId = "charlie" });
        TradeResponse[] results = await Task.WhenAll(finalAccept, competingCreate).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(results, static result => result.Outcome is "Completed" or "ActiveTradeExists");
        TradeResponse trade = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetTrade", TradeId = offer.TradeId });
        Assert.Equal("Completed", trade.Trade!.State);
    }

    [Fact]
    public async Task UnrelatedTradesCanCreateConcurrently()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        await Register("bob", "gateway-b");
        SessionRegistrationResponse c = await Register("charlie", "gateway-c");
        await Register("diana", "gateway-d");
        long epochA = await Epoch("alice", a.SessionEpoch); long epochC = await Epoch("charlie", c.SessionEpoch);
        await using var heldConnection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var heldTransaction = await heldConnection.BeginTransactionAsync();
        await using (var hold = new Npgsql.NpgsqlCommand("SELECT 1 FROM trade_proof.player_root WHERE user_id='bob' FOR UPDATE;", heldConnection, heldTransaction)) await hold.ExecuteNonQueryAsync();
        Task<TradeResponse> blocked = Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        await Task.Delay(150);
        Assert.False(blocked.IsCompleted);
        TradeResponse unrelated = await Command("charlie", c.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochC, Sequence = 1, PeerUserId = "diana" }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Created", unrelated.Outcome);
        await heldTransaction.CommitAsync();
        Assert.Equal("Created", (await blocked.WaitAsync(TimeSpan.FromSeconds(2))).Outcome);
    }

    [Fact]
    public async Task CommandResultDistinguishesRetryableAndPermanentlyUnexecutableKeys()
    {
        SessionRegistrationResponse original = await Register("alice", "gateway-a");
        long epoch = await Epoch("alice", original.SessionEpoch);
        TradeResponse retry = await Command("alice", original.SessionEpoch, new TradeRequest { Operation = "GetCommandResult", CommandEpoch = epoch, Sequence = 1 });
        Assert.Equal("RetrySameCommand", retry.Outcome);
        await ExecuteSql($"UPDATE trade_proof.command_epoch SET closed=true,last_sequence=1 WHERE user_id='alice' AND epoch={epoch};");
        TradeResponse old = await Command("alice", original.SessionEpoch, new TradeRequest { Operation = "GetCommandResult", CommandEpoch = epoch, Sequence = 1 });
        Assert.Equal("ResultExpired", old.Outcome);
        TradeResponse notExecuted = await Command("alice", original.SessionEpoch, new TradeRequest { Operation = "GetCommandResult", CommandEpoch = epoch, Sequence = 2 });
        Assert.Equal("NotExecuted", notExecuted.Outcome);
        TradeResponse unknown = await Command("alice", original.SessionEpoch, new TradeRequest { Operation = "GetCommandResult", CommandEpoch = 999, Sequence = 1 });
        Assert.Equal("ResultUnknown", unknown.Outcome);
    }

    [Fact]
    public async Task FullRecipientInventoryRejectsWithoutPartialAssetTransfer()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        await using (var connection = await _database.OpenConnectionAsync(CancellationToken.None))
        await using (var command = new Npgsql.NpgsqlCommand("UPDATE trade_proof.inventory_stack SET quantity=99 WHERE user_id='bob' AND slot_no=0; INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) SELECT gen_random_uuid(),'bob',n,'potion_small',1,99 FROM generate_series(1,23) n;", connection))
            await command.ExecuteNonQueryAsync();
        long epochA = await Epoch("alice", a.SessionEpoch); long epochB = await Epoch("bob", b.SessionEpoch);
        TradeResponse created = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        TradeResponse offer = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epochA, Sequence = 2, TradeId = created.Trade!.TradeId, OfferVersion = 0, Lines = [new TradeLine { StackId = a.Response.Player!.Stacks.Single().StackId, Quantity = 2 }] });
        TradeResponse waiting = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochA, Sequence = 3, TradeId = created.Trade!.TradeId, OfferVersion = offer.Trade!.OfferVersion, OfferHash = offer.Trade.OfferHash });
        Assert.Equal("AcceptedAwaitingPeer", waiting.Outcome);
        TradeResponse rejected = await Command("bob", b.SessionEpoch, new TradeRequest { Operation = "AcceptOffer", CommandEpoch = epochB, Sequence = 1, TradeId = created.Trade.TradeId, OfferVersion = offer.Trade.OfferVersion, OfferHash = offer.Trade.OfferHash });
        Assert.Equal("CapacityExceeded", rejected.Outcome);
        TradeResponse alice = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        Assert.Equal(100, alice.Player!.Gold); Assert.Equal(5, alice.Player.Stacks.Single().Quantity);
    }

    [Fact]
    public async Task OutboxRedeliversUntilOwnerAcknowledges_AndDoesNotExposeOtherUsersEvent()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        SessionRegistrationResponse b = await Register("bob", "gateway-b");
        SessionRegistrationResponse c = await Register("charlie", "gateway-c");
        long epochA = await Epoch("alice", a.SessionEpoch);
        await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epochA, Sequence = 1, PeerUserId = "bob" });
        TradeResponse first = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "ReadOutbox" });
        TradeResponse replay = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "ReadOutbox" });
        Assert.Equal("Notification", first.Outcome); Assert.Equal(first.NotificationEventId, replay.NotificationEventId);
        TradeResponse foreign = await Command("charlie", c.SessionEpoch, new TradeRequest { Operation = "AckOutbox", EventId = first.NotificationEventId });
        Assert.Equal("NotFound", foreign.Outcome);
        TradeResponse acknowledged = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "AckOutbox", EventId = first.NotificationEventId });
        Assert.Equal("NotificationAcknowledged", acknowledged.Outcome);
        TradeResponse empty = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "ReadOutbox" });
        Assert.Equal("NoNotification", empty.Outcome);
    }

    [Fact]
    public async Task DurableBusinessRejectionConsumesOneSequence_AndInputChangesDoNotReplayIt()
    {
        SessionRegistrationResponse a = await Register("alice", "gateway-a");
        await Register("bob", "gateway-b");
        long epoch = await Epoch("alice", a.SessionEpoch);
        TradeResponse created = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CreateTrade", CommandEpoch = epoch, Sequence = 1, PeerUserId = "bob" });
        TradeResponse rejected = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epoch, Sequence = 2, TradeId = created.Trade!.TradeId, OfferVersion = 0, Gold = 101 });
        Assert.Equal("AssetChanged", rejected.Outcome); Assert.True(rejected.Recorded); Assert.Equal(3, rejected.NextSequence);
        Assert.NotNull(rejected.Trade); Assert.NotNull(rejected.Player); Assert.Equal(created.Trade.TradeId, rejected.Trade.TradeId); Assert.Equal("alice", rejected.Player.UserId);
        TradeResponse conflict = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "UpdateOffer", CommandEpoch = epoch, Sequence = 2, TradeId = created.Trade.TradeId, OfferVersion = 0, Gold = 0 });
        Assert.Equal("IdempotencyConflict", conflict.Outcome); Assert.False(conflict.Recorded);
        TradeResponse outOfOrder = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "CancelTrade", CommandEpoch = epoch, Sequence = 4, TradeId = created.Trade.TradeId });
        Assert.Equal("SequenceOutOfOrder", outOfOrder.Outcome);
        TradeResponse player = await Command("alice", a.SessionEpoch, new TradeRequest { Operation = "GetPlayer" });
        Assert.Equal(100, player.Player!.Gold); Assert.Equal(5, player.Player.Stacks.Single().Quantity);
    }

    private Task<SessionRegistrationResponse> Register(string user, string session) => _service.RegisterSessionAsync(new SessionRegistrationRequest { UserId = user, SessionId = session }, CancellationToken.None);
    private async Task<long> Epoch(string user, long session)
    {
        TradeResponse response = await Command(user, session, new TradeRequest { Operation = "GetOrOpenCommandEpoch" });
        Assert.Equal("Ok", response.Outcome); return response.CommandEpoch;
    }
    private Task<TradeResponse> Command(string user, long session, TradeRequest request) => _service.ExecuteAsync(new ProgressCommandRequest { UserId = user, SessionEpoch = session, Command = request }, CancellationToken.None);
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
