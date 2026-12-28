using System.Collections.Generic;
using System.Linq;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seamless.EditorTools
{
    public sealed class SpawnPointBuildProcessor : IProcessSceneWithReport
    {
        private const string RuntimeConfigurationObjectName = "Player Spawn Runtime Configuration";

        public int callbackOrder => 0;

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            List<ServerMovementSystem> systems = FindComponentsInScene<ServerMovementSystem>(scene);
            List<PlayerSpawnPoint> spawnPoints = FindComponentsInScene<PlayerSpawnPoint>(scene);
            ValidateBeforeMutation(scene, systems, spawnPoints);

            PlayerSpawnPoint spawnPoint = spawnPoints.SingleOrDefault();
            foreach (ServerMovementSystem system in systems)
                system.BakeSpawnPointForBuild(spawnPoint);

            List<PlayerSpawnRuntimeConfiguration> runtimeConfigurations =
                FindComponentsInScene<PlayerSpawnRuntimeConfiguration>(scene);
            if (spawnPoint == null)
            {
                foreach (PlayerSpawnRuntimeConfiguration configuration in runtimeConfigurations)
                {
                    if (configuration != null)
                        Object.DestroyImmediate(configuration);
                }
                return;
            }

            PlayerSpawnRuntimeConfiguration runtimeConfiguration = runtimeConfigurations.FirstOrDefault();
            if (runtimeConfiguration == null ||
                runtimeConfiguration.transform.IsChildOf(spawnPoint.transform))
            {
                var runtimeObject = new GameObject(RuntimeConfigurationObjectName);
                SceneManager.MoveGameObjectToScene(runtimeObject, scene);
                runtimeConfiguration = runtimeObject.AddComponent<PlayerSpawnRuntimeConfiguration>();
            }

            runtimeConfiguration.Configure(spawnPoint.Position, spawnPoint.FallThresholdY);
            foreach (PlayerSpawnRuntimeConfiguration duplicate in runtimeConfigurations)
            {
                if (duplicate != null &&
                    duplicate != runtimeConfiguration &&
                    !duplicate.transform.IsChildOf(spawnPoint.transform))
                {
                    Object.DestroyImmediate(duplicate);
                }
            }

            Object.DestroyImmediate(spawnPoint.gameObject);
        }

        private static void ValidateBeforeMutation(
            Scene scene,
            List<ServerMovementSystem> systems,
            List<PlayerSpawnPoint> spawnPoints)
        {
            if (spawnPoints.Count > 1)
            {
                throw new BuildFailedException(
                    $"Scene '{scene.path}' must contain at most one PlayerSpawnPoint; found {spawnPoints.Count}.");
            }

            PlayerSpawnPoint sceneSpawnPoint = spawnPoints.SingleOrDefault();
            if (sceneSpawnPoint != null &&
                !PlayerSpawnConfigurationValidator.TryValidate(
                    sceneSpawnPoint.Position,
                    sceneSpawnPoint.FallThresholdY,
                    out string validationError))
            {
                throw new BuildFailedException(
                    $"PlayerSpawnPoint '{sceneSpawnPoint.name}' is invalid: {validationError}");
            }

            foreach (ServerMovementSystem system in systems)
            {
                PlayerSpawnPoint referencedSpawnPoint = system.SpawnPointForEditor;
                if (referencedSpawnPoint != null && referencedSpawnPoint.gameObject.scene != scene)
                {
                    throw new BuildFailedException(
                        $"PlayerSpawnPoint '{referencedSpawnPoint.name}' referenced by '{system.name}' must belong to scene '{scene.path}'.");
                }

                if (sceneSpawnPoint != null && system.transform.IsChildOf(sceneSpawnPoint.transform))
                {
                    throw new BuildFailedException(
                        $"PlayerSpawnPoint '{sceneSpawnPoint.name}' cannot contain a ServerMovementSystem.");
                }
            }
        }

        private static List<T> FindComponentsInScene<T>(Scene scene) where T : Component
        {
            var components = new List<T>();
            foreach (GameObject root in scene.GetRootGameObjects())
                components.AddRange(root.GetComponentsInChildren<T>(true));
            return components;
        }
    }
}
