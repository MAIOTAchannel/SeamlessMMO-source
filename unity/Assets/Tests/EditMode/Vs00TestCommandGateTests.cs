using NUnit.Framework;

public sealed class Vs00TestCommandGateTests
{
    [Test]
    public void DevelopmentSelfDeathCommand_IsUnreachableForReleaseBuild()
    {
        Assert.That(ServerCombatSystem.IsDevelopmentTestCommandAllowed(
            developmentOrEditor: false,
            explicitFlag: true,
            authenticatedSession: true), Is.False);
    }

    [Test]
    public void DevelopmentSelfDeathCommand_IsUnreachableWithoutExplicitStartupFlag()
    {
        Assert.That(ServerCombatSystem.IsDevelopmentTestCommandAllowed(
            developmentOrEditor: true,
            explicitFlag: false,
            authenticatedSession: true), Is.False);
    }

    [Test]
    public void DevelopmentSelfDeathCommand_IsUnreachableWithoutAuthenticatedSession()
    {
        Assert.That(ServerCombatSystem.IsDevelopmentTestCommandAllowed(
            developmentOrEditor: true,
            explicitFlag: true,
            authenticatedSession: false), Is.False);
    }

    [Test]
    public void DevelopmentSelfDeathCommand_RequiresEveryGate()
    {
        Assert.That(ServerCombatSystem.IsDevelopmentTestCommandAllowed(
            developmentOrEditor: true,
            explicitFlag: true,
            authenticatedSession: true), Is.True);
    }

    [Test]
    public void DevelopmentCommand_RejectsDirectOrUnauthenticatedZoneRequests()
    {
        Assert.That(GatewayConnector.IsDevelopmentCommandBoundToAuthenticatedCurrentEntity(
            gatewayAuthenticated: false, sessionAuthenticated: true,
            requestedEntityId: 10, currentEntityId: 10, sessionIdMatches: true), Is.False,
            "direct Zone packet must not be accepted.");
        Assert.That(GatewayConnector.IsDevelopmentCommandBoundToAuthenticatedCurrentEntity(
            gatewayAuthenticated: true, sessionAuthenticated: false,
            requestedEntityId: 10, currentEntityId: 10, sessionIdMatches: true), Is.False,
            "unauthenticated packet must not be accepted.");
    }

    [Test]
    public void DevelopmentCommand_AllowsAuthenticatedUserAForA_ButRejectsAForBOrPreviousEntity()
    {
        Assert.That(GatewayConnector.IsDevelopmentCommandBoundToAuthenticatedCurrentEntity(
            gatewayAuthenticated: true, sessionAuthenticated: true,
            requestedEntityId: 10, currentEntityId: 10, sessionIdMatches: true), Is.True,
            "authenticated A -> A must be accepted even while another user is connected.");
        Assert.That(GatewayConnector.IsDevelopmentCommandBoundToAuthenticatedCurrentEntity(
            gatewayAuthenticated: true, sessionAuthenticated: true,
            requestedEntityId: 11, currentEntityId: 10, sessionIdMatches: true), Is.False,
            "A -> B / previous entity must be rejected.");
        Assert.That(GatewayConnector.IsDevelopmentCommandBoundToAuthenticatedCurrentEntity(
            gatewayAuthenticated: true, sessionAuthenticated: true,
            requestedEntityId: 10, currentEntityId: 10, sessionIdMatches: false), Is.False,
            "old or mismatched session entity must be rejected.");
    }

    [Test]
    public void RespawnTransitionTracker_CountsRecoveryAfterReDeathInsideClientPositionGrace()
    {
        var tracker = new Vs00RespawnTransitionTracker();

        tracker.Observe(deadOrPending: true, elapsedSeconds: 0.10f);
        tracker.Observe(deadOrPending: false, elapsedSeconds: 3.05f);
        tracker.Observe(deadOrPending: true, elapsedSeconds: 3.15f);
        tracker.Observe(deadOrPending: false, elapsedSeconds: 3.25f);

        Assert.That(tracker.TransitionCount, Is.EqualTo(2),
            "A re-death/recovery during the 0.35 second client-position grace must invalidate exact-one.");
        Assert.That(tracker.FirstActiveTransitionElapsedSeconds, Is.EqualTo(3.05f),
            "The first active edge must remain the timing measurement.");
    }
}
