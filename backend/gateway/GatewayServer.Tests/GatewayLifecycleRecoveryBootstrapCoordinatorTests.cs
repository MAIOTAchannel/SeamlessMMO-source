using System.Security.Cryptography;
using Seamless.LifecycleRecovery;
using Seamless.Progression;
using Seamless.ZoneProgress;

namespace GatewayServer.Tests;

public sealed class GatewayLifecycleRecoveryBootstrapCoordinatorTests
{
    [Fact]
    public void FactoryRequiresExactCurrentRegistrationLeaseAndRoutingOwner()
    {
        Context c = Context.Create();
        FakeAuthoritySource source = new(c);
        var factory = new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source, () => c.Now);
        ZoneLifecycleRecoveryBootstrapHello2Packet hello = c.Hello();

        Assert.True(factory.TryVerifyHello(c.Peer, hello, out var verified));
        Assert.True(verified!.IsCurrent);
        source.RegistrationCurrent = false;
        Assert.False(verified.IsCurrent);
        Assert.False(factory.TryVerifyHello(c.Peer, hello, out _));
        source.RegistrationCurrent = true;
        source.LeaseCurrent = false;
        Assert.False(factory.TryVerifyHello(c.Peer, hello, out _));
        source.LeaseCurrent = true;
        source.RoutingCurrent = false;
        Assert.False(factory.TryVerifyHello(c.Peer, hello, out _));
        source.RoutingCurrent = true;
        hello.CurrentAuthoritySha256 = Hash([1]);
        Assert.False(factory.TryVerifyHello(c.Peer, hello, out _));

        Assert.True(factory.TryVerifyHello(c.Peer, c.Hello(c.Recovery), out _));
        ZoneLifecycleRecoveryOffer2Packet wrongRecovery = c.Offer();
        wrongRecovery.RecoveryId = Id(77);
        Assert.False(factory.TryVerifyRecoveryOffer(c.Peer, wrongRecovery, out _));

        ZoneLifecycleClaimRecoveryOffer2Packet wrongClaim = c.ClaimOffer(c.Claim(c.Recovery, c.Owner, 1, 1));
        wrongClaim.ClaimMainPhase = ZoneLifecycleAuthorityPhase.DrainIntent.ToString();
        Assert.False(factory.TryVerifyClaimRecoveryOffer(c.Peer, wrongClaim, out _));

