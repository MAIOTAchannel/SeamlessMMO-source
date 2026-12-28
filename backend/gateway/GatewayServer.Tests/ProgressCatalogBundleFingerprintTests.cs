using System.Text.Json.Nodes;
using GatewayServer;
using Xunit;

namespace GatewayServer.Tests;

public sealed class ProgressCatalogBundleFingerprintTests
{
    public static IEnumerable<object[]> SemanticDrifts => new[]
    {
        "quest.maxActiveQuests","quest.id","quest.title","quest.summary","quest.rewardExperience","quest.objectiveCount","quest.objectiveOrder","quest.objectiveKind","quest.objectiveTarget","quest.objectiveRequired","quest.objectiveDescription",
        "skill.count","skill.id","skill.name","skill.description","skill.requiredLevel","skill.pointCost","skill.parentSkillId","skill.treeRow","skill.treeColumn","skill.cooldownSeconds","skill.effectKind","skill.powerMultiplier","skill.durationSeconds","skill.range","skill.halfAngleDeg","skill.valuePercent","skill.distance"
    }.Select(value => new object[] { value });
    [Fact]
    public void IsDeterministicAcrossDefinitionOrderAndChangesForEveryCatalog()
    {
        (ItemCatalog items, QuestCatalog quests, SkillCatalog skills) baseline = Parse();
        string fingerprint = ProgressCatalogBundleFingerprint.Create(baseline.items, baseline.quests, baseline.skills);
        (ItemCatalog reorderedItems, QuestCatalog reorderedQuests, SkillCatalog reorderedSkills) = Parse(reverse: true);
        Assert.Equal(fingerprint, ProgressCatalogBundleFingerprint.Create(reorderedItems, reorderedQuests, reorderedSkills));

        Assert.NotEqual(fingerprint, Bundle(questChange: "Changed summary"));
        Assert.NotEqual(fingerprint, Bundle(skillChange: 2d));
        Assert.NotEqual(fingerprint, Bundle(itemChange: 2));
    }

    [Theory]
    [MemberData(nameof(SemanticDrifts))]
    public void EveryQuestAndSkillSemanticFieldChangesTheBundle(string field)
    {
        string baseline = BundleDrift(null);
        Assert.NotEqual(baseline, BundleDrift(field));
    }

    private static string Bundle(string? questChange = null, double? skillChange = null, int? itemChange = null)
    {
        (ItemCatalog items, QuestCatalog quests, SkillCatalog skills) = Parse(questChange, skillChange, itemChange);
        return ProgressCatalogBundleFingerprint.Create(items, quests, skills);
    }

