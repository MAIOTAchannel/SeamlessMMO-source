// クライアント ↔ Gateway のクエスト制御パケット（ガント 45〜49 番 / docs/quest-system-spec.md 第 9 章）。
//
// NetPacketProcessor のハッシュは型の FullName ベースのため、backend 側と同じくグローバル名前空間へ置く。
// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更すること。
//
// ゾーンサーバー側にも同名の型を定義するとアセンブリ間で名前が衝突するため、
// クライアント ↔ Gateway のパケットはこのファイル（Seamless.Client）にだけ置く。

/// <summary>クライアントがクエストの受注を要求します。</summary>
public sealed class QuestAcceptRequestPacket : IClientProgressCommandPacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントが受注中クエストの放棄を要求します。</summary>
public sealed class QuestAbandonRequestPacket : IClientProgressCommandPacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントが達成済みクエストの報酬受取を要求します。</summary>
public sealed class QuestClaimRequestPacket : IClientProgressCommandPacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>
/// Gateway がクエスト 1 件の状態をクライアントへ配信します。
/// 直後に <see cref="ObjectiveCount"/> 件の <see cref="QuestObjectiveStatePacket"/> が続きます。
/// </summary>
public sealed class QuestStatePacket : IClientQuestProgressStatePacket
{
    public string QuestId { get; set; } = string.Empty;

    /// <summary>QuestStatus の数値（0=Available, 1=Active, 2=Completed, 3=Claimed）。</summary>
    public int Status { get; set; }

    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public int ObjectiveCount { get; set; }
    public long RewardExperience { get; set; }
    public bool CanAccept { get; set; }
    public bool CanAbandon { get; set; } = true;
    public string UnavailableReason { get; set; } = string.Empty;
    public string RequesterNodeId { get; set; } = string.Empty;
    public string NextObjective { get; set; } = string.Empty;
}

/// <summary>Gateway がクエストの目的 1 件分の進行をクライアントへ配信します。</summary>
public sealed class QuestObjectiveStatePacket : IClientQuestProgressStatePacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ObjectiveIndex { get; set; }
    public string Description { get; set; } = string.Empty;
    public long Progress { get; set; }
    public long Required { get; set; }
}

/// <summary>Gateway が報酬の確定をクライアントへ通知します。</summary>
public sealed class QuestRewardGrantedPacket
{
    public string QuestId { get; set; } = string.Empty;
    public long Experience { get; set; }
    public long TotalExperience { get; set; }
}
