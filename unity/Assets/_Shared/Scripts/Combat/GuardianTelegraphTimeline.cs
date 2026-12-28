using NetworkPackets.Combat;
using UnityEngine;

/// <summary>
/// 守護者予兆の順序と残時間を、ネットワーク表示から切り離して判定する純粋な状態機械です。
/// spawn 世代を最優先し、同じ世代では actionId が単調増加するため、遅延・重複 packet が
/// 新しい予兆を巻き戻すことはありません。
/// </summary>
public sealed class GuardianTelegraphTimeline
{
    public int SpawnGeneration { get; private set; } = -1;
    public long ActionId { get; private set; } = -1;
    /// <summary>Client が Gateway の ZoneTransferred で確定した現在の binding。</summary>
    public string BootLifecycleId { get; private set; } = string.Empty;
    public GuardianTelegraphStartPacket Active { get; private set; }

    public bool ApplyStart(GuardianTelegraphStartPacket packet)
    {
        if (packet == null || !MatchesCurrentBinding(packet.BootLifecycleId) || packet.SpawnGeneration < SpawnGeneration ||
            (packet.SpawnGeneration == SpawnGeneration && packet.ActionId <= ActionId))
            return false;

        SpawnGeneration = packet.SpawnGeneration;
        ActionId = packet.ActionId;
        Active = packet;
        return true;
    }

    public bool ApplyRelease(GuardianTelegraphReleasePacket packet)
    {
        if (packet == null || !MatchesCurrentBinding(packet.BootLifecycleId) ||
            !TryAdvanceTerminal(packet.SpawnGeneration, packet.ActionId))
            return false;
        // 終端が start より先に届いても watermark を前進させる。後着の同一/旧 start は
        // 見た目を復活させてはならない。
        Active = null;
        return true;
    }

    public bool ApplyCancel(GuardianTelegraphCancelPacket packet)
    {
        if (packet == null || !MatchesCurrentBinding(packet.BootLifecycleId) ||
            !TryAdvanceTerminal(packet.SpawnGeneration, packet.ActionId))
            return false;
        Active = null;
        return true;
    }

    private bool TryAdvanceTerminal(int spawnGeneration, long actionId)
    {
        if (spawnGeneration < SpawnGeneration ||
            (spawnGeneration == SpawnGeneration && actionId < ActionId))
            return false;
        if (spawnGeneration == SpawnGeneration && actionId == ActionId)
            return Active != null;

        SpawnGeneration = spawnGeneration;
        ActionId = actionId;
        return true;
    }

    /// <summary>
    /// Gateway が認証済み ZoneTransferred を受けて確定した binding を設定する。同じ boot は
    /// watermark を保持し、異なる boot だけが process restart/transfer として状態を破棄する。
    /// </summary>
    public void BindToBootLifecycle(string bootLifecycleId)
    {
        bootLifecycleId ??= string.Empty;
        if (string.Equals(BootLifecycleId, bootLifecycleId, System.StringComparison.Ordinal))
            return;

        BootLifecycleId = bootLifecycleId;
        SpawnGeneration = -1;
        ActionId = -1;
        Active = null;
    }

    private bool MatchesCurrentBinding(string packetBootLifecycleId)
        => !string.IsNullOrWhiteSpace(BootLifecycleId) &&
           string.Equals(BootLifecycleId, packetBootLifecycleId, System.StringComparison.Ordinal);

    public bool ApplySnapshot(GuardianTelegraphSnapshotPacket packet)
    {
        if (packet == null || !packet.IsActive)
            return false;
        return ApplyStart(new GuardianTelegraphStartPacket
        {
            EntityId = packet.EntityId,
            BootLifecycleId = packet.BootLifecycleId,
            SpawnGeneration = packet.SpawnGeneration,
            ActionId = packet.ActionId,
            ServerStartedAt = packet.ServerStartedAt,
            ServerReleasesAt = packet.ServerReleasesAt,
            DurationSeconds = packet.DurationSeconds,
            RemainingSeconds = packet.RemainingSeconds,
            OriginX = packet.OriginX,
            OriginY = packet.OriginY,
            OriginZ = packet.OriginZ,
            DirectionX = packet.DirectionX,
            DirectionY = packet.DirectionY,
            DirectionZ = packet.DirectionZ,
            Range = packet.Range,
            HalfAngleDegrees = packet.HalfAngleDegrees,
        });
    }

    public static float RemainingSeconds(GuardianTelegraphStartPacket packet, float serverNow)
        => packet == null ? 0f : Mathf.Max(0f, packet.ServerReleasesAt - serverNow);

    /// <summary>受信した Zone 残時間を、受信端末自身の clock 上の deadline に変換する。</summary>
    public static float ToClientDeadline(float clientReceivedAt, float remainingSeconds)
        => clientReceivedAt + Mathf.Max(0f, remainingSeconds);

    public static bool IsWithinFixedArc(Vector3 origin, Vector3 direction, Vector3 target, float range, float halfAngleDegrees)
    {
        Vector3 offset = target - origin;
        offset.y = 0f;
        if (offset.sqrMagnitude > range * range)
            return false;
        if (offset.sqrMagnitude <= 0.0001f)
            return true;

        Vector3 planarDirection = new(direction.x, 0f, direction.z);
        return planarDirection.sqrMagnitude > 0.0001f &&
               Vector3.Angle(planarDirection.normalized, offset.normalized) <= halfAngleDegrees;
    }
}
