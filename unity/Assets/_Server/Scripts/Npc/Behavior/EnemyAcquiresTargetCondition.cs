using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[Condition(name: "Enemy Acquires Target", category: "Enemy/Perception", id: "c11aa409e24d430f99b664ecc9d8aa07")]
public partial class EnemyAcquiresTargetCondition : EnemyBehaviorConditionBase
{
    public override bool IsTrue() => Enemy != null && Enemy.IsWandering && Enemy.TryAcquireTarget();
}
