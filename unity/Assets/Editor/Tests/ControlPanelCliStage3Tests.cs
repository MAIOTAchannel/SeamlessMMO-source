#if UNITY_EDITOR
using NUnit.Framework;

public sealed class ControlPanelCliStage3Tests
{
    [Test]
    public void ExactServerScenePath_AcceptsTheStage3CorePath()
    {
        Assert.That(ControlPanelCli.IsExactServerScenePath(
            "Assets/_Server/Scenes/StarterTownZones/StarterTownCore.unity"), Is.True);
    }

    [TestCase("StarterTownCore")]
    [TestCase("Assets/_Server/Scenes/StarterTownZones/StarterTownCore")]
    [TestCase("Assets/_Server/Scenes/StarterTownZones/../StarterTown.unity")]
    [TestCase("Assets\\_Server\\Scenes\\StarterTownZones\\StarterTownCore.unity")]
    public void ExactServerScenePath_RejectsNamesAndAmbiguousPaths(string value)
    {
        Assert.That(ControlPanelCli.IsExactServerScenePath(value), Is.False);
    }
}
#endif
