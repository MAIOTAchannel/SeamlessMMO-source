using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

internal sealed record ZoneRegistryEntry(string ZoneId, long Generation, long Revision, string ZoneName,
    string Ip, int Port, int? RuntimeZoneId, int PlayerCount, bool DrainRequested, DateTime ExpiresUtc,
    long SnapshotSequence = 0);
internal sealed record ZoneAssignmentReservation(string SessionId, string ZoneId, long ZoneGeneration,
    long OwnerFencingToken, long QueryVersion, DateTime ExpiresUtc);
internal sealed record ZoneRegistrySnapshot(IReadOnlyList<ZoneRegistryEntry> Zones, IReadOnlyList<ZoneAssignmentReservation> Reservations);
internal sealed record ZoneSelectionRequest(string SessionId, long OwnerFencingToken, long QueryVersion, string PreferredZoneName,
    string ExcludedZoneName, IReadOnlySet<string> ExcludedZoneIds, TimeSpan ReservationTtl);

internal enum ZoneRegistryWriteResult
{
    Committed, DuplicateZoneId, DuplicateEndpoint, DuplicateRuntimeZoneId, NotFound, Stale, NoCandidate,
    LineageMismatch, GenerationOverflow
}

internal interface IZoneRegistryStore
{
    ZoneRegistryWriteResult Register(string zoneId, long generation, string zoneName, string ip, int port, TimeSpan ttl, out ZoneRegistryEntry? entry);
    ZoneRegistryWriteResult Register(string zoneId, long generation, string zoneName, string ip, int port, int? runtimeZoneId, TimeSpan ttl, out ZoneRegistryEntry? entry);
    ZoneRegistryWriteResult RegisterRuntime(string proposedZoneId, string zoneName, string ip, int port,
        int runtimeZoneId, TimeSpan ttl, out ZoneRegistryEntry? entry);
    ZoneRegistryWriteResult Heartbeat(string zoneId, long expectedGeneration, int playerCount, TimeSpan ttl, out ZoneRegistryEntry? entry);
    ZoneRegistryWriteResult Heartbeat(string zoneId, long expectedGeneration, long snapshotSequence, int playerCount,
        TimeSpan ttl, out ZoneRegistryEntry? entry);
    ZoneRegistryWriteResult Heartbeat(string zoneId, long expectedGeneration, long snapshotSequence, int playerCount,
        IReadOnlySet<string> activeSessionIds, TimeSpan ttl, out ZoneRegistryEntry? entry);
    ZoneRegistryWriteResult SetDrain(string zoneId, long expectedGeneration, long expectedRevision, bool drainRequested, out ZoneRegistryEntry? entry);
    ZoneRegistryWriteResult SelectAndReserve(ZoneSelectionRequest request, out ZoneRegistryEntry? zone, out ZoneAssignmentReservation? reservation);
    bool ReleaseReservation(string sessionId, long expectedOwnerFencingToken, long expectedQueryVersion);
    bool RemoveExpired(string zoneId, long expectedGeneration, DateTime expectedExpiryUtc);
    /// <summary>
    /// この呼び出しが原子的に削除した期限切れzone数を返す。通常操作のlazy cleanupで先に削除された
    /// zoneは重複計上せず、live-only snapshotはこの明示sweepの計数権を消費しない。
    /// </summary>
    int SweepExpiredZones();
    bool TryGet(string zoneId, [NotNullWhen(true)] out ZoneRegistryEntry? entry);
    bool TryGetReservation(string sessionId, [NotNullWhen(true)] out ZoneAssignmentReservation? reservation);
    ZoneRegistrySnapshot GetSnapshot();
}

internal static class ZoneHeartbeat
{
    internal static bool TryApply(IZoneRegistryStore store, string? zoneId, long callerGeneration,
        string callerIp, int playerCount, TimeSpan ttl)
        => TryApply(store, zoneId, callerGeneration, callerIp, playerCount, ttl, snapshotSequence: 0, activeSessionIds: null);

