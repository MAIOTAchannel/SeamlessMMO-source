using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seamless.EditorTools
{
    public static class DebugSceneServerConfigurator
    {
        private const string ClientDebugScenePath = "Assets/_Client/Scenes/DebugScene.unity";
        private const string ClientGrasslandScenePath = "Assets/_Client/Scenes/Grassland.unity";
        private const float DebugBoundaryHeight = 5f;
        private const string SharedGroundCollisionName = "DebugSharedGroundCollision";
        private const string SharedGroundCollisionLayerName = "DebugTransferSupport";
        private const string TagManagerAssetPath = "ProjectSettings/TagManager.asset";
        private const int FirstUserLayer = 8;
        private static readonly DebugZone[] DebugZones =
        {
            new("MM", "Debug_MM", 4, 10003, new Vector2(-50f, -50f),
                new Boundary("ToMP", new Vector3(-50f, 0f, 0f), new Vector3(100f, DebugBoundaryHeight, 4f), "Debug_MP", Vector3.forward),
                new Boundary("ToPM", new Vector3(0f, 0f, -50f), new Vector3(4f, DebugBoundaryHeight, 100f), "Debug_PM", Vector3.right)),
            new("MP", "Debug_MP", 3, 10002, new Vector2(-50f, 50f),
                new Boundary("ToMM", new Vector3(-50f, 0f, 0f), new Vector3(100f, DebugBoundaryHeight, 4f), "Debug_MM", Vector3.back),
                new Boundary("ToPP", new Vector3(0f, 0f, 50f), new Vector3(4f, DebugBoundaryHeight, 100f), "Zone_Default", Vector3.right)),
            new("PM", "Debug_PM", 2, 10001, new Vector2(50f, -50f),
                new Boundary("ToMM", new Vector3(0f, 0f, -50f), new Vector3(4f, DebugBoundaryHeight, 100f), "Debug_MM", Vector3.left),
                new Boundary("ToPP", new Vector3(50f, 0f, 0f), new Vector3(100f, DebugBoundaryHeight, 4f), "Zone_Default", Vector3.forward)),
            new("PP", "Zone_Default", 1, 10000, new Vector2(50f, 50f),
                new Boundary("ToMP", new Vector3(0f, 0f, 50f), new Vector3(4f, DebugBoundaryHeight, 100f), "Debug_MP", Vector3.left),
                new Boundary("ToPM", new Vector3(50f, 0f, 0f), new Vector3(100f, DebugBoundaryHeight, 4f), "Debug_PM", Vector3.back)),
        };

        [MenuItem("SeamlessMMO/Scenes/Configure Split Debug Server Scenes")]
        public static void ConfigureAll()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            SceneSetup[] previousSetup = Application.isBatchMode
                ? Array.Empty<SceneSetup>()
                : EditorSceneManager.GetSceneManagerSetup();

            try
            {
                foreach (DebugZone zone in DebugZones)
                    ConfigureScene(zone);

                EditorBuildSettings.scenes = new[]
                {
                    new EditorBuildSettingsScene(ClientDebugScenePath, true),
                    new EditorBuildSettingsScene(ClientGrasslandScenePath, true),
                };
                FrontendSceneGenerator.EnsureBuildSettings();

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                Debug.Log("[DebugSceneServerConfigurator] Split debug server scenes configured.");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                    return;
                }

                throw;
            }
            finally
            {
                if (!Application.isBatchMode && previousSetup.Length > 0)
                    EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            }
        }

        /// <summary>
        /// 既存の境界や検証用 object を再生成せず、座標 frame component だけを4 server sceneへ追加する。
        /// dirty worktree の scene 構成を保ったまま origin を導入するための専用入口。
        /// </summary>
        [MenuItem("SeamlessMMO/Scenes/Configure Split Debug Coordinate Origins Only")]
        public static void ConfigureCoordinateOriginsOnly()
        {
            SceneSetup[] previousSetup = EditorSceneManager.GetSceneManagerSetup();
            try
            {
                foreach (DebugZone zone in DebugZones)
                {
                    string scenePath = $"Assets/_Server/Scenes/DebugScene_{zone.Key}.unity";
                    Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    Server server = FindComponents<Server>(scene).Single();
                    ServerZoneCoordinateOrigin origin = server.GetComponent<ServerZoneCoordinateOrigin>();
                    if (origin == null)
                        origin = server.gameObject.AddComponent<ServerZoneCoordinateOrigin>();
                    origin.ConfigureForEditor(zone.Center.x, 0d, zone.Center.y);
                    EditorUtility.SetDirty(origin);
                    EditorSceneManager.MarkSceneDirty(scene);
                    if (!EditorSceneManager.SaveScene(scene))
                        throw new InvalidOperationException($"Failed to save coordinate origin: {scenePath}");
                }
                AssetDatabase.SaveAssets();
            }
            finally
            {
                if (previousSetup.Length > 0)
                    EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            }
        }

        private static void ConfigureScene(DebugZone zone)
        {
            string scenePath = $"Assets/_Server/Scenes/DebugScene_{zone.Key}.unity";
            Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);

            ClientToServerSceneConverter.ConvertScene(scene, default);

            Server server = FindComponents<Server>(scene).Single();
            GameObject networkManager = server.gameObject;
            ZoneManagerRegistrar registrar = networkManager.GetComponent<ZoneManagerRegistrar>();
            GatewayConnector gateway = networkManager.GetComponent<GatewayConnector>();
            ServerZoneCoordinateOrigin coordinateOrigin = EnsureCoordinateOrigin(networkManager, zone.Center.x, 0d, zone.Center.y);
            if (networkManager.GetComponent<ZoneDrainController>() == null)
                networkManager.AddComponent<ZoneDrainController>();

            SetSerializedString(registrar, "zoneName", zone.ZoneName);
            SetSerializedInt(registrar, "listenPort", zone.ListenPort);
            SetSerializedInt(server, "listenPort", zone.ListenPort);
            SetSerializedInt(gateway, "zoneIntId", zone.ZoneIntId);
            // Debug scenes are authored as one continuous world.  Each dedicated scene starts in
            // its own local frame while preserving the authored boundary layout for designers.
            SetSerializedVector3(
                gateway,
                "playerRespawnPosition",
                new Vector3(zone.Center.x, zone.Key == "PP" ? 5f : 1.5f, zone.Center.y));

            GameObject plane = scene.GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<Transform>(true))
                .Select(transform => transform.gameObject)
                .Single(gameObject => gameObject.name == $"{zone.Key}Zone");
            Vector3 planePosition = plane.transform.position;
            if (Mathf.Abs(planePosition.x - zone.Center.x) > 0.001f ||
                Mathf.Abs(planePosition.z - zone.Center.y) > 0.001f)
            {
                throw new InvalidOperationException(
                    $"Unexpected {zone.Key} plane position: {planePosition}");
            }

            GameObject existingRoot = scene.GetRootGameObjects()
                .FirstOrDefault(root => root.name == "ZoneBoundaries");
            foreach (ZoneBoundaryTrigger legacyBoundary in FindComponents<ZoneBoundaryTrigger>(scene))
                UnityEngine.Object.DestroyImmediate(legacyBoundary);
            if (existingRoot != null)
                UnityEngine.Object.DestroyImmediate(existingRoot);

            var boundaryRoot = new GameObject("ZoneBoundaries");
            SceneManager.MoveGameObjectToScene(boundaryRoot, scene);
            foreach (Boundary boundary in zone.Boundaries)
                CreateBoundary(boundaryRoot.transform, boundary);

            int sharedGroundLayer = EnsureSharedGroundCollisionLayer();
            GameObject existingSharedGround = scene.GetRootGameObjects()
                .FirstOrDefault(root => root.name == SharedGroundCollisionName);
            if (existingSharedGround != null)
                UnityEngine.Object.DestroyImmediate(existingSharedGround);
            CreateSharedGroundCollision(scene, sharedGroundLayer);

            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene))
                throw new InvalidOperationException($"Failed to save scene: {scenePath}");
        }

        private static void CreateBoundary(Transform parent, Boundary boundary)
        {
            var gameObject = new GameObject(boundary.Name);
            gameObject.transform.SetParent(parent, false);
            // Boundary.Position is the shared-zone seam. Keep the exit face on that seam,
            // while placing the whole trigger volume over this zone's floor.
            Vector3 sourceSideCenter = GetSourceSideBoundaryCenter(boundary);
            gameObject.transform.SetPositionAndRotation(sourceSideCenter + Vector3.up * 2.5f, Quaternion.identity);
            gameObject.transform.localScale = boundary.Size;

            BoxCollider collider = gameObject.AddComponent<BoxCollider>();
            collider.isTrigger = true;

            ZoneBoundaryTrigger trigger = gameObject.AddComponent<ZoneBoundaryTrigger>();
            SetSerializedString(trigger, "targetZoneName", boundary.TargetZoneName);
            SetSerializedVector3(trigger, "transferExitDirection", boundary.ExitDirection);
        }

        private static Vector3 GetSourceSideBoundaryCenter(Boundary boundary)
        {
            Vector3 exitDirection = boundary.ExitDirection.normalized;
            float depth =
                Mathf.Abs(exitDirection.x) * boundary.Size.x +
                Mathf.Abs(exitDirection.y) * boundary.Size.y +
                Mathf.Abs(exitDirection.z) * boundary.Size.z;
            return boundary.Position - exitDirection * (depth * 0.5f);
        }

        private static void CreateSharedGroundCollision(Scene scene, int layer)
        {
            var ground = new GameObject(SharedGroundCollisionName);
            ground.layer = layer;
            ground.transform.SetPositionAndRotation(new Vector3(0f, -0.1f, 0f), Quaternion.identity);
            SceneManager.MoveGameObjectToScene(ground, scene);

            BoxCollider collider = ground.AddComponent<BoxCollider>();
            collider.size = new Vector3(200f, 0.2f, 200f);
            collider.isTrigger = false;
        }

        /// <summary>
        /// デバッグ転送中だけ隣接ゾーン上でプレイヤーを支える床の専用レイヤーを確保する。
        /// EnemySpawner の既定 Default マスクには含めず、既存レイヤーは変更しない。
        /// </summary>
        private static int EnsureSharedGroundCollisionLayer()
        {
            UnityEngine.Object[] assets = AssetDatabase.LoadAllAssetsAtPath(TagManagerAssetPath);
            if (assets.Length != 1)
                throw new InvalidOperationException($"Could not load {TagManagerAssetPath}.");

            var tagManager = new SerializedObject(assets[0]);
            SerializedProperty layers = tagManager.FindProperty("layers");
            if (layers == null || !layers.isArray)
                throw new InvalidOperationException("TagManager layers property is unavailable.");

            for (int index = FirstUserLayer; index < layers.arraySize; index++)
            {
                if (layers.GetArrayElementAtIndex(index).stringValue == SharedGroundCollisionLayerName)
                    return index;
            }

            for (int index = FirstUserLayer; index < layers.arraySize; index++)
            {
                SerializedProperty layer = layers.GetArrayElementAtIndex(index);
                if (!string.IsNullOrEmpty(layer.stringValue))
                    continue;

                layer.stringValue = SharedGroundCollisionLayerName;
                tagManager.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.SaveAssets();
                return index;
            }

            throw new InvalidOperationException(
                $"No empty user layer is available for {SharedGroundCollisionLayerName}.");
        }

        private static ServerZoneCoordinateOrigin EnsureCoordinateOrigin(GameObject target, double x, double y, double z)
        {
            ServerZoneCoordinateOrigin origin = target.GetComponent<ServerZoneCoordinateOrigin>();
            if (origin == null)
                origin = target.AddComponent<ServerZoneCoordinateOrigin>();
            origin.ConfigureForEditor(x, y, z);
            EditorUtility.SetDirty(origin);
            return origin;
        }

        private static List<T> FindComponents<T>(Scene scene) where T : Component
        {
            var result = new List<T>();
            foreach (GameObject root in scene.GetRootGameObjects())
                result.AddRange(root.GetComponentsInChildren<T>(true));
            return result;
        }

        private static void SetSerializedString(UnityEngine.Object target, string propertyName, string value)
        {
            var serializedObject = new SerializedObject(target);
            serializedObject.FindProperty(propertyName).stringValue = value;
            serializedObject.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void SetSerializedInt(UnityEngine.Object target, string propertyName, int value)
        {
            var serializedObject = new SerializedObject(target);
            serializedObject.FindProperty(propertyName).intValue = value;
            serializedObject.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void SetSerializedVector3(
            UnityEngine.Object target,
            string propertyName,
            Vector3 value)
        {
            var serializedObject = new SerializedObject(target);
            serializedObject.FindProperty(propertyName).vector3Value = value;
            serializedObject.ApplyModifiedPropertiesWithoutUndo();
        }

        private sealed class DebugZone
        {
            public DebugZone(
                string key,
                string zoneName,
                int zoneIntId,
                int listenPort,
                Vector2 center,
                params Boundary[] boundaries)
            {
                Key = key;
                ZoneName = zoneName;
                ZoneIntId = zoneIntId;
                ListenPort = listenPort;
                Center = center;
                Boundaries = boundaries;
            }

            public string Key { get; }
            public string ZoneName { get; }
            public int ZoneIntId { get; }
            public int ListenPort { get; }
            public Vector2 Center { get; }
            public Boundary[] Boundaries { get; }
        }

        private readonly struct Boundary
        {
            public Boundary(
                string name,
                Vector3 position,
                Vector3 size,
                string targetZoneName,
                Vector3 exitDirection)
            {
                Name = name;
                Position = position;
                Size = size;
                TargetZoneName = targetZoneName;
                ExitDirection = exitDirection;
            }

            public string Name { get; }
            public Vector3 Position { get; }
            public Vector3 Size { get; }
            public string TargetZoneName { get; }
            public Vector3 ExitDirection { get; }
        }
    }
}
