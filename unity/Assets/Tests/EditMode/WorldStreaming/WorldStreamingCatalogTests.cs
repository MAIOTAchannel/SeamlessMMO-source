using NUnit.Framework;
using Seamless.WorldStreaming;
using UnityEngine;

public sealed class WorldStreamingCatalogTests
{
    [Test]
    public void ResolveLoadScene_WithoutManifest_ReturnsOriginalSceneName()
    {
        Assert.That(WorldStreamingCatalog.ResolveLoadScene("AdventureTrailWorld", _ => null), Is.EqualTo("AdventureTrailWorld"));
    }

    [Test]
    public void ResolveLoadScene_WithUnknownScene_ReturnsOriginalWithoutTouchingResources()
    {
        Assert.That(WorldStreamingCatalog.ResolveLoadScene("NoSuchWorldForStreamingTest"), Is.EqualTo("NoSuchWorldForStreamingTest"));
    }

    [Test]
    public void ResolveLoadScene_WithManifest_ReturnsBaseSceneName()
    {
        var manifest = ScriptableObject.CreateInstance<WorldStreamingManifest>();
        try
        {
            manifest.BaseScenePath = "Assets/_Client/Scenes/__Streaming/W/W_Base.unity";

            Assert.That(WorldStreamingCatalog.ResolveLoadScene("W", _ => manifest, _ => true), Is.EqualTo("W_Base"));
        }
        finally { Object.DestroyImmediate(manifest); }
    }

    [Test]
    public void ResolveLoadScene_HandlesEmptyName()
    {
        Assert.That(WorldStreamingCatalog.ResolveLoadScene(string.Empty, _ => null), Is.EqualTo(string.Empty));
        Assert.That(WorldStreamingCatalog.ResolveLoadScene(null, _ => null), Is.Null);
    }

    [Test]
    public void TryGetManifestForBaseScene_RejectsNamesWithoutBaseSuffix()
    {
        Assert.That(WorldStreamingCatalog.TryGetManifestForBaseScene("AdventureTrailWorld", out _), Is.False);
        Assert.That(WorldStreamingCatalog.TryGetManifestForBaseScene("_Base", out _), Is.False);
    }

    private static WorldStreamingManifest ManifestWithCells()
    {
        var manifest = ScriptableObject.CreateInstance<WorldStreamingManifest>();
        manifest.BaseScenePath = "Assets/W/W_Base.unity";
        manifest.Cells = new[]
        {
            new WorldStreamingManifest.CellEntry { X = 0, Z = 0, ScenePath = "Assets/W/Cells/W_C_0_0.unity" },
            new WorldStreamingManifest.CellEntry { X = 1, Z = 0, ScenePath = "Assets/W/Cells/W_C_1_0.unity" },
        };
        return manifest;
    }

    [Test]
    public void ResolveLoadScene_FallsBackWhenTheBaseSceneCannotBeLoaded()
    {
        var manifest = ManifestWithCells();
        try
        {
            string result = WorldStreamingCatalog.ResolveLoadScene("W", _ => manifest, path => !path.EndsWith("W_Base.unity"));

            Assert.That(result, Is.EqualTo("W"));
        }
        finally { Object.DestroyImmediate(manifest); }
    }

    [Test]
    public void ResolveLoadScene_FallsBackWhenAnyCellCannotBeLoaded()
    {
        var manifest = ManifestWithCells();
        try
        {
            string result = WorldStreamingCatalog.ResolveLoadScene("W", _ => manifest, path => !path.EndsWith("W_C_1_0.unity"));

            Assert.That(result, Is.EqualTo("W"));
        }
        finally { Object.DestroyImmediate(manifest); }
    }

    [Test]
    public void ResolveLoadScene_ReturnsBaseWhenEverySceneCanBeLoaded()
    {
        var manifest = ManifestWithCells();
        try
        {
            Assert.That(WorldStreamingCatalog.ResolveLoadScene("W", _ => manifest, _ => true), Is.EqualTo("W_Base"));
        }
        finally { Object.DestroyImmediate(manifest); }
    }

    [Test]
    public void ResolveLoadScene_DefaultEditorCheckFallsBackWhenSceneFilesAreMissing()
    {
        var manifest = ManifestWithCells(); // 存在しないパス
        try
        {
            Assert.That(WorldStreamingCatalog.ResolveLoadScene("W", _ => manifest), Is.EqualTo("W"));

            manifest.BaseScenePath = "Assets/_Client/Scenes/StartScene.unity";
            manifest.Cells = System.Array.Empty<WorldStreamingManifest.CellEntry>();
            Assert.That(WorldStreamingCatalog.ResolveLoadScene("W", _ => manifest), Is.EqualTo("StartScene"), "existing scene passes");

            manifest.Cells = new[] { new WorldStreamingManifest.CellEntry { ScenePath = string.Empty } };
            Assert.That(WorldStreamingCatalog.ResolveLoadScene("W", _ => manifest), Is.EqualTo("W"), "empty cell path is refused");
        }
        finally { Object.DestroyImmediate(manifest); }
    }
}
