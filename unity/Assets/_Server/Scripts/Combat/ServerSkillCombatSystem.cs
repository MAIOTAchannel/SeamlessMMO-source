using LiteNetLib.Utils;
using NetworkPackets.Combat;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// サーバー権威でスキルの判定・効果適用・期限付きバフ管理を担当するシステム。
/// Gateway から届く ExecuteSkillPacket を受けて、命中判定・HP変化・バフ付与・移動を行います。
/// 仕様: docs/gemini-combat-skill-integration-instructions_20260908.md §4, §6
/// </summary>
public class ServerSkillCombatSystem : MonoBehaviour
{
    public const float MaxAllowedPowerMultiplier = 10.0f;
    public const float MaxAllowedRange = 50.0f;
    public const float MaxAllowedHalfAngleDeg = 180.0f;
    public const float MaxAllowedValuePercent = 10.0f;
    public const float MaxAllowedDistance = 50.0f;
    public const float MaxAllowedDurationSec = 300.0f;

    private GatewayConnector _gatewayConnector;
    private ServerCombatSystem _combatSystem;

    /// <summary>期限付き効果（リジェネやバフ）が有効なプレイヤーの一覧（毎フレーム全エンティティ走査を避けるため）。</summary>
    private readonly HashSet<int> _activePlayerEntityIds = new();
    private readonly List<int> _activePlayerEntityIdsBuffer = new();
    private readonly List<int> _targetCandidateIds = new();

    /// <summary>
    /// シーンロード後、Server が存在し ServerSkillCombatSystem が未追加であれば Server の GameObject へ自己追加します。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Server server = FindFirstObjectByType<Server>();
        if (server == null || server.GetComponent<ServerSkillCombatSystem>() != null)
            return;

