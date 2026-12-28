using GatewayServer;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

/// <summary>
/// Adventure Trail の業務効果が canonical progress command だけで完結することを、実 PostgreSQL で確認する。
/// Gateway は permit / Zone 検証の後にこれらの command を投入するだけで、独自の永続化を持たない。
/// </summary>
public sealed class AdventureTrailCanonicalPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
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
        _service = new NormalProgressService(_database, new UserCommandDispatcher(), Items(), Quests(), SkillCatalog.Empty);
    }

    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task TrailPreparation_ProgressesThroughGatherCraftEquipAndUnlocksGuardianQuest()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "alice", "gateway-a", CancellationToken.None);
        Assert.Equal("Ok", session.Outcome);
        long epoch = session.CommandEpoch; long revision = 0; long sequence = 0;
        async Task<NormalProgressResponse> Command(string operation, Action<NormalProgressCommand> fill, string expected = "Ok")
        {
            var command = new NormalProgressCommand { Operation = operation, CommandEpoch = epoch, Sequence = ++sequence, ExpectedProgressRevision = revision };
            fill(command);
            NormalProgressResponse response = await ExecutePacedAsync(session, "alice", command);
            Assert.Equal(expected, response.Outcome);
            if (response.Outcome == "Ok") revision = response.ProgressRevision;
            return response;
        }

        // 前提未達の守護者クエストは受注できず、記録済みの拒否として sequence を消費する。
        await Command("AcceptQuest", c => c.QuestId = "q_trail_guardian", expected: "InvalidState");

        NormalProgressResponse accepted = await Command("AcceptQuest", c => c.QuestId = "q_trail_preparation");
        ProgressQuestSnapshot preparation = accepted.Player!.Quests.Single(q => q.QuestId == "q_trail_preparation");
        Assert.Equal((int)QuestStatus.Active, preparation.Status);
        Assert.Equal(new long[] { 0, 0, 0, 0 }, preparation.ObjectiveCounts);

        // Adventure Trail の固定ノードは素材へ解決され、採取成功が gather 目的を進める。
        for (int i = 0; i < 3; i++)
        {
            NormalProgressResponse gathered = await Command("Gather", c => c.GatherNodeId = "trail_grassland_iron_ore_01");
            Assert.Contains("Quest", gathered.ChangedDomains);
            await ClearGatherCooldownAsync();
        }
        for (int i = 0; i < 2; i++)
        {
            await Command("Gather", c => c.GatherNodeId = "trail_grassland_fiber_01");
            await ClearGatherCooldownAsync();
        }
        NormalProgressResponse crafted = await Command("Craft", c => c.RecipeId = "recipe_trail_armor");
        Assert.Equal(new[] { "Compendium", "Inventory", "Quest" }, crafted.ChangedDomains);
        ProgressInventoryStack armor = crafted.Player!.Inventory.Single(x => x.ItemId == "armor_trail");

        NormalProgressResponse equipped = await Command("Equip", c => c.SlotIndex = armor.Slot);
        Assert.Equal(new[] { "Equipment", "Inventory", "Quest" }, equipped.ChangedDomains);
        preparation = equipped.Player!.Quests.Single(q => q.QuestId == "q_trail_preparation");
        Assert.Equal((int)QuestStatus.Completed, preparation.Status);
        Assert.Equal(new long[] { 3, 2, 1, 1 }, preparation.ObjectiveCounts);

        // 非売品の胴当てはショップ一覧に無い ID を直接指定しても購入できない（記録済み拒否）。
        await Command("Buy", c => { c.ItemId = "armor_trail"; c.Count = 1; }, expected: "InvalidState");

        NormalProgressResponse claimed = await Command("ClaimQuestReward", c => c.QuestId = "q_trail_preparation");
        Assert.Equal(50, claimed.Player!.Status!.Experience);

        // 報告済みになった時点で前提が満たされ、守護者クエストを受注できる。
        NormalProgressResponse guardian = await Command("AcceptQuest", c => c.QuestId = "q_trail_guardian");
        Assert.Equal((int)QuestStatus.Active, guardian.Player!.Quests.Single(q => q.QuestId == "q_trail_guardian").Status);
    }

    [Fact]
    public async Task TrailPreparation_AcceptRecoversObjectivesFromExistingInventory()
    {
        NormalSessionResponse session = await CanonicalCutoverFixture.RegisterNormalAsync(_service, "bob", "gateway-a", CancellationToken.None);
        long epoch = session.CommandEpoch; long revision = 0; long sequence = 0;
        async Task<NormalProgressResponse> Command(string operation, Action<NormalProgressCommand> fill)
        {
            var command = new NormalProgressCommand { Operation = operation, CommandEpoch = epoch, Sequence = ++sequence, ExpectedProgressRevision = revision };
            fill(command);
            NormalProgressResponse response = await ExecutePacedAsync(session, "bob", command);
            Assert.Equal("Ok", response.Outcome);
            revision = response.ProgressRevision;
            return response;
        }

        // 受注前に素材を集めて胴当てを仕立て、装備まで済ませる。
        for (int i = 0; i < 3; i++) { await Command("Gather", c => c.GatherNodeId = "trail_grassland_iron_ore_01"); await ClearGatherCooldownAsync(); }
        for (int i = 0; i < 2; i++) { await Command("Gather", c => c.GatherNodeId = "trail_grassland_fiber_01"); await ClearGatherCooldownAsync(); }
        NormalProgressResponse crafted = await Command("Craft", c => c.RecipeId = "recipe_trail_armor");
        Assert.DoesNotContain("Quest", crafted.ChangedDomains);
        await Command("Equip", c => c.SlotIndex = crafted.Player!.Inventory.Single(x => x.ItemId == "armor_trail").Slot);

        // 受注時に所持・装備状態から目的が補正され、受注と同時に報告可能になる。
        NormalProgressResponse accepted = await Command("AcceptQuest", c => c.QuestId = "q_trail_preparation");
        ProgressQuestSnapshot preparation = accepted.Player!.Quests.Single(q => q.QuestId == "q_trail_preparation");
        Assert.Equal((int)QuestStatus.Completed, preparation.Status);
        Assert.Equal(new long[] { 3, 2, 1, 1 }, preparation.ObjectiveCounts);
    }

    /// <summary>ユーザー単位の mutation rate limit (2/s, burst 4) に当たった Busy は記録されない再試行可能結果なので、同じ command を待って再送する。</summary>
    private async Task<NormalProgressResponse> ExecutePacedAsync(NormalSessionResponse session, string userId, NormalProgressCommand command)
    {
        for (int attempt = 0; ; attempt++)
        {
            NormalProgressResponse response = await _service.ExecuteAsync(CanonicalCutoverFixture.Command(session, userId, command), CancellationToken.None);
            if (response.Outcome != "Busy" || attempt >= 20) return response;
            await Task.Delay(600);
        }
    }

    private async Task ClearGatherCooldownAsync()
    {
        await using Npgsql.NpgsqlConnection connection = await _database.OpenConnectionAsync(CancellationToken.None);
        await using var command = new Npgsql.NpgsqlCommand("DELETE FROM trade_proof.player_gather_cooldown;", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static ItemCatalog Items()
    {
        const string json = """
            {"startingGold":100,"startingItems":[],"items":[
              {"id":"material_iron_ore","category":"material","definitionVersion":1,"tradable":false,"maxStack":99,"buyPrice":0,"sellPrice":2},
              {"id":"material_fiber","category":"material","definitionVersion":1,"tradable":false,"maxStack":99,"buyPrice":0,"sellPrice":1},
              {"id":"armor_trail","name":"旅人の胴当て","category":"equipment","equipSlot":"body","definitionVersion":1,"tradable":false,"maxStack":1,"flatDefense":3,"canPurchase":false,"buyPrice":0,"sellPrice":0}],
             "recipes":[{"id":"recipe_trail_armor","ingredients":[{"itemId":"material_iron_ore","count":3},{"itemId":"material_fiber","count":2}],"resultItemId":"armor_trail","resultCount":1}]}
            """;
        Assert.True(ItemCatalog.TryParse(json, out ItemCatalog catalog, out string error), error);
        return catalog;
    }

    private static QuestCatalog Quests()
    {
        const string json = """
            {"maxActiveQuests":5,"requesterNodeIds":["trail_village_requester"],"quests":[
              {"id":"q_trail_preparation","title":"旅支度","summary":"","requesterNodeId":"trail_village_requester","canAbandon":false,"rewardExperience":50,"objectives":[
                {"kind":"gather","targetId":"material_iron_ore","requiredCount":3,"description":"鉄鉱石"},
                {"kind":"gather","targetId":"material_fiber","requiredCount":2,"description":"繊維"},
                {"kind":"craft","targetId":"recipe_trail_armor","requiredCount":1,"description":"合成"},
                {"kind":"equip","targetId":"armor_trail","requiredCount":1,"description":"装備"}]},
              {"id":"q_trail_guardian","title":"道を守る者","summary":"","requesterNodeId":"trail_village_requester","prerequisiteQuestId":"q_trail_preparation","unavailableReason":"準備を報告する","canAbandon":false,"rewardExperience":50,"objectives":[
                {"kind":"kill","targetId":"enemy_trail_guardian","requiredCount":1,"description":"守護者"}]}]}
            """;
        Assert.True(QuestCatalog.TryParse(json, out QuestCatalog catalog, out string error), error);
        return catalog;
    }
}
