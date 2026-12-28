using System;
using System.IO;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

[TestFixture]
public sealed class ZoneNormalCloseCoordinatorTests
{
    private string _directory; private ZonePlacementOutboxRuntime _runtime; private ZoneOutboxRuntimeHost _host;
    private Provider _provider; private ToggleLifecycleFault _lifecycleFault; private ZoneLifecycleAuthorityHandle _authority;
    private ZoneOutboxLifecycleRegistry _lifecycle; private ZoneNormalCloseCoordinator _close; private ZoneOutboxTrustedConnectionContext _trusted; private ClientJoin2Packet _join;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "normal-close-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory);
        _provider = new Provider(); _lifecycleFault = new ToggleLifecycleFault(_provider); _provider.LifecycleFaults = _lifecycleFault;
        _runtime = new ZonePlacementOutboxRuntime(_provider, 4, 4, 16384); _lifecycle = new ZoneOutboxLifecycleRegistry(4); _host = new ZoneOutboxRuntimeHost(_runtime, _lifecycle);
        _host.AttachGatherPermits(new ZoneGatherPermitRegistry(_host, 4)); _close = new ZoneNormalCloseCoordinator(_host, 2); _host.AttachNormalClose(_close); _host.AttachSourceRetirement(new ZoneSourceRetirementCoordinator(_host, 4)); _trusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => true); _join = Join();
        _authority = AddActive(_join);
    }

    [TearDown]
    public void TearDown()
    {
        _host?.Dispose(); for (int i = 0; i < 200 && !_host.ShutdownCompleted; i++) { _host.DrainCompletions(); Thread.Sleep(2); }
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void BeginFencesNewProductionButAllowsPreBeginCancelAndExactPermitReleaseThenReadiesZero()
    {
        Assert.That(_runtime.TryReserveEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("before"), DateTime.UtcNow, out ZonePlacementOutboxReservationTicket eventTicket), Is.True);
        ZoneGatherPermitRequest2Packet permit = Gather(); Assert.That(_host.GatherPermits.TryRequest(permit, _trusted, out _), Is.True);
        DrainGatherGrant(permit.PermitId);
        ZoneNormalCloseBegin2Packet begin = Begin(); Assert.That(_close.TryBegin(begin, _trusted, out _), Is.True); Assert.That(_close.TryBegin(Copy(begin), _trusted, out _), Is.True);
        DrainUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(_runtime.TryReserveEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("after"), DateTime.UtcNow, out _), Is.False);
        ZoneGatherPermitRequest2Packet later = Gather(); later.PermitId = Id(99); later.Sequence = 2; Assert.That(_host.GatherPermits.TryRequest(later, _trusted, out _), Is.False);
        Assert.That(_runtime.TryCancelReservation(eventTicket), Is.True); Assert.That(_host.GatherPermits.TryRelease(Release(permit), _trusted, out _), Is.True);
        ZoneNormalCloseReady2Packet ready = null; DrainUntil(() => ready != null || _host.TryDequeueNormalCloseReady(out ready));
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False, "one readiness transition is coalesced");
        Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.CloseEligible));
    }

    [Test]
    public void PreBeginCommitCompletesNormallyThenSavedEventMustAckBeforeReady()
    {
        bool durable = false; Assert.That(_runtime.TryReserveEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("before"), DateTime.UtcNow, out ZonePlacementOutboxReservationTicket ticket), Is.True);
        Assert.That(_close.TryBegin(Begin(), _trusted, out _), Is.True); Assert.That(_runtime.TryCommitReservation(ticket, c => durable = c.Kind == ZonePlacementOutboxCompletionKind.DurableEnqueued), Is.True);
        DrainUntil(() => durable); Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);
        ZonePlacementOutboxCompletion read = null; Assert.That(_runtime.TryReadOldestPending(_join.PlacementId, c => read = c), Is.True); DrainUntil(() => read != null);
        Assert.That(read.Error, Is.Null); Assert.That(read.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.ReadOldestPending)); Assert.That(read.Event, Is.Not.Null);
        ZoneProgressEvent saved = read.Event;
        Assert.That(_runtime.TryAcknowledgeTerminal(_join.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(saved, true, "Ok", saved.EventId)), Is.True);
        ZoneNormalCloseReady2Packet ready = null; DrainUntil(() => ready != null || _host.TryDequeueNormalCloseReady(out ready));
        Assert.That(ready.FinalEventSequence, Is.EqualTo(saved.EventSequence)); Assert.That(_close.AllowsSourceRetirement(Source(ready)), Is.True);
        ZoneSourceRetire2Packet wrongReason = Source(ready); wrongReason.RetirementReason = "Switch"; Assert.That(_close.AllowsSourceRetirement(wrongReason), Is.False); Assert.That(_close.HasPlacement(_join.PlacementId), Is.True);
        ZoneSourceRetire2Packet wrongSequence = Source(ready); wrongSequence.FinalEventSequence++; Assert.That(_close.NotifySourceRetirementAccepted(wrongSequence), Is.False);
        ZoneSourceRetire2Packet wrongRetirement = Source(ready); wrongRetirement.RetirementId = Id(900); Assert.That(_close.NotifySourceRetirementAccepted(wrongRetirement), Is.False);
        Assert.That(_close.CountForTests, Is.EqualTo(1), "wrong reason, sequence, C2, or RetirementId must retain Ready");
        Assert.That(_close.NotifySourceRetirementAccepted(Source(ready)), Is.True); Assert.That(_close.CountForTests, Is.EqualTo(0));
    }

    [Test]
    public void LifecycleRetirementFlushesRecordedAcceptedReceiptReadyAndConfirmedBeforeEachEffect()
    {
        ZoneSourceRetire2Packet request = BeginLifecycleRetirement();
        Assert.That(_host.SourceRetirement.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet early), Is.True);
        Assert.That(early, Is.Null, "the preallocated receipt is not externally visible before ReceiptReady is durable");

        ZoneSourceRetireLocalLeaveClaim firstClaim = null;
        DrainUntil(() => firstClaim != null || _host.TryClaimSourceRetired(out firstClaim));
        Assert.That(firstClaim.RequiresLocalLeave, Is.True);
        Assert.That(_authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.RetirementAccepted));
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(firstClaim, out early), Is.False);
        Assert.That(early, Is.Null);

        ZoneSourceRetireLocalLeaveClaim receiptClaim = null;
        DrainUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.ReceiptReady &&
            (receiptClaim != null || _host.TryClaimSourceRetired(out receiptClaim)));
        Assert.That(receiptClaim.RequiresLocalLeave, Is.False);
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(receiptClaim, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        Assert.That(receipt.ReceiptId, Is.Not.Empty);
        Assert.That(_host.SourceRetirement.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet replay), Is.True);
        Assert.That(replay.ReceiptId, Is.EqualTo(receipt.ReceiptId));

        ZoneSourceRetireConfirm2Packet confirm = Confirm(receipt);
        Assert.That(_host.SourceRetirement.TryApplyNormalRetirement(confirm, _trusted, out _), Is.False,
            "Confirmed must be durable before ordinary Applied is exposed");
        DrainUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.Confirmed);
        _host.DrainCompletions();
        Assert.That(_host.SourceRetirement.TryApplyNormalRetirement(confirm, _trusted, out ZoneNormalRetirementApplied2Packet applied), Is.True);
        Assert.That(applied.SourceRetireReceiptId, Is.EqualTo(receipt.ReceiptId));
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
        Assert.That(_host.SourceRetirement.CompleteNormalRetirementAppliedReceipt(AppliedReceipt(applied), _trusted), Is.True);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.Zero);
    }

    [Test]
    public void LifecycleRetirementRetainsDurableProgressAcrossPeerLossAndOnlyExactRebindContinues()
    {
        bool oldCurrent = true;
        var oldTrusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => oldCurrent);
        ZoneNormalCloseReady2Packet ready = BeginReady(); ZoneSourceRetire2Packet request = Source(ready);
        Assert.That(_host.SourceRetirement.TryRequest(request, oldTrusted, out _), Is.True);
        Assert.That(_close.NotifySourceRetirementAccepted(request), Is.True);
        oldCurrent = false;
        for (int i = 0; i < 20; i++) { _host.DrainCompletions(); Thread.Sleep(1); }
        Assert.That(_runtime.GetState(request.PlacementId), Is.Not.EqualTo(ZonePlacementOutboxState.Closed));
        Assert.That(_host.TryClaimSourceRetired(out _), Is.False);

        var liveForeign = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => true);
        ZoneSourceRetire2Packet conflict = Copy(request); conflict.ConsumerClaimId = Id(999);
        Assert.That(_host.SourceRetirement.TryRequest(conflict, liveForeign, out _), Is.False);
        Assert.That(_host.SourceRetirement.TryRequest(Copy(request), liveForeign, out _), Is.True);
        ZoneSourceRetireLocalLeaveClaim claim = null;
        DrainUntil(() => claim != null || _host.TryClaimSourceRetired(out claim));
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(claim, out _), Is.False);
    }

    [Test]
    public void RecoveryClosePersistsConfirmedButRetainsMetadataAndNeverCreatesOrdinaryApplied()
    {
        ZoneNormalCloseReady2Packet ready = BeginReady();
        ZoneLifecycleAuthorityRecord current = _authority.Current;
        var recovered = new ZoneLifecycleAuthorityRecord(current.Generation + 1, current.Role, current.Phase,
            current.PermitPhase, current.OperationIntent, ZoneLifecycleRecoveryAction.RecoveryClose,
            current.OriginalC2, current.OriginalLease, current.Outbox,
            new ZoneLifecycleCorrelations(Id(700), current.Correlations.RetirementId),
            current.Receipt, current.LatestPermit, current.Handoff);
        Persist(_authority, recovered);

        ZoneSourceRetire2Packet request = Source(ready);
        Assert.That(_host.SourceRetirement.TryRequest(request, _trusted, out _), Is.True);
        ZoneSourceRetireLocalLeaveClaim leave = null;
        DrainUntil(() => leave != null || _host.TryClaimSourceRetired(out leave));
        Assert.That(leave.RequiresLocalLeave, Is.True);
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(leave, out _), Is.False);
        ZoneSourceRetireLocalLeaveClaim delivery = null;
        DrainUntil(() => delivery != null || _host.TryClaimSourceRetired(out delivery));
        Assert.That(delivery.RequiresLocalLeave, Is.False);
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(delivery, out ZoneSourceRetireReceipt2Packet receipt), Is.True);

        ZoneSourceRetireConfirm2Packet confirm = Confirm(receipt);
        Assert.That(_host.SourceRetirement.TryApplyNormalRetirement(confirm, _trusted, out _), Is.False);
        DrainUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.Confirmed);
        _host.DrainCompletions();
        Assert.That(_host.SourceRetirement.TryApplyNormalRetirement(confirm, _trusted, out _), Is.False,
            "recovery Confirmed is retained for the later DB completion gate and cannot mint ordinary Applied");
        Assert.That(_host.SourceRetirement.TryConfirm(confirm, _trusted), Is.False);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
        Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
    }

    [TestCase((int)ZoneLifecycleAuthorityPhase.LifecycleRecorded, 1)]
    [TestCase((int)ZoneLifecycleAuthorityPhase.LifecycleRecorded, 3)]
    [TestCase((int)ZoneLifecycleAuthorityPhase.RetirementAccepted, 1)]
    [TestCase((int)ZoneLifecycleAuthorityPhase.RetirementAccepted, 3)]
    [TestCase((int)ZoneLifecycleAuthorityPhase.ReceiptReady, 1)]
    [TestCase((int)ZoneLifecycleAuthorityPhase.ReceiptReady, 3)]
    [TestCase((int)ZoneLifecycleAuthorityPhase.Confirmed, 1)]
    [TestCase((int)ZoneLifecycleAuthorityPhase.Confirmed, 3)]
    public void FailedAcceptedLifecycleBoundaryRetainsObligationAndNeverAdvancesItsReportedEffect(
        int targetValue, int boundary)
    {
        var target = (ZoneLifecycleAuthorityPhase)targetValue;
        ZoneNormalCloseReady2Packet ready = BeginReady(); ZoneSourceRetire2Packet request = Source(ready);
        _lifecycleFault.FailBoundary = boundary;
        if (target == ZoneLifecycleAuthorityPhase.LifecycleRecorded) _lifecycleFault.Armed = true;
        Assert.That(_host.SourceRetirement.TryRequest(request, _trusted, out _), Is.True);
        Assert.That(_close.NotifySourceRetirementAccepted(request), Is.True);

        if (target == ZoneLifecycleAuthorityPhase.RetirementAccepted)
        {
            WaitUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.LifecycleRecorded);
            _lifecycleFault.Armed = true;
        }
        if (target == ZoneLifecycleAuthorityPhase.LifecycleRecorded || target == ZoneLifecycleAuthorityPhase.RetirementAccepted)
        {
            for (int i = 0; i < 30; i++) { _host.DrainCompletions(); Thread.Sleep(1); }
            Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
            Assert.That(_host.SourceRetirement.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet unavailable), Is.True);
            Assert.That(unavailable, Is.Null);
            Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
            return;
        }

        ZoneSourceRetireLocalLeaveClaim claim = null;
        DrainUntil(() => claim != null || _host.TryClaimSourceRetired(out claim));
        Assert.That(claim.RequiresLocalLeave, Is.True);
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(claim, out _), Is.False);

        if (target == ZoneLifecycleAuthorityPhase.ReceiptReady) _lifecycleFault.Armed = true;
        for (int i = 0; i < 30; i++) { _host.DrainCompletions(); Thread.Sleep(1); }
        if (target == ZoneLifecycleAuthorityPhase.ReceiptReady)
        {
            Assert.That(_host.SourceRetirement.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet unavailable), Is.True);
            Assert.That(unavailable, Is.Null, "a failed ReceiptReady flush cannot expose the preallocated receipt");
            Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
            Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
            return;
        }

        ZoneSourceRetireLocalLeaveClaim delivery = null;
        DrainUntil(() => delivery != null || _host.TryClaimSourceRetired(out delivery));
        Assert.That(delivery.RequiresLocalLeave, Is.False, "durable ReceiptReady only queues receipt delivery; local leave is not repeated");
        Assert.That(_host.SourceRetirement.TryCompleteLocalRetirement(delivery, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        _lifecycleFault.Armed = true;
        Assert.That(_host.SourceRetirement.TryApplyNormalRetirement(Confirm(receipt), _trusted, out _), Is.False);
        for (int i = 0; i < 30; i++) { _host.DrainCompletions(); Thread.Sleep(1); }
        Assert.That(_host.SourceRetirement.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet replay), Is.True);
        Assert.That(replay.ReceiptId, Is.Not.Empty, "ReceiptReady was already durable before the failed Confirmed write");
        Assert.That(_host.SourceRetirement.TryApplyNormalRetirement(Confirm(replay), _trusted, out _), Is.False,
            "a failed Confirmed flush cannot expose Applied");
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(1));
    }

    [Test]
    public void CapacityTwoHoldsThroughReadyAndOnlyExactAcceptedRetirementAllowsReuse()
    {
        ClientJoin2Packet second = Join(21); ClientJoin2Packet third = Join(41); AddActive(second); AddActive(third);
        ZoneNormalCloseBegin2Packet firstBegin = Begin(_join, 77); ZoneNormalCloseBegin2Packet secondBegin = Begin(second, 78); ZoneNormalCloseBegin2Packet thirdBegin = Begin(third, 79);
        Assert.That(_close.TryBegin(firstBegin, _trusted, out _), Is.True); Assert.That(_close.TryBegin(secondBegin, _trusted, out _), Is.True);
        Assert.That(_close.TryBegin(thirdBegin, _trusted, out _), Is.False, "the third distinct placement cannot exceed A=2");
        ZoneNormalCloseBegin2Packet samePlacementConflict = Copy(firstBegin); samePlacementConflict.RetirementId = Id(99);
        Assert.That(_close.TryBegin(samePlacementConflict, _trusted, out _), Is.False); Assert.That(_close.CountForTests, Is.EqualTo(2));

        ZoneNormalCloseReady2Packet firstReady = null; DrainUntil(() => _close.TryBegin(Copy(firstBegin), _trusted, out firstReady) && firstReady != null);
        Assert.That(_close.CountForTests, Is.EqualTo(2), "Ready delivery and an empty transport queue cannot release capacity");
        ZoneSourceRetire2Packet wrong = Source(firstReady); wrong.ConsumerClaimId = Id(999);
        Assert.That(_close.NotifySourceRetirementAccepted(wrong), Is.False); Assert.That(_close.TryBegin(thirdBegin, _trusted, out _), Is.False);
        ZoneSourceRetire2Packet accepted = Source(firstReady);
        Assert.That(_host.SourceRetirement.TryRequest(accepted, _trusted, out _), Is.True,
            "P3b accepts the bounded exact command while durable retirement proceeds asynchronously");
        Assert.That(_close.NotifySourceRetirementAccepted(accepted), Is.True);
        Assert.That(_close.TryBegin(thirdBegin, _trusted, out _), Is.True, "only the exact source-retirement acceptance returns the slot");
    }

    [Test]
    public void ReleasePendingPermitAndCommittedReservationBlockSealButSenderProofAndAckContinue()
    {
        ZoneGatherPermitRequest2Packet permit = Gather(); Assert.That(_host.GatherPermits.TryRequest(permit, _trusted, out _), Is.True);
        DrainGatherGrant(permit.PermitId);
        Assert.That(_runtime.TryReserveEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("pending-death"), DateTime.UtcNow, out ZonePlacementOutboxReservationTicket ticket), Is.True);
        Assert.That(_close.TryBegin(Begin(), _trusted, out _), Is.True);
        bool pendingDeathDurable = false; Assert.That(_runtime.TryCommitReservation(ticket, c => pendingDeathDurable = c.Kind == ZonePlacementOutboxCompletionKind.DurableEnqueued), Is.True);
        DrainUntil(()=>_authority.Current.Phase==ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(_host.GatherPermits.TryRelease(Release(permit), _trusted, out _), Is.True);
        _close.DrainMainLoop(); Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False, "Commit and ReleasePending remain production obligations before their main-loop callbacks");
        ZoneGatherPermitReleaseReceipt2Packet releaseReceipt=null;
        DrainUntil(() =>
        {
            int budget=_host.GatherPermits.PendingOutboundCountForDrain;
            for(int i=0;i<budget&&_host.TryDequeueGatherPermitControl(out object control);i++)
                if(control is ZoneGatherPermitReleaseReceipt2Packet value)releaseReceipt=value;
            return pendingDeathDurable && releaseReceipt!=null && _host.GatherPermits.ActiveCountForPlacement(_join.PlacementId) == 0 &&
                _authority.Current.Phase == ZoneLifecycleAuthorityPhase.Draining;
        });
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False, "the saved event remains unacknowledged");

        ZoneProgressEvent saved = null; ZoneOutboxLeaseProof proof = null;
        Assert.That(_runtime.TryReadOldestPendingForTransport(_join.PlacementId, c => { saved = c.Event; proof = c.LeaseProof; }), Is.True);
        DrainUntil(() => saved != null && proof != null);
        Assert.That(_runtime.TryRefreshTransportProof(Identity(_join), TimeSpan.FromSeconds(11)), Is.True);
        Assert.That(_runtime.TryAcknowledgeTerminal(_join.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(saved, true, "Ok", saved.EventId)), Is.True);
        ZoneNormalCloseReady2Packet ready = null; DrainUntil(() => ready != null || _host.TryDequeueNormalCloseReady(out ready));
        Assert.That(ready.FinalEventSequence, Is.EqualTo(1));
    }

    [Test]
    public void ConflictsCapacityAndStaleTrustedPeerHaveNoCloseEffects()
    {
        ZoneOutboxTrustedConnectionContext stale = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => false); ZoneNormalCloseBegin2Packet begin = Begin();
        Assert.That(_close.TryBegin(begin, stale, out _), Is.False); Assert.That(_close.CountForTests, Is.EqualTo(0)); Assert.That(_runtime.TryReserveEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("still-open"), DateTime.UtcNow, out ZonePlacementOutboxReservationTicket ticket), Is.True); Assert.That(_runtime.TryCancelReservation(ticket), Is.True);
        Assert.That(_close.TryBegin(begin, _trusted, out _), Is.True); ZoneNormalCloseBegin2Packet conflict = Copy(begin); conflict.RetirementId = Id(88); Assert.That(_close.TryBegin(conflict, _trusted, out _), Is.False); Assert.That(_close.CountForTests, Is.EqualTo(1));
    }

    [Test]
    public void ShutdownCannotSynthesizeReadyOrAcceptedRetirement()
    {
        Assert.That(_close.TryBegin(Begin(), _trusted, out _), Is.True);
        _host.Dispose(); DrainUntil(() => _host.ShutdownCompleted);
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);
        Assert.That(_close.NotifySourceRetirementAccepted(Source(new ZoneNormalCloseReady2Packet { PlacementId = _join.PlacementId })), Is.False);
        Assert.That(_runtime.ShutdownReady, Is.True);
    }

    [Test]
    public void WorkerFatalCannotSynthesizeReadyOrRunSealOrRetirement()
    {
        Assert.That(_close.TryBegin(Begin(), _trusted, out _), Is.True);
        ZoneProgressPersistenceWorker worker = (ZoneProgressPersistenceWorker)typeof(ZonePlacementOutboxRuntime).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_runtime);
        Assert.That(worker.TryEnqueue("fatal-normal-close", () => throw new InvalidOperationException("fatal-normal-close")), Is.True);
        DateTime deadline = DateTime.UtcNow.AddSeconds(3); while (!worker.IsStopped && DateTime.UtcNow < deadline) Thread.Sleep(2);
        Assert.That(worker.IsStopped, Is.True); DrainUntil(() => _runtime.ShutdownReady);
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);
        Assert.That(_runtime.RequestSeal(_join.PlacementId), Is.False);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_close.CountForTests, Is.EqualTo(1), "fault cannot masquerade as an accepted source retirement");
    }

    [Test]
    public void LifecycleCloseFlushesEveryPhaseBeforeTheDependentEffectAndReady()
    {
        ZoneNormalCloseBegin2Packet caller = Begin(); ZoneNormalCloseBegin2Packet frozen = Copy(caller);
        Assert.That(_close.TryBegin(caller, _trusted, out _), Is.True);
        caller.UserId = "mutated"; caller.RetirementId = Id(999);

        WaitUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.DrainIntent);
        Assert.That(_runtime.TryGetNormalCloseDrainStatus(_join.PlacementId, out _, out _, out _), Is.False,
            "the in-memory drain fence waits for the durable DrainIntent completion boundary");
        Assert.That(_runtime.TryReserveEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("after-intent"), DateTime.UtcNow, out _), Is.False,
            "the durable authority already closes gameplay while its completion awaits the main loop");

        _host.DrainCompletions();
        Assert.That(_runtime.TryGetNormalCloseDrainStatus(_join.PlacementId, out _, out _, out _), Is.True);
        Assert.That(_authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.DrainIntent));
        _host.DrainCompletions();
        WaitUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.Draining);
        Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active),
            "Seal waits until the durable Draining completion is delivered");

        _host.DrainCompletions();
        WaitUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.CloseEligible);
        Assert.That(_authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Draining));
        _host.DrainCompletions();
        WaitUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.DrainReady);
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);
        _host.DrainCompletions();
        WaitUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.LifecycleIntent);
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False,
            "Ready waits for the LifecycleIntent completion and current-owner recheck");
        _host.DrainCompletions();
        Assert.That(_host.TryDequeueNormalCloseReady(out ZoneNormalCloseReady2Packet ready), Is.True);
        Assert.That(ready.UserId, Is.EqualTo(frozen.UserId));
        Assert.That(ready.RetirementId, Is.EqualTo(frozen.RetirementId));
        Assert.That(ready.FinalEventSequence, Is.EqualTo(0));
    }

    [Test]
    public void FullControlCapacityDefersWithoutLosingTheBoundedCloseOrFencingProduction()
    {
        ZoneProgressPersistenceWorker worker = Worker();
        using var blocking = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        Assert.That(worker.TryEnqueue("normal-close-capacity-block", () => { blocking.Set(); release.Wait(); }), Is.True);
        Assert.That(blocking.Wait(2000), Is.True);
        for (int i = 0; i < 4; i++) Assert.That(_runtime.TryReadOldestPending(_join.PlacementId), Is.True);

        ZoneNormalCloseBegin2Packet begin = Begin(); Assert.That(_close.TryBegin(begin, _trusted, out _), Is.True);
        Assert.That(_close.CountForTests, Is.EqualTo(1));
        Assert.That(_authority.Current.Phase, Is.EqualTo(ZoneLifecycleAuthorityPhase.Active));
        Assert.That(_runtime.TryReserveEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("still-open"), DateTime.UtcNow,
            out ZonePlacementOutboxReservationTicket ticket), Is.True);
        Assert.That(_runtime.TryCancelReservation(ticket), Is.True);
        Assert.That(_close.TryBegin(Copy(begin), _trusted, out _), Is.True, "exact duplicate coalesces while deferred");

        release.Set();
        ZoneNormalCloseReady2Packet ready = null;
        DrainUntil(() => ready != null || _host.TryDequeueNormalCloseReady(out ready));
        Assert.That(ready.RetirementId, Is.EqualTo(begin.RetirementId));
    }

    [Test]
    public void LostPeerAfterDrainIntentCannotAdvanceUntilExactCurrentPeerRebinds()
    {
        bool oldCurrent = true;
        var oldTrusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => oldCurrent);
        ZoneNormalCloseBegin2Packet begin = Begin(); Assert.That(_close.TryBegin(begin, oldTrusted, out _), Is.True);
        WaitUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.DrainIntent);
        oldCurrent = false; _host.DrainCompletions();
        Assert.That(_runtime.TryGetNormalCloseDrainStatus(_join.PlacementId, out _, out _, out _), Is.False);
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);

        var currentTrusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => true);
        ZoneNormalCloseBegin2Packet wrong = Copy(begin); wrong.RetirementId = Id(998);
        Assert.That(_close.TryBegin(wrong, currentTrusted, out _), Is.False);
        Assert.That(_close.TryBegin(Copy(begin), currentTrusted, out _), Is.True);
        ZoneNormalCloseReady2Packet ready = null;
        DrainUntil(() => ready != null || _host.TryDequeueNormalCloseReady(out ready));
        Assert.That(ready.RetirementId, Is.EqualTo(begin.RetirementId));
    }

    [Test]
    public void PeerLossAfterLifecycleIntentFlushCannotPublishReadyUntilExactRebind()
    {
        bool oldCurrent = true;
        var oldTrusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => oldCurrent);
        ZoneNormalCloseBegin2Packet begin = Begin(); Assert.That(_close.TryBegin(begin, oldTrusted, out _), Is.True);
        DrainUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.DrainReady);
        _host.DrainCompletions();
        WaitUntil(() => _authority.Current.Phase == ZoneLifecycleAuthorityPhase.LifecycleIntent);
        oldCurrent = false; _host.DrainCompletions();
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);

        bool current = true;
        var currentTrusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => current);
        Assert.That(_close.TryBegin(Copy(begin), currentTrusted, out ZoneNormalCloseReady2Packet immediate), Is.True);
        Assert.That(immediate, Is.Null, "the current peer must observe the retained durable transition on the main loop");
        _host.DrainCompletions();
        current = false;
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False,
            "a queued Ready cannot cross a peer-loss boundary");
        var rebound = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => true);
        Assert.That(_close.TryBegin(Copy(begin), rebound, out ZoneNormalCloseReady2Packet ready), Is.True);
        Assert.That(ready, Is.Not.Null, "the exact Begin retry is the stable Ready replay for a rebound peer");
        Assert.That(ready.RetirementId, Is.EqualTo(begin.RetirementId));
    }

    [Test]
    public void FailedDrainIntentFlushKeepsTheCloseObligationWithoutReadyOrRetirement()
    {
        _lifecycleFault.Armed = true;
        Assert.That(_close.TryBegin(Begin(), _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);
        Assert.That(_host.SourceRetirement.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_close.CountForTests, Is.EqualTo(1));
    }

    [Test]
    public void LeaseLossAtTheDrainIntentFlushCannotApplyTheRuntimeFenceOrPublishReady()
    {
        _lifecycleFault.LoseLease = true;
        Assert.That(_close.TryBegin(Begin(), _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_runtime.TryGetNormalCloseDrainStatus(_join.PlacementId, out _, out _, out _), Is.False);
        Assert.That(_host.TryDequeueNormalCloseReady(out _), Is.False);
        Assert.That(_close.CountForTests, Is.EqualTo(1));
    }

    [Test]
    public void LifecycleAbsentCannotFallBackToTheLegacyClosePath()
    {
        ClientJoin2Packet join = Join(81); var provider = new Provider();
        var runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096);
        var lifecycle = new ZoneOutboxLifecycleRegistry(1); var host = new ZoneOutboxRuntimeHost(runtime, lifecycle);
        host.AttachGatherPermits(new ZoneGatherPermitRegistry(host, 1)); var close = new ZoneNormalCloseCoordinator(host, 1);
        host.AttachNormalClose(close); host.AttachSourceRetirement(new ZoneSourceRetirementCoordinator(host, 1));
        try
        {
            var trusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => true);
            Assert.That(lifecycle.TryAdoptActive(join, Identity(join), new ZoneOutboxLifecycleSenderState(), trusted, out _),
                Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
            Assert.That(runtime.TryOpen(Identity(join), new ZoneOutboxLimits(1, 4096, TimeSpan.FromMinutes(1), 4096),
                Path.Combine(_directory, "legacy-only.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.True);
            DrainUntil(host, () => runtime.GetState(join.PlacementId) == ZonePlacementOutboxState.Active);
            Assert.That(close.TryBegin(Begin(join, 97), trusted, out _), Is.False);
            Assert.That(close.CountForTests, Is.EqualTo(0));
            Assert.That(runtime.TryReserveEvent(join.PlacementId, ZoneEventDraft.EnemyKilled("legacy-remains-open"), DateTime.UtcNow, out ZonePlacementOutboxReservationTicket ticket), Is.True);
            Assert.That(runtime.TryCancelReservation(ticket), Is.True);
        }
        finally
        {
            host.Dispose(); DrainUntil(host, () => host.ShutdownCompleted);
        }
    }

    private void DrainUntil(Func<bool> done) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(2); } _host.DrainCompletions(); Assert.That(done(), Is.True); }
    private void DrainGatherGrant(string permitId)
    {
        ZoneGatherPermitGrant2Packet grant=null;
        DateTime deadline=DateTime.UtcNow.AddSeconds(5);
        while(grant==null&&DateTime.UtcNow<deadline)
        {
            _host.DrainCompletions();
            if(_host.TryDequeueGatherPermitControl(out object packet)&&packet is ZoneGatherPermitGrant2Packet value&&value.PermitId==permitId)grant=value;
            Thread.Sleep(2);
        }
        Assert.That(grant,Is.Not.Null,"durable Gather Grant did not become publishable; phase="+_authority.Current.PermitPhase+", runtime="+_runtime.GetState(_join.PlacementId)+", active="+_host.GatherPermits.ActiveCountForTests);
    }
    private static void DrainUntil(ZoneOutboxRuntimeHost host, Func<bool> done) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) { host.DrainCompletions(); Thread.Sleep(2); } host.DrainCompletions(); Assert.That(done(), Is.True); }
    private static void WaitUntil(Func<bool> done) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) Thread.Sleep(2); Assert.That(done(), Is.True); }
    private ZoneProgressPersistenceWorker Worker() => (ZoneProgressPersistenceWorker)typeof(ZonePlacementOutboxRuntime).GetField("_worker", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_runtime);
    private static ZoneOutboxIdentity Identity(ClientJoin2Packet p) => new ZoneOutboxIdentity(p.ZoneId, p.ZoneGeneration, p.UserId, p.SessionEpoch, p.PlacementId);
    private ZoneLifecycleAuthorityHandle AddActive(ClientJoin2Packet join)
    {
        ZoneOutboxIdentity identity = Identity(join); Assert.That(_lifecycle.TryAdoptActive(join, identity, new ZoneOutboxLifecycleSenderState(), _trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        ZoneLifecycleAuthorityHandle authority = null; ZoneLifecycleFullC2 c2 = C2(join);
        var request = new ZoneLifecycleAuthorizedOpenRequest(c2, _directory, 4, ZoneLifecycleAuthoritySidecar.RequiredDiskBytes(4));
        string path = new ZoneOutboxStorageLocator(_directory).GetPath(identity);
        Assert.That(_runtime.TryOpenAuthorized(request, new ZoneOutboxLimits(4, 4096, TimeSpan.FromMinutes(1), 16384), path,
            c => authority = c.Kind == ZonePlacementOutboxCompletionKind.OpenSucceeded ? c.Authority : null), Is.True);
        DrainUntil(() => authority != null);
        var open = new ZoneLifecycleOutboxSnapshot(c2.PlacementIdentity(), ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        Persist(authority, new ZoneLifecycleAuthorityRecord(authority.Current.Generation + 1, authority.Current.Role,
            ZoneLifecycleAuthorityPhase.CommitIntent, authority.Current.PermitPhase, authority.Current.OperationIntent,
            authority.Current.RecoveryAction, authority.Current.OriginalC2, authority.Current.OriginalLease, open,
            authority.Current.Correlations, authority.Current.Receipt, authority.Current.LatestPermit, authority.Current.Handoff));
        Persist(authority, new ZoneLifecycleAuthorityRecord(authority.Current.Generation + 1, authority.Current.Role,
            ZoneLifecycleAuthorityPhase.Active, authority.Current.PermitPhase, authority.Current.OperationIntent,
            authority.Current.RecoveryAction, authority.Current.OriginalC2, authority.Current.OriginalLease, open,
            authority.Current.Correlations, authority.Current.Receipt, authority.Current.LatestPermit, authority.Current.Handoff));
        return authority;
    }
    private void Persist(ZoneLifecycleAuthorityHandle authority, ZoneLifecycleAuthorityRecord next)
    {
        ZonePlacementOutboxCompletion completion = null;
        Assert.That(_runtime.TryPersistLifecycleAuthority(next.OriginalC2.PlacementId, next, c => completion = c), Is.True);
        DrainUntil(() => completion != null);
        Assert.That(completion.Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.LifecycleAuthorityPersisted));
        Assert.That(completion.Authority, Is.SameAs(authority));
    }
    private ZoneNormalCloseBegin2Packet Begin() => Begin(_join, 77);
    private ZoneNormalCloseReady2Packet BeginReady()
    {
        Assert.That(_close.TryBegin(Begin(), _trusted, out _), Is.True);
        ZoneNormalCloseReady2Packet ready = null;
        DrainUntil(() => ready != null || _host.TryDequeueNormalCloseReady(out ready));
        return ready;
    }
    private ZoneSourceRetire2Packet BeginLifecycleRetirement()
    {
        ZoneNormalCloseReady2Packet ready = BeginReady(); ZoneSourceRetire2Packet request = Source(ready);
        Assert.That(_host.SourceRetirement.TryRequest(request, _trusted, out _), Is.True);
        Assert.That(_close.NotifySourceRetirementAccepted(request), Is.True);
        return request;
    }
    private static ZoneNormalCloseBegin2Packet Begin(ClientJoin2Packet p, int retirement) => new ZoneNormalCloseBegin2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=Id(retirement) };
    private ZoneGatherPermitRequest2Packet Gather() => new ZoneGatherPermitRequest2Packet { SessionId=_join.SessionId, UserId=_join.UserId, AuthSessionId=_join.AuthSessionId, SessionEpoch=_join.SessionEpoch, ConsumerEpoch=_join.ConsumerEpoch, ConsumerClaimId=_join.ConsumerClaimId, GatewayInstanceId=_join.GatewayInstanceId, RoutingOwnerFencingToken=_join.RoutingOwnerFencingToken, PlacementId=_join.PlacementId, ZoneId=_join.ZoneId, ZoneName=_join.ZoneName, ZoneGeneration=_join.ZoneGeneration, AdmissionAttemptId=_join.AdmissionAttemptId, AdmissionPurpose=_join.AdmissionPurpose, TransferId=_join.TransferId, PermitId=Id(17), CommandEpoch=1, Sequence=1, Operation="Gather", CommandInputHash=new string('A', 64), FrozenRequestByteCount=1 };
    private static ZoneGatherPermitRelease2Packet Release(ZoneGatherPermitRequest2Packet p) => new ZoneGatherPermitRelease2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };
    private static ZoneSourceRetire2Packet Source(ZoneNormalCloseReady2Packet p) => new ZoneSourceRetire2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason="Close", FinalEventSequence=p.FinalEventSequence };
    private static ZoneSourceRetireConfirm2Packet Confirm(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetireConfirm2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=p.ReceiptId };
    private static ZoneNormalRetirementAppliedReceipt2Packet AppliedReceipt(ZoneNormalRetirementApplied2Packet p) => new ZoneNormalRetirementAppliedReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, SourceRetireReceiptId=p.SourceRetireReceiptId, AppliedId=p.AppliedId };
    private static ZoneSourceRetire2Packet Copy(ZoneSourceRetire2Packet p) => new ZoneSourceRetire2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence };
    private static ZoneNormalCloseBegin2Packet Copy(ZoneNormalCloseBegin2Packet p) => new ZoneNormalCloseBegin2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId };
    private static ClientJoin2Packet Join(int seed = 1) => new ClientJoin2Packet { ProtocolVersion=2, SessionId="s"+seed, UserId="u"+seed, AuthSessionId=Id(seed), SessionEpoch=2, ConsumerEpoch=3, ConsumerClaimId=Id(seed+1), GatewayInstanceId="g", RoutingOwnerFencingToken=4, PlacementId=Id(seed+2), ZoneId=Id(400), ZoneName="zone", ZoneGeneration=5, AdmissionAttemptId=Id(seed+4), AdmissionPurpose="Initial", TransferId=string.Empty };
    private static ZoneLifecycleFullC2 C2(ClientJoin2Packet p) => new ZoneLifecycleFullC2(p.ProtocolVersion, p.SessionId,
        p.UserId, p.AuthSessionId, p.SessionEpoch, p.ConsumerEpoch, p.ConsumerClaimId, p.GatewayInstanceId,
        p.RoutingOwnerFencingToken, p.PlacementId, p.ZoneId, p.ZoneName, p.ZoneGeneration,
        p.AdmissionAttemptId, p.AdmissionPurpose, p.TransferId);
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider, IZoneLifecycleAuthorityRuntimeWriteFaultProvider
    {
        internal bool Current = true; internal DateTime ExpiresUtc = DateTime.UtcNow.AddHours(1);
        internal IZoneLifecycleAuthorityWriteFaultInjector LifecycleFaults;
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) => new Lease(identity, mode, this);
        public IZoneLifecycleAuthorityWriteFaultInjector GetLifecycleWriteFaultInjector(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode) => LifecycleFaults;
    }
    private sealed class Lease : IZoneOutboxAuthoritativeLease
    {
        private readonly Provider _provider;
        public Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, Provider provider) { Identity=identity; Mode=mode; _provider=provider; }
        public ZoneOutboxIdentity Identity { get; } public ZoneOutboxOwnershipMode Mode { get; } public long FencingToken => 1;
        public bool IsCurrent => _provider.Current;
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof) { proof = null; if (!_provider.Current || _provider.ExpiresUtc - DateTime.UtcNow < minimumRemaining) return false; proof = new ZoneOutboxLeaseProof(Identity, Mode, FencingToken, new string('a', 32), new string('b', 32), _provider.ExpiresUtc); return true; }
        public void Dispose() { }
    }
    private sealed class ToggleLifecycleFault : IZoneLifecycleAuthorityWriteFaultInjector
    {
        private readonly Provider _provider;
        internal ToggleLifecycleFault(Provider provider) { _provider = provider; }
        internal bool Armed; internal bool LoseLease; internal int FailBoundary = 1;
        public void AfterFlush(int boundary)
        {
            if (Armed && boundary == FailBoundary) { Armed = false; throw new IOException("injected lifecycle flush failure"); }
            if (LoseLease) { LoseLease = false; _provider.Current = false; }
        }
    }
}
