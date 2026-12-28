using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using StackExchange.Redis;

internal sealed class RedisZoneRegistryStore : IZoneRegistryStore
{
    private const string Now = "local t=redis.call('TIME'); local now=tonumber(t[1])*1000+math.floor(tonumber(t[2])/1000); ";
    private const string RegisterScript = Now +
        "local function removeindexes(id,z) local ep=z.ip..':'..z.p; if redis.call('HGET',KEYS[2],ep)==id then redis.call('HDEL',KEYS[2],ep) end; if z.z and redis.call('HGET',KEYS[3],tostring(z.z))==id then redis.call('HDEL',KEYS[3],tostring(z.z)) end; end; " +
        "local function purge(id) local rs=redis.call('HGETALL',KEYS[5]); for i=1,#rs,2 do local r=cjson.decode(rs[i+1]); if r.z==id then redis.call('HDEL',KEYS[5],rs[i]); redis.call('ZREM',KEYS[6],rs[i]) end end end; " +
        "local mapped=redis.call('HGET',KEYS[2],ARGV[6]); if mapped then local mj=redis.call('HGET',KEYS[1],mapped); if mj then local mz=cjson.decode(mj); if mz.e>now then return {2} end; redis.call('HDEL',KEYS[1],mapped); redis.call('ZREM',KEYS[4],mapped); removeindexes(mapped,mz); purge(mapped) else redis.call('HDEL',KEYS[2],ARGV[6]) end end; " +
        "if ARGV[7]~='' then local runtime=redis.call('HGET',KEYS[3],ARGV[7]); if runtime then local rj=redis.call('HGET',KEYS[1],runtime); if rj then local rz=cjson.decode(rj); if rz.e>now then return {3} end; redis.call('HDEL',KEYS[1],runtime); redis.call('ZREM',KEYS[4],runtime); removeindexes(runtime,rz); purge(runtime) else redis.call('HDEL',KEYS[3],ARGV[7]) end end end; " +
        "local existing=redis.call('HGET',KEYS[1],ARGV[1]); if existing then local ez=cjson.decode(existing); if ez.e>now then return {1} end; redis.call('HDEL',KEYS[1],ARGV[1]); redis.call('ZREM',KEYS[4],ARGV[1]); removeindexes(ARGV[1],ez); purge(ARGV[1]) end; local e=now+tonumber(ARGV[8]); " +
        "local z={id=ARGV[1],g=tonumber(ARGV[2]),r=1,n=ARGV[3],ip=ARGV[4],p=tonumber(ARGV[5]),z=(ARGV[7]~='' and tonumber(ARGV[7]) or nil),pc=0,hs=0,d=false,e=e}; local j=cjson.encode(z); " +
        "redis.call('HSET',KEYS[1],ARGV[1],j); redis.call('HSET',KEYS[2],ARGV[6],ARGV[1]); if ARGV[7]~='' then redis.call('HSET',KEYS[3],ARGV[7],ARGV[1]) end; redis.call('ZADD',KEYS[4],e,ARGV[1]); return {0,j}";
    private const string RegisterRuntimeScript = Now +
        "local function removeindexes(id,z) local ep=z.ip..':'..z.p; if redis.call('HGET',KEYS[2],ep)==id then redis.call('HDEL',KEYS[2],ep) end; if z.z and redis.call('HGET',KEYS[3],tostring(z.z))==id then redis.call('HDEL',KEYS[3],tostring(z.z)) end; end; " +
        "local function purge(id) local rs=redis.call('HGETALL',KEYS[5]); for i=1,#rs,2 do local r=cjson.decode(rs[i+1]); if r.z==id then redis.call('HDEL',KEYS[5],rs[i]); redis.call('ZREM',KEYS[6],rs[i]) end end end; " +
        "local lineagej=redis.call('HGET',KEYS[7],ARGV[6]); local lineage=nil; local id=ARGV[1]; local generation=1; if lineagej then lineage=cjson.decode(lineagej); if lineage.n~=ARGV[2] then return {7} end; if lineage.g>=tonumber(ARGV[8]) then return {8} end; id=lineage.id; generation=lineage.g+1 end; " +
        "local runtime=redis.call('HGET',KEYS[3],ARGV[6]); if runtime then local rj=redis.call('HGET',KEYS[1],runtime); if rj then local rz=cjson.decode(rj); if rz.e>now then return {3} end; redis.call('HDEL',KEYS[1],runtime); redis.call('ZREM',KEYS[4],runtime); removeindexes(runtime,rz); purge(runtime) else redis.call('HDEL',KEYS[3],ARGV[6]) end end; " +
        "local mapped=redis.call('HGET',KEYS[2],ARGV[5]); if mapped then local mj=redis.call('HGET',KEYS[1],mapped); if mj then local mz=cjson.decode(mj); if mz.e>now then return {2} end; redis.call('HDEL',KEYS[1],mapped); redis.call('ZREM',KEYS[4],mapped); removeindexes(mapped,mz); purge(mapped) else redis.call('HDEL',KEYS[2],ARGV[5]) end end; " +
        "local existing=redis.call('HGET',KEYS[1],id); if existing then local ez=cjson.decode(existing); if ez.e>now then return {1} end; redis.call('HDEL',KEYS[1],id); redis.call('ZREM',KEYS[4],id); removeindexes(id,ez); purge(id) end; " +
        "local e=now+tonumber(ARGV[7]); local z={id=id,g=generation,r=1,n=ARGV[2],ip=ARGV[3],p=tonumber(ARGV[4]),z=tonumber(ARGV[6]),pc=0,d=false,e=e}; local j=cjson.encode(z); " +
        "redis.call('HSET',KEYS[7],ARGV[6],cjson.encode({id=id,n=ARGV[2],g=generation})); redis.call('HSET',KEYS[1],id,j); redis.call('HSET',KEYS[2],ARGV[5],id); redis.call('HSET',KEYS[3],ARGV[6],id); redis.call('ZADD',KEYS[4],e,id); return {0,j}";
    private const string HeartbeatScript = Now +
        "local j=redis.call('HGET',KEYS[1],ARGV[1]); if not j then return {4} end; local z=cjson.decode(j); if z.g~=tonumber(ARGV[2]) then return {5} end; " +
        "if z.e<=now or (tonumber(ARGV[3])>0 and tonumber(ARGV[3])<=tonumber(z.hs or 0)) then return {5} end; z.pc=math.max(0,tonumber(ARGV[4])); z.hs=(tonumber(ARGV[3])>0 and tonumber(ARGV[3]) or tonumber(z.hs or 0)); z.r=z.r+1; z.e=now+tonumber(ARGV[5]); j=cjson.encode(z); redis.call('HSET',KEYS[1],ARGV[1],j); redis.call('ZADD',KEYS[2],z.e,ARGV[1]); return {0,j}";
    private const string DrainScript = Now +
        "local j=redis.call('HGET',KEYS[1],ARGV[1]); if not j then return {4} end; local z=cjson.decode(j); if z.e<=now then return {4} end; " +
        "if z.g~=tonumber(ARGV[2]) or z.r~=tonumber(ARGV[3]) then return {5} end; z.d=ARGV[4]=='1'; z.r=z.r+1; j=cjson.encode(z); redis.call('HSET',KEYS[1],ARGV[1],j); return {0,j}";
    private const string SelectScript = Now +
        "local function norm(v) local s=tostring(v); local n=string.match(s,'^0*(%d+)$'); return n or s end; local function cmp(a,b) a=norm(a); b=norm(b); if #a~=#b then return #a<#b and -1 or 1 end; if a==b then return 0 end; return a<b and -1 or 1 end; local function cmpf(ao,aq,bo,bq) local c=cmp(ao,bo); if c~=0 then return c end; return cmp(aq,bq) end; " +
        "local ez=redis.call('ZRANGEBYSCORE',KEYS[4],'-inf',now); for _,id in ipairs(ez) do local j=redis.call('HGET',KEYS[1],id); if j then local z=cjson.decode(j); if z.e<=now then redis.call('HDEL',KEYS[1],id); if redis.call('HGET',KEYS[2],z.ip..':'..z.p)==id then redis.call('HDEL',KEYS[2],z.ip..':'..z.p) end; if z.z and redis.call('HGET',KEYS[3],tostring(z.z))==id then redis.call('HDEL',KEYS[3],tostring(z.z)) end end end; redis.call('ZREM',KEYS[4],id) end; " +
        "local er=redis.call('ZRANGEBYSCORE',KEYS[6],'-inf',now); for _,s in ipairs(er) do redis.call('HDEL',KEYS[5],s); redis.call('ZREM',KEYS[6],s) end; local ar=redis.call('HGETALL',KEYS[5]); for i=1,#ar,2 do local rr=cjson.decode(ar[i+1]); local zj=redis.call('HGET',KEYS[1],rr.z); if not zj or cjson.decode(zj).g~=rr.zg then redis.call('HDEL',KEYS[5],ar[i]); redis.call('ZREM',KEYS[6],ar[i]) end end; " +
        "local ew=redis.call('ZRANGEBYSCORE',KEYS[8],'-inf',now); for _,s in ipairs(ew) do redis.call('HDEL',KEYS[7],s); redis.call('ZREM',KEYS[8],s) end; " +
        "local old=redis.call('HGET',KEYS[5],ARGV[1]); local oldzone=nil; if old then local o=cjson.decode(old); oldzone=redis.call('HGET',KEYS[1],o.z); if not oldzone or cjson.decode(oldzone).g~=o.zg then redis.call('HDEL',KEYS[5],ARGV[1]); redis.call('ZREM',KEYS[6],ARGV[1]); old=nil; oldzone=nil end end; " +
        "local of=norm(ARGV[2]); local qv=norm(ARGV[3]); if qv=='0' then qv=norm(redis.call('HINCRBY',KEYS[9],'qv',1)) end; local watermark=redis.call('HGET',KEYS[7],ARGV[1]); if not watermark and old then local o=cjson.decode(old); local migrated={of=norm(o.of or 0),qv=norm(o.qv or o.ag or 0),e=o.e}; watermark=cjson.encode(migrated); redis.call('HSET',KEYS[7],ARGV[1],watermark); redis.call('ZADD',KEYS[8],migrated.e,ARGV[1]) end; if watermark then local w=cjson.decode(watermark); local wo=norm(w.of); local wq=norm(w.qv); if ARGV[3]=='0' and cmp(qv,wq)<=0 then redis.call('HSET',KEYS[9],'qv',wq); qv=norm(redis.call('HINCRBY',KEYS[9],'qv',1)) end; local order=cmpf(wo,wq,of,qv); if order>0 then return {5} end; if order==0 then if old then local o=cjson.decode(old); if cmpf(o.of or 0,o.qv or o.ag or 0,of,qv)==0 then return {0,oldzone,old} end end; return {5} end end; " +
        "local expiry=now+tonumber(ARGV[7]); local wj=cjson.encode({of=of,qv=qv,e=expiry}); redis.call('HSET',KEYS[7],ARGV[1],wj); redis.call('ZADD',KEYS[8],expiry,ARGV[1]); if old then redis.call('HDEL',KEYS[5],ARGV[1]); redis.call('ZREM',KEYS[6],ARGV[1]) end; " +
        "local counts={}; for _,rj in ipairs(redis.call('HVALS',KEYS[5])) do local r=cjson.decode(rj); counts[r.z]=(counts[r.z] or 0)+1 end; local excluded=cjson.decode(ARGV[6]); local ex={}; for _,id in ipairs(excluded) do ex[id]=true end; " +
        "local best=nil; local score=nil; for _,zj in ipairs(redis.call('HVALS',KEYS[1])) do local z=cjson.decode(zj); local ok=z.e>now and not z.d and not ex[z.id]; if ARGV[4]~='' then ok=ok and z.n==ARGV[4] elseif ARGV[5]~='' then ok=ok and z.n~=ARGV[5] end; local s=z.pc+(counts[z.id] or 0); if ok and (not best or s<score or (s==score and z.id<best.id)) then best=z; score=s end end; " +
        "if not best then return {6} end; local r={s=ARGV[1],z=best.id,zg=best.g,of=of,qv=qv,e=expiry}; local rj=cjson.encode(r); redis.call('HSET',KEYS[5],ARGV[1],rj); redis.call('ZADD',KEYS[6],r.e,ARGV[1]); return {0,cjson.encode(best),rj}";
    private const string ReleaseScript = Now +
        "local function norm(v) local s=tostring(v); local n=string.match(s,'^0*(%d+)$'); return n or s end; local j=redis.call('HGET',KEYS[1],ARGV[1]); if not j then return 0 end; local r=cjson.decode(j); local of=norm(r.of or 0); local qv=norm(r.qv or r.ag or 0); if of~=norm(ARGV[2]) or qv~=norm(ARGV[3]) then return 0 end; if r.e>now and not redis.call('HGET',KEYS[3],ARGV[1]) then local wj=cjson.encode({of=of,qv=qv,e=r.e}); redis.call('HSET',KEYS[3],ARGV[1],wj); redis.call('ZADD',KEYS[4],r.e,ARGV[1]) end; redis.call('HDEL',KEYS[1],ARGV[1]); redis.call('ZREM',KEYS[2],ARGV[1]); return 1";
    private const string RemoveExpiredScript = Now +
        "local j=redis.call('HGET',KEYS[1],ARGV[1]); if not j then return 0 end; local z=cjson.decode(j); if z.g~=tonumber(ARGV[2]) or z.e~=tonumber(ARGV[3]) or z.e>now then return 0 end; redis.call('HDEL',KEYS[1],ARGV[1]); local ep=z.ip..':'..z.p; if redis.call('HGET',KEYS[2],ep)==ARGV[1] then redis.call('HDEL',KEYS[2],ep) end; if z.z and redis.call('HGET',KEYS[3],tostring(z.z))==ARGV[1] then redis.call('HDEL',KEYS[3],tostring(z.z)) end; redis.call('ZREM',KEYS[4],ARGV[1]); local rs=redis.call('HGETALL',KEYS[5]); for i=1,#rs,2 do local r=cjson.decode(rs[i+1]); if r.z==ARGV[1] then redis.call('HDEL',KEYS[5],rs[i]); redis.call('ZREM',KEYS[6],rs[i]) end end; return 1";
    private const string SweepExpiredScript = Now +
        "local removed={}; local count=0; local expired=redis.call('ZRANGEBYSCORE',KEYS[4],'-inf',now); for _,id in ipairs(expired) do local j=redis.call('HGET',KEYS[1],id); if not j then redis.call('ZREM',KEYS[4],id) else local z=cjson.decode(j); if z.e<=now then redis.call('HDEL',KEYS[1],id); local ep=z.ip..':'..z.p; if redis.call('HGET',KEYS[2],ep)==id then redis.call('HDEL',KEYS[2],ep) end; if z.z and redis.call('HGET',KEYS[3],tostring(z.z))==id then redis.call('HDEL',KEYS[3],tostring(z.z)) end; redis.call('ZREM',KEYS[4],id); removed[id]=true; count=count+1 else redis.call('ZADD',KEYS[4],z.e,id) end end end; " +
        "local expiredReservations=redis.call('ZRANGEBYSCORE',KEYS[6],'-inf',now); for _,s in ipairs(expiredReservations) do local j=redis.call('HGET',KEYS[5],s); if not j then redis.call('ZREM',KEYS[6],s) else local r=cjson.decode(j); if r.e<=now then redis.call('HDEL',KEYS[5],s); redis.call('ZREM',KEYS[6],s) else redis.call('ZADD',KEYS[6],r.e,s) end end end; " +
        "local rs=redis.call('HGETALL',KEYS[5]); for i=1,#rs,2 do local r=cjson.decode(rs[i+1]); local zj=redis.call('HGET',KEYS[1],r.z); local invalid=removed[r.z] or r.e<=now or not zj; if not invalid then invalid=cjson.decode(zj).g~=r.zg end; if invalid then redis.call('HDEL',KEYS[5],rs[i]); redis.call('ZREM',KEYS[6],rs[i]) end end; " +
        "local expiredWatermarks=redis.call('ZRANGEBYSCORE',KEYS[8],'-inf',now); for _,s in ipairs(expiredWatermarks) do local j=redis.call('HGET',KEYS[7],s); if not j then redis.call('ZREM',KEYS[8],s) else local w=cjson.decode(j); if w.e<=now then redis.call('HDEL',KEYS[7],s); redis.call('ZREM',KEYS[8],s) else redis.call('ZADD',KEYS[8],w.e,s) end end end; return count";
    private const string SnapshotScript = Now +
        "local zones={}; local live={}; for _,j in ipairs(redis.call('HVALS',KEYS[1])) do local z=cjson.decode(j); if z.e>now then table.insert(zones,j); live[z.id]=z.g end end; " +
        "local reservations={}; for _,j in ipairs(redis.call('HVALS',KEYS[2])) do local r=cjson.decode(j); if r.e>now and live[r.z]==r.zg then table.insert(reservations,j) end end; return {zones,reservations}";
    private const string GetZoneScript = Now + "local j=redis.call('HGET',KEYS[1],ARGV[1]); if not j then return false end; local z=cjson.decode(j); if z.e<=now then return false end; return j";
    private const string GetReservationScript = Now + "local j=redis.call('HGET',KEYS[1],ARGV[1]); if not j then return false end; local r=cjson.decode(j); local zj=redis.call('HGET',KEYS[3],r.z); if r.e<=now or not zj or cjson.decode(zj).g~=r.zg then redis.call('HDEL',KEYS[1],ARGV[1]); redis.call('ZREM',KEYS[2],ARGV[1]); return false end; return j";

