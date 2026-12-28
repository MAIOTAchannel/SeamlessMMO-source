using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Return", description: "Moves the enemy back to its spawn anchor.", category: "Enemy/Action", id: "fac9899c19b5413db7c4324499195303")]
public partial class EnemyReturnAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.IsReturning;
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate() => CanRun ? Enemy.TickReturn() : Status.Failure;
}
