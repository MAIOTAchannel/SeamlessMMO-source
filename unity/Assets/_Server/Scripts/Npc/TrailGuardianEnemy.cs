using NetworkPackets.Combat;
using Unity.Behavior;
using UnityEngine;

/// <summary>
/// VS-06 専用の守護者。通常の enemy03 の追跡/攻撃契約を変えず、windup 開始時の
/// 原点と向きを固定して、対象が離脱しても予定時刻に一度だけ解放します。
/// </summary>
public sealed class TrailGuardianEnemy : MeleeEnemy
{
    public const string EnemyId = "enemy_trail_guardian";
    private static int s_nextSpawnGeneration;

    private int _spawnGeneration;
    private long _nextActionId;
    private GuardianTelegraphStartPacket _active;
    // 時刻境界は Unity の frame clock から切り離した小さな状態機械に集約する。これにより
    // windup/recovery/cooldown の契約を制御時計で直接検証できる。
    private readonly TrailGuardianAttackStateMachine _attackState = new();

    /// <summary>network entity ID 再利用を区別する、この生成個体の世代。</summary>
    public int SpawnGeneration => _spawnGeneration;

    protected override void Awake()
    {
        base.Awake();
        _spawnGeneration = ++s_nextSpawnGeneration;
    }

    internal override Node.Status TickAttack()
    {
        float now = Time.unscaledTime;
        // release 後の recovery は標的の距離判定より優先する。ここで ResolveTarget /
        // IsBeyondLeash を先に呼ぶと Chase/FaceTowards へ遷移し、1 秒の硬直中に移動・
        // 旋回してしまう。
        if (_active == null && Blackboard != null && Movement != null && _attackState.IsRecovering(now))
        {
            Movement.SetInput(0f, 0f, false);
            return Node.Status.Running;
        }

        GameObject target = ResolveTarget();
        if (target == null || IsBeyondLeash())
        {
            CancelActive();
            EnterReturn();
            return Node.Status.Success;
        }

        if (Blackboard == null || Movement == null)
            return base.TickAttack();

        if (_active == null)
        {
            float distance = Vector3.ProjectOnPlane(target.transform.position - transform.position, Vector3.up).magnitude;
            if (distance > AttackRange)
            {
                Blackboard.State = EnemyState.Chase;
                return Node.Status.Success;
            }

            Movement.SetInput(0f, 0f, false);
            FaceTowards(target.transform.position);
            if (!_attackState.TryStart(now, Definition.AttackWindupSec, out float releasesAt))
            {
                Blackboard.State = EnemyState.Chase;
                return Node.Status.Success;
            }

            Vector3 direction = Vector3.ProjectOnPlane(transform.forward, Vector3.up).normalized;
            if (direction.sqrMagnitude <= 0.0001f)
                direction = Vector3.forward;
            _active = new GuardianTelegraphStartPacket
            {
                EntityId = EntityId,
                BootLifecycleId = Connector?.BootLifecycleId ?? string.Empty,
                SpawnGeneration = _spawnGeneration,
                ActionId = ++_nextActionId,
                ServerStartedAt = now,
                ServerReleasesAt = releasesAt,
                DurationSeconds = Definition.AttackWindupSec,
                RemainingSeconds = Definition.AttackWindupSec,
                OriginX = transform.position.x,
                OriginY = transform.position.y,
                OriginZ = transform.position.z,
                DirectionX = direction.x,
                DirectionY = direction.y,
                DirectionZ = direction.z,
                Range = AttackRange,
                HalfAngleDegrees = Definition.MeleeHalfAngleDeg,
            };
            Connector?.SendToViewersOf(EntityId, _active);
            return Node.Status.Running;
        }

        Movement.SetInput(0f, 0f, false);
        if (!_attackState.TryRelease(now, Definition.AttackCooldownSec, Definition.AttackRecoverySec))
            return Node.Status.Running;

        GuardianTelegraphStartPacket action = _active;
        _active = null;
        Vector3 origin = new(action.OriginX, action.OriginY, action.OriginZ);
        Vector3 lockedDirection = new(action.DirectionX, action.DirectionY, action.DirectionZ);
        if (target.TryGetComponent(out EntityHealth health) &&
            GuardianTelegraphTimeline.IsWithinFixedArc(origin, lockedDirection, target.transform.position, action.Range, action.HalfAngleDegrees))
        {
            health.ApplyDamage(AttackDamage, EntityId, CombatFaction.Enemy);
        }
        Connector?.SendToViewersOf(EntityId, new GuardianTelegraphReleasePacket
        {
            EntityId = EntityId,
            BootLifecycleId = action.BootLifecycleId,
            SpawnGeneration = _spawnGeneration,
            ActionId = action.ActionId,
            ServerReleasedAt = now,
            ServerStartedAt = action.ServerStartedAt,
            ServerPlannedReleaseAt = action.ServerReleasesAt,
            OriginX = action.OriginX, OriginY = action.OriginY, OriginZ = action.OriginZ,
            DirectionX = action.DirectionX, DirectionY = action.DirectionY, DirectionZ = action.DirectionZ,
            Range = action.Range, HalfAngleDegrees = action.HalfAngleDegrees,
        });
        return Node.Status.Running;
    }

