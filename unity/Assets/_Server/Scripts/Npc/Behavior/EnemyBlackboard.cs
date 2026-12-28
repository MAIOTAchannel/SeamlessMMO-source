using System.Collections.Generic;
using Unity.Behavior;
using UnityEngine;

/// <summary>
/// エネミー個体の可変状態へのアクセサ。
/// 有効な Graph 実行中は必ず BehaviorGraphAgent が複製した Blackboard を正本とする。
/// fallback は Graph 未割当時に死亡処理等を安全に完了するためだけで、AI は実行しない。
/// </summary>
public sealed class EnemyBlackboard
{
    public const string SelfName = "Self";
    public const string StateName = "State";
    public const string AnchorName = "Anchor";
    public const string WanderTargetName = "WanderTarget";
    public const string TargetEntityIdName = "TargetEntityId";
    public const string NextRetargetTimeName = "NextRetargetTime";
    public const string NextTargetSearchTimeName = "NextTargetSearchTime";
    public const string NextAttackReadyTimeName = "NextAttackReadyTime";
    public const string AttackReleaseTimeName = "AttackReleaseTime";
    public const string WindupStartedName = "WindupStarted";
    public const string AppliedMoveSpeedName = "AppliedMoveSpeed";

    private readonly BehaviorGraphAgent _agent;
    private EnemyBase.EnemyState _state = EnemyBase.EnemyState.Wander;
    private Vector3 _anchor;
    private Vector3 _wanderTarget;
    private int _targetEntityId = -1;
    private float _nextRetargetTime;
    private float _nextTargetSearchTime;
    private float _nextAttackReadyTime;
    private float _attackReleaseTime;
    private bool _windupStarted;
    private float _appliedMoveSpeed = float.NaN;

    public readonly List<int> AttackableEntityIds = new();

    public EnemyBlackboard(BehaviorGraphAgent agent, Vector3 anchor)
    {
        _agent = agent;
        _anchor = anchor;
        _wanderTarget = anchor;
        WriteInitialValues();
    }

    public bool UsesBehaviorGraph => _agent != null;

    public bool HasRequiredVariables(out string missingVariable)
    {
        missingVariable = null;
        return Has<GameObject>(SelfName, ref missingVariable)
            && Has<int>(StateName, ref missingVariable)
            && Has<Vector3>(AnchorName, ref missingVariable)
            && Has<Vector3>(WanderTargetName, ref missingVariable)
            && Has<int>(TargetEntityIdName, ref missingVariable)
            && Has<float>(NextRetargetTimeName, ref missingVariable)
            && Has<float>(NextTargetSearchTimeName, ref missingVariable)
            && Has<float>(NextAttackReadyTimeName, ref missingVariable)
            && Has<float>(AttackReleaseTimeName, ref missingVariable)
            && Has<bool>(WindupStartedName, ref missingVariable)
            && Has<float>(AppliedMoveSpeedName, ref missingVariable);
    }

    public EnemyBase.EnemyState State
    {
        get => (EnemyBase.EnemyState)Read(StateName, (int)_state);
        set { _state = value; Write(StateName, (int)value); }
    }

    public Vector3 Anchor
    {
        get => Read(AnchorName, _anchor);
        set { _anchor = value; Write(AnchorName, value); }
    }

    public Vector3 WanderTarget
    {
        get => Read(WanderTargetName, _wanderTarget);
        set { _wanderTarget = value; Write(WanderTargetName, value); }
    }

    public int TargetEntityId
    {
        get => Read(TargetEntityIdName, _targetEntityId);
        set { _targetEntityId = value; Write(TargetEntityIdName, value); }
    }

    public float NextRetargetTime
    {
        get => Read(NextRetargetTimeName, _nextRetargetTime);
        set { _nextRetargetTime = value; Write(NextRetargetTimeName, value); }
    }

    public float NextTargetSearchTime
    {
        get => Read(NextTargetSearchTimeName, _nextTargetSearchTime);
        set { _nextTargetSearchTime = value; Write(NextTargetSearchTimeName, value); }
    }

    public float NextAttackReadyTime
    {
        get => Read(NextAttackReadyTimeName, _nextAttackReadyTime);
        set { _nextAttackReadyTime = value; Write(NextAttackReadyTimeName, value); }
    }

    public float AttackReleaseTime
    {
        get => Read(AttackReleaseTimeName, _attackReleaseTime);
        set { _attackReleaseTime = value; Write(AttackReleaseTimeName, value); }
    }

    public bool WindupStarted
    {
        get => Read(WindupStartedName, _windupStarted);
        set { _windupStarted = value; Write(WindupStartedName, value); }
    }

    public float AppliedMoveSpeed
    {
        get => Read(AppliedMoveSpeedName, _appliedMoveSpeed);
        set { _appliedMoveSpeed = value; Write(AppliedMoveSpeedName, value); }
    }

    private void WriteInitialValues()
    {
        if (_agent == null)
            return;

        Write(SelfName, _agent.gameObject);
        Write(StateName, (int)_state);
        Write(AnchorName, _anchor);
        Write(WanderTargetName, _wanderTarget);
        Write(TargetEntityIdName, _targetEntityId);
        Write(NextRetargetTimeName, _nextRetargetTime);
        Write(NextTargetSearchTimeName, _nextTargetSearchTime);
        Write(NextAttackReadyTimeName, _nextAttackReadyTime);
        Write(AttackReleaseTimeName, _attackReleaseTime);
        Write(WindupStartedName, _windupStarted);
        Write(AppliedMoveSpeedName, _appliedMoveSpeed);
    }

    private bool Has<T>(string name, ref string missingVariable)
    {
        if (_agent != null)
        {
            // BehaviorGraphAgent.GetVariable は EditMode では常に false を返すため、
            // 初期化済み instance Blackboard を直接確認する。
            if (_agent.BlackboardReference?.GetVariable<T>(name, out _) == true)
                return true;
        }

        missingVariable = name;
        return false;
    }

    private T Read<T>(string name, T fallback)
    {
        if (_agent == null)
            return fallback;

        if (Application.isPlaying && _agent.GetVariable<T>(name, out BlackboardVariable<T> runtimeVariable))
            return runtimeVariable.Value;

        if (_agent.BlackboardReference?.GetVariable<T>(name, out BlackboardVariable<T> editorVariable) == true)
            return editorVariable.Value;

        return fallback;
    }

    private void Write<T>(string name, T value)
    {
        if (_agent == null)
            return;

        if (Application.isPlaying)
        {
            _agent.SetVariableValue(name, value);
            return;
        }

        _agent.BlackboardReference?.SetVariableValue(name, value);
    }
}
