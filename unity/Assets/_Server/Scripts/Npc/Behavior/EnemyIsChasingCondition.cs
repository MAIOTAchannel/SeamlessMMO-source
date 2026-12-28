using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[Condition(name: "Enemy Is Chasing", category: "Enemy/State", id: "7e5a8b58dd6447c7848d0f7ed4264505")]
public partial class EnemyIsChasingCondition : EnemyBehaviorConditionBase
{
    public override bool IsTrue() => Enemy != null && Enemy.IsChasing;
}
