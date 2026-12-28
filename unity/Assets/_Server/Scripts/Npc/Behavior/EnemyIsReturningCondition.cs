using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[Condition(name: "Enemy Is Returning", category: "Enemy/State", id: "f3a47552a2ca46c6a70d1d9d9d6dbe03")]
public partial class EnemyIsReturningCondition : EnemyBehaviorConditionBase
{
    public override bool IsTrue() => Enemy != null && Enemy.IsReturning;
}
