using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class GatewayFreshAuthPlacementDrainCoordinatorTests
{
    private const string OldAuth="00000000-0000-0000-0000-000000000011";
    private const string NewAuth="00000000-0000-0000-0000-000000000012";
    private const string Claim="00000000-0000-0000-0000-000000000013";
    private const string Zone="00000000-0000-0000-0000-000000000014";
    private const string Attempt="00000000-0000-0000-0000-000000000015";

    [Fact]
    public async Task DistinctAuthWaitsForExactOldRetirementBeforeNewRegistrationIsClaimable()
    {
        var progress=new RemoteProgressCoordinator(new ProgressTransport());
        RemoteProgressConsumer old=(await progress.AdmitAsync(new("alice",OldAuth,Claim,"gateway-a",7,1,"catalog"),default)).Consumer!.Value;
        var transport=new PlacementTransport(); using var placements=new RemoteZonePlacementAdmissionBridge(transport,1);
        Assert.True(placements.TryCreateAttempt(old,Zone,9,"forest",false,out RemoteZonePlacementAttempt? prepare));
        Assert.True(placements.TryBegin(prepare!,default)); placements.ReleaseCompletion(await Wait(placements));
        Assert.True(placements.TryCreateAttempt(old,Zone,9,"forest",false,out RemoteZonePlacementAttempt? activate));
        Assert.True(placements.TryBegin(activate!,default)); placements.ReleaseCompletion(await Wait(placements)); Assert.True(placements.TryMarkZoneReady(activate!));
        object peer=new(), registered=new(); Guid registration=Guid.NewGuid();
        GatewayZoneEventRuntime.GatewayZoneEventAuthority? current=null;
        using var events=new GatewayZoneEventRuntime(a=>ReferenceEquals(a,current),_=>current,(_,_)=>true,()=>0,1,1);
        current=new(peer,registered,registration,1,Zone,9,"forest",1);
        var commit=new ZoneAdmissionCommitted2Packet { SessionId="old-session",UserId="alice",AuthSessionId=OldAuth,SessionEpoch=old.SessionEpoch,ConsumerEpoch=old.ConsumerEpoch,ConsumerClaimId=old.ConsumerClaimId,GatewayInstanceId=old.GatewayInstanceId,RoutingOwnerFencingToken=old.RoutingOwnerFencingToken,PlacementId=prepare.PlacementId,ZoneId=Zone,ZoneName="forest",ZoneGeneration=9,AdmissionAttemptId=Attempt,AdmissionPurpose="Initial",TransferId=string.Empty };
        Assert.True(events.TryCommitAccepted(commit,current,DateTime.UtcNow)); Assert.True(events.TryRetire(CommitReceipt(commit),current));
        var source=new GatewayZoneEventRuntime.ActiveAdmissionSnapshot(commit.SessionId,commit.UserId,commit.AuthSessionId,commit.SessionEpoch,commit.ConsumerEpoch,commit.ConsumerClaimId,commit.GatewayInstanceId,commit.RoutingOwnerFencingToken,commit.PlacementId,commit.ZoneId,commit.ZoneName,commit.ZoneGeneration,commit.AdmissionAttemptId,commit.AdmissionPurpose,commit.TransferId,peer);
        var authority=new GatewayNormalReplacementZoneAuthority(Zone,"forest",9,peer); var control=new Control(events,commit); long now=0;
        using var drains=new GatewayFreshAuthPlacementDrainCoordinator(placements,events,control,1,()=>now);
        Assert.True(drains.TryBegin(source,authority,new(new("alice",NewAuth,"Alice"),0,"",new object())));
        Assert.False(drains.TryClaimAnyIncoming(out _));
        drains.Tick(); GatewayNormalCloseBegin begin=Assert.Single(control.Begins);
        Assert.True(drains.OnCloseReady(new GatewayNormalCloseReady(source,begin.RetirementId,17),authority));
        Assert.True(drains.TryHandlePlacementCompletion(await Wait(placements))); drains.Tick();
        ZoneSourceRetire2Packet retire=Assert.Single(control.Retires);
        control.ConfirmResult=false;
        Assert.True(drains.OnSourceRetireReceipt(Receipt(retire),authority));
        Assert.False(events.HasActiveAdmission(commit));
        Assert.False(drains.TryClaimAnyIncoming(out _));
        drains.Tick(); Assert.Single(control.Confirms); Assert.False(drains.TryClaimAnyIncoming(out _));
        control.ConfirmResult=true; now=System.Diagnostics.Stopwatch.Frequency/10;
        drains.Tick(); Assert.Equal(2,control.Confirms.Count);
        Assert.True(drains.TryClaimAnyIncoming(out GatewayFreshAuthPlacementDrainCoordinator.IncomingLease? lease));
        Assert.Equal(NewAuth,lease!.Value.Auth.AuthSessionId); Assert.True(lease.MarkQueued(new object())); lease.Dispose();
        Assert.True(drains.TryReauthenticate(new(new("alice",NewAuth,"Alice"),0,"",new object())));
        Assert.True(drains.TryClaimAnyIncoming(out lease)); object queued=new(); Assert.True(lease!.MarkQueued(queued)); Assert.True(lease.CompleteRegistered(queued));
        drains.Tick(); Assert.Equal(2,control.Confirms.Count);
    }

    [Fact]
    public async Task SameAuthAndPreparedOrTransferSourcesFailClosed()
    {
        await using var fixture=await SourceFixture.Create();
        using var drains=new GatewayFreshAuthPlacementDrainCoordinator(fixture.Placements,fixture.Events,fixture.Control,1,()=>0);
        Assert.False(drains.TryBegin(fixture.Source,fixture.Authority,new(new("alice",OldAuth,"Alice"),0,"",new object())));
        Assert.False(drains.TryBegin(fixture.Source with { AdmissionPurpose="Transfer",TransferId="x" },fixture.Authority,new(new("alice",NewAuth,"Alice"),0,"",new object())));
    }

    private sealed class SourceFixture : IAsyncDisposable
    {
        internal required RemoteZonePlacementAdmissionBridge Placements; internal required GatewayZoneEventRuntime Events; internal required Control Control;
        internal required GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source; internal required GatewayNormalReplacementZoneAuthority Authority;
        internal static async Task<SourceFixture> Create()
        {
            var progress=new RemoteProgressCoordinator(new ProgressTransport()); RemoteProgressConsumer consumer=(await progress.AdmitAsync(new("alice",OldAuth,Claim,"gateway-a",7,1,"catalog"),default)).Consumer!.Value;
            var placements=new RemoteZonePlacementAdmissionBridge(new PlacementTransport(),1); Assert.True(placements.TryCreateAttempt(consumer,Zone,9,"forest",false,out RemoteZonePlacementAttempt? p)); Assert.True(placements.TryBegin(p!,default)); placements.ReleaseCompletion(await Wait(placements)); Assert.True(placements.TryCreateAttempt(consumer,Zone,9,"forest",false,out RemoteZonePlacementAttempt? a)); Assert.True(placements.TryBegin(a!,default)); placements.ReleaseCompletion(await Wait(placements)); Assert.True(placements.TryMarkZoneReady(a!));
            object peer=new(),registered=new(); GatewayZoneEventRuntime.GatewayZoneEventAuthority? current=null; var events=new GatewayZoneEventRuntime(x=>ReferenceEquals(x,current),_=>current,(_,_)=>true,()=>0,1,1); current=new(peer,registered,Guid.NewGuid(),1,Zone,9,"forest",1);
            var commit=new ZoneAdmissionCommitted2Packet { SessionId="old-session",UserId="alice",AuthSessionId=OldAuth,SessionEpoch=consumer.SessionEpoch,ConsumerEpoch=consumer.ConsumerEpoch,ConsumerClaimId=consumer.ConsumerClaimId,GatewayInstanceId=consumer.GatewayInstanceId,RoutingOwnerFencingToken=consumer.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=Zone,ZoneName="forest",ZoneGeneration=9,AdmissionAttemptId=Attempt,AdmissionPurpose="Initial",TransferId=string.Empty }; Assert.True(events.TryCommitAccepted(commit,current,DateTime.UtcNow)); Assert.True(events.TryRetire(CommitReceipt(commit),current));
            return new() { Placements=placements,Events=events,Control=new(events,commit),Source=new(commit.SessionId,commit.UserId,commit.AuthSessionId,commit.SessionEpoch,commit.ConsumerEpoch,commit.ConsumerClaimId,commit.GatewayInstanceId,commit.RoutingOwnerFencingToken,commit.PlacementId,commit.ZoneId,commit.ZoneName,commit.ZoneGeneration,commit.AdmissionAttemptId,commit.AdmissionPurpose,commit.TransferId,peer),Authority=new(Zone,"forest",9,peer) };
        }
        public ValueTask DisposeAsync(){Events.Dispose();Placements.Dispose();return ValueTask.CompletedTask;}
    }

    private static async Task<RemoteZonePlacementCompletion> Wait(RemoteZonePlacementAdmissionBridge b){for(int i=0;i<200;i++){if(b.TryDequeue(out RemoteZonePlacementCompletion? c))return c!;await Task.Delay(5);}throw new TimeoutException();}
    private static ZoneAdmissionCommittedReceipt2Packet CommitReceipt(ZoneAdmissionCommitted2Packet p)=>new(){ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId};
    private static ZoneSourceRetireReceipt2Packet Receipt(ZoneSourceRetire2Packet p)=>new(){SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,FinalEventSequence=p.FinalEventSequence,ReceiptId="00000000-0000-0000-0000-000000000016"};
    private sealed class PlacementTransport:IRemoteZonePlacementTransport { public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest r,CancellationToken _)=>Ok(r.PlacementId); public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest r,CancellationToken _)=>Ok(r.PlacementId); public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest r,CancellationToken _)=>Ok(r.PlacementId); public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest r,CancellationToken _)=>Ok(r.Placement.PlacementId); private static Task<ZonePlacementResponse> Ok(string id)=>Task.FromResult(new ZonePlacementResponse{Outcome="Ok",PlacementId=id}); }
    private sealed class Control(GatewayZoneEventRuntime events,ZoneAdmissionCommitted2Packet commit):IGatewayNormalReplacementControlSink { internal List<GatewayNormalCloseBegin> Begins=[];internal List<ZoneSourceRetire2Packet> Retires=[];internal List<ZoneSourceRetireConfirm2Packet> Confirms=[];internal bool ConfirmResult=true;public bool IsSourceOwnerBound(GatewayZoneEventRuntime.ActiveAdmissionSnapshot _,GatewayNormalReplacementZoneAuthority __)=>events.HasActiveAdmission(commit);public bool TrySendCloseBegin(GatewayNormalCloseBegin b,GatewayNormalReplacementZoneAuthority _){Begins.Add(b);return true;}public bool TrySendSourceRetire(ZoneSourceRetire2Packet r,GatewayNormalReplacementZoneAuthority _){Retires.Add(r);return true;}public bool TrySendSourceRetireConfirm(ZoneSourceRetireConfirm2Packet c,GatewayNormalReplacementZoneAuthority _){Confirms.Add(c);return ConfirmResult;} }
    private sealed class ProgressTransport:IRemoteProgressTransport { public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest r,CancellationToken _)=>Task.FromResult(new NormalSessionResponse{Outcome="Ok",SessionEpoch=2,ConsumerEpoch=3,CommandEpoch=1,NextSequence=1,CatalogVersion=1,CatalogFingerprint="catalog",Player=new PlayerSnapshot{UserId=r.UserId,CatalogVersion=1,CatalogFingerprint="catalog",Status=new(){Level=1},Inventory=[],Equipment=[],DiscoveredItems=[],Quests=[],LearnedSkillIds=[],SkillLoadout=[],EnemyKills=[]}});public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest _,CancellationToken __)=>throw new NotSupportedException();public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope _,CancellationToken __)=>throw new NotSupportedException();public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest _,CancellationToken __)=>throw new NotSupportedException();public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest _,CancellationToken __)=>throw new NotSupportedException();}
}
