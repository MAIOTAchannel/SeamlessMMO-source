using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

public sealed class ZonePlacementOutboxRuntimeTests
{
    private string _directory;
    private ZoneOutboxIdentity _identity;
    private ZoneOutboxLimits _limits;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "zone-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _identity = new ZoneOutboxIdentity("forest", 3, "player", 4, "11111111-1111-1111-1111-111111111111");
        _limits = new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536);
    }

    [TearDown]
    public void TearDown() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    [Test]
    public void OpenSubmitAndCallback_AreNonBlockingAndDrainOnlyOnCallerThread()
    {
        FakeProvider provider = new FakeProvider();
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096);
        List<ZonePlacementOutboxCompletion> completions = new List<ZonePlacementOutboxCompletion>();
        int callerThread = Thread.CurrentThread.ManagedThreadId;
        Assert.That(runtime.TryOpen(_identity, _limits, Path.Combine(_directory, "one.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => completions.Add(c)), Is.True);
        DrainUntil(runtime, () => completions.Count == 1);
        Assert.That(completions[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.OpenSucceeded));
        Assert.That(provider.AcquireThreadId, Is.EqualTo(runtime.WorkerThreadId));
        Assert.That(provider.AcquireThreadId, Is.Not.EqualTo(callerThread));
        completions.Clear();
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("wolf"), DateTime.UtcNow, c => completions.Add(c)), Is.True);
        Assert.That(completions, Is.Empty, "worker callbacks cannot run inline");
        DrainUntil(runtime, () => completions.Count == 1);
        Assert.That(completions[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.DurableEnqueued));
        Assert.That(Thread.CurrentThread.ManagedThreadId, Is.EqualTo(callerThread));
        Shutdown(runtime);
    }

    [Test]
    public void DataCapacityIncludesUndrainedCompletion_AndRejectedReservationLeavesFileUnchanged()
    {
        FakeProvider provider = new FakeProvider();
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096);
        string path = Path.Combine(_directory, "bound.outbox");
        Open(runtime, path);
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("first"), DateTime.UtcNow), Is.True);
        Thread.Sleep(100);
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("second"), DateTime.UtcNow), Is.False);
        Assert.That(File.Exists(path), Is.True);
        runtime.DrainCompletions();
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("second"), DateTime.UtcNow), Is.True);
        Shutdown(runtime);
    }

    [Test]
    public void ReadOldestReturnsSavedExactBytes_AndExplicitReopenPreservesFifo()
    {
        FakeProvider provider = new FakeProvider();
        string path = Path.Combine(_directory, "fifo.outbox");
        ZonePlacementOutboxRuntime first = new ZonePlacementOutboxRuntime(provider, 1, 4, 4096);
        Open(first, path);
        List<ZonePlacementOutboxCompletion> committed = new List<ZonePlacementOutboxCompletion>();
        Assert.That(first.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("a"), DateTime.UtcNow, c => committed.Add(c)), Is.True);
        DrainUntil(first, () => committed.Count == 1);
        Assert.That(first.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("b"), DateTime.UtcNow, c => committed.Add(c)), Is.True);
        DrainUntil(first, () => committed.Count == 2);
        byte[] exact = ZoneProgressEventCodec.Encode(committed[0].Event);
        Shutdown(first);
        ZonePlacementOutboxRuntime reopened = new ZonePlacementOutboxRuntime(provider, 1, 4, 4096);
        Open(reopened, path, ZonePlacementOpenMode.OpenExisting);
        List<ZonePlacementOutboxCompletion> reads = new List<ZonePlacementOutboxCompletion>();
        Assert.That(reopened.TryReadOldestPending(_identity.PlacementId, c => reads.Add(c)), Is.True);
        DrainUntil(reopened, () => reads.Count == 1);
        Assert.That(reads[0].Event.EventSequence, Is.EqualTo(1));
        Assert.That(reads[0].TransportBytes, Is.EqualTo(exact));
        Shutdown(reopened);
    }

    [Test]
    public void UnknownAcknowledgementIsNeverQueued_SealWaitsForAcceptedEnqueueThenRequiresDurableAck()
    {
        FakeProvider provider = new FakeProvider();
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 2, 4096);
        Open(runtime, Path.Combine(_directory, "seal.outbox"));
        List<ZonePlacementOutboxCompletion> events = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("a"), DateTime.UtcNow, c => events.Add(c)), Is.True);
        Assert.That(runtime.RequestSeal(_identity.PlacementId, c => events.Add(c)), Is.True);
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("b"), DateTime.UtcNow), Is.False);
        Assert.That(runtime.TryAcknowledgeTerminal(_identity.PlacementId, null), Is.False);
        DrainUntil(runtime, () => Has(events, ZonePlacementOutboxCompletionKind.Sealed) && Has(events, ZonePlacementOutboxCompletionKind.DurableEnqueued));
        ZoneProgressEvent value = Find(events, ZonePlacementOutboxCompletionKind.DurableEnqueued).Event;
        ZoneOutboxTerminalAck ack = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId);
        Assert.That(runtime.TryAcknowledgeTerminal(_identity.PlacementId, ack, c => events.Add(c)), Is.True);
        DrainUntil(runtime, () => Has(events, ZonePlacementOutboxCompletionKind.CloseEligible));
        Assert.That(runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.CloseEligible));
        Shutdown(runtime);
    }

    [Test]
    public void LeaseLossBeforeOpen_StaysFaultedWithNoAdmission()
    {
        FakeProvider provider = new FakeProvider { Current = false };
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096);
        List<ZonePlacementOutboxCompletion> result = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TryOpen(_identity, _limits, Path.Combine(_directory, "lost.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => result.Add(c)), Is.True);
        DrainUntil(runtime, () => result.Count == 1);
        Assert.That(result[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("blocked"), DateTime.UtcNow), Is.False);
        Shutdown(runtime);
    }

    [Test]
    public void ShutdownWaitsForAcceptedJobAndSignalsFromDrain()
    {
        FakeProvider provider = new FakeProvider();
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096);
        Open(runtime, Path.Combine(_directory, "shutdown.outbox"));
        List<ZonePlacementOutboxCompletion> completions = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("accepted"), DateTime.UtcNow, c => completions.Add(c)), Is.True);
        runtime.RequestShutdown(c => completions.Add(c));
        DrainUntil(runtime, () => Has(completions, ZonePlacementOutboxCompletionKind.ShutdownReady));
        Assert.That(Has(completions, ZonePlacementOutboxCompletionKind.DurableEnqueued), Is.True);
        runtime.CompleteShutdown();
    }

    [Test]
    public void ActivePlacementLimitAndUnknownOpenMode_AreRejectedBeforeAdmission()
    {
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), 1, 2, 4096);
        Open(runtime, Path.Combine(_directory, "limit-a.outbox"));
        ZoneOutboxIdentity second = new ZoneOutboxIdentity("forest", 3, "other", 4, "22222222-2222-2222-2222-222222222222");
        Assert.That(runtime.TryOpen(second, _limits, Path.Combine(_directory, "limit-b.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False);
        Assert.Throws<ArgumentOutOfRangeException>(() => runtime.TryOpen(second, _limits, Path.Combine(_directory, "invalid.outbox"), (ZonePlacementOpenMode)99, ZoneOutboxOwnershipMode.Active));
        Shutdown(runtime);
    }

    [Test]
    public void PermitsRemainHeldUntilTheCompletionCallbackReturns()
    {
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), 1, 1, 4096);
        Open(runtime, Path.Combine(_directory, "permits.outbox"));
        bool dataRejectedInsideCallback = false;
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("first"), DateTime.UtcNow, c =>
        {
            dataRejectedInsideCallback = !runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("second"), DateTime.UtcNow);
        }), Is.True);
        DrainUntil(runtime, () => dataRejectedInsideCallback);
        bool secondCompleted = false;
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("second"), DateTime.UtcNow, c => secondCompleted = true), Is.True);
        DrainUntil(runtime, () => secondCompleted);
        bool controlRejectedInsideCallback = false;
        Assert.That(runtime.TryReadOldestPending(_identity.PlacementId, c => controlRejectedInsideCallback = !runtime.TryReadOldestPending(_identity.PlacementId)), Is.True);
        DrainUntil(runtime, () => controlRejectedInsideCallback);
        Assert.That(runtime.TryReadOldestPending(_identity.PlacementId), Is.True);
        Shutdown(runtime);
    }

    [Test]
    public void SharedWorkerUsesIdentityRoundRobinWhilePreservingEachIdentityFifo()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("round-robin-test"))
        using (ManualResetEventSlim started = new ManualResetEventSlim(false))
        using (ManualResetEventSlim release = new ManualResetEventSlim(false))
        {
            List<string> order = new List<string>();
            Assert.That(worker.TryEnqueue("block", () => { started.Set(); release.Wait(); }), Is.True);
            Assert.That(started.Wait(2000), Is.True);
            worker.TryEnqueue("a", () => order.Add("a1")); worker.TryEnqueue("a", () => order.Add("a2")); worker.TryEnqueue("b", () => order.Add("b1"));
            release.Set();
            DateTime until = DateTime.UtcNow.AddSeconds(2); while (order.Count != 3 && DateTime.UtcNow < until) Thread.Sleep(5);
            Assert.That(order, Is.EqualTo(new[] { "a1", "b1", "a2" }));
        }
    }

    [Test]
    public void WorkerFatalIsReportedAndStopsQueuedExecution()
    {
        using ManualResetEventSlim badStarted = new(false);
        using ManualResetEventSlim releaseBad = new(false);
        using ManualResetEventSlim fatalObserved = new(false);
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("fatal-test"))
        {
            Exception fatal = null; bool laterRan = false; worker.Fatal += error => fatal = error;
            worker.Fatal += _ => fatalObserved.Set();
            try
            {
                Assert.That(worker.TryEnqueue("bad", () => { badStarted.Set(); releaseBad.Wait(); throw new InvalidOperationException("fatal"); }), Is.True);
                Assert.That(badStarted.Wait(2000), Is.True);
                Assert.That(worker.TryEnqueue("later", () => laterRan = true), Is.True);
            }
            finally { releaseBad.Set(); }
            Assert.That(fatalObserved.Wait(2000), Is.True);
            Assert.That(fatal, Is.TypeOf<InvalidOperationException>());
            Assert.That(laterRan, Is.False);
            Assert.That(worker.IsStopped, Is.True);
        }
    }

    [Test]
    public void PostFlushLeaseLossIsTypedAndReopensWithExactPendingBytes()
    {
        string path = Path.Combine(_directory, "fenced.outbox");
        FakeProvider provider = new FakeProvider(); LeaseLossAfterFlush faults = new LeaseLossAfterFlush(provider);
        byte[] exact;
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, provider.Acquire(_identity, ZoneOutboxOwnershipMode.Active), null, faults))
        {
            faults.Armed = true; ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("durable"), DateTime.UtcNow, out reservation), Is.True);
            ZoneOutboxPersistedButFencedException error = Assert.Throws<ZoneOutboxPersistedButFencedException>(() => box.CommitReserved(reservation, DateTime.UtcNow));
            exact = error.TransportBytes;
            Assert.That(error.Event.EventSequence, Is.EqualTo(1));
        }
        provider.Current = true;
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, provider.Acquire(_identity, ZoneOutboxOwnershipMode.Active)))
            Assert.That(reopened.ReadOldestPending().TransportBytes, Is.EqualTo(exact));
    }

    [Test]
    public void CloseRechecksTheFullCurrentLeaseTuple()
    {
        FakeProvider provider = new FakeProvider(); ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 2, 4096);
        Open(runtime, Path.Combine(_directory, "close-lease.outbox"));
        List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("one"), DateTime.UtcNow, c => values.Add(c)), Is.True);
        DrainUntil(runtime, () => Has(values, ZonePlacementOutboxCompletionKind.DurableEnqueued));
        ZoneProgressEvent value = Find(values, ZonePlacementOutboxCompletionKind.DurableEnqueued).Event;
        Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.True); DrainUntil(runtime, () => runtime.GetState(_identity.PlacementId) == ZonePlacementOutboxState.Draining);
        Assert.That(runtime.TryAcknowledgeTerminal(_identity.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId), c => values.Add(c)), Is.True);
        DrainUntil(runtime, () => runtime.GetState(_identity.PlacementId) == ZonePlacementOutboxState.CloseEligible);
        provider.Token = 2;
        Assert.That(runtime.RequestClose(_identity.PlacementId, c => values.Add(c)), Is.True);
        DrainUntil(runtime, () => Has(values, ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Closed));
        Shutdown(runtime);
    }

    [Test]
    public void ShutdownDrainsAcceptedEventsBeforeReady_AndReopenReadsBothExactPayloads()
    {
        FakeProvider provider = new FakeProvider(); string path = Path.Combine(_directory, "shutdown-two.outbox");
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 2, 4096); Open(runtime, path);
        List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("one"), DateTime.UtcNow, c => values.Add(c)), Is.True);
        DrainUntil(runtime, () => Has(values, ZonePlacementOutboxCompletionKind.DurableEnqueued));
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("two"), DateTime.UtcNow, c => values.Add(c)), Is.True);
        runtime.RequestShutdown(c => values.Add(c));
        DrainUntil(runtime, () => runtime.ShutdownReady && Has(values, ZonePlacementOutboxCompletionKind.ShutdownReady)); runtime.CompleteShutdown();
        ZonePlacementOutboxRuntime reopened = new ZonePlacementOutboxRuntime(provider, 1, 2, 4096); Open(reopened, path, ZonePlacementOpenMode.OpenExisting);
        List<ZonePlacementOutboxCompletion> reads = new List<ZonePlacementOutboxCompletion>();
        Assert.That(reopened.TryReadOldestPending(_identity.PlacementId, c => reads.Add(c)), Is.True); DrainUntil(reopened, () => reads.Count == 1);
        Assert.That(reads[0].Event.EventSequence, Is.EqualTo(1));
        Assert.That(reopened.TryAcknowledgeTerminal(_identity.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(reads[0].Event, true, "Ok", reads[0].Event.EventId)), Is.True); DrainUntil(reopened, () => reopened.OutstandingTicketCount == 0);
        Assert.That(reopened.TryReadOldestPending(_identity.PlacementId, c => reads.Add(c)), Is.True); DrainUntil(reopened, () => reads.Count == 2);
        Assert.That(reads[1].Event.EventSequence, Is.EqualTo(2));
        Shutdown(reopened);
    }

    [Test]
    public void SharedWorkerSurvivesOneRuntimeShutdownAndServesAnother()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("shared-runtime"))
        {
            FakeProvider provider = new FakeProvider(); ZoneOutboxIdentity other = new ZoneOutboxIdentity("forest", 3, "other", 4, "33333333-3333-3333-3333-333333333333");
            ZonePlacementOutboxRuntime a = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096);
            ZonePlacementOutboxRuntime b = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096);
            List<ZonePlacementOutboxCompletion> opened = new List<ZonePlacementOutboxCompletion>();
            Assert.That(a.TryOpen(_identity, _limits, Path.Combine(_directory, "shared-a.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => opened.Add(c)), Is.True);
            Assert.That(b.TryOpen(other, _limits, Path.Combine(_directory, "shared-b.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => opened.Add(c)), Is.True);
            DrainBoth(a, b, () => opened.Count == 2);
            a.RequestShutdown(); DrainBoth(a, b, () => a.ShutdownReady); a.CompleteShutdown();
            Assert.That(worker.IsStopped, Is.False);
            List<ZonePlacementOutboxCompletion> committed = new List<ZonePlacementOutboxCompletion>();
            Assert.That(b.TrySubmitEvent(other.PlacementId, ZoneEventDraft.EnemyKilled("still-alive"), DateTime.UtcNow, c => committed.Add(c)), Is.True);
            DrainBoth(a, b, () => committed.Count == 1);
            Shutdown(b);
        }
    }

    [Test]
    public void ThrowingCallbackStillReleasesItsTicketAndPermit()
    {
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), 1, 1, 4096); Open(runtime, Path.Combine(_directory, "throwing-callback.outbox"));
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("one"), DateTime.UtcNow, c => { throw new InvalidOperationException("callback"); }), Is.True);
        DateTime until = DateTime.UtcNow.AddSeconds(5); while (runtime.OutstandingTicketCount != 0 && DateTime.UtcNow < until) { runtime.DrainCompletions(); Thread.Sleep(5); }
        Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0));
        Shutdown(runtime);
    }

    [Test]
    public void MainSubmitStaysCachedWhileAuthoritativeWorkerChecksAreBlocked()
    {
        AuthoritativeProvider provider = new AuthoritativeProvider();
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("authoritative-main-boundary"))
        using (ManualResetEventSlim started = new ManualResetEventSlim(false))
        using (ManualResetEventSlim release = new ManualResetEventSlim(false))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "authoritative-main-boundary.outbox"));
            provider.ClearCalls(); Assert.That(worker.TryEnqueue("block", () => { started.Set(); release.Wait(); }), Is.True); Assert.That(started.Wait(2000), Is.True);
            Stopwatch stopwatch = Stopwatch.StartNew(); Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("cached"), DateTime.UtcNow), Is.True); stopwatch.Stop();
            Assert.That(stopwatch.ElapsedMilliseconds, Is.LessThan(100)); Assert.That(provider.AuthorityCallCount, Is.EqualTo(0));
            release.Set(); DrainUntil(runtime, () => runtime.OutstandingTicketCount == 0);
            Assert.That(provider.AuthorityCallCount, Is.GreaterThan(0)); Assert.That(provider.AllAuthorityCallsOn(worker.ThreadId), Is.True);
            Shutdown(runtime);
        }
    }

    [Test]
    public void AuthoritativeRuntimeChecks_RunOnlyOnWorkerAndCarryFullProofs()
    {
        AuthoritativeProvider provider = new AuthoritativeProvider();
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("authoritative-all-worker"))
        {
            string path = Path.Combine(_directory, "authoritative-all-worker.outbox"); ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); Open(runtime, path);
            Assert.That(provider.AllAuthorityCallsOn(worker.ThreadId), Is.True); Assert.That(provider.AllMinimumsAre(TimeSpan.FromSeconds(5)), Is.True);
            provider.ClearCalls(); List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
            Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("worker-only"), DateTime.UtcNow, c => values.Add(c)), Is.True);
            DrainUntil(runtime, () => values.Count == 1); ZoneProgressEvent committed = values[0].Event;
            Assert.That(provider.AllAuthorityCallsOn(worker.ThreadId), Is.True); Assert.That(provider.AllMinimumsAre(TimeSpan.FromSeconds(5)), Is.True);
            provider.ClearCalls(); Assert.That(runtime.TryReadOldestPendingForTransport(_identity.PlacementId, c => values.Add(c)), Is.True);
            DrainUntil(runtime, () => values.Count == 2); ZonePlacementOutboxCompletion read = values[1];
            Assert.That(read.LeaseProof, Is.Not.Null); Assert.That(read.LeaseProof.Identity.PlacementId, Is.EqualTo(_identity.PlacementId)); Assert.That(provider.AllAuthorityCallsOn(worker.ThreadId), Is.True); Assert.That(provider.ContainsMinimum(TimeSpan.FromSeconds(11)), Is.True);
            provider.ClearCalls(); ZoneOutboxTerminalAck ack = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(committed, true, "Ok", committed.EventId);
            Assert.That(runtime.TryAcknowledgeTerminal(_identity.PlacementId, ack, c => values.Add(c)), Is.True); DrainUntil(runtime, () => values.Count == 3);
            Assert.That(values[2].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.TerminalAcknowledged)); Assert.That(provider.AllAuthorityCallsOn(worker.ThreadId), Is.True); Assert.That(provider.AllMinimumsAre(TimeSpan.FromSeconds(5)), Is.True);
            provider.ClearCalls(); Assert.That(runtime.RequestSeal(_identity.PlacementId, c => values.Add(c)), Is.True); DrainUntil(runtime, () => Has(values, ZonePlacementOutboxCompletionKind.Sealed));
            Assert.That(provider.AllAuthorityCallsOn(worker.ThreadId), Is.True); Assert.That(provider.AllMinimumsAre(TimeSpan.FromSeconds(5)), Is.True); Shutdown(runtime);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AuthoritativePostFlushLoss_ReportsNoSuccessfulAckOrSealCallbackButPersistsFrame(bool acknowledge)
    {
        AuthoritativeProvider provider = new AuthoritativeProvider(); string path = Path.Combine(_directory, acknowledge ? "authoritative-ack-fence.outbox" : "authoritative-seal-fence.outbox");
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("authoritative-post-flush" + acknowledge))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); Open(runtime, path);
            List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
            if (acknowledge)
            {
                Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("ack"), DateTime.UtcNow, c => values.Add(c)), Is.True); DrainUntil(runtime, () => values.Count == 1);
                provider.LastLease.FailAtAttempt(4); provider.ClearCalls(); ZoneProgressEvent value = values[0].Event;
                Assert.That(runtime.TryAcknowledgeTerminal(_identity.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId), c => values.Add(c)), Is.True);
                DrainUntil(runtime, () => values.Count == 2); Assert.That(Has(values, ZonePlacementOutboxCompletionKind.TerminalAcknowledged), Is.False);
            }
            else
            {
                provider.LastLease.FailAtAttempt(4); provider.ClearCalls(); Assert.That(runtime.RequestSeal(_identity.PlacementId, c => values.Add(c)), Is.True);
                DrainUntil(runtime, () => values.Count == 1); Assert.That(Has(values, ZonePlacementOutboxCompletionKind.Sealed), Is.False);
            }
            Assert.That(values[values.Count - 1].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted)); Assert.That(provider.AllAuthorityCallsOn(worker.ThreadId), Is.True); Assert.That(provider.AllMinimumsAre(TimeSpan.FromSeconds(5)), Is.True);
            runtime.RequestShutdown(); DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, new FakeLease(_identity, ZoneOutboxOwnershipMode.Active, new FakeProvider())))
        {
            Assert.That(reopened.PendingCount, Is.EqualTo(0)); Assert.That(reopened.IsSealed, Is.EqualTo(!acknowledge));
        }
    }

    [Test]
    public void AdmissionByteBudgetRejectionRollsBackReservationAndTickets()
    {
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), 1, 1, 1); Open(runtime, Path.Combine(_directory, "admission-byte-rollback.outbox"));
        Assert.DoesNotThrow(() => Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("too-large"), DateTime.UtcNow), Is.False));
        Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0));
        Shutdown(runtime);
    }

    [Test]
    public void RejectedAdmissionEnqueue_RollsBackReservationTicketAndBytesBeforeLaterAcceptance()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("admission-reject"))
        {
            bool rejectNextAdmission = false;
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096, (runtimeId, identityKey) =>
            {
                if (rejectNextAdmission) { rejectNextAdmission = false; return false; }
                return true;
            });
            Open(runtime, Path.Combine(_directory, "admission-reject.outbox"));
            rejectNextAdmission = true;
            Assert.DoesNotThrow(() => Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("rejected"), DateTime.UtcNow), Is.False));
            Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0));
            List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
            Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("accepted"), DateTime.UtcNow, c => values.Add(c)), Is.True);
            DrainUntil(runtime, () => values.Count == 1);
            Assert.That(values[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.DurableEnqueued)); Assert.That(values[0].Event.EventSequence, Is.EqualTo(1)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0));
            Shutdown(runtime);
        }
    }

    [Test]
    public void ThrowingAdmissionEnqueue_RollsBackReservationTicketAndBytesBeforeRethrowingTheOriginalException()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("admission-throw"))
        {
            ZonePlacementOutboxRuntime runtime = null; bool throwNextAdmission = false; int ticketsAtEnqueue = -1, callbacks = 0; InvalidOperationException expected = new InvalidOperationException("admission enqueue failed");
            runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096, (runtimeId, identityKey) =>
            {
                ticketsAtEnqueue = runtime.OutstandingTicketCount;
                if (throwNextAdmission) { throwNextAdmission = false; throw expected; }
                return true;
            });
            Open(runtime, Path.Combine(_directory, "admission-throw.outbox")); throwNextAdmission = true;
            InvalidOperationException actual = Assert.Throws<InvalidOperationException>(() => runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("throws"), DateTime.UtcNow, c => callbacks++));
            Assert.That(actual, Is.SameAs(expected)); Assert.That(ticketsAtEnqueue, Is.EqualTo(1)); Assert.That(callbacks, Is.EqualTo(0)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active));
            List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>(); Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("accepted"), DateTime.UtcNow, c => values.Add(c)), Is.True); DrainUntil(runtime, () => values.Count == 1);
            Assert.That(values[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.DurableEnqueued)); Assert.That(values[0].Event.EventSequence, Is.EqualTo(1)); Shutdown(runtime);
        }
    }

    [Test]
    public void RealWorkerEnqueueRaceAfterReservation_RollsBackWithoutCompletionThenShutsDownBoundedly()
    {
        FakeProvider provider = new FakeProvider();
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("admission-real-false"))
        {
            ZonePlacementOutboxRuntime runtime = null; int ticketsAtEnqueue = -1, callbacks = 0;
            runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096, (runtimeId, identityKey) =>
            {
                ticketsAtEnqueue = runtime.OutstandingTicketCount; worker.RequestStop(); return true;
            });
            Open(runtime, Path.Combine(_directory, "admission-real-false.outbox"));
            Assert.DoesNotThrow(() => Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("stopped"), DateTime.UtcNow, c => callbacks++), Is.False));
            Assert.That(ticketsAtEnqueue, Is.EqualTo(1)); Assert.That(callbacks, Is.EqualTo(0)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(runtime.GetState(_identity.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active));
            WaitUntil(() => worker.IsStopped); runtime.RequestShutdown(); DrainUntil(runtime, () => runtime.ShutdownReady); Assert.That(provider.DisposeCount, Is.EqualTo(1)); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void AdmissionReservationAndEnqueue_AreAtomicAgainstConcurrentSubmission()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("admission-atomic"))
        using (ManualResetEventSlim reservationCreated = new ManualResetEventSlim(false))
        using (ManualResetEventSlim releaseAdmission = new ManualResetEventSlim(false))
        using (ManualResetEventSlim firstFinished = new ManualResetEventSlim(false))
        using (ManualResetEventSlim secondFinished = new ManualResetEventSlim(false))
        {
            int admissions = 0; Exception firstError = null, secondError = null; bool firstAccepted = false, secondAccepted = true;
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096, (runtimeId, identityKey) =>
            {
                if (Interlocked.Increment(ref admissions) == 1) { reservationCreated.Set(); releaseAdmission.Wait(); }
                return true;
            });
            Open(runtime, Path.Combine(_directory, "admission-atomic.outbox"));
            Thread first = new Thread(() => { try { firstAccepted = runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("first"), DateTime.UtcNow); } catch (Exception error) { firstError = error; } finally { firstFinished.Set(); } });
            first.Start(); Assert.That(reservationCreated.Wait(2000), Is.True);
            Thread second = new Thread(() => { try { secondAccepted = runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("second"), DateTime.UtcNow); } catch (Exception error) { secondError = error; } finally { secondFinished.Set(); } });
            second.Start(); Assert.That(secondFinished.Wait(100), Is.False, "The second admission must not pass the reservation/enqueue boundary while the first holds it.");
            releaseAdmission.Set(); Assert.That(firstFinished.Wait(2000), Is.True); Assert.That(secondFinished.Wait(2000), Is.True); Assert.That(first.Join(2000), Is.True); Assert.That(second.Join(2000), Is.True);
            Assert.That(firstError, Is.Null); Assert.That(secondError, Is.Null); Assert.That(firstAccepted, Is.True); Assert.That(secondAccepted, Is.False);
            DrainUntil(runtime, () => runtime.OutstandingTicketCount == 0); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Shutdown(runtime);
        }
    }

    [Test]
    public void ShutdownFencesAllNewOperationsAndDrainsTwoAlreadyAcceptedEventsBeforeReopen()
    {
        FakeProvider provider = new FakeProvider(); string path = Path.Combine(_directory, "shutdown-fence-two.outbox");
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("shutdown-fence-two"))
        using (ManualResetEventSlim blocking = new ManualResetEventSlim(false))
        using (ManualResetEventSlim release = new ManualResetEventSlim(false))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 2, 4096); Open(runtime, path);
            Assert.That(worker.TryEnqueue("block", () => { blocking.Set(); release.Wait(); }), Is.True);
            Assert.That(blocking.Wait(2000), Is.True);
            List<ZonePlacementOutboxCompletion> completed = new List<ZonePlacementOutboxCompletion>();
            Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("one"), DateTime.UtcNow, c => completed.Add(c)), Is.True);
            Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("two"), DateTime.UtcNow, c => completed.Add(c)), Is.True);
            runtime.RequestShutdown(c => completed.Add(c));
            Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("late"), DateTime.UtcNow), Is.False);
            Assert.That(runtime.TryReadOldestPending(_identity.PlacementId), Is.False);
            Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.False);
            Assert.That(runtime.RequestClose(_identity.PlacementId), Is.False);
            release.Set();
            DrainUntil(runtime, () => runtime.ShutdownReady && Has(completed, ZonePlacementOutboxCompletionKind.ShutdownReady));
            Assert.That(completed.FindAll(c => c.Kind == ZonePlacementOutboxCompletionKind.DurableEnqueued).Count, Is.EqualTo(2));
            runtime.CompleteShutdown();
        }
        ZonePlacementOutboxRuntime reopened = new ZonePlacementOutboxRuntime(provider, 1, 2, 4096); Open(reopened, path, ZonePlacementOpenMode.OpenExisting);
        List<ZonePlacementOutboxCompletion> reads = new List<ZonePlacementOutboxCompletion>();
        Assert.That(reopened.TryReadOldestPending(_identity.PlacementId, c => reads.Add(c)), Is.True); DrainUntil(reopened, () => reads.Count == 1);
        Assert.That(reopened.TryAcknowledgeTerminal(_identity.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(reads[0].Event, true, "Ok", reads[0].Event.EventId)), Is.True); DrainUntil(reopened, () => reopened.OutstandingTicketCount == 0);
        Assert.That(reopened.TryReadOldestPending(_identity.PlacementId, c => reads.Add(c)), Is.True); DrainUntil(reopened, () => reads.Count == 2);
        Assert.That(reads[0].Event.EventSequence, Is.EqualTo(1)); Assert.That(reads[1].Event.EventSequence, Is.EqualTo(2));
        Shutdown(reopened);
    }

    [Test]
    public void OpenLeaseLossBeforeDrainBecomesFaultedInsteadOfAdmittingGameplay()
    {
        FakeProvider provider = new FakeProvider(); ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096);
        List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TryOpen(_identity, _limits, Path.Combine(_directory, "open-drain-fenced.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => values.Add(c)), Is.True);
        WaitUntil(() => provider.AcquireCount == 1 && File.Exists(Path.Combine(_directory, "open-drain-fenced.outbox")));
        provider.Current = false;
        DrainUntil(runtime, () => values.Count == 1);
        Assert.That(values[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("blocked"), DateTime.UtcNow), Is.False);
        runtime.RequestShutdown(); DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
    }

    [Test]
    public void FaultedPlacementKeepsItsActiveSlotUntilWorkerCleanupFinishes()
    {
        FakeProvider provider = new FakeProvider(); ZoneOutboxIdentity second = new ZoneOutboxIdentity("forest", 3, "other", 4, "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("faulted-slot"))
        using (ManualResetEventSlim blocking = new ManualResetEventSlim(false))
        using (ManualResetEventSlim release = new ManualResetEventSlim(false))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
            string firstPath = Path.Combine(_directory, "faulted-slot-a.outbox"); Assert.That(runtime.TryOpen(_identity, _limits, firstPath, ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => values.Add(c)), Is.True);
            WaitUntil(() => provider.AcquireCount == 1 && File.Exists(firstPath));
            Assert.That(worker.TryEnqueue("block", () => { blocking.Set(); release.Wait(); }), Is.True); Assert.That(blocking.Wait(2000), Is.True);
            provider.Current = false; runtime.DrainCompletions(); Assert.That(values[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.Faulted));
            Assert.That(runtime.TryOpen(second, _limits, Path.Combine(_directory, "faulted-slot-b.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False);
            provider.Current = true; release.Set();
            WaitUntil(() => provider.DisposeCount == 1);
            Assert.That(runtime.TryOpen(second, _limits, Path.Combine(_directory, "faulted-slot-b.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.True);
            DrainUntil(runtime, () => runtime.OutstandingTicketCount == 0); Shutdown(runtime);
        }
    }

    [Test]
    public void RuntimeMapsPostFlushFenceToExactPersistedButFencedWithoutDurableSuccess()
    {
        FakeProvider provider = new FakeProvider(); LeaseLossAfterFlush faults = new LeaseLossAfterFlush(provider); provider.Faults = faults;
        string path = Path.Combine(_directory, "runtime-fenced.outbox"); ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096); Open(runtime, path);
        faults.Armed = true; List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("durable"), DateTime.UtcNow, c => values.Add(c)), Is.True);
        DrainUntil(runtime, () => values.Count == 1);
        Assert.That(values[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.PersistedButFenced));
        Assert.That(values[0].Event, Is.Not.Null); Assert.That(values[0].TransportBytes, Is.EqualTo(ZoneProgressEventCodec.Encode(values[0].Event)));
        Assert.That(Has(values, ZonePlacementOutboxCompletionKind.DurableEnqueued), Is.False);
        runtime.RequestShutdown(); DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
        provider.Current = true; provider.Faults = null;
        ZonePlacementOutboxRuntime reopened = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096); Open(reopened, path, ZonePlacementOpenMode.OpenExisting);
        List<ZonePlacementOutboxCompletion> reads = new List<ZonePlacementOutboxCompletion>(); Assert.That(reopened.TryReadOldestPending(_identity.PlacementId, c => reads.Add(c)), Is.True); DrainUntil(reopened, () => reads.Count == 1);
        Assert.That(reads[0].TransportBytes, Is.EqualTo(values[0].TransportBytes)); Shutdown(reopened);
    }

    [Test]
    public void ExternalSharedWorkerStopConvergesAttachedRuntimeAndReleasesLease()
    {
        FakeProvider provider = new FakeProvider();
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("external-stop"))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "external-stop.outbox"));
            worker.RequestStop(); WaitUntil(() => worker.IsStopped);
            List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
            runtime.RequestShutdown(c => values.Add(c)); DrainUntil(runtime, () => runtime.ShutdownReady);
            Assert.That(runtime.TryOpen(new ZoneOutboxIdentity("forest", 3, "other", 4, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), _limits, Path.Combine(_directory, "never-acquire.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active), Is.False);
            Assert.That(provider.AcquireCount, Is.EqualTo(1)); Assert.That(provider.DisposeCount, Is.EqualTo(1));
            runtime.CompleteShutdown();
        }
    }

    [TestCase("Open")]
    [TestCase("Commit")]
    [TestCase("Read")]
    [TestCase("Ack")]
    [TestCase("Seal")]
    [TestCase("Close")]
    public void FatalWorkerConvertsEveryAcceptedRuntimeOperationToOneWorkerStoppedCompletion(string operation)
    {
        FakeProvider provider = new FakeProvider(); string path = Path.Combine(_directory, "fatal-" + operation + ".outbox");
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("fatal-runtime-" + operation))
        using (ManualResetEventSlim blocking = new ManualResetEventSlim(false))
        using (ManualResetEventSlim release = new ManualResetEventSlim(false))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 2, 4096);
            ZoneProgressEvent eventValue = null;
            if (operation != "Open")
            {
                Open(runtime, path);
                if (operation == "Ack" || operation == "Close")
                {
                    List<ZonePlacementOutboxCompletion> committed = new List<ZonePlacementOutboxCompletion>(); Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("one"), DateTime.UtcNow, c => committed.Add(c)), Is.True); DrainUntil(runtime, () => committed.Count == 1); eventValue = committed[0].Event;
                }
                if (operation == "Close")
                {
                    Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.True); DrainUntil(runtime, () => runtime.GetState(_identity.PlacementId) == ZonePlacementOutboxState.Draining);
                    Assert.That(runtime.TryAcknowledgeTerminal(_identity.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(eventValue, true, "Ok", eventValue.EventId)), Is.True); DrainUntil(runtime, () => runtime.GetState(_identity.PlacementId) == ZonePlacementOutboxState.CloseEligible);
                }
            }
            Assert.That(worker.TryEnqueue("block", () => { blocking.Set(); release.Wait(); }), Is.True); Assert.That(blocking.Wait(2000), Is.True);
            List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>();
            Assert.That(worker.TryEnqueue("fatal", () => { throw new InvalidOperationException("fatal"); }), Is.True);
            if (operation == "Open") Assert.That(runtime.TryOpen(_identity, _limits, path, ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => { Assert.That(runtime.OutstandingTicketCount, Is.GreaterThan(0)); values.Add(c); }), Is.True);
            else if (operation == "Commit") Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("two"), DateTime.UtcNow, c => { Assert.That(runtime.OutstandingTicketCount, Is.GreaterThan(0)); values.Add(c); }), Is.True);
            else if (operation == "Read") Assert.That(runtime.TryReadOldestPending(_identity.PlacementId, c => { Assert.That(runtime.OutstandingTicketCount, Is.GreaterThan(0)); values.Add(c); }), Is.True);
            else if (operation == "Ack") Assert.That(runtime.TryAcknowledgeTerminal(_identity.PlacementId, ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(eventValue, true, "Ok", eventValue.EventId), c => { Assert.That(runtime.OutstandingTicketCount, Is.GreaterThan(0)); values.Add(c); }), Is.True);
            else if (operation == "Seal") Assert.That(runtime.RequestSeal(_identity.PlacementId, c => { Assert.That(runtime.OutstandingTicketCount, Is.GreaterThan(0)); values.Add(c); }), Is.True);
            else Assert.That(runtime.RequestClose(_identity.PlacementId, c => { Assert.That(runtime.OutstandingTicketCount, Is.GreaterThan(0)); values.Add(c); }), Is.True);
            release.Set();
            DrainUntil(runtime, () => runtime.ShutdownReady && values.Count == 1);
            Assert.That(values[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.WorkerStopped)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(provider.DisposeCount, Is.EqualTo(provider.AcquireCount));
            runtime.CompleteShutdown();
        }
    }

    [Test]
    public void ShutdownReadyCallbackCanCompleteShutdownImmediatelyWithoutMainThreadIo()
    {
        FakeProvider provider = new FakeProvider(); ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "ready-immediate.outbox"));
        runtime.RequestShutdown(c => runtime.CompleteShutdown()); DrainUntil(runtime, () => runtime.ShutdownReady);
        Assert.That(provider.AcquireThreadId, Is.EqualTo(runtime.WorkerThreadId)); Assert.That(provider.DisposeThreadId, Is.EqualTo(runtime.WorkerThreadId)); Assert.That(provider.DisposeCount, Is.EqualTo(1));
    }

    [Test]
    public void FatalDuringBlockedDurableCallbackDoesNotRewriteTheDeliveringCompletion()
    {
        FakeProvider provider = new FakeProvider();
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("fatal-delivery"))
        using (ManualResetEventSlim callbackStarted = new ManualResetEventSlim(false))
        using (ManualResetEventSlim releaseCallback = new ManualResetEventSlim(false))
        using (ManualResetEventSlim commitQueued = new ManualResetEventSlim(false))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "fatal-delivery.outbox"));
            int callbackCount = 0; bool fieldsUnchanged = false;
            Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("one"), DateTime.UtcNow, c =>
            {
                callbackCount++; ZonePlacementOutboxCompletionKind kind = c.Kind; ZoneProgressEvent value = c.Event; byte[] bytes = c.TransportBytes; Exception error = c.Error;
                callbackStarted.Set(); releaseCallback.Wait();
                fieldsUnchanged = c.Kind == kind && c.Event == value && c.Error == error && SameBytes(c.TransportBytes, bytes);
            }), Is.True);
            Assert.That(worker.TryEnqueue("after-commit", () => commitQueued.Set()), Is.True); Assert.That(commitQueued.Wait(2000), Is.True);
            Thread delivery = new Thread(() => runtime.DrainCompletions()); delivery.Start(); Assert.That(callbackStarted.Wait(2000), Is.True);
            Assert.That(worker.TryEnqueue("fatal", () => { throw new InvalidOperationException("fatal"); }), Is.True); WaitUntil(() => worker.IsStopped);
            Assert.That(callbackCount, Is.EqualTo(1)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(1)); Assert.That(runtime.HeldDataBytes, Is.GreaterThan(0));
            releaseCallback.Set(); Assert.That(delivery.Join(2000), Is.True);
            Assert.That(fieldsUnchanged, Is.True); Assert.That(callbackCount, Is.EqualTo(1)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(runtime.ShutdownReady, Is.True);
            runtime.CompleteShutdown();
        }
    }

    [Test]
    public void ThousandsOfSubmitDrainAndControlCyclesLeaveNoRuntimeTrackingOrBytes()
    {
        ZoneOutboxLimits limits = new ZoneOutboxLimits(2500, 1024 * 1024, TimeSpan.FromMinutes(5), 4 * 1024 * 1024);
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), 1, 1, 4096);
        List<ZonePlacementOutboxCompletion> opened = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TryOpen(_identity, limits, Path.Combine(_directory, "thousands.outbox"), ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => opened.Add(c)), Is.True); DrainUntil(runtime, () => opened.Count == 1);
        for (int i = 0; i < 2000; i++)
        {
            Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("enemy-" + i), DateTime.UtcNow), Is.True);
            DrainUntil(runtime, () => runtime.OutstandingTicketCount == 0);
        }
        Assert.That(runtime.TryReadOldestPending(_identity.PlacementId), Is.True); DrainUntil(runtime, () => runtime.OutstandingTicketCount == 0);
        Assert.That(runtime.RequestSeal(_identity.PlacementId), Is.True); DrainUntil(runtime, () => runtime.OutstandingTicketCount == 0);
        Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Shutdown(runtime);
    }

    [Test]
    public void ReservationTicketFencesShutdownAndPreFenceCommitPreservesSequence()
    {
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), 1, 2, 4096); Open(runtime, Path.Combine(_directory, "reservation-fence.outbox"));
        ZonePlacementOutboxReservationTicket first;
        Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("first"), DateTime.UtcNow, out first), Is.True);
        runtime.RequestShutdown();
        Assert.That(runtime.TryCommitReservation(first), Is.True);
        DrainUntil(runtime, () => runtime.OutstandingTicketCount == 0);
        Assert.That(first.State, Is.EqualTo(ZonePlacementOutboxReservationTicketState.Committed));
        DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();

        ZonePlacementOutboxRuntime reopened = new ZonePlacementOutboxRuntime(new FakeProvider(), 1, 2, 4096); Open(reopened, Path.Combine(_directory, "reservation-fence.outbox"), ZonePlacementOpenMode.OpenExisting);
        List<ZonePlacementOutboxCompletion> values = new List<ZonePlacementOutboxCompletion>(); Assert.That(reopened.TryReadOldestPending(_identity.PlacementId, c => values.Add(c)), Is.True); DrainUntil(reopened, () => values.Count == 1);
        Assert.That(values[0].Event.EventSequence, Is.EqualTo(1)); Shutdown(reopened);
    }

    [Test]
    public void ReservationTicketRejectsForeignAndDoubleUseAndReleasesWorkerSlotOnCancel()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker(1, "reservation-capacity"))
        {
            CountingUuidSource uuids = new CountingUuidSource(); FakeProvider provider = new FakeProvider { UuidSource = uuids };
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "reservation-cancel.outbox"));
            ZonePlacementOutboxReservationTicket ticket; Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("cancel"), DateTime.UtcNow, out ticket), Is.True);
            long expectedBytes = ZoneProgressEventCodec.Encode(ZoneProgressEventCodec.Create(_identity, ZoneEventDraft.EnemyKilled("cancel"), uuids.Value, 1)).Length;
            Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(1)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(expectedBytes)); Assert.That(worker.ReservedSlotCount, Is.EqualTo(1)); Assert.That(uuids.Count, Is.EqualTo(0));
            Assert.That(worker.TryEnqueue("other", () => { }), Is.False, "reserved worker slot must count against every enqueue path");
            Assert.That(runtime.TryCancelReservation(ticket), Is.True); Assert.That(runtime.TryCancelReservation(ticket), Is.False);
            DrainUntil(runtime, () => ticket.State == ZonePlacementOutboxReservationTicketState.Canceled && runtime.OutstandingTicketCount == 0);
            Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(worker.ReservedSlotCount, Is.EqualTo(0)); Assert.That(uuids.Count, Is.EqualTo(0));
            using (ManualResetEventSlim otherRan = new ManualResetEventSlim(false))
            {
                Assert.That(worker.TryEnqueue("other", () => otherRan.Set()), Is.True); Assert.That(otherRan.Wait(2000), Is.True);
            }
            ZonePlacementOutboxReservationTicket committed; List<ZonePlacementOutboxCompletion> committedValues = new List<ZonePlacementOutboxCompletion>();
            Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("after-cancel"), DateTime.UtcNow, out committed), Is.True);
            Assert.That(runtime.TryCommitReservation(committed, c => committedValues.Add(c)), Is.True); DrainUntil(runtime, () => committedValues.Count == 1);
            Assert.That(committedValues[0].Event.EventSequence, Is.EqualTo(1), "cancellation must not consume a sequence"); Assert.That(uuids.Count, Is.EqualTo(1));
            ZonePlacementOutboxRuntime foreign = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096);
            Assert.That(foreign.TryCommitReservation(ticket), Is.False); Assert.That(runtime.TryCommitReservation(ticket), Is.False); Assert.That(runtime.TryCancelReservation(ticket), Is.False); Shutdown(runtime); foreign.RequestShutdown(); DrainUntil(foreign, () => foreign.ShutdownReady); foreign.CompleteShutdown();
        }
    }

    [Test]
    public void OperationPermitShutdownGraceFaultsOnlyUnreleasedPermitAtExactlyFiveSeconds()
    {
        long clock = 0;
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("operation-permit-grace"))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096, null, () => clock); Open(runtime, Path.Combine(_directory, "operation-permit-grace.outbox"));
            Assert.That(runtime.TryReserveOperationPermit(_identity.PlacementId, 1024, out ZoneOperationPermitTicket ticket), Is.True);
            runtime.RequestShutdown(); clock = 5L * Stopwatch.Frequency - 1; runtime.DrainCompletions(); Assert.That(ticket.State, Is.EqualTo(ZoneOperationPermitTicketState.Reserved));
            clock = 5L * Stopwatch.Frequency; runtime.DrainCompletions();
            Assert.That(ticket.State, Is.EqualTo(ZoneOperationPermitTicketState.Faulted)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(worker.ReservedSlotCount, Is.EqualTo(0));
            DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void OperationPermitReleasePendingSurvivesShutdownGraceAndReturnsOnlyOnMainLoopDrain()
    {
        long clock = 0;
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("operation-permit-release-grace"))
        using (ManualResetEventSlim started = new ManualResetEventSlim(false))
        using (ManualResetEventSlim release = new ManualResetEventSlim(false))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096, null, () => clock); Open(runtime, Path.Combine(_directory, "operation-permit-release-grace.outbox"));
            Assert.That(worker.TryEnqueue("block", () => { started.Set(); release.Wait(); }), Is.True); Assert.That(started.Wait(2000), Is.True);
            Assert.That(runtime.TryReserveOperationPermit(_identity.PlacementId, 1024, out ZoneOperationPermitTicket ticket), Is.True);
            var values = new List<ZonePlacementOutboxCompletion>(); runtime.RequestShutdown(); Assert.That(runtime.TryReleaseOperationPermit(ticket, values.Add), Is.True);
            clock = 5L * Stopwatch.Frequency; runtime.DrainCompletions(); Assert.That(ticket.State, Is.EqualTo(ZoneOperationPermitTicketState.ReleasePending)); Assert.That(runtime.HeldDataBytes, Is.GreaterThan(0));
            release.Set(); DrainUntil(runtime, () => values.Count == 1 && runtime.ShutdownReady);
            Assert.That(values[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.OperationPermitReleased)); Assert.That(ticket.State, Is.EqualTo(ZoneOperationPermitTicketState.Released)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void ShutdownGraceFaultsOnlyUncommittedReservationWithoutCancelingIt()
    {
        long clock = 0;
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("reservation-grace"))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096, null, () => clock); Open(runtime, Path.Combine(_directory, "reservation-grace.outbox"));
            ZonePlacementOutboxReservationTicket ticket; Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("grace"), DateTime.UtcNow, out ticket), Is.True);
            runtime.RequestShutdown(); clock = 5L * Stopwatch.Frequency - 1; runtime.DrainCompletions(); Assert.That(ticket.State, Is.EqualTo(ZonePlacementOutboxReservationTicketState.Reserved));
            clock = 5L * Stopwatch.Frequency; runtime.DrainCompletions(); Assert.That(ticket.State, Is.EqualTo(ZonePlacementOutboxReservationTicketState.ShutdownFaulted)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.TryCommitReservation(ticket), Is.False); Assert.That(runtime.TryCancelReservation(ticket), Is.False); Assert.That(worker.ReservedSlotCount, Is.EqualTo(0));
            DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void ShutdownGraceDoesNotFaultCancelAlreadyTransferredToWorker()
    {
        long clock = 0;
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker("reservation-cancel-grace"))
        using (ManualResetEventSlim started = new ManualResetEventSlim(false))
        using (ManualResetEventSlim release = new ManualResetEventSlim(false))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096, null, () => clock); Open(runtime, Path.Combine(_directory, "reservation-cancel-grace.outbox"));
            Assert.That(worker.TryEnqueue("block", () => { started.Set(); release.Wait(); }), Is.True); Assert.That(started.Wait(2000), Is.True);
            ZonePlacementOutboxReservationTicket ticket; Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("cancel-grace"), DateTime.UtcNow, out ticket), Is.True);
            runtime.RequestShutdown(); Assert.That(runtime.TryCancelReservation(ticket), Is.True); clock = 5L * Stopwatch.Frequency; runtime.DrainCompletions();
            Assert.That(ticket.State, Is.EqualTo(ZonePlacementOutboxReservationTicketState.Reserved)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(1));
            release.Set(); DrainUntil(runtime, () => ticket.State == ZonePlacementOutboxReservationTicketState.Canceled && runtime.ShutdownReady); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void ExternalWorkerStopFaultsReservedTicketWithoutSynthesizingCancel()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker(1, "reservation-stop"))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "reservation-stop.outbox"));
            ZonePlacementOutboxReservationTicket ticket; Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("stop"), DateTime.UtcNow, out ticket), Is.True);
            worker.RequestStop(); WaitUntil(() => worker.IsStopped); runtime.DrainCompletions();
            Assert.That(ticket.State, Is.EqualTo(ZonePlacementOutboxReservationTicketState.ShutdownFaulted)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(worker.ReservedSlotCount, Is.EqualTo(0));
            DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void CancelLeaseFailureFaultsTicketAndReleasesEveryReservationLedger()
    {
        FakeProvider provider = new FakeProvider();
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker(1, "reservation-cancel-lease-failure"))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, worker, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "reservation-cancel-lease-failure.outbox"));
            ZonePlacementOutboxReservationTicket ticket; Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("lease-failure"), DateTime.UtcNow, out ticket), Is.True);
            provider.Current = false; runtime.RequestShutdown(); Assert.That(runtime.TryCancelReservation(ticket), Is.True);
            DrainUntil(runtime, () => ticket.State == ZonePlacementOutboxReservationTicketState.ShutdownFaulted && runtime.OutstandingTicketCount == 0);
            Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(worker.ReservedSlotCount, Is.EqualTo(0)); DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void RuntimeOwnedWorkerRetainsFaultCleanupAndShutdownCapacityWithReservedDataAndControlWork()
    {
        long clock = 0; BlockingWriteFailure faults = new BlockingWriteFailure(); FakeProvider provider = new FakeProvider { Faults = faults };
        ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(provider, 1, 2, 4096, () => clock); Open(runtime, Path.Combine(_directory, "reservation-runtime-capacity.outbox"));
        ZonePlacementOutboxReservationTicket held; Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("held"), DateTime.UtcNow, out held), Is.True);
        faults.Armed = true; Assert.That(runtime.TrySubmitEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("fault"), DateTime.UtcNow), Is.True); Assert.That(faults.Started.Wait(2000), Is.True);
        Assert.That(runtime.TryReadOldestPending(_identity.PlacementId), Is.True, "control work must retain its A slot while D data slots are held"); runtime.RequestShutdown();
        Assert.That(runtime.WorkerReservedSlotCount, Is.EqualTo(1)); Assert.That(runtime.WorkerQueuedSlotCount, Is.EqualTo(2), "the queued control work and shutdown marker must both fit beside the held reservation");
        faults.Release.Set(); DrainUntil(runtime, () => held.State == ZonePlacementOutboxReservationTicketState.ShutdownFaulted);
        clock = 5L * Stopwatch.Frequency;
        DrainUntil(runtime, () => runtime.ShutdownReady);
        Assert.That(held.State, Is.EqualTo(ZonePlacementOutboxReservationTicketState.ShutdownFaulted)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(runtime.WorkerReservedSlotCount, Is.EqualTo(0)); Assert.That(runtime.WorkerQueuedSlotCount, Is.EqualTo(0)); runtime.CompleteShutdown();
    }

    [Test]
    public void FatalWorkerFaultsReservedTicketWithoutSynthesizingCancellation()
    {
        using (ZoneProgressPersistenceWorker worker = new ZoneProgressPersistenceWorker(2, "reservation-fatal"))
        {
            ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(new FakeProvider(), worker, 1, 1, 4096); Open(runtime, Path.Combine(_directory, "reservation-fatal.outbox"));
            ZonePlacementOutboxReservationTicket ticket; Assert.That(runtime.TryReserveEvent(_identity.PlacementId, ZoneEventDraft.EnemyKilled("fatal"), DateTime.UtcNow, out ticket), Is.True);
            Assert.That(worker.TryEnqueue("fatal", () => { throw new InvalidOperationException("fatal"); }), Is.True); WaitUntil(() => worker.IsStopped); DrainUntil(runtime, () => runtime.ShutdownReady);
            Assert.That(ticket.State, Is.EqualTo(ZonePlacementOutboxReservationTicketState.ShutdownFaulted)); Assert.That(ticket.State, Is.Not.EqualTo(ZonePlacementOutboxReservationTicketState.Canceled)); Assert.That(runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(runtime.HeldDataBytes, Is.EqualTo(0)); Assert.That(worker.ReservedSlotCount, Is.EqualTo(0)); runtime.CompleteShutdown();
        }
    }

    private void Open(ZonePlacementOutboxRuntime runtime, string path, ZonePlacementOpenMode mode = ZonePlacementOpenMode.CreateNew)
    {
        List<ZonePlacementOutboxCompletion> completion = new List<ZonePlacementOutboxCompletion>();
        Assert.That(runtime.TryOpen(_identity, _limits, path, mode, ZoneOutboxOwnershipMode.Active, c => completion.Add(c)), Is.True);
        DrainUntil(runtime, () => completion.Count == 1);
        Assert.That(completion[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.OpenSucceeded));
    }
    private static void DrainUntil(ZonePlacementOutboxRuntime runtime, Func<bool> ready)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ready() && DateTime.UtcNow < deadline) { runtime.DrainCompletions(); Thread.Sleep(5); }
        runtime.DrainCompletions(); Assert.That(ready(), Is.True, "timed out waiting for worker completion");
    }
    private static void DrainBoth(ZonePlacementOutboxRuntime a, ZonePlacementOutboxRuntime b, Func<bool> ready)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!ready() && DateTime.UtcNow < deadline) { a.DrainCompletions(); b.DrainCompletions(); Thread.Sleep(5); }
        a.DrainCompletions(); b.DrainCompletions(); Assert.That(ready(), Is.True, "timed out waiting for shared worker completion");
    }
    private static void WaitUntil(Func<bool> ready)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!ready() && DateTime.UtcNow < deadline) Thread.Sleep(5);
        Assert.That(ready(), Is.True, "timed out waiting for worker state");
    }
    private static bool Has(List<ZonePlacementOutboxCompletion> values, ZonePlacementOutboxCompletionKind kind) { return Find(values, kind) != null; }
    private static ZonePlacementOutboxCompletion Find(List<ZonePlacementOutboxCompletion> values, ZonePlacementOutboxCompletionKind kind) { return values.Find(c => c.Kind == kind); }
    private static bool SameBytes(byte[] first, byte[] second)
    {
        if (first == null || second == null) return first == second;
        if (first.Length != second.Length) return false;
        for (int i = 0; i < first.Length; i++) if (first[i] != second[i]) return false;
        return true;
    }
    private static void Shutdown(ZonePlacementOutboxRuntime runtime) { runtime.RequestShutdown(); DrainUntil(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown(); }

    private sealed class FakeProvider : IZoneOutboxOwnershipLeaseProvider, IZoneOutboxRuntimeWriteFaultProvider, IZoneOutboxRuntimeUuidSourceProvider
    {
        public bool Current = true;
        public long Token = 1;
        public int AcquireThreadId;
        public int AcquireCount;
        public int DisposeCount;
        public int DisposeThreadId;
        public IZoneOutboxWriteFaultInjector Faults;
        public IZoneOutboxUuidSource UuidSource;
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { AcquireThreadId = Thread.CurrentThread.ManagedThreadId; AcquireCount++; return new FakeLease(identity, mode, this); }
        public IZoneOutboxWriteFaultInjector GetWriteFaultInjector(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode) { return Faults; }
        public IZoneOutboxUuidSource GetUuidSource(ZoneOutboxIdentity identity, ZonePlacementOpenMode mode) { return UuidSource; }
    }
    private sealed class AuthoritativeProvider : IZoneOutboxOwnershipLeaseProvider
    {
        private readonly List<AuthorityCall> _calls = new List<AuthorityCall>();
        internal AuthoritativeLease LastLease { get; private set; }
        internal int AuthorityCallCount { get { lock (_calls) return _calls.Count; } }
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { LastLease = new AuthoritativeLease(identity, mode, this); return LastLease; }
        internal void Record(TimeSpan minimum) { lock (_calls) _calls.Add(new AuthorityCall(Thread.CurrentThread.ManagedThreadId, minimum)); }
        internal void ClearCalls() { lock (_calls) _calls.Clear(); }
        internal bool AllAuthorityCallsOn(int workerThreadId) { lock (_calls) { for (int i = 0; i < _calls.Count; i++) if (_calls[i].ThreadId != workerThreadId) return false; return _calls.Count != 0; } }
        internal bool AllMinimumsAre(TimeSpan minimum) { lock (_calls) { for (int i = 0; i < _calls.Count; i++) if (_calls[i].Minimum != minimum) return false; return _calls.Count != 0; } }
        internal bool ContainsMinimum(TimeSpan minimum) { lock (_calls) { for (int i = 0; i < _calls.Count; i++) if (_calls[i].Minimum == minimum) return true; return false; } }
    }
    private sealed class AuthoritativeLease : IZoneOutboxAuthoritativeLease
    {
        private readonly AuthoritativeProvider _provider; private bool _current = true; private int _calls, _failAtAttempt; private readonly DateTime _expiresUtc;
        internal AuthoritativeLease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, AuthoritativeProvider provider) { Identity = identity; Mode = mode; _provider = provider; _expiresUtc = DateTime.UtcNow.AddMinutes(30); }
        public ZoneOutboxIdentity Identity { get; private set; } public ZoneOutboxOwnershipMode Mode { get; private set; } public long FencingToken { get { return 1; } } public bool IsCurrent { get { return _current; } }
        internal void FailAtAttempt(int attempt) { _calls = 0; _failAtAttempt = attempt; }
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof) { _calls++; _provider.Record(minimumRemaining); if (_calls == _failAtAttempt) _current = false; proof = _current ? new ZoneOutboxLeaseProof(Identity, Mode, FencingToken, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", _expiresUtc) : null; return _current; }
        public void Dispose() { _current = false; }
    }
    private sealed class AuthorityCall { internal AuthorityCall(int threadId, TimeSpan minimum) { ThreadId = threadId; Minimum = minimum; } internal readonly int ThreadId; internal readonly TimeSpan Minimum; }
    private sealed class LeaseLossAfterFlush : IZoneOutboxWriteFaultInjector
    {
        private readonly FakeProvider _provider;
        internal LeaseLossAfterFlush(FakeProvider provider) { _provider = provider; }
        internal bool Armed;
        public void BeforeWrite() { }
        public void BeforeFlush() { }
        public void AfterFlush() { if (Armed) { Armed = false; _provider.Current = false; } }
    }
    private sealed class CountingUuidSource : IZoneOutboxUuidSource
    {
        internal readonly string Value = "22222222-2222-2222-2222-222222222222";
        internal int Count;
        public string NewCanonicalUuid() { Count++; return Value; }
    }
    private sealed class BlockingWriteFailure : IZoneOutboxWriteFaultInjector
    {
        internal readonly ManualResetEventSlim Started = new ManualResetEventSlim(false);
        internal readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);
        internal bool Armed;
        public void BeforeWrite() { if (!Armed) return; Started.Set(); Release.Wait(); throw new InvalidOperationException("injected write failure"); }
        public void BeforeFlush() { }
        public void AfterFlush() { }
    }
    private sealed class FakeLease : IZoneOutboxOwnershipLease
    {
        private readonly FakeProvider _provider;
        public FakeLease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, FakeProvider provider) { Identity = identity; Mode = mode; _provider = provider; }
        public ZoneOutboxIdentity Identity { get; private set; }
        public ZoneOutboxOwnershipMode Mode { get; private set; }
        public long FencingToken { get { return _provider.Token; } }
        public bool IsCurrent { get { return _provider.Current; } }
        public void Dispose() { _provider.DisposeCount++; _provider.DisposeThreadId = Thread.CurrentThread.ManagedThreadId; }
    }
}
