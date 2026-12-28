using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Seamless.ZoneProgress;

[TestFixture]
public sealed class ZoneSourceRetirementCoordinatorTests
{
    private string _directory;
    private ZonePlacementOutboxRuntime _runtime;
    private ZoneOutboxLifecycleRegistry _lifecycle;
    private ZoneOutboxRuntimeHost _host;
    private ZoneSourceRetirementCoordinator _coordinator;
    private ZoneOutboxTrustedConnectionContext _trusted;
    private ClientJoin2Packet _join;
    private Provider _provider;
    private ZoneProgressPersistenceWorker _worker;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "source-retire-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory);
        _provider = new Provider(); _worker = new ZoneProgressPersistenceWorker("source-retirement-tests"); _runtime = new ZonePlacementOutboxRuntime(_provider, _worker, 1, 1, 4096); _lifecycle = new ZoneOutboxLifecycleRegistry(1); _host = new ZoneOutboxRuntimeHost(_runtime, _lifecycle);
        _host.AttachGatherPermits(new ZoneGatherPermitRegistry(_host, 1)); _coordinator = new ZoneSourceRetirementCoordinator(_host, 1); _host.AttachSourceRetirement(_coordinator);
        _trusted = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => true); _join = Join();
        ZoneOutboxIdentity identity = new ZoneOutboxIdentity(_join.ZoneId, _join.ZoneGeneration, _join.UserId, _join.SessionEpoch, _join.PlacementId);
        Assert.That(_lifecycle.TryAdoptActive(_join, identity, new ZoneOutboxLifecycleSenderState(), _trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        Assert.That(_runtime.TryOpen(identity, new ZoneOutboxLimits(2, 4096, TimeSpan.FromMinutes(1), 16384), Path.Combine(_directory, "source.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Active);
    }

    [TearDown]
    public void TearDown()
    {
        _host?.Dispose(); for (int i = 0; i < 300 && !_host.ShutdownCompleted; i++) { _host.DrainCompletions(); Thread.Sleep(2); }
        _worker?.Dispose();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void SealedExactRequestPhysicallyRetiresOnceAndKeepsStableReceiptUntilExactConfirm()
    {
        Seal(); ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_coordinator.IsKnownExactRequest(request), Is.False, "an initial entryless request has no 6A routing authority");
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        Assert.That(_coordinator.IsKnownExactRequest(Copy(request)), Is.True);
        ZoneSourceRetire2Packet unknown = Copy(request); unknown.RetirementId = Id(98); Assert.That(_coordinator.IsKnownExactRequest(unknown), Is.False);
        Assert.That(_coordinator.ObligationCountForTests, Is.EqualTo(1));
        Assert.That(_coordinator.TryRequest(Copy(request), _trusted, out _), Is.True);
        ZoneSourceRetireLocalLeaveClaim retired = null;
        DrainUntil(() => (_runtime.GetState(_join.PlacementId) is ZonePlacementOutboxState.Closed or ZonePlacementOutboxState.Faulted) &&
            (retired != null || _host.TryClaimSourceRetired(out retired)));
        Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Assert.That(retired, Is.Not.Null);
        Assert.That(_lifecycle.Count, Is.EqualTo(0)); Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Assert.That(_coordinator.TryCompleteLocalRetirement(retired, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        Assert.That(ZoneSourceRetirePacketValidation.IsValid(receipt), Is.True);
        Assert.That(_coordinator.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet duplicate), Is.True);
        Assert.That(duplicate.ReceiptId, Is.EqualTo(receipt.ReceiptId));
        ZoneSourceRetireConfirm2Packet wrong = Confirm(receipt); wrong.ReceiptId = Id(99);
        Assert.That(_coordinator.TryConfirm(wrong, _trusted), Is.False);
        wrong = Confirm(receipt); wrong.RetirementReason = "Close";
        Assert.That(_coordinator.TryConfirm(wrong, _trusted), Is.False);
        Assert.That(_coordinator.ObligationCountForTests, Is.EqualTo(1));
        Assert.That(_coordinator.TryConfirm(Confirm(receipt), _trusted), Is.True);
        Assert.That(_coordinator.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_coordinator.IsKnownExactRequest(Copy(request)), Is.True, "the confirmed cache remains the sole exact replay authority");
        Assert.That(_coordinator.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet cached), Is.True);
        Assert.That(cached.ReceiptId, Is.EqualTo(receipt.ReceiptId)); Assert.That(_coordinator.ConfirmedCountForTests, Is.EqualTo(1));
        Assert.That(_coordinator.TryConfirm(Confirm(cached), _trusted), Is.True);
        Assert.That(_coordinator.ConfirmedCountForTests, Is.EqualTo(1));
    }

    [Test]
    public void OrdinaryCloseConfirmBecomesStableAppliedPendingUntilExactCurrentReceipt()
    {
        bool originalCurrent=true;
        var original=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>originalCurrent);
        Seal(); ZoneSourceRetire2Packet request=Request(0); request.RetirementReason="Close";
        Assert.That(_coordinator.TryRequest(request,original,out _),Is.True);
        DrainUntil(()=>_runtime.GetState(request.PlacementId)==ZonePlacementOutboxState.Closed);
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim claim),Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(claim,out ZoneSourceRetireReceipt2Packet receipt),Is.True);
        ZoneSourceRetireConfirm2Packet confirm=Confirm(receipt);
        Assert.That(_coordinator.TryApplyNormalRetirement(confirm,original,out ZoneNormalRetirementApplied2Packet first),Is.True);
        Assert.That(_coordinator.ObligationCountForTests,Is.EqualTo(1),"Confirm application alone cannot release the A slot");
        Assert.That(_coordinator.TryApplyNormalRetirement(confirm,original,out ZoneNormalRetirementApplied2Packet duplicate),Is.True);
        Assert.That(duplicate.AppliedId,Is.EqualTo(first.AppliedId));
        Assert.That(duplicate.SourceRetireReceiptId,Is.EqualTo(receipt.ReceiptId));

        ZoneNormalRetirementAppliedReceipt2Packet wrong=AppliedReceipt(first);wrong.FinalEventSequence++;
        Assert.That(_coordinator.CompleteNormalRetirementAppliedReceipt(wrong,original),Is.False);
        var stale=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>false);
        Assert.That(_coordinator.CompleteNormalRetirementAppliedReceipt(AppliedReceipt(first),stale),Is.False);
        var rebound=new ZoneOutboxTrustedConnectionContext(new object(),(_,__)=>true);
        Assert.That(_coordinator.TryApplyNormalRetirement(confirm,rebound,out _),Is.False,"a foreign live peer cannot steal the pending Applied owner");
        Assert.That(_coordinator.TryRebindNormalRetirementApplied(first.PlacementId,rebound,out _),Is.False);
        originalCurrent=false;
        Assert.That(_coordinator.TryRebindNormalRetirementApplied(first.PlacementId,rebound,out bool changed),Is.True);
        Assert.That(changed,Is.True);
        Assert.That(_coordinator.TryRebindNormalRetirementApplied(first.PlacementId,rebound,out changed),Is.True);
        Assert.That(changed,Is.False,"a duplicate registration on the same current peer preserves retry cadence");
        Assert.That(_coordinator.TryAuthorizeNormalRetirementApplied(first,rebound),Is.True,
            "the rebound transport authorizes only the already-frozen Applied packet");
        Assert.That(_coordinator.CompleteNormalRetirementAppliedReceipt(AppliedReceipt(first),original),Is.False);
        Assert.That(_coordinator.CompleteNormalRetirementAppliedReceipt(AppliedReceipt(first),rebound),Is.True);
        Assert.That(_coordinator.ObligationCountForTests,Is.Zero);
        Assert.That(_coordinator.CompleteNormalRetirementAppliedReceipt(AppliedReceipt(first),rebound),Is.False);
    }

    [Test]
    public void UnsealedWrongSequenceAndConflictingRequestHaveNoRetirementEffect()
    {
        ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.False);
        ZoneOutboxTrustedConnectionContext oldPeer = new ZoneOutboxTrustedConnectionContext(new object(), (_, __) => false);
        Seal(); request.FinalEventSequence = 1;
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.False);
        request.FinalEventSequence = 0; request.RetirementReason = "switch"; Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.False);
        request.RetirementReason = "Unknown"; Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.False);
        request.RetirementReason = "Switch"; Assert.That(_coordinator.TryRequest(request, oldPeer, out _), Is.False);
        ZoneSourceRetire2Packet wrongTuple = Copy(request); wrongTuple.UserId = "other";
        Assert.That(_coordinator.TryRequest(wrongTuple, _trusted, out _), Is.False);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        ZoneSourceRetire2Packet conflict = Copy(request); conflict.RetirementId = Id(88);
        Assert.That(_coordinator.TryRequest(conflict, _trusted, out _), Is.False);
        conflict = Copy(request); conflict.RetirementReason = "Close";
        Assert.That(_coordinator.TryRequest(conflict, _trusted, out _), Is.False);
    }

    [Test]
    public void PhysicalRetireDisposeFaultKeepsLifecycleAndEmitsNoReceipt()
    {
        Seal(); _provider.ThrowOnDispose = true;
        Assert.That(_coordinator.TryRequest(Request(0), _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Faulted);
        Assert.That(_lifecycle.Count, Is.EqualTo(1)); Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
        Assert.That(_coordinator.ObligationCountForTests, Is.EqualTo(1));
    }

    [Test]
    public void PendingEventAndLegacyPlacementCannotAcquireDurableGatherPermitOrRetire()
    {
        Assert.That(_runtime.TrySubmitEvent(_join.PlacementId, ZoneEventDraft.EnemyKilled("pending"), DateTime.UtcNow), Is.True);
        DrainUntil(() => _runtime.OutstandingTicketCount == 0);
        Assert.That(_coordinator.TryRequest(Request(1), _trusted, out _), Is.False);
        ZoneGatherPermitRequest2Packet permit = GatherRequest();
        Assert.That(_host.GatherPermits.TryRequest(permit, _trusted, out _), Is.False,
            "a raw legacy outbox has no durable lifecycle authority for a Gather permit");
        Assert.That(_coordinator.TryRequest(Request(1), _trusted, out _), Is.False);
        Assert.That(_lifecycle.Count, Is.EqualTo(1)); Assert.That(_coordinator.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_host.GatherPermits.ActiveCountForTests,Is.Zero);
    }

    [Test]
    public void ReceiptObligationBackpressuresNewRetirementUntilExactConfirm()
    {
        Seal(); ZoneSourceRetire2Packet first = Request(0);
        Assert.That(_coordinator.TryRequest(first, _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim retired), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(retired, out ZoneSourceRetireReceipt2Packet receipt), Is.True);

        ClientJoin2Packet second = SecondJoin(); OpenAndSeal(second);
        ZoneSourceRetire2Packet next = Request(second, 0, Id(79));
        Assert.That(_coordinator.TryRequest(next, _trusted, out _), Is.False);
        Assert.That(_coordinator.TryConfirm(Confirm(receipt), _trusted), Is.True);
        Assert.That(_coordinator.TryRequest(next, _trusted, out _), Is.True);
    }

    [Test]
    public void ConflictingRetirementReservationsRaceToOnePhysicalRetire()
    {
        Seal(); int accepted = 0;
        Parallel.For(0, 10, value => { if (_coordinator.TryRequest(Request(0, Id(100 + value)), _trusted, out _)) Interlocked.Increment(ref accepted); });
        Assert.That(accepted, Is.EqualTo(1));
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_host.TryClaimSourceRetired(out _), Is.True);
        Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
    }

    [Test]
    public void LocalLeaveClaimRequiresItsExactCompleteAndAbortRestoresOnlyOnePendingWorkItem()
    {
        Seal(); ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim first), Is.True);
        ZoneSourceRetireLocalLeaveClaim foreign = new ZoneSourceRetireLocalLeaveClaim(Copy(first.Request));
        Assert.That(_coordinator.TryCompleteLocalRetirement(foreign, out _), Is.False);
        Assert.That(_coordinator.TryAbortLocalRetirement(foreign), Is.False);
        Assert.That(_coordinator.TryAbortLocalRetirement(first), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(first, out _), Is.False);
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim retry), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(retry, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(retry, out _), Is.False);
        Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
        Assert.That(_coordinator.TryConfirm(Confirm(receipt), _trusted), Is.True);
    }

    [Test]
    public void FailedReplacementCandidateDoesNotDiscardTheConfirmedReceipt()
    {
        Seal(); ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim claim), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(claim, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        Assert.That(_coordinator.TryConfirm(Confirm(receipt), _trusted), Is.True);

        ZoneSourceRetire2Packet rejectedReplacement = Copy(request);
        rejectedReplacement.UserId = "different-user";
        rejectedReplacement.RetirementId = Id(78);
        Assert.That(_coordinator.TryRequest(rejectedReplacement, _trusted, out _), Is.False);
        Assert.That(_coordinator.TryRequest(Copy(request), _trusted, out ZoneSourceRetireReceipt2Packet cached), Is.True);
        Assert.That(cached.ReceiptId, Is.EqualTo(receipt.ReceiptId));
    }

    [Test]
    public void DuplicateFloodDoesNotGrowTheBoundedObligationOrLocalLeaveQueue()
    {
        Seal(); ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        for (int index = 0; index != 128; index++) Assert.That(_coordinator.TryRequest(Copy(request), _trusted, out _), Is.True);
        Assert.That(_coordinator.ObligationCountForTests, Is.EqualTo(1));
        Assert.That(_coordinator.PendingLocalLeaveCountForTests, Is.EqualTo(1));
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim claim), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(claim, out _), Is.True);
        Assert.That(_coordinator.PendingLocalLeaveCountForTests, Is.EqualTo(0));
    }

    [Test]
    public void SenderAndPermitCleanupRejectionsKeepLifecycleAndAdmissionSlotUntilRepair()
    {
        int senderCalls = 0; bool senderThrows = true; bool senderReady = false; bool permitsReady = false;
        _coordinator.RetireSenderForTests = _ =>
        {
            senderCalls++;
            if (senderThrows) throw new InvalidOperationException("injected sender cleanup failure");
            return senderReady;
        };
        _coordinator.RetirePermitsForTests = _ => permitsReady;
        Seal(); ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_lifecycle.Count, Is.EqualTo(1));
        Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
        Assert.That(_coordinator.TryRequest(Copy(request), _trusted, out _), Is.True, "the exact obligation remains coalesced");
        Assert.That(senderCalls, Is.EqualTo(0), "sender cleanup waits until permit cleanup is stable");

        permitsReady = true; _host.DrainCompletions();
        Assert.That(_lifecycle.Count, Is.EqualTo(1), "permit rejection cannot return the admission index");
        Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
        Assert.That(senderCalls, Is.GreaterThanOrEqualTo(1));
        senderThrows = false; _host.DrainCompletions();
        Assert.That(_lifecycle.Count, Is.EqualTo(1), "sender false after an exception remains retryable");
        Assert.That(_host.TryClaimSourceRetired(out _), Is.False);
        senderReady = true; _host.DrainCompletions();
        Assert.That(_lifecycle.Count, Is.EqualTo(0));
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim claim), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(claim, out _), Is.True);
        Assert.That(_runtime.GetState(_join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed), "post-physical repair never starts a second close");
    }

    [Test]
    public void SourceRetirementRequiresNoPlacementTicketAndFencesLaterRuntimeOperations()
    {
        Seal(); ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_runtime.TryReadOldestPending(_join.PlacementId), Is.True);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.False, "an accepted placement ticket must drain before retirement can reserve");
        DrainUntil(() => _runtime.OutstandingTicketCount == 0);

        using (var blocked = new ManualResetEventSlim(false))
        using (var release = new ManualResetEventSlim(false))
        {
            Assert.That(_worker.TryEnqueue("hold-source-retire", () => { blocked.Set(); release.Wait(); }), Is.True);
            Assert.That(blocked.Wait(2000), Is.True);
            try
            {
                Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
                Assert.That(_runtime.TryReadOldestPending(_join.PlacementId), Is.False);
                Assert.That(_runtime.RequestClose(_join.PlacementId), Is.False);
                Assert.That(_runtime.TryReserveOperationPermit(_join.PlacementId, 1, out _), Is.False);
                Assert.That(_runtime.TryReserveSourceRetirement(_join.PlacementId, 0, out _), Is.False);
            }
            finally { release.Set(); }
        }

        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0));
        Assert.That(_runtime.HeldDataBytes, Is.EqualTo(0));
        Assert.That(_provider.DisposeCount, Is.EqualTo(1));
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim claim), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(claim, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        Assert.That(_coordinator.TryConfirm(Confirm(receipt), _trusted), Is.True);
    }

    [Test]
    public void ConfirmedEvictionMakesLateDuplicateInertAndNewEpochAdmissionIsNotBlocked()
    {
        Seal(); ZoneSourceRetire2Packet first = RetireAndConfirm(Request(0));
        ClientJoin2Packet second = SecondJoin(); OpenAndSeal(second);
        ZoneSourceRetire2Packet secondRequest = Request(second, 0, Id(79)); RetireAndConfirm(secondRequest);
        Assert.That(_coordinator.ConfirmedCountForTests, Is.EqualTo(1));
        Assert.That(_coordinator.IsKnownExactRequest(Copy(first)), Is.False);
        Assert.That(_coordinator.TryRequest(Copy(first), _trusted, out _), Is.False, "evicted late duplicate cannot reopen or close an old source");
        Assert.That(_runtime.GetState(first.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));

        ClientJoin2Packet newer = NewEpochJoin(); OpenAndSeal(newer);
        ZoneSourceRetire2Packet newerRequest = Request(newer, 0, Id(81));
        Assert.That(_coordinator.TryRequest(newerRequest, _trusted, out _), Is.True, "old confirmed tuple does not block newer session/consumer admission");
    }

    [Test]
    public void ConfirmedRetirementDoesNotBlockSameSessionNewerConsumerAdmissionAndRetirement()
    {
        Seal(); RetireAndConfirm(Request(0));
        ClientJoin2Packet newer = NewConsumerJoin(); OpenAndSeal(newer);
        ZoneSourceRetire2Packet request = Request(newer, 0, Id(82));
        ZoneSourceRetire2Packet retired = RetireAndConfirm(request);
        Assert.That(retired.ConsumerEpoch, Is.EqualTo(_join.ConsumerEpoch + 1));
        Assert.That(retired.SessionId, Is.EqualTo(_join.SessionId));
        Assert.That(retired.AuthSessionId, Is.EqualTo(_join.AuthSessionId));
        Assert.That(retired.PlacementId, Is.Not.EqualTo(_join.PlacementId));
    }

    [Test]
    public void PhysicalRetireCompletionSurvivesExternalWorkerFatalAndConvergesWithoutSecondDispose()
    {
        using (var blocked = new ManualResetEventSlim(false))
        using (var release = new ManualResetEventSlim(false))
        {
            Seal(); ZoneSourceRetire2Packet request = Request(0);
            Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
            Assert.That(_worker.TryEnqueue("after-source-retire", () => { blocked.Set(); release.Wait(); }), Is.True);
            Assert.That(blocked.Wait(2000), Is.True, "the source-retire completion must already be queued before the following worker item starts");
            Assert.That(_provider.DisposeCount, Is.EqualTo(1));
            Assert.That(_worker.TryEnqueue("fatal-after-source-retire", () => throw new IOException("injected worker fatal after physical source retire")), Is.True);
            release.Set();
            DateTime deadline = DateTime.UtcNow.AddSeconds(2); while (!_worker.IsStopped && DateTime.UtcNow < deadline) Thread.Sleep(2);
            Assert.That(_worker.IsStopped, Is.True);
        }

        ZoneSourceRetireLocalLeaveClaim claim = null;
        DrainUntil(() => claim != null || _host.TryClaimSourceRetired(out claim));
        Assert.That(claim, Is.Not.Null);
        Assert.That(_coordinator.TryCompleteLocalRetirement(claim, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        Assert.That(_coordinator.TryConfirm(Confirm(receipt), _trusted), Is.True);
        Assert.That(_coordinator.ObligationCountForTests, Is.EqualTo(0));
        Assert.That(_provider.DisposeCount, Is.EqualTo(1), "worker failure after physical success cannot repeat disposal");
    }

    [Test]
    public void DisposeNeverConvertsAnUnconfirmedObligationIntoConfirmedReceipt()
    {
        Seal(); ZoneSourceRetire2Packet request = Request(0);
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        _host.Dispose();
        Assert.That(_coordinator.ConfirmedCountForTests, Is.EqualTo(0));
        Assert.That(_coordinator.TryRequest(Copy(request), _trusted, out _), Is.False);
        Assert.That(_coordinator.TryConfirm(new ZoneSourceRetireConfirm2Packet { PlacementId = request.PlacementId }, _trusted), Is.False);
    }

    private void Seal()
    {
        Assert.That(_runtime.RequestSeal(_join.PlacementId), Is.True);
        DrainUntil(() => _runtime.GetState(_join.PlacementId) == ZonePlacementOutboxState.CloseEligible);
    }
    private void OpenAndSeal(ClientJoin2Packet join)
    {
        ZoneOutboxIdentity identity = new ZoneOutboxIdentity(join.ZoneId, join.ZoneGeneration, join.UserId, join.SessionEpoch, join.PlacementId);
        Assert.That(_lifecycle.TryAdoptActive(join, identity, new ZoneOutboxLifecycleSenderState(), _trusted, out _), Is.EqualTo(ZoneOutboxLifecycleAdoption.Adopted));
        Assert.That(_runtime.TryOpen(identity, new ZoneOutboxLimits(2, 4096, TimeSpan.FromMinutes(1), 16384), Path.Combine(_directory, join.AdmissionAttemptId + ".outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.True);
        DrainUntil(() => _runtime.GetState(join.PlacementId) == ZonePlacementOutboxState.Active);
        Assert.That(_runtime.RequestSeal(join.PlacementId), Is.True); DrainUntil(() => _runtime.GetState(join.PlacementId) == ZonePlacementOutboxState.CloseEligible);
    }
    private ZoneSourceRetire2Packet RetireAndConfirm(ZoneSourceRetire2Packet request)
    {
        Assert.That(_coordinator.TryRequest(request, _trusted, out _), Is.True);
        DrainUntil(() => _runtime.GetState(request.PlacementId) == ZonePlacementOutboxState.Closed);
        Assert.That(_host.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim claim), Is.True);
        Assert.That(_coordinator.TryCompleteLocalRetirement(claim, out ZoneSourceRetireReceipt2Packet receipt), Is.True);
        Assert.That(_coordinator.TryConfirm(Confirm(receipt), _trusted), Is.True);
        return request;
    }
    private void DrainUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(2); }
        _host.DrainCompletions(); Assert.That(done(), Is.True);
    }
    private ZoneSourceRetire2Packet Request(long sequence) => Request(_join, sequence, Id(77));
    private ZoneSourceRetire2Packet Request(long sequence, string retirementId) => Request(_join, sequence, retirementId);
    private static ZoneSourceRetire2Packet Request(ClientJoin2Packet join, long sequence, string retirementId) => new ZoneSourceRetire2Packet { SessionId=join.SessionId, UserId=join.UserId, AuthSessionId=join.AuthSessionId, SessionEpoch=join.SessionEpoch, ConsumerEpoch=join.ConsumerEpoch, ConsumerClaimId=join.ConsumerClaimId, GatewayInstanceId=join.GatewayInstanceId, RoutingOwnerFencingToken=join.RoutingOwnerFencingToken, PlacementId=join.PlacementId, ZoneId=join.ZoneId, ZoneName=join.ZoneName, ZoneGeneration=join.ZoneGeneration, AdmissionAttemptId=join.AdmissionAttemptId, AdmissionPurpose=join.AdmissionPurpose, TransferId=join.TransferId, RetirementId=retirementId, RetirementReason="Switch", FinalEventSequence=sequence };
    private static ZoneSourceRetire2Packet Copy(ZoneSourceRetire2Packet p) => new ZoneSourceRetire2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence };
    private static ZoneSourceRetireConfirm2Packet Confirm(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetireConfirm2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, ReceiptId=p.ReceiptId };
    private static ZoneNormalRetirementAppliedReceipt2Packet AppliedReceipt(ZoneNormalRetirementApplied2Packet p) => new ZoneNormalRetirementAppliedReceipt2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, RetirementReason=p.RetirementReason, FinalEventSequence=p.FinalEventSequence, SourceRetireReceiptId=p.SourceRetireReceiptId, AppliedId=p.AppliedId };
    private static ClientJoin2Packet Join() => new ClientJoin2Packet { SessionId="s", UserId="u", AuthSessionId=Id(1), SessionEpoch=2, ConsumerEpoch=3, ConsumerClaimId=Id(2), GatewayInstanceId="g", RoutingOwnerFencingToken=4, PlacementId=Id(3), ZoneId=Id(4), ZoneName="zone", ZoneGeneration=5, AdmissionAttemptId=Id(5), AdmissionPurpose="Initial" };
    private static ClientJoin2Packet SecondJoin() => new ClientJoin2Packet { SessionId="s2", UserId="u2", AuthSessionId=Id(11), SessionEpoch=12, ConsumerEpoch=13, ConsumerClaimId=Id(12), GatewayInstanceId="g", RoutingOwnerFencingToken=14, PlacementId=Id(13), ZoneId=Id(14), ZoneName="zone", ZoneGeneration=15, AdmissionAttemptId=Id(15), AdmissionPurpose="Initial" };
    private static ClientJoin2Packet NewEpochJoin() => new ClientJoin2Packet { SessionId="s", UserId="u", AuthSessionId=Id(21), SessionEpoch=22, ConsumerEpoch=23, ConsumerClaimId=Id(24), GatewayInstanceId="g", RoutingOwnerFencingToken=25, PlacementId=Id(3), ZoneId=Id(4), ZoneName="zone", ZoneGeneration=5, AdmissionAttemptId=Id(26), AdmissionPurpose="Initial" };
    private static ClientJoin2Packet NewConsumerJoin() => new ClientJoin2Packet { SessionId="s", UserId="u", AuthSessionId=Id(1), SessionEpoch=2, ConsumerEpoch=4, ConsumerClaimId=Id(31), GatewayInstanceId="g", RoutingOwnerFencingToken=8, PlacementId=Id(32), ZoneId=Id(4), ZoneName="zone", ZoneGeneration=5, AdmissionAttemptId=Id(33), AdmissionPurpose="Initial" };
    private ZoneGatherPermitRequest2Packet GatherRequest() => new ZoneGatherPermitRequest2Packet { SessionId=_join.SessionId, UserId=_join.UserId, AuthSessionId=_join.AuthSessionId, SessionEpoch=_join.SessionEpoch, ConsumerEpoch=_join.ConsumerEpoch, ConsumerClaimId=_join.ConsumerClaimId, GatewayInstanceId=_join.GatewayInstanceId, RoutingOwnerFencingToken=_join.RoutingOwnerFencingToken, PlacementId=_join.PlacementId, ZoneId=_join.ZoneId, ZoneName=_join.ZoneName, ZoneGeneration=_join.ZoneGeneration, AdmissionAttemptId=_join.AdmissionAttemptId, AdmissionPurpose=_join.AdmissionPurpose, TransferId=_join.TransferId, PermitId=Id(17), CommandEpoch=1, Sequence=1, Operation="Gather", CommandInputHash=new string('A', 64), FrozenRequestByteCount=1 };
    private static ZoneGatherPermitRelease2Packet GatherRelease(ZoneGatherPermitRequest2Packet p) => new ZoneGatherPermitRelease2Packet { ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, PermitId=p.PermitId, CommandEpoch=p.CommandEpoch, Sequence=p.Sequence, Operation=p.Operation, CommandInputHash=p.CommandInputHash, FrozenRequestByteCount=p.FrozenRequestByteCount };
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider { internal bool ThrowOnDispose; internal int DisposeCount; public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { return new Lease(identity, mode, this); } }
    private sealed class Lease : IZoneOutboxOwnershipLease { private readonly Provider _owner; public Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, Provider owner) { Identity = identity; Mode = mode; _owner = owner; } public ZoneOutboxIdentity Identity { get; } public ZoneOutboxOwnershipMode Mode { get; } public long FencingToken => 1; public bool IsCurrent => true; public void Dispose() { Interlocked.Increment(ref _owner.DisposeCount); if (_owner.ThrowOnDispose) throw new IOException("injected source retire dispose fault"); } }
}
