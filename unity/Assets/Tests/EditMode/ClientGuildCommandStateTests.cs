using NUnit.Framework;

[TestFixture]
public sealed class ClientGuildCommandStateTests
{
    private static readonly ClientGuildIdentity Alice = new("alice", "11111111-1111-1111-1111-111111111111");
    private const string OperationId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    [Test]
    public void Pending_FreezesExactBytes_ReplaysOnlySameIdentityAndGeneration_AndCompletesAfterMatchingSnapshot()
    {
        var state = new ClientGuildCommandState();
        Assert.IsTrue(state.ApplyAccepted(Alice, 1));
        byte[] bytes = { 1, 2, 3 };
        Assert.IsTrue(state.TryFreeze(Alice, 1, "Create", OperationId, bytes, out ClientGuildPendingCommand pending));
        bytes[0] = 9;
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, pending.SerializedBytes);
        Assert.IsFalse(state.TryGetReplay(new ClientGuildIdentity("bob", "22222222-2222-2222-2222-222222222222"), 1, out _));
        Assert.IsTrue(state.ApplyAccepted(Alice, 2));
        Assert.IsTrue(state.TryGetReplay(Alice, 2, out byte[] replay));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, replay);

        Assert.IsFalse(state.TryComplete(Alice, 2, Terminal("Busy", true), true, OperationId, out _));
        Assert.IsNotNull(state.PendingCommand);
        Assert.IsFalse(state.TryComplete(Alice, 2, Terminal("Changed", true), true, string.Empty, out _));
        Assert.IsTrue(state.TryComplete(Alice, 2, Terminal("Changed", true), true, OperationId, out _));
        Assert.IsNull(state.PendingCommand);
    }

    [Test]
    public void NonRecordedInvalidInputCompletesWithoutState_AndForeignAcceptedDoesNotReplaceBinding()
    {
        var state = new ClientGuildCommandState();
        Assert.IsTrue(state.ApplyAccepted(Alice, 2));
        Assert.IsFalse(state.ApplyAccepted(new ClientGuildIdentity("bob", "22222222-2222-2222-2222-222222222222"), 2));
        Assert.IsTrue(state.TryFreeze(Alice, 2, "Create", OperationId, new byte[] { 4 }, out _));
        Assert.IsTrue(state.TryComplete(Alice, 2, Terminal("InvalidInput", false), false, string.Empty, out _));
    }

    [TestCase("Create", "NameInvalid", true)]
    [TestCase("Create", "GuildFull", false)]
    [TestCase("AcceptInvite", "InviteExpired", true)]
    [TestCase("Leave", "NotMaster", false)]
    [TestCase("Kick", "NotMaster", true)]
    [TestCase("Kick", "Unknown", false)]
    public void RecordedTerminal_UsesOperationOutcomeAllowlist(string operation, string outcome, bool completes)
    {
        var state = new ClientGuildCommandState();
        Assert.IsTrue(state.ApplyAccepted(Alice, 1));
        Assert.IsTrue(state.TryFreeze(Alice, 1, operation, OperationId, new byte[] { 1 }, out _));
        GuildTerminal2Packet terminal = Terminal(outcome, true);
        terminal.Operation = operation;
        Assert.AreEqual(completes, state.TryComplete(Alice, 1, terminal, true, OperationId, out _));
        Assert.AreEqual(!completes, state.PendingCommand != null);
    }

    private static GuildTerminal2Packet Terminal(string outcome, bool recorded) => new()
    {
        ProtocolVersion = 2, Operation = "Create", OperationId = OperationId, Outcome = outcome, Recorded = recorded,
    };
}
