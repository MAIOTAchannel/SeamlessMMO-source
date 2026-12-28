using System.Text.Json;
using System.Text.RegularExpressions;
using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ItemAcquisitionAuditTests(PostgresClusterFixture postgresCluster) : IClassFixture<PostgresClusterFixture>
{
    [Fact]
    public void EquipmentMovesSplitsAndConsumptionAreNotAcquisitions()
    {
        var initial = new CanonicalProgressState();
        initial.Inventory.Add(new(Guid.NewGuid(), 0, "sword", 1, 1));
        initial.Inventory.Add(new(Guid.NewGuid(), 1, "wood", 1, 5));
        var moved = new CanonicalProgressState();
        moved.Equipment.Add(0, new(initial.Inventory[0].StackId, "sword", 1));
        moved.Inventory.Add(new(Guid.NewGuid(), 0, "wood", 1, 2));
        moved.Inventory.Add(new(Guid.NewGuid(), 1, "wood", 1, 3));
        var before = ItemAcquisitionAudit.Totals(initial);
        Assert.Empty(ItemAcquisitionAudit.PositiveChanges(before, moved));
        moved.Inventory[0] = moved.Inventory[0] with { Quantity = 1 };
        Assert.Empty(ItemAcquisitionAudit.PositiveChanges(before, moved));
        moved.Inventory.Add(new(Guid.NewGuid(), 2, "ore", 2, 4));
        Assert.Equal(new ItemAcquisitionAudit.Acquisition("ore", 2, 4), Assert.Single(ItemAcquisitionAudit.PositiveChanges(before, moved)));
    }

    [Fact]
    public async Task NormalCommandEmitsInventoryItemAcquiredAfterCommitAndNotOnReplayOrFailure()
    {
        await using var cluster = postgresCluster.NewTestCluster();
        await cluster.StartAsync();
        await using var database = new ProgressDatabase(cluster.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(database, cluster.GetConnectionString());
        await CanonicalCutoverFixture.ReadyAsync(database);

        var lines = new List<string>();
        var audit = new ItemAcquisitionAudit(lines.Add);
        Assert.True(ItemCatalog.TryParse(
            """{"startingGold":100,"startingItems":[],"items":[{"id":"wood","category":"material","definitionVersion":1,"tradable":true,"maxStack":99,"buyPrice":1,"sellPrice":1}],"recipes":[]}""",
            out var catalog, out var error), error);

        var service = new NormalProgressService(database, new UserCommandDispatcher(), catalog, QuestCatalog.Empty, SkillCatalog.Empty, itemAudit: audit);
        var session = await CanonicalCutoverFixture.RegisterNormalAsync(service, "alice", "gateway-a", default);
        Assert.Equal("Ok", session.Outcome);
        Assert.Empty(lines);

        var command = new NormalProgressCommand { Operation = "Buy", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, ItemId = "wood", Count = 2 };
        var envelope = CanonicalCutoverFixture.Command(session, "alice", command);

        // Simulate commit failure via trigger: DB rolls back and no stdout event is emitted.
        await using (var conn = await database.OpenConnectionAsync(default))
        await using (var cmd = new NpgsqlCommand(
            "CREATE FUNCTION trade_proof.reject_normal_result() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'fixture'; END $$; CREATE TRIGGER reject_normal_result BEFORE INSERT ON trade_proof.normal_command_result FOR EACH ROW EXECUTE FUNCTION trade_proof.reject_normal_result();",
            conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        var failed = await service.ExecuteAsync(envelope, default);
        Assert.Equal("Unavailable", failed.Outcome);
        Assert.Empty(lines);

        await using (var conn = await database.OpenConnectionAsync(default))
        await using (var cmd = new NpgsqlCommand("DROP TRIGGER reject_normal_result ON trade_proof.normal_command_result;", conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        var first = await service.ExecuteAsync(envelope, default);
        Assert.Equal("Ok", first.Outcome);
        var line = Assert.Single(lines);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);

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
        Assert.Equal("normal_command", root.GetProperty("trigger").GetString());
        Assert.Equal(first.ProgressRevision, root.GetProperty("progressRevision").GetInt64());
        var item = Assert.Single(root.GetProperty("items").EnumerateArray());
        Assert.Equal("wood", item.GetProperty("itemId").GetString());
        Assert.Equal(1, item.GetProperty("definitionVersion").GetInt64());
        Assert.Equal(2, item.GetProperty("quantity").GetInt64());

        // Idempotent replay must not emit a duplicate event.
        var replay = await service.ExecuteAsync(envelope, default);
        Assert.Equal(first.ProgressRevision, replay.ProgressRevision);
        Assert.Single(lines);
    }

    [Fact]
    public async Task StdoutSinkFailureDoesNotFailCommittedTransaction()
    {
        await using var cluster = postgresCluster.NewTestCluster();
        await cluster.StartAsync();
        await using var database = new ProgressDatabase(cluster.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(database, cluster.GetConnectionString());
        await CanonicalCutoverFixture.ReadyAsync(database);

        var audit = new ItemAcquisitionAudit(_ => throw new IOException("stdout unavailable"));
        Assert.True(ItemCatalog.TryParse(
            """{"startingGold":100,"startingItems":[],"items":[{"id":"wood","category":"material","definitionVersion":1,"tradable":true,"maxStack":99,"buyPrice":1,"sellPrice":1}],"recipes":[]}""",
            out var catalog, out var error), error);

        var service = new NormalProgressService(database, new UserCommandDispatcher(), catalog, QuestCatalog.Empty, SkillCatalog.Empty, itemAudit: audit);
        var session = await CanonicalCutoverFixture.RegisterNormalAsync(service, "alice", "gateway-a", default);
        var command = new NormalProgressCommand { Operation = "Buy", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, ItemId = "wood", Count = 1 };
        var result = await service.ExecuteAsync(CanonicalCutoverFixture.Command(session, "alice", command), default);
        Assert.Equal("Ok", result.Outcome);
    }
}
