using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

/// <summary>通常ビルドの初期 Scene 選択と、既存ローカル設定の保持を検証します。</summary>
public sealed class DefaultWorldBuildSettingsTests
{
    private string settingsPath;

    [SetUp]
    public void SetUp()
    {
        settingsPath = Path.Combine(Path.GetTempPath(), "SeamlessBuildDefaults-" + Guid.NewGuid().ToString("N") + ".json");
    }

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(settingsPath))
            File.Delete(settingsPath);
    }

    [Test]
    public void Load_MissingSettingsIncludesFrontendAndStarterTownAndPersistsThem()
    {
        BuildSettingsStore.Data data = BuildSettingsStore.Load(settingsPath);

        AssertTownDefaults(data);
        Assert.That(data.streamedClientScenes, Is.EqualTo(new[] { "Assets/_Client/Scenes/AdventureTrailWorld.unity" }));
        Assert.That(File.Exists(settingsPath), Is.True);
        BuildSettingsStore.Data reloaded = BuildSettingsStore.Load(settingsPath);
        Assert.That(reloaded.clientScenes.paths, Is.EqualTo(data.clientScenes.paths));
        Assert.That(reloaded.serverScenes.paths, Is.EqualTo(data.serverScenes.paths));
        Assert.That(reloaded.streamedClientScenes, Is.EqualTo(data.streamedClientScenes));
    }

    [Test]
    public void Load_InvalidSettingsIncludesStarterTownWithoutOverwritingInvalidFile()
    {
        const string invalidJson = "{ broken json";
        File.WriteAllText(settingsPath, invalidJson);
        LogAssert.Expect(LogType.Warning, new Regex("Failed to load build settings JSON\\. Falling back to defaults:"));

        BuildSettingsStore.Data data = BuildSettingsStore.Load(settingsPath);

        AssertTownDefaults(data);
        Assert.That(File.ReadAllText(settingsPath), Is.EqualTo(invalidJson));
    }

    [Test]
    public void Load_EmptyLegacySettingsIncludesStarterTownWithoutEnablingStreaming()
    {
        const string legacyJson = "{\"outputRoot\":\"CustomBuilds\"}";
        File.WriteAllText(settingsPath, legacyJson);

        BuildSettingsStore.Data data = BuildSettingsStore.Load(settingsPath);

        AssertTownDefaults(data);
        Assert.That(data.outputRoot, Is.EqualTo("CustomBuilds"));
        Assert.That(data.streamedClientScenes, Is.Empty);
        Assert.That(File.ReadAllText(settingsPath), Is.EqualTo(legacyJson));
    }

    [Test]
    public void Load_ExistingSelectionPreservesDisabledScenesAndDoesNotAddDefaults()
    {
        var original = BuildSettingsStore.CreateDefault();
        original.clientScenes.paths.Add("Assets/_Client/Scenes/AdventureTrailWorld.unity");
        original.clientScenes.enabled.Add(false);
        original.serverScenes.paths.Add("Assets/_Server/Scenes/AdventureTrailVillage.unity");
        original.serverScenes.enabled.Add(false);
        string json = JsonUtility.ToJson(original);
        File.WriteAllText(settingsPath, json);

        BuildSettingsStore.Data data = BuildSettingsStore.Load(settingsPath);

        Assert.That(data.clientScenes.paths, Is.EqualTo(original.clientScenes.paths));
        Assert.That(data.clientScenes.enabled, Is.EqualTo(original.clientScenes.enabled));
        Assert.That(data.serverScenes.paths, Is.EqualTo(original.serverScenes.paths));
        Assert.That(data.serverScenes.enabled, Is.EqualTo(original.serverScenes.enabled));
        Assert.That(data.streamedClientScenes, Is.Empty);
        Assert.That(File.ReadAllText(settingsPath), Is.EqualTo(json));
    }

    [Test]
    public void ApplyManifest_KeepsVs00DedicatedScenesSeparateFromProjectDefaults()
    {
        var manifest = AssetDatabase.LoadAssetAtPath<AdventureTrailBuildSceneManifest>(AdventureTrailBuildSceneManifest.AssetPath);
        Assert.That(manifest, Is.Not.Null);
        var data = BuildSettingsStore.CreateDefault();

        BuildSettingsStore.ApplyManifest(data, manifest, restoreStreamedScenes: false);

        Assert.That(data.clientScenes.paths, Is.EqualTo(manifest.ClientScenePaths));
        Assert.That(data.serverScenes.paths, Is.EqualTo(manifest.ServerScenePaths));
        Assert.That(data.clientScenes.paths, Does.Not.Contain("Assets/_Client/Scenes/StarterTown/StarterTown.unity"));
    }

    private static void AssertTownDefaults(BuildSettingsStore.Data data)
    {
        Assert.That(data.clientScenes.paths.Take(3), Is.EqualTo(new[]
        {
            "Assets/_Client/Scenes/StartScene.unity",
            "Assets/_Client/Scenes/LoginScene.unity",
            "Assets/_Client/Scenes/StarterTown/StarterTown.unity"
        }));
        Assert.That(data.clientScenes.paths, Does.Contain("Assets/_Client/Scenes/AdventureTrailWorld.unity"));
        var manifest = AssetDatabase.LoadAssetAtPath<AdventureTrailBuildSceneManifest>(AdventureTrailBuildSceneManifest.AssetPath);
        Assert.That(manifest, Is.Not.Null);
        Assert.That(data.serverScenes.paths, Is.EqualTo(manifest.ServerScenePaths));
        Assert.That(data.clientScenes.enabled, Is.All.True);
        Assert.That(data.serverScenes.enabled, Is.All.True);
        Assert.That(data.clientScenes.paths.Distinct().Count(), Is.EqualTo(data.clientScenes.paths.Count));
        Assert.That(data.serverScenes.paths.Distinct().Count(), Is.EqualTo(data.serverScenes.paths.Count));
        foreach (string path in data.clientScenes.paths.Concat(data.serverScenes.paths))
            Assert.That(AssetDatabase.LoadAssetAtPath<SceneAsset>(path), Is.Not.Null, path);

        BuildScript.SceneList selectedClient = BuildScript.SceneList.FromStore(data.clientScenes);
        BuildScript.ClientStreamingPlan plan = BuildScript.PlanClientStreaming(selectedClient.EnabledPaths(), data.streamedClientScenes, Array.Empty<string>());
        Assert.That(plan.Scenes, Does.Contain("Assets/_Client/Scenes/StarterTown/StarterTown.unity"));
        Assert.That(plan.StreamedScenes, Does.Not.Contain("Assets/_Client/Scenes/StarterTown/StarterTown.unity"));
    }
}
