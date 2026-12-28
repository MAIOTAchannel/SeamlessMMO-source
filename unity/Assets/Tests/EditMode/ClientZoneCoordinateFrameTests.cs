using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using Seamless.Networking;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

[TestFixture]
public class ClientZoneCoordinateFrameTests
{
    [Test]
    public void OverflowingBindingTranslation_IsRejectedWithoutChangingTheBindingOrRoot()
    {
        GameObject host = new("ClientZoneCoordinateFrameTests_OverflowHost");
        GameObject victim = new("ClientZoneCoordinateFrameTests_OverflowVictim");
        Dictionary<Transform, Vector3> originalRoots = null;
        bool previousIgnore = LogAssert.ignoreFailingMessages;
        try
        {
            victim.transform.position = new Vector3(-float.MaxValue, 0f, 0f);
            ClientZoneCoordinateFrame frame = host.AddComponent<ClientZoneCoordinateFrame>();
            originalRoots = SnapshotLoadedRoots();
            LogAssert.ignoreFailingMessages = true;

            Assert.That(ApplyBinding(frame, CreateBinding(3, "overflow-binding", float.MaxValue, 0d, 0d)), Is.False);
            Assert.That(frame.Generation, Is.Zero);
            Assert.That(frame.BindingNonce, Is.Empty);
            Assert.That(victim.transform.position.x, Is.EqualTo(-float.MaxValue));
        }
        finally
        {
            LogAssert.ignoreFailingMessages = previousIgnore;
            RestoreRoots(originalRoots);
            Object.DestroyImmediate(victim);
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void AdditiveSceneTranslationThatWouldOverflow_IsRefusedWithoutMovingTheScene()
    {
        GameObject host = new("ClientZoneCoordinateFrameTests_AdditiveOverflowHost");
        Scene scene = EditorSceneManager.NewPreviewScene();
        GameObject victim = new("ClientZoneCoordinateFrameTests_AdditiveOverflowVictim");
        GameObject ordinary = new("ClientZoneCoordinateFrameTests_AdditiveOrdinaryRoot");
        bool previousIgnore = LogAssert.ignoreFailingMessages;
        try
        {
            Assert.That(scene.IsValid() && scene.isLoaded, Is.True, "preview scene must support the production sceneLoaded path");
            SceneManager.MoveGameObjectToScene(victim, scene);
            SceneManager.MoveGameObjectToScene(ordinary, scene);
            victim.transform.position = new Vector3(-float.MaxValue, 0f, 0f);
            ordinary.transform.position = new Vector3(10f, 0f, 0f);
            ClientZoneCoordinateFrame frame = host.AddComponent<ClientZoneCoordinateFrame>();
            SetPrivateField(frame, "_originX", (double)float.MaxValue);
            SetPrivateField(frame, "<BindingNonce>k__BackingField", "current-binding");
            LogAssert.ignoreFailingMessages = true;

            typeof(ClientZoneCoordinateFrame).GetMethod("OnSceneLoaded", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(frame, new object[] { scene, LoadSceneMode.Additive });

            Assert.That(victim.transform.position.x, Is.EqualTo(-float.MaxValue));
            Assert.That(float.IsInfinity(victim.transform.position.x), Is.False);
            Assert.That(ordinary.transform.position.x, Is.EqualTo(10f), "all scene roots must remain unchanged when one translation would overflow");
        }
        finally
        {
            LogAssert.ignoreFailingMessages = previousIgnore;
            Object.DestroyImmediate(ordinary);
            Object.DestroyImmediate(victim);
            Object.DestroyImmediate(host);
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void DuplicateBinding_RequiresTheSameZoneAndOrigin()
    {
        GameObject host = new("ClientZoneCoordinateFrameTests");
        try
        {
            ClientZoneCoordinateFrame frame = host.AddComponent<ClientZoneCoordinateFrame>();
            object binding = CreateBinding(3, "binding-a", 0d, 0d, 0d);

            Assert.That(ApplyBinding(frame, binding), Is.True);
            Assert.That(frame.Generation, Is.EqualTo(1));
            Assert.That(ApplyBinding(frame, binding), Is.True);
            Assert.That(frame.Generation, Is.EqualTo(1));

            binding.GetType().GetProperty("OriginX")?.SetValue(binding, 1d);
            Assert.That(ApplyBinding(frame, binding), Is.False);
            Assert.That(frame.Generation, Is.EqualTo(1));
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void CurrentFrame_ExposesTheAppliedBindingWithoutChangingIt()
    {
        GameObject host = new("ClientZoneCoordinateFrameTests_CurrentFrame");
        bool applied = false;
        try
        {
            ClientZoneCoordinateFrame frame = host.AddComponent<ClientZoneCoordinateFrame>();
            Assert.That(ApplyBinding(frame, CreateBinding(12, "current-frame", 110d, 0d, -30.25d)), Is.True);
            applied = true;
            int generation = frame.Generation;
            string nonce = frame.BindingNonce;

            Assert.That(frame.TryGetCurrentFrame(out ZoneCoordinateFrame current), Is.True);
            Assert.That(current.OriginX, Is.EqualTo(110d));
            Assert.That(current.OriginY, Is.EqualTo(0d));
            Assert.That(current.OriginZ, Is.EqualTo(-30.25d));
            Assert.That(default(ZoneCoordinateFrame).TryTranslateTo(current, 152.96002f, 2.15008f, -106.49097f,
                out float localX, out float localY, out float localZ), Is.True);
            Assert.That(localX, Is.EqualTo(42.96002f).Within(0.0001f));
            Assert.That(localY, Is.EqualTo(2.15008f).Within(0.0001f));
            Assert.That(localZ, Is.EqualTo(-76.24097f).Within(0.0001f));
            Assert.That(frame.Generation, Is.EqualTo(generation));
            Assert.That(frame.BindingNonce, Is.EqualTo(nonce));
        }
        finally
        {
            if (applied && host != null)
                ApplyBinding(host.GetComponent<ClientZoneCoordinateFrame>(), CreateBinding(0, "current-frame-restore", 0d, 0d, 0d));
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void NonZeroBinding_RebasesRootsCameraAndPredictionWithoutChangingVelocity()
    {
        GameObject host = new("ClientZoneCoordinateFrameTests_Frame");
        GameObject terrainRoot = new("ClientZoneCoordinateFrameTests_Terrain");
        GameObject player = new("ClientZoneCoordinateFrameTests_Player");
        GameObject cameraObject = new("ClientZoneCoordinateFrameTests_Camera");
        GameObject movementObject = new("ClientZoneCoordinateFrameTests_Movement");
        FieldInfo cameraInstance = typeof(ThirdPersonCamera).GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic);
        ThirdPersonCamera previousCamera = ThirdPersonCamera.Instance;
        bool applied = false;
        try
        {
            terrainRoot.transform.position = new Vector3(100f, 0f, 40f);
            player.transform.SetParent(terrainRoot.transform, worldPositionStays: false);
            player.transform.localPosition = new Vector3(3f, 1f, 0f);
            player.AddComponent<CapsuleCollider>();
            PlayerMovement playerMovement = player.AddComponent<PlayerMovement>();
            Vector3 velocity = new(2f, -3f, 4f);
            playerMovement.SetVelocity(velocity);

            cameraObject.transform.position = new Vector3(105f, 3f, 45f);
            cameraInstance?.SetValue(null, null);
            ThirdPersonCamera camera = cameraObject.AddComponent<ThirdPersonCamera>();
            InvokePrivate(camera, "Awake");
            SetPrivateField(camera, "smoothedPivot", new Vector3(106f, 4f, 46f));

            ClientMovementSystem movement = movementObject.AddComponent<ClientMovementSystem>();
            object state = Activator.CreateInstance(typeof(ClientMovementSystem).GetNestedType("MoveState", BindingFlags.NonPublic));
            state.GetType().GetField("TargetPosition")?.SetValue(state, new Vector3(104f, 2f, 44f));
            IDictionary states = GetPrivateField<IDictionary>(movement, "moveStates");
            states.Add(99, state);

            ClientZoneCoordinateFrame frame = host.AddComponent<ClientZoneCoordinateFrame>();
            Assert.That(ApplyBinding(frame, CreateBinding(9, "binding-nonzero", 100d, 0d, 40d)), Is.True);
            applied = true;

            Assert.That(terrainRoot.transform.position, Is.EqualTo(Vector3.zero));
            Assert.That(player.transform.position, Is.EqualTo(new Vector3(3f, 1f, 0f)));
            Assert.That(playerMovement.Velocity, Is.EqualTo(velocity));
            Assert.That(cameraObject.transform.position, Is.EqualTo(new Vector3(5f, 3f, 5f)));
            Assert.That(GetPrivateField<Vector3>(camera, "smoothedPivot"), Is.EqualTo(new Vector3(6f, 4f, 6f)));
            Assert.That((Vector3)state.GetType().GetField("TargetPosition")?.GetValue(state), Is.EqualTo(new Vector3(4f, 2f, 4f)));
        }
        finally
        {
            if (applied && host != null)
            {
                ClientZoneCoordinateFrame frame = host.GetComponent<ClientZoneCoordinateFrame>();
                ApplyBinding(frame, CreateBinding(0, "binding-restore", 0d, 0d, 0d));
            }
            Object.DestroyImmediate(movementObject);
            Object.DestroyImmediate(cameraObject);
            cameraInstance?.SetValue(null, previousCamera);
            Object.DestroyImmediate(terrainRoot);
            Object.DestroyImmediate(host);
        }
    }

    [Test]
    public void EntityBinding_DiscardsPendingAdminStateOnlyWhenFrameChanges()
    {
        GameObject host = new("ClientZoneCoordinateFrameTests_AdminState");
        try
        {
            ClientZoneCoordinateFrame frame = host.AddComponent<ClientZoneCoordinateFrame>();
            ClientEntitySystem entities = host.AddComponent<ClientEntitySystem>();
            SetPrivateField(entities, "_coordinateFrame", frame);
            IDictionary pending = GetPrivateField<IDictionary>(entities, "_pendingAdminObjectStates");
            Type stateType = pending.GetType().GetGenericArguments()[1];
            pending.Add(77, Activator.CreateInstance(stateType));
            MethodInfo receive = typeof(ClientEntitySystem).GetMethod("OnZoneTransferred", BindingFlags.Instance | BindingFlags.NonPublic);
            object binding = CreateBinding(3, "admin-binding-a", 0d, 0d, 0d);
            receive.Invoke(entities, new[] { binding });
            Assert.That(pending.Count, Is.Zero);

            pending.Add(77, Activator.CreateInstance(stateType));
            receive.Invoke(entities, new[] { binding });
            Assert.That(pending.Count, Is.EqualTo(1));
            receive.Invoke(entities, new[] { CreateBinding(4, "admin-binding-b", 0d, 0d, 0d) });
            Assert.That(pending.Count, Is.Zero);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
    }

    private static object CreateBinding(int zoneId, string nonce, double originX, double originY, double originZ)
    {
        Type type = typeof(ClientZoneCoordinateFrame).GetMethod("TryApplyBinding")!.GetParameters()[0].ParameterType;
        object binding = Activator.CreateInstance(type);
        type.GetProperty("ZoneId")?.SetValue(binding, zoneId);
        type.GetProperty("BindingNonce")?.SetValue(binding, nonce);
        type.GetProperty("CoordinateProtocolVersion")?.SetValue(binding, 1);
        type.GetProperty("OriginX")?.SetValue(binding, originX);
        type.GetProperty("OriginY")?.SetValue(binding, originY);
        type.GetProperty("OriginZ")?.SetValue(binding, originZ);
        return binding;
    }

    private static bool ApplyBinding(ClientZoneCoordinateFrame frame, object binding)
        => (bool)typeof(ClientZoneCoordinateFrame).GetMethod("TryApplyBinding")!.Invoke(frame, new[] { binding });

    private static T GetPrivateField<T>(object target, string fieldName)
        => (T)target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target);

    private static void SetPrivateField(object target, string fieldName, object value)
        => target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(target, value);

    private static Dictionary<Transform, Vector3> SnapshotLoadedRoots()
    {
        var roots = new Dictionary<Transform, Vector3>();
        foreach (Transform transform in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (transform != null && transform.parent == null && transform.gameObject.scene.IsValid() && transform.gameObject.scene.isLoaded)
                roots[transform] = transform.position;
        }
        return roots;
    }

    private static void RestoreRoots(Dictionary<Transform, Vector3> roots)
    {
        if (roots == null)
            return;
        foreach ((Transform root, Vector3 position) in roots)
            if (root != null)
                root.position = position;
    }

    private static void InvokePrivate(object target, string methodName)
        => target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(target, null);
}
