// クライアント ↔ Gateway のギルド制御パケット（docs/guild-system-spec.md 第 6 章）。
//
// NetPacketProcessor のハッシュは型の FullName ベースのため、backend 側と同じくグローバル名前空間へ置く。
// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更すること。

/// <summary>クライアントがギルドの設立を要求します。</summary>
public sealed class GuildCreateRequestPacket
{
}

/// <summary>クライアントが他プレイヤーの勧誘を要求します。</summary>
public sealed class GuildInviteRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが届いている勧誘へ応答します。</summary>
public sealed class GuildInviteResponsePacket
{
    public string GuildId { get; set; } = string.Empty;
    public bool Accept { get; set; }
}

/// <summary>クライアントがギルドからの脱退を要求します。</summary>
public sealed class GuildLeaveRequestPacket
{
}

/// <summary>マスターがメンバーの除名を要求します。</summary>
public sealed class GuildKickRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが勧誘候補の再取得を要求します。</summary>
public sealed class GuildCandidateRequestPacket
{
}

/// <summary>Gateway が勧誘の到着をクライアントへ通知します。</summary>
public sealed class GuildInvitePacket
{
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public int ExpiresInSec { get; set; }
}

/// <summary>
/// Gateway がギルドの要約をクライアントへ配信します。
/// 直後に MemberCount 件の GuildMemberStatePacket が続きます。MemberCount = 0 は未所属／解散を表します。
/// </summary>
public sealed class GuildStatePacket
{
    public string GuildId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string MasterUserId { get; set; } = string.Empty;
    public int MemberCount { get; set; }
}

/// <summary>Gateway がギルドメンバー 1 名分の状態をクライアントへ配信します。</summary>
public sealed class GuildMemberStatePacket
{
    public string GuildId { get; set; } = string.Empty;
    public int MemberIndex { get; set; }
    public string UserId { get; set; } = string.Empty;

    /// <summary>そのメンバーが今いるゾーン名。</summary>
    public string ZoneName { get; set; } = string.Empty;

    public bool IsMaster { get; set; }
    public bool IsOnline { get; set; }
}

/// <summary>Gateway が勧誘候補 1 名分をクライアントへ配信します。</summary>
public sealed class GuildCandidatePacket
{
    public int CandidateIndex { get; set; }
    public int CandidateCount { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
}

// -----------------------------------------------------------------------------
// Remote guild protocol v2.  These types deliberately coexist with the legacy
// Guild* wire types above; no legacy layout is repurposed.
// backend/gateway/GatewayServer/GatewayControlPackets.cs と property 順・型・default を一致させる。
// -----------------------------------------------------------------------------

public sealed class GuildCreateRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class GuildAcceptInviteRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public long InviteRevision { get; set; }
}

public sealed class GuildLeaveRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
}

public sealed class GuildKickRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
    public string TargetUserId { get; set; } = string.Empty;
}

public sealed class GuildInviteRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string TargetUserId { get; set; } = string.Empty;
}

public sealed class GuildDeclineInviteRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string GuildId { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public long InviteRevision { get; set; }
}

public sealed class GuildInviteDelivery2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public long InviteRevision { get; set; }
    public int ExpiresInSec { get; set; }
}

public sealed class GuildState2BeginPacket
{
    public int ProtocolVersion { get; set; } = 2;
    public long BatchSequence { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string Name { get; set; } = string.Empty;
    public string MasterUserId { get; set; } = string.Empty;
    public int MemberCount { get; set; }
    public string SourceOperationId { get; set; } = string.Empty;
}

public sealed class GuildState2MemberPacket
{
    public int ProtocolVersion { get; set; } = 2;
    public long BatchSequence { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public int MemberIndex { get; set; }
    public long JoinOrder { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
}

public sealed class GuildState2EndPacket
{
    public int ProtocolVersion { get; set; } = 2;
    public long BatchSequence { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public int MemberCount { get; set; }
    public string SourceOperationId { get; set; } = string.Empty;
}

public sealed class GuildTerminal2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string Message { get; set; } = string.Empty;
}
