using System;
using System.Collections.Generic;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>クライアントが表示に使う、ギルドメンバー 1 名分の状態。すべてサーバーから配信された値。</summary>
public sealed class ClientGuildMember
{
    public string UserId = string.Empty;

    /// <summary>そのメンバーが今いるゾーン名。</summary>
    public string ZoneName = string.Empty;

    public bool IsMaster;
    public bool IsOnline;
}

/// <summary>クライアントが表示に使う、勧誘候補 1 名分。</summary>
public sealed class ClientGuildCandidate
{
    public string UserId = string.Empty;
    public string ZoneName = string.Empty;
}

/// <summary>
/// ギルドの在籍・勧誘・候補一覧をサーバーから受け取って保持し、各種要求を送るクライアント側システム。
///
/// パーティと同じく、判定は一切行わず**サーバーが配信した値だけを保持**する。
/// 仕様は docs/guild-system-spec.md 第 5 章に対応する。
/// </summary>
public class ClientGuildSystem : MonoBehaviour, INetworkPacketHandler
{
    private readonly List<ClientGuildMember> _members = new();
    private readonly List<ClientGuildCandidate> _candidates = new();
    private readonly ClientGuildState _protocol2State = new();
    private Client _client;
    private Client _commandClient;
    private NetPeer _protocol2Peer;
    private ClientGuildIdentity _protocol2Identity;
    private int _protocol2Generation;
    private float _pendingInviteExpiresAt;

    public bool Protocol2Active => _protocol2Generation != 0;
    /// <summary>v2 で最後に完全 commit された immutable snapshot。</summary>
    public ClientGuildSnapshot Protocol2Snapshot => _protocol2State.Snapshot;
    public bool Protocol2RecoveryRequired => _protocol2State.RecoveryRequired;
    public bool Protocol2SequenceExhausted => _protocol2State.NextSequence == 0;
    public long Protocol2NextSequence => _protocol2State.NextSequence;

    /// <summary>所属中のギルド ID。未所属なら空文字。</summary>
    public string GuildId { get; private set; } = string.Empty;

    /// <summary>所属中のギルド名。未所属なら空文字。</summary>
    public string GuildName { get; private set; } = string.Empty;

    /// <summary>マスターの UserId。未所属なら空文字。</summary>
    public string MasterUserId { get; private set; } = string.Empty;

    /// <summary>どこかのギルドに所属しているか。</summary>
    public bool HasGuild => _members.Count > 0;

    /// <summary>届いている勧誘のギルド ID。無ければ空文字。</summary>
    public string PendingInviteGuildId { get; private set; } = string.Empty;

    /// <summary>届いている勧誘のギルド名。</summary>
    public string PendingInviteGuildName { get; private set; } = string.Empty;

    /// <summary>届いている勧誘の送信者。</summary>
    public string PendingInviteFromUserId { get; private set; } = string.Empty;
    public long PendingInviteRevision { get; private set; }

    /// <summary>現在のメンバー一覧（index 順）。</summary>
    public IReadOnlyList<ClientGuildMember> Members => _members;

    /// <summary>現在の勧誘候補一覧（index 順）。</summary>
    public IReadOnlyList<ClientGuildCandidate> Candidates => _candidates;
    public ClientGuildPendingCommand PendingCommand => _client != null ? _client.PendingGuildCommand : null;
    public bool HasPendingGuildCommand => PendingCommand != null;

