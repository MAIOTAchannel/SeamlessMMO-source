using System.Globalization;
using StackExchange.Redis;

/// <summary>Redis-only ownership lease store. All lease and registry keys share the zone-registry hash slot.</summary>
internal sealed class RedisZoneOutboxLeaseStore : IZoneOutboxLeaseStore
{
    private const string Now = "local t=redis.call('TIME'); local now=tonumber(t[1])*1000+math.floor(tonumber(t[2])/1000); ";
    // Tokens are deliberately stored as decimal strings: Lua cjson would round values above 2^53.
    private const string AcquireScript = Now +
        "local key=ARGV[3]; local old=redis.call('HGET',KEYS[2],key); local guard=redis.call('HGET',KEYS[4],key); if old then local o=cjson.decode(old); if o.e>now and guard==ARGV[1]..'|'..ARGV[2]..'|'..ARGV[9]..'|'..tostring(o.t) then return {'replay',tostring(o.t),tostring(o.e)} end end; " +
        "local live=redis.call('HGET',KEYS[1],ARGV[4]); local exact=false; if live then local z=cjson.decode(live); exact=z.e>now and tostring(z.g)==ARGV[5] end; if ARGV[9]=='active' and not exact then return {'notlive'} end; if ARGV[9]=='recovery' and exact then return {'conflict'} end; " +
        "if old then local o=cjson.decode(old); if o.e>now and (ARGV[9]~='recovery' or o.m~='active') then return {'conflict'} end; redis.call('HDEL',KEYS[2],key); redis.call('HDEL',KEYS[4],key) end; " +
        "redis.call('INCR',KEYS[3]); local token=redis.call('GET',KEYS[3]); if not token then return {'invalid'} end; local expiry=now+tonumber(ARGV[10]); local l={h=ARGV[1],q=ARGV[2],m=ARGV[9],t=token,e=expiry}; redis.call('HSET',KEYS[2],key,cjson.encode(l)); redis.call('HSET',KEYS[4],key,ARGV[1]..'|'..ARGV[2]..'|'..ARGV[9]..'|'..token); return {'acquired',token,tostring(expiry)}";
    private const string RenewScript = Now +
        "local live=redis.call('HGET',KEYS[1],ARGV[7]); local exact=false; if live then local z=cjson.decode(live); exact=z.e>now and tostring(z.g)==ARGV[8] end; if (ARGV[4]=='active' and not exact) or (ARGV[4]=='recovery' and exact) then return 0 end; local old=redis.call('HGET',KEYS[2],ARGV[1]); if not old or redis.call('HGET',KEYS[3],ARGV[1])~=ARGV[2]..'|'..ARGV[3]..'|'..ARGV[4]..'|'..ARGV[5] then return 0 end; local o=cjson.decode(old); if o.e<=now then return 0 end; o.e=now+tonumber(ARGV[6]); redis.call('HSET',KEYS[2],ARGV[1],cjson.encode(o)); return tostring(o.e)";
    private const string ReleaseScript = Now +
        "local old=redis.call('HGET',KEYS[1],ARGV[1]); if not old or redis.call('HGET',KEYS[2],ARGV[1])~=ARGV[2]..'|'..ARGV[3]..'|'..ARGV[4]..'|'..ARGV[5] then return 0 end; redis.call('HDEL',KEYS[1],ARGV[1]); redis.call('HDEL',KEYS[2],ARGV[1]); return 1";
    // This deliberately has no write commands: a validator read must never extend or clean up a lease TTL.
    private const string ValidateScript = Now +
        "local old=redis.call('HGET',KEYS[2],ARGV[1]); if not old then return {'invalid'} end; local o=cjson.decode(old); " +
        "if o.e<=now or tostring(o.e)~=ARGV[8] or o.h~=ARGV[2] or o.q~=ARGV[3] or o.m~=ARGV[4] or tostring(o.t)~=ARGV[5] then return {'invalid'} end; " +
        "if redis.call('HGET',KEYS[3],ARGV[1])~=ARGV[2]..'|'..ARGV[3]..'|'..ARGV[4]..'|'..ARGV[5] then return {'invalid'} end; " +
        "local live=redis.call('HGET',KEYS[1],ARGV[6]); local exact=false; if live then local z=cjson.decode(live); exact=z.e>now and tostring(z.g)==ARGV[7] end; " +
        "if (ARGV[4]=='active' and not exact) or (ARGV[4]=='recovery' and exact) then return {'invalid'} end; return {'valid',tostring(o.e)}";

    private readonly IDatabase _database; private readonly string _root;
    public RedisZoneOutboxLeaseStore(IConnectionMultiplexer connection, string prefix)
    { _database = (connection ?? throw new ArgumentNullException(nameof(connection))).GetDatabase(); _root = (prefix ?? throw new ArgumentNullException(nameof(prefix))) + ":{zone-registry}"; }

