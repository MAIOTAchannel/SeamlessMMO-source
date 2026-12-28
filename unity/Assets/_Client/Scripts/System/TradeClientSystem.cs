using System;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>
/// 取引実証の制御経路を担当します。既存の進行 UI や int 型インベントリは参照しません。
/// </summary>
public sealed class TradeClientSystem : MonoBehaviour, INetworkPacketHandler
{
    private const float PollIntervalSeconds = 1f;
    private const float ReadResponseTimeoutSeconds = 5f;
    private Client _client;
    private float _nextPollAt;
    private bool _pollPlayerNext;
    private bool _pollOutboxNext = true;
    private bool _isSubscribedToSessionEvent;

    public TradeClientState State { get; } = new();
    public event Action StateChanged;

    private void Awake()
    {
        _client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        _client?.AddPacketHandler(this);
        SubscribeToSessionAccepted();
    }

    private void Start()
    {
        _client ??= FindFirstObjectByType<Client>();
        _client?.AddPacketHandler(this);
        SubscribeToSessionAccepted();
    }

    private void OnDestroy()
    {
        if (_isSubscribedToSessionEvent && _client != null)
            _client.TradeSessionAccepted -= OnSessionAccepted;
    }

    private void Update()
    {
        // UDP接続だけではProgressのsession登録が完了していない。
        if (_client == null || !_client.TradeProofEnabled || !_client.IsConnected ||
            _client.CurrentSessionState != Client.SessionState.Connected || Time.unscaledTime < _nextPollAt)
            return;

        _nextPollAt = Time.unscaledTime + PollIntervalSeconds;
        if (State.HasPendingRead && State.ClearPendingReadIfExpired(Time.unscaledTime, ReadResponseTimeoutSeconds))
            State.SetTransportStatus("読取応答が期限内に届かなかったため、次回 poll で再照会します。");
        if (State.RequiresRelogin)
            return;

        if (State.TryGetPendingOutboxAck(out TradeEnvelopeRequestPacket pendingAck))
        {
            Send(pendingAck);
            return;
        }

        if (State.TryGetCommandResultLookup(out long commandEpoch, out long sequence))
        {
            TrySendRead("GetCommandResult", string.Empty, commandEpoch, sequence);
            return;
        }

        if (State.NeedsCommandEpochRefresh)
        {
            TrySendRead("GetOrOpenCommandEpoch", string.Empty);
            return;
        }

        if (State.TryGetPendingEnvelope(out TradeEnvelopeRequestPacket pending))
        {
            Send(pending);
            return;
        }

        if (State.HasPendingRead)
            return;

        if (State.NeedsActiveTradeSnapshot)
        {
            State.ClearActiveTradeSnapshotRequest();
            TrySendRead("GetActiveTrade", string.Empty);
            return;
        }

        if (_pollOutboxNext)
        {
            if (TrySendRead("ReadOutbox", string.Empty))
                _pollOutboxNext = false;
            return;
        }

        if (State.Trade == null || IsTerminal(State.Trade.State))
        {
            if (TrySendRead("GetActiveTrade", string.Empty))
                _pollOutboxNext = true;
            return;
        }

        if (_pollPlayerNext)
        {
            if (TrySendRead("GetPlayer", string.Empty))
            {
                _pollPlayerNext = false;
                _pollOutboxNext = true;
            }
        }
        else if (TrySendRead("GetTrade", State.Trade.TradeId))
        {
            _pollPlayerNext = true;
        }
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<TradeEnvelopeResponsePacket>(OnTradeEnvelopeResponse);
    }

    public bool RequestCreate(string peerUserId, out string error)
    {
        peerUserId = peerUserId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(peerUserId) || peerUserId.Length > 128 || string.Equals(peerUserId, _client?.AuthenticatedUserId, StringComparison.Ordinal))
        {
            error = "相手の User ID を正しく指定してください。";
            return false;
        }

