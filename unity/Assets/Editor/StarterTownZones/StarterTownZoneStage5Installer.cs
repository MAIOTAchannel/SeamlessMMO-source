using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>常駐用の正常終了コンポーネントだけを追加し、四つのサーバーを更新する。</summary>
public static class StarterTownZoneStage5Installer
{
    public static void InstallAndBuildServers()
    {
        string[] args = Environment.GetCommandLineArgs();
        int outputIndex = Array.IndexOf(args, "-buildOutput");
        if (outputIndex < 0 || outputIndex + 1 >= args.Length)
            throw new ArgumentException("An explicit -buildOutput directory is required.");
        string output = Path.GetFullPath(args[outputIndex + 1]);
        if (Directory.Exists(output)) throw new IOException("Use a new output directory; existing builds are preserved.");
        if (EditorApplication.isPlayingOrWillChangePlaymode || Enumerable.Range(0, SceneManager.sceneCount)
            .Any(index => SceneManager.GetSceneAt(index).isDirty))
            throw new InvalidOperationException("Stop play mode and save existing scenes first.");
        if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            throw new InvalidOperationException("The Windows x64 target is required.");

        Directory.CreateDirectory(output);
        string backup = Path.Combine(output, "scene-backup");
        Directory.CreateDirectory(backup);
        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        StandaloneBuildSubtarget previousSubtarget = EditorUserBuildSettings.standaloneBuildSubtarget;
        var result = new Result();
        try
        {
            string manifestError = StarterTownZonePartitionGenerator.ValidateManifest();
            if (!string.IsNullOrEmpty(manifestError)) throw new InvalidOperationException(manifestError);
            StarterTownZoneStage3Installer.ValidateInstalledTopology();
            result.sourcesBeforeInstallation = CaptureSources();
            // 全sceneのバックアップを取得してから、Editor APIで変更する。
            foreach (var zone in StarterTownZonePartitionGenerator.Manifest)
            {
                string fullPath = AbsoluteAsset(zone.ScenePath);
                string backupPath = Path.Combine(backup, Path.GetFileName(fullPath));
                File.Copy(fullPath, backupPath, false);
                string sourceHash = Hash(fullPath);
                string backupHash = Hash(backupPath);
                if (sourceHash != backupHash) throw new IOException("Scene backup hash mismatch.");
                result.backups.Add(new SceneBackup { path = zone.ScenePath, backupPath = backupPath,
                    beforeSha256 = sourceHash, backupSha256 = backupHash });
            }
            foreach (var zone in StarterTownZonePartitionGenerator.Manifest)
            {
                Scene scene = EditorSceneManager.OpenScene(zone.ScenePath, OpenSceneMode.Single);
                GatewayConnector[] connectors = scene.GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<GatewayConnector>(true)).ToArray();
                if (connectors.Length != 1 || !connectors[0].isActiveAndEnabled ||
                    connectors[0].GetComponent<ZoneManagerRegistrar>() == null)
                    throw new InvalidOperationException("Expected one active connector with its registrar: " + zone.ZoneName);
                string before = TransformSnapshot(scene);
                ZoneDrainController[] existing = scene.GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<ZoneDrainController>(true)).ToArray();
                if (existing.Length > 1 || (existing.Length == 1 && existing[0].gameObject != connectors[0].gameObject))
                    throw new InvalidOperationException("Conflicting drain controller: " + zone.ZoneName);
                ZoneDrainController controller = existing.Length == 0
                    ? connectors[0].gameObject.AddComponent<ZoneDrainController>() : existing[0];
                if (!controller.isActiveAndEnabled) throw new InvalidOperationException("Drain controller is disabled.");
                if (before != TransformSnapshot(scene)) throw new InvalidOperationException("Scene layout changed.");
                EditorSceneManager.MarkSceneDirty(scene);
                if (!EditorSceneManager.SaveScene(scene)) throw new IOException("Could not save " + zone.ScenePath);
                Scene reopened = EditorSceneManager.OpenScene(zone.ScenePath, OpenSceneMode.Single);
                if (before != TransformSnapshot(reopened) || reopened.GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<ZoneDrainController>(true)).Count() != 1)
                    throw new InvalidOperationException("Saved scene layout or drain wiring differs.");
                result.scenes.Add(new SceneProof { path = zone.ScenePath, sha256 = Hash(AbsoluteAsset(zone.ScenePath)),
                    layoutUnchanged = true, drainControllers = 1 });
            }
            StarterTownZoneStage3Installer.ValidateInstalledTopology();
            SourceHash[] sources = CaptureSources();
            EditorUserBuildSettings.standaloneBuildSubtarget = StandaloneBuildSubtarget.Server;
            foreach (var zone in StarterTownZonePartitionGenerator.Manifest)
            {
                string exe = Path.Combine(output, "Server", Path.GetFileNameWithoutExtension(zone.ScenePath), "ZoneServer.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(exe));
                BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
                    scenes = new[] { zone.ScenePath }, locationPathName = exe, target = BuildTarget.StandaloneWindows64,
                    subtarget = (int)StandaloneBuildSubtarget.Server, options = BuildOptions.Development });
                result.builds.Add(new BuildProof { zone = zone.ZoneName, result = report.summary.result.ToString(),
                    errors = report.summary.totalErrors });
                if (report.summary.result != BuildResult.Succeeded || report.summary.totalErrors != 0)
                    throw new InvalidOperationException("Server build failed: " + zone.ZoneName);
            }
            SourceHash[] after = CaptureSources();
            if (!sources.Select(x => x.path + x.sha256).SequenceEqual(after.Select(x => x.path + x.sha256)))
                throw new InvalidOperationException("Source changed while building.");
            result.sources = sources;
            result.sourcesUnchanged = true;
            result.artifacts = Directory.GetFiles(Path.Combine(output, "Server"), "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal).Select(path => new SourceHash {
                    path = path.Substring(output.Length + 1).Replace('\\', '/'), sha256 = Hash(path) }).ToArray();
            result.success = result.builds.Count == 4;
        }
        catch (Exception exception) { result.error = exception.ToString(); throw; }
        finally
        {
            EditorUserBuildSettings.standaloneBuildSubtarget = previousSubtarget;
            if (setup.Any(entry => entry.isLoaded && !string.IsNullOrEmpty(entry.path)))
                EditorSceneManager.RestoreSceneManagerSetup(setup);
            else EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            File.WriteAllText(Path.Combine(output, "stage5-server-build.json"), JsonUtility.ToJson(result, true));
        }
    }

    private static string TransformSnapshot(Scene scene) => string.Join("\n", scene.GetRootGameObjects()
        .SelectMany(root => root.GetComponentsInChildren<Transform>(true)).Select(transform =>
            HierarchyKey(transform) + "|" + transform.gameObject.activeSelf + "|" + Vector(transform.localPosition) + "|" +
            Vector(transform.localScale) + "|" + transform.localRotation.x.ToString("R", CultureInfo.InvariantCulture) + "|" +
            transform.localRotation.y.ToString("R", CultureInfo.InvariantCulture) + "|" +
            transform.localRotation.z.ToString("R", CultureInfo.InvariantCulture) + "|" +
            transform.localRotation.w.ToString("R", CultureInfo.InvariantCulture)).OrderBy(value => value, StringComparer.Ordinal));
    private static string HierarchyKey(Transform transform) =>
        (transform.parent == null ? "" : HierarchyKey(transform.parent) + "/") + transform.GetSiblingIndex() + ":" + transform.name;
    private static string Vector(Vector3 vector) => string.Join(",", vector.x.ToString("R", CultureInfo.InvariantCulture),
        vector.y.ToString("R", CultureInfo.InvariantCulture), vector.z.ToString("R", CultureInfo.InvariantCulture));
    private static string AbsoluteAsset(string asset) => Path.GetFullPath(Path.Combine(Application.dataPath, "..", asset));
    private static string Hash(string path) { using var stream = File.OpenRead(path); using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant(); }
    private static SourceHash[] CaptureSources()
    {
        SourceHash[] inherited = JsonUtility.FromJson<SourceSnapshot>(
            StarterTownZoneStage3Installer.CaptureBuildSourcesJson()).sources;
        return inherited.Concat(new[] {
            new SourceHash { path = "unity/Assets/Editor/StarterTownZones/StarterTownZoneStage5Installer.cs",
                sha256 = Hash(AbsoluteAsset("Assets/Editor/StarterTownZones/StarterTownZoneStage5Installer.cs")) },
            new SourceHash { path = "unity/Assets/Editor/StarterTownZones/StarterTownZoneStage5Installer.cs.meta",
                sha256 = Hash(AbsoluteAsset("Assets/Editor/StarterTownZones/StarterTownZoneStage5Installer.cs.meta")) }
        }).OrderBy(entry => entry.path, StringComparer.Ordinal).ToArray();
    }
    [Serializable] private sealed class Result { public int schemaVersion = 1; public bool success, sourcesUnchanged;
        public string error; public List<SceneProof> scenes = new(); public List<BuildProof> builds = new();
        public List<SceneBackup> backups = new(); public SourceHash[] sourcesBeforeInstallation, sources, artifacts; }
    [Serializable] private sealed class SourceSnapshot { public SourceHash[] sources; }
    [Serializable] private sealed class SceneBackup { public string path, backupPath, beforeSha256, backupSha256; }
    [Serializable] private sealed class SceneProof { public string path, sha256; public bool layoutUnchanged; public int drainControllers; }
    [Serializable] private sealed class BuildProof { public string zone, result; public int errors; }
    [Serializable] private sealed class SourceHash { public string path, sha256; }
}
