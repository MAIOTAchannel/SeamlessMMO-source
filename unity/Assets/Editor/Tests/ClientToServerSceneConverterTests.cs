using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Seamless.EditorTools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.SceneManagement;

public class ClientToServerSceneConverterTests
{
    private readonly List<Scene> _scenes = new();

    [TearDown]
    public void TearDown()
    {
        foreach (Scene scene in _scenes.Where(scene => scene.IsValid() && scene.isLoaded))
            EditorSceneManager.ClosePreviewScene(scene);
        _scenes.Clear();
    }

    [Test]
    public void ConvertScene_PreservesPhysicsAndServerSettingsWhileRemovingClientPresentation()
    {
        Scene clientScene = CreateScene();
        Scene serverTemplateScene = CreateScene();

        GameObject environment = CreateGameObject(clientScene, "Environment");
        BoxCollider boxCollider = environment.AddComponent<BoxCollider>();
        environment.AddComponent<MeshFilter>();
        environment.AddComponent<MeshRenderer>();
        environment.AddComponent<Animator>();
        environment.AddComponent<AudioSource>();
        GameObject spawnPoint = new("SpawnPoint");
        spawnPoint.transform.SetParent(environment.transform);
        PlayerSpawnPoint playerSpawnPoint = spawnPoint.AddComponent<PlayerSpawnPoint>();

        GameObject terrainObject = CreateGameObject(clientScene, "Terrain");
        TerrainCollider terrainCollider = terrainObject.AddComponent<TerrainCollider>();
        terrainObject.AddComponent<Terrain>();

        GameObject userInterface = CreateGameObject(clientScene, "UserInterface");
        userInterface.AddComponent<Canvas>();
        userInterface.AddComponent<CanvasScaler>();
        userInterface.AddComponent<GraphicRaycaster>();
        var image = new GameObject("Image", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        SceneManager.MoveGameObjectToScene(image, clientScene);
        image.transform.SetParent(userInterface.transform);

        GameObject clientNetworkManager = CreateGameObject(clientScene, "NetworkManager");
        clientNetworkManager.AddComponent<Client>();
        GameObject clientSystems = CreateGameObject(clientScene, "Systems");
        clientSystems.AddComponent<ClientMovementSystem>();

        GameObject serverNetworkManager = CreateGameObject(serverTemplateScene, "NetworkManager");
        Server templateServer = serverNetworkManager.AddComponent<Server>();
        serverNetworkManager.AddComponent<NetworkSendQueue>();
        GameObject serverSettings = CreateGameObject(serverTemplateScene, "ServerSettings");
        ZoneManagerRegistrar templateRegistrar = serverSettings.AddComponent<ZoneManagerRegistrar>();
        GatewayConnector templateGateway = serverSettings.AddComponent<GatewayConnector>();
        ZoneDrainController templateDrain = serverSettings.AddComponent<ZoneDrainController>();
        SetSerializedValue(templateDrain, "pollIntervalSec", 7f);
        SetSerializedValue(templateDrain, "drainDeadlineSec", 45f);
        SetSerializedValue(templateServer, "listenPort", 12001);
        SetSerializedValue(templateRegistrar, "zoneName", "PreservedZone");
        SetSerializedValue(templateGateway, "zoneIntId", 42);

        GameObject serverSystems = CreateGameObject(serverTemplateScene, "Systems");
        serverSystems.AddComponent<ServerMovementSystem>();
        GameObject boundary = CreateGameObject(serverTemplateScene, "ZoneBoundary");
        boundary.AddComponent<BoxCollider>().isTrigger = true;
        boundary.AddComponent<MeshRenderer>();
        boundary.AddComponent<ZoneBoundaryTrigger>();
        GameObject colliderOnlyRoot = CreateGameObject(serverTemplateScene, "ServerColliderOnly");
        colliderOnlyRoot.AddComponent<SphereCollider>();

        ClientToServerSceneConverter.ConvertScene(clientScene, serverTemplateScene);

        Assert.Zero(FindInScene<Client>(clientScene).Count);
        Assert.Zero(FindInScene<ClientMovementSystem>(clientScene).Count);
        Assert.Zero(FindInScene<Renderer>(clientScene).Count);
        Assert.Zero(FindInScene<MeshFilter>(clientScene).Count);
        Assert.Zero(FindInScene<Animator>(clientScene).Count);
        Assert.Zero(FindInScene<AudioSource>(clientScene).Count);
        Assert.Zero(FindInScene<Canvas>(clientScene).Count);
        Assert.Zero(FindInScene<CanvasRenderer>(clientScene).Count);
        Assert.Zero(FindInScene<CanvasScaler>(clientScene).Count);
        Assert.Zero(FindInScene<GraphicRaycaster>(clientScene).Count);
        Assert.Zero(FindInScene<Image>(clientScene).Count);
        Assert.Zero(FindInScene<Terrain>(clientScene).Count);
        Assert.Contains(boxCollider, FindInScene<BoxCollider>(clientScene));
        Assert.Contains(terrainCollider, FindInScene<TerrainCollider>(clientScene));
        Assert.IsNotNull(spawnPoint);

        Server convertedServer = FindInScene<Server>(clientScene).Single();
        Assert.AreEqual(12001, GetSerializedValue(convertedServer, "listenPort").intValue);
        Assert.AreEqual("PreservedZone", GetSerializedValue(
            FindInScene<ZoneManagerRegistrar>(clientScene).Single(), "zoneName").stringValue);
        Assert.AreEqual(42, GetSerializedValue(
            FindInScene<GatewayConnector>(clientScene).Single(), "zoneIntId").intValue);
        Assert.AreSame(convertedServer.gameObject, FindInScene<ZoneManagerRegistrar>(clientScene).Single().gameObject);
        Assert.AreSame(convertedServer.gameObject, FindInScene<GatewayConnector>(clientScene).Single().gameObject);
        ZoneDrainController convertedDrain = FindInScene<ZoneDrainController>(clientScene).Single();
        Assert.AreSame(convertedServer.gameObject, convertedDrain.gameObject);
        Assert.AreEqual(7f, GetSerializedValue(convertedDrain, "pollIntervalSec").floatValue);
        Assert.AreEqual(45f, GetSerializedValue(convertedDrain, "drainDeadlineSec").floatValue);
        Assert.AreEqual(1, FindInScene<NetworkSendQueue>(clientScene).Count);
        ServerMovementSystem convertedMovementSystem =
            FindInScene<ServerMovementSystem>(clientScene).Single();
        Assert.AreSame(playerSpawnPoint, convertedMovementSystem.SpawnPointForEditor);
        Assert.AreEqual(1, FindInScene<ZoneBoundaryTrigger>(clientScene).Count);
        Assert.Zero(clientScene.GetRootGameObjects().Count(root => root.name == "ServerColliderOnly"));
        Assert.Zero(FindInScene<SphereCollider>(clientScene).Count);
    }

    [Test]
    public void ConvertScene_PreservesColliderOnlyTemplateRootWhenAllRootsAreSelected()
    {
        Scene clientScene = CreateScene();
        Scene serverTemplateScene = CreateScene();
        GameObject colliderOnlyRoot = CreateGameObject(serverTemplateScene, "ServerColliderOnly");
        colliderOnlyRoot.AddComponent<SphereCollider>();

        ClientToServerSceneConverter.ConvertScene(clientScene, serverTemplateScene, true);

        Assert.AreEqual(1, clientScene.GetRootGameObjects().Count(root => root.name == "ServerColliderOnly"));
        Assert.AreEqual(1, FindInScene<SphereCollider>(clientScene).Count);
        ZoneDrainController defaultDrain = FindInScene<ZoneDrainController>(clientScene).Single();
        Assert.AreEqual(3f, GetSerializedValue(defaultDrain, "pollIntervalSec").floatValue);
        Assert.AreEqual(60f, GetSerializedValue(defaultDrain, "drainDeadlineSec").floatValue);
    }

    [Test]
    public void GetValidationError_AcceptsSelectableScenePaths()
    {
        string error = ClientToServerSceneConverter.GetValidationError(
            ClientToServerSceneConverter.ClientScenePath,
            ClientToServerSceneConverter.ServerScenePath,
            "Assets/_Server/Scenes/SelectableServerScene.unity");

        Assert.IsNull(error);
    }

    [Test]
    public void GetValidationError_RejectsSameClientAndOutputScene()
    {
        string error = ClientToServerSceneConverter.GetValidationError(
            ClientToServerSceneConverter.ClientScenePath,
            ClientToServerSceneConverter.ServerScenePath,
            ClientToServerSceneConverter.ClientScenePath);

        Assert.IsNotNull(error);
    }

    [Test]
    public void GetValidationError_RejectsOutputOutsideAssets()
    {
        string error = ClientToServerSceneConverter.GetValidationError(
            ClientToServerSceneConverter.ClientScenePath,
            ClientToServerSceneConverter.ServerScenePath,
            "../SelectableServerScene.unity");

        Assert.IsNotNull(error);
    }

    [Test]
    public void WindowOnEnable_PreservesNewOutputPathAfterReload()
    {
        ClientToServerSceneConverterWindow window =
            ScriptableObject.CreateInstance<ClientToServerSceneConverterWindow>();
        try
        {
            var serializedWindow = new SerializedObject(window);
            serializedWindow.FindProperty("_outputScenePath").stringValue =
                "Assets/_Server/Scenes/NewServerScene.unity";
            serializedWindow.FindProperty("_outputScene").objectReferenceValue =
                AssetDatabase.LoadAssetAtPath<SceneAsset>(ClientToServerSceneConverter.ServerScenePath);
            serializedWindow.ApplyModifiedPropertiesWithoutUndo();

            MethodInfo onEnable = typeof(ClientToServerSceneConverterWindow).GetMethod(
                "OnEnable", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(onEnable);
            onEnable.Invoke(window, null);

            serializedWindow.Update();
            Assert.AreEqual(
                "Assets/_Server/Scenes/NewServerScene.unity",
                serializedWindow.FindProperty("_outputScenePath").stringValue);
            Assert.IsNull(serializedWindow.FindProperty("_outputScene").objectReferenceValue);
        }
        finally
        {
            Object.DestroyImmediate(window);
        }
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

    private static List<T> FindInScene<T>(Scene scene) where T : Component
    {
        return scene.GetRootGameObjects()
            .SelectMany(root => root.GetComponentsInChildren<T>(true))
            .ToList();
    }

    private static void SetSerializedValue(Object target, string propertyName, object value)
    {
        var serializedObject = new SerializedObject(target);
        SerializedProperty property = serializedObject.FindProperty(propertyName);
        Assert.IsNotNull(property);
        switch (value)
        {
            case int intValue:
                property.intValue = intValue;
                break;
            case float floatValue:
                property.floatValue = floatValue;
                break;
            case string stringValue:
                property.stringValue = stringValue;
                break;
        }
        serializedObject.ApplyModifiedPropertiesWithoutUndo();
    }

    private static SerializedProperty GetSerializedValue(Object target, string propertyName)
    {
        var serializedObject = new SerializedObject(target);
        SerializedProperty property = serializedObject.FindProperty(propertyName);
        Assert.IsNotNull(property);
        return property;
    }
}
