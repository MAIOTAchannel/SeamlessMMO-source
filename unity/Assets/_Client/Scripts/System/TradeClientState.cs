using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

/// <summary>
/// 取引実証 UI のローカル状態機械です。資産の楽観更新は行わず、Progress の応答だけを表示します。
/// </summary>
public sealed class TradeClientState
{
    private readonly HashSet<string> _appliedNotificationEventIds = new(StringComparer.Ordinal);

    public const int MaxRequestEnvelopeBytes = 4 * 1024;
    public const int MaxResponseEnvelopeBytes = 64 * 1024;
    public const int MaxOfferLines = 8;
    public const long MaxGoldOffer = 1_000_000_000L;

    public TradeView Trade { get; private set; }
    public TradePlayer Player { get; private set; }
    public string ActiveUserId { get; private set; } = string.Empty;
    public long CommandEpoch { get; private set; }
    public long NextSequence { get; private set; }
    public TradeRequest PendingRequest { get; private set; }
    public string PendingJson { get; private set; } = string.Empty;
    public string PendingMutationRequestId { get; private set; } = string.Empty;
    /// <summary>未解決 mutation を作成した本人。再接続先が別アカウントなら絶対に再送しません。</summary>
    public string PendingMutationUserId { get; private set; } = string.Empty;
    public string PendingReadJson { get; private set; } = string.Empty;
    public string PendingReadRequestId { get; private set; } = string.Empty;
    public string PendingReadOperation { get; private set; } = string.Empty;
    public float PendingReadStartedAt { get; private set; }
    public string PendingOutboxAckEventId { get; private set; } = string.Empty;
    public string PendingOutboxAckJson { get; private set; } = string.Empty;
    public string PendingOutboxAckRequestId { get; private set; } = string.Empty;
    public bool NeedsCommandResultResolution { get; private set; }
    public bool IsCommandResultResolutionBlocked { get; private set; }
    public bool RequiresRelogin { get; private set; }
    public bool NeedsCommandEpochRefresh { get; private set; }
    public bool NeedsActiveTradeSnapshot { get; private set; }
    public string Status { get; private set; } = "正本応答を待機中";

    public bool HasPendingMutation => PendingRequest != null;
    public bool HasPendingRead => !string.IsNullOrEmpty(PendingReadJson);
    public bool HasPendingOutboxAck => !string.IsNullOrEmpty(PendingOutboxAckJson);
    public bool HasPendingRequest => HasPendingMutation || HasPendingRead || HasPendingOutboxAck;

    /// <summary>再接続時にも同じ component 内で未解決 mutation を再送できるかを返します。</summary>
    public bool TryGetPendingEnvelope(out TradeEnvelopeRequestPacket packet)
    {
        packet = null;
        if (RequiresRelogin || string.IsNullOrEmpty(PendingJson))
            return false;

        packet = new TradeEnvelopeRequestPacket { Json = PendingJson, RequestId = PendingMutationRequestId };
        return true;
    }

    public bool TryCreateMutation(
        string operation,
        string tradeId,
        string peerUserId,
        long offerVersion,
        string offerHash,
        long gold,
        IReadOnlyList<TradeLine> lines,
        out TradeEnvelopeRequestPacket packet,
        out string error)
    {
        packet = null;
        error = string.Empty;
        if (HasPendingRequest)
        {
            error = "前の変更の確定結果を待っています。";
            return false;
        }

        if (!IsMutation(operation))
        {
            error = "取引変更ではない操作です。";
            return false;
        }

        if (NeedsCommandEpochRefresh || CommandEpoch <= 0 || NextSequence <= 0)
        {
            error = "コマンド世代を受信していません。";
            return false;
        }

        if (!ValidateOffer(gold, lines, out error))
            return false;

        var request = new TradeRequest
        {
            ProtocolVersion = TradeProofMode.ProtocolVersion,
            Operation = operation,
            CommandEpoch = CommandEpoch,
            Sequence = NextSequence,
            TradeId = tradeId ?? string.Empty,
            PeerUserId = peerUserId ?? string.Empty,
            OfferVersion = offerVersion,
            OfferHash = offerHash ?? string.Empty,
            Gold = gold,
            Lines = CopyLines(lines),
        };
        string json = JsonUtility.ToJson(request);
        if (!IsRequestEnvelopeWithinLimit(json))
        {
            error = $"要求は {MaxRequestEnvelopeBytes} bytes 以下にしてください。";
            return false;
        }

        PendingRequest = request;
        PendingJson = json;
        PendingMutationRequestId = NewRequestId();
        Status = "変更の確定結果を待機中";
        packet = new TradeEnvelopeRequestPacket { Json = json, RequestId = PendingMutationRequestId };
        return true;
    }

