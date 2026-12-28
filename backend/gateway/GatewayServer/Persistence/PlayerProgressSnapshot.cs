using System;
using System.Collections.Generic;

namespace GatewayServer.Persistence
{
    /// <summary>
    /// 永続化する 1 ユーザー分の進行データ（docs/system-gap-analysis.md 4.5）。
    ///
    /// 各サービスの内部表現をそのまま保存すると、実装を変えるたびに保存済みデータが読めなくなる。
    /// そこでサービスごとに Export / Import 用の DTO を定義し、保存形式をサービス実装から切り離す。
    /// フィールドを増やすときは既定値を持たせ、古い保存データをそのまま読めるようにすること。
    /// 意味を変える／削除する場合は <see cref="CurrentSchemaVersion"/> を上げ、
    /// <c>SqlitePlayerProgressStore.Migrate</c> に変換を追加する。
    /// </summary>
    internal sealed record PlayerProgressSnapshot
    {
        /// <summary>現在のスキーマ版。</summary>
        public const int CurrentSchemaVersion = 2;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public StatusStateDto Status { get; init; } = new();
        public InventoryStateDto Inventory { get; init; } = new();
        public QuestStateDto Quests { get; init; } = new();
        public SkillStateDto Skills { get; init; } = new();
        public CompendiumStateDto Compendium { get; init; } = new();

        /// <summary>
        /// 冒険導線にだけ必要な、再入補正・地点操作の再送防止状態。
        /// 既存の保存には存在しない任意フィールドなので、schema version を上げず既定値で読む。
        /// 実際の受理規則は <see cref="AdventureOperationStateMachine"/> に集約する。
        /// </summary>
        public AdventureProgressStateDto Adventure { get; init; } = new();
    }

    /// <summary>レベル・経験値・職（docs/status-system-spec.md）。</summary>
    internal sealed record StatusStateDto
    {
        public int Level { get; init; } = 1;
        public int Experience { get; init; }
        public int UnspentSkillPoints { get; init; }

        /// <summary><see cref="CharacterClass"/> の数値。未知の値は Adventurer として読む。</summary>
        public int CharacterClass { get; init; }
    }

    /// <summary>インベントリ・装備・所持金（docs/item-inventory-system-spec.md）。</summary>
    internal sealed record InventoryStateDto
    {
        /// <summary>スロット番号順ではなく、中身のあるスロットだけを保存する。</summary>
        public IReadOnlyList<InventorySlotDto> Slots { get; init; } = Array.Empty<InventorySlotDto>();

        /// <summary><see cref="EquipmentSlot"/> の数値 → アイテム ID。</summary>
        public IReadOnlyList<EquipmentSlotDto> Equipment { get; init; } = Array.Empty<EquipmentSlotDto>();

        public int Gold { get; init; }

        /// <summary>一度でも所持金を初期化したか。false なら次回ロード時に初期所持金を配る。</summary>
        public bool IsInitialized { get; init; }
    }

    internal sealed record InventorySlotDto
    {
        public int SlotIndex { get; init; }
        public string StackId { get; init; } = string.Empty;
        public string ItemId { get; init; } = string.Empty;
        public int Count { get; init; }
    }

    internal sealed record EquipmentSlotDto
    {
        public int Slot { get; init; }
        public string StackId { get; init; } = string.Empty;
        public string ItemId { get; init; } = string.Empty;
    }

    /// <summary>クエスト進行（docs/quest-system-spec.md）。</summary>
    internal sealed record QuestStateDto
    {
        public IReadOnlyList<QuestProgressDto> Quests { get; init; } = Array.Empty<QuestProgressDto>();

        /// <summary>受取済み報酬経験値の累計。</summary>
        public int ClaimedExperience { get; init; }

        /// <summary>
        /// spawn 単位で確定済みの守護者撃破操作キー。再送・再接続後にも同じ撃破の
        /// 本体 EXP と Active 目的を二重適用しないため、クエスト状態と一緒に保存する。
        /// 新規保存では <see cref="GuardianKillSpawnLedgers"/> を使う。旧 JSON を読む migration
        /// 専用に残し、4096 回以上の spawn churn をこの配列へ再び積まない。
        /// </summary>
        public IReadOnlyList<string> GuardianKillOperationKeys { get; init; } = Array.Empty<string>();

        /// <summary>
        /// producer stream ごとの guardian sequence watermark。連続済み watermark と上限付きの
        /// 欠番・最近の結果だけを保持し、entity/killer/rebind を durable identity に含めない。
        /// </summary>
        public IReadOnlyList<GuardianKillSpawnLedgerDto> GuardianKillSpawnLedgers { get; init; } =
            Array.Empty<GuardianKillSpawnLedgerDto>();
    }

