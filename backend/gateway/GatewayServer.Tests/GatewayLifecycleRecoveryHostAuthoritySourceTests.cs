using System.Runtime.CompilerServices;
using GatewayServer;
using LiteNetLib;
using Xunit;

public sealed class GatewayLifecycleRecoveryHostAuthoritySourceTests
{
    private static readonly DateTime Now = new(2026, 9, 13, 9, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private const string Gateway = "gateway-a";

    [Fact]
    public void RegistrationIsCapturedFromTheFrozenZoneConnectionAndStopsBeingCurrentWhenReplaced()
    {
        NetPeer peer = Peer();
        ZoneConnection zone = Zone(peer, attempt: 1);
        ZoneConnection? current = zone;
        var source = new GatewayLifecycleRecoveryHostAuthoritySource(p => ReferenceEquals(p, peer) ? current : null,
            new InMemorySessionOwnershipStore(), Gateway, Lease, () => Now);

        Assert.True(source.TryCaptureCurrentRegistration(peer, out GatewayLifecycleRecoveryZoneRegistration registration));
        Assert.Equal(zone.ZoneId, registration.NumericZoneId);
        Assert.Equal(zone.ZoneManagerId, registration.ZoneId);
        Assert.Equal(zone.ZoneName, registration.ZoneName);
        Assert.Equal(zone.ZoneGeneration, registration.ZoneGeneration);
        Assert.Equal(zone.RegistrationReference.ToString("D"), registration.RegistrationReference);
        Assert.Equal(1, registration.ConnectionAttempt);
        Assert.Equal(zone.HostGeneration, registration.GatewayHostGeneration);
        Assert.True(source.IsCurrentRegistration(registration));
        Assert.False(source.TryCaptureCurrentRegistration(Peer(), out _), "an unregistered peer has no registration");

        // The same peer re-registers with a new attempt: the old frozen registration is no longer current.
        current = Zone(peer, attempt: 2);
        Assert.False(source.IsCurrentRegistration(registration));
        Assert.True(source.TryCaptureCurrentRegistration(peer, out GatewayLifecycleRecoveryZoneRegistration replaced));
        Assert.Equal(2, replaced.ConnectionAttempt);
        current = null;
        Assert.False(source.IsCurrentRegistration(replaced), "a dropped registration is never current");
    }

    [Fact]
    public void RoutingOwnerIsAcquiredUnderTheAuthSessionAndRenewedOnlyForTheExactLiveFence()
    {
        var owners = new InMemorySessionOwnershipStore();
        var source = new GatewayLifecycleRecoveryHostAuthoritySource(_ => null, owners, Gateway, Lease, () => Now);
        const string authSession = "auth-session-1";

        Assert.True(source.TryAcquireRoutingOwner(authSession, 7, out GatewayLifecycleRecoveryRoutingOwner owner));
        Assert.Equal(Gateway, owner.GatewayInstanceId);
        Assert.True(owner.FencingToken > 0);
        Assert.True(source.IsCurrentRoutingOwner(authSession, owner));
        // Every packet of one attempt re-resolves the owner: a live ownership of this Gateway keeps its fence.
        Assert.True(source.TryAcquireRoutingOwner(authSession, 7, out GatewayLifecycleRecoveryRoutingOwner again));
        Assert.Equal(owner, again);
        Assert.True(source.IsCurrentRoutingOwner(authSession, owner));
        Assert.False(source.IsCurrentRoutingOwner(authSession, owner with { FencingToken = owner.FencingToken + 1 }), "a foreign fence cannot be renewed");
        Assert.False(source.IsCurrentRoutingOwner(authSession, owner with { GatewayInstanceId = "gateway-b" }), "only this Gateway's own ownership is renewed");
        Assert.False(source.TryAcquireRoutingOwner(string.Empty, 7, out _));
        Assert.False(source.TryAcquireRoutingOwner(authSession, 0, out _));

        // Another Gateway holds a live lease for a different auth session: acquisition fails without touching it.
        Assert.True(owners.TryAcquire("auth-session-2", "gateway-b", 7, Now, Lease, out SessionOwnership foreign));
        Assert.False(source.TryAcquireRoutingOwner("auth-session-2", 7, out _));
        Assert.False(source.IsCurrentRoutingOwner("auth-session-2", new GatewayLifecycleRecoveryRoutingOwner(Gateway, foreign.FencingToken)));

        // Renewal preserves the stored routing Zone even after the same session's normal path moved it.
        Assert.True(owners.TryRenew(authSession, Gateway, owner.FencingToken, 9, Now, Lease, out SessionOwnership moved));
        Assert.Equal(9, moved.ZoneId);
        Assert.True(source.IsCurrentRoutingOwner(authSession, owner));
        Assert.Equal(SessionOwnershipStatus.OwnedBySelf, owners.Lookup(authSession, Gateway, Now).Status);
        Assert.Equal(9, owners.Lookup(authSession, Gateway, Now).Ownership.ZoneId);
    }

    [Fact]
    public void RecoveryLeaseGateRejectsExpiredOrNonRecoveryShapes()
    {
        var source = new GatewayLifecycleRecoveryHostAuthoritySource(_ => null, new InMemorySessionOwnershipStore(), Gateway, Lease, () => Now);
        long later = new DateTimeOffset(Now.AddMinutes(1)).ToUnixTimeMilliseconds();
        var lease = new GatewayLifecycleRecoveryLease("holder", "request", Guid.NewGuid().ToString("D"), 3, "user", 2,
            Guid.NewGuid().ToString("D"), "Recovery", 5, later);
        Assert.True(source.IsCurrentRecoveryLease(lease));
        Assert.False(source.IsCurrentRecoveryLease(lease with { Mode = "Active" }));
        Assert.False(source.IsCurrentRecoveryLease(lease with { ExpiresUnixMilliseconds = new DateTimeOffset(Now).ToUnixTimeMilliseconds() }));
        Assert.False(source.IsCurrentRecoveryLease(lease with { FencingToken = 0 }));
        Assert.False(source.IsCurrentRecoveryLease(lease with { HolderId = " " }));
    }

    private static NetPeer Peer() => (NetPeer)RuntimeHelpers.GetUninitializedObject(typeof(NetPeer));

    private static ZoneConnection Zone(NetPeer peer, long attempt) => new()
    {
        ZoneId = 7, ZoneManagerId = "33333333-3333-3333-3333-333333333333", ZoneGeneration = 4, ZoneName = "Zone_Recovery",
        Peer = peer, ConnectionAttempt = attempt, RegistrationReference = Guid.NewGuid(), HostGeneration = 1, RegistrationIsCurrent = 1,
    };
}
