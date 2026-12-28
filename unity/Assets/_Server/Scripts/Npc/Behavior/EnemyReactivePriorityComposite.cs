using System;
using Unity.Behavior;
using Unity.Properties;
using UnityEngine;

/// <summary>
/// 毎フレーム最上位から未選択枝を評価する Selector。
/// 上位枝が Running/Waiting になれば、下位で Running の枝を EndNode して中断します。
/// 成功/失敗で状態遷移した枝の次の枝は翌フレームまで開始しないため、旧実装の tick 境界を保ちます。
/// </summary>
[Serializable, GeneratePropertyBag]
[NodeDescription(name: "Enemy Reactive Priority", description: "Re-evaluates higher-priority enemy branches every tick and interrupts lower running branches.", category: "Enemy/Flow", id: "dbb19a38311546b4a7e0a75c4120a408")]
public partial class EnemyReactivePriorityComposite : Composite
{
    private int _activeChildIndex = -1;
    private int _deferSelectionFrame = -1;

    protected override Status OnStart()
    {
        _activeChildIndex = -1;
        _deferSelectionFrame = -1;
        return Status.Running;
    }

    protected override Status OnUpdate()
    {
        if (_deferSelectionFrame == Time.frameCount)
            return Status.Running;

        if (_activeChildIndex >= 0)
        {
            Status activeStatus = Children[_activeChildIndex].CurrentStatus;
            if (activeStatus is not (Status.Running or Status.Waiting))
            {
                _activeChildIndex = -1;
                _deferSelectionFrame = Time.frameCount;
                return Status.Running;
            }
        }

        int upperBound = _activeChildIndex >= 0 ? _activeChildIndex : Children.Count;
        for (int index = 0; index < upperBound; index++)
        {
            if (Children[index] is not IEnemyReactiveBranch branch || !branch.CanRun)
                continue;

            Status status = StartNode(Children[index]);
            if (status == Status.Success)
            {
                _deferSelectionFrame = Time.frameCount;
                return Status.Running;
            }

            if (status == Status.Failure)
            {
                // Failure は AwakeParents で root を同 tick に再度 queue する。
                // 先頭の defer guard で再評価を止め、任意 Action の Failure loop を防ぐ。
                _deferSelectionFrame = Time.frameCount;
                continue;
            }

            if (status is not (Status.Running or Status.Waiting))
                continue;

            if (_activeChildIndex >= 0)
                EndNode(Children[_activeChildIndex]);

            _activeChildIndex = index;
            return Status.Running;
        }

        return Status.Running;
    }

    protected override void OnEnd()
    {
        _activeChildIndex = -1;
        _deferSelectionFrame = -1;
    }
}
