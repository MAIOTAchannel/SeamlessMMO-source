using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

/// <summary>
/// プレイヤーの職。サーバーの CharacterClass と数値を一致させる。
///
/// 現時点では表示上の肩書きだけで、ステータスにもスキルにも影響しない。
/// </summary>
public enum ClientCharacterClass
{
    /// <summary>初期値。職を選んでいない状態。</summary>
    Adventurer = 0,
    Warrior = 1,
    Mage = 2,
    Ranger = 3,
}

/// <summary>クライアントが表示に使う、パーティメンバー 1 名分の状態。すべてサーバーから配信された値。</summary>
public sealed class ClientPartyMember
{
    public string UserId = string.Empty;

    /// <summary>そのメンバーが今いるゾーン名。別ゾーンでも関係が切れないことを示す表示に使う。</summary>
    public string ZoneName = string.Empty;

    public bool IsLeader;
    public bool IsOnline;

    /// <summary>現在 HP。ゾーンからの報告が未着なら 0。</summary>
    public int CurrentHealth;

    /// <summary>最大 HP。0 なら未受信。</summary>
    public int MaxHealth;

    /// <summary>現在 MP。</summary>
    public int CurrentMana;

    /// <summary>最大 MP。0 なら未受信。</summary>
    public int MaxMana;

    /// <summary>職。</summary>
    public ClientCharacterClass Class;
}

/// <summary>クライアントが表示に使う、招待候補 1 名分。</summary>
public sealed class ClientPartyCandidate
{
    public string UserId = string.Empty;
    public string ZoneName = string.Empty;
}

/// <summary>
/// パーティの編成・招待・候補一覧をサーバーから受け取って保持し、各種要求を送るクライアント側システム（ガント 51 番）。
///
/// クエストと同じく、判定は一切行わず**サーバーが配信した値だけを保持**する。
/// 仕様は docs/party-system-spec.md 第 6 章に対応する。
/// </summary>
public class ClientPartySystem : MonoBehaviour, INetworkPacketHandler
{
    private readonly List<ClientPartyMember> _members = new();
    private readonly List<ClientPartyCandidate> _candidates = new();

    /// <summary>所属中のパーティ ID。未所属なら空文字。</summary>
    public string PartyId { get; private set; } = string.Empty;

    /// <summary>リーダーの UserId。未所属なら空文字。</summary>
    public string LeaderUserId { get; private set; } = string.Empty;

    /// <summary>どこかのパーティに所属しているか。</summary>
    public bool HasParty => _members.Count > 0;

    /// <summary>届いている招待のパーティ ID。無ければ空文字。</summary>
    public string PendingInvitePartyId { get; private set; } = string.Empty;

    /// <summary>届いている招待の送信者。</summary>
    public string PendingInviteFromUserId { get; private set; } = string.Empty;

    /// <summary>現在のメンバー一覧（index 順）。</summary>
    public IReadOnlyList<ClientPartyMember> Members => _members;

    /// <summary>現在の招待候補一覧（index 順）。</summary>
    public IReadOnlyList<ClientPartyCandidate> Candidates => _candidates;

    /// <summary>編成・招待・候補のいずれかが変化したときに発火します。</summary>
    public event Action PartyChanged;

    /// <summary>
    /// シーンロード後、Client が存在し ClientPartySystem が未追加であれば Client の GameObject へ自己追加します。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientPartySystem>() != null)
            return;

