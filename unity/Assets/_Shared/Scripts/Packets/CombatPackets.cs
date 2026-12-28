namespace NetworkPackets.Combat
{
    /// <summary>受理済みアクションの種類。クライアントはこの値を見た目の演出だけに使用する。</summary>
    public enum CombatActionKind
    {
        Attack = 0,
        Dodge = 1,
        Guard = 2,
        Heal = 3,
    }

    /// <summary>
    /// C to S: クライアントから送信される、エンティティの攻撃要求を表すパケットクラス。
    /// 方向は水平化済み（DirY は通常 0 想定）のワールド空間ベクトル。
    /// </summary>
    public class AttackRequestPacket
    {
        public int EntityId { get; set; }
        public float DirX { get; set; }
        public float DirY { get; set; }
        public float DirZ { get; set; }
    }

    /// <summary>C to S: プレイヤーが指定方向へ回避する要求。</summary>
    public class DodgeRequestPacket
    {
        public int EntityId { get; set; }
        public float DirX { get; set; }
        public float DirY { get; set; }
        public float DirZ { get; set; }
    }

    /// <summary>S to C: サーバーが受理した戦闘アクション。可視な全クライアントで演出を同期する。</summary>
    public class CombatActionAcceptedPacket
    {
        public int EntityId { get; set; }
        public int ActionKind { get; set; }
        public float DirX { get; set; }
        public float DirY { get; set; }
        public float DirZ { get; set; }
    }

    /// <summary>
    /// S to C: エンティティの HP の現在値。新規に可視化されたときと、HP が変化したときにのみ送る。
    /// 定期配信はしない。
    /// </summary>
    public class EntityHealthPacket
    {
        public int EntityId { get; set; }
        public int CurrentHealth { get; set; }
        public int MaxHealth { get; set; }
    }

    /// <summary>
    /// S to C: 被弾の通知。被弾演出のトリガーに使う。HP の確定値は <see cref="RemainingHealth"/>。
    /// </summary>
    public class EntityDamagedPacket
    {
        public int EntityId { get; set; }
        public int AttackerEntityId { get; set; }
        public int Amount { get; set; }
        public int RemainingHealth { get; set; }
    }

    /// <summary>
    /// S to C: 撃破の通知。実体の削除は別途 DespawnEntityPacket が担う。
    /// </summary>
    public class EntityDiedPacket
    {
        public int EntityId { get; set; }
        public int KillerEntityId { get; set; }
    }

    /// <summary>守護者の固定方向攻撃の予兆開始。時刻は Zone の単調 server time です。</summary>
    public class GuardianTelegraphStartPacket
    {
        public int EntityId { get; set; }
        /// <summary>Gateway が現在の zone binding と照合する、Zone process 起動単位の不透明 ID。</summary>
        public string BootLifecycleId { get; set; } = string.Empty;
        public int SpawnGeneration { get; set; }
        public long ActionId { get; set; }
        public float ServerStartedAt { get; set; }
        public float ServerReleasesAt { get; set; }
        /// <summary>Zone が送信時に計算した予兆全長と残時間。Client clock と server clock は比較しない。</summary>
        public float DurationSeconds { get; set; }
        public float RemainingSeconds { get; set; }
        public float OriginX { get; set; }
        public float OriginY { get; set; }
        public float OriginZ { get; set; }
        public float DirectionX { get; set; }
        public float DirectionY { get; set; }
        public float DirectionZ { get; set; }
        public float Range { get; set; }
        public float HalfAngleDegrees { get; set; }
    }

    /// <summary>守護者の固定方向攻撃が解放されたことを通知します。</summary>
    public sealed class GuardianTelegraphReleasePacket
    {
        public int EntityId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public int SpawnGeneration { get; set; }
        public long ActionId { get; set; }
        public float ServerReleasedAt { get; set; }
        public float ServerStartedAt { get; set; }
        public float ServerPlannedReleaseAt { get; set; }
        public float OriginX { get; set; }
        public float OriginY { get; set; }
        public float OriginZ { get; set; }
        public float DirectionX { get; set; }
        public float DirectionY { get; set; }
        public float DirectionZ { get; set; }
        public float Range { get; set; }
        public float HalfAngleDegrees { get; set; }
    }

    /// <summary>死亡・帰還・対象消失などで予兆を明示的に取り消します。</summary>
    public sealed class GuardianTelegraphCancelPacket
    {
        public int EntityId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public int SpawnGeneration { get; set; }
        public long ActionId { get; set; }
        public float ServerStartedAt { get; set; }
        public float ServerPlannedReleaseAt { get; set; }
        public float ServerCancelledAt { get; set; }
        public float OriginX { get; set; }
        public float OriginY { get; set; }
        public float OriginZ { get; set; }
        public float DirectionX { get; set; }
        public float DirectionY { get; set; }
        public float DirectionZ { get; set; }
        public float Range { get; set; }
        public float HalfAngleDegrees { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    /// <summary>途中参加・再可視化時に送る守護者予兆の authoritative snapshot です。</summary>
    public sealed class GuardianTelegraphSnapshotPacket
    {
        public int EntityId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public int SpawnGeneration { get; set; }
        public long ActionId { get; set; }
        public float ServerStartedAt { get; set; }
        public float ServerReleasesAt { get; set; }
        public float DurationSeconds { get; set; }
        public float RemainingSeconds { get; set; }
        public float OriginX { get; set; }
        public float OriginY { get; set; }
        public float OriginZ { get; set; }
        public float DirectionX { get; set; }
        public float DirectionY { get; set; }
        public float DirectionZ { get; set; }
        public float Range { get; set; }
        public float HalfAngleDegrees { get; set; }
        public bool IsActive { get; set; }
    }

    /// <summary>
    /// Development/Test ビルドの VS-00 ハーネスだけが使う自己死亡要求です。
    /// 通常の戦闘経路を置き換えず、サーバー側で build/明示起動フラグ/接続済みセッションを
    /// すべて検証できた場合にだけ受理されます。
    /// </summary>
    public sealed class DevelopmentSelfDeathRequestPacket
    {
        public int EntityId { get; set; }
    }

    /// <summary>
    /// Development/Test の実機ハーネスが、現在 Zone が権威として持つ状態を採取する要求です。
    /// </summary>
    public sealed class DevelopmentScenarioProbeRequestPacket
    {
        public int EntityId { get; set; }
    }

    /// <summary>
    /// Development/Test の実機ハーネスへ返すサーバー権威スナップショットです。
    /// 本番クライアントはこのパケットを送信・利用しません。
    /// </summary>
    public sealed class DevelopmentScenarioProbePacket
    {
        public int EntityId { get; set; }
        public int ZoneId { get; set; }
        public float PositionX { get; set; }
        public float PositionY { get; set; }
        public float PositionZ { get; set; }
        /// <summary>接地 anchor と照合するための Collider 下端（player transform 中心とは別）。</summary>
        public float FootX { get; set; }
        public float FootY { get; set; }
        public float FootZ { get; set; }
        public int CurrentHealth { get; set; }
        public int MaxHealth { get; set; }
        public bool HasGuard { get; set; }
        public int BarrierAmount { get; set; }
        public bool HasCounterStance { get; set; }
        public bool IsPendingRespawn { get; set; }
    }
}