    /// <summary>
    /// Same fencing as above; the Zone's monotonic state snapshot number and its counted active sessions are
    /// carried into the capacity snapshot when the Zone reports them (legacy callers report neither).
    /// </summary>
    internal static bool TryApply(IZoneRegistryStore store, string? zoneId, long callerGeneration,
        string callerIp, int playerCount, TimeSpan ttl, long snapshotSequence, IReadOnlySet<string>? activeSessionIds)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!string.IsNullOrEmpty(zoneId))
        {
            if (!store.TryGet(zoneId, out ZoneRegistryEntry? byId)) return false;
            long expectedGeneration;
            if (byId.RuntimeZoneId.HasValue)
            {
                if (callerGeneration <= 0 || callerGeneration != byId.Generation) return false;
                expectedGeneration = callerGeneration;
            }
            else
            {
                if (callerGeneration > 0 && callerGeneration != byId.Generation) return false;
                expectedGeneration = byId.Generation;
            }
            return Apply(store, zoneId, expectedGeneration, playerCount, ttl, snapshotSequence, activeSessionIds);
        }

        // zone-id ヘッダー無しのフォールバックは callerIp 一致で照合するため、Register で
        // advertise_host（peer IP と異なるアドレス）を使って登録したゾーンはここで一致せず失敗する。
        // 実運用では UpdateStatus は常に zone-id ヘッダーを送るため上の分岐で処理され、この分岐には来ない。
        foreach (ZoneRegistryEntry entry in store.GetSnapshot().Zones)
        {
            if (entry.RuntimeZoneId.HasValue || entry.Ip != callerIp) continue;
            return Apply(store, entry.ZoneId, entry.Generation, playerCount, ttl, snapshotSequence, activeSessionIds);
        }
        return false;
    }

    private static bool Apply(IZoneRegistryStore store, string zoneId, long expectedGeneration, int playerCount, TimeSpan ttl,
        long snapshotSequence, IReadOnlySet<string>? activeSessionIds)
    {
        ZoneRegistryWriteResult result = activeSessionIds is null
            ? store.Heartbeat(zoneId, expectedGeneration, snapshotSequence, playerCount, ttl, out _)
            : store.Heartbeat(zoneId, expectedGeneration, snapshotSequence, playerCount, activeSessionIds, ttl, out _);
        return result == ZoneRegistryWriteResult.Committed;
    }
}

internal sealed class InMemoryZoneRegistryStore : IZoneRegistryStore
{
    internal const long MaximumRuntimeGeneration = 9_000_000_000_000L;
    private sealed record RuntimeLineage(string ZoneId, string ZoneName, long LastGeneration);
    private sealed record QueryWatermark(long OwnerFencingToken, long QueryVersion, DateTime ExpiresUtc);

    private readonly object _gate = new();
    private readonly Dictionary<string, ZoneRegistryEntry> _zones = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _zoneByEndpoint = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _zoneByRuntimeId = new();
    private readonly Dictionary<int, RuntimeLineage> _runtimeLineages = new();
    private readonly Dictionary<string, ZoneAssignmentReservation> _reservations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QueryWatermark> _queryWatermarks = new(StringComparer.Ordinal);
    private long _nextLegacyQueryVersion;
    private readonly Func<DateTime> _utcNow;
    private readonly long _maximumRuntimeGeneration;
    public InMemoryZoneRegistryStore(Func<DateTime>? utcNow = null,
        long maximumRuntimeGeneration = MaximumRuntimeGeneration)
    {
        if (maximumRuntimeGeneration < 1 || maximumRuntimeGeneration > MaximumRuntimeGeneration)
            throw new ArgumentOutOfRangeException(nameof(maximumRuntimeGeneration));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _maximumRuntimeGeneration = maximumRuntimeGeneration;
    }

    public ZoneRegistryWriteResult Register(string zoneId, long generation, string zoneName, string ip, int port, TimeSpan ttl, out ZoneRegistryEntry? entry)
        => Register(zoneId, generation, zoneName, ip, port, runtimeZoneId: null, ttl, out entry);

