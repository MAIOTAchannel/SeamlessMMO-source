using LiteNetLib.Utils;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class ClientGatherRefreshRetryTests
{
    private static readonly ClientProgressIdentity Identity = new("alice", "11111111-1111-1111-1111-111111111111");
    private const int Generation = 7;
    private const string Node = "startertown-herb-patch-02";

    [Fact]
    public void RefreshHintResendsFrozenWireBytesWithoutChangingPendingOrCanonicalCursor()
    {
        ClientProgressCommandState state = Freeze(out byte[] original);
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 9000, out _));
        Assert.True(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, 10000));
        Assert.False(state.TryCompleteTerminal(Identity, Hint(), out _)); // Busy remains nonterminal.
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 10749, out _));
        Assert.True(state.TryGetGatherRefreshRetry(Identity, Generation, true, 10750, out byte[] replay));
        Assert.Equal(original, replay);
        replay[0] ^= 1;
        Assert.Equal(original, state.PendingCommand.SerializedBytes);
        Assert.Equal((3L, 9L, 17L), (state.CommandEpoch, state.NextSequence, state.ProgressRevision));
        Assert.True(state.HasPendingCommand);
    }

    [Theory]
    [InlineData("Busy", "")]
    [InlineData("Busy", "GatherRefreshRetry:other-node")]
    [InlineData("Unknown", "GatherRefreshRetry:startertown-herb-patch-02")]
    [InlineData("Unavailable", "GatherRefreshRetry:startertown-herb-patch-02")]
    [InlineData("Canceled", "GatherRefreshRetry:startertown-herb-patch-02")]
    public void SilentOrDifferentRefusalsNeverArmAutomaticGatherRetry(string outcome, string message)
    {
        ClientProgressCommandState state = Freeze(out _);
        ProgressTerminalPacket hint = Hint(); hint.Outcome = outcome; hint.Message = message;
        Assert.False(state.TryScheduleGatherRefreshRetry(Identity, hint, Generation, 0));
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 100000, out _));
        Assert.True(state.HasPendingCommand);
    }

    [Theory]
    [InlineData("ProtocolVersion", 1L)]
    [InlineData("CommandEpoch", 4L)]
    [InlineData("RequestedSequence", 10L)]
    [InlineData("NextSequence", 10L)]
    [InlineData("ProgressRevision", 18L)]
    public void DifferentFrozenMetadataCannotArmRetry(string property, long value)
    {
        ClientProgressCommandState state = Freeze(out _);
        ProgressTerminalPacket hint = Hint();
        var info = typeof(ProgressTerminalPacket).GetProperty(property)!;
        info.SetValue(hint, info.PropertyType == typeof(int) ? (object)(int)value : value);
        Assert.False(state.TryScheduleGatherRefreshRetry(Identity, hint, Generation, 0));
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 100000, out _));
    }

    [Fact]
    public void RecordedOrOtherOperationHintsDoNotArmRetry()
    {
        ClientProgressCommandState state = Freeze(out _);
        ProgressTerminalPacket recorded = Hint(); recorded.Recorded = true;
        Assert.False(state.TryScheduleGatherRefreshRetry(Identity, recorded, Generation, 0));
        ProgressTerminalPacket other = Hint(); other.Operation = "Craft";
        Assert.False(state.TryScheduleGatherRefreshRetry(Identity, other, Generation, 0));
        Assert.False(state.TryScheduleGatherRefreshRetry(new("bob", Identity.AuthSessionId), Hint(), Generation, 0));
        Assert.False(state.TryScheduleGatherRefreshRetry(new("alice", "22222222-2222-2222-2222-222222222222"), Hint(), Generation, 0));
    }

    [Fact]
    public void OnlyNormalGatherWithFrozenNodeEnablesTheRefreshContract()
    {
        foreach ((string operation, string? node) in new[] { ("Craft", Node), ("Gather", (string?)null) })
        {
            ClientProgressCommandState state = Freeze(out _, operation, node);
            Assert.False(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, 0));
            Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 100000, out _));
        }
    }

    [Fact]
    public void EachRefreshHintPermitsOneRetryWithBoundedBackoffAndDuplicateHintsCannotResetIt()
    {
        ClientProgressCommandState state = Freeze(out byte[] original);
        long now = 0;
        foreach (long delay in new long[] { 750, 1500, 3000 })
        {
            Assert.True(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, now));
            Assert.True(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, now + 100));
            Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, now + delay - 1, out _));
            now += delay;
            Assert.True(state.TryGetGatherRefreshRetry(Identity, Generation, true, now, out byte[] bytes));
            Assert.Equal(original, bytes);
            Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, now + 100, out _));
        }
        Assert.False(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, now));
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, now + 100000, out _));
        Assert.True(state.TryGetPendingForResume(Identity, out byte[] reconnect));
        Assert.Equal(original, reconnect); // Exhaustion retains the ordinary reconnect recovery path.
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(7, false)]
    public void ConnectionGenerationOrSendEligibilityChangeCancelsTimerButKeepsFrozenPending(int generation, bool canSend)
    {
        ClientProgressCommandState state = Freeze(out byte[] original);
        Assert.True(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, 0));
        Assert.False(state.TryGetGatherRefreshRetry(Identity, generation, canSend, 750, out _));
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 10000, out _));
        Assert.True(state.TryGetPendingForResume(Identity, out byte[] reconnect));
        Assert.Equal(original, reconnect);
    }

    [Fact]
    public void TerminalCompletionStopsRetryAndDelayedHintCannotArmTheNextSequence()
    {
        ClientProgressCommandState state = Freeze(out _);
        Assert.True(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, 0));
        ProgressTerminalPacket terminal = Hint(); terminal.Outcome = "Ok"; terminal.Recorded = true;
        terminal.NextSequence = 10; terminal.ProgressRevision = 18;
        Assert.True(state.TryCompleteTerminal(Identity, terminal, out _));
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 750, out _));
        Assert.True(state.TryGetNextMetadata(Identity, out ClientProgressCommandMetadata next));
        Assert.True(state.TryFreezePending(Identity, "Gather", next, new byte[] { 1, 2, 3 }, out _, Node));
        Assert.False(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, 1000));
        Assert.True(state.HasPendingCommand);
    }

    [Fact]
    public void DelayedHintForAnotherNodeCannotArmANewUnrecordedCommandWithTheSameKey()
    {
        ClientProgressCommandState state = Freeze(out _);
        ProgressTerminalPacket terminal = Hint(); terminal.Outcome = "InvalidInput";
        Assert.True(state.TryCompleteTerminal(Identity, terminal, out _));
        Assert.True(state.TryGetNextMetadata(Identity, out ClientProgressCommandMetadata next));
        Assert.Equal(9, next.Sequence);
        Assert.True(state.TryFreezePending(Identity, "Gather", next, new byte[] { 4, 5, 6 }, out _, "other-node"));
        Assert.False(state.TryScheduleGatherRefreshRetry(Identity, Hint(), Generation, 1000));
        Assert.False(state.TryGetGatherRefreshRetry(Identity, Generation, true, 10000, out _));
    }

    private static ClientProgressCommandState Freeze(out byte[] bytes, string operation = "Gather", string? node = Node)
    {
        var state = new ClientProgressCommandState();
        Assert.True(state.ApplyAccepted(Identity, 2, 3, 9, 17));
        Assert.True(state.TryGetNextMetadata(Identity, out ClientProgressCommandMetadata metadata));
        var writer = new NetDataWriter(); var processor = new NetPacketProcessor();
        processor.Write(writer, new GatherRequestPacket { ProtocolVersion = 2, CommandEpoch = 3, Sequence = 9,
            ExpectedProgressRevision = 17, GatherNodeId = node ?? Node });
        bytes = writer.CopyData();
        Assert.True(state.TryFreezePending(Identity, operation, metadata, bytes, out _, node));
        return state;
    }

    private static ProgressTerminalPacket Hint() => GatewayGatherPermitWireDispatch.RefreshBusyHint(new NormalProgressCommand
    { Operation = "Gather", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 17, GatherNodeId = Node });
}
