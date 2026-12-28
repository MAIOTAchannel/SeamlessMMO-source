using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

[TestFixture]
public sealed class ZoneDurableOutboxTests
{
    private string _directory;
    private readonly ZoneOutboxIdentity _identity = new ZoneOutboxIdentity("zone-a", 7, "alice", 9, "11111111-1111-1111-1111-111111111111");
    private readonly ZoneOutboxLimits _limits = new ZoneOutboxLimits(4, 4096, TimeSpan.FromMinutes(5), 65536);

    [SetUp] public void SetUp() { _directory = Path.Combine(Path.GetTempPath(), "SeamlessMMO", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory); }
    [TearDown] public void TearDown() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    [Test]
    public void Codec_DecodesAndReencodesFixedGatewayParityVectors()
    {
        const string enemyHex = "5A5045560100000002010000002431313131313131312D313131312D313131312D313131312D31313131313131313131313100000005616C69636500000000000000050000002432323232323232322D323232322D323232322D323232322D3232323232323232323232320000000000000007000000067A6F6E652D610000000000000004776F6C66";
        const string visitHex = "5A5045560100000002020000002433333333333333332D333333332D333333332D333333332D33333333333333333333333300000005616C69636500000000000000050000002432323232323232322D323232322D323232322D323232322D3232323232323232323232320000000000000008000000067A6F6E652D610000002433333333333333332D333333332D333333332D333333332D33333333333333333333333300000000";
        foreach (string hex in new[] { enemyHex, visitHex })
        {
            byte[] bytes = Hex(hex);
            ZoneProgressEvent decoded = ZoneProgressEventCodec.Decode(bytes);
            Assert.That(ZoneProgressEventCodec.Encode(decoded), Is.EqualTo(bytes));
        }
        ZoneProgressEvent enemy = ZoneProgressEventCodec.Decode(Hex(enemyHex));
        ZoneProgressEvent visit = ZoneProgressEventCodec.Decode(Hex(visitHex));
        Assert.That(enemy.EventKind, Is.EqualTo(ZoneProgressEventKind.EnemyKilled)); Assert.That(enemy.EnemyId, Is.EqualTo("wolf"));
        Assert.That(visit.EventKind, Is.EqualTo(ZoneProgressEventKind.ZoneVisited)); Assert.That(visit.EventId, Is.EqualTo(visit.TransferId));
    }

