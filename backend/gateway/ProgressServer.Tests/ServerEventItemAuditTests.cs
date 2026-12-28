using System.Text.Json;
using System.Text.RegularExpressions;
using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ServerEventItemAuditTests(PostgresClusterFixture fixture) : IClassFixture<PostgresClusterFixture>
{
    [Fact]
    public async Task EnemyDropEmitsSingleEventAfterCommitAndReplayDoesNotDuplicate()
    {
        await using var c = await Context.CreateAsync(fixture);
        var request = c.Event();
        Assert.Equal("ZoneIdentityMismatch", (await c.Events.ExecuteAsync(request, "foreign-zone", default)).Outcome);
        Assert.Empty(c.Lines);

        var result = await c.Events.ExecuteAsync(request, "zone-a", default);
        Assert.Equal("Ok", result.Outcome);
        Assert.Equal(1, Assert.Single(result.Player!.Inventory).Quantity);
        var line = Assert.Single(c.Lines);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);

        // Idempotent replay does not emit a duplicate line.
        Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(await c.Events.ExecuteAsync(request, "zone-a", default)));
        Assert.Single(c.Lines);

        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("seamlessEvent").GetBoolean());
        Assert.Equal("seamless.v1", root.GetProperty("eventSchema").GetString());
        Assert.True(Guid.TryParseExact(root.GetProperty("eventId").GetString(), "D", out _));
        Assert.Matches(new Regex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$"), root.GetProperty("ts").GetString()!);
        Assert.Equal("normal", root.GetProperty("level").GetString());
        Assert.Equal("progress", root.GetProperty("source").GetString());
        Assert.Equal("Inventory.ItemAcquired", root.GetProperty("event").GetString());
        Assert.Equal("committed", root.GetProperty("outcome").GetString());
        Assert.Equal("alice", root.GetProperty("playerId").GetString());
        Assert.Equal(request.EventId, root.GetProperty("operationId").GetString());
        Assert.Equal("server_event", root.GetProperty("trigger").GetString());
        var item = Assert.Single(root.GetProperty("items").EnumerateArray());
        Assert.Equal("potion", item.GetProperty("itemId").GetString());
        Assert.Equal(1, item.GetProperty("definitionVersion").GetInt64());
        Assert.Equal(1, item.GetProperty("quantity").GetInt64());
    }

    [Fact]
    public async Task NoDropFullInventoryRejectedAndVisitEventsDoNotEmit()
    {
        await using var c = await Context.CreateAsync(fixture);
        var noDrop = c.Event();
        noDrop.EnemyId = "no-drop";
        Assert.Equal("Ok", (await c.Events.ExecuteAsync(noDrop, "zone-a", default)).Outcome);

        var unknown = c.Event(2);
        unknown.EnemyId = "unknown";
        Assert.Equal("UnknownEnemy", (await c.Events.ExecuteAsync(unknown, "zone-a", default)).Outcome);

        var visit = c.Event(3);
        visit.EventKind = "ZoneVisited";
        visit.EnemyId = "";
        visit.TransferId = visit.EventId;
        Assert.Equal("NoChange", (await c.Events.ExecuteAsync(visit, "zone-a", default)).Outcome);

        await c.Sql("INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) SELECT gen_random_uuid(),'alice',n,'potion',1,10 FROM generate_series(0,23) n;");
        Assert.Equal("Ok", (await c.Events.ExecuteAsync(c.Event(4), "zone-a", default)).Outcome);
        Assert.Empty(c.Lines);
    }

    [Fact]
    public void PlannedDropWithoutStateChangeIsNotReportedAsAcquired()
    {
        // ApplyEnemyKilled can return Changed == false (InvalidState/InvalidInput) after PlanDrop planned a drop.
        // The inventory row is written only when Changed is true, so no acquisition may be reported.
        Assert.Null(ServerEventService.CommittedDropAcquisition(false, "potion", 1));
        Assert.Null(ServerEventService.CommittedDropAcquisition(true, null, 0));
        var item = Assert.Single(ServerEventService.CommittedDropAcquisition(true, "potion", 1)!);
        Assert.Equal(new ItemAcquisitionAudit.Acquisition("potion", 1, 1), item);
    }

    [Fact]
    public async Task RevisionLimitWithPlannedDropDoesNotEmitOrStoreItem()
    {
        await using var c = await Context.CreateAsync(fixture);
        await c.Sql("UPDATE trade_proof.player_root SET progress_revision=9223372036854775807 WHERE user_id='alice';");
        var res = await c.Events.ExecuteAsync(c.Event(), "zone-a", default);
        Assert.Equal("LimitReached", res.Outcome);
        Assert.Empty(c.Lines);
        Assert.Equal(0, await c.Scalar("SELECT count(*) FROM trade_proof.inventory_stack WHERE user_id='alice';"));
    }

    [Fact]
    public async Task ResultCommitFailureRollsBackRewardWithoutEmittingEvent()
    {
        await using var c = await Context.CreateAsync(fixture);
        await c.Sql("CREATE FUNCTION trade_proof.reject_event_result() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'fixture'; END $$; CREATE TRIGGER reject_event_result BEFORE INSERT ON trade_proof.reward_event_result FOR EACH ROW EXECUTE FUNCTION trade_proof.reject_event_result();");

        var request = c.Event();
        var failed = await c.Events.ExecuteAsync(request, "zone-a", default);
        Assert.Equal("Unavailable", failed.Outcome);
        Assert.False(failed.Recorded);
        Assert.Empty(c.Lines);
        Assert.Equal(0, await c.Scalar("SELECT count(*) FROM trade_proof.inventory_stack WHERE user_id='alice';"));
        Assert.Equal(0, await c.Scalar("SELECT progress_revision FROM trade_proof.player_root WHERE user_id='alice';"));

        await c.Sql("DROP TRIGGER reject_event_result ON trade_proof.reward_event_result;");
        Assert.Equal("Ok", (await c.Events.ExecuteAsync(request, "zone-a", default)).Outcome);
        Assert.Single(c.Lines);
    }

    private sealed class Context : IAsyncDisposable
    {
        private readonly PostgresTestCluster _postgres;
        internal ProgressDatabase Database = null!;
        internal ServerEventService Events = null!;
        internal readonly List<string> Lines = [];
        internal NormalSessionResponse Session = null!;
        private readonly string _placement = Guid.NewGuid().ToString("D");

        private Context(PostgresTestCluster postgres) => _postgres = postgres;

        internal static async Task<Context> CreateAsync(PostgresClusterFixture fixture)
        {
            var c = new Context(fixture.NewTestCluster());
            try
            {
                await c._postgres.StartAsync();
                c.Database = new ProgressDatabase(c._postgres.GetConnectionString());
                await CanonicalCutoverFixture.BootstrapAsync(c.Database, c._postgres.GetConnectionString());
                await CanonicalCutoverFixture.ReadyAsync(c.Database);
                Assert.True(ItemCatalog.TryParse(
                    """{"startingGold":0,"startingItems":[],"items":[{"id":"potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":1,"sellPrice":1}],"recipes":[]}""",
                    out var items, out var error), error);
                var rewards = RewardCatalog.From([
                    new() { EnemyId = "wolf", Experience = 1, DropItemId = "potion", DropMaxStack = 10 },
                    new() { EnemyId = "no-drop", Experience = 1 },
                ]);
                var dispatcher = new UserCommandDispatcher();
                var normal = new NormalProgressService(c.Database, dispatcher, items, QuestCatalog.Empty, SkillCatalog.Empty);
                c.Session = await CanonicalCutoverFixture.RegisterNormalAsync(normal, "alice", "gateway-a", default);
                Assert.Equal("Ok", c.Session.Outcome);

                await using (var conn = await c.Database.OpenConnectionAsync(default))
                await using (var insert = new NpgsqlCommand("INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES('alice',@p,@s,'zone-a','Zone_1','Active');", conn))
                {
                    insert.Parameters.AddWithValue("p", Guid.Parse(c._placement));
                    insert.Parameters.AddWithValue("s", c.Session.SessionEpoch);
                    await insert.ExecuteNonQueryAsync();
                }

                var audit = new ItemAcquisitionAudit(c.Lines.Add);
                c.Events = new ServerEventService(c.Database, dispatcher, rewards, items, QuestCatalog.Empty, SkillCatalog.Empty, audit);
                return c;
            }
            catch
            {
                await c.DisposeAsync();
                throw;
            }
        }

        internal ProgressServerEventEnvelope Event(long sequence = 1) => new()
        {
            EventId = Guid.NewGuid().ToString("D"),
            EventKind = "EnemyKilled",
            UserId = "alice",
            SessionEpoch = Session.SessionEpoch,
            PlacementId = _placement,
            EventSequence = sequence,
            ZoneId = "zone-a",
            EnemyId = "wolf",
        };

        internal async Task<long> Scalar(string sql)
        {
            await using var conn = await Database.OpenConnectionAsync(default);
            await using var q = new NpgsqlCommand(sql, conn);
            return Convert.ToInt64(await q.ExecuteScalarAsync());
        }

        internal async Task Sql(string sql)
        {
            await using var conn = await Database.OpenConnectionAsync(default);
            await using var q = new NpgsqlCommand(sql, conn);
            await q.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (Database is not null) await Database.DisposeAsync();
            await _postgres.DisposeAsync();
        }
    }
}
