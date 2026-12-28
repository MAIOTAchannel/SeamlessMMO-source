using System;
using System.Collections.Generic;
using System.IO;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

[TestFixture]
public sealed class ZoneGatherPermitRegistryTests
{
    private string _directory;
    private ZonePlacementOutboxRuntime _runtime;
    private ZoneOutboxRuntimeHost _host;
    private ZoneOutboxLifecycleRegistry _lifecycle;
    private ClientJoin2Packet _join;
    private ZoneOutboxTrustedConnectionContext _trusted;
    private Provider _provider;
    private ZoneLifecycleAuthorityHandle _authority;
    private DateTime _clockUtc;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "gather-permit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _clockUtc = DateTime.UtcNow;
        _provider = new Provider(() => _clockUtc);
        _runtime = new ZonePlacementOutboxRuntime(_provider, 2, 2, 4096);
        _lifecycle = new ZoneOutboxLifecycleRegistry(2);
        _host = new ZoneOutboxRuntimeHost(_runtime, _lifecycle);
        _host.AttachGatherPermits(new ZoneGatherPermitRegistry(_host, 2, () => _clockUtc));
        _join = Join();
        _trusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => true);
        ZoneOutboxIdentity identity = new ZoneOutboxIdentity(_join.ZoneId, _join.ZoneGeneration, _join.UserId, _join.SessionEpoch, _join.PlacementId);
        Assert.That(_lifecycle.TryAdoptActive(_join, identity, new ZoneOutboxLifecycleSenderState(), _trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        ZonePlacementOutboxCompletion opened = null;
        ZoneLifecycleFullC2 c2=C2(_join);
        Assert.That(_runtime.TryOpenAuthorized(new ZoneLifecycleAuthorizedOpenRequest(c2,_directory,2,ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(2)),
            new ZoneOutboxLimits(1,1024,TimeSpan.FromMinutes(5),8192),new ZoneOutboxStorageLocator(_directory).GetPath(identity),completion=>opened=completion),Is.True);
        DrainUntil(() => opened != null);
        Assert.That(opened.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.OpenSucceeded), opened.Error?.ToString());
        _authority=opened.Authority;
        PersistActive(_runtime,_host,_authority,c2);
        Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active));
    }

    [TearDown]
    public void TearDown()
    {
        _host?.Dispose();
        for (int i = 0; i != 3000 && !_host.ShutdownCompleted; i++) { _host.DrainCompletions(); System.Threading.Thread.Sleep(2); }
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void RecoveryOfferUsesTheExistingWorkerTransportProofAndCoalescesPendingRefresh()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        _host.RequestGatherPermitRecoveryOffers();
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 offer = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            offer = packet as ZoneGatherPermitRecoveryOffer2;
            return offer != null;
        });
        Assert.That(ZoneGatherPermitRecoveryPacketValidation.IsValid(offer), Is.True);
        Assert.That(offer.PermitId, Is.EqualTo(request.PermitId));
        Assert.That(offer.LeaseMode, Is.EqualTo("Active"));
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1));
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.True);
        DrainReceipt(request.PermitId);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
    }

    [Test]
    public void RecoveryProofFailureRetainsPermitAndRetriesAtExactBoundariesWithoutRegistrationReset()
    {
        _provider.Refresh = (attempt, _) =>
        {
            if (attempt == 2) throw new InvalidOperationException("transient proof authority failure");
            return attempt >= 8;
        };
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        DrainGrant(request.PermitId);
        _host.RequestGatherPermitRecoveryOffers();
        DrainUntil(() => _provider.AttemptCount == 1 && _host.GatherPermits.PendingRecoveryOfferCountForTests == 0);
        Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active));
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1));
        Assert.That(_host.TryDequeueGatherPermitControl(out _), Is.False);

        int[] delaysMilliseconds = { 100, 200, 400, 800, 1600, 2000, 2000 };
        for (int i = 0; i < delaysMilliseconds.Length; i++)
        {
            _clockUtc = _clockUtc.AddTicks(TimeSpan.FromMilliseconds(delaysMilliseconds[i]).Ticks - 1);
            _host.RequestGatherPermitRecoveryOffers();
            _host.DrainCompletions();
            Assert.That(_provider.AttemptCount, Is.EqualTo(i + 1), "same registration and the instant before the boundary cannot reset retry cadence");
            Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active));
            Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1));

            _clockUtc = _clockUtc.AddTicks(1);
            int expectedAttempts = i + 2;
            DrainUntil(() => _provider.AttemptCount == expectedAttempts && _host.GatherPermits.PendingRecoveryOfferCountForTests == 0);
            Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active), "a rejected or throwing proof refresh is transport unavailability, not placement loss");
            Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1));
        }

        Assert.That(_host.TryDequeueGatherPermitControl(out object outbound), Is.True);
        Assert.That(outbound, Is.TypeOf<ZoneGatherPermitRecoveryOffer2>());
        Assert.That(((ZoneGatherPermitRecoveryOffer2)outbound).PermitId, Is.EqualTo(request.PermitId));
        Assert.That(_host.TryDequeueGatherPermitControl(out _), Is.False);
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.True);
        DrainReceipt(request.PermitId);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
    }

    [Test]
    public void RecoveryProofRoundsPersistentlyRotateAcrossTwoPermitsWhenEachDrainStartsOneWorker()
    {
        _provider.Refresh = (attempt, _) => attempt > 2;
        ClientJoin2Packet second = Join();
        second.SessionId = "session-two";
        second.UserId = "bob";
        second.AuthSessionId = Id(21);
        second.ConsumerClaimId = Id(22);
        second.PlacementId = Id(23);
        second.ZoneId = _join.ZoneId;
        second.AdmissionAttemptId = Id(24);
        ZoneOutboxIdentity secondIdentity = new ZoneOutboxIdentity(second.ZoneId, second.ZoneGeneration, second.UserId, second.SessionEpoch, second.PlacementId);
        Assert.That(_lifecycle.TryAdoptActive(second, secondIdentity, new ZoneOutboxLifecycleSenderState(), _trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        ZoneLifecycleFullC2 secondC2=C2(second);ZonePlacementOutboxCompletion secondOpened=null;
        Assert.That(_runtime.TryOpenAuthorized(new ZoneLifecycleAuthorizedOpenRequest(secondC2,_directory,2,ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(2)),
            new ZoneOutboxLimits(1,1024,TimeSpan.FromMinutes(5),8192),new ZoneOutboxStorageLocator(_directory).GetPath(secondIdentity),c=>secondOpened=c),Is.True);
        DrainUntil(()=>secondOpened!=null);Assert.That(secondOpened.Kind,Is.EqualTo(ZonePlacementOutboxCompletionKind.OpenSucceeded));
        PersistActive(_runtime,_host,secondOpened.Authority,secondC2);

        ZoneGatherPermitRequest2Packet firstRequest = Request(1);
        ZoneGatherPermitRequest2Packet secondRequest = RequestFor(second, 1, Id(82));
        Assert.That(_host.GatherPermits.TryRequest(firstRequest, _trusted, out _), Is.True);
        Assert.That(_host.GatherPermits.TryRequest(secondRequest, _trusted, out _), Is.True);
        _host.RequestGatherPermitRecoveryOffers();
        DrainUntil(() => _provider.AttemptCount == 2 && _host.GatherPermits.PendingRecoveryOfferCountForTests == 0);
        string[] firstRound = _provider.AttemptPlacements;
        Assert.That(firstRound, Has.Length.EqualTo(2));
        Assert.That(firstRound[0], Is.Not.EqualTo(firstRound[1]), "one failed proof cannot monopolize the single worker-start opportunity");

        _clockUtc = _clockUtc.AddMilliseconds(100);
        DrainUntil(() => _provider.AttemptCount == 4 && _host.GatherPermits.PendingRecoveryOfferCountForTests == 0);
        string[] bothRounds = _provider.AttemptPlacements;
        Assert.That(bothRounds[2], Is.EqualTo(bothRounds[0]), "the next due round keeps the persisted start position");
        Assert.That(bothRounds[3], Is.EqualTo(bothRounds[1]));
        var offeredPermits = new HashSet<string>(StringComparer.Ordinal);
        int outboundBudget=_host.GatherPermits.PendingOutboundCountForDrain;
        for(int i=0;i<outboundBudget&&_host.TryDequeueGatherPermitControl(out object packet);i++)
            if (packet is ZoneGatherPermitRecoveryOffer2 offer) offeredPermits.Add(offer.PermitId);
        Assert.That(offeredPermits.SetEquals(new[] { firstRequest.PermitId, secondRequest.PermitId }), Is.True);
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(2), "offers retain both A slots until exact release receipts");
        Assert.That(_host.GatherPermits.TryRelease(Release(firstRequest), _trusted, out _), Is.True);
        Assert.That(_host.GatherPermits.TryRelease(Release(secondRequest), _trusted, out _), Is.True);
        DrainReceipt(firstRequest.PermitId);DrainReceipt(secondRequest.PermitId);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
    }

    [Test]
    public void RecoveryClaimFencesNormalControlAndExactRebindKeepsOnePermitUntilStableReceipt()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object retainedControl,out Action<bool> retainedByConnector),Is.True);
        var retainedGrant=(ZoneGatherPermitGrant2Packet)retainedControl;
        retainedByConnector(true);
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 first = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            first = packet as ZoneGatherPermitRecoveryOffer2;
            return first != null;
        });

        ZoneGatherPermitRecoveryClaim2 wrong = Claim(first, 4); wrong.CommandInputHash = new string('B', 64);
        Assert.That(_host.GatherPermits.TryClaimRecovery(wrong, _trusted), Is.False);
        ZoneGatherPermitRecoveryClaim2 original = Claim(first, 4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(original, _trusted), Is.True);
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(retainedGrant,_trusted),Is.False,
            "a recovery claim fences an already-retained ordinary Grant retry");
        Assert.That(_host.GatherPermits.IsObsoleteOutboundControl(retainedGrant),Is.True);
        Assert.That(_host.GatherPermits.TryClaimRecovery(Claim(first, 5), _trusted), Is.False, "a claimed permit cannot change consumer without an owner disconnect");
        Assert.That(_host.GatherPermits.TryRequest(Copy(request), _trusted, out _), Is.False, "normal Grant replay is fenced after recovery claim");
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.False, "normal Release cannot consume a recovery claim");

        Assert.That(_host.GatherPermits.TryUnbindRecoveryClaim(Claim(first, 5)), Is.False);
        Assert.That(_host.GatherPermits.TryUnbindRecoveryClaim(original), Is.True);
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1));
        Assert.That(_host.GatherPermits.TryRequest(Copy(request), _trusted, out _), Is.False,
            "transport unbind cannot restore the fenced ordinary Grant authority");
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.False,
            "transport unbind cannot restore the fenced ordinary Release authority");
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(retainedGrant, _trusted), Is.False);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out _, out _), Is.False,
            "the unbound lineage retains its A charge without exposing an ordinary Grant");
        ZoneGatherPermitRecoveryOffer2 rebound = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            rebound = packet as ZoneGatherPermitRecoveryOffer2;
            return rebound != null;
        });
        ZoneGatherPermitRecoveryClaim2 successor = Claim(rebound, 5);
        Assert.That(_host.GatherPermits.TryClaimRecovery(successor, _trusted), Is.True);
        Assert.That(_host.GatherPermits.TryClaimRecovery(successor, _trusted), Is.True, "exact duplicate claim is idempotent");

        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request), _trusted, out ZoneGatherPermitReleaseReceipt2Packet pending), Is.True);
        Assert.That(pending, Is.Null);
        ZoneGatherPermitReleaseReceipt2Packet emitted = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            emitted = packet as ZoneGatherPermitReleaseReceipt2Packet;
            return emitted != null;
        });
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(0));
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request), _trusted, out ZoneGatherPermitReleaseReceipt2Packet replay), Is.True);
        Assert.That(replay.PermitId, Is.EqualTo(emitted.PermitId));
        string exactClaimId = successor.CurrentConsumerClaimId;
        successor.CurrentConsumerClaimId = Id(199);
        Assert.That(_host.GatherPermits.TryClaimRecovery(successor, _trusted, out _), Is.False);
        successor.CurrentConsumerClaimId = exactClaimId;
        Assert.That(_host.GatherPermits.TryClaimRecovery(successor, _trusted, out ZoneGatherPermitReleaseReceipt2Packet reboundReceipt), Is.True,
            "an exact current peer reconnect can recover the stable semantic receipt after physical permit release");
        Assert.That(reboundReceipt.PermitId, Is.EqualTo(emitted.PermitId));
        Assert.That(reboundReceipt.CommandInputHash, Is.EqualTo(emitted.CommandInputHash));
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.False);
        Assert.That(_host.GatherPermits.TryUnbindRecoveryClaim(successor), Is.False, "a released tombstone cannot be reopened");
    }

    [Test]
    public void ExpiredOfferCannotClaimOrReleaseAndAFreshProofRecoversTheSamePermit()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 expired = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            expired = packet as ZoneGatherPermitRecoveryOffer2;
            return expired != null;
        });

        _clockUtc = _clockUtc.AddMinutes(2);
        ZoneGatherPermitRecoveryClaim2 staleClaim = Claim(expired, 4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(staleClaim, _trusted), Is.False);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request), _trusted, out _), Is.False,
            "an expired proof cannot create a recovery Release authority");
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1));

        ZoneGatherPermitRecoveryOffer2 fresh = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            fresh = packet as ZoneGatherPermitRecoveryOffer2;
            return fresh != null;
        });
        Assert.That(fresh.LeaseExpiresUnixMilliseconds, Is.GreaterThan(expired.LeaseExpiresUnixMilliseconds));
        Assert.That(_host.GatherPermits.TryClaimRecovery(Claim(fresh, 4), _trusted), Is.True);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request), _trusted, out _), Is.True);
        DrainReceipt(request.PermitId);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
    }

    [Test]
    public void ClaimedProofExpiryKeepsTheSameRecoveryConsumerAndRefreshesBeforeRelease()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 first = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            first = packet as ZoneGatherPermitRecoveryOffer2;
            return first != null;
        });
        ZoneGatherPermitRecoveryClaim2 originalClaim = Claim(first, 4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(originalClaim, _trusted), Is.True);

        _clockUtc = DateTimeOffset.FromUnixTimeMilliseconds(first.LeaseExpiresUnixMilliseconds).UtcDateTime.AddTicks(1);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request), _trusted, out _), Is.False,
            "an active recovery cannot release using the expired proof retained by its claim");
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1));

        ZoneGatherPermitRecoveryOffer2 refreshed = null;
        DrainUntil(() =>
        {
            if (!_host.TryDequeueGatherPermitControl(out object packet)) return false;
            refreshed = packet as ZoneGatherPermitRecoveryOffer2;
            return refreshed != null && refreshed.LeaseExpiresUnixMilliseconds > first.LeaseExpiresUnixMilliseconds;
        });
        Assert.That(_host.GatherPermits.TryClaimRecovery(originalClaim, _trusted), Is.False, "the expired proof cannot roll back the current offer");
        Assert.That(_host.GatherPermits.TryClaimRecovery(Claim(refreshed, 5), _trusted), Is.False,
            "proof refresh does not transfer the recovery consumer");
        ZoneGatherPermitRecoveryClaim2 refreshedClaim = Claim(refreshed, 4);
        Assert.That(refreshedClaim.CurrentConsumerClaimId, Is.EqualTo(originalClaim.CurrentConsumerClaimId));
        Assert.That(_host.GatherPermits.TryClaimRecovery(refreshedClaim, _trusted), Is.True);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request), _trusted, out _), Is.True);
        DrainReceipt(request.PermitId);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
    }

    [Test]
    public void KnownRecoveryReleaseIntentRetainsItsConsumerAndResumesWithAFreshProof()
    {
        bool current=true;
        var transient=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>current);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out _),Is.True);
        DrainGrant(request.PermitId);
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 first=null;
        DrainUntil(()=>
        {
            if(!_host.TryDequeueGatherPermitControl(out object packet))return false;
            first=packet as ZoneGatherPermitRecoveryOffer2;
            return first!=null;
        });
        ZoneGatherPermitRecoveryClaim2 claim=Claim(first,4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(claim,transient),Is.True);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request),transient,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.ReleaseIntent);
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0));
        current=false;
        _host.GatherPermits.DrainMainLoop();
        Assert.That(_host.GatherPermits.TryUnbindRecoveryClaim(claim),Is.True);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));

        _clockUtc=DateTimeOffset.FromUnixTimeMilliseconds(first.LeaseExpiresUnixMilliseconds).UtcDateTime.AddTicks(1);
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 refreshed=null;
        DrainUntil(()=>
        {
            if(!_host.TryDequeueGatherPermitControl(out object packet))return false;
            refreshed=packet as ZoneGatherPermitRecoveryOffer2;
            return refreshed!=null&&refreshed.LeaseExpiresUnixMilliseconds>first.LeaseExpiresUnixMilliseconds;
        });
        var replacement=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_host.GatherPermits.TryClaimRecovery(Claim(refreshed,5),replacement),Is.False,
            "ReleaseIntent freezes the recovery consumer even after its transport disconnects");
        ZoneGatherPermitRecoveryClaim2 exactConsumer=Claim(refreshed,4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(exactConsumer,replacement),Is.True);
        Assert.That(DrainReceipt(request.PermitId),Is.Not.Null);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
    }

    [Test]
    public void KnownRecoveryReleaseIntentRequiresTheSameConsumerAndAFreshCurrentProofAfterDisconnect()
    {
        bool current=true;
        var transient=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>current);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out _),Is.True);
        DrainGrant(request.PermitId);
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 first=null;
        DrainUntil(()=>
        {
            if(!_host.TryDequeueGatherPermitControl(out object packet))return false;
            first=packet as ZoneGatherPermitRecoveryOffer2;
            return first!=null;
        });
        ZoneGatherPermitRecoveryClaim2 claim=Claim(first,4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(claim,transient),Is.True);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request),transient,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.ReleaseIntent);
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0));
        current=false;
        _host.GatherPermits.DrainMainLoop();
        Assert.That(_host.GatherPermits.TryUnbindRecoveryClaim(claim),Is.True);

        _clockUtc=DateTimeOffset.FromUnixTimeMilliseconds(first.LeaseExpiresUnixMilliseconds).UtcDateTime.AddTicks(1);
        ZoneGatherPermitRecoveryOffer2 refreshed=null;
        DrainUntil(()=>
        {
            _host.RequestGatherPermitRecoveryOffers();
            int budget=_host.GatherPermits.PendingOutboundCountForDrain;
            for(int i=0;i<budget&&_host.TryDequeueGatherPermitControl(out object packet);i++)
                if(packet is ZoneGatherPermitRecoveryOffer2 value&&value.LeaseExpiresUnixMilliseconds>first.LeaseExpiresUnixMilliseconds)
                {refreshed=value;return true;}
            return false;
        });
        var replacement=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_host.GatherPermits.TryClaimRecovery(Claim(refreshed,5),replacement),Is.False,
            "a ReleaseIntent freezes the recovery consumer even when its transport binding is lost");
        ZoneGatherPermitRecoveryClaim2 rebound=Claim(refreshed,4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(rebound,replacement),Is.True);
        Assert.That(DrainReceipt(request.PermitId),Is.Not.Null);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
    }

    [Test]
    public void ExactRequestCoalesces_AndReleaseReturnsCapacityOnlyAfterMainLoopCompletion()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out ZoneGatherPermitGrant2Packet grant), Is.True);
        Assert.That(grant,Is.Null,"Grant is unpublished until both lifecycle writes are durable");
        Assert.That(_host.GatherPermits.TryRequest(Copy(request), _trusted, out ZoneGatherPermitGrant2Packet duplicate), Is.True);
        Assert.That(duplicate,Is.Null,"a duplicate cannot bypass durable GrantIntent/Granted");
        grant=DrainGrant(request.PermitId);
        Assert.That(ZoneGatherPermitPacketValidation.IsValid(grant),Is.True);
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),_trusted,out duplicate),Is.True);
        Assert.That(duplicate.PermitId,Is.EqualTo(grant.PermitId));
        ZoneGatherPermitRequest2Packet conflict = Copy(request); conflict.CommandInputHash = new string('B', 64);
        Assert.That(_host.GatherPermits.TryRequest(conflict, _trusted, out _), Is.False);
        Assert.That(_runtime.TrySubmitEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("blocked"), DateTime.UtcNow), Is.False);

        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out ZoneGatherPermitReleaseReceipt2Packet before), Is.True);
        Assert.That(before, Is.Null);
        Assert.That(_runtime.TrySubmitEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("still-blocked"), DateTime.UtcNow), Is.False);
        DrainReceipt(request.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out ZoneGatherPermitReleaseReceipt2Packet duplicateReceipt), Is.True);
        Assert.That(ZoneGatherPermitPacketValidation.IsValid(duplicateReceipt), Is.True);
        Assert.That(_runtime.TrySubmitEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("available"), DateTime.UtcNow), Is.True);
    }

    [Test]
    public void DuplicateGrantRequiresCurrentDurableAuthority_AndExactRebindCannotDisplaceLivePeer()
    {
        bool originalCurrent=true;
        var original=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>originalCurrent);
        var replacement=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,original,out _),Is.True);
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object first,out Action<bool> firstHandoff),Is.True);
        var grant=(ZoneGatherPermitGrant2Packet)first;
        firstHandoff(false);

        Assert.That(_host.GatherPermits.TryRequest(Copy(request),replacement,out _),Is.False,
            "an exact replay cannot displace a live authenticated peer");
        _provider.Current=false;
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),original,out _),Is.False,
            "a duplicate cannot publish after the durable lease is no longer current");
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(grant,original),Is.False);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out _,out _),Is.False,
            "the queued Grant is retained rather than consumed while authority is unavailable");

        originalCurrent=false;
        _provider.Current=true;
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object queued,out Action<bool> reboundHandoff),Is.True);
        var queuedGrant=(ZoneGatherPermitGrant2Packet)queued;
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(queuedGrant,replacement,true),Is.True,
            "the current exact peer takes over the retained transport obligation after the old binding is dead");
        reboundHandoff(true);
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),replacement,out ZoneGatherPermitGrant2Packet rebound),Is.True);
        Assert.That(rebound.PermitId,Is.EqualTo(request.PermitId));
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(rebound,replacement,true),Is.True);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
    }

    [Test]
    public void GrantAndReceiptWaitForEveryDurableLifecycleBoundary()
    {
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out ZoneGatherPermitGrant2Packet early),Is.True);
        Assert.That(early,Is.Null);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.GrantIntent);
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False,"GrantIntent alone cannot publish Grant");
        _host.DrainCompletions();
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False,"the persistence callback must be revalidated on the main loop");
        _host.DrainCompletions();
        Assert.That(_host.TryDequeueGatherPermitControl(out object granted),Is.True);
        Assert.That(granted,Is.TypeOf<ZoneGatherPermitGrant2Packet>());

        Assert.That(_host.GatherPermits.TryRelease(Release(request),_trusted,out ZoneGatherPermitReleaseReceipt2Packet pending),Is.True);
        Assert.That(pending,Is.Null);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.ReleaseIntent);
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False,"ReleaseIntent cannot publish a receipt");
        _host.DrainCompletions();
        IDictionary entries=(IDictionary)typeof(ZoneGatherPermitRegistry).GetField("_activeByPermit",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(_host.GatherPermits);
        object entry=entries[request.PermitId];ZoneOperationPermitTicket ticket=(ZoneOperationPermitTicket)entry.GetType().GetProperty("Ticket",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(entry);
        WaitUntil(()=>ticket.Ticket.State.ToString()=="CompletionQueued");
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False,"physical release completion still needs Released authority");
        _host.DrainCompletions();
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Released);
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);
        _host.DrainCompletions();
        Assert.That(_host.TryDequeueGatherPermitControl(out object released),Is.True);
        Assert.That(released,Is.TypeOf<ZoneGatherPermitReleaseReceipt2Packet>());
    }

    [Test]
    public void PeerLossAfterGrantIntentRetainsPermitAndPreventsGrantedOrGrant()
    {
        bool current=true;
        var transient=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>current);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,transient,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.GrantIntent);
        current=false;
        _host.DrainCompletions();
        for(int i=0;i<10;i++){_host.DrainCompletions();System.Threading.Thread.Sleep(2);}
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.GrantIntent));
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),transient,out _),Is.False);
    }

    [Test]
    public void LeaseLossBeforeGrantedFlushRetainsPermitWithoutGrant()
    {
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.GrantIntent);
        _provider.Current=false;
        _host.DrainCompletions();
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.GrantIntent));
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);
        _provider.Current=true;
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ExistingGrantedPermitReleasesAcrossOrdinaryCloseOrTransferDrain(bool transfer,bool draining)
    {
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out _),Is.True);
        DrainGrant(request.PermitId);
        PersistOrdinaryDrainIntent(transfer,draining);

        Assert.That(_host.GatherPermits.TryRelease(Release(request),_trusted,out ZoneGatherPermitReleaseReceipt2Packet pending),Is.True);
        Assert.That(pending,Is.Null);
        ZoneGatherPermitReleaseReceipt2Packet receipt=DrainReceipt(request.PermitId);
        Assert.That(receipt.PermitId,Is.EqualTo(request.PermitId));
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
        Assert.That(_authority.Current.Phase,Is.EqualTo(draining?ZoneLifecycleAuthorityPhase.Draining:ZoneLifecycleAuthorityPhase.DrainIntent));
        Assert.That(_authority.Current.OperationIntent,Is.EqualTo(transfer?ZoneLifecycleOperationIntent.Switch:ZoneLifecycleOperationIntent.Close));
        Assert.That(_authority.Current.Correlations.RetirementId,Is.Not.Empty);
        Assert.That(_authority.Current.Correlations.HasTransfer,Is.EqualTo(transfer));
    }

    [Test]
    public void KnownDurableGrantIntentResumesOnlyForTheExactCurrentTransportOwner()
    {
        bool current=true;
        var transient=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>current);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,transient,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.GrantIntent);
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0),"consume the worker completion without running the registry retry");
        current=false;
        _host.GatherPermits.DrainMainLoop();

        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.GrantIntent));
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);

        var replacement=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),replacement,out _),Is.False,
            "the generic authenticated path cannot rebind a retained known-success transition");
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),replacement,true,out _),Is.True);
        Assert.That(DrainGrant(request.PermitId),Is.Not.Null);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Granted));
    }

    [Test]
    public void PeerLossAtDurableGrantedCompletionRecoversThroughAFreshSuccessorClaim()
    {
        bool current=true;
        var transient=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>current);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,transient,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.GrantIntent);
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0));
        _host.GatherPermits.DrainMainLoop();
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);

        current=false;
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0),
            "consume the exact Granted persistence completion only after the original peer is gone");
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);

        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 offer=null;
        DrainUntil(()=>
        {
            int budget=_host.GatherPermits.PendingOutboundCountForDrain;
            for(int i=0;i<budget&&_host.TryDequeueGatherPermitControl(out object packet);i++)
                if(packet is ZoneGatherPermitRecoveryOffer2 value){offer=value;return true;}
            return false;
        });
        ZoneGatherPermitRecoveryClaim2 successor=Claim(offer,5);
        Assert.That(_host.GatherPermits.TryClaimRecovery(successor,_trusted),Is.True,
            "only the exact known durable Granted record can reopen through a fresh recovery proof");
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),transient,out _),Is.False);
        Assert.That(_host.GatherPermits.TryRelease(Release(request),transient,out _),Is.False);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request),_trusted,out _),Is.True);
        Assert.That(DrainReceipt(request.PermitId),Is.Not.Null);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
    }

    [Test]
    public void KnownDurableReleaseIntentResumesOnlyForTheExactCurrentTransportOwner()
    {
        bool current=true;
        var transient=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>current);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,transient,out _),Is.True);
        DrainGrant(request.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(request),transient,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.ReleaseIntent);
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0));
        current=false;
        _host.GatherPermits.DrainMainLoop();

        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.ReleaseIntent));
        Assert.That(ActiveTicket(request.PermitId).State,Is.EqualTo(ZoneOperationPermitTicketState.Reserved));
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));

        var replacement=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_host.GatherPermits.TryRelease(Release(request),replacement,out _),Is.False);
        Assert.That(_host.GatherPermits.TryReleaseFromCurrentTransportOwner(Release(request),replacement,out _),Is.True);
        Assert.That(DrainReceipt(request.PermitId),Is.Not.Null);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
    }

    [Test]
    public void PeerLossAfterKnownPhysicalReleaseResumesOnlyTheSameDurableRelease()
    {
        bool current=true;
        var transient=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>current);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,transient,out _),Is.True);
        DrainGrant(request.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(request),transient,out _),Is.True);
        WaitUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.ReleaseIntent);
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0));
        _host.GatherPermits.DrainMainLoop();
        WaitUntil(()=>ActiveTicket(request.PermitId).Ticket.State.ToString()=="CompletionQueued");

        current=false;
        Assert.That(_runtime.DrainCompletions(),Is.GreaterThan(0),"the exact physical-release success is retained even when its peer is gone");
        Assert.That(ActiveTicket(request.PermitId).State,Is.EqualTo(ZoneOperationPermitTicketState.Released));
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);

        var replacement=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_host.GatherPermits.TryReleaseFromCurrentTransportOwner(Release(request),replacement,out _),Is.True);
        Assert.That(DrainReceipt(request.PermitId),Is.Not.Null);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
    }

    [Test]
    public void OutboundHandoffBackpressureRetainsGrantAndReleasedReceiptCharge()
    {
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out _),Is.True);
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object firstGrant,out Action<bool> grantAccepted),Is.True);
        Assert.That(firstGrant,Is.TypeOf<ZoneGatherPermitGrant2Packet>());
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(firstGrant,_trusted),Is.True);
        _provider.Current=false;
        grantAccepted(true);
        grantAccepted(true);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out _,out _),Is.False,
            "authority loss between validation and ACK keeps exactly one unsent control");
        _provider.Current=true;
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object retriedGrant,out grantAccepted),Is.True);
        Assert.That(((ZoneGatherPermitGrant2Packet)retriedGrant).PermitId,Is.EqualTo(request.PermitId));
        grantAccepted(true);

        Assert.That(_host.GatherPermits.TryRelease(Release(request),_trusted,out _),Is.True);
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Released);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object firstReceipt,out Action<bool> receiptAccepted),Is.True);
        Assert.That(firstReceipt,Is.TypeOf<ZoneGatherPermitReleaseReceipt2Packet>());
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(firstReceipt,_trusted),Is.True);
        _provider.Current=false;
        receiptAccepted(true);
        receiptAccepted(true);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1),"the Registry keeps its A charge until the Connector accepts the receipt obligation");
        Assert.That(_host.GatherPermits.TryRelease(Release(request),_trusted,out ZoneGatherPermitReleaseReceipt2Packet premature),Is.True);
        Assert.That(premature,Is.Null);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out _,out _),Is.False);
        _provider.Current=true;
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object retriedReceipt,out receiptAccepted),Is.True);
        Assert.That(((ZoneGatherPermitReleaseReceipt2Packet)retriedReceipt).PermitId,Is.EqualTo(request.PermitId));
        receiptAccepted(true);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
        Assert.That(_host.GatherPermits.TryRelease(Release(request),_trusted,out ZoneGatherPermitReleaseReceipt2Packet replay),Is.True);
        Assert.That(replay,Is.Not.Null);
    }

    [Test]
    public void ReleasedReceiptHandoffRebindsOnlyAfterTheOldAuthenticatedPeerIsGone()
    {
        bool originalCurrent=true;
        var original=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>originalCurrent);
        var replacement=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,original,out _),Is.True);
        DrainGrant(request.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(request),original,out _),Is.True);
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Released);
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object first,out Action<bool> firstHandoff),Is.True);
        var receipt=(ZoneGatherPermitReleaseReceipt2Packet)first;
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(receipt,replacement),Is.False,
            "a second live authenticated peer cannot steal the terminal delivery obligation");
        firstHandoff(false);

        originalCurrent=false;
        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object rebound,out Action<bool> reboundHandoff),Is.True);
        Assert.That(((ZoneGatherPermitReleaseReceipt2Packet)rebound).PermitId,Is.EqualTo(request.PermitId));
        Assert.That(_host.GatherPermits.IsCurrentOutboundControl(rebound,replacement,true),Is.True);
        reboundHandoff(true);
        reboundHandoff(true);
        firstHandoff(true);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero,"only the current one-shot ACK releases the A charge");
        Assert.That(_host.GatherPermits.TryRelease(Release(request),replacement,out ZoneGatherPermitReleaseReceipt2Packet replay),Is.True);
        Assert.That(replay.PermitId,Is.EqualTo(request.PermitId));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void GrantedBeforeOrdinaryDrainStillPublishesOrRecoversAndReleases(bool transfer)
    {
        bool originalCurrent=true;
        var original=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>originalCurrent);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,original,out _),Is.True);
        DrainUntil(()=>_authority.Current.PermitPhase==ZoneLifecyclePermitPhase.Granted);
        PersistOrdinaryDrainIntent(transfer,true);

        Assert.That(_host.GatherPermits.TryDequeueOutbound(out object retainedGrant,out Action<bool> grantAccepted),Is.True);
        Assert.That(retainedGrant,Is.TypeOf<ZoneGatherPermitGrant2Packet>());
        grantAccepted(false);
        originalCurrent=false;
        _host.RequestGatherPermitRecoveryOffers();
        ZoneGatherPermitRecoveryOffer2 offer=null;
        DrainUntil(()=>
        {
            int budget=_host.GatherPermits.PendingOutboundCountForDrain;
            for(int i=0;i<budget&&_host.TryDequeueGatherPermitControl(out object packet);i++)
                if(packet is ZoneGatherPermitRecoveryOffer2 value){offer=value;return true;}
            return false;
        });
        ZoneGatherPermitRecoveryClaim2 claim=Claim(offer,4);
        Assert.That(_host.GatherPermits.TryClaimRecovery(claim,_trusted),Is.True);
        Assert.That(_host.GatherPermits.TryReleaseRecovery(Release(request),_trusted,out _),Is.True);
        Assert.That(DrainReceipt(request.PermitId),Is.Not.Null);
        Assert.That(_authority.Current.PermitPhase,Is.EqualTo(ZoneLifecyclePermitPhase.Released));
    }

    [Test]
    public void LegacyAuthorityNullPlacementCannotAcquireDurableGatherPermit()
    {
        string root=Path.Combine(_directory,"legacy");Directory.CreateDirectory(root);
        var runtime=new ZonePlacementOutboxRuntime(new Provider(),1,1,4096);
        var lifecycle=new ZoneOutboxLifecycleRegistry(1);var host=new ZoneOutboxRuntimeHost(runtime,lifecycle);
        host.AttachGatherPermits(new ZoneGatherPermitRegistry(host,1));
        ClientJoin2Packet join=Join();join.PlacementId=Id(601);join.AdmissionAttemptId=Id(602);
        var trusted=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        var identity=new ZoneOutboxIdentity(join.ZoneId,join.ZoneGeneration,join.UserId,join.SessionEpoch,join.PlacementId);
        Assert.That(lifecycle.TryAdoptActive(join,identity,new ZoneOutboxLifecycleSenderState(),trusted,out _),Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        Assert.That(runtime.TryOpen(identity,new ZoneOutboxLimits(1,1024,TimeSpan.FromMinutes(1),4096),Path.Combine(root,"legacy.outbox"),ZonePlacementOpenMode.CreateNew,ZoneOutboxOwnershipMode.Active),Is.True);
        DateTime deadline=DateTime.UtcNow.AddSeconds(5);while(runtime.GetState(join.PlacementId)!=ZonePlacementOutboxState.Active&&DateTime.UtcNow<deadline){host.DrainCompletions();System.Threading.Thread.Sleep(2);}
        ZoneGatherPermitRequest2Packet request=RequestFor(join,1,Id(603));
        Assert.That(host.GatherPermits.TryRequest(request,trusted,out _),Is.False);
        Assert.That(runtime.TrySubmitEvent(join.PlacementId,ZoneEventDraft.EnemyKilled("legacy-still-normal"),DateTime.UtcNow),Is.True);
        host.Dispose();for(int i=0;i<300&&!host.ShutdownCompleted;i++){host.DrainCompletions();System.Threading.Thread.Sleep(2);}
    }

    [Test]
    public void UnauthenticatedContextAndWrongFrozenTupleHaveNoCapacityEffect()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        ZoneOutboxTrustedConnectionContext oldPeer = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => false);
        Assert.That(_host.GatherPermits.TryRequest(request, oldPeer, out _), Is.False);
        ZoneGatherPermitRequest2Packet wrong = Copy(request); wrong.TransferId = Id(77); wrong.AdmissionPurpose = "Initial";
        Assert.That(_host.GatherPermits.TryRequest(wrong, _trusted, out _), Is.False);
        Assert.That(_runtime.TrySubmitEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("event-still-admitted"), DateTime.UtcNow), Is.True);
        DrainUntil(() => _runtime.OutstandingTicketCount == 0);
    }

    [Test]
    public void DeniedReplacementPreservesOldTombstoneUntilANewGrantActuallySucceeds()
    {
        ZoneGatherPermitRequest2Packet oldRequest = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(oldRequest, _trusted, out _), Is.True);
        DrainGrant(oldRequest.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(oldRequest), _trusted, out _), Is.True);
        DrainReceipt(oldRequest.PermitId);

        var committed = new List<ZonePlacementOutboxCompletion>();
        Assert.That(_runtime.TrySubmitEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("fills-capacity"), DateTime.UtcNow, completion => committed.Add(completion)), Is.True);
        DrainUntil(() => committed.Count == 1);
        ZoneGatherPermitRequest2Packet replacement = Copy(oldRequest); replacement.PermitId = Id(91); replacement.Sequence++;
        Assert.That(_host.GatherPermits.TryRequest(replacement, _trusted, out _), Is.False);
        Assert.That(_host.GatherPermits.TryRelease(Release(oldRequest), _trusted, out ZoneGatherPermitReleaseReceipt2Packet oldReceipt), Is.True);
        Assert.That(oldReceipt, Is.Not.Null);

        ZoneProgressEvent eventValue = committed[0].Event;
        ZoneOutboxTerminalAck acknowledgement = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(eventValue, true, "Ok", eventValue.EventId);
        Assert.That(_runtime.TryAcknowledgeTerminal(_join.PlacementId, acknowledgement), Is.True);
        DrainUntil(() => _runtime.OutstandingTicketCount == 0);
        Assert.That(_host.GatherPermits.TryRequest(replacement, _trusted, out _), Is.True);
        DrainGrant(replacement.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(oldRequest), _trusted, out _), Is.False);
        Assert.That(_host.GatherPermits.TryRelease(Release(replacement), _trusted, out _), Is.True);
        DrainReceipt(replacement.PermitId);
    }

    [Test]
    public void AcceptedReleaseIntentFaultRetainsBoundedPermitWithoutReceiptOrReplacement()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        DrainGrant(request.PermitId);
        _provider.LifecycleFaults.FailNext(1);
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.True);
        for (int i = 0; i < 300 && _runtime.GetState(_join.PlacementId) != ZonePlacementOutboxState.Closed; i++) { _host.DrainCompletions(); System.Threading.Thread.Sleep(2); }
        _host.DrainCompletions();
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1),"accepted or uncertain durable intent retains its A obligation");
        Assert.That(_host.TryDequeueGatherPermitControl(out _), Is.False);
        ZoneGatherPermitRequest2Packet replacement=Copy(request);replacement.PermitId=Id(191);replacement.Sequence++;
        Assert.That(_host.GatherPermits.TryRequest(replacement,_trusted,out _),Is.False);
        var replacementOwner=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_host.GatherPermits.TryReleaseFromCurrentTransportOwner(Release(request),replacementOwner,out _),Is.False,
            "a faulted or unknown persist has no known-success marker which an ordinary rebind can resume");
        Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
    }

    [Test]
    public void InvalidatedReservedWorkerSlotAfterGrantIntentRetainsRecoveryRequiredEntry()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        DrainGrant(request.PermitId);
        IDictionary entries = (IDictionary)typeof(ZoneGatherPermitRegistry).GetField("_activeByPermit", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_host.GatherPermits);
        object entry = entries[request.PermitId]; ZoneOperationPermitTicket ticket = (ZoneOperationPermitTicket)entry.GetType().GetProperty("Ticket", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(entry);
        ZoneProgressPersistenceWorker worker = (ZoneProgressPersistenceWorker)typeof(ZonePlacementOutboxRuntime).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_runtime);
        worker.InvalidateReservation(ticket.Ticket.WorkerReservation);
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.True);
        for (int i = 0; i < 300 && _runtime.GetState(_join.PlacementId) != ZonePlacementOutboxState.Closed; i++) { _host.DrainCompletions(); System.Threading.Thread.Sleep(2); }
        Assert.That(_host.GatherPermits.ActiveCountForTests, Is.EqualTo(1)); Assert.That(_host.TryDequeueGatherPermitControl(out _), Is.False);
        Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(_runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(worker.ReservedSlotCount, Is.EqualTo(0)); Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
    }

    [Test]
    public void UnknownReleaseTupleKeepsActivePermitWithoutReceiptUntilExactRelease()
    {
        ZoneGatherPermitRequest2Packet request = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        DrainGrant(request.PermitId);
        ZoneGatherPermitRelease2Packet unknown = Release(request); unknown.CommandInputHash = new string('B', 64);
        Assert.That(_host.GatherPermits.TryRelease(unknown, _trusted, out _), Is.False);
        Assert.That(_host.TryDequeueGatherPermitControl(out _), Is.False);
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.True, "unknown release did not retire the bounded active permit");
        DrainReceipt(request.PermitId);
    }

    [Test]
    public void GrantIntentPersistenceFaultRetainsTheBoundedRecoveryObligation()
    {
        _provider.LifecycleFaults.FailNext(1);
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out _),Is.True);
        DrainUntil(()=>_runtime.GetState(_join.PlacementId)==ZonePlacementOutboxState.Closed);
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);
        Assert.That(_host.GatherPermits.TryRequest(Copy(request),_trusted,out _),Is.False);
    }

    [Test]
    public void WorkerStopAfterAcceptedGrantIntentDoesNotInventGrantOrReleaseCapacity()
    {
        ZoneGatherPermitRequest2Packet request=Request(1);
        Assert.That(_host.GatherPermits.TryRequest(request,_trusted,out _),Is.True);
        ZoneProgressPersistenceWorker worker=(ZoneProgressPersistenceWorker)typeof(ZonePlacementOutboxRuntime).GetField("_worker",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(_runtime);
        worker.RequestStop();for(int i=0;i<300&&!worker.IsStopped;i++)System.Threading.Thread.Sleep(2);
        _host.DrainCompletions();
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.EqualTo(1));
        Assert.That(_host.TryDequeueGatherPermitControl(out _),Is.False);
        Assert.That(_host.GatherPermits.TryRelease(Release(request),_trusted,out _),Is.False);
    }

    [Test]
    public void TombstoneIsBoundedByPlacementAndNewLifecycleReplacesItOnlyAfterSuccessfulGrant()
    {
        ZoneGatherPermitRequest2Packet oldRequest = Request(1);
        Assert.That(_host.GatherPermits.TryRequest(oldRequest, _trusted, out _), Is.True);
        DrainGrant(oldRequest.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(oldRequest), _trusted, out _), Is.True);
        DrainReceipt(oldRequest.PermitId);

        ZoneGatherPermitRequest2Packet replacement=Copy(oldRequest);replacement.Sequence++;replacement.PermitId=Id(91);
        Assert.That(_host.GatherPermits.TryRequest(replacement, _trusted, out _), Is.True,
            "a strictly subsequent command replaces the one placement tombstone only after durable admission is accepted");
        DrainGrant(replacement.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(oldRequest), _trusted, out _), Is.False, "the old lifecycle cannot replay a receipt after current lifecycle replacement");
        Assert.That(_host.GatherPermits.TryRelease(Release(replacement), _trusted, out _), Is.True);
        DrainReceipt(replacement.PermitId);
    }

    [Test]
    public void InvalidAndWrongLifecycleRequestsHaveNoGrant_AndTombstoneRequiresStrictlyNewSequence()
    {
        ZoneGatherPermitRequest2Packet invalid = Request(1); invalid.CommandInputHash = new string('a', 64);
        Assert.That(_host.GatherPermits.TryRequest(invalid, _trusted, out _), Is.False);
        ZoneGatherPermitRequest2Packet wrong = Request(1); wrong.ConsumerEpoch++;
        Assert.That(_host.GatherPermits.TryRequest(wrong, _trusted, out _), Is.False);

        ZoneGatherPermitRequest2Packet request = Request(2);
        Assert.That(_host.GatherPermits.TryRequest(request, _trusted, out _), Is.True);
        DrainGrant(request.PermitId);
        Assert.That(_host.GatherPermits.TryRelease(Release(request), _trusted, out _), Is.True);
        DrainReceipt(request.PermitId);
        Assert.That(_host.GatherPermits.TryRequest(Copy(request), _trusted, out _), Is.False);
        ZoneGatherPermitRequest2Packet later = Copy(request); later.PermitId = Id(90); later.Sequence++;
        Assert.That(_host.GatherPermits.TryRequest(later, _trusted, out ZoneGatherPermitGrant2Packet grant), Is.True);
        Assert.That(grant,Is.Null);
        grant=DrainGrant(later.PermitId);
        Assert.That(grant.Sequence, Is.EqualTo(later.Sequence));
        Assert.That(_host.GatherPermits.TryRelease(Release(later), _trusted, out _), Is.True);
        DrainReceipt(later.PermitId);
    }

    private void DrainUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            _host.DrainCompletions();
            if (condition()) return;
            System.Threading.Thread.Sleep(2);
        }
        Assert.Fail("Timed out waiting for the bounded main-loop completion. state=" + (_runtime == null || _join == null ? "unknown" : _runtime.GetState(_join.PlacementId).ToString()) +
            ", outstanding=" + (_runtime == null ? -1 : _runtime.OutstandingTicketCount) + ", workerQueued=" + (_runtime == null ? -1 : _runtime.WorkerQueuedSlotCount) +
            ", proofAttempts=" + (_provider == null ? -1 : _provider.AttemptCount));
    }

    private static void WaitUntil(Func<bool> condition)
    {
        DateTime deadline=DateTime.UtcNow.AddSeconds(5);
        while(DateTime.UtcNow<deadline)
        {
            if(condition())return;
            System.Threading.Thread.Sleep(2);
        }
        Assert.Fail("Timed out waiting for the worker boundary.");
    }

    private ZoneGatherPermitGrant2Packet DrainGrant(string permitId)
    {
        ZoneGatherPermitGrant2Packet grant=null;
        DrainUntil(()=>
        {
            if(!_host.TryDequeueGatherPermitControl(out object packet))return false;
            grant=packet as ZoneGatherPermitGrant2Packet;
            return grant!=null&&grant.PermitId==permitId;
        });
        return grant;
    }

    private ZoneGatherPermitReleaseReceipt2Packet DrainReceipt(string permitId)
    {
        ZoneGatherPermitReleaseReceipt2Packet receipt=null;
        DrainUntil(()=>
        {
            if(!_host.TryDequeueGatherPermitControl(out object packet))return false;
            receipt=packet as ZoneGatherPermitReleaseReceipt2Packet;
            return receipt!=null&&receipt.PermitId==permitId;
        });
        return receipt;
    }

    private static void PersistActive(ZonePlacementOutboxRuntime runtime,ZoneOutboxRuntimeHost host,ZoneLifecycleAuthorityHandle authority,ZoneLifecycleFullC2 c2)
    {
        var open=new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(),ZoneLifecycleOutboxSealState.Open,0,0,-1);
        foreach(ZoneLifecycleAuthorityPhase phase in new[]{ZoneLifecycleAuthorityPhase.CommitIntent,ZoneLifecycleAuthorityPhase.Active})
        {
            ZonePlacementOutboxCompletion completion=null;
            ZoneLifecycleAuthorityRecord current=authority.Current;
            var next=new ZoneLifecycleAuthorityRecord(current.Generation+1,current.Role,phase,current.PermitPhase,current.OperationIntent,current.RecoveryAction,
                current.OriginalC2,current.OriginalLease,open,current.Correlations,current.Receipt,current.LatestPermit,current.Handoff);
            Assert.That(runtime.TryPersistLifecycleAuthority(c2.PlacementId,next,value=>completion=value),Is.True);
            DateTime deadline=DateTime.UtcNow.AddSeconds(5);
            while(completion==null&&DateTime.UtcNow<deadline){host.DrainCompletions();System.Threading.Thread.Sleep(2);}
            Assert.That(completion?.Kind,Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted));
        }
    }

    private void PersistOrdinaryDrainIntent(bool transfer,bool draining)
    {
        ZoneLifecycleAuthorityRecord current=_authority.Current;
        string retirementId=Id(700);
        ZoneLifecycleSignedHandoff handoff=null;
        ZoneLifecycleCorrelations correlations;
        if(transfer)
        {
            var source=new ZoneTransferAdmissionTuple(_join.ProtocolVersion,_join.SessionId,_join.UserId,_join.AuthSessionId,_join.SessionEpoch,
                _join.ConsumerEpoch,_join.ConsumerClaimId,_join.GatewayInstanceId,_join.RoutingOwnerFencingToken,_join.PlacementId,_join.ZoneId,
                _join.ZoneName,_join.ZoneGeneration,_join.AdmissionAttemptId,_join.AdmissionPurpose,_join.TransferId);
            string transferId=Id(701);
            var destination=new ZoneTransferAdmissionTuple(_join.ProtocolVersion,_join.SessionId,_join.UserId,_join.AuthSessionId,_join.SessionEpoch,
                _join.ConsumerEpoch,_join.ConsumerClaimId,_join.GatewayInstanceId,_join.RoutingOwnerFencingToken,Id(702),Id(703),"destination",
                _join.ZoneGeneration+1,Id(704),"Transfer",transferId);
            var payload=new ZoneTransferSkillHandoffPayload(Id(705),transferId,source,destination,Array.Empty<ZoneTransferSkillCooldown>());
            byte[] key=new byte[32];for(int i=0;i<key.Length;i++)key[i]=(byte)(i+1);
            handoff=ZoneLifecycleAuthorityAdapters.FromHandoff(new ZoneTransferSkillHandoff2Packet
            {PayloadBase64=payload.EncodeBase64(),PayloadHash=payload.PayloadHash(),Mac=ZoneTransferHandoffSecret.Sign(payload,key)},key);
            correlations=new ZoneLifecycleCorrelations("",retirementId,transferId,handoff.HandoffId,handoff.PayloadHash);
        }
        else correlations=new ZoneLifecycleCorrelations("",retirementId);
        PersistAuthority(new ZoneLifecycleAuthorityRecord(current.Generation+1,current.Role,ZoneLifecycleAuthorityPhase.DrainIntent,
            current.PermitPhase,transfer?ZoneLifecycleOperationIntent.Switch:ZoneLifecycleOperationIntent.Close,current.RecoveryAction,
            current.OriginalC2,current.OriginalLease,current.Outbox,correlations,current.Receipt,current.LatestPermit,handoff));
        Assert.That(transfer?_runtime.TryBeginTransferDrain(current.OriginalC2,retirementId,handoff):_runtime.TryBeginNormalCloseDrain(_join.PlacementId),Is.True);
        if(!draining)return;
        current=_authority.Current;
        PersistAuthority(new ZoneLifecycleAuthorityRecord(current.Generation+1,current.Role,ZoneLifecycleAuthorityPhase.Draining,
            current.PermitPhase,current.OperationIntent,current.RecoveryAction,current.OriginalC2,current.OriginalLease,current.Outbox,
            current.Correlations,current.Receipt,current.LatestPermit,current.Handoff));
    }

    private void PersistAuthority(ZoneLifecycleAuthorityRecord next)
    {
        ZonePlacementOutboxCompletion completion=null;
        Assert.That(_runtime.TryPersistLifecycleAuthority(_join.PlacementId,next,value=>completion=value),Is.True);
        DrainUntil(()=>completion!=null);
        Assert.That(completion.Kind,Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted),completion.Error?.ToString());
    }

    private ZoneOperationPermitTicket ActiveTicket(string permitId)
    {
        IDictionary entries=(IDictionary)typeof(ZoneGatherPermitRegistry).GetField("_activeByPermit",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(_host.GatherPermits);
        object entry=entries[permitId];
        return (ZoneOperationPermitTicket)entry.GetType().GetProperty("Ticket",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(entry);
    }

    private static ZoneGatherPermitRelease2Packet Release(ZoneGatherPermitRequest2Packet value) => new ZoneGatherPermitRelease2Packet { ProtocolVersion=value.ProtocolVersion, SessionId=value.SessionId, UserId=value.UserId, AuthSessionId=value.AuthSessionId, SessionEpoch=value.SessionEpoch, ConsumerEpoch=value.ConsumerEpoch, ConsumerClaimId=value.ConsumerClaimId, GatewayInstanceId=value.GatewayInstanceId, RoutingOwnerFencingToken=value.RoutingOwnerFencingToken, PlacementId=value.PlacementId, ZoneId=value.ZoneId, ZoneName=value.ZoneName, ZoneGeneration=value.ZoneGeneration, AdmissionAttemptId=value.AdmissionAttemptId, AdmissionPurpose=value.AdmissionPurpose, TransferId=value.TransferId, PermitId=value.PermitId, CommandEpoch=value.CommandEpoch, Sequence=value.Sequence, Operation=value.Operation, CommandInputHash=value.CommandInputHash, FrozenRequestByteCount=value.FrozenRequestByteCount };
    private static ZoneGatherPermitRecoveryClaim2 Claim(ZoneGatherPermitRecoveryOffer2 value, long currentConsumerEpoch) => new ZoneGatherPermitRecoveryClaim2 { ProtocolVersion=value.ProtocolVersion, SessionId=value.SessionId, UserId=value.UserId, AuthSessionId=value.AuthSessionId, SessionEpoch=value.SessionEpoch, ConsumerEpoch=value.ConsumerEpoch, ConsumerClaimId=value.ConsumerClaimId, GatewayInstanceId=value.GatewayInstanceId, RoutingOwnerFencingToken=value.RoutingOwnerFencingToken, PlacementId=value.PlacementId, ZoneId=value.ZoneId, ZoneName=value.ZoneName, ZoneGeneration=value.ZoneGeneration, AdmissionAttemptId=value.AdmissionAttemptId, AdmissionPurpose=value.AdmissionPurpose, TransferId=value.TransferId, PermitId=value.PermitId, CommandEpoch=value.CommandEpoch, Sequence=value.Sequence, Operation=value.Operation, CommandInputHash=value.CommandInputHash, FrozenRequestByteCount=value.FrozenRequestByteCount, LeaseHolderId=value.LeaseHolderId, LeaseRequestId=value.LeaseRequestId, LeaseMode=value.LeaseMode, LeaseRuntimeGeneration=value.LeaseRuntimeGeneration, LeaseFencingToken=value.LeaseFencingToken, LeaseExpiresUnixMilliseconds=value.LeaseExpiresUnixMilliseconds, CurrentConsumerEpoch=currentConsumerEpoch, CurrentConsumerClaimId=Id(100 + currentConsumerEpoch), CurrentGatewayInstanceId="recovery-gateway", CurrentRoutingOwnerFencingToken=100 + currentConsumerEpoch };
    private static ZoneGatherPermitRequest2Packet Copy(ZoneGatherPermitRequest2Packet value) => new ZoneGatherPermitRequest2Packet { ProtocolVersion=value.ProtocolVersion, SessionId=value.SessionId, UserId=value.UserId, AuthSessionId=value.AuthSessionId, SessionEpoch=value.SessionEpoch, ConsumerEpoch=value.ConsumerEpoch, ConsumerClaimId=value.ConsumerClaimId, GatewayInstanceId=value.GatewayInstanceId, RoutingOwnerFencingToken=value.RoutingOwnerFencingToken, PlacementId=value.PlacementId, ZoneId=value.ZoneId, ZoneName=value.ZoneName, ZoneGeneration=value.ZoneGeneration, AdmissionAttemptId=value.AdmissionAttemptId, AdmissionPurpose=value.AdmissionPurpose, TransferId=value.TransferId, PermitId=value.PermitId, CommandEpoch=value.CommandEpoch, Sequence=value.Sequence, Operation=value.Operation, CommandInputHash=value.CommandInputHash, FrozenRequestByteCount=value.FrozenRequestByteCount };
    private ZoneGatherPermitRequest2Packet Request(long sequence) => new ZoneGatherPermitRequest2Packet { SessionId=_join.SessionId, UserId=_join.UserId, AuthSessionId=_join.AuthSessionId, SessionEpoch=_join.SessionEpoch, ConsumerEpoch=_join.ConsumerEpoch, ConsumerClaimId=_join.ConsumerClaimId, GatewayInstanceId=_join.GatewayInstanceId, RoutingOwnerFencingToken=_join.RoutingOwnerFencingToken, PlacementId=_join.PlacementId, ZoneId=_join.ZoneId, ZoneName=_join.ZoneName, ZoneGeneration=_join.ZoneGeneration, AdmissionAttemptId=_join.AdmissionAttemptId, AdmissionPurpose="Initial", TransferId=string.Empty, PermitId=Id(80 + sequence), CommandEpoch=7, Sequence=sequence, Operation="Gather", CommandInputHash=new string('A', 64), FrozenRequestByteCount=1024 };
    private static ZoneGatherPermitRequest2Packet RequestFor(ClientJoin2Packet join, long sequence, string permitId) => new ZoneGatherPermitRequest2Packet { SessionId=join.SessionId, UserId=join.UserId, AuthSessionId=join.AuthSessionId, SessionEpoch=join.SessionEpoch, ConsumerEpoch=join.ConsumerEpoch, ConsumerClaimId=join.ConsumerClaimId, GatewayInstanceId=join.GatewayInstanceId, RoutingOwnerFencingToken=join.RoutingOwnerFencingToken, PlacementId=join.PlacementId, ZoneId=join.ZoneId, ZoneName=join.ZoneName, ZoneGeneration=join.ZoneGeneration, AdmissionAttemptId=join.AdmissionAttemptId, AdmissionPurpose=join.AdmissionPurpose, TransferId=join.TransferId, PermitId=permitId, CommandEpoch=7, Sequence=sequence, Operation="Gather", CommandInputHash=new string('A', 64), FrozenRequestByteCount=1024 };
    private static ClientJoin2Packet Join() => new ClientJoin2Packet { SessionId="session", UserId="alice", AuthSessionId=Id(1), SessionEpoch=2, ConsumerEpoch=3, ConsumerClaimId=Id(4), GatewayInstanceId="gateway", RoutingOwnerFencingToken=5, PlacementId=Id(6), ZoneId=Id(7), ZoneName="forest", ZoneGeneration=8, AdmissionAttemptId=Id(9), AdmissionPurpose="Initial", TransferId=string.Empty };
    private static ZoneLifecycleFullC2 C2(ClientJoin2Packet p)=>new ZoneLifecycleFullC2(p.ProtocolVersion,p.SessionId,p.UserId,p.AuthSessionId,p.SessionEpoch,p.ConsumerEpoch,p.ConsumerClaimId,p.GatewayInstanceId,p.RoutingOwnerFencingToken,p.PlacementId,p.ZoneId,p.ZoneName,p.ZoneGeneration,p.AdmissionAttemptId,p.AdmissionPurpose,p.TransferId);
    private static string Id(long value) => "00000000-0000-0000-0000-" + value.ToString("D12");

    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider,IZoneLifecycleAuthorityRuntimeWriteFaultProvider
    {
        private readonly object _gate = new object();
        private readonly Func<DateTime> _utcNow;
        private readonly List<string> _attemptPlacements = new List<string>();
        internal Provider(Func<DateTime> utcNow = null) { _utcNow = utcNow ?? (() => DateTime.UtcNow); }
        internal Func<int, ZoneOutboxIdentity, bool> Refresh { get; set; } = (_, __) => true;
        internal bool Current { get; set; }=true;
        internal SwitchableLifecycleFault LifecycleFaults { get; }=new SwitchableLifecycleFault();
        internal int AttemptCount { get { lock (_gate) return _attemptPlacements.Count; } }
        internal string[] AttemptPlacements { get { lock (_gate) return _attemptPlacements.ToArray(); } }
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) => new Lease(this, identity, mode);
        public IZoneLifecycleAuthorityWriteFaultInjector GetLifecycleWriteFaultInjector(ZoneOutboxIdentity identity,ZonePlacementOpenMode mode)=>LifecycleFaults;
        internal bool TryRefresh(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, long fencingToken, TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
        {
            lock (_gate)
            {
                if (minimumRemaining == TimeSpan.FromSeconds(11))
                {
                    _attemptPlacements.Add(identity.PlacementId);
                    if (!Refresh(_attemptPlacements.Count, identity)) { proof = null; return false; }
                }
                proof = new ZoneOutboxLeaseProof(identity, mode, fencingToken, new string('a', 32), new string('b', 32), _utcNow().AddMinutes(1));
                return true;
            }
        }
    }
    private sealed class SwitchableLifecycleFault:IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly object _gate=new object();private int _remaining=-1,_boundary;
        internal void FailNext(int boundary){lock(_gate){_boundary=boundary;_remaining=1;}}
        public void AfterFlush(int boundary){lock(_gate){if(_remaining>0&&boundary==_boundary&&--_remaining==0)throw new IOException("injected lifecycle persist fault");}}
    }
    private sealed class Lease : IZoneOutboxAuthoritativeLease
    {
        private readonly Provider _provider;
        public Lease(Provider provider, ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { _provider=provider; Identity=identity; Mode=mode; }
        public ZoneOutboxIdentity Identity { get; } public ZoneOutboxOwnershipMode Mode { get; } public long FencingToken => 1; public bool IsCurrent => _provider.Current;
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof) => _provider.TryRefresh(Identity, Mode, FencingToken, minimumRemaining, out proof);
        public void Dispose() { }
    }
}
