using System.Text.Json;
using System.Text.Json.Serialization;

namespace GatewayServer
{
    /// <summary>
    /// クエスト目的の種別。Gateway がすでに観測できる事象だけを種別として持つ
    /// （ゾーンサーバーへ実装を足さずにクエストを追加できるようにするため）。
    /// </summary>
    internal enum QuestObjectiveKind
    {
        /// <summary>指定した種別のエネミーを倒す。<see cref="QuestObjectiveDefinition.TargetId"/> は EnemyDefinition.EnemyId。</summary>
        Kill = 0,

        /// <summary>指定したゾーンへ到達する。<see cref="QuestObjectiveDefinition.TargetId"/> はゾーン名。</summary>
        VisitZone = 1,

        /// <summary>指定した素材を採取する。</summary>
        Gather = 2,

        /// <summary>指定したレシピで合成する。</summary>
        Craft = 3,

        /// <summary>指定した装備を装着する。</summary>
        Equip = 4,
    }

    /// <summary>クエスト 1 件の目的の定義。</summary>
    internal sealed class QuestObjectiveDefinition
    {
        public required QuestObjectiveKind Kind { get; init; }
        public required string TargetId { get; init; }
        public required int RequiredCount { get; init; }
        public required string Description { get; init; }
    }

    /// <summary>クエスト 1 件の静的定義。</summary>
    internal sealed class QuestDefinition
    {
        public required string Id { get; init; }
        public required string Title { get; init; }
        public required string Summary { get; init; }
        public required IReadOnlyList<QuestObjectiveDefinition> Objectives { get; init; }
        public int RewardExperience { get; init; }

        /// <summary>受注・報告を扱う固定依頼人ノード。従来クエストは未指定でよい。</summary>
        public string? RequesterNodeId { get; init; }

        /// <summary>受注前に報酬受取済みである必要があるクエスト ID。</summary>
        public string? PrerequisiteQuestId { get; init; }

        /// <summary>途中放棄を許可するかどうか。旧カタログでは従来どおり許可する。</summary>
        public bool CanAbandon { get; init; } = true;

        /// <summary>前提未達時にクライアントへ表示する理由。</summary>
        public string UnavailableReason { get; init; } = string.Empty;
    }

    /// <summary>
    /// 全クエスト定義の集合。Gateway だけが保持し、ゾーンサーバーとクライアントには持たせない
    /// （表示に必要な文言は状態配信パケットへ同梱する）。
    /// </summary>
    internal sealed class QuestCatalog
    {
        /// <summary>カタログの既定ファイル名。環境変数 QUEST_CATALOG_PATH で上書きできる。</summary>
        public const string DefaultFileName = "quests.json";

        private readonly Dictionary<string, QuestDefinition> _byId;

        private QuestCatalog(int maxActiveQuests, IReadOnlyList<QuestDefinition> quests)
        {
            MaxActiveQuests = maxActiveQuests;
            Quests = quests;
            _byId = quests.ToDictionary(quest => quest.Id, StringComparer.Ordinal);
        }

        /// <summary>同時に受注できるクエスト数の上限。</summary>
        public int MaxActiveQuests { get; }

        /// <summary>定義済みクエストの一覧（カタログ記載順）。</summary>
        public IReadOnlyList<QuestDefinition> Quests { get; }

        /// <summary>空のカタログ。読み込みに失敗したときのフォールバックとして使う。</summary>
        public static QuestCatalog Empty { get; } = new(0, Array.Empty<QuestDefinition>());

        /// <summary>
        /// クエスト ID から定義を引きます。
        /// </summary>
        /// <param name="questId">クエスト ID。</param>
        /// <param name="definition">見つかった定義。</param>
        /// <returns>見つかった場合は <c>true</c>。</returns>
        public bool TryGet(string questId, out QuestDefinition definition)
            => _byId.TryGetValue(questId ?? string.Empty, out definition!);

