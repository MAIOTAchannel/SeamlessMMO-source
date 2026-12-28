using GatewayServer;
using StackExchange.Redis;
using System.Reflection;
using System.Text.RegularExpressions;

if (args is ["deadlines", var proxy, var direct, var flag])
{
    await DeadlineComparison.Run(proxy, direct, flag);
    return 0;
}

if (args is ["lua", var header])
{
    var source = File.ReadAllText(header);
    var assembly = typeof(RedisSessionOwnershipStore).Assembly;
    int matched = 0;
    foreach (Match group in Regex.Matches(source, @"namespace (\w+) \{(.*?)\n\}", RegexOptions.Singleline))
    {
        var name = group.Groups[1].Value switch
        {
            "Ghost" => "RedisGhostTopology",
            "Forward" => "RedisTargetedForwardConsumer",
            var other => other
        };
        var type = assembly.GetType("GatewayServer." + name, true)!;
        foreach (Match item in Regex.Matches(group.Groups[2].Value, """constexpr char (\w+)\[\] = R"lua\((.*?)\)lua";""", RegexOptions.Singleline))
        {
            var field = type.GetField(item.Groups[1].Value, BindingFlags.NonPublic | BindingFlags.Static);
            if (!Equals(field?.GetRawConstantValue(), item.Groups[2].Value))
                throw new InvalidOperationException(name + "." + item.Groups[1].Value);
            ++matched;
        }
    }
    Console.WriteLine($"{matched} compiled C# Lua constants match");
    return matched == 33 ? 0 : 1;
}
using var redis = ConnectionMultiplexer.Connect(args[0]);
var p = args[1];
var now = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(args[2])).UtcDateTime;
var duration = TimeSpan.FromMinutes(10);
if (args[3] == "wire")
{
    var sub = redis.GetSubscriber();
    var wire = new List<ChannelMessageQueue>();
    foreach (var suffix in new[]{"chat","party","guild"})
        wire.Add(sub.Subscribe(RedisChannel.Literal(p+":realtime:"+suffix)));
    File.WriteAllText(args[4],"ready");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    foreach (var queue in wire)
    {
        var message = await queue.ReadAsync(timeout.Token);
        Console.WriteLine(Convert.ToBase64String((byte[])message.Message!));
    }
    return 0;
}
if (args[3] == "faults")
{
    using var control = ConnectionMultiplexer.Connect(args[0] + ",allowAdmin=true");
    var owners = new RedisSessionOwnershipStore(redis,p);
    if (!owners.TryAcquire("fault", "gateway", 17, now, duration, out var first)) return 1;
    if (!owners.TryRenewPreservingZone("fault","gateway",first.FencingToken,now,duration,out _)) return 1;
    control.GetDatabase().Execute("SCRIPT","FLUSH","SYNC");
    if (!owners.TryRenewPreservingZone("fault","gateway",first.FencingToken,now,duration,out _)) return 1;
    control.GetDatabase().Execute("CLIENT","KILL","TYPE","normal","SKIPME","yes");
    var deadline=DateTime.UtcNow.AddSeconds(15);
    while (DateTime.UtcNow < deadline)
    {
        try
        {
            var seen=owners.Lookup("fault","gateway",now);
            if (seen.Status==SessionOwnershipStatus.OwnedBySelf && seen.Ownership.FencingToken==first.FencingToken)
            {
                Console.WriteLine($"{seen.Ownership.ZoneId} {first.FencingToken} {seen.Ownership.FencingToken}");
                return 0;
            }
        }
        catch (RedisException) { }
        Thread.Sleep(50);
    }
    return 1;
}
if(args[3] is "listen" or "publish")
{
    using var chat=new RedisRealtimeMessageBus(redis,p);
    using var party=new RedisPartyRealtimeBus(redis,p);
    using var guildBus=new RedisGuildRealtimeBus(redis,p);
    const string text="こんにちは + <test>";
    if(args[3]=="publish")
    {
        chat.Publish(new RealtimeChatEnvelope("m","gateway",ChatChannel.Global,"leader",1,"town",text));
        party.Publish(new PartyRealtimeEnvelope("m","gateway",PartyRealtimeKind.PartyChat,"p","leader","",1,text,["leader"]));
        guildBus.Publish(new GuildRealtimeEnvelope("m","gateway",GuildRealtimeKind.GuildChat,"g",1,"leader","",text));
        return 0;
    }
    File.WriteAllText(args[4],"ready");
    var deadline=DateTime.UtcNow.AddSeconds(10);
    bool c=false,pt=false,g=false;
    while(DateTime.UtcNow<deadline && !(c && pt && g))
    {
        chat.Drain(8,e=>c=e.Text==text && e.Channel==ChatChannel.Global);
        party.Drain(8,e=>pt=e.Text==text && e.AffectedUserIds.SequenceEqual(["leader"]));
        guildBus.Drain(8,e=>g=e.Text==text && e.Kind==GuildRealtimeKind.GuildChat);
        Thread.Sleep(5);
    }
    Console.WriteLine($"buses {(c?1:0)} {(pt?1:0)} {(g?1:0)}");
    return c && pt && g ? 0:1;
}
if(args[3] is "ghost-start" or "ghost-finish")
{
    var ghost=new RedisGhostTopology(redis,p);
    var epochs=new RedisGatewayZoneEpochStore(redis,p);
    if(!epochs.TryResolve(1,"one","zone",now,out var source) ||
       !epochs.TryResolve(2,"two","zone",now,out var target)) return 1;
    if(args[3]=="ghost-start")
    {
        var relay=ghost.TryAcquire(GhostLeaseRole.Relay,source.Zone,"gateway",duration);
        var delivery=ghost.TryAcquire(GhostLeaseRole.Delivery,target.Zone,"other",duration);
        if(relay==null || delivery==null) return 1;
        var e=new GhostBusEnvelope("update",GhostEnvelopeKind.Update,"gateway",1,"one",1,relay.FencingToken,
            2,"two",1,delivery.FencingToken,1,1,[255],DateTime.UtcNow,DateTime.UtcNow.AddMinutes(2));
        if(ghost.Publish(e).IsNull) return 1;
    }
    else
    {
        if(!ghost.TryGetLease(GhostLeaseRole.Relay,1,out var relay) || !ghost.TryGetLease(GhostLeaseRole.Delivery,2,out var delivery)) return 1;
        var rows=ghost.Read(2,"0-0",10);
        if(rows.Length!=1 || RedisGhostTopology.Parse(rows[0])?.Payload.Single()!=255 ||
            !ghost.TryRelease(relay!) || !ghost.TryRelease(delivery!)) return 1;
    }
    Console.WriteLine("ghost 1");
    return 0;
}
bool memory = args[3] == "memory";
if (memory)
{
    var directory = new InMemorySessionDirectory();
    GatewaySession Session(string id) => new() {SessionId=id, UserId="user", ClientPeer=null!};
    var a=Session("A"); var b=Session("a"); var c=Session("C");
    directory.Register(a); directory.Register(b);
    var before=directory.AllSessions;
    if(directory.TryUnregister("A",b) || !directory.TryUnregister("A",a)) return 1;
    directory.Register(c);
    if(!before.SequenceEqual([a,b]) || !directory.AllSessions.SequenceEqual([c,b])) return 1;
}
ISessionOwnershipStore ownership = memory ? new InMemorySessionOwnershipStore() : new RedisSessionOwnershipStore(redis,p);
IPlayerPresenceStore presence = memory ? new InMemoryPlayerPresenceStore(ownership) : new RedisPlayerPresenceStore(redis,p);
IChatRateLimitStore limits = memory ? new InMemoryChatRateLimitStore() : new RedisChatRateLimitStore(redis,p);
IGuildInviteStore invites = memory ? new InMemoryGuildInviteStore() : new RedisGuildInviteStore(redis,p);
IPartyStore parties = memory ? new InMemoryPartyStore() : new RedisPartyStore(redis,p);
var publisher = new RedisTargetedForwardPublisher(redis,p);
var consumer = new RedisTargetedForwardConsumer(redis,p,"gateway","reference");
var guilds = new InMemoryGuildStore();
var guild = guilds.TryCreateGuild("g","guild","leader");
if (!guild.Committed || guild.Guild!.Revision != 1) return 1;
if (!guilds.ReplaceGuild("g",null,2) || !guilds.RestoreGuild("g",guild.Guild,2)
    || guilds.ExportGuild("g").Guild!.Revision != 3) return 1;
