using System.Text.Json;
using System.Text.Json.Serialization;
using StackExchange.Redis;

namespace GatewayServer;

internal enum GatewayZoneEpochLookup { Current, Rejected, Unavailable }

internal interface IGatewayZoneEpochStore
{
    GatewayZoneEpochLookup Resolve(int zoneId, string zoneManagerId, string zoneName, DateTime nowUtc,
        out GhostRuntimeZoneTopologyEntry entry);
}

internal sealed record GhostRuntimeZoneTopologyEntry(GhostZoneEpoch Zone, string ZoneName, string Ip, int Port,
    DateTime ExpiresUtc);

internal sealed class RedisGatewayZoneEpochStore : IGatewayZoneEpochStore
{
    private readonly IDatabase _database;
    private readonly RedisKey _zonesKey;

    public RedisGatewayZoneEpochStore(IConnectionMultiplexer connection, string prefix)
    {
        _database = (connection ?? throw new ArgumentNullException(nameof(connection))).GetDatabase();
        _zonesKey = (prefix ?? throw new ArgumentNullException(nameof(prefix))) + ":{zone-registry}:zones";
    }

    public GatewayZoneEpochLookup Resolve(int zoneId, string zoneManagerId, string zoneName, DateTime nowUtc,
        out GhostRuntimeZoneTopologyEntry entry)
    {
        entry = null!;
        if (zoneId is < 1 or > 255 || !GhostEnvelopeValidator.Canonical(zoneManagerId, 128) ||
            !GhostEnvelopeValidator.Canonical(zoneName, 128) || nowUtc.Kind != DateTimeKind.Utc)
            return GatewayZoneEpochLookup.Rejected;

        RedisValue value;
        RedisResult redisTimeResult;
        try
        {
            value = _database.HashGet(_zonesKey, zoneManagerId);
            if (value.IsNull)
                return GatewayZoneEpochLookup.Rejected;
            redisTimeResult = _database.Execute("TIME");
        }
        catch (Exception)
        {
            return GatewayZoneEpochLookup.Unavailable;
        }
        try
        {
            ZoneEpochDto? stored = JsonSerializer.Deserialize<ZoneEpochDto>((byte[])value!);
            RedisResult[] redisTime = (RedisResult[])redisTimeResult!;
            long nowMilliseconds = checked(long.Parse((string)redisTime[0]!, System.Globalization.CultureInfo.InvariantCulture) * 1000L +
                long.Parse((string)redisTime[1]!, System.Globalization.CultureInfo.InvariantCulture) / 1000L);
            if (stored is null || !string.Equals(stored.ZoneManagerId, zoneManagerId, StringComparison.Ordinal) ||
                !string.Equals(stored.ZoneName, zoneName, StringComparison.Ordinal) || stored.RuntimeZoneId != zoneId ||
                stored.Generation <= 0 || stored.Port is < 1 or > 65535 ||
                stored.ExpiresUnixMilliseconds <= nowMilliseconds)
                return GatewayZoneEpochLookup.Rejected;
            entry = new GhostRuntimeZoneTopologyEntry(new GhostZoneEpoch(zoneId, stored.ZoneManagerId, stored.Generation),
                stored.ZoneName, stored.Ip, stored.Port,
                DateTimeOffset.FromUnixTimeMilliseconds(stored.ExpiresUnixMilliseconds).UtcDateTime);
            return GatewayZoneEpochLookup.Current;
        }
        catch (Exception)
        {
            return GatewayZoneEpochLookup.Rejected;
        }
    }

    private sealed record ZoneEpochDto(
        [property: JsonPropertyName("id")] string ZoneManagerId,
        [property: JsonPropertyName("z")] int RuntimeZoneId,
        [property: JsonPropertyName("g")] long Generation,
        [property: JsonPropertyName("n")] string ZoneName,
        [property: JsonPropertyName("ip")] string Ip,
        [property: JsonPropertyName("p")] int Port,
        [property: JsonPropertyName("e")] long ExpiresUnixMilliseconds);
}

internal sealed class GatewayGhostTopologyCoordinator : IDisposable
{
    private sealed class RouteState(long relayFence, long deliveryFence, ulong generation)
    {
        public long RelayFence { get; } = relayFence;
        public long DeliveryFence { get; } = deliveryFence;
        public ulong Generation { get; } = generation;
        public ulong Sequence { get; set; }
    }

    private readonly record struct RouteKey(int SourceZoneId, int TargetZoneId);
    private readonly RedisGhostTopology _topology;
    private readonly IGatewayZoneEpochStore _epochs;
    private readonly string _gatewayId;
    private readonly TimeSpan _leaseTtl;
    private readonly Dictionary<int, GhostRuntimeZoneTopologyEntry> _localZones = [];
    private readonly Dictionary<int, GhostRuntimeZoneTopologyEntry> _globalTopology = [];
    private readonly Dictionary<int, GhostTopologyLease> _relayLeases = [];
    private readonly Dictionary<int, GhostTopologyLease> _deliveryLeases = [];
    private readonly Dictionary<int, RedisValue> _cursors = [];
    private readonly Dictionary<int, RedisValue> _controlCursors = [];
    private readonly Dictionary<RouteKey, RouteState> _routes = [];
    private readonly HashSet<RouteKey> _requiredSnapshots = [];
    private readonly Dictionary<RouteKey, ulong> _routeGenerations = [];
    private readonly Dictionary<(int ZoneId, int EntityId), EntityGhostUpdatePacket> _latest = [];
    private readonly record struct PendingUpdate(string ZoneManagerId, long ZoneGeneration,
        Seamless.Networking.ZoneCoordinateFrame Frame, EntityGhostUpdatePacket Packet);
    // 受信経路から Redis 往復を外すため、(zone, entity) ごとの最新位置だけを保持する。上限で bounded。
    private readonly Dictionary<(int ZoneId, int EntityId), PendingUpdate> _pendingUpdates = [];
    private int _lastFlushedZoneId;
    // (role, zone) -> lease lookup result (null = no current lease) for the duration of ONE public call
    // (Tick / FlushPendingUpdates / PublishUpdate / PublishRemove). Null outside such a call, so lookups
    // are never carried over: every call starts with an empty memo. Main tick thread only, like the rest of this class.
    private Dictionary<(GhostLeaseRole Role, int ZoneId), LeaseMemoEntry>? _leaseMemo;
    private sealed class LeaseMemoEntry(GhostTopologyLease? lease)
    {
        public GhostTopologyLease? Lease { get; set; } = lease;
        /// <summary>Highest partner fence for which a mismatch already caused a re-read in this call.</summary>
        public long RefreshedFor { get; set; } = long.MinValue;
        public int Rereads { get; set; }
    }
    // Hard stop on re-reads of one (role, zone) inside one call, on top of the fence-progress rule in TryGetLeaseFor.
    internal const int MaxLeaseRereadsPerCall = 4;
    private readonly GhostRelayRouter _router;
    private static readonly TimeSpan SnapshotRequestBackoff = TimeSpan.FromMilliseconds(500);
    internal const int MaxPendingUpdates = 16384;

