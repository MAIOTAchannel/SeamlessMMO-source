using GatewayServer;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class LegacyValidatorTests
{
    [Fact]
    public void ShippedCatalogAndValidSnapshot_ProduceStableLocationScopedAssetIds()
    {
        LegacyValidator validator = TestData.CreateValidator();

        LegacyValidationResult first = validator.Validate("user-a", 7, LegacySnapshotDecoder.Decode(TestData.ValidJson));
        LegacyValidationResult second = validator.Validate("user-a", 7, LegacySnapshotDecoder.Decode(TestData.ValidJson));

        Assert.True(first.IsValid);
        Assert.Equal(2, first.Assets.Count);
        Assert.Equal(first.Assets.Select(static value => value.AssetId), second.Assets.Select(static value => value.AssetId));
        Assert.NotEqual(first.Assets[0].AssetId, first.Assets[1].AssetId);
    }

    [Fact]
    public void AmbiguousConcatenationsAndLocationChanges_CannotShareAnAssetId()
    {
        Guid a = DeterministicAssetId.Create("inventory", "u", 1, 2, "3\nx", 0);
        Guid b = DeterministicAssetId.Create("inventory", "u\n1", 2, 3, "x", 0);
        Guid equipment = DeterministicAssetId.Create("equipment", "u", 1, 2, "3\nx", 0);

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, equipment);
        Assert.Equal(a, DeterministicAssetId.Create("inventory", "u", 1, 2, "3\nx", 0));
        Assert.Equal(Guid.Parse("91b8b0e7-3cd8-55b3-9de6-4b974319a274"), DeterministicAssetId.Create("inventory", "user-a", 7, 0, "potion_small", 0));
    }

    [Fact]
    public void InvalidLegacyAssetsAndProgress_AreAllReportedWithoutNormalization()
    {
        const string invalid = """
        {
          "SchemaVersion":1,
          "Status":{"Level":0,"Experience":-1,"UnspentSkillPoints":-1,"CharacterClass":9},
          "Inventory":{"Slots":[{"SlotIndex":0,"ItemId":"potion_small","Count":0},{"SlotIndex":0,"ItemId":"missing","Count":1}],"Equipment":[{"Slot":1,"ItemId":"sword_basic"}],"Gold":-1,"IsInitialized":false},
          "Quests":{"Quests":[{"QuestId":"q_slime_hunt","Status":1,"ObjectiveCounts":[6,1]}],"ClaimedExperience":-1},
          "Skills":{"LearnedSkillIds":["missing","missing"],"Loadout":["missing","","","","","",""]},
          "Compendium":{"DiscoveredItemIds":["missing","missing"],"Kills":[{"EnemyId":"enemy01","Count":0},{"EnemyId":"enemy01","Count":2}]}
        }
        """;

        LegacyValidationResult result = TestData.CreateValidator().Validate("user", 1, LegacySnapshotDecoder.Decode(invalid));
        string[] codes = result.Issues.Select(static issue => issue.Code).ToArray();

        Assert.False(result.IsValid);
        Assert.Contains("InvalidLevel", codes);
        Assert.Contains("InvalidInventoryCount", codes);
        Assert.Contains("DuplicateInventorySlot", codes);
        Assert.Contains("EquipmentSlotMismatch", codes);
        Assert.Contains("QuestObjectiveCountMismatch", codes);
        Assert.Contains("UnknownLearnedSkill", codes);
        Assert.Contains("DuplicateLearnedSkill", codes);
        Assert.Contains("UnknownDiscoveredItem", codes);
        Assert.Contains("DuplicateEnemyKillCount", codes);
    }

    [Fact]
    public void OverMaxStack_IsDeterministicallySplitIntoLowestFreeSlots()
    {
        LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(TestData.ValidJson);
        LegacyInventoryV1 inventory = snapshot.Inventory! with
        {
            Slots =
            [
                new LegacyInventorySlotV1 { SlotIndex = 0, ItemId = "potion_small", Count = 25 },
                new LegacyInventorySlotV1 { SlotIndex = 3, ItemId = "slime_jelly", Count = 1 },
            ],
        };

        LegacyValidationResult result = TestData.CreateValidator().Validate("user-a", 7, snapshot with { Inventory = inventory });
        LegacyAssetIdentity[] potionAssets = result.Assets.Where(static asset => asset.ItemId == "potion_small").OrderBy(static asset => asset.Occurrence).ToArray();

        Assert.True(result.IsValid);
        Assert.Equal(new[] { 0, 1, 2 }, potionAssets.Select(static asset => asset.Slot));
        Assert.Equal(new[] { 10, 10, 5 }, potionAssets.Select(static asset => asset.Quantity));
        Assert.All(potionAssets, static asset => Assert.Equal(0, asset.SourceSlot));
        Assert.Equal(new[] { 0, 1, 2 }, potionAssets.Select(static asset => asset.Occurrence));
        Assert.Equal(DeterministicAssetId.Create("inventory", "user-a", 7, 0, "potion_small", 1), potionAssets[1].AssetId);
    }

    [Fact]
    public void OverflowingWalletAndUnsplittableStack_AreRejected()
    {
        LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(TestData.ValidJson);
        LegacyInventorySlotV1[] full = Enumerable.Range(0, 24)
            .Select(static slot => new LegacyInventorySlotV1 { SlotIndex = slot, ItemId = "potion_small", Count = slot == 0 ? 11 : 10 })
            .ToArray();

        LegacyValidationResult result = TestData.CreateValidator().Validate(
            "user-a",
            7,
            snapshot with
            {
                Status = snapshot.Status! with { Experience = 200 },
                Inventory = snapshot.Inventory! with { Gold = 1_000_000_001, Slots = full },
            });

        Assert.Contains(result.Issues, static issue => issue.Code == "InvalidExperience");
        Assert.Contains(result.Issues, static issue => issue.Code == "InvalidGold");
        Assert.Contains(result.Issues, static issue => issue.Code == "InventoryCapacityExceeded");
    }

    [Fact]
    public void QuestStatusMustAgreeWithObjectives()
    {
        LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(TestData.ValidJson);
        LegacyQuestStateV1 quests = snapshot.Quests! with
        {
            Quests =
            [
                new LegacyQuestProgressV1 { QuestId = "q_slime_hunt", Status = 0, ObjectiveCounts = [1] },
                new LegacyQuestProgressV1 { QuestId = "q_archer_hunt", Status = 1, ObjectiveCounts = [3] },
                new LegacyQuestProgressV1 { QuestId = "q_border_patrol", Status = 2, ObjectiveCounts = [1, 0] },
            ],
        };

        LegacyValidationResult result = TestData.CreateValidator().Validate("user-a", 7, snapshot with { Quests = quests });

        Assert.Contains(result.Issues, static issue => issue.Code == "AvailableQuestHasProgress");
        Assert.Contains(result.Issues, static issue => issue.Code == "ActiveQuestAlreadyFulfilled");
        Assert.Contains(result.Issues, static issue => issue.Code == "FinishedQuestNotFulfilled");
    }

    [Fact]
    public void ActiveQuestCountCannotExceedCatalogLimit()
    {
        const string catalogJson = """
        {"maxActiveQuests":1,"quests":[
          {"id":"q_a","objectives":[{"kind":"kill","targetId":"a","requiredCount":1}]},
          {"id":"q_b","objectives":[{"kind":"kill","targetId":"b","requiredCount":1}]}
        ]}
        """;
        Assert.True(QuestCatalog.TryParse(catalogJson, out QuestCatalog catalog, out string error), error);
        LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(TestData.ValidJson);
        LegacyQuestStateV1 quests = snapshot.Quests! with
        {
            Quests =
            [
                new LegacyQuestProgressV1 { QuestId = "q_a", Status = 1, ObjectiveCounts = [0] },
                new LegacyQuestProgressV1 { QuestId = "q_b", Status = 1, ObjectiveCounts = [0] },
            ],
        };

        LegacyValidationResult result = TestData.CreateValidator(questOverride: catalog).Validate("user-a", 7, snapshot with { Quests = quests });

        Assert.Contains(result.Issues, static issue => issue.Code == "TooManyActiveQuests");
    }

    [Fact]
    public void SkillRootsParentsAndUniqueLoadoutAreRequiredWhileShortLoadoutIsPadded()
    {
        LegacyPlayerProgressSnapshotV1 snapshot = LegacySnapshotDecoder.Decode(TestData.ValidJson);
        LegacyValidationResult missingRoot = TestData.CreateValidator().Validate(
            "user-a",
            7,
            snapshot with { Skills = snapshot.Skills! with { LearnedSkillIds = ["skill_power_strike"] } });
        LegacyValidationResult missingParentAndDuplicateLoadout = TestData.CreateValidator().Validate(
            "user-a",
            7,
            snapshot with
            {
                Skills = snapshot.Skills! with
                {
                    LearnedSkillIds = ["skill_power_strike", "skill_guard", "skill_heal", "skill_berserk"],
                    Loadout = ["skill_power_strike", "skill_power_strike"],
                },
            });

        Assert.Contains(missingRoot.Issues, static issue => issue.Code == "MissingRootSkill");
        Assert.Contains(missingParentAndDuplicateLoadout.Issues, static issue => issue.Code == "MissingParentSkill");
        Assert.Contains(missingParentAndDuplicateLoadout.Issues, static issue => issue.Code == "DuplicateLoadoutSkill");
        LegacyTransformation padding = Assert.Single(missingParentAndDuplicateLoadout.Transformations);
        Assert.Equal(("PadSkillLoadout", 2, 6), (padding.Code, padding.From, padding.To));
    }
}
