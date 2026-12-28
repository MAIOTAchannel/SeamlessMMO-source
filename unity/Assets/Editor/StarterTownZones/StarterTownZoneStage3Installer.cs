using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Stage 3 の明示的な有効化入口。Stage 2 draft を変更せず、4 server scene・catalog・build lists と
/// StarterTown client の初期ゾーンを同じ backup transaction 内で設定する。
/// </summary>
public static class StarterTownZoneStage3Installer
{
    public const string InstallationManifestPath =
        "Assets/_Server/Scenes/StarterTownZones/startertown-zone-stage3-installation.json";

    private const string WorldSceneCatalogPath = "Assets/_Shared/Resources/Admin/WorldScenes.asset";
    private const string BackupRootRelativePath = "../outputs/startertown-zone-stage3-installation-backup";
    private const string BackupMarkerFileName = "stage3-install-backup.json";
    private const string StartScenePath = "Assets/_Client/Scenes/StartScene.unity";
    private const string LoginScenePath = "Assets/_Client/Scenes/LoginScene.unity";

    public static string[] ClientBuildScenes => new[] { StartScenePath, LoginScenePath, StarterTownZonePartitionGenerator.ClientScenePath };

    /// <summary>Unity -executeMethod entrypoint. Result and source stamp are written under the requested output root.</summary>
    public static void InstallAndBuild()
    {
        string outputRoot = GetRequiredCommandLineValue("-starterTownStage3BuildRoot");
        outputRoot = Path.GetFullPath(outputRoot);
        Directory.CreateDirectory(outputRoot);
        string resultPath = Path.Combine(outputRoot, "stage3-build-result.json");
        string stampPath = Path.Combine(outputRoot, "stage3-build-stamp.json");
        if (File.Exists(stampPath))
            File.Delete(stampPath);
        var commandResult = new Stage3CommandResult { success = false, outputRoot = outputRoot };
        try
        {
            InstallStage3();
            SourceHash[] before = CaptureBuildSources();
            commandResult.build = BuildDevelopmentPlayers(outputRoot);
            if (commandResult.build.reports.Count != 5 ||
                commandResult.build.reports.Count(report => report.isServer) != 4)
                throw new InvalidOperationException("Stage 3 requires one client and four successful server build reports.");
            ValidateInstalledTopology();
            SourceHash[] after = CaptureBuildSources();
            if (!SourcesEqual(before, after))
                throw new InvalidOperationException("Stage 3 build changed a runtime source or selected scene.");
            var stamp = new Stage3BuildStamp { schemaVersion = 1, sources = before, sourcesAfterBuild = after,
                sourcesUnchanged = true, artifacts = CaptureBuildArtifacts(outputRoot) };
            File.WriteAllText(stampPath, JsonUtility.ToJson(stamp, true));
            commandResult.success = true;
        }
        catch (Exception exception)
        {
            commandResult.error = exception.ToString();
            throw;
        }
        finally
        {
            File.WriteAllText(resultPath, JsonUtility.ToJson(commandResult, true));
        }
    }

    private static string GetRequiredCommandLineValue(string key)
    {
        string[] args = Environment.GetCommandLineArgs();
        for (int index = 0; index < args.Length - 1; index++)
            if (string.Equals(args[index], key, StringComparison.OrdinalIgnoreCase) && !args[index + 1].StartsWith("-", StringComparison.Ordinal))
                return args[index + 1];
        throw new ArgumentException($"Required Unity command line argument is missing: {key}");
    }

    /// <summary>既存の依存選択を、サーバー単独更新でも同じ形式で使用する。</summary>
    public static string CaptureBuildSourcesJson() =>
        JsonUtility.ToJson(new SourceSnapshot { sources = CaptureBuildSources() });

    [Serializable] private sealed class SourceSnapshot { public SourceHash[] sources; }

