extern alias gatewayapp;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Seamless.Progression;
using Production = gatewayapp::GatewayServer;

namespace GatewayServer.Tests;

public sealed class GatewayNormalReplacementCoordinatorTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string NewAuth = "00000000-0000-0000-0000-000000000012";
    private const string Claim = "00000000-0000-0000-0000-000000000013";
    private const string Zone = "00000000-0000-0000-0000-000000000014";
    private const string Attempt = "00000000-0000-0000-0000-000000000015";
    private const string ReceiptId = "00000000-0000-0000-0000-000000000016";

    [Fact]
    public void WireAdapterCopiesTheFrozenSourceAndRejectsInvalidReady()
    {
        object peer=new();
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source=Source(peer);
        var begin=new GatewayNormalCloseBegin(source,"00000000-0000-0000-0000-000000000017");
        ZoneNormalCloseBegin2Packet packet=GatewayNormalReplacementWireAdapter.ToPacket(begin);
        Assert.True(ZoneNormalClosePacketValidation.IsValid(packet));
        Assert.True(source.CopyCommit().EqualsTuple(new ZoneAdmissionCommitted2Packet { ProtocolVersion=packet.ProtocolVersion,
            SessionId=packet.SessionId,UserId=packet.UserId,AuthSessionId=packet.AuthSessionId,SessionEpoch=packet.SessionEpoch,
            ConsumerEpoch=packet.ConsumerEpoch,ConsumerClaimId=packet.ConsumerClaimId,GatewayInstanceId=packet.GatewayInstanceId,
            RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,PlacementId=packet.PlacementId,ZoneId=packet.ZoneId,
            ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,AdmissionAttemptId=packet.AdmissionAttemptId,
            AdmissionPurpose=packet.AdmissionPurpose,TransferId=packet.TransferId }));
        ZoneNormalCloseReady2Packet ready=new() { SessionId=packet.SessionId,UserId=packet.UserId,AuthSessionId=packet.AuthSessionId,
            SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,ConsumerClaimId=packet.ConsumerClaimId,
            GatewayInstanceId=packet.GatewayInstanceId,RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,
            PlacementId=packet.PlacementId,ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,
            AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,TransferId=packet.TransferId,
            RetirementId=packet.RetirementId,FinalEventSequence=3 };
        Assert.True(GatewayNormalReplacementWireAdapter.TryReadReady(ready,peer,out GatewayNormalCloseReady? parsed));
        Assert.Same(peer,parsed!.Source.ZonePeer);
        ready.FinalEventSequence=-1;
        Assert.False(GatewayNormalReplacementWireAdapter.TryReadReady(ready,peer,out _));
    }

    [Fact]
    public async Task SameAuthenticationDrainsClosesRetiresConfirmsAndHandsOffWithoutRewritingSource()
    {
        Fixture f = await Fixture.Create();
        using (f)
        {
            GatewayNormalReplacementIncoming incoming = new("new-session", "alice", Auth, "forest", new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source, f.Authority, incoming, f.SourceSessionReference, out string retirementId));
            Assert.True(f.Replacements.HasActiveReplacement("alice"));
            Assert.False(f.Replacements.HasActiveReplacement("bob"));
            Assert.Equal(GatewayNormalReplacementBeginResult.Coalesced,
                f.Replacements.TryBegin(f.Source, f.Authority, incoming, f.SourceSessionReference, out string duplicateId));
            Assert.Equal(retirementId, duplicateId);
            f.Replacements.Tick();
            Assert.Empty(f.Control.Begins); // same-auth Register is required before the old Gather may drain.

            RemoteProgressConsumer staged = (await f.Progress.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice", Auth, "00000000-0000-0000-0000-000000000021", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
            Assert.True(f.Replacements.NotifyStagedConsumer("alice", retirementId, staged));
            f.Replacements.Tick();
            GatewayNormalCloseBegin begin = Assert.Single(f.Control.Begins);
            Assert.True(begin.Source.CopyCommit().EqualsTuple(f.Source.CopyCommit()));

            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source, retirementId, 41), f.Authority));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
            f.Replacements.Tick();
            ZoneSourceRetire2Packet retire = Assert.Single(f.Control.Retires);
            Assert.Equal("Close", retire.RetirementReason); Assert.Equal(41, retire.FinalEventSequence);
            Assert.Equal(f.Source.ConsumerEpoch, retire.ConsumerEpoch); // old source C2 is never rewritten to staged consumer.

            Assert.True(f.Replacements.OnSourceRetireReceipt(Receipt(retire), f.Authority));
            Assert.Equal(1, f.Local.Calls);
            f.Replacements.Tick();
            ZoneSourceRetireConfirm2Packet confirm = Assert.Single(f.Control.Confirms);
            Assert.Equal(ReceiptId, confirm.ReceiptId);
            Assert.True(f.Replacements.TryClaimSuccessor("alice", retirementId,
                out GatewayNormalReplacementCoordinator.SuccessorLease? successor));
            using (successor!)
            {
                Assert.Equal(staged, successor.Consumer);
                Assert.Equal(f.Source.PlacementId, successor.Source.PlacementId);
                Assert.Same(f.Local.CandidateProof, successor.RetiredGatherCandidateProof);
                Assert.True(successor.Complete());
            }
            Assert.Equal(0, f.Replacements.ActiveCount);
            Assert.False(f.Replacements.HasActiveReplacement("alice"));
            Assert.Equal(1, f.Replacements.ConfirmedCount);
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(confirm), f.Authority));
            Assert.Equal(0, f.Replacements.ConfirmedCount);
        }
    }

    [Fact]
    public async Task TransferDerivedSourceReportsEachDrainGateAndStartsCloseWithItsExactTuple()
    {
        Fixture f = await Fixture.Create();
        using (f)
        {
            const string transferId = "00000000-0000-0000-0000-000000000089";
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot transferSource = f.Source with
            {
                AdmissionPurpose = "Transfer",
                TransferId = transferId,
            };
            var incoming = new GatewayNormalReplacementIncoming("new-session", "alice", Auth, "forest", new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(transferSource, f.Authority, incoming, f.SourceSessionReference, out string retirementId));

            GatewayNormalReplacementDiagnostic initial = Assert.IsType<GatewayNormalReplacementDiagnostic>(
                f.Replacements.GetDiagnostic("alice", retirementId));
            Assert.Equal(GatewayNormalReplacementPhase.Draining, initial.Phase);
            Assert.True(initial.DrainReady);
            Assert.True(initial.SameAuthentication);
            Assert.False(initial.StagedConsumerReady);
            Assert.True(initial.SourceOwnerBound);

            RemoteProgressConsumer staged = (await f.Progress.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice", Auth, "00000000-0000-0000-0000-00000000008a", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
            Assert.True(f.Replacements.NotifyStagedConsumer("alice", retirementId, staged));
            f.Control.SourceOwnerBound = false;
            GatewayNormalReplacementDiagnostic blocked = Assert.IsType<GatewayNormalReplacementDiagnostic>(
                f.Replacements.GetDiagnostic("alice", retirementId));
            Assert.True(blocked.DrainReady);
            Assert.True(blocked.StagedConsumerReady);
            Assert.False(blocked.SourceOwnerBound);
            f.Replacements.Tick();
            Assert.Empty(f.Control.Begins);

            f.Control.SourceOwnerBound = true;
            f.Replacements.Tick();
            GatewayNormalCloseBegin begin = Assert.Single(f.Control.Begins);
            Assert.Equal("Transfer", begin.Source.AdmissionPurpose);
            Assert.Equal(transferId, begin.Source.TransferId);
        }
    }

    [Fact]
    public void StallWarningIsBoundedPerPhaseAndRearmsOnlyAfterPhaseChanges()
    {
        DateTime started = new(2026, 9, 22, 0, 0, 0, DateTimeKind.Utc);
        Production.GatewayNormalReplacementPhase? observed = null;
        DateTime phaseSince = default;
        bool emitted = false;

        Assert.False(Production.GateWayServer.ShouldEmitNormalReplacementStallWarning(
            Production.GatewayNormalReplacementPhase.Draining, started, ref observed, ref phaseSince, ref emitted));
        Assert.False(Production.GateWayServer.ShouldEmitNormalReplacementStallWarning(
            Production.GatewayNormalReplacementPhase.Draining, started.AddMilliseconds(9999), ref observed, ref phaseSince, ref emitted));
        Assert.True(Production.GateWayServer.ShouldEmitNormalReplacementStallWarning(
            Production.GatewayNormalReplacementPhase.Draining, started.AddSeconds(10), ref observed, ref phaseSince, ref emitted));
        Assert.False(Production.GateWayServer.ShouldEmitNormalReplacementStallWarning(
            Production.GatewayNormalReplacementPhase.Draining, started.AddMinutes(1), ref observed, ref phaseSince, ref emitted));

        DateTime transitioned = started.AddMinutes(2);
        Assert.False(Production.GateWayServer.ShouldEmitNormalReplacementStallWarning(
            Production.GatewayNormalReplacementPhase.AwaitingCloseReady, transitioned, ref observed, ref phaseSince, ref emitted));
        Assert.True(Production.GateWayServer.ShouldEmitNormalReplacementStallWarning(
            Production.GatewayNormalReplacementPhase.AwaitingCloseReady, transitioned.AddSeconds(10), ref observed, ref phaseSince, ref emitted));
    }

    [Fact]
    public async Task AppliedBeforeSuccessorCompletionReleasesOnlyAfterBothConditionsHold()
    {
        Fixture f=await Fixture.Create(maximumPerZone:1,maximumZones:1);
        using(f)
        {
            var incoming=new GatewayNormalReplacementIncoming("new-session","alice",NewAuth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,f.SourceSessionReference,out string retirementId));
            f.Replacements.Tick();
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,17),f.Authority));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
            f.Replacements.Tick();
            ZoneSourceRetireReceipt2Packet receipt=Receipt(Assert.Single(f.Control.Retires));
            Assert.True(f.Replacements.OnSourceRetireReceipt(receipt,f.Authority));
            f.Replacements.Tick();
            ZoneSourceRetireConfirm2Packet confirm=Assert.Single(f.Control.Confirms);
            Assert.True(f.Replacements.NotifyStagedConsumer("alice",retirementId,
                new RemoteProgressConsumer("alice",NewAuth,3,4,"00000000-0000-0000-0000-000000000023","gateway-a",7)));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(confirm),f.Authority));
            Assert.Equal(1,f.Replacements.ActiveCount);
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot bob=await f.CreateActiveSource("bob",
                "00000000-0000-0000-0000-000000000024","00000000-0000-0000-0000-000000000025",
                "00000000-0000-0000-0000-000000000026");
            Assert.Equal(GatewayNormalReplacementBeginResult.Rejected,f.Replacements.TryBegin(bob,f.Authority,
                new GatewayNormalReplacementIncoming("bob-new","bob","00000000-0000-0000-0000-000000000027","forest",new object()),new object(),out _));
            Assert.True(f.Replacements.TryClaimSuccessor("alice",retirementId,out GatewayNormalReplacementCoordinator.SuccessorLease? successor));
            Assert.True(successor!.Complete());
            Assert.Equal(0,f.Replacements.ActiveCount);
            Assert.Equal(0,f.Replacements.ConfirmedCount);
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,f.Replacements.TryBegin(bob,f.Authority,
                new GatewayNormalReplacementIncoming("bob-new","bob","00000000-0000-0000-0000-000000000027","forest",new object()),new object(),out _));
        }
    }

    [Fact]
    public async Task CandidateRetainedAndConfirmedCacheLateReceiptReconfirmOnlyOnCurrentExactAuthority()
    {
        Fixture f=await Fixture.Create();
        using(f)
        {
            var incoming=new GatewayNormalReplacementIncoming("new-session","alice",NewAuth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,f.SourceSessionReference,out string retirementId));
            Assert.False(f.Replacements.TryReauthenticateIncoming("alice",NewAuth,"desert",new object(),out _));
            object incomingRebind=new();
            Assert.True(f.Replacements.TryReauthenticateIncoming("alice",NewAuth,"forest",incomingRebind,out string reboundRetirementId));
            Assert.Equal(retirementId,reboundRetirementId);
            f.Replacements.Tick();
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,12),f.Authority));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
            f.Replacements.Tick();
            ZoneSourceRetireReceipt2Packet receipt=Receipt(Assert.Single(f.Control.Retires));
            Assert.True(f.Replacements.OnSourceRetireReceipt(receipt,f.Authority));
            f.Replacements.Tick();
            var staged=new RemoteProgressConsumer("alice",NewAuth,3,4,
                "00000000-0000-0000-0000-000000000022","gateway-a",7);
            Assert.True(f.Replacements.NotifyStagedConsumer("alice",retirementId,staged));
            Assert.True(f.Replacements.TryClaimSuccessor("alice",retirementId,out GatewayNormalReplacementCoordinator.SuccessorLease? successor));

            Assert.True(f.Replacements.OnSourceRetireReceipt(receipt,f.Authority));
            Assert.False(successor!.Complete());
            f.Control.ConfirmResult=false;
            f.Replacements.Tick();
            int failedConfirmCount=f.Control.Confirms.Count;
            Assert.True(failedConfirmCount>=2);
            for(int i=0;i<20;i++) Assert.True(f.Replacements.OnSourceRetireReceipt(receipt,f.Authority));
            f.Now=Stopwatch.Frequency/10-1;
            f.Replacements.Tick();
            Assert.Equal(failedConfirmCount,f.Control.Confirms.Count);
            f.Control.ConfirmResult=true;
            f.Now=Stopwatch.Frequency/10;
            f.Replacements.Tick();
            Assert.Equal(failedConfirmCount+1,f.Control.Confirms.Count);
            Assert.True(successor.Complete());
            Assert.Equal(1,f.Replacements.ConfirmedCount);
            int before=f.Control.Confirms.Count;

            var staleAuthority=new GatewayNormalReplacementZoneAuthority(Zone,"forest",9,new object());
            Assert.False(f.Replacements.OnSourceRetireReceipt(receipt,staleAuthority));
            ZoneSourceRetireReceipt2Packet wrong=Receipt(f.Control.Retires.Single());
            wrong.ReceiptId="00000000-0000-0000-0000-000000000099";
            Assert.False(f.Replacements.OnSourceRetireReceipt(wrong,f.Authority));
            Assert.Equal(before,f.Control.Confirms.Count);

            var rebound=new GatewayNormalReplacementZoneAuthority(Zone,"forest",9,new object());
            f.Replacements.NotifyAuthority(rebound);
            Assert.True(f.Replacements.OnSourceRetireReceipt(receipt,rebound));
            f.Replacements.Tick();
            Assert.Equal(before+1,f.Control.Confirms.Count);
            Assert.Equal(1,f.Replacements.ConfirmedCount);
        }
    }

    [Fact]
    public async Task DifferentAuthenticationRegistersOnlyAfterConfirmQueueAcceptance()
    {
        Fixture f = await Fixture.Create();
        using (f)
        {
            GatewayNormalReplacementIncoming incoming = new("new-session", "alice", NewAuth, "forest", new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source, f.Authority, incoming, f.SourceSessionReference, out string retirementId));
            var premature = new RemoteProgressConsumer("alice", NewAuth, 3, 4,
                "00000000-0000-0000-0000-000000000022", "gateway-a", 7);
            Assert.False(f.Replacements.NotifyStagedConsumer("alice", retirementId, premature));
            f.Replacements.Tick(); Assert.Single(f.Control.Begins);
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source, retirementId, 8), f.Authority));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
            f.Replacements.Tick();
            Assert.True(f.Replacements.OnSourceRetireReceipt(Receipt(f.Control.Retires.Single()), f.Authority));
            f.Control.ConfirmResult = false; f.Replacements.Tick();
            Assert.False(f.Replacements.NeedsSuccessorRegister("alice", retirementId));
            Assert.False(f.Replacements.NotifyStagedConsumer("alice", retirementId, premature));
            f.Control.ConfirmResult = true; f.Now = long.MaxValue / 2; f.Replacements.Tick();
            Assert.True(f.Replacements.NeedsSuccessorRegister("alice", retirementId));
            Assert.True(f.Replacements.NotifyStagedConsumer("alice", retirementId, premature));
            var rebound = premature with { ConsumerEpoch=premature.ConsumerEpoch+1,
                ConsumerClaimId="00000000-0000-0000-0000-000000000023" };
            Assert.False(f.Replacements.NotifyStagedConsumer("alice",retirementId,
                rebound with { SessionEpoch=rebound.SessionEpoch+1 }));
            Assert.False(f.Replacements.NotifyStagedConsumer("alice",retirementId,
                rebound with { AuthSessionId="00000000-0000-0000-0000-000000000024" }));
            Assert.True(f.Replacements.NotifyStagedConsumer("alice",retirementId,rebound));
            Assert.True(f.Replacements.TryClaimSuccessor("alice", retirementId, out var successor));
            Assert.Equal(rebound,successor!.Consumer);
            successor!.Dispose();
            Assert.Equal(GatewayNormalReplacementPhase.AwaitingSuccessor, f.Replacements.GetPhase("alice", retirementId));
        }
    }

    [Fact]
    public async Task ControlBackoffIgnoresSamePeerNoiseAndExactSameGenerationRebindResumesOnNewPeer()
    {
        Fixture f=await Fixture.Create();
        using(f)
        {
            var incoming=new GatewayNormalReplacementIncoming("new-session","alice",NewAuth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,f.SourceSessionReference,out string retirementId));
            f.Replacements.Tick();
            Assert.Single(f.Control.Begins);
            Assert.True(f.Replacements.NotifyAuthority("alice",retirementId,f.Authority));
            f.Replacements.Tick();
            Assert.Single(f.Control.Begins);
            f.Now=Stopwatch.Frequency/10-1;
            f.Replacements.Tick();
            Assert.Single(f.Control.Begins);
            f.Now=Stopwatch.Frequency/10;
            f.Replacements.Tick();
            Assert.Equal(2,f.Control.Begins.Count);

            object reboundPeer=new();
            var rebound=new GatewayNormalReplacementZoneAuthority(Zone,"forest",9,reboundPeer);
            f.Control.SourceOwnerBound=false;
            Assert.True(f.Replacements.NotifyAuthority("alice",retirementId,rebound));
            f.Replacements.Tick();
            Assert.Equal(2,f.Control.Begins.Count);
            f.Control.SourceOwnerBound=true;
            f.Replacements.Tick();
            Assert.Equal(3,f.Control.Begins.Count);
            Assert.Same(reboundPeer,f.Control.BeginAuthorities[^1].Peer);
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot readySource=f.Source with { ZonePeer=reboundPeer };
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(readySource,retirementId,7),rebound));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
        }
    }

    [Fact]
    public async Task SameAuthenticationConsumerSupersededWaitsForStrictlyNewerRegisteredConsumerAndRetriesFrozenClose()
    {
        Fixture f=await Fixture.Create();
        using(f)
        {
            var incoming=new GatewayNormalReplacementIncoming("new-session","alice",Auth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,f.SourceSessionReference,out string retirementId));
            RemoteProgressConsumer first=(await f.Progress.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice",Auth,"00000000-0000-0000-0000-000000000021","gateway-a",7,1,"catalog"),default)).Consumer!.Value;
            Assert.True(f.Replacements.NotifyStagedConsumer("alice",retirementId,first));
            f.Replacements.Tick();
            f.PlacementTransport.CloseOutcomes.Enqueue("ConsumerSuperseded");
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,29),f.Authority));
            RemoteZonePlacementCompletion superseded=await f.WaitPlacement();
            Assert.Equal("ConsumerSuperseded",superseded.Outcome);
            Assert.True(f.Replacements.TryHandlePlacementCompletion(superseded));
            Assert.Equal(GatewayNormalReplacementPhase.ClosingPlacement,f.Replacements.GetPhase("alice",retirementId));

            RemoteProgressConsumer newer=(await f.Progress.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice",Auth,"00000000-0000-0000-0000-000000000022","gateway-a",7,1,"catalog"),default)).Consumer!.Value;
            Assert.True(newer.ConsumerEpoch>first.ConsumerEpoch);
            Assert.True(f.Replacements.NotifyStagedConsumer("alice",retirementId,newer));
            RemoteZonePlacementCompletion retried=await f.WaitPlacement();
            Assert.Equal("Ok",retried.Outcome);
            Assert.Equal(superseded.Attempt.PlacementId,retried.Attempt.PlacementId);
            Assert.Equal(29,retried.Attempt.FinalEventSequence);
            Assert.Equal(newer,retried.Attempt.Consumer);
            Assert.True(f.Replacements.TryHandlePlacementCompletion(retried));
            Assert.Equal(GatewayNormalReplacementPhase.AwaitingSourceReceipt,f.Replacements.GetPhase("alice",retirementId));
        }
    }

    [Fact]
    public async Task WrongReadyReceiptAuthorityAndGenerationHaveNoRetirementEffects()
    {
        Fixture f = await Fixture.Create();
        using (f)
        {
            var incoming = new GatewayNormalReplacementIncoming("new-session", "alice", NewAuth, "forest", new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source, f.Authority, incoming, f.SourceSessionReference, out string retirementId));
            f.Replacements.Tick();
            var otherPeer = new GatewayNormalReplacementZoneAuthority(Zone, "forest", 9, new object());
            Assert.False(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source, retirementId, 5), otherPeer));
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot wrongSource = f.Source with { AdmissionAttemptId = "00000000-0000-0000-0000-000000000099" };
            Assert.False(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(wrongSource, retirementId, 5), f.Authority));
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source, retirementId, 5), f.Authority));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement())); f.Replacements.Tick();
            ZoneSourceRetireReceipt2Packet wrongReceipt = Receipt(f.Control.Retires.Single()); wrongReceipt.ReceiptId = "bad";
            Assert.False(f.Replacements.OnSourceRetireReceipt(wrongReceipt, f.Authority));
            wrongReceipt = Receipt(f.Control.Retires.Single()); wrongReceipt.FinalEventSequence++;
            Assert.False(f.Replacements.OnSourceRetireReceipt(wrongReceipt, f.Authority));
            Assert.Equal(0, f.Local.Calls);
            Assert.False(f.Replacements.NotifyAuthority("alice", retirementId,
                new GatewayNormalReplacementZoneAuthority(Zone, "forest", 10, new object())));
            Assert.Equal(GatewayNormalReplacementPhase.RecoveryRequired, f.Replacements.GetPhase("alice", retirementId));
        }
    }

    [Fact]
    public async Task EveryReadyIdentitySubstitutionIsRejectedBeforePlacementClose()
    {
        Fixture f=await Fixture.Create();
        using(f)
        {
            var incoming=new GatewayNormalReplacementIncoming("new-session","alice",NewAuth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,f.SourceSessionReference,out string retirementId));
            f.Replacements.Tick();
            Func<GatewayZoneEventRuntime.ActiveAdmissionSnapshot,GatewayZoneEventRuntime.ActiveAdmissionSnapshot>[] substitutions=
            [
                s=>s with { SessionId="other-session" }, s=>s with { UserId="mallory" },
                s=>s with { AuthSessionId="00000000-0000-0000-0000-000000000071" }, s=>s with { SessionEpoch=s.SessionEpoch+1 },
                s=>s with { ConsumerEpoch=s.ConsumerEpoch+1 }, s=>s with { ConsumerClaimId="00000000-0000-0000-0000-000000000072" },
                s=>s with { GatewayInstanceId="gateway-b" }, s=>s with { RoutingOwnerFencingToken=s.RoutingOwnerFencingToken+1 },
                s=>s with { PlacementId="00000000-0000-0000-0000-000000000073" },
                s=>s with { ZoneId="00000000-0000-0000-0000-000000000074" }, s=>s with { ZoneName="desert" },
                s=>s with { ZoneGeneration=s.ZoneGeneration+1 }, s=>s with { AdmissionAttemptId="00000000-0000-0000-0000-000000000075" },
                s=>s with { AdmissionPurpose="Transfer" }, s=>s with { TransferId="00000000-0000-0000-0000-000000000076" },
            ];
            foreach(Func<GatewayZoneEventRuntime.ActiveAdmissionSnapshot,GatewayZoneEventRuntime.ActiveAdmissionSnapshot> substitute in substitutions)
            {
                Assert.False(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(substitute(f.Source),retirementId,17),f.Authority));
                Assert.Empty(f.PlacementTransport.CloseOutcomes);
                Assert.Equal(GatewayNormalReplacementPhase.AwaitingCloseReady,f.Replacements.GetPhase("alice",retirementId));
            }
            Assert.False(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,
                "00000000-0000-0000-0000-000000000077",17),f.Authority));
            Assert.False(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,-1),f.Authority));
            Assert.False(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,17),
                new GatewayNormalReplacementZoneAuthority(Zone,"forest",9,new object())));
            Assert.Equal(0,f.PlacementTransport.CloseCalls);
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,17),f.Authority));
        }
    }

    [Fact]
    public async Task EveryReceiptIdentitySubstitutionIsRejectedBeforeLocalRetirement()
    {
        Fixture f=await Fixture.Create();
        using(f)
        {
            var incoming=new GatewayNormalReplacementIncoming("new-session","alice",NewAuth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,f.SourceSessionReference,out string retirementId));
            f.Replacements.Tick();
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,31),f.Authority));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
            f.Replacements.Tick();
            ZoneSourceRetire2Packet retire=Assert.Single(f.Control.Retires);
            Action<ZoneSourceRetireReceipt2Packet>[] substitutions=
            [
                p=>p.SessionId="other-session", p=>p.UserId="mallory",
                p=>p.AuthSessionId="00000000-0000-0000-0000-000000000081", p=>p.SessionEpoch++, p=>p.ConsumerEpoch++,
                p=>p.ConsumerClaimId="00000000-0000-0000-0000-000000000082", p=>p.GatewayInstanceId="gateway-b",
                p=>p.RoutingOwnerFencingToken++, p=>p.PlacementId="00000000-0000-0000-0000-000000000083",
                p=>p.ZoneId="00000000-0000-0000-0000-000000000084", p=>p.ZoneName="desert", p=>p.ZoneGeneration++,
                p=>p.AdmissionAttemptId="00000000-0000-0000-0000-000000000085", p=>p.AdmissionPurpose="Transfer",
                p=>p.TransferId="00000000-0000-0000-0000-000000000086", p=>p.RetirementId="00000000-0000-0000-0000-000000000087",
                p=>p.RetirementReason="Switch", p=>p.FinalEventSequence++,
            ];
            foreach(Action<ZoneSourceRetireReceipt2Packet> substitute in substitutions)
            {
                ZoneSourceRetireReceipt2Packet wrong=Receipt(retire);
                substitute(wrong);
                Assert.False(f.Replacements.OnSourceRetireReceipt(wrong,f.Authority));
                Assert.Equal(0,f.Local.Calls);
            }
            Assert.True(f.Replacements.OnSourceRetireReceipt(Receipt(retire),f.Authority));
            Assert.Equal(1,f.Local.Calls);
        }
    }

    [Fact]
    public async Task PerZoneAndGlobalCapacityRemainHeldUntilSuccessorCompletion()
    {
        Fixture f = await Fixture.Create(maximumPerZone: 1, maximumZones: 1);
        using (f)
        {
            var incoming = new GatewayNormalReplacementIncoming("new-session", "alice", NewAuth, "forest", new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source, f.Authority, incoming, f.SourceSessionReference, out _));
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot other = f.Source with
            {
                UserId = "bob", SessionId = "bob-session", AuthSessionId = "00000000-0000-0000-0000-000000000031",
                ConsumerClaimId = "00000000-0000-0000-0000-000000000032", PlacementId = "00000000-0000-0000-0000-000000000033",
                AdmissionAttemptId = "00000000-0000-0000-0000-000000000034",
            };
            Assert.Equal(GatewayNormalReplacementBeginResult.Rejected, f.Replacements.TryBegin(other, f.Authority,
                new GatewayNormalReplacementIncoming("bob-new", "bob", "00000000-0000-0000-0000-000000000035", "forest", new object()), new object(), out _));
            Assert.Equal(1, f.Replacements.ActiveCount);
        }
    }

    [Fact]
    public async Task UnappliedCompletionKeepsTheGlobalChargeUntilExactAppliedAndIsNeverEvicted()
    {
        Fixture f=await Fixture.Create(maximumPerZone:1,maximumZones:1);
        using(f)
        {
            ZoneSourceRetireReceipt2Packet firstReceipt=await CompleteDifferentAuthenticationReplacement(f,f.Source,f.Authority,
                new GatewayNormalReplacementIncoming("alice-new","alice",NewAuth,"forest",new object()),
                new RemoteProgressConsumer("alice",NewAuth,3,4,"00000000-0000-0000-0000-000000000041","gateway-a",7),11);
            Assert.Equal(1,f.Replacements.ConfirmedCount);

            GatewayZoneEventRuntime.ActiveAdmissionSnapshot bob=await f.CreateActiveSource("bob",
                "00000000-0000-0000-0000-000000000051","00000000-0000-0000-0000-000000000052",
                "00000000-0000-0000-0000-000000000053");
            var bobIncoming=new GatewayNormalReplacementIncoming("bob-new","bob","00000000-0000-0000-0000-000000000054","forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Rejected,f.Replacements.TryBegin(bob,f.Authority,bobIncoming,new object(),out _));
            Action<ZoneNormalRetirementApplied2Packet>[] substitutions=
            [
                p=>p.ProtocolVersion=1,p=>p.SessionId="other-session",p=>p.UserId="mallory",
                p=>p.AuthSessionId="00000000-0000-0000-0000-000000000081",p=>p.SessionEpoch++,p=>p.ConsumerEpoch++,
                p=>p.ConsumerClaimId="00000000-0000-0000-0000-000000000082",p=>p.GatewayInstanceId="gateway-b",
                p=>p.RoutingOwnerFencingToken++,p=>p.PlacementId="00000000-0000-0000-0000-000000000083",
                p=>p.ZoneId="00000000-0000-0000-0000-000000000084",p=>p.ZoneName="desert",p=>p.ZoneGeneration++,
                p=>p.AdmissionAttemptId="00000000-0000-0000-0000-000000000085",p=>p.AdmissionPurpose="Transfer",
                p=>p.TransferId="00000000-0000-0000-0000-000000000086",p=>p.RetirementId="00000000-0000-0000-0000-000000000087",
                p=>p.RetirementReason="Switch",p=>p.FinalEventSequence++,
                p=>p.SourceRetireReceiptId="00000000-0000-0000-0000-000000000099",
            ];
            foreach(Action<ZoneNormalRetirementApplied2Packet> substitute in substitutions)
            {
                ZoneNormalRetirementApplied2Packet wrong=Applied(firstReceipt);substitute(wrong);
                Assert.False(f.Replacements.OnNormalRetirementApplied(wrong,f.Authority));
                Assert.Equal(1,f.Replacements.ConfirmedCount);
            }
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(firstReceipt),f.Authority));
            Assert.Equal(0,f.Replacements.ConfirmedCount);
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,f.Replacements.TryBegin(bob,f.Authority,bobIncoming,new object(),out _));
        }
    }

    [Fact]
    public async Task AppliedAcknowledgmentIsBoundedAndReplaysOnlyTheExactCurrentZoneOwnerTuple()
    {
        Fixture f=await Fixture.Create(maximumPerZone:1,maximumZones:1);
        using(f)
        {
            ZoneSourceRetireReceipt2Packet firstReceipt=await CompleteDifferentAuthenticationReplacement(f,f.Source,f.Authority,
                new GatewayNormalReplacementIncoming("alice-new","alice",NewAuth,"forest",new object()),
                new RemoteProgressConsumer("alice",NewAuth,3,4,"00000000-0000-0000-0000-000000000041","gateway-a",7),11);
            ZoneNormalRetirementApplied2Packet firstApplied=Applied(firstReceipt);
            Assert.True(f.Replacements.OnNormalRetirementApplied(firstApplied,f.Authority));
            Assert.Equal(1,f.Replacements.AppliedAcknowledgmentCount);
            Assert.True(f.Replacements.HasRetirement(firstReceipt.RetirementId));

            f.Replacements.NotifyAuthority(f.Authority);
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(firstReceipt),f.Authority));
            f.Replacements.NotifyAuthority(new GatewayNormalReplacementZoneAuthority("other-zone","desert",9,new object()));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(firstReceipt),f.Authority));

            ZoneNormalRetirementApplied2Packet changed=Applied(firstReceipt);
            changed.AppliedId="00000000-0000-0000-0000-000000000072";
            Assert.False(f.Replacements.OnNormalRetirementApplied(changed,f.Authority));

            GatewayZoneEventRuntime.ActiveAdmissionSnapshot secondSource=await f.CreateActiveSource("bob",
                "00000000-0000-0000-0000-000000000081", "00000000-0000-0000-0000-000000000082", "00000000-0000-0000-0000-000000000083");
            ZoneSourceRetireReceipt2Packet secondReceipt=await CompleteDifferentAuthenticationReplacement(f,secondSource,f.Authority,
                new GatewayNormalReplacementIncoming("bob-new","bob","00000000-0000-0000-0000-000000000084","forest",new object()),
                new RemoteProgressConsumer("bob","00000000-0000-0000-0000-000000000084",secondSource.SessionEpoch+1,secondSource.ConsumerEpoch+1,
                    "00000000-0000-0000-0000-000000000085","gateway-a",7),12);
            ZoneNormalRetirementApplied2Packet secondApplied=Applied(secondReceipt);
            Assert.True(f.Replacements.OnNormalRetirementApplied(secondApplied,f.Authority));
            Assert.Equal(1,f.Replacements.AppliedAcknowledgmentCount);
            Assert.False(f.Replacements.HasRetirement(firstReceipt.RetirementId));
            Assert.False(f.Replacements.OnNormalRetirementApplied(firstApplied,f.Authority));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(secondReceipt),f.Authority));

            var rebound=new GatewayNormalReplacementZoneAuthority(Zone,"forest",9,new object());
            f.Replacements.NotifyAuthority(rebound);
            Assert.Equal(1,f.Replacements.AppliedAcknowledgmentCount);
            Assert.False(f.Replacements.OnNormalRetirementApplied(secondApplied,f.Authority));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(secondReceipt),rebound));

            var nextGeneration=new GatewayNormalReplacementZoneAuthority(Zone,"forest",10,rebound.Peer);
            f.Replacements.NotifyAuthority(nextGeneration);
            Assert.Equal(0,f.Replacements.AppliedAcknowledgmentCount);
            Assert.False(f.Replacements.HasRetirement(secondReceipt.RetirementId));
            Assert.False(f.Replacements.OnNormalRetirementApplied(secondApplied,nextGeneration));
        }
    }

    [Fact]
    public async Task ActiveAwaitingSuccessorRejectsChangedAppliedIdAfterFirstExactApplied()
    {
        Fixture f=await Fixture.Create(maximumPerZone:1,maximumZones:1);
        using(f)
        {
            var incoming=new GatewayNormalReplacementIncoming("alice-new","alice",NewAuth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,new object(),out string retirementId));
            f.Replacements.Tick();
            Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(f.Source,retirementId,11),f.Authority));
            Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
            f.Replacements.Tick();
            ZoneSourceRetireReceipt2Packet receipt=Receipt(f.Control.Retires[^1]);
            receipt.ReceiptId=Guid.NewGuid().ToString("D");
            Assert.True(f.Replacements.OnSourceRetireReceipt(receipt,f.Authority));
            f.Replacements.Tick();

            ZoneNormalRetirementApplied2Packet exact=Applied(receipt);
            Assert.True(f.Replacements.OnNormalRetirementApplied(exact,f.Authority));
            ZoneNormalRetirementApplied2Packet changed=Applied(receipt);
            changed.AppliedId="00000000-0000-0000-0000-000000000072";
            Assert.False(f.Replacements.OnNormalRetirementApplied(changed,f.Authority));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(receipt),f.Authority));
        }
    }

    [Fact]
    public async Task AppliedAcknowledgmentExactReplayRefreshesLruPosition()
    {
        Fixture f=await Fixture.Create(maximumPerZone:2,maximumZones:1);
        using(f)
        {
            ZoneSourceRetireReceipt2Packet first=await CompleteDifferentAuthenticationReplacement(f,f.Source,f.Authority,
                new GatewayNormalReplacementIncoming("alice-new","alice",NewAuth,"forest",new object()),
                new RemoteProgressConsumer("alice",NewAuth,3,4,"00000000-0000-0000-0000-000000000041","gateway-a",7),11);
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(first),f.Authority));
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot secondSource=await f.CreateActiveSource("bob",
                "00000000-0000-0000-0000-000000000081","00000000-0000-0000-0000-000000000082","00000000-0000-0000-0000-000000000083");
            ZoneSourceRetireReceipt2Packet second=await CompleteDifferentAuthenticationReplacement(f,secondSource,f.Authority,
                new GatewayNormalReplacementIncoming("bob-new","bob","00000000-0000-0000-0000-000000000084","forest",new object()),
                new RemoteProgressConsumer("bob","00000000-0000-0000-0000-000000000084",secondSource.SessionEpoch+1,secondSource.ConsumerEpoch+1,
                    "00000000-0000-0000-0000-000000000085","gateway-a",7),12);
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(second),f.Authority));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(first),f.Authority));

            GatewayZoneEventRuntime.ActiveAdmissionSnapshot thirdSource=await f.CreateActiveSource("charlie",
                "00000000-0000-0000-0000-000000000091","00000000-0000-0000-0000-000000000092","00000000-0000-0000-0000-000000000093");
            ZoneSourceRetireReceipt2Packet third=await CompleteDifferentAuthenticationReplacement(f,thirdSource,f.Authority,
                new GatewayNormalReplacementIncoming("charlie-new","charlie","00000000-0000-0000-0000-000000000094","forest",new object()),
                new RemoteProgressConsumer("charlie","00000000-0000-0000-0000-000000000094",thirdSource.SessionEpoch+1,thirdSource.ConsumerEpoch+1,
                    "00000000-0000-0000-0000-000000000095","gateway-a",7),13);
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(third),f.Authority));

            Assert.False(f.Replacements.OnNormalRetirementApplied(Applied(second),f.Authority));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(first),f.Authority));
            Assert.True(f.Replacements.OnNormalRetirementApplied(Applied(third),f.Authority));
        }
    }

    [Fact]
    public async Task HistoricalReceiptRequeuesItsOwnConfirmWithoutTouchingLaterSameUserReplacement()
    {
        Fixture f=await Fixture.Create(maximumPerZone:2,maximumZones:1);
        using(f)
        {
            ZoneSourceRetireReceipt2Packet historical=await CompleteDifferentAuthenticationReplacement(f,f.Source,f.Authority,
                new GatewayNormalReplacementIncoming("alice-new","alice",NewAuth,"forest",new object()),
                new RemoteProgressConsumer("alice",NewAuth,3,4,"00000000-0000-0000-0000-000000000091","gateway-a",7),11);
            Assert.Equal(1,f.Replacements.ConfirmedCount);
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot current=await f.CreateActiveSource("alice",
                "00000000-0000-0000-0000-000000000092","00000000-0000-0000-0000-000000000093",
                "00000000-0000-0000-0000-000000000094");
            var nextIncoming=new GatewayNormalReplacementIncoming("alice-next","alice",
                "00000000-0000-0000-0000-000000000095","forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(current,f.Authority,nextIncoming,new object(),out string nextRetirementId));
            GatewayNormalReplacementPhase? phase=f.Replacements.GetPhase("alice",nextRetirementId);
            int calls=f.Local.Calls;int confirms=f.Control.Confirms.Count;
            f.Control.SourceOwnerBound=false;
            Assert.True(f.Replacements.OnSourceRetireReceipt(historical,f.Authority));
            f.Replacements.Tick();
            Assert.Equal(confirms+1,f.Control.Confirms.Count);
            Assert.Equal(historical.RetirementId,f.Control.Confirms[^1].RetirementId);
            Assert.Equal(phase,f.Replacements.GetPhase("alice",nextRetirementId));
            Assert.Equal(calls,f.Local.Calls);
            Assert.True(f.Replacements.HasActiveReplacement("alice"));
            Assert.Equal(1,f.Replacements.ConfirmedCount);
        }
    }

    [Fact]
    public async Task ActiveAndConfirmedRetriesAlternatePriorityWhenTheControlQueueHasOneSlot()
    {
        Fixture f=await Fixture.Create(maximumPerZone:2,maximumZones:1);
        using(f)
        {
            ZoneSourceRetireReceipt2Packet confirmedReceipt=await CompleteDifferentAuthenticationReplacement(f,f.Source,f.Authority,
                new GatewayNormalReplacementIncoming("alice-new","alice",NewAuth,"forest",new object()),
                new RemoteProgressConsumer("alice",NewAuth,3,4,"00000000-0000-0000-0000-000000000061","gateway-a",7),11);
            int initialSuccessfulConfirms=f.Control.SuccessfulConfirmedRetries;
            Assert.True(f.Replacements.OnSourceRetireReceipt(confirmedReceipt,f.Authority));

            GatewayZoneEventRuntime.ActiveAdmissionSnapshot bob=await f.CreateActiveSource("bob",
                "00000000-0000-0000-0000-000000000062","00000000-0000-0000-0000-000000000063",
                "00000000-0000-0000-0000-000000000064");
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,f.Replacements.TryBegin(bob,f.Authority,
                new GatewayNormalReplacementIncoming("bob-new","bob","00000000-0000-0000-0000-000000000065","forest",new object()),
                new object(),out _));

            f.Control.AvailableQueueSlots=1;
            f.Replacements.Tick();
            Assert.Equal(initialSuccessfulConfirms,f.Control.SuccessfulConfirmedRetries);

            f.Now += Stopwatch.Frequency/10;
            f.Control.AvailableQueueSlots=1;
            f.Replacements.Tick();
            Assert.Equal(initialSuccessfulConfirms+1,f.Control.SuccessfulConfirmedRetries);
        }
    }

    [Fact]
    public async Task ReadyRetriesAfterPendingBudgetAndRetainedCloseStartsAfterWorkerPermitReturns()
    {
        Fixture f=await Fixture.Create(maximumPerZone:1,maximumZones:1);
        using(f)
        {
            RemoteProgressConsumer bob=(await f.Progress.AdmitAsync(new RemoteProgressAdmissionRequest(
                "bob","00000000-0000-0000-0000-000000000091","00000000-0000-0000-0000-000000000092",
                "gateway-a",8,1,"catalog"),default)).Consumer!.Value;
            Assert.True(f.Placements.TryCreateAttempt(bob,Zone,9,"forest",false,out RemoteZonePlacementAttempt? bobPrepare));
            Assert.True(f.Placements.TryBegin(bobPrepare!,default));
            RemoteZonePlacementCompletion prepareCompletion=await f.WaitPlacement();

            var incoming=new GatewayNormalReplacementIncoming("new-session","alice",NewAuth,"forest",new object());
            Assert.Equal(GatewayNormalReplacementBeginResult.Started,
                f.Replacements.TryBegin(f.Source,f.Authority,incoming,f.SourceSessionReference,out string retirementId));
            f.Replacements.Tick();
            var ready=new GatewayNormalCloseReady(f.Source,retirementId,37);
            Assert.False(f.Replacements.OnCloseReady(ready,f.Authority));
            Assert.Equal(GatewayNormalReplacementPhase.AwaitingCloseReady,f.Replacements.GetPhase("alice",retirementId));

            f.Placements.ReleaseCompletion(prepareCompletion);
            Assert.True(f.Placements.TryCreateAttempt(bob,Zone,9,"forest",false,out RemoteZonePlacementAttempt? bobActivate));
            Assert.True(f.Placements.TryBegin(bobActivate!,default));
            RemoteZonePlacementCompletion activateCompletion=await f.WaitPlacement();
            Assert.True(f.Replacements.OnCloseReady(ready,f.Authority));
            Assert.Equal(0,f.PlacementTransport.CloseCalls);
            Assert.Equal(GatewayNormalReplacementPhase.ClosingPlacement,f.Replacements.GetPhase("alice",retirementId));

            f.Placements.ReleaseCompletion(activateCompletion);
            f.Now=Stopwatch.Frequency/10;
            f.Replacements.Tick();
            RemoteZonePlacementCompletion close=await f.WaitPlacement();
            Assert.Equal(RemoteZonePlacementOperation.CloseNormal,close.Attempt.Operation);
            Assert.Equal(37,close.Attempt.FinalEventSequence);
            Assert.True(f.Replacements.TryHandlePlacementCompletion(close));
            Assert.Equal(1,f.PlacementTransport.CloseCalls);
        }
    }

    [Fact]
    public void RetiredGatherCompletionNeverRewritesTheFreshCommandEpoch()
    {
        Assert.Equal((19L,4L),GatewayNormalReplacementCursor.AfterRetiredGather(19,4,3,12));
        Assert.Equal((19L,12L),GatewayNormalReplacementCursor.AfterRetiredGather(19,4,19,12));
        Assert.Equal((19L,12L),GatewayNormalReplacementCursor.AfterRetiredGather(19,12,19,7));
    }

    private static async Task<ZoneSourceRetireReceipt2Packet> CompleteDifferentAuthenticationReplacement(Fixture f,
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,GatewayNormalReplacementZoneAuthority authority,
        GatewayNormalReplacementIncoming incoming,RemoteProgressConsumer staged,long finalSequence)
    {
        Assert.Equal(GatewayNormalReplacementBeginResult.Started,
            f.Replacements.TryBegin(source,authority,incoming,new object(),out string retirementId));
        f.Replacements.Tick();
        Assert.True(f.Replacements.OnCloseReady(new GatewayNormalCloseReady(source,retirementId,finalSequence),authority));
        Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
        f.Replacements.Tick();
        ZoneSourceRetire2Packet retire=f.Control.Retires[^1];
        ZoneSourceRetireReceipt2Packet receipt=Receipt(retire);
        receipt.ReceiptId=Guid.NewGuid().ToString("D");
        Assert.True(f.Replacements.OnSourceRetireReceipt(receipt,authority));
        f.Replacements.Tick();
        Assert.True(f.Replacements.NotifyStagedConsumer(source.UserId,retirementId,staged));
        Assert.True(f.Replacements.TryClaimSuccessor(source.UserId,retirementId,out GatewayNormalReplacementCoordinator.SuccessorLease? successor));
        Assert.True(successor!.Complete());
        return receipt;
    }

    private static ZoneSourceRetireReceipt2Packet Receipt(ZoneSourceRetire2Packet p) => new()
    {
        SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch,
        ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId,
        RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId,
        ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId,
        AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId,
        RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=ReceiptId,
    };

    private static ZoneNormalRetirementApplied2Packet Applied(ZoneSourceRetireReceipt2Packet p) => new()
    {
        ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,
        SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,
        GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,
        PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,
        AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,
        RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,FinalEventSequence=p.FinalEventSequence,
        SourceRetireReceiptId=p.ReceiptId,AppliedId="00000000-0000-0000-0000-000000000071",
    };

    private static ZoneNormalRetirementApplied2Packet Applied(ZoneSourceRetireConfirm2Packet p) => new()
    {
        ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,
        SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,
        GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,
        PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,
        AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,
        RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,FinalEventSequence=p.FinalEventSequence,
        SourceRetireReceiptId=p.ReceiptId,AppliedId="00000000-0000-0000-0000-000000000071",
    };

    private static GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source(object peer) => new(
        "old-session","alice",Auth,2,3,Claim,"gateway-a",7,
        "00000000-0000-0000-0000-000000000018",Zone,"forest",9,Attempt,"Initial",string.Empty,peer);

    private sealed class Fixture : IDisposable
    {
        private Fixture(RemoteProgressCoordinator progress, GatewayGatherPermitCoordinator gather,
            RemoteZonePlacementAdmissionBridge placements, PlacementTransport placementTransport, ControlSink control, LocalRuntime local,
            GatewayNormalReplacementCoordinator replacements, GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
            GatewayNormalReplacementZoneAuthority authority)
        { Progress=progress; Gather=gather; Placements=placements; PlacementTransport=placementTransport; Control=control; Local=local; Replacements=replacements; Source=source; Authority=authority; }
        internal RemoteProgressCoordinator Progress { get; }
        internal GatewayGatherPermitCoordinator Gather { get; }
        internal RemoteZonePlacementAdmissionBridge Placements { get; }
        internal PlacementTransport PlacementTransport { get; }
        internal ControlSink Control { get; }
        internal LocalRuntime Local { get; }
        internal GatewayNormalReplacementCoordinator Replacements { get; }
        internal GatewayZoneEventRuntime.ActiveAdmissionSnapshot Source { get; }
        internal GatewayNormalReplacementZoneAuthority Authority { get; }
        internal object SourceSessionReference { get; } = new();
        internal long Now { get => Control.Now; set => Control.Now = value; }

        internal static async Task<Fixture> Create(int maximumPerZone = 2, int maximumZones = 1)
        {
            var normal = new NormalTransport(); var progress = new RemoteProgressCoordinator(normal);
            RemoteProgressConsumer consumer = (await progress.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice", Auth, Claim, "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
            var placementTransport = new PlacementTransport(); var placements = new RemoteZonePlacementAdmissionBridge(placementTransport, maximumPerZone * maximumZones);
            Assert.True(placements.TryCreateAttempt(consumer, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? prepare));
            Assert.True(placements.TryBegin(prepare!, default)); placements.ReleaseCompletion(await Wait(placements));
            Assert.True(placements.TryCreateAttempt(consumer, Zone, 9, "forest", false, out RemoteZonePlacementAttempt? activate));
            Assert.True(placements.TryBegin(activate!, default)); placements.ReleaseCompletion(await Wait(placements)); Assert.True(placements.TryMarkZoneReady(activate));
            object zonePeer = new();
            var source = new GatewayZoneEventRuntime.ActiveAdmissionSnapshot("old-session", "alice", Auth, consumer.SessionEpoch,
                consumer.ConsumerEpoch, consumer.ConsumerClaimId, consumer.GatewayInstanceId, consumer.RoutingOwnerFencingToken,
                prepare!.PlacementId, Zone, "forest", 9, Attempt, "Initial", string.Empty, zonePeer);
            var authority = new GatewayNormalReplacementZoneAuthority(Zone, "forest", 9, zonePeer);
            var gather = new GatewayGatherPermitCoordinator(new PermitTransport(), new PermitControl(), progress,
                new(maximumPerZone, maximumZones), () => 0);
            var control = new ControlSink(); var local = new LocalRuntime(placements);
            var replacements = new GatewayNormalReplacementCoordinator(gather, placements, control, local,
                new(maximumPerZone, maximumZones), () => control.Now);
            return new Fixture(progress, gather, placements, placementTransport, control, local, replacements, source, authority);
        }

        internal Task<RemoteZonePlacementCompletion> WaitPlacement() => Wait(Placements);
        internal async Task<GatewayZoneEventRuntime.ActiveAdmissionSnapshot> CreateActiveSource(string user,string auth,string claim,string attempt)
        {
            RemoteProgressConsumer consumer=(await Progress.AdmitAsync(new RemoteProgressAdmissionRequest(
                user,auth,claim,"gateway-a",8,1,"catalog"),default)).Consumer!.Value;
            Assert.True(Placements.TryCreateAttempt(consumer,Zone,9,"forest",false,out RemoteZonePlacementAttempt? prepare));
            Assert.True(Placements.TryBegin(prepare!,default)); Placements.ReleaseCompletion(await Wait(Placements));
            Assert.True(Placements.TryCreateAttempt(consumer,Zone,9,"forest",false,out RemoteZonePlacementAttempt? activate));
            Assert.True(Placements.TryBegin(activate!,default)); Placements.ReleaseCompletion(await Wait(Placements));
            Assert.True(Placements.TryMarkZoneReady(activate!));
            return new GatewayZoneEventRuntime.ActiveAdmissionSnapshot(user+"-session",user,auth,consumer.SessionEpoch,
                consumer.ConsumerEpoch,consumer.ConsumerClaimId,consumer.GatewayInstanceId,consumer.RoutingOwnerFencingToken,
                prepare!.PlacementId,Zone,"forest",9,attempt,"Initial",string.Empty,Authority.Peer);
        }
        private static async Task<RemoteZonePlacementCompletion> Wait(RemoteZonePlacementAdmissionBridge bridge)
        { for(int i=0;i<200;i++){ if(bridge.TryDequeue(out RemoteZonePlacementCompletion? c)) return c!; await Task.Delay(5); } throw new TimeoutException(); }
        public void Dispose() { Replacements.Dispose(); Gather.Dispose(); Placements.Dispose(); }
    }

    private sealed class ControlSink : IGatewayNormalReplacementControlSink
    {
        internal readonly List<GatewayNormalCloseBegin> Begins=[]; internal readonly List<ZoneSourceRetire2Packet> Retires=[];
        internal readonly List<GatewayNormalReplacementZoneAuthority> BeginAuthorities=[];
        internal readonly List<ZoneSourceRetireConfirm2Packet> Confirms=[]; internal bool ConfirmResult=true; internal long Now;
        internal bool SourceOwnerBound=true;
        internal int AvailableQueueSlots=int.MaxValue; internal int SuccessfulConfirmedRetries;
        private bool AcceptQueue()
        {
            if(AvailableQueueSlots<=0) return false;
            if(AvailableQueueSlots!=int.MaxValue) AvailableQueueSlots--;
            return true;
        }
        public bool IsSourceOwnerBound(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
            GatewayNormalReplacementZoneAuthority authority) => SourceOwnerBound;
        public bool TrySendCloseBegin(GatewayNormalCloseBegin begin, GatewayNormalReplacementZoneAuthority authority)
        { Begins.Add(begin); BeginAuthorities.Add(authority); return AcceptQueue(); }
        public bool TrySendSourceRetire(ZoneSourceRetire2Packet request, GatewayNormalReplacementZoneAuthority _)
        { Retires.Add(request); return AcceptQueue(); }
        public bool TrySendSourceRetireConfirm(ZoneSourceRetireConfirm2Packet confirm, GatewayNormalReplacementZoneAuthority _)
        {
            Confirms.Add(confirm);
            bool accepted=ConfirmResult && AcceptQueue();
            if(accepted) SuccessfulConfirmedRetries++;
            return accepted;
        }
    }

    private sealed class LocalRuntime(RemoteZonePlacementAdmissionBridge placements) : IGatewayNormalReplacementLocalRuntime
    {
        internal int DisconnectCompletionCalls;
        internal bool DisconnectCompletionResult = true;
        internal int Calls; internal object CandidateProof { get; } = new(); internal RemoteZonePlacementAdmissionBridge.RetiredProof? PlacementProof;
        public bool TryRetireSource(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source, object sourceSessionReference, RemoteZonePlacementAttempt closeAttempt,
            ZoneSourceRetireReceipt2Packet receipt, GatewayGatherPermitCoordinator.ReplacementDrainLease drain, out object? retiredGatherCandidateProof)
        {
            Calls++; retiredGatherCandidateProof=null;
            if (!drain.IsDrained || source.PlacementId != closeAttempt.PlacementId ||
                !placements.TryRetireNormalClose(closeAttempt, receipt.FinalEventSequence, receipt.ReceiptId, out PlacementProof)) return false;
            retiredGatherCandidateProof=CandidateProof; return true;
        }
        public bool IsConfirmedRetirementCurrent(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
            ZoneSourceRetireReceipt2Packet receipt,object retiredSourceProof) =>
            ReferenceEquals(retiredSourceProof,CandidateProof) && PlacementProof?.IsCurrent==true &&
            source.PlacementId==PlacementProof.CloseAttempt.PlacementId && receipt.ReceiptId==PlacementProof.ReceiptId;
        public bool TryCompleteDisconnect(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
            ZoneSourceRetireReceipt2Packet receipt, object proof, GatewayGatherPermitCoordinator.ReplacementDrainLease drain)
        {
            DisconnectCompletionCalls++;
            if (!DisconnectCompletionResult || !IsConfirmedRetirementCurrent(source, receipt, proof)) return false;
            drain.Dispose();
            return true;
        }
    }

    /// <summary>
    /// A close that comes back Busy, Unavailable or Canceled is retried after a backoff of 100 ms doubling per failure.
    /// The retry is not begun while the failed completion is being handled, nor before its time has come.
    /// </summary>
    [Fact]
    public async Task FailedCloseIsRetriedOnlyAfterItsBackoffHasElapsed()
    {
        using Fixture f = await Fixture.Create();
        Assert.Equal(GatewayNormalReplacementBeginResult.Started,
            f.Replacements.TryBeginDisconnect(f.Source, f.Authority, f.SourceSessionReference, out string id));
        f.Replacements.Tick();
        foreach (string outcome in new[] { "Unavailable", "Busy", "Canceled" }) f.PlacementTransport.CloseOutcomes.Enqueue(outcome);
        Assert.True(f.Replacements.OnCloseReady(new(f.Source, id, 41), f.Authority));
        long unit = Stopwatch.Frequency / 10;
        long[] backoff = [unit, unit * 2, unit * 4];
        for (int attempt = 0; attempt < backoff.Length; attempt++)
        {
            RemoteZonePlacementCompletion failed = await f.WaitPlacement();
            Assert.NotEqual("Ok", failed.Outcome);
            Assert.Equal(attempt + 1, f.PlacementTransport.CloseCalls);
            Assert.True(f.Replacements.TryHandlePlacementCompletion(failed));
            Assert.Equal(GatewayNormalReplacementPhase.ClosingPlacement, f.Replacements.GetPhase("alice", id));
            // Handling the failure does not begin the retry, and neither does a tick before the backoff has elapsed.
            Assert.Equal(attempt + 1, f.PlacementTransport.CloseCalls);
            f.Replacements.Tick();
            f.Now += backoff[attempt] - 1; f.Replacements.Tick();
            await Task.Delay(20);
            Assert.Equal(attempt + 1, f.PlacementTransport.CloseCalls);
            f.Now += 1; f.Replacements.Tick();
        }
        RemoteZonePlacementCompletion succeeded = await f.WaitPlacement();
        Assert.Equal("Ok", succeeded.Outcome);
        Assert.Equal(4, f.PlacementTransport.CloseCalls);
        Assert.True(f.Replacements.TryHandlePlacementCompletion(succeeded));
        Assert.Equal(GatewayNormalReplacementPhase.AwaitingSourceReceipt, f.Replacements.GetPhase("alice", id));
    }

    [Fact]
    public async Task DisconnectUsesOriginalConsumerAndCompletesOnlyAfterExactAppliedWithoutSuccessor()
    {
        using Fixture f = await Fixture.Create();
        Assert.Equal(GatewayNormalReplacementBeginResult.Started,
            f.Replacements.TryBeginDisconnect(f.Source, f.Authority, f.SourceSessionReference, out string id));
        Assert.Equal(GatewayNormalReplacementBeginResult.Coalesced,
            f.Replacements.TryBeginDisconnect(f.Source, f.Authority, f.SourceSessionReference, out string duplicate));
        Assert.Equal(id, duplicate);
        Assert.Equal(GatewayNormalReplacementBeginResult.Rejected, f.Replacements.TryBegin(f.Source, f.Authority,
            new("incoming", "alice", NewAuth, "forest", new object()), f.SourceSessionReference, out _));
        Assert.False(f.Replacements.NotifyStagedConsumer("alice", id, new("alice", NewAuth, 3, 4, Claim, "gateway-a", 7)));
        Assert.False(f.Replacements.TryReauthenticateIncoming("alice", Auth, "forest", new object(), out _));
        f.Replacements.Tick();
        Assert.Single(f.Control.Begins);
        Assert.True(f.Replacements.OnCloseReady(new(f.Source, id, 41), f.Authority));
        Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
        f.Replacements.Tick();
        ZoneSourceRetire2Packet request = Assert.Single(f.Control.Retires);
        Assert.Equal(f.Source.ConsumerEpoch, request.ConsumerEpoch);
        Assert.True(f.Replacements.OnSourceRetireReceipt(Receipt(request), f.Authority));
        Assert.Equal(1, f.Replacements.ActiveCount);
        f.Replacements.Tick();
        Assert.Equal(GatewayNormalReplacementPhase.AwaitingDisconnectApplied, f.Replacements.GetPhase("alice", id));
        Assert.False(f.Replacements.NeedsSuccessorRegister("alice", id));
        Assert.False(f.Replacements.TryClaimSuccessor("alice", id, out _));
        ZoneNormalRetirementApplied2Packet applied = Applied(Assert.Single(f.Control.Confirms));
        var wrong = Applied(f.Control.Confirms[0]); wrong.FinalEventSequence++;
        Assert.False(f.Replacements.OnNormalRetirementApplied(wrong, f.Authority));
        Assert.False(f.Replacements.OnNormalRetirementApplied(applied, f.Authority with { ZoneGeneration = 10 }));
        Assert.True(f.Replacements.OnNormalRetirementApplied(applied, f.Authority));
        Assert.Equal(0, f.Replacements.ActiveCount);
        Assert.Equal(0, f.Replacements.ConfirmedCount);
        Assert.Equal(1, f.Replacements.AppliedAcknowledgmentCount);
        Assert.Equal(1, f.Local.DisconnectCompletionCalls);
        Assert.True(f.Replacements.OnNormalRetirementApplied(applied, f.Authority));
        f.Replacements.Tick();
        Assert.Equal(1, f.Local.DisconnectCompletionCalls);
        Assert.Equal(1, f.PlacementTransport.CloseCalls);
    }

    [Fact]
    public async Task DisconnectAppliedCacheDoesNotHideFailedLocalCompletionFromTickRetry()
    {
        using Fixture f = await Fixture.Create(maximumPerZone: 1, maximumZones: 1);
        Assert.Equal(GatewayNormalReplacementBeginResult.Started,
            f.Replacements.TryBeginDisconnect(f.Source, f.Authority, f.SourceSessionReference, out string id));
        f.Replacements.Tick();
        Assert.True(f.Replacements.OnCloseReady(new(f.Source, id, 9), f.Authority));
        Assert.True(f.Replacements.TryHandlePlacementCompletion(await f.WaitPlacement()));
        f.Replacements.Tick();
        Assert.True(f.Replacements.OnSourceRetireReceipt(Receipt(f.Control.Retires[0]), f.Authority));
        f.Replacements.Tick();
        f.Local.DisconnectCompletionResult = false;
        ZoneNormalRetirementApplied2Packet applied = Applied(f.Control.Confirms[0]);
        Assert.True(f.Replacements.OnNormalRetirementApplied(applied, f.Authority));
        Assert.True(f.Replacements.OnNormalRetirementApplied(applied, f.Authority));
        Assert.Equal(1, f.Replacements.ActiveCount);
        f.Replacements.Tick();
        Assert.Equal(2, f.Local.DisconnectCompletionCalls);
        Assert.Equal(1, f.Replacements.ActiveCount);
        f.Local.DisconnectCompletionResult = true;
        f.Replacements.Tick();
        Assert.Equal(0, f.Replacements.ActiveCount);
        Assert.Equal(3, f.Local.DisconnectCompletionCalls);
        Assert.True(f.Replacements.OnNormalRetirementApplied(applied, f.Authority));
    }

    [Fact]
    public async Task ReplacementFirstRejectsDisconnectAndKeepsOriginalIncomingContract()
    {
        using Fixture f = await Fixture.Create();
        Assert.Equal(GatewayNormalReplacementBeginResult.Started, f.Replacements.TryBegin(f.Source, f.Authority,
            new("incoming", "alice", NewAuth, "forest", new object()), f.SourceSessionReference, out _));
        Assert.Equal(GatewayNormalReplacementBeginResult.Rejected,
            f.Replacements.TryBeginDisconnect(f.Source, f.Authority, f.SourceSessionReference, out _));
        f.Replacements.Tick();
        Assert.Single(f.Control.Begins);
        Assert.Equal(0, f.Local.DisconnectCompletionCalls);
    }

    private sealed class PlacementTransport : IRemoteZonePlacementTransport
    {
        internal Queue<string> CloseOutcomes { get; }=[]; internal int CloseCalls;
        public Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest r, CancellationToken _) => Ok(r.PlacementId);
        public Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest r, CancellationToken _) => Ok(r.PlacementId);
        public Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest r, CancellationToken _) => Ok(r.PlacementId);
        public Task<ZonePlacementResponse> CloseAsync(ZonePlacementCloseRequest r, CancellationToken _)
        { CloseCalls++; return Task.FromResult(new ZonePlacementResponse { Outcome=CloseOutcomes.Count==0?"Ok":CloseOutcomes.Dequeue(),PlacementId=r.Placement.PlacementId }); }
        private static Task<ZonePlacementResponse> Ok(string id) => Task.FromResult(new ZonePlacementResponse { Outcome="Ok", PlacementId=id });
    }

    private sealed class PermitTransport : IGatewayGatherPermitProgressTransport
    {
        public bool TryPrepareFrozen(NormalProgressCommandEnvelope request, out FrozenNormalProgressRequest? frozen)
        { byte[] body=Encoding.UTF8.GetBytes("{}"); frozen=new FrozenNormalProgressRequest(NormalProgressClient.CopyEnvelope(request),body,NormalProgressCommandHash.Compute(request.Command)); return true; }
        public Task<NormalProgressResponse> ExecuteFrozenAsync(FrozenNormalProgressRequest _, CancellationToken __) => throw new NotSupportedException();
        public Task<NormalProgressRecordedQueryResponse> ReplayRecordedAsync(NormalProgressRecordedQueryRequest _, CancellationToken __) => throw new NotSupportedException();
    }
    private sealed class PermitControl : IGatewayGatherPermitControlSink
    {
        public bool TrySendRequest(ZoneGatherPermitRequest2Packet _, GatewayZoneEventRuntime.ActiveAdmissionSnapshot __) => true;
        public bool TrySendRelease(ZoneGatherPermitRelease2Packet _, GatewayZoneEventRuntime.ActiveAdmissionSnapshot __) => true;
    }
    private sealed class NormalTransport : IRemoteProgressTransport
    {
        private long _consumer=2;
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest r, CancellationToken _) => Task.FromResult(new NormalSessionResponse
        { Outcome="Ok", SessionEpoch=r.AuthSessionId==Auth?2:3, ConsumerEpoch=++_consumer, CommandEpoch=3, NextSequence=9,
          CatalogVersion=1, CatalogFingerprint="catalog", Player=Snapshot(r.UserId) });
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest _, CancellationToken __) => throw new NotSupportedException();
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope _, CancellationToken __) => throw new NotSupportedException();
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest _, CancellationToken __) => throw new NotSupportedException();
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest _, CancellationToken __) => throw new NotSupportedException();
        private static PlayerSnapshot Snapshot(string user) => new() { UserId=user, CatalogVersion=1, CatalogFingerprint="catalog", Status=new(){Level=1}, Inventory=[], Equipment=[], DiscoveredItems=[], Quests=[], LearnedSkillIds=[], SkillLoadout=[], EnemyKills=[] };
    }
}
