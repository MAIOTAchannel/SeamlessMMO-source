using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Acquire Target", description: "Searches for a target at the throttled server interval and enters chase on success.", category: "Enemy/Action", id: "1cf50658982d4f39b4c67e36ec2cc907")]
public partial class EnemyAcquireTargetAction : EnemyBehaviorActionBase
{
    public override bool CanRun => Enemy != null && Enemy.IsWandering && Enemy.TryAcquireTarget();
    protected override Status OnStart() => OnUpdate();
    protected override Status OnUpdate()
    {
        // CanRun で索敵済みのため、ここでは同じ tick に再検索しない。
        if (Enemy == null || !Enemy.IsWandering || Enemy.TargetEntityId < 0)
            return Status.Failure;

        // 状態遷移はこの Action で完結し、Reactive root は次 tick まで Chase を始めない。
        return Enemy.EnterChase();
    }
}
