using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GatewayServer;
using Seamless.Gameplay;
using Seamless.Progress;

static class CatalogVectors
{
    internal static object Cases()
    {
        var cases = new List<(string Kind, string Json)> {
            ("Quest", """{"quests":[null]}"""),
            ("Quest", """{"quests":[],"maxActiveQuests":"2"}"""),
            ("Quest", """{"quests":[{"id":13,"objectives":[]}]}"""),
            ("Item", """{"items":[{"id":"x","category":"material","maxStack":"2"}]}"""),
            ("Skill", """{"skills":[{"id":"x","effectKind":"None","requiredLevel":true}]}"""),
            ("Skill", """{"skills":[{"id":"x","effectKind":"Dash","distance":1,}"""),
            ("Quest", """{"quests":[{"id":"q","objectives":[null]}]}"""),
            ("Quest", """{"quests":[{"id":"q","objectives":[{"kind":"99","targetId":"enemy","requiredCount":1}]}]}"""),
            ("Quest", """{"quests":[{"id":"q","objectives":[{"kind":"-1","targetId":"enemy","requiredCount":1}]}]}"""),
            ("Quest", """{"quests":[{"id":"q","rewardExperience":-1,"objectives":[{"kind":"kill","targetId":"enemy","requiredCount":1}]}]}"""),
            ("Quest", """{"quests":[{"id":"q","requesterNodeId":"missing","objectives":[{"kind":"VisitZone","targetId":"zone"}]}]}"""),
            ("Quest", """{"quests":[{"id":"q","prerequisiteQuestId":"q","objectives":[{"kind":"VisitZone","targetId":"zone"}]}]}"""),
            ("Quest", """{"quests":[{"id":"🌿","objectives":[{"kind":"VisitZone","targetId":"zone"}]}]}"""),
            ("Item", """{"items":[{"id":"armor_trail","category":"equipment","equipSlot":"head","maxStack":1}]}"""),
            ("Item", """{"items":[{"id":"armor_trail","category":"equipment","equipSlot":"body","maxStack":1}]}"""),
            ("Item", """{"items":[{"id":"x","category":"material","equipSlot":"head","maxStack":1}]}"""),
            ("Item", """{"items":[{"id":"x","category":"material","maxStack":0}]}"""),
            ("Item", """{"items":[{"id":"x","category":"999","maxStack":1}]}"""),
            ("Item", """{"items":[{"id":"x","category":"material","maxStack":1}],"startingItems":[{"itemId":"missing","count":1}]}"""),
            ("Item", """{"items":[{"id":"🌿","category":"material","maxStack":1}],"startingItems":[{"itemId":"🌿","count":2}]}"""),
            ("Skill", """{"skills":[{"id":"x","requiredLevel":1,"effectKind":"None"}]}"""),
            ("Skill", """{"skills":[{"id":"x","requiredLevel":1,"effectKind":"Dash","distance":50,"cooldownSeconds":3600}]}"""),
            ("Skill", """{"skills":[{"id":"x","requiredLevel":1,"effectKind":"Dash","distance":51}]}"""),
            ("Skill", """{"skills":[{"id":"x","requiredLevel":1,"effectKind":"Dash","distance":1,"cooldownSeconds":3601}]}"""),
            ("Skill", """{"skills":[{"id":"x","requiredLevel":0,"effectKind":"Dash","distance":1}]}"""),
            ("Skill", """{"skills":[{"id":"x","requiredLevel":1,"effectKind":"Dash","distance":1,"parentSkillId":"missing"}]}"""),
            ("Skill", """{"skills":[{"id":"🌿","requiredLevel":1,"effectKind":"10","distance":1}]}"""),
        };
        foreach (var (kind, reward) in new[] { ("kill", 0), ("KILL", 1), ("0", int.MaxValue) })
            cases.Add(("Quest", $$"""
                { "quests": [{"id":"q","rewardExperience":{{reward}},"objectives":[{"kind":"{{kind}}","targetId":"enemy","requiredCount":1}]}] }
                """));

        string canonical = """
            {"catalogVersion":1,"startingGold":5,"startingItems":[{"itemId":"x","count":1}],
             "items":[{"id":"x","category":"equipment","equipSlot":"head","definitionVersion":1,"tradable":true,"maxStack":1,"buyPrice":1,"sellPrice":1}]}
            """;
        cases.Add(("ProgressItem", canonical));
        foreach (var (property, alias) in new[] { ("catalogVersion", "CatalogVersion"), ("catalogVersion", "catalogVersion"),
            ("maxStack", "MaxStack"), ("maxStack", "maxStack"), ("count", "Count") })
        {
            string duplicate = new Regex($"\"{property}\":\\d+").Replace(canonical,
                match => match.Value + ",\"" + alias + "\":99", 1);
            cases.Add(("ProgressItem", duplicate));
        }
        foreach (var change in new[] {
            ("\"startingGold\":5", "\"startingGold\":1000000001"), ("\"startingGold\":5", "\"startingGold\":-1"),
            ("\"count\":1", "\"count\":2"), ("\"count\":1", "\"count\":-1"),
            ("\"equipSlot\":\"head\"", "\"equipSlot\":\"999\""), ("\"category\":\"equipment\"", "\"category\":\"999\""),
            ("\"buyPrice\":1", "\"buyPrice\":-1"), ("\"sellPrice\":1", "\"sellPrice\":-1"),
            ("\"definitionVersion\":1,", ""), ("\"tradable\":true,", "") })
            cases.Add(("ProgressItem", canonical.Replace(change.Item1, change.Item2, StringComparison.Ordinal)));

        return cases.Select(c => {
            string error = "";
            bool valid = c.Kind switch {
                "Item" => ItemCatalog.TryParse(c.Json, out _, out error),
                "Quest" => QuestCatalog.TryParse(c.Json, out _, out error),
                "Skill" => SkillCatalog.TryParse(c.Json, out _, out error),
                "ProgressItem" => TryProgressItem(c.Json, out error),
                _ => throw new InvalidOperationException()
            };
            return new { c.Kind, c.Json, Valid = valid, Error = error };
        });
    }

    private static bool TryProgressItem(string json, out string error) {
        try { _ = ProgressItemCatalog.Parse(json); error = ""; return true; }
        catch (Exception e) { error = e.GetType().Name; return false; }
    }

    internal static object Starter() {
        var zones = new List<object>();
        foreach (double x in new[] { -551, -550, -255, -10, 550, 551 })
        foreach (double z in new[] { -601, -600, -100, 650, 651 })
            zones.Add(new { X = x, Z = z, Name = StarterTownGameplayCatalog.TryResolveZone(x, z, out var zone) ? zone.Name : null });
        var flags = new string?[] { null, "", "true", "True", "TRUE", " true", "1", "false" }
            .Select(text => new { Text = text, Enabled = StarterTownGameplayCatalog.IsEnabled(_ => text) });
        return new { Zones = zones, Flags = flags };
    }

    internal static object Rewards() => RewardCatalog.Load("backend/gateway/ProgressServer/reward-catalog.json").Definitions;
}