        // CreateTrade は active 枠だけを確保する空取引。提示は必ず後続 UpdateOffer で送る。
        return TrySendMutation("CreateTrade", string.Empty, peerUserId, 0, string.Empty,
            0, Array.Empty<TradeLine>(), out error);
    }

    public bool RequestUpdateOffer(long gold, TradeLine[] lines, out string error)
    {
        if (State.Trade == null || !string.Equals(State.Trade.State, "Open", StringComparison.Ordinal))
        {
            error = "更新できる Open 取引がありません。";
            return false;
        }

        return TrySendMutation("UpdateOffer", State.Trade.TradeId, string.Empty, State.Trade.OfferVersion,
            State.Trade.OfferHash, gold, lines, out error);
    }

    public bool RequestAccept(out string error)
    {
        if (State.Trade == null || !string.Equals(State.Trade.State, "Open", StringComparison.Ordinal))
        {
            error = "承諾できる Open 取引がありません。";
            return false;
        }

        return TrySendMutation("AcceptOffer", State.Trade.TradeId, string.Empty, State.Trade.OfferVersion,
            State.Trade.OfferHash, 0, Array.Empty<TradeLine>(), out error);
    }

    public bool RequestCancel(out string error)
    {
        if (State.Trade == null || string.IsNullOrEmpty(State.Trade.TradeId))
        {
            error = "取消対象の取引がありません。";
            return false;
        }

        return TrySendMutation("CancelTrade", State.Trade.TradeId, string.Empty, 0, string.Empty,
            0, Array.Empty<TradeLine>(), out error);
    }

    private void OnSessionAccepted(SessionAcceptedPacket _)
    {
        if (_client == null || !_client.TradeProofEnabled)
            return;

        _nextPollAt = Time.unscaledTime + PollIntervalSeconds;
        if (!State.PrepareForAuthenticatedUser(_client.AuthenticatedUserId))
        {
            StateChanged?.Invoke();
            return;
        }
        State.ClearPendingReadForReconnect();
        if (!State.MarkSessionReauthenticated(_client.AuthenticatedUserId))
        {
            StateChanged?.Invoke();
            return;
        }
        if (State.TryGetCommandResultLookup(out long commandEpoch, out long sequence))
            TrySendRead("GetCommandResult", string.Empty, commandEpoch, sequence);
        else if (State.TryGetPendingEnvelope(out TradeEnvelopeRequestPacket pending))
            Send(pending);
    }

    private void SubscribeToSessionAccepted()
    {
        if (_isSubscribedToSessionEvent || _client == null)
            return;

        _client.TradeSessionAccepted += OnSessionAccepted;
        _isSubscribedToSessionEvent = true;
    }

    private void OnTradeEnvelopeResponse(TradeEnvelopeResponsePacket packet)
    {
        if (packet == null || !TradeClientState.IsResponseEnvelopeWithinLimit(packet.Json))
        {
            State.SetTransportStatus("取引応答のサイズが不正です。");
            StateChanged?.Invoke();
            return;
        }

        try
        {
            TradeResponse response = JsonUtility.FromJson<TradeResponse>(packet.Json);
            bool expectedRead = State.IsExpectedReadResponse(packet.RequestId);
            bool expectedOutboxAck = State.IsExpectedOutboxAckResponse(packet.RequestId);
            bool expectedMutation = State.IsExpectedMutationResponse(packet.RequestId);
            // SessionExpired は mutation/read/outbox ack すべてで再接続を要求する。
            // mutation は元 epoch/sequence と JSON を保持し、再接続後に結果照会から再開する。
            if ((expectedRead || expectedOutboxAck || expectedMutation) &&
                string.Equals(response?.Outcome, "SessionExpired", StringComparison.Ordinal))
            {
                State.MarkReloginRequired();
                State.ClearPendingReadForReconnect();
                StateChanged?.Invoke();
                return;
            }

            if (string.IsNullOrEmpty(packet.RequestId))
            {
                // Gateway の session 登録完了後だけは RequestId が空。保留要求を解除しない。
                if (!State.RequiresRelogin)
                    State.ApplyInitialSessionResponse(response);
            }
            else if (expectedRead)
            {
                if (string.Equals(response?.Outcome, "Notification", StringComparison.Ordinal))
                {
                    State.ApplyOutboxNotification(response);
                    if (State.TryBeginOutboxAck(response.NotificationEventId, out TradeEnvelopeRequestPacket ack))
                        Send(ack);
                }
                else
                {
                    if (string.Equals(State.PendingReadOperation, "GetCommandResult", StringComparison.Ordinal))
                        State.ApplyCommandResultResponse(response);
                    else if (string.Equals(State.PendingReadOperation, "GetOrOpenCommandEpoch", StringComparison.Ordinal))
                        State.ApplyCurrentCommandEpochResponse(response);
                    else
                        State.ApplyResponse(response);
                }
            }
            else if (expectedOutboxAck)
            {
                State.ApplyOutboxAck(response);
            }
            else if (expectedMutation)
            {
                State.ApplyResponse(response);
            }
        }
        catch (ArgumentException)
        {
            State.SetTransportStatus("取引応答の JSON を読めませんでした。");
        }

        StateChanged?.Invoke();
    }

    private bool TrySendMutation(string operation, string tradeId, string peerUserId, long offerVersion,
        string offerHash, long gold, TradeLine[] lines, out string error)
    {
        if (!State.TryCreateMutation(operation, tradeId, peerUserId, offerVersion, offerHash, gold, lines, out TradeEnvelopeRequestPacket packet, out error))
            return false;

        State.SetPendingMutationUserId(_client?.AuthenticatedUserId);

        if (!Send(packet))
        {
            State.SetTransportStatus("Gateway 未接続です。再接続後に同じ要求を再送します。");
            error = "Gateway 未接続です。";
            StateChanged?.Invoke();
            return false;
        }

        StateChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// F8 実証画面から、現在の本人 token で Gateway 接続だけを作り直します。
    /// 認証情報を別アカウントへ差し替えず、未解決コマンドは session accepted 後に結果照会します。
    /// </summary>
    public bool RequestSessionRecovery(out string error)
    {
        error = string.Empty;
        if (!State.RequiresRelogin)
        {
            error = "再接続が必要な状態ではありません。";
            return false;
        }

        if (_client == null || !_client.TryReconnectTradeProofSession(out error))
            return false;

        State.SetTransportStatus("本人として Gateway へ再接続しています。認証 token が切れている場合は通常のログイン画面で再認証してください。");
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>token が失効したときの本人再認証。password は Client に保存せず、この非同期呼出だけへ渡します。</summary>
    public bool RequestCredentialRecovery(string loginName, string loginPassword, out string error)
    {
        error = string.Empty;
        if (!State.RequiresRelogin)
        {
            error = "再認証が必要な状態ではありません。";
            return false;
        }
        if (_client == null)
        {
            error = "Client が見つかりません。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(loginName) || string.IsNullOrEmpty(loginPassword))
        {
            error = "User ID とパスワードを入力してください。";
            return false;
        }

        _ = RecoverWithCredentialsAsync(loginName, loginPassword);
        State.SetTransportStatus("本人の認証情報で再ログインしています。");
        StateChanged?.Invoke();
        return true;
    }

    private async Task RecoverWithCredentialsAsync(string loginName, string loginPassword)
    {
        Client.SessionStartResult result = await _client.RestartTradeProofSessionWithCredentialsAsync(loginName, loginPassword);
        if (result.Success)
            return;

        State.SetTransportStatus(string.IsNullOrEmpty(result.Error) ? "再認証に失敗しました。" : result.Error);
        StateChanged?.Invoke();
    }

    private bool TrySendRead(string operation, string tradeId, long commandEpoch = 0, long sequence = 0)
    {
        if (State.TryCreateRead(operation, tradeId, Time.unscaledTime, out TradeEnvelopeRequestPacket packet, out _, commandEpoch, sequence))
            return Send(packet);

        return false;
    }

    private bool Send(TradeEnvelopeRequestPacket packet)
    {
        NetPeer peer = _client?.NetManager?.FirstPeer;
        if (_client == null || peer == null || !_client.IsConnected)
            return false;

        _client.SendControlPacket(peer, packet);
        return true;
    }

    private static bool IsTerminal(string state)
        => string.Equals(state, "Completed", StringComparison.Ordinal) ||
           string.Equals(state, "Cancelled", StringComparison.Ordinal) ||
           string.Equals(state, "Expired", StringComparison.Ordinal) ||
           string.Equals(state, "Rejected", StringComparison.Ordinal);
}