        /// <summary>
        /// JSON 文字列からカタログを構築します。1 件でも不正な定義があればエラーとして扱い、
        /// 部分的に壊れたカタログで起動しないようにします。
        /// </summary>
        /// <param name="json">カタログの JSON。</param>
        /// <param name="catalog">構築したカタログ。失敗時は <see cref="Empty"/>。</param>
        /// <param name="error">失敗理由。成功時は空文字。</param>
        /// <returns>構築に成功した場合は <c>true</c>。</returns>
        public static bool TryParse(string json, out QuestCatalog catalog, out string error)
        {
            catalog = Empty;
            error = string.Empty;

            CatalogDto? dto;
            try
            {
                dto = JsonSerializer.Deserialize<CatalogDto>(json, SerializerOptions);
            }
            catch (JsonException ex)
            {
                error = $"JSON の解析に失敗しました: {ex.Message}";
                return false;
            }

            if (dto?.Quests == null)
            {
                error = "quests 配列がありません。";
                return false;
            }

            var quests = new List<QuestDefinition>(dto.Quests.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var requesterNodeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string? requesterNodeId in dto.RequesterNodeIds ?? new List<string?>())
            {
                if (string.IsNullOrWhiteSpace(requesterNodeId) || !requesterNodeIds.Add(requesterNodeId))
                {
                    error = $"依頼人 Node ID が空または重複しています: {requesterNodeId}";
                    return false;
                }
            }

            foreach (QuestDto questDto in dto.Quests)
            {
                if (questDto == null)
                {
                    error = "quests 配列に null のクエストがあります。";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(questDto.Id))
                {
                    error = "id が空のクエストがあります。";
                    return false;
                }

                if (!seenIds.Add(questDto.Id))
                {
                    error = $"クエスト ID が重複しています: {questDto.Id}";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(questDto.RequesterNodeId) &&
                    !requesterNodeIds.Contains(questDto.RequesterNodeId))
                {
                    error = $"未定義の依頼人 Node を参照しています: {questDto.Id} / {questDto.RequesterNodeId}";
                    return false;
                }

                if (questDto.Objectives == null || questDto.Objectives.Count == 0)
                {
                    error = $"目的が 1 つもありません: {questDto.Id}";
                    return false;
                }

                if (questDto.RewardExperience < 0)
                {
                    error = $"rewardExperience が 0 未満のクエストがあります: {questDto.Id}";
                    return false;
                }

                var objectives = new List<QuestObjectiveDefinition>(questDto.Objectives.Count);
                foreach (QuestObjectiveDto objectiveDto in questDto.Objectives)
                {
                    if (objectiveDto == null)
                    {
                        error = $"objectives 配列に null の目的があります: {questDto.Id}";
                        return false;
                    }

                    if (!TryParseKind(objectiveDto.Kind, out QuestObjectiveKind kind))
                    {
                        error = $"未知の目的種別です: {questDto.Id} / {objectiveDto.Kind}";
                        return false;
                    }

                    if (string.IsNullOrWhiteSpace(objectiveDto.TargetId))
                    {
                        error = $"targetId が空の目的があります: {questDto.Id}";
                        return false;
                    }

                    // 到達目的は「行ったかどうか」の 2 値なので必要数を 1 に固定する。
                    int requiredCount = kind == QuestObjectiveKind.VisitZone
                        ? 1
                        : objectiveDto.RequiredCount;

                    if (requiredCount <= 0)
                    {
                        error = $"requiredCount が 0 以下の目的があります: {questDto.Id} / {objectiveDto.TargetId}";
                        return false;
                    }

                    objectives.Add(new QuestObjectiveDefinition
                    {
                        Kind = kind,
                        TargetId = objectiveDto.TargetId,
                        RequiredCount = requiredCount,
                        Description = string.IsNullOrWhiteSpace(objectiveDto.Description)
                            ? objectiveDto.TargetId
                            : objectiveDto.Description,
                    });
                }

                quests.Add(new QuestDefinition
                {
                    Id = questDto.Id,
                    Title = questDto.Title ?? questDto.Id,
                    Summary = questDto.Summary ?? string.Empty,
                    Objectives = objectives,
                    RewardExperience = questDto.RewardExperience,
                    RequesterNodeId = string.IsNullOrWhiteSpace(questDto.RequesterNodeId) ? null : questDto.RequesterNodeId,
                    PrerequisiteQuestId = string.IsNullOrWhiteSpace(questDto.PrerequisiteQuestId) ? null : questDto.PrerequisiteQuestId,
                    CanAbandon = questDto.CanAbandon,
                    UnavailableReason = questDto.UnavailableReason ?? string.Empty,
                });
            }

            var byId = quests.ToDictionary(quest => quest.Id, StringComparer.Ordinal);
            foreach (QuestDefinition quest in quests)
            {
                if (quest.PrerequisiteQuestId != null && !byId.ContainsKey(quest.PrerequisiteQuestId))
                {
                    error = $"前提クエストが未定義です: {quest.Id} / {quest.PrerequisiteQuestId}";
                    return false;
                }
            }

            var visiting = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            bool HasPrerequisiteCycle(QuestDefinition quest)
            {
                if (visited.Contains(quest.Id))
                    return false;
                if (!visiting.Add(quest.Id))
                    return true;

                bool hasCycle = quest.PrerequisiteQuestId != null && HasPrerequisiteCycle(byId[quest.PrerequisiteQuestId]);
                visiting.Remove(quest.Id);
                visited.Add(quest.Id);
                return hasCycle;
            }

            if (quests.Any(HasPrerequisiteCycle))
            {
                error = "前提クエストが循環しています。";
                return false;
            }

            catalog = new QuestCatalog(Math.Max(1, dto.MaxActiveQuests), quests);
            return true;
        }

