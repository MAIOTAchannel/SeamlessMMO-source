using NUnit.Framework;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>ゲームプレイの確定イベントから粒子座標へ渡す境界を固定する。</summary>
[TestFixture]
public sealed class GameplayParticleIntegrationTests
{
    [Test]
    public void ParticleQuality_IsThreeWayGraphicsPreferenceWithHighDefault()
    {
        ClientSettingDefinition definition = ClientSettingsCatalog.Get(ClientSettingId.ParticleQuality);

        Assert.That(definition.Category, Is.EqualTo(ClientSettingCategory.Graphics));
        Assert.That(definition.Choices, Is.EqualTo(new[] { "オフ", "低", "高" }));
        Assert.That(definition.DefaultValue, Is.EqualTo(2f));
    }

    [Test]
    public void ImpactSurface_UsesTargetSurfaceAndPointsOutTowardAttacker()
    {
        GameObject target = GameObject.CreatePrimitive(PrimitiveType.Cube);
        GameObject attacker = GameObject.CreatePrimitive(PrimitiveType.Cube);
        try
        {
            target.transform.position = Vector3.zero;
            attacker.transform.position = Vector3.left * 3f;
            Physics.SyncTransforms();

            Assert.That(ClientCombatSystem.TryResolveImpactSurface(target, attacker, out Vector3 position, out Vector3 normal), Is.True);
            Assert.That(position.x, Is.LessThan(-.45f));
            Assert.That(normal.x, Is.LessThan(-.9f));
        }
        finally
        {
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(attacker);
        }
    }

    [Test]
    public void GatherKinds_AreDerivedFromKnownNodeMetadata()
    {
        Assert.That(WorldInteractionPresenter.ResolveGatherParticleKind("iron-ore", string.Empty, string.Empty), Is.EqualTo(GameplayParticleKind.GatherOre));
        Assert.That(WorldInteractionPresenter.ResolveGatherParticleKind(string.Empty, "forest-tree", string.Empty), Is.EqualTo(GameplayParticleKind.GatherWood));
        Assert.That(WorldInteractionPresenter.ResolveGatherParticleKind("herb-patch", string.Empty, string.Empty), Is.EqualTo(GameplayParticleKind.GatherHerb));
    }

    [Test]
    public void ExactScenePath_ResolvesOnlyTheDeclaredHierarchy()
    {
        Scene scene = UnityEditor.SceneManagement.EditorSceneManager.NewPreviewScene();
        GameObject root = new("Root");
        GameObject child = new("Child");
        child.transform.SetParent(root.transform);
        SceneManager.MoveGameObjectToScene(root, scene);
        try
        {
            Assert.That(GameplayParticleWorldRuntime.FindExactPath(scene, "Root/Child"), Is.EqualTo(child.transform));
            Assert.That(GameplayParticleWorldRuntime.FindExactPath(scene, "Root/Missing"), Is.Null);
        }
        finally
        {
            Object.DestroyImmediate(root);
            UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void GroundProbe_UsesActualGroundHitAndSkipsAirborneEntity()
    {
        GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
        GameObject entity = new("Moving Entity");
        try
        {
            ground.transform.position = new Vector3(0f, -.5f, 0f);
            ground.transform.localScale = new Vector3(4f, 1f, 4f);
            entity.transform.position = Vector3.up * .2f;
            Physics.SyncTransforms();

            Assert.That(GameplayParticleEntityEmitter.TryResolveGround(entity.transform, out Vector3 position, out Vector3 normal, out bool water), Is.True);
            Assert.That(position.y, Is.EqualTo(0f).Within(.001f));
            Assert.That(normal, Is.EqualTo(Vector3.up));
            Assert.That(water, Is.False);

            entity.transform.position = Vector3.up * 4f;
            Physics.SyncTransforms();
            Assert.That(GameplayParticleEntityEmitter.TryResolveGround(entity.transform, out _, out _, out _), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(ground);
            Object.DestroyImmediate(entity);
        }
    }

    [Test]
    public void AdventureNonGatherCompletion_StillReleasesTheExistingInputGate()
    {
        GameObject host = new("Particle Adventure Completion");
        try
        {
            WorldInteractionPresenter presenter = host.AddComponent<WorldInteractionPresenter>();
            typeof(WorldInteractionPresenter).GetField("_gathering", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(presenter, true);

            typeof(WorldInteractionPresenter).GetMethod("OnAdventureOperationCompleted", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(presenter, new object[] { new AdventureOperationResultPacket { Succeeded = true, OperationSequence = 9 } });

            Assert.That(typeof(WorldInteractionPresenter).GetField("_gathering", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(presenter), Is.False);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }
}