    internal int PendingUpdateCount => _pendingUpdates.Count;
    internal long DroppedPendingUpdates { get; private set; }

    public GatewayGhostTopologyCoordinator(RedisGhostTopology topology, IGatewayZoneEpochStore epochs,
        string gatewayId, TimeSpan? leaseTtl = null)
    {
        _topology = topology ?? throw new ArgumentNullException(nameof(topology));
        _epochs = epochs ?? throw new ArgumentNullException(nameof(epochs));
        _gatewayId = gatewayId ?? throw new ArgumentNullException(nameof(gatewayId));
        _leaseTtl = leaseTtl ?? TimeSpan.FromSeconds(5);
        _router = new GhostRelayRouter(gatewayId);
    }

    private readonly struct LeaseMemoScope(GatewayGhostTopologyCoordinator? owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner is not null) owner._leaseMemo = null;
        }
    }

    /// <summary>
    /// Starts the per-call lease lookup memo. A call nested inside an active scope (not expected today) shares the
    /// outer memo and does not end it.
    /// </summary>
    private LeaseMemoScope BeginLeaseMemo()
    {
        if (_leaseMemo is not null) return new LeaseMemoScope(null);
        _leaseMemo = [];
        return new LeaseMemoScope(this);
    }

    /// <summary>
    /// <see cref="RedisGhostTopology.TryGetLease"/>, answered from the per-call memo when one is active. For callers
    /// that have no envelope / request to match against and only publish (Lua re-checks lease and fence against real
    /// Redis state at publish time). Exceptions are not memoized. Direct read outside a scope.
    /// </summary>
    private bool TryGetLeaseMemoized(GhostLeaseRole role, int zoneId, out GhostTopologyLease? lease)
    {
        if (_leaseMemo is null) return _topology.TryGetLease(role, zoneId, out lease);
        if (_leaseMemo.TryGetValue((role, zoneId), out LeaseMemoEntry? entry)) { lease = entry.Lease; return lease is not null; }
        bool found = _topology.TryGetLease(role, zoneId, out lease);
        if (!found) lease = null;
        _leaseMemo[(role, zoneId)] = new LeaseMemoEntry(lease);
        return found;
    }

    /// <summary>Always reads Redis (rare paths that build recovery identities from the lease itself) and refreshes the memo.</summary>
    private bool TryGetLeaseFresh(GhostLeaseRole role, int zoneId, out GhostTopologyLease? lease)
    {
        bool found = _topology.TryGetLease(role, zoneId, out lease);
        if (!found) lease = null;
        if (_leaseMemo is not null)
        {
            if (_leaseMemo.TryGetValue((role, zoneId), out LeaseMemoEntry? entry)) entry.Lease = lease;
            else _leaseMemo[(role, zoneId)] = new LeaseMemoEntry(lease);
        }
        return found;
    }

    /// <summary>
    /// Lease lookup for a caller that checks the lease against an envelope / request / recovery identity
    /// (<paramref name="matches"/>; <paramref name="partnerFence"/> is that partner's fence for this role).
    /// The memo answers when the memoized lease matches the partner. If it does not (or there is no lease), the lease
    /// may have changed since it was memoized, so Redis is read once more and the memo updated, like the old
    /// per-envelope read. To keep round trips bounded when many non-matching partners are queued, a re-read happens
    /// only if all of these hold: the partner is not older than the memoized lease (fences only grow, so an older
    /// partner is a stale envelope that a fresh lease would reject too), the partner fence is higher than any
    /// partner fence that already caused a re-read in this call, and fewer than <see cref="MaxLeaseRereadsPerCall"/>
    /// re-reads were made for this (role, zone). So N stale or foreign envelopes cost at most one extra read, and a
    /// takeover seen mid-call costs one read per new fence.
    /// </summary>
    private bool TryGetLeaseFor<TState>(GhostLeaseRole role, int zoneId, long partnerFence, TState state,
        Func<GhostTopologyLease, TState, bool> matches, out GhostTopologyLease? lease)
    {
        if (_leaseMemo is null || !_leaseMemo.TryGetValue((role, zoneId), out LeaseMemoEntry? entry))
            return TryGetLeaseMemoized(role, zoneId, out lease);
        GhostTopologyLease? cached = entry.Lease;
        if (cached is not null && matches(cached, state)) { lease = cached; return true; }
        if ((cached is null || partnerFence >= cached.FencingToken) && partnerFence > entry.RefreshedFor &&
            entry.Rereads < MaxLeaseRereadsPerCall)
        {
            entry.Rereads++;
            entry.RefreshedFor = partnerFence;
            bool found = _topology.TryGetLease(role, zoneId, out lease);
            entry.Lease = found ? lease : null;
            lease = entry.Lease;
            return found;
        }
        lease = cached;
        return cached is not null;
    }

    private static bool RelayMatchesEnvelope(GhostTopologyLease lease, (GhostBusEnvelope Envelope, DateTime NowUtc) state) =>
        lease.GatewayId == state.Envelope.SourceGatewayId && lease.FencingToken == state.Envelope.SourceRelayFence &&
        lease.Zone.ZoneManagerId == state.Envelope.SourceZoneManagerId && lease.Zone.Generation == state.Envelope.SourceZoneGeneration &&
        lease.ExpiresUtc > state.NowUtc;

    private static bool RelayMatchesRecovery(GhostTopologyLease lease, (GhostRecoveryIdentity Recovery, DateTime NowUtc) state) =>
        lease.FencingToken == state.Recovery.SourceRelayFence && lease.Zone.ZoneManagerId == state.Recovery.SourceZoneManagerId &&
        lease.Zone.Generation == state.Recovery.SourceZoneGeneration && lease.ExpiresUtc > state.NowUtc;

    private static bool DeliveryMatchesRequest(GhostTopologyLease lease, (GhostBusEnvelope Request, DateTime NowUtc) state) =>
        lease.FencingToken == state.Request.TargetDeliveryFence && lease.Zone.ZoneManagerId == state.Request.TargetZoneManagerId &&
        lease.Zone.Generation == state.Request.TargetZoneGeneration && lease.ExpiresUtc > state.NowUtc;

    // Any acquire / renew / release of our own lease makes a memoized read of the same (role, zone) stale.
    private void InvalidateLeaseMemo(GhostLeaseRole role, int zoneId) => _leaseMemo?.Remove((role, zoneId));

    public bool RegisterZone(int zoneId, string zoneManagerId, string zoneName, DateTime nowUtc, long? expectedGeneration = null)
    {
        GatewayZoneEpochLookup status = _epochs.Resolve(zoneId, zoneManagerId, zoneName, nowUtc,
            out GhostRuntimeZoneTopologyEntry entry);
        if (status == GatewayZoneEpochLookup.Unavailable)
            ForgetLocalLeases();
        if (status != GatewayZoneEpochLookup.Current)
            return false;
        if (expectedGeneration.HasValue && entry.Zone.Generation != expectedGeneration.Value)
            return false;
        if (_localZones.TryGetValue(zoneId, out GhostRuntimeZoneTopologyEntry? previous) && previous.Zone != entry.Zone)
            RemoveZone(zoneId);
        _localZones[zoneId] = entry;
        _globalTopology[zoneId] = entry;
        bool hadRelay = _relayLeases.ContainsKey(zoneId);
        if (EnsureLease(GhostLeaseRole.Relay, zoneId, nowUtc, out GhostTopologyLease registeredRelay) && !hadRelay)
            PublishRecoverySnapshotsForSource(registeredRelay, nowUtc);
        bool hadDelivery = _deliveryLeases.ContainsKey(zoneId);
        if (EnsureLease(GhostLeaseRole.Delivery, zoneId, nowUtc, out _) && !hadDelivery)
        {
            RequireSnapshotsForTarget(zoneId, nowUtc);
            if (!TryHasGameplayHistory(zoneId, out bool hasHistory))
            {
                RemoveZone(zoneId);
                return false;
            }
            if (hasHistory) RequestSnapshotsForTarget(zoneId, nowUtc);
        }
        foreach (int targetZoneId in _deliveryLeases.Keys.Where(x => x != zoneId))
        {
            if (IsRouteAllowed(zoneId, targetZoneId, nowUtc))
                _requiredSnapshots.Add(new RouteKey(zoneId, targetZoneId));
        }
        return true;
    }

    public bool ReplaceGlobalTopology(IEnumerable<GhostRuntimeZoneTopologyEntry> entries, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (nowUtc.Kind != DateTimeKind.Utc) return false;
        GhostRuntimeZoneTopologyEntry[] snapshot = entries.ToArray();
        if (snapshot.Any(entry => entry.Zone.ZoneId is < 1 or > 255 || entry.Zone.Generation <= 0 ||
                !GhostEnvelopeValidator.Canonical(entry.Zone.ZoneManagerId, 128) ||
                !GhostEnvelopeValidator.Canonical(entry.ZoneName, 128) || entry.Port is < 1 or > 65535 ||
                entry.ExpiresUtc.Kind != DateTimeKind.Utc || entry.ExpiresUtc <= nowUtc) ||
            snapshot.Select(entry => entry.Zone.ZoneId).Distinct().Count() != snapshot.Length ||
            snapshot.Select(entry => entry.Zone.ZoneManagerId).Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
            return false;

        _globalTopology.Clear();
        foreach (GhostRuntimeZoneTopologyEntry entry in snapshot) _globalTopology.Add(entry.Zone.ZoneId, entry);
        foreach ((int zoneId, GhostRuntimeZoneTopologyEntry local) in _localZones.ToArray())
        {
            if (!_globalTopology.TryGetValue(zoneId, out GhostRuntimeZoneTopologyEntry? current) || current.Zone != local.Zone ||
                !string.Equals(current.ZoneName, local.ZoneName, StringComparison.Ordinal))
                RemoveZone(zoneId);
        }
        return true;
    }

    public IReadOnlyList<int> GetAdjacentZoneIds(int sourceZoneId, DateTime nowUtc)
    {
        if (!_localZones.TryGetValue(sourceZoneId, out GhostRuntimeZoneTopologyEntry? source) || source.ExpiresUtc <= nowUtc)
            return [];
        return _globalTopology.Values.Where(target => target.ExpiresUtc > nowUtc && target.Zone.ZoneId != sourceZoneId &&
                ZoneAdjacency.IsAdjacentOrUnspecified(source.ZoneName, target.ZoneName))
            .Select(target => target.Zone.ZoneId).OrderBy(id => id).ToArray();
    }

    /// <summary>Every unexpired entry of the last accepted ZoneManager runtime topology, ordered by runtime zone id.</summary>
    internal IReadOnlyList<GhostRuntimeZoneTopologyEntry> SnapshotGlobal(DateTime nowUtc)
    {
        if (nowUtc.Kind != DateTimeKind.Utc) return [];
        return _globalTopology.Values.Where(entry => entry.ExpiresUtc > nowUtc).OrderBy(entry => entry.Zone.ZoneId).ToArray();
    }

    internal bool TryResolveGlobal(string zoneManagerId, string zoneName, DateTime nowUtc,
        out GhostRuntimeZoneTopologyEntry entry)
    {
        entry = null!;
        if (!GhostEnvelopeValidator.Canonical(zoneManagerId, 128) ||
            !GhostEnvelopeValidator.Canonical(zoneName, 128) || nowUtc.Kind != DateTimeKind.Utc)
            return false;
        GhostRuntimeZoneTopologyEntry? match = null;
        foreach (GhostRuntimeZoneTopologyEntry candidate in _globalTopology.Values)
        {
            if (candidate.ExpiresUtc <= nowUtc || candidate.Zone.ZoneManagerId != zoneManagerId ||
                candidate.ZoneName != zoneName) continue;
            if (match is not null) return false;
            match = candidate;
        }
        if (match is null) return false;
        entry = match;
        return true;
    }

    public bool IsCurrentLocalTarget(GhostBusEnvelope envelope, DateTime nowUtc) =>
        _localZones.TryGetValue(envelope.TargetZoneId, out GhostRuntimeZoneTopologyEntry? local) &&
        local.ExpiresUtc > nowUtc && local.Zone.ZoneManagerId == envelope.TargetZoneManagerId &&
        local.Zone.Generation == envelope.TargetZoneGeneration;

    public void RemoveZone(int zoneId)
    {
        if (_relayLeases.Remove(zoneId, out GhostTopologyLease? relay)) SafeRelease(relay);
        if (_deliveryLeases.Remove(zoneId, out GhostTopologyLease? delivery)) SafeRelease(delivery);
        InvalidateLeaseMemo(GhostLeaseRole.Relay, zoneId);
        InvalidateLeaseMemo(GhostLeaseRole.Delivery, zoneId);
        _localZones.Remove(zoneId);
        _cursors.Remove(zoneId);
        _controlCursors.Remove(zoneId);
        foreach (RouteKey key in _routes.Keys.Where(x => x.SourceZoneId == zoneId || x.TargetZoneId == zoneId).ToArray())
            _routes.Remove(key);
        _requiredSnapshots.RemoveWhere(x => x.SourceZoneId == zoneId || x.TargetZoneId == zoneId);
        _router.ForgetZone(zoneId);
        foreach (var key in _latest.Keys.Where(x => x.ZoneId == zoneId).ToArray())
            _latest.Remove(key);
        foreach (var key in _pendingUpdates.Keys.Where(x => x.ZoneId == zoneId).ToArray())
            _pendingUpdates.Remove(key);
    }

    // 既存の topology 単体テストと旧 caller は zero origin を明示的に選ぶ。実行中 Gateway は下の overload を
    // 通らず、認証済み ZoneConnection の frame を必ず渡す。
    public bool PublishUpdate(EntityGhostUpdatePacket packet, int sourceZoneId, string sourceZoneManagerId,
        IEnumerable<int> targetZoneIds, DateTime nowUtc) =>
        PublishUpdate(packet, sourceZoneId, sourceZoneManagerId, new Seamless.Networking.ZoneCoordinateFrame(0d, 0d, 0d),
            targetZoneIds, nowUtc);

    public bool PublishUpdate(EntityGhostUpdatePacket packet, int sourceZoneId, string sourceZoneManagerId,
        Seamless.Networking.ZoneCoordinateFrame sourceFrame,
        IEnumerable<int> targetZoneIds, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(packet);
        using LeaseMemoScope memo = BeginLeaseMemo();
        if (!HasFiniteGhostState(packet) ||
            !RefreshRegisteredLocal(sourceZoneId, sourceZoneManagerId, nowUtc) || !EnsureLease(GhostLeaseRole.Relay, sourceZoneId, nowUtc, out GhostTopologyLease relay))
            return false;

        EntityGhostUpdatePacket canonical = Canonicalize(packet, sourceFrame, relay);
        _latest[(sourceZoneId, canonical.EntityId)] = canonical;
        return PublishUpdatesToTargets(relay, targetZoneIds, nowUtc, [canonical]);
    }

    /// <summary>
    /// 受信経路用。Redis 往復をせず、登録済み local zone の現在 epoch に紐づけて最新位置だけを保留する。
    /// 実際の lease/fencing 検証と発行は <see cref="FlushPendingUpdates"/> が行う。
    /// </summary>
    public bool QueueUpdate(EntityGhostUpdatePacket packet, int sourceZoneId, string sourceZoneManagerId,
        Seamless.Networking.ZoneCoordinateFrame sourceFrame)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (!HasFiniteGhostState(packet) || !_localZones.TryGetValue(sourceZoneId, out GhostRuntimeZoneTopologyEntry? local) ||
            !string.Equals(local.Zone.ZoneManagerId, sourceZoneManagerId, StringComparison.Ordinal))
            return false;
        var key = (sourceZoneId, packet.EntityId);
        if (!_pendingUpdates.ContainsKey(key) && _pendingUpdates.Count >= MaxPendingUpdates)
        {
            DroppedPendingUpdates++;
            return false;
        }
        _pendingUpdates[key] = new PendingUpdate(sourceZoneManagerId, local.Zone.Generation, sourceFrame, Copy(packet));
        return true;
    }

    /// <summary>
    /// 保留中の最新位置を source zone 単位で発行する。zone ごとに epoch/relay lease を一度だけ確認し、
    /// 予算を超えたら残りの zone は次回へ回す（最初の zone は必ず処理する）。発行した update 数を返す。
    /// </summary>
    public int FlushPendingUpdates(DateTime nowUtc, TimeSpan budget)
    {
        if (_pendingUpdates.Count == 0) return 0;
        using LeaseMemoScope memo = BeginLeaseMemo();
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int[] zones = _pendingUpdates.Keys.Select(x => x.ZoneId).Distinct().OrderBy(x => x).ToArray();
        int first = Array.FindIndex(zones, x => x > _lastFlushedZoneId);
        if (first < 0) first = 0;
        int published = 0;
        for (int i = 0; i < zones.Length; i++)
        {
            if (i > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(started) >= budget) break;
            int zoneId = zones[(first + i) % zones.Length];
            KeyValuePair<(int ZoneId, int EntityId), PendingUpdate>[] entries = _pendingUpdates
                .Where(x => x.Key.ZoneId == zoneId).OrderBy(x => x.Key.EntityId).ToArray();
            foreach (var entry in entries) _pendingUpdates.Remove(entry.Key);
            _lastFlushedZoneId = zoneId;
            int done = 0;
            try { published += FlushZone(zoneId, entries, nowUtc, started, budget, ref done); }
            catch (Exception) { /* 未処理分は下で戻す。lease 状態は EnsureLease/Tick が回復させる。 */ }
            // 予算切れ・例外で未処理の分は保留へ戻す。flush 中に同じ key が積まれることはないが、新しい値を優先する。
            for (int j = done; j < entries.Length; j++) _pendingUpdates.TryAdd(entries[j].Key, entries[j].Value);
            if (done < entries.Length) break;
        }
        return published;
    }

    private const int FlushChunkSize = 32;

    private int FlushZone(int zoneId, KeyValuePair<(int ZoneId, int EntityId), PendingUpdate>[] entries, DateTime nowUtc,
        long started, TimeSpan budget, ref int done)
    {
        if (entries.Length == 0) return 0;
        if (!RefreshRegisteredLocal(zoneId, entries[0].Value.ZoneManagerId, nowUtc) ||
            !EnsureLease(GhostLeaseRole.Relay, zoneId, nowUtc, out GhostTopologyLease relay))
        { done = entries.Length; return 0; }
        IReadOnlyList<int> targets = GetAdjacentZoneIds(zoneId, nowUtc);
        int published = 0;
        while (done < entries.Length)
        {
            // 最初の chunk は必ず進める。以降は予算を超えたら残りを次回へ回す。
            if (done > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(started) >= budget) break;
            int end = Math.Min(done + FlushChunkSize, entries.Length);
            var canonicals = new List<EntityGhostUpdatePacket>(end - done);
            for (int i = done; i < end; i++)
            {
                PendingUpdate entry = entries[i].Value;
                // 保留中に zone の世代が替わった update は新しい世代として発行しない。
                if (!string.Equals(entry.ZoneManagerId, relay.Zone.ZoneManagerId, StringComparison.Ordinal) ||
                    entry.ZoneGeneration != relay.Zone.Generation)
                    continue;
                EntityGhostUpdatePacket canonical = Canonicalize(entry.Packet, entry.Frame, relay);
                _latest[(zoneId, canonical.EntityId)] = canonical;
                canonicals.Add(canonical);
            }
            done = end;
            if (canonicals.Count > 0 && PublishUpdatesToTargets(relay, targets, nowUtc, canonicals))
                published += canonicals.Count;
        }
        return published;
    }

    private static EntityGhostUpdatePacket Canonicalize(EntityGhostUpdatePacket packet,
        Seamless.Networking.ZoneCoordinateFrame sourceFrame, GhostTopologyLease relay)
    {
        EntityGhostUpdatePacket canonical = Copy(packet);
        canonical.CoordinateProtocolVersion = Seamless.Networking.ZoneCoordinateFrame.CurrentProtocolVersion;
        canonical.OriginX = sourceFrame.OriginX;
        canonical.OriginY = sourceFrame.OriginY;
        canonical.OriginZ = sourceFrame.OriginZ;
        canonical.SourceZoneId = relay.Zone.ZoneId;
        canonical.SourceZoneManagerId = relay.Zone.ZoneManagerId;
        canonical.SourceZoneGeneration = relay.Zone.Generation;
        return canonical;
    }

    public bool PublishRemove(EntityGhostRemovePacket packet, int sourceZoneId, string sourceZoneManagerId,
        IEnumerable<int> targetZoneIds, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(packet);
        using LeaseMemoScope memo = BeginLeaseMemo();
        // remove より前に受信した保留 update が remove の後に発行され、ghost を復活させないようにする。
        _pendingUpdates.Remove((sourceZoneId, packet.EntityId));
        if (!RefreshRegisteredLocal(sourceZoneId, sourceZoneManagerId, nowUtc) || !EnsureLease(GhostLeaseRole.Relay, sourceZoneId, nowUtc, out GhostTopologyLease relay))
            return false;

        _latest.Remove((sourceZoneId, packet.EntityId));
        var canonical = new EntityGhostRemovePacket
        {
            SourceZoneId = relay.Zone.ZoneId,
            SourceZoneManagerId = relay.Zone.ZoneManagerId,
            SourceZoneGeneration = relay.Zone.Generation,
            EntityId = packet.EntityId,
        };
        bool published = false;
        foreach (int targetZoneId in targetZoneIds.Distinct())
        {
            if (targetZoneId == sourceZoneId || !TryGetGlobalEpoch(targetZoneId, nowUtc, out GhostZoneEpoch? targetEpoch) ||
                !TryGetLeaseMemoized(GhostLeaseRole.Delivery, targetZoneId, out GhostTopologyLease? delivery) || delivery is null)
                continue;
            if (delivery.Zone != targetEpoch || !IsRouteAllowed(sourceZoneId, targetZoneId, nowUtc)) continue;
            var key = new RouteKey(sourceZoneId, targetZoneId);
            ulong generation = NextRouteGeneration(key, relay.FencingToken);
            var route = new RouteState(relay.FencingToken, delivery.FencingToken, generation);
            _routes[key] = route;
            if (PublishSnapshot(relay, delivery, route, nowUtc, canonical)) published = true;
            else _routes.Remove(key);
        }
        return published;
    }

    public void Tick(DateTime nowUtc, Func<int, IReadOnlyList<GhostBusEnvelope>, bool> delivery,
        Func<GhostBusEnvelope, bool>? control = null)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        using LeaseMemoScope memo = BeginLeaseMemo();
        try { TickCore(nowUtc, delivery, control); }
        catch (Exception)
        {
            ForgetLocalLeases();
        }
    }

    private void ForgetLocalLeases()
    {
        // A Redis failure invalidates cached authority. Keep registrations for the next authoritative lookup.
        _relayLeases.Clear();
        _deliveryLeases.Clear();
        _leaseMemo?.Clear();
    }

    private void TickCore(DateTime nowUtc, Func<int, IReadOnlyList<GhostBusEnvelope>, bool> delivery,
        Func<GhostBusEnvelope, bool>? control)
    {
        var acquiredRelays = new List<GhostTopologyLease>();
        var acquiredDeliveries = new List<int>();
        foreach ((int zoneId, GhostRuntimeZoneTopologyEntry local) in _localZones.ToArray())
        {
            GatewayZoneEpochLookup status = RefreshLocalZone(local, nowUtc);
            if (status == GatewayZoneEpochLookup.Unavailable)
                return;
            if (status == GatewayZoneEpochLookup.Rejected)
                continue;
            _relayLeases.TryGetValue(zoneId, out GhostTopologyLease? previousRelay);
            if (EnsureLease(GhostLeaseRole.Relay, zoneId, nowUtc, out GhostTopologyLease currentRelay) &&
                (previousRelay is null || previousRelay.FencingToken != currentRelay.FencingToken || previousRelay.Zone != currentRelay.Zone))
                acquiredRelays.Add(currentRelay);
            _deliveryLeases.TryGetValue(zoneId, out GhostTopologyLease? previousDelivery);
            if (EnsureLease(GhostLeaseRole.Delivery, zoneId, nowUtc, out GhostTopologyLease currentDelivery) &&
                (previousDelivery is null || previousDelivery.FencingToken != currentDelivery.FencingToken || previousDelivery.Zone != currentDelivery.Zone))
            {
                acquiredDeliveries.Add(zoneId);
                RequireSnapshotsForTarget(zoneId, nowUtc);
            }
        }

        foreach (GhostTopologyLease relay in acquiredRelays)
            PublishRecoverySnapshotsForSource(relay, nowUtc);
        ProcessSnapshotRequests(nowUtc, control);
        foreach (int targetZoneId in acquiredDeliveries)
        {
            if (!TryHasGameplayHistory(targetZoneId, out bool hasHistory))
            {
                if (_deliveryLeases.Remove(targetZoneId, out GhostTopologyLease? failedLease)) SafeRelease(failedLease);
                continue;
            }
            if (hasHistory) RequestSnapshotsForTarget(targetZoneId, nowUtc);
        }

        foreach ((int targetZoneId, GhostTopologyLease deliveryLease) in _deliveryLeases.ToArray())
        {
            RedisValue cursor = _cursors.GetValueOrDefault(targetZoneId, "0-0");
            foreach (StreamEntry entry in _topology.Read(targetZoneId, cursor, 128))
            {
                GhostBusEnvelope? envelope = RedisGhostTopology.Parse(entry);
                if (envelope is null || !IsCurrentLocalTarget(envelope, nowUtc) ||
                    !TryGetGlobalEpoch(envelope.SourceZoneId, nowUtc, out GhostZoneEpoch? sourceEpoch) ||
                    sourceEpoch is null ||
                    sourceEpoch.ZoneManagerId != envelope.SourceZoneManagerId || sourceEpoch.Generation != envelope.SourceZoneGeneration ||
                    !TryGetLeaseFor(GhostLeaseRole.Relay, envelope.SourceZoneId, envelope.SourceRelayFence, (envelope, nowUtc), RelayMatchesEnvelope, out GhostTopologyLease? sourceLease) || sourceLease is null ||
                    !IsRouteAllowed(envelope.SourceZoneId, targetZoneId, nowUtc))
                {
                    cursor = entry.Id;
                    continue;
                }
                var routeKey = new RouteKey(envelope.SourceZoneId, targetZoneId);
                if (_requiredSnapshots.Contains(routeKey) && envelope.Kind != GhostEnvelopeKind.SnapshotBegin &&
                    !_router.IsSnapshotPending(envelope.SourceZoneId, targetZoneId))
                {
                    TryRequestSnapshot(envelope, sourceLease, deliveryLease, nowUtc);
                    cursor = entry.Id;
                    continue;
                }
                GhostRouteResult result = _router.Route(envelope, sourceLease, deliveryLease, nowUtc,
                    items => delivery(targetZoneId, items));
                if (result == GhostRouteResult.Retry)
                    break;
                if (result == GhostRouteResult.Desynchronized)
                    TryRequestSnapshot(envelope, sourceLease, deliveryLease, nowUtc);
                else if (result == GhostRouteResult.Applied && envelope.Kind == GhostEnvelopeKind.SnapshotEnd)
                    _requiredSnapshots.Remove(routeKey);
                cursor = entry.Id;
            }
            _cursors[targetZoneId] = cursor;
        }

        foreach (GhostRecoveryIdentity recovery in _router.GetRecoveryRequests(nowUtc))
        {
            if (TryGetLeaseFor(GhostLeaseRole.Relay, recovery.SourceZoneId, recovery.SourceRelayFence, (recovery, nowUtc), RelayMatchesRecovery, out GhostTopologyLease? source) && source is not null &&
                _deliveryLeases.TryGetValue(recovery.TargetZoneId, out GhostTopologyLease? target) &&
                IsRouteAllowed(recovery.SourceZoneId, recovery.TargetZoneId, nowUtc))
                TryRequestSnapshot(recovery, source, target, nowUtc);
        }
    }

    private void ProcessSnapshotRequests(DateTime nowUtc, Func<GhostBusEnvelope, bool>? control)
    {
        foreach ((int sourceZoneId, GhostTopologyLease relay) in _relayLeases.ToArray())
        {
            RedisValue cursor = _controlCursors.GetValueOrDefault(sourceZoneId, "0-0");
            foreach (StreamEntry entry in _topology.ReadControl(sourceZoneId, cursor, 128))
            {
                GhostBusEnvelope? request = RedisGhostTopology.Parse(entry);
                if (request is null || request.Kind != GhostEnvelopeKind.SnapshotRequest ||
                    request.SourceZoneId != sourceZoneId || request.SourceGatewayId != _gatewayId ||
                    request.SourceZoneManagerId != relay.Zone.ZoneManagerId || request.SourceZoneGeneration != relay.Zone.Generation ||
                    request.SourceRelayFence != relay.FencingToken ||
                    !TryGetGlobalEpoch(request.TargetZoneId, nowUtc, out GhostZoneEpoch? targetEpoch) ||
                    !TryGetLeaseFor(GhostLeaseRole.Delivery, request.TargetZoneId, request.TargetDeliveryFence, (request, nowUtc), DeliveryMatchesRequest, out GhostTopologyLease? delivery) || delivery is null ||
                    delivery.Zone != targetEpoch ||
                    delivery.Zone.ZoneManagerId != request.TargetZoneManagerId || delivery.Zone.Generation != request.TargetZoneGeneration ||
                    delivery.FencingToken != request.TargetDeliveryFence ||
                    !IsRouteAllowed(sourceZoneId, request.TargetZoneId, nowUtc))
                {
                    cursor = entry.Id;
                    continue;
                }

                if (control is not null && !control(request)) break;
                var key = new RouteKey(sourceZoneId, request.TargetZoneId);
                if (!_routeGenerations.TryGetValue(key, out ulong knownGeneration) ||
                    GhostRelayRouter.Newer(request.StreamGeneration, knownGeneration))
                    _routeGenerations[key] = request.StreamGeneration;
                var route = new RouteState(relay.FencingToken, delivery.FencingToken, NextRouteGeneration(key, relay.FencingToken));
                _routes[key] = route;
                if (!PublishSnapshot(relay, delivery, route, nowUtc, null))
                {
                    _routes.Remove(key);
                    break;
                }
                cursor = entry.Id;
            }
            _controlCursors[sourceZoneId] = cursor;
        }
    }

    private void RequestSnapshotsForTarget(int targetZoneId, DateTime nowUtc)
    {
        if (!_deliveryLeases.TryGetValue(targetZoneId, out GhostTopologyLease? delivery)) return;
        foreach (GhostTopologyLease source in _globalTopology.Keys.Where(x => x != targetZoneId)
                     .Select(x => TryGetLeaseFresh(GhostLeaseRole.Relay, x, out GhostTopologyLease? lease) ? lease : null)
                     .Where(x => x is not null).Cast<GhostTopologyLease>())
        {
            if (!IsRouteAllowed(source.Zone.ZoneId, targetZoneId, nowUtc))
                continue;
            var key = new RouteKey(source.Zone.ZoneId, targetZoneId);
            ulong generation = _routeGenerations.GetValueOrDefault(key, checked((ulong)source.FencingToken));
            TryRequestSnapshot(new GhostRecoveryIdentity(source.Zone.ZoneId, source.Zone.ZoneManagerId, source.Zone.Generation,
                source.FencingToken, delivery.Zone.ZoneId, delivery.Zone.ZoneManagerId, delivery.Zone.Generation,
                delivery.FencingToken, generation), source, delivery, nowUtc);
        }
    }

    private void PublishRecoverySnapshotsForSource(GhostTopologyLease relay, DateTime nowUtc)
    {
        IReadOnlyList<int> targetZoneIds;
        try { targetZoneIds = _topology.GetKnownTargets(relay.Zone.ZoneId); }
        catch (Exception) { return; }
        foreach (int targetZoneId in targetZoneIds.Where(x => x != relay.Zone.ZoneId))
        {
            try
            {
                if (!TryGetLeaseFresh(GhostLeaseRole.Delivery, targetZoneId, out GhostTopologyLease? delivery) || delivery is null)
                    continue;
                if (!IsRouteAllowed(relay.Zone.ZoneId, targetZoneId, nowUtc))
                    continue;
                var key = new RouteKey(relay.Zone.ZoneId, targetZoneId);
                var route = new RouteState(relay.FencingToken, delivery.FencingToken, NextRouteGeneration(key, relay.FencingToken));
                _routes[key] = route;
                if (!PublishSnapshot(relay, delivery, route, nowUtc, null)) _routes.Remove(key);
            }
            catch (Exception) { return; }
        }
    }

    private void RequireSnapshotsForTarget(int targetZoneId, DateTime nowUtc)
    {
        foreach (int sourceZoneId in _globalTopology.Keys.Where(x => x != targetZoneId))
        {
            if (IsRouteAllowed(sourceZoneId, targetZoneId, nowUtc))
                _requiredSnapshots.Add(new RouteKey(sourceZoneId, targetZoneId));
        }
    }

    private bool TryHasGameplayHistory(int targetZoneId, out bool hasHistory)
    {
        try { hasHistory = _topology.HasGameplayHistory(targetZoneId); return true; }
        catch (Exception) { hasHistory = false; return false; }
    }

    private bool TryRequestSnapshot(GhostBusEnvelope envelope, GhostTopologyLease source,
        GhostTopologyLease delivery, DateTime nowUtc) => TryRequestSnapshot(
        new GhostRecoveryIdentity(envelope.SourceZoneId, envelope.SourceZoneManagerId, envelope.SourceZoneGeneration,
            envelope.SourceRelayFence, envelope.TargetZoneId, envelope.TargetZoneManagerId,
            envelope.TargetZoneGeneration, envelope.TargetDeliveryFence, envelope.StreamGeneration),
        source, delivery, nowUtc);

    private bool TryRequestSnapshot(GhostRecoveryIdentity identity, GhostTopologyLease source,
        GhostTopologyLease delivery, DateTime nowUtc)
    {
        if (source.Zone.ZoneId != identity.SourceZoneId || source.Zone.ZoneManagerId != identity.SourceZoneManagerId ||
            source.Zone.Generation != identity.SourceZoneGeneration || source.FencingToken != identity.SourceRelayFence ||
            delivery.Zone.ZoneId != identity.TargetZoneId || delivery.Zone.ZoneManagerId != identity.TargetZoneManagerId ||
            delivery.Zone.Generation != identity.TargetZoneGeneration || delivery.FencingToken != identity.TargetDeliveryFence)
            return false;
        if (!IsRouteAllowed(identity.SourceZoneId, identity.TargetZoneId, nowUtc))
            return false;
        try
        {
            return _topology.TryPublishSnapshotRequest(new GhostBusEnvelope(Guid.NewGuid().ToString("N"),
                GhostEnvelopeKind.SnapshotRequest, source.GatewayId, source.Zone.ZoneId, source.Zone.ZoneManagerId,
                source.Zone.Generation, source.FencingToken, delivery.Zone.ZoneId, delivery.Zone.ZoneManagerId,
                delivery.Zone.Generation, delivery.FencingToken, identity.StreamGeneration, 1, [], nowUtc,
                nowUtc.AddMinutes(1)), delivery, SnapshotRequestBackoff);
        }
        catch (Exception) { return false; }
    }

    private bool PublishUpdatesToTargets(GhostTopologyLease relay, IEnumerable<int> targets, DateTime nowUtc,
        IReadOnlyList<EntityGhostUpdatePacket> packets)
    {
        bool published = false;
        foreach (int targetZoneId in targets.Distinct())
        {
            if (targetZoneId == relay.Zone.ZoneId || !TryGetGlobalEpoch(targetZoneId, nowUtc, out GhostZoneEpoch? targetEpoch) ||
                !TryGetLeaseMemoized(GhostLeaseRole.Delivery, targetZoneId, out GhostTopologyLease? delivery) || delivery is null)
                continue;
            if (delivery.Zone != targetEpoch || !IsRouteAllowed(relay.Zone.ZoneId, targetZoneId, nowUtc)) continue;
            RouteState route = EnsureRoute(relay, delivery, nowUtc, out bool newRoute, out bool snapshotPublished);
            if (newRoute && !snapshotPublished)
                continue;
            // 新しい route の snapshot は _latest を含むため、同じ update を重ねて送らない。
            if (newRoute)
            { published = true; continue; }
            var envelopes = new GhostBusEnvelope[packets.Count];
            for (int i = 0; i < packets.Count; i++)
            {
                ulong sequence = NextSequence(route);
                envelopes[i] = CreateEnvelope(relay, delivery, route.Generation, sequence, GhostEnvelopeKind.Update,
                    SerializeUpdate(packets[i], route.Generation, sequence), nowUtc);
            }
            // 失敗した sequence は受信側で gap になり、snapshot 再同期で回復する（従来の単発発行と同じ）。
            if (TryPublishBatch(envelopes))
                published = true;
        }
        return published;
    }

    private bool TryPublishBatch(IReadOnlyList<GhostBusEnvelope> envelopes)
    {
        try { return _topology.PublishBatch(envelopes).Any(x => x); }
        catch (Exception) { return false; }
    }

    private GhostBusEnvelope CreateEnvelope(GhostTopologyLease relay, GhostTopologyLease delivery, ulong generation,
        ulong sequence, GhostEnvelopeKind kind, byte[] payload, DateTime nowUtc) =>
        new(Guid.NewGuid().ToString("N"), kind, _gatewayId,
            relay.Zone.ZoneId, relay.Zone.ZoneManagerId, relay.Zone.Generation, relay.FencingToken,
            delivery.Zone.ZoneId, delivery.Zone.ZoneManagerId, delivery.Zone.Generation, delivery.FencingToken,
            generation, sequence, payload, nowUtc, nowUtc.AddMinutes(1));

    private RouteState EnsureRoute(GhostTopologyLease relay, GhostTopologyLease delivery, DateTime nowUtc,
        out bool newRoute, out bool snapshotPublished)
    {
        var key = new RouteKey(relay.Zone.ZoneId, delivery.Zone.ZoneId);
        if (_routes.TryGetValue(key, out RouteState? route) && route.RelayFence == relay.FencingToken &&
            route.DeliveryFence == delivery.FencingToken)
        { newRoute = false; snapshotPublished = false; return route; }

        ulong generation = NextRouteGeneration(key, relay.FencingToken);
        route = new RouteState(relay.FencingToken, delivery.FencingToken, generation);
        _routes[key] = route;
        newRoute = true;
        snapshotPublished = PublishSnapshot(relay, delivery, route, nowUtc, null);
        if (!snapshotPublished) _routes.Remove(key);
        return route;
    }

    // 1 回の pipeline に載せる envelope 数の上限。通常の snapshot（Begin + entity 数 + End）は 1 回で済む。
    // 上限は、1 回の同期待ちの長さと Lua/XADD の連続実行時間を抑えるためで、これを超える分は次の pipeline に分ける。
    internal const int SnapshotBatchSize = 256;

    private bool PublishSnapshot(GhostTopologyLease relay, GhostTopologyLease delivery, RouteState route, DateTime nowUtc,
        EntityGhostRemovePacket? removal)
    {
        if (!IsRouteAllowed(relay.Zone.ZoneId, delivery.Zone.ZoneId, nowUtc))
            return false;
        // 連番は Begin -> Update(EntityId 順) -> Remove -> End の順に割り当て、発行順もこの順のまま。
        var envelopes = new List<GhostBusEnvelope>
        {
            CreateEnvelope(relay, delivery, route.Generation, NextSequence(route), GhostEnvelopeKind.SnapshotBegin, [], nowUtc),
        };
        foreach (EntityGhostUpdatePacket packet in _latest.Where(x => x.Key.ZoneId == relay.Zone.ZoneId)
                     .OrderBy(x => x.Key.EntityId).Select(x => x.Value))
        {
            ulong sequence = NextSequence(route);
            envelopes.Add(CreateEnvelope(relay, delivery, route.Generation, sequence, GhostEnvelopeKind.Update,
                SerializeUpdate(packet, route.Generation, sequence), nowUtc));
        }
        if (removal is not null)
        {
            ulong sequence = NextSequence(route);
            envelopes.Add(CreateEnvelope(relay, delivery, route.Generation, sequence, GhostEnvelopeKind.Remove,
                SerializeRemove(removal, route.Generation, sequence), nowUtc));
        }
        envelopes.Add(CreateEnvelope(relay, delivery, route.Generation, NextSequence(route), GhostEnvelopeKind.SnapshotEnd, [], nowUtc));
        return TryPublishAll(envelopes);
    }

    /// <summary>
    /// 同じ route の envelope を順序どおり <see cref="SnapshotBatchSize"/> 件ずつ pipeline で発行する。
    /// 受理されない envelope・例外があった chunk の後続 chunk は送らず false（残りを止めるのは chunk 単位）。
    /// 同じ chunk の中では拒否された envelope の後ろも pipeline で既に送られており、受理されうる。受信側は欠番や
    /// Begin のない列を Desynchronized として検出し、snapshot 再同期で回復する（呼び出し元は false のとき route を捨てる）。
    /// </summary>
    private bool TryPublishAll(IReadOnlyList<GhostBusEnvelope> envelopes)
    {
        try
        {
            for (int start = 0; start < envelopes.Count; start += SnapshotBatchSize)
            {
                int count = Math.Min(SnapshotBatchSize, envelopes.Count - start);
                bool[] accepted = _topology.PublishBatch(start == 0 && count == envelopes.Count
                    ? envelopes
                    : envelopes.Skip(start).Take(count).ToArray());
                if (accepted.Length != count || accepted.Any(x => !x)) return false;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private GatewayZoneEpochLookup RefreshLocalZone(GhostRuntimeZoneTopologyEntry registered, DateTime nowUtc)
    {
        int zoneId = registered.Zone.ZoneId;
        GatewayZoneEpochLookup status = _epochs.Resolve(zoneId, registered.Zone.ZoneManagerId, registered.ZoneName,
            nowUtc, out GhostRuntimeZoneTopologyEntry current);
        if (status == GatewayZoneEpochLookup.Unavailable)
        {
            ForgetLocalLeases();
            return status;
        }
        if (status == GatewayZoneEpochLookup.Rejected || registered.Zone != current.Zone)
        {
            RemoveZone(zoneId);
            return GatewayZoneEpochLookup.Rejected;
        }
        _localZones[zoneId] = current;
        _globalTopology[zoneId] = current;
        return GatewayZoneEpochLookup.Current;
    }

    private bool RefreshRegisteredLocal(int zoneId, string managerId, DateTime nowUtc) =>
        _localZones.TryGetValue(zoneId, out GhostRuntimeZoneTopologyEntry? local) &&
        local.Zone.ZoneManagerId == managerId &&
        RefreshLocalZone(local, nowUtc) == GatewayZoneEpochLookup.Current;

    private bool TryGetGlobalEpoch(int zoneId, DateTime nowUtc, out GhostZoneEpoch? epoch)
    {
        if (_globalTopology.TryGetValue(zoneId, out GhostRuntimeZoneTopologyEntry? entry) && entry.ExpiresUtc > nowUtc)
        { epoch = entry.Zone; return true; }
        epoch = null; return false;
    }

    /// <summary>
    /// Redis の再接続・lease 回復経路も含め、通常の発行経路と同じ隣接制約を適用します。
    /// </summary>
    private bool IsRouteAllowed(int sourceZoneId, int targetZoneId, DateTime nowUtc)
    {
        return sourceZoneId != targetZoneId &&
               _globalTopology.TryGetValue(sourceZoneId, out GhostRuntimeZoneTopologyEntry? source) &&
               _globalTopology.TryGetValue(targetZoneId, out GhostRuntimeZoneTopologyEntry? target) &&
               source.ExpiresUtc > nowUtc && target.ExpiresUtc > nowUtc &&
               ZoneAdjacency.IsAdjacentOrUnspecified(source.ZoneName, target.ZoneName);
    }

    private bool EnsureLease(GhostLeaseRole role, int zoneId, DateTime nowUtc, out GhostTopologyLease lease)
    {
        Dictionary<int, GhostTopologyLease> leases = role == GhostLeaseRole.Relay ? _relayLeases : _deliveryLeases;
        if (!_localZones.TryGetValue(zoneId, out GhostRuntimeZoneTopologyEntry? local)) { lease = null!; return false; }
        GhostZoneEpoch zone = local.Zone;
        try
        {
            if (leases.TryGetValue(zoneId, out GhostTopologyLease? current) && current.Zone == zone)
            {
                if (current.ExpiresUtc - nowUtc > TimeSpan.FromTicks(_leaseTtl.Ticks / 2))
                { lease = current; return true; }
                GhostTopologyLease? renewed = _topology.TryRenew(current, _leaseTtl);
                InvalidateLeaseMemo(role, zoneId);
                if (renewed is not null) { leases[zoneId] = renewed; lease = renewed; return true; }
                leases.Remove(zoneId);
            }
            GhostTopologyLease? acquired = _topology.TryAcquire(role, zone, _gatewayId, _leaseTtl);
            InvalidateLeaseMemo(role, zoneId);
            if (acquired is null) { lease = null!; return false; }
            leases[zoneId] = acquired;
            lease = acquired;
            if (role == GhostLeaseRole.Delivery) _cursors[zoneId] = "0-0";
            else _controlCursors[zoneId] = "0-0";
            return true;
        }
        catch (Exception)
        {
            leases.Remove(zoneId);
            InvalidateLeaseMemo(role, zoneId);
            lease = null!;
            return false;
        }
    }

    private void SafeRelease(GhostTopologyLease lease)
    {
        try { _topology.TryRelease(lease); } catch (Exception) { }
        InvalidateLeaseMemo(lease.Role, lease.Zone.ZoneId);
    }
    private ulong NextRouteGeneration(RouteKey key, long relayFence)
    {
        ulong generation = _routeGenerations.TryGetValue(key, out ulong previous)
            ? previous == ulong.MaxValue ? 1 : previous + 1
            : checked((ulong)relayFence);
        _routeGenerations[key] = generation;
        return generation;
    }
    private static ulong NextSequence(RouteState route) => route.Sequence = route.Sequence == ulong.MaxValue ? 1 : route.Sequence + 1;
    private static byte[] SerializeUpdate(EntityGhostUpdatePacket packet, ulong generation, ulong sequence)
    { EntityGhostUpdatePacket copy=Copy(packet);copy.StreamGeneration=generation;copy.StreamSequence=sequence;return JsonSerializer.SerializeToUtf8Bytes(copy); }
    private static byte[] SerializeRemove(EntityGhostRemovePacket packet, ulong generation, ulong sequence)
    { packet.StreamGeneration=generation;packet.StreamSequence=sequence;return JsonSerializer.SerializeToUtf8Bytes(packet); }
    private static bool HasFiniteGhostState(EntityGhostUpdatePacket packet) =>
        float.IsFinite(packet.X) && float.IsFinite(packet.Y) && float.IsFinite(packet.Z) &&
        float.IsFinite(packet.VelocityX) && float.IsFinite(packet.VelocityY) && float.IsFinite(packet.VelocityZ);

    private static EntityGhostUpdatePacket Copy(EntityGhostUpdatePacket p)=>new(){CoordinateProtocolVersion=p.CoordinateProtocolVersion,OriginX=p.OriginX,OriginY=p.OriginY,OriginZ=p.OriginZ,SourceZoneId=p.SourceZoneId,SourceZoneManagerId=p.SourceZoneManagerId,SourceZoneGeneration=p.SourceZoneGeneration,StreamGeneration=p.StreamGeneration,StreamSequence=p.StreamSequence,EntityId=p.EntityId,SnapshotSequence=p.SnapshotSequence,SessionId=p.SessionId,EntityType=p.EntityType,X=p.X,Y=p.Y,Z=p.Z,VelocityX=p.VelocityX,VelocityY=p.VelocityY,VelocityZ=p.VelocityZ};

    public void Dispose()
    {
        foreach (GhostTopologyLease lease in _relayLeases.Values.Concat(_deliveryLeases.Values).ToArray()) SafeRelease(lease);
        _relayLeases.Clear(); _deliveryLeases.Clear(); _localZones.Clear(); _globalTopology.Clear();
        _cursors.Clear(); _controlCursors.Clear(); _routes.Clear(); _requiredSnapshots.Clear(); _routeGenerations.Clear(); _latest.Clear();
        _pendingUpdates.Clear();
    }
}
