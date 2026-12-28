using System.Reflection;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

public sealed class ServerZoneCoordinateOriginTests
{
    [Test]
    public void GatewayConnectorCoordinateOriginLookup_UsesOnlyItsOwnScene()
    {
        Scene foreignScene = EditorSceneManager.NewPreviewScene();
        Scene connectorScene = EditorSceneManager.NewPreviewScene();
        GameObject foreignHost = new("ServerZoneCoordinateOriginTests_ForeignOrigin");
        GameObject localHost = new("ServerZoneCoordinateOriginTests_LocalOrigin");
        GameObject connectorHost = new("ServerZoneCoordinateOriginTests_Connector");
        try
        {
            Assert.That(foreignScene.IsValid() && foreignScene.isLoaded, Is.True);
            Assert.That(connectorScene.IsValid() && connectorScene.isLoaded, Is.True);
            foreignHost.SetActive(false);
            localHost.SetActive(false);
            connectorHost.SetActive(false);
            SceneManager.MoveGameObjectToScene(foreignHost, foreignScene);
            SceneManager.MoveGameObjectToScene(localHost, connectorScene);
            SceneManager.MoveGameObjectToScene(connectorHost, connectorScene);
            ServerZoneCoordinateOrigin foreign = foreignHost.AddComponent<ServerZoneCoordinateOrigin>();
            ServerZoneCoordinateOrigin local = localHost.AddComponent<ServerZoneCoordinateOrigin>();
            foreign.ConfigureForEditor(100d, 0d, 0d);
            local.ConfigureForEditor(200d, 0d, 0d);
            GatewayConnector connector = connectorHost.AddComponent<GatewayConnector>();

            var resolved = (ServerZoneCoordinateOrigin)typeof(GatewayConnector)
                .GetMethod("FindCoordinateOriginForThisScene", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(connector, null);

            Assert.That(resolved, Is.SameAs(local));
            Assert.That(resolved, Is.Not.SameAs(foreign));
        }
        finally
        {
            Object.DestroyImmediate(connectorHost);
            Object.DestroyImmediate(localHost);
            Object.DestroyImmediate(foreignHost);
            if (connectorScene.IsValid() && connectorScene.isLoaded)
                EditorSceneManager.ClosePreviewScene(connectorScene);
            if (foreignScene.IsValid() && foreignScene.isLoaded)
                EditorSceneManager.ClosePreviewScene(foreignScene);
        }
    }

    [Test]
    public void Awake_WhenRootTranslationWouldOverflow_LeavesTheFrameUnreadyAndSceneUnchanged()
    {
        Scene scene = EditorSceneManager.NewPreviewScene();
        GameObject host = new("ServerZoneCoordinateOriginTests_OverflowHost");
        GameObject victim = new("ServerZoneCoordinateOriginTests_OverflowVictim");
        bool previousIgnore = LogAssert.ignoreFailingMessages;
        try
        {
            Assert.That(scene.IsValid() && scene.isLoaded, Is.True, "preview scene must support scene-root enumeration");
            host.SetActive(false);
            SceneManager.MoveGameObjectToScene(host, scene);
            SceneManager.MoveGameObjectToScene(victim, scene);
            victim.transform.position = new Vector3(-float.MaxValue, 0f, 0f);
            ServerZoneCoordinateOrigin origin = host.AddComponent<ServerZoneCoordinateOrigin>();
            origin.ConfigureForEditor(float.MaxValue, 0d, 0d);
            LogAssert.ignoreFailingMessages = true;

            typeof(ServerZoneCoordinateOrigin).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(origin, null);

            Assert.That(origin.IsReady, Is.False);
            Assert.That(host.transform.position, Is.EqualTo(Vector3.zero), "all scene roots must remain unchanged when one translation would overflow");
            Assert.That(victim.transform.position.x, Is.EqualTo(-float.MaxValue));
            Assert.That(float.IsInfinity(victim.transform.position.x), Is.False);
        }
        finally
        {
            LogAssert.ignoreFailingMessages = previousIgnore;
            Object.DestroyImmediate(victim);
            Object.DestroyImmediate(host);
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.ClosePreviewScene(scene);
        }
    }

    [TestCase(null, 12d)]
    [TestCase("", 12d)]
    [TestCase(" -123.5 ", -123.5d)]
    public void LaunchOrigin_UsesFallbackOnlyWhenNotSpecified(string text, double expected)
    {
        Assert.That(Parse(text), Is.EqualTo(expected));
    }

    [TestCase("invalid")]
    [TestCase("NaN")]
    [TestCase("Infinity")]
    [TestCase("1e999")]
    public void InvalidExplicitOrigin_CannotBecomeAValidFallbackFrame(string text)
    {
        Assert.That(double.IsNaN(Parse(text)), Is.True);
    }

    private static double Parse(string text)
        => (double)typeof(ServerZoneCoordinateOrigin)
            .GetMethod("ParseFinite", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new object[] { text, 12d });
}