    public bool TryCreateRead(string operation, string tradeId, float now, out TradeEnvelopeRequestPacket packet, out string error,
        long commandEpoch = 0, long sequence = 0)
    {
        packet = null;
        error = string.Empty;
        bool isCommandResultLookup = string.Equals(operation, "GetCommandResult", StringComparison.Ordinal) &&
            NeedsCommandResultResolution;
        if (HasPendingRead || HasPendingOutboxAck || (HasPendingMutation && !isCommandResultLookup))
        {
            error = "前の要求の応答を待っています。";
            return false;
        }

        if (IsMutation(operation))
        {
            error = "変更には TryCreateMutation を使ってください。";
            return false;
        }

        var request = new TradeRequest
        {
            ProtocolVersion = TradeProofMode.ProtocolVersion,
            Operation = operation ?? string.Empty,
            TradeId = tradeId ?? string.Empty,
            CommandEpoch = commandEpoch,
            Sequence = sequence,
        };
        string json = JsonUtility.ToJson(request);
        if (!IsRequestEnvelopeWithinLimit(json))
        {
            error = $"要求は {MaxRequestEnvelopeBytes} bytes 以下にしてください。";
            return false;
        }

        PendingReadJson = json;
        PendingReadRequestId = NewRequestId();
        PendingReadOperation = request.Operation;
        PendingReadStartedAt = now;
        Status = "正本応答を待機中";
        packet = new TradeEnvelopeRequestPacket { Json = json, RequestId = PendingReadRequestId };
        return true;
    }

    /// <summary>Progress 応答を単調に表示状態へ反映します。古い Open 通知で終端状態を戻しません。</summary>
    public bool ApplyResponse(TradeResponse response) => ApplyResponseCore(response, isCommandResultLookup: false);

    /// <summary>GetCommandResult にだけ定義された復旧 outcome を適用します。</summary>
    public bool ApplyCommandResultResponse(TradeResponse response) => ApplyResponseCore(response, isCommandResultLookup: true);

