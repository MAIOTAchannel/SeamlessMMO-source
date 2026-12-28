using GatewayServer;

namespace GatewayServerTests;

public class QuestCatalogValidationTests
{
    [Theory]
    [InlineData("{\"quests\":[null]}", "null のクエスト")]
    [InlineData("{\"quests\":[{\"id\":\"q\",\"objectives\":[null]}]}", "null の目的")]
    [InlineData("{\"quests\":[{\"id\":\"q\",\"objectives\":[{\"kind\":\"99\",\"targetId\":\"enemy\",\"requiredCount\":1}]}]}", "未知の目的種別")]
    [InlineData("{\"quests\":[{\"id\":\"q\",\"objectives\":[{\"kind\":\"-1\",\"targetId\":\"enemy\",\"requiredCount\":1}]}]}", "未知の目的種別")]
    [InlineData("{\"quests\":[{\"id\":\"q\",\"rewardExperience\":-1,\"objectives\":[{\"kind\":\"kill\",\"targetId\":\"enemy\",\"requiredCount\":1}]}]}", "rewardExperience が 0 未満")]
    public void MalformedCatalog_ReturnsErrorAndEmptyCatalog(string json, string expectedError)
    {
        Assert.False(QuestCatalog.TryParse(json, out QuestCatalog catalog, out string error));
        Assert.Same(QuestCatalog.Empty, catalog);
        Assert.Contains(expectedError, error);
    }

    [Theory]
    [InlineData("kill", 0)]
    [InlineData("KILL", 1)]
    [InlineData("0", int.MaxValue)]
    public void ValidLegacyDefinitions_PreserveKindAndReward(string kind, int reward)
    {
        string json = $$"""
            { "quests": [{ "id": "q", "rewardExperience": {{reward}},
              "objectives": [{ "kind": "{{kind}}", "targetId": "enemy", "requiredCount": 1 }] }] }
            """;
        Assert.True(QuestCatalog.TryParse(json, out QuestCatalog catalog, out string error), error);
        QuestDefinition quest = Assert.Single(catalog.Quests);
        Assert.Equal(reward, quest.RewardExperience);
        Assert.Equal(QuestObjectiveKind.Kill, Assert.Single(quest.Objectives).Kind);
    }
}
