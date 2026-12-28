// クライアント ↔ Gateway のパーティ制御パケット（ガント 50〜52 番 / docs/party-system-spec.md 第 5 章）。
//
// NetPacketProcessor のハッシュは型の FullName ベースのため、backend 側と同じくグローバル名前空間へ置く。
// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更すること。
// パーティはゾーンをまたぐ関係で、ゾーンサーバーは一切関与しないため、定義はここ（Seamless.Client）だけに置く。

/// <summary>クライアントが他プレイヤーの招待を要求します。</summary>
public sealed class PartyInviteRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが届いている招待へ応答します。</summary>
public sealed class PartyInviteResponsePacket
{
    public string PartyId { get; set; } = string.Empty;
    public bool Accept { get; set; }
}

/// <summary>クライアントがパーティからの脱退を要求します。</summary>
public sealed class PartyLeaveRequestPacket
{
}

/// <summary>リーダーがメンバーの追放を要求します。</summary>
public sealed class PartyKickRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが招待候補の再取得を要求します。</summary>
public sealed class PartyCandidateRequestPacket
{
}

/// <summary>Gateway が招待の到着をクライアントへ通知します。</summary>
public sealed class PartyInvitePacket
{
    public string PartyId { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public int ExpiresInSec { get; set; }
}

/// <summary>
/// Gateway がパーティ編成の要約をクライアントへ配信します。
/// 直後に <see cref="MemberCount"/> 件の <see cref="PartyMemberStatePacket"/> が続きます。
/// <see cref="MemberCount"/> = 0 は解散（または所属なし）を表します。
/// </summary>
public sealed class PartyStatePacket
{
    public string PartyId { get; set; } = string.Empty;
    public string LeaderUserId { get; set; } = string.Empty;
    public int MemberCount { get; set; }
}

/// <summary>Gateway がパーティメンバー 1 名分の状態をクライアントへ配信します。</summary>
public sealed class PartyMemberStatePacket
{
    public string PartyId { get; set; } = string.Empty;
    public int MemberIndex { get; set; }
    public string UserId { get; set; } = string.Empty;

    /// <summary>そのメンバーが今いるゾーン名。別ゾーンでも関係が切れないことを示すために配信されます。</summary>
    public string ZoneName { get; set; } = string.Empty;

    public bool IsLeader { get; set; }
    public bool IsOnline { get; set; }

    /// <summary>現在 HP。ゾーンサーバーからの報告が未着なら 0。</summary>
    public int CurrentHealth { get; set; }

    /// <summary>最大 HP。レベルから決まります。</summary>
    public int MaxHealth { get; set; }

    /// <summary>現在 MP。消費する仕組みがまだ無いので最大値と同じです。</summary>
    public int CurrentMana { get; set; }

    /// <summary>最大 MP。レベルから決まります。</summary>
    public int MaxMana { get; set; }

    /// <summary>職（<see cref="ClientCharacterClass"/> の数値）。</summary>
    public int Class { get; set; }
}

/// <summary>Gateway が招待候補 1 名分をクライアントへ配信します。</summary>
public sealed class PartyCandidatePacket
{
    /// <summary>候補の並び順。候補が 0 件であることを伝える場合は -1。</summary>
    public int CandidateIndex { get; set; }

    public int CandidateCount { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
}
