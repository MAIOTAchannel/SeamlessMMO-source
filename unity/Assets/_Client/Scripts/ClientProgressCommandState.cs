using System;
using System.Collections.Generic;

/// <summary>
/// 通常 progress command の一件だけを、Gateway のセッションをまたいで保持します。
/// 認証 token は保持せず、Gateway が <see cref="SessionAcceptedPacket"/> で返す signed
/// AuthSessionId と UserId の組だけを再送の本人照合に使います。
/// </summary>
public sealed class ClientProgressCommandState
{
    public const int ProtocolVersion = 2;

    private static readonly HashSet<string> UnrecordedTerminalOutcomes = new(StringComparer.Ordinal)
    {
        "InvalidInput", "IdempotencyConflict", "SequenceOutOfOrder", "CommandEpochExpired",
        "SessionExpired", "ConsumerSuperseded",
    };

    private ClientProgressIdentity _acceptedIdentity;
    private long _commandEpoch;
    private long _nextSequence;
    private long _progressRevision;
    private ClientProgressPendingCommand _pending;
    private string _pendingGatherNodeId;
    private ClientProgressPendingCommand _gatherRefreshRetryPending;
    private int _gatherRefreshRetryGeneration, _gatherRefreshRetryAttempts;
    private long _gatherRefreshRetryDue = -1;

    public bool HasAcceptedSession => _acceptedIdentity.IsValid;
    public bool HasPendingCommand => _pending != null;
    public ClientProgressIdentity AcceptedIdentity => _acceptedIdentity;
    public long CommandEpoch => _commandEpoch;
    public long NextSequence => _nextSequence;
    public long ProgressRevision => _progressRevision;
    public ClientProgressPendingCommand PendingCommand => _pending?.Copy();

    /// <summary>
    /// 新しい accepted metadata を保存します。既存 pending の key と payload は変更しません。
    /// </summary>
    public bool ApplyAccepted(ClientProgressIdentity identity, int protocolVersion, long commandEpoch, long nextSequence, long progressRevision)
    {
        if (!identity.IsValid || protocolVersion != ProtocolVersion || commandEpoch <= 0 ||
            nextSequence is <= 0 or >= long.MaxValue || progressRevision < 0)
            return false;

        bool sameIdentity = _acceptedIdentity.Equals(identity);
        if (sameIdentity && progressRevision < _progressRevision)
            return false;

        _acceptedIdentity = identity;
        if (!sameIdentity) CancelGatherRefreshRetry();
        _commandEpoch = commandEpoch;
        _nextSequence = nextSequence;
        _progressRevision = sameIdentity ? Math.Max(_progressRevision, progressRevision) : progressRevision;
        return true;
    }

    /// <summary>新規 command 用の metadata を返します。pending または未 accepted なら返しません。</summary>
    public bool TryGetNextMetadata(ClientProgressIdentity identity, out ClientProgressCommandMetadata metadata)
    {
        metadata = default;
        if (_pending != null || !_acceptedIdentity.Equals(identity) || !HasAcceptedSession)
            return false;

        metadata = new ClientProgressCommandMetadata(ProtocolVersion, _commandEpoch, _nextSequence, _progressRevision);
        return true;
    }

    /// <summary>
    /// metadata と exact serialized bytes を一度だけ pending として凍結します。
    /// </summary>
    public bool TryFreezePending(
        ClientProgressIdentity identity,
        string operation,
        ClientProgressCommandMetadata metadata,
        byte[] serializedBytes,
        out ClientProgressPendingCommand pending,
        string gatherNodeId = null)
    {
        pending = null;
        if (_pending != null || !_acceptedIdentity.Equals(identity) || !HasAcceptedSession ||
            !IsOperation(operation) || serializedBytes == null || serializedBytes.Length is 0 or > 4096 ||
            metadata.ProtocolVersion != ProtocolVersion || metadata.CommandEpoch != _commandEpoch ||
            metadata.Sequence != _nextSequence || metadata.ExpectedProgressRevision != _progressRevision)
            return false;

        _pending = new ClientProgressPendingCommand(identity, operation, metadata, serializedBytes);
        _pendingGatherNodeId = operation == "Gather" ? gatherNodeId : null;
        pending = _pending.Copy();
        return true;
    }

