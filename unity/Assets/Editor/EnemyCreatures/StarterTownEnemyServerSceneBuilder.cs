using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class StarterTownEnemyServerSceneBuilder
{
    public const string ClientScenePath = "Assets/_Client/Scenes/StarterTown/StarterTown.unity";
    public const string ServerScenePath = "Assets/_Server/Scenes/StarterTown.unity";

    [MenuItem("SeamlessMMO/Enemy Creatures/Connect StarterTown Server Scene")]
    public static void Configure()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Stop Play mode before configuring the server scene.");
        var layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(StarterTownEnemyCreatureBuilder.LayoutAssetPath);
        if (layout == null)
            throw new InvalidOperationException("Configure StarterTown enemy assets first.");
        Scene previous = SceneManager.GetActiveScene();
        bool created = AssetDatabase.LoadAssetAtPath<SceneAsset>(ServerScenePath) == null;
        if (created && !AssetDatabase.CopyAsset(ClientScenePath, ServerScenePath))
            throw new IOException("Could not create the StarterTown server scene copy.");
        Scene serverScene = EditorSceneManager.OpenScene(ServerScenePath, OpenSceneMode.Additive);
        try
        {
            SceneManager.SetActiveScene(serverScene);
            if (created)
            {
                foreach (GameObject root in serverScene.GetRootGameObjects())
                    if (root.CompareTag("EditorOnly") || root.name == "28_Player_Scale_Reference_EDITOR_ONLY")
                        UnityEngine.Object.DestroyImmediate(root);
                Seamless.EditorTools.ClientToServerSceneConverter.ConvertScene(serverScene, default);
            }
            Server server = serverScene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<Server>(true)).Single();
            EnemyFieldDirector director = server.GetComponent<EnemyFieldDirector>() ?? server.gameObject.AddComponent<EnemyFieldDirector>();
            director.ConfigureLayoutForEditor(layout);
            var connector = new SerializedObject(server.GetComponent<GatewayConnector>());
            connector.FindProperty("zoneIntId").intValue = StarterTownEnemyCreatureBuilder.DefaultZoneIntId;
            var spawn = serverScene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren<PlayerSpawnPoint>(true)).Single();
            connector.FindProperty("playerRespawnPosition").vector3Value = spawn.Position;
            connector.ApplyModifiedPropertiesWithoutUndo();
            var registrar = new SerializedObject(server.GetComponent<ZoneManagerRegistrar>());
            registrar.FindProperty("zoneName").stringValue = "StarterTown";
            registrar.ApplyModifiedPropertiesWithoutUndo();
            EditorSceneManager.MarkSceneDirty(serverScene);
            if (!EditorSceneManager.SaveScene(serverScene))
                throw new IOException("Could not save the StarterTown server scene.");
        }
        finally
        {
            if (previous.IsValid() && previous.isLoaded)
                SceneManager.SetActiveScene(previous);
            EditorSceneManager.CloseScene(serverScene, true);
        }
        RegisterWorldScene();
        RegisterEnemies();
        var scenes = EditorBuildSettings.scenes.ToList();
        foreach (string path in new[] { ClientScenePath, ServerScenePath })
            if (!scenes.Any(scene => scene.path == path))
                scenes.Add(new EditorBuildSettingsScene(path, true));
        EditorBuildSettings.scenes = scenes.ToArray();
    }

    private static void RegisterWorldScene()
    {
        var catalog = Resources.Load<AdminWorldSceneCatalog>(AdminWorldSceneCatalog.ResourcePath);
        if (catalog == null)
            throw new InvalidOperationException("The world scene catalog is missing.");
        var serialized = new SerializedObject(catalog);
        SerializedProperty scenes = serialized.FindProperty("_scenes");
        for (int i = 0; i < scenes.arraySize; i++)
            if (scenes.GetArrayElementAtIndex(i).FindPropertyRelative("ZoneName").stringValue == "StarterTown")
                return;
        int index = scenes.arraySize++;
        SerializedProperty entry = scenes.GetArrayElementAtIndex(index);
        entry.FindPropertyRelative("ZoneName").stringValue = "StarterTown";
        entry.FindPropertyRelative("ClientScene").stringValue = ClientScenePath;
        entry.FindPropertyRelative("ServerScene").stringValue = ServerScenePath;
        serialized.ApplyModifiedPropertiesWithoutUndo();
        AssetDatabase.SaveAssetIfDirty(catalog);
    }

    private static void RegisterEnemies()
    {
        var catalog = Resources.Load<AdminEnemyCatalog>("Admin/EnemyCatalog");
        if (catalog == null)
            throw new InvalidOperationException("The enemy catalog is missing.");
        var serialized = new SerializedObject(catalog);
        SerializedProperty definitions = serialized.FindProperty("_definitions");
        foreach (string name in new[] { "StarterTownSlime", "StarterTownHornRabbit", "StarterTownWildBoar" })
        {
            var definition = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(StarterTownEnemyCreatureBuilder.DefinitionRoot + name + ".asset");
            bool exists = false;
            for (int i = 0; i < definitions.arraySize; i++)
                exists |= definitions.GetArrayElementAtIndex(i).objectReferenceValue == definition;
            if (!exists)
                definitions.GetArrayElementAtIndex(definitions.arraySize++).objectReferenceValue = definition;
        }
        serialized.ApplyModifiedPropertiesWithoutUndo();
        AssetDatabase.SaveAssetIfDirty(catalog);
    }
}
