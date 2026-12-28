extern alias gatewayapp;

using Production = gatewayapp::GatewayServer;

namespace GatewayServer.Tests;

public sealed class GatewayTransferStallDiagnosticTests
{
    [Fact]
    public void SamePhaseWarnsOnceAtTenSecondBoundaryWithoutIdentityData()
    {
        DateTime now = new(2026, 9, 21, 13, 0, 0, DateTimeKind.Utc);
        string observedPhase = string.Empty;
        DateTime phaseSince = DateTime.MinValue;
        bool emitted = false;

        Assert.False(TryBuild(71, 72, "Prepared", true, "None", now,
            ref observedPhase, ref phaseSince, ref emitted, out _));
        Assert.False(TryBuild(71, 72, "Prepared", true, "None", now.AddSeconds(9).AddMilliseconds(999),
            ref observedPhase, ref phaseSince, ref emitted, out _));
        Assert.True(TryBuild(71, 72, "Prepared", true, "None", now.AddSeconds(10),
            ref observedPhase, ref phaseSince, ref emitted, out string warning));
        Assert.Equal("[WARN] Remote transfer stalled: sourceZone=71, destinationZone=72, phase=Prepared, destinationReady=True.", warning);
        Assert.False(TryBuild(71, 72, "Prepared", true, "None", now.AddMinutes(1),
            ref observedPhase, ref phaseSince, ref emitted, out _));
    }

    [Fact]
    public void PhaseChangeStartsASeparateBoundedWarningWindow()
    {
        DateTime now = new(2026, 9, 21, 13, 0, 0, DateTimeKind.Utc);
        string observedPhase = "Prepared";
        DateTime phaseSince = now.AddSeconds(-10);
        bool emitted = true;

        Assert.False(TryBuild(3, 4, "HandoffSent", false, "None", now,
            ref observedPhase, ref phaseSince, ref emitted, out _));
        Assert.Equal("HandoffSent", observedPhase);
        Assert.False(emitted);
        Assert.True(TryBuild(3, 4, "HandoffSent", false, "None", now.AddSeconds(10),
            ref observedPhase, ref phaseSince, ref emitted, out string warning));
        Assert.Contains("sourceZone=3, destinationZone=4, phase=HandoffSent, destinationReady=False", warning);
    }

    [Fact]
    public void RecoveryWarningIncludesOnlyTheBoundedFailureReason()
    {
        DateTime now = new(2026, 9, 22, 1, 0, 0, DateTimeKind.Utc);
        string observedPhase = string.Empty;
        DateTime phaseSince = DateTime.MinValue;
        bool emitted = false;

        Assert.False(TryBuild(4, 2, "RecoveryRequired", true, "PlacementAdoptionRejected", now,
            ref observedPhase, ref phaseSince, ref emitted, out _));
        Assert.True(TryBuild(4, 2, "RecoveryRequired", true, "PlacementAdoptionRejected", now.AddSeconds(10),
            ref observedPhase, ref phaseSince, ref emitted, out string warning));
        Assert.Equal("[WARN] Remote transfer stalled: sourceZone=4, destinationZone=2, phase=RecoveryRequired, destinationReady=True, reason=PlacementAdoptionRejected.", warning);
    }

    private static bool TryBuild(
        int sourceZone, int destinationZone, string phase, bool ready, string recoveryReason, DateTime now,
        ref string observedPhase, ref DateTime phaseSince, ref bool emitted, out string warning)
        => Production.GateWayServer.TryBuildRemoteTransferStallWarning(
            sourceZone, destinationZone, phase, ready, recoveryReason, now,
            ref observedPhase, ref phaseSince, ref emitted, out warning);
}