        client.gameObject.AddComponent<ClientPartySystem>();
    }

    private void Awake() => RegisterWithNetworkManager();

    private void Start() => RegisterWithNetworkManager();

    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Client>()?.AddPacketHandler(this);
    }

    /// <summary>
    /// 編成・招待・候補の配信を、それぞれの反映処理へ割り当てます。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<PartyStatePacket>(OnPartyState);
        processor.SubscribeReusable<PartyMemberStatePacket>(OnPartyMemberState);
        processor.SubscribeReusable<PartyInvitePacket>(OnPartyInvite);
        processor.SubscribeReusable<PartyCandidatePacket>(OnPartyCandidate);
    }

    // -------------------------------------------------------------------------
    // 受信
    // -------------------------------------------------------------------------

    private void OnPartyState(PartyStatePacket packet)
    {
        int count = Mathf.Max(0, packet.MemberCount);

        if (count == 0)
        {
            // メンバー 0 件は「解散」または「自分は所属していない」を表す。
            PartyId = string.Empty;
            LeaderUserId = string.Empty;
            _members.Clear();
            PartyChanged?.Invoke();
            return;
        }

        PartyId = packet.PartyId;
        LeaderUserId = packet.LeaderUserId;

        while (_members.Count < count)
            _members.Add(new ClientPartyMember());
        while (_members.Count > count)
            _members.RemoveAt(_members.Count - 1);

        PartyChanged?.Invoke();
    }

    private void OnPartyMemberState(PartyMemberStatePacket packet)
    {
        // 既に解散済み・別パーティの明細が遅れて届いた場合は捨てる。
        if (!string.Equals(packet.PartyId, PartyId, StringComparison.Ordinal))
            return;

        if (packet.MemberIndex < 0 || packet.MemberIndex >= _members.Count)
            return;

        ClientPartyMember member = _members[packet.MemberIndex];
        member.UserId = packet.UserId;
        member.ZoneName = packet.ZoneName;
        member.IsLeader = packet.IsLeader;
        member.IsOnline = packet.IsOnline;
        member.CurrentHealth = packet.CurrentHealth;
        member.MaxHealth = packet.MaxHealth;
        member.CurrentMana = packet.CurrentMana;
        member.MaxMana = packet.MaxMana;
        member.Class = ToCharacterClass(packet.Class);

        PartyChanged?.Invoke();
    }

    /// <summary>
    /// 配信された数値を職へ変換します。知らない値は初期値として扱い、
    /// サーバーが職を増やしても古いクライアントが落ちないようにします。
    /// </summary>
    /// <param name="value">配信された数値。</param>
    /// <returns>対応する職。</returns>
    private static ClientCharacterClass ToCharacterClass(int value)
        => Enum.IsDefined(typeof(ClientCharacterClass), value)
            ? (ClientCharacterClass)value
            : ClientCharacterClass.Adventurer;

    private void OnPartyInvite(PartyInvitePacket packet)
    {
        PendingInvitePartyId = packet.PartyId;
        PendingInviteFromUserId = packet.FromUserId;
        Debug.Log($"[ClientPartySystem] Party invite from {packet.FromUserId} (expires in {packet.ExpiresInSec}s)");
        PartyChanged?.Invoke();
    }

    private void OnPartyCandidate(PartyCandidatePacket packet)
    {
        int count = Mathf.Max(0, packet.CandidateCount);

        while (_candidates.Count < count)
            _candidates.Add(new ClientPartyCandidate());
        while (_candidates.Count > count)
            _candidates.RemoveAt(_candidates.Count - 1);

        // CandidateIndex = -1 は「候補が 0 件になった」ことだけを伝えるパケット。
        if (packet.CandidateIndex >= 0 && packet.CandidateIndex < _candidates.Count)
        {
            ClientPartyCandidate candidate = _candidates[packet.CandidateIndex];
            candidate.UserId = packet.UserId;
            candidate.ZoneName = packet.ZoneName;
        }

        PartyChanged?.Invoke();
    }

    // -------------------------------------------------------------------------
    // 送信
    // -------------------------------------------------------------------------

    /// <summary>候補一覧の N 番目を招待します。</summary>
    /// <param name="candidateIndex">候補の並び順。</param>
    public void RequestInviteCandidate(int candidateIndex)
    {
        if (candidateIndex < 0 || candidateIndex >= _candidates.Count)
            return;

        SendRequest(new PartyInviteRequestPacket { TargetUserId = _candidates[candidateIndex].UserId });
    }

    /// <summary>届いている招待へ応答します。</summary>
    /// <param name="accept">承諾する場合は <c>true</c>。</param>
    public void RespondToInvite(bool accept)
    {
        if (string.IsNullOrEmpty(PendingInvitePartyId))
            return;

        SendRequest(new PartyInviteResponsePacket { PartyId = PendingInvitePartyId, Accept = accept });

        // 応答したら手元の招待は消す。結果は編成の配信で確定する。
        PendingInvitePartyId = string.Empty;
        PendingInviteFromUserId = string.Empty;
        PartyChanged?.Invoke();
    }

    /// <summary>パーティから抜けます。</summary>
    public void RequestLeave()
    {
        if (HasParty)
            SendRequest(new PartyLeaveRequestPacket());
    }

    /// <summary>メンバー一覧の N 番目を追放します（リーダーのみ有効。判定はサーバー側）。</summary>
    /// <param name="memberIndex">メンバーの並び順。</param>
    public void RequestKickMember(int memberIndex)
    {
        if (memberIndex < 0 || memberIndex >= _members.Count)
            return;

        SendRequest(new PartyKickRequestPacket { TargetUserId = _members[memberIndex].UserId });
    }

    /// <summary>招待候補の再取得を要求します。</summary>
    public void RequestCandidates() => SendRequest(new PartyCandidateRequestPacket());

    private void SendRequest<T>(T packet) where T : class, new()
    {
        Client client = FindFirstObjectByType<Client>();
        NetPeer gatewayPeer = client != null ? client.NetManager?.FirstPeer : null;
        if (client == null || gatewayPeer == null)
        {
            Debug.LogWarning("[ClientPartySystem] Gateway へ未接続のため、パーティ要求を送れません。");
            return;
        }

        client.SendControlPacket(gatewayPeer, packet);
    }
}
