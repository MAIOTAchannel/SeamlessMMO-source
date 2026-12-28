using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[TestFixture]
public class DebugSceneServerConfigurationTests
{
    private const string DebugTransferSupportLayerName = "DebugTransferSupport";

    private static readonly object[] Zones =
    {
        new object[]
        {
            "MM", "Debug_MM", 4, 10003, new Vector3(-50f, 0f, -50f), new[] { "Debug_MP", "Debug_PM" },
            new[]
            {
                new ExpectedBoundary("ToMP", new Vector3(-50f, 0f, 0f), Vector3.forward),
                new ExpectedBoundary("ToPM", new Vector3(0f, 0f, -50f), Vector3.right),
            },
        },
        new object[]
        {
            "MP", "Debug_MP", 3, 10002, new Vector3(-50f, 0f, 50f), new[] { "Debug_MM", "Zone_Default" },
            new[]
            {
                new ExpectedBoundary("ToMM", new Vector3(-50f, 0f, 0f), Vector3.back),
                new ExpectedBoundary("ToPP", new Vector3(0f, 0f, 50f), Vector3.right),
            },
        },
        new object[]
        {
            "PM", "Debug_PM", 2, 10001, new Vector3(50f, 0f, -50f), new[] { "Debug_MM", "Zone_Default" },
            new[]
            {
                new ExpectedBoundary("ToMM", new Vector3(0f, 0f, -50f), Vector3.left),
                new ExpectedBoundary("ToPP", new Vector3(50f, 0f, 0f), Vector3.forward),
            },
        },
        new object[]
        {
            "PP", "Zone_Default", 1, 10000, new Vector3(50f, 0f, 50f), new[] { "Debug_MP", "Debug_PM" },
            new[]
            {
                new ExpectedBoundary("ToMP", new Vector3(0f, 0f, 50f), Vector3.left),
                new ExpectedBoundary("ToPM", new Vector3(50f, 0f, 0f), Vector3.back),
            },
        },
    };

    [TestCaseSource(nameof(Zones))]
    public void SplitServerScene_HasExpectedAuthoritativeConfiguration(
        string key,
        string expectedZoneName,
        int expectedZoneIntId,
        int expectedListenPort,
        Vector3 expectedPlanePosition,
        string[] expectedTargets,
        ExpectedBoundary[] expectedBoundaries)
    {
        string scenePath = $"Assets/_Server/Scenes/DebugScene_{key}.unity";
        Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
        try
        {
            Assert.AreEqual(1, FindComponents<Server>(scene).Count);
            Assert.AreEqual(1, FindComponents<GatewayConnector>(scene).Count);
            Assert.AreEqual(1, FindComponents<ZoneManagerRegistrar>(scene).Count);
            Assert.AreEqual(1, FindComponents<ServerMovementSystem>(scene).Count);
            Assert.AreEqual(1, FindComponents<ZoneDrainController>(scene).Count);
            Assert.AreEqual(1, FindComponents<ServerZoneCoordinateOrigin>(scene).Count);

            Assert.Zero(FindComponents<Component>(scene).Count(component =>
                component != null && component.GetType().Assembly.GetName().Name == "Seamless.Client"));
            Assert.Zero(FindComponents<Camera>(scene).Count);
            Assert.Zero(FindComponents<Renderer>(scene).Count);

            GameObject plane = scene.GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<Transform>(true))
                .Select(transform => transform.gameObject)
                .Single(gameObject => gameObject.name == $"{key}Zone");
            Assert.AreEqual(expectedPlanePosition, plane.transform.position);
            Assert.IsNotNull(plane.GetComponent<MeshCollider>());

            ZoneManagerRegistrar registrar = FindComponents<ZoneManagerRegistrar>(scene).Single();
            GatewayConnector gateway = FindComponents<GatewayConnector>(scene).Single();
            Server server = FindComponents<Server>(scene).Single();
            Assert.AreEqual(expectedZoneName, ReadString(registrar, "zoneName"));
            Assert.AreEqual(expectedZoneIntId, ReadInt(gateway, "zoneIntId"));
            Assert.AreEqual(expectedListenPort, ReadInt(registrar, "listenPort"));
            Assert.AreEqual(expectedListenPort, ReadInt(server, "listenPort"));
            AssertSharedGroundCollision(scene);
            ServerZoneCoordinateOrigin coordinateOrigin = FindComponents<ServerZoneCoordinateOrigin>(scene).Single();
            Assert.AreEqual(expectedPlanePosition.x, coordinateOrigin.OriginX);
            Assert.AreEqual(expectedPlanePosition.z, coordinateOrigin.OriginZ);

            List<ZoneBoundaryTrigger> boundaries = FindComponents<ZoneBoundaryTrigger>(scene);
            Assert.AreEqual(2, boundaries.Count);
            CollectionAssert.AreEquivalent(
                expectedTargets,
                boundaries.Select(boundary => ReadString(boundary, "targetZoneName")));
            Assert.IsTrue(boundaries.All(boundary => boundary.GetComponent<BoxCollider>()?.isTrigger == true));
            foreach (ExpectedBoundary expectedBoundary in expectedBoundaries)
            {
                ZoneBoundaryTrigger boundary = boundaries.Single(candidate => candidate.name == expectedBoundary.Name);
                AssertBoundaryStaysOnSourceFloorAndEndsAtSeam(
                    boundary,
                    expectedBoundary,
                    expectedPlanePosition);
            }
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }

    private static List<T> FindComponents<T>(Scene scene) where T : Component
    {
        var result = new List<T>();
        foreach (GameObject root in scene.GetRootGameObjects())
            result.AddRange(root.GetComponentsInChildren<T>(true));
        return result;
    }

    private static string ReadString(UnityEngine.Object target, string propertyName)
    {
        var serializedObject = new SerializedObject(target);
        return serializedObject.FindProperty(propertyName).stringValue;
    }

    private static int ReadInt(UnityEngine.Object target, string propertyName)
    {
        var serializedObject = new SerializedObject(target);
        return serializedObject.FindProperty(propertyName).intValue;
    }

    private static void AssertSharedGroundCollision(Scene scene)
    {
        GameObject ground = scene.GetRootGameObjects()
            .Single(root => root.name == "DebugSharedGroundCollision");
        BoxCollider collider = ground.GetComponent<BoxCollider>();
        int sharedGroundLayer = LayerMask.NameToLayer(DebugTransferSupportLayerName);

        Assert.That(sharedGroundLayer, Is.GreaterThanOrEqualTo(8));
        Assert.That(ground.layer, Is.EqualTo(sharedGroundLayer));
        Assert.That(collider, Is.Not.Null);
        Assert.That(collider.isTrigger, Is.False);
        Assert.That(ground.GetComponent<Renderer>(), Is.Null);
        Assert.That(collider.bounds.center, Is.EqualTo(new Vector3(0f, -0.1f, 0f)));
        Assert.That(collider.bounds.size, Is.EqualTo(new Vector3(200f, 0.2f, 200f)));
        Assert.That(collider.bounds.max.y, Is.EqualTo(0f).Within(0.001f));
        AssertPlayerMovementIncludesAndEnemySpawnerExcludes(sharedGroundLayer);
    }

    private static void AssertPlayerMovementIncludesAndEnemySpawnerExcludes(int sharedGroundLayer)
    {
        GameObject playerPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Capsule.prefab");
        PlayerMovement playerMovement = playerPrefab.GetComponent<PlayerMovement>();
        int playerMask = new SerializedObject(playerMovement).FindProperty("collisionMask").intValue;

        var spawnerObject = new GameObject("EnemySpawnerMaskProbe");
        try
        {
            EnemySpawner spawner = spawnerObject.AddComponent<EnemySpawner>();
            int enemySpawnerMask = new SerializedObject(spawner).FindProperty("groundMask").intValue;

            Assert.That((playerMask & (1 << sharedGroundLayer)), Is.Not.Zero);
            Assert.That((enemySpawnerMask & (1 << sharedGroundLayer)), Is.Zero);
        }
        finally
        {
            Object.DestroyImmediate(spawnerObject);
        }
    }

    private static void AssertBoundaryStaysOnSourceFloorAndEndsAtSeam(
        ZoneBoundaryTrigger boundary,
        ExpectedBoundary expected,
        Vector3 sourceFloorCenter)
    {
        BoxCollider collider = boundary.GetComponent<BoxCollider>();
        Bounds bounds = collider.bounds;
        Vector3 direction = expected.ExitDirection.normalized;
        float exitFace = Vector3.Dot(bounds.center, direction) +
            Mathf.Abs(direction.x) * bounds.extents.x +
            Mathf.Abs(direction.y) * bounds.extents.y +
            Mathf.Abs(direction.z) * bounds.extents.z;

        Assert.That(Vector3.Dot(bounds.center - expected.Seam, direction), Is.LessThan(0f));
        Assert.That(exitFace, Is.EqualTo(Vector3.Dot(expected.Seam, direction)).Within(0.001f));

        Vector3 seamAtFloorHeight = expected.Seam + Vector3.up * bounds.center.y;
        Assert.IsTrue(bounds.Contains(seamAtFloorHeight - direction * 0.01f));
        Assert.IsFalse(bounds.Contains(seamAtFloorHeight + direction * 0.01f));

        const float sourceFloorWidth = 100f;
        if (Mathf.Abs(direction.x) > Mathf.Abs(direction.z))
        {
            Assert.That(bounds.min.z, Is.EqualTo(sourceFloorCenter.z - sourceFloorWidth * 0.5f).Within(0.001f));
            Assert.That(bounds.max.z, Is.EqualTo(sourceFloorCenter.z + sourceFloorWidth * 0.5f).Within(0.001f));
        }
        else
        {
            Assert.That(bounds.min.x, Is.EqualTo(sourceFloorCenter.x - sourceFloorWidth * 0.5f).Within(0.001f));
            Assert.That(bounds.max.x, Is.EqualTo(sourceFloorCenter.x + sourceFloorWidth * 0.5f).Within(0.001f));
        }
    }

    public readonly struct ExpectedBoundary
    {
        public ExpectedBoundary(string name, Vector3 seam, Vector3 exitDirection)
        {
            Name = name;
            Seam = seam;
            ExitDirection = exitDirection;
        }

        public string Name { get; }
        public Vector3 Seam { get; }
        public Vector3 ExitDirection { get; }
    }
}