    public ZoneRegistryWriteResult Register(string zoneId, long generation, string zoneName, string ip, int port, int? runtimeZoneId, TimeSpan ttl, out ZoneRegistryEntry? entry)
    {
        ValidateRegistration(zoneId, generation, zoneName, ip, port, runtimeZoneId, ttl);
        lock (_gate)
        {
            PruneExpired();
            if (_zones.ContainsKey(zoneId)) { entry = null; return ZoneRegistryWriteResult.DuplicateZoneId; }
            string endpoint = Endpoint(ip, port);
            if (_zoneByEndpoint.ContainsKey(endpoint)) { entry = null; return ZoneRegistryWriteResult.DuplicateEndpoint; }
            if (runtimeZoneId.HasValue && _zoneByRuntimeId.ContainsKey(runtimeZoneId.Value)) { entry = null; return ZoneRegistryWriteResult.DuplicateRuntimeZoneId; }
            entry = new(zoneId, generation, 1, zoneName, ip, port, runtimeZoneId, 0, false, _utcNow() + ttl);
            _zones.Add(zoneId, entry); _zoneByEndpoint.Add(endpoint, zoneId);
            if (runtimeZoneId.HasValue) _zoneByRuntimeId.Add(runtimeZoneId.Value, zoneId);
            return ZoneRegistryWriteResult.Committed;
        }
    }

    public ZoneRegistryWriteResult RegisterRuntime(string proposedZoneId, string zoneName, string ip, int port,
        int runtimeZoneId, TimeSpan ttl, out ZoneRegistryEntry? entry)
    {
        ValidateRegistration(proposedZoneId, 1, zoneName, ip, port, runtimeZoneId, ttl);
        lock (_gate)
        {
            if (_runtimeLineages.TryGetValue(runtimeZoneId, out RuntimeLineage? lineage))
            {
                if (!string.Equals(lineage.ZoneName, zoneName, StringComparison.Ordinal))
                { entry = null; return ZoneRegistryWriteResult.LineageMismatch; }
                if (lineage.LastGeneration >= _maximumRuntimeGeneration)
                { entry = null; return ZoneRegistryWriteResult.GenerationOverflow; }
            }

            // A rejected lineage request must not clean or otherwise mutate the live registry.
            PruneExpired();

            if (_zoneByRuntimeId.ContainsKey(runtimeZoneId))
            { entry = null; return ZoneRegistryWriteResult.DuplicateRuntimeZoneId; }
            string endpoint = Endpoint(ip, port);
            if (_zoneByEndpoint.ContainsKey(endpoint))
            { entry = null; return ZoneRegistryWriteResult.DuplicateEndpoint; }

            string zoneId = lineage?.ZoneId ?? proposedZoneId;
            if (_zones.ContainsKey(zoneId))
            { entry = null; return ZoneRegistryWriteResult.DuplicateZoneId; }
            long generation = lineage is null ? 1 : checked(lineage.LastGeneration + 1);
            var nextLineage = new RuntimeLineage(zoneId, zoneName, generation);
            entry = new(zoneId, generation, 1, zoneName, ip, port, runtimeZoneId, 0, false,
                _utcNow() + ttl);
            _runtimeLineages[runtimeZoneId] = nextLineage;
            _zones.Add(zoneId, entry);
            _zoneByEndpoint.Add(endpoint, zoneId);
            _zoneByRuntimeId.Add(runtimeZoneId, zoneId);
            return ZoneRegistryWriteResult.Committed;
        }
    }

    public ZoneRegistryWriteResult Heartbeat(string zoneId, long expectedGeneration, int playerCount, TimeSpan ttl, out ZoneRegistryEntry? entry)
        => Heartbeat(zoneId, expectedGeneration, snapshotSequence: 0, playerCount, ttl, out entry);

    public ZoneRegistryWriteResult Heartbeat(string zoneId, long expectedGeneration, long snapshotSequence, int playerCount, TimeSpan ttl, out ZoneRegistryEntry? entry)
        => Heartbeat(zoneId, expectedGeneration, snapshotSequence, playerCount,
            new HashSet<string>(StringComparer.Ordinal), ttl, out entry);