const string auth="0689e8b1-4baa-486a-a2bf-25bbf5bfe884", op="62eaffd7-47cc-49dc-a736-7c1b0b7efdfa";
if (memory || args[3] == "acquire")
{
    if (!ownership.TryAcquire("shared","gateway",17,now,duration,out var owned)) return 1;
    if (!presence.TryUpsert(new PlayerPresence("leader","shared","gateway",owned.FencingToken,"zm","town",
        20,100,10,50,(CharacterClass)1,now+duration),now,duration)) return 1;
    if (!limits.TryConsume("leader",now,duration,1)) return 1;
    if (!invites.TryIssue("invitee","g","leader",now+duration,now,out var issued,out var old) || old != null) return 1;
    if (!invites.TryClaimAcceptance("invitee","g","leader",issued.Revision,auth,op,now,out _)) return 1;
    if (!parties.TryCreateParty("p","leader").Committed ||
        !parties.TrySaveInvite("invitee",new PartyInviteData("p","leader",now+duration),1,now,out _)) return 1;
    if (!memory) publisher.Publish(new TargetedForwardEnvelope("packet+あ<>","other","gateway","shared",owned.FencingToken,17,0,
        TargetedForwardKind.ReliableGameplay,[251,255],now),now);
    if (!memory) Console.WriteLine($"{owned.ZoneId} {owned.FencingToken} {issued.Revision}");
}
if (memory || args[3] == "continue")
{
    var current=ownership.Lookup("shared","gateway",now);
    if (current.Status != SessionOwnershipStatus.OwnedBySelf ||
        !ownership.TryRenewPreservingZone("shared","gateway",current.Ownership.FencingToken,now,duration,out var owned)) return 1;
    if(!presence.TryGet("leader",now,out var seen) || seen.SessionId!="shared" || seen.CurrentHealth!=20 ||
       !presence.TryRemove("leader","shared","gateway",owned.FencingToken)) return 1;
    if(limits.TryConsume("leader",now,duration,1)) return 1;
    if(!invites.TryGetPendingAcceptance("invitee",auth,op,out var claim) || !invites.TryCompleteAcceptance(claim)) return 1;
    if(!parties.TryConsumeInvite("invitee","p",1,now,out _) || !parties.TryAddMember("p",1,"invitee",4).Committed) return 1;
    int received=0;
    if(!memory && (consumer.Drain(4,now,e=>{if(e.Payload.SequenceEqual(new byte[]{251,255}))received++;return TargetedForwardDisposition.Accept;})!=1 ||
       received!=1) || !ownership.TryRelease("shared","gateway",owned.FencingToken)) return 1;
    Console.WriteLine($"{owned.ZoneId} {owned.FencingToken} {claim.InviteRevision}");
}
return 0;
