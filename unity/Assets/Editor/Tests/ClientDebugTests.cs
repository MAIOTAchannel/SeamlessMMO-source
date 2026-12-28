using System.Linq;
using NUnit.Framework;
using Seamless.Networking;
using UnityEditor;
using UnityEngine;

public sealed class ClientDebugTests
{
    [Test]
    public void LogHistoryEvictsOldestAndFiltersWithoutGrowing()
    {
        var buffer = new ClientDebugLogBuffer(2);
        buffer.Add("old", LogType.Error);
        buffer.Add("spawn A", LogType.Log);
        buffer.Add("spawn B", LogType.Warning);
        Assert.That(buffer.Count, Is.EqualTo(2));
        Assert.That(buffer.Snapshot("SPAWN", false).Length, Is.EqualTo(2));
        Assert.That(buffer.Snapshot("spawn", true).Single().Message, Is.EqualTo("spawn B"));
        Assert.That(buffer.Snapshot("old", false), Is.Empty);
        buffer.Clear();
        Assert.That(buffer.Count, Is.Zero);
    }

    [TestCase("Password: \"abc def\"")]
    [TestCase("authorization Bearer abc")]
    [TestCase("sessionId=private-identifier")]
    [TestCase("{\"access_token\": \"secret\"}")]
    [TestCase("john@example.test connected")]
    [TestCase("[BotClient] player123 session accepted: zone=1")]
    [TestCase("[ClientPartySystem] Party invite from player123 (expires in 10s)")]
    public void SensitiveMessagesAreSuppressedBeforeStorage(string message)
    {
        var buffer = new ClientDebugLogBuffer();
        buffer.Add(message, LogType.Log);
        Assert.That(buffer.Snapshot(null, false).Single().Message, Is.EqualTo("[認証・個人情報に関連するログ本文を非表示]"));
    }

    [Test]
    public void LogMessageLengthIsBounded()
    {
        Assert.That(ClientDebugLogBuffer.Sanitize(new string('x', 100000)).Length, Is.LessThan(2100));
    }

    [Test]
    public void BoundaryProjectionTracksRebaseAndRejectsNonfinite()
    {
        Assert.That(ClientDebugBoundaryView.TryProject(new Vector3(0, 2, 50), new ZoneCoordinateFrame(50, 0, 50), out var p), Is.True);
        Assert.That(p, Is.EqualTo(new Vector3(-50, 2, 0)));
        Assert.That(ClientDebugBoundaryView.TryProject(Vector3.zero, new ZoneCoordinateFrame(-50, 0, -50), out p), Is.True);
        Assert.That(p, Is.EqualTo(new Vector3(50, 0, 50)));
        Assert.That(ClientDebugBoundaryView.TryProject(Vector3.zero, new ZoneCoordinateFrame(double.NaN, 0, 0), out _), Is.False);
    }

    [Test]
    public void BakedDebugBoundariesUseAuthoredCornersAndAllFourServerScenes()
    {
        var catalog = AssetDatabase.LoadAssetAtPath<ClientDebugBoundaryCatalog>(ClientDebugBoundaryCatalog.AssetPath);
        Assert.That(catalog, Is.Not.Null);
        var debug = catalog.Boundaries.Where(x => x.ServerScene.Contains("/DebugScene_")).ToArray();
        Assert.That(debug.Length, Is.EqualTo(8));
        Assert.That(debug.Select(x => x.ServerScene).Distinct().Count(), Is.EqualTo(4));
        Assert.That(debug.All(x => x.Corners.Length == 8 && x.ExitDirection.sqrMagnitude > 0), Is.True);
        var pp = debug.Where(x => x.ServerScene.EndsWith("DebugScene_PP.unity")).ToArray();
        Assert.That(pp.Any(x => x.Corners.Any(p => Mathf.Abs(p.x) < 0.01f)), Is.True, "The exit face must remain on authored x=0, not shifted by +50 origin.");
        var town = catalog.Boundaries.Where(x => x.InfiniteHeight).ToArray();
        Assert.That(town.Length, Is.EqualTo(10), "StarterTown coordinate router has five bidirectional seams.");
        Assert.That(town.All(x => x.Corners.All(p => p.x == -255 || p.x == -10 || p.z == -100)), Is.True);
        Assert.That(ShaderUtil.ShaderHasError(Resources.Load<Shader>("Debug/ClientDebugLine")), Is.False);
    }

    [Test]
    public void BakedCornersMatchActualDebugServerScene()
    {
        const string path = "Assets/_Server/Scenes/DebugScene_PP.unity";
        var catalog = AssetDatabase.LoadAssetAtPath<ClientDebugBoundaryCatalog>(ClientDebugBoundaryCatalog.AssetPath);
        var scene = UnityEditor.SceneManagement.EditorSceneManager.OpenPreviewScene(path);
        try
        {
            foreach (var trigger in scene.GetRootGameObjects().SelectMany(x => x.GetComponentsInChildren<ZoneBoundaryTrigger>()))
            {
                var target = new SerializedObject(trigger).FindProperty("targetZoneName").stringValue;
                var entry = catalog.Boundaries.Single(x => x.ServerScene == path && x.TargetZone == target);
                var box = trigger.GetComponent<BoxCollider>();
                Assert.That(entry.Center, Is.EqualTo(box.transform.TransformPoint(box.center)));
                Assert.That(entry.Corners[0], Is.EqualTo(box.transform.TransformPoint(box.center - box.size * 0.5f)));
                Assert.That(entry.Corners[7], Is.EqualTo(box.transform.TransformPoint(box.center + box.size * 0.5f)));
            }
        }
        finally { UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(scene); }
    }
}
