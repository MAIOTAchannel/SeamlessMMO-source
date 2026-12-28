using Seamless.ZoneTransfer;

namespace GatewayServer
{
    internal enum SkillLoadoutResult { Changed, InvalidSlot, UnknownSkill, Locked }
    internal enum SkillCommandResult { Changed, UnknownSkill, Locked, OnCooldown }
    internal enum SkillLearnResult { Changed, UnknownSkill, AlreadyLearned, LevelTooLow, ParentNotLearned, NotEnoughPoints }

    internal readonly record struct SkillSnapshot(
        string SkillId, string Name, string Description, int RequiredLevel, int PointCost,
        string ParentSkillId, int TreeRow, int TreeColumn, double CooldownSeconds,
        bool IsUnlocked, bool IsLearned, bool CanUnlock, double RemainingCooldownSeconds);

    /// <summary>スキルツリー、クールダウン、6枠のロードアウトをサーバー権威で保持します。</summary>
    internal sealed class SkillService
    {
        public const int LoadoutSlotCount = 6;
        private readonly SkillCatalog _catalog;
        private readonly Dictionary<string, Dictionary<string, DateTime>> _lastUsedByUserId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _loadoutByUserId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _learnedByUserId = new(StringComparer.Ordinal);

        public SkillService(SkillCatalog catalog) => _catalog = catalog;
        public bool IsEnabled => _catalog.Skills.Count > 0;
        public bool TryGetDefinition(string skillId, out SkillDefinition definition) => _catalog.TryGet(skillId, out definition);
        public IReadOnlyList<SkillSnapshot> GetSnapshots(string userId, int level, DateTime nowUtc, int skillPoints = 0)
            => _catalog.Skills.Select(definition => BuildSnapshot(userId, definition, level, nowUtc, skillPoints)).ToArray();
        public SkillSnapshot? GetSnapshot(string userId, string skillId, int level, DateTime nowUtc, int skillPoints = 0)
            => _catalog.TryGet(skillId, out SkillDefinition definition) ? BuildSnapshot(userId, definition, level, nowUtc, skillPoints) : null;
        public SkillLearnResult Learn(string userId, string skillId, int level, int availablePoints, out int spentPoints)
        {
            spentPoints = 0;
            if (!_catalog.TryGet(skillId, out SkillDefinition definition)) return SkillLearnResult.UnknownSkill;
            HashSet<string> learned = GetOrCreateLearned(userId);
            if (learned.Contains(definition.Id)) return SkillLearnResult.AlreadyLearned;
            if (level < definition.RequiredLevel) return SkillLearnResult.LevelTooLow;
            if (!string.IsNullOrEmpty(definition.ParentSkillId) && !learned.Contains(definition.ParentSkillId)) return SkillLearnResult.ParentNotLearned;
            if (availablePoints < definition.PointCost) return SkillLearnResult.NotEnoughPoints;
            learned.Add(definition.Id);
            spentPoints = definition.PointCost;
            return SkillLearnResult.Changed;
        }

        /// <summary>
        /// クールダウンを開始せずに、スキルが現在使用可能かどうかを判定します。
        /// Zone サーバーへの実行依頼前の事前検証に使用します。
        /// </summary>
        public SkillCommandResult CanUse(string userId, string skillId, int level, DateTime nowUtc)
        {
            if (!_catalog.TryGet(skillId, out SkillDefinition definition)) return SkillCommandResult.UnknownSkill;
            if (level < definition.RequiredLevel || !GetOrCreateLearned(userId).Contains(definition.Id)) return SkillCommandResult.Locked;
            if (GetRemainingCooldownSeconds(userId, definition, nowUtc) > 0d) return SkillCommandResult.OnCooldown;
            return SkillCommandResult.Changed;
        }

        public SkillCommandResult Use(string userId, string skillId, int level, DateTime nowUtc)
        {
            if (!_catalog.TryGet(skillId, out SkillDefinition definition)) return SkillCommandResult.UnknownSkill;
            if (level < definition.RequiredLevel || !GetOrCreateLearned(userId).Contains(definition.Id)) return SkillCommandResult.Locked;
            if (GetRemainingCooldownSeconds(userId, definition, nowUtc) > 0d) return SkillCommandResult.OnCooldown;
            GetOrCreateLastUsed(userId)[definition.Id] = nowUtc;
            return SkillCommandResult.Changed;
        }