    private bool ApplyResponseCore(TradeResponse response, bool isCommandResultLookup)
    {
        if (response == null)
        {
            Status = "空の取引応答を受信しました。";
            return false;
        }

        if (response.CommandEpoch > CommandEpoch)
        {
            CommandEpoch = response.CommandEpoch;
            NextSequence = response.NextSequence;
        }
        else if (response.CommandEpoch == CommandEpoch && response.NextSequence > NextSequence)
        {
            NextSequence = response.NextSequence;
        }
        else if (response.NextSequence > 0 &&
            (response.CommandEpoch == 0 || response.CommandEpoch == CommandEpoch))
        {
            NextSequence = Math.Max(NextSequence, response.NextSequence);
        }

        bool applied = false;
        if (ShouldApplyTrade(response.Trade))
        {
            Trade = response.Trade;
            applied = true;
        }

        if (response.Player != null && (Player == null || response.Player.Revision >= Player.Revision))
        {
            Player = response.Player;
            applied = true;
        }

        if (response.Recorded && PendingRequest != null &&
            response.CommandEpoch == PendingRequest.CommandEpoch &&
            response.NextSequence > PendingRequest.Sequence)
        {
            PendingRequest = null;
            PendingJson = string.Empty;
            PendingMutationRequestId = string.Empty;
            PendingMutationUserId = string.Empty;
            NeedsCommandResultResolution = false;
            IsCommandResultResolutionBlocked = false;
        }

        if (!response.Recorded && PendingRequest != null)
        {
            if (string.Equals(response.Outcome, "SessionExpired", StringComparison.Ordinal))
            {
                RequiresRelogin = true;
                NeedsCommandResultResolution = true;
            }
            else if (string.Equals(response.Outcome, "CommandEpochExpired", StringComparison.Ordinal))
            {
                NeedsCommandResultResolution = true;
            }
            else if (string.Equals(response.Outcome, "ResultExpired", StringComparison.Ordinal))
            {
                NeedsCommandResultResolution = false;
                IsCommandResultResolutionBlocked = true;
            }
            else if (string.Equals(response.Outcome, "ResultUnknown", StringComparison.Ordinal))
            {
                // DB lock 直後などは実行有無が未確定。別 key でやり直さず、元の key を照会し続ける。
                NeedsCommandResultResolution = true;
            }
            else if (isCommandResultLookup && string.Equals(response.Outcome, "RetrySameCommand", StringComparison.Ordinal))
            {
                // 現行 epoch で未記録が確認できた。元 JSON/request ID を変えずに同じ command を再送する。
                NeedsCommandResultResolution = false;
                IsCommandResultResolutionBlocked = false;
            }
            else if (isCommandResultLookup && string.Equals(response.Outcome, "NotExecuted", StringComparison.Ordinal))
            {
                // backend が未実行を確定したときだけ、旧 key を解放して新 epoch の操作を許可する。
                PendingRequest = null;
                PendingJson = string.Empty;
                PendingMutationRequestId = string.Empty;
                PendingMutationUserId = string.Empty;
                NeedsCommandResultResolution = false;
                IsCommandResultResolutionBlocked = false;
                NeedsCommandEpochRefresh = true;
            }
            else if (!ShouldRetrySameMutation(response.Outcome))
            {
                PendingRequest = null;
                PendingJson = string.Empty;
                PendingMutationRequestId = string.Empty;
                PendingMutationUserId = string.Empty;
            }
        }

        // 読取は sequence を消費しない。GetCommandResult は mutation を保持したままでも
        // 1 応答で読取待機を解除し、同じ旧キーの照会を続けられるようにする。
        PendingReadJson = string.Empty;
        PendingReadRequestId = string.Empty;
        PendingReadOperation = string.Empty;
        PendingReadStartedAt = 0f;

        Status = BuildStatus(response);
        return applied;
    }

    /// <summary>ReadOutbox の通知を一度だけ適用し、同一 event ID は再配送されても無視します。</summary>
    public bool ApplyOutboxNotification(TradeResponse response)
    {
        if (response == null || !string.Equals(response.Outcome, "Notification", StringComparison.Ordinal) ||
            string.IsNullOrEmpty(response.NotificationEventId))
        {
            return false;
        }

        bool duplicate = !_appliedNotificationEventIds.Add(response.NotificationEventId);
        bool replacedOpenTrade = Trade != null && IsOpen(Trade.State) && response.Trade != null &&
            !string.Equals(Trade.TradeId, response.Trade.TradeId, StringComparison.Ordinal);
        if (replacedOpenTrade)
            NeedsActiveTradeSnapshot = true;

        // 通知の Player は ReadOutbox 時点の現在正本。revision が新しければ表示へ反映する。
        if (response.Player != null && (Player == null || response.Player.Revision >= Player.Revision))
            Player = response.Player;

        if (!duplicate && !replacedOpenTrade && ShouldApplyTrade(response.Trade))
            Trade = response.Trade;

        PendingReadJson = string.Empty;
        PendingReadRequestId = string.Empty;
        PendingReadOperation = string.Empty;
        PendingReadStartedAt = 0f;
        Status = duplicate ? "取引通知は確認済みです。" : "取引通知を受信しました。";
        return !duplicate;
    }

