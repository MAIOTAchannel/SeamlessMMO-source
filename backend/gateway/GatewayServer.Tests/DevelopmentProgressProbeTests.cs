using Seamless.Progression;
using GatewayServer;

namespace GatewayServerTests;

public sealed class DevelopmentProgressProbeTests
{
    [Fact]
    public void RemoteSnapshot_ProjectsEveryClientSlotAndCatalogQuestInCanonicalOrder()
    {
        QuestCatalog catalog = Catalog();
        var snapshot = new PlayerSnapshot
        {
            Inventory =
            [
                new ProgressInventoryStack { Slot = 23, ItemId = "tail", Quantity = 4 },
                new ProgressInventoryStack { Slot = 0, ItemId = "potion", Quantity = 2 },
            ],
            Quests =
            [
                new ProgressQuestSnapshot { QuestId = "q_b", Status = (int)QuestStatus.Active, ObjectiveCounts = [3] },
            ],
        };

        Assert.True(DevelopmentProgressProbe.TryBuildRemote(snapshot, catalog, out DevelopmentProgressProbePacket probe));
        string emptySlots = string.Join("|", Enumerable.Range(1, 22).Select(slot => $"{slot}::0"));
        Assert.Equal($"0:potion:2|{emptySlots}|23:tail:4", probe.InventoryDigest);
        Assert.Equal("q_a:0:0:2|q_b:1:3:3", probe.QuestDigest);
        Assert.True(probe.HasNonEmptyInventory);
        Assert.True(probe.HasQuestProgress);
    }

    [Fact]
    public void RemoteSnapshot_FailsClosedWithoutSnapshotOrAValidCatalogProjection()
    {
        QuestCatalog catalog = Catalog();

        Assert.False(DevelopmentProgressProbe.TryBuildRemote(null, catalog, out _));
        Assert.False(DevelopmentProgressProbe.TryBuildRemote(new PlayerSnapshot { Inventory = [null!] }, catalog, out _));
        Assert.False(DevelopmentProgressProbe.TryBuildRemote(new PlayerSnapshot
        {
            Inventory =
            [
                new ProgressInventoryStack { Slot = 0, ItemId = "potion", Quantity = 1 },
                new ProgressInventoryStack { Slot = 0, ItemId = "potion", Quantity = 1 },
            ],
        }, catalog, out _));
        Assert.False(DevelopmentProgressProbe.TryBuildRemote(new PlayerSnapshot
        {
            Quests = [new ProgressQuestSnapshot { QuestId = "unknown", Status = (int)QuestStatus.Active, ObjectiveCounts = [] }],
        }, catalog, out _));
    }

    private static QuestCatalog Catalog()
    {
        const string json = """
        {
          "maxActiveQuests": 2,
          "quests": [
            {
              "id": "q_b",
              "title": "B",
              "summary": "B",
              "rewardExperience": 1,
              "objectives": [
                { "kind": "Kill", "targetId": "enemy_b", "requiredCount": 3, "description": "B1" },
                { "kind": "VisitZone", "targetId": "zone_b", "requiredCount": 1, "description": "B2" }
              ]
            },
            {
              "id": "q_a",
              "title": "A",
              "summary": "A",
              "rewardExperience": 1,
              "objectives": [
                { "kind": "Kill", "targetId": "enemy_a", "requiredCount": 2, "description": "A1" }
              ]
            }
          ]
        }
        """;
        Assert.True(QuestCatalog.TryParse(json, out QuestCatalog catalog, out string error), error);
        return catalog;
    }
}
