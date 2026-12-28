using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// StarterTown の4分割だけに明示的に付与する、world position 所有権ベースの player handoff router。
/// 他の ZoneBoundaryTrigger や既存ゾーンには登録されず、Gateway の既存 prewarm/transfer protocol を使う。
/// </summary>
[DisallowMultipleComponent]
public sealed class StarterTownZoneRouter : MonoBehaviour
{
    private const float PrewarmDistanceMeters = 30f;
    private const float RetryPendingTransferAfterSeconds = 3f;

    [SerializeField] private string logicalZoneName = string.Empty;
    [SerializeField] private int zoneIntId;

    private GatewayConnector _gateway;
    private readonly Dictionary<string, SessionRouteState> _sessions = new();
#if DEVELOPMENT_BUILD
    private bool _dropFirstTransferRequest;
    private bool _traceTransfers;
#endif

    private sealed class SessionRouteState
    {
        public string PrewarmedTarget = string.Empty;
        public string PendingTarget = string.Empty;
        public float PendingSince;
    }

    public string LogicalZoneName => logicalZoneName;
    public int ZoneIntId => zoneIntId;

#if UNITY_EDITOR
    public void ConfigureForEditor(string value, int id)
    {
        if (!StarterTownZoneTopology.TryGetZone(value, out StarterTownZoneTopology.Zone zone) || zone.ZoneIntId != id)
            throw new ArgumentException($"'{value}' / {id} is not a StarterTown Stage 3 zone.");
        logicalZoneName = value;
        zoneIntId = id;
    }
#endif

    private void Awake()
    {
#if DEVELOPMENT_BUILD
        _dropFirstTransferRequest = string.Equals(
            LaunchArgs.GetString("-starterTownStage4DropFirstTransfer", "false"), "true", StringComparison.OrdinalIgnoreCase);
        _traceTransfers = string.Equals(
            LaunchArgs.GetString("-starterTownStage4TransferTrace", "false"), "true", StringComparison.OrdinalIgnoreCase);
#endif
        _gateway = GetComponent<GatewayConnector>();
        if (_gateway == null)
            _gateway = FindFirstObjectByType<GatewayConnector>();
        if (!StarterTownZoneTopology.TryGetZone(logicalZoneName, out StarterTownZoneTopology.Zone configured) || configured.ZoneIntId != zoneIntId)
            Debug.LogError($"[StarterTownZoneRouter] Invalid configuration '{logicalZoneName}' / {zoneIntId}.", this);
    }

    private void FixedUpdate()
    {
        if (_gateway == null || !StarterTownZoneTopology.TryGetZone(logicalZoneName, out _))
            return;

        var activeSessions = new HashSet<string>(StringComparer.Ordinal);
        foreach (PlayerMovement movement in FindObjectsByType<PlayerMovement>(FindObjectsSortMode.None))
        {
            if (movement == null || movement.gameObject.scene != gameObject.scene)
                continue;
            int entityId = NetworkEntityManager.GetEntityId(movement.gameObject);
            if (entityId < 0 || !_gateway.TryGetSessionId(entityId, out string sessionId) || string.IsNullOrWhiteSpace(sessionId))
                continue;
            activeSessions.Add(sessionId);
            Route(sessionId, movement.transform.position, movement.Velocity);
        }

        // The source entity is retired after a successful handoff.  Keep no local routing
        // state for it; Gateway owns the authoritative session/prewarm cleanup at that point.
        PruneStaleSessions(activeSessions);
    }

