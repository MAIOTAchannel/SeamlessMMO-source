using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Dead Stop", description: "Stops movement while the enemy is dead.", category: "Enemy/Action", id: "a1e0527f48124ff7981fc72c1b24c101")]
public partial class EnemyDeadStopAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.IsDead;
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate() => CanRun ? Enemy.TickDeadSafety() : Status.Failure;
}
