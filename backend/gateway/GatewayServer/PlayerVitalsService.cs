namespace GatewayServer
{
    /// <summary>クライアントへ配信する、プレイヤー 1 人分の生存値。</summary>
    internal readonly record struct VitalsSnapshot(
        int CurrentHealth,
        int MaxHealth,
        int CurrentMana,
        int MaxMana);

    /// <summary>
    /// プレイヤーの現在 HP / MP を保持するサービス。
    ///
    /// 戦闘判定はゾーンサーバーが持つため、Gateway は HP を計算しない。ゾーンから届く
    /// 報告（<see cref="PlayerVitalsReportPacket"/>）を写し取り、パーティ配信のときに読むだけ。
    /// これが無いと、別ゾーンに居るパーティメンバーの HP はどこからも取れない
    /// （そのメンバーのエンティティは自分のゾーンに存在しないため）。
    ///
    /// MP は消費する仕組みがまだ無いので、上限が決まった時点で満タンにしている。
    /// 消費が入ったらゾーン側から報告してもらう形へ移せるよう、HP と同じ形で持っておく。
    /// </summary>
    internal sealed class PlayerVitalsService
    {
        /// <summary>UserId → 生存値。</summary>
        private readonly Dictionary<string, Vitals> _vitalsByUserId = new(StringComparer.Ordinal);

        /// <summary>
        /// ゾーンから届いた HP を反映します。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="currentHealth">現在 HP。</param>
        /// <param name="maxHealth">最大 HP。0 以下なら既存値を保ちます。</param>
        /// <returns>値が変化したら true。変わっていなければ再配信を省けます。</returns>
        public bool ReportHealth(string userId, int currentHealth, int maxHealth)
        {
            Vitals vitals = GetOrCreate(userId);

            int newMax = maxHealth > 0 ? maxHealth : vitals.MaxHealth;
            int newCurrent = Math.Clamp(currentHealth, 0, newMax > 0 ? newMax : currentHealth);

            if (vitals.CurrentHealth == newCurrent && vitals.MaxHealth == newMax)
                return false;

            vitals.CurrentHealth = newCurrent;
            vitals.MaxHealth = newMax;
            return true;
        }

        /// <summary>
        /// レベルから決まる上限を反映します。上限が上がった分は現在値へも足し、
        /// 上限が下がったときは現在値を上限まで切り詰めます。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <param name="maxHealth">最大 HP。</param>
        /// <param name="maxMana">最大 MP。</param>
        public void ApplyDerivedMaximums(string userId, int maxHealth, int maxMana)
        {
            Vitals vitals = GetOrCreate(userId);

            // 初回は満タンで始める。ゾーンから HP 報告が来たらそちらで上書きされる。
            if (vitals.MaxHealth <= 0)
            {
                vitals.CurrentHealth = maxHealth;
                vitals.MaxHealth = maxHealth;
            }
            else
            {
                int oldMax = vitals.MaxHealth;
                vitals.MaxHealth = maxHealth;
                if (vitals.CurrentHealth > 0)
                {
                    // 失っている HP 量を維持（例: 100中30HP(損失70) -> 最大120なら50/120）
                    int lostHp = Math.Max(0, oldMax - vitals.CurrentHealth);
                    vitals.CurrentHealth = Math.Clamp(maxHealth - lostHp, 1, maxHealth);
                }
                else
                {
                    // 死亡中は 0 を維持し、レベルアップによる自動蘇生を防ぐ
                    vitals.CurrentHealth = 0;
                }
            }

            // MP を減らす仕組みがまだ無いので常に満タン。
            vitals.MaxMana = maxMana;
            vitals.CurrentMana = maxMana;
        }

        /// <summary>
        /// 指定ユーザーの生存値を返します。まだ何も分かっていなければ 0 埋めで返します。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>生存値。</returns>
        public VitalsSnapshot GetSnapshot(string userId)
            => _vitalsByUserId.TryGetValue(userId, out Vitals? vitals)
                ? new VitalsSnapshot(vitals.CurrentHealth, vitals.MaxHealth, vitals.CurrentMana, vitals.MaxMana)
                : default;

        /// <summary>切断したユーザーの値を捨てます。</summary>
        /// <param name="userId">対象ユーザー。</param>
        public void Forget(string userId) => _vitalsByUserId.Remove(userId);

        private Vitals GetOrCreate(string userId)
        {
            if (!_vitalsByUserId.TryGetValue(userId, out Vitals? vitals))
            {
                vitals = new Vitals();
                _vitalsByUserId[userId] = vitals;
            }

            return vitals;
        }

        private sealed class Vitals
        {
            public int CurrentHealth;
            public int MaxHealth;
            public int CurrentMana;
            public int MaxMana;
        }
    }
}