    private void Route(string sessionId, Vector3 currentPosition, Vector3 velocity)
    {
        SessionRouteState state = GetOrCreateState(sessionId);

        // Handoff authority follows the sampled world position, not the root/prefab pivot or a trigger exit face.
        string transferTarget = StarterTownZoneRoutingPolicy.ResolveTransferTarget(logicalZoneName, currentPosition);
        if (!string.IsNullOrEmpty(transferTarget))
        {
            // Gateway promotes a matching prewarm peer during transfer.  Sending cancel first
            // destroys that prepared peer, so only cancel preparation for a different target.
            if (string.Equals(state.PrewarmedTarget, transferTarget, StringComparison.Ordinal))
                state.PrewarmedTarget = string.Empty;
            else
                CancelPrewarm(sessionId, state);
            if (StarterTownZoneRoutingPolicy.ShouldIssueTransfer(transferTarget, state.PendingTarget,
                    Time.unscaledTime - state.PendingSince, RetryPendingTransferAfterSeconds))
            {
                bool retry = !string.IsNullOrEmpty(state.PendingTarget);
                state.PendingTarget = transferTarget;
                state.PendingSince = Time.unscaledTime;
#if DEVELOPMENT_BUILD
                if (_dropFirstTransferRequest)
                {
                    _dropFirstTransferRequest = false;
                    Debug.Log($"STAGE4_TRANSFER_TRACE session={sessionId} zone={logicalZoneName} target={transferTarget} retry={retry} outcome=SuppressedOnce");
                    return;
                }
                if (_traceTransfers)
                    Debug.Log($"STAGE4_TRANSFER_TRACE session={sessionId} zone={logicalZoneName} target={transferTarget} retry={retry} outcome=Sent");
#endif
                _gateway.RequestZoneTransfer(sessionId, currentPosition, velocity, transferTarget);
            }
            return;
        }

        if (!string.IsNullOrEmpty(state.PendingTarget))
        {
            // A transfer is already on the wire. Do not issue a duplicate while the entity still
            // belongs to this process; after a bounded timeout, retry from its current position.
            if (Time.unscaledTime - state.PendingSince < RetryPendingTransferAfterSeconds)
                return;
            state.PendingTarget = string.Empty;
        }

        string prewarmTarget = StarterTownZoneRoutingPolicy.ResolvePrewarmTarget(
            logicalZoneName, currentPosition, velocity, PrewarmDistanceMeters);
        if (!string.Equals(state.PrewarmedTarget, prewarmTarget, StringComparison.Ordinal))
        {
            CancelPrewarm(sessionId, state);
            if (!string.IsNullOrEmpty(prewarmTarget))
            {
                state.PrewarmedTarget = prewarmTarget;
                _gateway.RequestZonePrewarm(sessionId, currentPosition, velocity, prewarmTarget);
            }
        }
    }

    private SessionRouteState GetOrCreateState(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out SessionRouteState state))
        {
            state = new SessionRouteState();
            _sessions.Add(sessionId, state);
        }
        return state;
    }

    private void CancelPrewarm(string sessionId, SessionRouteState state)
    {
        if (string.IsNullOrEmpty(state.PrewarmedTarget))
            return;
        state.PrewarmedTarget = string.Empty;
        _gateway.CancelZonePrewarm(sessionId);
    }

    private void PruneStaleSessions(HashSet<string> activeSessions)
    {
        if (_sessions.Count == 0)
            return;
        var stale = new List<string>();
        foreach (string key in _sessions.Keys)
            if (!activeSessions.Contains(key))
                stale.Add(key);
        foreach (string key in stale)
            _sessions.Remove(key);
    }
}

/// <summary>Stage 3 のStarterTownだけに使う immutable world ownership topology。</summary>
public static class StarterTownZoneTopology
{
    public readonly struct Zone
    {
        public Zone(string name, int zoneIntId, float minX, float maxX, float minZ, float maxZ)
        {
            Name = name;
            ZoneIntId = zoneIntId;
            MinX = minX;
            MaxX = maxX;
            MinZ = minZ;
            MaxZ = maxZ;
        }

        public string Name { get; }
        public int ZoneIntId { get; }
        public float MinX { get; }
        public float MaxX { get; }
        public float MinZ { get; }
        public float MaxZ { get; }
        public bool Contains(Vector3 worldPosition)
        {
            return worldPosition.x >= MinX && worldPosition.x < MaxX &&
                   worldPosition.z >= MinZ && worldPosition.z < MaxZ;
        }
    }

    private static readonly Zone[] Zones =
    {
        new("StarterTown", 21, -255f, -10f, -100f, 650f),
        new("StarterTownWest", 22, -550f, -255f, -600f, 650f),
        new("StarterTownEast", 23, -10f, 550f, -600f, 650f),
        new("StarterTownSouth", 24, -255f, -10f, -600f, -100f),
    };

    private static readonly Dictionary<string, string[]> Neighbors = new(StringComparer.Ordinal)
    {
        ["StarterTown"] = new[] { "StarterTownWest", "StarterTownEast", "StarterTownSouth" },
        ["StarterTownWest"] = new[] { "StarterTown", "StarterTownSouth" },
        ["StarterTownEast"] = new[] { "StarterTown", "StarterTownSouth" },
        ["StarterTownSouth"] = new[] { "StarterTown", "StarterTownWest", "StarterTownEast" },
    };

    public static IReadOnlyList<Zone> AllZones => Zones;

