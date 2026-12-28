using NetworkPackets.Combat;
using NUnit.Framework;

[TestFixture]
public sealed class Vs10AdventureAcceptanceRunnerTests
{
    [Test]
    public void GuardianDamageFilter_IgnoresUnrelatedAttackerForTheLocalPlayer()
    {
        var unrelatedDamage = new EntityDamagedPacket
        {
            EntityId = 101,
            AttackerEntityId = 202,
            Amount = 4,
        };
        var guardianDamage = new EntityDamagedPacket
        {
            EntityId = 101,
            AttackerEntityId = 303,
            Amount = 18,
        };

        Assert.That(Vs10AdventureAcceptanceRunner.IsGuardianDamageForLocalEntity(
            unrelatedDamage, localEntityId: 101, guardianEntityId: 303), Is.False);
        Assert.That(Vs10AdventureAcceptanceRunner.IsGuardianDamageForLocalEntity(
            guardianDamage, localEntityId: 101, guardianEntityId: 303), Is.True);
    }

    [Test]
    public void GuardianDodgeSchedule_UsesTelegraphRemainingTimeWithoutDelayingPastRelease()
    {
        Assert.That(Vs10AdventureAcceptanceRunner.CalculateGuardianDodgeDueAt(10f, 1f),
            Is.EqualTo(10.88f).Within(0.001f));
        Assert.That(Vs10AdventureAcceptanceRunner.CalculateGuardianDodgeDueAt(10f, 0.05f),
            Is.EqualTo(10f).Within(0.001f));
    }

    [Test]
    public void GuardianHealGate_UsesAuthoritativeHealthThresholdAndNeverTargetsDeadState()
    {
        Assert.That(Vs10AdventureAcceptanceRunner.ShouldRequestGuardianHeal(70, 100), Is.True);
        Assert.That(Vs10AdventureAcceptanceRunner.ShouldRequestGuardianHeal(71, 100), Is.False);
        Assert.That(Vs10AdventureAcceptanceRunner.ShouldRequestGuardianHeal(0, 100), Is.False);
    }

    [Test]
    public void SurveyRouteSkip_OnlyAllowsStalledIntermediateWaypointInsideBoundedDistance()
    {
        Assert.That(Vs10AdventureAcceptanceRunner.CanSkipStalledIntermediateSurveyWaypoint(
            waypointIndex: 49, waypointCount: 65, hasNavigationTarget: true, remainingDistance: 4.749f,
            progressAgeSeconds: 2f), Is.True);
        Assert.That(Vs10AdventureAcceptanceRunner.CanSkipStalledIntermediateSurveyWaypoint(
            waypointIndex: 64, waypointCount: 65, hasNavigationTarget: true, remainingDistance: 0.2f,
            progressAgeSeconds: 3f), Is.False);
        Assert.That(Vs10AdventureAcceptanceRunner.CanSkipStalledIntermediateSurveyWaypoint(
            waypointIndex: 49, waypointCount: 65, hasNavigationTarget: true, remainingDistance: 5.251f,
            progressAgeSeconds: 3f), Is.False);
        Assert.That(Vs10AdventureAcceptanceRunner.CanTakeSurveyRouteWaypointSkip(1), Is.True);
        Assert.That(Vs10AdventureAcceptanceRunner.CanTakeSurveyRouteWaypointSkip(2), Is.False);
    }

    [Test]
    public void GuardianRespawnDeadline_CanOnlyExtendOnceForDeadToActiveTransition()
    {
        Assert.That(Vs10AdventureAcceptanceRunner.CanExtendGuardianPhaseForRespawn(
            wasDead: true, isDead: false, alreadyExtended: false), Is.True);
        Assert.That(Vs10AdventureAcceptanceRunner.CanExtendGuardianPhaseForRespawn(
            wasDead: true, isDead: false, alreadyExtended: true), Is.False);
        Assert.That(Vs10AdventureAcceptanceRunner.CanExtendGuardianPhaseForRespawn(
            wasDead: false, isDead: false, alreadyExtended: false), Is.False);
    }
}
