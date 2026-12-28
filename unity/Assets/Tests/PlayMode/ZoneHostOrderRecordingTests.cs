#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

public sealed class ZoneHostOrderRecordingTests
{
    // Test-only phase observers. No profiler, script recompilation or modification to the scene assets.
    private struct BeforeObservedPhase { }
    private struct AfterObservedPhase { }

    private static bool Interesting(string name) =>
        name == "ScriptRunBehaviourFixedUpdate" || name == "ScriptRunBehaviourUpdate" ||
        name == "ScriptRunBehaviourLateUpdate" || name == "PhysicsFixedUpdate";

    private static PlayerLoopSystem Wrap(PlayerLoopSystem node, Action<string,string> mark)
    {
        if (node.subSystemList == null) return node;
        var children = new List<PlayerLoopSystem>();
        foreach (var child in node.subSystemList)
        {
            var name = child.type?.Name ?? "";
            if (Interesting(name))
                children.Add(new PlayerLoopSystem { type = typeof(BeforeObservedPhase), updateDelegate = () => mark(name, "begin") });
            children.Add(Wrap(child, mark));
            if (Interesting(name))
                children.Add(new PlayerLoopSystem { type = typeof(AfterObservedPhase), updateDelegate = () => mark(name, "end") });
        }
        node.subSystemList = children.ToArray();
        return node;
    }

    [UnityTest]
    public IEnumerator RecordMainThreadCallbacks()
    {
        var path = Environment.GetEnvironmentVariable("ZONE_HOST_ORDER_OUTPUT");
        if (string.IsNullOrWhiteSpace(path)) Assert.Ignore("Set ZONE_HOST_ORDER_OUTPUT to an unused JSONL path.");
        var scenePath = Environment.GetEnvironmentVariable("ZONE_HOST_ORDER_SCENE") ??
            "Assets/_Server/Scenes/StarterTownZones/StarterTownCore.unity";
        var rows = new List<string>();
        var unexpected = new List<string>();
        var originalLogPolicy = LogAssert.ignoreFailingMessages;
        void RecordError(string message, string stack, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            bool known = message == "Can't remove AudioSource because AudioLowPassFilter, AudioReverbFilter depends on it" ||
                (type == LogType.Exception && message.Contains("UnityEngine.MeshRenderer") &&
                 message.Contains("destroyed") && stack.Contains("ToonBlobShadow.LateUpdate"));
            rows.Add(JsonConvert.SerializeObject(new { kind = "sceneError", scenePath, message, stack, known }));
            if (!known) unexpected.Add(message);
        }
        Application.logMessageReceived += RecordError;
        LogAssert.ignoreFailingMessages = true;
        try
        {
        var loading = EditorSceneManager.LoadSceneAsyncInPlayMode(scenePath, new LoadSceneParameters(LoadSceneMode.Additive));
        yield return loading;
        var scene = SceneManager.GetSceneByPath(scenePath);
        Assert.That(scene.IsValid() && scene.isLoaded);
        var original = PlayerLoop.GetCurrentPlayerLoop();
        var phases = new HashSet<string>();
        bool gateway = false;
        try
        {
            foreach (var component in scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<MonoBehaviour>(true)))
            {
                if (component == null || !component.isActiveAndEnabled) continue;
                var script = MonoScript.FromMonoBehaviour(component);
                if (!script) continue;
                var type = component.GetType();
                var asset = AssetDatabase.GetAssetPath(script);
                if (!asset.StartsWith("Assets/_Server/", StringComparison.Ordinal)) continue;
                var attr = type.GetCustomAttribute<DefaultExecutionOrder>(true);
                foreach (var method in new[] { "FixedUpdate", "Update", "LateUpdate" })
                {
                    Type declaring = type;
                    while (declaring != null && declaring.GetMethod(method, BindingFlags.Instance |
                           BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                           null, Type.EmptyTypes, null) == null) declaring = declaring.BaseType;
                    if (declaring == null) continue;
                    gateway |= type.Name == "GatewayConnector";
                    rows.Add(JsonConvert.SerializeObject(new { kind = "declaredCallback", scenePath,
                        component = type.FullName, callback = method, asset, importerOrder = MonoImporter.GetExecutionOrder(script),
                        defaultOrder = attr?.order, declaringType = declaring.FullName }));
                }
            }
            PlayerLoop.SetPlayerLoop(Wrap(original, (phase, edge) => {
                phases.Add(phase);
                rows.Add(JsonConvert.SerializeObject(new { kind = "observedPhase", scenePath, phase, edge,
                    frame = Time.frameCount, fixedTime = Time.fixedTimeAsDouble, realtime = Time.realtimeSinceStartupAsDouble }));
            }));
            for (int i = 0; i < 24; ++i) yield return null;
        }
        finally { PlayerLoop.SetPlayerLoop(original); }
        yield return SceneManager.UnloadSceneAsync(scene);
        using (var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write)))
            foreach (var row in rows) output.WriteLine(row);
        Assert.That(unexpected, Is.Empty, "Unexpected scene errors; see sceneError records.");
        Assert.That(gateway, "The scene had no active GatewayConnector callback.");
        CollectionAssert.AreEquivalent(new[] { "ScriptRunBehaviourFixedUpdate", "ScriptRunBehaviourUpdate",
                                              "ScriptRunBehaviourLateUpdate", "PhysicsFixedUpdate" }, phases);
        }
        finally
        {
            Application.logMessageReceived -= RecordError;
            LogAssert.ignoreFailingMessages = originalLogPolicy;
        }
    }
    [UnityTest]
    public IEnumerator ScrapeZoneServerMetrics()
    {
        var path = Environment.GetEnvironmentVariable("ZONE_HOST_METRICS_OUTPUT");
        if (string.IsNullOrWhiteSpace(path)) Assert.Ignore("Set ZONE_HOST_METRICS_OUTPUT to an unused path.");
        var portProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((System.Net.IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        const string portKey = "ZONESERVER_METRICS_PORT", disabledKey = "ZONESERVER_METRICS_DISABLED";
        var previousPort = Environment.GetEnvironmentVariable(portKey);
        var previousDisabled = Environment.GetEnvironmentVariable(disabledKey);
        const string core = "Assets/_Server/Scenes/StarterTownZones/StarterTownCore.unity";
        try
        {
            Environment.SetEnvironmentVariable(portKey, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Environment.SetEnvironmentVariable(disabledKey, "false");
            yield return EditorSceneManager.LoadSceneAsyncInPlayMode(core, new LoadSceneParameters(LoadSceneMode.Additive));
            var request = System.Net.WebRequest.CreateHttp("http://127.0.0.1:" + port + "/metrics");
            request.Timeout = 10000;
            var fetch = request.GetResponseAsync();
            var deadline = Time.realtimeSinceStartupAsDouble + 15;
            while (!fetch.IsCompleted && Time.realtimeSinceStartupAsDouble < deadline) yield return null;
            Assert.That(fetch.IsCompleted, "ZoneServer metrics request timed out.");
            using (var response = (System.Net.HttpWebResponse)fetch.GetAwaiter().GetResult())
            using (var body = response.GetResponseStream())
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
                body.CopyTo(output);
            }
            yield return SceneManager.UnloadSceneAsync(SceneManager.GetSceneByPath(core));
        }
        finally
        {
            Environment.SetEnvironmentVariable(portKey, previousPort);
            Environment.SetEnvironmentVariable(disabledKey, previousDisabled);
        }
    }

}
#endif
