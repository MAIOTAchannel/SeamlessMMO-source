using System;

/// <summary>remote guild の durable command を一件だけ凍結し、同一 accepted identity でだけ再送する。</summary>
public sealed class ClientGuildCommandState
{
    private ClientGuildIdentity _identity;
    private int _generation;
    private bool _hasBinding;
    private ClientGuildPendingCommand _pending;

    public ClientGuildPendingCommand PendingCommand => _pending?.Copy();

    public bool ApplyAccepted(ClientGuildIdentity identity, int generation)
    {
        if (!identity.IsValid || generation <= 0)
            return false;
        if (_hasBinding)
        {
            if (generation < _generation || (generation == _generation && !_identity.Equals(identity)))
                return false;
            if (generation == _generation)
                return true;
            if (!_identity.Equals(identity))
                return false;
        }

        _identity = identity;
        _generation = generation;
        _hasBinding = true;
        return true;
    }

    public bool TryFreeze(ClientGuildIdentity identity, int generation, string operation, string operationId, byte[] bytes,
        out ClientGuildPendingCommand pending)
    {
        pending = null;
        if (!_hasBinding || _pending != null || generation != _generation || !_identity.Equals(identity) ||
            !IsDurableOperation(operation) || !GuildWireText.IsCanonicalOperationId(operationId) || operationId.Length == 0 ||
            bytes == null || bytes.Length is 0 or > 4096)
            return false;

        _pending = new ClientGuildPendingCommand(identity, generation, operation, operationId, bytes);
        pending = _pending.Copy();
        return true;
    }

    public bool TryGetReplay(ClientGuildIdentity identity, int generation, out byte[] bytes)
    {
        bytes = null;
        if (_pending == null || !_hasBinding || generation != _generation || !_identity.Equals(identity) ||
            !_pending.Identity.Equals(identity))
            return false;
        bytes = _pending.SerializedBytes;
        return true;
    }

    /// <summary>terminal と commit 済み state header を照合する。snapshot 本体は公開しない。</summary>
    public bool TryComplete(ClientGuildIdentity identity, int generation, GuildTerminal2Packet terminal,
        bool stateKnown, string stateSourceOperationId, out ClientGuildPendingCommand completed)
    {
        completed = null;
        if (_pending == null || terminal == null || !_hasBinding || generation != _generation || !_identity.Equals(identity) ||
            !_pending.Identity.Equals(identity) || terminal.ProtocolVersion != ClientGuildState.ProtocolVersion ||
            !string.Equals(terminal.OperationId, _pending.OperationId, StringComparison.Ordinal) ||
            !string.Equals(terminal.Operation, _pending.Operation, StringComparison.Ordinal) ||
            !IsCompletingTerminal(terminal))
            return false;

        if (terminal.Recorded && string.Equals(terminal.Outcome, "Changed", StringComparison.Ordinal) &&
            (!stateKnown || !string.Equals(stateSourceOperationId, _pending.OperationId, StringComparison.Ordinal)))
            return false;

        completed = _pending.Copy();
        _pending = null;
        return true;
    }

    public static bool IsDurableOperation(string operation)
        => operation is "Create" or "AcceptInvite" or "Leave" or "Kick";

    private static bool IsCompletingTerminal(GuildTerminal2Packet terminal)
    {
        if (!terminal.Recorded)
            return string.Equals(terminal.Outcome, "InvalidInput", StringComparison.Ordinal);
        return terminal.Operation switch
        {
            "Create" => terminal.Outcome is "Changed" or "InvalidState" or "NameInvalid" or "LimitExceeded",
            "AcceptInvite" => terminal.Outcome is "Changed" or "InvalidState" or "InviteExpired" or "GuildFull" or "LimitExceeded",
            "Leave" => terminal.Outcome is "Changed" or "InvalidState" or "LimitExceeded",
            "Kick" => terminal.Outcome is "Changed" or "InvalidState" or "InvalidTarget" or "NotMaster" or "LimitExceeded",
            _ => false,
        };
    }
}

/// <summary>payload を再構築せず exact bytes を再送する immutable guild command。</summary>
public sealed class ClientGuildPendingCommand
{
    private readonly byte[] _serializedBytes;

    public ClientGuildPendingCommand(ClientGuildIdentity identity, int generation, string operation, string operationId, byte[] serializedBytes)
    {
        Identity = identity;
        Generation = generation;
        Operation = operation;
        OperationId = operationId;
        _serializedBytes = (byte[])serializedBytes.Clone();
    }

    public ClientGuildIdentity Identity { get; }
    public int Generation { get; }
    public string Operation { get; }
    public string OperationId { get; }
    public byte[] SerializedBytes => (byte[])_serializedBytes.Clone();
    public ClientGuildPendingCommand Copy() => new(Identity, Generation, Operation, OperationId, _serializedBytes);
}
