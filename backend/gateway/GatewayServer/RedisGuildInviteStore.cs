using System.Globalization;
using StackExchange.Redis;

namespace GatewayServer;

/// <summary>
/// Redis 共有ギルド招待。固定 hash tag により Cluster 上でも Lua の全キーを同一 slot に置く。
/// </summary>
internal sealed class RedisGuildInviteStore : IGuildInviteStore
{
    private const string IssueScript =
        "if tonumber(ARGV[4])<=tonumber(ARGV[5]) then return {0} end; " +
        "local old=redis.call('HGETALL',KEYS[1]); local h={}; for i=1,#old,2 do h[old[i]]=old[i+1] end; " +
        "if (h['s'] or 'O')~='O' then return {0} end; " +
        "redis.call('INCR',KEYS[2]); local r=redis.call('GET',KEYS[2]); " +
        "redis.call('HSET',KEYS[1],'g',ARGV[2],'f',ARGV[3],'e',ARGV[4],'r',r,'s','O'); redis.call('PEXPIREAT',KEYS[1],ARGV[4]); " +
        "if #old==0 or tonumber(h['e'] or '0')<=tonumber(ARGV[5]) then return {1,r,0} end; " +
        "return {1,r,1,h['g'] or '',h['f'] or '',h['e'] or '0',h['r'] or '0'}";

    private const string ConsumeScript =
        "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {0} end; " +
        "local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; " +
        "if (h['s'] or 'O')~='O' then return {0} end; " +
        "if tonumber(h['e'] or '0')<=tonumber(ARGV[4]) then redis.call('DEL',KEYS[1]); return {0} end; " +
        "if h['g']~=ARGV[2] or h['r']~=ARGV[3] then return {0} end; " +
        "redis.call('DEL',KEYS[1]); return {1,h['g'],h['f'],h['e'],h['r']}";

    private const string RemoveExactScript =
        "local r=redis.call('HGET',KEYS[1],'r'); local s=redis.call('HGET',KEYS[1],'s'); if not r or r~=ARGV[2] or (s and s~='O') then return 0 end; return redis.call('DEL',KEYS[1])";

    private const string RemoveDeliveryExactScript =
        "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return 0 end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; if (h['s'] or 'O')~='O' or h['g']~=ARGV[2] or h['f']~=ARGV[3] or h['r']~=ARGV[4] then return 0 end; return redis.call('DEL',KEYS[1])";

    private const string ClaimAcceptanceScript =
        "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {0} end; " +
        "local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; local s=h['s'] or 'O'; " +
        "if h['g']~=ARGV[2] or h['f']~=ARGV[3] or h['r']~=ARGV[4] then return {0} end; " +
        "if s=='P' then if h['a']==ARGV[5] and h['o']==ARGV[6] then return {1,h['g'],h['f'],h['r'],h['a'],h['o']} end; return {0} end; " +
        "if s~='O' then return {0} end; if tonumber(h['e'] or '0')<=tonumber(ARGV[7]) then redis.call('DEL',KEYS[1]); return {0} end; " +
        "redis.call('HSET',KEYS[1],'s','P','a',ARGV[5],'o',ARGV[6]); redis.call('PERSIST',KEYS[1]); return {1,h['g'],h['f'],h['r'],ARGV[5],ARGV[6]}";

    private const string CompleteAcceptanceScript =
        "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return 0 end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; " +
        "if h['s']~='P' or h['g']~=ARGV[2] or h['f']~=ARGV[3] or h['r']~=ARGV[4] or h['a']~=ARGV[5] or h['o']~=ARGV[6] then return 0 end; return redis.call('DEL',KEYS[1])";

    private const string ReadPendingAcceptanceScript =
        "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {0} end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; " +
        "if h['s']~='P' or h['a']~=ARGV[2] or h['o']~=ARGV[3] then return {0} end; return {1,h['g'],h['f'],h['r'],h['a'],h['o']}";

    private readonly IDatabase _database;
    private readonly string _prefix;

    public RedisGuildInviteStore(IConnectionMultiplexer multiplexer, string prefix)
    {
        _database = (multiplexer ?? throw new ArgumentNullException(nameof(multiplexer))).GetDatabase();
        _prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
    }

    public bool TryGet(string userId, DateTime nowUtc, out GuildInviteRecord invite)
    {
        HashEntry[] values = _database.HashGetAll(InviteKey(userId));
        if (!TryParse(values, out invite))
            return false;
        if (invite.ExpiresUtc > nowUtc)
            return true;
        TryRemove(userId, invite.Revision);
        invite = default;
        return false;
    }

    public bool TryIssue(string userId, string guildId, string fromUserId, DateTime expiresUtc,
        DateTime nowUtc, out GuildInviteRecord issued, out GuildInviteRecord? replaced)
    {
        InMemoryGuildInviteStore.ValidateIssue(userId, guildId, fromUserId);
        issued = default;
        replaced = null;
        RedisResult[] result;
        try { result = (RedisResult[])_database.ScriptEvaluate(IssueScript, [InviteKey(userId), CounterKey()], [userId, guildId, fromUserId, Milliseconds(expiresUtc), Milliseconds(nowUtc)])!; }
        catch (RedisServerException) { return false; }
        if (result.Length < 3 || (long)result[0] == 0)
            return false;
        long revision = ParseLong(result[1]);
        issued = new GuildInviteRecord(guildId, fromUserId, expiresUtc, revision);
        if ((long)result[2] != 0 && result.Length >= 7)
            replaced = new GuildInviteRecord(
                (string?)result[3] ?? string.Empty,
                (string?)result[4] ?? string.Empty,
                FromMilliseconds(ParseLong(result[5])),
                ParseLong(result[6]));
        return true;
    }

