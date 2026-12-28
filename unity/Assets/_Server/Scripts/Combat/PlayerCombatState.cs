using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// プレイヤーごとのサーバー権威戦闘ステータスと一時効果（バフ・デバフ・構え・シールド）を保持・管理します。
/// ゾーンサーバー権威で動作し、クライアントからの直接改ざんを防ぎます。
/// 仕様: docs/gemini-combat-skill-integration-instructions_20260908.md §6
/// </summary>
public class PlayerCombatState : MonoBehaviour
{
    private const int MaxExecutionHistory = 32;

    [Tooltip("基礎攻撃力。Gateway の StatusService が確定した値を同期します。")]
    [SerializeField] private int baseAttack = 10;

    [Tooltip("基礎最大HP。Gateway の StatusService が確定した値を同期します。")]
    [SerializeField] private int baseMaxHealth = 100;

    [Tooltip("body 装備から Gateway が静的カタログで導出した固定防御値。")]
    [SerializeField] private int flatDefense;

    // --- 一時効果（バフ・シールド・構え・持続回復） ---

    /// <summary>Guard（防御姿勢）の有効期限（Time.unscaledTime 基準）。</summary>
    public float GuardEndTime { get; private set; }
    public float GuardReductionPercent { get; private set; } = 0.5f;

    /// <summary>Berserk（奮起）の有効期限（Time.unscaledTime 基準）。</summary>
    public float BerserkEndTime { get; private set; }
    public float BerserkMultiplier { get; private set; } = 1.5f;

    /// <summary>Counter（反撃の構え）の有効期限（Time.unscaledTime 基準）。</summary>
    public float CounterEndTime { get; private set; }

    /// <summary>Barrier（魔力障壁）の有効期限（Time.unscaledTime 基準）。</summary>
    public float BarrierEndTime { get; private set; }
    public int BarrierAmount { get; private set; }

    /// <summary>Regeneration（再生）の有効期限（Time.unscaledTime 基準）。</summary>
    public float RegenEndTime { get; private set; }
    public float NextRegenTickTime { get; private set; }
    public int RegenTickAmount { get; private set; }

    /// <summary>不利な一時効果（デバフ）が付与されているか。</summary>
    public bool HasNegativeEffect { get; private set; }

    /// <summary>重複実行防止用の ExecutionId 履歴。</summary>
    private readonly HashSet<long> _recentExecutionIds = new();
    private readonly Queue<long> _executionIdOrder = new();

    public int BaseAttack
    {
        get => baseAttack;
        set => baseAttack = Mathf.Max(1, value);
    }

    public int BaseMaxHealth
    {
        get => baseMaxHealth;
        set => baseMaxHealth = Mathf.Max(1, value);
    }

    public int FlatDefense
    {
        get => flatDefense;
        private set => flatDefense = Mathf.Max(0, value);
    }

    public void SetBaseStats(int attack, int maxHealth)
    {
        BaseAttack = attack;
        BaseMaxHealth = maxHealth;
    }

    /// <summary>Gateway が静的カタログと現在の body 装備から導出した固定防御値を反映します。</summary>
    public void SetFlatDefense(int value)
    {
        FlatDefense = value;
    }

    public bool HasGuard => IsGuardActive(Time.unscaledTime);
    public bool HasBerserk => IsBerserkActive(Time.unscaledTime);
    public bool HasCounterStance => IsCounterActive(Time.unscaledTime);

    public bool IsGuardActive(float now) => now < GuardEndTime;
    public bool IsBerserkActive(float now) => now < BerserkEndTime;
    public bool IsCounterActive(float now) => now < CounterEndTime;
    public bool IsBarrierActive(float now) => now < BarrierEndTime && BarrierAmount > 0;
    public bool IsRegenActive(float now) => now < RegenEndTime;

    /// <summary>何らかの期限付き効果が稼働中かを返します（更新リスト管理用）。</summary>
    public bool HasActiveEffects(float now)
        => IsGuardActive(now) || IsBerserkActive(now) || IsCounterActive(now) || IsBarrierActive(now) || IsRegenActive(now);

