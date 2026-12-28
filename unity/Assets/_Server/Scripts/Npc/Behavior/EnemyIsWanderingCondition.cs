using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[Condition(name: "Enemy Is Wandering", category: "Enemy/State", id: "fe6a602976e14910afe787f149938d06")]
public partial class EnemyIsWanderingCondition : EnemyBehaviorConditionBase
{
    public override bool IsTrue() => Enemy != null && Enemy.IsWandering;
}