        server.gameObject.AddComponent<ServerSkillCombatSystem>();
    }

    private void Awake()
    {
        _gatewayConnector = FindFirstObjectByType<GatewayConnector>();
        _combatSystem = FindFirstObjectByType<ServerCombatSystem>();
    }

    private void Start()
    {
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
    }

    private void Update()
    {
        UpdateActiveEffects(Time.unscaledTime);
    }

    /// <summary>
    /// Gateway から届いたスキル実行指示を検証し、効果を判定・適用します。
    /// </summary>
    public (bool success, string reason) ExecuteSkill(ExecuteSkillPacket packet)
    {
        if (packet == null || string.IsNullOrEmpty(packet.SessionId))
            return (false, "NullPacketOrSession");

        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        if (_gatewayConnector == null || !_gatewayConnector.TryGetEntityId(packet.SessionId, out int entityId))
        {
            ThrottledLog.Warn(packet.SessionId.GetHashCode(), $"[ServerSkillCombatSystem] Skill dropped: sessionId={packet.SessionId} entity not found");
            return (false, "EntityNotFound");
        }

        if (_gatewayConnector.IsSessionPrewarmed(packet.SessionId))
        {
            ThrottledLog.Warn(entityId, $"[ServerSkillCombatSystem] Skill dropped: entityId={entityId} is prewarmed");
            return (false, "Prewarmed");
        }

        return ExecuteSkill(entityId, packet);
    }

    /// <summary>
    /// 指定エンティティに対してスキル実行指示を判定・適用します。
    /// </summary>
    public (bool success, string reason) ExecuteSkill(int entityId, ExecuteSkillPacket packet)
    {
        if (packet == null)
            return (false, "NullPacket");

        // prewarm チェック（GatewayConnector 経由で直接呼ばれた場合にも迂回させない）
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        if (_gatewayConnector != null && !string.IsNullOrEmpty(packet.SessionId) && _gatewayConnector.IsSessionPrewarmed(packet.SessionId))
        {
            ThrottledLog.Warn(entityId, $"[ServerSkillCombatSystem] Skill dropped: entityId={entityId} is prewarmed");
            return (false, "Prewarmed");
        }

        // 不正値・過大値・非数チェック
        if (float.IsNaN(packet.PowerMultiplier) || float.IsInfinity(packet.PowerMultiplier) || packet.PowerMultiplier < 0f || packet.PowerMultiplier > MaxAllowedPowerMultiplier ||
            float.IsNaN(packet.Range) || float.IsInfinity(packet.Range) || packet.Range < 0f || packet.Range > MaxAllowedRange ||
            float.IsNaN(packet.HalfAngleDeg) || float.IsInfinity(packet.HalfAngleDeg) || packet.HalfAngleDeg < 0f || packet.HalfAngleDeg > MaxAllowedHalfAngleDeg ||
            float.IsNaN(packet.ValuePercent) || float.IsInfinity(packet.ValuePercent) || packet.ValuePercent < 0f || packet.ValuePercent > MaxAllowedValuePercent ||
            float.IsNaN(packet.Distance) || float.IsInfinity(packet.Distance) || packet.Distance < 0f || packet.Distance > MaxAllowedDistance ||
            float.IsNaN(packet.DurationSec) || float.IsInfinity(packet.DurationSec) || packet.DurationSec < 0f || packet.DurationSec > MaxAllowedDurationSec)
        {
            ThrottledLog.Warn(entityId, $"[ServerSkillCombatSystem] Skill rejected (invalid values): skillId={packet.SkillId}");
            return (false, "InvalidValue");
        }

        GameObject playerObj = NetworkEntityManager.GetEntity(entityId);
        if (playerObj == null)
            return (false, "EntityNotFound");

        if (!playerObj.TryGetComponent(out EntityHealth health))
            return (false, "HealthNotFound");

        // 死亡中のスキル実行を拒否
        if (health.IsDead)
        {
            ThrottledLog.Warn(entityId, $"[ServerSkillCombatSystem] Skill rejected (dead): entityId={entityId}");
            return (false, "Dead");
        }

        PlayerCombatState combatState = PlayerCombatState.Ensure(playerObj);

        // 重複実行防止
        if (!combatState.TryRecordExecution(packet.ExecutionId))
        {
            ThrottledLog.Warn(entityId, $"[ServerSkillCombatSystem] Duplicate skill dropped: executionId={packet.ExecutionId}");
            return (false, "Duplicate");
        }

        // Gateway から同期されたステータスを確実に反映
        if (packet.Attack > 0)
            combatState.BaseAttack = packet.Attack;
        if (packet.MaxHealth > 0)
            combatState.BaseMaxHealth = packet.MaxHealth;

        float now = Time.unscaledTime;
        Vector3 playerPos = playerObj.transform.position;
        Vector3 forward = playerObj.transform.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude <= 0.0001f)
            forward = Vector3.forward;
        else
            forward.Normalize();

        switch (packet.EffectKind)
        {
            case 1: // PowerStrike: 前方単体寄りの近接攻撃。Attack の 175% ダメージ。射程 3.0m、半角 65 度。
                ApplyPowerStrike(entityId, playerPos, forward, packet, combatState, now);
                return (true, string.Empty);

            case 2: // Guard: 5秒間、受ける確定ダメージを 50% 軽減。
                combatState.ApplyGuard(packet.DurationSec, packet.ValuePercent, now);
                RegisterActivePlayer(entityId);
                BroadcastAction(entityId, CombatActionKind.Guard, forward);
                return (true, string.Empty);

            case 3: // Heal: 最大HPの 35% 即時回復。
                ApplyHeal(entityId, packet.SessionId, playerObj, health, packet.ValuePercent);
                BroadcastAction(entityId, CombatActionKind.Heal, forward);
                return (true, string.Empty);

            case 4: // Cleave: 前方広範囲の全対象へ Attack の 100% ダメージ。射程 3.5m、半角 120 度。
                ApplyCleave(entityId, playerPos, forward, packet, combatState, now);
                return (true, string.Empty);

            case 5: // Berserk: 8秒間、与ダメ 150%。再適用は加算せず期限更新。
                combatState.ApplyBerserk(packet.DurationSec, packet.ValuePercent, now);
                RegisterActivePlayer(entityId);
                BroadcastAction(entityId, CombatActionKind.Attack, forward);
                return (true, string.Empty);

            case 6: // Counter: 2秒間の構え。
                combatState.ApplyCounter(packet.DurationSec, now);
                RegisterActivePlayer(entityId);
                BroadcastAction(entityId, CombatActionKind.Attack, forward);
                return (true, string.Empty);

            case 7: // Barrier: Attack * 2 のシールドを 8 秒付与。
                int shieldAmount = Mathf.RoundToInt(combatState.BaseAttack * (packet.ValuePercent > 0 ? packet.ValuePercent : 2.0f));
                combatState.ApplyBarrier(shieldAmount, packet.DurationSec, now);
                RegisterActivePlayer(entityId);
                BroadcastAction(entityId, CombatActionKind.Attack, forward);
                return (true, string.Empty);

            case 8: // Regeneration: 6秒間、1秒ごとに最大HPの 5% 回復。端数は各tickで最低1。
                int tickHeal = Mathf.Max(1, Mathf.RoundToInt(health.MaxHealth * (packet.ValuePercent > 0 ? packet.ValuePercent : 0.05f)));
                combatState.ApplyRegeneration(packet.DurationSec, tickHeal, now);
                RegisterActivePlayer(entityId);
                BroadcastAction(entityId, CombatActionKind.Attack, forward);
                return (true, string.Empty);

            case 9: // Purify: 不利効果解除 + 最大HPの 20% 回復。
                combatState.PurifyEffects();
                ApplyHeal(entityId, packet.SessionId, playerObj, health, packet.ValuePercent > 0 ? packet.ValuePercent : 0.20f);
                BroadcastAction(entityId, CombatActionKind.Attack, forward);
                return (true, string.Empty);

            case 10: // Dash: 最新の移動入力方向（無ければ正面）へ最大 6m 移動。無敵なし。
                ApplyDash(entityId, playerObj, packet.Distance > 0 ? packet.Distance : 6.0f);
                return (true, string.Empty);

            default:
                ThrottledLog.Warn(entityId, $"[ServerSkillCombatSystem] Unknown skill effectKind: {packet.EffectKind}");
                return (false, "UnknownEffectKind");
        }
    }

    private void ApplyPowerStrike(
        int attackerEntityId,
        Vector3 origin,
        Vector3 forward,
        ExecuteSkillPacket packet,
        PlayerCombatState combatState,
        float now)
    {
        float range = packet.Range > 0 ? packet.Range : 3.0f;
        float halfAngle = packet.HalfAngleDeg > 0 ? packet.HalfAngleDeg : 65f;
        float multiplier = packet.PowerMultiplier > 0 ? packet.PowerMultiplier : 1.75f;

        int damage = PlayerCombatState.CalculateOutgoingDamage(
            combatState.BaseAttack,
            multiplier,
            combatState.IsBerserkActive(now),
            combatState.BerserkMultiplier);

        BroadcastAction(attackerEntityId, CombatActionKind.Attack, forward);

        _targetCandidateIds.Clear();
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.CopyNpcEntityIdsTo(_targetCandidateIds);

        if (_targetCandidateIds.Count == 0)
        {
            _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
            _combatSystem?.CopyRegisteredEntityIdsTo(_targetCandidateIds);
        }

        int closestEntityId = -1;
        float closestSqrDist = float.MaxValue;
        EntityHealth closestHealth = null;

        foreach (int targetEntityId in _targetCandidateIds)
        {
            if (targetEntityId == attackerEntityId) continue;
            GameObject target = NetworkEntityManager.GetEntity(targetEntityId);
            if (target == null || !target.TryGetComponent(out EntityHealth targetHealth) || targetHealth.IsDead)
                continue;

            if (!ServerCombatSystem.IsWithinMeleeArc(origin, forward, target.transform.position, range, halfAngle))
                continue;

            float sqrDist = (target.transform.position - origin).sqrMagnitude;
            if (sqrDist < closestSqrDist)
            {
                closestSqrDist = sqrDist;
                closestEntityId = targetEntityId;
                closestHealth = targetHealth;
            }
        }

        // 単体寄り: 最も近い 1 体にのみ大ダメージ
        if (closestHealth != null)
        {
            _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
            if (_combatSystem != null)
                _combatSystem.ApplyAuthoritativeDamage(closestHealth, damage, attackerEntityId, CombatFaction.Player);
            else
                closestHealth.ApplyDamage(damage, attackerEntityId, CombatFaction.Player);
        }
    }

    private void ApplyCleave(
        int attackerEntityId,
        Vector3 origin,
        Vector3 forward,
        ExecuteSkillPacket packet,
        PlayerCombatState combatState,
        float now)
    {
        float range = packet.Range > 0 ? packet.Range : 3.5f;
        float halfAngle = packet.HalfAngleDeg > 0 ? packet.HalfAngleDeg : 120f;
        float multiplier = packet.PowerMultiplier > 0 ? packet.PowerMultiplier : 1.0f;

        int damage = PlayerCombatState.CalculateOutgoingDamage(
            combatState.BaseAttack,
            multiplier,
            combatState.IsBerserkActive(now),
            combatState.BerserkMultiplier);

        BroadcastAction(attackerEntityId, CombatActionKind.Attack, forward);

        _targetCandidateIds.Clear();
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.CopyNpcEntityIdsTo(_targetCandidateIds);

        if (_targetCandidateIds.Count == 0)
        {
            _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
            _combatSystem?.CopyRegisteredEntityIdsTo(_targetCandidateIds);
        }

        _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();

        foreach (int targetEntityId in _targetCandidateIds)
        {
            if (targetEntityId == attackerEntityId) continue;
            GameObject target = NetworkEntityManager.GetEntity(targetEntityId);
            if (target == null || !target.TryGetComponent(out EntityHealth targetHealth) || targetHealth.IsDead)
                continue;

            if (!ServerCombatSystem.IsWithinMeleeArc(origin, forward, target.transform.position, range, halfAngle))
                continue;

            if (_combatSystem != null)
                _combatSystem.ApplyAuthoritativeDamage(targetHealth, damage, attackerEntityId, CombatFaction.Player);
            else
                targetHealth.ApplyDamage(damage, attackerEntityId, CombatFaction.Player);
        }
    }

    private void ApplyHeal(int entityId, string sessionId, GameObject playerObj, EntityHealth health, float percent)
    {
        int healAmount = Mathf.Max(1, Mathf.RoundToInt(health.MaxHealth * percent));
        if (health.ApplyHeal(healAmount))
        {
            _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
            _gatewayConnector?.SendHealthSnapshot(sessionId, entityId, playerObj);
        }
    }

    private void ApplyDash(int entityId, GameObject playerObj, float distance)
    {
        if (!playerObj.TryGetComponent(out PlayerMovement movement))
            return;

        Vector3 dashDir = movement.GetLatestInputOrForward();
        movement.Dodge(dashDir, distance);

        // 回避無敵は付与しない（要件 §6: skill_dash は無敵を付与しない）
        BroadcastAction(entityId, CombatActionKind.Dodge, dashDir);
    }

    private void BroadcastAction(int entityId, CombatActionKind kind, Vector3 direction)
    {
        _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
        _combatSystem?.BroadcastAcceptedAction(entityId, kind, direction);
    }

    public void RegisterActivePlayer(int entityId)
    {
        _activePlayerEntityIds.Add(entityId);
    }

    public void UnregisterPlayer(int entityId)
    {
        _activePlayerEntityIds.Remove(entityId);
        GameObject playerObj = NetworkEntityManager.GetEntity(entityId);
        if (playerObj != null && playerObj.TryGetComponent(out PlayerCombatState state))
        {
            state.ResetEffects();
        }
    }

    private void UpdateActiveEffects(float now)
    {
        if (_activePlayerEntityIds.Count == 0)
            return;

        _activePlayerEntityIdsBuffer.Clear();
        _activePlayerEntityIdsBuffer.AddRange(_activePlayerEntityIds);

        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();

        foreach (int entityId in _activePlayerEntityIdsBuffer)
        {
            GameObject playerObj = NetworkEntityManager.GetEntity(entityId);
            if (playerObj == null || !playerObj.TryGetComponent(out PlayerCombatState state) || !playerObj.TryGetComponent(out EntityHealth health))
            {
                _activePlayerEntityIds.Remove(entityId);
                continue;
            }

            // 死亡時は一時効果を即時解除しアクティブ一覧から外す
            if (health.IsDead)
            {
                state.ResetEffects();
                _activePlayerEntityIds.Remove(entityId);
                continue;
            }

            // リジェネの tick 処理
            int regenHeal = state.ProcessRegenTick(now);
            if (regenHeal > 0 && health.ApplyHeal(regenHeal))
            {
                if (_gatewayConnector != null && _gatewayConnector.TryGetSessionId(entityId, out string sessionId))
                {
                    _gatewayConnector.SendHealthSnapshot(sessionId, entityId, playerObj);
                }
            }

            if (!state.HasActiveEffects(now))
            {
                _activePlayerEntityIds.Remove(entityId);
            }
        }
    }
}
