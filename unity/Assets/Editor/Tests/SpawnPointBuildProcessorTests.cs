using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Seamless.EditorTools;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public sealed class SpawnPointBuildProcessorTests
{
    private readonly List<Scene> _scenes = new();

    [TearDown]
    public void TearDown()
    {
        foreach (Scene scene in _scenes)
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }

        _scenes.Clear();
    }

    [Test]
    public void OnProcessScene_BakesMarkerIntoSystemsAndRuntimeConfigurationBeforeRemovingIt()
    {
        Scene scene = CreateScene();
        ServerMovementSystem firstSystem =
            CreateGameObject(scene, "FirstSystem").AddComponent<ServerMovementSystem>();
        ServerMovementSystem secondSystem =
            CreateGameObject(scene, "SecondSystem").AddComponent<ServerMovementSystem>();
        PlayerSpawnPoint spawnPoint = CreateSpawnPoint(
            scene,
            new Vector3(12f, 3f, -8f),
            -35f);

        new SpawnPointBuildProcessor().OnProcessScene(scene, null);

        Assert.IsTrue(spawnPoint == null);
        AssertBakedConfiguration(firstSystem, new Vector3(12f, 3f, -8f), -35f);
        AssertBakedConfiguration(secondSystem, new Vector3(12f, 3f, -8f), -35f);
        PlayerSpawnRuntimeConfiguration runtimeConfiguration =
            FindInScene<PlayerSpawnRuntimeConfiguration>(scene).Single();
        Assert.IsTrue(runtimeConfiguration.TryGet(out Vector3 position, out float threshold));
        Assert.AreEqual(new Vector3(12f, 3f, -8f), position);
        Assert.AreEqual(-35f, threshold);
    }

    [Test]
    public void OnProcessScene_ClientSceneWithoutServer_CreatesRuntimeConfiguration()
    {
        Scene scene = CreateScene();
        PlayerSpawnPoint spawnPoint = CreateSpawnPoint(scene, new Vector3(2f, 4f, 6f), -50f);

        new SpawnPointBuildProcessor().OnProcessScene(scene, null);

        Assert.IsTrue(spawnPoint == null);
        PlayerSpawnRuntimeConfiguration configuration =
            FindInScene<PlayerSpawnRuntimeConfiguration>(scene).Single();
        Assert.IsTrue(configuration.TryGet(out Vector3 position, out float threshold));
        Assert.AreEqual(new Vector3(2f, 4f, 6f), position);
        Assert.AreEqual(-50f, threshold);
    }

    [Test]
    public void OnProcessScene_WhenMarkersAreDuplicated_FailsBeforeDeletingEitherMarker()
    {
        Scene scene = CreateScene();
        PlayerSpawnPoint first = CreateSpawnPoint(scene, Vector3.one, -20f);
        PlayerSpawnPoint second = CreateSpawnPoint(scene, Vector3.zero, -30f);

        Assert.Throws<BuildFailedException>(
            () => new SpawnPointBuildProcessor().OnProcessScene(scene, null));

        Assert.IsTrue(first != null);
        Assert.IsTrue(second != null);
        Assert.IsEmpty(FindInScene<PlayerSpawnRuntimeConfiguration>(scene));
    }

    [Test]
    public void OnProcessScene_WhenThresholdIsInvalid_DoesNotMutateMarkerSystemOrRuntimeConfiguration()
    {
        Scene scene = CreateScene();
        ServerMovementSystem system =
            CreateGameObject(scene, "System").AddComponent<ServerMovementSystem>();
        var serializedSystem = new SerializedObject(system);
        Vector3 originalBakedPosition = new(9f, 8f, 7f);
        serializedSystem.FindProperty("_bakedSpawnPosition").vector3Value = originalBakedPosition;
        serializedSystem.FindProperty("_fallThresholdY").floatValue = -30f;
        serializedSystem.FindProperty("_hasBakedSpawnPosition").boolValue = true;
        serializedSystem.ApplyModifiedPropertiesWithoutUndo();
        PlayerSpawnPoint marker = CreateSpawnPoint(scene, Vector3.zero, 10f);
        PlayerSpawnRuntimeConfiguration runtimeConfiguration =
            CreateGameObject(scene, "ExistingRuntimeConfiguration")
                .AddComponent<PlayerSpawnRuntimeConfiguration>();
        Vector3 originalRuntimePosition = new(4f, 5f, 6f);
        runtimeConfiguration.Configure(originalRuntimePosition, -40f);

        Assert.Throws<BuildFailedException>(
            () => new SpawnPointBuildProcessor().OnProcessScene(scene, null));

        Assert.IsTrue(marker != null);
        serializedSystem.Update();
        Assert.AreEqual(
            originalBakedPosition,
            serializedSystem.FindProperty("_bakedSpawnPosition").vector3Value);
        Assert.AreEqual(-30f, serializedSystem.FindProperty("_fallThresholdY").floatValue);
        Assert.IsTrue(serializedSystem.FindProperty("_hasBakedSpawnPosition").boolValue);
        Assert.IsTrue(runtimeConfiguration.TryGet(out Vector3 runtimePosition, out float threshold));
        Assert.AreEqual(originalRuntimePosition, runtimePosition);
        Assert.AreEqual(-40f, threshold);
    }

    [Test]
    public void OnProcessScene_WhenSpawnPointContainsSystem_FailsBeforeDeletingMarker()
    {
        Scene scene = CreateScene();
        PlayerSpawnPoint spawnPoint = CreateSpawnPoint(scene, Vector3.zero, -20f);
        GameObject systemObject = new("ContainedSystem");
        SceneManager.MoveGameObjectToScene(systemObject, scene);
        systemObject.transform.SetParent(spawnPoint.transform);
        ServerMovementSystem system = systemObject.AddComponent<ServerMovementSystem>();

        Assert.Throws<BuildFailedException>(
            () => new SpawnPointBuildProcessor().OnProcessScene(scene, null));
        Assert.IsTrue(spawnPoint != null);
        Assert.IsTrue(system != null);
    }

    [Test]
    public void OnProcessScene_WhenSystemReferencesAnotherScene_FailsBeforeDeletingLocalMarker()
    {
        Scene scene = CreateScene();
        Scene otherScene = CreateScene();
        ServerMovementSystem system =
            CreateGameObject(scene, "System").AddComponent<ServerMovementSystem>();
        PlayerSpawnPoint localSpawnPoint = CreateSpawnPoint(scene, Vector3.zero, -20f);
        PlayerSpawnPoint externalSpawnPoint = CreateSpawnPoint(otherScene, Vector3.one, -30f);
        system.AssignSpawnPointForEditor(externalSpawnPoint);

        Assert.Throws<BuildFailedException>(
            () => new SpawnPointBuildProcessor().OnProcessScene(scene, null));

        Assert.IsTrue(localSpawnPoint != null);
        Assert.IsTrue(externalSpawnPoint != null);
    }

    [Test]
    public void OnProcessScene_WhenMarkerIsUnset_ClearsStaleSystemConfiguration()
    {
        Scene scene = CreateScene();
        ServerMovementSystem system =
            CreateGameObject(scene, "SystemWithoutSpawnPoint").AddComponent<ServerMovementSystem>();
        var serializedSystem = new SerializedObject(system);
        serializedSystem.FindProperty("_bakedSpawnPosition").vector3Value = Vector3.one;
        serializedSystem.FindProperty("_hasBakedSpawnPosition").boolValue = true;
        serializedSystem.ApplyModifiedPropertiesWithoutUndo();

        new SpawnPointBuildProcessor().OnProcessScene(scene, null);

        serializedSystem.Update();
        Assert.IsFalse(serializedSystem.FindProperty("_hasBakedSpawnPosition").boolValue);
        Assert.AreEqual(Vector3.zero, serializedSystem.FindProperty("_bakedSpawnPosition").vector3Value);
    }

    private Scene CreateScene()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        _scenes.Add(scene);
        return scene;
    }

    private static GameObject CreateGameObject(Scene scene, string name)
    {
        var obj = new GameObject(name);
        SceneManager.MoveGameObjectToScene(obj, scene);
        return obj;
    }

    private static PlayerSpawnPoint CreateSpawnPoint(
        Scene scene,
        Vector3 position,
        float fallThresholdY)
    {
        GameObject obj = CreateGameObject(scene, "PlayerSpawnPoint");
        obj.transform.position = position;
        PlayerSpawnPoint spawnPoint = obj.AddComponent<PlayerSpawnPoint>();
        var serializedSpawnPoint = new SerializedObject(spawnPoint);
        serializedSpawnPoint.FindProperty("_fallThresholdY").floatValue = fallThresholdY;
        serializedSpawnPoint.ApplyModifiedPropertiesWithoutUndo();
        return spawnPoint;
    }

    private static List<T> FindInScene<T>(Scene scene) where T : Component
    {
        return scene.GetRootGameObjects()
            .SelectMany(root => root.GetComponentsInChildren<T>(true))
            .ToList();
    }

    private static void AssertBakedConfiguration(
        ServerMovementSystem system,
        Vector3 expectedPosition,
        float expectedThreshold)
    {
        var serializedSystem = new SerializedObject(system);
        Assert.IsTrue(serializedSystem.FindProperty("_hasBakedSpawnPosition").boolValue);
        Assert.AreEqual(
            expectedPosition,
            serializedSystem.FindProperty("_bakedSpawnPosition").vector3Value);
        Assert.AreEqual(
            expectedThreshold,
            serializedSystem.FindProperty("_fallThresholdY").floatValue);
    }
}
