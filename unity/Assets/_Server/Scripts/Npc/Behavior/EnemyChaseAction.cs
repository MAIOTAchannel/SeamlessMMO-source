using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Chase", description: "Moves toward a target, respecting deaggro and leash limits.", category: "Enemy/Action", id: "720d23af363b4254a1392ed5f1a5b105")]
public partial class EnemyChaseAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.IsChasing;
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate() => CanRun ? Enemy.TickChase() : Status.Failure;
}
