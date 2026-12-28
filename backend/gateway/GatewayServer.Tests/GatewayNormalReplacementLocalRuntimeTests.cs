using System.Text;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class GatewayNormalReplacementLocalRuntimeTests
{
    [Fact]
    public async Task CleanupExceptionRetriesOnlyRemainingSessionDetachAndKeepsOwnerBoundProof()
        => await VerifyCleanupRetry(disconnect: false);

    [Fact]
    public async Task DisconnectCleanupRetiresConsumerAfterDrainAndAppliedWithoutSuccessor()
        => await VerifyCleanupRetry(disconnect: true);

    private static async Task VerifyCleanupRetry(bool disconnect)
    {
        const string auth="00000000-0000-0000-0000-000000000011", claim="00000000-0000-0000-0000-000000000012";
        const string zone="00000000-0000-0000-0000-000000000013", attemptId="00000000-0000-0000-0000-000000000014";
        var progress=new RemoteProgressCoordinator(new NormalTransport());
        RemoteProgressConsumer consumer=(await progress.AdmitAsync(new("alice",auth,claim,"gateway-a",7,1,"catalog"),default)).Consumer!.Value;
        var placementTransport=new PlacementTransport(); using var placements=new RemoteZonePlacementAdmissionBridge(placementTransport,1);
        Assert.True(placements.TryCreateAttempt(consumer,zone,9,"forest",false,out RemoteZonePlacementAttempt? prepare));
        Assert.True(placements.TryBegin(prepare!,default)); placements.ReleaseCompletion(await Wait(placements));
        Assert.True(placements.TryCreateAttempt(consumer,zone,9,"forest",false,out RemoteZonePlacementAttempt? activate));
        Assert.True(placements.TryBegin(activate!,default)); placements.ReleaseCompletion(await Wait(placements)); Assert.True(placements.TryMarkZoneReady(activate!));
        object peer=new(), registered=new(); Guid registration=Guid.NewGuid();
        GatewayZoneEventRuntime.GatewayZoneEventAuthority? current=null;
        using var events=new GatewayZoneEventRuntime(a=>ReferenceEquals(a,current),_=>current,(_,_)=>true,()=>0,1,1);
        current=new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer,registered,registration,1,zone,9,"forest",1);
        var commit=new ZoneAdmissionCommitted2Packet { SessionId="old-session",UserId="alice",AuthSessionId=auth,SessionEpoch=consumer.SessionEpoch,
            ConsumerEpoch=consumer.ConsumerEpoch,ConsumerClaimId=consumer.ConsumerClaimId,GatewayInstanceId=consumer.GatewayInstanceId,
            RoutingOwnerFencingToken=consumer.RoutingOwnerFencingToken,PlacementId=prepare!.PlacementId,ZoneId=zone,ZoneName="forest",ZoneGeneration=9,
            AdmissionAttemptId=attemptId,AdmissionPurpose="Initial",TransferId=string.Empty };
        Assert.True(events.TryCommitAccepted(commit,current,DateTime.UtcNow));
        Assert.True(events.TryRetire(CommitReceipt(commit),current));
        var source=new GatewayZoneEventRuntime.ActiveAdmissionSnapshot(commit.SessionId,commit.UserId,commit.AuthSessionId,commit.SessionEpoch,
            commit.ConsumerEpoch,commit.ConsumerClaimId,commit.GatewayInstanceId,commit.RoutingOwnerFencingToken,commit.PlacementId,commit.ZoneId,
            commit.ZoneName,commit.ZoneGeneration,commit.AdmissionAttemptId,commit.AdmissionPurpose,commit.TransferId,peer);
        using var gather=new GatewayGatherPermitCoordinator(new PermitTransport(),new PermitControl(),progress,new(1,1),()=>0);
        object frozenSession=new(); int detachCalls=0;
        using var local=new GatewayNormalReplacementLocalRuntime(gather,placements,events,_=>
        { detachCalls++; if(detachCalls==1) throw new InvalidOperationException("injected"); },1);
        var control=new ReplacementControl(events,commit);
        using var replacements=new GatewayNormalReplacementCoordinator(gather,placements,control,local,new(1,1),()=>0);
        var authority=new GatewayNormalReplacementZoneAuthority(zone,"forest",9,peer);
        string retirementId;
        Assert.Equal(GatewayNormalReplacementBeginResult.Started, disconnect
            ? replacements.TryBeginDisconnect(source, authority, frozenSession, out retirementId)
            : replacements.TryBegin(source,authority,
                new GatewayNormalReplacementIncoming("incoming","alice","00000000-0000-0000-0000-000000000019","forest",new object()),
                frozenSession,out retirementId));
        replacements.Tick();
        Assert.Single(control.Begins);
        Assert.True(replacements.OnCloseReady(new GatewayNormalCloseReady(source,retirementId,17),authority));
        Assert.True(replacements.TryHandlePlacementCompletion(await Wait(placements)));
        replacements.Tick();
        ZoneSourceRetireReceipt2Packet receipt=Receipt(Assert.Single(control.Retires));

        Assert.False(replacements.OnSourceRetireReceipt(receipt,authority));
        Assert.True(events.HasActiveAdmission(commit));
        Assert.False(placements.TryGetState(auth,out _,out _));
        Assert.Equal(1,placementTransport.CloseCalls); Assert.Equal(1,detachCalls);
        Assert.False(replacements.OnSourceRetireReceipt(receipt,authority with { Peer=new object() }));
        Assert.True(replacements.OnSourceRetireReceipt(receipt,authority));
        Assert.False(events.HasActiveAdmission(commit));
        Assert.Equal(1,placementTransport.CloseCalls); Assert.Equal(2,detachCalls);
        replacements.Tick();
        Assert.Single(control.Confirms);
        if (disconnect)
        {
            Assert.False(progress.RetireConsumer(consumer));
            Assert.False(replacements.NeedsSuccessorRegister("alice", retirementId));
            var applied = new ZoneNormalRetirementApplied2Packet
            {
                SessionId=receipt.SessionId,UserId=receipt.UserId,AuthSessionId=receipt.AuthSessionId,SessionEpoch=receipt.SessionEpoch,
                ConsumerEpoch=receipt.ConsumerEpoch,ConsumerClaimId=receipt.ConsumerClaimId,GatewayInstanceId=receipt.GatewayInstanceId,
                RoutingOwnerFencingToken=receipt.RoutingOwnerFencingToken,PlacementId=receipt.PlacementId,ZoneId=receipt.ZoneId,
                ZoneName=receipt.ZoneName,ZoneGeneration=receipt.ZoneGeneration,AdmissionAttemptId=receipt.AdmissionAttemptId,
                AdmissionPurpose=receipt.AdmissionPurpose,TransferId=receipt.TransferId,RetirementId=receipt.RetirementId,
                RetirementReason=receipt.RetirementReason,FinalEventSequence=receipt.FinalEventSequence,SourceRetireReceiptId=receipt.ReceiptId,
                AppliedId="00000000-0000-0000-0000-000000000021",
            };
            Assert.True(replacements.OnNormalRetirementApplied(applied, authority));
            Assert.Equal(0, replacements.ActiveCount);
            Assert.Empty((System.Collections.IDictionary)typeof(RemoteProgressCoordinator)
                .GetField("_users", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(progress)!);
            Assert.True(replacements.OnNormalRetirementApplied(applied, authority));
            replacements.Tick();
            Assert.Empty((System.Collections.IDictionary)typeof(RemoteProgressCoordinator)
                .GetField("_users", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(progress)!);
            Assert.Equal(1, placementTransport.CloseCalls);
            Assert.Equal(2, detachCalls);
            return;
        }
        Assert.True(replacements.NeedsSuccessorRegister("alice",retirementId));
        var successorConsumer=new RemoteProgressConsumer("alice","00000000-0000-0000-0000-000000000019",3,4,
            "00000000-0000-0000-0000-000000000020","gateway-a",8);
        Assert.True(replacements.NotifyStagedConsumer("alice",retirementId,successorConsumer));
        Assert.True(replacements.TryClaimSuccessor("alice",retirementId,out GatewayNormalReplacementCoordinator.SuccessorLease? successor));
        Assert.True(successor!.Complete());
        Assert.Equal(0,replacements.ActiveCount);
    }

    private static ZoneSourceRetireReceipt2Packet Receipt(ZoneSourceRetire2Packet request)=>new()
    { SessionId=request.SessionId,UserId=request.UserId,AuthSessionId=request.AuthSessionId,SessionEpoch=request.SessionEpoch,
      ConsumerEpoch=request.ConsumerEpoch,ConsumerClaimId=request.ConsumerClaimId,GatewayInstanceId=request.GatewayInstanceId,
      RoutingOwnerFencingToken=request.RoutingOwnerFencingToken,PlacementId=request.PlacementId,ZoneId=request.ZoneId,
      ZoneName=request.ZoneName,ZoneGeneration=request.ZoneGeneration,AdmissionAttemptId=request.AdmissionAttemptId,
      AdmissionPurpose=request.AdmissionPurpose,TransferId=request.TransferId,RetirementId=request.RetirementId,
      RetirementReason=request.RetirementReason,FinalEventSequence=request.FinalEventSequence,
      ReceiptId="00000000-0000-0000-0000-000000000016" };
    private static ZoneAdmissionCommittedReceipt2Packet CommitReceipt(ZoneAdmissionCommitted2Packet p)=>new()
    { ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,
      SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,
      GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,
      PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,
      AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId };
    private static async Task<RemoteZonePlacementCompletion> Wait(RemoteZonePlacementAdmissionBridge bridge)
    { for(int i=0;i<200;i++){if(bridge.TryDequeue(out RemoteZonePlacementCompletion? c))return c!;await Task.Delay(5);}throw new TimeoutException(); }
    private sealed class PlacementTransport:IRemoteZonePlacementTransport
    { internal int CloseCalls; public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest r,CancellationToken _)=>Ok(r.PlacementId);
      public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest r,CancellationToken _)=>Ok(r.PlacementId);
      public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest r,CancellationToken _)=>Ok(r.PlacementId);
      public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest r,CancellationToken _){CloseCalls++;return Ok(r.Placement.PlacementId);}
      private static Task<ZonePlacementResponse> Ok(string id)=>Task.FromResult(new ZonePlacementResponse{Outcome="Ok",PlacementId=id}); }
    private sealed class PermitTransport:IGatewayGatherPermitProgressTransport
    { public bool TryPrepareFrozen(NormalProgressCommandEnvelope r,out FrozenNormalProgressRequest? f){byte[] b=Encoding.UTF8.GetBytes("{}");f=new(NormalProgressClient.CopyEnvelope(r),b,NormalProgressCommandHash.Compute(r.Command));return true;}
      public Task<NormalProgressResponse> ExecuteFrozenAsync(FrozenNormalProgressRequest _,CancellationToken __)=>throw new NotSupportedException();
      public Task<NormalProgressRecordedQueryResponse> ReplayRecordedAsync(NormalProgressRecordedQueryRequest _,CancellationToken __)=>throw new NotSupportedException(); }
    private sealed class PermitControl:IGatewayGatherPermitControlSink
    { public bool TrySendRequest(ZoneGatherPermitRequest2Packet _,GatewayZoneEventRuntime.ActiveAdmissionSnapshot __)=>true;
      public bool TrySendRelease(ZoneGatherPermitRelease2Packet _,GatewayZoneEventRuntime.ActiveAdmissionSnapshot __)=>true; }
    private sealed class ReplacementControl(GatewayZoneEventRuntime events,ZoneAdmissionCommitted2Packet commit):IGatewayNormalReplacementControlSink
    {
      internal List<GatewayNormalCloseBegin> Begins { get; }=[];
      internal List<ZoneSourceRetire2Packet> Retires { get; }=[];
      internal List<ZoneSourceRetireConfirm2Packet> Confirms { get; }=[];
      public bool IsSourceOwnerBound(GatewayZoneEventRuntime.ActiveAdmissionSnapshot _,GatewayNormalReplacementZoneAuthority __)=>events.HasActiveAdmission(commit);
      public bool TrySendCloseBegin(GatewayNormalCloseBegin value,GatewayNormalReplacementZoneAuthority _){Begins.Add(value);return true;}
      public bool TrySendSourceRetire(ZoneSourceRetire2Packet value,GatewayNormalReplacementZoneAuthority _){Retires.Add(value);return true;}
      public bool TrySendSourceRetireConfirm(ZoneSourceRetireConfirm2Packet value,GatewayNormalReplacementZoneAuthority _){Confirms.Add(value);return true;}
    }
    private sealed class NormalTransport:IRemoteProgressTransport
    { public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest r,CancellationToken _)=>Task.FromResult(new NormalSessionResponse{Outcome="Ok",SessionEpoch=2,ConsumerEpoch=3,CommandEpoch=3,NextSequence=9,CatalogVersion=1,CatalogFingerprint="catalog",Player=Snapshot(r.UserId)});
      public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest _,CancellationToken __)=>throw new NotSupportedException(); public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope _,CancellationToken __)=>throw new NotSupportedException();
      public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest _,CancellationToken __)=>throw new NotSupportedException(); public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest _,CancellationToken __)=>throw new NotSupportedException();
      private static PlayerSnapshot Snapshot(string u)=>new(){UserId=u,CatalogVersion=1,CatalogFingerprint="catalog",Status=new(){Level=1},Inventory=[],Equipment=[],DiscoveredItems=[],Quests=[],LearnedSkillIds=[],SkillLoadout=[],EnemyKills=[]}; }
}
