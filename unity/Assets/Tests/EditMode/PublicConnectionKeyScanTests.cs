using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;

/// <summary>
/// Assets 配下のシーン・プレハブ（未コミットのものを含む）に、開発用以外の gatewayConnectionKey が
/// 入っていないことを確かめる。直接の値（<c>gatewayConnectionKey: 値</c>）と、プレハブインスタンスの
/// 上書き（<c>propertyPath: gatewayConnectionKey</c> と次行の <c>value: 値</c>）の両方を見る。
/// 失敗メッセージにはキーの値を出さず、Assets からの相対パスと行番号だけを出す。
/// </summary>
[TestFixture]
public sealed class PublicConnectionKeyScanTests
{
    private static readonly Regex KeyLine = new Regex(@"^\s*gatewayConnectionKey:\s*(.*?)\s*$");
    private static readonly Regex OverridePathLine = new Regex(@"^\s*(?:-\s*)?propertyPath:\s*gatewayConnectionKey\s*$");
    private static readonly Regex OverrideValueLine = new Regex(@"^\s*value:\s*(.*?)\s*$");

    [Test]
    public void TrackedScenesAndPrefabs_DoNotContainNonDevelopmentConnectionKey()
    {
        string assetsRoot = UnityEngine.Application.dataPath;
        var violations = new List<string>();
        foreach (string file in Directory.GetFiles(assetsRoot, "*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".unity", System.StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".prefab", System.StringComparison.OrdinalIgnoreCase))
                continue;
            string relative = file.Substring(assetsRoot.Length).TrimStart('/', '\\').Replace('\\', '/');
            violations.AddRange(FindViolations(File.ReadAllText(file), relative));
        }

        Assert.That(violations, Is.Empty,
            "開発用以外の gatewayConnectionKey がシーンまたはプレハブに書かれている（キーの値は表示しない）:\n"
            + string.Join("\n", violations));
    }

    [Test]
    public void Scanner_FlagsInjectedNonDevelopmentKey_WithoutEchoingIt()
    {
        const string injected = "FAKE-PUBLIC-KEY-FOR-SCANNER-TEST";
        string content = "MonoBehaviour:\n  gatewayConnectionKey: " + injected + "\n";

        List<string> found = FindViolations(content, "Synthetic.unity");

        Assert.That(found, Has.Count.EqualTo(1));
        Assert.That(found[0], Does.Contain("Synthetic.unity:2"));
        Assert.That(found[0], Does.Not.Contain(injected));
    }

    [Test]
    public void Scanner_AcceptsEmptyAndDevelopmentValues()
    {
        string content = "  gatewayConnectionKey: \n  gatewayConnectionKey: "
            + NetworkEndpointConfig.DevConnectionKey + "\n";

        Assert.That(FindViolations(content, "Synthetic.unity"), Is.Empty);
    }

    [Test]
    public void Scanner_FlagsPrefabOverrideWithNonDevelopmentKey_WithoutEchoingIt()
    {
        const string injected = "FAKE-PUBLIC-KEY-FOR-SCANNER-TEST";
        string content = "    - target: {fileID: 1, guid: 0, type: 3}\r\n"
            + "      propertyPath: gatewayConnectionKey\r\n"
            + "      value: \"" + injected + "\"\r\n"
            + "      objectReference: {fileID: 0}\r\n";

        List<string> found = FindViolations(content, "Dir/Synthetic.unity");

        Assert.That(found, Has.Count.EqualTo(1));
        Assert.That(found[0], Does.Contain("Dir/Synthetic.unity:3"));
        Assert.That(found[0], Does.Not.Contain(injected));
    }

    [Test]
    public void Scanner_AcceptsPrefabOverrideWithEmptyOrDevelopmentValue_AndIgnoresOtherProperties()
    {
        string content = "      propertyPath: gatewayConnectionKey\n      value: \n"
            + "      propertyPath: gatewayConnectionKey\n      value: " + NetworkEndpointConfig.DevConnectionKey + "\n"
            + "      propertyPath: gatewayHost\n      value: example.invalid\n";

        Assert.That(FindViolations(content, "Synthetic.prefab"), Is.Empty);
    }

    [Test]
    public void Scanner_FlagsQuotedNonDevelopmentKeyWithCrLf()
    {
        string content = "  gatewayConnectionKey: 'FAKE-PUBLIC-KEY-FOR-SCANNER-TEST'\r\n";

        Assert.That(FindViolations(content, "Synthetic.unity"), Has.Count.EqualTo(1));
    }

    /// <summary>
    /// 行単位で <c>gatewayConnectionKey:</c> と、プレハブ上書きの <c>propertyPath: gatewayConnectionKey</c> に続く
    /// <c>value:</c> を調べ、開発用・空以外の行を "表示名:行番号" で返す。
    /// </summary>
    internal static List<string> FindViolations(string content, string displayName)
    {
        var result = new List<string>();
        string[] lines = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int valueLine = i;
            Match m = KeyLine.Match(lines[i]);
            if (!m.Success)
            {
                if (!OverridePathLine.IsMatch(lines[i]) || i + 1 >= lines.Length)
                    continue;
                m = OverrideValueLine.Match(lines[i + 1]);
                if (!m.Success)
                    continue;
                valueLine = i + 1;
            }
            string value = m.Groups[1].Value.Trim().Trim('"', '\'');
            if (value.Length == 0 || value == NetworkEndpointConfig.DevConnectionKey)
                continue;
            result.Add(displayName + ":" + (valueLine + 1));
        }
        return result;
    }
}
