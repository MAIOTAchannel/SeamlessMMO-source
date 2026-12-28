using GatewayServer;
using StackExchange.Redis;

namespace GatewayServer.Tests;

[Collection(RedisCollection.Name)]
public sealed class RedisGhostTopologyTests
{
    private readonly RedisContainerFixture _fixture;
    public RedisGhostTopologyTests(RedisContainerFixture fixture)=>_fixture=fixture;
    public static IEnumerable<object[]> RedisCases(){if(DockerAvailability.IsAvailable)yield return [true];}

    [Theory,MemberData(nameof(RedisCases))]
    public async Task LeasesCompeteFailOverAndFenceOldOwner(bool docker)
    {
        Assert.True(docker); string prefix=Prefix();
        using ConnectionMultiplexer a=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer b=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(a,prefix,7,"zone-a",10);PutZone(a,prefix,8,"zone-b",11);
        var first=new RedisGhostTopology(a,prefix); var second=new RedisGhostTopology(b,prefix);
        var zone=new GhostZoneEpoch(7,"zone-a",10); TimeSpan ttl=TimeSpan.FromMilliseconds(150);
        GhostTopologyLease lease=Assert.IsType<GhostTopologyLease>(first.TryAcquire(GhostLeaseRole.Relay,zone,"gateway-a",ttl));
        Assert.Null(second.TryAcquire(GhostLeaseRole.Relay,zone,"gateway-b",ttl));
        var deliveryZone=new GhostZoneEpoch(8,"zone-b",11);
        GhostTopologyLease deliveryLease=Assert.IsType<GhostTopologyLease>(first.TryAcquire(GhostLeaseRole.Delivery,deliveryZone,"gateway-a",ttl));
        Assert.Null(second.TryAcquire(GhostLeaseRole.Delivery,deliveryZone,"gateway-b",ttl));
        await Task.Delay(220);
        GhostTopologyLease failover=Assert.IsType<GhostTopologyLease>(second.TryAcquire(GhostLeaseRole.Relay,zone,"gateway-b",ttl));
        GhostTopologyLease deliveryFailover=Assert.IsType<GhostTopologyLease>(second.TryAcquire(GhostLeaseRole.Delivery,deliveryZone,"gateway-b",ttl));
        Assert.True(failover.FencingToken>lease.FencingToken);
        Assert.True(deliveryFailover.FencingToken>deliveryLease.FencingToken);
        Assert.Null(first.TryRenew(lease,ttl)); Assert.False(first.TryRelease(lease));
    }

    [Theory,MemberData(nameof(RedisCases))]
    public async Task ConcurrentAcquireHasExactlyOneOwner(bool docker)
    {
        Assert.True(docker); string prefix=Prefix();
        using ConnectionMultiplexer a=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer b=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(a,prefix,7,"zone",10);
        var first=new RedisGhostTopology(a,prefix); var second=new RedisGhostTopology(b,prefix);
        var zone=new GhostZoneEpoch(7,"zone",10); using var barrier=new Barrier(2);
        Task<GhostTopologyLease?> one=Task.Run(()=>{barrier.SignalAndWait();return first.TryAcquire(GhostLeaseRole.Relay,zone,"gateway-a",TimeSpan.FromSeconds(2));});
        Task<GhostTopologyLease?> two=Task.Run(()=>{barrier.SignalAndWait();return second.TryAcquire(GhostLeaseRole.Relay,zone,"gateway-b",TimeSpan.FromSeconds(2));});
        GhostTopologyLease?[] results=await Task.WhenAll(one,two);
        Assert.Single(results,x=>x is not null);
    }

    [Theory,MemberData(nameof(RedisCases))]
    public void AuthorityTupleChangePreemptsActiveLeaseWithoutGenerationOrdering(bool docker)
    {
        Assert.True(docker); string prefix=Prefix();
        using ConnectionMultiplexer a=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer b=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(a,prefix,8,"manager-a",500);
        var first=new RedisGhostTopology(a,prefix);var second=new RedisGhostTopology(b,prefix);TimeSpan ttl=TimeSpan.FromSeconds(2);
        GhostTopologyLease oldLease=Assert.IsType<GhostTopologyLease>(first.TryAcquire(GhostLeaseRole.Delivery,new GhostZoneEpoch(8,"manager-a",500),"gateway-a",ttl));
        Assert.Null(second.TryAcquire(GhostLeaseRole.Delivery,new GhostZoneEpoch(8,"manager-a",500),"gateway-b",ttl));
        PutZone(a,prefix,8,"manager-a",3);
        GhostTopologyLease current=Assert.IsType<GhostTopologyLease>(second.TryAcquire(GhostLeaseRole.Delivery,new GhostZoneEpoch(8,"manager-a",3),"gateway-b",ttl));
        Assert.True(current.FencingToken>oldLease.FencingToken);
        Assert.Null(first.TryRenew(oldLease,ttl));Assert.False(first.TryRelease(oldLease));
    }

