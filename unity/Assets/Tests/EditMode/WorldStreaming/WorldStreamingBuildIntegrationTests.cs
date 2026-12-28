using NUnit.Framework;
using Seamless.WorldStreaming;
using UnityEngine;

public sealed class WorldStreamingBuildIntegrationTests
{
    [Test]
    public void GameplayScene_OfASplitBuild_ResolvesToTheBaseSceneName()
    {
        // 分割ビルドの一覧は「Base、セル…」の順。最初のゲームプレイシーンは Base で、
        // Base 名はマニフェストを引けないので、そのまま返る。
        string selected = FrontendSceneFlow.SelectGameplaySceneName(new[] { "W_Base", "W_C_0_0", "W_C_1_0" });

        Assert.That(selected, Is.EqualTo("W_Base"));
        Assert.That(WorldStreamingCatalog.ResolveLoadScene(selected, _ => null), Is.EqualTo("W_Base"));
    }

    private static WorldStreamingManifest Manifest()
    {
        var manifest = ScriptableObject.CreateInstance<WorldStreamingManifest>();
        manifest.SourceScenePath = "Assets/_Client/Scenes/W.unity";
        manifest.BaseScenePath = "Assets/_Client/Scenes/__Streaming/W/W_Base.unity";
        return manifest;
    }

    [Test]
    public void IsBootstrapWorldScene_TreatsTheBaseSceneAsItsSourceWorld()
    {
        WorldStreamingManifest manifest = Manifest();
        try
        {
            Assert.That(AdminZoneSceneResolver.IsBootstrapWorldScene(manifest.BaseScenePath, manifest.SourceScenePath, manifest), Is.True);
            Assert.That(AdminZoneSceneResolver.IsBootstrapWorldScene(manifest.BaseScenePath, "Assets/_Client/Scenes/Other.unity", manifest), Is.False);
            // 別のシーンから起動したときに、他ワールドのマニフェストで同一視しない。
            Assert.That(AdminZoneSceneResolver.IsBootstrapWorldScene("Assets/_Client/Scenes/Other.unity", manifest.SourceScenePath, manifest), Is.False);
        }
        finally { Object.DestroyImmediate(manifest); }
    }

    [Test]
    public void IsBootstrapWorldScene_WithoutManifest_ComparesPathsOnly()
    {
        Assert.That(AdminZoneSceneResolver.IsBootstrapWorldScene("Assets/A.unity", "Assets/A.unity", null), Is.True);
        Assert.That(AdminZoneSceneResolver.IsBootstrapWorldScene("Assets/A_Base.unity", "Assets/A.unity", null), Is.False);
    }
}