    /// <summary>
    /// 指定された ExecutionId が既に処理済みかを判定し、未処理なら履歴へ記録します。
    /// </summary>
    public bool TryRecordExecution(long executionId)
    {
        if (executionId <= 0)
            return true; // 0以下は重複排除対象外として処理を通す

        if (_recentExecutionIds.Contains(executionId))
            return false;

        if (_executionIdOrder.Count >= MaxExecutionHistory)
        {
            long oldest = _executionIdOrder.Dequeue();
            _recentExecutionIds.Remove(oldest);
        }

        _recentExecutionIds.Add(executionId);
        _executionIdOrder.Enqueue(executionId);
        return true;
    }

    // -------------------------------------------------------------------------
    // スキル効果の適用
    // -------------------------------------------------------------------------

    /// <summary>Guard を付与します（5秒間 確定ダメージ50%軽減）。</summary>
    public void ApplyGuard(float durationSec, float reductionPercent, float now)
    {
        GuardEndTime = now + Mathf.Max(0.1f, durationSec);
        GuardReductionPercent = Mathf.Clamp01(reductionPercent);
    }

    public void ApplyGuard(float reductionPercent, float durationSec)
        => ApplyGuard(durationSec, reductionPercent > 1f ? reductionPercent / 100f : reductionPercent, Time.unscaledTime);

    /// <summary>Berserk を付与します（8秒間 与ダメ150%。再適用は加算せず期限更新）。</summary>
    public void ApplyBerserk(float durationSec, float multiplier, float now)
    {
        BerserkEndTime = now + Mathf.Max(0.1f, durationSec);
        BerserkMultiplier = Mathf.Max(1.0f, multiplier);
    }

    public void ApplyBerserk(float valuePercent, float durationSec)
        => ApplyBerserk(durationSec, valuePercent > 1.0f && valuePercent < 100f ? 1.0f + valuePercent / 100f : valuePercent, Time.unscaledTime);

    /// <summary>Counter を付与します（2秒間の構え）。</summary>
    public void ApplyCounter(float durationSec, float now)
    {
        CounterEndTime = now + Mathf.Max(0.1f, durationSec);
    }

    public void ApplyCounterStance(float durationSec)
        => ApplyCounter(durationSec, Time.unscaledTime);

    /// <summary>Counter を消費（解除）します。</summary>
    public void ConsumeCounter()
    {
        CounterEndTime = 0f;
    }

    /// <summary>
    /// Barrier を付与します（Attack * 2 の一時シールドを8秒）。
    /// 再適用は加算せず、大きい残量と新しい期限を採用します。
    /// </summary>
    public void ApplyBarrier(int shieldAmount, float durationSec, float now)
    {
        float newEndTime = now + Mathf.Max(0.1f, durationSec);
        BarrierAmount = Mathf.Max(BarrierAmount, shieldAmount);
        BarrierEndTime = Mathf.Max(BarrierEndTime, newEndTime);
    }

    public void ApplyBarrier(int shieldAmount, float durationSec)
        => ApplyBarrier(shieldAmount, durationSec, Time.unscaledTime);

    /// <summary>
    /// Regeneration を付与します（6秒間、1秒ごとに最大HPの5%回復。重複せず期限更新）。
    /// </summary>
    public void ApplyRegeneration(float durationSec, int tickAmount, float now)
    {
        RegenEndTime = now + Mathf.Max(0.1f, durationSec);
        NextRegenTickTime = now + 1.0f;
        RegenTickAmount = Mathf.Max(1, tickAmount);
    }

    public int TickRegeneration(float now)
        => ProcessRegenTick(now);

    /// <summary>不利な一時効果を付与します（Purify 解除検証用）。</summary>
    public void SetNegativeEffect(bool active)
    {
        HasNegativeEffect = active;
    }

    /// <summary>Purify を適用し、不利な一時効果を解除します。</summary>
    public void PurifyEffects()
    {
        HasNegativeEffect = false;
    }