    /// <summary>在籍・勧誘・候補のいずれかが変化したときに発火します。</summary>
    public event Action GuildChanged;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientGuildSystem>() != null)
            return;

        client.gameObject.AddComponent<ClientGuildSystem>();
    }

    private void Awake() => RegisterWithNetworkManager();

    private void Start() => RegisterWithNetworkManager();

    private void RegisterWithNetworkManager()
    {
        // Runtime systems live beside Client.  Prefer the owner so an additive scene or an
        // EditMode fixture cannot bind this handler to a different Client discovered first.
        Client client = GetComponent<Client>();
        if (client == null)
            client = FindFirstObjectByType<Client>();
        if (_commandClient != client)
        {
            if (_commandClient != null)
                _commandClient.GuildCommandCompleted -= OnGuildCommandCompleted;
            _commandClient = client;
            if (_commandClient != null)
                _commandClient.GuildCommandCompleted += OnGuildCommandCompleted;
        }
        _client = client;
        _client?.AddPacketHandler(this);
    }

    private void OnDestroy()
    {
        if (_commandClient != null)
            _commandClient.GuildCommandCompleted -= OnGuildCommandCompleted;
    }

    private void OnGuildCommandCompleted(ClientGuildPendingCommand _, GuildTerminal2Packet __) => GuildChanged?.Invoke();

    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<GuildStatePacket, NetPeer>(OnGuildState);
        processor.SubscribeReusable<GuildMemberStatePacket, NetPeer>(OnGuildMemberState);
        processor.SubscribeReusable<GuildInvitePacket, NetPeer>(OnGuildInvite);
        processor.SubscribeReusable<GuildCandidatePacket, NetPeer>(OnGuildCandidate);
        processor.SubscribeReusable<GuildState2BeginPacket, NetPeer>(OnGuildState2Begin);
        processor.SubscribeReusable<GuildState2MemberPacket, NetPeer>(OnGuildState2Member);
        processor.SubscribeReusable<GuildState2EndPacket, NetPeer>(OnGuildState2End);
        processor.SubscribeReusable<GuildInviteDelivery2Packet, NetPeer>(OnGuildInvite2);
        processor.SubscribeReusable<GuildTerminal2Packet, NetPeer>(OnGuildTerminal2);
    }

    internal void ActivateProtocol2(Client client, NetPeer peer, ClientGuildIdentity identity, int generation)
    {
        if (client == null || peer == null || !_protocol2State.Initialize(identity, generation).Equals(1))
            return;
        _client = client;
        _protocol2Peer = peer;
        _protocol2Identity = identity;
        _protocol2Generation = generation;
        GuildId = string.Empty;
        GuildName = string.Empty;
        MasterUserId = string.Empty;
        _members.Clear();
        _candidates.Clear();
        ClearPendingInvite();
    }

    // -------------------------------------------------------------------------
    // 受信
    // -------------------------------------------------------------------------

    private bool IsCurrentLegacy(NetPeer peer)
        => !Protocol2Active && _client != null && _client.IsCurrentLegacyGuildBinding(peer);

    private void OnGuildState(GuildStatePacket packet, NetPeer peer)
    {
        if (!IsCurrentLegacy(peer))
            return;
        int count = Mathf.Max(0, packet.MemberCount);

        if (count == 0)
        {
            // メンバー 0 件は「解散」または「自分は所属していない」を表す。
            GuildId = string.Empty;
            GuildName = string.Empty;
            MasterUserId = string.Empty;
            _members.Clear();
            GuildChanged?.Invoke();
            return;
        }

        GuildId = packet.GuildId;
        GuildName = packet.Name;
        MasterUserId = packet.MasterUserId;

        // メンバーの件数はここで確定させ、続く GuildMemberStatePacket が index で埋める。
        while (_members.Count < count)
            _members.Add(new ClientGuildMember());
        while (_members.Count > count)
            _members.RemoveAt(_members.Count - 1);

        GuildChanged?.Invoke();
    }

    private void OnGuildMemberState(GuildMemberStatePacket packet, NetPeer peer)
    {
        if (!IsCurrentLegacy(peer))
            return;
        if (packet.MemberIndex < 0 || packet.MemberIndex >= _members.Count)
            return;

        ClientGuildMember member = _members[packet.MemberIndex];
        member.UserId = packet.UserId;
        member.ZoneName = packet.ZoneName;
        member.IsMaster = packet.IsMaster;
        member.IsOnline = packet.IsOnline;

        GuildChanged?.Invoke();
    }

    private void OnGuildInvite(GuildInvitePacket packet, NetPeer peer)
    {
        if (!IsCurrentLegacy(peer))
            return;
        PendingInviteGuildId = packet.GuildId;
        PendingInviteGuildName = packet.GuildName;
        PendingInviteFromUserId = packet.FromUserId;
        PendingInviteRevision = 0;
        GuildChanged?.Invoke();
    }

    private void OnGuildCandidate(GuildCandidatePacket packet, NetPeer peer)
    {
        if (!IsCurrentProtocol2(peer) && !IsCurrentLegacy(peer))
            return;
        // Candidate は在籍・権限の根拠にせず、既存 v1 の補助表示に限る。
        if (packet == null || packet.CandidateCount is < 0 or > 8)
            return;
        if (packet.CandidateCount == 0)
        {
            if (_candidates.Count == 0)
                return;
            _candidates.Clear();
            GuildChanged?.Invoke();
            return;
        }
        if (packet.CandidateIndex < 0 ||
            packet.CandidateIndex >= packet.CandidateCount || !GuildWireText.IsIdentifier(packet.UserId) ||
            !GuildWireText.IsZoneName(packet.ZoneName) ||
            (_client != null && string.Equals(packet.UserId, _client.AuthenticatedUserId, StringComparison.Ordinal)))
            return;
        int count = packet.CandidateCount;

        while (_candidates.Count < count)
            _candidates.Add(new ClientGuildCandidate());
        while (_candidates.Count > count)
            _candidates.RemoveAt(_candidates.Count - 1);

        string previous = packet.CandidateIndex > 0 ? _candidates[packet.CandidateIndex - 1].UserId : string.Empty;
        string next = packet.CandidateIndex + 1 < _candidates.Count ? _candidates[packet.CandidateIndex + 1].UserId : string.Empty;
        if ((!string.IsNullOrEmpty(previous) && string.CompareOrdinal(previous, packet.UserId) >= 0) ||
            (!string.IsNullOrEmpty(next) && string.CompareOrdinal(packet.UserId, next) >= 0))
            return;
        ClientGuildCandidate candidate = _candidates[packet.CandidateIndex];
        candidate.UserId = packet.UserId;
        candidate.ZoneName = packet.ZoneName;

        GuildChanged?.Invoke();
    }

    private bool IsCurrentProtocol2(NetPeer peer)
        => Protocol2Active && _client != null && _client.IsCurrentGuildBinding(peer, _protocol2Identity, _protocol2Generation);

    private void OnGuildState2Begin(GuildState2BeginPacket packet, NetPeer peer)
    {
        if (IsCurrentProtocol2(peer))
            _protocol2State.ApplyBegin(_protocol2Identity, _protocol2Generation, packet);
    }

    private void OnGuildState2Member(GuildState2MemberPacket packet, NetPeer peer)
    {
        if (IsCurrentProtocol2(peer))
            _protocol2State.ApplyMember(_protocol2Identity, _protocol2Generation, packet);
    }

    private void OnGuildState2End(GuildState2EndPacket packet, NetPeer peer)
    {
        if (IsCurrentProtocol2(peer) && _protocol2State.ApplyEnd(_protocol2Identity, _protocol2Generation, packet) == 1)
            ApplyProtocol2Snapshot();
    }

    private void OnGuildInvite2(GuildInviteDelivery2Packet packet, NetPeer peer)
    {
        if (!IsCurrentProtocol2(peer) || packet == null || packet.ProtocolVersion != 2 || packet.InviteRevision <= 0 ||
            !GuildWireText.IsIdentifier(packet.GuildId) || !GuildWireText.IsName(packet.GuildName) || !GuildWireText.IsIdentifier(packet.FromUserId) || packet.ExpiresInSec <= 0)
            return;

        // 同じ invite revision は canonical tuple が完全一致した時だけ deadline を更新する。
        // 古い revision は遅延 packet として捨て、より新しい revision だけを置換する。
        if (PendingInviteRevision > packet.InviteRevision)
            return;
        if (PendingInviteRevision == packet.InviteRevision && PendingInviteRevision != 0)
        {
            if (!string.Equals(PendingInviteGuildId, packet.GuildId, StringComparison.Ordinal) ||
                !string.Equals(PendingInviteGuildName, packet.GuildName, StringComparison.Ordinal) ||
                !string.Equals(PendingInviteFromUserId, packet.FromUserId, StringComparison.Ordinal))
                return;
            _pendingInviteExpiresAt = Time.realtimeSinceStartup + packet.ExpiresInSec;
            return;
        }
        PendingInviteGuildId = packet.GuildId;
        PendingInviteGuildName = packet.GuildName;
        PendingInviteFromUserId = packet.FromUserId;
        PendingInviteRevision = packet.InviteRevision;
        _pendingInviteExpiresAt = Time.realtimeSinceStartup + packet.ExpiresInSec;
        GuildChanged?.Invoke();
    }

    private void Update()
    {
        if (Protocol2Active && PendingInviteRevision != 0 && Time.realtimeSinceStartup >= _pendingInviteExpiresAt)
            ClearPendingInvite();
    }

    private void OnGuildTerminal2(GuildTerminal2Packet packet, NetPeer peer)
    {
        if (IsCurrentProtocol2(peer))
        {
            ClientGuildSnapshot snapshot = _protocol2State.Snapshot;
            _client.TryCompleteGuildCommand(peer, _protocol2Identity, _protocol2Generation, packet,
                snapshot.IsKnown, snapshot.SourceOperationId, out _);
        }
    }

    private void ApplyProtocol2Snapshot()
    {
        ClientGuildSnapshot snapshot = _protocol2State.Snapshot;
        GuildId = snapshot.GuildId;
        GuildName = snapshot.Name;
        MasterUserId = snapshot.MasterUserId;
        _members.Clear();
        foreach (ClientGuildMemberState source in snapshot.Members)
            _members.Add(new ClientGuildMember { UserId = source.UserId, ZoneName = source.ZoneName, IsOnline = source.IsOnline,
                IsMaster = string.Equals(source.UserId, snapshot.MasterUserId, StringComparison.Ordinal) });
        GuildChanged?.Invoke();
    }

    // -------------------------------------------------------------------------
    // 送信
    // -------------------------------------------------------------------------

    /// <summary>ギルドの設立を要求します。名前はサーバーが自動命名します。</summary>
    public void RequestCreate()
    {
        if (!Protocol2Active) { SendRequest(new GuildCreateRequestPacket()); return; }
        if (Protocol2SequenceExhausted) return;
        string name = DefaultGuildName(_protocol2Identity.UserId);
        if (!GuildWireText.IsName(name))
            return;
        string operationId = Guid.NewGuid().ToString("D");
        if (_client.TryFreezeAndSendGuildCommand(_protocol2Identity, _protocol2Generation, "Create", operationId,
                new GuildCreateRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = operationId, Name = name }))
            GuildChanged?.Invoke();
    }

    /// <summary>指定ユーザーの勧誘を要求します。</summary>
    /// <param name="targetUserId">勧誘する相手。</param>
    public void RequestInvite(string targetUserId)
    {
        if (!Protocol2Active) { SendRequest(new GuildInviteRequestPacket { TargetUserId = targetUserId }); return; }
        if (GuildWireText.IsIdentifier(targetUserId) && _client.IsCurrentGuildBinding(_protocol2Peer, _protocol2Identity, _protocol2Generation))
            _client.SendControlPacket(_protocol2Peer, new GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = targetUserId });
    }

    /// <summary>届いている勧誘へ応答します。</summary>
    /// <param name="accept">承諾する場合は <c>true</c>。</param>
    public void RespondToInvite(bool accept)
    {
        if (string.IsNullOrEmpty(PendingInviteGuildId))
            return;

        if (Protocol2Active)
        {
            if (Protocol2SequenceExhausted) return;
            if (accept)
            {
                string operationId = Guid.NewGuid().ToString("D");
                if (_client.TryFreezeAndSendGuildCommand(_protocol2Identity, _protocol2Generation, "AcceptInvite", operationId,
                    new GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = operationId,
                        GuildId = PendingInviteGuildId, FromUserId = PendingInviteFromUserId, InviteRevision = PendingInviteRevision }))
                    GuildChanged?.Invoke();
            }
            else if (_client.IsCurrentGuildBinding(_protocol2Peer, _protocol2Identity, _protocol2Generation))
            {
                _client.SendControlPacket(_protocol2Peer, new GuildDeclineInviteRequest2Packet { ProtocolVersion = 2,
                    GuildId = PendingInviteGuildId, FromUserId = PendingInviteFromUserId, InviteRevision = PendingInviteRevision });
            }
            return;
        }

        SendRequest(new GuildInviteResponsePacket { GuildId = PendingInviteGuildId, Accept = accept });
    }

    /// <summary>ギルドからの脱退を要求します。</summary>
    public void RequestLeave()
    {
        if (!Protocol2Active) { SendRequest(new GuildLeaveRequestPacket()); return; }
        if (Protocol2SequenceExhausted) return;
        string operationId = Guid.NewGuid().ToString("D");
        if (_client.TryFreezeAndSendGuildCommand(_protocol2Identity, _protocol2Generation, "Leave", operationId,
                new GuildLeaveRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = operationId }))
            GuildChanged?.Invoke();
    }

    /// <summary>指定メンバーの除名を要求します（マスターのみ）。</summary>
    /// <param name="targetUserId">除名する相手。</param>
    public void RequestKick(string targetUserId)
    {
        if (!Protocol2Active) { SendRequest(new GuildKickRequestPacket { TargetUserId = targetUserId }); return; }
        if (Protocol2SequenceExhausted) return;
        if (!GuildWireText.IsIdentifier(targetUserId))
            return;
        string operationId = Guid.NewGuid().ToString("D");
        if (_client.TryFreezeAndSendGuildCommand(_protocol2Identity, _protocol2Generation, "Kick", operationId,
                new GuildKickRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = operationId, TargetUserId = targetUserId }))
            GuildChanged?.Invoke();
    }

    /// <summary>勧誘候補の再取得を要求します。</summary>
    public void RequestCandidates()
    {
        // v2 は canonical guild snapshot だけを authority とし、旧 candidate request は
        // 明示的な legacy connection に限る。
        if (!Protocol2Active)
            SendRequest(new GuildCandidateRequestPacket());
    }

    private void SendRequest<T>(T packet) where T : class, new()
    {
        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = ResolveGatewayPeer(client);
        if (client == null || client.TradeProofEnabled || client.CurrentSessionState != Client.SessionState.Connected ||
            Protocol2Active || gatewayPeer == null)
        {
            return;
        }

        client.SendControlPacket(gatewayPeer, packet);
    }

    /// <summary>
    /// Gateway の peer を解決します。設計上クライアントの接続は Gateway への 1 本だけなので
    /// （docs/seamless-gateway-design.md 第 2 章）、最初の peer をそのまま使います。
    /// </summary>
    private static NetPeer ResolveGatewayPeer(Client client)
        => client != null ? client.NetManager?.FirstPeer : null;

    private static string DefaultGuildName(string userId)
    {
        const string suffix = " の団";
        string prefix = userId ?? string.Empty;
        while (prefix.Length > 0 && (prefix.Length + suffix.Length > 24 || Encoding.UTF8.GetByteCount(prefix + suffix) > 96))
        {
            int remove = char.IsLowSurrogate(prefix[prefix.Length - 1]) && prefix.Length >= 2 && char.IsHighSurrogate(prefix[prefix.Length - 2]) ? 2 : 1;
            prefix = prefix.Substring(0, prefix.Length - remove);
        }
        return prefix + suffix;
    }

    private void ClearPendingInvite()
    {
        PendingInviteGuildId = string.Empty;
        PendingInviteGuildName = string.Empty;
        PendingInviteFromUserId = string.Empty;
        PendingInviteRevision = 0;
        _pendingInviteExpiresAt = 0;
        GuildChanged?.Invoke();
    }
}
