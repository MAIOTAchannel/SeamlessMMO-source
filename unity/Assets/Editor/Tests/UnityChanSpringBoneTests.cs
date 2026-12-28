using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

public sealed class UnityChanSpringBoneTests
{
    private const string PlayerPrefabPath = "Assets/_Shared/Prefab/Capsule.prefab";
    private readonly List<GameObject> _instances = new();

    [TearDown]
    public void TearDown()
    {
        NetworkEntitySpawner.ConfigureSpawnedInstance = null;
        foreach (GameObject instance in _instances)
        {
            if (instance != null)
            {
                Object.DestroyImmediate(instance);
            }
        }
        _instances.Clear();
    }

    [Test]
    public void PlayerPrefab_ContainsOfficialSecondaryMotionSetup()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
        Assert.IsNotNull(prefab);

        Assert.AreEqual(1, CountComponents(prefab, "SpringManager"));
        Assert.AreEqual(58, CountComponents(prefab, "SpringBone"));
        Assert.AreEqual(17, CountComponents(prefab, "SpringCapsuleCollider"));
        Assert.AreEqual(2, CountComponents(prefab, "SpringSphereCollider"));
        Assert.AreEqual(0, CountComponents(prefab, "SpringPanelCollider"));

        MonoBehaviour manager = FindComponent(prefab, "SpringManager");
        Assert.IsNotNull(manager);
        var serializedManager = new SerializedObject(manager);
        Assert.IsFalse(serializedManager.FindProperty("collideWithGround").boolValue);

        Transform leftEyeLight = FindTransform(prefab.transform, "LIGHT_EyeHL_L");
        Transform rightEyeLight = FindTransform(prefab.transform, "LIGHT_EyeHL_R");
        Assert.IsNotNull(leftEyeLight);
        Assert.IsNotNull(rightEyeLight);
        Assert.IsFalse(leftEyeLight.gameObject.activeSelf);
        Assert.IsFalse(rightEyeLight.gameObject.activeSelf);

        Animator[] animators = prefab.GetComponentsInChildren<Animator>(true);
        Assert.AreEqual(
            1,
            animators.Length,
            string.Join(", ", animators.Select(animator =>
                $"{animator.name}: controller={animator.runtimeAnimatorController?.name ?? "null"}")));
        Assert.IsNotNull(animators[0].runtimeAnimatorController);
        Assert.IsFalse(prefab.GetComponentsInChildren<Component>(true).Any(component => component == null));
    }

    [Test]
    public void SpringManager_WhenAvatarMoves_RotatesSecondaryBones()
    {
        GameObject instance = InstantiatePlayer();
        MonoBehaviour manager = FindComponent(instance, "SpringManager");
        MonoBehaviour[] bones = FindComponents(instance, "SpringBone");
        Assert.IsNotNull(manager);
        Assert.AreEqual(58, bones.Length);

        InvokeNonPublic(manager, "Awake");
        InvokeNonPublic(manager, "Start");
        Quaternion[] initialRotations = bones.Select(bone => bone.transform.localRotation).ToArray();

        manager.transform.position += new Vector3(0.75f, 0f, 0f);
        MethodInfo updateDynamics = manager.GetType().GetMethod(
            "UpdateDynamics", BindingFlags.Public | BindingFlags.Instance);
        Assert.IsNotNull(updateDynamics);
        for (int frame = 0; frame < 8; frame++)
        {
            updateDynamics.Invoke(manager, null);
        }

        float largestRotation = bones
            .Select((bone, index) => Quaternion.Angle(initialRotations[index], bone.transform.localRotation))
            .Max();
        Assert.Greater(largestRotation, 0.1f);
    }

    [Test]
    public void ServerStrip_RemovesAllSecondaryMotionComponents()
    {
        GameObject instance = InstantiatePlayer();
        ServerEntityStripPolicy.Install();
        NetworkEntitySpawner.ConfigureSpawnedInstance(instance, false);

        Assert.AreEqual(0, CountComponents(instance, "SpringManager"));
        Assert.AreEqual(0, CountComponents(instance, "SpringBone"));
        Assert.AreEqual(0, CountComponents(instance, "SpringCapsuleCollider"));
        Assert.AreEqual(0, CountComponents(instance, "SpringSphereCollider"));
    }

    private GameObject InstantiatePlayer()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PlayerPrefabPath);
        GameObject instance = Object.Instantiate(prefab);
        _instances.Add(instance);
        return instance;
    }

    private static MonoBehaviour FindComponent(GameObject root, string typeName)
    {
        return FindComponents(root, typeName).FirstOrDefault();
    }

    private static MonoBehaviour[] FindComponents(GameObject root, string typeName)
    {
        return root.GetComponentsInChildren<MonoBehaviour>(true)
            .Where(component => component != null && component.GetType().Name == typeName)
            .ToArray();
    }

    private static int CountComponents(GameObject root, string typeName)
    {
        return FindComponents(root, typeName).Length;
    }

    private static Transform FindTransform(Transform root, string name)
    {
        return root.GetComponentsInChildren<Transform>(true).FirstOrDefault(child => child.name == name);
    }

    private static void InvokeNonPublic(object target, string methodName)
    {
        MethodInfo method = target.GetType().GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(method, methodName);
        method.Invoke(target, null);
    }
}