    /// <summary>
    /// 対象の EntityHealth と連携し、被ダメージ時の Counter / Barrier / FlatDefense / Guard 処理を登録します。
    /// </summary>
    public void SetupWithHealth(EntityHealth health)
    {
        if (health != null)
        {
            health.DamageFilter = OnFilterIncomingDamage;
        }
    }

    private int OnFilterIncomingDamage(EntityHealth health, int amount, int attackerEntityId, CombatFaction attackerFaction)
    {
        float now = Time.unscaledTime;
        int barrier = BarrierAmount;
        var result = ProcessIncomingDamage(
            amount,
            ref barrier,
            IsBarrierActive(now),
            IsGuardActive(now),
            GuardReductionPercent,
            IsCounterActive(now),
            BaseAttack,
            FlatDefense);

        BarrierAmount = barrier;

        if (result.Countered)
        {
            ConsumeCounter();
            // 攻撃者が同じゾーンに存在していれば反射
            if (attackerEntityId >= 0)
            {
                GameObject attackerObj = NetworkEntityManager.GetEntity(attackerEntityId);
                if (attackerObj != null && attackerObj.TryGetComponent(out EntityHealth attackerHealth) && !attackerHealth.IsDead)
                {
                    int myEntityId = NetworkEntityManager.GetEntityId(gameObject);
                    // Counter is a new attack by this player. Replace the incoming attack's
                    // frozen origin through the same authority path used by player skills.
                    var combat = FindFirstObjectByType<ServerCombatSystem>();
                    if (combat != null)
                        combat.ApplyAuthoritativeDamage(attackerHealth, result.ReflectedDamage, myEntityId, CombatFaction.Player);
                    else
                        attackerHealth.ApplyDamage(result.ReflectedDamage, myEntityId, CombatFaction.Player);
                }
            }
            return 0;
        }

        return result.FinalDamageToHealth;
    }

    /// <summary>
    /// 死亡、切断、ゾーン移動時にすべての一時効果を解除します。
    /// </summary>
    public void ResetEffects()
    {
        GuardEndTime = 0f;
        BerserkEndTime = 0f;
        CounterEndTime = 0f;
        BarrierEndTime = 0f;
        BarrierAmount = 0;
        RegenEndTime = 0f;
        NextRegenTickTime = 0f;
        RegenTickAmount = 0;
        HasNegativeEffect = false;
        _recentExecutionIds.Clear();
        _executionIdOrder.Clear();
    }

    /// <summary>
    /// Regeneration の tick を処理します。回復が発生した場合は回復量を返します（未発生時は 0）。
    /// </summary>
    public int ProcessRegenTick(float now)
    {
        if (!IsRegenActive(now) || now < NextRegenTickTime)
            return 0;

        NextRegenTickTime += 1.0f;
        return RegenTickAmount;
    }

    // -------------------------------------------------------------------------
    // ダメージ計算の純粋ロジック（EditMode テスト可能）
    // -------------------------------------------------------------------------

    /// <summary>
    /// 与ダメージを計算します。
    /// 計算順: 基礎Attack → 使用スキル倍率 → Berserk倍率
    /// 丸め: 乗算後に四捨五入（Mathf.RoundToInt）、正の攻撃は最低 1。
    /// </summary>
    public int CalculateOutgoingDamage(float skillMultiplier = 1.0f)
        => CalculateOutgoingDamage(BaseAttack, skillMultiplier, IsBerserkActive(Time.unscaledTime), BerserkMultiplier);

    public static int CalculateOutgoingDamage(int baseAttack, float skillMultiplier, bool isBerserkActive, float berserkMultiplier = 1.5f)
    {
        if (baseAttack <= 0)
            return 0;

        float damage = baseAttack;
        if (skillMultiplier > 0f)
            damage *= skillMultiplier;

        if (isBerserkActive && berserkMultiplier > 0f)
            damage *= berserkMultiplier;

        int rounded = (int)System.Math.Round(damage, System.MidpointRounding.AwayFromZero);
        return Mathf.Max(1, rounded);
    }