    internal override void AbortAttack()
    {
        CancelActive();
        base.AbortAttack();
    }

    internal override void EnterReturn()
    {
        CancelActive();
        base.EnterReturn();
    }

    public override void NotifyLeftZone()
    {
        CancelActive();
        base.NotifyLeftZone();
    }

    protected override void OnBeforeDeath(int killerEntityId)
    {
        CancelActive();
    }

    public bool TryBuildTelegraphSnapshot(out GuardianTelegraphSnapshotPacket snapshot)
    {
        if (_active == null)
        {
            snapshot = null;
            return false;
        }

        float now = Time.unscaledTime;
        snapshot = new GuardianTelegraphSnapshotPacket
        {
            EntityId = _active.EntityId,
            BootLifecycleId = _active.BootLifecycleId,
            SpawnGeneration = _active.SpawnGeneration,
            ActionId = _active.ActionId,
            ServerStartedAt = _active.ServerStartedAt,
            ServerReleasesAt = _active.ServerReleasesAt,
            DurationSeconds = _active.DurationSeconds,
            RemainingSeconds = Mathf.Max(0f, _active.ServerReleasesAt - now),
            OriginX = _active.OriginX,
            OriginY = _active.OriginY,
            OriginZ = _active.OriginZ,
            DirectionX = _active.DirectionX,
            DirectionY = _active.DirectionY,
            DirectionZ = _active.DirectionZ,
            Range = _active.Range,
            HalfAngleDegrees = _active.HalfAngleDegrees,
            IsActive = true,
        };
        return true;
    }

    private void CancelActive()
    {
        if (_active == null)
            return;
        Connector?.SendToViewersOf(EntityId, new GuardianTelegraphCancelPacket
        {
            EntityId = EntityId,
            BootLifecycleId = _active.BootLifecycleId,
            SpawnGeneration = _spawnGeneration,
            ActionId = _active.ActionId,
            ServerStartedAt = _active.ServerStartedAt,
            ServerPlannedReleaseAt = _active.ServerReleasesAt,
            ServerCancelledAt = Time.unscaledTime,
            OriginX = _active.OriginX, OriginY = _active.OriginY, OriginZ = _active.OriginZ,
            DirectionX = _active.DirectionX, DirectionY = _active.DirectionY, DirectionZ = _active.DirectionZ,
            Range = _active.Range, HalfAngleDegrees = _active.HalfAngleDegrees,
            Reason = "Interrupted",
        });
        _active = null;
        _attackState.CancelWindup();
    }

    protected override void OnDestroy()
    {
        CancelActive();
        base.OnDestroy();
    }
}

/// <summary>
/// Guardian の攻撃開始・windup 解放・recovery・次回開始時刻を一つの時計で管理する状態機械。
/// Unity の frame clock や target の取得に依存しないため、境界時刻を直接テストできる。
/// </summary>
internal sealed class TrailGuardianAttackStateMachine
{
    private bool _windupActive;
    private float _releaseAt;
    private float _nextStartAt;
    private float _recoveryEndsAt;

    public bool IsRecovering(float now) => !_windupActive && now < _recoveryEndsAt;

    /// <summary>windup を開始し、予定 release 時刻を返す。</summary>
    public bool TryStart(float now, float windupSeconds, out float releasesAt)
    {
        releasesAt = 0f;
        if (_windupActive || now < _nextStartAt || now < _recoveryEndsAt || windupSeconds < 0f)
            return false;

        _windupActive = true;
        _releaseAt = now + windupSeconds;
        releasesAt = _releaseAt;
        return true;
    }

    /// <summary>
    /// 予定時刻に一度だけ windup を解放する。成功時に release 基準の cooldown/recovery を確定する。
    /// </summary>
    public bool TryRelease(float now, float cooldownSeconds, float recoverySeconds)
    {
        if (!_windupActive || now < _releaseAt || cooldownSeconds < 0f || recoverySeconds < 0f)
            return false;

        _windupActive = false;
        _nextStartAt = now + cooldownSeconds;
        _recoveryEndsAt = now + recoverySeconds;
        return true;
    }

    /// <summary>中断された windup は release せず破棄する。</summary>
    public void CancelWindup() => _windupActive = false;
}