    public bool TryBeginOutboxAck(string eventId, out TradeEnvelopeRequestPacket packet)
    {
        packet = null;
        if (string.IsNullOrEmpty(eventId) || HasPendingMutation || HasPendingRead || HasPendingOutboxAck)
            return false;

        string json = JsonUtility.ToJson(new TradeRequest
        {
            ProtocolVersion = TradeProofMode.ProtocolVersion,
            Operation = "AckOutbox",
            EventId = eventId,
        });
        if (!IsRequestEnvelopeWithinLimit(json))
            return false;

        PendingOutboxAckEventId = eventId;
        PendingOutboxAckJson = json;
        PendingOutboxAckRequestId = NewRequestId();
        packet = new TradeEnvelopeRequestPacket { Json = json, RequestId = PendingOutboxAckRequestId };
        return true;
    }

    public bool TryGetPendingOutboxAck(out TradeEnvelopeRequestPacket packet)
    {
        packet = null;
        if (string.IsNullOrEmpty(PendingOutboxAckJson))
            return false;

        packet = new TradeEnvelopeRequestPacket { Json = PendingOutboxAckJson, RequestId = PendingOutboxAckRequestId };
        return true;
    }

    public void ApplyOutboxAck(TradeResponse response)
    {
        if (response == null || !string.Equals(response.Outcome, "NotificationAcknowledged", StringComparison.Ordinal) ||
            !string.Equals(response.NotificationEventId, PendingOutboxAckEventId, StringComparison.Ordinal))
        {
            return;
        }

        PendingOutboxAckEventId = string.Empty;
        PendingOutboxAckJson = string.Empty;
        PendingOutboxAckRequestId = string.Empty;
        Status = "取引通知を確認しました。";
    }

    public bool TryGetCommandResultLookup(out long commandEpoch, out long sequence)
    {
        commandEpoch = 0;
        sequence = 0;
        if (RequiresRelogin || !NeedsCommandResultResolution || IsCommandResultResolutionBlocked || PendingRequest == null)
            return false;

        commandEpoch = PendingRequest.CommandEpoch;
        sequence = PendingRequest.Sequence;
        return commandEpoch > 0 && sequence > 0;
    }

    public void MarkReloginRequired()
    {
        RequiresRelogin = true;
        if (PendingRequest != null)
            NeedsCommandResultResolution = true;
        Status = "セッションが失効しました。再ログイン後に元のコマンド結果を照会します。";
    }

    /// <summary>mutation 作成直後に、その要求を作成した認証済み本人を記録します。</summary>
    public void SetPendingMutationUserId(string userId)
    {
        if (PendingRequest != null)
            PendingMutationUserId = userId ?? string.Empty;
    }

    /// <summary>新 session の本人が元要求の本人なら、元 key の結果照会を再開します。</summary>
    public bool MarkSessionReauthenticated(string authenticatedUserId)
    {
        if (HasPendingMutation && !string.IsNullOrEmpty(PendingMutationUserId) &&
            !string.Equals(PendingMutationUserId, authenticatedUserId, StringComparison.Ordinal))
        {
            RequiresRelogin = true;
            Status = "別アカウントでは未解決の取引コマンドを再送できません。元の本人として再接続してください。";
            return false;
        }

        RequiresRelogin = false;
        return true;
    }

