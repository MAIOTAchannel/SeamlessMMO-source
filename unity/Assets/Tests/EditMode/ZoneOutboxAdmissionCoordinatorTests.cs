using System;
using System.IO;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

public sealed class ZoneOutboxAdmissionCoordinatorTests
{
    private const string Zone = "00000000-0000-0000-0000-000000000013";
    private string _directory; private ZonePlacementOutboxRuntime _runtime;
    [SetUp] public void SetUp() { _directory = Path.Combine(Path.GetTempPath(), "zone-admission-v2-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory); }
    [TearDown] public void TearDown() { if (_runtime != null) { _runtime.RequestShutdown(); Drain(_runtime, () => _runtime.ShutdownReady); _runtime.CompleteShutdown(); } if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    [Test]
    public void OpenDrainsToAnExactV2ReadyEchoOnly()
    {
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1);
        ClientJoin2Packet join = Join(); Assert.That(c.TryBeginInitialJoin(join, Zone, 7), Is.True); Assert.That(c.TryDequeueResult(out _), Is.False);
        ZoneInitialAdmissionResult2Packet result = null; DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (result == null && DateTime.UtcNow < deadline) { c.DrainCompletions(); c.TryDequeueResult(out result); Thread.Sleep(5); } Assert.That(result, Is.Not.Null, "outbox=" + _runtime.GetState(join.PlacementId) + ", tickets=" + _runtime.OutstandingTicketCount);
        Assert.That(result.Outcome, Is.EqualTo("Ready")); Assert.That(result.AdmissionAttemptId, Is.EqualTo(join.AdmissionAttemptId)); Assert.That(result.AuthSessionId, Is.EqualTo(join.AuthSessionId)); Assert.That(result.ConsumerClaimId, Is.EqualTo(join.ConsumerClaimId)); Assert.That(result.ZoneGeneration, Is.EqualTo(7));
    }

    [Test]
    public void OpenAcceptsAnNFormatZoneManagerZoneId()
    {
        // ZoneManager (backend/gateway/ZoneManagerServer/ZoneManagerServer.cs Register) issues zone ids in "N" format
        // (no dashes). TryBeginInitialJoin's registered-zone gate must accept that, not just "D", or every
        // ClientJoin2 admission against a remote-registered zone is rejected.
        string nZone = Guid.NewGuid().ToString("N");
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1);
        ClientJoin2Packet join = Join(); join.ZoneId = nZone;
        Assert.That(c.TryBeginInitialJoin(join, nZone, 7), Is.True);
        ZoneInitialAdmissionResult2Packet result = null; DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (result == null && DateTime.UtcNow < deadline) { c.DrainCompletions(); c.TryDequeueResult(out result); Thread.Sleep(5); } Assert.That(result, Is.Not.Null, "outbox=" + _runtime.GetState(join.PlacementId) + ", tickets=" + _runtime.OutstandingTicketCount);
        Assert.That(result.Outcome, Is.EqualTo("Ready")); Assert.That(result.ZoneId, Is.EqualTo(nZone));
    }

    [Test]
    public void WrongTupleDuplicateAndExactCancelRetainDurableAuthorityWithoutLegacyCleanup()
    {
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1);
        ClientJoin2Packet join = Join(); ClientJoin2Packet wrong = Join(); wrong.ZoneGeneration = 8;
        Assert.That(c.TryBeginInitialJoin(wrong, Zone, 7), Is.False); Assert.That(c.TryBeginInitialJoin(join, Zone, 7), Is.True); Assert.That(c.TryBeginInitialJoin(join, Zone, 7), Is.False);
        ZoneInitialAdmissionCancel2Packet cancel = Cancel(join); c.Cancel(cancel); Drain(c, () => _runtime.OutstandingTicketCount == 0);
        Assert.That(c.TryDequeueResult(out _), Is.False); Assert.That(c.TryDequeueCleanupProof(out _), Is.False);
        Assert.That(c.PendingAdmissionCount, Is.EqualTo(1)); Assert.That(c.TryBeginInitialJoin(Join(21), Zone, 7), Is.False);
    }

