using System.Globalization;
using System.Text.Json;
using StackExchange.Redis;

namespace GatewayServer;

internal enum GhostLeaseRole { Relay = 0, Delivery = 1 }
internal enum GhostEnvelopeKind { Update = 0, Remove = 1, SnapshotBegin = 2, SnapshotEnd = 3, SnapshotRequest = 4 }

internal sealed record GhostZoneEpoch(int ZoneId, string ZoneManagerId, long Generation);
internal sealed record GhostTopologyLease(GhostLeaseRole Role, GhostZoneEpoch Zone, string GatewayId,
    long FencingToken, DateTime ExpiresUtc);
internal sealed record GhostBusEnvelope(string MessageId, GhostEnvelopeKind Kind,
    string SourceGatewayId, int SourceZoneId, string SourceZoneManagerId, long SourceZoneGeneration,
    long SourceRelayFence, int TargetZoneId, string TargetZoneManagerId, long TargetZoneGeneration,
    long TargetDeliveryFence, ulong StreamGeneration, ulong StreamSequence, byte[] Payload,
    DateTime CreatedUtc, DateTime ExpiresUtc);

internal static class GhostEnvelopeValidator
{
    public static bool IsValid(GhostBusEnvelope? e, DateTime nowUtc, int maxPayloadBytes)
    {
        if (e is null || nowUtc.Kind != DateTimeKind.Utc || maxPayloadBytes <= 0 ||
            !Canonical(e.MessageId, 128) || !Canonical(e.SourceGatewayId, 128) ||
            !Canonical(e.SourceZoneManagerId, 128) || !Canonical(e.TargetZoneManagerId, 128) ||
            e.SourceZoneId < 0 || e.TargetZoneId < 0 || e.SourceZoneGeneration <= 0 ||
            e.TargetZoneGeneration <= 0 || e.SourceRelayFence <= 0 || e.TargetDeliveryFence <= 0 ||
            e.StreamGeneration == 0 || e.StreamSequence == 0 || !Enum.IsDefined(e.Kind) ||
            e.Payload is null || e.Payload.Length > maxPayloadBytes ||
            e.CreatedUtc.Kind != DateTimeKind.Utc || e.ExpiresUtc.Kind != DateTimeKind.Utc ||
            e.CreatedUtc >= e.ExpiresUtc || e.CreatedUtc > nowUtc + TimeSpan.FromSeconds(30) ||
            e.ExpiresUtc <= nowUtc || e.ExpiresUtc > nowUtc + TimeSpan.FromMinutes(5) ||
            (e.SourceZoneId == e.TargetZoneId && e.SourceZoneManagerId == e.TargetZoneManagerId && e.SourceZoneGeneration == e.TargetZoneGeneration))
            return false;
        bool control = e.Kind is GhostEnvelopeKind.SnapshotBegin or GhostEnvelopeKind.SnapshotEnd or GhostEnvelopeKind.SnapshotRequest;
        return control ? e.Payload.Length == 0 : e.Payload.Length > 0;
    }

    internal static bool Canonical(string? value, int maxLength) => !string.IsNullOrEmpty(value) &&
        value.Length <= maxLength && value == value.Trim() && !value.Any(char.IsControl);
}

internal sealed class RedisGhostTopology
{
    // Registry and topology keys deliberately share {zone-registry}; every Lua invocation remains one Redis cluster slot.
    private const string RegistryCheck =
        "local raw=redis.call('HGET',KEYS[1],ARGV[2]); if not raw then return false end; " +
        "local ok,reg=pcall(cjson.decode,raw); if not ok or reg.id~=ARGV[2] or tostring(reg.g)~=ARGV[3] or tostring(reg.z or reg.runtimeZoneId or '')~=ARGV[4] or tonumber(reg.e or '0')<=now then return false end; ";