    [Test]
    public void CommitReopenAndAcknowledge_PreservesExactCanonicalBytes()
    {
        string path = Path.Combine(_directory, "zone.outbox");
        byte[] saved;
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("slime"), Now, out reservation), Is.True);
            ZoneProgressEvent value = box.CommitReserved(reservation, Now.AddSeconds(1));
            ZoneOutboxPendingEvent pending = box.ReadOldestPending();
            saved = pending.TransportBytes;
            Assert.That(value.EventSequence, Is.EqualTo(1));
            Assert.That(ZoneProgressEventCodec.Decode(saved).EnemyId, Is.EqualTo("slime"));
            saved[0] ^= 0x7f;
            Assert.That(box.ReadOldestPending().TransportBytes[0], Is.Not.EqualTo(saved[0]));
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxPendingEvent pending = reopened.ReadOldestPending();
            Assert.That(pending.TransportBytes, Is.EqualTo(ZoneProgressEventCodec.Encode(pending.Event)));
            reopened.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(pending.Event, true, "Ok", pending.Event.EventId));
            reopened.Seal();
            Assert.That(reopened.CloseEligible, Is.True);
        }
    }

    [Test]
    public void ZoneVisited_UsesTransferUuidAsEventUuid()
    {
        string path = Path.Combine(_directory, "visit.outbox");
        const string transfer = "22222222-2222-2222-2222-222222222222";
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.ZoneVisited(transfer), Now, out reservation), Is.True);
            ZoneProgressEvent value = box.CommitReserved(reservation, Now);
            Assert.That(value.EventId, Is.EqualTo(transfer));
            Assert.That(value.TransferId, Is.EqualTo(transfer));
            Assert.That(value.EnemyId, Is.Empty);
        }
    }

    [Test]
    public void ReservationAndOldestAge_FailClosedWithoutAppending()
    {
        string path = Path.Combine(_directory, "limits.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            long initial = new FileInfo(path).Length;
            ZoneOutboxReservation first;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("a"), Now, out first), Is.True);
            Assert.That(new FileInfo(path).Length, Is.EqualTo(initial));
            box.CancelReservation(first);
            Assert.Throws<InvalidOperationException>(() => box.CancelReservation(first));
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("a"), Now, out first), Is.True);
            box.CommitReserved(first, Now);
            ZoneOutboxReservation rejected;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("b"), Now.AddMinutes(5), out rejected), Is.False);
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("b"), Now.AddSeconds(-1), out rejected), Is.False);
        }
    }

    [Test]
    public void IncompleteFinalEnqueue_IsTruncatedButCompleteFrameRemains()
    {
        string completePath = Path.Combine(_directory, "full.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(completePath, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation reservation; Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("rat"), Now, out reservation), Is.True); box.CommitReserved(reservation, Now);
        }
        byte[] full = File.ReadAllBytes(completePath);
        for (int cut = 1; cut < full.Length; cut++)
        {
            string path = Path.Combine(_directory, "cut-" + cut + ".outbox"); File.WriteAllBytes(path, Slice(full, cut));
            bool headerCut = cut < HeaderLength(full);
            if (headerCut) Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease())) { } });
            else using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease())) Assert.That(reopened.PendingCount, Is.LessThanOrEqualTo(1));
        }
    }

    [Test]
    public void IncompleteFinalAckAndSeal_RecoverOnlyThePriorCompleteFrame()
    {
        AssertFinalFrameCuts("ack", true, false);
        AssertFinalFrameCuts("seal", true, true);
    }

    [Test]
    public void TryReserve_DoesNotWaitForWorkerFlush()
    {
        string path = Path.Combine(_directory, "busy.outbox");
        BlockingFlushFault fault = new BlockingFlushFault();
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease(), null, fault))
        {
            ZoneOutboxReservation committed;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("first"), Now, out committed), Is.True);
            fault.Arm();
            Exception workerFailure = null;
            Thread worker = new Thread(() => { try { box.CommitReserved(committed, Now); } catch (Exception e) { workerFailure = e; } });
            worker.Start();
            Assert.That(fault.Waiting.Wait(TimeSpan.FromSeconds(5)), Is.True);
            ZoneOutboxReservation rejected;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("second"), Now, out rejected), Is.False);
            fault.Release.Set();
            Assert.That(worker.Join(5000), Is.True);
            Assert.That(workerFailure, Is.Null);
        }
    }

    [Test]
    public void Seal_RejectsOutstandingReservation_AndLeavesItCommitEligible()
    {
        string path = Path.Combine(_directory, "seal-reservation.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("pending"), Now, out reservation), Is.True);
            long beforeSeal = new FileInfo(path).Length;
            Assert.Throws<InvalidOperationException>(() => box.Seal());
            Assert.That(new FileInfo(path).Length, Is.EqualTo(beforeSeal));
            Assert.That(box.CommitReserved(reservation, Now), Is.Not.Null);
        }
    }

    [Test]
    public void RecoveryLease_CannotCreateOrAdmitNewEvents_AndCommitRechecksOldestAge()
    {
        string path = Path.Combine(_directory, "recovery.outbox");
        ZoneOutboxLimits ageLimits = new ZoneOutboxLimits(4, 4096, TimeSpan.FromMinutes(5), 65536);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, ageLimits, CreateLease()))
        {
            ZoneOutboxReservation first;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("first"), Now, out first), Is.True);
            box.CommitReserved(first, Now);
            ZoneOutboxReservation delayed;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("later"), Now.AddMinutes(4), out delayed), Is.True);
            Assert.Throws<InvalidOperationException>(() => box.CommitReserved(delayed, Now.AddMinutes(5)));
            box.CancelReservation(delayed);
        }
        Assert.Throws<InvalidOperationException>(() => ZoneDurableOutbox.CreateNew(Path.Combine(_directory, "recovery-new.outbox"), _identity, ageLimits, CreateLease(ZoneOutboxOwnershipMode.Recovery)));
        using (ZoneDurableOutbox recovery = ZoneDurableOutbox.OpenExisting(path, _identity, ageLimits, CreateLease(ZoneOutboxOwnershipMode.Recovery)))
        {
            ZoneOutboxReservation rejected;
            Assert.That(recovery.TryReserve(ZoneEventDraft.EnemyKilled("nope"), Now, out rejected), Is.False);
        }
    }

    [Test]
    public void HeaderContractAndMiddleCorruption_AreRejectedWithoutRepair()
    {
        string path = Path.Combine(_directory, "corrupt.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("enemy"), Now, out reservation), Is.True);
            box.CommitReserved(reservation, Now);
            ZoneOutboxReservation later;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("later"), Now, out later), Is.True);
            box.CommitReserved(later, Now);
            box.Seal();
            Assert.Throws<IOException>(() => { using (FileStream ignored = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { } });
        }
        ZoneOutboxIdentity wrongIdentity = new ZoneOutboxIdentity("zone-b", 7, "alice", 9, "11111111-1111-1111-1111-111111111111");
        Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(path, wrongIdentity, _limits, new Lease(wrongIdentity, ZoneOutboxOwnershipMode.Active))) { } });
        ZoneOutboxLimits wrongLimits = new ZoneOutboxLimits(3, 4096, TimeSpan.FromMinutes(5), 65536);
        Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(path, _identity, wrongLimits, CreateLease())) { } });
        byte[] bytes = File.ReadAllBytes(path);
        int firstFrame = HeaderLength(bytes);
        bytes[firstFrame + 20] ^= 0x01;
        string corrupt = Path.Combine(_directory, "middle-corrupt.outbox");
        File.WriteAllBytes(corrupt, bytes);
        Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(corrupt, _identity, _limits, CreateLease())) { } });
        Assert.That(File.ReadAllBytes(corrupt), Is.EqualTo(bytes));
        bytes = File.ReadAllBytes(path);
        bytes[firstFrame + 10] ^= 0x20;
        string lengthCorrupt = Path.Combine(_directory, "middle-length-corrupt.outbox");
        File.WriteAllBytes(lengthCorrupt, bytes);
        Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(lengthCorrupt, _identity, _limits, CreateLease())) { } });
        Assert.That(File.ReadAllBytes(lengthCorrupt), Is.EqualTo(bytes));
    }

    [Test]
    public void PostFlushFailureAndLeaseLoss_FailClosedAndReopenTheDurableBytes()
    {
        string path = Path.Combine(_directory, "postflush.outbox");
        ThrowAfterFlushFault fault = new ThrowAfterFlushFault();
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease(), null, fault))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("durable"), Now, out reservation), Is.True);
            fault.Arm();
            Assert.Throws<IOException>(() => box.CommitReserved(reservation, Now));
            ZoneOutboxReservation rejected;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("closed"), Now, out rejected), Is.False);
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
            Assert.That(reopened.ReadOldestPending().Event.EnemyId, Is.EqualTo("durable"));

        string lossPath = Path.Combine(_directory, "lease-loss.outbox");
        Lease lease = CreateLease();
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(lossPath, _identity, _limits, lease))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("lost"), Now, out reservation), Is.True);
            long before = new FileInfo(lossPath).Length;
            lease.IsCurrent = false;
            Assert.Throws<InvalidOperationException>(() => box.CommitReserved(reservation, Now));
            Assert.That(new FileInfo(lossPath).Length, Is.EqualTo(before));
        }
    }

    [Test]
    public void SealThenTerminalAck_ReopensAsCloseEligible()
    {
        string path = Path.Combine(_directory, "sealed-drain.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("sealed"), Now, out reservation), Is.True);
            box.CommitReserved(reservation, Now);
            box.Seal();
            ZoneOutboxPendingEvent pending = box.ReadOldestPending();
            box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(pending.Event, true, "Ok", pending.Event.EventId));
            Assert.That(box.CloseEligible, Is.True);
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            Assert.That(reopened.IsSealed, Is.True);
            Assert.That(reopened.PendingCount, Is.EqualTo(0));
            Assert.That(reopened.CloseEligible, Is.True);
        }
    }

    [Test]
    public void IssuedEventIdAndNonterminalAck_AreRejectedWithoutAppending()
    {
        string path = Path.Combine(_directory, "duplicate-id.outbox");
        FixedUuidSource ids = new FixedUuidSource("33333333-3333-3333-3333-333333333333");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease(), ids))
        {
            ZoneOutboxReservation first;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("one"), Now, out first), Is.True);
            ZoneProgressEvent eventOne = box.CommitReserved(first, Now);
            box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(eventOne, true, "Ok", eventOne.EventId));
            ZoneOutboxReservation second;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("two"), Now, out second), Is.True);
            long before = new FileInfo(path).Length;
            Assert.Throws<InvalidOperationException>(() => box.CommitReserved(second, Now));
            Assert.That(new FileInfo(path).Length, Is.EqualTo(before));
            Assert.Throws<ArgumentException>(() => ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(eventOne, false, "Ok", eventOne.EventId));
            Assert.Throws<ArgumentException>(() => ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(eventOne, true, "Unavailable", eventOne.EventId));
            Assert.Throws<ArgumentException>(() => ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(eventOne, true, "NoChange", eventOne.EventId));
        }
    }

    [Test]
    public void CountPayloadAgeClockAndCreateNonoverwrite_RejectWithoutChangingJournal()
    {
        string path = Path.Combine(_directory, "bounds.outbox");
        ZoneOutboxLimits bounds = new ZoneOutboxLimits(1, 512, TimeSpan.FromTicks(10), 8192);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, bounds, CreateLease()))
        {
            ZoneOutboxReservation first;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("a"), Now, out first), Is.True);
            ZoneOutboxReservation rejected;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("b"), Now, out rejected), Is.False);
            box.CommitReserved(first, Now);
            long before = new FileInfo(path).Length;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("b"), Now.AddTicks(10), out rejected), Is.False);
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("b"), Now.AddTicks(-1), out rejected), Is.False);
            Assert.That(new FileInfo(path).Length, Is.EqualTo(before));
            Assert.Throws<IOException>(() => ZoneDurableOutbox.CreateNew(path, _identity, bounds, CreateLease()));
        }
    }

    [TestCase(WritePhase.BeforeWrite)]
    [TestCase(WritePhase.BeforeFlush)]
    [TestCase(WritePhase.AfterFlush)]
    public void HeaderWriteFailure_NeverCreatesAReplacementJournal(WritePhase phase)
    {
        string path = Path.Combine(_directory, "header-" + phase + ".outbox");
        PhaseFault fault = new PhaseFault(phase);
        Assert.Throws<IOException>(() => ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease(), null, fault));
        Assert.That(File.Exists(path), Is.True);
        Assert.Throws<IOException>(() => ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()));
        if (phase == WritePhase.BeforeWrite)
            Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease())) { } });
        else
            using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease())) Assert.That(reopened.PendingCount, Is.EqualTo(0));
    }

    [TestCase(WritePhase.BeforeWrite, 0)]
    [TestCase(WritePhase.BeforeFlush, 1)]
    [TestCase(WritePhase.AfterFlush, 1)]
    public void EnqueueWriteFailure_FaultsReaderAndReopenConvergesToExactPending(WritePhase phase, int expectedPending)
    {
        string path = Path.Combine(_directory, "enqueue-" + phase + ".outbox");
        PhaseFault fault = new PhaseFault(phase, false);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease(), null, fault))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("failure"), Now, out reservation), Is.True);
            fault.Arm();
            Assert.Throws<IOException>(() => box.CommitReserved(reservation, Now));
            Assert.Throws<InvalidOperationException>(() => box.ReadOldestPending());
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            Assert.That(reopened.PendingCount, Is.EqualTo(expectedPending));
            DrainAndSeal(reopened);
            Assert.That(reopened.CloseEligible, Is.True);
        }
    }

    [TestCase(WritePhase.BeforeWrite, 1)]
    [TestCase(WritePhase.BeforeFlush, 0)]
    [TestCase(WritePhase.AfterFlush, 0)]
    public void AcknowledgeWriteFailure_FaultsReaderAndReopenConvergesToExactAck(WritePhase phase, int expectedPending)
    {
        string path = Path.Combine(_directory, "ack-" + phase + ".outbox");
        PhaseFault fault = new PhaseFault(phase, false);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease(), null, fault))
        {
            ZoneProgressEvent value = CommitEnemy(box, "ack");
            fault.Arm();
            Assert.Throws<IOException>(() => box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId)));
            Assert.Throws<InvalidOperationException>(() => box.ReadOldestPending());
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            Assert.That(reopened.PendingCount, Is.EqualTo(expectedPending));
            DrainAndSeal(reopened);
            Assert.That(reopened.CloseEligible, Is.True);
        }
    }

    [TestCase(WritePhase.BeforeWrite, false)]
    [TestCase(WritePhase.BeforeFlush, true)]
    [TestCase(WritePhase.AfterFlush, true)]
    public void SealWriteFailure_FaultsReaderAndReopenConvergesToExactSeal(WritePhase phase, bool expectedSealed)
    {
        string path = Path.Combine(_directory, "seal-" + phase + ".outbox");
        PhaseFault fault = new PhaseFault(phase, false);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease(), null, fault))
        {
            CommitEnemy(box, "seal");
            fault.Arm();
            Assert.Throws<IOException>(() => box.Seal());
            Assert.Throws<InvalidOperationException>(() => box.ReadOldestPending());
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            Assert.That(reopened.IsSealed, Is.EqualTo(expectedSealed));
            DrainAndSeal(reopened);
            Assert.That(reopened.CloseEligible, Is.True);
        }
    }

    [Test]
    public void ExactCountPayloadAndPhysicalReservation_AllowDrainButRejectOneMore()
    {
        string reference = Path.Combine(_directory, "physical-reference.outbox");
        int headerSize;
        int enqueueSize;
        int overhead;
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(reference, _identity, _limits, CreateLease()))
        {
            ZoneProgressEvent value = CommitEnemy(box, "p");
            Assert.That(value, Is.Not.Null);
        }
        List<JournalFrame> frames = ParseFrames(File.ReadAllBytes(reference));
        headerSize = frames[0].TotalLength;
        enqueueSize = frames[1].TotalLength;
        overhead = frames[0].TotalLength - frames[0].Payload.Length;
        long exactJournal = headerSize + enqueueSize + overhead + 4 + 36 + 8 + 4 + 128 + overhead + 8;
        ZoneOutboxLimits exact = new ZoneOutboxLimits(1, 512, TimeSpan.FromMinutes(5), exactJournal);
        string path = Path.Combine(_directory, "physical-exact.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, exact, CreateLease()))
        {
            ZoneOutboxReservation first;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("p"), Now, out first), Is.True);
            ZoneOutboxReservation second;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("q"), Now, out second), Is.False);
            ZoneProgressEvent value = box.CommitReserved(first, Now);
            Assert.That(box.PendingPayloadBytes, Is.EqualTo(ZoneProgressEventCodec.Encode(value).Length));
            box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId));
            box.Seal();
            Assert.That(box.CloseEligible, Is.True);
        }
        ZoneOutboxLimits oneShort = new ZoneOutboxLimits(1, 512, TimeSpan.FromMinutes(5), exactJournal - 1);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(Path.Combine(_directory, "physical-short.outbox"), _identity, oneShort, CreateLease()))
        {
            ZoneOutboxReservation rejected;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("p"), Now, out rejected), Is.False);
        }
    }

    [Test]
    public void TransferDuplicateAndInvalidTerminalResponses_DoNotAppend()
    {
        const string transfer = "44444444-4444-4444-4444-444444444444";
        string path = Path.Combine(_directory, "transfer-duplicate.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation first;
            Assert.That(box.TryReserve(ZoneEventDraft.ZoneVisited(transfer), Now, out first), Is.True);
            ZoneProgressEvent value = box.CommitReserved(first, Now);
            long before = new FileInfo(path).Length;
            Assert.Throws<ArgumentException>(() => ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", "55555555-5555-5555-5555-555555555555"));
            Assert.Throws<ArgumentException>(() => ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, false, "Ok", value.EventId));
            Assert.Throws<ArgumentException>(() => ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Unavailable", value.EventId));
            box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "NoChange", value.EventId));
            ZoneOutboxReservation duplicate;
            Assert.That(box.TryReserve(ZoneEventDraft.ZoneVisited(transfer), Now, out duplicate), Is.True);
            Assert.Throws<InvalidOperationException>(() => box.CommitReserved(duplicate, Now));
            Assert.That(new FileInfo(path).Length, Is.GreaterThan(before)); // Only the validated ACK was added.
        }
    }

    [Test]
    public void MultipleEventsRestart_ResendsInOriginalOldestFirstOrder()
    {
        string path = Path.Combine(_directory, "ordered-restart.outbox");
        string firstId;
        string secondId;
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            firstId = CommitEnemy(box, "first").EventId;
            secondId = CommitEnemy(box, "second").EventId;
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxPendingEvent oldest = reopened.ReadOldestPending();
            Assert.That(oldest.Event.EventId, Is.EqualTo(firstId));
            reopened.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(oldest.Event, true, "Ok", oldest.Event.EventId));
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            ZoneOutboxPendingEvent oldest = reopened.ReadOldestPending();
            Assert.That(oldest.Event.EventId, Is.EqualTo(secondId));
            DrainAndSeal(reopened);
            Assert.That(reopened.CloseEligible, Is.True);
        }
    }

    [Test]
    public void RehashedHeaderBoundsAndFrameShapes_AreRejectedWithoutRepair()
    {
        string complete = Path.Combine(_directory, "fixture-source.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(complete, _identity, _limits, CreateLease())) { CommitEnemy(box, "one"); CommitEnemy(box, "two"); box.Seal(); }
        AssertFixtureRejected(complete, "header-count", frames => WriteInt32(frames[0].Payload, HeaderMaxPendingOffset(frames[0].Payload), 0));
        AssertFixtureRejected(complete, "header-bytes", frames => WriteInt64(frames[0].Payload, HeaderMaxPayloadOffset(frames[0].Payload), -1));
        AssertFixtureRejected(complete, "header-ticks", frames => WriteInt64(frames[0].Payload, HeaderMaxAgeTicksOffset(frames[0].Payload), 0));
        AssertFixtureRejected(complete, "header-journal", frames => WriteInt64(frames[0].Payload, HeaderMaxJournalOffset(frames[0].Payload), 1));
        AssertFixtureRejected(complete, "header-short", frames => frames[0].Payload = Slice(frames[0].Payload, 4));
        AssertFixtureRejected(complete, "kind", frames => frames[1].Kind = 99);
        AssertFixtureRejected(complete, "version", frames => frames[1].Version = 2);
        AssertFixtureRejected(complete, "sequence", frames => frames[2].Sequence = frames[1].Sequence);
        AssertFixtureRejected(complete, "frame-longmax", frames => frames[2].Sequence = long.MaxValue);
        AssertFixtureRejected(complete, "event-longmax", frames => { WriteInt64(frames[1].Payload, ProgressEventSequenceOffset(frames[1].Payload), long.MaxValue); RehashEnqueueEventPayload(frames[1].Payload); });
        AssertFixtureRejected(complete, "after-seal", frames => frames.Add(frames[1].Clone()));
        AssertFixtureRejected(complete, "utf8", frames => frames[1].Payload[ProgressUserUtf8Offset(frames[1].Payload)] = 0xff);
    }

    [Test]
    public void LostLeaseBeforeTailRepairOrRecoveryReturn_LeavesFileUnchanged()
    {
        string complete = Path.Combine(_directory, "lease-fixture.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(complete, _identity, _limits, CreateLease())) CommitEnemy(box, "tail");
        byte[] full = File.ReadAllBytes(complete);
        string partial = Path.Combine(_directory, "lease-partial.outbox");
        File.WriteAllBytes(partial, Slice(full, full.Length - 1));
        byte[] beforePartial = File.ReadAllBytes(partial);
        Assert.Throws<InvalidOperationException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(partial, _identity, _limits, new ExpiringLease(_identity, 2))) { } });
        Assert.That(File.ReadAllBytes(partial), Is.EqualTo(beforePartial));
        byte[] beforeFull = File.ReadAllBytes(complete);
        Assert.Throws<InvalidOperationException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(complete, _identity, _limits, new ExpiringLease(_identity, 2))) { } });
        Assert.That(File.ReadAllBytes(complete), Is.EqualTo(beforeFull));
    }

    [Test]
    public void LeaseSnapshot_RejectsIdentityModeAndTokenChangesWithoutWriting()
    {
        string path = Path.Combine(_directory, "mutable-lease.outbox");
        MutableLease lease = new MutableLease(_identity, ZoneOutboxOwnershipMode.Active, 7);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, lease))
        {
            long before = new FileInfo(path).Length;
            ZoneOutboxReservation rejected;
            lease.IdentityValue = new ZoneOutboxIdentity("zone-b", 7, "alice", 9, _identity.PlacementId);
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("identity"), Now, out rejected), Is.False);
            lease.IdentityValue = _identity;
            lease.ModeValue = ZoneOutboxOwnershipMode.Recovery;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("mode"), Now, out rejected), Is.False);
            lease.ModeValue = ZoneOutboxOwnershipMode.Active;
            lease.TokenValue = 8;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("token"), Now, out rejected), Is.False);
            Assert.That(new FileInfo(path).Length, Is.EqualTo(before));
        }

        using (ZoneDurableOutbox created = ZoneDurableOutbox.CreateNew(Path.Combine(_directory, "recovery-mode.outbox"), _identity, _limits, CreateLease())) { }
        MutableLease recoveryLease = new MutableLease(_identity, ZoneOutboxOwnershipMode.Recovery, 3);
        using (ZoneDurableOutbox recovery = ZoneDurableOutbox.OpenExisting(Path.Combine(_directory, "recovery-mode.outbox"), _identity, _limits, recoveryLease))
        {
            recoveryLease.ModeValue = ZoneOutboxOwnershipMode.Active;
            ZoneOutboxReservation rejected;
            Assert.That(recovery.TryReserve(ZoneEventDraft.EnemyKilled("recovery"), Now, out rejected), Is.False);
        }
    }

    [Test]
    public void IdentityChangeDuringRecovery_BlocksRepairAndReturnWithoutChangingFile()
    {
        string complete = Path.Combine(_directory, "identity-change.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(complete, _identity, _limits, CreateLease())) CommitEnemy(box, "tail");
        byte[] full = File.ReadAllBytes(complete);
        string partial = Path.Combine(_directory, "identity-change.partial.outbox");
        File.WriteAllBytes(partial, Slice(full, full.Length - 1));
        byte[] partialBefore = File.ReadAllBytes(partial);
        ZoneOutboxIdentity foreign = new ZoneOutboxIdentity("zone-b", 7, "alice", 9, _identity.PlacementId);
        Assert.Throws<InvalidOperationException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(partial, _identity, _limits, new ChangingIdentityLease(_identity, foreign, 2))) { } });
        Assert.That(File.ReadAllBytes(partial), Is.EqualTo(partialBefore));
        byte[] fullBefore = File.ReadAllBytes(complete);
        Assert.Throws<InvalidOperationException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(complete, _identity, _limits, new ChangingIdentityLease(_identity, foreign, 2))) { } });
        Assert.That(File.ReadAllBytes(complete), Is.EqualTo(fullBefore));
    }

    [Test]
    public void TerminalAckFactory_IsOnlyConstructionPathAndSinkRevalidatesKind()
    {
        ConstructorInfo[] constructors = typeof(ZoneOutboxTerminalAck).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.That(constructors, Has.Length.EqualTo(1));
        Assert.That(constructors[0].IsPrivate, Is.True);
        string path = Path.Combine(_directory, "strict-ack.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneProgressEvent value = CommitEnemy(box, "strict");
            Assert.Throws<ArgumentException>(() => ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Unavailable", value.EventId));
            box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId));
            Assert.That(box.PendingCount, Is.EqualTo(0));
        }
    }

    [Test]
    public void RecoveryRejectsCrossKindAcknowledgementWithoutRepair()
    {
        string path = Path.Combine(_directory, "cross-kind-ack.outbox");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneProgressEvent value = CommitEnemy(box, "ack");
            box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(value, true, "Ok", value.EventId));
        }
        List<JournalFrame> frames = ParseFrames(File.ReadAllBytes(path));
        frames[2].Payload = AckPayloadWithOutcome(frames[2].Payload, "NoChange");
        byte[] fixture = ReassembleFrames(frames);
        File.WriteAllBytes(path, fixture);
        Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease())) { } });
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(fixture));
    }

    [Test]
    public void InvalidSurrogateIsRejectedBeforeAppend_AndValidMultibyteBytesReopenExactly()
    {
        Assert.Throws<ArgumentException>(() => new ZoneOutboxIdentity("zone-\ud800", 7, "alice", 9, _identity.PlacementId));
        Assert.Throws<ArgumentException>(() => ZoneEventDraft.EnemyKilled("enemy-\ud800"));
        string path = Path.Combine(_directory, "multibyte.outbox");
        byte[] bytes;
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease()))
        {
            ZoneProgressEvent value = CommitEnemy(box, "敵");
            bytes = box.ReadOldestPending().TransportBytes;
            Assert.That(bytes, Is.EqualTo(ZoneProgressEventCodec.Encode(value)));
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
        {
            Assert.That(reopened.ReadOldestPending().TransportBytes, Is.EqualTo(bytes));
            Assert.That(reopened.ReadOldestPending().Event.EnemyId, Is.EqualTo("敵"));
        }
    }

    private static readonly DateTime Now = new DateTime(638000000000000000L, DateTimeKind.Utc);
    private Lease CreateLease(ZoneOutboxOwnershipMode mode = ZoneOutboxOwnershipMode.Active) { return new Lease(_identity, mode); }
    private static byte[] Slice(byte[] source, int length) { byte[] result = new byte[length]; Buffer.BlockCopy(source, 0, result, 0, length); return result; }
    private static byte[] Slice(byte[] source, int offset, int length) { byte[] result = new byte[length]; Buffer.BlockCopy(source, offset, result, 0, length); return result; }
    private static int HeaderLength(byte[] bytes) { return ParseFrames(bytes)[0].TotalLength; }

    private void AssertFinalFrameCuts(string name, bool acknowledgement, bool seal)
    {
        string completePath = Path.Combine(_directory, name + ".full");
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(completePath, _identity, _limits, CreateLease()))
        {
            ZoneOutboxReservation reservation;
            Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("tail"), Now, out reservation), Is.True);
            box.CommitReserved(reservation, Now);
            if (acknowledgement)
            {
                ZoneOutboxPendingEvent pending = box.ReadOldestPending();
                box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(pending.Event, true, "Ok", pending.Event.EventId));
            }
            if (seal) box.Seal();
        }
        byte[] complete = File.ReadAllBytes(completePath);
        int finalFrameStart = FindFinalFrameStart(complete);
        for (int cut = finalFrameStart; cut < complete.Length; cut++)
        {
            string path = Path.Combine(_directory, name + ".cut." + cut);
            File.WriteAllBytes(path, Slice(complete, cut));
            using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease()))
            {
                Assert.That(reopened.PendingCount, Is.EqualTo(seal ? 0 : 1));
                Assert.That(reopened.IsSealed, Is.False);
            }
        }
        using (ZoneDurableOutbox completeReopen = ZoneDurableOutbox.OpenExisting(completePath, _identity, _limits, CreateLease()))
        {
            Assert.That(completeReopen.PendingCount, Is.EqualTo(acknowledgement ? 0 : 1));
            Assert.That(completeReopen.IsSealed, Is.EqualTo(seal));
        }
    }

    private static int FindFinalFrameStart(byte[] bytes)
    {
        List<JournalFrame> frames = ParseFrames(bytes);
        int offset = 0;
        for (int i = 0; i < frames.Count - 1; i++) offset += frames[i].TotalLength;
        return offset;
    }

    private static ZoneProgressEvent CommitEnemy(ZoneDurableOutbox box, string enemy)
    {
        ZoneOutboxReservation reservation;
        Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled(enemy), Now, out reservation), Is.True);
        return box.CommitReserved(reservation, Now);
    }

    private static void DrainAndSeal(ZoneDurableOutbox box)
    {
        ZoneOutboxPendingEvent pending;
        while ((pending = box.ReadOldestPending()) != null)
            box.AcknowledgeTerminal(ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(pending.Event, true, pending.Event.EventKind == ZoneProgressEventKind.ZoneVisited ? "NoChange" : "Ok", pending.Event.EventId));
        if (!box.IsSealed) box.Seal();
    }

    private void AssertFixtureRejected(string sourcePath, string name, Action<List<JournalFrame>> mutate)
    {
        List<JournalFrame> frames = ParseFrames(File.ReadAllBytes(sourcePath));
        mutate(frames);
        byte[] fixture = ReassembleFrames(frames);
        string path = Path.Combine(_directory, name + ".outbox");
        File.WriteAllBytes(path, fixture);
        Assert.Throws<InvalidDataException>(() => { using (ZoneDurableOutbox ignored = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease())) { } });
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(fixture));
    }

    private static List<JournalFrame> ParseFrames(byte[] bytes)
    {
        const int hashBytes = 32;
        const int coreBytes = 1 + 1 + 8 + 4 + hashBytes;
        const int prefixBytes = coreBytes + hashBytes;
        List<JournalFrame> frames = new List<JournalFrame>();
        int offset = 0;
        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < prefixBytes + hashBytes) throw new InvalidDataException("Fixture is not frame-aligned.");
            int payloadLength = ReadInt32(bytes, offset + 1 + 1 + 8);
            int totalLength = prefixBytes + payloadLength + hashBytes;
            if (payloadLength < 0 || totalLength > bytes.Length - offset) throw new InvalidDataException("Fixture has an invalid frame length.");
            byte[] payload = Slice(bytes, offset + prefixBytes, payloadLength);
            frames.Add(new JournalFrame(bytes[offset], bytes[offset + 1], ReadInt64(bytes, offset + 2), payload, totalLength));
            offset += totalLength;
        }
        return frames;
    }

    private static byte[] ReassembleFrames(List<JournalFrame> frames)
    {
        const int hashBytes = 32;
        const int coreBytes = 1 + 1 + 8 + 4 + hashBytes;
        const int prefixBytes = coreBytes + hashBytes;
        List<byte> result = new List<byte>();
        byte[] previousHash = new byte[hashBytes];
        for (int i = 0; i < frames.Count; i++)
        {
            JournalFrame frame = frames[i];
            byte[] prefix = new byte[prefixBytes + frame.Payload.Length];
            prefix[0] = frame.Kind;
            prefix[1] = frame.Version;
            WriteInt64(prefix, 2, frame.Sequence);
            WriteInt32(prefix, 1 + 1 + 8, frame.Payload.Length);
            Buffer.BlockCopy(previousHash, 0, prefix, 1 + 1 + 8 + 4, hashBytes);
            Buffer.BlockCopy(Sha256(Slice(prefix, 0, coreBytes)), 0, prefix, coreBytes, hashBytes);
            Buffer.BlockCopy(frame.Payload, 0, prefix, prefixBytes, frame.Payload.Length);
            byte[] hash = Sha256(prefix);
            result.AddRange(prefix);
            result.AddRange(hash);
            previousHash = hash;
        }
        return result.ToArray();
    }

    private static int HeaderMaxPendingOffset(byte[] payload) { int count, payloadBytes, ageTicks, journalBytes; HeaderOffsets(payload, out count, out payloadBytes, out ageTicks, out journalBytes); return count; }
    private static int HeaderMaxPayloadOffset(byte[] payload) { int count, payloadBytes, ageTicks, journalBytes; HeaderOffsets(payload, out count, out payloadBytes, out ageTicks, out journalBytes); return payloadBytes; }
    private static int HeaderMaxAgeTicksOffset(byte[] payload) { int count, payloadBytes, ageTicks, journalBytes; HeaderOffsets(payload, out count, out payloadBytes, out ageTicks, out journalBytes); return ageTicks; }
    private static int HeaderMaxJournalOffset(byte[] payload) { int count, payloadBytes, ageTicks, journalBytes; HeaderOffsets(payload, out count, out payloadBytes, out ageTicks, out journalBytes); return journalBytes; }

    private static void HeaderOffsets(byte[] payload, out int count, out int payloadBytes, out int ageTicks, out int journalBytes)
    {
        int offset = 4;
        offset = SkipString(payload, offset); // zone id
        offset += 8; // runtime generation
        offset = SkipString(payload, offset); // user id
        offset += 8; // session epoch
        offset = SkipString(payload, offset); // placement id
        count = offset;
        payloadBytes = count + 4;
        ageTicks = payloadBytes + 8;
        journalBytes = ageTicks + 8;
    }

    private static int SkipString(byte[] bytes, int offset)
    {
        int length = ReadInt32(bytes, offset);
        if (length < 0 || offset + 4 + length > bytes.Length) throw new InvalidDataException("Fixture string is invalid.");
        return offset + 4 + length;
    }

    private static int ProgressUserUtf8Offset(byte[] enqueuePayload)
    {
        const int enqueueTicksBytes = 8;
        const int encodedLengthBytes = 4;
        const int eventFixedPrefixBytes = 4 + 1 + 4 + 1;
        int encodedEventOffset = enqueueTicksBytes + encodedLengthBytes;
        int eventIdLengthOffset = encodedEventOffset + eventFixedPrefixBytes;
        int userLengthOffset = SkipString(enqueuePayload, eventIdLengthOffset);
        int userLength = ReadInt32(enqueuePayload, userLengthOffset);
        if (userLength < 1 || userLengthOffset + 4 >= enqueuePayload.Length) throw new InvalidDataException("Fixture has no user UTF-8 byte.");
        return userLengthOffset + 4;
    }

    private static int ProgressEventSequenceOffset(byte[] enqueuePayload)
    {
        const int enqueueTicksBytes = 8;
        const int encodedLengthBytes = 4;
        const int eventFixedPrefixBytes = 4 + 1 + 4 + 1;
        int encodedEventOffset = enqueueTicksBytes + encodedLengthBytes;
        int eventIdLengthOffset = encodedEventOffset + eventFixedPrefixBytes;
        int userLengthOffset = SkipString(enqueuePayload, eventIdLengthOffset);
        int sessionEpochOffset = SkipString(enqueuePayload, userLengthOffset);
        int placementLengthOffset = sessionEpochOffset + 8;
        return SkipString(enqueuePayload, placementLengthOffset);
    }

    private static void RehashEnqueueEventPayload(byte[] enqueuePayload)
    {
        const int enqueueTicksBytes = 8;
        const int encodedLengthBytes = 4;
        int encodedEventOffset = enqueueTicksBytes + encodedLengthBytes;
        int encodedLength = ReadInt32(enqueuePayload, enqueueTicksBytes);
        int eventHashOffset = encodedEventOffset + encodedLength;
        if (encodedLength < 1 || eventHashOffset + 32 != enqueuePayload.Length) throw new InvalidDataException("Fixture enqueue event is invalid.");
        Buffer.BlockCopy(Sha256(Slice(enqueuePayload, encodedEventOffset, encodedLength)), 0, enqueuePayload, eventHashOffset, 32);
    }

    private static byte[] AckPayloadWithOutcome(byte[] original, string outcome)
    {
        int eventIdLength = ReadInt32(original, 0);
        int sequenceOffset = 4 + eventIdLength;
        int outcomeOffset = sequenceOffset + 8;
        byte[] outcomeBytes = System.Text.Encoding.UTF8.GetBytes(outcome);
        byte[] result = new byte[outcomeOffset + 4 + outcomeBytes.Length];
        Buffer.BlockCopy(original, 0, result, 0, outcomeOffset);
        WriteInt32(result, outcomeOffset, outcomeBytes.Length);
        Buffer.BlockCopy(outcomeBytes, 0, result, outcomeOffset + 4, outcomeBytes.Length);
        return result;
    }

    [Test]
    public void AuthoritativeTransportRead_CapturesFullImmutableProofAndRequiresPreAndPostChecks()
    {
        string path = Path.Combine(_directory, "authoritative-proof.outbox"); AuthoritativeLease lease = new AuthoritativeLease(_identity);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, lease))
        {
            ZoneOutboxReservation reservation; Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("proof"), Now, out reservation), Is.True); box.CommitReserved(reservation, Now);
            lease.ClearAttempts(); ZoneOutboxPendingEvent pending = box.TryReadOldestPendingForTransport(out ZoneOutboxLeaseProof proof);
            Assert.That(lease.Calls, Is.EqualTo(2)); Assert.That(proof, Is.Not.Null); Assert.That(proof.Identity, Is.Not.SameAs(_identity)); Assert.That(proof.HolderId, Is.EqualTo("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")); Assert.That(proof.RequestId, Is.EqualTo("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")); AssertAuthorityMinimums(lease, 11);
            byte[] copy = pending.TransportBytes; copy[0] ^= 1; Assert.That(box.ReadOldestPending().TransportBytes, Is.Not.EqualTo(copy));
        }
    }

    [Test]
    public void AuthoritativePostFlushCommitFenceIsPersistedButFenced()
    {
        string path = Path.Combine(_directory, "authoritative-fence.outbox"); AuthoritativeLease lease = new AuthoritativeLease(_identity); AuthorityFenceAfterFlush fault = new AuthorityFenceAfterFlush(lease); using (ZoneDurableOutbox box = ZoneDurableOutbox.CreateNew(path, _identity, _limits, lease, null, fault))
        {
            fault.Armed = true; ZoneOutboxReservation reservation; Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("fenced"), Now, out reservation), Is.True); ZoneOutboxPersistedButFencedException error = Assert.Throws<ZoneOutboxPersistedButFencedException>(() => box.CommitReserved(reservation, Now)); Assert.That(error.TransportBytes, Is.EqualTo(ZoneProgressEventCodec.Encode(error.Event)));
        }
    }

    [Test]
    public void OptionalAuthoritativePreCommitLossLeavesJournalAndAcknowledgementsUnchanged()
    {
        string path = Path.Combine(_directory, "authoritative-pre-commit-fence.outbox");
        using (ZoneDurableOutbox created = ZoneDurableOutbox.CreateNew(path, _identity, _limits, CreateLease())) { }
        byte[] before = File.ReadAllBytes(path); AuthoritativeLease lease = new AuthoritativeLease(_identity);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, lease))
        {
            lease.FailAtAttempt(1); ZoneOutboxReservation reservation; Assert.That(box.TryReserve(ZoneEventDraft.EnemyKilled("pre-fenced"), Now, out reservation), Is.True);
            Assert.Throws<InvalidOperationException>(() => box.CommitReserved(reservation, Now)); Assert.That(box.PendingCount, Is.EqualTo(0)); AssertAuthorityMinimums(lease, 5);
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(path, _identity, _limits, CreateLease())) Assert.That(reopened.PendingCount, Is.EqualTo(0));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
    }

    [Test]
    public void AuthoritativeCreateOpenAndTailRepair_RejectPreAndPostLossAtTheirPersistenceBoundaries()
    {
        string createPre = Path.Combine(_directory, "authority-create-pre.outbox"); AuthoritativeLease createPreLease = new AuthoritativeLease(_identity); createPreLease.FailAtAttempt(1);
        Assert.Throws<InvalidOperationException>(() => ZoneDurableOutbox.CreateNew(createPre, _identity, _limits, createPreLease));
        Assert.That(File.Exists(createPre), Is.False); AssertAuthorityMinimums(createPreLease, 5);

        string createPost = Path.Combine(_directory, "authority-create-post.outbox"); AuthoritativeLease createPostLease = new AuthoritativeLease(_identity); createPostLease.FailAtAttempt(3);
        Assert.Throws<InvalidOperationException>(() => ZoneDurableOutbox.CreateNew(createPost, _identity, _limits, createPostLease));
        Assert.That(File.Exists(createPost), Is.True); AssertAuthorityMinimums(createPostLease, 5);

        string complete = Path.Combine(_directory, "authority-open-source.outbox"); using (ZoneDurableOutbox source = ZoneDurableOutbox.CreateNew(complete, _identity, _limits, CreateLease())) CommitEnemy(source, "tail");
        byte[] completeBytes = File.ReadAllBytes(complete);
        AuthoritativeLease openPreLease = new AuthoritativeLease(_identity); openPreLease.FailAtAttempt(1);
        Assert.Throws<InvalidOperationException>(() => ZoneDurableOutbox.OpenExisting(complete, _identity, _limits, openPreLease));
        Assert.That(File.ReadAllBytes(complete), Is.EqualTo(completeBytes)); AssertAuthorityMinimums(openPreLease, 5);
        AuthoritativeLease openPostLease = new AuthoritativeLease(_identity); openPostLease.FailAtAttempt(4);
        Assert.Throws<InvalidOperationException>(() => ZoneDurableOutbox.OpenExisting(complete, _identity, _limits, openPostLease));
        Assert.That(File.ReadAllBytes(complete), Is.EqualTo(completeBytes)); AssertAuthorityMinimums(openPostLease, 5);

        string repairPre = Path.Combine(_directory, "authority-repair-pre.outbox"); File.WriteAllBytes(repairPre, Slice(completeBytes, completeBytes.Length - 1)); byte[] repairPreBytes = File.ReadAllBytes(repairPre);
        AuthoritativeLease repairPreLease = new AuthoritativeLease(_identity); repairPreLease.FailAtAttempt(3);
        Assert.Throws<InvalidOperationException>(() => ZoneDurableOutbox.OpenExisting(repairPre, _identity, _limits, repairPreLease));
        Assert.That(File.ReadAllBytes(repairPre), Is.EqualTo(repairPreBytes)); AssertAuthorityMinimums(repairPreLease, 5);
        string repairPost = Path.Combine(_directory, "authority-repair-post.outbox"); File.WriteAllBytes(repairPost, Slice(completeBytes, completeBytes.Length - 1));
        AuthoritativeLease repairPostLease = new AuthoritativeLease(_identity); repairPostLease.FailAtAttempt(4);
        Assert.Throws<InvalidOperationException>(() => ZoneDurableOutbox.OpenExisting(repairPost, _identity, _limits, repairPostLease));
        Assert.That(File.ReadAllBytes(repairPost), Is.EqualTo(Slice(completeBytes, HeaderLength(completeBytes)))); AssertAuthorityMinimums(repairPostLease, 5);
    }

    [Test]
    public void AuthoritativeAckAndSeal_RejectPreLossAndLeavePostLossFramesDurable()
    {
        string ackPre = Path.Combine(_directory, "authority-ack-pre.outbox"); ZoneProgressEvent ackPreValue;
        using (ZoneDurableOutbox source = ZoneDurableOutbox.CreateNew(ackPre, _identity, _limits, CreateLease())) ackPreValue = CommitEnemy(source, "ack-pre");
        byte[] ackPreBefore = File.ReadAllBytes(ackPre); AuthoritativeLease ackPreLease = new AuthoritativeLease(_identity);
        using (ZoneDurableOutbox box = ZoneDurableOutbox.OpenExisting(ackPre, _identity, _limits, ackPreLease))
        {
            ZoneOutboxTerminalAck ack = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(ackPreValue, true, "Ok", ackPreValue.EventId);
            ackPreLease.FailAtAttempt(1); Assert.Throws<InvalidOperationException>(() => box.AcknowledgeTerminal(ack));
            Assert.That(box.PendingCount, Is.EqualTo(1)); AssertAuthorityMinimums(ackPreLease, 5);
        }
        Assert.That(File.ReadAllBytes(ackPre), Is.EqualTo(ackPreBefore));

        string ackPost = Path.Combine(_directory, "authority-ack-post.outbox"); ZoneProgressEvent ackPostValue;
        using (ZoneDurableOutbox source = ZoneDurableOutbox.CreateNew(ackPost, _identity, _limits, CreateLease())) ackPostValue = CommitEnemy(source, "ack-post");
        AuthoritativeLease ackPostLease = new AuthoritativeLease(_identity); using (ZoneDurableOutbox box = ZoneDurableOutbox.OpenExisting(ackPost, _identity, _limits, ackPostLease))
        {
            ZoneOutboxTerminalAck ack = ZoneOutboxTerminalAck.CreateForValidatedTerminalResponse(ackPostValue, true, "Ok", ackPostValue.EventId);
            ackPostLease.FailAtAttempt(3); Assert.Throws<InvalidOperationException>(() => box.AcknowledgeTerminal(ack)); AssertAuthorityMinimums(ackPostLease, 5);
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(ackPost, _identity, _limits, CreateLease())) Assert.That(reopened.PendingCount, Is.EqualTo(0));

        string sealPre = Path.Combine(_directory, "authority-seal-pre.outbox"); using (ZoneDurableOutbox source = ZoneDurableOutbox.CreateNew(sealPre, _identity, _limits, CreateLease())) { }
        byte[] sealPreBefore = File.ReadAllBytes(sealPre); AuthoritativeLease sealPreLease = new AuthoritativeLease(_identity); using (ZoneDurableOutbox box = ZoneDurableOutbox.OpenExisting(sealPre, _identity, _limits, sealPreLease))
        {
            sealPreLease.FailAtAttempt(1); Assert.Throws<InvalidOperationException>(() => box.Seal());
            Assert.That(box.IsSealed, Is.False); AssertAuthorityMinimums(sealPreLease, 5);
        }
        Assert.That(File.ReadAllBytes(sealPre), Is.EqualTo(sealPreBefore));

        string sealPost = Path.Combine(_directory, "authority-seal-post.outbox"); using (ZoneDurableOutbox source = ZoneDurableOutbox.CreateNew(sealPost, _identity, _limits, CreateLease())) { }
        AuthoritativeLease sealPostLease = new AuthoritativeLease(_identity); using (ZoneDurableOutbox box = ZoneDurableOutbox.OpenExisting(sealPost, _identity, _limits, sealPostLease))
        {
            sealPostLease.FailAtAttempt(3); Assert.Throws<InvalidOperationException>(() => box.Seal()); AssertAuthorityMinimums(sealPostLease, 5);
        }
        using (ZoneDurableOutbox reopened = ZoneDurableOutbox.OpenExisting(sealPost, _identity, _limits, CreateLease())) Assert.That(reopened.IsSealed, Is.True);
    }

    private static void AssertAuthorityMinimums(AuthoritativeLease lease, int seconds)
    {
        Assert.That(lease.Minimums, Is.Not.Empty); foreach (TimeSpan minimum in lease.Minimums) Assert.That(minimum, Is.EqualTo(TimeSpan.FromSeconds(seconds)));
    }

    private static byte[] Hex(string value)
    {
        byte[] bytes = new byte[value.Length / 2];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(value.Substring(i * 2, 2), 16);
        return bytes;
    }
    private static byte[] Sha256(byte[] bytes) { using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes); }
    private static void WriteInt32(byte[] target, int offset, int value) { for (int i = 3; i >= 0; i--) target[offset + 3 - i] = (byte)(value >> (i * 8)); }
    private static void WriteInt64(byte[] target, int offset, long value) { unchecked { for (int i = 7; i >= 0; i--) target[offset + 7 - i] = (byte)(value >> (i * 8)); } }
    private static int ReadInt32(byte[] source, int offset) { return (source[offset] << 24) | (source[offset + 1] << 16) | (source[offset + 2] << 8) | source[offset + 3]; }
    private static long ReadInt64(byte[] source, int offset) { long value = 0; for (int i = 0; i < 8; i++) value = (value << 8) | source[offset + i]; return value; }

    public enum WritePhase { BeforeWrite, BeforeFlush, AfterFlush }

    private sealed class JournalFrame
    {
        internal JournalFrame(byte kind, byte version, long sequence, byte[] payload, int totalLength) { Kind = kind; Version = version; Sequence = sequence; Payload = payload; TotalLength = totalLength; }
        internal byte Kind;
        internal byte Version;
        internal long Sequence;
        internal byte[] Payload;
        internal int TotalLength;
        internal JournalFrame Clone() { return new JournalFrame(Kind, Version, Sequence, Slice(Payload, Payload.Length), TotalLength); }
    }

    private sealed class Lease : IZoneOutboxOwnershipLease
    {
        internal Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { Identity = identity; Mode = mode; }
        public ZoneOutboxIdentity Identity { get; private set; }
        public ZoneOutboxOwnershipMode Mode { get; private set; }
        public long FencingToken { get { return 1; } }
        public bool IsCurrent { get; set; } = true;
        public void Dispose() { IsCurrent = false; }
    }
    private sealed class AuthoritativeLease : IZoneOutboxAuthoritativeLease
    {
        internal int Calls; internal bool Current = true; internal readonly List<TimeSpan> Minimums = new List<TimeSpan>(); private int _failAtAttempt; private readonly DateTime _expiresUtc;
        internal AuthoritativeLease(ZoneOutboxIdentity identity) { Identity = identity; _expiresUtc = DateTime.UtcNow.AddMinutes(30); }
        public ZoneOutboxIdentity Identity { get; private set; } public ZoneOutboxOwnershipMode Mode { get { return ZoneOutboxOwnershipMode.Active; } } public long FencingToken { get { return 1; } } public bool IsCurrent { get { return Current; } }
        internal void ClearAttempts() { Calls = 0; Minimums.Clear(); _failAtAttempt = 0; }
        internal void FailAtAttempt(int attempt) { ClearAttempts(); _failAtAttempt = attempt; }
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof) { Calls++; Minimums.Add(minimumRemaining); if (Calls == _failAtAttempt) Current = false; proof = Current ? new ZoneOutboxLeaseProof(Identity, Mode, 1, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", _expiresUtc) : null; return Current; }
        public void Dispose() { Current = false; }
    }
    private sealed class AuthorityFenceAfterFlush : IZoneOutboxWriteFaultInjector
    {
        private readonly AuthoritativeLease _lease; internal bool Armed; internal AuthorityFenceAfterFlush(AuthoritativeLease lease) { _lease = lease; } public void BeforeWrite() { } public void BeforeFlush() { } public void AfterFlush() { if (Armed) _lease.Current = false; }
    }

    private sealed class MutableLease : IZoneOutboxOwnershipLease
    {
        internal MutableLease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, long token) { IdentityValue = identity; ModeValue = mode; TokenValue = token; }
        internal ZoneOutboxIdentity IdentityValue;
        internal ZoneOutboxOwnershipMode ModeValue;
        internal long TokenValue;
        internal bool CurrentValue = true;
        public ZoneOutboxIdentity Identity { get { return IdentityValue; } }
        public ZoneOutboxOwnershipMode Mode { get { return ModeValue; } }
        public long FencingToken { get { return TokenValue; } }
        public bool IsCurrent { get { return CurrentValue; } }
        public void Dispose() { CurrentValue = false; }
    }

    private sealed class ChangingIdentityLease : IZoneOutboxOwnershipLease
    {
        private readonly ZoneOutboxIdentity _initial;
        private readonly ZoneOutboxIdentity _later;
        private readonly int _initialIdentityReads;
        private int _identityReads;
        internal ChangingIdentityLease(ZoneOutboxIdentity initial, ZoneOutboxIdentity later, int initialIdentityReads) { _initial = initial; _later = later; _initialIdentityReads = initialIdentityReads; }
        public ZoneOutboxIdentity Identity { get { _identityReads++; return _identityReads <= _initialIdentityReads ? _initial : _later; } }
        public ZoneOutboxOwnershipMode Mode { get { return ZoneOutboxOwnershipMode.Active; } }
        public long FencingToken { get { return 1; } }
        public bool IsCurrent { get { return true; } }
        public void Dispose() { }
    }

    private sealed class ExpiringLease : IZoneOutboxOwnershipLease
    {
        private readonly int _allowedCurrentChecks;
        private int _currentChecks;
        internal ExpiringLease(ZoneOutboxIdentity identity, int allowedCurrentChecks) { Identity = identity; _allowedCurrentChecks = allowedCurrentChecks; }
        public ZoneOutboxIdentity Identity { get; private set; }
        public ZoneOutboxOwnershipMode Mode { get { return ZoneOutboxOwnershipMode.Active; } }
        public long FencingToken { get { return 1; } }
        public bool IsCurrent { get { _currentChecks++; return _currentChecks <= _allowedCurrentChecks; } }
        public void Dispose() { }
    }

    private sealed class PhaseFault : IZoneOutboxWriteFaultInjector
    {
        private readonly WritePhase _phase;
        private bool _armed;
        internal PhaseFault(WritePhase phase, bool armed = true) { _phase = phase; _armed = armed; }
        internal void Arm() { _armed = true; }
        public void BeforeWrite() { ThrowIf(WritePhase.BeforeWrite); }
        public void BeforeFlush() { ThrowIf(WritePhase.BeforeFlush); }
        public void AfterFlush() { ThrowIf(WritePhase.AfterFlush); }
        private void ThrowIf(WritePhase phase) { if (_armed && _phase == phase) { _armed = false; throw new IOException("simulated " + phase + " failure"); } }
    }

    private sealed class BlockingFlushFault : IZoneOutboxWriteFaultInjector
    {
        private bool _armed;
        internal readonly ManualResetEventSlim Waiting = new ManualResetEventSlim(false);
        internal readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);
        internal void Arm() { _armed = true; }
        public void BeforeWrite() { }
        public void BeforeFlush() { if (_armed) { Waiting.Set(); Release.Wait(); } }
        public void AfterFlush() { }
    }

    private sealed class ThrowAfterFlushFault : IZoneOutboxWriteFaultInjector
    {
        private bool _armed;
        internal void Arm() { _armed = true; }
        public void BeforeWrite() { }
        public void BeforeFlush() { }
        public void AfterFlush() { if (_armed) { _armed = false; throw new IOException("simulated post-flush failure"); } }
    }

    private sealed class FixedUuidSource : IZoneOutboxUuidSource
    {
        private readonly string _value;
        internal FixedUuidSource(string value) { _value = value; }
        public string NewCanonicalUuid() { return _value; }
    }
}
