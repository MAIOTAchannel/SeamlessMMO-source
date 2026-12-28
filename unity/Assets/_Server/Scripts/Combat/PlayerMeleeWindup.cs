using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>受理済み通常攻撃を打点まで保持する。ID 再利用時に別の実体へ攻撃を引き継がない。</summary>
public sealed class PlayerMeleeWindup
{
    private readonly List<PendingAttack> _pending = new();
    private readonly List<PendingAttack> _due = new();

    public void Schedule(int entityId, GameObject attacker, Vector3 direction, float now)
    {
        // 重いフレームで次の受理が先に届いても、前の一撃を上書きしない。
        _pending.Add(new PendingAttack(entityId, attacker, direction, now + CombatAnimationTiming.AttackImpactSeconds));
    }

    public void Cancel(int entityId) => _pending.RemoveAll(attack => attack.EntityId == entityId);
    public void Clear() => _pending.Clear();

    /// <summary>打点に達した攻撃を一度だけ消費し、現在も有効な攻撃者の処理だけを呼ぶ。</summary>
    public void Advance(float now, Func<int, GameObject, bool> isValid, Action<int, GameObject, Vector3> apply)
    {
        _due.Clear();
        foreach (PendingAttack attack in _pending)
            if (now >= attack.ImpactAt)
                _due.Add(attack);

        foreach (PendingAttack attack in _due)
        {
            // ダメージのコールバックで死亡・取消が発生しても、再適用しない。
            if (!_pending.Remove(attack))
                continue;
            if (attack.Attacker != null && isValid(attack.EntityId, attack.Attacker))
                apply(attack.EntityId, attack.Attacker, attack.Direction);
        }
    }

    private sealed class PendingAttack
    {
        public readonly int EntityId;
        public readonly GameObject Attacker;
        public readonly Vector3 Direction;
        public readonly float ImpactAt;

        public PendingAttack(int entityId, GameObject attacker, Vector3 direction, float impactAt)
        {
            EntityId = entityId;
            Attacker = attacker;
            Direction = direction;
            ImpactAt = impactAt;
        }
    }
}