    public bool TryConsume(string userId, string expectedGuildId, long expectedRevision,
        DateTime nowUtc, out GuildInviteRecord invite)
    {
        RedisResult[] result = (RedisResult[])_database.ScriptEvaluate(
            ConsumeScript,
            [InviteKey(userId)],
            [userId, expectedGuildId, expectedRevision.ToString(CultureInfo.InvariantCulture), Milliseconds(nowUtc)])!;
        if (result.Length < 5 || (long)result[0] == 0)
        {
            invite = default;
            return false;
        }
        invite = new GuildInviteRecord(
            (string?)result[1] ?? string.Empty,
            (string?)result[2] ?? string.Empty,
            FromMilliseconds(ParseLong(result[3])),
            ParseLong(result[4]));
        return true;
    }

    public bool TryRemove(string userId, long expectedRevision)
        => (long)_database.ScriptEvaluate(
            RemoveExactScript,
            [InviteKey(userId)],
            [userId, expectedRevision.ToString(CultureInfo.InvariantCulture)]) != 0;

    public bool TryRemoveExact(string userId, string expectedGuildId, string expectedFromUserId, long expectedRevision)
        => (long)_database.ScriptEvaluate(RemoveDeliveryExactScript, [InviteKey(userId)],
            [userId, expectedGuildId, expectedFromUserId, expectedRevision.ToString(CultureInfo.InvariantCulture)]) != 0;

    public bool TryClaimAcceptance(string userId, string expectedGuildId, string expectedFromUserId,
        long expectedRevision, string authSessionId, string operationId, DateTime nowUtc, out GuildInviteAcceptanceClaim claim)
    {
        InMemoryGuildInviteStore.ValidateAcceptance(userId, expectedGuildId, expectedFromUserId, expectedRevision, authSessionId, operationId);
        RedisResult[] result = (RedisResult[])_database.ScriptEvaluate(
            ClaimAcceptanceScript,
            [InviteKey(userId)],
            [userId, expectedGuildId, expectedFromUserId, expectedRevision.ToString(CultureInfo.InvariantCulture), authSessionId, operationId, Milliseconds(nowUtc)])!;
        if (result.Length < 6 || (long)result[0] == 0)
        {
            claim = default;
            return false;
        }
        claim = new GuildInviteAcceptanceClaim(userId, (string?)result[1] ?? string.Empty, (string?)result[2] ?? string.Empty, ParseLong(result[3]), (string?)result[4] ?? string.Empty, (string?)result[5] ?? string.Empty);
        return true;
    }

    public bool TryCompleteAcceptance(GuildInviteAcceptanceClaim claim)
        => (long)_database.ScriptEvaluate(CompleteAcceptanceScript, [InviteKey(claim.UserId)],
            [claim.UserId, claim.GuildId, claim.FromUserId, claim.InviteRevision.ToString(CultureInfo.InvariantCulture), claim.AuthSessionId, claim.OperationId]) != 0;

    public bool TryGetPendingAcceptance(string userId, string authSessionId, string operationId, out GuildInviteAcceptanceClaim claim)
    {
        RedisResult[] result = (RedisResult[])_database.ScriptEvaluate(ReadPendingAcceptanceScript, [InviteKey(userId)], [userId, authSessionId, operationId])!;
        if (result.Length < 6 || (long)result[0] == 0)
        {
            claim = default;
            return false;
        }
        claim = new GuildInviteAcceptanceClaim(userId, (string?)result[1] ?? string.Empty, (string?)result[2] ?? string.Empty, ParseLong(result[3]), (string?)result[4] ?? string.Empty, (string?)result[5] ?? string.Empty);
        return true;
    }

    private bool TryParse(HashEntry[] values, out GuildInviteRecord invite)
    {
        if (values.Length == 0)
        {
            invite = default;
            return false;
        }
        var map = values.ToDictionary(entry => (string)entry.Name!, entry => (string)entry.Value!);
        try
        {
            if (map.TryGetValue("s", out string? state) && state != "O")
            {
                invite = default;
                return false;
            }
            invite = new GuildInviteRecord(map["g"], map["f"], FromMilliseconds(long.Parse(map["e"], CultureInfo.InvariantCulture)), long.Parse(map["r"], CultureInfo.InvariantCulture));
            return true;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or FormatException or ArgumentOutOfRangeException)
        {
            invite = default;
            return false;
        }
    }

    private string KeyRoot => _prefix + ":{gateway-realtime}:guild:invite";
    private RedisKey InviteKey(string userId) => KeyRoot + ":user:" + userId;
    private RedisKey CounterKey() => KeyRoot + ":revision";
    private static RedisValue Milliseconds(DateTime value)
        => new DateTimeOffset(value.ToUniversalTime()).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
    private static long ParseLong(RedisResult value)
        => long.Parse((string?)value ?? "0", CultureInfo.InvariantCulture);
    private static DateTime FromMilliseconds(long value)
        => DateTimeOffset.FromUnixTimeMilliseconds(value).UtcDateTime;
}
