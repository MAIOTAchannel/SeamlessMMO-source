using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Wander", description: "Chooses and moves toward safe wander targets around the anchor.", category: "Enemy/Action", id: "65c047db2dbb40b9b06a9b2cf3d25c07")]
public partial class EnemyWanderAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.IsWandering;
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate() => CanRun ? Enemy.TickWander() : Status.Failure;
}
