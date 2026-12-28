// クライアント ↔ Gateway のスキル制御パケット（docs/skill-system-spec.md 第 7 章）。
//
// NetPacketProcessor のハッシュは型の FullName ベースのため、backend 側と同じくグローバル名前空間へ置く。
// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更すること。

/// <summary>クライアントがスキルの使用を要求します。</summary>
public sealed class SkillUseRequestPacket
{
    public string SkillId { get; set; } = string.Empty;
}

public sealed class SkillUnlockRequestPacket : IClientProgressCommandPacket
{
    public string SkillId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がスキル 1 件の状態をクライアントへ配信します。</summary>
public sealed class SkillStatePacket : IClientSkillProgressStatePacket
{
    public string SkillId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int RequiredLevel { get; set; }
    public int PointCost { get; set; }
    public string ParentSkillId { get; set; } = string.Empty;
    public int TreeRow { get; set; }
    public int TreeColumn { get; set; }
    public float CooldownSeconds { get; set; }

    /// <summary>レベル条件を満たしているか。</summary>
    public bool IsUnlocked { get; set; }
    public bool IsLearned { get; set; }
    public bool CanUnlock { get; set; }

    /// <summary>配信時点でのクールダウン残り秒。0 なら使用できる。</summary>
    public float RemainingCooldownSeconds { get; set; }
}

/// <summary>クライアントがスキルバーのスロットへの割り当てを要求します。</summary>
public sealed class SkillLoadoutAssignRequestPacket : IClientProgressCommandPacket
{
    /// <summary>スロット番号（0 起点）。</summary>
    public int Slot { get; set; }

    /// <summary>割り当てるスキル ID。空文字なら解除を意味します。</summary>
    public string SkillId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がスキルバーのスロット 1 件分をクライアントへ配信します。</summary>
public sealed class SkillLoadoutStatePacket : IClientSkillProgressStatePacket
{
    /// <summary>スロット番号（0 起点）。</summary>
    public int Slot { get; set; }

    /// <summary>そのスロットのスキル ID。空文字は未割り当て。</summary>
    public string SkillId { get; set; } = string.Empty;
}
