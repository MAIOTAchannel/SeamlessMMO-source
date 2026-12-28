namespace StarterTown.RemoteLoad;

// Only previously validated successful completions may be harmless duplicates.
internal sealed class CompletedTerminalLedger
{
    internal const int Capacity = 64;
    internal readonly record struct Fingerprint(int ProtocolVersion, string Operation, string Outcome, bool Recorded,
        long Epoch, long RequestedSequence, long NextSequence, long Revision, string Message)
    {
        internal static Fingerprint From(ProgressTerminalPacket p) => new(p.ProtocolVersion, p.Operation, p.Outcome,
            p.Recorded, p.CommandEpoch, p.RequestedSequence, p.NextSequence, p.ProgressRevision, p.Message);
    }
    private readonly Queue<(Fingerprint Terminal, ReplayFence Fence)> _completed = new();
    internal long Ignored { get; private set; }
    internal int Count => _completed.Count;
    internal void Remember(ProgressTerminalPacket terminal, ReplayFence fence)
    {
        if (!terminal.Recorded || terminal.Outcome != "Ok") throw new ToolFailure("InvalidCompletedTerminalLedgerEntry");
        if (_completed.Count == Capacity) _completed.Dequeue();
        _completed.Enqueue((Fingerprint.From(terminal), fence));
    }
    internal bool TryIgnore(ProgressTerminalPacket terminal, ReplayFence fence, bool currentOwnerReady)
    {
        if (!currentOwnerReady || !_completed.Contains((Fingerprint.From(terminal), fence))) return false;
        Ignored++; return true;
    }
    internal void Clear() => _completed.Clear(); // Keep the public observation counter across cleanup.
}
