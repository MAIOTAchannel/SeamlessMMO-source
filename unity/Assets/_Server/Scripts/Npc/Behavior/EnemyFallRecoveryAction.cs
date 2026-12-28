using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Fall Recovery", description: "Teleports a fallen enemy to its anchor and resumes wandering.", category: "Enemy/Action", id: "afcc3321bb3042b5b556ef6b4f15ca02")]
public partial class EnemyFallRecoveryAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.HasFallen;
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate() => CanRun ? Enemy.TickFallRecovery() : Status.Failure;
}