    /// <summary>
    /// 新しい認証済み本人へ表示の正本を切り替えます。ユーザー単位の revision/epoch/通知 ACK を
    /// 跨いで使わず、旧本人の未解決 mutation がある場合だけ保留して送信を止めます。
    /// </summary>
    public bool PrepareForAuthenticatedUser(string authenticatedUserId)
    {
        if (string.IsNullOrEmpty(authenticatedUserId) || string.Equals(ActiveUserId, authenticatedUserId, StringComparison.Ordinal))
            return true;

        if (HasPendingMutation && !string.IsNullOrEmpty(PendingMutationUserId) &&
            !string.Equals(PendingMutationUserId, authenticatedUserId, StringComparison.Ordinal))
        {
            RequiresRelogin = true;
            Status = "別アカウントでは未解決の取引コマンドを再送できません。元の本人として再接続してください。";
            return false;
        }

        ActiveUserId = authenticatedUserId;
        Trade = null;
        Player = null;
        CommandEpoch = 0;
        NextSequence = 0;
        NeedsActiveTradeSnapshot = false;
        NeedsCommandResultResolution = false;
        IsCommandResultResolutionBlocked = false;
        NeedsCommandEpochRefresh = false;
        RequiresRelogin = false;
        _appliedNotificationEventIds.Clear();
        ClearPendingReadForReconnect();
        PendingOutboxAckEventId = string.Empty;
        PendingOutboxAckJson = string.Empty;
        PendingOutboxAckRequestId = string.Empty;
        Status = "本人が切り替わりました。取引実証セッションを待機中です。";
        return true;
    }

    /// <summary>NotExecuted 後に GetOrOpenCommandEpoch が返した現行の sequence を採用します。</summary>
    public void ApplyCurrentCommandEpochResponse(TradeResponse response)
    {
        ApplyResponse(response);
        if (response != null && response.CommandEpoch > 0 && response.NextSequence > 0)
            NeedsCommandEpochRefresh = false;
    }

    public bool IsExpectedMutationResponse(string requestId)
        => !string.IsNullOrEmpty(requestId) && string.Equals(requestId, PendingMutationRequestId, StringComparison.Ordinal);

    public bool IsExpectedReadResponse(string requestId)
        => !string.IsNullOrEmpty(requestId) && string.Equals(requestId, PendingReadRequestId, StringComparison.Ordinal);

    public bool IsExpectedOutboxAckResponse(string requestId)
        => !string.IsNullOrEmpty(requestId) && string.Equals(requestId, PendingOutboxAckRequestId, StringComparison.Ordinal);

    /// <summary>SessionAccepted 後に Gateway が空 RequestId で送る初期 epoch/Player だけを反映します。</summary>
    public void ApplyInitialSessionResponse(TradeResponse response)
    {
        if (response == null)
            return;

        if (response.CommandEpoch > CommandEpoch)
        {
            CommandEpoch = response.CommandEpoch;
            NextSequence = response.NextSequence;
        }
        if (response.Player != null && (Player == null || response.Player.Revision >= Player.Revision))
            Player = response.Player;

        Status = "取引実証セッションを復元しました。";
    }

    public void ClearActiveTradeSnapshotRequest() => NeedsActiveTradeSnapshot = false;

    public void SetTransportStatus(string status)
    {
        if (!string.IsNullOrEmpty(status))
            Status = status;
    }

    /// <summary>再接続で応答を失った読取だけを破棄します。mutation は同じ JSON のまま保持します。</summary>
    public void ClearPendingReadForReconnect()
    {
        PendingReadJson = string.Empty;
        PendingReadRequestId = string.Empty;
        PendingReadOperation = string.Empty;
        PendingReadStartedAt = 0f;
    }

    public bool ClearPendingReadIfExpired(float now, float timeoutSeconds)
    {
        if (!HasPendingRead || now - PendingReadStartedAt < timeoutSeconds)
            return false;

        PendingReadJson = string.Empty;
        PendingReadRequestId = string.Empty;
        PendingReadOperation = string.Empty;
        PendingReadStartedAt = 0f;
        return true;
    }

    public static bool IsRequestEnvelopeWithinLimit(string json)
        => IsEnvelopeWithinLimit(json, MaxRequestEnvelopeBytes);

    public static bool IsResponseEnvelopeWithinLimit(string json)
        => IsEnvelopeWithinLimit(json, MaxResponseEnvelopeBytes);

    public static bool TryParseNonNegativeLong(string text, long maximum, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 19 ||
            !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ||
            parsed < 0 || parsed > maximum)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    public static bool TryParsePositiveLong(string text, long maximum, out long value)
    {
        if (!TryParseNonNegativeLong(text, maximum, out value) || value == 0)
            return false;

        return true;
    }

