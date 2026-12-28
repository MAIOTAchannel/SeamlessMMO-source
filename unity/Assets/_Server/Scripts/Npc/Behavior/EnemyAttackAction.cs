using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Attack", description: "Runs windup, cooldown, facing, and the configured attack strategy.", category: "Enemy/Action", id: "9475a0d1ff3145c39d2e8879b10d4904")]
public partial class EnemyAttackAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.IsAttacking;
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate() => CanRun ? Enemy.TickAttack() : Status.Failure;

    protected override void OnEnd()
    {
        Enemy?.AbortAttack();
    }
}
