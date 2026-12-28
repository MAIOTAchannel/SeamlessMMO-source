using System;

/// <summary>
/// 冒険操作の送信側順序を保持します。UI はこの状態を通すことで、応答待ちに別 sequence を発行できません。
/// </summary>
public sealed class AdventureOperationClientState
{
    private enum InFlightKind
    {
        None,
        Interaction,
        Equip,
        Unequip,
    }

    private string _permit = string.Empty;
    private bool _isAdventureMode;
    private long _permitEpoch;
    private long _permitExpiresAtUnixMilliseconds;
    private string _sessionId = string.Empty;
    private string _zoneInstanceId = string.Empty;
    private int _transferGeneration;
    private long _nextSequence = 1;
    private AdventureInteractionRequestPacket _inFlight;
    private InFlightKind _inFlightKind;
    private int _equipmentSlot;
    private bool _refreshPending;
    private long _refreshAttemptedAtUnixMilliseconds;
    private long _nextRefreshAttemptAtUnixMilliseconds;
    private int _refreshFailures;
    private bool _refreshRequiredForInFlight;

    private const long RefreshResponseTimeoutMilliseconds = 5_000;
    private const long RefreshRetryBaseMilliseconds = 1_000;
    private const long RefreshRetryMaximumMilliseconds = 30_000;

    public bool HasInFlight => _inFlight != null;
    public bool IsAdventureMode => _isAdventureMode;
    public string ZoneInstanceId => _zoneInstanceId;
    public int TransferGeneration => _transferGeneration;
    /// <summary>非機密の受入診断用: 次に新規要求へ割り当てる sequence。</summary>
    public long NextOperationSequence => _nextSequence;
    /// <summary>非機密の受入診断用: 現在の permit epoch。</summary>
    public long PermitEpoch => _permitEpoch;
    /// <summary>非機密の受入診断用: in-flight 要求の sequence（無ければ 0）。</summary>
    public long InFlightOperationSequence => _inFlight?.OperationSequence ?? 0;
    /// <summary>非機密の受入診断用: in-flight 要求の種別。</summary>
    public string InFlightOperationKind => _inFlightKind.ToString();

    /// <summary>新しい装備操作を開始できるかを、状態を変更せず確認する。</summary>
    public bool CanBeginEquip(string sessionId, string zoneInstanceId, int transferGeneration)
        => CanBeginCore(sessionId, zoneInstanceId, transferGeneration);

    /// <summary>指定インベントリ枠の未完了装備操作を、同じ sequence で再送できるかを確認する。</summary>
    public bool CanRetryEquip(int slotIndex)
        => _inFlight != null && _inFlightKind == InFlightKind.Equip && _equipmentSlot == slotIndex;
    public bool ShouldRefresh(long nowUnixMilliseconds)
    {
        if (string.IsNullOrWhiteSpace(_permit) || _permitExpiresAtUnixMilliseconds <= 0 ||
            (HasInFlight && !_refreshRequiredForInFlight) ||
            (!_refreshRequiredForInFlight && nowUnixMilliseconds < _permitExpiresAtUnixMilliseconds - (long)TimeSpan.FromMinutes(2).TotalMilliseconds))
            return false;

        // 応答が消えた refresh は一定時間だけ 1 件を待ち、指数 backoff で再送する。
        // Update ごとの同一要求連打で Gateway を圧迫しない。
        if (_refreshPending)
        {
            if (nowUnixMilliseconds - _refreshAttemptedAtUnixMilliseconds < RefreshResponseTimeoutMilliseconds)
                return false;

            _refreshPending = false;
            _refreshFailures = Math.Min(_refreshFailures + 1, 16);
            _nextRefreshAttemptAtUnixMilliseconds = nowUnixMilliseconds + RefreshBackoffMilliseconds(_refreshFailures);
        }

        return nowUnixMilliseconds >= _nextRefreshAttemptAtUnixMilliseconds;
    }

