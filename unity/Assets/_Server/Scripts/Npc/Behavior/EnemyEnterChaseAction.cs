using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Enter Chase", description: "Changes state to chase without running the chase action in the same tick.", category: "Enemy/Action", id: "be124efa9cc445f2944bd0f14e12d206")]
public partial class EnemyEnterChaseAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.IsWandering && Enemy.TargetEntityId >= 0;
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate()
    {
        if (!CanRun)
            return Status.Failure;

        return Enemy.EnterChase();
    }
}
