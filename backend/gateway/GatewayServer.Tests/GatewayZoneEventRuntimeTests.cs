using System.Diagnostics;
using GatewayServer;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class GatewayZoneEventRuntimeTests
{
    [Fact]
    public void UniqueActiveUserIndexNeverSelectsAmbiguousPlacementAndTracksExactRetirement()
    {
        object peer=new(),registration=new();
        var authority=new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer,registration,Guid.NewGuid(),1,Id(1),7,"forest",2);
        using var runtime=new GatewayZoneEventRuntime(_=>true,_=>authority,(_,_)=>true,
            maximumActivePlacementsPerZone:2);
        ZoneAdmissionCommitted2Packet first=Packet(1),second=Packet(2);
        Assert.True(runtime.TryCommitAccepted(first,authority,DateTime.UtcNow));
        Assert.True(runtime.HasActiveAdmissionByUser("alice"));
        Assert.True(runtime.TryGetUniqueActiveAdmissionByUser("alice",out GatewayZoneEventRuntime.ActiveAdmissionSnapshot selected));
        Assert.Equal(first.PlacementId,selected.PlacementId);
        Assert.True(runtime.TryCommitAccepted(second,authority,DateTime.UtcNow));
        Assert.True(runtime.HasActiveAdmissionByUser("alice"));
        Assert.False(runtime.TryGetUniqueActiveAdmissionByUser("alice",out _));
        Assert.True(runtime.TryRetireActive(first));
        Assert.True(runtime.TryGetUniqueActiveAdmissionByUser("alice",out selected));
        Assert.Equal(second.PlacementId,selected.PlacementId);
        Assert.True(runtime.TryRetireActive(second));
        Assert.False(runtime.TryGetUniqueActiveAdmissionByUser("alice",out _));
        Assert.False(runtime.HasActiveAdmissionByUser("alice"));
    }

    [Fact]
    public void EventSourceLeaseRequiresExactActiveC2AndRetirementInvalidatesIt()
    {
        object peer = new(), registration = new(); Guid reference = Guid.NewGuid();
        var authority = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, reference, 2, Id(1), 7, "forest", 9);
        using var runtime = new GatewayZoneEventRuntime(value => value == authority, _ => authority, (_, _) => true);
        ZoneAdmissionCommitted2Packet packet = Packet();
        Assert.True(runtime.TryCommitAccepted(packet, authority, DateTime.UtcNow));
        var transport = new ZoneEventTransportAuthority(peer, registration, reference.ToString("D"), 2, Id(1), 7, false, 9);
        var envelope = new ProgressServerEventEnvelope { EventId = Id(11), EventKind = "EnemyKilled", UserId = packet.UserId,
            SessionEpoch = packet.SessionEpoch, PlacementId = packet.PlacementId, EventSequence = 1, ZoneId = packet.ZoneId, EnemyId = "wolf" };
        var source = new ZoneEventTransportSource(Id(12), transport,
            new ZoneOutboxLeaseProof("holder", "request", packet.ZoneId, 7, packet.UserId, packet.SessionEpoch, packet.PlacementId, "Active", 3, DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds()),
            envelope, [1, 2, 3], new string('a', 64));
        Assert.True(runtime.TryAcquireEventSource(source, authority, out GatewayZoneEventRuntime.ActiveAdmissionSnapshot snapshot,
            out GatewayZoneEventRuntime.EventSourceLease? lease));
        Assert.Equal(packet.PlacementId, snapshot.PlacementId);
        Assert.True(lease!.IsCurrent);
        Assert.False(runtime.TryAcquireEventSource(source with { Envelope = new ProgressServerEventEnvelope { UserId = packet.UserId,
            SessionEpoch = packet.SessionEpoch, PlacementId = Id(13), ZoneId = packet.ZoneId } }, authority, out _, out _));
        Assert.True(runtime.TryRetire(Receipt(packet), authority));
        Assert.True(lease.IsCurrent); // C2 delivery ACK retires only the resend obligation, not producer authority.
        Assert.True(runtime.TryRetireActive(packet));
        Assert.False(lease.IsCurrent);
        lease.Dispose();
    }
    [Fact]
    public void CommitRetriesUntilOnlyTheExactCurrentAuthorityReceiptRetiresIt()
    {
        object peer = new(), registration = new();
        var authority = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        bool current = true; int sends = 0; long timestamp = 0;
        using var runtime = new GatewayZoneEventRuntime(value => current && value == authority, _ => current ? authority : null, (_, _) => { sends++; return true; }, () => timestamp);
        DateTime now = DateTime.UtcNow;
        ZoneAdmissionCommitted2Packet packet = Packet();
        Assert.True(runtime.TryCommitAccepted(packet, authority, now));
        runtime.Tick(now); Assert.Equal(1, sends);
        timestamp = Ms(99); runtime.Tick(now.AddMilliseconds(99)); Assert.Equal(1, sends);
        timestamp = Ms(100); runtime.Tick(now.AddMilliseconds(100)); Assert.Equal(2, sends);
        ZoneAdmissionCommittedReceipt2Packet wrong = Receipt(packet); wrong.AdmissionAttemptId = Id(9);
        Assert.False(runtime.TryRetire(wrong, authority));
        Assert.Equal(1, runtime.PendingCommitCount);
        current = false;
        Assert.False(runtime.TryRetire(Receipt(packet), authority));
        Assert.Equal(1, runtime.PendingCommitCount);
        current = true;
        Assert.True(runtime.TryRetire(Receipt(packet), authority));
        Assert.Equal(0, runtime.PendingCommitCount);
    }

    [Fact]
    public void NewZoneRegistrationReplaysSettledActiveCommitBeforeNormalCloseCanUseTheNewOwner()
    {
        var old = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(new object(),new object(),Guid.NewGuid(),1,Id(1),7,"forest",2);
        var rebound = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(new object(),new object(),Guid.NewGuid(),2,Id(1),7,"forest",2);
        GatewayZoneEventRuntime.GatewayZoneEventAuthority current=old;
        var sent=new List<(GatewayZoneEventRuntime.GatewayZoneEventAuthority Authority,ZoneAdmissionCommitted2Packet Packet)>();
        using var runtime=new GatewayZoneEventRuntime(_=>true,_=>current,(authority,packet)=>
        { sent.Add((authority,packet.Copy())); return true; },()=>0);
        ZoneAdmissionCommitted2Packet packet=Packet();
        Assert.True(runtime.TryCommitAccepted(packet,old,DateTime.UtcNow));
        runtime.Tick(DateTime.UtcNow);
        Assert.True(runtime.TryRetire(Receipt(packet),old));
        Assert.Equal(0,runtime.PendingCommitCount);
        Assert.True(runtime.HasActiveAdmission(packet));
        Assert.True(runtime.HasSettledCurrentOwnerBinding(packet,old.Peer,old.ZoneManagerId,old.ZoneName,old.ZoneGeneration));

        current=rebound;
        runtime.NotifyCurrentRegistration(rebound.ZoneManagerId,rebound.ZoneName,rebound.ZoneGeneration,DateTime.UtcNow);
        Assert.Equal(1,runtime.PendingCommitCount);
        Assert.False(runtime.HasSettledCurrentOwnerBinding(packet,rebound.Peer,rebound.ZoneManagerId,rebound.ZoneName,rebound.ZoneGeneration));
        runtime.Tick(DateTime.UtcNow);
        Assert.Equal(2,sent.Count);
        Assert.Equal(rebound,sent[^1].Authority);
        Assert.True(sent[^1].Packet.EqualsTuple(packet));
        Assert.False(runtime.TryRetire(Receipt(packet),old));
        Assert.True(runtime.TryRetire(Receipt(packet),rebound));
        Assert.True(runtime.HasSettledCurrentOwnerBinding(packet,rebound.Peer,rebound.ZoneManagerId,rebound.ZoneName,rebound.ZoneGeneration));
    }

    [Fact]
    public void FrozenActiveAdmissionRemainsExactlyResolvableWhileItsZoneTransportIsAbsent()
    {
        object peer=new(),registration=new();
        var authority=new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer,registration,Guid.NewGuid(),1,Id(1),7,"forest",2);
        GatewayZoneEventRuntime.GatewayZoneEventAuthority? current=authority;
        using var runtime=new GatewayZoneEventRuntime(_=>true,_=>current,(_,_)=>true);
        ZoneAdmissionCommitted2Packet packet=Packet();
        Assert.True(runtime.TryCommitAccepted(packet,authority,DateTime.UtcNow));
        Assert.True(runtime.TryRetire(Receipt(packet),authority));
        var session=new GatewaySession
        {
            SessionId=packet.SessionId,UserId=packet.UserId,ClientPeer=null!,CurrentZoneId=packet.ZoneId.GetHashCode(),
            CurrentZoneManagerId=packet.ZoneId,CurrentZoneName=packet.ZoneName,OwnershipFencingToken=packet.RoutingOwnerFencingToken,
            RemoteProgressConsumer=new RemoteProgressConsumer(packet.UserId,packet.AuthSessionId,packet.SessionEpoch,
                packet.ConsumerEpoch,packet.ConsumerClaimId,packet.GatewayInstanceId,packet.RoutingOwnerFencingToken),
        };

        current=null;
        Assert.False(runtime.TryGetUniqueActiveAdmissionByUser(packet.UserId,out _));
        Assert.True(runtime.TryGetFrozenActiveAdmission(session,out ZoneAdmissionCommitted2Packet frozen));
        Assert.True(frozen.EqualsTuple(packet));
        session.RemoteProgressConsumer=new RemoteProgressConsumer(packet.UserId,packet.AuthSessionId,packet.SessionEpoch,
            packet.ConsumerEpoch+1,packet.ConsumerClaimId,packet.GatewayInstanceId,packet.RoutingOwnerFencingToken);
        Assert.False(runtime.TryGetFrozenActiveAdmission(session,out _));
        Assert.True(runtime.HasActiveAdmission(packet));
    }

    [Fact]
    public void CommitBoundAndDisposeRejectLateEffects()
    {
        object peer = new(), registration = new();
        var authority = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        int sends = 0; long timestamp = 0; var runtime = new GatewayZoneEventRuntime(_ => true, _ => authority, (_, _) => { sends++; return true; }, () => timestamp);
        DateTime now = DateTime.UtcNow;
        for (int index = 0; index < GatewayZoneEventRuntime.MaximumCommitObligations; index++)
            Assert.True(runtime.TryCommitAccepted(Packet(index), authority, now));
        Assert.False(runtime.TryCommitAccepted(Packet(99), authority, now));
        runtime.Dispose(); runtime.Tick(now); Assert.Equal(0, sends); Assert.Equal(0, runtime.PendingCommitCount);
    }

    [Fact]
    public void ReceiptsReleaseTheCommitObligationCapWithoutRetiringActiveAdmissions()
    {
        object peer = new(), registration = new();
        var authority = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        using var runtime = new GatewayZoneEventRuntime(_ => true, _ => authority, (_, _) => true,
            maximumActivePlacementsPerZone: GatewayZoneEventRuntime.MaximumCommitObligations + 1);
        DateTime now = DateTime.UtcNow;
        var packets = new List<ZoneAdmissionCommitted2Packet>();
        for (int index = 0; index < GatewayZoneEventRuntime.MaximumCommitObligations; index++)
        {
            ZoneAdmissionCommitted2Packet packet = Packet(index);
            packets.Add(packet);
            Assert.True(runtime.TryCommitAccepted(packet, authority, now));
        }
        Assert.False(runtime.TryCommitAccepted(Packet(99), authority, now));
        foreach (ZoneAdmissionCommitted2Packet packet in packets) Assert.True(runtime.TryRetire(Receipt(packet), authority));

        Assert.Equal(0, runtime.PendingCommitCount);
        Assert.Equal(GatewayZoneEventRuntime.MaximumCommitObligations, runtime.ActiveAdmissionCount);
        Assert.True(runtime.TryCommitAccepted(Packet(99), authority, now));
    }

    [Fact]
    public void ActiveAdmissionCapacityIsReservedAtomicallyPerZoneAndAcrossConfiguredZones()
    {
        object peer = new(), registration = new();
        var forest = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        var desert = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(2), 7, "desert", 2);
        var coast = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(3), 7, "coast", 2);
        using var runtime = new GatewayZoneEventRuntime(_ => true, _ => forest, (_, _) => true,
            maximumActivePlacementsPerZone: 2, maximumRegisteredZones: 2);
        DateTime now = DateTime.UtcNow;
        ZoneAdmissionCommitted2Packet forest1 = PacketForZone(1, forest), forest2 = PacketForZone(2, forest), forest3 = PacketForZone(3, forest);
        ZoneAdmissionCommitted2Packet desert1 = PacketForZone(4, desert), desert2 = PacketForZone(5, desert);

        Assert.True(runtime.TryReserveAccepted(forest1, forest));
        Assert.True(runtime.TryReserveAccepted(forest2, forest));
        Assert.False(runtime.TryReserveAccepted(forest3, forest));
        runtime.CancelReserved(forest2);
        Assert.True(runtime.TryReserveAccepted(forest3, forest));
        Assert.True(runtime.ActivateReserved(forest1, now));
        Assert.True(runtime.ActivateReserved(forest3, now));
        Assert.True(runtime.TryCommitAccepted(desert1, desert, now));
        Assert.True(runtime.TryCommitAccepted(desert2, desert, now));
        Assert.False(runtime.TryReserveAccepted(PacketForZone(6, coast), coast));
        Assert.Equal(4, runtime.ActiveAdmissionCount);
    }

    [Fact]
    public void ANewC2CannotOverwriteAnActivePlacementBeforeExactRetirement()
    {
        object peer = new(), registration = new();
        var authority = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        using var runtime = new GatewayZoneEventRuntime(_ => true, _ => authority, (_, _) => true,
            maximumActivePlacementsPerZone: 2);
        DateTime now = DateTime.UtcNow;
        ZoneAdmissionCommitted2Packet stable = Packet(1), old = Packet(2), replacement = old.Copy();
        replacement.SessionEpoch++;
        replacement.ConsumerEpoch++;
        replacement.ConsumerClaimId = Id(55);
        replacement.AdmissionAttemptId = Id(56);
        Assert.True(runtime.TryCommitAccepted(stable, authority, now));
        Assert.True(runtime.TryRetire(Receipt(stable), authority));
        Assert.True(runtime.TryCommitAccepted(old, authority, now));
        Assert.True(runtime.TryRetire(Receipt(old), authority));

        Assert.False(runtime.TryReserveAccepted(replacement, authority));
        Assert.True(runtime.HasActiveAdmission(old));
        Assert.True(runtime.TryRetireActive(old));
        Assert.True(runtime.TryReserveAccepted(replacement, authority));
        Assert.True(runtime.ActivateReserved(replacement, now));
        Assert.False(runtime.HasActiveAdmission(old));
        Assert.True(runtime.HasActiveAdmission(replacement));
        Assert.Equal(2, runtime.ActiveAdmissionCount);
    }

    [Fact]
    public void ReservationDoesNotSendBeforeAcceptedAndCanBeCancelledWithoutLosingTheAdmissionSlot()
    {
        object peer = new(), replacementPeer = new(), registration = new();
        var original = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        var replacement = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(replacementPeer, new object(), Guid.NewGuid(), 2, Id(1), 7, "forest", 2);
        GatewayZoneEventRuntime.GatewayZoneEventAuthority current = original; int sends = 0; long timestamp = 0;
        using var runtime = new GatewayZoneEventRuntime(value => value == original || value == replacement, _ => current, (_, _) => { sends++; return true; }, () => timestamp);
        DateTime now = DateTime.UtcNow; ZoneAdmissionCommitted2Packet packet = Packet();

        Assert.True(runtime.TryReserveAccepted(packet, original));
        Assert.Equal(0, runtime.PendingCommitCount); Assert.Equal(1, runtime.ReservedCommitCount);
        runtime.Tick(now); Assert.Equal(0, sends);
        // A same frozen tuple from a replacement registration is idempotent; it cannot replace its C2 fields.
        Assert.True(runtime.TryReserveAccepted(packet.Copy(), replacement));
        runtime.CancelReserved(packet); Assert.Equal(0, runtime.ReservedCommitCount);

        Assert.True(runtime.TryReserveAccepted(packet, original));
        Assert.True(runtime.IsReservedCurrent(packet, original));
        Assert.True(runtime.ActivateReserved(packet, now));
        Assert.Equal(1, runtime.PendingCommitCount); Assert.Equal(0, runtime.ReservedCommitCount);
        runtime.Tick(now); Assert.Equal(1, sends);
    }

    [Fact]
    public void NoCurrentQueueFailureClockRollbackAndReconnectAreBoundedAndBecomeImmediatelyEligible()
    {
        object peer = new();
        var origin = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, new object(), Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        GatewayZoneEventRuntime.GatewayZoneEventAuthority? current = null; int resolves = 0, sends = 0; long timestamp = 0;
        using var runtime = new GatewayZoneEventRuntime(value => value == origin, _ => { resolves++; return current; }, (_, _) => { sends++; return false; }, () => timestamp);
        DateTime now = DateTime.UtcNow; ZoneAdmissionCommitted2Packet packet = Packet();
        Assert.True(runtime.TryCommitAccepted(packet, origin, now));

        runtime.Tick(now); Assert.Equal(1, resolves);
        timestamp = Ms(50); runtime.Tick(now.AddMilliseconds(50)); Assert.Equal(1, resolves);
        timestamp = Ms(100); runtime.Tick(now.AddMilliseconds(100)); Assert.Equal(2, resolves);
        runtime.Tick(now.AddHours(-1)); Assert.Equal(2, resolves); // UTC rollback cannot create a per-tick loop
        current = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(new object(), new object(), Guid.NewGuid(), 2, Id(1), 7, "forest", 2);
        runtime.NotifyCurrentRegistration(Id(1), "forest", 7, now.AddMilliseconds(101));
        runtime.Tick(now.AddMilliseconds(101)); Assert.Equal(1, sends);
        timestamp = Ms(150); runtime.Tick(now.AddMilliseconds(150)); Assert.Equal(1, sends);
    }

    [Fact]
    public void ReconnectResolvesTheSameFrozenTupleToTheNewCurrentPeerOnly()
    {
        var old = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(new object(), new object(), Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        var replacement = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(new object(), new object(), Guid.NewGuid(), 2, Id(1), 7, "forest", 2);
        GatewayZoneEventRuntime.GatewayZoneEventAuthority current = old; var sends = new List<GatewayZoneEventRuntime.GatewayZoneEventAuthority>(); long timestamp = 0;
        using var runtime = new GatewayZoneEventRuntime(value => value == old, _ => current, (target, _) => { sends.Add(target); return true; }, () => timestamp);
        DateTime now = DateTime.UtcNow; ZoneAdmissionCommitted2Packet packet = Packet();
        Assert.True(runtime.TryCommitAccepted(packet, old, now)); runtime.Tick(now); Assert.Equal(old, Assert.Single(sends));
        current = replacement; timestamp = Ms(100); runtime.Tick(now.AddMilliseconds(100)); Assert.Equal(replacement, sends.Last());
        Assert.False(runtime.TryRetire(Receipt(packet), old)); Assert.True(runtime.TryRetire(Receipt(packet), replacement));
    }

    [Fact]
    public void RetryCadenceUsesMonotonicTimeThroughTheTwoSecondCap()
    {
        object peer = new(), registration = new(); long timestamp = 0; int sends = 0;
        var authority = new GatewayZoneEventRuntime.GatewayZoneEventAuthority(peer, registration, Guid.NewGuid(), 1, Id(1), 7, "forest", 2);
        using var runtime = new GatewayZoneEventRuntime(_ => true, _ => authority, (_, _) => { sends++; return false; }, () => timestamp);
        DateTime utc = DateTime.UtcNow; ZoneAdmissionCommitted2Packet packet = Packet();
        Assert.True(runtime.TryCommitAccepted(packet, authority, utc));
        runtime.Tick(utc); Assert.Equal(1, sends);
        timestamp = Ms(99); runtime.Tick(utc.AddHours(-1)); Assert.Equal(1, sends);
        timestamp = Ms(100); runtime.Tick(utc.AddHours(-1)); Assert.Equal(2, sends);
        timestamp = Ms(300); runtime.Tick(utc.AddHours(-2)); Assert.Equal(3, sends);
        timestamp = Ms(700); runtime.Tick(utc.AddHours(-3)); Assert.Equal(4, sends);
        timestamp = Ms(1500); runtime.Tick(utc.AddHours(-4)); Assert.Equal(5, sends);
        timestamp = Ms(3100); runtime.Tick(utc.AddHours(-5)); Assert.Equal(6, sends);
        timestamp = Ms(5099); runtime.Tick(utc.AddHours(-6)); Assert.Equal(6, sends);
        timestamp = Ms(5100); runtime.Tick(utc.AddHours(-6)); Assert.Equal(7, sends);
    }

    private static ZoneAdmissionCommitted2Packet Packet(int n = 1) => new() { SessionId = "s" + n, UserId = "alice", AuthSessionId = Id(2), SessionEpoch = 3, ConsumerEpoch = 4, ConsumerClaimId = Id(5), GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 6, PlacementId = Id(100 + n), ZoneId = Id(1), ZoneName = "forest", ZoneGeneration = 7, AdmissionAttemptId = Id(8), AdmissionPurpose = "Initial", TransferId = string.Empty };
    private static ZoneAdmissionCommitted2Packet PacketForZone(int n, GatewayZoneEventRuntime.GatewayZoneEventAuthority authority)
    {
        ZoneAdmissionCommitted2Packet packet = Packet(n);
        packet.ZoneId = authority.ZoneManagerId;
        packet.ZoneName = authority.ZoneName;
        packet.ZoneGeneration = authority.ZoneGeneration;
        return packet;
    }
    private static ZoneAdmissionCommittedReceipt2Packet Receipt(ZoneAdmissionCommitted2Packet value) => new() { SessionId = value.SessionId, UserId = value.UserId, AuthSessionId = value.AuthSessionId, SessionEpoch = value.SessionEpoch, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId, GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken, PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName, ZoneGeneration = value.ZoneGeneration, AdmissionAttemptId = value.AdmissionAttemptId, AdmissionPurpose = value.AdmissionPurpose, TransferId = value.TransferId };
    private static long Ms(long milliseconds) => checked(Stopwatch.Frequency * milliseconds / 1000L);
    private static string Id(int value) => $"00000000-0000-0000-0000-{value:000000000000}";
}
