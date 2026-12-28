using GatewayServer;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class PlayerProgressAggregateTests
{
    [Fact]
    public void NormalOperationsUseLongNativeStateAndPreserveSemantics()
    {
        PlayerProgressAggregate aggregate = Create();
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("SetCharacterClass", characterClass: 1)).Outcome);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("AcceptQuest", questId: "q_kill")).Outcome);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("AbandonQuest", questId: "q_kill")).Outcome);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("AcceptQuest", questId: "q_kill")).Outcome);
        Assert.Equal("Ok", aggregate.ApplyEnemyKilled("slime", 100, null).Outcome);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("ClaimQuestReward", questId: "q_kill")).Outcome);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("UnlockSkill", skillId: "advanced")).Outcome);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("AssignSkillLoadout", skillId: "advanced", loadoutSlot: 2)).Outcome);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("AssignSkillLoadout", skillId: "advanced", loadoutSlot: 4)).Outcome);
        CanonicalProgressState state = aggregate.Export();
        Assert.Equal(2, state.Status.Level); Assert.Equal(25L, state.Status.ExperienceWithinLevel); Assert.Equal(25L, state.ClaimedExperience);
        Assert.Equal((int)QuestStatus.Claimed, state.Quests["q_kill"].Status); Assert.Contains("advanced", state.LearnedSkills); Assert.Equal(string.Empty, state.SkillLoadout[2]); Assert.Equal("advanced", state.SkillLoadout[4]);
    }

    [Fact]
    public void LongNativeCountsArePreservedAndSchemaBoundRejectsWithoutMutation()
    {
        CanonicalProgressState source = State(); source.EnemyKills.Add("slime", CanonicalProgressState.MaxEnemyKillCount); source.Quests.Add("q_kill", new("q_kill", (int)QuestStatus.Active, [0L]));
        Assert.True(PlayerProgressAggregate.TryCreate(Quests(), Skills(), Items(), source, out PlayerProgressAggregate? aggregate));
        CanonicalProgressState before = aggregate!.Export();
        Assert.Equal("LimitReached", aggregate.ApplyEnemyKilled("slime", 1, null).Outcome);
        Assert.Equal(CanonicalProgressState.MaxEnemyKillCount, aggregate.Export().EnemyKills["slime"]);
        Assert.Equal(before.Status, aggregate.Export().Status);
    }

    [Fact]
    public void OverflowAndInvalidStateDoNotMutate()
    {
        CanonicalProgressState state = State(experience: 99); PlayerProgressAggregate aggregate = Create(state); CanonicalProgressState before = aggregate.Export();
        Assert.Equal("LimitReached", aggregate.ApplyEnemyKilled("slime", long.MaxValue, null).Outcome);
        Assert.Equal(before.Status, aggregate.Export().Status); Assert.Empty(aggregate.Export().EnemyKills);
        Assert.Equal("UnknownSkill", aggregate.ApplyNormal(Command("UnlockSkill", skillId: "missing")).Outcome);
        Assert.Equal(before.LearnedSkills, aggregate.Export().LearnedSkills);
    }

    [Fact]
    public void ZoneAndKillEventsUseNativeQuestAndCompendiumState()
    {
        PlayerProgressAggregate aggregate = Create(); Assert.Equal("Ok", aggregate.ApplyNormal(Command("AcceptQuest", questId: "q_visit")).Outcome);
        Assert.Equal("NoChange", aggregate.ApplyZoneVisited("other-zone").Outcome);
        Assert.Equal(new[] { "Quest" }, aggregate.ApplyZoneVisited("forest").ChangedDomains);
        Assert.Equal((int)QuestStatus.Completed, aggregate.Export().Quests["q_visit"].Status);
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("AcceptQuest", questId: "q_kill")).Outcome);
        Assert.Equal(new[] { "Compendium", "Quest", "Status" }, aggregate.ApplyEnemyKilled("slime", 50, Item("slime_gem")).ChangedDomains);
        Assert.Equal(1L, aggregate.Export().EnemyKills["slime"]); Assert.Contains(aggregate.Export().DiscoveredItems, item => item.ItemId == "slime_gem");
    }

    [Fact]
    public void MalformedNativeCanonicalStateIsRejectedAndFailedOperationsLeaveEveryDomainUntouched()
    {
        CanonicalProgressState invalidStatus = State(); invalidStatus.Quests.Add("q_kill", new("q_kill", 99, [0L])); AssertCannotCreate(invalidStatus);
        CanonicalProgressState invalidCount = State(); invalidCount.Quests.Add("q_kill", new("q_kill", (int)QuestStatus.Active, [2L])); AssertCannotCreate(invalidCount);
        CanonicalProgressState invalidShape = State(); invalidShape.Quests.Add("q_kill", new("q_kill", (int)QuestStatus.Active, [])); AssertCannotCreate(invalidShape);
        CanonicalProgressState unknownSkill = State(); unknownSkill.LearnedSkills.Add("missing"); AssertCannotCreate(unknownSkill);
        CanonicalProgressState missingRoot = State(); missingRoot.LearnedSkills.Clear(); AssertCannotCreate(missingRoot);
        CanonicalProgressState duplicateLoadout = State(); duplicateLoadout.SkillLoadout[0] = "root"; duplicateLoadout.SkillLoadout[1] = "root"; AssertCannotCreate(duplicateLoadout);
        CanonicalProgressState unknownDiscovery = State(); unknownDiscovery.DiscoveredItems.Add(new("missing", 1)); AssertCannotCreate(unknownDiscovery);
        CanonicalProgressState mismatchedDiscovery = State(); mismatchedDiscovery.DiscoveredItems.Add(new("slime_gem", 2)); AssertCannotCreate(mismatchedDiscovery);

        PlayerProgressAggregate aggregate = Create();
        Assert.Equal("Ok", aggregate.ApplyNormal(Command("AcceptQuest", questId: "q_kill")).Outcome);
        CanonicalProgressState before = aggregate.Export();
        Assert.Equal("InvalidState", aggregate.ApplyEnemyKilled("slime", 1, Item("missing")).Outcome);
        AssertStateEqual(before, aggregate.Export());
        Assert.Equal("UnknownSkill", aggregate.ApplyNormal(Command("UnlockSkill", skillId: "missing")).Outcome);
        AssertStateEqual(before, aggregate.Export());
    }

    private static PlayerProgressAggregate Create(CanonicalProgressState? state = null)
    { Assert.True(PlayerProgressAggregate.TryCreate(Quests(), Skills(), Items(), state ?? State(), out PlayerProgressAggregate? aggregate)); return aggregate!; }
    private static void AssertCannotCreate(CanonicalProgressState state) => Assert.False(PlayerProgressAggregate.TryCreate(Quests(), Skills(), Items(), state, out _));
    private static void AssertStateEqual(CanonicalProgressState expected, CanonicalProgressState actual)
    {
        Assert.Equal(expected.Gold, actual.Gold); Assert.Equal(expected.Status, actual.Status); Assert.Equal(expected.ClaimedExperience, actual.ClaimedExperience);
        Assert.Equal(expected.Inventory, actual.Inventory); Assert.Equal(expected.Equipment.OrderBy(pair => pair.Key), actual.Equipment.OrderBy(pair => pair.Key));
        Assert.Equal(expected.Quests.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}|{pair.Value.Status}|{string.Join(',', pair.Value.ObjectiveCounts)}"), actual.Quests.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}|{pair.Value.Status}|{string.Join(',', pair.Value.ObjectiveCounts)}")); Assert.Equal(expected.LearnedSkills.OrderBy(id => id), actual.LearnedSkills.OrderBy(id => id)); Assert.Equal(expected.SkillLoadout, actual.SkillLoadout);
        Assert.Equal(expected.EnemyKills.OrderBy(pair => pair.Key), actual.EnemyKills.OrderBy(pair => pair.Key)); Assert.Equal(expected.DiscoveredItems, actual.DiscoveredItems);
    }
    private static CanonicalProgressState State(int level=1,long experience=0) { CanonicalProgressState state=new(){Status=new CanonicalStatus{Level=level,ExperienceWithinLevel=experience}};state.LearnedSkills.Add("root");return state; }
    private static NormalProgressCommand Command(string operation,string questId="",string skillId="",int loadoutSlot=-1,int characterClass=-1) => new(){Operation=operation,QuestId=questId,SkillId=skillId,LoadoutSlot=loadoutSlot,CharacterClass=characterClass};
    private static QuestCatalog Quests(){const string json="""{"maxActiveQuests":2,"quests":[{"id":"q_kill","title":"Kill","summary":"Kill","rewardExperience":25,"objectives":[{"kind":"kill","targetId":"slime","requiredCount":1,"description":"Kill"}]},{"id":"q_visit","title":"Visit","summary":"Visit","rewardExperience":1,"objectives":[{"kind":"visitZone","targetId":"forest","requiredCount":1,"description":"Visit"}]}]}""";Assert.True(QuestCatalog.TryParse(json,out QuestCatalog catalog,out string error),error);return catalog;}
    private static SkillCatalog Skills(){const string json="""{"skills":[{"id":"root","name":"Root","description":"Root","requiredLevel":1,"pointCost":0,"cooldownSeconds":1,"effectKind":"PowerStrike","powerMultiplier":1,"range":1,"halfAngleDeg":1},{"id":"advanced","name":"Advanced","description":"Advanced","requiredLevel":2,"pointCost":1,"parentSkillId":"root","cooldownSeconds":1,"effectKind":"PowerStrike","powerMultiplier":1,"range":1,"halfAngleDeg":1}]}""";Assert.True(SkillCatalog.TryParse(json,out SkillCatalog catalog,out string error),error);return catalog;}
    private static ItemCatalog Items(){const string json="""{"startingGold":0,"startingItems":[],"items":[{"id":"slime_gem","name":"Gem","category":"material","definitionVersion":1,"tradable":false,"maxStack":20,"buyPrice":0,"sellPrice":0}],"recipes":[]}""";Assert.True(ItemCatalog.TryParse(json,out ItemCatalog catalog,out string error),error);return catalog;}
    private static ItemDefinition Item(string id)=>new(){Id=id,Name=id,Category=ItemCategory.Material,DefinitionVersion=1,Tradable=false,MaxStack=20};
}
