using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Ranged Attack", description: "Runs attack timing only for RangedEnemy instances.", category: "Enemy/Action", id: "3c99a112253b4b5aac908535cb2fb909")]
public partial class EnemyRangedAttackAction : EnemyAttackAction
{
    public override bool CanRun => base.CanRun && Enemy is RangedEnemy;
}