    public ZoneOutboxLeaseResult Acquire(string holderId, string requestId, ZoneOutboxLeaseIdentity identity, ZoneOutboxLeaseMode mode, TimeSpan ttl, out ZoneOutboxLease? lease)
    {
        lease = null;
        try
        {
            ZoneOutboxLeaseValidation.Request(holderId, requestId, identity, mode, ttl);
            string placement = identity.CanonicalPlacementId, field = Key(identity);
            RedisResult[] response = (RedisResult[])_database.ScriptEvaluate(AcquireScript, [Zones, Leases, Counter, LeaseGuards], [holderId, requestId, field, identity.ZoneId, ZoneOutboxLeaseValidation.Number(identity.RuntimeGeneration), identity.UserId, ZoneOutboxLeaseValidation.Number(identity.SessionEpoch), placement, mode == ZoneOutboxLeaseMode.Active ? "active" : "recovery", Milliseconds(ttl)])!;
            string? status = (string?)response[0];
            if (status is not ("acquired" or "replay")) return status == "notlive" ? ZoneOutboxLeaseResult.NotLive : status == "conflict" ? ZoneOutboxLeaseResult.Conflict : ZoneOutboxLeaseResult.Invalid;
            if (!long.TryParse((string?)response[1], NumberStyles.None, CultureInfo.InvariantCulture, out long token) || token <= 0 ||
                !long.TryParse((string?)response[2], NumberStyles.None, CultureInfo.InvariantCulture, out long expiry)) return ZoneOutboxLeaseResult.Invalid;
            lease = new(holderId, requestId, identity with { PlacementId = placement }, mode, token, DateTimeOffset.FromUnixTimeMilliseconds(expiry).UtcDateTime);
            return status == "replay" ? ZoneOutboxLeaseResult.Replay : ZoneOutboxLeaseResult.Acquired;
        }
        catch (RedisException) { return ZoneOutboxLeaseResult.Unavailable; }
        catch (TimeoutException) { return ZoneOutboxLeaseResult.Unavailable; }
        catch (ArgumentException) { return ZoneOutboxLeaseResult.Invalid; }
    }

    public bool Renew(ZoneOutboxLease lease, TimeSpan ttl, out ZoneOutboxLease? renewed)
    {
        renewed = null; if (lease is null || ttl <= TimeSpan.Zero) return false;
        try { RedisResult r = _database.ScriptEvaluate(RenewScript, [Zones, Leases, LeaseGuards], [Key(lease.Identity), lease.HolderId, lease.RequestId, Mode(lease.Mode), ZoneOutboxLeaseValidation.Number(lease.FencingToken), Milliseconds(ttl), lease.Identity.ZoneId, ZoneOutboxLeaseValidation.Number(lease.Identity.RuntimeGeneration)]); if (r.IsNull || !long.TryParse((string?)r, NumberStyles.None, CultureInfo.InvariantCulture, out long expiry) || expiry <= 0) return false; renewed = lease with { ExpiresUtc = DateTimeOffset.FromUnixTimeMilliseconds(expiry).UtcDateTime }; return true; }
        catch (RedisException) { return false; } catch (TimeoutException) { return false; }
        catch (ArgumentException) { return false; }
    }

    public bool Release(ZoneOutboxLease lease)
    {
        if (lease is null) return false;
        try { return (long)_database.ScriptEvaluate(ReleaseScript, [Leases, LeaseGuards], [Key(lease.Identity), lease.HolderId, lease.RequestId, Mode(lease.Mode), ZoneOutboxLeaseValidation.Number(lease.FencingToken)]) == 1; }
        catch (RedisException) { return false; } catch (TimeoutException) { return false; }
        catch (ArgumentException) { return false; }
    }

    public ZoneOutboxLeaseValidationResult Validate(ZoneOutboxLease lease, out DateTime expiresUtc)
    {
        expiresUtc = DateTime.UnixEpoch; if (lease is null) return ZoneOutboxLeaseValidationResult.Invalid;
        try
        {
            lease.Identity.Validate();
            RedisResult[] response = (RedisResult[])_database.ScriptEvaluate(ValidateScript, [Zones, Leases, LeaseGuards],
                [Key(lease.Identity), lease.HolderId, lease.RequestId, Mode(lease.Mode), ZoneOutboxLeaseValidation.Number(lease.FencingToken), lease.Identity.ZoneId, ZoneOutboxLeaseValidation.Number(lease.Identity.RuntimeGeneration), ZoneOutboxLeaseValidation.Number(new DateTimeOffset(lease.ExpiresUtc).ToUnixTimeMilliseconds())])!;
            if ((string?)response[0] != "valid" || !long.TryParse((string?)response[1], NumberStyles.None, CultureInfo.InvariantCulture, out long expiry) || expiry <= 0) return ZoneOutboxLeaseValidationResult.Invalid;
            expiresUtc = DateTimeOffset.FromUnixTimeMilliseconds(expiry).UtcDateTime; return ZoneOutboxLeaseValidationResult.Valid;
        }
        catch (RedisException) { return ZoneOutboxLeaseValidationResult.Unavailable; }
        catch (TimeoutException) { return ZoneOutboxLeaseValidationResult.Unavailable; }
        catch (ArgumentException) { return ZoneOutboxLeaseValidationResult.Invalid; }
    }

    private RedisKey Zones => _root + ":zones"; private RedisKey Leases => _root + ":outbox-leases"; private RedisKey Counter => _root + ":outbox-fencing-counter"; private RedisKey LeaseGuards => _root + ":outbox-lease-guards";
    private static string Milliseconds(TimeSpan value) => checked((long)value.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
    private static string Mode(ZoneOutboxLeaseMode mode) => mode == ZoneOutboxLeaseMode.Active ? "active" : "recovery";
    private static string Key(ZoneOutboxLeaseIdentity i) => ZoneOutboxLeaseValidation.IdentityField(i);
}
