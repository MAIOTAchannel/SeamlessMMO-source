using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// HauntedVillage の東側導線について、Terrain 上の地面と立ち位置の障害物を機械調査します。
/// </summary>
public static class AdventureTrailGroundSurvey
{
    internal const string ClientScenePath = "Assets/_Client/Scenes/HauntedVillage.unity";
    internal const string RuntimePlayerPrefabPath = "Assets/_Shared/Prefab/Capsule.prefab";
    internal const string OutputArgument = "-adventureGroundSurveyOutput";
    internal const int EastColumnCount = 7;
    internal const int NorthSouthRowCount = 7;
    internal const float EastStepMeters = 15f;
    internal const float NorthSouthStepMeters = 10f;
    internal const int ExpectedProbeCount = EastColumnCount * NorthSouthRowCount;

    private const float ProbeHeightMarginMeters = 100f;
    private const float PlayerGroundClearanceMeters = 0.05f;

    [Serializable]
    public sealed class Survey
    {
        public string scenePath;
        public Vector3 originSpawnPosition;
        public RuntimeCapsuleShape runtimeCapsule = new();
        public List<ProbeResult> probes = new();
    }

    /// <summary>Entity/Player の実行時 CapsuleCollider と PlayerMovement の衝突設定です。</summary>
    [Serializable]
    public sealed class RuntimeCapsuleShape
    {
        public string prefabPath;
        public Vector3 centerOffset;
        public Vector3 axis;
        public Vector3 lossyScale;
        public float radiusMeters;
        public float heightMeters;
        public int collisionMask;
        public float skinWidthMeters;
        public float maximumSlopeDegrees;
    }

    [Serializable]
    public sealed class ProbeResult
    {
        public Vector2 requestedXZ;
        public bool hasGroundHit;
        public Vector3 hitPosition;
        public Vector3 normal;
        public float slopeDegrees;
        public string terrainColliderPath;
        public string terrainAssetPath;
        public List<string> blockingColliderPaths = new();
    }

    private sealed class TerrainTarget
    {
        public TerrainCollider collider;
        public string hierarchyPath;
        public string assetPath;
    }

    /// <summary><c>-executeMethod AdventureTrailGroundSurvey.Run</c> 用のCLI入口です。</summary>
    public static void Run()
    {
        string outputPath = ReadRequiredAbsoluteArgument(
            Environment.GetCommandLineArgs(),
            OutputArgument);
        WriteSurvey(outputPath);
    }

    internal static Survey CreateSurvey()
    {
        Scene scene = default;
        bool openedBySurvey = false;
        try
        {
            scene = SceneManager.GetSceneByPath(ClientScenePath);
            if (!scene.IsValid() || !scene.isLoaded)
            {
                scene = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Additive);
                openedBySurvey = true;
            }

            return SurveyScene(scene);
        }
        finally
        {
            if (openedBySurvey && scene.IsValid() && scene.isLoaded)
                EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }

    internal static void WriteSurvey(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath) || !Path.IsPathRooted(outputPath))
            throw new ArgumentException("出力先には絶対パスが必要です。", nameof(outputPath));

        string fullPath = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            throw new ArgumentException("出力先ディレクトリを解決できません。", nameof(outputPath));

        Directory.CreateDirectory(directory);
        string json = JsonUtility.ToJson(CreateSurvey(), prettyPrint: true);
        File.WriteAllText(fullPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static Survey SurveyScene(Scene scene)
    {
        PlayerSpawnPoint spawn = FindSingle<PlayerSpawnPoint>(scene);
        List<TerrainTarget> terrains = CollectTerrainTargets(scene);
        if (terrains.Count == 0)
            throw new InvalidOperationException($"{scene.path} に有効な TerrainCollider がありません。");

        float rayOriginY = float.NegativeInfinity;
        float rayEndY = float.PositiveInfinity;
        foreach (TerrainTarget terrain in terrains)
        {
            rayOriginY = Mathf.Max(rayOriginY, terrain.collider.bounds.max.y + ProbeHeightMarginMeters);
            rayEndY = Mathf.Min(rayEndY, terrain.collider.bounds.min.y - ProbeHeightMarginMeters);
        }

        var survey = new Survey
        {
            scenePath = ClientScenePath,
            originSpawnPosition = spawn.Position,
            runtimeCapsule = MeasureRuntimeCapsule(),
        };
        for (int eastIndex = 0; eastIndex < EastColumnCount; eastIndex++)
        {
            float x = spawn.Position.x + eastIndex * EastStepMeters;
            for (int rowIndex = 0; rowIndex < NorthSouthRowCount; rowIndex++)
            {
                float zOffset = (rowIndex - (NorthSouthRowCount / 2)) * NorthSouthStepMeters;
                float z = spawn.Position.z + zOffset;
                survey.probes.Add(ProbeTerrain(
                    scene,
                    terrains,
                    new Vector2(x, z),
                    rayOriginY,
                    rayOriginY - rayEndY,
                    survey.runtimeCapsule));
            }
        }

        return survey;
    }

    private static ProbeResult ProbeTerrain(
        Scene scene,
        IReadOnlyList<TerrainTarget> terrains,
        Vector2 requestedXZ,
        float rayOriginY,
        float rayDistance,
        RuntimeCapsuleShape runtimeCapsule)
    {
        var result = new ProbeResult { requestedXZ = requestedXZ };
        var ray = new Ray(new Vector3(requestedXZ.x, rayOriginY, requestedXZ.y), Vector3.down);
        RaycastHit nearestHit = default;
        TerrainTarget nearestTerrain = null;

        foreach (TerrainTarget terrain in terrains)
        {
            if (!terrain.collider.Raycast(ray, out RaycastHit hit, rayDistance))
                continue;
            if (nearestTerrain != null && hit.distance >= nearestHit.distance)
                continue;

            nearestHit = hit;
            nearestTerrain = terrain;
        }

        if (nearestTerrain == null)
            return result;

        result.hasGroundHit = true;
        result.hitPosition = nearestHit.point;
        result.normal = nearestHit.normal;
        result.slopeDegrees = Vector3.Angle(nearestHit.normal, Vector3.up);
        result.terrainColliderPath = nearestTerrain.hierarchyPath;
        result.terrainAssetPath = nearestTerrain.assetPath;

        GetCapsuleAtGround(nearestHit.point, runtimeCapsule, out Vector3 lowerCenter, out Vector3 upperCenter);
        Collider[] overlappingColliders = Physics.OverlapCapsule(
            lowerCenter,
            upperCenter,
            runtimeCapsule.radiusMeters,
            runtimeCapsule.collisionMask,
            QueryTriggerInteraction.Ignore);

        var uniquePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (Collider collider in overlappingColliders)
        {
            if (collider == null || collider is TerrainCollider || collider.gameObject.scene != scene)
                continue;
            uniquePaths.Add(GetHierarchyPath(collider.transform));
        }

        result.blockingColliderPaths.AddRange(uniquePaths);
        result.blockingColliderPaths.Sort(StringComparer.Ordinal);
        return result;
    }

    internal static RuntimeCapsuleShape MeasureRuntimeCapsule()
    {
        GameObject playerPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(RuntimePlayerPrefabPath);
        if (playerPrefab == null)
            throw new InvalidOperationException($"Player prefab '{RuntimePlayerPrefabPath}' がありません。");

        PlayerMovement movement = playerPrefab.GetComponentInChildren<PlayerMovement>(includeInactive: true);
        if (movement == null)
            throw new InvalidOperationException($"Player prefab '{RuntimePlayerPrefabPath}' に PlayerMovement がありません。");

        CapsuleCollider collider = movement.GetComponent<CapsuleCollider>();
        if (collider == null)
            throw new InvalidOperationException($"Player prefab '{RuntimePlayerPrefabPath}' の PlayerMovement に CapsuleCollider がありません。");

        var serializedMovement = new SerializedObject(movement);
        SerializedProperty collisionMask = serializedMovement.FindProperty("collisionMask");
        SerializedProperty skinWidth = serializedMovement.FindProperty("skinWidth");
        SerializedProperty maxSlopeAngle = serializedMovement.FindProperty("maxSlopeAngle");
        if (collisionMask == null || skinWidth == null || maxSlopeAngle == null)
            throw new InvalidOperationException("PlayerMovement の衝突設定が見つかりません。");

        Transform root = playerPrefab.transform;
        Vector3 axis = collider.direction switch
        {
            0 => collider.transform.right,
            2 => collider.transform.forward,
            _ => collider.transform.up,
        };
        Vector3 scale = collider.transform.lossyScale;
        float heightScale = collider.direction switch
        {
            0 => Mathf.Abs(scale.x),
            2 => Mathf.Abs(scale.z),
            _ => Mathf.Abs(scale.y),
        };
        float radiusScale = collider.direction switch
        {
            0 => Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)),
            2 => Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y)),
            _ => Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z)),
        };

        return new RuntimeCapsuleShape
        {
            prefabPath = RuntimePlayerPrefabPath,
            centerOffset = root.InverseTransformPoint(collider.transform.TransformPoint(collider.center)),
            axis = root.InverseTransformDirection(axis).normalized,
            lossyScale = scale,
            radiusMeters = collider.radius * radiusScale,
            heightMeters = Mathf.Max(collider.height * heightScale, collider.radius * radiusScale * 2f),
            collisionMask = collisionMask.intValue,
            skinWidthMeters = skinWidth.floatValue,
            maximumSlopeDegrees = maxSlopeAngle.floatValue,
        };
    }

    internal static void GetCapsuleAtGround(
        Vector3 groundPosition,
        RuntimeCapsuleShape runtimeCapsule,
        out Vector3 lowerCenter,
        out Vector3 upperCenter)
    {
        if (runtimeCapsule == null || runtimeCapsule.radiusMeters <= 0f ||
            runtimeCapsule.heightMeters < runtimeCapsule.radiusMeters * 2f)
        {
            throw new ArgumentException("実行時 CapsuleCollider の形状が不正です。", nameof(runtimeCapsule));
        }

        Vector3 axis = runtimeCapsule.axis.sqrMagnitude > 0.0001f
            ? runtimeCapsule.axis.normalized
            : Vector3.up;
        float halfSegment = runtimeCapsule.heightMeters * 0.5f - runtimeCapsule.radiusMeters;
        Vector3 rootPosition = GetCapsuleRootPositionAtGround(groundPosition, runtimeCapsule, axis, halfSegment);
        Vector3 center = rootPosition + runtimeCapsule.centerOffset;
        lowerCenter = center - axis * halfSegment;
        upperCenter = center + axis * halfSegment;
    }

    internal static Vector3 GetCapsuleRootPositionAtGround(Vector3 groundPosition, RuntimeCapsuleShape runtimeCapsule)
    {
        if (runtimeCapsule == null || runtimeCapsule.radiusMeters <= 0f ||
            runtimeCapsule.heightMeters < runtimeCapsule.radiusMeters * 2f)
        {
            throw new ArgumentException("実行時 CapsuleCollider の形状が不正です。", nameof(runtimeCapsule));
        }

        Vector3 axis = runtimeCapsule.axis.sqrMagnitude > 0.0001f
            ? runtimeCapsule.axis.normalized
            : Vector3.up;
        float halfSegment = runtimeCapsule.heightMeters * 0.5f - runtimeCapsule.radiusMeters;
        return GetCapsuleRootPositionAtGround(groundPosition, runtimeCapsule, axis, halfSegment);
    }

    private static Vector3 GetCapsuleRootPositionAtGround(
        Vector3 groundPosition,
        RuntimeCapsuleShape runtimeCapsule,
        Vector3 axis,
        float halfSegment)
    {
        float lowestOffsetY = runtimeCapsule.centerOffset.y - Mathf.Abs(axis.y) * halfSegment - runtimeCapsule.radiusMeters;
        return new Vector3(
            groundPosition.x,
            groundPosition.y + PlayerGroundClearanceMeters - lowestOffsetY,
            groundPosition.z);
    }

    private static List<TerrainTarget> CollectTerrainTargets(Scene scene)
    {
        var results = new List<TerrainTarget>();
        foreach (TerrainCollider collider in FindComponents<TerrainCollider>(scene))
        {
            if (!collider.enabled || collider.terrainData == null || !collider.gameObject.activeInHierarchy)
                continue;
            results.Add(new TerrainTarget
            {
                collider = collider,
                hierarchyPath = GetHierarchyPath(collider.transform),
                assetPath = AssetDatabase.GetAssetPath(collider.terrainData),
            });
        }

        results.Sort((left, right) =>
        {
            int pathComparison = string.CompareOrdinal(left.hierarchyPath, right.hierarchyPath);
            return pathComparison != 0
                ? pathComparison
                : string.CompareOrdinal(left.assetPath, right.assetPath);
        });
        return results;
    }

    private static T FindSingle<T>(Scene scene) where T : Component
    {
        T result = null;
        int count = 0;
        foreach (T component in FindComponents<T>(scene))
        {
            result = component;
            count++;
        }

        if (count != 1)
            throw new InvalidOperationException($"{scene.path} の {typeof(T).Name} は1件である必要があります（現在 {count} 件）。");
        return result;
    }

    private static IEnumerable<T> FindComponents<T>(Scene scene) where T : Component
    {
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            foreach (T component in root.GetComponentsInChildren<T>(includeInactive: true))
                yield return component;
        }
    }

    private static string GetHierarchyPath(Transform transform)
    {
        string path = transform.name;
        while (transform.parent != null)
        {
            transform = transform.parent;
            path = transform.name + "/" + path;
        }

        return path;
    }

    private static string ReadRequiredAbsoluteArgument(IReadOnlyList<string> arguments, string argumentName)
    {
        for (int index = 0; index < arguments.Count - 1; index++)
        {
            if (!string.Equals(arguments[index], argumentName, StringComparison.OrdinalIgnoreCase))
                continue;

            string value = arguments[index + 1];
            if (!string.IsNullOrWhiteSpace(value) && Path.IsPathRooted(value))
                return value;
            throw new ArgumentException($"{argumentName} には絶対パスを指定してください。");
        }

        throw new ArgumentException($"必須引数 {argumentName} がありません。");
    }
}