    private const string AcquireScript =
        "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); " + RegistryCheck +
        "local em=redis.call('HGET',KEYS[2],'manager'); local eg=redis.call('HGET',KEYS[2],'generation'); local ez=redis.call('HGET',KEYS[2],'zone'); " +
        "if em~=ARGV[2] or eg~=ARGV[3] or ez~=ARGV[4] then redis.call('DEL',KEYS[3]); redis.call('HSET',KEYS[2],'manager',ARGV[2],'generation',ARGV[3],'zone',ARGV[4]); end; " +
        "local owner=redis.call('HGET',KEYS[3],'owner'); local expiry=tonumber(redis.call('HGET',KEYS[3],'expiry') or '0'); " +
        "if owner and expiry>now and owner~=ARGV[1] then return {0,tonumber(redis.call('HGET',KEYS[3],'fence') or '0'),now}; end; " +
        "local fence=tonumber(redis.call('HGET',KEYS[3],'fence') or '0'); if not owner or expiry<=now then fence=redis.call('INCR',KEYS[4]); end; " +
        "local expires=now+tonumber(ARGV[5]); redis.call('HSET',KEYS[3],'owner',ARGV[1],'manager',ARGV[2],'generation',ARGV[3],'zone',ARGV[4],'fence',fence,'expiry',expires); redis.call('PEXPIRE',KEYS[3],ARGV[5]); return {1,fence,expires};";

    private const string RenewScript =
        "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); " + RegistryCheck +
        "if redis.call('HGET',KEYS[2],'owner')~=ARGV[1] or redis.call('HGET',KEYS[2],'manager')~=ARGV[2] or redis.call('HGET',KEYS[2],'generation')~=ARGV[3] or redis.call('HGET',KEYS[2],'zone')~=ARGV[4] or redis.call('HGET',KEYS[2],'fence')~=ARGV[5] or tonumber(redis.call('HGET',KEYS[2],'expiry') or '0')<=now then return 0 end; " +
        "local expires=now+tonumber(ARGV[6]); redis.call('HSET',KEYS[2],'expiry',expires); redis.call('PEXPIRE',KEYS[2],ARGV[6]); return expires;";

    private const string ReleaseScript =
        "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); " + RegistryCheck +
        "if redis.call('HGET',KEYS[2],'owner')==ARGV[1] and redis.call('HGET',KEYS[2],'manager')==ARGV[2] and redis.call('HGET',KEYS[2],'generation')==ARGV[3] and redis.call('HGET',KEYS[2],'zone')==ARGV[4] and redis.call('HGET',KEYS[2],'fence')==ARGV[5] then return redis.call('DEL',KEYS[2]) end return 0";

    private const string GetLeaseScript =
        "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); local owner=redis.call('HGET',KEYS[2],'owner'); if not owner then return nil end; " +
        "local manager=redis.call('HGET',KEYS[2],'manager'); local generation=redis.call('HGET',KEYS[2],'generation'); local zone=redis.call('HGET',KEYS[2],'zone'); local fence=redis.call('HGET',KEYS[2],'fence'); local expiry=redis.call('HGET',KEYS[2],'expiry'); " +
        "if not manager or not generation or zone~=ARGV[1] or not fence or tonumber(expiry or '0')<=now then return nil end; " +
        "local raw=redis.call('HGET',KEYS[1],manager); if not raw then return nil end; local ok,reg=pcall(cjson.decode,raw); if not ok or reg.id~=manager or tostring(reg.g)~=generation or tostring(reg.z or reg.runtimeZoneId or '')~=zone or tonumber(reg.e or '0')<=now then return nil end; " +
        "return {owner,manager,generation,fence,expiry};";

    private const string PublishScript =
        "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); if tonumber(ARGV[11])>=tonumber(ARGV[12]) or tonumber(ARGV[12])<=now or tonumber(ARGV[11])>now+30000 then return false end; " +
        "for i=1,2 do local p=(i-1)*5; local raw=redis.call('HGET',KEYS[1],ARGV[p+2]); if not raw then return false end; local ok,reg=pcall(cjson.decode,raw); if not ok or reg.id~=ARGV[p+2] or tostring(reg.g)~=ARGV[p+3] or tostring(reg.z or reg.runtimeZoneId or '')~=ARGV[p+4] or tonumber(reg.e or '0')<=now then return false end; " +
        "local lease=KEYS[i+1]; if redis.call('HGET',lease,'owner')~=ARGV[p+1] or redis.call('HGET',lease,'manager')~=ARGV[p+2] or redis.call('HGET',lease,'generation')~=ARGV[p+3] or redis.call('HGET',lease,'zone')~=ARGV[p+4] or redis.call('HGET',lease,'fence')~=ARGV[p+5] or tonumber(redis.call('HGET',lease,'expiry') or '0')<=now then return false end end; " +
        "redis.call('SADD',KEYS[5],ARGV[9]); return redis.call('XADD',KEYS[4],'MAXLEN','~',ARGV[13],'*','data',ARGV[14]);";

