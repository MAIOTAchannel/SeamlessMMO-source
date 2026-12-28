using System;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public sealed class GameplayParticleCorrelationTests
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [TestCase(8L, 12L)]
    [TestCase(9L, 11L)]
    public void OldGatherTerminal_DoesNotCompleteOrDecorateNewRequest(long oldEpoch, long oldSequence)
    {
        GameObject host = new("GatherCorrelationTest");
        host.SetActive(false);
        GameObject target = new("GatherTarget");
        try
        {
            WorldInteractionPresenter presenter = host.AddComponent<WorldInteractionPresenter>();
            Type pendingType = typeof(WorldInteractionPresenter).GetNestedType("PendingGatherParticle", BindingFlags.NonPublic);
            object pending = Activator.CreateInstance(pendingType, true);
            pendingType.GetField("Target").SetValue(pending, target.transform);
            pendingType.GetField("SceneHandle").SetValue(pending, (int)target.scene.handle);
            pendingType.GetField("CommandEpoch").SetValue(pending, 9L);
            pendingType.GetField("RequestedSequence").SetValue(pending, 12L);
            typeof(WorldInteractionPresenter).GetField("_pendingGatherParticle", PrivateInstance).SetValue(presenter, pending);
            typeof(WorldInteractionPresenter).GetField("_gathering", PrivateInstance).SetValue(presenter, true);
            MethodInfo complete = typeof(WorldInteractionPresenter).GetMethod("OnGatherCompleted", PrivateInstance);
            complete.Invoke(presenter, new object[] { new ClientGatherResultView { IsCanonicalV2 = true, Recorded = true, Outcome = "Ok", CommandEpoch = oldEpoch, RequestedSequence = oldSequence } });
            Assert.That(typeof(WorldInteractionPresenter).GetField("_gathering", PrivateInstance).GetValue(presenter), Is.True);
            Assert.That(typeof(WorldInteractionPresenter).GetField("_pendingGatherParticle", PrivateInstance).GetValue(presenter), Is.SameAs(pending));
            complete.Invoke(presenter, new object[] { new ClientGatherResultView { IsCanonicalV2 = true, Recorded = true, Outcome = "Ok", CommandEpoch = 9, RequestedSequence = 12 } });
            Assert.That(typeof(WorldInteractionPresenter).GetField("_gathering", PrivateInstance).GetValue(presenter), Is.False);
            Assert.That(typeof(WorldInteractionPresenter).GetField("_pendingGatherParticle", PrivateInstance).GetValue(presenter), Is.Null);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(host);
            UnityEngine.Object.DestroyImmediate(target);
            GameplayParticleRuntime.ClearAll();
        }
    }

    [Test]
    public void GatherView_CarriesValidatedCommandIdentityWithoutInventingMaterial()
    {
        GameObject host = new("GatherViewTest");
        host.SetActive(false);
        try
        {
            ClientInventorySystem inventory = host.AddComponent<ClientInventorySystem>();
            ClientGatherResultView observed = null;
            inventory.GatherCompleted += result => observed = result;
            var command = new ClientProgressPendingCommand(default, "Gather", new ClientProgressCommandMetadata(2, 9, 12, 3), Array.Empty<byte>());
            typeof(ClientInventorySystem).GetMethod("OnProgressCommandCompleted", PrivateInstance).Invoke(inventory,
                new object[] { command, new ProgressTerminalPacket { Recorded = true, Outcome = "Ok" } });
            Assert.That(observed.CommandEpoch, Is.EqualTo(9));
            Assert.That(observed.RequestedSequence, Is.EqualTo(12));
            Assert.That(observed.MaterialId, Is.Empty);
            Assert.That(observed.QuantityKnown, Is.False);
            Assert.That(observed.IsGranted, Is.True);
        }
        finally { UnityEngine.Object.DestroyImmediate(host); }
    }
}
