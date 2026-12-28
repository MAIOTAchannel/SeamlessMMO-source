using System.IO;
using NUnit.Framework;

/// <summary>
/// Configurator を実行しない checkout の scene YAML に、個人 quest 表示用の component が
/// 追跡されていることを固定する。生成後の scene だけを検査すると欠落を見逃す。
/// </summary>
[TestFixture]
public sealed class AdventureTrailWorldSerializationTests
{
    [Test]
    public void TrackedClientScene_PersistsTheRequesterQuestSignPresenter()
    {
        string yaml = File.ReadAllText(AdventureTrailWorldConfigurator.ClientScenePath);

        StringAssert.Contains("m_Name: AdventureTrail_Sign_DisplayOnly", yaml);
        StringAssert.Contains("guid: f4dc98b7ab140cb44a898485bc787854", yaml);
        StringAssert.Contains("requesterNodeId: trail_village_requester", yaml);
    }
}
