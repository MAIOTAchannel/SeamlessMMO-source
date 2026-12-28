using System;
using UnityEngine;

/// <summary>
/// エンティティの HP を保持し、被ダメージと死亡を扱うコンポーネント。
///
/// ダメージの適用はサーバー権威で、<see cref="ApplyDamage"/> がその唯一の入口。
/// クライアント側のインスタンスは表示用に値を持つだけで、<see cref="SetFromServer"/> で
/// サーバーが配信した値をそのまま反映する（自前で減算しない）。
/// </summary>
public class EntityHealth : MonoBehaviour
{
    [Tooltip("最大 HP。")]
    [Min(1)]
    [SerializeField] private int maxHealth = 30;

    [SerializeField] private int currentHealth = -1;
    private bool _pendingDeath, _completionObserved;
    private int _pendingDamage, _pendingKillerEntityId;
    private long _generation;
    private EntityHealthDamageAdmission _inFlightAdmission;

    /// <summary>最大 HP。</summary>
    public int MaxHealth => maxHealth;

    /// <summary>現在 HP。</summary>
    public int CurrentHealth => currentHealth;

    /// <summary>HP が 0 以下になっているかどうか。</summary>
    public bool IsDead => currentHealth <= 0;
    /// <summary>A committed lethal event is waiting for its exact durable completion.</summary>
    public bool IsPendingDeath => _pendingDeath;
    internal long Generation => _generation;
    internal bool HasDamageAdmissionInFlight => _inFlightAdmission != null;

    /// <summary>
    /// ダメージが実際に適用されたときに発火します。
    /// 引数は (このコンポーネント, 適用ダメージ量, 攻撃者の entityId)。
    /// </summary>
    public event Action<EntityHealth, int, int> Damaged;

    /// <summary>
    /// HP が 0 以下になった瞬間に 1 度だけ発火します。引数は (このコンポーネント, 攻撃者の entityId)。
    /// </summary>
    public event Action<EntityHealth, int> Died;

    /// <summary>
    /// HP が回復したときに発火します。引数は (このコンポーネント, 回復量)。
    /// </summary>
    public event Action<EntityHealth, int> Healed;

    /// <summary>
    /// 被ダメージの適用直前に、ダメージ量の補正や無効化・シールド吸収を行うインターセプター。
    /// 引数は (対象Health, 入力ダメージ, 攻撃者EntityId, 攻撃者陣営)。
    /// 戻り値は実際に HP から減算すべき確定ダメージ（0 なら HP へのダメージは発生しない）。
    /// </summary>
    public Func<EntityHealth, int, int, CombatFaction, int> DamageFilter { get; set; }
    /// <summary>Server-only reservation factory. It is called after combat gates and before DamageFilter.</summary>
    internal Func<EntityHealth, int, int, CombatFaction, EntityHealthDamageAdmission> DamageAdmission { get; set; }
    internal event Action<EntityHealth, int, long> PendingDeathStarted;

    /// <summary>
    /// 現在 HP が未初期化（負値）の場合に最大値で埋めます。
    /// インスペクターでの明示設定や <see cref="Initialize"/> による上書きは尊重します。
    /// </summary>
    private void Awake()
    {
        if (currentHealth < 0)
            currentHealth = maxHealth;
    }

    /// <summary>
    /// 最大 HP と開始 HP を設定します。スポーン直後の初期化とゾーン間引き継ぎの両方で使います。
    /// </summary>
    /// <param name="newMaxHealth">設定する最大 HP。1 未満は 1 に丸めます。</param>
    /// <param name="startHealth">開始 HP。負値を渡すと最大 HP から開始します。</param>
    public void Initialize(int newMaxHealth, int startHealth = -1)
    {
        if (_pendingDeath || _inFlightAdmission != null)
            return;
        _completionObserved = false;
        maxHealth = Mathf.Max(1, newMaxHealth);
        currentHealth = startHealth < 0
            ? maxHealth
            : Mathf.Clamp(startHealth, 0, maxHealth);
        _generation++;
    }

