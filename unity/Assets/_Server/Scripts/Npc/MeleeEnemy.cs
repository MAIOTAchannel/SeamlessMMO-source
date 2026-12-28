using UnityEngine;

/// <summary>
/// 接近して正面の対象を直接殴るエネミー（<see cref="EnemyAttackKind.Melee"/> 用の実装）。
///
/// 判定は溜め終わりの時点で行うため、溜め中に離脱・回り込みされると空振りする。
/// 仕様は docs/enemy-system-spec.md 7.3 に対応する。
/// </summary>
public class MeleeEnemy : EnemyBase
{
    /// <summary>攻撃可能距離に上乗せする猶予（m）。溜め中の微小な距離変動で空振りし続けるのを避ける。</summary>
    private const float RangeToleranceMeters = 0.5f;

    private static readonly IEnemyAttackStrategy Strategy = new MeleeAttackStrategy();

    protected override IEnemyAttackStrategy AttackStrategy => Strategy;

    /// <summary>近接用の戦略から呼ばれる実処理。</summary>
    private void ExecuteMeleeAttack(GameObject target)
    {
        if (target == null || !IsWithinMeleeArc(target.transform.position))
            return;

        // 被弾のクライアント配信は ServerCombatSystem が EntityHealth.Damaged 経由で行うため、ここでは適用のみ。
        EntityHealth targetHealth = target.GetComponentInParent<EntityHealth>();
        targetHealth?.ApplyDamage(AttackDamage, EntityId, CombatFaction.Enemy);
    }

    /// <summary>
    /// 対象が攻撃可能距離（猶予込み）かつ正面の有効角度内にいるかを判定します。
    /// </summary>
    /// <param name="targetPosition">対象のワールド座標。</param>
    /// <returns>攻撃が当たる位置関係であれば <c>true</c>。</returns>
    private bool IsWithinMeleeArc(Vector3 targetPosition)
    {
        Vector3 offset = targetPosition - transform.position;
        offset.y = 0f;

        float reach = AttackRange + RangeToleranceMeters;
        if (offset.sqrMagnitude > reach * reach)
            return false;

        if (offset.sqrMagnitude < 0.0001f)
            return true;

        float halfAngle = Definition != null ? Definition.MeleeHalfAngleDeg : 60f;
        return Vector3.Angle(transform.forward, offset.normalized) <= halfAngle;
    }

    private sealed class MeleeAttackStrategy : IEnemyAttackStrategy
    {
        public void Execute(EnemyBase enemy, GameObject target)
        {
            if (enemy is MeleeEnemy meleeEnemy)
                meleeEnemy.ExecuteMeleeAttack(target);
        }
    }
}