    /// <summary>
    /// 同じ UserId / signed AuthSessionId の accepted 後だけ、保存済み bytes を再送用に返します。
    /// </summary>
    public bool TryGetPendingForResume(ClientProgressIdentity identity, out byte[] serializedBytes)
    {
        serializedBytes = null;
        if (_pending == null || !_acceptedIdentity.Equals(identity) || !_pending.Identity.Equals(identity))
            return false;

        serializedBytes = _pending.SerializedBytes;
        return true;
    }

    /// <summary>Refresh 専用の非終端 Busy だけで、exact pending の再送を一回分予約します。</summary>
    public bool TryScheduleGatherRefreshRetry(ClientProgressIdentity identity, ProgressTerminalPacket hint,
        int connectionGeneration, long nowMilliseconds)
    {
        if (_pending == null || !_acceptedIdentity.Equals(identity) || !_pending.Identity.Equals(identity) ||
            _pending.Operation != "Gather" || hint == null || hint.ProtocolVersion != ProtocolVersion ||
            hint.Operation != "Gather" || hint.Outcome != "Busy" || hint.Recorded || string.IsNullOrEmpty(_pendingGatherNodeId) ||
            hint.Message != "GatherRefreshRetry:" + _pendingGatherNodeId ||
            hint.CommandEpoch != _pending.Metadata.CommandEpoch || hint.RequestedSequence != _pending.Metadata.Sequence ||
            hint.NextSequence != _pending.Metadata.Sequence || hint.ProgressRevision != _pending.Metadata.ExpectedProgressRevision ||
            connectionGeneration < 0 || nowMilliseconds < 0)
            return false;

        if (!ReferenceEquals(_gatherRefreshRetryPending, _pending) || _gatherRefreshRetryGeneration != connectionGeneration)
        {
            CancelGatherRefreshRetry();
            _gatherRefreshRetryPending = _pending;
            _gatherRefreshRetryGeneration = connectionGeneration;
        }
        if (_gatherRefreshRetryDue >= 0) return true; // Duplicate hints cannot shorten or reset the timer.
        if (_gatherRefreshRetryAttempts >= 3) return false; // Keep pending for ordinary reconnect/resume.
        long delay = 750L << _gatherRefreshRetryAttempts;
        if (nowMilliseconds > long.MaxValue - delay) return false;
        _gatherRefreshRetryDue = nowMilliseconds + delay;
        return true;
    }

    /// <summary>現在の accepted 接続だけへ、保存済み bytes を最大三回、750/1500/3000ms 間隔で返します。</summary>
    public bool TryGetGatherRefreshRetry(ClientProgressIdentity identity, int connectionGeneration,
        bool currentConnectionCanSend, long nowMilliseconds, out byte[] serializedBytes)
    {
        serializedBytes = null;
        if (!currentConnectionCanSend || _pending == null || !ReferenceEquals(_gatherRefreshRetryPending, _pending) ||
            _gatherRefreshRetryGeneration != connectionGeneration || !_acceptedIdentity.Equals(identity) || !_pending.Identity.Equals(identity))
        {
            CancelGatherRefreshRetry();
            return false;
        }
        if (_gatherRefreshRetryDue < 0 || nowMilliseconds < _gatherRefreshRetryDue ||
            !TryGetPendingForResume(identity, out serializedBytes)) return false;
        _gatherRefreshRetryDue = -1; // Every resend requires another explicit Refresh Busy hint.
        _gatherRefreshRetryAttempts++;
        return true;
    }

    public void CancelGatherRefreshRetry()
    {
        _gatherRefreshRetryPending = null;
        _gatherRefreshRetryGeneration = _gatherRefreshRetryAttempts = 0;
        _gatherRefreshRetryDue = -1;
    }

    /// <summary>terminal を伴わない canonical invalidation の確定 revision を保持します。</summary>
    public void ObserveCommittedRevision(long progressRevision)
    {
        if (progressRevision >= 0)
            _progressRevision = Math.Max(_progressRevision, progressRevision);
    }