    internal sealed record GuardianKillSpawnLedgerDto
    {
        public string ZoneInstanceId { get; init; } = string.Empty;
        public int EnemyEntityId { get; init; }
        public int KillerEntityId { get; init; } = -1;
        /// <summary>このキーが最後に確定した UTC Unix milliseconds。診断・旧形式 migration 用であり、watermark を expiry/LRU しない。</summary>
        public long LastTouchedUnixMilliseconds { get; init; }
        public long ContiguousSpawnGeneration { get; init; }
        public IReadOnlyList<long> PendingOutOfOrderSpawnGenerations { get; init; } = Array.Empty<long>();
        public IReadOnlyList<long> RecentResultSpawnGenerations { get; init; } = Array.Empty<long>();
    }

    internal sealed record QuestProgressDto
    {
        public string QuestId { get; init; } = string.Empty;

        /// <summary><see cref="QuestStatus"/> の数値。</summary>
        public int Status { get; init; }

        /// <summary>目的ごとの達成数。カタログの目的数と合わない場合は前から詰めて読む。</summary>
        public IReadOnlyList<int> ObjectiveCounts { get; init; } = Array.Empty<int>();
    }

    /// <summary>
    /// 習得済みスキルとロードアウト（docs/skill-system-spec.md）。
    /// クールダウンの残りは意図的に保存しない。プロセス再起動をまたいでクールダウンを
    /// 引き継ぐ必要は無く、保存すると時計のずれでロックされ続ける事故が起きうるため。
    /// </summary>
    internal sealed record SkillStateDto
    {
        public IReadOnlyList<string> LearnedSkillIds { get; init; } = Array.Empty<string>();

        /// <summary>スロット順のスキル ID。空文字は未設定。</summary>
        public IReadOnlyList<string> Loadout { get; init; } = Array.Empty<string>();
    }

    /// <summary>図鑑の発見状況と撃破数。</summary>
    internal sealed record CompendiumStateDto
    {
        public IReadOnlyList<string> DiscoveredItemIds { get; init; } = Array.Empty<string>();
        public IReadOnlyList<EnemyKillCountDto> Kills { get; init; } = Array.Empty<EnemyKillCountDto>();
    }

    internal sealed record EnemyKillCountDto
    {
        public string EnemyId { get; init; } = string.Empty;
        public int Count { get; init; }
    }

    /// <summary>
    /// 冒険導線のユーザー単位の保存状態。
    /// Zone 全体の敵撃破 sequence はここへ混ぜない。これは Gateway が発行する、ユーザーごとの
    /// operation permit sequence 専用の状態である。
    /// </summary>
    internal sealed record AdventureProgressStateDto
    {
        /// <summary>
        /// trail 導線の一回限り復旧が適用済みかを示す版。0 は旧セーブまたは未適用。
        /// </summary>
        public int TrailRecoveryVersion { get; init; }

        /// <summary>ユーザー個人に属する地点等のクールダウン。</summary>
        public IReadOnlyList<AdventureCooldownDto> PersonalCooldowns { get; init; } =
            Array.Empty<AdventureCooldownDto>();

        /// <summary>
        /// permit epoch ごとの最後に永続確定した operation sequence。
        /// 台帳を切り詰めても watermark は残し、古い操作を再適用させない。
        /// </summary>
        public IReadOnlyList<AdventurePermitWatermarkDto> PermitWatermarks { get; init; } =
            Array.Empty<AdventurePermitWatermarkDto>();

        /// <summary>
        /// 再送へ同じ終端応答を返すための、上限付きの最近の操作結果台帳。
        /// </summary>
        public IReadOnlyList<AdventureOperationResultDto> RecentOperationResults { get; init; } =
            Array.Empty<AdventureOperationResultDto>();
    }

    /// <summary>個人クールダウンの保存値。時刻はタイムゾーンに依存しない Unix milliseconds。</summary>
    internal sealed record AdventureCooldownDto
    {
        public string CooldownId { get; init; } = string.Empty;
        public long AvailableAtUnixMilliseconds { get; init; }
    }

    /// <summary>同一ユーザーの permit epoch 内で確定済みの sequence watermark。</summary>
    internal sealed record AdventurePermitWatermarkDto
    {
        public long PermitEpoch { get; init; }
        public long LastTerminalSequence { get; init; }
    }

    /// <summary>保存済み操作に対する再送結果。fingerprint は sequence の内容すり替え検出に使う。</summary>
    internal sealed record AdventureOperationResultDto
    {
        public long PermitEpoch { get; init; }
        public long Sequence { get; init; }
        public string Fingerprint { get; init; } = string.Empty;
        public bool Succeeded { get; init; }
        public string ResultCode { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// 旧形式のギルドレジストリ。既存 DB の一度きりの移行を読むためだけに残す。
    /// 新しい保存経路でこの型を書き戻すと、別ギルド同士が同じ revision を奪い合う状態へ戻る。
    /// </summary>
    internal sealed record GuildRegistrySnapshot
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public IReadOnlyList<GuildDto> Guilds { get; init; } = Array.Empty<GuildDto>();
    }

    internal sealed record GuildDto
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string GuildId { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string MasterUserId { get; init; } = string.Empty;

        /// <summary>加入順のメンバー UserId。マスターを含む。</summary>
        public IReadOnlyList<string> MemberUserIds { get; init; } = Array.Empty<string>();
    }
}
