namespace StarterTown.RemoteLoad;

// Explicit test-adapter recovery, not a claim about Unity's ordinary class-change retry policy.
internal readonly record struct ReplayFence(ClientProgressIdentity Identity, long Connection, string Binding,
    string Boot, int Zone, int Entity, string Manager, long RuntimeGeneration);

internal sealed class PendingReplay
{
    internal const int IntervalMilliseconds = 1000, MaximumAttempts = 60;
    private ClientProgressPendingCommand? _pending;
    private ReplayFence _fence;
    private long _due;
    private int _attempts;
    private bool _stopped;
    internal long Sent { get; private set; }
    internal bool LimitReached { get; private set; }

    internal void Arm(ClientProgressPendingCommand pending, ReplayFence fence, long now)
    {
        Cancel();
        if (_stopped || !pending.Identity.Equals(fence.Identity) || fence.Connection <= 0 ||
            string.IsNullOrEmpty(fence.Binding) || string.IsNullOrEmpty(fence.Boot) || fence.Entity == 0 ||
            !Guid.TryParse(fence.Manager, out var manager) || manager == Guid.Empty || fence.RuntimeGeneration <= 0 ||
            pending.Operation != "SetCharacterClass") return;
        _pending = pending.Copy(); _fence = fence; _due = now + IntervalMilliseconds;
    }

    internal bool TryGet(ClientProgressCommandState commands, ReplayFence fence, bool canSend, long now, out byte[]? bytes)
    {
        bytes = null;
        var current = commands.PendingCommand;
        if (_stopped || !canSend || _pending == null || current == null || fence != _fence ||
            !commands.AcceptedIdentity.Equals(_fence.Identity) || !current.Identity.Equals(_pending.Identity) ||
            current.Operation != _pending.Operation || !current.Metadata.Equals(_pending.Metadata) ||
            !current.SerializedBytes.AsSpan().SequenceEqual(_pending.SerializedBytes)) { Cancel(); return false; }
        if (now < _due) return false;
        if (_attempts >= MaximumAttempts) { LimitReached = true; return false; }
        if (!commands.TryGetPendingForResume(_fence.Identity, out bytes) ||
            !bytes.AsSpan().SequenceEqual(_pending.SerializedBytes)) { Cancel(); bytes = null; return false; }
        _attempts++; Sent++; _due = now + IntervalMilliseconds;
        return true;
    }

    internal void Cancel() { _pending = null; _attempts = 0; _due = 0; }
    internal void Stop() { Cancel(); _stopped = true; }
}
