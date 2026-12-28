#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class BuildSettingsStore
{
    public const string SettingsPath = "ProjectSettings/SeamlessBuildSettings.json";
    private const string DefaultOutputRoot = "Builds";

    public static Data Load()
    {
        return Load(SettingsPath);
    }

    internal static Data Load(string settingsPath)
    {
        if (!File.Exists(settingsPath))
        {
            var defaults = CreateDefault();
            ApplyProjectDefaults(defaults, restoreStreamedScenes: true);
            Save(defaults, settingsPath);
            return defaults;
        }

        try
        {
            var json = File.ReadAllText(settingsPath);
            var data = JsonUtility.FromJson<Data>(json) ?? CreateDefault();
            data.Normalize();
            if (data.clientScenes.paths.Count == 0 && data.serverScenes.paths.Count == 0)
                ApplyProjectDefaults(data, restoreStreamedScenes: false);
            return data;
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"Failed to load build settings JSON. Falling back to defaults: {settingsPath}\n{exception}");
            Data defaults = CreateDefault();
            ApplyProjectDefaults(defaults, restoreStreamedScenes: true);
            return defaults;
        }
    }

    public static void Save(Data data)
    {
        Save(data, SettingsPath);
    }

    private static void Save(Data data, string settingsPath)
    {
        data ??= CreateDefault();
        data.Normalize();

        var directory = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(settingsPath, JsonUtility.ToJson(data, true));
    }

    public static Data CreateDefault()
    {
        return new Data
        {
            outputRoot = DefaultOutputRoot,
            developmentBuild = false,
            cleanBeforeBuild = false,
            selectedTarget = 0,
            clientScenes = new SceneListData(),
            serverScenes = new SceneListData()
        };
    }

    /// <summary>
    /// 通常ビルドの既定値には、AdventureTrail に加えて StarterTown の共通 client を含めます。
    /// VS-00 専用ビルドは manifest を直接使うため、この既定値の影響を受けません。
    /// </summary>
    private static void ApplyProjectDefaults(Data data, bool restoreStreamedScenes)
    {
        AdventureTrailBuildSceneManifest manifest = AssetDatabase.LoadAssetAtPath<AdventureTrailBuildSceneManifest>(
            AdventureTrailBuildSceneManifest.AssetPath);
        if (manifest != null)
            ApplyManifest(data, manifest, restoreStreamedScenes);

        data.clientScenes.paths = new[]
        {
            "Assets/_Client/Scenes/StartScene.unity",
            "Assets/_Client/Scenes/LoginScene.unity",
            "Assets/_Client/Scenes/StarterTown/StarterTown.unity"
        }.Concat(data.clientScenes.paths).Distinct().ToList();
        data.clientScenes.enabled = CreateEnabledList(data.clientScenes.paths.Count);
        data.Normalize();
    }

    /// <summary>
    /// 追跡対象の manifest からシーン一覧を復元する。restoreStreamedScenes は、ローカル JSON が無いときだけ true にし、
    /// セル分割の既定値（clientScenes にあるものだけ）も復元する。既存 JSON にキーがなければ空のままにする。
    /// </summary>
    public static void ApplyManifest(Data data, AdventureTrailBuildSceneManifest manifest, bool restoreStreamedScenes)
    {
        data.clientScenes.paths = new List<string>(manifest.ClientScenePaths);
        data.clientScenes.enabled = CreateEnabledList(manifest.ClientScenePaths.Count);
        data.serverScenes.paths = new List<string>(manifest.ServerScenePaths);
        data.serverScenes.enabled = CreateEnabledList(manifest.ServerScenePaths.Count);
        if (restoreStreamedScenes)
            data.streamedClientScenes = data.clientScenes.paths.Where(manifest.StreamedClientScenePaths.Contains).ToList();
        data.Normalize();
    }

    private static List<bool> CreateEnabledList(int count)
    {
        var enabled = new List<bool>(count);
        for (int index = 0; index < count; index++)
            enabled.Add(true);
        return enabled;
    }

    [Serializable]
    public sealed class Data
    {
        public string outputRoot = DefaultOutputRoot;
        public bool developmentBuild;
        public bool cleanBeforeBuild;
        public int selectedTarget;
        public SceneListData clientScenes = new();
        public SceneListData serverScenes = new();
        /// <summary>ビルド時にセル分割する clientScenes のシーンパス。キーがない JSON は空（分割しない）。</summary>
        public List<string> streamedClientScenes = new();

        public void Normalize()
        {
            outputRoot = string.IsNullOrWhiteSpace(outputRoot) ? DefaultOutputRoot : outputRoot;
            clientScenes ??= new SceneListData();
            serverScenes ??= new SceneListData();
            clientScenes.Normalize();
            serverScenes.Normalize();
            streamedClientScenes ??= new List<string>();
        }
    }

    [Serializable]
    public sealed class SceneListData
    {
        public List<string> paths = new();
        public List<bool> enabled = new();

        public void Normalize()
        {
            paths ??= new List<string>();
            enabled ??= new List<bool>();

            while (enabled.Count < paths.Count)
            {
                enabled.Add(true);
            }

            while (enabled.Count > paths.Count)
            {
                enabled.RemoveAt(enabled.Count - 1);
            }
        }
    }
}
#endif
