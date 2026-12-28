using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using NetworkPackets.Movement;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

[TestFixture]
public class ServerMovementSystemTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly List<GameObject> createdObjects = new List<GameObject>();
    private int entityId;
    private bool hasRegisteredEntity;

    [TearDown]
    public void TearDown()
    {
        if (hasRegisteredEntity)
        {
            NetworkEntityManager.RemoveEntity(entityId);
            hasRegisteredEntity = false;
        }

        foreach (GameObject obj in createdObjects)
        {
            if (obj != null)
            {
                Object.DestroyImmediate(obj);
            }
        }

        createdObjects.Clear();
    }

    [Test]
    public void Update_ReappliesHorizontalAndSprintInputWithoutRepeatingJump()
    {
        ServerMovementSystem system = CreateSystem();
        PlayerMovement movement = CreateRegisteredPlayer();
        var packet = new MoveInputPacket
        {
            EntityId = entityId,
            InputX = 0.5f,
            InputY = 0.25f,
            IsJumping = true,
            IsSprinting = true,
        };

        system.OnMoveInputReceived(packet);

        InvokePrivate(system, "Update");

        Assert.IsTrue(GetPrivateField<bool>(movement, "jumpRequested"));
        Assert.IsTrue(GetPrivateField<bool>(movement, "sprintRequested"));

        InvokePrivate(movement, "Update");
        InvokePrivate(system, "Update");

        Assert.AreEqual(new Vector2(0.5f, 0.25f), GetPrivateField<Vector2>(movement, "currentInput"));
        Assert.IsFalse(GetPrivateField<bool>(movement, "jumpRequested"));
        Assert.IsTrue(GetPrivateField<bool>(movement, "sprintRequested"));
    }

    [Test]
    public void OnMoveInputReceived_WhenPacketsAreBatched_KeepsLatestInputAndPendingJump()
    {
        ServerMovementSystem system = CreateSystem();
        PlayerMovement movement = CreateRegisteredPlayer();

        system.OnMoveInputReceived(new MoveInputPacket
        {
            EntityId = entityId,
            InputX = 1f,
            IsJumping = true,
            IsSprinting = true,
        });
        system.OnMoveInputReceived(new MoveInputPacket
        {
            EntityId = entityId,
            InputY = 0.5f,
        });

        InvokePrivate(system, "Update");

        Assert.AreEqual(new Vector2(0f, 0.5f), GetPrivateField<Vector2>(movement, "currentInput"));
        Assert.IsTrue(GetPrivateField<bool>(movement, "jumpRequested"));
        Assert.IsFalse(GetPrivateField<bool>(movement, "sprintRequested"));
    }

    [Test]
    public void Update_WhenInputExpires_ReplacesHeldInputWithZero()
    {
        ServerMovementSystem system = CreateSystem();
        PlayerMovement movement = CreateRegisteredPlayer();
        system.OnMoveInputReceived(new MoveInputPacket
        {
            EntityId = entityId,
            InputX = 1f,
            IsSprinting = true,
        });

        Dictionary<int, float> receivedTimes = GetPrivateField<Dictionary<int, float>>(
            system,
            "lastInputReceivedTimes");
        receivedTimes[entityId] = Time.unscaledTime - 1f;

        InvokePrivate(system, "Update");

        Assert.AreEqual(Vector2.zero, GetPrivateField<Vector2>(movement, "currentInput"));
        Assert.IsFalse(GetPrivateField<bool>(movement, "sprintRequested"));
        Assert.IsTrue(GetPrivateField<Dictionary<int, bool>>(system, "lastInputWasZero")[entityId]);
    }

    [Test]
    public void Update_WhenEntityDisappears_RemovesHeldInputState()
    {
        ServerMovementSystem system = CreateSystem();
        CreateRegisteredPlayer();
        system.OnMoveInputReceived(new MoveInputPacket
        {
            EntityId = entityId,
            InputX = 1f,
        });

        NetworkEntityManager.RemoveEntity(entityId);

        InvokePrivate(system, "Update");

        Assert.IsFalse(GetPrivateField<Dictionary<int, Vector2>>(system, "heldHorizontalInputs").ContainsKey(entityId));
        Assert.IsFalse(GetPrivateField<Dictionary<int, bool>>(system, "heldSprintInputs").ContainsKey(entityId));
        Assert.IsFalse(GetPrivateField<Dictionary<int, float>>(system, "lastInputReceivedTimes").ContainsKey(entityId));
        Assert.IsFalse(GetPrivateField<Dictionary<int, bool>>(system, "lastInputWasZero").ContainsKey(entityId));
    }

    [Test]
    public void LateUpdate_WhenSpawnPointObjectIsGone_TeleportsToBakedPositionWithoutInput()
    {
        var connectorObject = new GameObject("ServerMovementSystemTests_GatewayConnector");
        createdObjects.Add(connectorObject);
        GatewayConnector connector = connectorObject.AddComponent<GatewayConnector>();
        ServerMovementSystem system = CreateSystem();
        PlayerMovement movement = CreateRegisteredPlayer();
        GetPrivateField<Dictionary<string, int>>(connector, "_sessionEntities").Add("active", entityId);

        var spawnPointObject = new GameObject("ServerMovementSystemTests_SpawnPoint");
        createdObjects.Add(spawnPointObject);
        PlayerSpawnPoint spawnPoint = spawnPointObject.AddComponent<PlayerSpawnPoint>();
        Vector3 spawnPosition = new Vector3(10f, 5f, -3f);
        spawnPointObject.transform.position = spawnPosition;
        SetPrivateField(spawnPoint, "_fallThresholdY", -10f);
        system.BakeSpawnPointForBuild(spawnPoint);
        Object.DestroyImmediate(spawnPointObject);
        movement.transform.position = new Vector3(0f, -11f, 0f);
        movement.SetVelocity(new Vector3(1f, -20f, 2f));

        InvokePrivate(system, "LateUpdate");

        Assert.AreEqual(spawnPosition, movement.transform.position);
        Assert.AreEqual(Vector3.zero, movement.Velocity);
    }

    [Test]
    public void LateUpdate_WhenSpawnPointIsUnset_DoesNotMoveFallenPlayer()
    {
        ServerMovementSystem system = CreateSystem();
        PlayerMovement movement = CreateRegisteredPlayer();
        var fallenPosition = new Vector3(0f, -100f, 0f);
        movement.transform.position = fallenPosition;

        InvokePrivate(system, "LateUpdate");

        Assert.AreEqual(fallenPosition, movement.transform.position);
    }

    [Test]
    public void EditorCache_WhenThresholdIsInvalid_LeavesMarkerAndDoesNotBake()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        try
        {
            ServerMovementSystem system = CreateSystem(scene);
            var markerObject = new GameObject("InvalidServerSpawnPoint");
            SceneManager.MoveGameObjectToScene(markerObject, scene);
            markerObject.transform.position = Vector3.zero;
            PlayerSpawnPoint marker = markerObject.AddComponent<PlayerSpawnPoint>();
            SetPrivateField(marker, "_fallThresholdY", 10f);
            system.AssignSpawnPointForEditor(marker);
            LogAssert.Expect(
                LogType.Error,
                new Regex("Invalid PlayerSpawnPoint.*must be greater than or equal"));

            InvokePrivate(system, "CacheSpawnConfigurationAndRemoveMarker");

            Assert.IsTrue(marker != null);
            Assert.AreSame(marker, system.SpawnPointForEditor);
            Assert.IsFalse(GetPrivateField<bool>(system, "_hasBakedSpawnPosition"));
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void EditorCache_WhenMarkersAreDuplicated_LeavesReferencesAndBakedValuesUnchanged()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        try
        {
            ServerMovementSystem system = CreateSystem(scene);
            var firstObject = new GameObject("FirstServerSpawnPoint");
            var secondObject = new GameObject("SecondServerSpawnPoint");
            SceneManager.MoveGameObjectToScene(firstObject, scene);
            SceneManager.MoveGameObjectToScene(secondObject, scene);
            PlayerSpawnPoint first = firstObject.AddComponent<PlayerSpawnPoint>();
            PlayerSpawnPoint second = secondObject.AddComponent<PlayerSpawnPoint>();
            system.AssignSpawnPointForEditor(first);
            Vector3 originalBakedPosition = new(8f, 7f, 6f);
            SetPrivateField(system, "_bakedSpawnPosition", originalBakedPosition);
            SetPrivateField(system, "_fallThresholdY", -55f);
            SetPrivateField(system, "_hasBakedSpawnPosition", true);
            LogAssert.Expect(
                LogType.Error,
                new Regex("must contain at most one PlayerSpawnPoint.*found 2"));

            InvokePrivate(system, "CacheSpawnConfigurationAndRemoveMarker");

            Assert.IsTrue(first != null);
            Assert.IsTrue(second != null);
            Assert.AreSame(first, system.SpawnPointForEditor);
            Assert.AreEqual(
                originalBakedPosition,
                GetPrivateField<Vector3>(system, "_bakedSpawnPosition"));
            Assert.AreEqual(-55f, GetPrivateField<float>(system, "_fallThresholdY"));
            Assert.IsTrue(GetPrivateField<bool>(system, "_hasBakedSpawnPosition"));
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void EditorCache_WhenReferenceBelongsToAnotherScene_LeavesReferenceAndBakedValuesUnchanged()
    {
        Scene systemScene = EditorSceneManager.NewPreviewScene();
        Scene otherScene = EditorSceneManager.NewPreviewScene();
        try
        {
            ServerMovementSystem system = CreateSystem(systemScene);
            var markerObject = new GameObject("ExternalServerSpawnPoint");
            SceneManager.MoveGameObjectToScene(markerObject, otherScene);
            PlayerSpawnPoint marker = markerObject.AddComponent<PlayerSpawnPoint>();
            system.AssignSpawnPointForEditor(marker);
            Vector3 originalBakedPosition = new(5f, 4f, 3f);
            SetPrivateField(system, "_bakedSpawnPosition", originalBakedPosition);
            SetPrivateField(system, "_fallThresholdY", -45f);
            SetPrivateField(system, "_hasBakedSpawnPosition", true);
            LogAssert.Expect(
                LogType.Error,
                new Regex("must belong to the same Scene"));

            InvokePrivate(system, "CacheSpawnConfigurationAndRemoveMarker");

            Assert.IsTrue(marker != null);
            Assert.AreSame(marker, system.SpawnPointForEditor);
            Assert.AreEqual(
                originalBakedPosition,
                GetPrivateField<Vector3>(system, "_bakedSpawnPosition"));
            Assert.AreEqual(-45f, GetPrivateField<float>(system, "_fallThresholdY"));
            Assert.IsTrue(GetPrivateField<bool>(system, "_hasBakedSpawnPosition"));
        }
        finally
        {
            if (systemScene.IsValid() && systemScene.isLoaded)
                EditorSceneManager.ClosePreviewScene(systemScene);
            if (otherScene.IsValid() && otherScene.isLoaded)
                EditorSceneManager.ClosePreviewScene(otherScene);
        }
    }

    private ServerMovementSystem CreateSystem()
    {
        var obj = new GameObject("ServerMovementSystemTests_System");
        createdObjects.Add(obj);
        return obj.AddComponent<ServerMovementSystem>();
    }

    private ServerMovementSystem CreateSystem(Scene scene)
    {
        var obj = new GameObject("ServerMovementSystemTests_System");
        SceneManager.MoveGameObjectToScene(obj, scene);
        return obj.AddComponent<ServerMovementSystem>();
    }

    private PlayerMovement CreateRegisteredPlayer()
    {
        var obj = new GameObject("ServerMovementSystemTests_Player");
        createdObjects.Add(obj);
        PlayerMovement movement = obj.AddComponent<PlayerMovement>();
        InvokePrivate(movement, "Awake");
        entityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        hasRegisteredEntity = true;
        return movement;
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, PrivateInstance);
        Assert.IsNotNull(field, $"Field not found: {fieldName}");
        return (T)field.GetValue(target);
    }

    private static void SetPrivateField<T>(object target, string fieldName, T value)
    {
        FieldInfo field = target.GetType().GetField(fieldName, PrivateInstance);
        Assert.IsNotNull(field, $"Field not found: {fieldName}");
        field.SetValue(target, value);
    }

    private static void InvokePrivate(object target, string methodName)
    {
        MethodInfo method = target.GetType().GetMethod(methodName, PrivateInstance);
        Assert.IsNotNull(method, $"Method not found: {methodName}");
        method.Invoke(target, null);
    }
}
