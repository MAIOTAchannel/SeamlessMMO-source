namespace StarterTown.RemoteLoad;

internal static class PendingReplaySelfTests
{
    internal static void Run(Action<bool> check)
    {
        var identity = new ClientProgressIdentity("synthetic-user", "11111111-1111-1111-1111-111111111111");
        var fence = new ReplayFence(identity, 1, "binding", "boot", 21, 123, "00000000-0000-0000-0000-000000000001", 9);
        ClientProgressCommandState State()
        {
            var state = new ClientProgressCommandState();
            check(state.ApplyAccepted(identity, 2, 1, 1, 0));
            check(state.TryGetNextMetadata(identity, out var metadata));
            check(state.TryFreezePending(identity, "SetCharacterClass", metadata, [1, 2, 3], out _));
            return state;
        }
        var state = State(); var retry = new PendingReplay(); retry.Arm(state.PendingCommand, fence, 0);
        check(!retry.TryGet(state, fence, true, 999, out _));
        check(retry.TryGet(state, fence, true, 1000, out var bytes) && bytes!.SequenceEqual(new byte[] { 1, 2, 3 }));
        bytes![0] = 9;
        check(!retry.TryGet(state, fence, true, 1999, out _));
        state.ObserveCommittedRevision(5);
        check(retry.TryGet(state, fence, true, 2000, out bytes) && bytes!.SequenceEqual(new byte[] { 1, 2, 3 }) &&
            state.PendingCommand.Metadata.ExpectedProgressRevision == 0 && state.NextSequence == 1 && state.ProgressRevision == 5);
        check(state.TryCompleteTerminal(identity, new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "SetCharacterClass", CommandEpoch = 1,
            RequestedSequence = 1, NextSequence = 2, ProgressRevision = 1, Recorded = true, Outcome = "Ok" }, out _));
        check(!retry.TryGet(state, fence, true, 3000, out _) && !state.HasPendingCommand && state.ProgressRevision == 5);
        state = State();
        foreach (var different in new[] { fence with { Connection = 2 }, fence with { Binding = "different" }, fence with { Boot = "different" },
                     fence with { Zone = 22 }, fence with { Entity = 999 }, fence with { Manager = "00000000-0000-0000-0000-000000000002" },
                     fence with { RuntimeGeneration = 10 }, fence with { Identity = new("other-user", "22222222-2222-2222-2222-222222222222") } })
        {
            retry = new(); retry.Arm(state.PendingCommand, fence, 0);
            check(!retry.TryGet(state, different, true, 1000, out _) && retry.Sent == 0);
            check(!retry.TryGet(state, fence, true, 2000, out _));
        }
        retry = new(); retry.Arm(state.PendingCommand, fence, 0);
        check(!retry.TryGet(state, fence, false, 1000, out _) && !retry.TryGet(state, fence, true, 2000, out _));
        retry = new(); retry.Arm(state.PendingCommand, fence, 0); retry.Stop(); retry.Arm(state.PendingCommand, fence, 1000);
        check(!retry.TryGet(state, fence, true, 2000, out _) && retry.Sent == 0);
        retry = new(); retry.Arm(state.PendingCommand, fence, 0);
        for (int i = 1; i <= PendingReplay.MaximumAttempts; i++) check(retry.TryGet(state, fence, true, i * 1000L, out bytes) && bytes!.SequenceEqual(new byte[] { 1, 2, 3 }));
        check(!retry.TryGet(state, fence, true, 61000, out _) && retry.Sent == 60 && retry.LimitReached && state.HasPendingCommand);
        retry.Arm(state.PendingCommand, fence, 62000);
        check(retry.LimitReached); // A new arm must not erase run-level uncertainty.
        var changed = new ClientProgressCommandState();
        check(changed.ApplyAccepted(identity, 2, 1, 1, 0) && changed.TryGetNextMetadata(identity, out var changedMetadata) &&
            changed.TryFreezePending(identity, "SetCharacterClass", changedMetadata, [9, 2, 3], out _));
        retry = new(); retry.Arm(state.PendingCommand, fence, 0);
        check(!retry.TryGet(changed, fence, true, 1000, out _) && retry.Sent == 0);
        check(!state.TryCompleteTerminal(identity, new ProgressTerminalPacket { ProtocolVersion = 2, Operation = "SetCharacterClass", CommandEpoch = 1,
            RequestedSequence = 1, NextSequence = 1, ProgressRevision = 0, Recorded = false, Outcome = "Unknown" }, out _) && state.HasPendingCommand);
        retry = new(); retry.Arm(state.PendingCommand, fence, 0);
        check(state.ApplyAccepted(new("other-user", "22222222-2222-2222-2222-222222222222"), 2, 2, 1, 0));
        check(!retry.TryGet(state, fence, true, 1000, out _) && retry.Sent == 0);
    }
}