    private readonly IDatabase _db; private readonly string _prefix; private readonly long _maximumRuntimeGeneration;
    public RedisZoneRegistryStore(IConnectionMultiplexer connection, string prefix,
        long maximumRuntimeGeneration = InMemoryZoneRegistryStore.MaximumRuntimeGeneration)
    {
        if(maximumRuntimeGeneration<1||maximumRuntimeGeneration>InMemoryZoneRegistryStore.MaximumRuntimeGeneration)
            throw new ArgumentOutOfRangeException(nameof(maximumRuntimeGeneration));
        _db=(connection??throw new ArgumentNullException(nameof(connection))).GetDatabase();
        _prefix=prefix??throw new ArgumentNullException(nameof(prefix));
        _maximumRuntimeGeneration=maximumRuntimeGeneration;
    }

    public ZoneRegistryWriteResult Register(string zoneId,long generation,string zoneName,string ip,int port,TimeSpan ttl,out ZoneRegistryEntry? entry)
        => Register(zoneId, generation, zoneName, ip, port, runtimeZoneId: null, ttl, out entry);

    public ZoneRegistryWriteResult Register(string zoneId,long generation,string zoneName,string ip,int port,int? runtimeZoneId,TimeSpan ttl,out ZoneRegistryEntry? entry)
    {
        InMemoryZoneRegistryStore.ValidateRegistration(zoneId,generation,zoneName,ip,port,runtimeZoneId,ttl);
        RedisResult[] r=Eval(RegisterScript,[Zones,Endpoints,RuntimeIds,ZoneExpiry,Reservations,ReservationExpiry],[zoneId,S(generation),zoneName,ip,S(port),ip+":"+port,runtimeZoneId?.ToString(CultureInfo.InvariantCulture)??string.Empty,S(Ms(ttl))]);
        entry=r.Length>1?Zone((string?)r[1]):null; return (ZoneRegistryWriteResult)(long)r[0];
    }
    public ZoneRegistryWriteResult RegisterRuntime(string proposedZoneId,string zoneName,string ip,int port,
        int runtimeZoneId,TimeSpan ttl,out ZoneRegistryEntry? entry)
    {
        InMemoryZoneRegistryStore.ValidateRegistration(proposedZoneId,1,zoneName,ip,port,runtimeZoneId,ttl);
        RedisResult[] r=Eval(RegisterRuntimeScript,
            [Zones,Endpoints,RuntimeIds,ZoneExpiry,Reservations,ReservationExpiry,RuntimeLineages],
            [proposedZoneId,zoneName,ip,S(port),ip+":"+port,S(runtimeZoneId),S(Ms(ttl)),
                S(_maximumRuntimeGeneration)]);
        entry=r.Length>1?Zone((string?)r[1]):null; return (ZoneRegistryWriteResult)(long)r[0];
    }
    public ZoneRegistryWriteResult Heartbeat(string zoneId,long expectedGeneration,int playerCount,TimeSpan ttl,out ZoneRegistryEntry? entry)
        => Heartbeat(zoneId, expectedGeneration, 0, playerCount, ttl, out entry);
    public ZoneRegistryWriteResult Heartbeat(string zoneId,long expectedGeneration,long snapshotSequence,int playerCount,TimeSpan ttl,out ZoneRegistryEntry? entry)
        => Heartbeat(zoneId, expectedGeneration, snapshotSequence, playerCount,
            new HashSet<string>(StringComparer.Ordinal), ttl, out entry);
    public ZoneRegistryWriteResult Heartbeat(string zoneId,long expectedGeneration,long snapshotSequence,int playerCount,IReadOnlySet<string> activeSessionIds,TimeSpan ttl,out ZoneRegistryEntry? entry)
    { ArgumentNullException.ThrowIfNull(activeSessionIds); RedisResult[] r=Eval(HeartbeatScript,[Zones,ZoneExpiry],[zoneId,S(expectedGeneration),S(snapshotSequence),S(playerCount),S(Ms(ttl))]); entry=r.Length>1?Zone((string?)r[1]):null; return (ZoneRegistryWriteResult)(long)r[0]; }
    public ZoneRegistryWriteResult SetDrain(string zoneId,long expectedGeneration,long expectedRevision,bool drainRequested,out ZoneRegistryEntry? entry)
    { RedisResult[] r=Eval(DrainScript,[Zones],[zoneId,S(expectedGeneration),S(expectedRevision),drainRequested?"1":"0"]); entry=r.Length>1?Zone((string?)r[1]):null; return (ZoneRegistryWriteResult)(long)r[0]; }
    public ZoneRegistryWriteResult SelectAndReserve(ZoneSelectionRequest request,out ZoneRegistryEntry? zone,out ZoneAssignmentReservation? reservation)
    { InMemoryZoneRegistryStore.ValidateSelection(request); RedisResult[] r=Eval(SelectScript,[Zones,Endpoints,RuntimeIds,ZoneExpiry,Reservations,ReservationExpiry,Watermarks,WatermarkExpiry,Counters],[request.SessionId,S(request.OwnerFencingToken),S(request.QueryVersion),request.PreferredZoneName??"",request.ExcludedZoneName??"",JsonSerializer.Serialize(request.ExcludedZoneIds),S(Ms(request.ReservationTtl))]); zone=r.Length>1?Zone((string?)r[1]):null; reservation=r.Length>2?Reservation((string?)r[2]):null; return (ZoneRegistryWriteResult)(long)r[0]; }
    public bool ReleaseReservation(string sessionId,long expectedOwnerFencingToken,long expectedQueryVersion)=>(long)_db.ScriptEvaluate(ReleaseScript,[Reservations,ReservationExpiry,Watermarks,WatermarkExpiry],[sessionId,S(expectedOwnerFencingToken),S(expectedQueryVersion)])!=0;
    public bool RemoveExpired(string zoneId,long expectedGeneration,DateTime expectedExpiryUtc)=>(long)_db.ScriptEvaluate(RemoveExpiredScript,[Zones,Endpoints,RuntimeIds,ZoneExpiry,Reservations,ReservationExpiry],[zoneId,S(expectedGeneration),S(Unix(expectedExpiryUtc))])!=0;
    public int SweepExpiredZones()=>checked((int)(long)_db.ScriptEvaluate(SweepExpiredScript,[Zones,Endpoints,RuntimeIds,ZoneExpiry,Reservations,ReservationExpiry,Watermarks,WatermarkExpiry]));
    public bool TryGet(string zoneId,[NotNullWhen(true)] out ZoneRegistryEntry? entry) { RedisResult r=_db.ScriptEvaluate(GetZoneScript,[Zones],[zoneId]); entry=r.IsNull?null:Zone((string?)r); return entry!=null; }
    public bool TryGetReservation(string sessionId,[NotNullWhen(true)] out ZoneAssignmentReservation? reservation) { RedisResult r=_db.ScriptEvaluate(GetReservationScript,[Reservations,ReservationExpiry,Zones],[sessionId]); reservation=r.IsNull?null:Reservation((string?)r); return reservation!=null; }
    public ZoneRegistrySnapshot GetSnapshot()
    { RedisResult[] r=Eval(SnapshotScript,[Zones,Reservations],[]); var zones=((RedisResult[])r[0]!).Select(x=>Zone((string?)x)!).OrderBy(x=>x.ZoneId).ToArray(); var reservations=((RedisResult[])r[1]!).Select(x=>Reservation((string?)x)!).OrderBy(x=>x.SessionId).ToArray(); return new(zones,reservations); }