    private const string RequestScript =
        "local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000); if tonumber(ARGV[11])>=tonumber(ARGV[12]) or tonumber(ARGV[12])<=now then return false end; " +
        "for i=1,2 do local p=(i-1)*5; local raw=redis.call('HGET',KEYS[1],ARGV[p+2]); if not raw then return false end; local ok,reg=pcall(cjson.decode,raw); if not ok or reg.id~=ARGV[p+2] or tostring(reg.g)~=ARGV[p+3] or tostring(reg.z or reg.runtimeZoneId or '')~=ARGV[p+4] or tonumber(reg.e or '0')<=now then return false end; " +
        "local lease=KEYS[i+1]; if redis.call('HGET',lease,'owner')~=ARGV[p+1] or redis.call('HGET',lease,'manager')~=ARGV[p+2] or redis.call('HGET',lease,'generation')~=ARGV[p+3] or redis.call('HGET',lease,'zone')~=ARGV[p+4] or redis.call('HGET',lease,'fence')~=ARGV[p+5] or tonumber(redis.call('HGET',lease,'expiry') or '0')<=now then return false end end; " +
        "if not redis.call('SET',KEYS[4],'1','NX','PX',ARGV[13]) then return false end; return redis.call('XADD',KEYS[5],'MAXLEN','~',ARGV[14],'*','data',ARGV[15]);";

    private readonly IDatabase _database;
    private readonly string _root;
    private readonly RedisKey _registryKey;
    private readonly int _maxLength;

    public RedisGhostTopology(IConnectionMultiplexer connection, string prefix, int maxLength = 10000)
    {
        _database = (connection ?? throw new ArgumentNullException(nameof(connection))).GetDatabase();
        string requiredPrefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
        _root = requiredPrefix + ":{zone-registry}:ghost-topology";
        _registryKey = requiredPrefix + ":{zone-registry}:zones";
        if (maxLength <= 0) throw new ArgumentOutOfRangeException(nameof(maxLength));
        _maxLength = maxLength;
    }

    public GhostTopologyLease? TryAcquire(GhostLeaseRole role, GhostZoneEpoch zone, string gatewayId, TimeSpan ttl)
    {
        Validate(zone, gatewayId, ttl);
        RedisResult rawResult = _database.ScriptEvaluate(AcquireScript,
            [_registryKey, EpochKey(role, zone.ZoneId), LeaseKey(role, zone.ZoneId), _root + ":fence"],
            [gatewayId, zone.ZoneManagerId, Integer(zone.Generation), Integer(zone.ZoneId), Integer((long)ttl.TotalMilliseconds)]);
        if (rawResult.IsNull || rawResult.ToString() == "0") return null;
        RedisResult[] result = (RedisResult[])rawResult!;
        return (long)result[0] == 0 ? null : new GhostTopologyLease(role, zone, gatewayId, (long)result[1],
            DateTime.UnixEpoch.AddMilliseconds((long)result[2]));
    }

    public GhostTopologyLease? TryRenew(GhostTopologyLease lease, TimeSpan ttl)
    {
        Validate(lease.Zone, lease.GatewayId, ttl);
        long expiry = (long)_database.ScriptEvaluate(RenewScript,
            [_registryKey, LeaseKey(lease.Role, lease.Zone.ZoneId)],
            [lease.GatewayId, lease.Zone.ZoneManagerId, Integer(lease.Zone.Generation), Integer(lease.Zone.ZoneId),
                Integer(lease.FencingToken), Integer((long)ttl.TotalMilliseconds)]);
        return expiry == 0 ? null : lease with { ExpiresUtc = DateTime.UnixEpoch.AddMilliseconds(expiry) };
    }

    public bool TryRelease(GhostTopologyLease lease)
    {
        Validate(lease.Zone, lease.GatewayId, TimeSpan.FromMilliseconds(1));
        return (long)_database.ScriptEvaluate(ReleaseScript,
            [_registryKey, LeaseKey(lease.Role, lease.Zone.ZoneId)],
            [lease.GatewayId, lease.Zone.ZoneManagerId, Integer(lease.Zone.Generation), Integer(lease.Zone.ZoneId), Integer(lease.FencingToken)]) != 0;
    }

