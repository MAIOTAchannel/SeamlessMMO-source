using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// TagManager.asset のレイヤー定義（docs/system-gap-analysis.md 4.2）。
/// YAML が壊れていると Unity が解析エラーを出し、レイヤー番号が環境ごとに変わりうるため、
/// 形式と Player レイヤーの番号を固定する。
/// </summary>
[TestFixture]
public class ProjectLayerSettingsTests
{
    private const string TagManagerPath = "ProjectSettings/TagManager.asset";

    [Test]
    public void TagManagerAsset_HasNoMalformedListEntries()
    {
        Assert.That(File.Exists(TagManagerPath), Is.True);

        string[] lines = File.ReadAllLines(TagManagerPath);
        string[] malformed = lines.Where(line => line.TrimEnd() == "-").ToArray();

        // Unity は空要素を "  - "（ダッシュ＋空白）で書き出す。ダッシュだけの行があると
        // "Parser Failure: Expect ':' between key and value within mapping" になる。
        Assert.That(malformed, Is.Empty, "TagManager.asset に空要素として不正な '-' 行がある。");
    }

    [Test]
    public void PlayerLayer_KeepsItsAssignedNumber()
    {
        // 既存アセット・シーンの LayerMask 値と一致させるため、番号は固定する。
        Assert.That(LayerMask.NameToLayer("Player"), Is.EqualTo(6));
        Assert.That(LayerMask.LayerToName(6), Is.EqualTo("Player"));
    }

    [Test]
    public void BuiltInLayers_KeepTheirNumbers()
    {
        Assert.That(LayerMask.LayerToName(0), Is.EqualTo("Default"));
        Assert.That(LayerMask.LayerToName(1), Is.EqualTo("TransparentFX"));
        Assert.That(LayerMask.LayerToName(2), Is.EqualTo("Ignore Raycast"));
        Assert.That(LayerMask.LayerToName(4), Is.EqualTo("Water"));
        Assert.That(LayerMask.LayerToName(5), Is.EqualTo("UI"));
    }

    [Test]
    public void PlayerLayerMask_MatchesTheLayerNumber()
    {
        int mask = LayerMask.GetMask("Player");
        Assert.That(mask, Is.EqualTo(1 << 6));
    }
}