        /// <summary>
        /// Exports the actual in-memory cooldown authority after a source drain. The contract
        /// uses a rounded-up millisecond duration, never its source wall-clock deadline.
        /// </summary>
        public IReadOnlyList<ZoneTransferSkillCooldown> ExportCooldownsForTransfer(string userId, DateTime nowUtc)
        {
            if (!_lastUsedByUserId.TryGetValue(userId, out Dictionary<string, DateTime>? lastUsed)) return Array.Empty<ZoneTransferSkillCooldown>();
            var result = new List<ZoneTransferSkillCooldown>();
            foreach (SkillDefinition definition in _catalog.Skills.OrderBy(x => x.Id, StringComparer.Ordinal))
            {
                if (!lastUsed.ContainsKey(definition.Id)) continue;
                double remaining = GetRemainingCooldownSeconds(userId, definition, nowUtc);
                if (remaining <= 0d) continue;
                long milliseconds = (long)Math.Ceiling(remaining * 1000d);
                if (milliseconds <= 0) milliseconds = 1;
                if (milliseconds > ZoneTransferSkillHandoffPayload.MaximumCooldownMilliseconds) milliseconds = ZoneTransferSkillHandoffPayload.MaximumCooldownMilliseconds;
                result.Add(new ZoneTransferSkillCooldown(definition.Id, milliseconds));
            }
            return result;
        }

        public IReadOnlyList<string> GetLoadout(string userId) => _loadoutByUserId.TryGetValue(userId, out string[]? loadout) ? loadout : CreateEmptyLoadout();
        public SkillLoadoutResult AssignSlot(string userId, int slot, string skillId, int level)
        {
            if (slot < 0 || slot >= LoadoutSlotCount) return SkillLoadoutResult.InvalidSlot;
            string[] loadout = GetOrCreateLoadout(userId);
            if (string.IsNullOrEmpty(skillId)) { loadout[slot] = string.Empty; return SkillLoadoutResult.Changed; }
            if (!_catalog.TryGet(skillId, out SkillDefinition definition)) return SkillLoadoutResult.UnknownSkill;
            if (level < definition.RequiredLevel || !GetOrCreateLearned(userId).Contains(definition.Id)) return SkillLoadoutResult.Locked;
            for (int i = 0; i < loadout.Length; i++) if (i != slot && loadout[i] == definition.Id) loadout[i] = string.Empty;
            loadout[slot] = definition.Id;
            return SkillLoadoutResult.Changed;
        }

        public IReadOnlyList<int> PruneLockedSlots(string userId, int level)
        {
            if (!_loadoutByUserId.TryGetValue(userId, out string[]? loadout)) return Array.Empty<int>();
            var cleared = new List<int>(); HashSet<string> learned = GetOrCreateLearned(userId);
            for (int i = 0; i < loadout.Length; i++)
            {
                if (string.IsNullOrEmpty(loadout[i])) continue;
                if (_catalog.TryGet(loadout[i], out SkillDefinition definition) && level >= definition.RequiredLevel && learned.Contains(definition.Id)) continue;
                loadout[i] = string.Empty; cleared.Add(i);
            }
            return cleared;
        }

        /// <summary>
        /// 永続化用に習得済みスキルとロードアウトを書き出します（docs/system-gap-analysis.md 4.5）。
        /// クールダウンは保存しない（再起動をまたいで引き継ぐ必要が無く、時計ずれで固まる事故を避ける）。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>保存用 DTO。</returns>
        public Persistence.SkillStateDto ExportState(string userId) => new()
        {
            LearnedSkillIds = GetOrCreateLearned(userId).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            Loadout = (string[])GetOrCreateLoadout(userId).Clone(),
        };

