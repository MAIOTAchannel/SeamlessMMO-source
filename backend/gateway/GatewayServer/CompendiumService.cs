namespace GatewayServer
{
    internal readonly record struct CompendiumSnapshot(string EntryId, bool IsEnemy, string Name, bool IsDiscovered, int KillCount);

    /// <summary>接続中ユーザーの発見物と撃破数を保持し、図鑑表示用の状態を提供します。</summary>
    internal sealed class CompendiumService
    {
        private readonly Dictionary<string, UserCompendium> _stateByUserId = new(StringComparer.Ordinal);

        public void DiscoverItem(string userId, ItemDefinition item) => GetOrCreate(userId).ItemIds.Add(item.Id);
        public void RecordKill(string userId, string enemyId)
        {
            UserCompendium state = GetOrCreate(userId);
            state.KillsByEnemyId[enemyId] = state.KillsByEnemyId.GetValueOrDefault(enemyId) + 1;
        }
        public IReadOnlyList<CompendiumSnapshot> GetSnapshots(string userId, IReadOnlyList<ItemDefinition> items)
        {
            UserCompendium state = GetOrCreate(userId);
            var results = items.Select(item => new CompendiumSnapshot(item.Id, false, item.Name, state.ItemIds.Contains(item.Id), 0)).ToList();
            results.AddRange(state.KillsByEnemyId.OrderBy(pair => pair.Key).Select(pair => new CompendiumSnapshot(pair.Key, true, pair.Key, true, pair.Value)));
            return results;
        }
        /// <summary>永続化用に発見物と撃破数を書き出します（docs/system-gap-analysis.md 4.5）。</summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>保存用 DTO。</returns>
        public Persistence.CompendiumStateDto ExportState(string userId)
        {
            UserCompendium state = GetOrCreate(userId);
            return new Persistence.CompendiumStateDto
            {
                DiscoveredItemIds = state.ItemIds.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
                Kills = state.KillsByEnemyId
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new Persistence.EnemyKillCountDto { EnemyId = pair.Key, Count = pair.Value })
                    .ToArray(),
            };
        }

        /// <summary>保存済みの図鑑状態を読み込み、メモリ上の状態を置き換えます。</summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="dto">保存されていた DTO。</param>
        public void ImportState(string userId, Persistence.CompendiumStateDto dto)
        {
            UserCompendium state = GetOrCreate(userId);
            state.ItemIds.Clear();
            state.KillsByEnemyId.Clear();
            foreach (string itemId in dto.DiscoveredItemIds)
                if (!string.IsNullOrEmpty(itemId)) state.ItemIds.Add(itemId);
            foreach (Persistence.EnemyKillCountDto kill in dto.Kills)
                if (!string.IsNullOrEmpty(kill.EnemyId) && kill.Count > 0) state.KillsByEnemyId[kill.EnemyId] = kill.Count;
        }

        /// <summary>ログアウト等でメモリ上の状態を捨てます。保存済みデータには触れません。</summary>
        /// <param name="userId">対象ユーザー。</param>
        public void Forget(string userId) => _stateByUserId.Remove(userId);

        private UserCompendium GetOrCreate(string userId)
        {
            if (_stateByUserId.TryGetValue(userId, out UserCompendium? state)) return state;
            state = new UserCompendium(); _stateByUserId[userId] = state; return state;
        }
        private sealed class UserCompendium
        {
            public HashSet<string> ItemIds { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, int> KillsByEnemyId { get; } = new(StringComparer.Ordinal);
        }
    }
}