    public static bool TryGetZone(string name, out Zone zone)
    {
        foreach (Zone candidate in Zones)
            if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                zone = candidate;
                return true;
            }
        zone = default;
        return false;
    }

    public static bool TryResolveOwner(Vector3 worldPosition, out Zone zone)
    {
        foreach (Zone candidate in Zones)
            if (candidate.Contains(worldPosition))
            {
                zone = candidate;
                return true;
            }
        zone = default;
        return false;
    }

    public static bool AreNeighbors(string first, string second) => Neighbors.TryGetValue(first, out string[] values) &&
        Array.IndexOf(values, second) >= 0;

    public static float DistanceToSharedBoundary(string source, string target, Vector3 worldPosition)
    {
        if (!TryGetZone(source, out Zone from) || !TryGetZone(target, out Zone to) || !AreNeighbors(source, target))
            return float.PositiveInfinity;

        if (Mathf.Approximately(from.MinX, to.MaxX) || Mathf.Approximately(from.MaxX, to.MinX))
        {
            float seam = Mathf.Approximately(from.MinX, to.MaxX) ? from.MinX : from.MaxX;
            float minZ = Mathf.Max(from.MinZ, to.MinZ);
            float maxZ = Mathf.Min(from.MaxZ, to.MaxZ);
            return Mathf.Sqrt(Mathf.Pow(worldPosition.x - seam, 2f) + Mathf.Pow(Mathf.Max(minZ - worldPosition.z, 0f) + Mathf.Max(worldPosition.z - maxZ, 0f), 2f));
        }

        float horizontalSeam = Mathf.Approximately(from.MinZ, to.MaxZ) ? from.MinZ : from.MaxZ;
        float minX = Mathf.Max(from.MinX, to.MinX);
        float maxX = Mathf.Min(from.MaxX, to.MaxX);
        return Mathf.Sqrt(Mathf.Pow(worldPosition.z - horizontalSeam, 2f) + Mathf.Pow(Mathf.Max(minX - worldPosition.x, 0f) + Mathf.Max(worldPosition.x - maxX, 0f), 2f));
    }
}

/// <summary>Editor tests と runtime router が共有する、境界前の一意な prewarm 選択規則。</summary>
public static class StarterTownZoneRoutingPolicy
{
    /// <summary>現位置の隣接する唯一の所有者へ handoff する。Gateway の Stage 3 adjacency contract 外は fail-closed。</summary>
    public static string ResolveTransferTarget(string sourceZoneName, Vector3 actualWorldPosition)
    {
        if (!StarterTownZoneTopology.TryResolveOwner(actualWorldPosition, out StarterTownZoneTopology.Zone owner) ||
            string.Equals(owner.Name, sourceZoneName, StringComparison.Ordinal) ||
            !StarterTownZoneTopology.AreNeighbors(sourceZoneName, owner.Name))
            return string.Empty;
        return owner.Name;
    }

    /// <summary>同じ session の in-flight handoff は完了を待ち、timeout 後だけ同じ現位置から再試行する。</summary>
    public static bool ShouldIssueTransfer(string target, string pendingTarget, float pendingAgeSeconds, float retryAfterSeconds)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;
        if (string.IsNullOrWhiteSpace(pendingTarget))
            return true;
        // A retry uses the currently resolved owner.  This also handles a player who crossed
        // another seam while the first request was lost; there is never a second request in the
        // Gateway's pending lifetime.
        return pendingAgeSeconds >= retryAfterSeconds;
    }

    public static string ResolvePrewarmTarget(string sourceZoneName, Vector3 position, Vector3 velocity, float distanceMeters)
    {
        if (!StarterTownZoneTopology.TryGetZone(sourceZoneName, out StarterTownZoneTopology.Zone owner) || !owner.Contains(position))
            return string.Empty;
        if (distanceMeters < 0f)
            throw new ArgumentOutOfRangeException(nameof(distanceMeters));

        // A projected owner resolves a T-junction deterministically from actual movement direction.
        if (velocity.sqrMagnitude > 0.0001f && StarterTownZoneTopology.TryResolveOwner(position + velocity.normalized * distanceMeters, out StarterTownZoneTopology.Zone projected) &&
            !string.Equals(projected.Name, sourceZoneName, StringComparison.Ordinal) && StarterTownZoneTopology.AreNeighbors(sourceZoneName, projected.Name))
            return projected.Name;

        string selected = string.Empty;
        float nearest = float.PositiveInfinity;
        foreach (StarterTownZoneTopology.Zone candidate in StarterTownZoneTopology.AllZones)
        {
            if (!StarterTownZoneTopology.AreNeighbors(sourceZoneName, candidate.Name))
                continue;
            float distance = StarterTownZoneTopology.DistanceToSharedBoundary(sourceZoneName, candidate.Name, position);
            if (distance > distanceMeters || distance > nearest)
                continue;
            if (distance < nearest || string.CompareOrdinal(candidate.Name, selected) < 0)
            {
                nearest = distance;
                selected = candidate.Name;
            }
        }
        return selected;
    }
}