    private static SourceHash[] CaptureBuildSources()
    {
        string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string repoRoot = Path.GetFullPath(Path.Combine(projectRoot, ".."));
        IEnumerable<string> runtimeCode = Directory.EnumerateFiles(Application.dataPath, "*", SearchOption.AllDirectories)
            .Where(path => (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                            !path.Replace('\\', '/').Contains("/Editor/")) ||
                           path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
            .SelectMany(path => new[] { path, path + ".meta" });
        IEnumerable<string> selectedScenes = ClientBuildScenes.Concat(StarterTownZonePartitionGenerator.Manifest.Select(zone => zone.ScenePath))
            .Concat(new[] { InstallationManifestPath,
                WorldSceneCatalogPath,
                "Assets/Editor/AdminEnemyCatalogBuilder.cs",
                "Assets/Editor/StarterTownZones/StarterTownZoneStage3Installer.cs",
                "Assets/Editor/StarterTownZones/StarterTownZonePartitionGenerator.cs",
                "Assets/Editor/StarterTownZones/StarterTownZoneStage4Installer.cs" })
            .Concat(new[] { StarterTownZoneStage4Installer.ManifestPath }
                .Where(path => File.Exists(ToAbsolutePath(path))))
            .SelectMany(path => new[] { ToAbsolutePath(path), ToAbsolutePath(path) + ".meta" });
        // Serialized gameplay dependencies include the enemy definitions and prefabs
        // whose combat and collision settings are embedded in the built scenes.
        IEnumerable<string> gameplayAssets = AssetDatabase.GetDependencies(
                ClientBuildScenes.Concat(StarterTownZonePartitionGenerator.Manifest.Select(zone => zone.ScenePath))
                    .Concat(new[] {
                        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownSlime.prefab",
                        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownHornRabbit.prefab",
                        "Assets/_Shared/EnemyCreatures/Prefabs/StarterTownWildBoar.prefab",
                        "Assets/AddressableAssetsData/AssetGroups/StarterTownEnemyCreatures.asset",
                    }).ToArray(), true)
            .Where(path => path.StartsWith("Assets/", StringComparison.Ordinal) &&
                           (path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase) ||
                            path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)))
            .SelectMany(path => new[] { ToAbsolutePath(path), ToAbsolutePath(path) + ".meta" })
            .Where(File.Exists);
        return runtimeCode.Concat(selectedScenes).Concat(gameplayAssets).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new SourceHash { path = Path.GetRelativePath(repoRoot, path).Replace('\\', '/'), sha256 = HashFile(path) })
            .ToArray();
    }

    private static ArtifactHash[] CaptureBuildArtifacts(string outputRoot) =>
        new[] { "Client", "Server" }.SelectMany(directory =>
        {
            string full = Path.Combine(outputRoot, directory);
            return Directory.Exists(full) ? Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories) : Enumerable.Empty<string>();
        }).OrderBy(path => path, StringComparer.Ordinal)
        .Select(path => new ArtifactHash { path = Path.GetRelativePath(outputRoot, path).Replace('\\', '/'), sha256 = HashFile(path) })
        .ToArray();

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static bool SourcesEqual(SourceHash[] first, SourceHash[] second) =>
        first.Length == second.Length && first.Zip(second, (a, b) => a.path == b.path && a.sha256 == b.sha256).All(equal => equal);

    [MenuItem("SeamlessMMO/StarterTown Zones/Install Stage 3 Topology")]
    public static void InstallStage3()
    {
        EnsureNotPlayingOrDirty();
        RequireGeneratedScenes();
        EnsureBackup();

        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
                ConfigureGeneratedScene(zone);
            ConfigureClientInitialZone();
            ConfigureWorldSceneCatalog();
            ConfigureBuildSceneLists();
            ValidateInstalledTopologyInternal(requireInstallationManifest: false);
            WriteInstallationManifest();
            AssetDatabase.SaveAssets();
        }
        catch
        {
            RestoreStage3Internal();
            throw;
        }
        finally
        {
            RestoreSceneSetupOrOpenClient(setup);
        }
    }

    [MenuItem("SeamlessMMO/StarterTown Zones/Restore Stage 3 Installation Backup")]
    public static void RestoreStage3()
    {
        EnsureNotPlayingOrDirty();
        RestoreStage3Internal();
    }

    /// <summary>
    /// 現在の transient build profile に依存せず、開発用 client 1本と dedicated server 4本を明示 scene set で build する。
    /// 出力先は呼び出し側が指定する絶対パスで、ProjectSettings の build scene list は読まない。
    /// </summary>
    public static Stage3BuildResult BuildDevelopmentPlayers(string absoluteOutputRoot)
    {
        if (string.IsNullOrWhiteSpace(absoluteOutputRoot) || !Path.IsPathRooted(absoluteOutputRoot))
            throw new ArgumentException("An absolute build output root is required.", nameof(absoluteOutputRoot));
        EnsureNotPlayingOrDirty();
        ValidateInstalledTopology();
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            throw new InvalidOperationException("Stage 3 builds require the active target StandaloneWindows64.");
        Directory.CreateDirectory(absoluteOutputRoot);
        var result = new Stage3BuildResult { outputRoot = absoluteOutputRoot, reports = new List<Stage3BuildReport>() };
        StandaloneBuildSubtarget originalSubtarget = EditorUserBuildSettings.standaloneBuildSubtarget;
        try
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Player;
            BuildAddressablesForClient();
            AddSuccessfulReport(result, Build("StarterTownClient", ClientBuildScenes,
                Path.Combine(absoluteOutputRoot, "Client", "MmoClient.exe"), false));

            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
            foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
            {
                string sceneBaseName = Path.GetFileNameWithoutExtension(zone.ScenePath);
                AddSuccessfulReport(result, Build(zone.ZoneName, new[] { zone.ScenePath },
                    Path.Combine(absoluteOutputRoot, "Server", sceneBaseName, "ZoneServer.exe"), true));
            }
            return result;
        }
        finally
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = originalSubtarget;
        }
    }

    private static Stage3BuildReport Build(string name, string[] scenes, string outputPath, bool server)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? throw new IOException("Build output path is invalid."));
        BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = outputPath,
            target = BuildTarget.StandaloneWindows64,
            subtarget = server ? (int)StandaloneBuildSubtarget.Server : (int)StandaloneBuildSubtarget.Player,
            options = BuildOptions.Development,
        });
        return new Stage3BuildReport
        {
            name = name,
            isServer = server,
            scenes = scenes,
            result = report.summary.result.ToString(),
            totalErrors = report.summary.totalErrors,
            outputPath = report.summary.outputPath,
        };
    }

    private static void AddSuccessfulReport(Stage3BuildResult result, Stage3BuildReport report)
    {
        result.reports.Add(report);
        if (!string.Equals(report.result, BuildResult.Succeeded.ToString(), StringComparison.Ordinal) ||
            !File.Exists(report.outputPath))
            throw new InvalidOperationException($"Stage 3 build failed for {report.name}: {report.result} ({report.totalErrors} errors).");
    }

    private static void BuildAddressablesForClient()
    {
        if (!LinkXmlGenerator.Generate())
            throw new InvalidOperationException("Stage 3 client build could not generate link.xml.");
        AddressableAssetSettings.BuildPlayerContent(out var result);
        if (!string.IsNullOrEmpty(result.Error))
            throw new InvalidOperationException($"Stage 3 client Addressables build failed: {result.Error}");
    }

    private static void ConfigureGeneratedScene(StarterTownZonePartitionGenerator.ZoneDefinition zone)
    {
        Scene scene = EditorSceneManager.OpenScene(zone.ScenePath, OpenSceneMode.Single);
        try
        {
            Server server = FindInScene<Server>(scene).SingleOrDefault()
                ?? throw new InvalidOperationException($"Generated scene has no Server: {zone.ScenePath}");
            GatewayConnector connector = FindInScene<GatewayConnector>(scene).SingleOrDefault()
                ?? throw new InvalidOperationException($"Generated scene has no GatewayConnector: {zone.ScenePath}");
            ZoneManagerRegistrar registrar = FindInScene<ZoneManagerRegistrar>(scene).SingleOrDefault()
                ?? throw new InvalidOperationException($"Generated scene has no ZoneManagerRegistrar: {zone.ScenePath}");
            if (connector.ZoneIntId != zone.ZoneIntId || registrar.ZoneName != zone.ZoneName)
                throw new InvalidOperationException($"Generated scene identity is not {zone.ZoneName}/{zone.ZoneIntId}: {zone.ScenePath}");

            StarterTownZoneRouter router = server.GetComponent<StarterTownZoneRouter>() ?? server.gameObject.AddComponent<StarterTownZoneRouter>();
            router.ConfigureForEditor(zone.ZoneName, zone.ZoneIntId);
            StarterTownEnemyOwnershipGuard guard = server.GetComponent<StarterTownEnemyOwnershipGuard>() ?? server.gameObject.AddComponent<StarterTownEnemyOwnershipGuard>();
            guard.ConfigureForEditor(zone.ZoneName);
            foreach (ZoneBoundaryTrigger boundary in FindInScene<ZoneBoundaryTrigger>(scene))
                boundary.enabled = false;

            EditorUtility.SetDirty(router);
            EditorUtility.SetDirty(guard);
            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene))
                throw new IOException($"Could not save Stage 3 scene configuration: {zone.ScenePath}");
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, true);
        }
    }

    private static void ConfigureClientInitialZone()
    {
        Scene scene = EditorSceneManager.OpenScene(StarterTownZonePartitionGenerator.ClientScenePath, OpenSceneMode.Single);
        try
        {
            ConfigureClientRuntimeForEditor(scene);
            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene))
                throw new IOException("Could not save StarterTown client initial zone selection.");
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, true);
        }
    }

    /// <summary>既存 gameplay scene と同じ受信ハンドラを StarterTown client scene に一度だけ配置する。</summary>
    public static void ConfigureClientRuntimeForEditor(Scene scene)
    {
        if (!scene.IsValid() || !scene.isLoaded)
            throw new ArgumentException("A loaded client scene is required.", nameof(scene));
        List<Client> clients = FindInScene<Client>(scene);
        if (clients.Count > 1)
            throw new InvalidOperationException("StarterTown client scene has multiple Client components.");
        Client client = clients.SingleOrDefault();
        if (client == null)
        {
            var networkRoot = new GameObject("NetworkManager");
            SceneManager.MoveGameObjectToScene(networkRoot, scene);
            client = networkRoot.AddComponent<Client>();
        }
        SetSerialized(client, "initialZoneName", "StarterTown");
        SetSerialized(client, "useDevToken", false);
        SetSerialized(client, "skipTitleScreen", false);

        List<ClientMovementSystem> movementSystems = FindInScene<ClientMovementSystem>(scene);
        List<ClientEntitySystem> entitySystems = FindInScene<ClientEntitySystem>(scene);
        List<ClientZoneCoordinateFrame> frames = FindInScene<ClientZoneCoordinateFrame>(scene);
        List<AdminZoneSceneResolver> sceneResolvers = FindInScene<AdminZoneSceneResolver>(scene);
        if (movementSystems.Count > 1 || entitySystems.Count > 1 || frames.Count > 1 ||
            sceneResolvers.Count > 1 || frames.Any(frame => frame.gameObject != client.gameObject) ||
            sceneResolvers.Any(resolver => resolver.gameObject != client.gameObject))
            throw new InvalidOperationException("StarterTown client runtime has duplicate or misplaced core systems.");

        GameObject systemsRoot = movementSystems.SingleOrDefault()?.gameObject ?? entitySystems.SingleOrDefault()?.gameObject;
        if (systemsRoot == null)
        {
            GameObject[] namedRoots = scene.GetRootGameObjects().Where(root => root.name == "Systems").ToArray();
            if (namedRoots.Length > 1)
                throw new InvalidOperationException("StarterTown client scene has multiple Systems roots.");
            systemsRoot = namedRoots.SingleOrDefault();
        }
        if (systemsRoot == null)
        {
            systemsRoot = new GameObject("Systems");
            SceneManager.MoveGameObjectToScene(systemsRoot, scene);
        }
        if (movementSystems.Count == 0)
            systemsRoot.AddComponent<ClientMovementSystem>();
        if (entitySystems.Count == 0)
            systemsRoot.AddComponent<ClientEntitySystem>();
        if (frames.Count == 0)
            client.gameObject.AddComponent<ClientZoneCoordinateFrame>();
        if (sceneResolvers.Count == 0)
            client.gameObject.AddComponent<AdminZoneSceneResolver>();
    }

    private static void ConfigureWorldSceneCatalog()
    {
        AdminWorldSceneCatalog catalog = AssetDatabase.LoadAssetAtPath<AdminWorldSceneCatalog>(WorldSceneCatalogPath)
            ?? throw new InvalidOperationException("Admin WorldScenes catalog is missing.");
        var serialized = new SerializedObject(catalog);
        SerializedProperty scenes = serialized.FindProperty("_scenes")
            ?? throw new InvalidOperationException("WorldScenes catalog has no _scenes field.");
        var preserved = new List<(string Name, string Client, string Server)>();
        for (int index = 0; index < scenes.arraySize; index++)
        {
            SerializedProperty entry = scenes.GetArrayElementAtIndex(index);
            string name = entry.FindPropertyRelative("ZoneName").stringValue;
            if (StarterTownZonePartitionGenerator.Manifest.Any(zone => zone.ZoneName == name))
                continue;
            preserved.Add((name, entry.FindPropertyRelative("ClientScene").stringValue, entry.FindPropertyRelative("ServerScene").stringValue));
        }
        scenes.arraySize = preserved.Count + StarterTownZonePartitionGenerator.Manifest.Count;
        for (int index = 0; index < preserved.Count; index++)
            SetCatalogEntry(scenes.GetArrayElementAtIndex(index), preserved[index].Name, preserved[index].Client, preserved[index].Server);
        for (int index = 0; index < StarterTownZonePartitionGenerator.Manifest.Count; index++)
        {
            StarterTownZonePartitionGenerator.ZoneDefinition zone = StarterTownZonePartitionGenerator.Manifest[index];
            SetCatalogEntry(scenes.GetArrayElementAtIndex(preserved.Count + index), zone.ZoneName,
                StarterTownZonePartitionGenerator.ClientScenePath, zone.ScenePath);
        }
        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(catalog);
    }

    internal static void ConfigureBuildSceneLists()
    {
        BuildSettingsStore.Data settings = BuildSettingsStore.Load();
        settings.clientScenes.Normalize();
        for (int index = settings.clientScenes.paths.Count - 1; index >= 0; index--)
        {
            if (!ClientBuildScenes.Contains(settings.clientScenes.paths[index]))
                continue;
            settings.clientScenes.paths.RemoveAt(index);
            settings.clientScenes.enabled.RemoveAt(index);
        }
        for (int index = ClientBuildScenes.Length - 1; index >= 0; index--)
        {
            settings.clientScenes.paths.Insert(0, ClientBuildScenes[index]);
            settings.clientScenes.enabled.Insert(0, true);
        }
        settings.serverScenes.Normalize();
        for (int index = settings.serverScenes.paths.Count - 1; index >= 0; index--)
        {
            string path = settings.serverScenes.paths[index];
            if (path == StarterTownZonePartitionGenerator.LegacyServerScenePath ||
                StarterTownZonePartitionGenerator.Manifest.Any(zone => zone.ScenePath == path))
            {
                settings.serverScenes.paths.RemoveAt(index);
                settings.serverScenes.enabled.RemoveAt(index);
            }
        }
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
        {
            settings.serverScenes.paths.Add(zone.ScenePath);
            settings.serverScenes.enabled.Add(true);
        }
        settings.Normalize();
        BuildSettingsStore.Save(settings);

        var editorScenes = EditorBuildSettings.scenes.Where(scene => scene.path != StarterTownZonePartitionGenerator.LegacyServerScenePath &&
            !ClientBuildScenes.Contains(scene.path) &&
            StarterTownZonePartitionGenerator.Manifest.All(zone => zone.ScenePath != scene.path)).ToList();
        editorScenes.InsertRange(0, ClientBuildScenes.Select(path => new EditorBuildSettingsScene(path, true)));
        editorScenes.AddRange(StarterTownZonePartitionGenerator.Manifest.Select(zone => new EditorBuildSettingsScene(zone.ScenePath, true)));
        EditorBuildSettings.scenes = editorScenes.ToArray();
    }

    private static void WriteInstallationManifest()
    {
        string installationPath = ToAbsolutePath(InstallationManifestPath);
        string temporaryPath = installationPath + ".tmp";
        File.WriteAllText(temporaryPath, CreateInstallationManifestJson());
        if (File.Exists(installationPath))
            File.Replace(temporaryPath, installationPath, null);
        else
            File.Move(temporaryPath, installationPath);
        AssetDatabase.ImportAsset(InstallationManifestPath, ImportAssetOptions.ForceUpdate);
    }

    /// <summary>Control panel と live installer が共有する、Stage 3 の明示的な launch manifest JSON。</summary>
    public static string CreateInstallationManifestJson()
    {
        var manifest = new InstallationManifest
        {
            schemaVersion = 1,
            stage = "startertown-zone-stage3",
            launchEnabled = true,
            runtimeEnabled = true,
            zones = StarterTownZonePartitionGenerator.Manifest.Select(zone => new InstallationZone
            {
                logicalName = zone.ZoneName,
                scenePath = zone.ScenePath,
                runtimeZoneIntId = zone.ZoneIntId,
            }).ToArray(),
        };
        return JsonUtility.ToJson(manifest, true);
    }

    /// <summary>Install 後に4 scene の opt-in topology と catalog/build/manifest mapping を読み戻して検証する。</summary>
    public static void ValidateInstalledTopology()
        => ValidateInstalledTopologyInternal(requireInstallationManifest: true);

    private static void ValidateInstalledTopologyInternal(bool requireInstallationManifest)
    {
        RequireGeneratedScenes();
        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
                ValidateGeneratedScene(zone);
            ValidateClientScene();
        }
        finally
        {
            RestoreSceneSetupOrOpenClient(setup);
        }

        AdminWorldSceneCatalog catalog = AssetDatabase.LoadAssetAtPath<AdminWorldSceneCatalog>(WorldSceneCatalogPath)
            ?? throw new InvalidOperationException("Admin WorldScenes catalog is missing.");
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
        {
            if (!catalog.TryGetByLogicalZone(zone.ZoneName, out var entry) ||
                entry.ClientScene != StarterTownZonePartitionGenerator.ClientScenePath || entry.ServerScene != zone.ScenePath)
                throw new InvalidOperationException($"Stage 3 catalog mapping is invalid for {zone.ZoneName}.");
        }

        BuildSettingsStore.Data settings = BuildSettingsStore.Load();
        if (settings.serverScenes.paths.Contains(StarterTownZonePartitionGenerator.LegacyServerScenePath) ||
            settings.clientScenes.paths.Count < ClientBuildScenes.Length ||
            !settings.clientScenes.paths.Take(ClientBuildScenes.Length).SequenceEqual(ClientBuildScenes) ||
            settings.clientScenes.enabled.Take(ClientBuildScenes.Length).Any(enabled => !enabled) ||
            EditorBuildSettings.scenes.Length < ClientBuildScenes.Length ||
            !EditorBuildSettings.scenes.Take(ClientBuildScenes.Length).Select(scene => scene.path).SequenceEqual(ClientBuildScenes) ||
            EditorBuildSettings.scenes.Take(ClientBuildScenes.Length).Any(scene => !scene.enabled))
            throw new InvalidOperationException("Stage 3 build settings do not select the StarterTown scene set.");
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
        {
            int index = settings.serverScenes.paths.IndexOf(zone.ScenePath);
            if (index < 0 || index >= settings.serverScenes.enabled.Count || !settings.serverScenes.enabled[index])
                throw new InvalidOperationException($"Stage 3 server build mapping is invalid for {zone.ZoneName}.");
        }

        if (requireInstallationManifest)
        {
            string installationPath = ToAbsolutePath(InstallationManifestPath);
            // Git checks text files out with CRLF on Windows (core.autocrlf), so compare content with LF line endings.
            if (!File.Exists(installationPath) ||
                File.ReadAllText(installationPath).Replace("\r\n", "\n") != CreateInstallationManifestJson().Replace("\r\n", "\n"))
                throw new InvalidOperationException("Stage 3 installation manifest does not match the authoritative topology.");
        }
    }

    private static void EnsureBackup()
    {
        string marker = Path.Combine(BackupRoot, BackupMarkerFileName);
        if (File.Exists(marker))
            return;
        Directory.CreateDirectory(BackupRoot);
        BackupProjectFile(StarterTownZonePartitionGenerator.ClientScenePath);
        BackupProjectFile(WorldSceneCatalogPath);
        BackupProjectFile(BuildSettingsStore.SettingsPath);
        bool buildSettingsExisted = File.Exists(ToAbsolutePath(BuildSettingsStore.SettingsPath));
        bool installationManifestExisted = File.Exists(ToAbsolutePath(InstallationManifestPath));
        if (installationManifestExisted)
            BackupProjectFile(InstallationManifestPath);
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
            BackupProjectFile(zone.ScenePath);
        File.WriteAllText(marker, JsonUtility.ToJson(new BackupMarker
        {
            schemaVersion = 2,
            buildSettingsExisted = buildSettingsExisted,
            installationManifestExisted = installationManifestExisted,
            editorBuildSettings = EditorBuildSettings.scenes.Select(scene => new EditorBuildSceneBackup
            {
                path = scene.path,
                enabled = scene.enabled,
            }).ToArray(),
        }, true));
    }

    private static void RestoreStage3Internal()
    {
        string marker = Path.Combine(BackupRoot, BackupMarkerFileName);
        if (!File.Exists(marker))
            throw new InvalidOperationException("No Stage 3 installation backup is available.");
        BackupMarker backup = JsonUtility.FromJson<BackupMarker>(File.ReadAllText(marker))
            ?? throw new InvalidOperationException("Stage 3 installation backup marker is invalid.");
        if (backup.schemaVersion != 1 && backup.schemaVersion != 2)
            throw new InvalidOperationException("Unsupported Stage 3 installation backup marker version.");
        RestoreProjectFile(StarterTownZonePartitionGenerator.ClientScenePath);
        RestoreProjectFile(WorldSceneCatalogPath);
        bool buildSettingsExisted = backup.schemaVersion == 1
            ? File.Exists(Path.Combine(BackupRoot, BuildSettingsStore.SettingsPath.Replace('/', Path.DirectorySeparatorChar)))
            : backup.buildSettingsExisted;
        if (buildSettingsExisted)
            RestoreProjectFile(BuildSettingsStore.SettingsPath);
        else
        {
            string settingsPath = ToAbsolutePath(BuildSettingsStore.SettingsPath);
            if (File.Exists(settingsPath))
                File.Delete(settingsPath);
        }
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
            RestoreProjectFile(zone.ScenePath);
        string installationPath = ToAbsolutePath(InstallationManifestPath);
        if (backup.installationManifestExisted)
            RestoreProjectFile(InstallationManifestPath);
        else
        {
            if (File.Exists(installationPath))
                File.Delete(installationPath);
            if (File.Exists(installationPath + ".meta"))
                File.Delete(installationPath + ".meta");
        }
        EditorBuildSettings.scenes = (backup.editorBuildSettings ?? Array.Empty<EditorBuildSceneBackup>())
            .Select(scene => new EditorBuildSettingsScene(scene.path, scene.enabled)).ToArray();
        AssetDatabase.Refresh();
        File.Delete(marker);
    }

    private static void BackupProjectFile(string projectRelativePath)
    {
        string source = ToAbsolutePath(projectRelativePath);
        if (!File.Exists(source))
            return;
        string destination = Path.Combine(BackupRoot, projectRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? throw new IOException("Invalid backup path."));
        File.Copy(source, destination, true);
        if (File.Exists(source + ".meta"))
            File.Copy(source + ".meta", destination + ".meta", true);
    }

    private static void RestoreProjectFile(string projectRelativePath)
    {
        string source = Path.Combine(BackupRoot, projectRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(source))
            throw new IOException($"Backup file is missing: {source}");
        string destination = ToAbsolutePath(projectRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? throw new IOException("Invalid restore path."));
        File.Copy(source, destination, true);
        if (File.Exists(source + ".meta"))
            File.Copy(source + ".meta", destination + ".meta", true);
    }

    private static void RequireGeneratedScenes()
    {
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(zone.ScenePath) == null)
                throw new InvalidOperationException($"Required generated Stage 2 scene is missing: {zone.ScenePath}");
    }

    private static void EnsureNotPlayingOrDirty()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Stop Play mode before changing Stage 3 topology.");
        foreach (Scene scene in SceneManager.GetAllScenes())
            if (scene.isLoaded && scene.isDirty)
                throw new InvalidOperationException($"Save or discard dirty scene before Stage 3 topology work: {scene.path}");
    }

    private static void RestoreSceneSetupOrOpenClient(SceneSetup[] setup)
    {
        if (setup != null && setup.Any(scene => scene.isLoaded && scene.isActive))
            EditorSceneManager.RestoreSceneManagerSetup(setup);
        else
            EditorSceneManager.OpenScene(StarterTownZonePartitionGenerator.ClientScenePath, OpenSceneMode.Single);
    }

    private static List<T> FindInScene<T>(Scene scene) where T : Component => scene.GetRootGameObjects()
        .SelectMany(root => root.GetComponentsInChildren<T>(true)).ToList();

    private static void SetSerialized(UnityEngine.Object target, string name, string value)
    {
        SerializedProperty property = new SerializedObject(target).FindProperty(name)
            ?? throw new InvalidOperationException($"Serialized field '{name}' was not found on {target.GetType().Name}.");
        property.stringValue = value;
        property.serializedObject.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void SetSerialized(UnityEngine.Object target, string name, bool value)
    {
        SerializedProperty property = new SerializedObject(target).FindProperty(name)
            ?? throw new InvalidOperationException($"Serialized field '{name}' was not found on {target.GetType().Name}.");
        property.boolValue = value;
        property.serializedObject.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void SetCatalogEntry(SerializedProperty entry, string name, string client, string server)
    {
        entry.FindPropertyRelative("ZoneName").stringValue = name;
        entry.FindPropertyRelative("ClientScene").stringValue = client;
        entry.FindPropertyRelative("ServerScene").stringValue = server;
    }

    private static string ToAbsolutePath(string projectRelativePath) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", projectRelativePath));
    private static string BackupRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", BackupRootRelativePath));

    private static void ValidateGeneratedScene(StarterTownZonePartitionGenerator.ZoneDefinition zone)
    {
        Scene scene = EditorSceneManager.OpenScene(zone.ScenePath, OpenSceneMode.Single);
        try
        {
            Server server = FindInScene<Server>(scene).SingleOrDefault()
                ?? throw new InvalidOperationException($"Generated scene has no Server: {zone.ScenePath}");
            GatewayConnector connector = FindInScene<GatewayConnector>(scene).SingleOrDefault()
                ?? throw new InvalidOperationException($"Generated scene has no GatewayConnector: {zone.ScenePath}");
            ZoneManagerRegistrar registrar = FindInScene<ZoneManagerRegistrar>(scene).SingleOrDefault()
                ?? throw new InvalidOperationException($"Generated scene has no ZoneManagerRegistrar: {zone.ScenePath}");
            StarterTownZoneRouter router = server.GetComponent<StarterTownZoneRouter>();
            StarterTownEnemyOwnershipGuard guard = server.GetComponent<StarterTownEnemyOwnershipGuard>();
            if (connector.ZoneIntId != zone.ZoneIntId || registrar.ZoneName != zone.ZoneName ||
                router == null || router.LogicalZoneName != zone.ZoneName || router.ZoneIntId != zone.ZoneIntId ||
                guard == null || guard.LogicalZoneName != zone.ZoneName || FindInScene<ZoneBoundaryTrigger>(scene).Any(boundary => boundary.enabled))
                throw new InvalidOperationException($"Stage 3 generated scene topology is invalid for {zone.ZoneName}.");
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, true);
        }
    }

    private static void ValidateClientScene()
    {
        Scene scene = EditorSceneManager.OpenScene(StarterTownZonePartitionGenerator.ClientScenePath, OpenSceneMode.Single);
        try
        {
            Client client = FindInScene<Client>(scene).SingleOrDefault()
                ?? throw new InvalidOperationException("Stage 3 StarterTown client scene must have exactly one Client.");
            var serialized = new SerializedObject(client);
            if (serialized.FindProperty("initialZoneName")?.stringValue != "StarterTown" ||
                serialized.FindProperty("useDevToken")?.boolValue != false ||
                serialized.FindProperty("skipTitleScreen")?.boolValue != false ||
                FindInScene<ClientMovementSystem>(scene).Count != 1 ||
                FindInScene<ClientEntitySystem>(scene).Count != 1 ||
                FindInScene<ClientZoneCoordinateFrame>(scene).Count != 1 ||
                FindInScene<AdminZoneSceneResolver>(scene).Count != 1 ||
                client.GetComponent<ClientZoneCoordinateFrame>() == null ||
                client.GetComponent<AdminZoneSceneResolver>() == null)
                throw new InvalidOperationException("Stage 3 StarterTown client is not configured for online login.");
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, true);
        }
    }

    [Serializable] public sealed class Stage3BuildResult { public string outputRoot; public List<Stage3BuildReport> reports; }
    [Serializable] public sealed class Stage3BuildReport { public string name; public bool isServer; public string[] scenes; public string result; public int totalErrors; public string outputPath; }
    [Serializable] private sealed class Stage3CommandResult { public bool success; public string outputRoot; public Stage3BuildResult build; public string error; }
    [Serializable] private sealed class Stage3BuildStamp { public int schemaVersion; public bool sourcesUnchanged; public SourceHash[] sources; public SourceHash[] sourcesAfterBuild; public ArtifactHash[] artifacts; }
    [Serializable] private sealed class SourceHash { public string path; public string sha256; }
    [Serializable] private sealed class ArtifactHash { public string path; public string sha256; }
    [Serializable] private sealed class InstallationManifest { public int schemaVersion; public string stage; public bool launchEnabled; public bool runtimeEnabled; public InstallationZone[] zones; }
    [Serializable] private sealed class InstallationZone { public string logicalName; public string scenePath; public int runtimeZoneIntId; }
    [Serializable] private sealed class BackupMarker { public int schemaVersion; public bool buildSettingsExisted; public bool installationManifestExisted; public EditorBuildSceneBackup[] editorBuildSettings; }
    [Serializable] private sealed class EditorBuildSceneBackup { public string path; public bool enabled; }
}
