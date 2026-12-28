using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Seamless.Gameplay;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>Installs and verifies the opt-in StarterTown gameplay entry points without editing scene YAML.</summary>
public static class StarterTownZoneStage4Installer
{
    public const string ManifestPath =
        "Assets/_Server/Scenes/StarterTownZones/startertown-zone-stage4-installation.json";
    private const string ClientScenePath = StarterTownZonePartitionGenerator.ClientScenePath;
    private const string BackupRelativePath = "../outputs/startertown-zone-stage4-installation-backup";
    private const string BackupSceneFileName = "StarterTown.before-stage4.unity";
    private const string BackupMarkerFileName = "stage4-backup.json";

    [MenuItem("SeamlessMMO/StarterTown Zones/Install Stage 4 Gameplay")]
    public static void InstallStage4()
    {
        EnsureCleanEditor();
        StarterTownZoneStage3Installer.ValidateInstalledTopology();
        EnsureBackup();
        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            Scene scene = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Single);
            if (FindInScene<Client>(scene).Count != 1)
                throw new InvalidOperationException("StarterTown Stage 4 requires one online Client.");
            ValidateGameplayScene(scene);
            EditorSceneManager.SaveScene(scene);
            WriteManifest();
            AssetDatabase.Refresh();
            ValidateInstalledStage4();
        }
        finally
        {
            RestoreSceneSetupOrOpenClient(setup);
        }
    }

    /// <summary>CLI entrypoint; also pass -starterTownStage3BuildRoot with the same absolute path.</summary>
    public static void InstallAndBuild()
    {
        StarterTownZoneStage3Installer.InstallStage3();
        InstallStage4();
        StarterTownZoneStage3Installer.InstallAndBuild();
        ValidateInstalledStage4();
    }

    [MenuItem("SeamlessMMO/StarterTown Zones/Validate Stage 4 Gameplay")]
    public static void ValidateInstalledStage4()
    {
        StarterTownZoneStage3Installer.ValidateInstalledTopology();
        Stage4Manifest manifest = JsonUtility.FromJson<Stage4Manifest>(File.ReadAllText(AbsolutePath(ManifestPath)));
        if (manifest == null || manifest.schemaVersion != 1 ||
            !string.Equals(manifest.catalogFingerprint, StarterTownGameplayCatalog.Fingerprint, StringComparison.Ordinal) ||
            manifest.gatherPointCount != 15 || manifest.servicePointCount != 5 || manifest.enterableHouseCount != 6 ||
            manifest.gatherPointIds == null || manifest.servicePointIds == null ||
            !manifest.gatherPointIds.SequenceEqual(StarterTownGameplayCatalog.GatherPoints.Select(point => point.Id)) ||
            !manifest.servicePointIds.SequenceEqual(StarterTownGameplayCatalog.ServicePoints.Select(point => point.Id)))
            throw new InvalidOperationException("Stage 4 installation manifest does not match the shared catalog.");
        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            Scene scene = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Single);
            if (FindInScene<Client>(scene).Count != 1)
                throw new InvalidOperationException("StarterTown Stage 4 Client is missing or duplicated.");
            ValidateGameplayScene(scene);
        }
        finally
        {
            RestoreSceneSetupOrOpenClient(setup);
        }
    }

    [MenuItem("SeamlessMMO/StarterTown Zones/Restore Stage 4 Backup")]
    public static void RestoreStage4()
    {
        EnsureCleanEditor();
        string markerPath = Path.Combine(BackupRoot, BackupMarkerFileName);
        string backupScenePath = Path.Combine(BackupRoot, BackupSceneFileName);
        if (!File.Exists(markerPath) || !File.Exists(backupScenePath))
            throw new InvalidOperationException("No Stage 4 installation backup is available.");
        Stage4Backup backup = JsonUtility.FromJson<Stage4Backup>(File.ReadAllText(markerPath));
        if (backup == null || backup.schemaVersion != 1)
            throw new InvalidOperationException("Stage 4 backup marker is invalid.");
        string manifestPath = AbsolutePath(ManifestPath);
        string manifestMetaPath = manifestPath + ".meta";
        File.Copy(backupScenePath, AbsolutePath(ClientScenePath), true);
        if (backup.manifestExisted)
            File.Copy(Path.Combine(BackupRoot, "stage4-manifest.json"), manifestPath, true);
        else if (File.Exists(manifestPath))
            File.Delete(manifestPath);
        if (backup.manifestMetaExisted)
            File.Copy(Path.Combine(BackupRoot, "stage4-manifest.json.meta"), manifestMetaPath, true);
        else if (File.Exists(manifestMetaPath))
            File.Delete(manifestMetaPath);
        AssetDatabase.Refresh();
        EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Single);
        File.Delete(markerPath);
    }

    private static void ValidateGameplayScene(Scene scene)
    {
        Transform[] transforms = FindInScene<Transform>(scene).ToArray();
        Dictionary<string, Transform[]> paths = transforms.GroupBy(HierarchyPath, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        ValidatePoints(StarterTownGameplayCatalog.GatherPoints, paths, "Gather");
        ValidatePoints(StarterTownGameplayCatalog.ServicePoints, paths, "Service");
        if (StarterTownGameplayCatalog.GatherPoints.Count != 15 ||
            StarterTownGameplayCatalog.ServicePoints.Count != 5 ||
            FindInScene<TownServicePoint>(scene).Count != 5 ||
            transforms.Count(transform => transform.name.EndsWith("_EnterableTownhouse", StringComparison.Ordinal)) != 6)
            throw new InvalidOperationException("StarterTown Stage 4 requires 15 gather points, 5 services, and 6 houses.");
        foreach (StarterTownGameplayCatalog.Point point in StarterTownGameplayCatalog.ServicePoints)
        {
            TownServicePoint service = paths[point.HierarchyPath][0].GetComponent<TownServicePoint>();
            if (service == null || !service.isActiveAndEnabled ||
                !string.Equals(service.ServiceKind.ToString(), point.Kind, StringComparison.Ordinal))
                throw new InvalidOperationException($"Service point is not configured: {point.Id}");
        }
    }

    private static void ValidatePoints(IReadOnlyList<StarterTownGameplayCatalog.Point> points,
        IReadOnlyDictionary<string, Transform[]> paths, string kind)
    {
        if (points.Select(point => point.Id).Distinct(StringComparer.Ordinal).Count() != points.Count ||
            points.Select(point => point.HierarchyPath).Distinct(StringComparer.Ordinal).Count() != points.Count)
            throw new InvalidOperationException($"Stage 4 {kind} IDs or hierarchy paths are duplicated.");
        foreach (StarterTownGameplayCatalog.Point point in points)
        {
            if (!paths.TryGetValue(point.HierarchyPath, out Transform[] matches) || matches.Length != 1 ||
                !TryValidatePoint(matches[0], point))
                throw new InvalidOperationException($"Stage 4 {kind} point is missing, moved, or has wrong owner: {point.Id}");
        }
    }

    private static bool TryValidatePoint(Transform transform, StarterTownGameplayCatalog.Point point)
    {
        if (transform == null ||
                !transform.gameObject.activeInHierarchy ||
                Vector3.Distance(transform.position, new Vector3((float)point.X, (float)point.Y, (float)point.Z)) > 0.05f ||
                !StarterTownGameplayCatalog.TryResolveZone(point.X, point.Z, out StarterTownGameplayCatalog.Zone owner) ||
                owner.Id != point.OwnerZoneId || !string.Equals(owner.Name, point.OwnerZoneName, StringComparison.Ordinal) ||
                point.Radius != 4)
            return false;
        return true;
    }

    private static void WriteManifest()
    {
        string path = AbsolutePath(ManifestPath);
        File.WriteAllText(path, JsonUtility.ToJson(new Stage4Manifest
        {
            schemaVersion = 1,
            catalogFingerprint = StarterTownGameplayCatalog.Fingerprint,
            gatherPointCount = StarterTownGameplayCatalog.GatherPoints.Count,
            servicePointCount = StarterTownGameplayCatalog.ServicePoints.Count,
            gatherPointIds = StarterTownGameplayCatalog.GatherPoints.Select(point => point.Id).ToArray(),
            servicePointIds = StarterTownGameplayCatalog.ServicePoints.Select(point => point.Id).ToArray(),
            enterableHouseCount = 6,
        }, true));
    }

    private static void EnsureBackup()
    {
        string markerPath = Path.Combine(BackupRoot, BackupMarkerFileName);
        if (File.Exists(markerPath)) return;
        Directory.CreateDirectory(BackupRoot);
        File.Copy(AbsolutePath(ClientScenePath), Path.Combine(BackupRoot, BackupSceneFileName), true);
        bool manifestExisted = File.Exists(AbsolutePath(ManifestPath));
        bool manifestMetaExisted = File.Exists(AbsolutePath(ManifestPath) + ".meta");
        if (manifestExisted)
            File.Copy(AbsolutePath(ManifestPath), Path.Combine(BackupRoot, "stage4-manifest.json"), true);
        if (manifestMetaExisted)
            File.Copy(AbsolutePath(ManifestPath) + ".meta", Path.Combine(BackupRoot, "stage4-manifest.json.meta"), true);
        File.WriteAllText(markerPath, JsonUtility.ToJson(new Stage4Backup
        {
            schemaVersion = 1,
            manifestExisted = manifestExisted,
            manifestMetaExisted = manifestMetaExisted,
        }, true));
    }

    private static void EnsureCleanEditor()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode ||
            EditorSceneManager.GetSceneManagerSetup().Any(scene => scene.isLoaded &&
                SceneManager.GetSceneByPath(scene.path).isDirty))
            throw new InvalidOperationException("Save open scenes and stop Play mode before Stage 4 installation.");
    }

    private static void RestoreSceneSetupOrOpenClient(SceneSetup[] setup)
    {
        if (setup != null && setup.Any(scene => scene.isLoaded && scene.isActive))
            EditorSceneManager.RestoreSceneManagerSetup(setup);
        else
            EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Single);
    }

    private static string HierarchyPath(Transform transform)
    {
        var names = new List<string>();
        for (Transform current = transform; current != null; current = current.parent)
            names.Add(current.name);
        names.Reverse();
        return string.Join("/", names);
    }

    private static List<T> FindInScene<T>(Scene scene) where T : Component => scene.GetRootGameObjects()
        .SelectMany(root => root.GetComponentsInChildren<T>(true)).ToList();
    private static string AbsolutePath(string relative) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", relative));
    private static string BackupRoot => Path.GetFullPath(Path.Combine(Application.dataPath, "..", BackupRelativePath));

    [Serializable] private sealed class Stage4Manifest
    {
        public int schemaVersion;
        public string catalogFingerprint;
        public int gatherPointCount;
        public int servicePointCount;
        public string[] gatherPointIds;
        public string[] servicePointIds;
        public int enterableHouseCount;
    }

    [Serializable] private sealed class Stage4Backup
    {
        public int schemaVersion;
        public bool manifestExisted;
        public bool manifestMetaExisted;
    }
}
