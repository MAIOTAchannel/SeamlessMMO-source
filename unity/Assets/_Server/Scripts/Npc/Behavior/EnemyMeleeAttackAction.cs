using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Melee Attack", description: "Runs attack timing only for MeleeEnemy instances.", category: "Enemy/Action", id: "1a15d2e39bd747c4ae12c6d4f1ce2f08")]
public partial class EnemyMeleeAttackAction : EnemyAttackAction
{
    public override bool CanRun => base.CanRun && Enemy is MeleeEnemy;
}
