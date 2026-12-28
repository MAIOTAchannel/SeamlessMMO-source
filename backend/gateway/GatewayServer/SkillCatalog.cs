using System.Text.Json;
using System.Text.Json.Serialization;

namespace GatewayServer
{
    /// <summary>スキル効果の種別。</summary>
    internal enum SkillEffectKind
    {
        None = 0,
        PowerStrike = 1,
        Guard = 2,
        Heal = 3,
        Cleave = 4,
        Berserk = 5,
        Counter = 6,
        Barrier = 7,
        Regeneration = 8,
        Purify = 9,
        Dash = 10,
    }

    /// <summary>スキル 1 種の静的定義。</summary>
    internal sealed class SkillDefinition
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Description { get; init; }

        /// <summary>このスキルが解放されるレベル。</summary>
        public required int RequiredLevel { get; init; }
        public required int PointCost { get; init; }
        public string ParentSkillId { get; init; } = string.Empty;
        public int TreeRow { get; init; }
        public int TreeColumn { get; init; }

        /// <summary>使用後、再使用できるようになるまでの秒数。</summary>
        public required double CooldownSeconds { get; init; }

        /// <summary>サーバー権威の戦闘効果種別。</summary>
        public required SkillEffectKind EffectKind { get; init; }
        public double PowerMultiplier { get; init; }
        public double DurationSeconds { get; init; }
        public double Range { get; init; }
        public double HalfAngleDeg { get; init; }
        public double ValuePercent { get; init; }
        public double Distance { get; init; }
    }

    /// <summary>
    /// 全スキル定義の集合。Gateway だけが保持する。
    /// 仕様は docs/skill-system-spec.md 第 4 章に対応する。
    /// </summary>
    internal sealed class SkillCatalog
    {
        /// <summary>カタログの既定ファイル名。環境変数 SKILL_CATALOG_PATH で上書きできる。</summary>
        public const string DefaultFileName = "skills.json";

        private readonly Dictionary<string, SkillDefinition> _byId;

        private SkillCatalog(IReadOnlyList<SkillDefinition> skills)
        {
            Skills = skills;
            _byId = skills.ToDictionary(skill => skill.Id, StringComparer.Ordinal);
        }

        /// <summary>定義済みスキルの一覧（カタログ記載順）。</summary>
        public IReadOnlyList<SkillDefinition> Skills { get; }

        /// <summary>空のカタログ。読み込みに失敗したときのフォールバックとして使う。</summary>
        public static SkillCatalog Empty { get; } = new(Array.Empty<SkillDefinition>());

        /// <summary>
        /// スキル ID から定義を引きます。
        /// </summary>
        /// <param name="skillId">スキル ID。</param>
        /// <param name="definition">見つかった定義。</param>
        /// <returns>見つかった場合は <c>true</c>。</returns>
        public bool TryGet(string skillId, out SkillDefinition definition)
            => _byId.TryGetValue(skillId ?? string.Empty, out definition!);

        /// <summary>
        /// JSON 文字列からカタログを構築します。1 件でも不正な定義があればエラーとして扱い、
        /// 部分的に壊れたカタログで起動しないようにします。
        /// </summary>
        /// <param name="json">カタログの JSON。</param>
        /// <param name="catalog">構築したカタログ。失敗時は <see cref="Empty"/>。</param>
        /// <param name="error">失敗理由。成功時は空文字。</param>
        /// <returns>構築に成功した場合は <c>true</c>。</returns>
        public static bool TryParse(string json, out SkillCatalog catalog, out string error)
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

            if (dto?.Skills == null)
            {
                error = "skills 配列がありません。";
                return false;
            }

            var skills = new List<SkillDefinition>(dto.Skills.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            // 第1パス: ID・重複・基本制約の検証
            foreach (SkillDto skillDto in dto.Skills)
            {
                if (string.IsNullOrWhiteSpace(skillDto.Id))
                {
                    error = "id が空のスキルがあります。";
                    return false;
                }

                if (!seenIds.Add(skillDto.Id))
                {
                    error = $"スキル ID が重複しています: {skillDto.Id}";
                    return false;
                }

                if (skillDto.RequiredLevel < 1)
                {
                    error = $"requiredLevel が 1 未満のスキルがあります: {skillDto.Id}";
                    return false;
                }

                if (skillDto.CooldownSeconds < 0)
                {
                    error = $"cooldownSeconds が負のスキルがあります: {skillDto.Id}";
                    return false;
                }

                if (double.IsNaN(skillDto.CooldownSeconds) || double.IsInfinity(skillDto.CooldownSeconds) || skillDto.CooldownSeconds > 3600)
                {
                    error = $"cooldownSeconds が不正または範囲外です: {skillDto.Id}";
                    return false;
                }

                if (skillDto.PointCost < 0)
                {
                    error = $"pointCost が負のスキルがあります: {skillDto.Id}";
                    return false;
                }
            }

            // 第2パス: 効果種別とパラメータの検証
            foreach (SkillDto skillDto in dto.Skills)
            {
                if (string.IsNullOrWhiteSpace(skillDto.EffectKind) ||
                    !Enum.TryParse(skillDto.EffectKind, ignoreCase: true, out SkillEffectKind effectKind) ||
                    effectKind == SkillEffectKind.None)
                {
                    error = $"未知または未指定の effectKind です: {skillDto.Id} ({skillDto.EffectKind})";
                    return false;
                }

                if (!ValidateEffectParameters(skillDto, effectKind, out string effectError))
                {
                    error = $"{skillDto.Id}: {effectError}";
                    return false;
                }

                skills.Add(new SkillDefinition
                {
                    Id = skillDto.Id!,
                    Name = string.IsNullOrWhiteSpace(skillDto.Name) ? skillDto.Id! : skillDto.Name,
                    Description = skillDto.Description ?? string.Empty,
                    RequiredLevel = skillDto.RequiredLevel,
                    PointCost = skillDto.PointCost,
                    ParentSkillId = skillDto.ParentSkillId ?? string.Empty,
                    TreeRow = skillDto.TreeRow,
                    TreeColumn = skillDto.TreeColumn,
                    CooldownSeconds = skillDto.CooldownSeconds,
                    EffectKind = effectKind,
                    PowerMultiplier = skillDto.PowerMultiplier,
                    DurationSeconds = skillDto.DurationSeconds,
                    Range = skillDto.Range,
                    HalfAngleDeg = skillDto.HalfAngleDeg,
                    ValuePercent = skillDto.ValuePercent,
                    Distance = skillDto.Distance,
                });
            }

            foreach (SkillDefinition skill in skills)
            {
                if (!string.IsNullOrEmpty(skill.ParentSkillId) && !seenIds.Contains(skill.ParentSkillId))
                {
                    error = $"parentSkillId が未知のスキルを参照しています: {skill.Id}";
                    return false;
                }
            }

            catalog = new SkillCatalog(skills);
            return true;
        }

        private static bool ValidateEffectParameters(SkillDto dto, SkillEffectKind kind, out string error)
        {
            error = string.Empty;

            // 数値共通: NaN / Infinity / 負値の拒否
            if (double.IsNaN(dto.PowerMultiplier) || double.IsInfinity(dto.PowerMultiplier) || dto.PowerMultiplier < 0 ||
                double.IsNaN(dto.DurationSeconds) || double.IsInfinity(dto.DurationSeconds) || dto.DurationSeconds < 0 ||
                double.IsNaN(dto.Range) || double.IsInfinity(dto.Range) || dto.Range < 0 ||
                double.IsNaN(dto.HalfAngleDeg) || double.IsInfinity(dto.HalfAngleDeg) || dto.HalfAngleDeg < 0 ||
                double.IsNaN(dto.ValuePercent) || double.IsInfinity(dto.ValuePercent) || dto.ValuePercent < 0 ||
                double.IsNaN(dto.Distance) || double.IsInfinity(dto.Distance) || dto.Distance < 0)
            {
                error = "効果パラメータに NaN, Infinity, または負値が含まれています。";
                return false;
            }

            switch (kind)
            {
                case SkillEffectKind.PowerStrike:
                    if (dto.PowerMultiplier <= 0 || dto.PowerMultiplier > 10.0)
                    {
                        error = "PowerStrike の powerMultiplier は 0 超 10.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.Range <= 0 || dto.Range > 50.0)
                    {
                        error = "PowerStrike の range は 0 超 50.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.HalfAngleDeg <= 0 || dto.HalfAngleDeg > 180.0)
                    {
                        error = "PowerStrike の halfAngleDeg は 0 超 180.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Guard:
                    if (dto.DurationSeconds <= 0 || dto.DurationSeconds > 300.0)
                    {
                        error = "Guard の durationSeconds は 0 超 300.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.ValuePercent <= 0 || dto.ValuePercent > 1.0)
                    {
                        error = "Guard の valuePercent（軽減率）は 0 超 1.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Heal:
                    if (dto.ValuePercent <= 0 || dto.ValuePercent > 10.0)
                    {
                        error = "Heal の valuePercent（回復率）は 0 超 10.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Cleave:
                    if (dto.PowerMultiplier <= 0 || dto.PowerMultiplier > 10.0)
                    {
                        error = "Cleave の powerMultiplier は 0 超 10.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.Range <= 0 || dto.Range > 50.0)
                    {
                        error = "Cleave の range は 0 超 50.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.HalfAngleDeg <= 0 || dto.HalfAngleDeg > 180.0)
                    {
                        error = "Cleave の halfAngleDeg は 0 超 180.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Berserk:
                    if (dto.DurationSeconds <= 0 || dto.DurationSeconds > 300.0)
                    {
                        error = "Berserk の durationSeconds は 0 超 300.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.ValuePercent <= 0 || dto.ValuePercent > 10.0)
                    {
                        error = "Berserk の valuePercent（強化倍率）は 0 超 10.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Counter:
                    if (dto.DurationSeconds <= 0 || dto.DurationSeconds > 60.0)
                    {
                        error = "Counter の durationSeconds は 0 超 60.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Barrier:
                    if (dto.DurationSeconds <= 0 || dto.DurationSeconds > 300.0)
                    {
                        error = "Barrier の durationSeconds は 0 超 300.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.ValuePercent <= 0 || dto.ValuePercent > 10.0)
                    {
                        error = "Barrier の valuePercent は 0 超 10.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Regeneration:
                    if (dto.DurationSeconds <= 0 || dto.DurationSeconds > 300.0)
                    {
                        error = "Regeneration の durationSeconds は 0 超 300.0 以下である必要があります。";
                        return false;
                    }
                    if (dto.ValuePercent <= 0 || dto.ValuePercent > 1.0)
                    {
                        error = "Regeneration の valuePercent は 0 超 1.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Purify:
                    if (dto.ValuePercent <= 0 || dto.ValuePercent > 10.0)
                    {
                        error = "Purify の valuePercent は 0 超 10.0 以下である必要があります。";
                        return false;
                    }
                    break;

                case SkillEffectKind.Dash:
                    if (dto.Distance <= 0 || dto.Distance > 50.0)
                    {
                        error = "Dash の distance は 0 超 50.0 以下である必要があります。";
                        return false;
                    }
                    break;

                default:
                    error = $"未知の SkillEffectKind: {kind}";
                    return false;
            }

            return true;
        }

        /// <summary>
        /// ファイルからカタログを読み込みます。ファイルが無い場合も失敗として扱いますが、
        /// 呼び出し側はスキル機能だけを無効化し、Gateway 全体は起動を続けます。
        /// </summary>
        /// <param name="path">カタログファイルのパス。</param>
        /// <param name="catalog">構築したカタログ。失敗時は <see cref="Empty"/>。</param>
        /// <param name="error">失敗理由。成功時は空文字。</param>
        /// <returns>読み込みに成功した場合は <c>true</c>。</returns>
        public static bool TryLoad(string path, out SkillCatalog catalog, out string error)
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

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private sealed class CatalogDto
        {
            [JsonPropertyName("skills")]
            public List<SkillDto>? Skills { get; set; }
        }

        private sealed class SkillDto
        {
            public string? Id { get; set; }
            public string? Name { get; set; }
            public string? Description { get; set; }
            public int RequiredLevel { get; set; }
            public int PointCost { get; set; }
            public string? ParentSkillId { get; set; }
            public int TreeRow { get; set; }
            public int TreeColumn { get; set; }
            public double CooldownSeconds { get; set; }
            public string? EffectKind { get; set; }
            public double PowerMultiplier { get; set; }
            public double DurationSeconds { get; set; }
            public double Range { get; set; }
            public double HalfAngleDeg { get; set; }
            public double ValuePercent { get; set; }
            public double Distance { get; set; }
        }
    }
}
