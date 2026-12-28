#if UNITY_EDITOR || (!UNITY_SERVER && DEVELOPMENT_BUILD)
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

public sealed class OfflineDebugPlayerTests
{
    private const string PlayerPrefabPath = "Assets/_Shared/Prefab/Capsule.prefab";

    [Test]
    public void Install_CreatesAnimatedAvatarAndHidesPlaceholderRenderer()
    {
        GameObject player = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        try
        {
            player.AddComponent<PlayerMovement>();

            ProceduralLocomotionAnimator animator = ProceduralLocomotionAnimator.Install(player);

            Assert.That(animator, Is.Not.Null);
            Assert.That(player.GetComponent<Renderer>().enabled, Is.False);
            Assert.That(player.transform.Find("Avatar Yaw/Avatar Motion/Torso"), Is.Not.Null);
            Assert.That(player.transform.Find("Avatar Yaw/Avatar Motion/Left Leg"), Is.Not.Null);
            Assert.That(player.transform.Find("Avatar Yaw/Avatar Motion/Right Leg"), Is.Not.Null);
            Assert.That(player.transform.Find("Avatar Yaw").localScale.x, Is.EqualTo(1.15f).Within(0.001f));
        }
        finally
        {
            Object.DestroyImmediate(player);
        }
    }

    [Test]
    public void Install_DoesNotCreateFallbackWhenSkinnedAvatarExists()
    {
        GameObject player = new("Player");
        GameObject avatar = new("Avatar");
        avatar.transform.SetParent(player.transform, false);
        avatar.AddComponent<SkinnedMeshRenderer>();
        try
        {
            ProceduralLocomotionAnimator animator = ProceduralLocomotionAnimator.Install(player);

            Assert.That(animator, Is.Null);
            Assert.That(player.GetComponent<ProceduralLocomotionAnimator>(), Is.Null);
            Assert.That(player.transform.Find("Avatar Yaw"), Is.Null);
        }
        finally
        {
            Object.DestroyImmediate(player);
        }
    }