    [Theory,MemberData(nameof(RedisCases))]
    public void OldZoneGenerationAndOldPublishFencesAreRejected(bool docker)
    {
        Assert.True(docker); string prefix=Prefix();
        using ConnectionMultiplexer a=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer b=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(a,prefix,7,"source",10);PutZone(a,prefix,8,"target",20);
        var first=new RedisGhostTopology(a,prefix); var second=new RedisGhostTopology(b,prefix);
        TimeSpan ttl=TimeSpan.FromSeconds(3);
        var source=new GhostZoneEpoch(7,"source",10); var target=new GhostZoneEpoch(8,"target",20);
        GhostTopologyLease oldRelay=Assert.IsType<GhostTopologyLease>(first.TryAcquire(GhostLeaseRole.Relay,source,"gateway-a",ttl));
        GhostTopologyLease oldDelivery=Assert.IsType<GhostTopologyLease>(second.TryAcquire(GhostLeaseRole.Delivery,target,"gateway-b",ttl));
        Assert.Null(second.TryAcquire(GhostLeaseRole.Relay,new GhostZoneEpoch(7,"old",9),"gateway-c",ttl));
        Assert.True(first.TryRelease(oldRelay)); Assert.True(second.TryRelease(oldDelivery));
        GhostTopologyLease relay=Assert.IsType<GhostTopologyLease>(first.TryAcquire(GhostLeaseRole.Relay,source,"gateway-a",ttl));
        GhostTopologyLease delivery=Assert.IsType<GhostTopologyLease>(second.TryAcquire(GhostLeaseRole.Delivery,target,"gateway-b",ttl));
        Assert.False(first.TryRelease(oldRelay));
        RedisValue id=first.Publish(Envelope(relay,delivery,"m1")); Assert.False(id.IsNull);
        Assert.Single(second.Read(8,"0-0",10));
        Assert.Empty(new RedisGhostTopology(b,prefix+"-isolated").Read(8,"0-0",10));
        Assert.Throws<InvalidOperationException>(()=>first.Publish(Envelope(oldRelay,delivery,"m2")));
        Assert.Throws<InvalidOperationException>(()=>first.Publish(Envelope(relay,oldDelivery,"m3")));
    }

    [Theory,MemberData(nameof(RedisCases))]
    public void SnapshotRequestsUseASeparateDeduplicatedControlStream(bool docker)
    {
        Assert.True(docker);string prefix=Prefix();
        using ConnectionMultiplexer a=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        using ConnectionMultiplexer b=ConnectionMultiplexer.Connect(_fixture.ConnectionString);
        PutZone(a,prefix,7,"source",10);PutZone(a,prefix,8,"target",20);
        var sourceTopology=new RedisGhostTopology(a,prefix);var targetTopology=new RedisGhostTopology(b,prefix);
        GhostTopologyLease source=Assert.IsType<GhostTopologyLease>(sourceTopology.TryAcquire(GhostLeaseRole.Relay,new GhostZoneEpoch(7,"source",10),"gateway-a",TimeSpan.FromSeconds(3)));
        GhostTopologyLease delivery=Assert.IsType<GhostTopologyLease>(targetTopology.TryAcquire(GhostLeaseRole.Delivery,new GhostZoneEpoch(8,"target",20),"gateway-b",TimeSpan.FromSeconds(3)));
        GhostBusEnvelope request=Envelope(source,delivery,"request",GhostEnvelopeKind.SnapshotRequest,100,1,DateTime.UtcNow);

        Assert.True(targetTopology.TryPublishSnapshotRequest(request,delivery,TimeSpan.FromSeconds(1)));
        Assert.False(targetTopology.TryPublishSnapshotRequest(request with{MessageId="duplicate"},delivery,TimeSpan.FromSeconds(1)));
        StreamEntry control=Assert.Single(sourceTopology.ReadControl(7,"0-0",10));
        Assert.Equal("request",RedisGhostTopology.Parse(control)!.MessageId);
        Assert.Empty(targetTopology.Read(8,"0-0",10));
    }