    public void ApplyPermit(AdventureOperationPermitPacket permit)
    {
        if (permit == null || !permit.IsAdventureMode)
        {
            // 通常 Zone は冒険 permit を保持しない。転送中の古い in-flight もここで無効化する。
            ClearAdventureBinding();
            return;
        }

        bool sameBinding = permit != null && _permitEpoch == permit.AdventurePermitEpoch &&
            !string.IsNullOrWhiteSpace(_sessionId) &&
            string.Equals(_sessionId, permit.SessionId, StringComparison.Ordinal) &&
            string.Equals(_zoneInstanceId, permit.ZoneInstanceId, StringComparison.Ordinal) &&
            _transferGeneration == permit.TransferGeneration;

        _permit = permit?.AdventureOperationPermit ?? string.Empty;
        _isAdventureMode = true;
        _permitEpoch = permit?.AdventurePermitEpoch ?? 0;
        _permitExpiresAtUnixMilliseconds = permit?.ExpiresAtUnixMilliseconds ?? 0;
        _sessionId = permit?.SessionId ?? string.Empty;
        _zoneInstanceId = permit?.ZoneInstanceId ?? string.Empty;
        _transferGeneration = permit?.TransferGeneration ?? 0;
        if (!sameBinding)
        {
            // session / zone instance / transfer generation / epoch が変わった permit は別操作列。
            _nextSequence = 1;
            _inFlight = null;
            _inFlightKind = InFlightKind.None;
            _equipmentSlot = 0;
        }
        else if (_inFlight != null)
        {
            // Gateway は refresh 時に旧 permit を supersede する。同じ操作列を維持したまま
            // 同じ execution/sequence を新 permit へ差し替えて安全に再送する。
            _inFlight.AdventureOperationPermit = _permit;
        }

        // 新しい permit を受け取った時点で、同じ binding の pending refresh は完了する。
        _refreshPending = false;
        _refreshFailures = 0;
        _nextRefreshAttemptAtUnixMilliseconds = 0;
        _refreshRequiredForInFlight = false;
    }

    public bool TryCreateRefreshRequest(long nowUnixMilliseconds, out AdventureOperationPermitRefreshRequestPacket request)
    {
        request = null;
        if ((HasInFlight && !_refreshRequiredForInFlight) || _refreshPending || string.IsNullOrWhiteSpace(_permit) || string.IsNullOrWhiteSpace(_sessionId) ||
            nowUnixMilliseconds < _nextRefreshAttemptAtUnixMilliseconds)
            return false;
        request = new AdventureOperationPermitRefreshRequestPacket
        {
            AdventureOperationPermit = _permit,
            SessionId = _sessionId,
            ZoneInstanceId = _zoneInstanceId,
            TransferGeneration = _transferGeneration,
        };
        _refreshPending = true;
        _refreshAttemptedAtUnixMilliseconds = nowUnixMilliseconds;
        return true;
    }

    // EditMode の packet 往復試験など、時計を指定しない呼び出しの互換入口。
    public bool TryCreateRefreshRequest(out AdventureOperationPermitRefreshRequestPacket request)
        => TryCreateRefreshRequest(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out request);

    public bool TryBegin(string nodeId, int interactionKind, string sessionId, string zoneInstanceId,
        int transferGeneration, out AdventureInteractionRequestPacket request)
    {
        if (!TryBeginCore(sessionId, zoneInstanceId, transferGeneration, out AdventureInteractionRequestPacket operation))
        {
            request = null;
            return false;
        }

        operation.NodeId = nodeId ?? string.Empty;
        operation.InteractionKind = interactionKind;
        _inFlightKind = InFlightKind.Interaction;
        request = operation;
        return true;
    }

    /// <summary>通常装備を、冒険操作と同じ permit/sequence/execution で送る。</summary>
    public bool TryBeginEquip(int slotIndex, out EquipmentEquipRequestPacket request)
    {
        request = null;
        if (!TryBeginCore(_sessionId, _zoneInstanceId, _transferGeneration, out AdventureInteractionRequestPacket operation))
            return false;

        _inFlightKind = InFlightKind.Equip;
        _equipmentSlot = slotIndex;
        request = new EquipmentEquipRequestPacket
        {
            SlotIndex = slotIndex,
            AdventureOperationPermit = operation.AdventureOperationPermit,
            OperationSequence = operation.OperationSequence,
            InteractionExecutionId = operation.InteractionExecutionId,
            SessionId = operation.SessionId,
            ZoneInstanceId = operation.ZoneInstanceId,
            TransferGeneration = operation.TransferGeneration,
        };
        return true;
    }

    /// <summary>通常装備解除を、冒険操作と同じ permit/sequence/execution で送る。</summary>
    public bool TryBeginUnequip(int equipSlot, out EquipmentUnequipRequestPacket request)
    {
        request = null;
        if (!TryBeginCore(_sessionId, _zoneInstanceId, _transferGeneration, out AdventureInteractionRequestPacket operation))
            return false;

        _inFlightKind = InFlightKind.Unequip;
        _equipmentSlot = equipSlot;
        request = new EquipmentUnequipRequestPacket
        {
            EquipSlot = equipSlot,
            AdventureOperationPermit = operation.AdventureOperationPermit,
            OperationSequence = operation.OperationSequence,
            InteractionExecutionId = operation.InteractionExecutionId,
            SessionId = operation.SessionId,
            ZoneInstanceId = operation.ZoneInstanceId,
            TransferGeneration = operation.TransferGeneration,
        };
        return true;
    }

