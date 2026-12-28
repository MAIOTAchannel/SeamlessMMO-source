namespace StarterTown.RemoteLoad;
internal static class CompletedTerminalSelfTests
{
    internal static void Run(Action<bool> check)
    {
        var fence = new ReplayFence(new("fixture", "11111111-1111-1111-1111-111111111111"), 1, "binding", "boot", 21, 100,
            "00000000-0000-0000-0000-000000000001", 1);
        ProgressTerminalPacket Packet() => new() { ProtocolVersion = 2, Operation = "SetCharacterClass", Outcome = "Ok", Recorded = true,
            CommandEpoch = 1, RequestedSequence = 1, NextSequence = 2, ProgressRevision = 1, Message = "exact" };
        var ledger = new CompletedTerminalLedger(); var original = Packet(); ledger.Remember(original, fence);
        original.Message = "mutated";
        check(ledger.TryIgnore(Packet(), fence, true) && ledger.Count == 1 && ledger.Ignored == 1);
        foreach (var mutate in new Action<ProgressTerminalPacket>[] { p => p.ProtocolVersion++, p => p.Operation = "Gather", p => p.Outcome = "Unknown",
                     p => p.Recorded = false, p => p.CommandEpoch++, p => p.RequestedSequence++, p => p.NextSequence++, p => p.ProgressRevision++, p => p.Message = "different" })
        { var changed = Packet(); mutate(changed); check(!ledger.TryIgnore(changed, fence, true)); }
        foreach (var different in new[] { fence with { Identity = new("other", "22222222-2222-2222-2222-222222222222") }, fence with { Connection = 2 },
                     fence with { Binding = "other" }, fence with { Boot = "other" }, fence with { Zone = 22 }, fence with { Entity = 101 },
                     fence with { Manager = "00000000-0000-0000-0000-000000000002" }, fence with { RuntimeGeneration = 2 } })
            check(!ledger.TryIgnore(Packet(), different, true));
        check(!ledger.TryIgnore(Packet(), fence, false));
        // Bounded FIFO evicts old keys; an unknown/evicted terminal keeps the existing refusal path.
        for (int i = 2; i <= 65; i++) { var p = Packet(); p.RequestedSequence = i; p.NextSequence = i + 1; ledger.Remember(p, fence); }
        check(ledger.Count == 64 && !ledger.TryIgnore(Packet(), fence, true));
        ledger.Clear(); check(ledger.Count == 0 && !ledger.TryIgnore(Packet(), fence, true) && ledger.Ignored == 1);
    }
}
