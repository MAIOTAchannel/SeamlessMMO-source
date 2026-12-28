using System;
using Unity.Behavior;
using UnityEngine;

/// <summary>Unity Behavior のエネミー Condition が個体へ安全に接続する共通基底。</summary>
[Serializable]
public abstract class EnemyBehaviorConditionBase : Condition
{
    [SerializeReference] public BlackboardVariable<GameObject> Self;

    protected EnemyBase Enemy => (Self != null ? Self.Value : null)?.GetComponent<EnemyBase>()
        ?? GameObject.GetComponent<EnemyBase>();
}
