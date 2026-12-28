namespace StarterTown.RemoteLoad;

internal enum SafeRejectionReason { SessionRetiring, OtherRejected }
internal sealed record AdmissionRejections(string ComparisonMode, long Count, long SessionRetiring, long OtherRejected,
    string? FirstReason, string? LastReason, string? FirstPhase, string? LastPhase,
    long? FirstElapsedMilliseconds, long? LastElapsedMilliseconds, long HelloReplays, string WaitState);

// This identity is private, never serialized or logged. The unchanged opaque token also freezes its Auth SID.
internal sealed record RetirementHelloFence(string User, string Token, long Attempt, object Peer,
    string Host, int Port, ZoneTarget Target);

internal sealed class RetirementHello
{
    internal const int IntervalMilliseconds = 1000, MaximumMilliseconds = 60000, MaximumReplays = 60;
    private RetirementHelloFence? _fence;
    private byte[]? _bytes;
    private long _started, _due, _replays, _count, _retiring, _other;
    private long? _firstAt, _lastAt;
    private string? _firstReason, _lastReason, _firstPhase, _lastPhase;
    private bool _waiting;
    private string _state = "Disabled";
    private readonly bool _comparison;
    internal RetirementHello(bool comparison = false) => _comparison = comparison;
    internal void BeginAdmission(long now) => _started = now;
    internal static SafeRejectionReason Classify(string? reason) =>
        string.Equals(reason, "SessionRetiring", StringComparison.Ordinal) ? SafeRejectionReason.SessionRetiring : SafeRejectionReason.OtherRejected;

    internal void Arm(byte[] bytes, RetirementHelloFence fence, long now, bool relogin)
    {
        Stop(); _started = now;
        if (!_comparison || !relogin) return;
        if (bytes.Length == 0 || fence.Attempt <= 0 || fence.User.Length == 0 || fence.Token.Length == 0) throw new ToolFailure("InvalidRetirementHelloIdentity");
        _fence = fence; _bytes = bytes.ToArray(); _state = "Armed";
    }

    internal bool Reject(string? reason, string phase, long now, RetirementHelloFence? current = null,
        bool accepted = false, bool owner = false)
    {
        if (phase is not ("InitialAdmission" or "Relogin" or "Discovery")) throw new ToolFailure("InvalidRejectionPhase");
        var safe = Classify(reason); string name = safe.ToString();
        _count++; if (safe == SafeRejectionReason.SessionRetiring) _retiring++; else _other++;
        _firstReason ??= name; _firstPhase ??= phase; _firstAt ??= Math.Max(0, now - _started);
        _lastReason = name; _lastPhase = phase; _lastAt = Math.Max(0, now - _started);
        if (!_comparison || _fence == null || phase != "Relogin" || safe != SafeRejectionReason.SessionRetiring || accepted || owner)
        { Stop(); _state = "Rejected"; return false; }
        Validate(current, accepted, owner, now);
        if (!_waiting) { _waiting = true; _due = now + IntervalMilliseconds; }
        _state = "Waiting"; return true;
    }

    internal bool TryGet(RetirementHelloFence? current, bool accepted, bool owner, long now, out byte[]? bytes)
    {
        bytes = null; if (!_waiting) return false;
        Validate(current, accepted, owner, now);
        if (now < _due) return false;
        if (_replays >= MaximumReplays) { Stop(); _state = "TimedOut"; throw new ToolFailure("RetirementHelloTimeout"); }
        bytes = _bytes!.ToArray(); _replays++; _due = now + IntervalMilliseconds;
        return true;
    }
    internal void BeforeAccepted(RetirementHelloFence? current, long now)
    { if (_fence != null) Validate(current, false, false, now); }

    private void Validate(RetirementHelloFence? current, bool accepted, bool owner, long now)
    {
        if (_fence == null || current != _fence || !ReferenceEquals(current.Peer, _fence.Peer) || accepted || owner)
        { Stop(); _state = "IdentityChanged"; throw new ToolFailure("RetirementHelloIdentityChanged"); }
        if (now < _started || now - _started >= MaximumMilliseconds)
        { Stop(); _state = "TimedOut"; throw new ToolFailure("RetirementHelloTimeout"); }
    }

    internal void Accepted() { bool waited = _waiting; Stop(); _state = waited ? "AcceptedAfterWait" : _comparison ? "AcceptedWithoutWait" : "Disabled"; }
    internal void Stop() { _fence = null; _bytes = null; _waiting = false; }
    internal AdmissionRejections Result() => new(_comparison ? "ClosureFocused" : "None", _count, _retiring, _other,
        _firstReason, _lastReason, _firstPhase, _lastPhase, _firstAt, _lastAt, _replays, _state);
}
