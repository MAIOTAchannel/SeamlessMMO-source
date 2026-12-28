extern alias gatewayapp;

using Production = gatewayapp::GatewayServer;

namespace GatewayServer.Tests;

public sealed class GatewayFiniteIngressValidationTests
{
    public static IEnumerable<object[]> NonFinitePlayerStates() => NonFiniteStates(6);
    public static IEnumerable<object[]> NonFiniteNpcStates() => NonFiniteStates(7);
    public static IEnumerable<object[]> NonFiniteGhostStates() => NonFiniteStates(6);

    [Theory]
    [MemberData(nameof(NonFinitePlayerStates))]
    public void PlayerTransferState_RejectsEveryNonFiniteComponent(float[] state)
    {
        var packet = new gatewayapp::ZoneTransferRequestPacket
        {
            SpawnX = state[0], SpawnY = state[1], SpawnZ = state[2],
            VelocityX = state[3], VelocityY = state[4], VelocityZ = state[5],
        };
        Assert.False(Production.GateWayServer.HasFinitePlayerTransferState(packet));
    }

    [Theory]
    [MemberData(nameof(NonFiniteNpcStates))]
    public void NpcTransferState_RejectsEveryNonFiniteComponentIncludingLifetime(float[] state)
    {
        var packet = new gatewayapp::NpcTransferPacket
        {
            SpawnX = state[0], SpawnY = state[1], SpawnZ = state[2],
            VelocityX = state[3], VelocityY = state[4], VelocityZ = state[5], RemainingLifetimeSec = state[6],
        };
        Assert.False(Production.GateWayServer.HasFiniteNpcTransferState(packet));
    }

    [Theory]
    [MemberData(nameof(NonFiniteGhostStates))]
    public void GhostState_RejectsEveryNonFiniteComponent(float[] state)
    {
        var packet = new gatewayapp::EntityGhostUpdatePacket
        {
            X = state[0], Y = state[1], Z = state[2],
            VelocityX = state[3], VelocityY = state[4], VelocityZ = state[5],
        };
        Assert.False(Production.GateWayServer.HasFiniteGhostState(packet));
    }

    [Fact]
    public void NpcTransferState_AllowsTheDocumentedNegativeLifetimeSentinel()
    {
        var packet = new gatewayapp::NpcTransferPacket { RemainingLifetimeSec = -1f };
        Assert.True(Production.GateWayServer.HasFiniteNpcTransferState(packet));
    }

    private static IEnumerable<object[]> NonFiniteStates(int length)
    {
        foreach (int index in Enumerable.Range(0, length))
        foreach (float value in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            float[] state = new float[length];
            if (length == 7) state[6] = -1f;
            state[index] = value;
            yield return [state];
        }
    }
}