    public ZoneRegistryWriteResult Heartbeat(string zoneId, long expectedGeneration, long snapshotSequence,
        int playerCount, IReadOnlySet<string> activeSessionIds, TimeSpan ttl, out ZoneRegistryEntry? entry)
    {
        ArgumentNullException.ThrowIfNull(activeSessionIds);
        lock (_gate)
        {
            PruneExpired();
            if (!_zones.TryGetValue(zoneId, out ZoneRegistryEntry? current)) { entry = null; return ZoneRegistryWriteResult.NotFound; }
            if (current.Generation != expectedGeneration ||
                (snapshotSequence > 0 && snapshotSequence <= current.SnapshotSequence)) { entry = null; return ZoneRegistryWriteResult.Stale; }
            entry = current with { Revision = current.Revision + 1, PlayerCount = Math.Max(0, playerCount),
                ExpiresUtc = _utcNow() + ttl, SnapshotSequence = snapshotSequence > 0 ? snapshotSequence : current.SnapshotSequence };
            _zones[zoneId] = entry;
            return ZoneRegistryWriteResult.Committed;
        }
    }

    public ZoneRegistryWriteResult SetDrain(string zoneId, long expectedGeneration, long expectedRevision, bool drainRequested, out ZoneRegistryEntry? entry)
    {
        lock (_gate)
        {
            PruneExpired();
            if (!_zones.TryGetValue(zoneId, out ZoneRegistryEntry? current)) { entry = null; return ZoneRegistryWriteResult.NotFound; }
            if (current.Generation != expectedGeneration || current.Revision != expectedRevision) { entry = null; return ZoneRegistryWriteResult.Stale; }
            entry = current with { Revision = current.Revision + 1, DrainRequested = drainRequested };
            _zones[zoneId] = entry; return ZoneRegistryWriteResult.Committed;
        }
    }

    public ZoneRegistryWriteResult SelectAndReserve(ZoneSelectionRequest request, out ZoneRegistryEntry? zone, out ZoneAssignmentReservation? reservation)
    {
        ValidateSelection(request);
        lock (_gate)
        {
            PruneExpired();
            long queryVersion = request.QueryVersion > 0 ? request.QueryVersion : checked(++_nextLegacyQueryVersion);
            _reservations.TryGetValue(request.SessionId, out ZoneAssignmentReservation? prior);
            if (prior is not null)
            {
                if (!_zones.TryGetValue(prior.ZoneId, out ZoneRegistryEntry? priorZone) ||
                    prior.ZoneGeneration != priorZone.Generation)
                {
                    _reservations.Remove(request.SessionId);
                    prior = null;
                }
            }

            if (_queryWatermarks.TryGetValue(request.SessionId, out QueryWatermark? watermark))
            {
                if (request.QueryVersion == 0 && request.OwnerFencingToken == watermark.OwnerFencingToken &&
                    queryVersion <= watermark.QueryVersion)
                    queryVersion = checked(watermark.QueryVersion + 1);
                int order = CompareFence(watermark.OwnerFencingToken, watermark.QueryVersion,
                    request.OwnerFencingToken, queryVersion);
                if (order > 0) { zone = null; reservation = null; return ZoneRegistryWriteResult.Stale; }
                if (order == 0)
                {
                    if (prior is not null && prior.OwnerFencingToken == request.OwnerFencingToken &&
                        prior.QueryVersion == queryVersion && _zones.TryGetValue(prior.ZoneId, out zone))
                    { reservation = prior; return ZoneRegistryWriteResult.Committed; }
                    zone = null; reservation = null; return ZoneRegistryWriteResult.Stale;
                }
            }

            DateTime expiry = _utcNow() + request.ReservationTtl;
            _queryWatermarks[request.SessionId] = new(request.OwnerFencingToken, queryVersion, expiry);
            _reservations.Remove(request.SessionId);
            Dictionary<string, int> reserved = _reservations.Values.GroupBy(x => x.ZoneId).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
            IEnumerable<ZoneRegistryEntry> candidates = _zones.Values.Where(x => !x.DrainRequested && !request.ExcludedZoneIds.Contains(x.ZoneId));
            if (!string.IsNullOrWhiteSpace(request.PreferredZoneName)) candidates = candidates.Where(x => x.ZoneName == request.PreferredZoneName);
            else if (!string.IsNullOrWhiteSpace(request.ExcludedZoneName)) candidates = candidates.Where(x => x.ZoneName != request.ExcludedZoneName);
            zone = candidates.OrderBy(x => x.PlayerCount + reserved.GetValueOrDefault(x.ZoneId)).ThenBy(x => x.ZoneId, StringComparer.Ordinal).FirstOrDefault();
            if (zone is null) { reservation = null; return ZoneRegistryWriteResult.NoCandidate; }
            reservation = new(request.SessionId, zone.ZoneId, zone.Generation, request.OwnerFencingToken, queryVersion, expiry);
            _reservations[request.SessionId] = reservation; return ZoneRegistryWriteResult.Committed;
        }
    }