    [Test]
    public void MismatchedCancelCannotCancelTheExactAttemptAndTimeoutPreventsLateReadyPublication()
    {
        DateTime now = DateTime.UtcNow;
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1, () => now);
        ClientJoin2Packet join = Join(); Assert.That(c.TryBeginInitialJoin(join, Zone, 7), Is.True); Assert.That(c.TryDequeueResult(out _), Is.False);
        ZoneInitialAdmissionCancel2Packet mismatch = Cancel(join); mismatch.ConsumerClaimId = "00000000-0000-0000-0000-000000000099"; c.Cancel(mismatch);
        ZoneInitialAdmissionResult2Packet ready = null; DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (ready == null && DateTime.UtcNow < deadline) { c.DrainCompletions(); c.TryDequeueResult(out ready); Thread.Sleep(5); } Assert.That(ready, Is.Not.Null); Assert.That(ready.Outcome, Is.EqualTo("Ready")); Assert.That(c.CanPublishReady(ready), Is.True);
        now = now.AddSeconds(9); c.DrainCompletions();
        Drain(c, () => _runtime.OutstandingTicketCount == 0);
        Assert.That(c.CanPublishReady(ready), Is.False); Assert.That(c.TryDequeueCleanupProof(out _), Is.False);
        Assert.That(c.TryDequeueResult(out ZoneInitialAdmissionResult2Packet recovery), Is.True); Assert.That(recovery.Outcome, Is.EqualTo("RecoveryRequired"));
    }

    [Test]
    public void AuthorizedCancelKeepsTheBoundedSlotAndCannotMintLegacyCleanupReceipts()
    {
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1);
        ClientJoin2Packet join = Join(); Assert.That(c.TryBeginInitialJoin(join, Zone, 7), Is.True); c.Cancel(Cancel(join));
        Drain(c, () => _runtime.OutstandingTicketCount == 0);
        Assert.That(c.TryDequeueCleanupProof(out _), Is.False);
        Assert.That(c.TryAcknowledgeCleanupProof(Ack(join), out _), Is.True, "stateless transport receipt cannot release the durable authority");
        Assert.That(c.PendingAdmissionCount, Is.EqualTo(1));
        Assert.That(c.TryBeginInitialJoin(Join(21), Zone, 7), Is.False, "durable unresolved authority retains the admission slot");
    }

    [Test]
    public void EventPathOpenedCannotProduceAnEmptyCleanupProof()
    {
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1);
        ClientJoin2Packet join = Join(); Assert.That(c.TryBeginInitialJoin(join, Zone, 7), Is.True); Assert.That(c.MarkInitialAdmissionEventPathOpened(join), Is.True);
        c.Cancel(Cancel(join)); Drain(c, () => _runtime.OutstandingTicketCount == 0);
        Assert.That(c.TryDequeueCleanupProof(out _), Is.False);
    }

    [Test]
    public void TransferAwaitingHandoffHasNoTimeoutAndRetainsTheBoundedSlot()
    {
        DateTime now = DateTime.UtcNow;
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1, () => now);
        ClientJoin2Packet transfer = WithPurpose("Transfer", Id(91));
        Assert.That(c.TryBeginInitialJoin(transfer, Zone, 7), Is.True);
        Assert.That(c.PendingAdmissionCount, Is.EqualTo(1));
        Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0), "handoff-first pairing has not opened a journal");

        now = now.AddHours(1);
        c.DrainCompletions();
        Assert.That(c.PendingAdmissionCount, Is.EqualTo(1));
        Assert.That(c.TryDequeueResult(out _), Is.False);
        ClientJoin2Packet competing = Join(21); competing.AdmissionPurpose = "Transfer"; competing.TransferId = Id(92);
        Assert.That(c.TryBeginInitialJoin(competing, Zone, 7), Is.False,
            "elapsed time cannot release the sole unresolved admission slot");

        c.Cancel(Cancel(transfer));
        Assert.That(c.PendingAdmissionCount, Is.EqualTo(0), "the exact pre-open Cancel remains the release boundary");
    }

    [Test]
    public void InvalidAdmissionPurposeTupleIsRejectedWithoutOpeningAnAdmission()
    {
        _runtime = new ZonePlacementOutboxRuntime(new Provider(), 1, 1, 4096);
        var c = new ZoneOutboxAdmissionCoordinator(_runtime, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 4096, TimeSpan.FromMinutes(5), 65536), 1);
        string canonical = "00000000-0000-0000-0000-0000000000ab";
        ClientJoin2Packet[] invalid = { WithPurpose(string.Empty, string.Empty), WithPurpose("initial", string.Empty), WithPurpose("Initial", canonical), WithPurpose("Transfer", string.Empty), WithPurpose("Transfer", canonical.ToUpperInvariant()), WithPurpose("Unknown", string.Empty) };
        foreach (ClientJoin2Packet join in invalid) Assert.That(c.TryBeginInitialJoin(join, Zone, 7), Is.False, join.AdmissionPurpose + "/" + join.TransferId);
        Assert.That(c.PendingAdmissionCount, Is.EqualTo(0)); Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(c.TryDequeueResult(out _), Is.False);
    }

    private static ClientJoin2Packet Join(int offset = 0) => new ClientJoin2Packet { ProtocolVersion = 2, SessionId = Id(11 + offset), UserId = "alice", AuthSessionId = Id(12 + offset), SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(14 + offset), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Id(15 + offset), ZoneId = Zone, ZoneName = "forest", ZoneGeneration = 7, AdmissionAttemptId = Id(16 + offset), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static ClientJoin2Packet WithPurpose(string purpose, string transferId) { ClientJoin2Packet join = Join(); join.AdmissionPurpose = purpose; join.TransferId = transferId; return join; }
    private static ZoneInitialAdmissionCancel2Packet Cancel(ClientJoin2Packet p) => new ZoneInitialAdmissionCancel2Packet { SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ZoneInitialAdmissionCleanupAck2Packet Ack(ClientJoin2Packet p) => new ZoneInitialAdmissionCleanupAck2Packet { ReceiptId = Id(90), SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");
    private static void Drain(ZonePlacementOutboxRuntime runtime, Func<bool> done) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) { runtime.DrainCompletions(); Thread.Sleep(5); } runtime.DrainCompletions(); Assert.That(done(), Is.True); }
    private static void Drain(ZoneOutboxAdmissionCoordinator coordinator, Func<bool> done) { DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < deadline) { coordinator.DrainCompletions(); Thread.Sleep(5); } coordinator.DrainCompletions(); Assert.That(done(), Is.True); }
    private sealed class Provider : IZoneOutboxOwnershipLeaseProvider { public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { return new Lease(identity, mode); } }
    private sealed class Lease : IZoneOutboxOwnershipLease { public Lease(ZoneOutboxIdentity i, ZoneOutboxOwnershipMode m) { Identity = i; Mode = m; } public ZoneOutboxIdentity Identity { get; private set; } public ZoneOutboxOwnershipMode Mode { get; private set; } public long FencingToken { get { return 1; } } public bool IsCurrent { get { return true; } } public void Dispose() { } }
}