        LifecycleRecoveryClaimLease checkpointClaim = c.Claim(c.Recovery, c.Owner, 1, 1);
        ZoneLifecycleRecoveryCheckpointRequest2Packet wrongCheckpoint = c.CheckpointRequest(checkpointClaim);
        wrongCheckpoint.ClaimMainPhase = c.Checkpoint.Phase.ToString();
        Assert.False(factory.TryVerifyCheckpointRequest(c.Peer, wrongCheckpoint, out _));
    }

    [Fact]
    public void FactorySeparatesImmutableOriginalLineageFromTheCurrentRegistration()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);
        object successorPeer=source.Rebind(4,6,3);
        var factory=new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>c.Now);

        Assert.True(factory.TryVerifyRecoveryOffer(successorPeer,c.Offer(),out var verified));
        Assert.Equal(1,verified!.CurrentRecord.OriginalC2.ZoneGeneration);
        Assert.Equal(3,verified.Registration.ZoneGeneration);
        Assert.Equal(3,verified.TransportEvidence().ZoneGeneration);

        using(var coordinator=Coordinator(c,source,new FakeProgress()))
        {
            Assert.True(coordinator.TryAcceptBootstrapHello(successorPeer,c.Hello()));
            Assert.True(coordinator.TryDequeueControl(out var outbound));
            var reply=Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(outbound!.Packet);
            Assert.Equal(c.C2.ZoneId,reply.ZoneId);Assert.Equal(c.C2.ZoneName,reply.ZoneName);
            Assert.Equal(c.C2.ZoneGeneration,reply.ZoneGeneration);
            Assert.Equal(source.CurrentRegistration.RegistrationReference,reply.ZoneRegistrationReference);
            Assert.Equal(source.CurrentRegistration.ConnectionAttempt,reply.ZoneConnectionAttempt);
            Assert.Equal(source.CurrentRegistration.GatewayHostGeneration,reply.GatewayHostGeneration);
        }

        GatewayLifecycleRecoveryZoneRegistration successor=source.CurrentRegistration;
        source.CurrentRegistration=successor with {ZoneGeneration=0};
        Assert.False(factory.TryVerifyRecoveryOffer(successorPeer,c.Offer(),out _));
        source.CurrentRegistration=successor with {ZoneId=Id(80)};
        Assert.False(factory.TryVerifyRecoveryOffer(successorPeer,c.Offer(),out _));
        source.CurrentRegistration=successor with {ZoneName="Foreign Zone"};
        Assert.False(factory.TryVerifyRecoveryOffer(successorPeer,c.Offer(),out _));
        source.CurrentRegistration=successor;

        ZoneLifecycleRecoveryOffer2Packet mutated=c.Offer();mutated.ZoneGeneration=2;
        Assert.False(factory.TryVerifyRecoveryOffer(successorPeer,mutated,out _));
    }

    [Fact]
    public void FactoryRejectsAnOriginalGenerationNewerThanTheCurrentRegistration()
    {
        Context c=Context.Create(zoneGeneration:3);FakeAuthoritySource source=new(c);
        source.CurrentRegistration=source.CurrentRegistration with {ZoneGeneration=2};
        var factory=new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>c.Now);

        Assert.False(factory.TryVerifyRecoveryOffer(c.Peer,c.Offer(),out _));
    }

    [Fact]
    public void HelloProducesExactOwnerReplyAndCapacityDoesNotEvict()
    {
        Context c = Context.Create(); FakeAuthoritySource source = new(c); FakeProgress progress = new();
        using var coordinator = Coordinator(c, source, progress, 1, 1);
        ZoneLifecycleRecoveryBootstrapHello2Packet hello = c.Hello();

        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer, hello));
        Assert.False(coordinator.TryAcceptBootstrapHello(new object(),c.Hello()));
        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer, c.Hello()));
        Assert.Equal(1, coordinator.Count);
        Assert.False(coordinator.TryAcceptBootstrapHello(c.Peer, c.Hello(attemptId: Id(99))));
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var reply = Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(outbound!.Packet);
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.InitialHello, reply.BindingKind);
        Assert.Equal(1, reply.OwnerBindingRevision);
        Assert.Equal(c.Owner.GatewayInstanceId, reply.GatewayInstanceId);
        Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(hello,
            LifecycleRecoveryWirePacketKind.BootstrapHello,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest));
        Assert.Equal(digest, reply.RequestSha256);
        outbound.Complete(true);
        Assert.Equal(1, coordinator.Count);
    }

    [Fact]
    public void RecoveryOfferLookupAndCreateReturnOnlyExactTypedSuccessAck()
    {
        Context c = Context.Create(); FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=c.Claim(c.Recovery, c.Owner, 1, 1) }));
        using var coordinator = Coordinator(c, source, progress);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer, c.Offer()));
        coordinator.Tick(); coordinator.Tick();
        Assert.Single(progress.LookupRequests); Assert.Single(progress.CreateRequests);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var ack = Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(outbound!.Packet);
        Assert.Equal(1, ack.OwnerBindingRevision);
        Assert.Equal(ack.RequestOwnerBindingRevision, ack.OwnerBindingRevision);
        Assert.Equal(1, ack.ClaimRecoveryEpoch); Assert.Equal(1, ack.ClaimVersion);
        Assert.Equal(c.Owner.GatewayInstanceId, ack.ClaimGatewayInstanceId);
        outbound.Complete(true);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void ClaimPendingSameOwnerReconnectCreatesAgainstTheCurrentRegistration()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        object peer=source.Rebind(4,6);
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,1,1)}));
        using var coordinator=Coordinator(c,source,progress);

        Assert.True(coordinator.TryAcceptRecoveryOffer(peer,c.Offer()));coordinator.Tick();coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var ack=Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(outbound!.Packet);
        Assert.Equal(1,ack.OwnerBindingRevision);
        Assert.Equal(source.CurrentRegistration.RegistrationReference,ack.ZoneRegistrationReference);
        Assert.Equal(source.CurrentRegistration.ConnectionAttempt,ack.ZoneConnectionAttempt);
        Assert.Equal(source.CurrentRegistration.GatewayHostGeneration,ack.GatewayHostGeneration);
    }

    [Fact]
    public void SameOwnerRegistrationRebindPreservesPendingPreValidation()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        var pre=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases=new FakeLeaseValidator();leases.Results.Enqueue(pre.Task);
        leases.Results.Enqueue(Task.FromResult(true));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=Coordinator(c,source,progress,leases:leases);
        ZoneLifecycleRecoveryOffer2Packet request=c.Offer();

        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted,
            coordinator.AcceptRecoveryOffer(c.Peer,request));
        string requestSha256=Assert.Single(coordinator.Snapshots).RequestSha256;
        object successorPeer=source.Rebind(4,6,2);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority,
            coordinator.AcceptRecoveryOffer(c.Peer,request));
        Assert.Single(leases.Requests);Assert.Empty(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
            coordinator.AcceptRecoveryOffer(successorPeer,request));
        Assert.Equal(requestSha256,Assert.Single(coordinator.Snapshots).RequestSha256);

        pre.SetResult(true);coordinator.Tick();coordinator.Tick();
        Assert.Single(progress.LookupRequests);Assert.Equal(2,leases.Requests.Count);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void SameOwnerRegistrationRebindPreservesAnInFlightProgressCall()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        var lookup=new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Lookup.Enqueue(lookup.Task);
        using var coordinator=Coordinator(c,source,progress);
        ZoneLifecycleRecoveryOffer2Packet request=c.Offer();

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,request));
        Assert.Single(progress.LookupRequests);
        object successorPeer=source.Rebind(4,6,2);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
            coordinator.AcceptRecoveryOffer(successorPeer,request));

        lookup.SetResult(c.Lookup("RecoveryConflict"));coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void SameOwnerRegistrationRebindPreservesACompletedResultDuringPostValidation()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        var post=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases=new FakeLeaseValidator();leases.Results.Enqueue(Task.FromResult(true));
        leases.Results.Enqueue(post.Task);
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=Coordinator(c,source,progress,leases:leases);
        ZoneLifecycleRecoveryOffer2Packet request=c.Offer();

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,request));coordinator.Tick();
        object successorPeer=source.Rebind(4,6,2);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
            coordinator.AcceptRecoveryOffer(successorPeer,request));

        post.SetResult(true);coordinator.Tick();
        Assert.Single(progress.LookupRequests);Assert.Equal(2,leases.Requests.Count);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void SameOwnerRegistrationRebindRetainsAPostValidatedResultWithoutReissuingProgress()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=Coordinator(c,source,progress);
        ZoneLifecycleRecoveryOffer2Packet request=c.Offer();

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,request));
        source.RoutingCheckResults.Enqueue(true);source.RoutingCheckResults.Enqueue(false);
        coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight,
            Assert.Single(coordinator.Snapshots).Phase);

        object successorPeer=source.Rebind(4,6,2);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
            coordinator.AcceptRecoveryOffer(successorPeer,request));
        coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void SameOwnerRegistrationRebindRebuildsPendingControlWithOriginalEvidence()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,1,1)}));
        using var coordinator=Coordinator(c,source,progress);
        ZoneLifecycleRecoveryOffer2Packet request=c.Offer();

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,request));coordinator.Tick();coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var stale));
        object successorPeer=source.Rebind(4,6,3);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
            coordinator.AcceptRecoveryOffer(successorPeer,request));
        Assert.False(stale!.IsCurrent);

        Assert.True(coordinator.TryDequeueControl(out var current));
        var ack=Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(current!.Packet);
        Assert.Equal(c.C2.ZoneGeneration,ack.RecoveryLeaseRuntimeGeneration);
        Assert.Equal(source.CurrentRegistration.RegistrationReference,ack.ZoneRegistrationReference);
        Assert.Equal(source.CurrentRegistration.ConnectionAttempt,ack.ZoneConnectionAttempt);
        Assert.Equal(source.CurrentRegistration.GatewayHostGeneration,ack.GatewayHostGeneration);
        Assert.Single(progress.LookupRequests);Assert.Single(progress.CreateRequests);
    }

    [Theory]
    [InlineData("claim")]
    [InlineData("checkpoint")]
    public void SameOwnerRegistrationRebindPreservesEveryKnownClaimPreValidation(string kind)
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        LifecycleRecoveryClaimLease claim=c.Claim(c.Recovery,c.Owner,3,4);
        var pre=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases=new FakeLeaseValidator();leases.Results.Enqueue(pre.Task);
        object packet;
        GatewayLifecycleRecoveryIngressOutcome accepted;
        if(kind=="claim")
        {
            packet=c.ClaimOffer(claim);
            progress.Takeover.Enqueue(new TaskCompletionSource<LifecycleRecoveryResponse>().Task);
            using var coordinator=Coordinator(c,source,progress,leases:leases);
            accepted=coordinator.AcceptClaimRecoveryOffer(c.Peer,(ZoneLifecycleClaimRecoveryOffer2Packet)packet);
            Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted,accepted);
            object successorPeer=source.Rebind(4,6,2);
            Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
                coordinator.AcceptClaimRecoveryOffer(successorPeer,(ZoneLifecycleClaimRecoveryOffer2Packet)packet));
            pre.SetResult(true);coordinator.Tick();Assert.Single(progress.TakeoverRequests);
            return;
        }

        packet=c.CheckpointRequest(claim);
        progress.Checkpoint.Enqueue(new TaskCompletionSource<LifecycleRecoveryResponse>().Task);
        using(var coordinator=Coordinator(c,source,progress,leases:leases))
        {
            accepted=coordinator.AcceptCheckpointRequest(c.Peer,(ZoneLifecycleRecoveryCheckpointRequest2Packet)packet);
            Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted,accepted);
            object successorPeer=source.Rebind(4,6,2);
            Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
                coordinator.AcceptCheckpointRequest(successorPeer,(ZoneLifecycleRecoveryCheckpointRequest2Packet)packet));
            pre.SetResult(true);coordinator.Tick();Assert.Single(progress.CheckpointRequests);
        }
    }

    [Fact]
    public void RestartedZoneHelloOverAClaimedSidecarContinuesIntoTheOfferThatLocatesTheExistingClaim()
    {
        // The sidecar already carries the RecoveryId and the checkpointed DrainIntent: the new process greets with
        // that record, is owner-bound, and offers the same record without writing a generation.
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        LifecycleRecoveryClaimLease located=c.Claim(c.Checkpoint,c.Owner,1,2);
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("ClaimExists")));
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse{Outcome="Ok",Claim=located}));
        using var coordinator=Coordinator(c,source,progress);
        ZoneLifecycleRecoveryBootstrapHello2Packet hello=c.Hello(c.Checkpoint);
        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer,hello));
        Assert.True(coordinator.TryDequeueControl(out var reply));
        var binding=Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(reply!.Packet);
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.InitialHello,binding.BindingKind);
        reply.Complete(true);
        ZoneLifecycleRecoveryOffer2Packet offer=c.Offer(current:c.Checkpoint,previous:c.Recovery);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted,coordinator.AcceptRecoveryOffer(c.Peer,offer));
        coordinator.Tick();coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        LifecycleRecoveryTakeoverRequest request=Assert.Single(progress.TakeoverRequests);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(c.Checkpoint),request.NewAuthorityRecord);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var ack=Assert.IsType<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(outbound!.Packet);
        Assert.Equal(2,ack.ClaimVersion);Assert.Equal(c.Checkpoint.Generation,ack.CurrentAuthorityGeneration);
    }

    [Fact]
    public void ClaimExistsAdoptsTheSignedCurrentClaimWithoutInferringAPreviousVersion()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        LifecycleRecoveryClaimLease located=c.Claim(c.Recovery,c.Owner,7,11);
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("ClaimExists")));
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse{Outcome="Ok",Claim=located}));
        using var coordinator=Coordinator(c,source,progress);

        ZoneLifecycleRecoveryOffer2Packet offer=c.Offer();
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,offer));
        coordinator.Tick();coordinator.Tick();

        LifecycleRecoveryTakeoverRequest request=Assert.Single(progress.TakeoverRequests);
        Assert.Equal(request.OldAuthorityRecord,request.NewAuthorityRecord);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(c.Recovery),request.OldAuthorityRecord);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var ack=Assert.IsType<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(outbound!.Packet);
        Assert.Equal(offer.OwnerBindingRevision,ack.RequestOwnerBindingRevision);
        Assert.Equal(offer.OwnerBindingRevision,ack.OwnerBindingRevision);
        Assert.Equal(7,ack.ClaimRecoveryEpoch);Assert.Equal(11,ack.ClaimVersion);
        Assert.Equal(0,ack.PreviousRecoveryEpoch);Assert.Equal(0,ack.PreviousClaimVersion);
        Assert.Equal(0,ack.PreviousSidecarGeneration);Assert.Equal(string.Empty,ack.PreviousSidecarSha256);
    }

    [Fact]
    public void ClaimExistsOnANewOwnerAtomicallyAdoptsAndRotatesWithoutAPreviousGuess()
    {
        Context c=Context.Create();GatewayLifecycleRecoveryRoutingOwner oldOwner=new("gateway-old",7);
        FakeAuthoritySource source=new(c){Owner=c.Owner};FakeProgress progress=new();
        LifecycleRecoveryClaimLease located=c.Claim(c.Recovery,c.Owner,9,13);
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("ClaimExists")));
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse{Outcome="Ok",Claim=located}));
        using var coordinator=Coordinator(c,source,progress);

        ZoneLifecycleRecoveryOffer2Packet offer=c.Offer(owner:oldOwner);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,offer));
        coordinator.Tick();coordinator.Tick();

        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var ack=Assert.IsType<ZoneLifecycleRecoveryLocatedClaimAck2Packet>(outbound!.Packet);
        Assert.Equal(offer.OwnerBindingRevision,ack.RequestOwnerBindingRevision);
        Assert.Equal(offer.OwnerBindingRevision+1,ack.OwnerBindingRevision);
        Assert.Equal(c.Owner.GatewayInstanceId,ack.ClaimGatewayInstanceId);
        Assert.Equal(9,ack.ClaimRecoveryEpoch);Assert.Equal(13,ack.ClaimVersion);
        Assert.Equal(0,ack.PreviousRecoveryEpoch);Assert.Equal(0,ack.PreviousClaimVersion);
        Assert.Empty(progress.CreateRequests);
    }

    [Fact]
    public void RetryableCreateRetainsTheExactFrozenRequestAndDoesNotRepeatLookup()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse{Outcome="Busy"}));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,1,1)}));
        DateTimeOffset now=c.Now;
        using var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,new FakeLeaseValidator(),new(2,2),()=>now);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        coordinator.Tick();coordinator.Tick();
        LifecycleRecoveryCreateClaimRequest first=Assert.Single(progress.CreateRequests);
        byte[] expected=ZoneLifecycleAuthorityCodec.Encode(c.Recovery);
        Assert.Equal(expected,first.AuthorityRecord);
        first.AuthorityRecord[0]^=0xff;

        now=now.AddMilliseconds(100);coordinator.Tick();coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(2,progress.CreateRequests.Count);
        Assert.Equal(expected,progress.CreateRequests[1].AuthorityRecord);
        Assert.NotSame(first.AuthorityRecord,progress.CreateRequests[1].AuthorityRecord);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(outbound!.Packet);
    }

    [Fact]
    public void InitialOwnerBindingAcceptsOnlyTheOneGenerationRecoveryIdContinuation()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>().Task);
        using var coordinator=Coordinator(c,source,progress);
        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer,c.Hello()));
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        Assert.Single(progress.LookupRequests);Assert.Equal(1,coordinator.Count);

        ZoneLifecycleRecoveryOffer2Packet conflict=c.Offer();
        conflict.OwnerBindingRevision=2;
        Assert.False(coordinator.TryAcceptRecoveryOffer(c.Peer,conflict));
        Assert.Single(progress.LookupRequests);
    }

    [Fact]
    public void InvalidAuthorizedConsumerResponseCannotCreateAClaim()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        LifecycleRecoveryCurrentConsumerLookupResponse invalid=c.Lookup("Ok");
        invalid.CurrentOrdinaryConsumer!.AuthSessionId=Id(88);
        progress.Lookup.Enqueue(Task.FromResult(invalid));
        using var coordinator=Coordinator(c,source,progress);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        coordinator.Tick();
        Assert.Empty(progress.CreateRequests);Assert.False(coordinator.TryDequeueControl(out _));
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void ClaimOfferRequiresStrictNewOwnerAndTakeoverAdvancesAllVersionsOnce()
    {
        Context c = Context.Create(); FakeAuthoritySource source = new(c); FakeProgress progress = new();
        GatewayLifecycleRecoveryRoutingOwner oldOwner = new("gateway-old", 7);
        LifecycleRecoveryClaimLease oldClaim = c.Claim(c.Recovery, oldOwner, 3, 4);
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        { Outcome="Ok", Claim=c.Claim(c.Recovery, c.Owner, 4, 5) }));
        using var coordinator = Coordinator(c, source, progress);

        ZoneLifecycleClaimRecoveryOffer2Packet offer = c.ClaimOffer(oldClaim);
        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(c.Peer, offer));
        coordinator.Tick();
        Assert.Single(progress.TakeoverRequests);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var ack = Assert.IsType<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(outbound!.Packet);
        Assert.Equal(offer.OwnerBindingRevision + 1, ack.OwnerBindingRevision);
        Assert.Equal(oldClaim.RecoveryEpoch, ack.PreviousRecoveryEpoch);
        Assert.Equal(oldClaim.ClaimVersion, ack.PreviousClaimVersion);
        Assert.Equal(oldClaim.RecoveryEpoch + 1, ack.ClaimRecoveryEpoch);
        Assert.Equal(oldClaim.ClaimVersion + 1, ack.ClaimVersion);
        outbound.Complete(true);
        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(c.Peer, c.ClaimOffer(oldClaim)));
        Assert.Single(progress.TakeoverRequests);
    }

    [Fact]
    public void FrozenRequestBindingIsSeparatedFromTheCurrentAcceptedPeerAndRedisOwner()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);
        GatewayLifecycleRecoveryRoutingOwner frozenOwner=new("gateway-old",7);
        LifecycleRecoveryClaimLease frozenClaim=c.Claim(c.Recovery,frozenOwner,3,4);
        ZoneLifecycleClaimRecoveryOffer2Packet packet=c.ClaimOffer(frozenClaim);
        object currentPeer=source.Rebind();source.Owner=c.Owner;
        var factory=new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>c.Now);

        Assert.False(factory.TryVerifyClaimRecoveryOffer(c.Peer,packet,out _));
        Assert.True(factory.TryVerifyClaimRecoveryOffer(currentPeer,packet,out var verified));
        Assert.Equal(frozenOwner,verified!.FrozenOwner);
        Assert.Equal(c.Owner,verified.Owner);
        Assert.True(verified.OwnerChanged);
        Assert.Same(currentPeer,verified.Registration.Peer);
        Assert.Equal(packet.ZoneRegistrationReference,verified.FrozenBinding.RegistrationReference);

        packet.ZoneRegistrationReference=Id(90);
        Assert.True(factory.TryVerifyClaimRecoveryOffer(currentPeer,packet,out var mutated));
        Assert.NotEqual(verified.FrozenBinding,mutated!.FrozenBinding);
    }

    [Fact]
    public void KnownClaimSameOwnerReconnectOnlyRebindsTheCurrentRegistration()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        LifecycleRecoveryClaimLease claim=c.Claim(c.Recovery,c.Owner,3,4);
        object peer=source.Rebind(5,8);
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse{Outcome="Ok",Claim=claim}));
        using var coordinator=Coordinator(c,source,progress);

        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(peer,c.ClaimOffer(claim)));
        coordinator.Tick();
        LifecycleRecoveryTakeoverRequest request=Assert.Single(progress.TakeoverRequests);
        Assert.Equal(request.OldAuthorityRecord,request.NewAuthorityRecord);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var reply=Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(outbound!.Packet);
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind,reply.BindingKind);
        Assert.Equal(1,reply.OwnerBindingRevision);Assert.False(reply.HasCurrentOrdinaryConsumer);
        Assert.Equal(source.CurrentRegistration.RegistrationReference,reply.ZoneRegistrationReference);
        Assert.Equal(source.CurrentRegistration.ConnectionAttempt,reply.ZoneConnectionAttempt);
    }

    [Fact]
    public void StrictNewKnownClaimUsesTakeoverForOneStepAndLocatedKnownForMissedSteps()
    {
        Context c=Context.Create();GatewayLifecycleRecoveryRoutingOwner oldOwner=new("gateway-old",7);
        LifecycleRecoveryClaimLease oldClaim=c.Claim(c.Recovery,oldOwner,3,4);

        FakeAuthoritySource source=new(c){Owner=c.Owner};FakeProgress progress=new();
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,4,5)}));
        using(var exact=Coordinator(c,source,progress))
        {
            Assert.True(exact.TryAcceptClaimRecoveryOffer(c.Peer,c.ClaimOffer(oldClaim)));
            exact.Tick();Assert.True(exact.TryDequeueControl(out var outbound));
            Assert.IsType<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(outbound!.Packet);
        }

        progress=new FakeProgress();
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,7,9)}));
        using var skipped=Coordinator(c,source,progress);
        Assert.True(skipped.TryAcceptClaimRecoveryOffer(c.Peer,c.ClaimOffer(oldClaim)));
        skipped.Tick();Assert.True(skipped.TryDequeueControl(out var located));
        var ack=Assert.IsType<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(located!.Packet);
        Assert.Equal(oldClaim.RecoveryEpoch,ack.PreviousRecoveryEpoch);
        Assert.Equal(oldClaim.ClaimVersion,ack.PreviousClaimVersion);
        Assert.Equal(7,ack.ClaimRecoveryEpoch);Assert.Equal(9,ack.ClaimVersion);
        Assert.Equal(2,ack.OwnerBindingRevision);
    }

    [Theory]
    [InlineData("epoch")]
    [InlineData("version")]
    [InlineData("owner")]
    [InlineData("record")]
    public void TakeoverResultMustMatchTheExactCurrentOwnerRecordAndMonotonicClaim(string mutation)
    {
        Context c=Context.Create();GatewayLifecycleRecoveryRoutingOwner oldOwner=new("gateway-old",7);
        LifecycleRecoveryClaimLease oldClaim=c.Claim(c.Recovery,oldOwner,3,4);
        LifecycleRecoveryClaimLease result=c.Claim(c.Recovery,c.Owner,4,5);
        if(mutation=="epoch")result.RecoveryEpoch=3;
        else if(mutation=="version")result.ClaimVersion=4;
        else if(mutation=="owner")result.GatewayInstanceId=oldOwner.GatewayInstanceId;
        else result.SidecarSha256=Hash(ZoneLifecycleAuthorityCodec.Encode(c.Checkpoint));
        FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse{Outcome="Ok",Claim=result}));
        using var coordinator=Coordinator(c,source,progress);

        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(c.Peer,c.ClaimOffer(oldClaim)));coordinator.Tick();
        Assert.False(coordinator.TryDequeueControl(out _));
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void ConsecutiveOwnerLossRestartsFromTheFrozenKnownClaimAndAdoptsTheSignedLatestClaim()
    {
        Context c=Context.Create();GatewayLifecycleRecoveryRoutingOwner ownerA=new("gateway-a",7);
        GatewayLifecycleRecoveryRoutingOwner ownerB=new("gateway-b",20);
        GatewayLifecycleRecoveryRoutingOwner ownerC=new("gateway-c",30);
        LifecycleRecoveryClaimLease local=c.Claim(c.Recovery,ownerA,3,4);
        FakeAuthoritySource source=new(c){Owner=ownerB};FakeProgress progress=new();
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,ownerB,4,5)}));
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,ownerC,6,8)}));
        using var coordinator=Coordinator(c,source,progress);
        ZoneLifecycleClaimRecoveryOffer2Packet request=c.ClaimOffer(local);

        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(c.Peer,request));coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var lost));
        Assert.IsType<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(lost!.Packet);
        source.Owner=ownerC;object currentPeer=source.Rebind(8,9);
        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(currentPeer,request));coordinator.Tick();
        Assert.Equal(2,progress.TakeoverRequests.Count);
        Assert.True(coordinator.TryDequeueControl(out var recovered));
        var ack=Assert.IsType<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet>(recovered!.Packet);
        Assert.Equal(local.RecoveryEpoch,ack.PreviousRecoveryEpoch);
        Assert.Equal(6,ack.ClaimRecoveryEpoch);Assert.Equal(8,ack.ClaimVersion);
        Assert.Equal(source.CurrentRegistration.RegistrationReference,ack.ZoneRegistrationReference);
    }

    [Fact]
    public void CheckpointSelectsSameOwnerCheckpointAndNewOwnerTakeover()
    {
        Context c = Context.Create();
        LifecycleRecoveryClaimLease oldClaim = c.Claim(c.Recovery, c.Owner, 2, 4);
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        { Outcome="Ok", Claim=c.Claim(c.Checkpoint, c.Owner, 2, 5) }));
        using (var same = Coordinator(c, source, progress))
        {
            Assert.True(same.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(oldClaim)));
            same.Tick(); Assert.Single(progress.CheckpointRequests);
            Assert.True(same.TryDequeueControl(out var outbound));
            var ack = Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(outbound!.Packet);
            Assert.Equal(ack.RequestOwnerBindingRevision, ack.OwnerBindingRevision);
            Assert.Equal(2, ack.ClaimRecoveryEpoch); Assert.Equal(5, ack.ClaimVersion);
        }

        GatewayLifecycleRecoveryRoutingOwner newer = new("gateway-newer", c.Owner.FencingToken + 1);
        source.Owner = newer; progress = new FakeProgress();
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        { Outcome="Ok", Claim=c.Claim(c.Checkpoint, newer, 3, 5) }));
        using var takeover = Coordinator(c, source, progress);
        Assert.True(takeover.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(oldClaim)));
        takeover.Tick(); Assert.Single(progress.TakeoverRequests); Assert.Empty(progress.CheckpointRequests);
        Assert.True(takeover.TryDequeueControl(out var taken));
        Assert.IsType<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(taken!.Packet);
    }

    [Fact]
    public void LifecycleIntentCheckpointInspectsThenAdvancesCloseAndQueuesTheResultBehindTheAck()
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord intent = c.LifecycleIntent, ready = c.DrainReady;
        LifecycleRecoveryClaimLease previous = c.Claim(ready, c.Owner, 2, 6);
        LifecycleRecoveryClaimLease next = c.Claim(intent, c.Owner, 2, 7);
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=next }));
        progress.Inspect.Enqueue(Task.FromResult(new LifecycleRecoveryLifecycleResponse { Outcome="Ok", Classification="PendingClose", SourceState="Active" }));
        progress.Advance.Enqueue(Task.FromResult(new LifecycleRecoveryLifecycleResponse { Outcome="Ok", Classification="RecordedClose", SourceState="Closed", SourceFinalSequence=0 }));
        using var coordinator = Coordinator(c, source, progress);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(previous, intent, ready)));
        coordinator.Tick(); Assert.Single(progress.CheckpointRequests);
        // The Inspect follows the checkpoint on the same tick; the acknowledgement is queued first.
        coordinator.Tick(); coordinator.Tick();
        Assert.Single(progress.InspectRequests); Assert.Single(progress.AdvanceRequests);
        Assert.IsType<LifecycleRecoveryAdvanceCloseRequest>(progress.AdvanceRequests[0]);
        Assert.Equal(next.ClaimVersion, progress.InspectRequests[0].ExpectedClaim.ClaimVersion);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(intent), progress.AdvanceRequests[0].CurrentAuthorityRecord);

        Assert.True(coordinator.TryDequeueControl(out var first));
        var ack = Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(first!.Packet);
        Assert.Equal(7, ack.ClaimVersion);
        Assert.False(coordinator.TryDequeueControl(out _), "the command waits until the acknowledgement has been queued once");
        first.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var second));
        var result = Assert.IsType<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(second!.Packet);
        Assert.Equal(LifecycleRecoveryWireShape.RecordedCloseClassification, result.Classification);
        Assert.Equal(intent.Correlations.RetirementId, result.RetirementId);
        Assert.Equal(7, result.ClaimVersion); Assert.Equal(intent.Generation, result.CurrentAuthorityGeneration);
        Assert.Equal(ack.OwnerBindingRevision, result.OwnerBindingRevision); Assert.Equal(result.OwnerBindingRevision, result.RequestOwnerBindingRevision);
        Assert.Equal(0, result.PreviousSidecarGeneration); Assert.Equal("Closed", result.SourceState); Assert.Equal(0, result.SourceFinalSequence);
        Assert.Equal(ack.RequestSha256, result.RequestSha256);
        Assert.True(second.IsCurrent); second.Complete(true);
        Assert.False(coordinator.TryDequeueControl(out _), "both retained items back off on their own cadence");
        Assert.True(LifecycleRecoveryWireShape.TryValidate(result, LifecycleRecoveryWirePacketKind.LifecycleResultAck,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes));
    }

    [Fact]
    public void RecoveredEventOfferIsLeasedSubmittedAndAcknowledgedAgainstTheExactClaim()
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord draining = c.DrainingWithPending;
        LifecycleRecoveryClaimLease previous = c.Claim(c.Checkpoint, c.Owner, 1, 2);
        LifecycleRecoveryClaimLease claim = c.Claim(draining, c.Owner, 1, 3);
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=claim }));
        using var coordinator = Coordinator(c, source, progress);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(previous, draining, c.Checkpoint)));
        coordinator.Tick(); coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var ackLease)); Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(ackLease!.Packet); ackLease.Complete(true);
        Assert.Empty(progress.InspectRequests);

        // An offer outside the record window, for another user's bytes, or with a stale claim never reaches Progress.
        string eventId = Id(60); byte[] saved = c.SavedEvent(eventId, 1);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid, coordinator.AcceptRecoveredEventOffer(c.Peer, c.EventOffer(claim, draining, eventId, 3, c.SavedEvent(eventId, 3))));
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid, coordinator.AcceptRecoveredEventOffer(c.Peer, c.EventOffer(claim, draining, eventId, 1, c.SavedEvent(Id(61), 1))));
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid, coordinator.AcceptRecoveredEventOffer(c.Peer, c.EventOffer(previous, draining, eventId, 1, saved)));
        Assert.Empty(progress.EventLeaseRequests);

        // Lease then submit; a Progress restart between them re-issues the exact lease.
        RecoveredZoneEventIngressLease lease = c.EventLease(claim, draining, eventId, 1, saved);
        progress.EventLease.Enqueue(Task.FromResult(new LifecycleRecoveryEventResponse { Outcome="LeaseIssued", EventId=eventId, SavedBytesSha256=Hash(saved), Lease=lease }));
        progress.EventSubmit.Enqueue(Task.FromResult(new LifecycleRecoveryEventResponse { Outcome="InvalidLease", EventId=eventId, SavedBytesSha256=string.Empty }));
        progress.EventLease.Enqueue(Task.FromResult(new LifecycleRecoveryEventResponse { Outcome="LeaseIssued", EventId=eventId, SavedBytesSha256=Hash(saved), Lease=lease }));
        progress.EventSubmit.Enqueue(Task.FromResult(new LifecycleRecoveryEventResponse { Outcome="Ok", Recorded=true, EventId=eventId, SavedBytesSha256=Hash(saved) }));
        ZoneLifecycleRecoveredEventOffer2Packet offer = c.EventOffer(claim, draining, eventId, 1, saved);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted, coordinator.AcceptRecoveredEventOffer(c.Peer, offer));
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate, coordinator.AcceptRecoveredEventOffer(c.Peer, c.EventOffer(claim, draining, eventId, 1, saved)));
        for (int i = 0; i < 6; i++) coordinator.Tick();
        Assert.Equal(2, progress.EventLeaseRequests.Count); Assert.Equal(2, progress.EventSubmitRequests.Count);
        LifecycleRecoveryEventLeaseIssueRequest issued = progress.EventLeaseRequests[0];
        Assert.Equal(claim.ClaimVersion, issued.ExpectedClaim.ClaimVersion);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(draining), issued.CurrentAuthorityRecord);
        Assert.Equal(saved, issued.SavedEventBytes);
        Assert.True(issued.CurrentTransport.CurrentPeerValidated && issued.CurrentTransport.CurrentZoneRegistrationValidated && issued.CurrentTransport.CurrentRecoveryLeaseValidated);
        Assert.Equal(c.Owner.GatewayInstanceId, issued.CurrentTransport.GatewayInstanceId);
        Assert.Equal(c.C2.ZoneName, issued.CurrentTransport.ZoneName);
        Assert.Equal(lease.Authority, progress.EventSubmitRequests[1].Lease.Authority);
        Assert.Equal(saved, progress.EventSubmitRequests[1].SavedEventBytes);

        Assert.True(coordinator.TryDequeueControl(out var second));
        var ack = Assert.IsType<ZoneLifecycleRecoveredEventAck2Packet>(second!.Packet);
        Assert.Equal(eventId, ack.EventId); Assert.Equal(1, ack.EventSequence); Assert.Equal("EnemyKilled", ack.EventKind);
        Assert.True(ack.Recorded); Assert.Equal("Ok", ack.Outcome); Assert.Equal(Hash(saved), ack.SavedBytesSha256);
        Assert.Equal(claim.ClaimVersion, ack.ClaimVersion); Assert.Equal(draining.Generation, ack.CurrentAuthorityGeneration);
        Assert.Equal(0, ack.PreviousSidecarGeneration);
        Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(offer, LifecycleRecoveryWirePacketKind.RecoveredEventOffer,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest));
        Assert.Equal(digest, ack.RequestSha256);
        Assert.True(LifecycleRecoveryWireShape.TryValidate(ack, LifecycleRecoveryWirePacketKind.RecoveredEventAck,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes));
        second.Complete(true);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending, Assert.Single(coordinator.Snapshots).Phase);

        // The second pending event follows on the same entry without a new claim.
        string nextId = Id(62); byte[] nextSaved = c.SavedEvent(nextId, 2);
        progress.EventLease.Enqueue(Task.FromResult(new LifecycleRecoveryEventResponse { Outcome="LeaseIssued", EventId=nextId, SavedBytesSha256=Hash(nextSaved), Lease=c.EventLease(claim, draining, nextId, 2, nextSaved) }));
        progress.EventSubmit.Enqueue(Task.FromResult(new LifecycleRecoveryEventResponse { Outcome="UnknownEnemy", Recorded=true, EventId=nextId, SavedBytesSha256=Hash(nextSaved) }));
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted, coordinator.AcceptRecoveredEventOffer(c.Peer, c.EventOffer(claim, draining, nextId, 2, nextSaved)));
        for (int i = 0; i < 4; i++) coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var third));
        var rejected = Assert.IsType<ZoneLifecycleRecoveredEventAck2Packet>(third!.Packet);
        Assert.Equal(nextId, rejected.EventId); Assert.True(rejected.Recorded); Assert.Equal("UnknownEnemy", rejected.Outcome);
        third.Complete(true);
    }

    [Fact]
    public void UnresolvedGatherPermitOnARecoveredDrainIsQueriedAndItsVerdictCommandedBeforeTheDrainContinues()
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord active = c.ActiveWithPermit, drainIntent = c.DrainIntentWithPermit;
        LifecycleRecoveryClaimLease previous = c.Claim(active, c.Owner, 1, 2);
        LifecycleRecoveryClaimLease claim = c.Claim(drainIntent, c.Owner, 1, 3);
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=claim }));
        RecoveredGatherLifecycleLease lease = c.GatherLease(claim, drainIntent);
        progress.GatherLease.Enqueue(Task.FromResult(new LifecycleRecoveryGatherResponse { Outcome="LeaseIssued", PermitId=lease.PermitId, CommandEpoch=lease.CommandEpoch, Sequence=lease.Sequence, CommandInputHash=lease.CommandInputHash, Lease=lease }));
        progress.GatherQuery.Enqueue(Task.FromResult(new LifecycleRecoveryGatherResponse { Outcome="InvalidLease", PermitId=string.Empty, CommandInputHash=string.Empty, RecordedOutcome=string.Empty }));
        progress.GatherLease.Enqueue(Task.FromResult(new LifecycleRecoveryGatherResponse { Outcome="LeaseIssued", PermitId=lease.PermitId, CommandEpoch=lease.CommandEpoch, Sequence=lease.Sequence, CommandInputHash=lease.CommandInputHash, Lease=lease }));
        progress.GatherQuery.Enqueue(Task.FromResult(new LifecycleRecoveryGatherResponse { Outcome="Recorded", PermitId=lease.PermitId, CommandEpoch=lease.CommandEpoch, Sequence=lease.Sequence, CommandInputHash=lease.CommandInputHash, RecordedOutcome="Cooldown" }));
        using var coordinator = Coordinator(c, source, progress);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(previous, drainIntent, active)));
        for (int i = 0; i < 6; i++) coordinator.Tick();
        Assert.Empty(progress.InspectRequests);
        Assert.Equal(2, progress.GatherLeaseRequests.Count); Assert.Equal(2, progress.GatherQueryRequests.Count);
        Assert.Equal(claim.ClaimVersion, progress.GatherLeaseRequests[0].ExpectedClaim.ClaimVersion);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(drainIntent), progress.GatherLeaseRequests[0].CurrentAuthorityRecord);
        Assert.True(progress.GatherLeaseRequests[0].CurrentTransport.CurrentRecoveryLeaseValidated);
        Assert.Equal(lease.Authority, progress.GatherQueryRequests[1].Lease.Authority);

        Assert.True(coordinator.TryDequeueControl(out var first));
        Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(first!.Packet); first.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var second));
        var result = Assert.IsType<ZoneLifecycleRecoveredGatherResult2Packet>(second!.Packet);
        Assert.Equal(LifecycleRecoveryWireShape.RecoveredGatherClassification, result.Classification);
        Assert.Equal(LifecycleRecoveryWireShape.RecordedGatherVerdict, result.SourceState); Assert.Equal("Cooldown", result.RecordedOutcome);
        Assert.Equal(c.Permit.PermitId, result.PermitId); Assert.Equal(3, result.CommandEpoch); Assert.Equal(5, result.Sequence);
        Assert.Equal(c.Permit.CommandInputHash, result.CommandInputHash); Assert.Equal(string.Empty, result.RetirementId);
        Assert.Equal(claim.ClaimVersion, result.ClaimVersion); Assert.Equal(drainIntent.Generation, result.CurrentAuthorityGeneration);
        Assert.True(LifecycleRecoveryWireShape.TryValidate(result, LifecycleRecoveryWirePacketKind.RecoveredGatherResult,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes));
        second.Complete(true);

        // An idempotency conflict is not a verdict the Zone may act on: the entry is retained and nothing is sent.
        Context other = Context.Create(seed: 30);
        FakeAuthoritySource otherSource = new(other); FakeProgress otherProgress = new();
        LifecycleRecoveryClaimLease otherClaim = other.Claim(other.DrainIntentWithPermit, other.Owner, 1, 3);
        RecoveredGatherLifecycleLease otherLease = other.GatherLease(otherClaim, other.DrainIntentWithPermit);
        otherProgress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=otherClaim }));
        otherProgress.GatherLease.Enqueue(Task.FromResult(new LifecycleRecoveryGatherResponse { Outcome="LeaseIssued", PermitId=otherLease.PermitId, CommandEpoch=otherLease.CommandEpoch, Sequence=otherLease.Sequence, CommandInputHash=otherLease.CommandInputHash, Lease=otherLease }));
        otherProgress.GatherQuery.Enqueue(Task.FromResult(new LifecycleRecoveryGatherResponse { Outcome="IdempotencyConflict", PermitId=otherLease.PermitId, CommandEpoch=otherLease.CommandEpoch, Sequence=otherLease.Sequence, CommandInputHash=otherLease.CommandInputHash, RecordedOutcome=string.Empty }));
        using var retained = Coordinator(other, otherSource, otherProgress);
        Assert.True(retained.TryAcceptCheckpointRequest(other.Peer, other.CheckpointRequest(other.Claim(other.ActiveWithPermit, other.Owner, 1, 2), other.DrainIntentWithPermit, other.ActiveWithPermit)));
        for (int i = 0; i < 5; i++) retained.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired, Assert.Single(retained.Snapshots).Phase);
        Assert.True(retained.TryDequeueControl(out var onlyAck)); Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(onlyAck!.Packet); onlyAck.Complete(true);
        Assert.False(retained.TryDequeueControl(out _));
    }

    [Fact]
    public void ConfirmedCheckpointCompletesTheClaimAndSendsOneBoundedCompletedResult()
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord ready = c.ReceiptReady, confirmed = c.Confirmed;
        LifecycleRecoveryClaimLease previous = c.Claim(ready, c.Owner, 2, 8);
        LifecycleRecoveryClaimLease next = c.Claim(confirmed, c.Owner, 2, 9);
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=next }));
        progress.Complete.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Completed", Completion=c.Completion(confirmed) }));
        using var coordinator = Coordinator(c, source, progress);
        ZoneLifecycleRecoveryCheckpointRequest2Packet request = c.CheckpointRequest(previous, confirmed, ready);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, request));
        coordinator.Tick(); Assert.Single(progress.CheckpointRequests);
        coordinator.Tick(); coordinator.Tick();
        // The Confirmed checkpoint is followed by claims/complete, never by an Inspect.
        Assert.Empty(progress.InspectRequests);
        LifecycleRecoveryCompleteRequest complete = Assert.Single(progress.CompleteRequests);
        Assert.Equal(9, complete.ExpectedClaim.ClaimVersion);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(confirmed), complete.ConfirmedAuthorityRecord);
        Assert.True(complete.NoUnresolvedZoneObligationValidated);
        Assert.Equal(c.Owner.GatewayInstanceId, complete.CurrentRecoveryAuthority.GatewayInstanceId);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved, Assert.Single(coordinator.Snapshots).Phase);
        Assert.True(coordinator.TryCaptureCompletion(request.BootstrapAttemptId, out var observed));
        Assert.Equal(c.Completion(confirmed).ConfirmedSha256, observed!.Receipt.ConfirmedSha256);
        // The Zone's resend of the same Confirmed checkpoint is a duplicate, not a rejection, while the ack is in flight.
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate, coordinator.AcceptCheckpointRequest(c.Peer, request));

        Assert.True(coordinator.TryDequeueControl(out var first));
        var ack = Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(first!.Packet);
        Assert.Equal(9, ack.ClaimVersion);
        Assert.False(coordinator.TryDequeueControl(out _), "the completion result waits behind the acknowledgement");
        first.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var second));
        var result = Assert.IsType<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(second!.Packet);
        Assert.Equal(LifecycleRecoveryWireShape.CompletedClassification, result.Classification);
        Assert.Equal(confirmed.Correlations.RetirementId, result.RetirementId);
        Assert.Equal(9, result.ClaimVersion); Assert.Equal(confirmed.Generation, result.CurrentAuthorityGeneration);
        Assert.Equal(LifecycleRecoveryWireShape.CompletedClassification, result.SourceState); Assert.Equal(0, result.SourceFinalSequence);
        Assert.True(LifecycleRecoveryWireShape.TryValidate(result, LifecycleRecoveryWirePacketKind.LifecycleResultAck,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes));
        second.Complete(true);

        // The completed result is resent on the retry cadence a bounded number of times, then dropped: the Zone
        // releases the placement on receipt and this entry never hears from it again.
        int resends = 0;
        for (int i = 0; i < 20; i++)
        {
            c.Now = c.Now.AddSeconds(3);
            while (coordinator.TryDequeueControl(out var lease))
            {
                if (lease!.Packet is ZoneLifecycleRecoveryLifecycleResultAck2Packet again)
                { resends++; Assert.Equal(LifecycleRecoveryWireShape.CompletedClassification, again.Classification); }
                lease.Complete(true);
            }
        }
        Assert.Equal(5, resends);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved, Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void ZoneReconnectingAfterCompletionIsReboundBySameOwnerAndReceivesTheCompletedResultAgain()
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord ready = c.ReceiptReady, confirmed = c.Confirmed;
        LifecycleRecoveryClaimLease claim = c.Claim(confirmed, c.Owner, 2, 9);
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=claim }));
        progress.Complete.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Completed", Completion=c.Completion(confirmed) }));
        using var coordinator = Coordinator(c, source, progress);
        ZoneLifecycleRecoveryCheckpointRequest2Packet request = c.CheckpointRequest(c.Claim(ready, c.Owner, 2, 8), confirmed, ready);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, request));
        for (int i = 0; i < 3; i++) coordinator.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved, Assert.Single(coordinator.Snapshots).Phase);
        // The connection is severed before the acknowledgement or the result leave: nothing is offered for the old peer.
        object reconnected = source.Rebind(5, 8);
        Assert.False(coordinator.TryDequeueControl(out _));
        ZoneLifecycleClaimRecoveryOffer2Packet offer = c.ClaimOffer(claim, confirmed, ready, request.BootstrapAttemptId);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted, coordinator.AcceptClaimRecoveryOffer(reconnected, offer));
        Assert.Empty(progress.TakeoverRequests);
        Assert.Single(progress.CompleteRequests);
        Assert.True(coordinator.TryDequeueControl(out var first));
        var rebind = Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(first!.Packet);
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind, rebind.BindingKind);
        Assert.Equal(source.CurrentRegistration.RegistrationReference, rebind.ZoneRegistrationReference);
        Assert.False(coordinator.TryDequeueControl(out _), "the result waits behind the rebind");
        first.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var second));
        var result = Assert.IsType<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(second!.Packet);
        Assert.Equal(LifecycleRecoveryWireShape.CompletedClassification, result.Classification);
        Assert.Equal(source.CurrentRegistration.RegistrationReference, result.ZoneRegistrationReference);
        Assert.Equal(rebind.OwnerBindingRevision, result.OwnerBindingRevision);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate, coordinator.AcceptClaimRecoveryOffer(reconnected, offer));
    }

    [Fact]
    public void ZoneReconnectingWhileTheCompletionIsInFlightIsReboundAndReceivesTheCompletedResult()
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord ready = c.ReceiptReady, confirmed = c.Confirmed;
        LifecycleRecoveryClaimLease claim = c.Claim(confirmed, c.Owner, 2, 9);
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        var completing = new TaskCompletionSource<LifecycleRecoveryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=claim }));
        progress.Complete.Enqueue(completing.Task);
        // The database completed the claim while the reconnect offer was in flight: the takeover finds no claim.
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="RecoveryNotFound" }));
        progress.Completion.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Completed", Completion=c.Completion(confirmed) }));
        using var coordinator = Coordinator(c, source, progress);
        ZoneLifecycleRecoveryCheckpointRequest2Packet request = c.CheckpointRequest(c.Claim(ready, c.Owner, 2, 8), confirmed, ready);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, request));
        coordinator.Tick(); coordinator.Tick();
        Assert.Single(progress.CompleteRequests);
        object reconnected = source.Rebind(5, 8);
        ZoneLifecycleClaimRecoveryOffer2Packet offer = c.ClaimOffer(claim, confirmed, ready, request.BootstrapAttemptId);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted, coordinator.AcceptClaimRecoveryOffer(reconnected, offer));
        completing.SetResult(new LifecycleRecoveryResponse { Outcome="Completed", Completion=c.Completion(confirmed) });
        for (int i = 0; i < 4; i++) coordinator.Tick();
        Assert.Single(progress.TakeoverRequests); Assert.Single(progress.CompletionRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved, Assert.Single(coordinator.Snapshots).Phase);
        Assert.True(coordinator.TryDequeueControl(out var first));
        var rebind = Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(first!.Packet);
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind, rebind.BindingKind);
        Assert.Equal(source.CurrentRegistration.RegistrationReference, rebind.ZoneRegistrationReference);
        Assert.False(coordinator.TryDequeueControl(out _), "the result waits behind the rebind");
        first.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var second));
        var result = Assert.IsType<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(second!.Packet);
        Assert.Equal(LifecycleRecoveryWireShape.CompletedClassification, result.Classification);
        Assert.Equal(rebind.OwnerBindingRevision, result.OwnerBindingRevision);
        Assert.Equal(source.CurrentRegistration.RegistrationReference, result.ZoneRegistrationReference);
    }

    [Fact]
    public void RestartedZoneOfferingACompletedConfirmedRecordReceivesTheCompletionNoticeWithoutAClaim()
    {
        // The Zone was killed after its Confirmed checkpoint and the Gateway completed the claim; the restarted Zone
        // greets and offers the same Confirmed record, the database reports the recovery already completed, and the
        // completion query matches that exact record.
        Context c = Context.Create();
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryAlreadyCompleted")));
        progress.Completion.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Completed", Completion=c.Completion(c.Confirmed) }));
        using var coordinator = Coordinator(c, source, progress);
        ZoneLifecycleRecoveryBootstrapHello2Packet hello = c.Hello(c.Confirmed);
        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer, hello));
        Assert.True(coordinator.TryDequeueControl(out var greeting)); greeting!.Complete(true);
        ZoneLifecycleRecoveryOffer2Packet offer = c.Offer(current: c.Confirmed, previous: c.ReceiptReady);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted, coordinator.AcceptRecoveryOffer(c.Peer, offer));
        for (int i = 0; i < 5; i++) coordinator.Tick();
        Assert.Single(progress.LookupRequests); Assert.Empty(progress.CreateRequests); Assert.Single(progress.CompletionRequests);
        Assert.Empty(progress.CompleteRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved, Assert.Single(coordinator.Snapshots).Phase);
        Assert.True(coordinator.TryCaptureCompletion(offer.BootstrapAttemptId, out _));

        Assert.True(coordinator.TryDequeueControl(out var lease));
        var notice = Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(lease!.Packet);
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.RecoveryCompleted, notice.BindingKind);
        Assert.Equal(c.Confirmed.Correlations.RecoveryId, notice.RecoveryId);
        Assert.Equal(c.Confirmed.Generation, notice.CurrentAuthorityGeneration);
        Assert.Equal(Hash(ZoneLifecycleAuthorityCodec.Encode(c.Confirmed)), notice.CurrentAuthoritySha256);
        Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(offer, LifecycleRecoveryWirePacketKind.RecoveryOffer,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest));
        Assert.Equal(digest, notice.RequestSha256);
        Assert.False(notice.HasCurrentOrdinaryConsumer);
        Assert.True(LifecycleRecoveryWireShape.TryValidate(notice, LifecycleRecoveryWirePacketKind.OwnerBindingReply,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes));
        lease.Complete(true);
        Assert.False(coordinator.TryDequeueControl(out _), "no command follows a claimless completion");

        // The notice is resent on the cadence a bounded number of times and then dropped.
        int resends = 0;
        for (int i = 0; i < 20; i++)
        {
            c.Now = c.Now.AddSeconds(3);
            while (coordinator.TryDequeueControl(out var again)) { if (again!.Packet is ZoneLifecycleRecoveryOwnerBindingReply2Packet) resends++; again.Complete(true); }
        }
        Assert.Equal(5, resends);
    }

    [Fact]
    public void LostCompleteResponseIsResolvedByTheCompletionQueryBeforeTheResultIsSent()
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord ready = c.ReceiptReady, confirmed = c.Confirmed;
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=c.Claim(confirmed, c.Owner, 2, 9) }));
        progress.Complete.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="RecoveryNotFound" }));
        progress.Completion.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Completed", Completion=c.Completion(confirmed) }));
        using var coordinator = Coordinator(c, source, progress);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(c.Claim(ready, c.Owner, 2, 8), confirmed, ready)));
        for (int i = 0; i < 5; i++) coordinator.Tick();
        Assert.Single(progress.CompleteRequests);
        LifecycleRecoveryCompletionQueryRequest query = Assert.Single(progress.CompletionRequests);
        Assert.Equal(confirmed.Generation, query.ConfirmedGeneration);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved, Assert.Single(coordinator.Snapshots).Phase);
        Assert.True(coordinator.TryDequeueControl(out var first)); first!.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var second));
        Assert.Equal(LifecycleRecoveryWireShape.CompletedClassification,
            Assert.IsType<ZoneLifecycleRecoveryLifecycleResultAck2Packet>(second!.Packet).Classification);

        // A completion whose receipt names another record is not the Zone's completion: nothing is sent.
        Context other = Context.Create(seed: 20);
        FakeAuthoritySource otherSource = new(other); FakeProgress otherProgress = new();
        LifecycleRecoveryCompletionReceipt foreign = other.Completion(other.Confirmed); foreign.ConfirmedSha256 = Hash([9]);
        otherProgress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=other.Claim(other.Confirmed, other.Owner, 2, 9) }));
        otherProgress.Complete.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Completed", Completion=foreign }));
        using var rejecting = Coordinator(other, otherSource, otherProgress);
        Assert.True(rejecting.TryAcceptCheckpointRequest(other.Peer, other.CheckpointRequest(other.Claim(other.ReceiptReady, other.Owner, 2, 8), other.Confirmed, other.ReceiptReady)));
        for (int i = 0; i < 5; i++) rejecting.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired, Assert.Single(rejecting.Snapshots).Phase);
        Assert.True(rejecting.TryDequeueControl(out var onlyAck)); Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(onlyAck!.Packet); onlyAck.Complete(true);
        Assert.False(rejecting.TryDequeueControl(out _));
    }

    [Fact]
    public void ActiveClaimWithoutIntentInspectsAndQueuesOneStableCloseBeginThatALaterCheckpointClears()
    {
        Context c = Context.Create();
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        LifecycleRecoveryClaimLease created = c.Claim(c.Recovery, c.Owner, 1, 1);
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=created }));
        progress.Inspect.Enqueue(Task.FromResult(new LifecycleRecoveryLifecycleResponse { Outcome="Ok", Classification="Active", SourceState="Active" }));
        using var coordinator = Coordinator(c, source, progress);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer, c.Offer()));
        for (int i = 0; i < 4; i++) coordinator.Tick();
        Assert.Single(progress.CreateRequests); Assert.Single(progress.InspectRequests); Assert.Empty(progress.AdvanceRequests);
        Assert.True(coordinator.TryDequeueControl(out var ackLease));
        Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(ackLease!.Packet);
        ackLease.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var commandLease));
        var begin = Assert.IsType<ZoneLifecycleRecoveryCloseBegin2Packet>(commandLease!.Packet);
        Assert.Equal(LifecycleRecoveryWireShape.ActiveClassification, begin.Classification);
        Assert.NotEqual(Guid.Empty, Guid.Parse(begin.RetirementId));
        Assert.Equal(created.ClaimVersion, begin.ClaimVersion); Assert.Equal(c.Recovery.Generation, begin.CurrentAuthorityGeneration);
        Assert.True(LifecycleRecoveryWireShape.TryValidate(begin, LifecycleRecoveryWirePacketKind.RecoveryCloseBegin,
            ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes));
        commandLease.Complete(true);
        Assert.False(commandLease.IsCurrent);

        // Resending after the cadence carries the same RetirementId; a replacement Gateway would resume it from the Zone echo.
        Assert.False(coordinator.TryDequeueControl(out _));

        // The Zone's next checkpoint (the DrainIntent it wrote) replaces both the acknowledgement and the command.
        ZoneLifecycleAuthorityRecord drainIntent = new(3, c.Recovery.Role, ZoneLifecycleAuthorityPhase.DrainIntent, c.Recovery.PermitPhase,
            ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose, c.C2,
            new ZoneLifecycleOriginalLease(c.C2.PlacementIdentity(), ZoneLifecycleLeaseMode.Active, 1),
            new ZoneLifecycleOutboxSnapshot(c.C2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1),
            new ZoneLifecycleCorrelations(c.Recovery.Correlations.RecoveryId, begin.RetirementId));
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=c.Claim(drainIntent, c.Owner, 1, 2) }));
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(created, drainIntent, c.Recovery)));
        coordinator.Tick(); coordinator.Tick();
        Assert.Single(progress.CheckpointRequests);
        Assert.True(coordinator.TryDequeueControl(out var checkpointAck));
        Assert.IsType<ZoneLifecycleRecoveryCheckpointAck2Packet>(checkpointAck!.Packet);
        checkpointAck.Complete(true);
        Assert.False(coordinator.TryDequeueControl(out _), "no stale Close begin survives the Zone's next request");
        Assert.Single(progress.InspectRequests);
    }

    [Theory]
    [InlineData("RecoveryConflict", "MissingCloseResult")]
    [InlineData("Ok", "MissingCloseResult")]
    [InlineData("RecoveryRequired", "RecoveryRequired")]
    public void UnrecordableLifecycleInspectionRetainsTheEntryWithoutAnyCommand(string outcome, string classification)
    {
        Context c = Context.Create();
        ZoneLifecycleAuthorityRecord intent = c.LifecycleIntent, ready = c.DrainReady;
        FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Checkpoint.Enqueue(Task.FromResult(new LifecycleRecoveryResponse { Outcome="Ok", Claim=c.Claim(intent, c.Owner, 2, 7) }));
        progress.Inspect.Enqueue(Task.FromResult(new LifecycleRecoveryLifecycleResponse { Outcome=outcome, Classification=classification }));
        using var coordinator = Coordinator(c, source, progress);
        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer, c.CheckpointRequest(c.Claim(ready, c.Owner, 2, 6), intent, ready)));
        for (int i = 0; i < 4; i++) coordinator.Tick();
        Assert.Single(progress.InspectRequests); Assert.Empty(progress.AdvanceRequests);
        Assert.True(coordinator.TryDequeueControl(out var ackLease)); ackLease!.Complete(true);
        Assert.False(coordinator.TryDequeueControl(out _), "a conflict or missing result never becomes a Zone command");
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired, Assert.Single(coordinator.Snapshots).Phase);
        Assert.Equal(1, coordinator.Count);
    }

    [Fact]
    public void StrictNewCheckpointUsesCurrentReplayBeforeTheExactStaleFallback()
    {
        Context c=Context.Create();GatewayLifecycleRecoveryRoutingOwner oldOwner=new("gateway-old",7);
        LifecycleRecoveryClaimLease oldClaim=c.Claim(c.Recovery,oldOwner,2,4);
        FakeAuthoritySource source=new(c){Owner=c.Owner};FakeProgress progress=new();
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse{Outcome="StaleClaim"}));
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Checkpoint,c.Owner,3,5)}));
        using var coordinator=Coordinator(c,source,progress);

        Assert.True(coordinator.TryAcceptCheckpointRequest(c.Peer,c.CheckpointRequest(oldClaim)));
        coordinator.Tick();coordinator.Tick();
        Assert.Equal(2,progress.TakeoverRequests.Count);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(c.Checkpoint),progress.TakeoverRequests[0].OldAuthorityRecord);
        Assert.Equal(ZoneLifecycleAuthorityCodec.Encode(c.Recovery),progress.TakeoverRequests[1].OldAuthorityRecord);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        Assert.IsType<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(outbound!.Packet);
    }

    [Fact]
    public void PeerLossDuringKnownClaimAwaitIgnoresTheOldCallbackAndRestartsOnCurrentAuthority()
    {
        Context c=Context.Create();GatewayLifecycleRecoveryRoutingOwner oldOwner=new("gateway-old",7);
        LifecycleRecoveryClaimLease oldClaim=c.Claim(c.Recovery,oldOwner,3,4);
        FakeAuthoritySource source=new(c){Owner=oldOwner};FakeProgress progress=new();
        var oldResult=new TaskCompletionSource<LifecycleRecoveryResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Takeover.Enqueue(oldResult.Task);
        using var coordinator=Coordinator(c,source,progress);
        ZoneLifecycleClaimRecoveryOffer2Packet offer=c.ClaimOffer(oldClaim);
        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(c.Peer,offer));

        object currentPeer=source.Rebind(3,4);source.Owner=c.Owner;
        progress.Takeover.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,4,5)}));
        ZoneLifecycleClaimRecoveryOffer2Packet conflict=c.ClaimOffer(oldClaim);
        conflict.ZoneRegistrationReference=Id(97);
        Assert.False(coordinator.TryAcceptClaimRecoveryOffer(currentPeer,conflict));
        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(currentPeer,offer));coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        Assert.IsType<ZoneLifecycleRecoveryTakeoverClaimAck2Packet>(outbound!.Packet);
        oldResult.SetResult(new LifecycleRecoveryResponse{Outcome="RecoveryConflict"});coordinator.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.SuccessAckPending,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void StaleAwaitedCompletionRetainsForRebindWhileDefinitiveFailureStopsTheAttempt()
    {
        Context c = Context.Create(); FakeAuthoritySource source = new(c); FakeProgress progress = new();
        var pending = new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Lookup.Enqueue(pending.Task);
        using var coordinator = Coordinator(c, source, progress);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer, c.Offer()));
        source.RegistrationCurrent = false;
        pending.SetResult(c.Lookup("Ok")); coordinator.Tick();
        Assert.Empty(progress.CreateRequests); Assert.False(coordinator.TryDequeueControl(out _));
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight,
            Assert.Single(coordinator.Snapshots).Phase);

        source.RegistrationCurrent=true;
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,1,1)}));
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        coordinator.Tick();coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var resumed));
        Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(resumed!.Packet);

        progress = new FakeProgress();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var conflict = Coordinator(c, source, progress);
        Assert.True(conflict.TryAcceptRecoveryOffer(c.Peer, c.Offer(attemptId:Id(91))));
        conflict.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(conflict.Snapshots).Phase);
        Assert.False(conflict.TryDequeueControl(out _));
    }

    [Theory]
    [InlineData("registration")]
    [InlineData("lease")]
    [InlineData("routing")]
    public void EveryAwaitCompletionRechecksTheCurrentAuthority(string lostAuthority)
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        var pending=new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Lookup.Enqueue(pending.Task);
        using var coordinator=Coordinator(c,source,progress);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        if(lostAuthority=="registration")source.RegistrationCurrent=false;
        else if(lostAuthority=="lease")source.LeaseCurrent=false;
        else source.RoutingCurrent=false;
        pending.SetResult(c.Lookup("Ok"));coordinator.Tick();

        Assert.Empty(progress.CreateRequests);Assert.False(coordinator.TryDequeueControl(out _));
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void RetryableProgressAndControlBackpressureRetainOneChargeAndFrozenRequest()
    {
        Context c = Context.Create(); FakeAuthoritySource source = new(c); FakeProgress progress = new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Busy")));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Unavailable")));
        DateTimeOffset now=c.Now;
        using var coordinator = new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,new FakeLeaseValidator(),new(1,1),()=>now);
        ZoneLifecycleRecoveryOffer2Packet offer=c.Offer();
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,offer));
        coordinator.Tick(); Assert.Single(progress.LookupRequests);
        now=now.AddMilliseconds(100); coordinator.Tick(); coordinator.Tick();
        Assert.Equal(2,progress.LookupRequests.Count); Assert.Equal(1,coordinator.Count);
        Assert.False(coordinator.TryDequeueControl(out _));

        using var helloCoordinator = new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),new FakeProgress(),new FakeLeaseValidator(),new(1,1),()=>now);
        Assert.True(helloCoordinator.TryAcceptBootstrapHello(c.Peer,c.Hello()));
        Assert.True(helloCoordinator.TryDequeueControl(out var first)); first!.Complete(false);
        string originalDigest=((ZoneLifecycleRecoveryOwnerBindingReply2Packet)first.Packet).RequestSha256;
        ((ZoneLifecycleRecoveryOwnerBindingReply2Packet)first.Packet).RequestSha256=Hash([9]);
        Assert.Equal(1,helloCoordinator.Count);
        Assert.False(helloCoordinator.TryDequeueControl(out _));
        now=now.AddMilliseconds(100);
        Assert.True(helloCoordinator.TryDequeueControl(out var retry));
        Assert.Equal(originalDigest,((ZoneLifecycleRecoveryOwnerBindingReply2Packet)retry!.Packet).RequestSha256);
    }

    [Fact]
    public void InvalidLeaseWaitsForAnExactStrictProofRefreshBeforeReissuingProgress()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("InvalidLease")));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,1,1)}));
        DateTimeOffset now=c.Now;
        using var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,new FakeLeaseValidator(),new(2,2),()=>now);
        ZoneLifecycleRecoveryOffer2Packet original=c.Offer();
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,original));coordinator.Tick();

        now=now.AddSeconds(10);coordinator.Tick();
        Assert.Single(progress.LookupRequests);Assert.Empty(progress.CreateRequests);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,original));coordinator.Tick();
        Assert.Single(progress.LookupRequests);

        ZoneLifecycleRecoveryOffer2Packet refreshed=c.Offer();
        refreshed.ProofRevision=2;refreshed.RecoveryLeaseExpiresUnixMilliseconds+=10_000;
        source.CurrentLease=source.CurrentLease with
        {ExpiresUnixMilliseconds=refreshed.RecoveryLeaseExpiresUnixMilliseconds};
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,refreshed));
        coordinator.Tick();coordinator.Tick();
        Assert.Equal(2,progress.LookupRequests.Count);Assert.Single(progress.CreateRequests);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        Assert.Equal(2,Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(outbound!.Packet).ProofRevision);
    }

    [Fact]
    public void StrictProofRefreshRebuildsAckWithoutRepeatingProgressMutation()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,1,1)}));
        using var coordinator=Coordinator(c,source,progress);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        coordinator.Tick();coordinator.Tick();
        Assert.True(coordinator.TryDequeueControl(out var original));original!.Complete(true);

        ZoneLifecycleRecoveryOffer2Packet refreshed=c.Offer();
        refreshed.ProofRevision=2;
        refreshed.RecoveryLeaseExpiresUnixMilliseconds+=10_000;
        source.CurrentLease=source.CurrentLease with
        {ExpiresUnixMilliseconds=refreshed.RecoveryLeaseExpiresUnixMilliseconds};
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,refreshed));
        Assert.Single(progress.LookupRequests);Assert.Single(progress.CreateRequests);
        Assert.True(coordinator.TryDequeueControl(out var replay));
        var ack=Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(replay!.Packet);
        Assert.Equal(2,ack.ProofRevision);Assert.Equal(1,ack.ClaimVersion);
    }

    [Fact]
    public void PreClaimOwnerLossUsesAuthorizedLookupToBindNewOwnerWithoutSecondCharge()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        GatewayLifecycleRecoveryRoutingOwner old=new("gateway-old",7);source.Owner=old;
        var firstLookup=new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        progress.Lookup.Enqueue(firstLookup.Task);progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Ok")));
        progress.Create.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {Outcome="Ok",Claim=c.Claim(c.Recovery,c.Owner,1,1)}));
        using var coordinator=Coordinator(c,source,progress,1,1);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer(owner:old)));
        source.Owner=c.Owner;
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer(owner:old)));
        coordinator.Tick();
        Assert.Equal(2,progress.LookupRequests.Count);Assert.Empty(progress.CreateRequests);
        Assert.True(coordinator.TryDequeueControl(out var outbound));
        var reply=Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(outbound!.Packet);
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.PreClaimRebind,reply.BindingKind);
        Assert.Equal(2,reply.OwnerBindingRevision);Assert.True(reply.HasCurrentOrdinaryConsumer);
        Assert.Equal(c.Owner.GatewayInstanceId,reply.GatewayInstanceId);Assert.Equal(1,coordinator.Count);

        ZoneLifecycleRecoveryOffer2Packet rebound=c.Offer(owner:c.Owner);
        rebound.OwnerBindingRevision=reply.OwnerBindingRevision;
        rebound.ZoneRegistrationReference=reply.ZoneRegistrationReference;
        rebound.ZoneConnectionAttempt=reply.ZoneConnectionAttempt;
        rebound.GatewayHostGeneration=reply.GatewayHostGeneration;
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,rebound));coordinator.Tick();
        Assert.Single(progress.LookupRequests.Skip(1));Assert.Single(progress.CreateRequests);
        Assert.True(coordinator.TryDequeueControl(out var create));
        Assert.IsType<ZoneLifecycleRecoveryCreateClaimAck2Packet>(create!.Packet);
        firstLookup.SetResult(c.Lookup("Ok"));coordinator.Tick();
        Assert.Single(progress.CreateRequests);
    }

    [Fact]
    public void PerZoneBoundRejectsBeforeSecondRequestAndNeverEvicts()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>().Task);
        using var coordinator=Coordinator(c,source,progress,1,2);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer(attemptId:Id(70))));
        Assert.False(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer(attemptId:Id(71))));
        Assert.Equal(1,coordinator.Count);
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer(attemptId:Id(70))));
        Assert.Single(progress.LookupRequests);
    }

    [Fact]
    public void ProgressTransportCapacityDoesNotCreateAHiddenFortyEightEntryCoordinatorLimit()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        for(int i=0;i<49;i++)progress.Lookup.Enqueue(Task.FromResult(c.Lookup("Busy")));
        using var coordinator=Coordinator(c,source,progress,64,1);
        for(int i=0;i<49;i++)
            Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer(attemptId:Id(1000+i))));

        Assert.Equal(49,coordinator.Count);Assert.Equal(49,progress.LookupRequests.Count);
        coordinator.Tick();Assert.Equal(49,coordinator.Count);
        Assert.All(coordinator.Snapshots,s=>Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.Offer,s.Phase));
    }

    [Fact]
    public void ControlDeliveryIsRoundRobinAndQueueAcceptanceNeverReleasesAnEntry()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        using var coordinator=Coordinator(c,source,progress,2,1);
        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer,c.Hello(attemptId:Id(31))));
        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer,c.Hello(attemptId:Id(32))));

        Assert.True(coordinator.TryDequeueControl(out var first));first!.Complete(true);
        Assert.True(coordinator.TryDequeueControl(out var second));second!.Complete(true);
        Assert.NotEqual(((ZoneLifecycleRecoveryOwnerBindingReply2Packet)first.Packet).BootstrapAttemptId,
            ((ZoneLifecycleRecoveryOwnerBindingReply2Packet)second.Packet).BootstrapAttemptId);
        Assert.Equal(2,coordinator.Count);
        Assert.False(coordinator.TryDequeueControl(out _));
    }

    [Fact]
    public void CapturedControlLeaseBecomesUnsendableWhenAnyCurrentAuthorityFenceIsLost()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        using var coordinator=Coordinator(c,source,progress);
        Assert.True(coordinator.TryAcceptBootstrapHello(c.Peer,c.Hello()));
        Assert.True(coordinator.TryDequeueControl(out var outbound));Assert.True(outbound!.IsCurrent);
        source.RoutingCurrent=false;
        Assert.False(outbound.IsCurrent);outbound.Complete(true);
        Assert.Equal(1,coordinator.Count);Assert.False(coordinator.TryDequeueControl(out _));
    }

    [Fact]
    public void GlobalZoneBoundRejectsBeforeCopyOrProgressAndNeverEvicts()
    {
        Context first = Context.Create();
        Context second = Context.Create(100);
        Context third = Context.Create(200);
        FakeAuthoritySource source = new(first);
        source.Add(second);
        source.Add(third);
        FakeProgress progress = new();
        progress.Lookup.Enqueue(new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>().Task);
        progress.Lookup.Enqueue(new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>().Task);
        using var coordinator = new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source, () => first.Now), progress,new FakeLeaseValidator(),
            new GatewayLifecycleRecoveryBootstrapOptions(1, 2), () => first.Now);

        Assert.True(coordinator.TryAcceptRecoveryOffer(first.Peer, first.Offer()));
        Assert.True(coordinator.TryAcceptRecoveryOffer(second.Peer, second.Offer()));
        ZoneLifecycleRecoveryOffer2Packet rejected = third.Offer();
        Assert.False(coordinator.TryAcceptRecoveryOffer(third.Peer, rejected));
        rejected.CurrentAuthorityBase64 = "mutated-after-rejection";

        Assert.Equal(2, coordinator.Count);
        Assert.Equal(2, progress.LookupRequests.Count);
        Assert.True(coordinator.TryAcceptRecoveryOffer(first.Peer, first.Offer()));
        Assert.True(coordinator.TryAcceptRecoveryOffer(second.Peer, second.Offer()));
        Assert.Equal(2, progress.LookupRequests.Count);
    }

    [Fact]
    public void CompletionRequiresTheExactConfirmedReceiptAndAnswersTheOfferWithTheCompletionNotice()
    {
        Context c = Context.Create();
        FakeAuthoritySource source = new(c);
        FakeProgress progress = new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryAlreadyCompleted")));
        LifecycleRecoveryCompletionReceipt mismatched = c.Completion(c.Confirmed);
        mismatched.ConfirmedSha256 = Hash([1]);
        progress.Completion.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {
            Outcome = "Completed",
            Completion = mismatched,
        }));
        using var invalid = Coordinator(c, source, progress);

        Assert.True(invalid.TryAcceptRecoveryOffer(c.Peer, c.Offer(current: c.Confirmed)));
        invalid.Tick();
        invalid.Tick();
        Assert.Single(progress.CompletionRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(invalid.Snapshots).Phase);
        Assert.False(invalid.TryDequeueControl(out _));

        progress = new FakeProgress();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryAlreadyCompleted")));
        progress.Completion.Enqueue(Task.FromResult(new LifecycleRecoveryResponse
        {
            Outcome = "Completed",
            Completion = c.Completion(c.Confirmed),
        }));
        using var exact = Coordinator(c, source, progress);
        Assert.True(exact.TryAcceptRecoveryOffer(c.Peer, c.Offer(current: c.Confirmed)));
        exact.Tick();
        exact.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.CompletionObserved,
            Assert.Single(exact.Snapshots).Phase);
        // The exact completion is not a claim: no claim acknowledgement, only the completion notice for the offer.
        Assert.True(exact.TryDequeueControl(out var noticeLease));
        Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.RecoveryCompleted,
            Assert.IsType<ZoneLifecycleRecoveryOwnerBindingReply2Packet>(noticeLease!.Packet).BindingKind);
        noticeLease.Complete(true);
        Assert.False(exact.TryDequeueControl(out _));
        Assert.True(exact.TryCaptureCompletion(c.Offer(current:c.Confirmed).BootstrapAttemptId,out var observed));
        Assert.Equal(c.Completion(c.Confirmed).ConfirmedSha256,observed!.Receipt.ConfirmedSha256);
        LifecycleRecoveryCompletionReceipt callerCopy=observed.Receipt;
        callerCopy.ConfirmedSha256=Hash([2]);
        Assert.True(exact.TryCaptureCompletion(observed.AttemptId,out var retained));
        Assert.Equal(c.Completion(c.Confirmed).ConfirmedSha256,retained!.Receipt.ConfirmedSha256);
    }

    [Fact]
    public void RecoveryRequiredCannotBeRevivedByAPeerOrOwnerChange()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=Coordinator(c,source,progress);
        ZoneLifecycleRecoveryOffer2Packet offer=c.Offer();
        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,offer));coordinator.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);

        source.Owner=new GatewayLifecycleRecoveryRoutingOwner("gateway-next",30);
        object peer=source.Rebind(6,7);
        Assert.False(coordinator.TryAcceptRecoveryOffer(peer,offer));
        Assert.Single(progress.LookupRequests);Assert.False(coordinator.TryDequeueControl(out _));
    }

    [Fact]
    public void OwnerRevisionOverflowRetainsTheEntryWithoutCallingProgressOrEmittingAnAck()
    {
        Context c=Context.Create();GatewayLifecycleRecoveryRoutingOwner oldOwner=new("gateway-old",7);
        LifecycleRecoveryClaimLease oldClaim=c.Claim(c.Recovery,oldOwner,3,4);
        FakeAuthoritySource source=new(c);FakeProgress progress=new();
        ZoneLifecycleClaimRecoveryOffer2Packet offer=c.ClaimOffer(oldClaim);
        offer.OwnerBindingRevision=long.MaxValue;
        using var coordinator=Coordinator(c,source,progress);

        Assert.True(coordinator.TryAcceptClaimRecoveryOffer(c.Peer,offer));
        Assert.Empty(progress.TakeoverRequests);Assert.False(coordinator.TryDequeueControl(out _));
        Assert.Equal(1,coordinator.Count);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void ProofRevisionOverflowRetainsTheEntryAsRecoveryRequiredAfterInvalidLease()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("InvalidLease")));
        ZoneLifecycleRecoveryOffer2Packet offer=c.Offer();
        offer.ProofRevision=long.MaxValue;
        using var coordinator=Coordinator(c,source,progress);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,offer));coordinator.Tick();

        Assert.Single(progress.LookupRequests);Assert.False(coordinator.TryDequeueControl(out _));
        Assert.Equal(1,coordinator.Count);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void ProgressResultWaitsForAFreshPostValidationAndIsNeverReissued()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        DateTimeOffset now=c.Now;
        var pre=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases=new FakeLeaseValidator();
        leases.Results.Enqueue(pre.Task);
        leases.Results.Enqueue(Task.FromResult(false));
        leases.Results.Enqueue(Task.FromResult(true));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,leases,new(2,2),()=>now);

        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted,
            coordinator.AcceptRecoveryOffer(c.Peer,c.Offer()));
        Assert.Empty(progress.LookupRequests);
        pre.SetResult(true);coordinator.Tick();
        Assert.Single(progress.LookupRequests);

        coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight,
            Assert.Single(coordinator.Snapshots).Phase);

        now=now.AddMilliseconds(100);coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(3,leases.Requests.Count);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
        Assert.All(leases.Requests,lease=>Assert.Equal(c.Lease,lease));
    }

    [Fact]
    public void FailedPreValidationRetriesOnlyValidationBeforeTheFirstProgressCall()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        DateTimeOffset now=c.Now;var leases=new FakeLeaseValidator();
        leases.Results.Enqueue(Task.FromResult(false));
        leases.Results.Enqueue(Task.FromResult(true));
        leases.Results.Enqueue(Task.FromResult(true));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,leases,new(2,2),()=>now);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        Assert.Empty(progress.LookupRequests);
        coordinator.Tick();Assert.Empty(progress.LookupRequests);
        now=now.AddMilliseconds(100);coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        coordinator.Tick();
        Assert.Single(progress.LookupRequests);Assert.Equal(3,leases.Requests.Count);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void CurrentAuthorityLossAfterPreValidationDefersTheProgressCall()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        DateTimeOffset now=c.Now;
        var first=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases=new FakeLeaseValidator();leases.Results.Enqueue(first.Task);
        leases.Results.Enqueue(Task.FromResult(true));leases.Results.Enqueue(Task.FromResult(true));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,leases,new(2,2),()=>now);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        source.RegistrationCurrent=false;first.SetResult(true);coordinator.Tick();
        Assert.Empty(progress.LookupRequests);
        source.RegistrationCurrent=true;now=now.AddMilliseconds(100);coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        coordinator.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void PostValidationAlsoRechecksCurrentAuthorityBeforeApplyingTheRetainedResult()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        DateTimeOffset now=c.Now;
        var post=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases=new FakeLeaseValidator();
        leases.Results.Enqueue(Task.FromResult(true));
        leases.Results.Enqueue(post.Task);
        leases.Results.Enqueue(Task.FromResult(true));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,leases,new(2,2),()=>now);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        coordinator.Tick();
        source.RoutingCurrent=false;post.SetResult(true);coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight,
            Assert.Single(coordinator.Snapshots).Phase);

        source.RoutingCurrent=true;now=now.AddMilliseconds(100);coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void AuthorityLossBetweenSuccessfulPostValidationAndApplyRetainsTheResult()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        DateTimeOffset now=c.Now;var leases=new FakeLeaseValidator();
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>now),progress,leases,new(2,2),()=>now);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        source.RoutingCheckResults.Enqueue(true);
        source.RoutingCheckResults.Enqueue(false);
        coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.ProgressInFlight,
            Assert.Single(coordinator.Snapshots).Phase);

        now=now.AddMilliseconds(100);coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(3,leases.Requests.Count);
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);
    }

    [Fact]
    public void TypedIngressSeparatesDuplicatesCapacityAuthorityRetryAndInvalidPackets()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        progress.Lookup.Enqueue(new TaskCompletionSource<LifecycleRecoveryCurrentConsumerLookupResponse>().Task);
        using var coordinator=Coordinator(c,source,progress,1,1);
        ZoneLifecycleRecoveryOffer2Packet exact=c.Offer();

        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted,
            coordinator.AcceptRecoveryOffer(c.Peer,exact));
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Duplicate,
            coordinator.AcceptRecoveryOffer(c.Peer,c.Offer()));
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority,
            coordinator.AcceptRecoveryOffer(c.Peer,c.Offer(attemptId:Id(99))));

        ZoneLifecycleRecoveryOffer2Packet invalid=c.Offer();invalid.RecoveryId=Id(88);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.RejectedInvalid,
            coordinator.AcceptRecoveryOffer(c.Peer,invalid));

        Context other=Context.Create(100);FakeAuthoritySource unavailableSource=new(other)
        {RegistrationCurrent=false};FakeProgress unavailableProgress=new();
        using var unavailable=Coordinator(other,unavailableSource,unavailableProgress);
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.RetryCurrentAuthority,
            unavailable.AcceptRecoveryOffer(other.Peer,other.Offer()));
        Assert.Empty(unavailableProgress.LookupRequests);
    }

    [Fact]
    public void FactoryDiagnosticsRejectPacketContradictionsForEveryIngressKind()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);
        var factory=new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>c.Now);

        ZoneLifecycleRecoveryBootstrapHello2Packet hello=c.Hello();hello.CurrentAuthorityBase64="AA==";
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid,
            factory.VerifyHello(c.Peer,hello,out _));
        ZoneLifecycleRecoveryOffer2Packet offer=c.Offer();offer.RecoveryId=Id(90);
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid,
            factory.VerifyRecoveryOffer(c.Peer,offer,out _));
        LifecycleRecoveryClaimLease claim=c.Claim(c.Recovery,c.Owner,1,1);
        ZoneLifecycleClaimRecoveryOffer2Packet claimOffer=c.ClaimOffer(claim);claimOffer.ClaimSidecarSha256=Hash([3]);
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid,
            factory.VerifyClaimRecoveryOffer(c.Peer,claimOffer,out _));
        ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint=c.CheckpointRequest(claim);
        checkpoint.ClaimSidecarSha256=Hash([4]);
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RejectedInvalid,
            factory.VerifyCheckpointRequest(c.Peer,checkpoint,out _));

        source.RegistrationCurrent=false;
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority,
            factory.VerifyHello(c.Peer,c.Hello(),out _));
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority,
            factory.VerifyRecoveryOffer(c.Peer,c.Offer(),out _));
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority,
            factory.VerifyClaimRecoveryOffer(c.Peer,c.ClaimOffer(claim),out _));
        Assert.Equal(GatewayLifecycleRecoveryAuthorityVerification.RetryCurrentAuthority,
            factory.VerifyCheckpointRequest(c.Peer,c.CheckpointRequest(claim),out _));
    }

    [Fact]
    public void ProofRefreshInvalidatesAnOlderLeaseValidationWithoutRepeatingProgress()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        var oldValidation=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leases=new FakeLeaseValidator();leases.Results.Enqueue(oldValidation.Task);
        leases.Results.Enqueue(Task.FromResult(true));leases.Results.Enqueue(Task.FromResult(true));
        progress.Lookup.Enqueue(Task.FromResult(c.Lookup("RecoveryConflict")));
        using var coordinator=Coordinator(c,source,progress,leases:leases);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        Assert.Empty(progress.LookupRequests);
        ZoneLifecycleRecoveryOffer2Packet refreshed=c.Offer();
        refreshed.ProofRevision=2;refreshed.RecoveryLeaseExpiresUnixMilliseconds+=10_000;
        source.CurrentLease=source.CurrentLease with
        {ExpiresUnixMilliseconds=refreshed.RecoveryLeaseExpiresUnixMilliseconds};
        Assert.Equal(GatewayLifecycleRecoveryIngressOutcome.Accepted,
            coordinator.AcceptRecoveryOffer(c.Peer,refreshed));
        Assert.Single(progress.LookupRequests);
        coordinator.Tick();
        Assert.Equal(GatewayLifecycleRecoveryBootstrapPhase.RecoveryRequired,
            Assert.Single(coordinator.Snapshots).Phase);

        oldValidation.SetResult(true);coordinator.Tick();
        Assert.Single(progress.LookupRequests);
        Assert.Equal(3,leases.Requests.Count);
        Assert.Equal(refreshed.RecoveryLeaseExpiresUnixMilliseconds,
            leases.Requests[1].ExpiresUnixMilliseconds);
    }

    [Fact]
    public async Task DisposeCancelsAndObservesAnInFlightLeaseValidation()
    {
        Context c=Context.Create();FakeAuthoritySource source=new(c);FakeProgress progress=new();
        var leases=new CancelableLeaseValidator();
        var coordinator=new GatewayLifecycleRecoveryBootstrapCoordinator(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>c.Now),progress,leases,new(2,2),()=>c.Now);

        Assert.True(coordinator.TryAcceptRecoveryOffer(c.Peer,c.Offer()));
        await leases.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        coordinator.Dispose();
        await leases.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        coordinator.Tick();
        Assert.Empty(progress.LookupRequests);Assert.Equal(0,coordinator.Count);
    }

    private static GatewayLifecycleRecoveryBootstrapCoordinator Coordinator(Context c,
        FakeAuthoritySource source,FakeProgress progress,int perZone=2,int zones=2,
        FakeLeaseValidator? leases=null)=>new(
            new GatewayLifecycleRecoveryVerifiedAuthorityFactory(source,()=>c.Now),progress,leases??new FakeLeaseValidator(),
            new GatewayLifecycleRecoveryBootstrapOptions(perZone,zones),()=>c.Now);

    private sealed class FakeLeaseValidator : IGatewayLifecycleRecoveryLeaseValidator
    {
        internal Queue<Task<bool>> Results { get; }=[];
        internal List<GatewayLifecycleRecoveryLease> Requests { get; }=[];
        public Task<bool> ValidateAsync(GatewayLifecycleRecoveryLease lease,CancellationToken cancellationToken)
        {
            Requests.Add(lease);
            return Results.Count==0?Task.FromResult(true):Results.Dequeue();
        }
    }

    private sealed class CancelableLeaseValidator : IGatewayLifecycleRecoveryLeaseValidator
    {
        internal TaskCompletionSource Started { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<bool> ValidateAsync(GatewayLifecycleRecoveryLease lease,CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan,cancellationToken);return true; }
            catch(OperationCanceledException) { Cancelled.TrySetResult();throw; }
        }
    }

    private sealed class FakeAuthoritySource(Context context) : IGatewayLifecycleRecoveryAuthoritySource
    {
        private readonly List<Context> _additional=[];
        internal bool RegistrationCurrent=true,LeaseCurrent=true,RoutingCurrent=true;
        internal Queue<bool> RoutingCheckResults { get; }=[];
        internal GatewayLifecycleRecoveryRoutingOwner Owner=context.Owner;
        internal GatewayLifecycleRecoveryLease CurrentLease=context.Lease;
        internal object CurrentPeer=context.Peer;
        internal GatewayLifecycleRecoveryZoneRegistration CurrentRegistration=context.Registration;
        internal void Add(Context value)=>_additional.Add(value);
        internal object Rebind(long attempt=2,long hostGeneration=2,long? zoneGeneration=null)
        {
            CurrentPeer=new object();
            CurrentRegistration=context.Registration with
            {Peer=CurrentPeer,RegistrationReference=IdN((int)(100+attempt)),ConnectionAttempt=attempt,
                GatewayHostGeneration=hostGeneration,
                ZoneGeneration=zoneGeneration??CurrentRegistration.ZoneGeneration};
            RegistrationCurrent=true;
            return CurrentPeer;
        }
        public bool TryCaptureCurrentRegistration(object peer,out GatewayLifecycleRecoveryZoneRegistration registration)
        {
            if(ReferenceEquals(peer,CurrentPeer)){registration=CurrentRegistration;return RegistrationCurrent;}
            Context? current=_additional.FirstOrDefault(c=>ReferenceEquals(peer,c.Peer));
            registration=current?.Registration??CurrentRegistration;
            return current is not null&&RegistrationCurrent;
        }
        public bool IsCurrentRegistration(GatewayLifecycleRecoveryZoneRegistration registration)=>
            RegistrationCurrent&&(registration==CurrentRegistration||_additional.Any(c=>registration==c.Registration));
        public bool IsCurrentRecoveryLease(GatewayLifecycleRecoveryLease lease)=>LeaseCurrent&&
            (lease==CurrentLease||_additional.Any(c=>lease==c.Lease));
        public bool TryAcquireRoutingOwner(string authSessionId,int numericZoneId,out GatewayLifecycleRecoveryRoutingOwner owner)
        {owner=Owner;return RoutingCurrent&&All().Any(c=>authSessionId==c.C2.AuthSessionId&&numericZoneId==c.Registration.NumericZoneId);}
        public bool IsCurrentRoutingOwner(string authSessionId,GatewayLifecycleRecoveryRoutingOwner owner)=>
            (RoutingCheckResults.Count==0?RoutingCurrent:RoutingCheckResults.Dequeue())&&
            All().Any(c=>authSessionId==c.C2.AuthSessionId)&&owner==Owner;
        private IEnumerable<Context> All(){yield return context;foreach(Context c in _additional)yield return c;}
    }

    private sealed class FakeProgress : IGatewayLifecycleRecoveryProgressTransport
    {
        internal Queue<Task<LifecycleRecoveryCurrentConsumerLookupResponse>> Lookup { get; }=[];
        internal Queue<Task<LifecycleRecoveryResponse>> Create { get; }=[];
        internal Queue<Task<LifecycleRecoveryResponse>> Takeover { get; }=[];
        internal Queue<Task<LifecycleRecoveryResponse>> Checkpoint { get; }=[];
        internal Queue<Task<LifecycleRecoveryResponse>> Completion { get; }=[];
        internal Queue<Task<LifecycleRecoveryResponse>> Complete { get; }=[];
        internal List<LifecycleRecoveryCompleteRequest> CompleteRequests { get; }=[];
        internal List<LifecycleRecoveryCurrentConsumerLookupRequest> LookupRequests { get; }=[];
        internal List<LifecycleRecoveryCreateClaimRequest> CreateRequests { get; }=[];
        internal List<LifecycleRecoveryTakeoverRequest> TakeoverRequests { get; }=[];
        internal List<LifecycleRecoveryCheckpointRequest> CheckpointRequests { get; }=[];
        internal List<LifecycleRecoveryCompletionQueryRequest> CompletionRequests { get; }=[];
        public Task<LifecycleRecoveryCurrentConsumerLookupResponse> LookupCurrentConsumerAsync(
            LifecycleRecoveryCurrentConsumerLookupRequest request,CancellationToken cancellationToken)
        {LookupRequests.Add(request);return Lookup.Dequeue();}
        public Task<LifecycleRecoveryResponse> CreateClaimAsync(LifecycleRecoveryCreateClaimRequest request,CancellationToken cancellationToken)
        {CreateRequests.Add(request);return Create.Dequeue();}
        public Task<LifecycleRecoveryResponse> TakeoverAsync(LifecycleRecoveryTakeoverRequest request,CancellationToken cancellationToken)
        {TakeoverRequests.Add(request);return Takeover.Dequeue();}
        public Task<LifecycleRecoveryResponse> CheckpointAsync(LifecycleRecoveryCheckpointRequest request,CancellationToken cancellationToken)
        {CheckpointRequests.Add(request);return Checkpoint.Dequeue();}
        public Task<LifecycleRecoveryResponse> QueryCompletionAsync(LifecycleRecoveryCompletionQueryRequest request,CancellationToken cancellationToken)
        {CompletionRequests.Add(request);return Completion.Dequeue();}
        public Task<LifecycleRecoveryResponse> CompleteAsync(LifecycleRecoveryCompleteRequest request,CancellationToken cancellationToken)
        {CompleteRequests.Add(request);return Complete.Dequeue();}
        internal Queue<Task<LifecycleRecoveryEventResponse>> EventLease { get; }=[];
        internal Queue<Task<LifecycleRecoveryEventResponse>> EventSubmit { get; }=[];
        internal List<LifecycleRecoveryEventLeaseIssueRequest> EventLeaseRequests { get; }=[];
        internal List<LifecycleRecoveryEventSubmitRequest> EventSubmitRequests { get; }=[];
        public Task<LifecycleRecoveryEventResponse> IssueRecoveredEventLeaseAsync(LifecycleRecoveryEventLeaseIssueRequest request,CancellationToken cancellationToken)
        {EventLeaseRequests.Add(request);return EventLease.Dequeue();}
        public Task<LifecycleRecoveryEventResponse> SubmitRecoveredEventAsync(LifecycleRecoveryEventSubmitRequest request,CancellationToken cancellationToken)
        {EventSubmitRequests.Add(request);return EventSubmit.Dequeue();}
        internal Queue<Task<LifecycleRecoveryGatherResponse>> GatherLease { get; }=[];
        internal Queue<Task<LifecycleRecoveryGatherResponse>> GatherQuery { get; }=[];
        internal List<LifecycleRecoveryGatherLeaseIssueRequest> GatherLeaseRequests { get; }=[];
        internal List<NormalProgressLifecycleRecoveredGatherQuery> GatherQueryRequests { get; }=[];
        public Task<LifecycleRecoveryGatherResponse> IssueRecoveredGatherLeaseAsync(LifecycleRecoveryGatherLeaseIssueRequest request,CancellationToken cancellationToken)
        {GatherLeaseRequests.Add(request);return GatherLease.Dequeue();}
        public Task<LifecycleRecoveryGatherResponse> QueryRecoveredGatherAsync(NormalProgressLifecycleRecoveredGatherQuery request,CancellationToken cancellationToken)
        {GatherQueryRequests.Add(request);return GatherQuery.Dequeue();}
        internal Queue<Task<LifecycleRecoveryLifecycleResponse>> Inspect { get; }=[];
        internal Queue<Task<LifecycleRecoveryLifecycleResponse>> Advance { get; }=[];
        internal List<LifecycleRecoveryLifecycleRequest> InspectRequests { get; }=[];
        internal List<LifecycleRecoveryLifecycleRequest> AdvanceRequests { get; }=[];
        public Task<LifecycleRecoveryLifecycleResponse> InspectAsync(LifecycleRecoveryInspectRequest request,CancellationToken cancellationToken)
        {InspectRequests.Add(request);return Inspect.Count==0?Task.FromResult(new LifecycleRecoveryLifecycleResponse{Outcome="Unavailable"}):Inspect.Dequeue();}
        public Task<LifecycleRecoveryLifecycleResponse> AdvanceCloseAsync(LifecycleRecoveryAdvanceCloseRequest request,CancellationToken cancellationToken)
        {AdvanceRequests.Add(request);return Advance.Dequeue();}
        public Task<LifecycleRecoveryLifecycleResponse> AdvanceSwitchAsync(LifecycleRecoveryAdvanceSwitchRequest request,CancellationToken cancellationToken)
        {AdvanceRequests.Add(request);return Advance.Dequeue();}
        public Task<LifecycleRecoveryLifecycleResponse> PreparedCancelAsync(LifecycleRecoveryPreparedCancelRequest request,CancellationToken cancellationToken)
        {AdvanceRequests.Add(request);return Advance.Dequeue();}
    }

    private sealed class Context
    {
        private int _seed;
        internal object Peer { get; }=new();
        internal DateTimeOffset Now { get; set; }=DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        internal ZoneLifecycleFullC2 C2 { get; private set; }=null!;
        internal ZoneLifecycleAuthorityRecord Prepared { get; private set; }=null!;
        internal ZoneLifecycleAuthorityRecord Recovery { get; private set; }=null!;
        internal ZoneLifecycleAuthorityRecord Checkpoint { get; private set; }=null!;
        internal ZoneLifecycleAuthorityRecord Confirmed { get; private set; }=null!;
        internal GatewayLifecycleRecoveryZoneRegistration Registration { get; private set; }=null!;
        internal GatewayLifecycleRecoveryLease Lease { get; private set; }=null!;
        internal GatewayLifecycleRecoveryRoutingOwner Owner { get; }=new("gateway-recovery",20);

        internal static Context Create(int seed=0,long zoneGeneration=1)
        {
            var c=new Context{_seed=seed};
            ZoneLifecycleFullC2 c2=new(2,"auth-v3:"+Id(seed+1),"alice"+seed,Id(seed+1),1,1,
                Id(seed+2),"gateway-original",1,Id(seed+3),Id(seed+4),"Recovery Zone "+seed,zoneGeneration,
                Id(seed+5),"Initial",string.Empty);
            ZoneLifecyclePlacementIdentity identity=c2.PlacementIdentity();
            ZoneLifecycleOriginalLease originalLease=new(identity,ZoneLifecycleLeaseMode.Active,1);
            ZoneLifecycleOutboxSnapshot open=new(identity,ZoneLifecycleOutboxSealState.Open,0,0,-1);
            ZoneLifecycleAuthorityRecord prepared=new(1,ZoneLifecycleAuthorityRole.Main,ZoneLifecycleAuthorityPhase.Active,
                ZoneLifecyclePermitPhase.None,ZoneLifecycleOperationIntent.None,ZoneLifecycleRecoveryAction.None,
                c2,originalLease,open,new ZoneLifecycleCorrelations());
            ZoneLifecycleAuthorityRecord recovery=new(2,prepared.Role,prepared.Phase,prepared.PermitPhase,
                prepared.OperationIntent,prepared.RecoveryAction,c2,originalLease,open,new ZoneLifecycleCorrelations(Id(seed+6)));
            ZoneLifecycleAuthorityRecord checkpoint=new(3,recovery.Role,ZoneLifecycleAuthorityPhase.DrainIntent,
                recovery.PermitPhase,ZoneLifecycleOperationIntent.Close,ZoneLifecycleRecoveryAction.RecoveryClose,
                c2,originalLease,open,new ZoneLifecycleCorrelations(Id(seed+6),Id(seed+7)));
            ZoneLifecycleOutboxSnapshot sealedOutbox=new(identity,ZoneLifecycleOutboxSealState.Sealed,0,0,0);
            ZoneLifecycleRetirementReceipt receipt=new(Id(seed+7),"Close",0,Id(seed+13));
            ZoneLifecycleAuthorityRecord confirmed=new(4,recovery.Role,ZoneLifecycleAuthorityPhase.Confirmed,
                recovery.PermitPhase,ZoneLifecycleOperationIntent.Close,ZoneLifecycleRecoveryAction.RecoveryClose,
                c2,originalLease,sealedOutbox,new ZoneLifecycleCorrelations(Id(seed+6),Id(seed+7)),receipt);
            c.C2=c2;c.Prepared=prepared;c.Recovery=recovery;c.Checkpoint=checkpoint;c.Confirmed=confirmed;
            c.Registration=new(c.Peer,7+seed,c2.ZoneId,c2.ZoneName,c2.ZoneGeneration,Id(seed+8),1,1);
            c.Lease=new(IdN(seed+9),IdN(seed+10),c2.ZoneId,c2.ZoneGeneration,c2.UserId,c2.SessionEpoch,
                c2.PlacementId,"Recovery",11,c.Now.AddMinutes(5).ToUnixTimeMilliseconds());
            return c;
        }

        internal ZoneLifecycleRecoveryBootstrapHello2Packet Hello(string? attemptId=null)=>
            Hello(Prepared,attemptId);
        internal ZoneLifecycleRecoveryBootstrapHello2Packet Hello(ZoneLifecycleAuthorityRecord current,
            string? attemptId=null)=>
            Evidence(new ZoneLifecycleRecoveryBootstrapHello2Packet(),current,null,attemptId??Id(_seed+11),1,0);
        internal ZoneLifecycleRecoveryOffer2Packet Offer(string? attemptId=null,
            GatewayLifecycleRecoveryRoutingOwner? owner=null,ZoneLifecycleAuthorityRecord? current=null,
            ZoneLifecycleAuthorityRecord? previous=null)
        {
            current??=Recovery;previous??=ReferenceEquals(current,Recovery)?Prepared:null;
            var p=Evidence(new ZoneLifecycleRecoveryOffer2Packet(),current,previous,attemptId??Id(_seed+11),1,1);
            Bind(p,owner??Owner);p.RecoveryId=current.Correlations.RecoveryId;return p;
        }
        internal ZoneLifecycleClaimRecoveryOffer2Packet ClaimOffer(LifecycleRecoveryClaimLease claim,ZoneLifecycleAuthorityRecord? current=null,
            ZoneLifecycleAuthorityRecord? previous=null,string? attemptId=null)
        {
            var p=Evidence(new ZoneLifecycleClaimRecoveryOffer2Packet(),current??Recovery,previous,attemptId??Id(_seed+11),1,1);
            Bind(p,new GatewayLifecycleRecoveryRoutingOwner(claim.GatewayInstanceId,
                claim.RoutingOwnerFencingToken));p.RecoveryId=Recovery.Correlations.RecoveryId;ApplyClaim(p,claim);return p;
        }
        internal ZoneLifecycleRecoveryCheckpointRequest2Packet CheckpointRequest(LifecycleRecoveryClaimLease claim)=>
            CheckpointRequest(claim,Checkpoint,Recovery);
        internal ZoneLifecycleRecoveryCheckpointRequest2Packet CheckpointRequest(LifecycleRecoveryClaimLease claim,
            ZoneLifecycleAuthorityRecord current,ZoneLifecycleAuthorityRecord previous)
        {
            var p=Evidence(new ZoneLifecycleRecoveryCheckpointRequest2Packet(),current,previous,Id(_seed+12),1,1);
            Bind(p,new GatewayLifecycleRecoveryRoutingOwner(claim.GatewayInstanceId,
                claim.RoutingOwnerFencingToken));p.RecoveryId=Recovery.Correlations.RecoveryId;ApplyClaim(p,claim);return p;
        }
        /// <summary>The recovered Close intent generations after Checkpoint: DrainReady with the sealed outbox, then LifecycleIntent.</summary>
        internal ZoneLifecycleAuthorityRecord DrainReady=>new(4,Checkpoint.Role,ZoneLifecycleAuthorityPhase.DrainReady,Checkpoint.PermitPhase,
            Checkpoint.OperationIntent,Checkpoint.RecoveryAction,C2,new ZoneLifecycleOriginalLease(C2.PlacementIdentity(),ZoneLifecycleLeaseMode.Active,1),
            new ZoneLifecycleOutboxSnapshot(C2.PlacementIdentity(),ZoneLifecycleOutboxSealState.Sealed,0,0,0),Checkpoint.Correlations);
        /// <summary>The ReceiptReady generation the Confirmed record descends from: same sealed outbox, same receipt.</summary>
        internal ZoneLifecycleAuthorityRecord ReceiptReady=>new(3,Confirmed.Role,ZoneLifecycleAuthorityPhase.ReceiptReady,Confirmed.PermitPhase,
            Confirmed.OperationIntent,Confirmed.RecoveryAction,C2,Confirmed.OriginalLease,Confirmed.Outbox,Confirmed.Correlations,Confirmed.Receipt);
        internal ZoneLifecycleAuthorityRecord LifecycleIntent=>new(5,Checkpoint.Role,ZoneLifecycleAuthorityPhase.LifecycleIntent,Checkpoint.PermitPhase,
            Checkpoint.OperationIntent,Checkpoint.RecoveryAction,C2,new ZoneLifecycleOriginalLease(C2.PlacementIdentity(),ZoneLifecycleLeaseMode.Active,1),
            new ZoneLifecycleOutboxSnapshot(C2.PlacementIdentity(),ZoneLifecycleOutboxSealState.Sealed,0,0,0),Checkpoint.Correlations);
        internal LifecycleRecoveryCurrentConsumerLookupResponse Lookup(string outcome)=>outcome=="Ok"?new()
        {Outcome="Ok",UserId=C2.UserId,RecoveryId=Recovery.Correlations.RecoveryId,
            OriginalAuthorityKey=LifecycleRecoveryOriginalAuthorityKey.Compute(C2),SidecarGeneration=Recovery.Generation,
            SidecarSha256=Hash(ZoneLifecycleAuthorityCodec.Encode(Recovery)),CurrentOrdinaryConsumer=new()
            {SessionEpoch=C2.SessionEpoch,AuthSessionId=C2.AuthSessionId,ConsumerEpoch=C2.ConsumerEpoch,
                ConsumerClaimId=C2.ConsumerClaimId,GatewayInstanceId=C2.GatewayInstanceId,
                RoutingOwnerFencingToken=C2.RoutingOwnerFencingToken}}:new(){Outcome=outcome};
        internal LifecycleRecoveryClaimLease Claim(ZoneLifecycleAuthorityRecord record,
            GatewayLifecycleRecoveryRoutingOwner owner,long epoch,long version)=>new()
        {UserId=C2.UserId,RecoveryId=record.Correlations.RecoveryId,
            OriginalAuthorityKey=LifecycleRecoveryOriginalAuthorityKey.Compute(C2),
            OriginalAuthoritySha256=LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(C2),
            GatewayInstanceId=owner.GatewayInstanceId,RoutingOwnerFencingToken=owner.FencingToken,
            RecoveryEpoch=epoch,ClaimVersion=version,SidecarGeneration=record.Generation,
            SidecarSha256=Hash(ZoneLifecycleAuthorityCodec.Encode(record)),MainPhase=record.Phase.ToString(),
            PermitPhase=record.PermitPhase.ToString(),RecoveryRole=record.Role.ToString(),
            OperationIntent=record.OperationIntent.ToString(),RecoveryAction=record.RecoveryAction.ToString(),
            CorrelationId=record.Correlations.TransferId.Length!=0?record.Correlations.TransferId:record.Correlations.RetirementId,
            Authority=new string('A',43)};
        /// <summary>A Draining generation after Checkpoint whose outbox issued two events that no Gateway acknowledged.</summary>
        internal ZoneLifecycleAuthorityRecord DrainingWithPending=>new(4,Checkpoint.Role,ZoneLifecycleAuthorityPhase.Draining,Checkpoint.PermitPhase,
            Checkpoint.OperationIntent,Checkpoint.RecoveryAction,C2,new ZoneLifecycleOriginalLease(C2.PlacementIdentity(),ZoneLifecycleLeaseMode.Active,1),
            new ZoneLifecycleOutboxSnapshot(C2.PlacementIdentity(),ZoneLifecycleOutboxSealState.Open,2,0,-1),Checkpoint.Correlations);
        internal byte[] SavedEvent(string eventId,long sequence)
        {
            using var s=new MemoryStream();
            void I32(int v){Span<byte> b=stackalloc byte[4];System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b,v);s.Write(b);}
            void I64(long v){Span<byte> b=stackalloc byte[8];System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(b,v);s.Write(b);}
            void T(string v){byte[] b=System.Text.Encoding.UTF8.GetBytes(v);I32(b.Length);s.Write(b);}
            I32(0x5A504556);s.WriteByte(1);I32(2);s.WriteByte(1);T(eventId);T(C2.UserId);I64(C2.SessionEpoch);T(C2.PlacementId);I64(sequence);T(C2.ZoneId);T(string.Empty);T("slime");
            return s.ToArray();
        }
        internal ZoneLifecycleRecoveredEventOffer2Packet EventOffer(LifecycleRecoveryClaimLease claim,ZoneLifecycleAuthorityRecord current,
            string eventId,long sequence,byte[]? saved=null)
        {
            var p=Evidence(new ZoneLifecycleRecoveredEventOffer2Packet(),current,null,Id(_seed+12),1,1);
            Bind(p,new GatewayLifecycleRecoveryRoutingOwner(claim.GatewayInstanceId,claim.RoutingOwnerFencingToken));
            p.RecoveryId=Recovery.Correlations.RecoveryId;ApplyClaim(p,claim);
            p.EventId=eventId;p.EventSequence=sequence;p.SavedEventBytes=saved??SavedEvent(eventId,sequence);return p;
        }
        internal RecoveredZoneEventIngressLease EventLease(LifecycleRecoveryClaimLease claim,ZoneLifecycleAuthorityRecord record,string eventId,long sequence,byte[] saved)=>new()
        {UserId=C2.UserId,RecoveryId=claim.RecoveryId,OriginalAuthoritySha256=claim.OriginalAuthoritySha256,ClaimVersion=claim.ClaimVersion,
            SidecarGeneration=record.Generation,SidecarSha256=Hash(ZoneLifecycleAuthorityCodec.Encode(record)),OriginalPlacementId=C2.PlacementId,
            OriginalZoneId=C2.ZoneId,OriginalZoneName=C2.ZoneName,OriginalZoneGeneration=C2.ZoneGeneration,OriginalSessionEpoch=C2.SessionEpoch,
            MinimumEventSequence=record.Outbox.LastAcknowledgedSequence+1,MaximumEventSequence=record.Outbox.LastIssuedSequence,
            EventId=eventId,EventSequence=sequence,EventKind="EnemyKilled",TransferId=string.Empty,SavedBytesSha256=Hash(saved),
            CurrentTransport=new(){GatewayInstanceId=claim.GatewayInstanceId,RoutingOwnerFencingToken=claim.RoutingOwnerFencingToken},Authority=new string('B',43)};
        internal ZoneLifecycleGatherPermit Permit=>new(C2,Id(_seed+70),3,5,"Gather",new string('A',64),64);
        /// <summary>Active with a Gather permit whose verdict was never learned, then the recovery Close begun over it.</summary>
        internal ZoneLifecycleAuthorityRecord ActiveWithPermit=>new(3,Recovery.Role,ZoneLifecycleAuthorityPhase.Active,ZoneLifecyclePermitPhase.GrantIntent,
            ZoneLifecycleOperationIntent.None,ZoneLifecycleRecoveryAction.None,C2,Recovery.OriginalLease,Recovery.Outbox,Recovery.Correlations,null,Permit);
        internal ZoneLifecycleAuthorityRecord DrainIntentWithPermit=>new(4,Recovery.Role,ZoneLifecycleAuthorityPhase.DrainIntent,ZoneLifecyclePermitPhase.GrantIntent,
            ZoneLifecycleOperationIntent.Close,ZoneLifecycleRecoveryAction.RecoveryClose,C2,Recovery.OriginalLease,Recovery.Outbox,
            new ZoneLifecycleCorrelations(Id(_seed+6),Id(_seed+7)),null,Permit);
        internal RecoveredGatherLifecycleLease GatherLease(LifecycleRecoveryClaimLease claim,ZoneLifecycleAuthorityRecord record)=>new()
        {UserId=C2.UserId,RecoveryId=claim.RecoveryId,OriginalAuthoritySha256=claim.OriginalAuthoritySha256,ClaimVersion=claim.ClaimVersion,
            SidecarGeneration=record.Generation,SidecarSha256=Hash(ZoneLifecycleAuthorityCodec.Encode(record)),PermitId=Permit.PermitId,
            CommandEpoch=Permit.CommandEpoch,Sequence=Permit.Sequence,CommandInputHash=Permit.CommandInputHash,FrozenRequestByteCount=Permit.FrozenRequestByteCount,
            CurrentTransport=new(){GatewayInstanceId=claim.GatewayInstanceId,RoutingOwnerFencingToken=claim.RoutingOwnerFencingToken},Authority=new string('C',43)};
        internal LifecycleRecoveryCompletionReceipt Completion(ZoneLifecycleAuthorityRecord record)=>new()
        {UserId=C2.UserId,RecoveryId=record.Correlations.RecoveryId,
            OriginalAuthorityKey=LifecycleRecoveryOriginalAuthorityKey.Compute(C2),
            OriginalAuthoritySha256=LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(C2),
            ConfirmedGeneration=record.Generation,ConfirmedSha256=Hash(ZoneLifecycleAuthorityCodec.Encode(record)),
            Outcome="Completed"};
        private T Evidence<T>(T p,ZoneLifecycleAuthorityRecord current,ZoneLifecycleAuthorityRecord? previous,
            string attempt,long proof,long ownerRevision) where T:LifecycleRecoveryPreparedEvidenceBody
        {
            byte[] currentBytes=ZoneLifecycleAuthorityCodec.Encode(current);
            p.BootstrapAttemptId=attempt;p.ProofRevision=proof;p.OwnerBindingRevision=ownerRevision;
            p.OriginalAuthorityKey=LifecycleRecoveryOriginalAuthorityKey.Compute(C2);
            p.OriginalAuthoritySha256=LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(C2);
            p.ZoneId=Registration.ZoneId;p.ZoneName=Registration.ZoneName;p.ZoneGeneration=Registration.ZoneGeneration;
            p.RecoveryLeaseHolderId=Lease.HolderId;p.RecoveryLeaseRequestId=Lease.RequestId;
            p.RecoveryLeaseZoneId=Lease.ZoneId;p.RecoveryLeaseRuntimeGeneration=Lease.RuntimeGeneration;
            p.RecoveryLeaseUserId=Lease.UserId;p.RecoveryLeaseSessionEpoch=Lease.SessionEpoch;
            p.RecoveryLeasePlacementId=Lease.PlacementId;p.RecoveryLeaseMode=Lease.Mode;
            p.RecoveryLeaseFencingToken=Lease.FencingToken;p.RecoveryLeaseExpiresUnixMilliseconds=Lease.ExpiresUnixMilliseconds;
            p.CurrentAuthorityGeneration=current.Generation;p.CurrentAuthoritySha256=Hash(currentBytes);
            p.CurrentAuthorityBase64=Convert.ToBase64String(currentBytes);p.HasPreviousAuthority=previous is not null;
            if(previous is not null){byte[] bytes=ZoneLifecycleAuthorityCodec.Encode(previous);p.PreviousAuthorityGeneration=previous.Generation;
                p.PreviousAuthoritySha256=Hash(bytes);p.PreviousAuthorityBase64=Convert.ToBase64String(bytes);}
            p.OutboxZoneId=current.Outbox.Identity.ZoneId;p.OutboxRuntimeGeneration=current.Outbox.Identity.ZoneGeneration;
            p.OutboxUserId=current.Outbox.Identity.UserId;p.OutboxSessionEpoch=current.Outbox.Identity.SessionEpoch;
            p.OutboxPlacementId=current.Outbox.Identity.PlacementId;p.OutboxSealState=(int)current.Outbox.SealState;
            p.OutboxLastIssuedSequence=current.Outbox.LastIssuedSequence;
            p.OutboxLastAcknowledgedSequence=current.Outbox.LastAcknowledgedSequence;p.OutboxFinalSequence=current.Outbox.FinalSequence;
            return p;
        }
        private void Bind(LifecycleRecoveryBoundEvidenceBody p,GatewayLifecycleRecoveryRoutingOwner owner)
        {p.GatewayInstanceId=owner.GatewayInstanceId;p.RoutingOwnerFencingToken=owner.FencingToken;
            p.ZoneRegistrationReference=Registration.RegistrationReference;p.ZoneConnectionAttempt=Registration.ConnectionAttempt;
            p.GatewayHostGeneration=Registration.GatewayHostGeneration;}
    }

    private static void ApplyClaim(LifecycleRecoveryClaimBody p,LifecycleRecoveryClaimLease c)
    {p.ClaimUserId=c.UserId;p.ClaimRecoveryId=c.RecoveryId;p.ClaimOriginalAuthorityKey=c.OriginalAuthorityKey;
        p.ClaimOriginalAuthoritySha256=c.OriginalAuthoritySha256;p.ClaimGatewayInstanceId=c.GatewayInstanceId;
        p.ClaimRoutingOwnerFencingToken=c.RoutingOwnerFencingToken;p.ClaimRecoveryEpoch=c.RecoveryEpoch;
        p.ClaimVersion=c.ClaimVersion;p.ClaimSidecarGeneration=c.SidecarGeneration;p.ClaimSidecarSha256=c.SidecarSha256;
        p.ClaimMainPhase=c.MainPhase;p.ClaimPermitPhase=c.PermitPhase;p.ClaimRecoveryRole=c.RecoveryRole;
        p.ClaimOperationIntent=c.OperationIntent;p.ClaimRecoveryAction=c.RecoveryAction;
        p.ClaimCorrelationId=c.CorrelationId;p.ClaimAuthority=c.Authority;}
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Id(int value)=>new Guid(value,0,0,new byte[8]).ToString("D");
    private static string IdN(int value)=>new Guid(value,0,0,new byte[8]).ToString("N");
}