    private static string BundleDrift(string? field)
    {
        JsonObject itemsJson = JsonNode.Parse("""{"catalogVersion":1,"startingGold":0,"startingItems":[],"items":[{"id":"potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":1,"sellPrice":1}],"recipes":[]}""")!.AsObject();
        JsonObject questsJson = JsonNode.Parse("""{"maxActiveQuests":2,"quests":[{"id":"b","title":"B","summary":"B","objectives":[{"kind":"Kill","targetId":"wolf","requiredCount":1,"description":"kill"},{"kind":"VisitZone","targetId":"town","requiredCount":1,"description":"visit"}],"rewardExperience":1},{"id":"a","title":"A","summary":"A","objectives":[{"kind":"VisitZone","targetId":"gate","requiredCount":1,"description":"gate"}],"rewardExperience":2}]}""")!.AsObject();
        JsonObject skillsJson = JsonNode.Parse("""{"skills":[{"id":"b","name":"B","description":"B","requiredLevel":1,"pointCost":0,"parentSkillId":"a","treeRow":1,"treeColumn":1,"cooldownSeconds":1,"effectKind":"Heal","powerMultiplier":0,"durationSeconds":0,"range":0,"halfAngleDeg":0,"valuePercent":1,"distance":0},{"id":"a","name":"A","description":"A","requiredLevel":1,"pointCost":0,"treeRow":0,"treeColumn":0,"cooldownSeconds":1,"effectKind":"Heal","valuePercent":1}]}""")!.AsObject();
        JsonObject quest = questsJson["quests"]![0]!.AsObject(); JsonObject objective = quest["objectives"]![0]!.AsObject(); JsonObject skill = skillsJson["skills"]![0]!.AsObject();
        switch (field)
        {
            case null: break;
            case "quest.maxActiveQuests": questsJson["maxActiveQuests"] = 3; break; case "quest.id": quest["id"] = "c"; break; case "quest.title": quest["title"] = "C"; break; case "quest.summary": quest["summary"] = "C"; break; case "quest.rewardExperience": quest["rewardExperience"] = 3; break;
            case "quest.objectiveCount": quest["objectives"]!.AsArray().Add(objective.DeepClone()); break; case "quest.objectiveOrder": Reverse(quest, "objectives"); break; case "quest.objectiveKind": objective["kind"] = "VisitZone"; objective["requiredCount"] = 1; break; case "quest.objectiveTarget": objective["targetId"] = "bear"; break; case "quest.objectiveRequired": objective["requiredCount"] = 2; break; case "quest.objectiveDescription": objective["description"] = "C"; break;
            case "skill.count": JsonObject extra = skill.DeepClone().AsObject(); extra["id"] = "c"; skillsJson["skills"]!.AsArray().Add(extra); break; case "skill.id": skill["id"] = "c"; break; case "skill.name": skill["name"] = "C"; break; case "skill.description": skill["description"] = "C"; break; case "skill.requiredLevel": skill["requiredLevel"] = 2; break; case "skill.pointCost": skill["pointCost"] = 1; break; case "skill.parentSkillId": skill["parentSkillId"] = ""; break; case "skill.treeRow": skill["treeRow"] = 2; break; case "skill.treeColumn": skill["treeColumn"] = 2; break; case "skill.cooldownSeconds": skill["cooldownSeconds"] = 2; break; case "skill.effectKind": skill["effectKind"] = "Purify"; break; case "skill.powerMultiplier": skill["powerMultiplier"] = 1; break; case "skill.durationSeconds": skill["durationSeconds"] = 1; break; case "skill.range": skill["range"] = 1; break; case "skill.halfAngleDeg": skill["halfAngleDeg"] = 1; break; case "skill.valuePercent": skill["valuePercent"] = 2; break; case "skill.distance": skill["distance"] = 1; break; default: throw new ArgumentOutOfRangeException(nameof(field));
        }
        Assert.True(ItemCatalog.TryParse(itemsJson.ToJsonString(), out ItemCatalog items, out string ie), ie); Assert.True(QuestCatalog.TryParse(questsJson.ToJsonString(), out QuestCatalog quests, out string qe), qe); Assert.True(SkillCatalog.TryParse(skillsJson.ToJsonString(), out SkillCatalog skills, out string se), se);
        return ProgressCatalogBundleFingerprint.Create(items, quests, skills);
    }

    private static (ItemCatalog items, QuestCatalog quests, SkillCatalog skills) Parse(string? questChange = null, double? skillChange = null, int? itemChange = null, bool reverse = false)
    {
        JsonObject itemsJson = JsonNode.Parse("""{"catalogVersion":1,"startingGold":0,"startingItems":[],"items":[{"id":"potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":1,"sellPrice":1}],"recipes":[]}""")!.AsObject();
        if (itemChange.HasValue) itemsJson["items"]![0]!["definitionVersion"] = itemChange.Value;
        JsonObject questsJson = JsonNode.Parse("""{"maxActiveQuests":2,"quests":[{"id":"b","title":"B","summary":"B","objectives":[{"kind":"Kill","targetId":"wolf","requiredCount":1,"description":"kill"}],"rewardExperience":1},{"id":"a","title":"A","summary":"A","objectives":[{"kind":"VisitZone","targetId":"town","requiredCount":1,"description":"visit"}],"rewardExperience":2}]}""")!.AsObject();
        if (questChange is not null) questsJson["quests"]![0]!["summary"] = questChange;
        JsonObject skillsJson = JsonNode.Parse("""{"skills":[{"id":"b","name":"B","description":"B","requiredLevel":1,"pointCost":0,"effectKind":"Heal","valuePercent":1},{"id":"a","name":"A","description":"A","requiredLevel":1,"pointCost":0,"effectKind":"Heal","valuePercent":1}]}""")!.AsObject();
        if (skillChange.HasValue) skillsJson["skills"]![0]!["valuePercent"] = skillChange.Value;
        if (reverse) { Reverse(itemsJson, "items"); Reverse(questsJson, "quests"); Reverse(skillsJson, "skills"); }
        Assert.True(ItemCatalog.TryParse(itemsJson.ToJsonString(), out ItemCatalog items, out string itemError), itemError);
        Assert.True(QuestCatalog.TryParse(questsJson.ToJsonString(), out QuestCatalog quests, out string questError), questError);
        Assert.True(SkillCatalog.TryParse(skillsJson.ToJsonString(), out SkillCatalog skills, out string skillError), skillError);
        return (items, quests, skills);
    }

    private static void Reverse(JsonObject json, string property) =>
        json[property] = new JsonArray(json[property]!.AsArray().Reverse().Select(value => value!.DeepClone()).ToArray());
}
