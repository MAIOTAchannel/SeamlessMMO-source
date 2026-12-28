// クライアント ↔ Gateway のステータス制御パケット（docs/status-system-spec.md 第 6 章）。
//
// NetPacketProcessor のハッシュは型の FullName ベースのため、backend 側と同じくグローバル名前空間へ置く。
// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更すること。
// ステータス値は表示専用だが、職だけはクライアントから変更を要求できる。

/// <summary>クライアントが職の変更を要求します。</summary>
public sealed class CharacterClassChangeRequestPacket : IClientProgressCommandPacket
{
    /// <summary>設定する職（CharacterClass の数値）。</summary>
    public int Class { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がプレイヤーのステータスをクライアントへ配信します。</summary>
public sealed class StatusStatePacket : IClientStatusProgressStatePacket
{
    public int Level { get; set; }
    public long Experience { get; set; }
    public long ExperienceToNextLevel { get; set; }
    public int UnspentSkillPoints { get; set; }
    public int MaxHealth { get; set; }

    /// <summary>
    /// 現在 HP。ゾーンサーバーが Gateway へ報告した値。
    ///
    /// クライアント側のエンティティから読むと、被弾するまで EntityHealth が付かず、
    /// ゾーン移動直後も自分のエンティティが居ないため取れない。サーバーから配る。
    /// </summary>
    public int CurrentHealth { get; set; }

    /// <summary>最大 MP。レベルから決まります。</summary>
    public int MaxMana { get; set; }

    /// <summary>現在 MP。消費する仕組みがまだ無いので最大値と同じ。</summary>
    public int CurrentMana { get; set; }

    public int Attack { get; set; }

    /// <summary>職（CharacterClass の数値）。</summary>
    public int Class { get; set; }
}