    /// <summary>
    /// exact pending に一致する既知終端だけを完了させます。未知または通信不明の outcome は pending を保ちます。
    /// </summary>
    public bool TryCompleteTerminal(ClientProgressIdentity identity, ProgressTerminalPacket terminal, out ClientProgressPendingCommand completed)
    {
        if (!TryMatchTerminal(identity, terminal, out completed))
            return false;

        return CompleteMatchedTerminal(completed, terminal);
    }

    /// <summary>
    /// Terminal の本人性・operation・sequence を照合するだけで、pending はまだ消さない。
    /// canonical state の stage を検証してから <see cref="CompleteMatchedTerminal"/> を呼ぶために使う。
    /// </summary>
    public bool TryMatchTerminal(ClientProgressIdentity identity, ProgressTerminalPacket terminal, out ClientProgressPendingCommand matched)
    {
        matched = null;
        if (_pending == null || terminal == null || !_acceptedIdentity.Equals(identity) || !_pending.Identity.Equals(identity) ||
            !Matches(_pending, terminal) || !IsKnownTerminal(terminal))
            return false;

        matched = _pending.Copy();
        return true;
    }

    /// <summary>直前に一致確認した pending だけを terminal metadata で確定する。</summary>
    public bool CompleteMatchedTerminal(ClientProgressPendingCommand matched, ProgressTerminalPacket terminal)
    {
        if (_pending == null || matched == null || terminal == null ||
            !_pending.Identity.Equals(matched.Identity) ||
            !string.Equals(_pending.Operation, matched.Operation, StringComparison.Ordinal) ||
            !_pending.Metadata.Equals(matched.Metadata) || !Matches(_pending, terminal))
            return false;

        _pending = null;
        _pendingGatherNodeId = null;
        CancelGatherRefreshRetry();
        _commandEpoch = terminal.CommandEpoch;
        _nextSequence = terminal.NextSequence;
        // A delayed recorded replay is allowed to complete the frozen command, but it must
        // never roll the locally committed canonical revision backwards.
        _progressRevision = Math.Max(_progressRevision, terminal.ProgressRevision);
        return true;
    }

    public static bool IsKnownTerminal(ProgressTerminalPacket terminal)
    {
        if (terminal == null || terminal.ProtocolVersion != ProtocolVersion || string.IsNullOrWhiteSpace(terminal.Operation))
            return false;

        if (terminal.Outcome is "Busy" or "OutboxBackpressure" or "Unavailable" or "Canceled" or "Unknown")
            return false;

        if (terminal.Recorded)
            return IsRecordedOutcome(terminal.Operation, terminal.Outcome);

        return UnrecordedTerminalOutcomes.Contains(terminal.Outcome);
    }

    private static bool Matches(ClientProgressPendingCommand pending, ProgressTerminalPacket terminal)
        => terminal.ProtocolVersion == pending.Metadata.ProtocolVersion &&
           string.Equals(terminal.Operation, pending.Operation, StringComparison.Ordinal) &&
           terminal.CommandEpoch == pending.Metadata.CommandEpoch &&
           terminal.RequestedSequence == pending.Metadata.Sequence &&
           terminal.NextSequence is > 0 and < long.MaxValue && terminal.ProgressRevision >= 0 &&
           (terminal.Recorded ? pending.Metadata.Sequence < long.MaxValue - 1 && terminal.NextSequence == pending.Metadata.Sequence + 1 :
            terminal.Outcome is "SequenceOutOfOrder" or "IdempotencyConflict" ? terminal.NextSequence > 0 :
            terminal.NextSequence == pending.Metadata.Sequence);

    public static bool IsOperation(string operation) => operation is
        "UseItem" or "DiscardItem" or "Craft" or "Gather" or "Equip" or "Unequip" or "Buy" or "Sell" or
        "SetCharacterClass" or "AcceptQuest" or "AbandonQuest" or "ClaimQuestReward" or "UnlockSkill" or "AssignSkillLoadout";

