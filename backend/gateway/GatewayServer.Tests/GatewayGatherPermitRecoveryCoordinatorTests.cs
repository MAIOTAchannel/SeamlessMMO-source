using System.Text.Json;
using Seamless.Progression;
using Xunit;

namespace GatewayServer.Tests;

public sealed class GatewayGatherPermitRecoveryCoordinatorTests
{
    [Fact]
    public void ProjectionLeaseCompletesAbortsAndRejectsStaleOrRepeatedUse()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(Offer(), zone));
        DriveToProjection(coordinator, transport, zone, session, consumer);

        Assert.True(coordinator.TryClaimProjection(out GatewayGatherPermitRecoveryCoordinator.ProjectionLease? first));
        Assert.True(first!.IsCurrent);
        Assert.True(first.Abort());
        Assert.False(first.Abort());
        (GatewaySession newerSession, RemoteProgressConsumer newer, _) = Target(4);
        newerSession.RemoteRecoveryPlacementHint = hint;
        Assert.True(coordinator.TryClaimProjection(out GatewayGatherPermitRecoveryCoordinator.ProjectionLease? stale));
        Assert.True(coordinator.TryRegisterTarget(newerSession, newer, hint));
        Assert.False(stale!.IsCurrent);
        Assert.False(stale.Complete());
        Assert.False(stale.Abort());
        coordinator.Tick((s, c) => ReferenceEquals(s, newerSession) && c == newer, (_, _) => true);
        Assert.True(coordinator.TryClaimProjection(out GatewayGatherPermitRecoveryCoordinator.ProjectionLease? current));
        Assert.Same(newerSession,current!.Session);
        Assert.True(current.Complete());
        Assert.False(current.Complete());
        Assert.False(coordinator.TryClaimProjection(out _));
    }

    [Fact]
    public void ExactOfferDuplicatesDoNotResetClaimQueryOrRetryCadence()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        ZoneGatherPermitRecoveryOffer2 offer = Offer();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(offer, zone));
        transport.CompleteLease(true);
        coordinator.Tick((s,c) => ReferenceEquals(s,session)&&c==consumer, (z,o) => ReferenceEquals(z,zone));
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        claim!.Complete(true);
        Assert.Single(transport.Queries);

        for (int i=0;i<20;i++) Assert.True(coordinator.TryAcceptOffer(Copy(offer), zone));
        Assert.Single(transport.Queries);
        transport.CompleteQuery(Recorded(offer));
        coordinator.Tick((s,c) => true, (z,o) => true);
        Assert.Equal(2,transport.Leases.Count);
        transport.CompleteLease(true);
        coordinator.Tick((s,c) => true, (z,o) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? release));
        Assert.True(release!.IsRelease);
        release.Complete(false);
        transport.Now = transport.Now.AddTicks(999_990);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));
        for (int i=0;i<20;i++) Assert.True(coordinator.TryAcceptOffer(Copy(offer), zone));
        transport.Now = transport.Now.AddTicks(10);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out _));
    }

    [Fact]
    public void ReplacedTargetAndProofFenceEveryAwaitedCompletion()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession firstSession, RemoteProgressConsumer first, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        ZoneGatherPermitRecoveryOffer2 firstOffer = Offer();
        Assert.True(coordinator.TryRegisterTarget(firstSession, first, hint));
        Assert.True(coordinator.TryAcceptOffer(firstOffer, zone));

        (GatewaySession secondSession, RemoteProgressConsumer second, _) = Target(4);
        Assert.True(coordinator.TryRegisterTarget(secondSession, second, hint));
        transport.CompleteLease(true, 0);
        coordinator.Tick((s,c) => true, (z,o) => true);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));
        transport.CompleteLease(true, 1);
        coordinator.Tick((s,c) => true, (z,o) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        Assert.Equal(second.ConsumerEpoch, Assert.IsType<ZoneGatherPermitRecoveryClaim2>(claim!.Packet).CurrentConsumerEpoch);
        claim.Complete(true);

        ZoneGatherPermitRecoveryOffer2 refreshedProof = Copy(firstOffer);
        refreshedProof.LeaseRequestId = "00000000000000000000000000000091";
        refreshedProof.LeaseExpiresUnixMilliseconds++;
        Assert.True(coordinator.TryAcceptOffer(refreshedProof, zone));
        transport.CompleteQuery(Recorded(firstOffer), 0);
        coordinator.Tick((s,c) => true, (z,o) => true);
        Assert.Single(transport.Queries);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _), "the refreshed proof must validate before its Claim can be sent");
        transport.CompleteLease(true, 2);
        coordinator.Tick((s,c) => true, (z,o) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? freshClaim));
        freshClaim!.Complete(true);
        Assert.Single(transport.Queries);
    }

    [Fact]
    public void RefreshedProofKeepsTheDefinitiveReadAndRequiresAFreshClaimBeforeRelease()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        ZoneGatherPermitRecoveryOffer2 original = Offer();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(original, zone));
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? originalClaim));
        originalClaim!.Complete(true);
        transport.CompleteQuery(Recorded(original));
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.Single(transport.Queries);

        ZoneGatherPermitRecoveryOffer2 refreshed = Copy(original);
        refreshed.LeaseRequestId = "00000000000000000000000000000093";
        refreshed.LeaseExpiresUnixMilliseconds++;
        Assert.True(coordinator.TryAcceptOffer(refreshed, zone));
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? refreshedClaim));
        Assert.False(refreshedClaim!.IsRelease);
        Assert.Equal(refreshed.LeaseRequestId, Assert.IsType<ZoneGatherPermitRecoveryClaim2>(refreshedClaim.Packet).LeaseRequestId);
        refreshedClaim.Complete(true);
        Assert.Single(transport.Queries);

        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? release));
        Assert.True(release!.IsRelease);
        Assert.Equal(refreshed.PermitId, Assert.IsType<ZoneGatherPermitRelease2Packet>(release.Packet).PermitId);
        Assert.Single(transport.Queries);
    }

    [Fact]
    public void RejectedRefreshedProofCannotBeOvertakenByThePendingDefinitiveQuery()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        ZoneGatherPermitRecoveryOffer2 original = Offer();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(original, zone));
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? originalClaim));
        originalClaim!.Complete(true);

        ZoneGatherPermitRecoveryOffer2 refreshed = Copy(original);
        refreshed.LeaseRequestId = "00000000000000000000000000000094";
        refreshed.LeaseExpiresUnixMilliseconds++;
        Assert.True(coordinator.TryAcceptOffer(refreshed, zone));
        transport.CompleteLease(false);
        transport.CompleteQuery(Recorded(original));
        coordinator.Tick((_, _) => true, (_, _) => true);

        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));
        Assert.Single(transport.Queries);
        transport.Now = transport.Now.AddMilliseconds(99);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.Equal(2, transport.Leases.Count);
        transport.Now = transport.Now.AddMilliseconds(1);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.Equal(3, transport.Leases.Count);
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? freshClaim));
        Assert.False(freshClaim!.IsRelease);
    }

    [Fact]
    public void PendingRefreshedProofCannotBeOvertakenByAnUncertainQueryResult()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        ZoneGatherPermitRecoveryOffer2 original = Offer();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(original, zone));
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? originalClaim));
        originalClaim!.Complete(true);

        ZoneGatherPermitRecoveryOffer2 refreshed = Copy(original);
        refreshed.LeaseRequestId = "00000000000000000000000000000095";
        refreshed.LeaseExpiresUnixMilliseconds++;
        Assert.True(coordinator.TryAcceptOffer(refreshed, zone));
        transport.CompleteQuery(new NormalProgressRecordedQueryResponse { Outcome = "Unavailable" });
        coordinator.Tick((_, _) => true, (_, _) => true);

        transport.Now = transport.Now.AddMinutes(1);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _), "an uncertain old-proof query cannot bypass pending refreshed-proof validation");
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? refreshedClaim));
        Assert.Equal(refreshed.LeaseRequestId, Assert.IsType<ZoneGatherPermitRecoveryClaim2>(refreshedClaim!.Packet).LeaseRequestId);
    }

    [Fact]
    public void SharedCapacityChargesEachTargetOfferPairOnlyOncePerZoneAndGlobally()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2));
        ZoneConnection zone0=Zone(0);
        (GatewaySession firstSession,RemoteProgressConsumer first,RecoveryPlacementHint firstHint)=Target(3,0,0);
        Assert.True(coordinator.TryRegisterTarget(firstSession,first,firstHint));
        Assert.True(coordinator.TryAcceptOffer(Offer(0,0),zone0));
        Assert.True(coordinator.TryRegisterTarget(firstSession,first,firstHint));
        Assert.True(coordinator.TryAcceptOffer(Copy(Offer(0,0)),zone0));

        (GatewaySession secondSession,RemoteProgressConsumer second,RecoveryPlacementHint secondHint)=Target(3,1,0);
        Assert.True(coordinator.TryRegisterTarget(secondSession,second,secondHint));
        Assert.True(coordinator.TryAcceptOffer(Offer(1,0),zone0));
        (GatewaySession sameZoneOverflow,RemoteProgressConsumer sameZoneConsumer,RecoveryPlacementHint sameZoneHint)=Target(3,2,0);
        Assert.False(coordinator.TryRegisterTarget(sameZoneOverflow,sameZoneConsumer,sameZoneHint));

        ZoneConnection zone1=Zone(1);
        for(int index=2;index<4;index++)
        {
            (GatewaySession session,RemoteProgressConsumer consumer,RecoveryPlacementHint hint)=Target(3,index,1);
            Assert.True(coordinator.TryAcceptOffer(Offer(index,1),zone1));
            Assert.True(coordinator.TryRegisterTarget(session,consumer,hint));
            Assert.True(coordinator.TryAcceptOffer(Copy(Offer(index,1)),zone1));
        }
        Assert.Equal(4,coordinator.Count);
        (GatewaySession overflowSession,RemoteProgressConsumer overflow,RecoveryPlacementHint overflowHint)=Target(3,4,2);
        Assert.False(coordinator.TryRegisterTarget(overflowSession,overflow,overflowHint));

        var offerFirst=new GatewayGatherPermitRecoveryCoordinator(transport,new(2,2));
        ZoneConnection offerZone=Zone(0);
        Assert.True(offerFirst.TryAcceptOffer(Offer(0,0),offerZone));
        Assert.True(offerFirst.TryAcceptOffer(Offer(1,0),offerZone));
        Assert.False(offerFirst.TryAcceptOffer(Offer(2,0),offerZone));
        Assert.Equal(2,offerFirst.Count);
    }

    [Fact]
    public void SourceAndTargetMustShareTheExactAuthenticationSessionInEitherArrivalOrder()
    {
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneGatherPermitRecoveryOffer2 wrongAuth = Offer();
        wrongAuth.AuthSessionId = "00000000-0000-0000-0000-000000000099";

        var targetFirst = new GatewayGatherPermitRecoveryCoordinator(new FakeTransport(), new(2, 2));
        Assert.True(targetFirst.TryRegisterTarget(session, consumer, hint));
        Assert.False(targetFirst.TryAcceptOffer(wrongAuth, Zone()));

        var offerFirst = new GatewayGatherPermitRecoveryCoordinator(new FakeTransport(), new(2, 2));
        Assert.True(offerFirst.TryAcceptOffer(wrongAuth, Zone()));
        Assert.False(offerFirst.TryRegisterTarget(session, consumer, hint));

        ZoneGatherPermitRecoveryOffer2 wrongEpoch = Offer();
        wrongEpoch.SessionEpoch++;
        var epoch = new GatewayGatherPermitRecoveryCoordinator(new FakeTransport(), new(2, 2));
        Assert.True(epoch.TryRegisterTarget(session, consumer, hint));
        Assert.False(epoch.TryAcceptOffer(wrongEpoch, Zone()));

        (GatewaySession staleSession, RemoteProgressConsumer staleConsumer, RecoveryPlacementHint staleHint) = Target(1);
        var staleTargetFirst = new GatewayGatherPermitRecoveryCoordinator(new FakeTransport(), new(2, 2));
        Assert.True(staleTargetFirst.TryRegisterTarget(staleSession, staleConsumer, staleHint));
        Assert.False(staleTargetFirst.TryAcceptOffer(Offer(), Zone()));
        var staleOfferFirst = new GatewayGatherPermitRecoveryCoordinator(new FakeTransport(), new(2, 2));
        Assert.True(staleOfferFirst.TryAcceptOffer(Offer(), Zone()));
        Assert.False(staleOfferFirst.TryRegisterTarget(staleSession, staleConsumer, staleHint));
    }

    [Fact]
    public void DueControlsKeepAPersistentRoundRobinStartWhenOnlyOneSendIsAttemptedPerTick()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 1), () => transport.Now);
        ZoneConnection zone = Zone(0);
        for (int index = 0; index < 2; index++)
        {
            (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3, index, 0);
            Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
            Assert.True(coordinator.TryAcceptOffer(Offer(index, 0), zone));
        }
        transport.CompleteLease(true, 0);
        transport.CompleteLease(true, 1);
        coordinator.Tick((_, _) => true, (_, _) => true);

        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? first));
        string firstPermit = Assert.IsType<ZoneGatherPermitRecoveryClaim2>(first!.Packet).PermitId;
        first.Complete(false);
        transport.Now = transport.Now.AddMilliseconds(100);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? second));
        string secondPermit = Assert.IsType<ZoneGatherPermitRecoveryClaim2>(second!.Packet).PermitId;
        Assert.NotEqual(firstPermit, secondPermit);
        second.Complete(false);

        transport.Now = transport.Now.AddMilliseconds(100);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? third));
        Assert.Equal(firstPermit, Assert.IsType<ZoneGatherPermitRecoveryClaim2>(third!.Packet).PermitId);
    }

    [Fact]
    public void QueuedReleaseReplaysClaimBeforeAcceptingAnExactReceiptFromTheReboundZone()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2,2), () => transport.Now);
        (GatewaySession session,RemoteProgressConsumer consumer,RecoveryPlacementHint hint)=Target(3);
        ZoneGatherPermitRecoveryOffer2 offer=Offer();
        ZoneConnection oldZone=ZoneForOffer(offer,1);
        ZoneConnection newZone=ZoneForOffer(offer,2);
        Assert.True(coordinator.TryRegisterTarget(session,consumer,hint));
        Assert.True(coordinator.TryAcceptOffer(offer,oldZone));
        coordinator.NotifyAuthority(newZone);
        transport.CompleteLease(true);
        coordinator.Tick((s,c)=>true,(z,o)=>true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now,out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        Assert.Same(oldZone,claim!.Authority);
        claim.Complete(true);
        transport.CompleteQuery(Recorded(offer));
        coordinator.Tick((s,c)=>true,(z,o)=>true);
        transport.CompleteLease(true);
        coordinator.Tick((s,c)=>true,(z,o)=>true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now,out GatewayGatherPermitRecoveryCoordinator.ControlLease? firstRelease));
        Assert.True(firstRelease!.IsRelease); Assert.Same(oldZone,firstRelease.Authority);
        firstRelease.Complete(true);

        ZoneConnection wrong=ZoneForOffer(offer,3); wrong=new ZoneConnection{ZoneId=wrong.ZoneId,ZoneManagerId=ZoneGuid(1),ZoneGeneration=wrong.ZoneGeneration,ZoneName=wrong.ZoneName,Peer=wrong.Peer,ConnectionAttempt=wrong.ConnectionAttempt,RegistrationReference=wrong.RegistrationReference,HostGeneration=wrong.HostGeneration,RegistrationIsCurrent=1};
        coordinator.NotifyAuthority(wrong);
        coordinator.NotifyAuthority(newZone);
        ZoneGatherPermitRecoveryOffer2 refreshed=Copy(offer);
        refreshed.LeaseRequestId="00000000000000000000000000000092";
        refreshed.LeaseExpiresUnixMilliseconds++;
        Assert.True(coordinator.TryAcceptOffer(refreshed,newZone));
        transport.CompleteLease(true);
        coordinator.Tick((s,c)=>true,(z,o)=>true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now,out GatewayGatherPermitRecoveryCoordinator.ControlLease? rebound));
        Assert.False(rebound!.IsRelease); Assert.Same(newZone,rebound.Authority);
        Assert.IsType<ZoneGatherPermitRecoveryClaim2>(rebound.Packet);
        rebound.Complete(true);
        Assert.Single(transport.Queries);
        ZoneGatherPermitRelease2Packet packet=Assert.IsType<ZoneGatherPermitRelease2Packet>(firstRelease.Packet);
        ZoneGatherPermitReleaseReceipt2Packet receipt=JsonSerializer.Deserialize<ZoneGatherPermitReleaseReceipt2Packet>(JsonSerializer.Serialize(packet))!;
        Assert.False(coordinator.TryAcceptReleaseReceipt(receipt,oldZone));
        Assert.True(coordinator.TryAcceptReleaseReceipt(receipt,newZone));
    }

    [Fact]
    public void RejectedReleaseLeaseCannotUseThePreviouslyValidatedProofAndRetriesBeforeRelease()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        ZoneGatherPermitRecoveryOffer2 offer = Offer();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(offer, zone));

        transport.CompleteLease(true);
        coordinator.Tick((s, c) => ReferenceEquals(s, session) && c == consumer, (z, o) => ReferenceEquals(z, zone));
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        claim!.Complete(true);
        transport.CompleteQuery(Recorded(offer));
        coordinator.Tick((_, _) => true, (_, _) => true);

        transport.CompleteLease(false);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _), "a failed fresh proof cannot fall back to the proof which authorized the Claim");
        transport.Now = transport.Now.AddMilliseconds(100);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.Equal(3, transport.Leases.Count);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));

        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? release));
        Assert.True(release!.IsRelease);
        Assert.IsType<ZoneGatherPermitRelease2Packet>(release.Packet);
    }

    [Theory]
    [InlineData("SessionExpired")]
    [InlineData("ConsumerSuperseded")]
    [InlineData("InvalidPlacement")]
    [InlineData("IdempotencyConflict")]
    [InlineData("InvalidInput")]
    [InlineData("InvalidResponse")]
    public void DefinitiveRecoveryRejectionsEnterRecoveryRequiredWithoutFurtherControlOrQuery(string outcome)
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(Offer(), zone));
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        claim!.Complete(true);
        transport.CompleteQuery(new NormalProgressRecordedQueryResponse { Outcome = outcome });
        coordinator.Tick((_, _) => true, (_, _) => true);

        Assert.False(coordinator.IsCurrentTarget(session, consumer));
        transport.Now = transport.Now.AddMinutes(1);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));
        Assert.Single(transport.Queries);
        Assert.Single(transport.Leases);
    }

    [Theory]
    [InlineData("Busy")]
    [InlineData("Unavailable")]
    public void UncertainRecoveryQueryOutcomesRetryTheExactClaim(string outcome)
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        ZoneConnection zone = Zone();
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(Offer(), zone));
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        claim!.Complete(true);
        transport.CompleteQuery(new NormalProgressRecordedQueryResponse { Outcome = outcome });
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));

        transport.Now = transport.Now.AddMilliseconds(200);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? retry));
        Assert.Equal(Assert.IsType<ZoneGatherPermitRecoveryClaim2>(claim.Packet).PermitId,
            Assert.IsType<ZoneGatherPermitRecoveryClaim2>(retry!.Packet).PermitId);
    }

    [Fact]
    public void CorruptRecordedResultIsDefinitiveRecoveryRequired()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(Offer(), Zone()));
        transport.CompleteLease(true);
        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        claim!.Complete(true);
        transport.CompleteQuery(new NormalProgressRecordedQueryResponse
        {
            Outcome = "Recorded",
            RecordedResponse = new NormalProgressResponse { Outcome = "Ok", Recorded = false },
        });
        coordinator.Tick((_, _) => true, (_, _) => true);
        transport.Now = transport.Now.AddMinutes(1);
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));
        Assert.False(coordinator.IsCurrentTarget(session, consumer));
    }

    [Fact]
    public void CurrentTargetPredicateFencesLeaseQueryAndReleaseTransitions()
    {
        static (GatewayGatherPermitRecoveryCoordinator Coordinator, FakeTransport Transport, GatewaySession Session,
            RemoteProgressConsumer Consumer, ZoneConnection Zone) NewFixture()
        {
            var transport = new FakeTransport();
            var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
            (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
            ZoneConnection zone = Zone();
            Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
            Assert.True(coordinator.TryAcceptOffer(Offer(), zone));
            return (coordinator, transport, session, consumer, zone);
        }

        var beforeClaim = NewFixture();
        beforeClaim.Transport.CompleteLease(true);
        beforeClaim.Coordinator.Tick((_, _) => false, (_, _) => true);
        Assert.False(beforeClaim.Coordinator.TryClaimDueControl(beforeClaim.Transport.Now, out _));

        var duringQuery = NewFixture();
        duringQuery.Transport.CompleteLease(true);
        duringQuery.Coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(duringQuery.Coordinator.TryClaimDueControl(duringQuery.Transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? queryClaim));
        queryClaim!.Complete(true);
        duringQuery.Transport.CompleteQuery(Recorded(Offer()));
        duringQuery.Coordinator.Tick((_, _) => false, (_, _) => true);
        duringQuery.Transport.Now = duringQuery.Transport.Now.AddMinutes(1);
        Assert.False(duringQuery.Coordinator.TryClaimDueControl(duringQuery.Transport.Now, out _));

        var beforeRelease = NewFixture();
        beforeRelease.Transport.CompleteLease(true);
        beforeRelease.Coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(beforeRelease.Coordinator.TryClaimDueControl(beforeRelease.Transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? releaseClaim));
        releaseClaim!.Complete(true);
        beforeRelease.Transport.CompleteQuery(Recorded(Offer()));
        beforeRelease.Coordinator.Tick((_, _) => true, (_, _) => true);
        beforeRelease.Transport.CompleteLease(true);
        beforeRelease.Coordinator.Tick((_, _) => false, (_, _) => true);
        beforeRelease.Transport.Now = beforeRelease.Transport.Now.AddMinutes(1);
        Assert.False(beforeRelease.Coordinator.TryClaimDueControl(beforeRelease.Transport.Now, out _));
    }

    [Fact]
    public void UnknownCurrentOwnerKeepsTheBoundedTargetInertAndResumesWhenOwnershipReturns()
    {
        var transport = new FakeTransport();
        var coordinator = new GatewayGatherPermitRecoveryCoordinator(transport, new(2, 2), () => transport.Now);
        (GatewaySession session, RemoteProgressConsumer consumer, RecoveryPlacementHint hint) = Target(3);
        Assert.True(coordinator.TryRegisterTarget(session, consumer, hint));
        Assert.True(coordinator.TryAcceptOffer(Offer(), Zone()));
        transport.CompleteLease(true);

        coordinator.Tick((_, _) => false, (_, _) => true);
        Assert.Equal(1, coordinator.Count);
        Assert.True(coordinator.IsCurrentTarget(session, consumer));
        Assert.False(coordinator.TryClaimDueControl(transport.Now, out _));

        coordinator.Tick((_, _) => true, (_, _) => true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now, out GatewayGatherPermitRecoveryCoordinator.ControlLease? resumed));
        Assert.IsType<ZoneGatherPermitRecoveryClaim2>(resumed!.Packet);
    }

    private static void DriveToProjection(GatewayGatherPermitRecoveryCoordinator coordinator,FakeTransport transport,ZoneConnection zone,GatewaySession session,RemoteProgressConsumer consumer)
    {
        transport.CompleteLease(true);
        coordinator.Tick((s,c)=>ReferenceEquals(s,session)&&c==consumer,(z,o)=>ReferenceEquals(z,zone));
        Assert.True(coordinator.TryClaimDueControl(transport.Now,out GatewayGatherPermitRecoveryCoordinator.ControlLease? claim));
        claim!.Complete(true);
        ZoneGatherPermitRecoveryOffer2 offer=Offer();
        transport.CompleteQuery(Recorded(offer));
        coordinator.Tick((s,c)=>true,(z,o)=>true);
        transport.CompleteLease(true);
        coordinator.Tick((s,c)=>true,(z,o)=>true);
        Assert.True(coordinator.TryClaimDueControl(transport.Now,out GatewayGatherPermitRecoveryCoordinator.ControlLease? release));
        ZoneGatherPermitRelease2Packet releasePacket=Assert.IsType<ZoneGatherPermitRelease2Packet>(release!.Packet);
        release.Complete(true);
        var receipt=JsonSerializer.Deserialize<ZoneGatherPermitReleaseReceipt2Packet>(JsonSerializer.Serialize(releasePacket))!;
        Assert.True(coordinator.TryAcceptReleaseReceipt(receipt,zone));
    }

    private static (GatewaySession,RemoteProgressConsumer,RecoveryPlacementHint) Target(long consumerEpoch,int index=0,int? zoneIndex=null)
    {
        string auth="00000000-0000-0000-0000-000000000011";
        string placement=$"00000000-0000-0000-0000-{100+index:D12}";
        int resolvedZone=zoneIndex??index/2;
        string zoneId=ZoneGuid(resolvedZone);
        var consumer=new RemoteProgressConsumer($"user-{index}",auth,2,consumerEpoch,$"00000000-0000-0000-0000-{200+index:D12}","gateway-new",9);
        var hint=new RecoveryPlacementHint{State="Active",PlacementId=placement,ZoneId=zoneId,ZoneName=$"zone-{resolvedZone}",SessionEpoch=2};
        var session=new GatewaySession{SessionId=auth,UserId=consumer.UserId,ClientPeer=null!,CurrentZoneId=-1,OwnershipFencingToken=9,RemoteProgressConsumer=consumer,RemoteRecoveryPlacementHint=hint};
        return(session,consumer,hint);
    }

    private static ZoneConnection Zone(int index=0)=>new(){ZoneId=index,ZoneManagerId=$"manager-{index}",ZoneGeneration=4,ZoneName=$"zone-{index}",Peer=null!,ConnectionAttempt=1,RegistrationReference=Guid.NewGuid(),HostGeneration=1,RegistrationIsCurrent=1};
    private static ZoneConnection ZoneForOffer(ZoneGatherPermitRecoveryOffer2 offer,int attempt)=>new(){ZoneId=0,ZoneManagerId=offer.ZoneId,ZoneGeneration=offer.ZoneGeneration,ZoneName=offer.ZoneName,Peer=null!,ConnectionAttempt=attempt,RegistrationReference=Guid.NewGuid(),HostGeneration=1,RegistrationIsCurrent=1};
    private static ZoneGatherPermitRecoveryOffer2 Offer(int index=0,int? zoneIndex=null)
    {
        int resolvedZone=zoneIndex??index/2;
        return new(){ProtocolVersion=2,SessionId=$"session-{index}",UserId=$"user-{index}",AuthSessionId="00000000-0000-0000-0000-000000000011",SessionEpoch=2,ConsumerEpoch=1,ConsumerClaimId=$"00000000-0000-0000-0000-{300+index:D12}",GatewayInstanceId="gateway-old",RoutingOwnerFencingToken=8,PlacementId=$"00000000-0000-0000-0000-{100+index:D12}",ZoneId=ZoneGuid(resolvedZone),ZoneName=$"zone-{resolvedZone}",ZoneGeneration=4,AdmissionAttemptId=$"00000000-0000-0000-0000-{400+index:D12}",AdmissionPurpose="Initial",TransferId=string.Empty,PermitId=$"00000000-0000-0000-0000-{500+index:D12}",CommandEpoch=5,Sequence=7,Operation="Gather",CommandInputHash=new string('A',64),FrozenRequestByteCount=100,LeaseHolderId=$"00000000000000000000000000000{index+1:D3}",LeaseRequestId=$"00000000000000000000000000001{index+1:D3}",LeaseMode="Active",LeaseRuntimeGeneration=4,LeaseFencingToken=3,LeaseExpiresUnixMilliseconds=DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds()};
    }
    private static string ZoneGuid(int index)=>$"00000000-0000-0000-0000-{600+index:D12}";
    private static ZoneGatherPermitRecoveryOffer2 Copy(ZoneGatherPermitRecoveryOffer2 source)=>JsonSerializer.Deserialize<ZoneGatherPermitRecoveryOffer2>(JsonSerializer.Serialize(source))!;
    private static NormalProgressRecordedQueryResponse Recorded(ZoneGatherPermitRecoveryOffer2 offer)=>new(){Outcome="Recorded",RecordedResponse=new NormalProgressResponse{Outcome="Ok",Recorded=true,CommandEpoch=offer.CommandEpoch,NextSequence=offer.Sequence+1,ProgressRevision=4,ChangedDomains=["Inventory"],Player=new PlayerSnapshot{UserId=offer.UserId,ProgressRevision=4}}};

    private sealed class FakeTransport:IGatewayGatherPermitRecoveryTransport
    {
        internal DateTimeOffset Now=new(2026,9,13,0,0,0,TimeSpan.Zero);
        internal List<TaskCompletionSource<bool>> Leases {get;}=[];
        internal List<TaskCompletionSource<NormalProgressRecordedQueryResponse>> Queries {get;}=[];
        public Task<bool> ValidateLeaseAsync(ZoneOutboxLeaseProof proof,CancellationToken cancellationToken){var t=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);Leases.Add(t);return t.Task;}
        public Task<NormalProgressRecordedQueryResponse> ReplayRecoveredGatherAsync(NormalProgressRecoveredGatherQueryRequest request,CancellationToken cancellationToken){var t=new TaskCompletionSource<NormalProgressRecordedQueryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);Queries.Add(t);return t.Task;}
        internal void CompleteLease(bool value,int? index=null)=>(index.HasValue?Leases[index.Value]:Leases.Last(task=>!task.Task.IsCompleted)).SetResult(value);
        internal void CompleteQuery(NormalProgressRecordedQueryResponse value,int? index=null)=>(index.HasValue?Queries[index.Value]:Queries.Last(task=>!task.Task.IsCompleted)).SetResult(value);
    }
}
