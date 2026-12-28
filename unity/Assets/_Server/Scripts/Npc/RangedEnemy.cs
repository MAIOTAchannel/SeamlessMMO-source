using UnityEngine;

/// <summary>
/// 距離を取って投射物を撃つエネミー（<see cref="EnemyAttackKind.Ranged"/> 用の実装）。
///
/// 発射は <see cref="ServerCombatSystem"/> の投射物生成経路を共有し、
/// 陣営とダメージを投射物へ引き継ぐ。仕様は docs/enemy-system-spec.md 7.4 に対応する。
/// </summary>
public class RangedEnemy : EnemyBase
{
    private static readonly IEnemyAttackStrategy Strategy = new RangedAttackStrategy();

    protected override IEnemyAttackStrategy AttackStrategy => Strategy;

    /// <summary>
    /// 対象へ向けた方向で投射物を発射します。
    /// </summary>
    /// <param name="target">攻撃対象。</param>
    private void ExecuteRangedAttack(GameObject target)
    {
        if (target == null || CombatSystem == null)
            return;

        string projectileKey = Definition != null ? Definition.ProjectileKey : null;
        if (string.IsNullOrWhiteSpace(projectileKey))
            return;

        Vector3 direction = target.transform.position - transform.position;
        CombatSystem.FireProjectile(
            projectileKey,
            transform.position,
            direction,
            transform.forward,
            AttackDamage,
            CombatFaction.Enemy,
            EntityId);
    }

    private sealed class RangedAttackStrategy : IEnemyAttackStrategy
    {
        public void Execute(EnemyBase enemy, GameObject target)
        {
            if (enemy is RangedEnemy rangedEnemy)
                rangedEnemy.ExecuteRangedAttack(target);
        }
    }
}