    [Test]
    public void StripComponents_RemovesMatchingComponentsFromChildren()
    {
        GameObject root = new("Root");
        GameObject child = GameObject.CreatePrimitive(PrimitiveType.Cube);
        child.transform.SetParent(root.transform, false);
        child.AddComponent<Animator>();
        try
        {
            NetworkEntitySpawner.StripComponents(root, typeof(Renderer), typeof(Animator));

            Assert.That(child.GetComponent<Renderer>(), Is.Null);
            Assert.That(child.GetComponent<Animator>(), Is.Null);
            Assert.That(child.transform, Is.Not.Null);
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void PlayerPrefab_UsesHumanoidUnityChanAvatarWithoutRootPlaceholder()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);

        Assert.That(prefab, Is.Not.Null);
        Assert.That(prefab.GetComponent<MeshFilter>(), Is.Null);
        Assert.That(prefab.GetComponent<MeshRenderer>(), Is.Null);
        Assert.That(prefab.GetComponent<PlayerAvatarPresenter>(), Is.Not.Null);
        SkinnedMeshRenderer[] renderers = prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        Assert.That(renderers, Is.Not.Empty);
        HashSet<Texture> baseTextures = new();
        foreach (SkinnedMeshRenderer renderer in renderers)
        {
            foreach (Material material in renderer.sharedMaterials)
            {
                Assert.That(material, Is.Not.Null, $"{renderer.name} has an unresolved material slot.");
                Assert.That(material.shader, Is.Not.Null, $"{material.name} has no shader.");
                string expectedShader = material.name == "UCSSU_EyesHL_Character"
                    ? "Custom/ToonEyeHighlight"
                    : "Custom/ToonLit";
                Assert.That(material.shader.name, Is.EqualTo(expectedShader), material.name);
                Assert.That(material.shader.isSupported, Is.True, $"{material.name} uses an unsupported shader.");
                if (material.GetTexture("_BaseMap") is Texture baseTexture)
                {
                    baseTextures.Add(baseTexture);
                }
            }
        }
        Assert.That(baseTextures.Count, Is.GreaterThanOrEqualTo(8));

        Animator animator = prefab.GetComponentInChildren<Animator>(true);
        Assert.That(animator, Is.Not.Null);
        Assert.That(animator.avatar, Is.Not.Null);
        Assert.That(animator.avatar.isHuman, Is.True);
        Assert.That(animator.avatar.isValid, Is.True);
        Assert.That(animator.applyRootMotion, Is.False);
        Assert.That(animator.runtimeAnimatorController, Is.Not.Null);
        Assert.That(
            animator.runtimeAnimatorController.animationClips.Select(clip => clip.name),
            Is.SupersetOf(new[] { "Idle", "WalkForwards", "RunForwards", "Falling" }));
        Assert.That(
            animator.runtimeAnimatorController.animationClips,
            Has.All.Matches<AnimationClip>(clip => clip.isHumanMotion));

        AnimatorController controller = animator.runtimeAnimatorController as AnimatorController;
        Assert.That(controller, Is.Not.Null);
        Assert.That(
            controller.parameters.Select(parameter => parameter.name),
            Is.EquivalentTo(new[] { "Speed", "Grounded", "VerticalSpeed" }));
        Assert.That(
            controller.layers[0].stateMachine.states.Select(state => state.state.name),
            Is.EquivalentTo(new[] { "Idle", "Locomotion", "Airborne" }));
        AnimatorState locomotionState = controller.layers[0].stateMachine.states
            .Select(childState => childState.state)
            .Single(state => state.name == "Locomotion");
        BlendTree locomotionTree = locomotionState.motion as BlendTree;
        Assert.That(locomotionTree, Is.Not.Null);
        Assert.That(
            locomotionTree.children.Select(child => child.threshold),
            Is.EqualTo(new[] { 6f, 10f }));
        Assert.That(CountMissingScripts(prefab), Is.Zero);

        GameObject instance = Object.Instantiate(prefab);
        try
        {
            PlayerAvatarPresenter presenter = instance.GetComponent<PlayerAvatarPresenter>();
            MethodInfo presenterAwake = typeof(PlayerAvatarPresenter).GetMethod(
                "Awake",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(presenterAwake, Is.Not.Null);
            presenterAwake.Invoke(presenter, null);
            Assert.That(presenter.enabled, Is.True);

            Renderer[] instanceRenderers = instance.GetComponentsInChildren<Renderer>(true);
            Bounds avatarBounds = instanceRenderers[0].bounds;
            for (int index = 1; index < instanceRenderers.Length; index++)
            {
                avatarBounds.Encapsulate(instanceRenderers[index].bounds);
            }

            Bounds colliderBounds = instance.GetComponent<CapsuleCollider>().bounds;
            TestContext.WriteLine($"Avatar bounds: {avatarBounds}; collider bounds: {colliderBounds}");
            Assert.That(avatarBounds.min.y, Is.EqualTo(colliderBounds.min.y).Within(0.35f));
            Assert.That(avatarBounds.max.y, Is.EqualTo(colliderBounds.max.y).Within(0.4f));
            Assert.That(avatarBounds.center.x, Is.EqualTo(colliderBounds.center.x).Within(0.2f));
            Assert.That(avatarBounds.center.z, Is.EqualTo(colliderBounds.center.z).Within(0.25f));
        }
        finally
        {
            Object.DestroyImmediate(instance);
        }
    }

    [Test]
    public void PlayerAvatarPresenter_RemoteMovementUsesObservedVelocity()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
        GameObject instance = Object.Instantiate(prefab);
        try
        {
            PlayerAvatarPresenter presenter = instance.GetComponent<PlayerAvatarPresenter>();
            MethodInfo presenterAwake = typeof(PlayerAvatarPresenter).GetMethod(
                "Awake",
                BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo resolveVelocity = typeof(PlayerAvatarPresenter).GetMethod(
                "ResolveAnimationVelocity",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(presenterAwake, Is.Not.Null);
            Assert.That(resolveVelocity, Is.Not.Null);
            presenterAwake.Invoke(presenter, null);

            Vector3 observedVelocity = new(0f, 0f, 4f);
            Vector3 resolvedVelocity = (Vector3)resolveVelocity.Invoke(
                presenter,
                new object[] { observedVelocity });

            Assert.That(resolvedVelocity, Is.EqualTo(observedVelocity));
        }
        finally
        {
            Object.DestroyImmediate(instance);
        }
    }

    [Test]
    public void PlayerAvatarPresenter_OfflineGroundProbeFindsFloorAndReturnsAnimatorToIdle()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
        GameObject floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
        GameObject instance = Object.Instantiate(prefab);
        try
        {
            floor.transform.position = Vector3.zero;
            instance.transform.position = new Vector3(0f, 1.05f, 0f);
            Physics.SyncTransforms();
            PlayerAvatarPresenter presenter = instance.GetComponent<PlayerAvatarPresenter>();
            PlayerMovement movement = instance.GetComponent<PlayerMovement>();
            MethodInfo presenterAwake = typeof(PlayerAvatarPresenter).GetMethod(
                "Awake",
                BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo resolveGrounded = typeof(PlayerAvatarPresenter).GetMethod(
                "ResolveGrounded",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(presenterAwake, Is.Not.Null);
            Assert.That(resolveGrounded, Is.Not.Null);
            presenterAwake.Invoke(presenter, null);
            movement.SetVelocity(new Vector3(0f, -2f, 0f));

            bool physicallyGrounded = (bool)resolveGrounded.Invoke(
                presenter,
                null);

            Assert.That(movement.IsGrounded, Is.False);
            Assert.That(physicallyGrounded, Is.True);

            presenter.enabled = false;
            Animator animator = instance.GetComponentInChildren<Animator>(true);
            animator.Rebind();
            animator.SetBool("Grounded", false);
            AdvanceAnimator(animator, 0.3f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Airborne"), Is.True);
            animator.SetBool("Grounded", physicallyGrounded);
            animator.SetFloat("Speed", 0f);
            AdvanceAnimator(animator, 0.3f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Idle"), Is.True);
        }
        finally
        {
            Object.DestroyImmediate(instance);
            Object.DestroyImmediate(floor);
        }
    }

    [TestCase(0f)]
    [TestCase(3f)]
    [TestCase(-3f)]
    public void PlayerAvatarPresenter_GroundProbeDoesNotHitSelfWithoutFloor(float movementVerticalSpeed)
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
        GameObject instance = Object.Instantiate(prefab);
        try
        {
            instance.transform.position = new Vector3(0f, 5f, 0f);
            Physics.SyncTransforms();
            PlayerAvatarPresenter presenter = instance.GetComponent<PlayerAvatarPresenter>();
            PlayerMovement movement = instance.GetComponent<PlayerMovement>();
            MethodInfo presenterAwake = typeof(PlayerAvatarPresenter).GetMethod(
                "Awake",
                BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo resolveGrounded = typeof(PlayerAvatarPresenter).GetMethod(
                "ResolveGrounded",
                BindingFlags.Instance | BindingFlags.NonPublic);
            presenterAwake.Invoke(presenter, null);
            movement.SetVelocity(new Vector3(0f, movementVerticalSpeed, 0f));

            bool grounded = (bool)resolveGrounded.Invoke(
                presenter,
                null);

            Assert.That(movement.IsGrounded, Is.False);
            Assert.That(grounded, Is.False);
        }
        finally
        {
            Object.DestroyImmediate(instance);
        }
    }

    [Test]
    public void PlayerAnimator_TransitionsIdleLocomotionAirborneAndBackToIdle()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
        GameObject instance = Object.Instantiate(prefab);
        try
        {
            instance.GetComponent<PlayerAvatarPresenter>().enabled = false;
            Animator animator = instance.GetComponentInChildren<Animator>(true);
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.Rebind();

            animator.SetBool("Grounded", true);
            animator.SetFloat("Speed", 0f);
            AdvanceAnimator(animator, 0.3f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Idle"), Is.True);

            animator.SetFloat("Speed", 6f);
            AdvanceAnimator(animator, 0.3f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Locomotion"), Is.True);

            animator.SetFloat("Speed", 10f);
            AdvanceAnimator(animator, 0.2f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Locomotion"), Is.True);

            animator.SetBool("Grounded", false);
            animator.SetFloat("VerticalSpeed", -4f);
            AdvanceAnimator(animator, 0.3f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Airborne"), Is.True);

            animator.SetBool("Grounded", true);
            animator.SetFloat("Speed", 0f);
            animator.SetFloat("VerticalSpeed", 0f);
            AdvanceAnimator(animator, 0.3f);
            Assert.That(animator.GetCurrentAnimatorStateInfo(0).IsName("Idle"), Is.True);
        }
        finally
        {
            Object.DestroyImmediate(instance);
        }
    }

    private static void AdvanceAnimator(Animator animator, float duration)
    {
        const float step = 0.05f;
        for (float elapsed = 0f; elapsed < duration; elapsed += step)
        {
            animator.Update(step);
        }
    }

    private static int CountMissingScripts(GameObject root)
    {
        int missingScriptCount = 0;
        foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
        {
            missingScriptCount += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(child.gameObject);
        }

        return missingScriptCount;
    }

    [Test]
    public void Controller_DisablesAutomaticMovementSimulation()
    {
        GameObject player = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        try
        {
            PlayerMovement movement = player.AddComponent<PlayerMovement>();

            OfflineDebugPlayerController controller = player.AddComponent<OfflineDebugPlayerController>();
            MethodInfo awake = typeof(OfflineDebugPlayerController).GetMethod(
                "Awake",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(awake, Is.Not.Null);
            awake.Invoke(controller, null);

            Assert.That(movement.enabled, Is.False);
            Assert.That(movement.SimulationPaused, Is.False);
        }
        finally
        {
            Object.DestroyImmediate(player);
        }
    }

    [Test]
    public void Controller_ModalOpenRejectsGameplayInput()
    {
        Assert.That(OfflineDebugPlayerController.ShouldProcessGameplayInput(isModalOpen: true), Is.False);
        Assert.That(OfflineDebugPlayerController.ShouldProcessGameplayInput(isModalOpen: false), Is.True);
    }

    [Test]
    public void Controller_WhenBelowFallThreshold_ReturnsToInitialPositionAndClearsVelocity()
    {
        GameObject player = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        Vector3 spawnPosition = new(4f, 3f, -2f);
        player.transform.position = spawnPosition;
        try
        {
            PlayerMovement movement = player.AddComponent<PlayerMovement>();
            InvokePrivate(movement, "Awake");
            OfflineDebugPlayerController controller = player.AddComponent<OfflineDebugPlayerController>();
            InvokePrivate(controller, "Awake");
            const float fallThresholdY = -8f;
            controller.Initialize(spawnPosition, fallThresholdY);
            movement.SetVelocity(new Vector3(2f, -15f, 1f));
            player.transform.position = new Vector3(0f, fallThresholdY - 1f, 0f);

            InvokePrivate(controller, "Update");

            Assert.That(player.transform.position, Is.EqualTo(spawnPosition));
            Assert.That(movement.Velocity, Is.EqualTo(Vector3.zero));
        }
        finally
        {
            Object.DestroyImmediate(player);
        }
    }

    [Test]
    public void Bootstrap_FrontendCacheAttempt_DoesNotReplaceGameplaySpawn()
    {
        Scene frontend = EditorSceneManager.NewPreviewScene();
        Scene gameplay = EditorSceneManager.NewPreviewScene();
        frontend.name = FrontendSceneFlow.StartSceneName;
        try
        {
            var host = new GameObject("OfflineBootstrapTest");
            host.SetActive(false);
            SceneManager.MoveGameObjectToScene(host, frontend);
            var bootstrap = host.AddComponent<OfflineDebugPlayerBootstrap>();
            InvokeCacheSpawnConfiguration(bootstrap, frontend);
            Assert.That(InvokeGetCachedSpawnConfiguration(bootstrap, out _, out _), Is.False,
                "The startup grace timer must not cache the title scene's fallback origin.");
            var marker = new GameObject("GameplaySpawn");
            SceneManager.MoveGameObjectToScene(marker, gameplay);
            marker.transform.position = new Vector3(120f, 35f, -80f);
            marker.AddComponent<PlayerSpawnPoint>();
            InvokeCacheSpawnConfiguration(bootstrap, gameplay);
            Assert.That(InvokeGetCachedSpawnConfiguration(bootstrap, out Vector3 spawn, out _), Is.True);
            Assert.That(spawn, Is.EqualTo(new Vector3(120f, 35f, -80f)));
        }
        finally
        {
            EditorSceneManager.ClosePreviewScene(frontend);
            EditorSceneManager.ClosePreviewScene(gameplay);
        }
    }

    [Test]
    public void Bootstrap_AwakeCachePath_RemovesMarkerAndReusesConfiguration()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        try
        {
            var markerObject = new GameObject("PlayerSpawnPoint");
            SceneManager.MoveGameObjectToScene(markerObject, scene);
            Vector3 expectedPosition = new(7f, 4f, -3f);
            markerObject.transform.position = expectedPosition;
            PlayerSpawnPoint marker = markerObject.AddComponent<PlayerSpawnPoint>();
            var serializedMarker = new SerializedObject(marker);
            serializedMarker.FindProperty("_fallThresholdY").floatValue = -42f;
            serializedMarker.ApplyModifiedPropertiesWithoutUndo();
            var bootstrapObject = new GameObject("OfflineDebugPlayerBootstrap");
            bootstrapObject.SetActive(false);
            SceneManager.MoveGameObjectToScene(bootstrapObject, scene);
            OfflineDebugPlayerBootstrap bootstrap =
                bootstrapObject.AddComponent<OfflineDebugPlayerBootstrap>();

            InvokeCacheSpawnConfiguration(bootstrap, scene);
            bool firstRead = InvokeGetCachedSpawnConfiguration(
                bootstrap,
                out Vector3 spawnPosition,
                out float fallThresholdY);
            bool secondRead = InvokeGetCachedSpawnConfiguration(
                bootstrap,
                out Vector3 secondPosition,
                out float secondThreshold);

            Assert.That(firstRead, Is.True);
            Assert.That(secondRead, Is.True);
            Assert.That(spawnPosition, Is.EqualTo(expectedPosition));
            Assert.That(fallThresholdY, Is.EqualTo(-42f));
            Assert.That(secondPosition, Is.EqualTo(expectedPosition));
            Assert.That(secondThreshold, Is.EqualTo(-42f));
            Assert.That(marker == null, Is.True);
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void Bootstrap_ResolveSpawnConfiguration_UsesRuntimeConfigurationInSameScene()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        try
        {
            var configurationObject = new GameObject("RuntimeConfiguration");
            SceneManager.MoveGameObjectToScene(configurationObject, scene);
            PlayerSpawnRuntimeConfiguration configuration =
                configurationObject.AddComponent<PlayerSpawnRuntimeConfiguration>();
            Vector3 expectedPosition = new(3f, 6f, 9f);
            configuration.Configure(expectedPosition, -64f);

            bool resolved = InvokeResolveSpawnConfiguration(
                scene,
                out Vector3 spawnPosition,
                out float fallThresholdY);

            Assert.That(resolved, Is.True);
            Assert.That(spawnPosition, Is.EqualTo(expectedPosition));
            Assert.That(fallThresholdY, Is.EqualTo(-64f));
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void Bootstrap_ResolveSpawnConfiguration_WhenMarkersAreDuplicated_RejectsWithoutDeletingThem()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        try
        {
            var firstObject = new GameObject("FirstSpawnPoint");
            var secondObject = new GameObject("SecondSpawnPoint");
            SceneManager.MoveGameObjectToScene(firstObject, scene);
            SceneManager.MoveGameObjectToScene(secondObject, scene);
            PlayerSpawnPoint first = firstObject.AddComponent<PlayerSpawnPoint>();
            PlayerSpawnPoint second = secondObject.AddComponent<PlayerSpawnPoint>();
            LogAssert.Expect(
                LogType.Error,
                new Regex("must contain at most one PlayerSpawnPoint.*No marker was removed"));

            bool resolved = InvokeResolveSpawnConfiguration(scene, out _, out _);

            Assert.That(resolved, Is.False);
            Assert.That(first != null, Is.True);
            Assert.That(second != null, Is.True);
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void Bootstrap_ResolveSpawnConfiguration_WhenThresholdIsInvalid_RejectsWithoutDeletingMarker()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        try
        {
            var markerObject = new GameObject("InvalidSpawnPoint");
            SceneManager.MoveGameObjectToScene(markerObject, scene);
            markerObject.transform.position = Vector3.zero;
            PlayerSpawnPoint marker = markerObject.AddComponent<PlayerSpawnPoint>();
            var serializedMarker = new SerializedObject(marker);
            serializedMarker.FindProperty("_fallThresholdY").floatValue = 10f;
            serializedMarker.ApplyModifiedPropertiesWithoutUndo();
            LogAssert.Expect(
                LogType.Error,
                new Regex("Invalid PlayerSpawnPoint.*No marker was removed"));

            bool resolved = InvokeResolveSpawnConfiguration(scene, out _, out _);

            Assert.That(resolved, Is.False);
            Assert.That(marker != null, Is.True);
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [Test]
    public void PlayerFallRecovery_WhenAtFallThreshold_DoesNotRecover()
    {
        GameObject player = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        try
        {
            PlayerMovement movement = player.AddComponent<PlayerMovement>();
            InvokePrivate(movement, "Awake");
            Vector3 thresholdPosition = new(0f, PlayerFallRecovery.DefaultFallThresholdY, 0f);
            player.transform.position = thresholdPosition;

            bool recovered = PlayerFallRecovery.TryRecover(
                movement,
                new Vector3(4f, 3f, -2f));

            Assert.That(recovered, Is.False);
            Assert.That(player.transform.position, Is.EqualTo(thresholdPosition));
        }
        finally
        {
            Object.DestroyImmediate(player);
        }
    }

    private static void InvokePrivate(object target, string methodName)
    {
        MethodInfo method = target.GetType().GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, $"Method not found: {methodName}");
        method.Invoke(target, null);
    }

    private static void InvokeCacheSpawnConfiguration(
        OfflineDebugPlayerBootstrap bootstrap,
        Scene scene)
    {
        MethodInfo method = typeof(OfflineDebugPlayerBootstrap).GetMethod(
            "CacheSpawnConfiguration",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        method.Invoke(bootstrap, new object[] { scene });
    }

    private static bool InvokeGetCachedSpawnConfiguration(
        OfflineDebugPlayerBootstrap bootstrap,
        out Vector3 spawnPosition,
        out float fallThresholdY)
    {
        MethodInfo method = typeof(OfflineDebugPlayerBootstrap).GetMethod(
            "TryGetCachedSpawnConfiguration",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        object[] arguments = { Vector3.zero, 0f };
        bool resolved = (bool)method.Invoke(bootstrap, arguments);
        spawnPosition = (Vector3)arguments[0];
        fallThresholdY = (float)arguments[1];
        return resolved;
    }

    private static bool InvokeResolveSpawnConfiguration(
        Scene scene,
        out Vector3 spawnPosition,
        out float fallThresholdY)
    {
        MethodInfo method = typeof(OfflineDebugPlayerBootstrap).GetMethod(
            "TryResolveSpawnConfiguration",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        object[] arguments = { scene, Vector3.zero, 0f };
        bool resolved = (bool)method.Invoke(null, arguments);
        spawnPosition = (Vector3)arguments[1];
        fallThresholdY = (float)arguments[2];
        return resolved;
    }
}
#endif
