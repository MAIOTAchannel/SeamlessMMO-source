using System;
using Unity.Behavior;
using UnityEngine;

/// <summary>Unity Behavior のエネミー Action が個体へ安全に接続する共通基底。</summary>
[Serializable]
public abstract class EnemyBehaviorActionBase : Unity.Behavior.Action, IEnemyReactiveBranch
{
    [Tooltip("この Behavior を実行する EnemyBase。未接続時は Graph の Self を使います。")]
    [SerializeReference] public BlackboardVariable<GameObject> Self;

    private EnemyBase _enemy;

    protected EnemyBase Enemy
    {
        get
        {
            _enemy ??= (Self != null ? Self.Value : null)?.GetComponent<EnemyBase>()
                ?? GameObject.GetComponent<EnemyBase>();
            return _enemy;
        }
    }

    public virtual bool CanRun => Enemy != null;
}
