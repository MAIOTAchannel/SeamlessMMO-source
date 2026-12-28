using System;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seamless.EditorTools
{
    public static class ClientTerrainSceneSynchronizer
    {
        private const string ClientTerrainDataGuid = "3fc3b28bc3c8ecf4e8c3e5ae8b4dda9b";
        private const string ServerTerrainDataPath =
            "Assets/_Server/Terrain/Generated/TerrainData_Server_250m.asset";

        private static readonly string[] ClientScenePaths =
        {
            "Assets/_Client/Scenes/TestScene.unity",
            "Assets/_Client/Scenes/Grassland.unity",
        };

        private static readonly string[] ServerScenePaths =
        {
            "Assets/_Server/Scenes/TestScene.unity",
            "Assets/_Server/Scenes/Zone2.unity",
            "Assets/_Server/Scenes/Grassland.unity",
            "Assets/_Server/Scenes/DebugScene_MM.unity",
            "Assets/_Server/Scenes/DebugScene_MP.unity",
            "Assets/_Server/Scenes/DebugScene_PM.unity",
            "Assets/_Server/Scenes/DebugScene_PP.unity",
        };

        [MenuItem("SeamlessMMO/Scenes/Sync Client Terrain to Server Scenes")]
        public static void SyncAllScenes()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            {
                return;
            }

            SceneSetup[] previousSetup = Application.isBatchMode
                ? Array.Empty<SceneSetup>()
                : EditorSceneManager.GetSceneManagerSetup();

            try
            {
                string clientTerrainDataPath = AssetDatabase.GUIDToAssetPath(ClientTerrainDataGuid);
                TerrainData clientTerrainData =
                    AssetDatabase.LoadAssetAtPath<TerrainData>(clientTerrainDataPath);
                if (clientTerrainData == null)
                {
                    throw new InvalidOperationException(
                        $"TerrainData not found for GUID: {ClientTerrainDataGuid}");
                }

                TerrainData serverTerrainData = CreateOrUpdateServerTerrainData(clientTerrainData);

                foreach (string scenePath in ClientScenePaths)
                {
                    SyncScene(scenePath, clientTerrainData, isServerScene: false);
                }

                foreach (string scenePath in ServerScenePaths)
                {
                    SyncScene(scenePath, serverTerrainData, isServerScene: true);
                }

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                Debug.Log("[ClientTerrainSceneSynchronizer] Terrain synchronization completed.");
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
                {
                    EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
                }
            }
        }

        private static TerrainData CreateOrUpdateServerTerrainData(TerrainData clientTerrainData)
        {
            string directory = System.IO.Path.GetDirectoryName(ServerTerrainDataPath)
                ?.Replace('\\', '/');
            if (string.IsNullOrEmpty(directory))
            {
                throw new InvalidOperationException(
                    $"Invalid server TerrainData path: {ServerTerrainDataPath}");
            }

            EnsureAssetFolder(directory);

            TerrainData serverTerrainData =
                AssetDatabase.LoadAssetAtPath<TerrainData>(ServerTerrainDataPath);
            bool isNewAsset = serverTerrainData == null;
            if (isNewAsset)
            {
                serverTerrainData = new TerrainData();
            }

            EditorUtility.CopySerialized(clientTerrainData, serverTerrainData);

            // Dedicated Server only needs the height/holes data used by TerrainCollider.
            // Strip visual dependencies so client vegetation and textures are excluded from its build.
            serverTerrainData.SetTreeInstances(Array.Empty<TreeInstance>(), snapToHeightmap: false);
            serverTerrainData.treePrototypes = Array.Empty<TreePrototype>();
            serverTerrainData.detailPrototypes = Array.Empty<DetailPrototype>();
            serverTerrainData.terrainLayers = Array.Empty<TerrainLayer>();

            if (isNewAsset)
            {
                AssetDatabase.CreateAsset(serverTerrainData, ServerTerrainDataPath);
            }
            else
            {
                EditorUtility.SetDirty(serverTerrainData);
            }

            return serverTerrainData;
        }

        private static void EnsureAssetFolder(string folderPath)
        {
            string currentPath = "Assets";
            foreach (string folderName in folderPath.Split('/').Skip(1))
            {
                string nextPath = $"{currentPath}/{folderName}";
                if (!AssetDatabase.IsValidFolder(nextPath))
                {
                    AssetDatabase.CreateFolder(currentPath, folderName);
                }

                currentPath = nextPath;
            }
        }

        private static void SyncScene(string scenePath, TerrainData terrainData, bool isServerScene)
        {
            Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            GameObject terrainObject = scene.GetRootGameObjects()
                .FirstOrDefault(root => root.name == "Terrain");

            if (terrainObject == null)
            {
                terrainObject = Terrain.CreateTerrainGameObject(terrainData);
                terrainObject.name = "Terrain";
                SceneManager.MoveGameObjectToScene(terrainObject, scene);
            }

            Transform terrainTransform = terrainObject.transform;
            terrainTransform.SetPositionAndRotation(
                new Vector3(-terrainData.size.x * 0.5f, 0f, -terrainData.size.z * 0.5f),
                Quaternion.identity);
            terrainTransform.localScale = Vector3.one;

            Terrain terrain = terrainObject.GetComponent<Terrain>() ?? terrainObject.AddComponent<Terrain>();
            terrain.terrainData = terrainData;

            TerrainCollider terrainCollider =
                terrainObject.GetComponent<TerrainCollider>() ?? terrainObject.AddComponent<TerrainCollider>();
            terrainCollider.terrainData = terrainData;

            ServerTerrainStripper serverTerrainStripper = terrainObject.GetComponent<ServerTerrainStripper>();
            if (isServerScene)
            {
                if (serverTerrainStripper == null)
                {
                    terrainObject.AddComponent<ServerTerrainStripper>();
                }
            }
            else if (serverTerrainStripper != null)
            {
                UnityEngine.Object.DestroyImmediate(serverTerrainStripper);
            }

            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene))
            {
                throw new InvalidOperationException($"Failed to save scene: {scenePath}");
            }

            Debug.Log($"[ClientTerrainSceneSynchronizer] Synced Terrain to {scenePath}");
        }
    }
}