        /// <summary>
        /// ファイルからカタログを読み込みます。ファイルが無い場合も失敗として扱いますが、
        /// 呼び出し側はクエスト機能だけを無効化し、Gateway 全体は起動を続けます。
        /// </summary>
        /// <param name="path">カタログファイルのパス。</param>
        /// <param name="catalog">構築したカタログ。失敗時は <see cref="Empty"/>。</param>
        /// <param name="error">失敗理由。成功時は空文字。</param>
        /// <returns>読み込みに成功した場合は <c>true</c>。</returns>
        public static bool TryLoad(string path, out QuestCatalog catalog, out string error)
        {
            catalog = Empty;

            if (!File.Exists(path))
            {
                error = $"カタログが見つかりません: {path}";
                return false;
            }

            string json;
            try
            {
                json = File.ReadAllText(path);
            }
            catch (IOException ex)
            {
                error = $"カタログを読めません: {ex.Message}";
                return false;
            }

            return TryParse(json, out catalog, out error);
        }

        private static bool TryParseKind(string? kind, out QuestObjectiveKind parsed)
            => Enum.TryParse(kind, ignoreCase: true, out parsed) && Enum.IsDefined(parsed);

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private sealed class CatalogDto
        {
            [JsonPropertyName("maxActiveQuests")]
            public int MaxActiveQuests { get; set; } = 5;

            [JsonPropertyName("quests")]
            public List<QuestDto>? Quests { get; set; }

            [JsonPropertyName("requesterNodeIds")]
            public List<string?>? RequesterNodeIds { get; set; }
        }

        private sealed class QuestDto
        {
            public string? Id { get; set; }
            public string? Title { get; set; }
            public string? Summary { get; set; }
            public List<QuestObjectiveDto>? Objectives { get; set; }
            public int RewardExperience { get; set; }
            public string? RequesterNodeId { get; set; }
            public string? PrerequisiteQuestId { get; set; }
            public bool CanAbandon { get; set; } = true;
            public string? UnavailableReason { get; set; }
        }

        private sealed class QuestObjectiveDto
        {
            public string? Kind { get; set; }
            public string? TargetId { get; set; }
            public int RequiredCount { get; set; }
            public string? Description { get; set; }
        }
    }
}