    public readonly struct IncomingDamageResult
    {
        public readonly bool Countered;
        public readonly int ReflectedDamage;
        public readonly int BarrierAbsorbed;
        public readonly int GuardMitigated;
        public readonly int FinalDamageToHealth;

        public IncomingDamageResult(bool countered, int reflectedDamage, int barrierAbsorbed, int guardMitigated, int finalDamage)
        {
            Countered = countered;
            ReflectedDamage = reflectedDamage;
            BarrierAbsorbed = barrierAbsorbed;
            GuardMitigated = guardMitigated;
            FinalDamageToHealth = finalDamage;
        }
    }

    /// <summary>
    /// 被ダメージを処理します。
    /// 計算順:
    /// 1. Counter 判定: 有効ならダメージ 0、使用者の Attack 相当を反射、Counter 解除、Barrier/Guard 未消費。
    /// 2. Counter 無し: Barrier 吸収 → FlatDefense → Guard 軽減（正の残余は最低1） → HP 減算。
    /// </summary>
    public static IncomingDamageResult ProcessIncomingDamage(
        int incomingDamage,
        ref int barrierAmount,
        bool isBarrierActive,
        bool isGuardActive,
        float guardReductionPercent,
        bool isCounterActive,
        int counterReflectAttack,
        int flatDefense = 0)
    {
        if (incomingDamage <= 0)
            return new IncomingDamageResult(false, 0, 0, 0, 0);

        // 1. Counter
        if (isCounterActive)
        {
            return new IncomingDamageResult(
                countered: true,
                reflectedDamage: Mathf.Max(1, counterReflectAttack),
                barrierAbsorbed: 0,
                guardMitigated: 0,
                finalDamage: 0);
        }

        int remaining = incomingDamage;
        int absorbed = 0;

        // 2. Barrier 吸収
        if (isBarrierActive && barrierAmount > 0)
        {
            absorbed = Mathf.Min(barrierAmount, remaining);
            barrierAmount -= absorbed;
            remaining -= absorbed;
        }

        if (remaining <= 0)
            return new IncomingDamageResult(false, 0, absorbed, 0, 0);

        // 3. 静的装備防御。Barrier 後の正の残余だけを対象にします。
        int afterDefense = Mathf.Max(0, remaining - Mathf.Max(0, flatDefense));

        // 4. Guard 軽減。防御で 0 になっても、Barrier が全吸収した場合とは区別して最低 1 を適用します。
        int mitigated = 0;
        int finalDamage = Mathf.Max(1, Mathf.RoundToInt(afterDefense * (1f - (isGuardActive ? guardReductionPercent : 0f))));
        if (isGuardActive && guardReductionPercent > 0f)
        {
            mitigated = Mathf.Max(0, afterDefense - finalDamage);
        }

        return new IncomingDamageResult(false, 0, absorbed, mitigated, finalDamage);
    }

    /// <summary>
    /// 現在の一時効果設定に基づき、被ダメージを処理します。
    /// </summary>
    public int ProcessIncomingDamage(int incomingDamage, CombatFaction attackerFaction, out bool reflected, out int reflectedDamage)
    {
        float now = Time.unscaledTime;
        int barrier = BarrierAmount;
        var result = ProcessIncomingDamage(
            incomingDamage,
            ref barrier,
            IsBarrierActive(now),
            IsGuardActive(now),
            GuardReductionPercent,
            IsCounterActive(now),
            BaseAttack,
            FlatDefense);

        BarrierAmount = barrier;
        if (result.Countered)
        {
            ConsumeCounter();
            reflected = true;
            reflectedDamage = result.ReflectedDamage;
            return 0;
        }

        reflected = false;
        reflectedDamage = 0;
        return result.FinalDamageToHealth;
    }

    /// <summary>
    /// 対象に <see cref="PlayerCombatState"/> が無ければ付与して返します。
    /// </summary>
    public static PlayerCombatState Ensure(GameObject target)
    {
        if (target == null)
            return null;

        return target.TryGetComponent(out PlayerCombatState state)
            ? state
            : target.AddComponent<PlayerCombatState>();
    }
}