    /// <summary>
    /// サーバーが配信した HP をクライアント側インスタンスへ反映します。イベントは発火しません。
    /// </summary>
    /// <param name="newCurrentHealth">サーバー上の現在 HP。</param>
    /// <param name="newMaxHealth">サーバー上の最大 HP。</param>
    public void SetFromServer(int newCurrentHealth, int newMaxHealth)
    {
        if (_pendingDeath || _inFlightAdmission != null)
            return;
        maxHealth = Mathf.Max(1, newMaxHealth);
        currentHealth = Mathf.Clamp(newCurrentHealth, 0, maxHealth);
    }

    /// <summary>
    /// ダメージを適用します。サーバーからのみ呼び出します。
    /// 量が 0 以下、陣営が敵対していない、既に死亡済みのいずれかであれば何もしません。
    /// </summary>
    /// <param name="amount">ダメージ量。</param>
    /// <param name="attackerEntityId">攻撃者の entityId。不明な場合は -1。</param>
    /// <param name="attackerFaction">攻撃者の陣営。</param>
    /// <returns>実際にダメージが適用された場合は <c>true</c>。</returns>
    public bool ApplyDamage(int amount, int attackerEntityId, CombatFaction attackerFaction)
    {
        if (amount <= 0 || IsDead || _pendingDeath || _inFlightAdmission != null)
            return false;

        if (!CombatIdentity.IsHostile(attackerFaction, CombatIdentity.GetFaction(gameObject)))
            return false;

        if (TryGetComponent(out CombatIdentity identity) && identity.IsDodgeInvulnerable(Time.unscaledTime))
            return false;

        EntityHealthDamageAdmission admission = null;
        if (DamageAdmission != null)
        {
            admission = DamageAdmission(this, amount, attackerEntityId, attackerFaction);
            // A configured server admission is authoritative: do not run filters or mutate HP without it.
            if (admission == null)
                return false;
            _inFlightAdmission = admission;
        }

        bool lethal = false;
        try
        {
            int finalDamage = amount;
            if (DamageFilter != null)
            {
                finalDamage = DamageFilter(this, amount, attackerEntityId, attackerFaction);
                if (finalDamage <= 0)
                    return true;
            }

            lethal = finalDamage >= currentHealth && admission != null;
            if (lethal)
            {
                // The completion normally arrives from the host drain, but the one-shot seam also
                // permits a synchronous implementation.  Publish the pending fence first so either
                // delivery order observes the same frozen lethal state.
                EnterPendingDeath(Mathf.Min(finalDamage, currentHealth), attackerEntityId);
                bool committed = admission.TryCommit(durable => CompletePendingDeath(admission, durable));
                if (!committed)
                    admission.Cancel(settled => CompleteCanceledAdmission(admission, settled));
                return true;
            }

            // 寄与集計は requested damage ではなく実際に HP から引けた値を使う。
            // ここで丸めないと、残 HP を超える最後の一撃がボス報酬資格を不当に満たせる。
            int appliedDamage = Mathf.Min(finalDamage, currentHealth);
            currentHealth -= appliedDamage;
            Damaged?.Invoke(this, appliedDamage, attackerEntityId);

            if (currentHealth <= 0)
                Died?.Invoke(this, attackerEntityId);

            return true;
        }
        finally
        {
            if (admission != null && !lethal)
                admission.Cancel(settled => CompleteCanceledAdmission(admission, settled));
        }
    }

    /// <summary>
    /// HP を回復します。サーバーからのみ呼び出します。
    /// 死亡中や量が0以下の場合は回復せず false を返します。最大 HP を超えません。
    /// </summary>
    /// <param name="amount">回復量。</param>
    /// <returns>実際に回復が行われた場合は <c>true</c>。</returns>
    public bool ApplyHeal(int amount)
    {
        if (amount <= 0 || IsDead || _pendingDeath || _inFlightAdmission != null)
            return false;

        int previousHealth = currentHealth;
        currentHealth = Mathf.Min(maxHealth, currentHealth + amount);
        int healedAmount = currentHealth - previousHealth;

        if (healedAmount <= 0)
            return false;

        Healed?.Invoke(this, healedAmount);
        return true;
    }

