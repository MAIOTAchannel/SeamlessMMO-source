using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class AdventureTrailSceneSurvey
{
    internal const string ClientScenePath = "Assets/_Client/Scenes/HauntedVillage.unity";
    internal const string ServerScenePath = "Assets/_Server/Scenes/HauntedVillage.unity";
    private const string OutputArgument = "-adventureSurveyOutput";

    [Serializable]
    public sealed class Survey
    {
        public SceneSurvey client;
        public SceneSurvey server;
    }

    [Serializable]
    public sealed class SceneSurvey
    {
        public string scenePath;
        public Vector3 playerSpawnPosition;
        public bool hasPlayerSpawn;
        public string zoneName;
        public int zoneIntId;
        public Vector3 respawnPosition;
        public List<TerrainSurvey> terrains = new();
        public List<BoundarySurvey> boundaries = new();
        public List<SpawnerSurvey> spawners = new();
        public string enemyFieldLayoutPath;
    }

    [Serializable]
    public sealed class TerrainSurvey
    {
        public string name;
        public Vector3 position;
        public Vector3 size;
        public Bounds colliderBounds;
        public bool hasTerrainCollider;
    }

    [Serializable]
    public sealed class BoundarySurvey
    {
        public string name;
        public Bounds bounds;
        public string targetZoneName;
        public Vector3 transferExitDirection;
    }

    [Serializable]
    public sealed class SpawnerSurvey
    {
        public string name;
        public Vector3 position;
        public float spawnRadius;
        public string enemyId;
        public int attackDamage;
    }

    public static void Run()
    {
        string outputPath = ReadRequiredArgument(Environment.GetCommandLineArgs(), OutputArgument);
        WriteSurvey(outputPath);
    }

    internal static Survey CreateSurvey()
    {
        return new Survey
        {
            client = SurveyClientScene(),
            server = SurveyServerScene(),
        };
    }

    internal static void WriteSurvey(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("出力先が空です。", nameof(outputPath));

        string fullPath = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            throw new ArgumentException("出力先ディレクトリを解決できません。", nameof(outputPath));

        Directory.CreateDirectory(directory);
        string json = JsonUtility.ToJson(CreateSurvey(), prettyPrint: true);
        File.WriteAllText(fullPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static SceneSurvey SurveyClientScene()
    {
        return SurveyScene(ClientScenePath, scene =>
        {
            var result = new SceneSurvey { scenePath = ClientScenePath };
            foreach (PlayerSpawnPoint spawn in FindComponents<PlayerSpawnPoint>(scene))
            {
                result.playerSpawnPosition = spawn.transform.position;
                result.hasPlayerSpawn = true;
                break;
            }

            AddTerrains(scene, result.terrains);
            return result;
        });
    }

    private static SceneSurvey SurveyServerScene()
    {
        return SurveyScene(ServerScenePath, scene =>
        {
            var result = new SceneSurvey
            {
                scenePath = ServerScenePath,
                enemyFieldLayoutPath = ResolveEnemyFieldLayoutPath(null),
            };
            AddTerrains(scene, result.terrains);

            foreach (PlayerSpawnPoint spawn in FindComponents<PlayerSpawnPoint>(scene))
            {
                result.playerSpawnPosition = spawn.transform.position;
                result.hasPlayerSpawn = true;
                break;
            }

            foreach (ZoneManagerRegistrar registrar in FindComponents<ZoneManagerRegistrar>(scene))
            {
                result.zoneName = registrar.ZoneName;
                break;
            }

            foreach (GatewayConnector connector in FindComponents<GatewayConnector>(scene))
            {
                result.zoneIntId = connector.ZoneIntId;
                result.respawnPosition = ReadVector3(connector, "playerRespawnPosition");
                break;
            }

            foreach (ZoneBoundaryTrigger boundary in FindComponents<ZoneBoundaryTrigger>(scene))
            {
                BoxCollider collider = boundary.GetComponent<BoxCollider>();
                result.boundaries.Add(new BoundarySurvey
                {
                    name = boundary.name,
                    bounds = collider != null ? collider.bounds : new Bounds(boundary.transform.position, Vector3.zero),
                    targetZoneName = ReadString(boundary, "targetZoneName"),
                    transferExitDirection = ReadVector3(boundary, "transferExitDirection"),
                });
            }

            foreach (EnemySpawner spawner in FindComponents<EnemySpawner>(scene))
            {
                EnemyDefinition definition = spawner.Definition;
                result.spawners.Add(new SpawnerSurvey
                {
                    name = spawner.name,
                    position = spawner.transform.position,
                    spawnRadius = ReadFloat(spawner, "spawnRadius"),
                    enemyId = definition != null ? definition.EnemyId : string.Empty,
                    attackDamage = definition != null ? definition.AttackDamage : 0,
                });
            }

            foreach (EnemyFieldDirector director in FindComponents<EnemyFieldDirector>(scene))
            {
                result.enemyFieldLayoutPath = ResolveEnemyFieldLayoutPath(director);
                break;
            }

            return result;
        });
    }

    private static SceneSurvey SurveyScene(string scenePath, Func<Scene, SceneSurvey> survey)
    {
        Scene scene = SceneManager.GetSceneByPath(scenePath);
        bool openedBySurvey = false;
        try
        {
            if (!scene.IsValid() || !scene.isLoaded)
            {
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
                openedBySurvey = true;
            }
            return survey(scene);
        }
        finally
        {
            if (openedBySurvey && scene.IsValid() && scene.isLoaded)
                EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }

    private static void AddTerrains(Scene scene, List<TerrainSurvey> destination)
    {
        foreach (Terrain terrain in FindComponents<Terrain>(scene))
        {
            TerrainData data = terrain.terrainData;
            TerrainCollider collider = terrain.GetComponent<TerrainCollider>();
            destination.Add(new TerrainSurvey
            {
                name = terrain.name,
                position = terrain.transform.position,
                size = data != null ? data.size : Vector3.zero,
                colliderBounds = collider != null ? collider.bounds : default,
                hasTerrainCollider = collider != null,
            });
        }

        foreach (TerrainCollider collider in FindComponents<TerrainCollider>(scene))
        {
            if (collider.GetComponent<Terrain>() != null)
                continue;

            TerrainData data = collider.terrainData;
            destination.Add(new TerrainSurvey
            {
                name = collider.name,
                position = collider.transform.position,
                size = data != null ? data.size : Vector3.zero,
                colliderBounds = collider.bounds,
                hasTerrainCollider = true,
            });
        }
    }

    private static IEnumerable<T> FindComponents<T>(Scene scene) where T : Component
    {
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            foreach (T component in root.GetComponentsInChildren<T>(includeInactive: true))
                yield return component;
        }
    }

    private static SerializedProperty FindProperty(UnityEngine.Object target, string propertyName)
    {
        var serializedObject = new SerializedObject(target);
        SerializedProperty property = serializedObject.FindProperty(propertyName);
        if (property == null)
            throw new InvalidOperationException($"{target.GetType().Name}.{propertyName} が見つかりません。");
        return property.Copy();
    }

    private static string ReadString(UnityEngine.Object target, string propertyName)
    {
        return FindProperty(target, propertyName).stringValue;
    }

    private static float ReadFloat(UnityEngine.Object target, string propertyName)
    {
        return FindProperty(target, propertyName).floatValue;
    }

    private static Vector3 ReadVector3(UnityEngine.Object target, string propertyName)
    {
        return FindProperty(target, propertyName).vector3Value;
    }

    private static UnityEngine.Object ReadObjectReference(UnityEngine.Object target, string propertyName)
    {
        return FindProperty(target, propertyName).objectReferenceValue;
    }

    private static string ResolveEnemyFieldLayoutPath(EnemyFieldDirector director)
    {
        EnemyFieldLayout layout = director != null
            ? ReadObjectReference(director, "layout") as EnemyFieldLayout
            : null;
        layout ??= Resources.Load<EnemyFieldLayout>(EnemyFieldDirector.DefaultLayoutResourcePath);
        return layout != null ? AssetDatabase.GetAssetPath(layout) : string.Empty;
    }

    private static string ReadRequiredArgument(IReadOnlyList<string> arguments, string argumentName)
    {
        for (int index = 0; index < arguments.Count - 1; index++)
        {
            if (string.Equals(arguments[index], argumentName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(arguments[index + 1]))
            {
                return arguments[index + 1];
            }
        }

        throw new ArgumentException($"必須引数 {argumentName} がありません。");
    }
}