    public bool TryGetLease(GhostLeaseRole role, int zoneId, out GhostTopologyLease? lease)
    {
        lease = null;
        RedisResult result = _database.ScriptEvaluate(GetLeaseScript,
            [_registryKey, LeaseKey(role, zoneId)], [Integer(zoneId)]);
        if (result.IsNull) return false;
        RedisResult[] values = (RedisResult[])result!;
        string owner = (string)values[0]!;
        string manager = (string)values[1]!;
        if (!long.TryParse((string)values[2]!, NumberStyles.None, CultureInfo.InvariantCulture, out long generation) ||
            !long.TryParse((string)values[3]!, NumberStyles.None, CultureInfo.InvariantCulture, out long fence) ||
            !long.TryParse((string)values[4]!, NumberStyles.None, CultureInfo.InvariantCulture, out long expiry)) return false;
        lease = new GhostTopologyLease(role, new GhostZoneEpoch(zoneId, manager, generation), owner, fence,
            DateTime.UnixEpoch.AddMilliseconds(expiry));
        return true;
    }

    public RedisValue Publish(GhostBusEnvelope envelope)
    {
        if (!GhostEnvelopeValidator.IsValid(envelope, DateTime.UtcNow, 64 * 1024) || envelope.Kind == GhostEnvelopeKind.SnapshotRequest)
            throw new ArgumentException("Invalid ghost gameplay envelope.", nameof(envelope));
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(envelope);
        string deliveryOwner = GetRequiredOwner(GhostLeaseRole.Delivery, envelope.TargetZoneId);
        RedisResult result = _database.ScriptEvaluate(PublishScript,
            [_registryKey, LeaseKey(GhostLeaseRole.Relay, envelope.SourceZoneId), LeaseKey(GhostLeaseRole.Delivery, envelope.TargetZoneId), BusKey(envelope.TargetZoneId), RouteTargetsKey(envelope.SourceZoneId)],
            EnvelopeArguments(envelope, deliveryOwner, json));
        if (result.IsNull) throw new InvalidOperationException("Ghost topology authority or lease fence rejected publish.");
        return (RedisValue)result;
    }