    [Fact]
    public void RouterRejectsSelfDuplicateExpiryAndOldFences()
    {
        DateTime now=DateTime.UtcNow; (GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);
        var router=new GhostRelayRouter("gateway-b"); int applied=0;
        GhostBusEnvelope valid=Envelope(source,delivery,"m1",now:now);
        Assert.Equal(GhostRouteResult.Applied,router.Route(valid,source,delivery,now,_=>{applied++;return true;}));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(valid,source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(valid with{MessageId="self",SourceGatewayId="gateway-b"},source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(valid with{MessageId="expired",ExpiresUtc=now.AddTicks(-1)},source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(valid with{MessageId="old",SourceRelayFence=source.FencingToken-1},source,delivery,now,_=>true));
        Assert.Equal(1,applied);
    }

    [Fact]
    public void RouterAllowsSameGatewayToOwnRelayAndDelivery()
    {
        DateTime now=DateTime.UtcNow;
        var source=new GhostTopologyLease(GhostLeaseRole.Relay,new GhostZoneEpoch(7,"source",10),"gateway-a",11,now.AddMinutes(1));
        var delivery=new GhostTopologyLease(GhostLeaseRole.Delivery,new GhostZoneEpoch(8,"target",20),"gateway-a",12,now.AddMinutes(1));
        var router=new GhostRelayRouter("gateway-a");int applied=0;
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"same-gateway",now:now),source,delivery,now,_=>{applied++;return true;}));
        Assert.Equal(1,applied);
    }

    [Fact]
    public void SnapshotAppliesOnlyOnMatchingEndAndInterruptedSnapshotIsDiscarded()
    {
        DateTime now=DateTime.UtcNow; (GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);
        var router=new GhostRelayRouter("gateway-b"); var batches=new List<IReadOnlyList<GhostBusEnvelope>>();
        GhostBusEnvelope seed=Envelope(source,delivery,"begin",GhostEnvelopeKind.SnapshotBegin,100,1,now);
        Assert.Equal(GhostRouteResult.Buffered,router.Route(seed,source,delivery,now,b=>{batches.Add(b);return true;}));
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"u1",GhostEnvelopeKind.Update,100,2,now),source,delivery,now,b=>true));
        Assert.Empty(batches);
        Assert.Equal(GhostRouteResult.Desynchronized,router.Route(Envelope(source,delivery,"bad-end",GhostEnvelopeKind.SnapshotEnd,101,3,now),source,delivery,now,b=>true));
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"replacement",GhostEnvelopeKind.SnapshotBegin,200,1,now),source,delivery,now,b=>true));
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"u2",GhostEnvelopeKind.Update,200,2,now),source,delivery,now,b=>true));
        GhostBusEnvelope end=Envelope(source,delivery,"end",GhostEnvelopeKind.SnapshotEnd,200,3,now);
        Assert.Equal(GhostRouteResult.Retry,router.Route(end,source,delivery,now,b=>false));
        Assert.Empty(batches);
        Assert.Equal(GhostRouteResult.Applied,router.Route(end,source,delivery,now,b=>{batches.Add(b);return true;}));
        Assert.Single(batches); Assert.Single(batches[0]); Assert.Equal("u2",batches[0][0].MessageId);
    }

    [Fact]
    public void SnapshotTimeoutAndIdentityMismatchRequireANewBegin()
    {
        DateTime now=DateTime.UtcNow;(GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);var router=new GhostRelayRouter("gateway-b");int applied=0;
        GhostBusEnvelope begin=Envelope(source,delivery,"begin",GhostEnvelopeKind.SnapshotBegin,100,1,now) with{ExpiresUtc=now.AddSeconds(1)};
        Assert.Equal(GhostRouteResult.Buffered,router.Route(begin,source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Desynchronized,router.Route(Envelope(source,delivery,"late",GhostEnvelopeKind.Update,100,2,now.AddSeconds(2)),source,delivery,now.AddSeconds(2),_=>{applied++;return true;}));
        Assert.Equal(0,applied);
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"restart",GhostEnvelopeKind.SnapshotBegin,101,1,now.AddSeconds(2)),source,delivery,now.AddSeconds(2),_=>true));
        GhostTopologyLease newerSource=source with{Zone=source.Zone with{Generation=11},FencingToken=12};
        Assert.Equal(GhostRouteResult.Desynchronized,router.Route(Envelope(newerSource,delivery,"mixed",GhostEnvelopeKind.Update,101,2,now.AddSeconds(2)),newerSource,delivery,now.AddSeconds(2),_=>true));
        Assert.Equal(GhostRouteResult.Desynchronized,router.Route(Envelope(newerSource,delivery,"blocked",GhostEnvelopeKind.Update,102,1,now.AddSeconds(2)),newerSource,delivery,now.AddSeconds(2),_=>true));
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(newerSource,delivery,"new-begin",GhostEnvelopeKind.SnapshotBegin,102,1,now.AddSeconds(2)),newerSource,delivery,now.AddSeconds(2),_=>true));
    }

    [Fact]
    public void StandaloneOrderingRemoveTombstoneAndSnapshotControlAreSeparated()
    {
        DateTime now=DateTime.UtcNow;(GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);var router=new GhostRelayRouter("gateway-b");int gameplay=0;int controls=0;
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"u2",sequence:2,now:now),source,delivery,now,_=>{gameplay++;return true;}));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(Envelope(source,delivery,"u1",sequence:1,now:now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"remove",GhostEnvelopeKind.Remove,1,3,now),source,delivery,now,_=>{gameplay++;return true;}));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(Envelope(source,delivery,"resurrect",sequence:4,now:now),source,delivery,now,_=>true));
        GhostBusEnvelope request=Envelope(source,delivery,"request",GhostEnvelopeKind.SnapshotRequest,2,1,now);
        Assert.Equal(GhostRouteResult.Control,router.Route(request,source,delivery,now,_=>{gameplay++;return true;},_=>{controls++;return true;}));
        Assert.Equal(2,gameplay);Assert.Equal(1,controls);
    }

    [Fact]
    public void EnvelopeValidationRejectsInvalidStreamKindPayloadAndLifetime()
    {
        DateTime now=DateTime.UtcNow;(GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);
        GhostBusEnvelope valid=Envelope(source,delivery,"valid",now:now);
        Assert.True(GhostEnvelopeValidator.IsValid(valid,now,64*1024));
        Assert.False(GhostEnvelopeValidator.IsValid(valid with{StreamGeneration=0},now,64*1024));
        Assert.False(GhostEnvelopeValidator.IsValid(valid with{StreamSequence=0},now,64*1024));
        Assert.False(GhostEnvelopeValidator.IsValid(valid with{MessageId=" bad"},now,64*1024));
        Assert.False(GhostEnvelopeValidator.IsValid(valid with{Kind=GhostEnvelopeKind.SnapshotBegin},now,64*1024));
        Assert.False(GhostEnvelopeValidator.IsValid(valid with{ExpiresUtc=valid.CreatedUtc},now,64*1024));
        Assert.False(GhostEnvelopeValidator.IsValid(valid with{Payload=new byte[65*1024]},now,64*1024));
    }

    [Fact]
    public void StandaloneSequenceUsesUnsignedHalfRangeAcrossWrap()
    {
        DateTime now=DateTime.UtcNow;(GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);var router=new GhostRelayRouter("gateway-b");
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"max",sequence:ulong.MaxValue,now:now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"wrapped",sequence:1,now:now),source,delivery,now,_=>true));
    }

    [Fact]
    public void PendingSnapshotRejectsStaleBeginAndUsesWrapAwareBeginReplacement()
    {
        DateTime now=DateTime.UtcNow;(GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);var router=new GhostRelayRouter("gateway-b");var applied=new List<IReadOnlyList<GhostBusEnvelope>>();
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"begin",GhostEnvelopeKind.SnapshotBegin,100,10,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"update",GhostEnvelopeKind.Update,100,11,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(Envelope(source,delivery,"older",GhostEnvelopeKind.SnapshotBegin,100,9,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(Envelope(source,delivery,"same",GhostEnvelopeKind.SnapshotBegin,100,10,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"end",GhostEnvelopeKind.SnapshotEnd,100,12,now),source,delivery,now,b=>{applied.Add(b);return true;}));
        Assert.Single(applied);Assert.Single(applied[0]);Assert.Equal("update",applied[0][0].MessageId);

        var wrapped=new GhostRelayRouter("gateway-b");
        Assert.Equal(GhostRouteResult.Buffered,wrapped.Route(Envelope(source,delivery,"max-begin",GhostEnvelopeKind.SnapshotBegin,200,ulong.MaxValue,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Buffered,wrapped.Route(Envelope(source,delivery,"wrapped-begin",GhostEnvelopeKind.SnapshotBegin,200,1,now),source,delivery,now,_=>true));
    }

    [Fact]
    public void PendingSnapshotRejectsOlderGenerationAndPreservesBufferedItems()
    {
        DateTime now=DateTime.UtcNow;(GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);var router=new GhostRelayRouter("gateway-b");var applied=new List<IReadOnlyList<GhostBusEnvelope>>();
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"begin-200",GhostEnvelopeKind.SnapshotBegin,200,10,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"update-200",GhostEnvelopeKind.Update,200,11,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Rejected,router.Route(Envelope(source,delivery,"old-begin",GhostEnvelopeKind.SnapshotBegin,199,12,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"end-200",GhostEnvelopeKind.SnapshotEnd,200,12,now),source,delivery,now,b=>{applied.Add(b);return true;}));
        Assert.Single(applied);Assert.Single(applied[0]);Assert.Equal("update-200",applied[0][0].MessageId);
    }

    [Fact]
    public void NewLeaseFenceCanRestartStreamGenerationWithoutNumericOrdering()
    {
        DateTime now=DateTime.UtcNow;(GhostTopologyLease source,GhostTopologyLease delivery)=Leases(now);
        var router=new GhostRelayRouter("gateway-b");
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(source,delivery,"old-begin",GhostEnvelopeKind.SnapshotBegin,500,1,now),source,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(source,delivery,"old-end",GhostEnvelopeKind.SnapshotEnd,500,2,now),source,delivery,now,_=>true));
        GhostTopologyLease newSource=source with{FencingToken=source.FencingToken+1};
        Assert.Equal(GhostRouteResult.Buffered,router.Route(Envelope(newSource,delivery,"new-begin",GhostEnvelopeKind.SnapshotBegin,3,1,now),newSource,delivery,now,_=>true));
        Assert.Equal(GhostRouteResult.Applied,router.Route(Envelope(newSource,delivery,"new-end",GhostEnvelopeKind.SnapshotEnd,3,2,now),newSource,delivery,now,_=>true));
    }

    private static (GhostTopologyLease,GhostTopologyLease) Leases(DateTime now)
    { var s=new GhostTopologyLease(GhostLeaseRole.Relay,new GhostZoneEpoch(7,"source",10),"gateway-a",11,now.AddMinutes(1)); var d=new GhostTopologyLease(GhostLeaseRole.Delivery,new GhostZoneEpoch(8,"target",20),"gateway-b",12,now.AddMinutes(1)); return(s,d); }
    private static GhostBusEnvelope Envelope(GhostTopologyLease s,GhostTopologyLease d,string id,GhostEnvelopeKind kind=GhostEnvelopeKind.Update,ulong generation=1,ulong sequence=1,DateTime? now=null)
    { DateTime t=now??DateTime.UtcNow; byte[] payload=kind is GhostEnvelopeKind.Update or GhostEnvelopeKind.Remove?[1]:[]; return new GhostBusEnvelope(id,kind,s.GatewayId,s.Zone.ZoneId,s.Zone.ZoneManagerId,s.Zone.Generation,s.FencingToken,d.Zone.ZoneId,d.Zone.ZoneManagerId,d.Zone.Generation,d.FencingToken,generation,sequence,payload,t,t.AddMinutes(1)); }
    private static string Prefix()=>"ghost-topology-it-"+Guid.NewGuid().ToString("N");
    private static void PutZone(ConnectionMultiplexer connection,string prefix,int zoneId,string managerId,long generation)
    {
        long expiry=new DateTimeOffset(DateTime.UtcNow.AddMinutes(1)).ToUnixTimeMilliseconds();
        byte[] json=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new{id=managerId,z=zoneId,g=generation,e=expiry});
        connection.GetDatabase().HashSet(prefix+":{zone-registry}:zones",managerId,json);
    }
}
