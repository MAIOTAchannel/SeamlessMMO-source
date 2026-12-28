using NUnit.Framework;

[TestFixture]
public sealed class SceneYamlCanonicalizerTests
{
    private const string Scene = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &{0}\nGameObject:\n  m_Name: Marker\n  m_Component:\n  - component: {{fileID: {1}}}\n--- !u!4 &{1}\nTransform:\n  m_GameObject: {{fileID: {0}}}\n  m_LocalPosition: {{x: 1, y: 2, z: {2}}}\n  m_Script: {{fileID: 11500000, guid: f4dc98b7ab140cb44a898485bc787854, type: 3}}\n";

    [Test]
    public void LocalFileIdRenumberingIsIgnored()
    {
        string left = string.Format(Scene, 213009327, 213009329, 3);
        string right = string.Format(Scene, 908811502, 1150633270, 3);
        Assert.That(SceneYamlCanonicalizer.ComputeCanonicalHash(left), Is.EqualTo(SceneYamlCanonicalizer.ComputeCanonicalHash(right)));
        Assert.That(SceneYamlCanonicalizer.ComputeCanonicalHash(left.Replace("\n", "\r\n")), Is.EqualTo(SceneYamlCanonicalizer.ComputeCanonicalHash(right)));
    }

    [Test]
    public void PropertyOrExternalReferenceChangesAreDetected()
    {
        string left = string.Format(Scene, 213009327, 213009329, 3);
        string moved = string.Format(Scene, 213009327, 213009329, 4);
        string otherScript = left.Replace("f4dc98b7ab140cb44a898485bc787854", "00000000000000000000000000000000");
        Assert.That(SceneYamlCanonicalizer.ComputeCanonicalHash(moved), Is.Not.EqualTo(SceneYamlCanonicalizer.ComputeCanonicalHash(left)));
        Assert.That(SceneYamlCanonicalizer.ComputeCanonicalHash(otherScript), Is.Not.EqualTo(SceneYamlCanonicalizer.ComputeCanonicalHash(left)));
    }
}
