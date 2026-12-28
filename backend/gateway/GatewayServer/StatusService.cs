namespace GatewayServer
{
    /// <summary>
    /// プレイヤーの職。
    ///
    /// 現時点では**表示上の肩書きだけ**で、派生ステータスにもスキル解放にも影響しない。
    /// 職ごとの性能差を入れるとレベル計算と既存の戦闘バランスへ波及するため、
    /// まず「選べて、パーティから見える」ところまでを用意する。
    /// </summary>
    internal enum CharacterClass
    {
        /// <summary>初期値。職を選んでいない状態。</summary>
        Adventurer = 0,
        Warrior = 1,
        Mage = 2,
        Ranger = 3,
    }

    /// <summary>クライアントへ配信する、プレイヤー 1 人分のステータス。</summary>
    internal readonly record struct StatusSnapshot(
        int Level,
        int Experience,
        int ExperienceToNextLevel,
        int UnspentSkillPoints,
        int MaxHealth,
        int MaxMana,
        int Attack,
        CharacterClass Class);

    /// <summary>
    /// 経験値・レベルと、そこから決まる派生ステータスを保持するサービス。
    ///
    /// 経験値は Quest 報酬受取とエネミー撃破に連動して加算されるが、
    /// Quest 側の内部カウンタとは接続せず、このサービスが独自に保持する（責務の分離）。
    /// ネットワークには一切触れないため、そのまま単体テストできる。
    /// 仕様は docs/status-system-spec.md 第 3・4 章に対応する。
    /// </summary>
    internal sealed class StatusService
    {
        private const int BaseMaxHealth = 100;
        private const int MaxHealthPerLevel = 20;
        private const int BaseMaxMana = 50;
        private const int MaxManaPerLevel = 10;
        private const int BaseAttack = 10;
        private const int AttackPerLevel = 2;

        /// <summary>UserId → 状態。</summary>
        private readonly Dictionary<string, StatusState> _stateByUserId = new(StringComparer.Ordinal);

        /// <summary>指定ユーザーの現在の状態を返します（未作成なら Lv1・EXP0 で作成する）。</summary>
        public StatusSnapshot GetSnapshot(string userId)
        {
            StatusState state = GetOrCreateUser(userId);
            return BuildSnapshot(state);
        }

        /// <summary>永続化済み DTO から、実行時状態を変更せずに派生値を解決します。</summary>
        public static StatusSnapshot ResolveSnapshot(Persistence.StatusStateDto dto)
        {
            int level = Math.Max(1, dto?.Level ?? 1);
            int experience = Math.Max(0, dto?.Experience ?? 0);
            int points = Math.Max(0, dto?.UnspentSkillPoints ?? 0);
            int classValue = dto?.CharacterClass ?? (int)CharacterClass.Adventurer;
            CharacterClass characterClass = Enum.IsDefined(typeof(CharacterClass), classValue)
                ? (CharacterClass)classValue
                : CharacterClass.Adventurer;
            return new StatusSnapshot(
                level,
                experience,
                RequiredExperienceFor(level),
                points,
                BaseMaxHealth + (level - 1) * MaxHealthPerLevel,
                BaseMaxMana + (level - 1) * MaxManaPerLevel,
                BaseAttack + (level - 1) * AttackPerLevel,
                characterClass);
        }

        /// <summary>
        /// 経験値を加算し、必要経験値の閾値を超えた分だけレベルを上げます。
        /// 一度に複数レベル分の経験値を得ても正しく段階的にレベルが上がります。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="amount">加算する経験値。0 以下は無視します。</param>
        /// <returns>加算後の状態。</returns>
        public StatusSnapshot GrantExperience(string userId, int amount)
        {
            StatusState state = GetOrCreateUser(userId);
            if (amount > 0)
                state.Experience += amount;

            while (state.Experience >= RequiredExperienceFor(state.Level))
            {
                state.Experience -= RequiredExperienceFor(state.Level);
                state.Level++;
                state.UnspentSkillPoints++;
            }

            return BuildSnapshot(state);
        }

        /// <summary>
        /// 職を変更します。未定義の値は無視して現在の職を保ちます。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="characterClass">設定する職。</param>
        /// <returns>変更後の状態。</returns>
        public StatusSnapshot SetClass(string userId, CharacterClass characterClass)
        {
            StatusState state = GetOrCreateUser(userId);
            if (Enum.IsDefined(typeof(CharacterClass), characterClass))
                state.Class = characterClass;

            return BuildSnapshot(state);
        }

        /// <summary>未使用スキルポイントを、要求された分だけ消費します。</summary>
        public bool TrySpendSkillPoints(string userId, int amount)
        {
            if (amount <= 0)
                return false;

            StatusState state = GetOrCreateUser(userId);
            if (state.UnspentSkillPoints < amount)
                return false;

            state.UnspentSkillPoints -= amount;
            return true;
        }

        /// <summary>
        /// 永続化用に現在の状態を書き出します（docs/system-gap-analysis.md 4.5）。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>保存用 DTO。</returns>
        public Persistence.StatusStateDto ExportState(string userId)
        {
            StatusState state = GetOrCreateUser(userId);
            return new Persistence.StatusStateDto
            {
                Level = state.Level,
                Experience = state.Experience,
                UnspentSkillPoints = state.UnspentSkillPoints,
                CharacterClass = (int)state.Class,
            };
        }

        /// <summary>
        /// 保存済みの状態を読み込み、メモリ上の状態を置き換えます。
        /// 壊れた値（Lv0 以下・負の経験値・未知の職）は安全側の既定値へ丸めます。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="dto">保存されていた DTO。</param>
        public void ImportState(string userId, Persistence.StatusStateDto dto)
        {
            StatusState state = GetOrCreateUser(userId);
            state.Level = Math.Max(1, dto.Level);
            state.Experience = Math.Max(0, dto.Experience);
            state.UnspentSkillPoints = Math.Max(0, dto.UnspentSkillPoints);
            state.Class = Enum.IsDefined(typeof(CharacterClass), dto.CharacterClass)
                ? (CharacterClass)dto.CharacterClass
                : CharacterClass.Adventurer;
        }

        /// <summary>ログアウト等でメモリ上の状態を捨てます。保存済みデータには触れません。</summary>
        /// <param name="userId">対象ユーザー。</param>
        public void Forget(string userId) => _stateByUserId.Remove(userId);

        /// <summary>レベル `level` から `level + 1` へ上がるのに必要な経験値。</summary>
        private static int RequiredExperienceFor(int level) => 100 * level;

        private static StatusSnapshot BuildSnapshot(StatusState state) => new(
            state.Level,
            state.Experience,
            RequiredExperienceFor(state.Level),
            state.UnspentSkillPoints,
            BaseMaxHealth + (state.Level - 1) * MaxHealthPerLevel,
            BaseMaxMana + (state.Level - 1) * MaxManaPerLevel,
            BaseAttack + (state.Level - 1) * AttackPerLevel,
            state.Class);

        private StatusState GetOrCreateUser(string userId)
        {
            if (!_stateByUserId.TryGetValue(userId, out StatusState? state))
            {
                state = new StatusState();
                _stateByUserId[userId] = state;
            }

            return state;
        }

        /// <summary>1 ユーザー分のレベル・経験値・職。</summary>
        private sealed class StatusState
        {
            public int Level = 1;
            public int Experience;
            public int UnspentSkillPoints;
            public CharacterClass Class = CharacterClass.Adventurer;
        }
    }
}
