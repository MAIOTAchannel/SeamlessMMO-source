using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Seamless.EditorTools
{
    public class ClientToServerSceneConverterWindow : EditorWindow
    {
        private const string MenuPath = "SeamlessMMO/Scenes/Convert Client Scene to Server";

        [SerializeField] private SceneAsset _clientScene;
        [SerializeField] private SceneAsset _serverTemplateScene;
        [SerializeField] private SceneAsset _outputScene;
        [SerializeField] private string _outputScenePath;
        [SerializeField] private bool _preserveAllTemplateRoots;

        [MenuItem(MenuPath)]
        private static void Open()
        {
            var window = GetWindow<ClientToServerSceneConverterWindow>("Client to Server Scene");
            window.minSize = new Vector2(520f, 260f);
            window.Show();
        }

        private void OnEnable()
        {
            _clientScene ??= AssetDatabase.LoadAssetAtPath<SceneAsset>(ClientToServerSceneConverter.ClientScenePath);
            _serverTemplateScene ??= AssetDatabase.LoadAssetAtPath<SceneAsset>(ClientToServerSceneConverter.ServerScenePath);
            if (string.IsNullOrEmpty(_outputScenePath))
            {
                _outputScene ??= AssetDatabase.LoadAssetAtPath<SceneAsset>(ClientToServerSceneConverter.ServerScenePath);
                _outputScenePath = AssetDatabase.GetAssetPath(_outputScene);
            }
            else
            {
                _outputScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(_outputScenePath);
            }
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Client Scene → Server Scene", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            _clientScene = (SceneAsset)EditorGUILayout.ObjectField(
                "変換元 Client Scene", _clientScene, typeof(SceneAsset), false);
            _serverTemplateScene = (SceneAsset)EditorGUILayout.ObjectField(
                "Server テンプレート", _serverTemplateScene, typeof(SceneAsset), false);
            _preserveAllTemplateRoots = EditorGUILayout.Toggle(
                "全テンプレートRootを保持", _preserveAllTemplateRoots);

            EditorGUI.BeginChangeCheck();
            _outputScene = (SceneAsset)EditorGUILayout.ObjectField(
                "既存の出力先 Scene", _outputScene, typeof(SceneAsset), false);
            if (EditorGUI.EndChangeCheck())
                _outputScenePath = _outputScene == null ? string.Empty : AssetDatabase.GetAssetPath(_outputScene);

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.PrefixLabel("出力パス");
                EditorGUILayout.SelectableLabel(_outputScenePath ?? string.Empty, EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
                if (GUILayout.Button("新規出力先...", GUILayout.Width(110f)))
                    SelectNewOutputPath();
            }

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                _preserveAllTemplateRoots
                    ? "Serverテンプレートの全Rootを出力へ追加します。Client Sceneと重複する物理・環境Rootがないか確認してください。"
                    : "Serverテンプレートのうち、Server固有コンポーネントを持つRootと設定だけを引き継ぎます。空欄の場合は既定値で構成します。",
                MessageType.Info);

            string clientPath = AssetDatabase.GetAssetPath(_clientScene);
            string templatePath = AssetDatabase.GetAssetPath(_serverTemplateScene);
            string validationError = ClientToServerSceneConverter.GetValidationError(
                clientPath, templatePath, _outputScenePath);

            if (!string.IsNullOrEmpty(validationError))
                EditorGUILayout.HelpBox(validationError, MessageType.Error);

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(
                       EditorApplication.isPlayingOrWillChangePlaymode || !string.IsNullOrEmpty(validationError)))
            {
                if (GUILayout.Button("Server Sceneへ変換", GUILayout.Height(34f)))
                {
                    ClientToServerSceneConverter.ConvertSceneAssets(
                        clientPath, templatePath, _outputScenePath, _preserveAllTemplateRoots);
                }
            }
        }

        private void SelectNewOutputPath()
        {
            string directory = Path.GetDirectoryName(_outputScenePath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(directory) || !directory.StartsWith("Assets", StringComparison.Ordinal))
                directory = "Assets";

            string defaultName = Path.GetFileNameWithoutExtension(_outputScenePath);
            if (string.IsNullOrEmpty(defaultName))
                defaultName = "ServerScene";

            string selectedPath = EditorUtility.SaveFilePanelInProject(
                "Server Sceneの出力先を選択",
                defaultName,
                "unity",
                "Server Sceneの保存先を選択してください。",
                directory);
            if (string.IsNullOrEmpty(selectedPath))
                return;

            _outputScene = null;
            _outputScenePath = selectedPath;
        }
    }

    public static class ClientToServerSceneConverter
    {
        public const string ClientScenePath = "Assets/_Client/Scenes/TestScene.unity";
        public const string ServerScenePath = "Assets/_Server/Scenes/TestScene.unity";

        private const string ClientAssemblyName = "Seamless.Client";
        private const string ServerAssemblyName = "Seamless.Server";

        public static void ConvertSceneAssets(
            string clientScenePath,
            string serverTemplateScenePath,
            string outputScenePath,
            bool preserveAllTemplateRoots = false)
        {
            clientScenePath = NormalizeAssetPath(clientScenePath);
            serverTemplateScenePath = NormalizeAssetPath(serverTemplateScenePath);
            outputScenePath = NormalizeAssetPath(outputScenePath);

            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                EditorUtility.DisplayDialog("Client to Server Scene Converter", "Play Mode 中は変換できません。", "OK");
                return;
            }

            string validationError = GetValidationError(
                clientScenePath, serverTemplateScenePath, outputScenePath);
            if (!string.IsNullOrEmpty(validationError))
            {
                EditorUtility.DisplayDialog("Client to Server Scene Converter", validationError, "OK");
                return;
            }

            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            bool outputSceneExists = AssetDatabase.LoadAssetAtPath<SceneAsset>(outputScenePath) != null;
            if (outputSceneExists && !EditorUtility.DisplayDialog(
                    "Client to Server Scene Converter",
                    $"既存の Server シーンを更新します。\n{outputScenePath}\n\nClient シーン自体は変更しません。",
                    "変換",
                    "キャンセル"))
            {
                return;
            }

            SceneSetup[] previousSetup = EditorSceneManager.GetSceneManagerSetup();
            try
            {
                Scene clientScene = EditorSceneManager.OpenScene(clientScenePath, OpenSceneMode.Single);
                bool hasServerTemplate = !string.IsNullOrEmpty(serverTemplateScenePath);
                Scene serverTemplateScene = hasServerTemplate
                    ? EditorSceneManager.OpenScene(serverTemplateScenePath, OpenSceneMode.Additive)
                    : default;

                ConvertScene(clientScene, serverTemplateScene, preserveAllTemplateRoots);
                if (serverTemplateScene.IsValid() && serverTemplateScene.isLoaded)
                    EditorSceneManager.CloseScene(serverTemplateScene, true);

                if (!EditorSceneManager.SaveScene(clientScene, outputScenePath, true))
                    throw new InvalidOperationException($"Server シーンを保存できませんでした: {outputScenePath}");

                AssetDatabase.ImportAsset(outputScenePath, ImportAssetOptions.ForceUpdate);
                Debug.Log($"[ClientToServerSceneConverter] 変換完了: {clientScenePath} -> {outputScenePath}");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                EditorUtility.DisplayDialog("Client to Server Scene Converter", $"変換に失敗しました。\n{exception.Message}", "OK");
            }
            finally
            {
                EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            }
        }

        public static string GetValidationError(
            string clientScenePath,
            string serverTemplateScenePath,
            string outputScenePath)
        {
            clientScenePath = NormalizeAssetPath(clientScenePath);
            serverTemplateScenePath = NormalizeAssetPath(serverTemplateScenePath);
            outputScenePath = NormalizeAssetPath(outputScenePath);

            if (string.IsNullOrEmpty(clientScenePath) ||
                AssetDatabase.LoadAssetAtPath<SceneAsset>(clientScenePath) == null)
            {
                return "変換元のClient Sceneを選択してください。";
            }
            if (!clientScenePath.StartsWith("Assets/", StringComparison.Ordinal))
                return "変換元Client SceneはAssetsフォルダー内から選択してください。";

            if (!string.IsNullOrEmpty(serverTemplateScenePath) &&
                AssetDatabase.LoadAssetAtPath<SceneAsset>(serverTemplateScenePath) == null)
            {
                return "Serverテンプレートには有効なSceneを選択してください。";
            }
            if (!string.IsNullOrEmpty(serverTemplateScenePath) &&
                !serverTemplateScenePath.StartsWith("Assets/", StringComparison.Ordinal))
            {
                return "ServerテンプレートはAssetsフォルダー内から選択してください。";
            }

            if (string.IsNullOrEmpty(outputScenePath))
                return "出力先Sceneを選択してください。";
            if (!outputScenePath.StartsWith("Assets/", StringComparison.Ordinal) ||
                !outputScenePath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                return "出力先はAssetsフォルダー内の.unityファイルを指定してください。";
            }

            UnityEngine.Object existingOutput = AssetDatabase.LoadMainAssetAtPath(outputScenePath);
            if (existingOutput != null && existingOutput is not SceneAsset)
                return "出力先にはScene以外のアセットを指定できません。";
            if (string.Equals(clientScenePath, outputScenePath, StringComparison.OrdinalIgnoreCase))
                return "変換元Client Sceneと出力先Sceneには別のファイルを指定してください。";
            if (!string.IsNullOrEmpty(serverTemplateScenePath) &&
                string.Equals(clientScenePath, serverTemplateScenePath, StringComparison.OrdinalIgnoreCase))
            {
                return "変換元Client SceneとServerテンプレートには別のSceneを指定してください。";
            }

            return null;
        }

        private static string NormalizeAssetPath(string path)
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').Trim();
        }

        public static void ConvertScene(
            Scene clientScene,
            Scene serverTemplateScene,
            bool preserveAllTemplateRoots = false)
        {
            if (!clientScene.IsValid() || !clientScene.isLoaded)
                throw new ArgumentException("Client シーンがロードされていません。", nameof(clientScene));

            if (serverTemplateScene.IsValid() && serverTemplateScene.isLoaded)
                CopyServerRoots(serverTemplateScene, clientScene, preserveAllTemplateRoots);

            RemoveClientAndPresentationComponents(clientScene);
            EnsureServerComponents(clientScene);
            AssignSpawnPointToServerMovementSystem(clientScene);
        }

        private static void RemoveClientAndPresentationComponents(Scene scene)
        {
            var componentsToRemove = new List<Component>();
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                foreach (Component component in root.GetComponentsInChildren<Component>(true))
                {
                    if (component == null || component is Transform || component is Collider)
                        continue;

                    if (IsClientComponent(component) || IsPresentationComponent(component))
                        componentsToRemove.Add(component);
                }
            }

            foreach (Component component in componentsToRemove.OrderBy(IsFoundationPresentationComponent))
            {
                if (component != null)
                    UnityEngine.Object.DestroyImmediate(component);
            }

            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if ((root.name == "NetworkManager" || root.name == "Systems") &&
                    root.transform.childCount == 0 &&
                    root.GetComponents<Component>().All(component => component is Transform))
                {
                    UnityEngine.Object.DestroyImmediate(root);
                }
            }
        }

        private static bool IsClientComponent(Component component)
        {
            return component.GetType().Assembly.GetName().Name == ClientAssemblyName;
        }

        private static bool IsPresentationComponent(Component component)
        {
            if (component is Renderer ||
                component is MeshFilter ||
                component is Animator ||
                component is Camera ||
                component is Light ||
                component is AudioSource ||
                component is AudioListener ||
                component is Canvas ||
                component is CanvasRenderer ||
                component is ParticleSystem ||
                component is ReflectionProbe ||
                component is Terrain ||
                component is Projector ||
                component is Skybox ||
                component is LODGroup ||
                component is OcclusionPortal)
            {
                return true;
            }

            string assemblyName = component.GetType().Assembly.GetName().Name;
            string typeName = component.GetType().Name;
            return typeName.StartsWith("Audio", StringComparison.Ordinal) ||
                   typeName.StartsWith("Canvas", StringComparison.Ordinal) ||
                   typeName == "LightProbeGroup" ||
                   typeName == "LightProbeProxyVolume" ||
                   typeName == "WindZone" ||
                   assemblyName == "UnityEngine.UI" ||
                   assemblyName == "UnityEngine.UIElementsModule" ||
                   assemblyName.StartsWith("Unity.TextMeshPro", StringComparison.Ordinal) ||
                   assemblyName.StartsWith("Unity.RenderPipelines.", StringComparison.Ordinal) ||
                   assemblyName.StartsWith("Unity.VisualEffectGraph.", StringComparison.Ordinal);
        }

        private static bool IsFoundationPresentationComponent(Component component)
        {
            return component is Camera ||
                   component is Light ||
                   component is Canvas ||
                   component is CanvasRenderer ||
                   component is Terrain ||
                   component is ParticleSystem;
        }

        private static void CopyServerRoots(
            Scene serverTemplateScene,
            Scene destinationScene,
            bool preserveAllTemplateRoots)
        {
            foreach (GameObject root in serverTemplateScene.GetRootGameObjects())
            {
                bool containsServerComponent = root.GetComponentsInChildren<Component>(true)
                    .Any(component => component != null &&
                                      component.GetType().Assembly.GetName().Name == ServerAssemblyName);
                if (!preserveAllTemplateRoots && !containsServerComponent)
                    continue;

                GameObject copy = UnityEngine.Object.Instantiate(root);
                copy.name = root.name;
                SceneManager.MoveGameObjectToScene(copy, destinationScene);
            }
        }

        private static void EnsureServerComponents(Scene scene)
        {
            List<Server> servers = FindComponentsInScene<Server>(scene);
            Server server;
            if (servers.Count == 0)
            {
                GameObject networkManager = FindRootByName(scene, "NetworkManager") ?? new GameObject("NetworkManager");
                if (networkManager.scene != scene)
                    SceneManager.MoveGameObjectToScene(networkManager, scene);
                server = networkManager.AddComponent<Server>();
            }
            else
            {
                server = servers[0];
                foreach (Server duplicate in servers.Skip(1))
                    UnityEngine.Object.DestroyImmediate(duplicate);
            }

            EnsureSingleComponent<NetworkSendQueue>(scene, server.gameObject);
            // Move dependent drain controllers before removing their required components.
            EnsureOwnerComponent<ZoneManagerRegistrar>(scene, server.gameObject);
            EnsureOwnerComponent<GatewayConnector>(scene, server.gameObject);
            EnsureSingleComponent<ZoneDrainController>(scene, server.gameObject);
            EnsureSingleComponent<ZoneManagerRegistrar>(scene, server.gameObject);
            EnsureSingleComponent<GatewayConnector>(scene, server.gameObject);

            List<ServerMovementSystem> movementSystems = FindComponentsInScene<ServerMovementSystem>(scene);
            if (movementSystems.Count == 0)
            {
                GameObject systems = FindRootByName(scene, "Systems") ?? new GameObject("Systems");
                if (systems.scene != scene)
                    SceneManager.MoveGameObjectToScene(systems, scene);
                systems.AddComponent<ServerMovementSystem>();
            }
            else
            {
                foreach (ServerMovementSystem duplicate in movementSystems.Skip(1))
                    UnityEngine.Object.DestroyImmediate(duplicate);
            }
        }

        private static void EnsureOwnerComponent<T>(Scene scene, GameObject owner) where T : Component
        {
            if (owner.GetComponent<T>() != null) return;
            T configured = FindComponentsInScene<T>(scene).FirstOrDefault();
            T added = owner.AddComponent<T>();
            if (configured != null) EditorUtility.CopySerialized(configured, added);
        }

        private static void EnsureSingleComponent<T>(Scene scene, GameObject owner) where T : Component
        {
            List<T> components = FindComponentsInScene<T>(scene);
            T keep = owner.GetComponent<T>();
            if (keep == null)
            {
                keep = owner.AddComponent<T>();
                T configuredComponent = components.FirstOrDefault();
                if (configuredComponent != null)
                    EditorUtility.CopySerialized(configuredComponent, keep);
            }

            foreach (T component in components)
            {
                if (component != keep)
                    UnityEngine.Object.DestroyImmediate(component);
            }
        }

        private static void AssignSpawnPointToServerMovementSystem(Scene scene)
        {
            List<PlayerSpawnPoint> spawnPoints = FindComponentsInScene<PlayerSpawnPoint>(scene);
            if (spawnPoints.Count > 1)
            {
                throw new InvalidOperationException(
                    $"変換後のSceneにはPlayerSpawnPointを1つだけ配置してください。現在: {spawnPoints.Count}個");
            }

            ServerMovementSystem movementSystem =
                FindComponentsInScene<ServerMovementSystem>(scene).Single();
            movementSystem.AssignSpawnPointForEditor(spawnPoints.SingleOrDefault());
        }

        private static List<T> FindComponentsInScene<T>(Scene scene) where T : Component
        {
            var components = new List<T>();
            foreach (GameObject root in scene.GetRootGameObjects())
                components.AddRange(root.GetComponentsInChildren<T>(true));
            return components;
        }

        private static GameObject FindRootByName(Scene scene, string name)
        {
            return scene.GetRootGameObjects().FirstOrDefault(root => root.name == name);
        }
    }
}