    /// <summary>
    /// レベルアップなどで最大 HP が変更されたときに呼び出します。
    /// 「失っているHP量を維持」して現在 HP を更新します。死亡中は 0 のままとし蘇生させません。
    /// </summary>
    /// <param name="newMaxHealth">新しい最大 HP。</param>
    public void UpdateMaxHealth(int newMaxHealth)
    {
        if (_pendingDeath || _inFlightAdmission != null)
            return;
        int targetMax = Mathf.Max(1, newMaxHealth);
        if (IsDead)
        {
            maxHealth = targetMax;
            currentHealth = 0;
            return;
        }

        int missingHealth = maxHealth - currentHealth;
        maxHealth = targetMax;
        currentHealth = Mathf.Clamp(maxHealth - missingHealth, 1, maxHealth);
    }

    private void EnterPendingDeath(int damage, int killerEntityId)
    {
        _pendingDeath = true;
        _pendingDamage = damage;
        _pendingKillerEntityId = killerEntityId;
        _completionObserved = false;
        PendingDeathStarted?.Invoke(this, killerEntityId, _generation);
    }

    private void CompletePendingDeath(EntityHealthDamageAdmission admission, bool durable)
    {
        if (!ReferenceEquals(_inFlightAdmission, admission) || _completionObserved)
            return;
        _completionObserved = true;
        if (!durable)
            return;
        int damage = _pendingDamage;
        int killer = _pendingKillerEntityId;
        _pendingDeath = false;
        _pendingDamage = 0;
        _pendingKillerEntityId = -1;
        _inFlightAdmission = null;
        currentHealth = 0;
        Damaged?.Invoke(this, damage, killer);
        Died?.Invoke(this, killer);
    }

    private void CompleteCanceledAdmission(EntityHealthDamageAdmission admission, bool settled)
    {
        if (settled && ReferenceEquals(_inFlightAdmission, admission) && !_pendingDeath)
            _inFlightAdmission = null;
    }



    /// <summary>
    /// 対象に <see cref="EntityHealth"/> が無ければ付与して返します。
    /// </summary>
    /// <param name="target">対象のゲームオブジェクト。</param>
    /// <returns>対象の <see cref="EntityHealth"/>。target が null の場合は null。</returns>
    public static EntityHealth Ensure(GameObject target)
    {
        if (target == null)
            return null;

        return target.TryGetComponent(out EntityHealth health)
            ? health
            : target.AddComponent<EntityHealth>();
    }
}


/// <summary>One-shot main-loop admission reserved before a damage filter runs.</summary>
internal sealed class EntityHealthDamageAdmission
{
    private readonly Func<Action<bool>, bool> _tryCommit;
    private readonly Action<Action<bool>> _cancel;
    private bool _commitStarted, _cancelStarted;

    internal EntityHealthDamageAdmission(Func<Action<bool>, bool> tryCommit, Action<Action<bool>> cancel)
    {
        _tryCommit = tryCommit ?? throw new ArgumentNullException(nameof(tryCommit));
        _cancel = cancel ?? throw new ArgumentNullException(nameof(cancel));
    }

    internal bool TryCommit(Action<bool> completion)
    {
        if (_commitStarted || _cancelStarted || completion == null)
            return false;
        try
        {
            _commitStarted = _tryCommit(completion);
            return _commitStarted;
        }
        catch
        {
            // A post-transfer exception has unknown ticket state. Keep the entity fenced and pending.
            _commitStarted = true;
            return false;
        }
    }

    internal void Cancel(Action<bool> settled)
    {
        if (_commitStarted || _cancelStarted)
            return;
        _cancelStarted = true;
        try
        {
            _cancel(settled ?? (_ => { }));
        }
        catch
        {
            // Cancellation state is unknown. Retain the reuse fence without replacing caller semantics.
        }
    }
}
