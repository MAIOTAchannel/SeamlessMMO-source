#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

public sealed class AdminEnemyCatalogBuilder : IPreprocessBuildWithReport
{
    public const string AssetPath = "Assets/_Shared/Resources/Admin/EnemyCatalog.asset";
    public int callbackOrder => -1000;

    public void OnPreprocessBuild(BuildReport report) => Generate();

    [MenuItem("SeamlessMMO/World/Admin/Generate Enemy Catalog")]
    public static void Generate()
    {
        EnemyDefinition[] definitions = AssetDatabase.FindAssets("t:EnemyDefinition", new[] { "Assets/_Shared/Enemy/Definitions", "Assets/_Shared/EnemyCreatures/Definitions" })
            .Select(AssetDatabase.GUIDToAssetPath).Select(AssetDatabase.LoadAssetAtPath<EnemyDefinition>)
            .Where(definition => definition != null).OrderBy(definition => definition.EnemyId, StringComparer.Ordinal).ToArray();
        if (definitions.Length == 0 || definitions.Any(definition => string.IsNullOrWhiteSpace(definition.EnemyId)) ||
            definitions.Select(definition => definition.EnemyId).Distinct(StringComparer.Ordinal).Count() != definitions.Length)
            throw new InvalidOperationException("Admin enemy catalog requires nonempty, unique EnemyId values.");
        Directory.CreateDirectory(Path.GetDirectoryName(AssetPath));
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        AdminEnemyCatalog catalog = AssetDatabase.LoadAssetAtPath<AdminEnemyCatalog>(AssetPath);
        if (catalog == null)
        {
            catalog = ScriptableObject.CreateInstance<AdminEnemyCatalog>();
            AssetDatabase.CreateAsset(catalog, AssetPath);
        }
        catalog.ConfigureForEditor(definitions);
        EditorUtility.SetDirty(catalog);
        GenerateWorldSceneCatalog();
        AssetDatabase.SaveAssets();
    }

    private static void GenerateWorldSceneCatalog()
    {
        string installationPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..",
            StarterTownZoneStage3Installer.InstallationManifestPath));
        var entries = CreateWorldSceneEntries(File.Exists(installationPath) ? File.ReadAllText(installationPath) : null);
        foreach (var entry in entries)
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(entry.ClientScene) == null || AssetDatabase.LoadAssetAtPath<SceneAsset>(entry.ServerScene) == null)
                throw new InvalidOperationException("Admin scene catalog contains a missing scene.");
        const string sceneAssetPath = "Assets/_Shared/Resources/Admin/WorldScenes.asset";
        var catalog = AssetDatabase.LoadAssetAtPath<AdminWorldSceneCatalog>(sceneAssetPath);
        if (catalog == null) { catalog = ScriptableObject.CreateInstance<AdminWorldSceneCatalog>(); AssetDatabase.CreateAsset(catalog, sceneAssetPath); }
        catalog.ConfigureForEditor(entries); EditorUtility.SetDirty(catalog);
    }

    /// <summary>Build preprocessor と editor test が共有する、Stage 3 opt-in を含む正本 scene mapping。</summary>
    public static Seamless.Admin.AdminWorldZoneSpecificationDto[] CreateWorldSceneEntries(string stage3ManifestJson)
    {
        // 既存の変換元とAdventure configuratorの対応を固定し、不明なシーンを推測しない。
        (string Server, string Client)[] pairs =
        {
            ("DebugScene_PP", "DebugScene"), ("DebugScene_PM", "DebugScene"),
            ("DebugScene_MP", "DebugScene"), ("DebugScene_MM", "DebugScene"),
            ("TestScene", "TestScene"), ("Grassland", "Grassland"), ("HauntedVillage", "HauntedVillage"),
            ("AdventureTrailVillage", "AdventureTrailWorld"), ("AdventureTrailGrassland", "AdventureTrailWorld"),
        };
        var entries = pairs.Select(pair => new Seamless.Admin.AdminWorldZoneSpecificationDto
        {
            ZoneName = pair.Server, ClientScene = "Assets/_Client/Scenes/" + pair.Client + ".unity", ServerScene = "Assets/_Server/Scenes/" + pair.Server + ".unity",
        }).ToList();
        if (stage3ManifestJson == null)
        {
            entries.Add(new Seamless.Admin.AdminWorldZoneSpecificationDto
            {
                ZoneName = "StarterTown", ClientScene = StarterTownZonePartitionGenerator.ClientScenePath,
                ServerScene = StarterTownZonePartitionGenerator.LegacyServerScenePath,
            });
            return entries.ToArray();
        }

        Stage3InstallationManifest manifest;
        try { manifest = JsonUtility.FromJson<Stage3InstallationManifest>(stage3ManifestJson); }
        catch (Exception exception) { throw new InvalidDataException("Stage 3 installation manifest JSON is malformed.", exception); }
        if (manifest == null || manifest.schemaVersion != 1 || manifest.stage != "startertown-zone-stage3" ||
            !manifest.launchEnabled || !manifest.runtimeEnabled || manifest.zones == null ||
            manifest.zones.Length != StarterTownZonePartitionGenerator.Manifest.Count)
            throw new InvalidDataException("Stage 3 installation manifest is not a valid active profile.");
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
        {
            Stage3InstallationZone[] matches = manifest.zones.Where(entry => entry != null && entry.logicalName == zone.ZoneName).ToArray();
            if (matches.Length != 1 || matches[0].scenePath != zone.ScenePath || matches[0].runtimeZoneIntId != zone.ZoneIntId)
                throw new InvalidDataException($"Stage 3 installation manifest has an invalid mapping for {zone.ZoneName}.");
            entries.Add(new Seamless.Admin.AdminWorldZoneSpecificationDto
            {
                ZoneName = zone.ZoneName,
                ClientScene = StarterTownZonePartitionGenerator.ClientScenePath,
                ServerScene = matches[0].scenePath,
            });
        }
        return entries.ToArray();
    }

    [Serializable] private sealed class Stage3InstallationManifest
    {
        public int schemaVersion;
        public string stage;
        public bool launchEnabled;
        public bool runtimeEnabled;
        public Stage3InstallationZone[] zones;
    }

    [Serializable] private sealed class Stage3InstallationZone
    {
        public string logicalName;
        public string scenePath;
        public int runtimeZoneIntId;
    }
}
#endif
