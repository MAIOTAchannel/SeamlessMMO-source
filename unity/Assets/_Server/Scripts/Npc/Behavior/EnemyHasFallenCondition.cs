using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[Condition(name: "Enemy Has Fallen", category: "Enemy/State", id: "1b0f21ca53df4541a3bc3c1a826a0e02")]
public partial class EnemyHasFallenCondition : EnemyBehaviorConditionBase
{
    public override bool IsTrue() => Enemy != null && Enemy.HasFallen;
}