    private bool ShouldApplyTrade(TradeView candidate)
    {
        if (candidate == null)
            return false;
        if (Trade == null)
            return true;
        if (!string.Equals(Trade.TradeId, candidate.TradeId, StringComparison.Ordinal))
            return !IsOpen(Trade.State);
        if (candidate.Revision < Trade.Revision)
            return false;
        return !(IsTerminal(Trade.State) && !IsTerminal(candidate.State));
    }

    private static bool ValidateOffer(long gold, IReadOnlyList<TradeLine> lines, out string error)
    {
        error = string.Empty;
        if (gold < 0 || gold > MaxGoldOffer)
        {
            error = $"Gold は 0 ～ {MaxGoldOffer.ToString(CultureInfo.InvariantCulture)} にしてください。";
            return false;
        }

        if (lines == null)
            return true;
        if (lines.Count > MaxOfferLines)
        {
            error = $"明細は最大 {MaxOfferLines} 件です。";
            return false;
        }

        var stackIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Count; i++)
        {
            TradeLine line = lines[i];
            if (line == null || string.IsNullOrWhiteSpace(line.StackId) || line.StackId.Length > 128 || line.Quantity <= 0)
            {
                error = "スタック ID と数量を確認してください。";
                return false;
            }

            if (!stackIds.Add(line.StackId))
            {
                error = "同じスタックを重複して提示できません。";
                return false;
            }
        }

        return true;
    }

    private static TradeLine[] CopyLines(IReadOnlyList<TradeLine> lines)
    {
        if (lines == null || lines.Count == 0)
            return Array.Empty<TradeLine>();

        var copied = new TradeLine[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            copied[i] = new TradeLine { StackId = lines[i].StackId, Quantity = lines[i].Quantity };
        }

        return copied;
    }

    private static bool IsMutation(string operation)
        => string.Equals(operation, "CreateTrade", StringComparison.Ordinal) ||
           string.Equals(operation, "UpdateOffer", StringComparison.Ordinal) ||
           string.Equals(operation, "AcceptOffer", StringComparison.Ordinal) ||
           string.Equals(operation, "CancelTrade", StringComparison.Ordinal);

    private static bool ShouldRetrySameMutation(string outcome)
        => string.Equals(outcome, "Unknown", StringComparison.Ordinal) ||
           string.Equals(outcome, "Unavailable", StringComparison.Ordinal) ||
           string.Equals(outcome, "Busy", StringComparison.Ordinal);

    private static bool IsEnvelopeWithinLimit(string json, int maximumBytes)
        => !string.IsNullOrEmpty(json) && Encoding.UTF8.GetByteCount(json) <= maximumBytes;

    private static string NewRequestId() => Guid.NewGuid().ToString("N");

    private static bool IsTerminal(string state)
        => string.Equals(state, "Completed", StringComparison.Ordinal) ||
           string.Equals(state, "Cancelled", StringComparison.Ordinal) ||
           string.Equals(state, "Expired", StringComparison.Ordinal) ||
           string.Equals(state, "Rejected", StringComparison.Ordinal);

    private static bool IsOpen(string state)
        => string.Equals(state, "Open", StringComparison.Ordinal);

    private static string BuildStatus(TradeResponse response)
    {
        if (response.Trade != null && string.Equals(response.Trade.State, "Completed", StringComparison.Ordinal))
            return "取引が確定しました。";
        if (!response.Recorded && (string.Equals(response.Outcome, "Unknown", StringComparison.Ordinal) ||
            string.Equals(response.Outcome, "Unavailable", StringComparison.Ordinal) ||
            string.Equals(response.Outcome, "Busy", StringComparison.Ordinal)))
        {
            return "変更結果を確認中です。同じ要求を再送します。";
        }

        return string.IsNullOrEmpty(response.Message) ? response.Outcome ?? string.Empty : response.Message;
    }
}