    private static bool IsRecordedOutcome(string operation, string outcome)
    {
        if (outcome is "Ok" or "StaleRevision" or "LimitExceeded") return true;
        if (operation == "Gather" && outcome == "Cooldown") return true;
        return operation switch
        {
            "UseItem" => outcome is "InvalidState",
            "DiscardItem" => outcome is "InvalidState" or "NotEnoughItems",
            "Craft" => outcome is "UnknownRecipe" or "NotEnoughItems" or "SlotFull",
            "Gather" => outcome is "InvalidState" or "UnknownItem" or "SlotFull",
            "Equip" or "Unequip" => outcome is "InvalidState" or "SlotFull",
            "Buy" => outcome is "InvalidState" or "UnknownItem" or "NotEnoughGold" or "SlotFull",
            "Sell" => outcome is "InvalidState" or "UnknownItem" or "NotEnoughItems",
            "SetCharacterClass" => outcome is "InvalidState" or "NoChange",
            "AcceptQuest" => outcome is "UnknownQuest" or "InvalidState" or "TooManyActive",
            "AbandonQuest" => outcome is "UnknownQuest" or "InvalidState",
            "ClaimQuestReward" => outcome is "UnknownQuest" or "InvalidState" or "LimitReached",
            "UnlockSkill" => outcome is "UnknownSkill" or "AlreadyLearned" or "LevelTooLow" or "ParentNotLearned" or "NotEnoughPoints",
            "AssignSkillLoadout" => outcome is "InvalidSlot" or "UnknownSkill" or "Locked",
            _ => false,
        };
    }
}

/// <summary>再送を許可する本人性。raw token を含みません。</summary>
public readonly struct ClientProgressIdentity : IEquatable<ClientProgressIdentity>
{
    public ClientProgressIdentity(string userId, string authSessionId)
    {
        UserId = userId ?? string.Empty;
        AuthSessionId = authSessionId ?? string.Empty;
    }

    public string UserId { get; }
    public string AuthSessionId { get; }
    public bool IsValid => !string.IsNullOrWhiteSpace(UserId) && UserId.Length <= 128 &&
        Guid.TryParseExact(AuthSessionId, "D", out Guid value) && value != Guid.Empty &&
        string.Equals(value.ToString("D"), AuthSessionId, StringComparison.Ordinal);

    public bool Equals(ClientProgressIdentity other) =>
        string.Equals(UserId, other.UserId, StringComparison.Ordinal) &&
        string.Equals(AuthSessionId, other.AuthSessionId, StringComparison.Ordinal);

    public override bool Equals(object obj) => obj is ClientProgressIdentity other && Equals(other);
    public override int GetHashCode()
    {
        unchecked
        {
            return ((UserId?.GetHashCode() ?? 0) * 397) ^ (AuthSessionId?.GetHashCode() ?? 0);
        }
    }
}

/// <summary>14 種の通常 command packet が実装する共通 metadata 書き込み面です。</summary>
public interface IClientProgressCommandPacket
{
    int ProtocolVersion { get; set; }
    long CommandEpoch { get; set; }
    long Sequence { get; set; }
    long ExpectedProgressRevision { get; set; }
}

public readonly struct ClientProgressCommandMetadata
{
    public ClientProgressCommandMetadata(int protocolVersion, long commandEpoch, long sequence, long expectedProgressRevision)
    {
        ProtocolVersion = protocolVersion;
        CommandEpoch = commandEpoch;
        Sequence = sequence;
        ExpectedProgressRevision = expectedProgressRevision;
    }

    public int ProtocolVersion { get; }
    public long CommandEpoch { get; }
    public long Sequence { get; }
    public long ExpectedProgressRevision { get; }
}

/// <summary>payload を再構成せず、そのまま再送する immutable pending command。</summary>
public sealed class ClientProgressPendingCommand
{
    private readonly byte[] _serializedBytes;

    public ClientProgressPendingCommand(ClientProgressIdentity identity, string operation, ClientProgressCommandMetadata metadata, byte[] serializedBytes)
    {
        Identity = identity;
        Operation = operation;
        Metadata = metadata;
        _serializedBytes = (byte[])serializedBytes.Clone();
    }

    public ClientProgressIdentity Identity { get; }
    public string Operation { get; }
    public ClientProgressCommandMetadata Metadata { get; }
    public byte[] SerializedBytes => (byte[])_serializedBytes.Clone();
    public ClientProgressPendingCommand Copy() => new(Identity, Operation, Metadata, _serializedBytes);
}