    public bool TryGetEquipRetry(out EquipmentEquipRequestPacket request)
    {
        request = null;
        if (_inFlight == null || _inFlightKind != InFlightKind.Equip)
            return false;

        request = new EquipmentEquipRequestPacket
        {
            SlotIndex = _equipmentSlot,
            AdventureOperationPermit = _inFlight.AdventureOperationPermit,
            OperationSequence = _inFlight.OperationSequence,
            InteractionExecutionId = _inFlight.InteractionExecutionId,
            SessionId = _inFlight.SessionId,
            ZoneInstanceId = _inFlight.ZoneInstanceId,
            TransferGeneration = _inFlight.TransferGeneration,
        };
        return true;
    }

    public bool TryGetUnequipRetry(out EquipmentUnequipRequestPacket request)
    {
        request = null;
        if (_inFlight == null || _inFlightKind != InFlightKind.Unequip)
            return false;

        request = new EquipmentUnequipRequestPacket
        {
            EquipSlot = _equipmentSlot,
            AdventureOperationPermit = _inFlight.AdventureOperationPermit,
            OperationSequence = _inFlight.OperationSequence,
            InteractionExecutionId = _inFlight.InteractionExecutionId,
            SessionId = _inFlight.SessionId,
            ZoneInstanceId = _inFlight.ZoneInstanceId,
            TransferGeneration = _inFlight.TransferGeneration,
        };
        return true;
    }

    private bool TryBeginCore(string sessionId, string zoneInstanceId, int transferGeneration,
        out AdventureInteractionRequestPacket request)
    {
        request = null;
        if (!CanBeginCore(sessionId, zoneInstanceId, transferGeneration))
            return false;

        request = new AdventureInteractionRequestPacket
        {
            InteractionExecutionId = Guid.NewGuid().ToString("N"),
            AdventureOperationPermit = _permit,
            OperationSequence = _nextSequence,
            SessionId = sessionId,
            ZoneInstanceId = zoneInstanceId ?? string.Empty,
            TransferGeneration = transferGeneration,
        };
        _inFlight = request;
        return true;
    }

    private bool CanBeginCore(string sessionId, string zoneInstanceId, int transferGeneration)
        => _isAdventureMode && !HasInFlight && !_refreshPending && !string.IsNullOrWhiteSpace(_permit) &&
           !string.IsNullOrWhiteSpace(sessionId) && string.Equals(sessionId, _sessionId, StringComparison.Ordinal) &&
           string.Equals(zoneInstanceId, _zoneInstanceId, StringComparison.Ordinal) && transferGeneration == _transferGeneration;

    private void ClearAdventureBinding()
    {
        _isAdventureMode = false;
        _permit = string.Empty;
        _permitEpoch = 0;
        _permitExpiresAtUnixMilliseconds = 0;
        _sessionId = string.Empty;
        _zoneInstanceId = string.Empty;
        _transferGeneration = 0;
        _nextSequence = 1;
        _inFlight = null;
        _inFlightKind = InFlightKind.None;
        _equipmentSlot = 0;
        _refreshPending = false;
        _refreshFailures = 0;
        _refreshAttemptedAtUnixMilliseconds = 0;
        _nextRefreshAttemptAtUnixMilliseconds = 0;
        _refreshRequiredForInFlight = false;
    }

    public bool TryGetRetry(out AdventureInteractionRequestPacket request)
    {
        request = _inFlight;
        return request != null && _inFlightKind == InFlightKind.Interaction;
    }

    /// <summary>
    /// 送信前に断念した in-flight を取り消す（remote で v2 pending が塞がっていた場合など）。
    /// sequence は消費せず、同じ番号で次の操作を開始できる。
    /// </summary>
    public void AbandonInFlightWithoutSend()
    {
        _inFlight = null;
        _inFlightKind = InFlightKind.None;
        _equipmentSlot = 0;
        _refreshRequiredForInFlight = false;
    }

    public void Complete(AdventureOperationResultPacket result)
    {
        if (_inFlight == null || result == null ||
            result.OperationSequence != _inFlight.OperationSequence ||
            !string.Equals(result.InteractionExecutionId, _inFlight.InteractionExecutionId, StringComparison.Ordinal))
            return;

        // 保存済み終端だけが sequence を消費する。permit 拒否・保存失敗・未配線は同じ要求を再送する。
        if (!result.SequenceConsumed)
        {
            _refreshRequiredForInFlight = string.Equals(result.ResultCode, "Expired", StringComparison.Ordinal) ||
                string.Equals(result.ResultCode, "UnknownOrSuperseded", StringComparison.Ordinal);
            return;
        }

        _nextSequence++;
        _inFlight = null;
        _inFlightKind = InFlightKind.None;
        _equipmentSlot = 0;
        _refreshRequiredForInFlight = false;
    }

    private static long RefreshBackoffMilliseconds(int failures)
    {
        int shift = Math.Min(Math.Max(failures - 1, 0), 5);
        return Math.Min(RefreshRetryBaseMilliseconds << shift, RefreshRetryMaximumMilliseconds);
    }
}
