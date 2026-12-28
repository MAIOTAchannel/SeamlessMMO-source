using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;

public sealed class ZoneOutboxEventSenderTests
{
    private const string Zone = "00000000-0000-0000-0000-000000000013";
    private string _directory; private DateTime _now; private AuthoritativeProvider _provider; private ZonePlacementOutboxRuntime _runtime; private ZoneOutboxRuntimeHost _host; private ZoneOutboxAdmissionCoordinator _coordinator; private FakeTransport _transport; private ZoneOutboxEventSender _sender; private TestUuidSource _attempts;

    [SetUp] public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "zone-event-sender-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory); _now = new DateTime(2026, 9, 12, 0, 0, 0, DateTimeKind.Utc);
        _provider = new AuthoritativeProvider(() => _now); _runtime = new ZonePlacementOutboxRuntime(_provider, 2, 2, 65536); _host = new ZoneOutboxRuntimeHost(_runtime, new ZoneOutboxLifecycleRegistry(2));
        _coordinator = new ZoneOutboxAdmissionCoordinator(_host, new ZoneOutboxStorageLocator(_directory), new ZoneOutboxLimits(8, 32768, TimeSpan.FromMinutes(5), 131072), 2, () => _now);
        _transport = new FakeTransport(); _attempts = new TestUuidSource(); _sender = Sender(_host, _transport, 2, _attempts, () => _now);
    }
    [TearDown] public void TearDown()
    {
        _host?.Dispose(); DateTime deadline = DateTime.UtcNow.AddSeconds(5); while (!_host.ShutdownCompleted && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); }
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Test]
    public void RetriesFrozenEventThenRefreshesOnlyProofAndRejectsOldPeerTerminal()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext oldPeer = Peer(() => true); Assert.That(Attach(oldPeer), Is.True);
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("slime")); DrainUntil(() => _transport.Sent.Count == 1);
        ZoneProgressEventRequest2Packet first = _transport.Sent[0]; byte[] saved = Copy(first.SavedBytes); string hash = Hash(saved); Assert.That(first.Mode, Is.EqualTo("Active")); Assert.That(Guid.TryParseExact(first.AttemptId, "D", out _), Is.True); Assert.That(first.AttemptId, Is.Not.EqualTo(join.AdmissionAttemptId));
        _now = _now.AddSeconds(5); _host.DrainCompletions(); Assert.That(_transport.Sent.Count, Is.EqualTo(2)); AssertFrozen(first, _transport.Sent[1], saved, hash);
        _now = _now.AddSeconds(5); _host.DrainCompletions(); Assert.That(_transport.Sent.Count, Is.EqualTo(2), "refresh is in flight and cannot send"); DrainUntil(() => _transport.Sent.Count == 3);
        AssertFrozen(first, _transport.Sent[2], saved, hash); Assert.That(_transport.Sent[2].ExpiresUnixMilliseconds, Is.GreaterThan(first.ExpiresUnixMilliseconds), "only refreshed proof expiry changes");
        ZoneOutboxTransportConnectionContext currentPeer = Peer(() => true); NotifyDisconnected(oldPeer); Assert.That(Attach(currentPeer), Is.True); _host.DrainCompletions(); Assert.That(_transport.Sent.Count, Is.EqualTo(4));
        ZoneProgressEventTerminal2Packet terminal = Terminal(_transport.Sent[3], true, "Ok"); Assert.That(Receive(oldPeer, terminal), Is.False, "a delayed former peer cannot acknowledge"); Assert.That(Receive(currentPeer, terminal), Is.True); DrainUntil(() => _runtime.OutstandingTicketCount == 0);
        Assert.That(_runtime.TryReadOldestPending(join.PlacementId, c => { }), Is.True, "terminal acknowledgement is durable before the next read is scheduled");
    }

    [Test]
    public void RejectsWrongTerminalAndRecordedFalseWithoutAcknowledging()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True);
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("slime")); DrainUntil(() => _transport.Sent.Count == 1);
        foreach (Action<ZoneProgressEventTerminal2Packet> mutate in new Action<ZoneProgressEventTerminal2Packet>[] { p => p.AttemptId = Id(99), p => p.RuntimeGeneration++, p => p.FencingToken++, p => p.PlacementId = Id(98), p => p.EventId = Id(97), p => p.EventSequence++, p => p.EventKind = "ZoneVisited", p => p.SavedBytesSha256 = new string('0', 64) })
        {
            ZoneProgressEventTerminal2Packet terminal = Terminal(_transport.Sent[0], true, "Ok"); mutate(terminal); Assert.That(Receive(peer, terminal), Is.False, "every terminal tuple field is exact");
        }
        ZoneProgressEventTerminal2Packet recordedFalse = Terminal(_transport.Sent[0], false, "Ok"); Assert.That(Receive(peer, recordedFalse), Is.False);
        ZoneProgressEventTerminal2Packet wrongOutcome = Terminal(_transport.Sent[0], true, "NoChange"); Assert.That(Receive(peer, wrongOutcome), Is.False, "kind-specific outcomes are enforced");
        Assert.That(_runtime.TryReadOldestPending(join.PlacementId), Is.True, "invalid terminals leave the durable event pending");
    }

    [Test]
    public void AckBusyRetainsTerminalUntilAHostDrainRetry()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True);
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("slime")); DrainUntil(() => _transport.Sent.Count == 1);
        var blocked = new ManualResetEventSlim(false); _provider.Last.Blocker = blocked; Assert.That(_runtime.TryReadOldestPending(join.PlacementId), Is.True); Assert.That(_provider.Last.Blocked.Wait(1000), Is.True); Assert.That(_runtime.TryReadOldestPending(join.PlacementId), Is.True);
        Assert.That(Receive(peer, Terminal(_transport.Sent[0], true, "Ok")), Is.True); _host.DrainCompletions(); Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(2), "busy control permit prevents ACK enqueue and preserves the terminal");
        blocked.Set(); DrainUntil(() => _runtime.OutstandingTicketCount == 0); _now = _now.AddSeconds(5); DrainUntil(() => _runtime.OutstandingTicketCount == 0); Assert.That(_runtime.TryReadOldestPending(join.PlacementId), Is.True, "retained terminal eventually produces a durable acknowledgement"); DrainUntil(() => _runtime.OutstandingTicketCount == 0);
    }

    [Test]
    public void CapacityGateAndHostShutdownPreventNewSends()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True); _transport.Accepting = false;
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("slime"));
        Assert.That(_transport.Sent, Is.Empty, "capacity is checked before a transport envelope is made"); _transport.Accepting = true; _now = _now.AddSeconds(5); DrainUntil(() => _transport.Sent.Count == 1);
        _host.Dispose(); _now = _now.AddMinutes(1); for (int i = 0; i < 4; i++) _host.DrainCompletions(); Assert.That(_transport.Sent.Count, Is.EqualTo(1), "host shutdown never starts a retry, read, or refresh");
    }

    [Test]
    public void FencingChangeDuringRefreshFailsClosedWithoutAnotherSend()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True);
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("slime")); DrainUntil(() => _transport.Sent.Count == 1);
        _now = _now.AddSeconds(5); _host.DrainCompletions(); Assert.That(_transport.Sent.Count, Is.EqualTo(2)); _provider.Last.Token = 8;
        _now = _now.AddSeconds(5); _host.DrainCompletions(); DrainUntil(() => _runtime.OutstandingTicketCount == 0); Assert.That(_transport.Sent.Count, Is.EqualTo(2), "a changed token cannot refresh or send the frozen envelope");
    }

    [Test]
    public void TransientProofRefreshRejectionKeepsThePlacementAndRetriesTheFrozenEvent()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True);
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("slime")); DrainUntil(() => _transport.Sent.Count == 1);
        _now = _now.AddSeconds(5); _host.DrainCompletions(); Assert.That(_transport.Sent.Count, Is.EqualTo(2));
        _provider.Last.RejectRefreshCount = 1;
        _now = _now.AddSeconds(5); _host.DrainCompletions();
        DrainUntil(() => _runtime.OutstandingTicketCount == 0);
        Assert.That(_runtime.GetState(join.PlacementId), Is.EqualTo(ZonePlacementOutboxState.Active));
        Assert.That(_transport.Sent.Count, Is.EqualTo(2));

        _now = _now.AddMilliseconds(99); _host.DrainCompletions(); Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0)); Assert.That(_transport.Sent.Count, Is.EqualTo(2));
        _now = _now.AddMilliseconds(1);
        DrainUntil(() => _transport.Sent.Count == 3);
        AssertFrozen(_transport.Sent[0], _transport.Sent[2], _transport.Sent[0].SavedBytes, Hash(_transport.Sent[0].SavedBytes));
    }

    [Test]
    public void NextDurableEventUsesNewAttemptAndRejectsThePriorDelayedTerminal()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True);
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("one")); DrainUntil(() => _transport.Sent.Count == 1); ZoneProgressEventRequest2Packet first = _transport.Sent[0]; ZoneProgressEventTerminal2Packet firstTerminal = Terminal(first, true, "Ok");
        Assert.That(Receive(peer, firstTerminal), Is.True); _host.DrainCompletions(); DrainUntil(() => _runtime.OutstandingTicketCount == 0);
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("two")); _now = _now.AddSeconds(5); DrainUntil(() => _transport.Sent.Count == 2); ZoneProgressEventRequest2Packet second = _transport.Sent[1];
        Assert.That(second.AttemptId, Is.Not.EqualTo(first.AttemptId)); Assert.That(Receive(peer, firstTerminal), Is.False, "a terminal for the retired sender attempt has no effect on the next event");
    }

    [Test]
    public void InvalidOrThrowingAttemptSourceFailsClosedWithoutEscapingTheHostPump()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True); _attempts.Invalid = true;
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("one")); Assert.That(_transport.Sent, Is.Empty);
    }

    [Test]
    public void ThrowingAttemptSourceFailsClosedWithoutEscapingTheHostPump()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True); _attempts.Throw = true;
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("one")); Assert.That(_transport.Sent, Is.Empty);
    }

    [Test]
    public void PeerAndCapacityExceptionsAreContainedAsNoSend()
    {
        ClientJoin2Packet join = CommitActive(); ZoneOutboxTransportConnectionContext goodPeer = Peer(() => true); Assert.That(Attach(goodPeer), Is.True); _transport.ThrowCapacity = true;
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("one")); Assert.That(_transport.Sent, Is.Empty);
        NotifyDisconnected(goodPeer); ZoneOutboxTransportConnectionContext throwingPeer = Peer(() => { throw new InvalidOperationException(); }); Assert.That(Attach(throwingPeer), Is.True); _transport.ThrowCapacity = false; _now = _now.AddSeconds(5); _host.DrainCompletions(); Assert.That(_transport.Sent, Is.Empty);
    }

    [Test]
    public void TwoCommittedPlacementsArePumpedRoundRobinWithoutSecondInflightRead()
    {
        ClientJoin2Packet first = CommitActive(0), second = CommitActive(30); ZoneOutboxTransportConnectionContext peer = Peer(() => true); Assert.That(Attach(peer), Is.True);
        SubmitDurably(first.PlacementId, ZoneEventDraft.EnemyKilled("one")); SubmitDurably(second.PlacementId, ZoneEventDraft.EnemyKilled("two"));
        _now = _now.AddSeconds(5);
        DrainUntil(() => _transport.Sent.Count == 2); Assert.That(ZoneProgressEventCodec.Decode(_transport.Sent[0].SavedBytes).PlacementId, Is.EqualTo(first.PlacementId)); Assert.That(ZoneProgressEventCodec.Decode(_transport.Sent[1].SavedBytes).PlacementId, Is.EqualTo(second.PlacementId));
        Assert.That(_transport.Sent[0].AttemptId, Is.Not.EqualTo(_transport.Sent[1].AttemptId)); Assert.That(_transport.Sent[0].SavedBytes, Is.Not.EqualTo(_transport.Sent[1].SavedBytes)); Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0));
    }

    [Test]
    public void NotifyEventSubmittedWakesIdleSenderWithoutWaitingFiveSeconds()
    {
        ClientJoin2Packet join = CommitActive();
        ZoneOutboxTransportConnectionContext peer = Peer(() => true);
        Assert.That(Attach(peer), Is.True);
        // Trigger an empty read at _now so the sender enters Idle with NextRetryUtc = _now + 5s.
        _host.DrainCompletions();
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (_runtime.OutstandingTicketCount != 0 && DateTime.UtcNow < deadline) { _runtime.DrainCompletions(); Thread.Sleep(5); }
        Assert.That(_transport.Sent, Is.Empty);

        // Submit an event and notify the host without advancing _now by 5 seconds.
        SubmitDurably(join.PlacementId, ZoneEventDraft.EnemyKilled("wake"));
        _host.NotifyEventSubmitted(join.PlacementId);
        DrainUntil(() => _transport.Sent.Count == 1);
        Assert.That(ZoneProgressEventCodec.Decode(_transport.Sent[0].SavedBytes).PlacementId, Is.EqualTo(join.PlacementId));
    }

    private ClientJoin2Packet CommitActive(int offset = 0)
    {
        ClientJoin2Packet join = Join(offset); Assert.That(_coordinator.TryBeginInitialJoin(join, Zone, 7), Is.True); ZoneInitialAdmissionResult2Packet ready = null; DrainUntil(() => _coordinator.TryDequeueResult(out ready)); Assert.That(_coordinator.TryMarkReadyPublished(ready), Is.True);
        Assert.That(_coordinator.TryCommitActive(Committed(join), Trusted(() => true), out _), Is.True);
        ZoneAdmissionActivationReady activation = null;
        DrainUntil(() => _coordinator.TryDequeueActivation(out activation));
        Assert.That(activation, Is.Not.Null);
        Assert.That(_coordinator.TryCompleteGameplayActivation(join, out _), Is.True);
        // Activation is produced during the host drain that can also schedule the sender's first
        // empty read. Finish that read and advance the fixed retry clock before submitting an event.
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (_runtime.OutstandingTicketCount != 0 && DateTime.UtcNow < deadline)
        {
            _runtime.DrainCompletions();
            Thread.Sleep(5);
        }
        Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0));
        _now = _now.AddSeconds(5);
        return join;
    }
    private void SubmitDurably(string placementId, ZoneEventDraft draft)
    {
        Assert.That(_runtime.TrySubmitEvent(placementId, draft, _now), Is.True);
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (_runtime.OutstandingTicketCount != 0 && DateTime.UtcNow < deadline) { _runtime.DrainCompletions(); Thread.Sleep(5); }
        _runtime.DrainCompletions();
        Assert.That(_runtime.OutstandingTicketCount, Is.EqualTo(0), "the fixture waits for the durable event before the sender may issue its first read");
    }
    private void DrainUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5); bool completed = done(); while (!completed && DateTime.UtcNow < deadline) { _host.DrainCompletions(); Thread.Sleep(5); completed = done(); }
        _host.DrainCompletions(); Assert.That(completed, Is.True, "runtime=" + _runtime.GetState(Id(15)) + " tickets=" + _runtime.OutstandingTicketCount + " sent=" + _transport.Sent.Count);
    }
    private bool Attach(ZoneOutboxTransportConnectionContext peer) => (bool)Invoke(_sender, "TryAttachPeer", peer);
    private void NotifyDisconnected(ZoneOutboxTransportConnectionContext peer) => Invoke(_sender, "NotifyDisconnected", peer);
    private bool Receive(ZoneOutboxTransportConnectionContext peer, ZoneProgressEventTerminal2Packet terminal) => (bool)Invoke(_sender, "TryReceiveTerminal", peer, terminal);
    private static ZoneOutboxEventSender Sender(ZoneOutboxRuntimeHost host, IZoneOutboxEventTransport transport, int peers, IZoneOutboxUuidSource ids, Func<DateTime> now) => (ZoneOutboxEventSender)typeof(ZoneOutboxEventSender).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(ZoneOutboxRuntimeHost), typeof(IZoneOutboxEventTransport), typeof(int), typeof(IZoneOutboxUuidSource), typeof(Func<DateTime>) }, null).Invoke(new object[] { host, transport, peers, ids, now });
    private static object Invoke(object target, string name, params object[] values) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, values);
    private static ZoneOutboxTrustedConnectionContext Trusted(Func<bool> current) => (ZoneOutboxTrustedConnectionContext)typeof(ZoneOutboxTrustedConnectionContext).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(object), typeof(Func<object, ClientJoin2Packet, bool>) }, null).Invoke(new object[] { new object(), new Func<object, ClientJoin2Packet, bool>((identity, join) => current()) });
    private static ZoneOutboxTransportConnectionContext Peer(Func<bool> current) => (ZoneOutboxTransportConnectionContext)typeof(ZoneOutboxTransportConnectionContext).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(object), typeof(Func<object, ClientJoin2Packet, bool>) }, null).Invoke(new object[] { new object(), new Func<object, ClientJoin2Packet, bool>((identity, join) => current()) });
    private static ClientJoin2Packet Join(int offset = 0) => new ClientJoin2Packet { ProtocolVersion = 2, SessionId = Id(11 + offset), UserId = "alice", AuthSessionId = Id(12 + offset), SessionEpoch = 2, ConsumerEpoch = 3, ConsumerClaimId = Id(14 + offset), GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 7, PlacementId = Id(15 + offset), ZoneId = Zone, ZoneName = "forest", ZoneGeneration = 7, AdmissionAttemptId = Id(16 + offset), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static ZoneAdmissionCommitted2Packet Committed(ClientJoin2Packet p) => new ZoneAdmissionCommitted2Packet { ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId };
    private static ZoneProgressEventTerminal2Packet Terminal(ZoneProgressEventRequest2Packet request, bool recorded, string outcome) { ZoneProgressEvent value = ZoneProgressEventCodec.Decode(request.SavedBytes); return new ZoneProgressEventTerminal2Packet { AttemptId = request.AttemptId, RuntimeGeneration = request.RuntimeGeneration, FencingToken = request.FencingToken, PlacementId = request.PlacementId, EventId = value.EventId, EventSequence = value.EventSequence, EventKind = value.EventKind.ToString(), SavedBytesSha256 = Hash(request.SavedBytes), Recorded = recorded, Outcome = outcome }; }
    private static void AssertFrozen(ZoneProgressEventRequest2Packet expected, ZoneProgressEventRequest2Packet actual, byte[] saved, string hash) { Assert.That(actual.AttemptId, Is.EqualTo(expected.AttemptId)); Assert.That(actual.HolderId, Is.EqualTo(expected.HolderId)); Assert.That(actual.RequestId, Is.EqualTo(expected.RequestId)); Assert.That(actual.FencingToken, Is.EqualTo(expected.FencingToken)); Assert.That(actual.SavedBytes, Is.EqualTo(saved)); Assert.That(Hash(actual.SavedBytes), Is.EqualTo(hash)); }
    private static byte[] Copy(byte[] value) { byte[] copy = new byte[value.Length]; Buffer.BlockCopy(value, 0, copy, 0, value.Length); return copy; }
    private static string Hash(byte[] value) { using (var sha = System.Security.Cryptography.SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(value)).Replace("-", string.Empty).ToLowerInvariant(); }
    private static string Id(int value) => "00000000-0000-0000-0000-" + value.ToString("D12");

    private sealed class FakeTransport : IZoneOutboxEventTransport
    {
        internal readonly List<ZoneProgressEventRequest2Packet> Sent = new List<ZoneProgressEventRequest2Packet>(); internal bool Accepting = true, ThrowCapacity; public bool CanQueue(ZoneOutboxTransportConnectionContext peer) { if (ThrowCapacity) throw new InvalidOperationException(); return Accepting; }
        public bool TryEnqueue(ZoneOutboxTransportConnectionContext peer, ZoneProgressEventRequest2Packet request) { Sent.Add(request); return true; }
    }
    private sealed class TestUuidSource : IZoneOutboxUuidSource
    {
        private int _next = 60; internal bool Invalid, Throw;
        public string NewCanonicalUuid() { if (Throw) throw new InvalidOperationException(); if (Invalid) return "not-a-uuid"; return Id(_next++); }
    }
    private sealed class AuthoritativeProvider : IZoneOutboxOwnershipLeaseProvider
    {
        private readonly Func<DateTime> _now; internal Lease Last { get; private set; } internal AuthoritativeProvider(Func<DateTime> now) { _now = now; }
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode) { Last = new Lease(identity, mode, _now); return Last; }
    }
    private sealed class Lease : IZoneOutboxAuthoritativeLease
    {
        private readonly Func<DateTime> _now; private DateTime _expiry; internal ManualResetEventSlim Blocker; internal readonly ManualResetEventSlim Blocked = new ManualResetEventSlim(false); public Lease(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, Func<DateTime> now) { Identity = identity; Mode = mode; _now = now; _expiry = now().AddSeconds(11); }
        public ZoneOutboxIdentity Identity { get; private set; } public ZoneOutboxOwnershipMode Mode { get; private set; } internal long Token = 7; public long FencingToken => Token; public bool IsCurrent => _expiry > _now();
        internal int RejectRefreshCount;
        public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof) { ManualResetEventSlim blocker = Blocker; if (blocker != null) { Blocker = null; Blocked.Set(); blocker.Wait(1000); } if (RejectRefreshCount > 0) { RejectRefreshCount--; proof = null; return false; } if (minimumRemaining < TimeSpan.Zero || !IsCurrent) { proof = null; return false; } if (_expiry - _now() < minimumRemaining) _expiry = _now().AddSeconds(11); proof = new ZoneOutboxLeaseProof(Identity, Mode, FencingToken, "00000000000000000000000000000017", "00000000000000000000000000000018", _expiry); return true; }
        public void Dispose() { }
    }
}
