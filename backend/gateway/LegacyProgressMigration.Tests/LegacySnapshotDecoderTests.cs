using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class LegacySnapshotDecoderTests
{
    [Fact]
    public void SchemaV1Payload_ReproducesEveryLegacyField()
    {
        const string json = """
        {
          "SchemaVersion":1,
          "Status":{"Level":7,"Experience":41,"UnspentSkillPoints":2,"CharacterClass":3},
          "Inventory":{"Slots":[{"SlotIndex":4,"ItemId":"potion_small","Count":2}],"Equipment":[{"Slot":0,"ItemId":"sword_basic"}],"Gold":123,"IsInitialized":true},
          "Quests":{"Quests":[{"QuestId":"q_slime_hunt","Status":1,"ObjectiveCounts":[3]}],"ClaimedExperience":100},
          "Skills":{"LearnedSkillIds":["power_strike"],"Loadout":["power_strike","","","","",""]},
          "Compendium":{"DiscoveredItemIds":["potion_small"],"Kills":[{"EnemyId":"enemy01","Count":3}]}
        }
        """;

        LegacyPlayerProgressSnapshotV1 value = LegacySnapshotDecoder.Decode(json);

        Assert.Equal(7, value.Status!.Level);
        Assert.Equal(41, value.Status.Experience);
        Assert.Equal(2, value.Status.UnspentSkillPoints);
        Assert.Equal(3, value.Status.CharacterClass);
        Assert.Equal(123, value.Inventory!.Gold);
        Assert.True(value.Inventory.IsInitialized);
        LegacyInventorySlotV1 inventorySlot = Assert.IsType<LegacyInventorySlotV1>(Assert.Single(value.Inventory.Slots!));
        LegacyEquipmentSlotV1 equipmentSlot = Assert.IsType<LegacyEquipmentSlotV1>(Assert.Single(value.Inventory.Equipment!));
        Assert.Equal((4, "potion_small", 2), (inventorySlot.SlotIndex, inventorySlot.ItemId, inventorySlot.Count));
        Assert.Equal((0, "sword_basic"), (equipmentSlot.Slot, equipmentSlot.ItemId));
        Assert.Equal(100, value.Quests!.ClaimedExperience);
        LegacyQuestProgressV1 quest = Assert.IsType<LegacyQuestProgressV1>(Assert.Single(value.Quests.Quests!));
        Assert.Equal("q_slime_hunt", quest.QuestId);
        Assert.Equal("power_strike", value.Skills!.LearnedSkillIds![0]);
        Assert.Equal("potion_small", value.Compendium!.DiscoveredItemIds![0]);
        LegacyEnemyKillCountV1 kill = Assert.IsType<LegacyEnemyKillCountV1>(Assert.Single(value.Compendium.Kills!));
        Assert.Equal(("enemy01", 3), (kill.EnemyId, kill.Count));
    }

    [Fact]
    public void MissingSchemaVersion_UsesLegacyVersionOneDefault()
    {
        Assert.Equal(1, LegacySnapshotDecoder.Decode("{}").SchemaVersion);
    }

    [Fact]
    public void NewerSchemaAndDuplicateJsonProperty_AreRejected()
    {
        Assert.Equal("UnsupportedLegacySchema", Assert.Throws<LegacyMigrationException>(() => LegacySnapshotDecoder.Decode("{\"SchemaVersion\":2}")).Code);
        Assert.Equal("LegacyPayloadDuplicateProperty", Assert.Throws<LegacyMigrationException>(() => LegacySnapshotDecoder.Decode("{\"SchemaVersion\":1,\"SchemaVersion\":1}")).Code);
    }

    [Fact]
    public void UnknownRootAndNestedProperties_AreRejectedInsteadOfSilentlyDefaulted()
    {
        Assert.Equal("LegacyPayloadInvalidJson", Assert.Throws<LegacyMigrationException>(() => LegacySnapshotDecoder.Decode("{\"SchemaVersion\":1,\"Inventroy\":{}}")).Code);
        Assert.Equal("LegacyPayloadInvalidJson", Assert.Throws<LegacyMigrationException>(() => LegacySnapshotDecoder.Decode("{\"Inventory\":{\"Count\":3}}")).Code);
    }
}
