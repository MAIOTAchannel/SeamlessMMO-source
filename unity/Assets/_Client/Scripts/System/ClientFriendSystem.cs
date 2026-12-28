using System;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>Gateway が配信するフレンド read model と操作要求を接続 epoch に束縛します。</summary>
public sealed class ClientFriendSystem : MonoBehaviour, INetworkPacketHandler
{
    private const float PollIntervalSeconds = 5f;
    private const float OperationRetrySeconds = 10f;

    private readonly ClientFriendState _state = new();
    private Client _client;
    private NetPeer _peer;
    private int _epoch;
    private bool _pageVisible;
    private float _nextPollAt;
    private string _pendingOperationId = string.Empty;
    private string _pendingOperation = string.Empty;
    private FriendRequestPacket _pendingRequest;
    private float _nextOperationRetryAt;
    private string _lastMessage = string.Empty;

    public ClientFriendState State => _state;
    public bool HasPendingOperation => !string.IsNullOrEmpty(_pendingOperationId);
    public string PendingOperation => _pendingOperation;
    public string LastMessage => _lastMessage;
    public event Action FriendChanged;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientFriendSystem>() != null)
            return;
        client.gameObject.AddComponent<ClientFriendSystem>();
    }

    private void Awake() => RegisterWithClient();
    private void Start() => RegisterWithClient();

    private void RegisterWithClient()
    {
        Client client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        _client = client;
        _client?.AddPacketHandler(this);
    }

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<FriendSnapshotBeginPacket, NetPeer>(OnSnapshotBegin);
        processor.SubscribeReusable<FriendSnapshotEntryPacket, NetPeer>(OnSnapshotEntry);
        processor.SubscribeReusable<FriendSnapshotEndPacket, NetPeer>(OnSnapshotEnd);
        processor.SubscribeReusable<FriendCandidateBeginPacket, NetPeer>(OnCandidateBegin);
        processor.SubscribeReusable<FriendCandidatePacket, NetPeer>(OnCandidate);
        processor.SubscribeReusable<FriendCandidateEndPacket, NetPeer>(OnCandidateEnd);
        processor.SubscribeReusable<FriendOperationResultPacket, NetPeer>(OnOperationResult);
    }

    /// <summary>Client が認証済み peer を確定した直後に呼ぶ内部接続フック。</summary>
    internal void ActivateConnection(Client client, NetPeer peer, int epoch)
    {
        if (client == null || peer == null || epoch <= 0)
            return;
        RegisterWithClient();
        if (_client != client)
            return;
        if (_peer == peer && _epoch == epoch)
            return;

        _peer = peer;
        _epoch = epoch;
        _pendingOperationId = string.Empty;
        _pendingOperation = string.Empty;
        _pendingRequest = null;
        _lastMessage = string.Empty;
        _state.Activate(epoch);
        _nextPollAt = Time.unscaledTime;
        NotifyChanged();
    }

    public void SetPageVisible(bool visible)
    {
        _pageVisible = visible;
        if (visible)
        {
            _nextPollAt = Time.unscaledTime + PollIntervalSeconds;
            RequestSnapshot();
            RequestCandidates();
        }
    }

    public void RequestSnapshot()
    {
        if (CanSend())
            _client.SendControlPacket(_peer, new FriendSnapshotRequestPacket());
    }

    public void RequestCandidates()
    {
        if (CanSend())
            _client.SendControlPacket(_peer, new FriendCandidateRequestPacket());
    }

    public bool RequestOperation(string operation, string targetUserId, long expectedPairRevision)
    {
        if (HasPendingOperation || !CanSend() || !IsOperation(operation) || !ClientFriendState.ValidText(targetUserId, 128) ||
            expectedPairRevision < 0)
            return false;

        string operationId = Guid.NewGuid().ToString("D");
        _pendingOperationId = operationId;
        _pendingOperation = operation;
        _lastMessage = "フレンド操作の完了を待っています。";
        _pendingRequest = new FriendRequestPacket
        {
            OperationId = operationId,
            Operation = operation,
            TargetUserId = targetUserId,
            ExpectedPairRevision = expectedPairRevision,
        };
        _nextOperationRetryAt = Time.unscaledTime + OperationRetrySeconds;
        _client.SendControlPacket(_peer, _pendingRequest);
        NotifyChanged();
        return true;
    }

    private void Update()
    {
        if (_epoch != 0 && (_client == null || _client.CurrentSessionState != Client.SessionState.Connected || !_client.IsConnected))
        {
            _peer = null;
            _epoch = 0;
            _pendingOperationId = string.Empty;
            _pendingOperation = string.Empty;
            _pendingRequest = null;
            _state.Invalidate();
            NotifyChanged();
            return;
        }

        if (HasPendingOperation && Time.unscaledTime >= _nextOperationRetryAt && CanSend())
        {
            _client.SendControlPacket(_peer, _pendingRequest);
            _nextOperationRetryAt = Time.unscaledTime + OperationRetrySeconds;
            _lastMessage = "応答を確認中です。操作要求を再送しました。";
            NotifyChanged();
        }

        if (_pageVisible && Time.unscaledTime >= _nextPollAt)
        {
            _nextPollAt = Time.unscaledTime + PollIntervalSeconds;
            RequestSnapshot();
            RequestCandidates();
        }
    }

    private void OnSnapshotBegin(FriendSnapshotBeginPacket packet, NetPeer peer)
    {
        if (IsCurrentPeer(peer) && _state.ApplySnapshotBegin(_epoch, packet))
            NotifyChanged();
    }

    private void OnSnapshotEntry(FriendSnapshotEntryPacket packet, NetPeer peer)
    {
        if (IsCurrentPeer(peer))
            _state.ApplySnapshotEntry(_epoch, packet);
    }

    private void OnSnapshotEnd(FriendSnapshotEndPacket packet, NetPeer peer)
    {
        if (IsCurrentPeer(peer) && _state.ApplySnapshotEnd(_epoch, packet))
            NotifyChanged();
    }

    private void OnCandidateBegin(FriendCandidateBeginPacket packet, NetPeer peer)
    {
        if (IsCurrentPeer(peer) && _state.ApplyCandidateBegin(_epoch, packet))
            NotifyChanged();
    }

    private void OnCandidate(FriendCandidatePacket packet, NetPeer peer)
    {
        if (IsCurrentPeer(peer))
            _state.ApplyCandidate(_epoch, packet);
    }

    private void OnCandidateEnd(FriendCandidateEndPacket packet, NetPeer peer)
    {
        if (IsCurrentPeer(peer) && _state.ApplyCandidateEnd(_epoch, packet))
            NotifyChanged();
    }

    private void OnOperationResult(FriendOperationResultPacket packet, NetPeer peer)
    {
        if (!IsCurrentPeer(peer) || packet == null || packet.ProtocolVersion != ClientFriendState.ProtocolVersion)
            return;
        if (string.IsNullOrEmpty(packet.OperationId) && string.Equals(packet.Operation, "OwnSnapshot", StringComparison.Ordinal))
        {
            _state.MarkUnknown();
            _lastMessage = "フレンド状態を取得できません。しばらくしてから再取得します。";
            NotifyChanged();
            return;
        }
        if (!string.Equals(packet.OperationId, _pendingOperationId, StringComparison.Ordinal) ||
            !string.Equals(packet.Operation, _pendingOperation, StringComparison.Ordinal))
            return;

        _pendingOperationId = string.Empty;
        _pendingOperation = string.Empty;
        _pendingRequest = null;
        _lastMessage = DescribeResult(packet);
        NotifyChanged();
        RequestSnapshot();
        RequestCandidates();
    }

    private bool CanSend()
        => _client != null && _peer != null && _epoch != 0 && _state.IsAvailable && _client.CurrentSessionState == Client.SessionState.Connected &&
           _client.IsConnected && !_client.TradeProofEnabled;

    private bool IsCurrentPeer(NetPeer peer) => peer != null && peer == _peer && CanSend();
    private static bool IsOperation(string operation)
        => operation is "Request" or "Accept" or "Reject" or "Cancel" or "Remove";
    private static string DescribeResult(FriendOperationResultPacket packet)
    {
        if (packet.Recorded && string.Equals(packet.Outcome, "Changed", StringComparison.Ordinal))
            return "フレンド状態を更新しました。";
        return packet.Outcome switch
        {
            "Unavailable" => "Gateway がフレンド状態を処理できませんでした。",
            "InvalidTarget" => "対象プレイヤーを操作できません。",
            "InvalidState" => "現在のフレンド状態ではこの操作を実行できません。",
            "RevisionMismatch" => "状態が更新されていました。最新の一覧を取得しました。",
            "LimitExceeded" => "フレンドまたは申請の上限に達しています。",
            "Unauthorized" => "この操作を実行する権限がありません。",
            _ => "フレンド操作を完了できませんでした。",
        };
    }
    private void NotifyChanged() => FriendChanged?.Invoke();
}
