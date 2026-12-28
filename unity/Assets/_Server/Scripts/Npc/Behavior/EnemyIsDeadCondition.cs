using System;
using Unity.Behavior;
using Unity.Properties;

[Serializable, GeneratePropertyBag]
[Condition(name: "Enemy Is Dead", category: "Enemy/State", id: "d8f9100a57964624bd876b1d5f6c2a01")]
public partial class EnemyIsDeadCondition : EnemyBehaviorConditionBase
{
    public override bool IsTrue() => Enemy != null && Enemy.IsDead;
}
