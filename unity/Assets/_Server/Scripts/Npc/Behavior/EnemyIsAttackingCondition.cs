using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[Condition(name: "Enemy Is Attacking", category: "Enemy/State", id: "0c93b24f7f4d486a8c6af607cf33ad04")]
public partial class EnemyIsAttackingCondition : EnemyBehaviorConditionBase
{
    public override bool IsTrue() => Enemy != null && Enemy.IsAttacking;
}
