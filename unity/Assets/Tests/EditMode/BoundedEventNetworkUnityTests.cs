using System;
using System.Reflection;
using LiteNetLib;
using NUnit.Framework;
using Seamless.Networking;
using UnityEngine;

[TestFixture]
public sealed class BoundedEventNetworkUnityTests
{
    private const string CapacityVariable = "ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS";
    private const string CurrentGatewayPeersVariable = "ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS";
    private string _originalCapacity;
    private string _originalCurrentGatewayPeers;

    [SetUp]
    public void SetUp()
    {
        _originalCapacity = Environment.GetEnvironmentVariable(CapacityVariable);
        _originalCurrentGatewayPeers = Environment.GetEnvironmentVariable(CurrentGatewayPeersVariable);
        Environment.SetEnvironmentVariable(CurrentGatewayPeersVariable, "2");
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(CapacityVariable, _originalCapacity);
        Environment.SetEnvironmentVariable(CurrentGatewayPeersVariable, _originalCurrentGatewayPeers);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("0")]
    [TestCase("invalid")]
    public void RemoteOutboxRequiresPositiveEnvironmentCapacity(string configured)
    {
        Environment.SetEnvironmentVariable(CapacityVariable, configured);
        var manager = new NetManager(new EventBasedNetListener());
        GameObject owner = new("Bounded event missing capacity");
        owner.SetActive(false);
        try
        {
            GatewayConnector connector = owner.AddComponent<GatewayConnector>();
            SetField(connector, "zoneOutboxMaximumPendingEvents", 1);

            Assert.Throws<InvalidOperationException>(() => connector.TryConfigureBoundedEventNetwork(manager, out _));
        }
        finally { manager.Stop(); UnityEngine.Object.DestroyImmediate(owner); }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("0")]
    [TestCase("invalid")]
    public void RemoteOutboxRequiresPositiveCurrentGatewayPeerCapacity(string configured)
    {
        Environment.SetEnvironmentVariable(CapacityVariable, "2");
        Environment.SetEnvironmentVariable(CurrentGatewayPeersVariable, configured);
        var manager = new NetManager(new EventBasedNetListener());
        GameObject owner = new("Bounded event missing peer capacity");
        owner.SetActive(false);
        try
        {
            GatewayConnector connector = owner.AddComponent<GatewayConnector>();
            SetField(connector, "zoneOutboxMaximumPendingEvents", 1);

            Assert.Throws<InvalidOperationException>(() => connector.TryConfigureBoundedEventNetwork(manager, out _));
        }
        finally { manager.Stop(); UnityEngine.Object.DestroyImmediate(owner); }
    }

    [Test]
    public void EnvironmentCapacityIsTheSingleSourceAndSerializedValueMustMatch()
    {
        Environment.SetEnvironmentVariable(CapacityVariable, "2");
        var firstManager = new NetManager(new EventBasedNetListener());
        GameObject firstOwner = new("Bounded event mismatched capacity");
        firstOwner.SetActive(false);
        try
        {
            GatewayConnector first = firstOwner.AddComponent<GatewayConnector>();
            SetField(first, "zoneOutboxMaximumPendingEvents", 1);
            SetField(first, "zoneOutboxMaximumActivePlacements", 1);
            Assert.Throws<InvalidOperationException>(() => first.TryConfigureBoundedEventNetwork(firstManager, out _));
        }
        finally { firstManager.Stop(); UnityEngine.Object.DestroyImmediate(firstOwner); }

        var secondManager = new NetManager(new EventBasedNetListener());
        GameObject secondOwner = new("Bounded event exact capacity");
        secondOwner.SetActive(false);
        try
        {
            GatewayConnector second = secondOwner.AddComponent<GatewayConnector>();
            SetField(second, "zoneOutboxMaximumPendingEvents", 1);
            SetField(second, "zoneOutboxMaximumActivePlacements", 2);

            Assert.IsTrue(second.TryConfigureBoundedEventNetwork(secondManager, out LiteNetLib.Utils.NetPacketProcessor processor));
            Assert.IsNotNull(processor);
            var policy = (BoundedEventChannelPolicy)GetField(second, "_boundedEventNetworkPolicy");
            Assert.AreEqual(2, policy.Capacity.MaximumActivePlacements);
            Assert.AreEqual(2, policy.Capacity.MaximumCurrentPeers);
            Assert.AreEqual(4L * BoundedEventChannelCapacity.AssemblyReservationBytes, policy.Capacity.MaximumAssemblyBytes);
        }
        finally { secondManager.Stop(); UnityEngine.Object.DestroyImmediate(secondOwner); }
    }

    [Test]
    public void AggregateCapacityOverflowFailsClosed()
    {
        Environment.SetEnvironmentVariable(CapacityVariable, int.MaxValue.ToString());
        Environment.SetEnvironmentVariable(CurrentGatewayPeersVariable, "2");
        var manager = new NetManager(new EventBasedNetListener());
        GameObject owner = new("Bounded event overflowing capacity");
        owner.SetActive(false);
        try
        {
            GatewayConnector connector = owner.AddComponent<GatewayConnector>();
            SetField(connector, "zoneOutboxMaximumPendingEvents", 1);

            Assert.Throws<InvalidOperationException>(() => connector.TryConfigureBoundedEventNetwork(manager, out _));
        }
        finally { manager.Stop(); UnityEngine.Object.DestroyImmediate(owner); }
    }

    [Test]
    public void EnvironmentCapacityAcceptsOnlyTheUnsetSentinelOrAnExactSerializedValue()
    {
        Environment.SetEnvironmentVariable(CapacityVariable, "2");

        AssertCapacityConfiguration(0, true);
        AssertCapacityConfiguration(2, true);
        AssertCapacityConfiguration(1, false);
        AssertCapacityConfiguration(-1, false);
    }

    private static void AssertCapacityConfiguration(int serialized, bool expected)
    {
        var manager = new NetManager(new EventBasedNetListener());
        GameObject owner = new("Bounded event capacity boundary");
        owner.SetActive(false);
        try
        {
            GatewayConnector connector = owner.AddComponent<GatewayConnector>();
            SetField(connector, "zoneOutboxMaximumPendingEvents", 1);
            SetField(connector, "zoneOutboxMaximumActivePlacements", serialized);

            if (expected)
                Assert.IsTrue(connector.TryConfigureBoundedEventNetwork(manager, out _));
            else
                Assert.Throws<InvalidOperationException>(() => connector.TryConfigureBoundedEventNetwork(manager, out _));
        }
        finally { manager.Stop(); UnityEngine.Object.DestroyImmediate(owner); }
    }

    private static object GetField(object target, string name) => target.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?.GetValue(target);

    private static void SetField(object target, string name, object value) => target.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?.SetValue(target, value);
}