    public bool ReleaseReservation(string sessionId, long expectedOwnerFencingToken, long expectedQueryVersion)
    { lock (_gate) return _reservations.TryGetValue(sessionId, out ZoneAssignmentReservation? value) && value.OwnerFencingToken == expectedOwnerFencingToken && value.QueryVersion == expectedQueryVersion && _reservations.Remove(sessionId); }
    public bool RemoveExpired(string zoneId, long expectedGeneration, DateTime expectedExpiryUtc)
    {
        lock (_gate)
        {
            if (!_zones.TryGetValue(zoneId, out ZoneRegistryEntry? entry) || entry.Generation != expectedGeneration || entry.ExpiresUtc != expectedExpiryUtc || entry.ExpiresUtc > _utcNow()) return false;
            RemoveZone(entry); return true;
        }
    }
    public int SweepExpiredZones() { lock (_gate) return PruneExpired(); }
    public bool TryGet(string zoneId, [NotNullWhen(true)] out ZoneRegistryEntry? entry) { lock (_gate) { PruneExpired(); return _zones.TryGetValue(zoneId, out entry); } }
    public bool TryGetReservation(string sessionId, [NotNullWhen(true)] out ZoneAssignmentReservation? reservation) { lock (_gate) { PruneExpired(); return _reservations.TryGetValue(sessionId, out reservation); } }
    public ZoneRegistrySnapshot GetSnapshot()
    {
        lock (_gate)
        {
            DateTime now = _utcNow();
            ZoneRegistryEntry[] zones = _zones.Values.Where(x => x.ExpiresUtc > now)
                .OrderBy(x => x.ZoneId).ToArray();
            Dictionary<string, long> liveGenerations = zones.ToDictionary(x => x.ZoneId,
                x => x.Generation, StringComparer.Ordinal);
            ZoneAssignmentReservation[] reservations = _reservations.Values
                .Where(x => x.ExpiresUtc > now && liveGenerations.TryGetValue(x.ZoneId, out long generation) &&
                    generation == x.ZoneGeneration)
                .OrderBy(x => x.SessionId).ToArray();
            return new(zones, reservations);
        }
    }

