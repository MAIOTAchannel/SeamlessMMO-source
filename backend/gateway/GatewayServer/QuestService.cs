namespace GatewayServer
{
    /// <summary>クエストの進行状態。数値はそのままクライアントへ配信する。</summary>
    internal enum QuestStatus
    {
        /// <summary>受注可能。</summary>
        Available = 0,
        /// <summary>受注中。進行が加算される。</summary>
        Active = 1,
        /// <summary>全目的達成。報酬未受取。</summary>
        Completed = 2,
        /// <summary>報酬受取済み。再受注はできない。</summary>
        Claimed = 3,
    }

    /// <summary>受注・放棄・受取の要求に対する結果。</summary>
    internal enum QuestCommandResult
    {
        /// <summary>状態が変化した。</summary>
        Changed = 0,
        /// <summary>クエスト ID がカタログに無い。</summary>
        UnknownQuest = 1,
        /// <summary>現在の状態では実行できない操作。</summary>
        InvalidState = 2,
        /// <summary>同時受注数の上限に達している。</summary>
        TooManyActive = 3,
    }

    /// <summary>クライアントへ配信する 1 目的分の進行。</summary>
    internal readonly record struct QuestObjectiveSnapshot(
        int Index,
        string Description,
        int Progress,
        int Required);

    /// <summary>クライアントへ配信する 1 クエスト分の状態。</summary>
    internal sealed record QuestSnapshot(
        string QuestId,
        QuestStatus Status,
        string Title,
        string Summary,
        int RewardExperience,
        bool CanAccept,
        string UnavailableReason,
        bool CanAbandon,
        string RequesterNodeId,
        string NextObjective,
        IReadOnlyList<QuestObjectiveSnapshot> Objectives);

    /// <summary>
    /// クエストの進行を保持し、ゾーンから報告された事象を受注中クエストの目的へ照合するサービス（ガント 47 番）。
    ///
    /// ゾーンサーバーは「何が起きたか」だけを報告し、判定はすべてここで行う。
    /// 進行の持ち主は SessionId ではなく **UserId** なので、ゾーン移動でも再接続でも進行が途切れない。
    ///
    /// ネットワークには一切触れないため、そのまま単体テストできる。
    /// 仕様は docs/quest-system-spec.md 第 5 章に対応する。
    /// </summary>
    internal sealed class QuestService
    {
        private readonly QuestCatalog _catalog;

        /// <summary>UserId → (QuestId → 進行状態)。</summary>
        private readonly Dictionary<string, Dictionary<string, QuestProgress>> _progressByUserId = new(StringComparer.Ordinal);

        /// <summary>UserId → 受取済み報酬経験値の累計。</summary>
        private readonly Dictionary<string, int> _experienceByUserId = new(StringComparer.Ordinal);

        /// <summary>
        /// UserId → producer identity ごとの spawn generation 台帳。無制限の
        /// operation key HashSet ではなく、連続 watermark と上限付きの欠番・最近結果だけを保存する。
        /// </summary>
        private readonly Dictionary<string, Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger>>
            _guardianKillLedgersByUserId = new(StringComparer.Ordinal);

        internal const int MaximumGuardianOutOfOrderGaps = 64;
        internal const int MaximumGuardianRecentResults = 64;
        /// <summary>ユーザーごとに保存する producer 台帳キーの明示上限。</summary>
        internal const int MaximumGuardianLedgerKeys = 256;

        /// <summary>Guardian kill の outbox ACK 可否を決める、台帳の副作用を持たない事前判定。</summary>
        internal enum GuardianKillAdmission
        {
            Accepted,
            Duplicate,
            DeferredForGapCapacity,
            Invalid,
        }

        public QuestService(QuestCatalog catalog)
        {
            _catalog = catalog;
        }

        /// <summary>カタログにクエストが 1 件も無い場合、クエスト機能は無効とみなす。</summary>
        public bool IsEnabled => _catalog.Quests.Count > 0;

        /// <summary>同時受注数の上限。</summary>
        public int MaxActiveQuests => _catalog.MaxActiveQuests;

        /// <summary>
        /// 指定ユーザーの全クエスト状態（未受注を含む）を、カタログ記載順で返します。
        /// セッション確立直後の一括配信に使います。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>全クエストの状態。</returns>
        public IReadOnlyList<QuestSnapshot> GetAllSnapshots(string userId)
        {
            var snapshots = new List<QuestSnapshot>(_catalog.Quests.Count);
            foreach (QuestDefinition definition in _catalog.Quests)
                snapshots.Add(BuildSnapshot(userId, definition));

            return snapshots;
        }

        /// <summary>
        /// 1 クエスト分の状態を返します。カタログに無い場合は null。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="questId">クエスト ID。</param>
        /// <returns>クエストの状態。</returns>
        public QuestSnapshot? GetSnapshot(string userId, string questId)
            => _catalog.TryGet(questId, out QuestDefinition definition)
                ? BuildSnapshot(userId, definition)
                : null;

        /// <summary>指定ユーザーの受取済み報酬経験値の累計。</summary>
        public int GetTotalExperience(string userId)
            => _experienceByUserId.TryGetValue(userId, out int total) ? total : 0;

        /// <summary>
        /// クエストを受注します。受注可能な状態でなければ状態は変えません。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="questId">クエスト ID。</param>
        /// <returns>処理結果。</returns>
        public QuestCommandResult Accept(string userId, string questId)
            => Accept(userId, questId, requesterNodeId: null);

        /// <summary>
        /// クエストを、依頼人 Node で受注します。固定の依頼人を持つクエストは、その Node ID が一致するときだけ受注できます。
        /// Node の存在・距離・ゾーン権威の検証は呼び出し側（VS-04）の責務です。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="questId">クエスト ID。</param>
        /// <param name="requesterNodeId">受注を扱った依頼人 Node ID。</param>
        /// <returns>処理結果。</returns>
        public QuestCommandResult Accept(string userId, string questId, string? requesterNodeId)
        {
            if (!_catalog.TryGet(questId, out QuestDefinition definition))
                return QuestCommandResult.UnknownQuest;

            if (!CanAccept(userId, definition) || !IsRequesterMatch(definition, requesterNodeId))
                return QuestCommandResult.InvalidState;

            Dictionary<string, QuestProgress> quests = GetOrCreateUser(userId);
            if (quests.TryGetValue(questId, out QuestProgress? existing) &&
                existing.Status != QuestStatus.Available)
            {
                return QuestCommandResult.InvalidState;
            }

            if (CountActive(quests) >= _catalog.MaxActiveQuests)
                return QuestCommandResult.TooManyActive;

            quests[questId] = QuestProgress.CreateActive(definition);
            return QuestCommandResult.Changed;
        }

        /// <summary>
        /// 受注中のクエストを放棄します。進行は破棄され、再受注できるようになります。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="questId">クエスト ID。</param>
        /// <returns>処理結果。</returns>
        public QuestCommandResult Abandon(string userId, string questId)
        {
            if (!_catalog.TryGet(questId, out QuestDefinition definition))
                return QuestCommandResult.UnknownQuest;

            if (!definition.CanAbandon)
                return QuestCommandResult.InvalidState;

            Dictionary<string, QuestProgress> quests = GetOrCreateUser(userId);
            if (!quests.TryGetValue(questId, out QuestProgress? progress))
                return QuestCommandResult.InvalidState;

            // 達成済みの報酬を取り消せてしまうと受取の意味が無くなるため、Active のみ放棄できる。
            if (progress.Status != QuestStatus.Active)
                return QuestCommandResult.InvalidState;

            quests.Remove(questId);
            return QuestCommandResult.Changed;
        }

        /// <summary>
        /// 達成済みクエストの報酬を受け取ります。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="questId">クエスト ID。</param>
        /// <param name="grantedExperience">確定した報酬経験値。</param>
        /// <param name="totalExperience">受取後の累計経験値。</param>
        /// <returns>処理結果。</returns>
        public QuestCommandResult Claim(string userId, string questId, out int grantedExperience, out int totalExperience)
            => Claim(userId, questId, requesterNodeId: null, out grantedExperience, out totalExperience);

        /// <summary>
        /// 達成済みクエストの報酬を、依頼人 Node で受け取ります。固定の依頼人を持つクエストは、
        /// 受注時と同じ Node ID が一致するときだけ報告できます。
        /// Node の存在・距離・ゾーン権威の検証は呼び出し側（VS-04）の責務です。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="questId">クエスト ID。</param>
        /// <param name="requesterNodeId">報告を扱った依頼人 Node ID。</param>
        /// <param name="grantedExperience">確定した報酬経験値。</param>
        /// <param name="totalExperience">受取後の累計経験値。</param>
        /// <returns>処理結果。</returns>
        public QuestCommandResult Claim(
            string userId,
            string questId,
            string? requesterNodeId,
            out int grantedExperience,
            out int totalExperience)
        {
            grantedExperience = 0;
            totalExperience = GetTotalExperience(userId);

            if (!_catalog.TryGet(questId, out QuestDefinition definition))
                return QuestCommandResult.UnknownQuest;

            if (!IsRequesterMatch(definition, requesterNodeId))
                return QuestCommandResult.InvalidState;

            Dictionary<string, QuestProgress> quests = GetOrCreateUser(userId);
            if (!quests.TryGetValue(questId, out QuestProgress? progress) ||
                progress.Status != QuestStatus.Completed)
            {
                return QuestCommandResult.InvalidState;
            }

            progress.Status = QuestStatus.Claimed;
            grantedExperience = definition.RewardExperience;
            totalExperience = GetTotalExperience(userId) + grantedExperience;
            _experienceByUserId[userId] = totalExperience;
            return QuestCommandResult.Changed;
        }

        /// <summary>
        /// エネミー撃破を受注中クエストへ反映し、状態が変化したクエスト ID を返します。
        /// </summary>
        /// <param name="userId">撃破したユーザー。</param>
        /// <param name="enemyId">倒されたエネミーの種別 ID。</param>
        /// <returns>状態が変化したクエスト ID の一覧。</returns>
        public IReadOnlyList<string> ApplyKill(string userId, string enemyId)
            => ApplyKill(userId, enemyId, succeeded: true);

        /// <summary>成功した撃破だけを進行へ反映します。</summary>
        public IReadOnlyList<string> ApplyKill(string userId, string enemyId, bool succeeded)
            => succeeded
                ? ApplyEvent(userId, QuestObjectiveKind.Kill, enemyId, amount: 1)
                : Array.Empty<string>();

        /// <summary>
        /// ゾーン到達を受注中クエストへ反映し、状態が変化したクエスト ID を返します。
        /// </summary>
        /// <param name="userId">到達したユーザー。</param>
        /// <param name="zoneName">到達したゾーン名。</param>
        /// <returns>状態が変化したクエスト ID の一覧。</returns>
        public IReadOnlyList<string> ApplyZoneVisit(string userId, string zoneName)
            => ApplyEvent(userId, QuestObjectiveKind.VisitZone, zoneName, amount: 1);

        /// <summary>成功した採取だけを進行へ反映します。</summary>
        public IReadOnlyList<string> ApplyGather(string userId, string itemId, bool succeeded)
            => succeeded
                ? ApplyEvent(userId, QuestObjectiveKind.Gather, itemId, amount: 1)
                : Array.Empty<string>();

        /// <summary>成功した合成だけを進行へ反映します。</summary>
        public IReadOnlyList<string> ApplyCraft(string userId, string recipeId, bool succeeded)
            => succeeded
                ? ApplyEvent(userId, QuestObjectiveKind.Craft, recipeId, amount: 1)
                : Array.Empty<string>();

        /// <summary>成功した装備だけを進行へ反映します。</summary>
        public IReadOnlyList<string> ApplyEquip(string userId, string itemId, bool succeeded)
            => succeeded
                ? ApplyEvent(userId, QuestObjectiveKind.Equip, itemId, amount: 1)
                : Array.Empty<string>();

        /// <summary>
        /// 導入を受注・再開した時だけ使う単調な証拠補正。保存済み目的を減らさず、上限は
        /// <see cref="ApplyEvent"/> が定義値で止めるためログインごとに無限加算しない。
        /// </summary>
        public IReadOnlyList<string> ApplyTrailRecovery(string userId, int ironOre, int fiber, bool hasTrailArmor, bool trailArmorEquipped)
        {
            if (!_progressByUserId.TryGetValue(userId, out Dictionary<string, QuestProgress>? quests))
                return Array.Empty<string>();
            var evidence = new Dictionary<(QuestObjectiveKind Kind, string Target), int>
            {
                [(QuestObjectiveKind.Gather, "material_iron_ore")] = hasTrailArmor || trailArmorEquipped ? 3 : Math.Max(0, ironOre),
                [(QuestObjectiveKind.Gather, "material_fiber")] = hasTrailArmor || trailArmorEquipped ? 2 : Math.Max(0, fiber),
                [(QuestObjectiveKind.Craft, "recipe_trail_armor")] = hasTrailArmor || trailArmorEquipped ? 1 : 0,
                [(QuestObjectiveKind.Equip, "armor_trail")] = trailArmorEquipped ? 1 : 0,
            };
            var changed = new List<string>();
            foreach ((string questId, QuestProgress progress) in quests)
            {
                if (progress.Status != QuestStatus.Active || !_catalog.TryGet(questId, out QuestDefinition definition))
                    continue;
                bool mutated = false;
                for (int index = 0; index < definition.Objectives.Count; index++)
                {
                    QuestObjectiveDefinition objective = definition.Objectives[index];
                    if (!evidence.TryGetValue((objective.Kind, objective.TargetId), out int inferred)) continue;
                    int next = Math.Min(objective.RequiredCount, Math.Max(progress.Counts[index], inferred));
                    if (next != progress.Counts[index]) { progress.Counts[index] = next; mutated = true; }
                }
                if (mutated && IsFulfilled(definition, progress)) progress.Status = QuestStatus.Completed;
                if (mutated) changed.Add(questId);
            }
            return changed;
        }

        /// <summary>
        /// 検証済みの守護者撃破を反映します。守護者本体の 30 EXP は受注状態と無関係に、
        /// 同一撃破イベント ID ごとに一度だけ付与します。
        /// </summary>
        /// <param name="userId">とどめを刺したユーザー。</param>
        /// <param name="killEventId">enemy entity ID と spawn generation から導かれる一意な撃破イベント ID。</param>
        /// <returns>状態が変化したクエスト ID の一覧。</returns>
        public IReadOnlyList<string> ApplyGuardianKill(string userId, string killEventId)
        {
            if (!TryApplyGuardianKillObjective(userId, killEventId, out IReadOnlyList<string> updatedQuestIds))
                return Array.Empty<string>();

            _experienceByUserId[userId] = GetTotalExperience(userId) + 30;
            return updatedQuestIds;
        }

        /// <summary>
        /// Guardian のspawn単位の業務キーを登録し、Active 状態の目的だけを一度進めます。
        /// 実際の本体 EXP は永続 operation journal が StatusService へ同じ transaction で適用する。
        /// </summary>
        internal bool TryApplyGuardianKillObjective(
            string userId,
            string killOperationKey,
            out IReadOnlyList<string> updatedQuestIds)
        {
            updatedQuestIds = Array.Empty<string>();
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(killOperationKey))
                return false;

            if (!TryParseGuardianKillOperationKey(killOperationKey, out GuardianKillSpawnKey key, out long spawnGeneration))
                return false;

            if (!_guardianKillLedgersByUserId.TryGetValue(userId,
                    out Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger>? ledgers))
            {
                ledgers = new Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger>();
                _guardianKillLedgersByUserId[userId] = ledgers;
            }

            if (!ledgers.TryGetValue(key, out GuardianKillSpawnLedger? ledger))
            {
                if (!TryMakeGuardianLedgerRoom(ledgers))
                    return false;

                ledger = new GuardianKillSpawnLedger();
                ledgers[key] = ledger;
            }

            if (!ledger.TryAccept(spawnGeneration))
                return false;

            updatedQuestIds = ApplyKill(userId, "enemy_trail_guardian", succeeded: true);
            return true;
        }

        internal bool HasGuardianKillOperation(string userId, string killOperationKey)
        {
            if (string.IsNullOrEmpty(userId) ||
                !TryParseGuardianKillOperationKey(killOperationKey, out GuardianKillSpawnKey key, out long spawnGeneration) ||
                !_guardianKillLedgersByUserId.TryGetValue(userId,
                    out Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger>? ledgers) ||
                !ledgers.TryGetValue(key, out GuardianKillSpawnLedger? ledger))
            {
                return false;
            }

            return ledger.Contains(spawnGeneration);
        }

        /// <summary>
        /// Guardian kill を現在の bounded 台帳へ安全に記録できるかを返します。gap 上限に達した
        /// 新規 generation は ACK せず outbox から再試行させるため、ここでは状態を変更しません。
        /// </summary>
        internal GuardianKillAdmission GetGuardianKillAdmission(string userId, string killOperationKey)
        {
            if (string.IsNullOrEmpty(userId) ||
                !TryParseGuardianKillOperationKey(killOperationKey, out GuardianKillSpawnKey key, out long spawnGeneration))
            {
                return GuardianKillAdmission.Invalid;
            }

            if (!_guardianKillLedgersByUserId.TryGetValue(userId,
                    out Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger>? ledgers) ||
                !ledgers.TryGetValue(key, out GuardianKillSpawnLedger? ledger))
            {
                return ledgers is null || CanMakeGuardianLedgerRoom(ledgers)
                    ? GuardianKillAdmission.Accepted
                    : GuardianKillAdmission.DeferredForGapCapacity;
            }

            return ledger.GetAdmission(spawnGeneration);
        }

        /// <summary>
        /// 受注中クエストの目的のうち、種別と対象が一致するものへ進行を加算します。
        /// 必要数で頭打ちにし、全目的が満たされたら <see cref="QuestStatus.Completed"/> へ遷移させます。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="kind">事象の種別。</param>
        /// <param name="targetId">事象の対象 ID。</param>
        /// <param name="amount">加算量。</param>
        /// <returns>状態が変化したクエスト ID の一覧。</returns>
        private IReadOnlyList<string> ApplyEvent(string userId, QuestObjectiveKind kind, string targetId, int amount)
        {
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(targetId) || amount <= 0)
                return Array.Empty<string>();

            if (!_progressByUserId.TryGetValue(userId, out Dictionary<string, QuestProgress>? quests))
                return Array.Empty<string>();

            List<string>? changed = null;

            foreach ((string questId, QuestProgress progress) in quests)
            {
                if (progress.Status != QuestStatus.Active)
                    continue;

                if (!_catalog.TryGet(questId, out QuestDefinition definition))
                    continue;

                bool questChanged = false;
                for (int i = 0; i < definition.Objectives.Count; i++)
                {
                    QuestObjectiveDefinition objective = definition.Objectives[i];
                    if (objective.Kind != kind || !string.Equals(objective.TargetId, targetId, StringComparison.Ordinal))
                        continue;

                    int current = progress.Counts[i];
                    if (current >= objective.RequiredCount)
                        continue;

                    progress.Counts[i] = Math.Min(objective.RequiredCount, current + amount);
                    questChanged = true;
                }

                if (!questChanged)
                    continue;

                if (IsFulfilled(definition, progress))
                    progress.Status = QuestStatus.Completed;

                (changed ??= new List<string>()).Add(questId);
            }

            return (IReadOnlyList<string>?)changed ?? Array.Empty<string>();
        }

        /// <summary>永続化用にクエスト進行を書き出します（docs/system-gap-analysis.md 4.5）。</summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>保存用 DTO。</returns>
        public Persistence.QuestStateDto ExportState(string userId)
        {
            Dictionary<string, QuestProgress> quests = GetOrCreateUser(userId);
            return new Persistence.QuestStateDto
            {
                Quests = quests
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new Persistence.QuestProgressDto
                    {
                        QuestId = pair.Key,
                        Status = (int)pair.Value.Status,
                        ObjectiveCounts = (int[])pair.Value.Counts.Clone(),
                    })
                    .ToArray(),
                ClaimedExperience = _experienceByUserId.GetValueOrDefault(userId),
                GuardianKillOperationKeys = Array.Empty<string>(),
                GuardianKillSpawnLedgers = _guardianKillLedgersByUserId.TryGetValue(userId,
                        out Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger>? ledgers)
                    ? ledgers.OrderBy(pair => pair.Key.ZoneInstanceId, StringComparer.Ordinal)
                        .Select(pair => pair.Value.Export(pair.Key))
                        .ToArray()
                    : Array.Empty<Persistence.GuardianKillSpawnLedgerDto>(),
            };
        }

        /// <summary>
        /// 保存済みのクエスト進行を読み込み、メモリ上の状態を置き換えます。
        /// カタログに無いクエストは捨て、目的数が変わっている場合は前から詰めて読み、
        /// 必要数を超えた進行は必要数へ丸めます（カタログ変更で不整合にならないようにする）。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="dto">保存されていた DTO。</param>
        public void ImportState(string userId, Persistence.QuestStateDto dto)
        {
            Dictionary<string, QuestProgress> quests = GetOrCreateUser(userId);
            quests.Clear();
            _experienceByUserId[userId] = Math.Max(0, dto.ClaimedExperience);
            var guardianLedgers = new Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger>();
            foreach (Persistence.GuardianKillSpawnLedgerDto storedLedger in dto.GuardianKillSpawnLedgers ??
                     Array.Empty<Persistence.GuardianKillSpawnLedgerDto>())
            {
                if (!GuardianKillSpawnKey.TryCreate(storedLedger.ZoneInstanceId, storedLedger.EnemyEntityId,
                        storedLedger.KillerEntityId,
                        out GuardianKillSpawnKey key))
                {
                    continue;
                }

                GuardianKillSpawnLedger imported = GuardianKillSpawnLedger.Import(storedLedger);
                if (guardianLedgers.TryGetValue(key, out GuardianKillSpawnLedger? existing))
                    existing.MergeFrom(imported);
                else
                    guardianLedgers[key] = imported;
            }

            // 旧 HashSet JSON は新規保存時のほうが小さい watermark DTO に移行する。過去の確定済み
            // spawn だけを generation 順に投入するため、欠番を watermark で飛ばすことはない。
            var legacyEntries = new List<(GuardianKillSpawnKey Key, long SpawnGeneration)>();
            foreach (string legacyKey in dto.GuardianKillOperationKeys ?? Array.Empty<string>())
            {
                if (TryParseGuardianKillOperationKey(legacyKey, out GuardianKillSpawnKey key, out long spawnGeneration))
                    legacyEntries.Add((key, spawnGeneration));
            }
            foreach (IGrouping<GuardianKillSpawnKey, (GuardianKillSpawnKey Key, long SpawnGeneration)> group in
                     legacyEntries.GroupBy(entry => entry.Key))
            {
                if (!guardianLedgers.TryGetValue(group.Key, out GuardianKillSpawnLedger? ledger))
                {
                    ledger = new GuardianKillSpawnLedger();
                    guardianLedgers[group.Key] = ledger;
                }
                foreach ((GuardianKillSpawnKey _, long spawnGeneration) in group.OrderBy(entry => entry.SpawnGeneration))
                    ledger.ImportLegacyConfirmed(spawnGeneration);
            }
            _guardianKillLedgersByUserId[userId] = guardianLedgers;

            foreach (Persistence.QuestProgressDto stored in dto.Quests)
            {
                if (!_catalog.TryGet(stored.QuestId, out QuestDefinition? definition) || definition == null)
                    continue;
                if (!Enum.IsDefined(typeof(QuestStatus), stored.Status))
                    continue;

                QuestProgress progress = QuestProgress.CreateActive(definition);
                progress.Status = (QuestStatus)stored.Status;
                for (int i = 0; i < progress.Counts.Length && i < stored.ObjectiveCounts.Count; i++)
                {
                    progress.Counts[i] = Math.Clamp(
                        stored.ObjectiveCounts[i], 0, definition.Objectives[i].RequiredCount);
                }

                quests[definition.Id] = progress;
            }
        }

        /// <summary>ログアウト等でメモリ上の状態を捨てます。保存済みデータには触れません。</summary>
        /// <param name="userId">対象ユーザー。</param>
        public void Forget(string userId)
        {
            _progressByUserId.Remove(userId);
            _experienceByUserId.Remove(userId);
            _guardianKillLedgersByUserId.Remove(userId);
        }

        /// <summary>
        /// SpawnGeneration は Zone process 内で全 guardian に単調に振られる。そのため entity や
        /// killer を key に含めると、新しい key の初回 generation が 1 でなくなり永久 gap になる。
        /// ZoneManager ID だけを durable stream identity とし、entity/killer は到着時の検証専用にする。
        /// </summary>
        private readonly record struct GuardianKillSpawnKey(string ZoneInstanceId)
        {
            public static bool TryCreate(string? zoneInstanceId, int enemyEntityId, int killerEntityId, out GuardianKillSpawnKey key)
            {
                if (string.IsNullOrWhiteSpace(zoneInstanceId) || enemyEntityId < 0 || killerEntityId < -1)
                {
                    key = default;
                    return false;
                }

                key = new GuardianKillSpawnKey(zoneInstanceId);
                return true;
            }
        }

        /// <summary>
        /// 確定 watermark は producer identity の寿命中ずっと重複防止の根拠である。
        /// 時刻だけで削除すると、長期停止後の outbox 再送が EXP を二重付与する。producer
        /// retirement を導入するまで、key 上限に達した新規 producer は安全側に defer する。
        /// </summary>
        private static bool TryMakeGuardianLedgerRoom(
            Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger> ledgers)
        {
            return ledgers.Count < MaximumGuardianLedgerKeys;
        }

        private static bool CanMakeGuardianLedgerRoom(
            Dictionary<GuardianKillSpawnKey, GuardianKillSpawnLedger> ledgers)
            => ledgers.Count < MaximumGuardianLedgerKeys;

        /// <summary>
        /// contiguous watermark を先へ飛ばさず、先着した N+1 以降は bounded gap に保持する。
        /// gap が満杯でも次の連続値は受け付けて compaction できるため、欠番到着で復旧する。
        /// </summary>
        private sealed class GuardianKillSpawnLedger
        {
            private readonly SortedSet<long> _pendingOutOfOrder = new();
            private readonly LinkedList<long> _recentResults = new();

            public long ContiguousSpawnGeneration { get; private set; }

            public long LastTouchedUnixMilliseconds { get; private set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            public bool HasPendingGaps => _pendingOutOfOrder.Count > 0;

            public bool Contains(long spawnGeneration)
                => spawnGeneration > 0 && (spawnGeneration <= ContiguousSpawnGeneration ||
                    _pendingOutOfOrder.Contains(spawnGeneration));

            public GuardianKillAdmission GetAdmission(long spawnGeneration)
            {
                if (spawnGeneration <= 0)
                    return GuardianKillAdmission.Invalid;
                if (Contains(spawnGeneration))
                    return GuardianKillAdmission.Duplicate;
                if (spawnGeneration != ContiguousSpawnGeneration + 1 &&
                    _pendingOutOfOrder.Count >= MaximumGuardianOutOfOrderGaps)
                {
                    return GuardianKillAdmission.DeferredForGapCapacity;
                }

                return GuardianKillAdmission.Accepted;
            }

            public bool TryAccept(long spawnGeneration)
            {
                if (GetAdmission(spawnGeneration) != GuardianKillAdmission.Accepted)
                    return false;

                _pendingOutOfOrder.Add(spawnGeneration);
                AdvanceContiguousWatermark();
                AddRecentResult(spawnGeneration);
                LastTouchedUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                return true;
            }

            public void ImportLegacyConfirmed(long spawnGeneration)
            {
                if (spawnGeneration <= 0 || Contains(spawnGeneration))
                    return;

                // 旧 HashSet は既に確定済みの記録であるため、上限による拒否をせず watermark/gap
                // へ正規化する。詳細 cap 超過時も未確認の番号を再付与してはならない。
                _pendingOutOfOrder.Add(spawnGeneration);
                AdvanceContiguousWatermark();
                AddRecentResult(spawnGeneration);
                CompactPendingWithoutRegrant();
                LastTouchedUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }

            public Persistence.GuardianKillSpawnLedgerDto Export(GuardianKillSpawnKey key)
                => new()
                {
                    ZoneInstanceId = key.ZoneInstanceId,
                    // entity/killer は legacy JSON との schema 互換のためだけに残す。新しい
                    // durable stream key には含めない。
                    EnemyEntityId = 0,
                    KillerEntityId = -1,
                    LastTouchedUnixMilliseconds = LastTouchedUnixMilliseconds,
                    ContiguousSpawnGeneration = ContiguousSpawnGeneration,
                    PendingOutOfOrderSpawnGenerations = _pendingOutOfOrder.ToArray(),
                    RecentResultSpawnGenerations = _recentResults.ToArray(),
                };

            public static GuardianKillSpawnLedger Import(Persistence.GuardianKillSpawnLedgerDto dto)
            {
                var ledger = new GuardianKillSpawnLedger
                {
                    ContiguousSpawnGeneration = Math.Max(0, dto.ContiguousSpawnGeneration),
                    LastTouchedUnixMilliseconds = dto.LastTouchedUnixMilliseconds > 0
                        ? dto.LastTouchedUnixMilliseconds
                        : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                foreach (long generation in (dto.PendingOutOfOrderSpawnGenerations ?? Array.Empty<long>())
                             .Where(generation => generation > ledger.ContiguousSpawnGeneration)
                             .Distinct()
                             .OrderBy(generation => generation))
                {
                    ledger._pendingOutOfOrder.Add(generation);
                }
                foreach (long generation in (dto.RecentResultSpawnGenerations ?? Array.Empty<long>())
                             .Where(generation => generation > 0)
                             .Distinct()
                             .TakeLast(MaximumGuardianRecentResults))
                {
                    ledger._recentResults.AddLast(generation);
                }
                ledger.AdvanceContiguousWatermark();
                ledger.CompactPendingWithoutRegrant();
                return ledger;
            }

            /// <summary>
            /// 旧 schema は enemy/killer ごとに ledger を持っていた。new producer stream に正規化
            /// する際、後の DTO で上書きせず confirmed と gap を union する。
            /// </summary>
            public void MergeFrom(GuardianKillSpawnLedger other)
            {
                ContiguousSpawnGeneration = Math.Max(ContiguousSpawnGeneration, other.ContiguousSpawnGeneration);
                _pendingOutOfOrder.RemoveWhere(generation => generation <= ContiguousSpawnGeneration);
                foreach (long generation in other._pendingOutOfOrder.Where(generation => generation > ContiguousSpawnGeneration))
                    _pendingOutOfOrder.Add(generation);
                foreach (long generation in other._recentResults)
                    AddRecentResult(generation);

                LastTouchedUnixMilliseconds = Math.Max(LastTouchedUnixMilliseconds, other.LastTouchedUnixMilliseconds);
                AdvanceContiguousWatermark();
                CompactPendingWithoutRegrant();
            }

            private void AdvanceContiguousWatermark()
            {
                while (ContiguousSpawnGeneration < long.MaxValue &&
                       _pendingOutOfOrder.Remove(ContiguousSpawnGeneration + 1))
                {
                    ContiguousSpawnGeneration++;
                }
            }

            private void AddRecentResult(long spawnGeneration)
            {
                _recentResults.AddLast(spawnGeneration);
                while (_recentResults.Count > MaximumGuardianRecentResults)
                    _recentResults.RemoveFirst();
            }

            private void CompactPendingWithoutRegrant()
            {
                if (_pendingOutOfOrder.Count <= MaximumGuardianOutOfOrderGaps)
                    return;

                // Gap 詳細を単純に落とすと、将来の再送を新規撃破として再適用してしまう。
                // legacy import の異常に大きい gap は watermark を最大値まで安全側に閉じる。
                // これは未確認の旧操作を再付与しないための compact であり、新規 runtime admission
                // では常に 64 件で defer される。
                ContiguousSpawnGeneration = _pendingOutOfOrder.Max;
                _pendingOutOfOrder.Clear();
            }
        }

        private static bool TryParseGuardianKillOperationKey(
            string? killOperationKey,
            out GuardianKillSpawnKey key,
            out long spawnGeneration)
        {
            key = default;
            spawnGeneration = 0;
            if (string.IsNullOrWhiteSpace(killOperationKey))
                return false;

            int killerSeparator = killOperationKey.LastIndexOf('|');
            int killerEntityId = -1;
            string keyWithoutKiller = killOperationKey;
            if (killerSeparator >= 0)
            {
                if (killerSeparator == 0 || killerSeparator == killOperationKey.Length - 1 ||
                    !int.TryParse(killOperationKey[(killerSeparator + 1)..], out killerEntityId) || killerEntityId < 0)
                {
                    return false;
                }
                keyWithoutKiller = killOperationKey[..killerSeparator];
            }

            int lastSeparator = keyWithoutKiller.LastIndexOf(':');
            if (lastSeparator <= 0 || lastSeparator == keyWithoutKiller.Length - 1 ||
                !long.TryParse(keyWithoutKiller[(lastSeparator + 1)..], out spawnGeneration) || spawnGeneration <= 0)
            {
                return false;
            }

            int entitySeparator = keyWithoutKiller.LastIndexOf(':', lastSeparator - 1);
            if (entitySeparator <= 0 || entitySeparator == lastSeparator - 1 ||
                !int.TryParse(keyWithoutKiller[(entitySeparator + 1)..lastSeparator], out int enemyEntityId))
            {
                return false;
            }

            return GuardianKillSpawnKey.TryCreate(keyWithoutKiller[..entitySeparator], enemyEntityId, killerEntityId, out key);
        }

        private static bool IsFulfilled(QuestDefinition definition, QuestProgress progress)
        {
            for (int i = 0; i < definition.Objectives.Count; i++)
            {
                if (progress.Counts[i] < definition.Objectives[i].RequiredCount)
                    return false;
            }

            return true;
        }

        private QuestSnapshot BuildSnapshot(string userId, QuestDefinition definition)
        {
            QuestProgress? found = null;
            if (_progressByUserId.TryGetValue(userId, out Dictionary<string, QuestProgress>? quests) &&
                quests.TryGetValue(definition.Id, out QuestProgress? stored))
            {
                found = stored;
            }

            var objectives = new List<QuestObjectiveSnapshot>(definition.Objectives.Count);
            for (int i = 0; i < definition.Objectives.Count; i++)
            {
                QuestObjectiveDefinition objective = definition.Objectives[i];
                objectives.Add(new QuestObjectiveSnapshot(
                    i,
                    objective.Description,
                    found?.Counts[i] ?? 0,
                    objective.RequiredCount));
            }

            QuestStatus status = found?.Status ?? QuestStatus.Available;
            bool canAccept = status == QuestStatus.Available && CanAccept(userId, definition);
            string unavailableReason = !canAccept && status == QuestStatus.Available
                ? definition.UnavailableReason
                : string.Empty;

            string nextObjective = string.Empty;
            foreach (QuestObjectiveSnapshot objective in objectives)
            {
                if (objective.Progress < objective.Required)
                {
                    nextObjective = objective.Description;
                    break;
                }
            }

            return new QuestSnapshot(
                definition.Id,
                status,
                definition.Title,
                definition.Summary,
                definition.RewardExperience,
                canAccept,
                unavailableReason,
                definition.CanAbandon,
                definition.RequesterNodeId ?? string.Empty,
                nextObjective,
                objectives);
        }

        private bool CanAccept(string userId, QuestDefinition definition)
        {
            if (definition.PrerequisiteQuestId == null)
                return true;

            return _progressByUserId.TryGetValue(userId, out Dictionary<string, QuestProgress>? quests) &&
                   quests.TryGetValue(definition.PrerequisiteQuestId, out QuestProgress? prerequisite) &&
                   prerequisite.Status == QuestStatus.Claimed;
        }

        private static bool IsRequesterMatch(QuestDefinition definition, string? requesterNodeId)
            => definition.RequesterNodeId == null ||
               string.Equals(definition.RequesterNodeId, requesterNodeId, StringComparison.Ordinal);

        private Dictionary<string, QuestProgress> GetOrCreateUser(string userId)
        {
            if (!_progressByUserId.TryGetValue(userId, out Dictionary<string, QuestProgress>? quests))
            {
                quests = new Dictionary<string, QuestProgress>(StringComparer.Ordinal);
                _progressByUserId[userId] = quests;
            }

            return quests;
        }

        private static int CountActive(Dictionary<string, QuestProgress> quests)
        {
            int count = 0;
            foreach (QuestProgress progress in quests.Values)
            {
                if (progress.Status == QuestStatus.Active)
                    count++;
            }

            return count;
        }

        /// <summary>1 ユーザー・1 クエスト分の進行。目的ごとの現在数と状態を持つ。</summary>
        private sealed class QuestProgress
        {
            private QuestProgress(int objectiveCount)
            {
                Counts = new int[objectiveCount];
                Status = QuestStatus.Active;
            }

            public int[] Counts { get; }
            public QuestStatus Status { get; set; }

            public static QuestProgress CreateActive(QuestDefinition definition)
                => new(definition.Objectives.Count);
        }
    }
}
