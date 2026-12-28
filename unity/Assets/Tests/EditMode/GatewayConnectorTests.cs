using NUnit.Framework;
using UnityEngine;

[TestFixture]
public class GatewayConnectorTests
{
    [Test]
    public void ResolveJoinSpawnPosition_UsesConfiguredRespawnForInitialJoin()
    {
        Vector3 configured = new(14f, 2f, -195f);

        Vector3 actual = GatewayConnector.ResolveJoinSpawnPosition(
            isZoneTransfer: false,
            transferSpawnPosition: new Vector3(99f, 9f, 99f),
            configuredRespawnPosition: configured);

        Assert.That(actual, Is.EqualTo(configured));
    }

    [Test]
    public void ResolveJoinSpawnPosition_PreservesGatewayPositionForZoneTransfer()
    {
        Vector3 transfer = new(-20f, 3f, 45f);

        Vector3 actual = GatewayConnector.ResolveJoinSpawnPosition(
            isZoneTransfer: true,
            transferSpawnPosition: transfer,
            configuredRespawnPosition: new Vector3(14f, 2f, -195f));

        Assert.That(actual, Is.EqualTo(transfer));
    }

    [Test]
    public void ResolveRespawnMaxHealth_PreservesTheDerivedMaximum()
    {
        Assert.That(GatewayConnector.ResolveRespawnMaxHealth(currentMaxHealth: 140, configuredMaxHealth: 100), Is.EqualTo(140));
        Assert.That(GatewayConnector.ResolveRespawnMaxHealth(currentMaxHealth: 0, configuredMaxHealth: 100), Is.EqualTo(100));
    }
}