    /// <summary>
    /// 同じ relay→delivery route の envelope を順序どおり pipeline で発行する。各 envelope は <see cref="Publish"/> と
    /// 同じ Lua で registry/lease/fence を個別に検証される。戻り値は envelope ごとの受理結果。
    /// </summary>
    public bool[] PublishBatch(IReadOnlyList<GhostBusEnvelope> envelopes)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        if (envelopes.Count == 0) return [];
        int sourceZoneId = envelopes[0].SourceZoneId;
        int targetZoneId = envelopes[0].TargetZoneId;
        DateTime nowUtc = DateTime.UtcNow;
        foreach (GhostBusEnvelope envelope in envelopes)
        {
            if (envelope.SourceZoneId != sourceZoneId || envelope.TargetZoneId != targetZoneId ||
                !GhostEnvelopeValidator.IsValid(envelope, nowUtc, 64 * 1024) || envelope.Kind == GhostEnvelopeKind.SnapshotRequest)
                throw new ArgumentException("Invalid ghost gameplay envelope batch.", nameof(envelopes));
        }
        string deliveryOwner = GetRequiredOwner(GhostLeaseRole.Delivery, targetZoneId);
        RedisKey[] keys = [_registryKey, LeaseKey(GhostLeaseRole.Relay, sourceZoneId), LeaseKey(GhostLeaseRole.Delivery, targetZoneId),
            BusKey(targetZoneId), RouteTargetsKey(sourceZoneId)];
        var pending = new Task<RedisResult>[envelopes.Count];
        for (int i = 0; i < envelopes.Count; i++)
            pending[i] = _database.ScriptEvaluateAsync(PublishScript, keys,
                EnvelopeArguments(envelopes[i], deliveryOwner, JsonSerializer.SerializeToUtf8Bytes(envelopes[i])));
        var accepted = new bool[pending.Length];
        for (int i = 0; i < pending.Length; i++)
        {
            try { accepted[i] = !pending[i].GetAwaiter().GetResult().IsNull; }
            catch (Exception) { accepted[i] = false; }
        }
        return accepted;
    }

    public bool TryPublishSnapshotRequest(GhostBusEnvelope request, GhostTopologyLease deliveryLease, TimeSpan backoff)
    {
        if (request.Kind != GhostEnvelopeKind.SnapshotRequest || deliveryLease.Role != GhostLeaseRole.Delivery ||
            deliveryLease.Zone.ZoneId != request.TargetZoneId || deliveryLease.FencingToken != request.TargetDeliveryFence ||
            backoff < TimeSpan.FromMilliseconds(1) || !GhostEnvelopeValidator.IsValid(request, DateTime.UtcNow, 64 * 1024)) return false;
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request);
        RedisResult result = _database.ScriptEvaluate(RequestScript,
            [_registryKey, LeaseKey(GhostLeaseRole.Relay, request.SourceZoneId), LeaseKey(GhostLeaseRole.Delivery, request.TargetZoneId),
                RequestDedupeKey(request), ControlKey(request.SourceZoneId)],
            EnvelopeArguments(request, deliveryLease.GatewayId, json, (long)backoff.TotalMilliseconds));
        return !result.IsNull;
    }

    public StreamEntry[] Read(int targetZoneId, RedisValue after, int count) =>
        _database.StreamRead(BusKey(targetZoneId), after, count);

    public bool HasGameplayHistory(int targetZoneId) => _database.StreamLength(BusKey(targetZoneId)) > 0;

    public IReadOnlyList<int> GetKnownTargets(int sourceZoneId) => _database.SetMembers(RouteTargetsKey(sourceZoneId))
        .Select(value => int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int zoneId) ? zoneId : -1)
        .Where(zoneId => zoneId >= 0).Distinct().ToArray();

    public StreamEntry[] ReadControl(int sourceZoneId, RedisValue after, int count) =>
        _database.StreamRead(ControlKey(sourceZoneId), after, count);

    public static GhostBusEnvelope? Parse(StreamEntry entry)
    {
        RedisValue value = entry["data"];
        if (value.IsNull) return null;
        try { return JsonSerializer.Deserialize<GhostBusEnvelope>((byte[])value!); }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
    }

    private RedisValue[] EnvelopeArguments(GhostBusEnvelope envelope, string deliveryOwner, byte[] json,
        long? backoffMilliseconds = null)
    {
        var values = new List<RedisValue>
        {
            envelope.SourceGatewayId, envelope.SourceZoneManagerId, Integer(envelope.SourceZoneGeneration), Integer(envelope.SourceZoneId), Integer(envelope.SourceRelayFence),
            deliveryOwner, envelope.TargetZoneManagerId, Integer(envelope.TargetZoneGeneration), Integer(envelope.TargetZoneId), Integer(envelope.TargetDeliveryFence),
            Integer(new DateTimeOffset(envelope.CreatedUtc).ToUnixTimeMilliseconds()), Integer(new DateTimeOffset(envelope.ExpiresUtc).ToUnixTimeMilliseconds()),
        };
        if (backoffMilliseconds.HasValue) values.Add(Integer(backoffMilliseconds.Value));
        values.Add(Integer(_maxLength));
        values.Add(json);
        return values.ToArray();
    }

    private string GetRequiredOwner(GhostLeaseRole role, int zoneId) =>
        (string?)_database.HashGet(LeaseKey(role, zoneId), "owner") ?? string.Empty;
    private RedisKey EpochKey(GhostLeaseRole role, int zoneId) => $"{_root}:epoch:{role}:{zoneId}";
    private RedisKey LeaseKey(GhostLeaseRole role, int zoneId) => $"{_root}:lease:{role}:{zoneId}";
    private RedisKey BusKey(int zoneId) => $"{_root}:bus:{zoneId}";
    private RedisKey ControlKey(int zoneId) => $"{_root}:control:{zoneId}";
    private RedisKey RouteTargetsKey(int zoneId) => $"{_root}:route-targets:{zoneId}";
    private RedisKey RequestDedupeKey(GhostBusEnvelope request) =>
        $"{_root}:request:{request.SourceZoneId}:{request.SourceZoneGeneration}:{request.SourceRelayFence}:{request.TargetZoneId}:{request.TargetZoneGeneration}:{request.TargetDeliveryFence}:{request.StreamGeneration}";
    private static RedisValue Integer(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static RedisValue Integer(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static void Validate(GhostZoneEpoch zone, string gatewayId, TimeSpan ttl)
    {
        if (zone.ZoneId < 0 || !GhostEnvelopeValidator.Canonical(zone.ZoneManagerId, 128) || zone.Generation <= 0 ||
            !GhostEnvelopeValidator.Canonical(gatewayId, 128) || ttl.TotalMilliseconds < 1)
            throw new ArgumentException("Invalid ghost topology lease.");
    }
}
