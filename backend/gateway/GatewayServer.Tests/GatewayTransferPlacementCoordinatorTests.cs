using System.Buffers.Binary;
using System.Text;
using Seamless.Progression;
using Seamless.ZoneTransfer;

namespace GatewayServer.Tests;

public sealed class GatewayTransferPlacementCoordinatorTests
{
    private static readonly byte[] Key=Enumerable.Range(1,32).Select(x=>(byte)x).ToArray();

    [Fact]
    public async Task PreparedDrainSwitchActivationAndVisitAreExactAndOrdered()
    {
        var transport=new FakeTransport();var c=new GatewayTransferPlacementCoordinator(transport,Key,2);var identity=Identity();var consumer=Consumer();
        Assert.True(c.TryBegin(identity,consumer,default)); await Wait(c,"Prepare","Ok");
        Assert.True(c.TryMarkDestinationReady(identity.TransferId,identity.Destination));Assert.True(c.TryMarkHandoffAcknowledged(identity.TransferId,identity.HandoffId,identity.HandoffPayloadHash));
        Assert.True(TryCreateDrainBegin(c,identity,out ZoneTransferDrainBegin2Packet begin));Assert.True(ZoneTransferOrchestrationCanonical.Verify(begin,Key));
        Assert.False(c.TryGetReadyToRetire(identity.TransferId,out _,out _));
        var ready=new ZoneTransferDrainReady2Packet{FinalEventSequence=9};ZoneTransferOrchestrationCanonical.Populate(ready,identity);ready.Mac=ZoneTransferOrchestrationCanonical.Sign(ready,Key);
        Assert.True(c.TryAcceptDrainReady(ready));Assert.True(c.TryBeginSwitch(identity.TransferId,consumer,default,out string switchHash));await Wait(c,"Switch","Ok");
        Assert.True(c.TryCreateCommit(identity.TransferId,out ZoneTransferCommit2Packet commit));Assert.Equal(switchHash,commit.SwitchInputHash);Assert.True(ZoneTransferOrchestrationCanonical.Verify(commit,Key));
        object peer=new(),registration=new();Guid reference=Guid.NewGuid();var authority=new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer,registration,reference,2,identity.Destination.ZoneId,identity.Destination.ZoneGeneration,identity.Destination.ZoneName,9);
        GatewayZoneEventRuntime.GatewayZoneEventAuthority currentAuthority=authority;
        using var runtime=new GatewayZoneEventRuntime(x=>x==currentAuthority,_=>currentAuthority,(_,_)=>true);ZoneAdmissionCommitted2Packet active=Commit(identity.Destination);Assert.True(runtime.TryCommitAccepted(active,authority,DateTime.UtcNow));
        GatewayZoneEventRuntime.ValidatedEventCompletion completed=await ValidatedVisit(runtime,identity,authority);
        Assert.True(c.TryMintVisitDurableProof(identity.TransferId,completed,out TransferVisitDurableProof proof));
        var rebound=new GatewayZoneEventRuntime.GatewayZoneEventAuthority(new object(),new object(),Guid.NewGuid(),3,identity.Destination.ZoneId,identity.Destination.ZoneGeneration,identity.Destination.ZoneName,10);
        currentAuthority=rebound;Assert.False(proof.IsCurrent);Assert.False(c.TryMintVisitDurableProof(identity.TransferId,completed,out _));Assert.False(c.TryAcceptVisitDurable(proof));
        GatewayZoneEventRuntime.ValidatedEventCompletion reboundCompletion=await ValidatedVisit(runtime,identity,rebound);
        Assert.True(c.TryMintVisitDurableProof(identity.TransferId,reboundCompletion,out proof));
        var foreign=new GatewayTransferPlacementCoordinator(new FakeTransport(),Key,1);Assert.False(foreign.TryAcceptVisitDurable(proof));
        Assert.True(c.TryAcceptVisitDurable(proof));Assert.False(c.TryAcceptVisitDurable(proof));Assert.False(c.TryGetReadyToRetire(identity.TransferId,out _,out _));
        var activated=new ZoneTransferActivated2Packet{FinalEventSequence=9,SwitchInputHash=switchHash,ActivationReceiptId=Id(40)};ZoneTransferOrchestrationCanonical.Populate(activated,identity);activated.Mac=ZoneTransferOrchestrationCanonical.Sign(activated,Key);
        Assert.True(c.TryAcceptActivated(activated));
        Assert.True(c.TryGetReadyToRetire(identity.TransferId,out ZoneTransferOrchestrationIdentity frozen,out long final));Assert.Equal(identity,frozen);Assert.Equal(9,final);
        Assert.True(runtime.TryRetireActive(active));Assert.False(proof.IsCurrent);
    }

    [Fact]
    public async Task BusyAndUnavailableRetryTheImmutableSwitchBody()
    {
        var t=new FakeTransport();t.SwitchOutcomes.Enqueue("Unavailable");t.SwitchOutcomes.Enqueue("Ok");var c=new GatewayTransferPlacementCoordinator(t,Key,1);var i=Identity();
        Assert.True(c.TryBegin(i,Consumer(),default));await Wait(c,"Prepare","Ok");Assert.True(c.TryMarkDestinationReady(i.TransferId,i.Destination));Assert.True(c.TryMarkHandoffAcknowledged(i.TransferId,i.HandoffId,i.HandoffPayloadHash));Assert.True(TryCreateDrainBegin(c,i,out _));
        var ready=new ZoneTransferDrainReady2Packet{FinalEventSequence=3};ZoneTransferOrchestrationCanonical.Populate(ready,i);ready.Mac=ZoneTransferOrchestrationCanonical.Sign(ready,Key);Assert.True(c.TryAcceptDrainReady(ready));
        Assert.True(c.TryBeginSwitch(i.TransferId,Consumer(),default,out string hash));await Wait(c,"Switch","Unavailable");Assert.True(c.TryRetry(i.TransferId,Consumer(),default));await Wait(c,"Switch","Ok");
        Assert.Equal(2,t.Switches.Count);Assert.Equal(hash,ZonePlacementSwitchCanonical.ComputeSha256(t.Switches[0]));Assert.Equal(hash,ZonePlacementSwitchCanonical.ComputeSha256(t.Switches[1]));
    }

    [Fact]
    public async Task CapacityConflictAndPostBeginAbortFailClosed()
    {
        var c=new GatewayTransferPlacementCoordinator(new FakeTransport(),Key,1);var first=Identity();Assert.True(c.TryBegin(first,Consumer(),default));await Wait(c,"Prepare","Ok");
        Assert.True(c.TryBegin(first.Copy(),Consumer(),default));Assert.False(c.TryBegin(Identity(2),Consumer(),default));
        Assert.True(c.TryMarkDestinationReady(first.TransferId,first.Destination));Assert.True(c.TryMarkHandoffAcknowledged(first.TransferId,first.HandoffId,first.HandoffPayloadHash));Assert.True(TryCreateDrainBegin(c,first,out _));
        Assert.False(c.TryAbortBeforeDrain(first.TransferId,Consumer()));Assert.True(c.TryMarkRecoveryRequired(first.TransferId));Assert.True(c.TryGetPhase(first.TransferId,out GatewayTransferPlacementPhase phase));Assert.Equal(GatewayTransferPlacementPhase.RecoveryRequired,phase);
    }

    [Fact]
    public async Task WrongReadyActivatedAndForgedVisitHaveNoEffect()
    {
        var c=new GatewayTransferPlacementCoordinator(new FakeTransport(),Key,1);var i=Identity();Assert.True(c.TryBegin(i,Consumer(),default));await Wait(c,"Prepare","Ok");Assert.True(c.TryMarkDestinationReady(i.TransferId,i.Destination));Assert.True(c.TryMarkHandoffAcknowledged(i.TransferId,i.HandoffId,i.HandoffPayloadHash));Assert.True(TryCreateDrainBegin(c,i,out _));
        var ready=new ZoneTransferDrainReady2Packet{FinalEventSequence=1};ZoneTransferOrchestrationCanonical.Populate(ready,i);ready.Mac=ZoneTransferOrchestrationCanonical.Sign(ready,Key);ready.SourceZoneName="forged";Assert.False(c.TryAcceptDrainReady(ready));
        Assert.False(c.TryAcceptVisitDurable(null));
    }

    [Fact]
    public async Task DrainBeginRejectsInvalidOrConflictingFrozenHandoffBeforePhaseMutation()
    {
        var c=new GatewayTransferPlacementCoordinator(new FakeTransport(),Key,1);ZoneTransferOrchestrationIdentity identity=Identity();
        Assert.True(c.TryBegin(identity,Consumer(),default));await Wait(c,"Prepare","Ok");
        Assert.True(c.TryMarkDestinationReady(identity.TransferId,identity.Destination));Assert.True(c.TryMarkHandoffAcknowledged(identity.TransferId,identity.HandoffId,identity.HandoffPayloadHash));
        ZoneTransferSkillHandoffPayload payload=Payload(identity);string encoded=payload.EncodeBase64(),mac=ZoneTransferHandoffSecret.Sign(payload,Key);
        Assert.False(c.TryCreateDrainBegin(identity.TransferId,string.Empty,encoded,mac,out _));
        Assert.False(c.TryCreateDrainBegin(identity.TransferId,Id(90),new string('A',ZoneTransferSkillHandoffPayload.MaximumEncodedLength+1),mac,out _));
        Assert.False(c.TryCreateDrainBegin(identity.TransferId,Id(90),encoded,new string('0',64),out _));
        ZoneTransferSkillHandoffPayload conflicting=Payload(Identity(2));
        Assert.False(c.TryCreateDrainBegin(identity.TransferId,Id(90),conflicting.EncodeBase64(),ZoneTransferHandoffSecret.Sign(conflicting,Key),out _));
        Assert.True(c.TryGetPhase(identity.TransferId,out GatewayTransferPlacementPhase phase));Assert.Equal(GatewayTransferPlacementPhase.Prepared,phase);
        Assert.True(c.TryCreateDrainBegin(identity.TransferId,Id(90),encoded,mac,out ZoneTransferDrainBegin2Packet begin));
        Assert.True(ZoneTransferOrchestrationCanonical.TryReadDrainBeginEvidence(begin,Key,out _,out _));
    }

    [Fact]
    public async Task PerZoneAndGlobalCapacityReleaseOnlyAfterExactCancelCompletionDrains()
    {
        var c=new GatewayTransferPlacementCoordinator(new FakeTransport(),Key,1,2);var first=Identity(0,6);var sameZone=Identity(1,6);var otherZone=Identity(2,7);
        Assert.True(c.TryBegin(first,Consumer(),default));Assert.False(c.TryBegin(sameZone,Consumer(),default));Assert.True(c.TryBegin(otherZone,Consumer(),default));Assert.False(c.TryBegin(Identity(3,8),Consumer(),default));
        await Wait(c,"Prepare","Ok");await Wait(c,"Prepare","Ok");
        Assert.True(c.TryAbortBeforeDrain(first.TransferId,Consumer()));
        Assert.False(c.TryBegin(sameZone,Consumer(),default));
        await Wait(c,"Cancel","Ok");Assert.True(c.TryBegin(sameZone,Consumer(),default));
    }

    [Fact]
    public async Task PreparedCancelRetriesBusyUnknownAndCanceledWithTheFrozenBody()
    {
        var transport=new FakeTransport();foreach(string outcome in new[]{"Busy","Unavailable","Canceled","Ok"})transport.CancelOutcomes.Enqueue(outcome);
        var c=new GatewayTransferPlacementCoordinator(transport,Key,1);var identity=Identity();
        Assert.True(c.TryBegin(identity,Consumer(),default));await Wait(c,"Prepare","Ok");Assert.True(c.TryAbortBeforeDrain(identity.TransferId,Consumer()));
        foreach(string outcome in new[]{"Busy","Unavailable","Canceled"}){await Wait(c,"Cancel",outcome);Assert.True(c.TryGetPhase(identity.TransferId,out GatewayTransferPlacementPhase phase));Assert.Equal(GatewayTransferPlacementPhase.CancelRetry,phase);Assert.True(c.TryRetry(identity.TransferId,Consumer(),default));}
        await Wait(c,"Cancel","Ok");Assert.Equal(4,transport.Cancels.Count);Assert.All(transport.Cancels,x=>AssertCancelEqual(transport.Cancels[0],x));Assert.Equal(0,c.Count);
    }

    [Fact]
    public async Task DefinitivePreparedCancelRejectionRequiresRecoveryAndRetainsCapacity()
    {
        var transport=new FakeTransport();transport.CancelOutcomes.Enqueue("InvalidInput");var c=new GatewayTransferPlacementCoordinator(transport,Key,1);var identity=Identity();
        Assert.True(c.TryBegin(identity,Consumer(),default));await Wait(c,"Prepare","Ok");Assert.True(c.TryAbortBeforeDrain(identity.TransferId,Consumer()));await Wait(c,"Cancel","InvalidInput");
        Assert.True(c.TryGetPhase(identity.TransferId,out GatewayTransferPlacementPhase phase));Assert.Equal(GatewayTransferPlacementPhase.RecoveryRequired,phase);Assert.False(c.TryRetry(identity.TransferId,Consumer(),default));Assert.Equal(1,c.Count);Assert.False(c.TryBegin(Identity(2),Consumer(),default));
    }

    private static async Task Wait(GatewayTransferPlacementCoordinator c,string operation,string outcome){for(int n=0;n<200;n++){if(c.TryDequeue(out GatewayTransferPlacementCompletion x)){Assert.Equal(operation,x.Operation);Assert.Equal(outcome,x.Outcome);return;}await Task.Delay(5);}throw new TimeoutException();}
    private static RemoteProgressConsumer Consumer()=>new("user",Id(10),11,12,Id(13),"gateway",14);
    private static ZoneTransferOrchestrationIdentity Identity(int offset=0,int destinationZone=6){string transfer=Id(1+offset*100),handoff=Id(2+offset*100);ZoneTransferAdmissionTuple source=Tuple("Initial","",3+offset*10,4),destination=Tuple("Transfer",transfer,5+offset*10,destinationZone);var payload=new ZoneTransferSkillHandoffPayload(handoff,transfer,source,destination,Array.Empty<ZoneTransferSkillCooldown>());return new(handoff,transfer,payload.PayloadHash(),source,destination);}
    private static bool TryCreateDrainBegin(GatewayTransferPlacementCoordinator coordinator,ZoneTransferOrchestrationIdentity identity,out ZoneTransferDrainBegin2Packet packet)
    {ZoneTransferSkillHandoffPayload payload=Payload(identity);return coordinator.TryCreateDrainBegin(identity.TransferId,Id(90),payload.EncodeBase64(),ZoneTransferHandoffSecret.Sign(payload,Key),out packet);}
    private static ZoneTransferSkillHandoffPayload Payload(ZoneTransferOrchestrationIdentity identity)=>new(identity.HandoffId,identity.TransferId,identity.Source,identity.Destination,Array.Empty<ZoneTransferSkillCooldown>());
    private static ZoneTransferAdmissionTuple Tuple(string purpose,string transfer,int placement,int zone)=>new(2,"session","user",Id(10),11,12,Id(13),"gateway",14,Id(placement),Id(zone),zone==4?"zone-a":"zone-b",15,Id(placement+20),purpose,transfer);
    private static ZoneAdmissionCommitted2Packet Commit(ZoneTransferAdmissionTuple t)=>new(){ProtocolVersion=t.ProtocolVersion,SessionId=t.SessionId,UserId=t.UserId,AuthSessionId=t.AuthSessionId,SessionEpoch=t.SessionEpoch,ConsumerEpoch=t.ConsumerEpoch,ConsumerClaimId=t.ConsumerClaimId,GatewayInstanceId=t.GatewayInstanceId,RoutingOwnerFencingToken=t.RoutingOwnerFencingToken,PlacementId=t.PlacementId,ZoneId=t.ZoneId,ZoneName=t.ZoneName,ZoneGeneration=t.ZoneGeneration,AdmissionAttemptId=t.AdmissionAttemptId,AdmissionPurpose=t.AdmissionPurpose,TransferId=t.TransferId};
    private static string Id(int n)=>$"00000000-0000-0000-0000-{n:000000000000}";

    private static async Task<GatewayZoneEventRuntime.ValidatedEventCompletion> ValidatedVisit(GatewayZoneEventRuntime runtime,ZoneTransferOrchestrationIdentity identity,GatewayZoneEventRuntime.GatewayZoneEventAuthority gatewayAuthority)
    {
        var authority=new TestAuthority(gatewayAuthority);using var bridge=new ZoneEventTransportBridge(authority,new TestLease(),new TestProgress(identity.Destination.UserId));
        byte[] bytes=VisitBytes(identity);var lease=new ZoneOutboxLeaseProof("holder","request",identity.Destination.ZoneId,identity.Destination.ZoneGeneration,identity.Destination.UserId,identity.Destination.SessionEpoch,identity.Destination.PlacementId,"Active",3,DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
        var transportAuthority=new ZoneEventTransportAuthority(gatewayAuthority.Peer,gatewayAuthority.RegisteredZone,gatewayAuthority.RegistrationReference.ToString("D"),gatewayAuthority.ConnectionAttempt,gatewayAuthority.ZoneManagerId,gatewayAuthority.ZoneGeneration,false,gatewayAuthority.HostGeneration);
        Assert.Equal(ZoneEventTransportAdmission.Started,bridge.TryBegin(new ZoneEventTransportRequest(Id(70),transportAuthority,lease,bytes)));
        ZoneEventTransportCompletion completion=await Completion(bridge);Assert.True(runtime.TryValidateCompletedEvent(completion,gatewayAuthority,out GatewayZoneEventRuntime.ValidatedEventCompletion? validated));
        ZoneEventTransportSource source=completion.Source;source.SavedBytes[0]^=1;var substituted=new ZoneEventTransportCompletion(completion.Ack,completion.Response,source,()=>true,()=>{});
        Assert.False(runtime.TryValidateCompletedEvent(substituted,gatewayAuthority,out _));substituted.Dispose();completion.Dispose();return validated!;
    }

    private static async Task<ZoneEventTransportCompletion> Completion(ZoneEventTransportBridge bridge){for(int i=0;i<200;i++){if(bridge.TryDequeue(out ZoneEventTransportCompletion? value))return value!;await Task.Delay(5);}throw new TimeoutException();}
    private static byte[] VisitBytes(ZoneTransferOrchestrationIdentity identity)
    {
        using var stream=new MemoryStream();
        void Int32(int value){byte[] buffer=new byte[4];BinaryPrimitives.WriteInt32BigEndian(buffer,value);stream.Write(buffer);}void Int64(long value){byte[] buffer=new byte[8];BinaryPrimitives.WriteInt64BigEndian(buffer,value);stream.Write(buffer);}void Text(string value){byte[] bytes=Encoding.UTF8.GetBytes(value);Int32(bytes.Length);stream.Write(bytes);}
        Int32(0x5A504556);stream.WriteByte(1);Int32(2);stream.WriteByte(2);Text(identity.TransferId);Text(identity.Destination.UserId);Int64(identity.Destination.SessionEpoch);Text(identity.Destination.PlacementId);Int64(1);Text(identity.Destination.ZoneId);Text(identity.TransferId);Text(string.Empty);return stream.ToArray();
    }

    private static void AssertCancelEqual(PreparedPlacementCancelRequest expected,PreparedPlacementCancelRequest actual)
    {Assert.Equal(expected.ProtocolVersion,actual.ProtocolVersion);Assert.Equal(expected.UserId,actual.UserId);Assert.Equal(expected.SessionEpoch,actual.SessionEpoch);Assert.Equal(expected.AuthSessionId,actual.AuthSessionId);Assert.Equal(expected.ConsumerEpoch,actual.ConsumerEpoch);Assert.Equal(expected.ConsumerClaimId,actual.ConsumerClaimId);Assert.Equal(expected.GatewayInstanceId,actual.GatewayInstanceId);Assert.Equal(expected.RoutingOwnerFencingToken,actual.RoutingOwnerFencingToken);Assert.Equal(expected.PlacementId,actual.PlacementId);Assert.Equal(expected.ZoneId,actual.ZoneId);}

    private sealed class TestAuthority(GatewayZoneEventRuntime.GatewayZoneEventAuthority current):IZoneEventTransportAuthority
    {public bool IsCurrent(ZoneEventTransportAuthority value)=>ReferenceEquals(value.RegisteredPeer,current.Peer)&&ReferenceEquals(value.RegisteredZone,current.RegisteredZone)&&value.ZoneReference==current.RegistrationReference.ToString("D")&&value.ConnectionAttempt==current.ConnectionAttempt&&value.CurrentZoneId==current.ZoneManagerId&&value.RegistryGeneration==current.ZoneGeneration&&value.HostGeneration==current.HostGeneration;}
    private sealed class TestLease:IZoneEventLeaseValidator{public Task<bool> ValidateAsync(ZoneOutboxLeaseProof proof,CancellationToken ct)=>Task.FromResult(true);}
    private sealed class TestProgress(string userId):IZoneEventProgressTransport
    {
        public Task<ProgressServerEventResponse> ExecuteAsync(byte[] bytes,string zoneId,CancellationToken ct)
        {Assert.True(ZoneProgressEventDecoder.TryDecode(bytes,out ProgressServerEventEnvelope envelope));return Task.FromResult(new ProgressServerEventResponse{Outcome="NoChange",Recorded=true,EventId=envelope.EventId,ProgressRevision=1,ChangedDomains=[],Player=Player(userId)});}
        private static PlayerSnapshot Player(string user)=>new(){UserId=user,CatalogVersion=1,CatalogFingerprint="catalog",ProgressRevision=1,Gold=0,Inventory=[],Equipment=[],DiscoveredItems=[],Status=new ProgressStatusSnapshot{Level=1,Experience=0,UnspentSkillPoints=0,CharacterClass=0},ClaimedExperience=0,Quests=[],LearnedSkillIds=[],SkillLoadout=[],EnemyKills=[]};
    }

    private sealed class FakeTransport:IRemoteZonePlacementTransport
    {
        internal Queue<string> SwitchOutcomes{get;}=new();internal Queue<string> CancelOutcomes{get;}=new();internal List<ZonePlacementSwitchRequest> Switches{get;}=[];internal List<PreparedPlacementCancelRequest> Cancels{get;}=[];
        public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest r,CancellationToken _)=>Task.FromResult(new ZonePlacementResponse{Outcome="Ok",PlacementId=r.PlacementId});
        public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest r,CancellationToken _)=>throw new InvalidOperationException();
        public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest r,CancellationToken _){Cancels.Add(new PreparedPlacementCancelRequest{ProtocolVersion=r.ProtocolVersion,UserId=r.UserId,SessionEpoch=r.SessionEpoch,AuthSessionId=r.AuthSessionId,ConsumerEpoch=r.ConsumerEpoch,ConsumerClaimId=r.ConsumerClaimId,GatewayInstanceId=r.GatewayInstanceId,RoutingOwnerFencingToken=r.RoutingOwnerFencingToken,PlacementId=r.PlacementId,ZoneId=r.ZoneId});string outcome=CancelOutcomes.TryDequeue(out string? x)?x:"Ok";if(outcome=="Canceled")throw new OperationCanceledException();return Task.FromResult(new ZonePlacementResponse{Outcome=outcome,PlacementId=r.PlacementId});}
        public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest r,CancellationToken _)=>throw new InvalidOperationException();
        public Task<ZonePlacementResponse> SwitchAsync(ZonePlacementSwitchRequest r,CancellationToken _){Switches.Add(ZonePlacementSwitchCanonical.Copy(r));return Task.FromResult(new ZonePlacementResponse{Outcome=SwitchOutcomes.TryDequeue(out string? x)?x:"Ok",PlacementId=r.Destination.PlacementId});}
    }
}