        /// <summary>
        /// 保存済みの習得状況とロードアウトを読み込みます。
        /// カタログに無いスキルは捨て、初期解放スキル（親を持たないもの）は常に習得済みにします。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="dto">保存されていた DTO。</param>
        public void ImportState(string userId, Persistence.SkillStateDto dto)
        {
            HashSet<string> learned = GetOrCreateLearned(userId);
            learned.Clear();
            foreach (SkillDefinition definition in _catalog.Skills)
                if (string.IsNullOrEmpty(definition.ParentSkillId)) learned.Add(definition.Id);
            foreach (string skillId in dto.LearnedSkillIds)
                if (_catalog.TryGet(skillId, out SkillDefinition definition)) learned.Add(definition.Id);

            string[] loadout = GetOrCreateLoadout(userId);
            Array.Fill(loadout, string.Empty);
            for (int slot = 0; slot < loadout.Length && slot < dto.Loadout.Count; slot++)
            {
                string skillId = dto.Loadout[slot];
                if (string.IsNullOrEmpty(skillId) || !_catalog.TryGet(skillId, out SkillDefinition definition)) continue;
                if (!learned.Contains(definition.Id)) continue;
                loadout[slot] = definition.Id;
            }

            // 保存時点のクールダウンは引き継がない。
            _lastUsedByUserId.Remove(userId);
        }

        /// <summary>ログアウト等でメモリ上の状態を捨てます。保存済みデータには触れません。</summary>
        /// <param name="userId">対象ユーザー。</param>
        public void Forget(string userId)
        {
            _learnedByUserId.Remove(userId);
            _loadoutByUserId.Remove(userId);
            _lastUsedByUserId.Remove(userId);
        }

        private SkillSnapshot BuildSnapshot(string userId, SkillDefinition definition, int level, DateTime nowUtc, int points)
        {
            HashSet<string> learned = GetOrCreateLearned(userId);
            bool isLearned = learned.Contains(definition.Id);
            bool requirementsMet = level >= definition.RequiredLevel && (string.IsNullOrEmpty(definition.ParentSkillId) || learned.Contains(definition.ParentSkillId));
            return new SkillSnapshot(definition.Id, definition.Name, definition.Description, definition.RequiredLevel, definition.PointCost,
                definition.ParentSkillId, definition.TreeRow, definition.TreeColumn, definition.CooldownSeconds,
                isLearned && level >= definition.RequiredLevel, isLearned, !isLearned && requirementsMet && points >= definition.PointCost,
                GetRemainingCooldownSeconds(userId, definition, nowUtc));
        }
        private HashSet<string> GetOrCreateLearned(string userId)
        {
            if (_learnedByUserId.TryGetValue(userId, out HashSet<string>? learned)) return learned;
            learned = new HashSet<string>(_catalog.Skills.Where(s => string.IsNullOrEmpty(s.ParentSkillId)).Select(s => s.Id), StringComparer.Ordinal);
            _learnedByUserId[userId] = learned; return learned;
        }
        private string[] GetOrCreateLoadout(string userId)
        {
            if (_loadoutByUserId.TryGetValue(userId, out string[]? loadout)) return loadout;
            loadout = CreateEmptyLoadout(); _loadoutByUserId[userId] = loadout; return loadout;
        }
        private static string[] CreateEmptyLoadout() => Enumerable.Repeat(string.Empty, LoadoutSlotCount).ToArray();
        private Dictionary<string, DateTime> GetOrCreateLastUsed(string userId)
        {
            if (_lastUsedByUserId.TryGetValue(userId, out Dictionary<string, DateTime>? value)) return value;
            value = new Dictionary<string, DateTime>(StringComparer.Ordinal); _lastUsedByUserId[userId] = value; return value;
        }
        private double GetRemainingCooldownSeconds(string userId, SkillDefinition definition, DateTime nowUtc)
        {
            if (!_lastUsedByUserId.TryGetValue(userId, out Dictionary<string, DateTime>? lastUsed) || !lastUsed.TryGetValue(definition.Id, out DateTime usedAt)) return 0d;
            return Math.Max(0d, definition.CooldownSeconds - (nowUtc - usedAt).TotalSeconds);
        }
    }
}