    private RedisResult[] Eval(string script,RedisKey[] keys,RedisValue[] args)=>(RedisResult[])_db.ScriptEvaluate(script,keys,args)!;
    private string Root=>_prefix+":{zone-registry}"; private RedisKey Zones=>Root+":zones"; private RedisKey Endpoints=>Root+":endpoints"; private RedisKey RuntimeIds=>Root+":runtime-zone-ids"; private RedisKey RuntimeLineages=>Root+":runtime-zone-lineages"; private RedisKey ZoneExpiry=>Root+":zone-expiry"; private RedisKey Reservations=>Root+":reservations"; private RedisKey ReservationExpiry=>Root+":reservation-expiry"; private RedisKey Watermarks=>Root+":query-watermarks"; private RedisKey WatermarkExpiry=>Root+":query-watermark-expiry"; private RedisKey Counters=>Root+":counters";
    private static string S(long value)=>value.ToString(CultureInfo.InvariantCulture); private static long Ms(TimeSpan value)=>checked((long)value.TotalMilliseconds); private static long Unix(DateTime value)=>new DateTimeOffset(value.ToUniversalTime()).ToUnixTimeMilliseconds();
    private static ZoneRegistryEntry? Zone(string? json) { var x=JsonSerializer.Deserialize<ZoneDto>(json??""); return x==null?null:new(x.Id,x.Generation,x.Revision,x.Name,x.Ip,x.Port,x.RuntimeZoneId,x.PlayerCount,x.Drain,DateTimeOffset.FromUnixTimeMilliseconds(x.Expiry).UtcDateTime,x.SnapshotSequence); }
    private static ZoneAssignmentReservation? Reservation(string? json) { var x=JsonSerializer.Deserialize<ReservationDto>(json??""); return x==null?null:new(x.SessionId,x.ZoneId,x.ZoneGeneration,x.OwnerFencingToken,x.QueryVersion!=0?x.QueryVersion:x.LegacyGeneration,DateTimeOffset.FromUnixTimeMilliseconds(x.Expiry).UtcDateTime); }
    private sealed record ZoneDto([property:JsonPropertyName("id")]string Id,[property:JsonPropertyName("g")]long Generation,[property:JsonPropertyName("r")]long Revision,[property:JsonPropertyName("n")]string Name,[property:JsonPropertyName("ip")]string Ip,[property:JsonPropertyName("p")]int Port,[property:JsonPropertyName("z")]int? RuntimeZoneId,[property:JsonPropertyName("pc")]int PlayerCount,[property:JsonPropertyName("d")]bool Drain,[property:JsonPropertyName("e")]long Expiry,[property:JsonPropertyName("hs")]long SnapshotSequence);
    private sealed record ReservationDto([property:JsonPropertyName("s")]string SessionId,[property:JsonPropertyName("z")]string ZoneId,[property:JsonPropertyName("zg")]long ZoneGeneration,[property:JsonPropertyName("of"),JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]long OwnerFencingToken,[property:JsonPropertyName("qv"),JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]long QueryVersion,[property:JsonPropertyName("ag")]long LegacyGeneration,[property:JsonPropertyName("e")]long Expiry);
}