    private int PruneExpired()
    {
        DateTime now = _utcNow();
        ZoneRegistryEntry[] expiredZones = _zones.Values.Where(x => x.ExpiresUtc <= now).ToArray();
        foreach (ZoneRegistryEntry entry in expiredZones) RemoveZone(entry);
        foreach (string id in _reservations.Where(x => x.Value.ExpiresUtc <= now).Select(x => x.Key).ToArray()) _reservations.Remove(id);
        foreach (string id in _queryWatermarks.Where(x => x.Value.ExpiresUtc <= now).Select(x => x.Key).ToArray()) _queryWatermarks.Remove(id);
        return expiredZones.Length;
    }
    private void RemoveZone(ZoneRegistryEntry entry)
    {
        _zones.Remove(entry.ZoneId);
        string endpoint = Endpoint(entry.Ip, entry.Port);
        if (_zoneByEndpoint.TryGetValue(endpoint, out string? endpointOwner) && endpointOwner == entry.ZoneId)
            _zoneByEndpoint.Remove(endpoint);
        if (entry.RuntimeZoneId.HasValue && _zoneByRuntimeId.TryGetValue(entry.RuntimeZoneId.Value, out string? runtimeOwner) && runtimeOwner == entry.ZoneId)
            _zoneByRuntimeId.Remove(entry.RuntimeZoneId.Value);
        foreach (string id in _reservations.Where(x => x.Value.ZoneId == entry.ZoneId).Select(x => x.Key).ToArray()) _reservations.Remove(id);
    }
    private static string Endpoint(string ip, int port) => ip + ":" + port;
    internal static void ValidateRegistration(string zoneId, long generation, string zoneName, string ip, int port, int? runtimeZoneId, TimeSpan ttl)
    {
        if (string.IsNullOrWhiteSpace(zoneId) || string.IsNullOrWhiteSpace(zoneName) || string.IsNullOrWhiteSpace(ip) || generation <= 0 || port is < 1 or > 65535 || runtimeZoneId is < 1 or > 255 || ttl <= TimeSpan.Zero) throw new ArgumentException("Invalid zone registration.");
    }
    internal static void ValidateSelection(ZoneSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SessionId) || request.OwnerFencingToken < 0 || request.QueryVersion < 0 ||
            (request.OwnerFencingToken > 0 && request.QueryVersion == 0) ||
            request.ReservationTtl <= TimeSpan.Zero || request.ExcludedZoneIds is null)
            throw new ArgumentException("Invalid zone selection request.", nameof(request));
    }
    private static int CompareFence(long leftOwner, long leftVersion, long rightOwner, long rightVersion)
    { int owner = leftOwner.CompareTo(rightOwner); return owner != 0 ? owner : leftVersion.CompareTo(rightVersion); }
}

internal static class ZoneQueryFenceMetadata
{
    internal static bool TryParse(string? ownerHeader, string? queryVersionHeader,
        out long ownerFencingToken, out long queryVersion)
    {
        if (ownerHeader is null && queryVersionHeader is null)
        { ownerFencingToken = 0; queryVersion = 0; return true; }

        bool validOwner = long.TryParse(ownerHeader, NumberStyles.None, CultureInfo.InvariantCulture,
            out ownerFencingToken) && ownerFencingToken > 0;
        bool validVersion = long.TryParse(queryVersionHeader, NumberStyles.None, CultureInfo.InvariantCulture,
            out queryVersion) && queryVersion > 0;
        return validOwner && validVersion;
    }
}

internal static class ZoneReservationRelease
{
    internal static bool TryRelease(IZoneRegistryStore store, string sessionId,
        string? ownerHeader, string? queryVersionHeader)
    {
        if (!ZoneQueryFenceMetadata.TryParse(ownerHeader, queryVersionHeader,
            out long ownerFencingToken, out long queryVersion))
            return false;

        if (ownerHeader is null && queryVersionHeader is null)
            return store.TryGetReservation(sessionId, out ZoneAssignmentReservation? current) &&
                store.ReleaseReservation(sessionId, current.OwnerFencingToken, current.QueryVersion);

        return store.ReleaseReservation(sessionId, ownerFencingToken, queryVersion);
    }
}

/// <summary>
/// runtime ZoneId があるentryだけを、複数Gateway間で共有するGhost topologyに載せる。
/// 旧ZoneServerはoptional fieldを送らなくても従来の割当・read APIを使えるが、runtime ID無しで
/// 分散Ghostを有効にすると別Zoneのentity IDを正しく照合できない。
/// </summary>
internal static class ZoneRuntimeTopology
{
    public const string RequireRuntimeZoneIdVariable = "ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID";

    public static bool IsDistributedGhostEligible(ZoneRegistryEntry entry)
        => entry.ExpiresUtc > DateTime.UtcNow && entry.RuntimeZoneId is >= 1 and <= 255;

    public static bool RequiresRuntimeZoneIdFromEnvironment()
        => bool.TryParse(Environment.GetEnvironmentVariable(RequireRuntimeZoneIdVariable), out bool required) && required;
}

internal sealed record ZoneRuntimeTopologyOptions(bool RequireRuntimeZoneId)
{
    public static ZoneRuntimeTopologyOptions FromEnvironment()
        => new(ZoneRuntimeTopology.RequiresRuntimeZoneIdFromEnvironment());

    public bool AcceptsRegistration(int? runtimeZoneId)
        => !RequireRuntimeZoneId || runtimeZoneId.HasValue;
}
