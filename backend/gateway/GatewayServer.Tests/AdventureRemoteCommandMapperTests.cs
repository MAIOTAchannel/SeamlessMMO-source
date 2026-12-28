using Seamless.Progression;

namespace GatewayServer.Tests;

/// <summary>remote progress での冒険操作 → canonical command / 操作結果の写像規則。</summary>
public sealed class AdventureRemoteCommandMapperTests
{
    [Theory]
    [InlineData(3, "trail_grassland_iron_ore_01", "Gather", "Gathered")]
    [InlineData(3, "trail_grassland_fiber_01", "Gather", "Gathered")]
    [InlineData(2, "trail_village_crafting_station", "Craft", "Crafted")]
    public void FixedNodes_MapToTheirCanonicalCommand(int kind, string nodeId, string operation, string successCode)
    {
        Assert.True(AdventureRemoteCommandMapper.TryMap(kind, nodeId, [], out NormalProgressCommand command, out string success, out _));
        Assert.Equal(operation, command.Operation);
        Assert.Equal(successCode, success);
        if (operation == "Gather") Assert.Equal(nodeId, command.GatherNodeId);
        if (operation == "Craft") Assert.Equal("recipe_trail_armor", command.RecipeId);
    }

    [Theory]
    [InlineData(3, "trail_village_requester")]
    [InlineData(1, "trail_grassland_iron_ore_01")]
    [InlineData(2, "unknown-node")]
    [InlineData(9, "trail_grassland_iron_ore_01")]
    public void UnknownNodeOrKind_IsRejectedAsInvalidNode(int kind, string nodeId)
    {
        Assert.False(AdventureRemoteCommandMapper.TryMap(kind, nodeId, [], out _, out _, out string failure));
        Assert.Equal("InvalidNode", failure);
    }

    [Fact]
    public void Requester_FollowsAcceptReportThenGuardianOrder()
    {
        static ProgressQuestSnapshot Quest(string id, QuestStatus status) => new() { QuestId = id, Status = (int)status, ObjectiveCounts = [] };

        Assert.True(AdventureRemoteCommandMapper.TryResolveRequesterQuestCommand([], out NormalProgressCommand accept));
        Assert.Equal(("AcceptQuest", "q_trail_preparation"), (accept.Operation, accept.QuestId));

        Assert.False(AdventureRemoteCommandMapper.TryResolveRequesterQuestCommand([Quest("q_trail_preparation", QuestStatus.Active)], out _));

        Assert.True(AdventureRemoteCommandMapper.TryResolveRequesterQuestCommand([Quest("q_trail_preparation", QuestStatus.Completed)], out NormalProgressCommand claim));
        Assert.Equal(("ClaimQuestReward", "q_trail_preparation"), (claim.Operation, claim.QuestId));

        Assert.True(AdventureRemoteCommandMapper.TryResolveRequesterQuestCommand([Quest("q_trail_preparation", QuestStatus.Claimed)], out NormalProgressCommand guardian));
        Assert.Equal(("AcceptQuest", "q_trail_guardian"), (guardian.Operation, guardian.QuestId));

        Assert.False(AdventureRemoteCommandMapper.TryResolveRequesterQuestCommand(
            [Quest("q_trail_preparation", QuestStatus.Claimed), Quest("q_trail_guardian", QuestStatus.Active)], out _));

        Assert.True(AdventureRemoteCommandMapper.TryResolveRequesterQuestCommand(
            [Quest("q_trail_preparation", QuestStatus.Claimed), Quest("q_trail_guardian", QuestStatus.Completed)], out NormalProgressCommand report));
        Assert.Equal(("ClaimQuestReward", "q_trail_guardian"), (report.Operation, report.QuestId));

        Assert.True(AdventureRemoteCommandMapper.TryMap(1, "trail_village_requester", [Quest("q_trail_preparation", QuestStatus.Completed)], out NormalProgressCommand mapped, out string code, out _));
        Assert.Equal("ClaimQuestReward", mapped.Operation);
        Assert.Equal("QuestUpdated", code);
        Assert.False(AdventureRemoteCommandMapper.TryMap(1, "trail_village_requester", [Quest("q_trail_preparation", QuestStatus.Active)], out _, out _, out string failure));
        Assert.Equal("InvalidState", failure);
    }

    [Fact]
    public void Completion_MapsRecordedSuccessRejectionAndPendingOutcomes()
    {
        AdventureRemoteCommandMapper.OperationOutcome ok = AdventureRemoteCommandMapper.MapCompletion(new NormalProgressResponse { Outcome = "Ok", Recorded = true }, "Gathered");
        Assert.True(ok.Succeeded); Assert.Equal("Gathered", ok.ResultCode); Assert.True(ok.SequenceConsumed); Assert.False(ok.Retryable);

        AdventureRemoteCommandMapper.OperationOutcome cooldown = AdventureRemoteCommandMapper.MapCompletion(new NormalProgressResponse { Outcome = "Cooldown", Recorded = true, Message = "Gathering is on cooldown." }, "Gathered");
        Assert.False(cooldown.Succeeded); Assert.Equal("Cooldown", cooldown.ResultCode); Assert.True(cooldown.SequenceConsumed); Assert.False(cooldown.Retryable);

        AdventureRemoteCommandMapper.OperationOutcome invalid = AdventureRemoteCommandMapper.MapCompletion(new NormalProgressResponse { Outcome = "SequenceOutOfOrder", Recorded = false }, "Gathered");
        Assert.False(invalid.Succeeded); Assert.False(invalid.SequenceConsumed); Assert.False(invalid.Retryable);

        foreach (string pending in new[] { "Busy", "OutboxBackpressure", "Unavailable", "Canceled", "Unknown" })
        {
            AdventureRemoteCommandMapper.OperationOutcome retry = AdventureRemoteCommandMapper.MapCompletion(new NormalProgressResponse { Outcome = pending }, "Gathered");
            Assert.False(retry.Succeeded); Assert.Equal("NotReady", retry.ResultCode); Assert.False(retry.SequenceConsumed); Assert.True(retry.Retryable);
        }
    }

    [Theory]
    [InlineData("Gather", true)]
    [InlineData("Craft", true)]
    [InlineData("AcceptQuest", true)]
    [InlineData("ClaimQuestReward", true)]
    [InlineData("Equip", true)]
    [InlineData("Unequip", true)]
    [InlineData("Buy", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAdventureCommands_AreDeclarable(string? operation, bool expected)
        => Assert.Equal(expected, AdventureRemoteCommandMapper.IsRemoteAdventureOperation(operation));
}
