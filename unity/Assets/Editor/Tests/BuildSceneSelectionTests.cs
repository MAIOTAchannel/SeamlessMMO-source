using System.Linq;
using NUnit.Framework;

/// <summary>
/// ビルド対象 Scene の選別（docs/system-gap-analysis.md 4.4）。
/// Client / Server のどちらでも、無効にした Scene が成果物へ混入しないことを固定する。
/// </summary>
[TestFixture]
public class BuildSceneSelectionTests
{
    private static BuildScript.SceneList CreateList(params (string Path, bool Enabled)[] entries)
    {
        var list = new BuildScript.SceneList();
        foreach ((string path, bool enabled) in entries)
            list.Add(path);

        for (int index = 0; index < entries.Length; index++)
            list.SetEnabled(index, entries[index].Enabled);

        return list;
    }

    [Test]
    public void EnabledPaths_ExcludesDisabledScenesAndKeepsOrder()
    {
        BuildScript.SceneList list = CreateList(
            ("Assets/_Client/Scenes/A.unity", true),
            ("Assets/_Client/Scenes/B.unity", false),
            ("Assets/_Client/Scenes/C.unity", true));

        Assert.That(
            list.EnabledPaths().ToArray(),
            Is.EqualTo(new[] { "Assets/_Client/Scenes/A.unity", "Assets/_Client/Scenes/C.unity" }));
    }

    [Test]
    public void EnabledPaths_IsEmptyWhenEverySceneIsDisabled()
    {
        BuildScript.SceneList list = CreateList(
            ("Assets/_Client/Scenes/A.unity", false),
            ("Assets/_Client/Scenes/B.unity", false));

        Assert.That(list.EnabledPaths(), Is.Empty);
    }

    [Test]
    public void NewlyAddedScenesAreEnabled()
    {
        var list = new BuildScript.SceneList();
        list.Add("Assets/_Client/Scenes/A.unity");

        Assert.That(list.IsEnabled(0), Is.True);
        Assert.That(list.EnabledPaths().ToArray(), Has.Length.EqualTo(1));
    }

    [Test]
    public void StoreRoundTripPreservesDisabledScenes()
    {
        BuildScript.SceneList original = CreateList(
            ("Assets/_Server/Scenes/A.unity", true),
            ("Assets/_Server/Scenes/B.unity", false));

        BuildScript.SceneList restored = BuildScript.SceneList.FromStore(original.ToStore());

        Assert.That(restored.IsEnabled(0), Is.True);
        Assert.That(restored.IsEnabled(1), Is.False);
        Assert.That(restored.EnabledPaths().ToArray(), Is.EqualTo(new[] { "Assets/_Server/Scenes/A.unity" }));
    }
}
