using System.Text;
using System.Diagnostics;
using Seamless.Progression;
using Xunit;

namespace GatewayServer.Tests;

public sealed class GatewayGatherPermitCoordinatorTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";

    [Fact]
    public async Task GrantIsTheOnlyPathToFrozenHttpAndReceiptRetainsCandidateSlot()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) };
        var control = new ControlSink(); long now = 0;
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => now);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);

        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather()));
        permits.Tick();
        Assert.Single(control.Requests);
        Assert.Equal(0, progress.ExecuteCalls); // grant-before-HTTP gate

        ZoneGatherPermitGrant2Packet wrongZone = Grant(control.Requests[0]); wrongZone.ZoneId = "00000000-0000-0000-0000-000000000099";
        permits.OnGrant(wrongZone, placement.ZonePeer);
        Assert.Equal(0, progress.ExecuteCalls);
        permits.OnGrant(Grant(control.Requests[0]), placement.ZonePeer);
        permits.OnGrant(Grant(control.Requests[0]), placement.ZonePeer); // completed Task is not yet collected by Tick
        Assert.Equal(1, progress.ExecuteCalls);
        permits.Tick();
        Assert.Equal(1, progress.ExecuteCalls);
        permits.Tick();
        Assert.Single(control.Releases);
        permits.OnReleaseReceipt(Receipt(control.Releases[0]), placement.ZonePeer);
        using GatewayGatherPermitCoordinator.CandidateLease candidate = ClaimCandidate(permits, consumer);
        Assert.Equal("Ok", candidate.Outcome);
        Assert.Equal(1, permits.ActiveCount); // receipt only retires control obligation
        Assert.True(candidate.Complete());
        Assert.Equal(0, permits.ActiveCount);
    }

    [Fact]
    public async Task ExactDuplicateCoalescesDifferentGatherDoesNotReplaceFrozenIdentity()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport(); var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather()));
        Assert.Equal(GatewayGatherPermitBeginResult.Coalesced, permits.TryBegin(placement, Gather()));
        NormalProgressCommand conflict = Gather(); conflict.GatherNodeId = "other-node";
        Assert.Equal(GatewayGatherPermitBeginResult.Rejected, permits.TryBegin(placement, conflict));
        permits.Tick();
        Assert.Single(control.Requests);
        Assert.Equal(0, progress.ExecuteCalls);
    }

    [Fact]
    public async Task GrantAfterCoordinatorConsumerReplacementDoesNotPost()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport(); var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather())); permits.Tick();
        RemoteProgressAdmissionResult replacement = await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("alice", Auth, "00000000-0000-0000-0000-000000000016", "gateway-a", 7, 1, "catalog"), default);
        Assert.True(replacement.IsAdmitted);
        permits.OnGrant(Grant(control.Requests[0]), placement.ZonePeer);
        Assert.Equal(0, progress.ExecuteCalls);
    }

    [Fact]
    public async Task CandidateRetainsGlobalCapacityUntilExplicitStepFiveCompletion()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer alice = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        RemoteProgressConsumer bob = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("bob", Auth, "00000000-0000-0000-0000-000000000016", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        RemoteProgressConsumer carol = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("carol", Auth, "00000000-0000-0000-0000-000000000017", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        RemoteProgressConsumer dave = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("dave", Auth, "00000000-0000-0000-0000-000000000018", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) }; var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 2), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot a = Placement(alice, "00000000-0000-0000-0000-000000000014");
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(a, Gather())); permits.Tick(); permits.OnGrant(Grant(control.Requests[0]), a.ZonePeer); permits.Tick(); permits.Tick(); permits.OnReleaseReceipt(Receipt(control.Releases[0]), a.ZonePeer);
        Assert.Equal(GatewayGatherPermitBeginResult.Rejected, permits.TryBegin(Placement(bob, "00000000-0000-0000-0000-000000000014"), Gather()));
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot b = Placement(bob, "00000000-0000-0000-0000-000000000019");
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(b, Gather())); permits.Tick(); permits.OnGrant(Grant(control.Requests[1]), b.ZonePeer); permits.Tick(); permits.Tick(); permits.OnReleaseReceipt(Receipt(control.Releases[1]), b.ZonePeer);
        Assert.Equal(GatewayGatherPermitBeginResult.Rejected, permits.TryBegin(Placement(carol, "00000000-0000-0000-0000-000000000020"), Gather()));
        using GatewayGatherPermitCoordinator.CandidateLease aliceCandidate = ClaimCandidate(permits, alice);
        Assert.True(aliceCandidate.Complete());
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(carol, "00000000-0000-0000-0000-000000000014"), Gather()));
        using GatewayGatherPermitCoordinator.CandidateLease bobCandidate = ClaimCandidate(permits, bob);
        Assert.True(bobCandidate.Complete());
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(dave, "00000000-0000-0000-0000-000000000019"), Gather()));
    }

    [Fact]
    public async Task DueControlsRotateWhenOnlyOneQueuedSendCanSucceedPerTick()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer alice = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        RemoteProgressConsumer bob = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("bob", Auth, "00000000-0000-0000-0000-000000000016", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        long now = 0; long hundred = Stopwatch.Frequency / 10;
        var control = new ControlSink { RequestSuccessBudget = 0 };
        using var permits = new GatewayGatherPermitCoordinator(new PermitProgressTransport(), control, coordinator, new(1, 2), () => now);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(alice, "00000000-0000-0000-0000-000000000014"), Gather()));
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(bob, "00000000-0000-0000-0000-000000000019"), Gather()));
        permits.Tick(); // both requests are due, but neither can enter the one-slot sink.
        Assert.Empty(control.SuccessfulRequestUsers);
        control.RequestSuccessBudget = 1; now = hundred; permits.Tick();
        control.RequestSuccessBudget = 1; now += hundred * 2; permits.Tick();
        Assert.Equal(["bob", "alice"], control.SuccessfulRequestUsers);
    }

    [Fact]
    public void CurrentRegisteredZoneBindingRejectsOtherZoneAndAllowsCurrentReauthentication()
    {
        const string zoneA = "00000000-0000-0000-0000-000000000014";
        const string zoneB = "00000000-0000-0000-0000-000000000019";
        Assert.False(GatewayGatherPermitHostBinding.MatchesRegisteredZone(zoneB, "zone-b", 2, zoneA, "zone", 1));
        Assert.False(GatewayGatherPermitHostBinding.MatchesRegisteredZone(zoneA, "zone", 2, zoneA, "zone", 1));
        // A reauthenticated peer has a new peer object, but the same current registered Zone tuple.
        Assert.True(GatewayGatherPermitHostBinding.MatchesRegisteredZone(zoneA, "zone", 1, zoneA, "zone", 1));
    }

    [Fact]
    public async Task SameAuthorityNotifyDoesNotResetRequestBackoffAndOnlyExactReceiptRetiresControl()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) }; var control = new ControlSink { RequestResult = false, ReleaseResult = false }; long now = 0;
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => now);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather())); permits.Tick();
        permits.NotifyCurrentAuthority(placement); permits.Tick(); permits.NotifyCurrentAuthority(placement); permits.Tick();
        Assert.Single(control.Requests);
        now = long.MaxValue / 2; permits.Tick(); Assert.Equal(2, control.Requests.Count);
        control.Requests.Clear(); control.RequestResult = true; // no more Request is relevant after Grant
        ZoneGatherPermitGrant2Packet grant = Grant(new ZoneGatherPermitRequest2Packet { SessionId=placement.SessionId, UserId=placement.UserId, AuthSessionId=placement.AuthSessionId, SessionEpoch=placement.SessionEpoch, ConsumerEpoch=placement.ConsumerEpoch, ConsumerClaimId=placement.ConsumerClaimId, GatewayInstanceId=placement.GatewayInstanceId, RoutingOwnerFencingToken=placement.RoutingOwnerFencingToken, PlacementId=placement.PlacementId, ZoneId=placement.ZoneId, ZoneName=placement.ZoneName, ZoneGeneration=placement.ZoneGeneration, AdmissionAttemptId=placement.AdmissionAttemptId, AdmissionPurpose=placement.AdmissionPurpose, TransferId=placement.TransferId, PermitId="00000000-0000-0000-0000-0000000000aa", CommandEpoch=3, Sequence=9, Operation="Gather", CommandInputHash=NormalProgressCommandHash.Compute(Gather()), FrozenRequestByteCount=2 });
        // Wrong full tuple has zero effects even after retry scheduling.
        permits.OnGrant(grant, placement.ZonePeer); Assert.Equal(0, progress.ExecuteCalls);
    }

    [Fact]
    public async Task RequestAndReleaseUseExactBackoffBoundariesAndOnlyExactReceiptCreatesCandidate()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) }; var control = new ControlSink { ReleaseResult = false };
        long now = 0; long hundred = Stopwatch.Frequency / 10;
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => now);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather()));
        permits.Tick(); Assert.Single(control.Requests);
        now = hundred - 1; permits.Tick(); Assert.Single(control.Requests);
        now = hundred; permits.Tick(); Assert.Equal(2, control.Requests.Count);
        for (int i = 0; i < 6; i++) { now += Stopwatch.Frequency * 10; permits.Tick(); }
        int beforeCap = control.Requests.Count;
        now += Stopwatch.Frequency * 2 - 1; permits.Tick(); Assert.Equal(beforeCap, control.Requests.Count);
        now++; permits.Tick(); Assert.Equal(beforeCap + 1, control.Requests.Count);
        ZoneGatherPermitGrant2Packet grant = Grant(control.Requests[0]); permits.OnGrant(grant, placement.ZonePeer); permits.Tick(); permits.Tick();
        Assert.Single(control.Releases);
        now += hundred - 1; permits.Tick(); Assert.Single(control.Releases);
        now++; permits.Tick(); Assert.Equal(2, control.Releases.Count);
        ZoneGatherPermitReleaseReceipt2Packet wrong = Receipt(control.Releases[0]); wrong.PermitId = "00000000-0000-0000-0000-000000000099";
        permits.OnReleaseReceipt(wrong, placement.ZonePeer); Assert.False(permits.TryClaimCandidate(consumer, out _));
        ZoneGatherPermitReleaseReceipt2Packet wrongHash = Receipt(control.Releases[0]); wrongHash.CommandInputHash = new string('A', 64);
        permits.OnReleaseReceipt(wrongHash, placement.ZonePeer); Assert.False(permits.TryClaimCandidate(consumer, out _));
        ZoneGatherPermitReleaseReceipt2Packet wrongTuple = Receipt(control.Releases[0]); wrongTuple.AdmissionAttemptId = "00000000-0000-0000-0000-000000000099";
        permits.OnReleaseReceipt(wrongTuple, placement.ZonePeer); Assert.False(permits.TryClaimCandidate(consumer, out _));
        permits.OnReleaseReceipt(Receipt(control.Releases[0]), placement.ZonePeer); using GatewayGatherPermitCoordinator.CandidateLease candidate = ClaimCandidate(permits, consumer);
    }

    [Fact]
    public async Task DisposeReleasesFenceAndLateGrantHasNoEffect()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport(); var control = new ControlSink();
        var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather())); permits.Tick();
        ZoneGatherPermitGrant2Packet grant = Grant(control.Requests[0]); permits.Dispose(); permits.OnGrant(grant, placement.ZonePeer);
        Assert.Equal(0, progress.ExecuteCalls);
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, new NormalProgressCommand { Operation="UseItem", CommandEpoch=3, Sequence=10, ExpectedProgressRevision=0 }), default)).Outcome);
        Assert.Equal(1, normal.CommandCalls);
    }

    [Fact]
    public async Task StaleReplacementReplayNeverWinsOverNewestConsumer()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var b = new TaskCompletionSource<NormalProgressRecordedQueryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var c = new TaskCompletionSource<NormalProgressRecordedQueryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new PermitProgressTransport { Replay = request => request.CurrentConsumerEpoch == 4 ? b.Task : c.Task }; var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 2), () => 0);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(original), Gather()));
        RemoteProgressConsumer ownerB = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("alice", Auth, "00000000-0000-0000-0000-000000000016", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        permits.NotifyCurrentAuthority(Placement(ownerB));
        RemoteProgressConsumer ownerC = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("alice", Auth, "00000000-0000-0000-0000-000000000017", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        permits.NotifyCurrentAuthority(Placement(ownerC));
        b.SetResult(new NormalProgressRecordedQueryResponse { Outcome="NotRecorded" }); permits.Tick();
        Assert.Equal(2, progress.ReplayCalls); Assert.Empty(control.Releases);
        c.SetResult(new NormalProgressRecordedQueryResponse { Outcome="NotRecorded" }); permits.Tick(); permits.Tick();
        Assert.Single(control.Releases);
    }

    [Fact]
    public async Task QueuedFailedRefreshCompletionKeepsGatherFenceClosedUntilMainLoopDispose()
    {
        var normal = new NormalCoordinatorTransport { ReadOutcome = "Unavailable" }; var coordinator = new RemoteProgressCoordinator(normal);
        using var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        Assert.True(bridge.TryCreateAdmissionAttempt(new RemoteProgressAuthMetadata("alice", Auth, "Alice"), 7, 1, "catalog", out RemoteAdmissionAttempt? attempt));
        Assert.True(bridge.TryBeginAdmission(attempt!, CancellationToken.None));
        RemoteAdmissionCompletion? admission = await DequeueAsync<RemoteAdmissionCompletion>(bridge.TryDequeueAdmission);
        Assert.NotNull(admission); Assert.True(bridge.TryInstallAdmission(admission!, out RemoteProgressConsumer consumer)); admission!.Dispose();
        Assert.True(bridge.TryBeginRefresh(consumer, 0, CancellationToken.None));
        RemoteRefreshCompletion? queued = await DequeueAsync<RemoteRefreshCompletion>(bridge.TryDequeueRefreshCompletion);
        Assert.NotNull(queued); Assert.Equal("Unavailable", queued!.Outcome);
        var progress = new PermitProgressTransport(); var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        Assert.Equal(GatewayGatherPermitBeginResult.RefreshBusy, permits.TryBegin(Placement(consumer), Gather()));
        queued.Dispose();
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(consumer), Gather()));
    }

    [Fact]
    public async Task ReplacementDrainBlocksNewNormalWorkButLeavesSourceEventRefreshAvailable()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        using var permits = new GatewayGatherPermitCoordinator(new PermitProgressTransport(), new ControlSink(), coordinator, new(1, 1), () => 0);

        Assert.True(permits.TryBeginReplacementDrain(consumer, out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain));
        using (drain!)
        {
            Assert.True(drain.IsDrained);
            Assert.Equal("Busy", (await coordinator.ExecuteAsync(new(consumer,
                new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 0 }), default)).Outcome);
            Assert.Equal(0, normal.CommandCalls);
            Assert.False(coordinator.TryReserveRefresh(consumer, out _));
            Assert.Equal(GatewayGatherPermitBeginResult.Rejected, permits.TryBegin(Placement(consumer), Gather()));
            Assert.True(coordinator.TryReserveEventProjectionRefresh(consumer, () => true,
                out RemoteProgressCoordinator.EventProjectionRefreshLease? sourceEvent));
            sourceEvent!.Dispose();
        }

        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(consumer), Gather()));
    }

    [Fact]
    public async Task GenericConsumerRetirementCannotEraseAnOwnedReplacementDrain()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer source = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        using var permits = new GatewayGatherPermitCoordinator(new PermitProgressTransport(), new ControlSink(), coordinator, new(1, 1), () => 0);

        Assert.True(permits.TryBeginReplacementDrain(source, out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain));
        Assert.False(coordinator.RetireConsumer(source));
        Assert.True(drain!.IsDrained);
        Assert.Equal("Busy", (await coordinator.ExecuteAsync(new(source,
            new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 0 }), default)).Outcome);

        drain.Dispose();
        Assert.True(coordinator.RetireConsumer(source));
    }

    [Fact]
    public async Task ReplacementDrainAbortsProjectionAndNewConsumerFinishesReadonlyReplayAndRelease()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport
        {
            Execute = _ => Task.FromResult(Recorded()),
            Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = Recorded() }),
        };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source = Placement(original);
        await ReachCandidate(permits, control, source);
        using GatewayGatherPermitCoordinator.CandidateLease oldClaim = ClaimCandidate(permits, original);
        Assert.True(permits.TryReserveCanonicalRefresh(oldClaim, out RemoteProgressCoordinator.GatherProjectionRefreshLease? oldProjection));

        Assert.True(permits.TryBeginReplacementDrain(original, out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain));
        using (drain!)
        {
            Assert.False(permits.IsCurrent(oldClaim));
            Assert.False(permits.TryClaimCandidate(original, out _));
            RemoteProgressConsumer replacement = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice", Auth, "00000000-0000-0000-0000-000000000016", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
            Assert.True(drain.NotifyReplacementConsumer(replacement));
            permits.Tick(); permits.Tick();
            Assert.Single(progress.ReplayRequests);
            Assert.Equal(replacement, new RemoteProgressConsumer(progress.ReplayRequests[0].UserId,
                progress.ReplayRequests[0].CurrentAuthSessionId, progress.ReplayRequests[0].CurrentSessionEpoch,
                progress.ReplayRequests[0].CurrentConsumerEpoch, progress.ReplayRequests[0].CurrentConsumerClaimId,
                progress.ReplayRequests[0].CurrentGatewayInstanceId, progress.ReplayRequests[0].CurrentRoutingOwnerFencingToken));
            Assert.True(drain.IsDrained);
            Assert.False(permits.TryClaimCandidate(replacement, out _));
        }
        oldProjection!.Dispose();
    }

    [Fact]
    public async Task RetiredCandidateBindsDifferentAuthenticationOnlyAfterStrictlyNewerSessionAdmission()
    {
        const string newAuth="00000000-0000-0000-0000-000000000065";
        var normal=new NormalCoordinatorTransport();
        var coordinator=new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original=(await coordinator.AdmitAsync(Admission(),default)).Consumer!.Value;
        var progress=new PermitProgressTransport { Execute=_=>Task.FromResult(Recorded()) };
        var control=new ControlSink();
        using var permits=new GatewayGatherPermitCoordinator(progress,control,coordinator,new(1,1),()=>0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot source=Placement(original);
        await ReachCandidate(permits,control,source);
        Assert.True(permits.TryBeginReplacementDrain(original,out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain));
        using(drain!)
        {
            Assert.True(drain.IsDrained);
            Assert.True(permits.TryRetireCandidate(drain,out GatewayGatherPermitCoordinator.RetiredCandidateProof? proof));
            Assert.NotNull(proof);
            RemoteProgressConsumer sameEpoch=(await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice",newAuth,"00000000-0000-0000-0000-000000000066","gateway-a",8,1,"catalog"),default)).Consumer!.Value;
            Assert.False(proof!.TryClaim(sameEpoch,out _));

            normal.SessionEpoch=3;
            RemoteProgressConsumer target=(await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice",newAuth,"00000000-0000-0000-0000-000000000067","gateway-a",8,1,"catalog"),default)).Consumer!.Value;
            Assert.True(proof.TryClaim(target,out GatewayGatherPermitCoordinator.CandidateLease? candidate));
            using(candidate!)
            {
                Assert.Equal(original,candidate.OriginalConsumer);
                Assert.Equal(target,candidate.CurrentConsumer);
                Assert.True(candidate.Placement.EqualsTuple(source.CopyCommit()));
                Assert.Equal(Gather().CommandEpoch,candidate.Command.CommandEpoch);
                Assert.Equal(Gather().Sequence,candidate.Command.Sequence);
                Assert.Equal(NormalProgressCommandHash.Compute(Gather()),candidate.CommandInputHash);
                Assert.True(candidate.Abort());
            }

            RemoteProgressConsumer rebound=(await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice",newAuth,"00000000-0000-0000-0000-000000000068","gateway-a",8,1,"catalog"),default)).Consumer!.Value;
            Assert.True(rebound.ConsumerEpoch>target.ConsumerEpoch);
            Assert.True(proof.TryClaim(rebound,out GatewayGatherPermitCoordinator.CandidateLease? reboundCandidate));
            using(reboundCandidate!)
            {
                Assert.Equal(original,reboundCandidate.OriginalConsumer);
                Assert.Equal(rebound,reboundCandidate.CurrentConsumer);
                Assert.True(reboundCandidate.Placement.EqualsTuple(source.CopyCommit()));
                Assert.Equal(NormalProgressCommandHash.Compute(Gather()),reboundCandidate.CommandInputHash);
                Assert.True(reboundCandidate.Complete());
            }
            Assert.False(proof.IsCurrent);
            Assert.Equal(0,permits.ActiveCount);
        }
    }

    [Fact]
    public async Task RetiredSameAuthenticationCandidateRebindDoesNotRestartReadonlyReplay()
    {
        var normal=new NormalCoordinatorTransport();
        var coordinator=new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original=(await coordinator.AdmitAsync(Admission(),default)).Consumer!.Value;
        var progress=new PermitProgressTransport { Execute=_=>Task.FromResult(Recorded()),
            Replay=_=>Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome="Recorded",RecordedResponse=Recorded() }) };
        var control=new ControlSink();
        using var permits=new GatewayGatherPermitCoordinator(progress,control,coordinator,new(1,1),()=>0);
        await ReachCandidate(permits,control,Placement(original));
        Assert.True(permits.TryBeginReplacementDrain(original,out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain));
        using(drain!)
        {
            RemoteProgressConsumer first=(await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice",Auth,"00000000-0000-0000-0000-000000000069","gateway-a",7,1,"catalog"),default)).Consumer!.Value;
            Assert.True(drain.NotifyReplacementConsumer(first));
            permits.Tick(); permits.Tick();
            Assert.True(drain.IsDrained);
            Assert.True(permits.TryRetireCandidate(drain,out GatewayGatherPermitCoordinator.RetiredCandidateProof? proof));
            int replayCalls=progress.ReplayCalls;

            RemoteProgressConsumer rebound=(await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice",Auth,"00000000-0000-0000-0000-00000000006a","gateway-a",7,1,"catalog"),default)).Consumer!.Value;
            Assert.True(drain.NotifyReplacementConsumer(rebound));
            permits.Tick();
            Assert.Equal(replayCalls,progress.ReplayCalls);
            Assert.True(proof!.TryClaim(rebound,out GatewayGatherPermitCoordinator.CandidateLease? candidate));
            using(candidate!) Assert.True(candidate.Complete());
        }
    }

    [Fact]
    public async Task RetiredGatherRefreshUsesOnlyTheLiveReplacementDrainAndThenReleasesIt()
    {
        var normal = new NormalCoordinatorTransport { QueryRevision = 1 };
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()),
            Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = Recorded() }) };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        await ReachCandidate(permits, control, Placement(original));
        Assert.True(permits.TryBeginReplacementDrain(original, out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain));
        RemoteProgressConsumer successor = default;
        using (drain!)
        {
            successor = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
                "alice", Auth, "00000000-0000-0000-0000-000000000070", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
            Assert.True(drain.NotifyReplacementConsumer(successor));
            permits.Tick(); permits.Tick();
            Assert.True(permits.TryRetireCandidate(drain, out GatewayGatherPermitCoordinator.RetiredCandidateProof? proof));
            Assert.True(proof!.TryClaim(successor, out GatewayGatherPermitCoordinator.CandidateLease? candidate));
            using (candidate!)
            {
                Assert.True(permits.TryReserveCanonicalRefresh(candidate, out RemoteProgressCoordinator.GatherProjectionRefreshLease? refresh));
                using (refresh!) Assert.Equal("Ok", await coordinator.RefreshAsync(successor, 1, (_, _) => Task.FromResult(true), refresh, default));
                Assert.Equal(1, normal.ReadCalls); Assert.Equal(1, normal.QueryCalls); Assert.Equal(1, normal.AckCalls);
                Assert.True(candidate.Complete());
            }
            Assert.Equal(0, permits.ActiveCount);
        }
        // The original consumer was retired with the completed candidate.  A fresh command may
        // start only for the live successor after the exact drain has been released.
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(successor), Gather()));
    }

    [Fact]
    public async Task RetiredCandidateCannotReserveOrCompleteAfterItsReplacementDrainExpires()
    {
        var normal = new NormalCoordinatorTransport { QueryRevision = 1 };
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()),
            Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = Recorded() }) };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        await ReachCandidate(permits, control, Placement(original));
        Assert.True(permits.TryBeginReplacementDrain(original, out GatewayGatherPermitCoordinator.ReplacementDrainLease? drain));
        RemoteProgressConsumer successor = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
            "alice", Auth, "00000000-0000-0000-0000-000000000071", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        Assert.True(drain!.NotifyReplacementConsumer(successor));
        permits.Tick(); permits.Tick();
        Assert.True(permits.TryRetireCandidate(drain, out GatewayGatherPermitCoordinator.RetiredCandidateProof? proof));
        Assert.True(proof!.TryClaim(successor, out GatewayGatherPermitCoordinator.CandidateLease? candidate));
        drain.Dispose();

        using (candidate!)
        {
            Assert.False(permits.IsCurrent(candidate));
            Assert.False(permits.TryReserveCanonicalRefresh(candidate, out _));
            Assert.False(candidate.Complete());
        }
        Assert.Equal((0, 0, 0), (normal.ReadCalls, normal.QueryCalls, normal.AckCalls));
    }

    private delegate bool TryDequeue<T>(out T? value) where T : class;
    private static async Task<T?> DequeueAsync<T>(TryDequeue<T> dequeue) where T : class
    {
        for (int i = 0; i < 100; i++)
        {
            if (dequeue(out T? value)) return value;
            await Task.Delay(5);
        }
        return null;
    }

    [Fact]
    public async Task UnavailableRetryKeepsExactBodyAndDoesNotAllowNormalHttpOrRefresh()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(new NormalProgressResponse { Outcome = "Unavailable", CommandEpoch = 3, NextSequence = 9 }) };
        var control = new ControlSink(); long now = 0;
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => now);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather())); permits.Tick();
        permits.OnGrant(Grant(control.Requests[0]), placement.ZonePeer); permits.Tick(); permits.Tick();
        Assert.Equal(1, progress.ExecuteCalls);
        Assert.Equal("Busy", (await coordinator.ExecuteAsync(new(consumer, new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 10, ExpectedProgressRevision = 0 }), default)).Outcome);
        Assert.Equal(0, normal.CommandCalls);
        Assert.False(coordinator.TryReserveRefresh(consumer, out _));
        now = long.MaxValue / 2; permits.Tick();
        Assert.Equal(2, progress.ExecuteCalls);
        Assert.Equal(progress.Bodies[0], progress.Bodies[1]);
    }

    [Fact]
    public async Task NewerConsumerUsesRecordedQueryAndNeverPostsOriginalFrozenBody()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "NotRecorded" }) };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 2), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot oldPlacement = Placement(original);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(oldPlacement, Gather()));
        RemoteProgressConsumer newer = original with { ConsumerEpoch = original.ConsumerEpoch + 1, ConsumerClaimId = "00000000-0000-0000-0000-000000000016" };
        permits.NotifyCurrentAuthority(Placement(newer));
        permits.Tick();
        permits.Tick();
        Assert.Equal(1, progress.ReplayCalls);
        Assert.Equal(0, progress.ExecuteCalls);
        Assert.Single(control.Releases);
    }

    [Fact]
    public async Task CandidateClaimIsOpaqueOneShotAndDefensivelyFrozen()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        NormalProgressResponse recorded = Recorded(); recorded.ChangedDomains = ["Inventory", "Compendium"];
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(recorded) }; var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(consumer);
        await ReachCandidate(permits, control, placement);

        Assert.False(permits.TryClaimCandidate(consumer with { ConsumerEpoch = consumer.ConsumerEpoch + 1 }, out _));
        using GatewayGatherPermitCoordinator.CandidateLease first = ClaimCandidate(permits, consumer);
        Assert.False(permits.TryClaimCandidate(consumer, out _));
        Assert.Equal(NormalProgressCommandHash.Compute(Gather()), first.CommandInputHash);
        NormalProgressCommand exposedCommand = first.Command; exposedCommand.GatherNodeId = "mutated";
        NormalProgressResponse exposedResponse = Assert.IsType<NormalProgressResponse>(first.Response); exposedResponse.ProgressRevision = 999;
        ZoneAdmissionCommitted2Packet exposedPlacement = first.Placement; exposedPlacement.ZoneId = "00000000-0000-0000-0000-000000000099";
        Assert.Equal("node", first.Command.GatherNodeId);
        Assert.Equal(1, first.Response!.ProgressRevision);
        Assert.Equal(placement.ZoneId, first.Placement.ZoneId);
        Assert.Equal(placement.AdmissionAttemptId, first.Placement.AdmissionAttemptId);
        first.Dispose();

        using GatewayGatherPermitCoordinator.CandidateLease reclaimed = ClaimCandidate(permits, consumer);
        Assert.Equal("node", reclaimed.Command.GatherNodeId);
        Assert.Equal(1, reclaimed.Response!.ProgressRevision);
    }

    [Fact]
    public async Task ClaimAbortAndOwnerLossRetainSlotAndOnlyExactCompletionReleasesFence()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer alice = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        RemoteProgressConsumer bob = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("bob", Auth, "00000000-0000-0000-0000-000000000016", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()),
            Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = Recorded() }) };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement = Placement(alice);
        await ReachCandidate(permits, control, placement);
        using GatewayGatherPermitCoordinator.CandidateLease first = ClaimCandidate(permits, alice);
        Assert.Equal(GatewayGatherPermitBeginResult.Rejected, permits.TryBegin(Placement(bob), Gather()));
        first.Dispose();
        using GatewayGatherPermitCoordinator.CandidateLease second = ClaimCandidate(permits, alice);
        RemoteProgressConsumer replacement = (await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest("alice", Auth, "00000000-0000-0000-0000-000000000017", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        permits.NotifyCurrentAuthority(Placement(replacement));
        Assert.False(second.Complete());
        permits.Tick();
        using GatewayGatherPermitCoordinator.CandidateLease current = ClaimCandidate(permits, replacement);
        Assert.True(current.Complete());
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(Placement(bob), Gather()));
    }

    [Fact]
    public async Task OnlyLiveCandidateLeaseCanReserveAndUseCanonicalRefresh()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) }; var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        await ReachCandidate(permits, control, Placement(consumer));
        using GatewayGatherPermitCoordinator.CandidateLease candidate = ClaimCandidate(permits, consumer);
        Assert.False(coordinator.TryReserveRefresh(consumer, out _));
        Assert.Equal("Busy", await coordinator.RefreshAsync(consumer, 0, (_, _) => Task.FromResult(true), default));
        Assert.Equal(0, normal.ReadCalls);
        Assert.True(permits.TryReserveCanonicalRefresh(candidate, out RemoteProgressCoordinator.GatherProjectionRefreshLease? reservation));
        Assert.NotNull(reservation);
        Assert.False(permits.TryReserveCanonicalRefresh(candidate, out _));
        using (reservation!)
        {
            Assert.Equal("Ok", await coordinator.RefreshAsync(consumer, 0, (_, _) => Task.FromResult(true), reservation, default));
            Assert.Equal(1, normal.ReadCalls); Assert.Equal(1, normal.QueryCalls);
            Assert.Equal("Busy", await coordinator.RefreshAsync(consumer, 0, (_, _) => Task.FromResult(true), reservation, default));
            Assert.Equal(1, normal.ReadCalls); Assert.Equal(1, normal.QueryCalls); Assert.Equal(0, normal.AckCalls);
        }
        candidate.Dispose();
        Assert.False(permits.TryReserveCanonicalRefresh(candidate, out _));
    }

    [Fact]
    public async Task GatherProjectionReservationConsumesOnceAcrossConcurrentRefreshCalls()
    {
        var normal = new NormalCoordinatorTransport
        {
            QueryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            QueryGate = new TaskCompletionSource<PlayerQueryResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) }, control, coordinator, new(1, 1), () => 0);
        await ReachCandidate(permits, control, Placement(consumer));
        using GatewayGatherPermitCoordinator.CandidateLease candidate = ClaimCandidate(permits, consumer);
        Assert.True(permits.TryReserveCanonicalRefresh(candidate, out RemoteProgressCoordinator.GatherProjectionRefreshLease? reservation));
        using (reservation!)
        {
            Task<string> first = coordinator.RefreshAsync(consumer, 0, (_, _) => Task.FromResult(true), reservation, default);
            await normal.QueryStarted!.Task;
            Task<string> second = coordinator.RefreshAsync(consumer, 0, (_, _) => Task.FromResult(true), reservation, default);
            normal.QueryGate!.SetResult(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = RefreshSnapshot() });
            Assert.Equal("Ok", await first);
            Assert.Equal("Busy", await second);
            Assert.Equal(1, normal.ReadCalls); Assert.Equal(1, normal.QueryCalls); Assert.Equal(0, normal.AckCalls);
        }
    }

    [Fact]
    public async Task StaleOrForeignLeaseCannotDisturbNewClaimOrItsRefreshReservation()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) }; var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        await ReachCandidate(permits, control, Placement(consumer));
        using GatewayGatherPermitCoordinator.CandidateLease stale = ClaimCandidate(permits, consumer);
        Assert.True(stale.Abort());
        using GatewayGatherPermitCoordinator.CandidateLease current = ClaimCandidate(permits, consumer);
        Assert.True(permits.TryReserveCanonicalRefresh(current, out RemoteProgressCoordinator.GatherProjectionRefreshLease? reservation));
        using var foreign = new GatewayGatherPermitCoordinator(new PermitProgressTransport(), new ControlSink(), coordinator, new(1, 1), () => 0);
        Assert.False(foreign.TryReserveCanonicalRefresh(current, out _));
        Assert.False(stale.Complete());
        using (reservation!) Assert.Equal("Ok", await coordinator.RefreshAsync(consumer, 0, (_, _) => Task.FromResult(true), reservation, default));
        Assert.True(current.Complete());
    }

    [Fact]
    public async Task OwnerLossDuringCanonicalQueryReturnsPendingWithoutApplyOrAck()
    {
        var normal = new NormalCoordinatorTransport
        {
            QueryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            QueryGate = new TaskCompletionSource<PlayerQueryResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()),
            Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = Recorded() }) }; var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        await ReachCandidate(permits, control, Placement(original));
        using GatewayGatherPermitCoordinator.CandidateLease candidate = ClaimCandidate(permits, original);
        Assert.True(permits.TryReserveCanonicalRefresh(candidate, out RemoteProgressCoordinator.GatherProjectionRefreshLease? reservation));
        int applies = 0;
        Task<string> refresh = coordinator.RefreshAsync(original, 1, (_, _) => { applies++; return Task.FromResult(true); }, reservation, default);
        await normal.QueryStarted.Task;
        var replacementRequest = new RemoteProgressAdmissionRequest("alice", Auth, "00000000-0000-0000-0000-000000000017", "gateway-a", 7, 1, "catalog");
        RemoteProgressConsumer replacement = new("alice", Auth, 2, 4, replacementRequest.ConsumerClaimId, "gateway-a", 7);
        permits.NotifyCurrentAuthority(Placement(replacement)); // active-placement ownership is newer before the blocked query returns.
        normal.QueryGate.SetResult(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = new PlayerSnapshot { UserId = "alice", ProgressRevision = 1, CatalogVersion = 1, CatalogFingerprint = "catalog", Status = new(), Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] } });
        Assert.Equal("Busy", await refresh);
        Assert.Equal(0, applies); Assert.Equal(0, normal.AckCalls);
        RemoteProgressConsumer installed = (await coordinator.AdmitAsync(replacementRequest, default)).Consumer!.Value;
        Assert.Equal(replacement, installed); permits.NotifyCurrentAuthority(Placement(installed));
        permits.Tick();
        Assert.True(permits.TryClaimCandidate(installed, out GatewayGatherPermitCoordinator.CandidateLease? pending));
        pending!.Dispose();
    }

    [Fact]
    public async Task NewOwnerDuringReleaseReceiptWaitUsesCurrentMetadataAndKeepsOriginalHistory()
    {
        var normal = new NormalCoordinatorTransport(); var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer original = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        NormalProgressResponse recorded = Recorded();
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(recorded),
            Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = recorded }) };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot originalPlacement = Placement(original);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(originalPlacement, Gather()));
        permits.Tick(); permits.OnGrant(Grant(control.Requests[^1]), originalPlacement.ZonePeer); permits.Tick(); permits.Tick();
        ZoneGatherPermitRelease2Packet release = control.Releases[^1];
        RemoteProgressConsumer current = (await coordinator.AdmitAsync(
            new RemoteProgressAdmissionRequest("alice", Auth, "00000000-0000-0000-0000-000000000017", "gateway-a", 7, 1, "catalog"), default)).Consumer!.Value;
        permits.NotifyCurrentAuthority(Placement(current));
        permits.OnReleaseReceipt(Receipt(release), originalPlacement.ZonePeer);
        permits.Tick();

        NormalProgressRecordedQueryRequest replay = Assert.Single(progress.ReplayRequests);
        Assert.Equal((current.SessionEpoch, current.ConsumerEpoch, current.ConsumerClaimId),
            (replay.CurrentSessionEpoch, replay.CurrentConsumerEpoch, replay.CurrentConsumerClaimId));
        Assert.Equal((original.SessionEpoch, original.ConsumerEpoch, original.ConsumerClaimId),
            (replay.OriginalSessionEpoch, replay.OriginalConsumerEpoch, replay.OriginalConsumerClaimId));
        using GatewayGatherPermitCoordinator.CandidateLease candidate = ClaimCandidate(permits, current);
        Assert.Equal(original, candidate.OriginalConsumer);
        Assert.Equal(current, candidate.CurrentConsumer);
    }

    [Fact]
    public async Task RefreshBusyRetryStillRequiresExactZoneGrantBeforeProgressHttp()
    {
        var coordinator = new RemoteProgressCoordinator(new NormalCoordinatorTransport());
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport { Execute = _ => Task.FromResult(Recorded()) };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        var placement = Placement(consumer);
        Assert.True(coordinator.TryReserveRefresh(consumer, out var refresh));
        Assert.Equal(GatewayGatherPermitBeginResult.RefreshBusy, permits.TryBegin(placement, Gather()));
        permits.Tick();
        Assert.Empty(control.Requests); Assert.Equal(0, progress.ExecuteCalls);
        refresh!.Dispose();
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather()));
        permits.Tick();
        Assert.Equal(0, progress.ExecuteCalls);
        var wrong = Grant(control.Requests.Single()); wrong.Sequence++;
        permits.OnGrant(wrong, placement.ZonePeer); permits.Tick();
        Assert.Equal(0, progress.ExecuteCalls);
        permits.OnGrant(Grant(control.Requests.Single()), placement.ZonePeer); permits.Tick(); permits.Tick();
        Assert.Equal(1, progress.ExecuteCalls);
        permits.OnReleaseReceipt(Receipt(control.Releases.Single()), placement.ZonePeer);
        using var candidate = ClaimCandidate(permits, consumer);
        Assert.True(candidate.Complete());
    }

    [Fact]
    public async Task RefreshDoesNotReclassifyNormalActiveOrUnknownCommandAsRetryable()
    {
        var transport = new NormalCoordinatorTransport { ExecuteGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var progress = new PermitProgressTransport(); var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        Assert.True(coordinator.TryReserveRefresh(consumer, out var refresh));
        Task<NormalProgressResponse> active = coordinator.ExecuteAsync(new(consumer,
            new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 0 }), default);
        Assert.Equal(GatewayGatherPermitBeginResult.Rejected, permits.TryBegin(Placement(consumer), Gather()));
        transport.ExecuteGate.SetResult(new NormalProgressResponse { Outcome = "Unavailable", CommandEpoch = 3, NextSequence = 9 });
        await active;
        Assert.Equal(GatewayGatherPermitBeginResult.Rejected, permits.TryBegin(Placement(consumer), Gather()));
        Assert.Empty(control.Requests); Assert.Equal(0, progress.ExecuteCalls);
        refresh!.Dispose();
    }

    [Fact]
    public async Task RefreshClassificationRejectsStaleConsumerAtomically()
    {
        var coordinator = new RemoteProgressCoordinator(new NormalCoordinatorTransport());
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.True(coordinator.TryReserveRefresh(consumer, out var refresh));
        var stale = consumer with { ConsumerEpoch = consumer.ConsumerEpoch + 1 };
        Assert.False(coordinator.TryAcquireGatherFence(new(stale, 3, 9, "hash"), out _, out bool retry));
        Assert.False(retry);
        Assert.False(coordinator.TryAcquireGatherFence(new(consumer, 3, 9, "hash"), out _, out retry));
        Assert.True(retry);
        refresh!.Dispose();
    }

    private static PlayerSnapshot RefreshSnapshot() => new() { UserId = "alice", ProgressRevision = 0, CatalogVersion = 1, CatalogFingerprint = "catalog", Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] };

    [Theory]
    [InlineData("Ok", true)]
    [InlineData("Unavailable", false)]
    public async Task DisconnectDrainRetriesAfterKnownInflightCompletionButKeepsUnknownFenced(string outcome, bool canDrain)
    {
        var transport = new NormalCoordinatorTransport { ExecuteGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        using var permits = new GatewayGatherPermitCoordinator(new PermitProgressTransport(), new ControlSink(), coordinator, new(1, 1), () => 0);
        Task<NormalProgressResponse> executing = coordinator.ExecuteAsync(new(consumer,
            new NormalProgressCommand { Operation="UseItem", CommandEpoch=3, Sequence=9, ExpectedProgressRevision=0 }), default);
        Assert.False(permits.TryBeginReplacementDrain(consumer, out _));
        transport.ExecuteGate.SetResult(new NormalProgressResponse { Outcome=outcome, Recorded=canDrain, CommandEpoch=3, NextSequence=10,
            Player=canDrain ? RefreshSnapshot() : null, ChangedDomains=canDrain ? ["Inventory"] : [] });
        await executing;
        Assert.Equal(canDrain, permits.TryBeginReplacementDrain(consumer, out var drain));
        if (drain is not null) { Assert.True(drain.IsDrained); drain.Dispose(); }
        Assert.Equal(canDrain, coordinator.RetireConsumer(consumer));
    }

    private static RemoteProgressAdmissionRequest Admission() => new("alice", Auth, Claim, "gateway-a", 7, 1, "catalog");
    private static GatewayGatherPermitCoordinator.CandidateLease ClaimCandidate(GatewayGatherPermitCoordinator permits, RemoteProgressConsumer consumer)
    {
        Assert.True(permits.TryClaimCandidate(consumer, out GatewayGatherPermitCoordinator.CandidateLease? candidate));
        return Assert.IsType<GatewayGatherPermitCoordinator.CandidateLease>(candidate);
    }
    private static async Task ReachCandidate(GatewayGatherPermitCoordinator permits, ControlSink control, GatewayZoneEventRuntime.ActiveAdmissionSnapshot placement)
    {
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather())); permits.Tick();
        permits.OnGrant(Grant(control.Requests[^1]), placement.ZonePeer); permits.Tick(); permits.Tick();
        permits.OnReleaseReceipt(Receipt(control.Releases[^1]), placement.ZonePeer);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task DisconnectedRetiredCandidateReleasesOnlyExactTerminalAndOriginalConsumer()
    {
        var normal = new NormalCoordinatorTransport();
        var coordinator = new RemoteProgressCoordinator(normal);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(new PermitProgressTransport
            { Execute = _ => Task.FromResult(Recorded()) }, control, coordinator, new(1, 1), () => 0);
        await ReachCandidate(permits, control, Placement(consumer));
        Assert.True(permits.TryBeginReplacementDrain(consumer, out var drain));
        Assert.True(permits.TryRetireCandidate(drain!, out var proof));
        Assert.False(coordinator.RetireConsumer(consumer));
        Assert.False(permits.TryCompleteDisconnectedCandidate(drain!, null));
        Assert.Equal(1, permits.ActiveCount);
        Assert.True(proof!.TryClaim(consumer, out var projection));
        Assert.False(permits.TryCompleteDisconnectedCandidate(drain!, proof));
        Assert.True(projection!.Abort());
        projection.Dispose();
        Assert.True(permits.TryCompleteDisconnectedCandidate(drain!, proof));
        Assert.Equal(0, permits.ActiveCount);
        Assert.False(proof!.IsCurrent);
        Assert.False(coordinator.HasGatherFence(consumer));
        Assert.False(coordinator.RetireConsumer(consumer)); // The replacement drain still fences Register/retire.
        drain!.Dispose();
        Assert.True(coordinator.RetireConsumer(consumer));
        Assert.False(coordinator.RetireConsumer(consumer));
    }

    [Fact]
    public async Task DisconnectedTerminalRejectsForeignProofEvenWithSameUserAndConsumerScalars()
    {
        var firstNormal=new RemoteProgressCoordinator(new NormalCoordinatorTransport());
        var secondNormal=new RemoteProgressCoordinator(new NormalCoordinatorTransport());
        var firstConsumer=(await firstNormal.AdmitAsync(Admission(),default)).Consumer!.Value;
        var secondConsumer=(await secondNormal.AdmitAsync(Admission(),default)).Consumer!.Value;
        Assert.Equal(firstConsumer,secondConsumer);
        var firstControl=new ControlSink(); var secondControl=new ControlSink();
        using var first=new GatewayGatherPermitCoordinator(new PermitProgressTransport{Execute=_=>Task.FromResult(Recorded())},firstControl,firstNormal,new(1,1),()=>0);
        using var second=new GatewayGatherPermitCoordinator(new PermitProgressTransport{Execute=_=>Task.FromResult(Recorded())},secondControl,secondNormal,new(1,1),()=>0);
        await ReachCandidate(first,firstControl,Placement(firstConsumer));
        await ReachCandidate(second,secondControl,Placement(secondConsumer));
        Assert.True(first.TryBeginReplacementDrain(firstConsumer,out var firstDrain));
        Assert.True(second.TryBeginReplacementDrain(secondConsumer,out var secondDrain));
        Assert.True(first.TryRetireCandidate(firstDrain!,out var firstProof));
        Assert.True(second.TryRetireCandidate(secondDrain!,out var secondProof));
        Assert.False(first.TryCompleteDisconnectedCandidate(firstDrain!,secondProof));
        Assert.False(first.TryCompleteDisconnectedCandidate(secondDrain!,firstProof));
        Assert.Equal(1,first.ActiveCount);
        Assert.True(firstProof!.IsCurrent);
        Assert.True(first.TryCompleteDisconnectedCandidate(firstDrain!,firstProof));
        firstDrain!.Dispose(); Assert.True(firstNormal.RetireConsumer(firstConsumer));
        Assert.Equal(1,second.ActiveCount); Assert.True(secondProof!.IsCurrent);
        Assert.True(second.TryCompleteDisconnectedCandidate(secondDrain!,secondProof));
        secondDrain!.Dispose(); Assert.True(secondNormal.RetireConsumer(secondConsumer));
    }

    [Fact]
    public async Task DisconnectedGatherCannotCompleteBeforeHttpAndPermitReleaseReceipt()
    {
        var coordinator = new RemoteProgressCoordinator(new NormalCoordinatorTransport());
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var result = new TaskCompletionSource<NormalProgressResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new PermitProgressTransport { Execute = _ => result.Task };
        var control = new ControlSink();
        using var permits = new GatewayGatherPermitCoordinator(progress, control, coordinator, new(1, 1), () => 0);
        var placement = Placement(consumer);
        Assert.Equal(GatewayGatherPermitBeginResult.Started, permits.TryBegin(placement, Gather()));
        Assert.True(permits.TryBeginReplacementDrain(consumer, out var drain));
        Assert.False(drain!.IsDrained);
        permits.Tick();
        permits.OnGrant(Grant(control.Requests[0]), placement.ZonePeer);
        Assert.False(permits.TryRetireCandidate(drain, out _));
        Assert.False(permits.TryCompleteDisconnectedCandidate(drain, null));
        result.SetResult(Recorded());
        permits.Tick(); permits.Tick();
        Assert.False(drain.IsDrained);
        permits.OnReleaseReceipt(Receipt(control.Releases[0]), placement.ZonePeer);
        Assert.True(drain.IsDrained);
        Assert.True(permits.TryRetireCandidate(drain, out var proof));
        Assert.True(permits.TryCompleteDisconnectedCandidate(drain, proof));
        drain.Dispose();
        Assert.True(coordinator.RetireConsumer(consumer));
        Assert.Equal(1, progress.ExecuteCalls);
    }
    private static NormalProgressCommand Gather() => new() { Operation = "Gather", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 0, GatherNodeId = "node" };
    private static GatewayZoneEventRuntime.ActiveAdmissionSnapshot Placement(RemoteProgressConsumer c, string zoneId = "00000000-0000-0000-0000-000000000014") => new("session", c.UserId, c.AuthSessionId, c.SessionEpoch, c.ConsumerEpoch, c.ConsumerClaimId, c.GatewayInstanceId, c.RoutingOwnerFencingToken, "00000000-0000-0000-0000-000000000013", zoneId, "zone", 1, "00000000-0000-0000-0000-000000000015", "Initial", string.Empty, new object());
    private static NormalProgressResponse Recorded() => new() { Outcome = "Ok", Recorded = true, CommandEpoch = 3, NextSequence = 10, ProgressRevision = 1, ChangedDomains = ["Inventory"] };
    private static ZoneGatherPermitGrant2Packet Grant(ZoneGatherPermitRequest2Packet p) => new() { SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };
    private static ZoneGatherPermitReleaseReceipt2Packet Receipt(ZoneGatherPermitRelease2Packet p) => new() { SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };

    private sealed class ControlSink : IGatewayGatherPermitControlSink
    {
        internal List<ZoneGatherPermitRequest2Packet> Requests { get; } = []; internal List<ZoneGatherPermitRelease2Packet> Releases { get; } = [];
        internal List<string> SuccessfulRequestUsers { get; } = [];
        internal bool RequestResult = true, ReleaseResult = true; internal int RequestSuccessBudget = int.MaxValue;
        public bool TrySendRequest(ZoneGatherPermitRequest2Packet packet, GatewayZoneEventRuntime.ActiveAdmissionSnapshot _) { Requests.Add(packet); if (!RequestResult || RequestSuccessBudget <= 0) return false; RequestSuccessBudget--; SuccessfulRequestUsers.Add(packet.UserId); return true; }
        public bool TrySendRelease(ZoneGatherPermitRelease2Packet packet, GatewayZoneEventRuntime.ActiveAdmissionSnapshot _) { Releases.Add(packet); return ReleaseResult; }
    }
    private sealed class PermitProgressTransport : IGatewayGatherPermitProgressTransport
    {
        internal int ExecuteCalls, ReplayCalls; internal List<string> Bodies { get; } = []; internal List<NormalProgressRecordedQueryRequest> ReplayRequests { get; } = []; internal Func<FrozenNormalProgressRequest, Task<NormalProgressResponse>> Execute = _ => Task.FromResult(new NormalProgressResponse { Outcome = "Unavailable", CommandEpoch = 3, NextSequence = 9 }); internal Func<NormalProgressRecordedQueryRequest, Task<NormalProgressRecordedQueryResponse>> Replay = _ => Task.FromResult(new NormalProgressRecordedQueryResponse { Outcome = "Unavailable" });
        public bool TryPrepareFrozen(NormalProgressCommandEnvelope request, out FrozenNormalProgressRequest? frozen) { byte[] body = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(request)); frozen = new FrozenNormalProgressRequest(NormalProgressClient.CopyEnvelope(request), body, NormalProgressCommandHash.Compute(request.Command)); return true; }
        public Task<NormalProgressResponse> ExecuteFrozenAsync(FrozenNormalProgressRequest frozen, CancellationToken _) { ExecuteCalls++; Bodies.Add(Convert.ToBase64String(frozen.CopyBodyForTests())); return Execute(frozen); }
        public Task<NormalProgressRecordedQueryResponse> ReplayRecordedAsync(NormalProgressRecordedQueryRequest request, CancellationToken _) { ReplayCalls++; ReplayRequests.Add(request); return Replay(request); }
    }
    private sealed class NormalCoordinatorTransport : IRemoteProgressTransport
    {
        internal int CommandCalls, ReadCalls, QueryCalls, AckCalls;
        internal string ReadOutcome = "Ok";
        internal long NextConsumerEpoch = 3;
        internal long QueryRevision;
        internal long SessionEpoch = 2;
        internal TaskCompletionSource? QueryStarted;
        internal TaskCompletionSource<PlayerQueryResponse>? QueryGate;
        internal TaskCompletionSource<NormalProgressResponse>? ExecuteGate;
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken _) => Task.FromResult(new NormalSessionResponse { Outcome="Ok", SessionEpoch=SessionEpoch, ConsumerEpoch=NextConsumerEpoch++, CommandEpoch=3, NextSequence=9, CatalogVersion=1, CatalogFingerprint="catalog", Player=Snapshot(request.UserId) });
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest _, CancellationToken __) { QueryCalls++; QueryStarted?.TrySetResult(); return QueryGate?.Task ?? Task.FromResult(new PlayerQueryResponse { Outcome="Ok", CatalogVersion=1, CatalogFingerprint="catalog", Player=Snapshot(revision: QueryRevision) }); }
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken _) { CommandCalls++; return ExecuteGate?.Task ?? Task.FromResult(new NormalProgressResponse { Outcome="Unavailable", CommandEpoch=request.Command.CommandEpoch, NextSequence=request.Command.Sequence }); }
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest _, CancellationToken __) { ReadCalls++; return Task.FromResult(new ProgressInvalidationResponse { Outcome=ReadOutcome }); }
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest _, CancellationToken __) { AckCalls++; return Task.FromResult(new ProgressInvalidationResponse { Outcome="Ok" }); }
        private static PlayerSnapshot Snapshot(string user = "alice", long revision = 0) => new() { UserId=user, ProgressRevision=revision, CatalogVersion=1, CatalogFingerprint="catalog", Status=new() { Level=1 }, Inventory=[], Equipment=[], DiscoveredItems=[], Quests=[], LearnedSkillIds=[], SkillLoadout=[], EnemyKills=[] };
    }
}
