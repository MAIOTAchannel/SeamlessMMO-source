using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class NormalProgressCorrectionsPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private readonly UserCommandDispatcher _dispatcher = new();
    private NormalProgressService _service = null!;
    private ItemCatalog _catalog = null!;
    private NormalSessionResponse _session = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await _database.InitializeAsync(CancellationToken.None);
        Assert.True(ItemCatalog.TryParse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "items.json")),
            out _catalog, out string error), error);
        _service = new NormalProgressService(_database, _dispatcher, _catalog);
        _session = await _service.RegisterSessionAsync(new NormalSessionRequest { UserId = "alice", SessionId = "gateway" }, CancellationToken.None);
        Assert.Equal("Ok", _session.Outcome);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task NumericRejectionIsDurableAndAdvancesToUsableSequence()
    {
        NormalProgressCommandEnvelope excessive = Request("Buy", 1, 0);
        excessive.Command.ItemId = "potion_small";
        excessive.Command.Count = long.MaxValue;
        NormalProgressResponse rejected = await _service.ExecuteAsync(excessive, CancellationToken.None);
        Assert.Equal("LimitExceeded", rejected.Outcome);
        Assert.True(rejected.Recorded);
        Assert.Equal(2, rejected.NextSequence);
        NormalProgressResponse replay = await _service.ExecuteAsync(excessive, CancellationToken.None);
        Assert.Equal(rejected.NextSequence, replay.NextSequence);
        Assert.Equal("Ok", (await _service.ExecuteAsync(Request("UseItem", rejected.NextSequence, 0), CancellationToken.None)).Outcome);

        await Sql("UPDATE trade_proof.wallet SET balance=1000000000 WHERE user_id='alice';");
        NormalProgressCommandEnvelope sale = Request("Sell", 3, 1);
        sale.Command.Count = 1;
        NormalProgressResponse capped = await _service.ExecuteAsync(sale, CancellationToken.None);
        Assert.Equal("LimitExceeded", capped.Outcome);
        Assert.True(capped.Recorded);
        PlayerSnapshot snapshot = await Snapshot();
        Assert.Equal(1_000_000_000, snapshot.Gold);
        Assert.Equal(2, snapshot.Inventory.Single().Quantity);
        Assert.Equal(1, snapshot.ProgressRevision);
    }

    [Fact]
    public async Task BuyDoesNotDiscoverAndRepeatedGatherDoesNotRediscover()
    {
        // 素材は catalog で canPurchase=false（adventure 統合以降）なので、購入で図鑑が開かないことは
        // 購入可能な消耗品で確かめる。採取による発見は続く Gather で検証する。
        NormalProgressCommandEnvelope buy = Request("Buy", 1, 0);
        buy.Command.ItemId = "potion_small";
        buy.Command.Count = 1;
        NormalProgressResponse bought = await _service.ExecuteAsync(buy, CancellationToken.None);
        Assert.Equal("Ok", bought.Outcome);
        Assert.Empty(bought.Player!.DiscoveredItems);
        Assert.DoesNotContain("Compendium", bought.ChangedDomains);

        NormalProgressResponse gathered = await _service.ExecuteAsync(Request("Gather", 2, 1), CancellationToken.None);
        Assert.Equal("Ok", gathered.Outcome);
        Assert.Equal("material_wood", Assert.Single(gathered.Player!.DiscoveredItems).ItemId);
        Assert.Contains("Compendium", gathered.ChangedDomains);
        await Sql("UPDATE trade_proof.player_gather_cooldown SET next_available_at=clock_timestamp()-interval '1 second';");
        NormalProgressResponse repeated = await _service.ExecuteAsync(Request("Gather", 3, 2), CancellationToken.None);
        Assert.Equal("Ok", repeated.Outcome);
        Assert.DoesNotContain("Compendium", repeated.ChangedDomains);
        Assert.Single((await Snapshot()).DiscoveredItems);
    }

    // remote 成果物のダンジョン宝箱。Zone が資格判定した受取を canonical command として一回限り実行する。
    [Fact]
    public async Task CraftDiscoversOnlyItsResultAndSnapshotIncludesCommittedDiscovery()
    {
        await Sql("INSERT INTO trade_proof.inventory_stack VALUES(gen_random_uuid(),'alice',1,'slime_jelly',1,2),(gen_random_uuid(),'alice',2,'material_wood',1,1);");
        NormalProgressCommandEnvelope craft = Request("Craft", 1, 0);
        craft.Command.RecipeId = "recipe_large_potion";
        NormalProgressResponse result = await _service.ExecuteAsync(craft, CancellationToken.None);
        Assert.Equal("Ok", result.Outcome);
        Assert.Contains("Compendium", result.ChangedDomains);
        Assert.Equal("potion_large", Assert.Single(result.Player!.DiscoveredItems).ItemId);
        Assert.Equal("potion_large", Assert.Single((await Snapshot()).DiscoveredItems).ItemId);
    }

    [Fact]
    public async Task GatherFailureRollsBackCooldownDiscoveryAndAssetsThenSurvivesRestart()
    {
        await Sql("CREATE FUNCTION trade_proof.fail_result() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test rollback'; END $$; CREATE TRIGGER fail_result BEFORE INSERT ON trade_proof.normal_command_result FOR EACH ROW EXECUTE FUNCTION trade_proof.fail_result();");
        NormalProgressCommandEnvelope gather = Request("Gather", 1, 0);
        NormalProgressResponse failed = await _service.ExecuteAsync(gather, CancellationToken.None);
        Assert.Equal("Unavailable", failed.Outcome);
        Assert.False(failed.Recorded);
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.player_gather_cooldown;"));
        Assert.Empty((await Snapshot()).DiscoveredItems);
        Assert.Equal(3, (await Snapshot()).Inventory.Single().Quantity);
        await Sql("DROP TRIGGER fail_result ON trade_proof.normal_command_result;");
        NormalProgressResponse applied = await _service.ExecuteAsync(gather, CancellationToken.None);
        Assert.Equal("Ok", applied.Outcome);
        Assert.Equal(1, await Scalar("SELECT count(*) FROM trade_proof.player_gather_cooldown WHERE next_available_at>clock_timestamp();"));
        // Keep the persisted deadline safely ahead of test process startup latency.
        await Sql("UPDATE trade_proof.player_gather_cooldown SET next_available_at=clock_timestamp()+interval '1 hour';");
        await using var successor = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await successor.InitializeAsync(CancellationToken.None);
        var restarted = new NormalProgressService(successor, new UserCommandDispatcher(), _catalog);
        NormalProgressResponse replay = await restarted.ExecuteAsync(gather, CancellationToken.None);
        Assert.Equal("Ok", replay.Outcome);
        Assert.Equal(1, replay.ProgressRevision);
        NormalProgressResponse cooldown = await restarted.ExecuteAsync(Request("Gather", 2, 1), CancellationToken.None);
        Assert.Equal("Cooldown", cooldown.Outcome);
        Assert.True(cooldown.Recorded);
        Assert.Equal(3, cooldown.NextSequence);
    }

    [Fact]
    public async Task ExpiredEpochCannotMutateAndRegistrationOpensFreshEpoch()
    {
        await Sql("UPDATE trade_proof.command_epoch SET expires_at=clock_timestamp()-interval '1 second';");
        NormalProgressResponse expired = await _service.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None);
        Assert.Equal("CommandEpochExpired", expired.Outcome);
        Assert.False(expired.Recorded);
        long previous = _session.CommandEpoch;
        _session = await _service.RegisterSessionAsync(new NormalSessionRequest { UserId = "alice", SessionId = "gateway" }, CancellationToken.None);
        Assert.True(_session.CommandEpoch > previous);
        Assert.Equal(1, _session.NextSequence);
        Assert.Equal(3, _session.Player!.Inventory.Single().Quantity);
        Assert.Equal("Ok", (await _service.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None)).Outcome);
        Assert.Equal(1, await Scalar($"SELECT count(*) FROM trade_proof.command_epoch WHERE epoch={previous} AND closed;"));
    }

    [Fact]
    public async Task QueriesAndRegistrationShareTheBoundedUserQueue()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<object?> held = _dispatcher.RunAsync("alice", "test-hold", _ => { entered.SetResult(); return release.Task; }, CancellationToken.None);
        await entered.Task;
        Task<PlayerQueryResponse>[] pending = Enumerable.Range(0, ProgressOptions.QueueCapacity - 1)
            .Select(_ => _service.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = _session.SessionEpoch }, CancellationToken.None)).ToArray();
        try
        {
            PlayerQueryResponse overflow = await _service.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = _session.SessionEpoch }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("Busy", overflow.Outcome);
            NormalSessionResponse session = await _service.RegisterSessionAsync(new NormalSessionRequest { UserId = "alice", SessionId = "other" }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("Busy", session.Outcome);
        }
        finally { release.TrySetResult(new object()); }
        await held;
        Assert.All(await Task.WhenAll(pending), response => Assert.Equal("Ok", response.Outcome));
    }

    [Fact]
    public async Task FullInventoryEquipmentSwapPreservesBothIdentities()
    {
        await Sql("DELETE FROM trade_proof.inventory_stack; INSERT INTO trade_proof.inventory_stack SELECT gen_random_uuid(),'alice',s,CASE WHEN s=0 THEN 'sword_basic' ELSE 'material_wood' END,1,CASE WHEN s=0 THEN 1 ELSE 99 END FROM generate_series(0,23) s; INSERT INTO trade_proof.player_equipment VALUES('alice',0,gen_random_uuid(),'bow_basic',1);");
        PlayerSnapshot before = await Snapshot();
        string selectedId = before.Inventory.Single(x => x.Slot == 0).StackId;
        string equippedId = before.Equipment.Single().StackId;
        NormalProgressResponse swapped = await _service.ExecuteAsync(Request("Equip", 1, 0), CancellationToken.None);
        Assert.Equal("Ok", swapped.Outcome);
        Assert.Equal(24, swapped.Player!.Inventory.Length);
        Assert.Equal(selectedId, Assert.Single(swapped.Player.Equipment).StackId);
        Assert.Equal(equippedId, swapped.Player.Inventory.Single(x => x.ItemId == "bow_basic").StackId);
    }

    [Fact]
    public async Task StaleRevisionRejectionAndChangedInputPreserveAssets()
    {
        NormalProgressCommandEnvelope stale = Request("UseItem", 1, 8);
        NormalProgressResponse rejected = await _service.ExecuteAsync(stale, CancellationToken.None);
        Assert.Equal("StaleRevision", rejected.Outcome);
        Assert.True(rejected.Recorded);
        Assert.Equal(2, rejected.NextSequence);
        Assert.Equal(3, (await Snapshot()).Inventory.Single().Quantity);
        NormalProgressResponse changedInput = await _service.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None);
        Assert.Equal("IdempotencyConflict", changedInput.Outcome);
        Assert.False(changedInput.Recorded);
        Assert.Equal("Ok", (await _service.ExecuteAsync(Request("UseItem", 2, 0), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task SessionAndServiceGenerationFenceQueriesAndMutations()
    {
        NormalProgressCommandEnvelope old = Request("UseItem", 1, 0);
        long oldSession = _session.SessionEpoch;
        _session = await _service.RegisterSessionAsync(new NormalSessionRequest { UserId = "alice", SessionId = "new-gateway" }, CancellationToken.None);
        Assert.Equal("SessionExpired", (await _service.ExecuteAsync(old, CancellationToken.None)).Outcome);
        Assert.Equal("SessionExpired", (await _service.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = oldSession }, CancellationToken.None)).Outcome);
        await using var successor = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
        await successor.InitializeAsync(CancellationToken.None);
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None)).Outcome);
        Assert.Equal("Unavailable", (await _service.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = _session.SessionEpoch }, CancellationToken.None)).Outcome);
        var current = new NormalProgressService(successor, new UserCommandDispatcher(), _catalog);
        Assert.Equal("Ok", (await current.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ConcurrentNormalAndTradeRequestsCannotBothConsumeOneSequence()
    {
        var trade = new TradeService(_database, new UserCommandDispatcher(), _catalog);
        await trade.RegisterSessionAsync(new SessionRegistrationRequest { UserId = "bob", SessionId = "trade-gateway" }, CancellationToken.None);
        var tradeRequest = new ProgressCommandRequest
        {
            UserId = "alice", SessionEpoch = _session.SessionEpoch,
            Command = new TradeRequest { Operation = "CreateTrade", CommandEpoch = _session.CommandEpoch, Sequence = 1, PeerUserId = "bob" }
        };
        Task<TradeResponse> trading = trade.ExecuteAsync(tradeRequest, CancellationToken.None);
        Task<NormalProgressResponse> normal = _service.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None);
        await Task.WhenAll(trading, normal);
        TradeResponse tradeResult = await trading;
        NormalProgressResponse normalResult = await normal;
        Assert.True((tradeResult.Outcome == "Created" && normalResult.Outcome == "IdempotencyConflict") ||
            (tradeResult.Outcome == "IdempotencyConflict" && normalResult.Outcome == "Ok"));
        Assert.Equal(1, await Scalar("SELECT (SELECT count(*) FROM trade_proof.command_result WHERE user_id='alice')+(SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id='alice');"));
        PlayerSnapshot snapshot = await Snapshot();
        Assert.Equal(normalResult.Recorded ? 2 : 3, snapshot.Inventory.Single().Quantity);
        NormalProgressResponse next = await _service.ExecuteAsync(Request("UseItem", 2, snapshot.ProgressRevision), CancellationToken.None);
        Assert.Equal("Ok", next.Outcome);
    }

    [Fact]
    public async Task TradeResultCannotBeDeserializedAsANormalResult()
    {
        var trade = new TradeService(_database, new UserCommandDispatcher(), _catalog);
        await trade.RegisterSessionAsync(new SessionRegistrationRequest { UserId = "bob", SessionId = "trade-gateway" }, CancellationToken.None);
        TradeResponse created = await trade.ExecuteAsync(new ProgressCommandRequest
        {
            UserId = "alice", SessionEpoch = _session.SessionEpoch,
            Command = new TradeRequest { Operation = "CreateTrade", CommandEpoch = _session.CommandEpoch, Sequence = 1, PeerUserId = "bob" }
        }, CancellationToken.None);
        Assert.Equal("Created", created.Outcome);
        NormalProgressResponse conflict = await _service.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None);
        Assert.Equal("IdempotencyConflict", conflict.Outcome);
        Assert.False(conflict.Recorded);
        Assert.Equal(3, (await Snapshot()).Inventory.Single().Quantity);
    }

    [Fact]
    public async Task ConcurrentGatherReplayCommitsOneDropAndCooldown()
    {
        var other = new NormalProgressService(_database, new UserCommandDispatcher(), _catalog);
        NormalProgressCommandEnvelope request = Request("Gather", 1, 0);
        NormalProgressResponse[] results = await Task.WhenAll(
            _service.ExecuteAsync(request, CancellationToken.None), other.ExecuteAsync(request, CancellationToken.None));
        Assert.All(results, result => { Assert.Equal("Ok", result.Outcome); Assert.Equal(1, result.ProgressRevision); });
        PlayerSnapshot snapshot = await Snapshot();
        Assert.Equal(1, snapshot.Inventory.Single(item => item.ItemId == "material_wood").Quantity);
        Assert.Single(snapshot.DiscoveredItems);
        Assert.Equal(1, await Scalar("SELECT count(*) FROM trade_proof.player_gather_cooldown;"));
        Assert.Equal(1, await Scalar("SELECT count(*) FROM trade_proof.normal_command_result;"));
    }

    [Theory]
    [InlineData("UPDATE trade_proof.inventory_stack SET quantity=11;")]
    [InlineData("UPDATE trade_proof.inventory_stack SET definition_version=2;")]
    [InlineData("UPDATE trade_proof.inventory_stack SET item_definition_id='unknown';")]
    [InlineData("INSERT INTO trade_proof.player_equipment VALUES('alice',0,gen_random_uuid(),'potion_small',1);")]
    [InlineData("INSERT INTO trade_proof.player_discovered_item VALUES('alice','unknown',1);")]
    [InlineData("INSERT INTO trade_proof.player_discovered_item VALUES('alice','potion_small',2);")]
    public async Task CatalogMismatchIsNotReadyAndDoesNotRewriteAssets(string corrupt)
    {
        await Sql(corrupt);
        Assert.False(await CatalogStateValidation.CheckAsync(_database, _catalog, CancellationToken.None));
        Microsoft.AspNetCore.Http.IResult result = await ProgressReadiness.CheckAsync(_database, CancellationToken.None);
        Assert.Equal(503, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(result).StatusCode);
        PlayerQueryResponse query = await _service.QueryAsync(new PlayerQueryRequest
        {
            UserId = "alice", SessionEpoch = _session.SessionEpoch
        }, CancellationToken.None);
        Assert.Equal("Unavailable", query.Outcome);
        Assert.Null(query.Player);
        Assert.Equal(0, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));
    }

    [Fact]
    public async Task ReadinessUsesStartupLatchAndDetectedCorruptionRequiresRestart()
    {
        async Task<int?> Health() => Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(
            await ProgressReadiness.CheckAsync(_database, CancellationToken.None)).StatusCode;
        Assert.Equal(503, await Health());
        Assert.True(await CatalogStateValidation.CheckAsync(_database, _catalog, CancellationToken.None));
        Assert.Equal(200, await Health());
        await Sql("INSERT INTO trade_proof.player_discovered_item VALUES('alice','potion_small',2);");
        // A probe must not scan assets. An ordinary access detects the externally corrupted row.
        Assert.Equal(200, await Health());
        PlayerQueryResponse query = await _service.QueryAsync(new PlayerQueryRequest
        {
            UserId = "alice", SessionEpoch = _session.SessionEpoch
        }, CancellationToken.None);
        Assert.Equal("Unavailable", query.Outcome);
        Assert.Equal(503, await Health());
        await Sql("DELETE FROM trade_proof.player_discovered_item;");
        Assert.False(await CatalogStateValidation.CheckAsync(_database, _catalog, CancellationToken.None));
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(Request("UseItem", 1, 0), CancellationToken.None)).Outcome);
        Assert.Equal(3, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='alice';"));
    }

    [Theory]
    [InlineData("UPDATE trade_proof.inventory_stack SET quantity=11;")]
    [InlineData("INSERT INTO trade_proof.player_discovered_item VALUES('alice','unknown',1);")]
    [InlineData("INSERT INTO trade_proof.player_equipment VALUES('alice',0,gen_random_uuid(),'potion_small',1);")]
    public async Task RewardValidatesExistingAssetsBeforeRewritingThem(string corrupt)
    {
        Assert.True(await CatalogStateValidation.CheckAsync(_database, _catalog, CancellationToken.None));
        await Sql(corrupt);
        var rewards = new KillRewardService(_database, new UserCommandDispatcher(),
            RewardCatalog.Load(Path.Combine(AppContext.BaseDirectory, RewardCatalog.DefaultFileName)), _catalog, isolatedProofMode: true);
        KillRewardResponse response = await rewards.ExecuteAsync(new KillRewardRequest
        {
            EventId = Guid.NewGuid().ToString(), UserId = "alice", SessionEpoch = _session.SessionEpoch,
            EnemyId = "enemy01"
        }, CancellationToken.None);
        Assert.Equal("Unavailable", response.Outcome);
        Assert.False(response.Recorded);
        Assert.True(_database.HasCatalogFailure);
        Assert.Equal(0, await Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));
        Assert.Equal(0, await Scalar("SELECT count(*) FROM trade_proof.reward_event_result;"));
    }

    [Fact]
    public async Task TradeCompletionRejectsAnExistingOverCapacityStackWithoutRedistribution()
    {
        var trade = new TradeService(_database, new UserCommandDispatcher(), _catalog);
        SessionRegistrationResponse bob = await trade.RegisterSessionAsync(new SessionRegistrationRequest { UserId = "bob", SessionId = "trade-gateway" }, CancellationToken.None);
        async Task<TradeResponse> Send(string user, long sequence, TradeRequest command)
        {
            command.Sequence = sequence;
            command.CommandEpoch = user == "alice" ? _session.CommandEpoch : bob.Response.CommandEpoch;
            return await trade.ExecuteAsync(new ProgressCommandRequest
            {
                UserId = user, SessionEpoch = user == "alice" ? _session.SessionEpoch : bob.SessionEpoch, Command = command
            }, CancellationToken.None);
        }
        TradeResponse created = await Send("alice", 1, new TradeRequest { Operation = "CreateTrade", PeerUserId = "bob" });
        Assert.Equal("Created", created.Outcome);
        TradeResponse offerA = await Send("alice", 2, new TradeRequest
        {
            Operation = "UpdateOffer", TradeId = created.Trade!.TradeId,
            OfferVersion = created.Trade.OfferVersion, OfferHash = created.Trade.OfferHash,
            Lines = [new TradeLine { StackId = _session.Player!.Inventory.Single().StackId, Quantity = 1 }]
        });
        Assert.Equal("OfferUpdated", offerA.Outcome);
        TradeResponse offerB = await Send("bob", 1, new TradeRequest
        {
            Operation = "UpdateOffer", TradeId = created.Trade.TradeId,
            OfferVersion = offerA.Trade!.OfferVersion, OfferHash = offerA.Trade.OfferHash, Gold = 25
        });
        Assert.Equal("OfferUpdated", offerB.Outcome);
        TradeResponse accept = await Send("alice", 3, new TradeRequest
        {
            Operation = "AcceptOffer", TradeId = created.Trade.TradeId,
            OfferVersion = offerB.Trade!.OfferVersion, OfferHash = offerB.Trade.OfferHash
        });
        Assert.Equal("AcceptedAwaitingPeer", accept.Outcome);
        await Sql("UPDATE trade_proof.inventory_stack SET quantity=11 WHERE user_id='bob';");
        TradeResponse refused = await Send("bob", 2, new TradeRequest
        {
            Operation = "AcceptOffer", TradeId = created.Trade.TradeId,
            OfferVersion = offerB.Trade.OfferVersion, OfferHash = offerB.Trade.OfferHash
        });
        Assert.Equal("Unavailable", refused.Outcome);
        Assert.False(refused.Recorded);
        Assert.Equal(11, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='bob';"));
        Assert.Equal(3, await Scalar("SELECT quantity FROM trade_proof.inventory_stack WHERE user_id='alice';"));
        Assert.Equal(200, await Scalar("SELECT sum(balance) FROM trade_proof.wallet;"));
    }

    [Fact]
    public async Task RewardThenNormalMutationPreservesCanonicalAssetsAndProductionTradeMetadata()
    {
        var rewards = new KillRewardService(_database, new UserCommandDispatcher(),
            RewardCatalog.Load(Path.Combine(AppContext.BaseDirectory, RewardCatalog.DefaultFileName)), _catalog, isolatedProofMode: true);
        var rewardRequest = new KillRewardRequest
        {
            EventId = Guid.NewGuid().ToString(), UserId = "alice", SessionEpoch = _session.SessionEpoch,
            EnemyId = "enemy01"
        };
        KillRewardResponse reward = await rewards.ExecuteAsync(rewardRequest, CancellationToken.None);
        Assert.Equal("Applied", reward.Outcome);
        NormalProgressResponse normal = await _service.ExecuteAsync(Request("UseItem", 1, 1), CancellationToken.None);
        Assert.Equal("Ok", normal.Outcome);
        Assert.Equal(2, normal.ProgressRevision);
        Assert.Equal(2, normal.Player!.Inventory.Single(x => x.ItemId == "potion_small").Quantity);
        Assert.Equal(reward.Inventory.Single(x => x.ItemId == "slime_jelly").StackId,
            normal.Player.Inventory.Single(x => x.ItemId == "slime_jelly").StackId);
        var trade = new TradeService(_database, new UserCommandDispatcher(), _catalog);
        TradeResponse assets = await trade.ExecuteAsync(new ProgressCommandRequest
        {
            UserId = "alice", SessionEpoch = _session.SessionEpoch,
            Command = new TradeRequest { Operation = "GetPlayer" }
        }, CancellationToken.None);
        Assert.Equal("Ok", assets.Outcome);
        Assert.Equal(2, assets.Player!.Revision);
        Assert.True(assets.Player.Stacks.Single(x => x.ItemId == "potion_small").Tradable);
        Assert.Equal(10, assets.Player.Stacks.Single(x => x.ItemId == "potion_small").MaxStack);
        Assert.False(assets.Player.Stacks.Single(x => x.ItemId == "slime_jelly").Tradable);
        Assert.Equal(20, assets.Player.Stacks.Single(x => x.ItemId == "slime_jelly").MaxStack);
        KillRewardResponse replay = await rewards.ExecuteAsync(rewardRequest, CancellationToken.None);
        Assert.Equal(reward.ProgressRevision, replay.ProgressRevision);
        Assert.Equal(2, (await Snapshot()).ProgressRevision);
        Assert.Equal(1, await Scalar("SELECT kill_count FROM trade_proof.enemy_kill_count WHERE user_id='alice';"));
    }

    private NormalProgressCommandEnvelope Request(string operation, long sequence, long revision) => new()
    {
        UserId = "alice", SessionEpoch = _session.SessionEpoch,
        Command = new NormalProgressCommand
        {
            Operation = operation, CommandEpoch = _session.CommandEpoch,
            Sequence = sequence, ExpectedProgressRevision = revision,
            SlotIndex = 0, GatherNodeId = "forest-tree"
        }
    };

    private async Task<PlayerSnapshot> Snapshot()
    {
        PlayerQueryResponse response = await _service.QueryAsync(new PlayerQueryRequest { UserId = "alice", SessionEpoch = _session.SessionEpoch }, CancellationToken.None);
        Assert.Equal("Ok", response.Outcome);
        return Assert.IsType<PlayerSnapshot>(response.Player);
    }

    private async Task Sql(string sql)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> Scalar(string sql)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using NpgsqlCommand command = new(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
