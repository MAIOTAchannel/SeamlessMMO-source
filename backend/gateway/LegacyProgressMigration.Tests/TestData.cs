using System.Text;
using GatewayServer;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

internal static class TestData
{
    internal const string ValidJson = """
    {
      "SchemaVersion":1,
      "Status":{"Level":2,"Experience":50,"UnspentSkillPoints":1,"CharacterClass":1},
      "Inventory":{"Slots":[{"SlotIndex":0,"ItemId":"potion_small","Count":3}],"Equipment":[{"Slot":0,"ItemId":"sword_basic"}],"Gold":100,"IsInitialized":true},
      "Quests":{"Quests":[{"QuestId":"q_slime_hunt","Status":1,"ObjectiveCounts":[2]}],"ClaimedExperience":0},
      "Skills":{"LearnedSkillIds":["skill_power_strike","skill_guard","skill_heal"],"Loadout":["skill_power_strike","","","","",""]},
      "Compendium":{"DiscoveredItemIds":["potion_small"],"Kills":[{"EnemyId":"enemy01","Count":2}]}
    }
    """;

    internal static LegacyValidator CreateValidator(QuestCatalog? questOverride = null, SkillCatalog? skillOverride = null)
    {
        Assert.True(ItemCatalog.TryLoad(Path.Combine(AppContext.BaseDirectory, "items.json"), out ItemCatalog items, out string itemError), itemError);
        Assert.True(QuestCatalog.TryLoad(Path.Combine(AppContext.BaseDirectory, "quests.json"), out QuestCatalog quests, out string questError), questError);
        Assert.True(SkillCatalog.TryLoad(Path.Combine(AppContext.BaseDirectory, "skills.json"), out SkillCatalog skills, out string skillError), skillError);
        return new LegacyValidator(items, questOverride ?? quests, skillOverride ?? skills);
    }

    internal static LegacyCatalogIdentity CreateCatalogIdentity()
        => CreateValidationContext().Identity;

    internal static LegacyValidationContext CreateValidationContext()
        => LegacyCatalogLoader.Load(
            Path.Combine(AppContext.BaseDirectory, "items.json"),
            Path.Combine(AppContext.BaseDirectory, "quests.json"),
            Path.Combine(AppContext.BaseDirectory, "skills.json"));

    internal static LegacyStoredRecord Record(string userId, long revision = 1, string? payload = null)
    {
        string json = payload ?? ValidJson;
        return new LegacyStoredRecord(userId, revision, json, Encoding.UTF8.GetByteCount(json));
    }
}
