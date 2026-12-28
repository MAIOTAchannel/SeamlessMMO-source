using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public sealed class WorldStreamingBuildScopeTests
{
    private const string StreamingFolder = WorldCellSplitter.DefaultOutputRoot;
    private const string TestFolder = StreamingFolder + "/__BuildScopeTest";
    private const string SourceFolder = TestFolder + "/Src";
    private const string OutputRoot = TestFolder + "/Out";
    private const string HostPath = TestFolder + "/Host.unity";
    private const string SourcePath = SourceFolder + "/ScopeWorld.unity";

    private bool _createdStreamingFolder;

    [SetUp]
    public void SetUp()
    {
        Cleanup();
        _createdStreamingFolder = !AssetDatabase.IsValidFolder(StreamingFolder);
        EnsureFolder(SourceFolder);
        // 無題の未保存シーンが残っていると追加シーンを作れない。保存済みの空シーンを土台にする。
        Scene host = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        Assert.That(EditorSceneManager.SaveScene(host, HostPath), Is.True);

        Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        try
        {
            GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.position = new Vector3(10, 0, 10);
            SceneManager.MoveGameObjectToScene(cube, scene);
            Assert.That(EditorSceneManager.SaveScene(scene, SourcePath), Is.True);
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, true);
        }
    }

    [TearDown]
    public void TearDown()
    {
        Cleanup();
        if (_createdStreamingFolder && AssetDatabase.IsValidFolder(StreamingFolder) &&
            AssetDatabase.FindAssets(string.Empty, new[] { StreamingFolder }).Length == 0)
            AssetDatabase.DeleteAsset(StreamingFolder);
    }

    private static void Cleanup()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        if (AssetDatabase.IsValidFolder(TestFolder))
            AssetDatabase.DeleteAsset(TestFolder);
        if (Directory.Exists(TestFolder))
            Directory.Delete(TestFolder, true);
        if (File.Exists(TestFolder + ".meta"))
            File.Delete(TestFolder + ".meta");
        AssetDatabase.Refresh();
    }

    private static void EnsureFolder(string folder)
    {
        if (AssetDatabase.IsValidFolder(folder))
            return;
        string parent = Path.GetDirectoryName(folder).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
    }

    private static Dictionary<string, WorldStreamingBuildScope.SplitScenes> Splits() => new()
    {
        ["B.unity"] = new WorldStreamingBuildScope.SplitScenes("B_Base.unity", new[] { "B_C_0_0.unity", "B_C_1_0.unity" }),
    };

    [Test]
    public void ComposeBuildScenes_PutsBaseWhereTheSourceWasAndCellsAfterIt()
    {
        string[] composed = WorldStreamingBuildScope.ComposeBuildScenes(new[] { "A.unity", "B.unity", "C.unity" }, Splits());

        Assert.That(composed, Is.EqualTo(new[] { "A.unity", "B_Base.unity", "B_C_0_0.unity", "B_C_1_0.unity", "C.unity" }));
    }

    [Test]
    public void ComposeBuildScenes_KeepsScenesThatAreNotSplit()
    {
        var scenes = new[] { "A.unity", "C.unity" };

        Assert.That(WorldStreamingBuildScope.ComposeBuildScenes(scenes, Splits()), Is.EqualTo(scenes));
        Assert.That(WorldStreamingBuildScope.ComposeBuildScenes(scenes, null), Is.EqualTo(scenes));
    }

    [Test]
    public void SelectTargets_IgnoresScenesThatAreNotInTheBuildList()
    {
        // ビルド一覧（有効なシーンだけ）にないシーンは、分割対象に指定されていても分割しない。
        string[] targets = WorldStreamingBuildScope.SelectTargets(
            new[] { "A.unity", "B.unity" }, new[] { "B.unity", "Disabled.unity", "B.unity", "" });

        Assert.That(targets, Is.EqualTo(new[] { "B.unity" }));
        Assert.That(WorldStreamingBuildScope.SelectTargets(new[] { "A.unity" }, null), Is.Empty);
    }

    [Test]
    public void Create_SplitsTheStreamedSceneAndReplacesItInTheBuildList()
    {
        using WorldStreamingBuildScope scope = WorldStreamingBuildScope.Create(
            new[] { "Assets/Other.unity", SourcePath }, new[] { SourcePath }, enabled: true, OutputRoot);

        Assert.That(scope.Results, Has.Count.EqualTo(1));
        var manifest = scope.Results[0].Manifest;
        Assert.That(manifest.Cells, Is.Not.Empty);
        Assert.That(scope.BuildScenes.First(), Is.EqualTo("Assets/Other.unity"));
        Assert.That(scope.BuildScenes[1], Is.EqualTo(manifest.BaseScenePath));
        Assert.That(scope.BuildScenes.Skip(2), Is.EqualTo(manifest.Cells.Select(cell => cell.ScenePath)));
        Assert.That(scope.BuildScenes, Does.Not.Contain(SourcePath));
        Assert.That(scope.BuildScenes.Skip(1).All(File.Exists), Is.True);
    }

    [Test]
    public void Create_DoesNotSplitScenesThatAreNotStreamed()
    {
        var scenes = new[] { SourcePath };

        using WorldStreamingBuildScope scope = WorldStreamingBuildScope.Create(scenes, new string[0], enabled: true, OutputRoot);

        Assert.That(scope.Results, Is.Empty);
        Assert.That(scope.BuildScenes, Is.EqualTo(scenes));
        Assert.That(AssetDatabase.IsValidFolder(OutputRoot + "/ScopeWorld"), Is.False);
    }

    [Test]
    public void Create_DeletesStaleGeneratedWorldsThatAreNotSplitThisTime()
    {
        string stale = OutputRoot + "/StaleWorld";
        EnsureFolder(stale);
        File.WriteAllText(stale + "/marker.txt", "stale");
        AssetDatabase.Refresh();

        using (WorldStreamingBuildScope.Create(new[] { SourcePath }, new[] { SourcePath }, enabled: true, OutputRoot))
        {
            Assert.That(AssetDatabase.IsValidFolder(stale), Is.False);
            Assert.That(AssetDatabase.IsValidFolder(OutputRoot + "/ScopeWorld"), Is.True);
        }

        // 生成物は Dispose では消えない。
        Assert.That(AssetDatabase.IsValidFolder(OutputRoot + "/ScopeWorld"), Is.True);
    }

    [Test]
    public void Create_WhenDisabled_BuildsTheOriginalListAndRemovesGeneratedWorlds()
    {
        using (WorldStreamingBuildScope.Create(new[] { SourcePath }, new[] { SourcePath }, enabled: true, OutputRoot)) { }
        Assert.That(AssetDatabase.IsValidFolder(OutputRoot + "/ScopeWorld"), Is.True);

        var scenes = new[] { SourcePath };
        using WorldStreamingBuildScope scope = WorldStreamingBuildScope.Create(scenes, new[] { SourcePath }, enabled: false, OutputRoot);

        Assert.That(scope.Results, Is.Empty);
        Assert.That(scope.BuildScenes, Is.EqualTo(scenes));
        Assert.That(AssetDatabase.IsValidFolder(OutputRoot + "/ScopeWorld"), Is.False);
    }

    [Test]
    public void Create_WhenSplittingFails_Throws()
    {
        string missing = SourceFolder + "/Missing.unity";

        Assert.Throws<System.ArgumentException>(() =>
            WorldStreamingBuildScope.Create(new[] { missing }, new[] { missing }, enabled: true, OutputRoot));
    }

    [Test]
    public void DeleteGeneratedWorldsExcept_RefusesFoldersOutsideTheGeneratedRoot()
    {
        Assert.Throws<System.ArgumentException>(() =>
            WorldStreamingBuildScope.DeleteGeneratedWorldsExcept(new string[0], "Assets/_Client/Scenes"));
    }

    [Test]
    public void BuildSettingsData_RoundTripsStreamedClientScenes()
    {
        var data = new BuildSettingsStore.Data { streamedClientScenes = new List<string> { "Assets/_Client/Scenes/W.unity" } };

        var loaded = JsonUtility.FromJson<BuildSettingsStore.Data>(JsonUtility.ToJson(data));
        loaded.Normalize();

        Assert.That(loaded.streamedClientScenes, Is.EqualTo(new[] { "Assets/_Client/Scenes/W.unity" }));
    }

    [Test]
    public void BuildSettingsData_WithoutTheKey_IsEmpty()
    {
        const string legacyJson = "{\"outputRoot\":\"Builds\",\"clientScenes\":{\"paths\":[\"Assets/A.unity\"],\"enabled\":[true]}}";

        var loaded = JsonUtility.FromJson<BuildSettingsStore.Data>(legacyJson);
        loaded.Normalize();

        Assert.That(loaded.streamedClientScenes, Is.Empty);
        Assert.That(loaded.clientScenes.paths, Is.EqualTo(new[] { "Assets/A.unity" }));
    }

    [Test]
    public void ValidateUniqueWorldNames_RejectsSameFileNameInDifferentFoldersIgnoringCase()
    {
        Assert.Throws<System.InvalidOperationException>(() =>
            WorldStreamingBuildScope.ValidateUniqueWorldNames(new[] { "Assets/A/World.unity", "Assets/B/world.unity" }));
        Assert.DoesNotThrow(() =>
            WorldStreamingBuildScope.ValidateUniqueWorldNames(new[] { "Assets/A/World.unity", "Assets/B/Other.unity" }));
    }

    [Test]
    public void Create_WithCollidingWorldNames_ThrowsBeforeDeletingAnything()
    {
        string stale = OutputRoot + "/StaleWorld";
        EnsureFolder(stale);
        File.WriteAllText(stale + "/marker.txt", "stale");
        AssetDatabase.Refresh();
        string[] colliding = { "Assets/A/World.unity", "Assets/B/world.unity" };

        Assert.Throws<System.InvalidOperationException>(() =>
            WorldStreamingBuildScope.Create(colliding, colliding, enabled: true, OutputRoot));

        Assert.That(AssetDatabase.IsValidFolder(stale), Is.True);
    }

    [Test]
    public void ApplyManifest_RestoresStreamedScenesOnlyWhenAskedAndOnlyThoseInTheClientList()
    {
        var manifest = ScriptableObject.CreateInstance<AdventureTrailBuildSceneManifest>();
        try
        {
            manifest.ConfigureForEditor(new[] { "Assets/A.unity", "Assets/B.unity" }, new[] { "Assets/S.unity" });
            manifest.ConfigureStreamedClientScenesForEditor(new[] { "Assets/A.unity", "Assets/NotInList.unity" });

            var restored = BuildSettingsStore.CreateDefault();
            BuildSettingsStore.ApplyManifest(restored, manifest, restoreStreamedScenes: true);
            var existingJson = BuildSettingsStore.CreateDefault();
            BuildSettingsStore.ApplyManifest(existingJson, manifest, restoreStreamedScenes: false);

            Assert.That(restored.streamedClientScenes, Is.EqualTo(new[] { "Assets/A.unity" }));
            Assert.That(restored.clientScenes.paths, Is.EqualTo(new[] { "Assets/A.unity", "Assets/B.unity" }));
            Assert.That(existingJson.streamedClientScenes, Is.Empty);
        }
        finally { Object.DestroyImmediate(manifest); }
    }

    [Test]
    public void TrackedManifest_RestoresTheAdventureWorldAsStreamedFromCleanSettings()
    {
        var manifest = AssetDatabase.LoadAssetAtPath<AdventureTrailBuildSceneManifest>(AdventureTrailBuildSceneManifest.AssetPath);
        Assert.That(manifest, Is.Not.Null);

        var clean = BuildSettingsStore.CreateDefault();
        BuildSettingsStore.ApplyManifest(clean, manifest, restoreStreamedScenes: true);

        Assert.That(clean.streamedClientScenes, Is.EqualTo(new[] { "Assets/_Client/Scenes/AdventureTrailWorld.unity" }));
        Assert.That(clean.clientScenes.paths, Does.Contain(clean.streamedClientScenes[0]));
    }

    [Test]
    public void PlanClientStreaming_HonoursTheNoWorldStreamingFlagCaseInsensitively()
    {
        var scenes = new[] { "Assets/A.unity", "Assets/W.unity" };
        var streamed = new[] { "Assets/W.unity", "Assets/NotInBuild.unity" };

        var normal = BuildScript.PlanClientStreaming(scenes, streamed, new[] { "Unity.exe", "-batchmode" });
        var disabled = BuildScript.PlanClientStreaming(scenes, streamed, new[] { "Unity.exe", "-NOWORLDSTREAMING" });

        Assert.That(normal.Enabled, Is.True);
        Assert.That(normal.StreamedScenes, Is.EqualTo(new[] { "Assets/W.unity" }));
        Assert.That(disabled.Enabled, Is.False);
        Assert.That(disabled.StreamedScenes, Is.Empty);
        Assert.That(disabled.Scenes, Is.EqualTo(scenes));
    }

    [Test]
    public void PlanClientStreaming_Vs00NeverSplits()
    {
        var plan = BuildScript.PlanClientStreaming(new[] { "Assets/W.unity" }, BuildScript.Vs00StreamedScenes, new string[0]);

        Assert.That(BuildScript.Vs00StreamedScenes, Is.Empty);
        Assert.That(plan.StreamedScenes, Is.Empty);
    }

    [Test]
    public void PruneStreamedScenes_DropsScenesRemovedFromTheClientListSoTheyDoNotComeBack()
    {
        var streamed = new List<string> { "Assets/A.unity", "Assets/B.unity", "Assets/A.unity" };

        Assert.That(BuildScript.PruneStreamedScenes(streamed, new[] { "Assets/A.unity" }), Is.EqualTo(new[] { "Assets/A.unity" }));
        // 一覧を空にした後で追加し直しても、以前の指定は残らない。
        var afterClear = BuildScript.PruneStreamedScenes(streamed, new string[0]);
        Assert.That(BuildScript.PruneStreamedScenes(afterClear, new[] { "Assets/A.unity" }), Is.Empty);
    }
}
