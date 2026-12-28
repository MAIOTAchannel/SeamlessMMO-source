#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using static MovementQueryLog;
using Obj = UnityEngine.Object;

public class MovementRecordingTests
{
    private static readonly string[] Fields = {
        "moveSpeed",           "sprintSpeed",         "acceleration",       "deceleration", "gravity",
        "jumpSpeed",           "groundStickVelocity", "jumpBufferTime",     "coyoteTime",   "skinWidth",
        "groundProbeDistance", "maxSlopeAngle",       "maxSlideIterations", "collisionMask"
    };
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static object Read(Component c, string key) => c.GetType().GetField(key, Private).GetValue(c);
    private static JObject State(Component c, bool jump)
    {
        var h = (Vector2)Read(c, "horizontalVelocity");
        return new JObject { ["position"] = V(c.transform.position),
                             ["velocity"] = V((Vector3)Read(c, "velocity")),
                             ["horizontal"] = V(new Vector3(h.x, 0, h.y)),
                             ["normal"] = V((Vector3)Read(c, "groundNormal")),
                             ["grounded"] = (bool)Read(c, "isGrounded"),
                             ["buffer"] = (float)Read(c, "jumpBufferRemaining"),
                             ["coyote"] = (float)Read(c, "coyoteTimeRemaining"),
                             ["jump"] = jump };
    }
    [Test]
    public void Record()
    {
        string output = Environment.GetEnvironmentVariable("ZONE_MOVEMENT_OUTPUT");
        if (string.IsNullOrEmpty(output))
            Assert.Ignore("Set ZONE_MOVEMENT_OUTPUT to enable capture");
        string pack = Environment.GetEnvironmentVariable("ZONE_MOVEMENT_PACK");
        Directory.CreateDirectory(output);
        foreach (string scene in new[] { "flat", "slope59", "slope61", "corner", "wall", "narrow", "ceiling", "overlap",
                                         "step", "StarterTownCore", "StarterTownWest", "StarterTownEast",
                                         "StarterTownSouth" })
            foreach (string prefab in new[] { "Player", "Enemy" })
                foreach (string timing in new[] { "fixed", "variable", "long" })
                    Capture(scene, prefab, timing, output, pack);
    }
    private static void Capture(string scene, string prefab, string timing, string output, string pack)
    {
        var log = new MovementQueryLog();
        var shapes = new JArray();
        var packIds = new JObject();
        var dynamicIds = new JObject();
        var used = new HashSet<ulong>();
        var root = new GameObject("Movement recording");
        var start = new Vector3(0, 1.04f, 0);
        string digest = null, sceneGuid = null;
        ulong Dynamic(string key)
        {
            ulong id = MovementShapeIds.Runtime(key);
            if (!used.Add(id))
                throw new InvalidDataException("Duplicate runtime shape ID " + key);
            dynamicIds.Add(key, new JValue(id));
            return id;
        }
        void Box(string name, Vector3 center, Vector3 size, float angle = 0)
        {
            var go = new GameObject(name);
            go.transform.SetParent(root.transform, false);
            go.transform.position = center;
            go.transform.rotation = Quaternion.Euler(angle, 0, 0);
            var c = go.AddComponent<BoxCollider>();
            c.size = size;
            ulong id = Dynamic("fixture/" + scene + "/" + name);
            log.Ids.Add(c, id);
            shapes.Add(new JObject { ["id"] = id, ["center"] = V(center), ["half"] = V(size * .5f),
                                     ["rotation"] = Q(go.transform.rotation) });
        }
        try
        {
            if (scene.StartsWith("StarterTown", StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(pack))
                    throw new InvalidDataException("Set ZONE_MOVEMENT_PACK for real scenes");
                using (var sha = SHA256.Create()) digest =
                    BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(Path.Combine(pack, "manifest.json"))))
                        .Replace("-", "")
                        .ToLowerInvariant();
                var world = JObject.Parse(File.ReadAllText(Path.Combine(pack, "world.json")));
                var nodes = (JArray)world["nodes"];
                var ids = MovementShapeIds.Pack(nodes.SelectMany(n => n["shapes"]).Select(s => (string)s["id"]));
                packIds = JObject.FromObject(ids);
                string path = "Assets/_Server/Scenes/StarterTownZones/" + scene + ".unity";
                sceneGuid = AssetDatabase.AssetPathToGUID(path);
                var manifest = JObject.Parse(File.ReadAllText(Path.Combine(pack, "manifest.json")));
                var sceneInfo = manifest["scenes"].Single(t => (string)t["guid"] == sceneGuid);
                var xyz = (JArray)sceneInfo["origin"];
                var origin = new Vector3((float)xyz[0], (float)xyz[1], (float)xyz[2]);
                var mapped = nodes.Where(n => (string)n["scope"] == sceneGuid).ToLookup(n => (string)n["id"]);
                var preview = EditorSceneManager.OpenPreviewScene(path);
                try
                {
                    var marker = preview.GetRootGameObjects()
                                     .SelectMany(r => r.GetComponentsInChildren<Component>(true))
                                     .SingleOrDefault(c => c && c.GetType().Name == "PlayerSpawnPoint");
                    start = (marker ? marker.transform.position : start) - origin;
                    var bake = Type.GetType("Seamless.EditorTools.SpawnPointBuildProcessor, Seamless.Editor", true);
                    bake.GetMethod("OnProcessScene")
                        .Invoke(Activator.CreateInstance(bake), new object[] { preview, null });
                    void Copy(Transform src, Transform parent, string hierarchy)
                    {
                        var dst = new GameObject(src.name);
                        dst.transform.SetParent(parent, false);
                        dst.transform.localPosition =
                            parent == root.transform ? src.localPosition - origin : src.localPosition;
                        dst.transform.localRotation = src.localRotation;
                        dst.transform.localScale = src.localScale;
                        dst.layer = src.gameObject.layer;

                        string key = sceneGuid + "/" +
                                     GlobalObjectId.GetGlobalObjectIdSlow(src.gameObject).targetObjectId + "/" +
                                     hierarchy;
                        var node = mapped[key].SingleOrDefault();
                        var components = src.GetComponents<Component>();
                        for (int i = 0; i < components.Length; i++)
                        {
                            if (!(components[i] is Collider source))
                                continue;
                            if (node == null || !ids.TryGetValue(key + "#" + i, out ulong id))
                                throw new InvalidDataException("Scene and pack collider differ: " + key + "#" + i);
                            var clone = (Collider)dst.AddComponent(source.GetType());
                            EditorUtility.CopySerialized(source, clone);
                            log.Ids.Add(clone, id);
                        }
                        dst.SetActive(src.gameObject.activeSelf);
                        for (int i = 0; i < src.childCount; i++)
                            Copy(src.GetChild(i), dst.transform, hierarchy + "/" + i);
                    }
                    foreach (var go in preview.GetRootGameObjects())
                        Copy(go.transform, root.transform, go.transform.GetSiblingIndex().ToString());
                }
                finally
                {
                    EditorSceneManager.ClosePreviewScene(preview);
                }
            }
            else
            {
                Box("floor", new Vector3(0, -.5f, 0), new Vector3(100, 1, 100));
                if (scene.StartsWith("slope"))
                    Box("ramp", new Vector3(0, 2, 3), new Vector3(10, .2f, 6), scene == "slope59" ? -59 : -61);
                if (scene == "wall" || scene == "corner")
                    Box("wall", new Vector3(0, 2, 3), new Vector3(8, 4, .3f));
                if (scene == "corner" || scene == "narrow")
                    Box("right", new Vector3(.8f, 2, 2), new Vector3(.3f, 4, 10));
                if (scene == "narrow")
                    Box("left", new Vector3(-.8f, 2, 2), new Vector3(.3f, 4, 10));
                if (scene == "ceiling")
                    Box("ceiling", new Vector3(0, 2.6f, 0), new Vector3(8, .4f, 8));
                if (scene == "step")
                    Box("step", new Vector3(0, .15f, 2), new Vector3(8, .3f, 2));
                if (scene == "overlap")
                    start.y = -.1f;
            }
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(
                prefab == "Player" ? "e38389dfcd48b4e4aa93c449f7adb67e" : "a2ec0c895b374c1c90a791eb4d143fc9"));
            var model = asset.GetComponent<PlayerMovement>();
            var actor = new GameObject(prefab);
            actor.transform.SetParent(root.transform, false);
            actor.transform.localScale = asset.transform.localScale;
            actor.transform.position = start;
            var capsule = actor.AddComponent<CapsuleCollider>();
            EditorUtility.CopySerialized(asset.GetComponent<CapsuleCollider>(), capsule);
            var m = actor.AddComponent<PlayerMovement>();
            m.enabled = false;
            var mirror = actor.AddComponent<MovementRecordingMirror>();
            mirror.enabled = false;
            mirror.Log = log;
            var sourceCapsule = asset.GetComponent<CapsuleCollider>();
            string prefabGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(asset));
            int componentIndex = Array.IndexOf(asset.GetComponents<Component>(), sourceCapsule);
            string prefabShape =
                prefabGuid + "/" + GlobalObjectId.GetGlobalObjectIdSlow(asset).targetObjectId + "/0#" + componentIndex;
            log.Self = Dynamic("entity/1/" + prefabShape);
            log.Ids.Add(capsule, log.Self);
            var cfg = new JObject { ["ignore"] = log.Self,
                                    ["radius"] = capsule.radius,
                                    ["height"] = capsule.height,
                                    ["axis"] = capsule.direction,
                                    ["center"] = V(capsule.center),
                                    ["rotation"] = Q(actor.transform.rotation),
                                    ["scale"] = V(actor.transform.lossyScale) };
            foreach (string field in Fields)
            {
                object value = Read(model, field);
                foreach (var target in new Component[] { m, mirror })
                    target.GetType().GetField(field, Private).SetValue(target, value);
                if (value is LayerMask mask)
                    cfg["mask"] = unchecked((uint)mask.value);
                else
                    cfg[field] = JToken.FromObject(value);
            }
            Physics.SyncTransforms();
            var frames = new JArray();
            var initial = State(m, false);
            var simulate = typeof(PlayerMovement).GetMethod("SimulatePendingInput", Private);
            var random = new System.Random(7301);
            double elapsed = 0;
            for (int i = 0; i < 120; i++)
            {
                float dt = timing == "variable"               ? (i % 2 == 0 ? .019f : .048f)
                           : timing == "long" && i % 30 == 20 ? .3f
                                                              : 1f / 30f;
                elapsed += dt;
                log.Frame = i;
                log.Tick = (int)Math.Floor(elapsed / .02);
                float x = i < 35 ? 0 : (float)random.NextDouble() - .5f, z = i < 90 ? 1 : 0;
                if (i >= 90)
                    x = 0;
                bool jump = i == 4 || i == 43, sprint = i >= 25 && i < 70;
                Vector3 before = actor.transform.position;
                mirror.SetInput(x, z, jump, sprint);
                mirror.JumpConsumed = false;
                mirror.SimulatePendingInput(dt);
                var reconstructed = State(mirror, mirror.JumpConsumed);
                actor.transform.position = before;
                m.SetInput(x, z, jump, sprint);
                // A positive pending timer can only be cleared by ShouldStartJump in this step.
                float pending = jump ? (float)Read(m, "jumpBufferTime")
                                     : Mathf.Max((float)Read(m, "jumpBufferRemaining") - dt, 0f);
                Assert.IsTrue(!jump || pending > 0f, "Zero-duration requests require direct consumption instrumentation");
                simulate.Invoke(m, new object[] { dt });
                var state = State(m, pending > 0f && (float)Read(m, "jumpBufferRemaining") == 0f);
                Assert.IsTrue(JToken.DeepEquals(state, reconstructed), "Query reconstruction diverged at frame " + i);
                frames.Add(new JObject { ["frame"] = i, ["tick"] = log.Tick, ["dt"] = dt,
                                         ["input"] =
                                             new JObject { ["x"] = x, ["z"] = z, ["jump"] = jump, ["sprint"] = sprint },
                                         ["state"] = state });
            }
            var integration = Physics.GetCurrentIntegrationInfo();
            // These version properties are internal in Unity 6000.3.21f1.
            int Version(string property) => Convert.ToInt32(typeof(IntegrationInfo)
                .GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .GetValue(integration));
            // Read the configured legacy switch without introducing a new sync point.
#pragma warning disable CS0618
            bool autoSync = Physics.autoSyncTransforms;
#pragma warning restore CS0618
            var record = new JObject { ["scene"] = scene,
                                       ["sceneGuid"] = sceneGuid,
                                       ["capsuleBoundsHeight"] = capsule.bounds.size.y,
                                       ["physicsSettings"] = new JObject {
                                           ["queriesHitBackfaces"] = Physics.queriesHitBackfaces,
                                           ["autoSyncTransforms"] = autoSync,
                                           ["defaultContactOffset"] = Physics.defaultContactOffset,
                                           ["capsuleContactOffset"] = capsule.contactOffset },
                                       ["packDigest"] = digest,
                                       ["packShapeIds"] = packIds,
                                       ["runtimeShapeIds"] = dynamicIds,
                                       ["prefab"] = "Entity/" + prefab,
                                       ["entity"] = 1,
                                       ["seed"] = 7301,
                                       ["physicsIntegration"] = new JObject { ["name"]=integration.name, ["id"]=integration.id,
                    ["integrationVersion"]=new JArray(Version("majorVersion"),Version("minorVersion"),Version("patchVersion")),
                    ["sdkVersion"]=new JArray(Version("sDKMajorVersion"),Version("sDKMinorVersion"),Version("sDKPatchVersion")) },
                                       ["config"] = cfg,
                                       ["initial"] = initial,
                                       ["shapes"] = shapes,
                                       ["frames"] = frames,
                                       ["queries"] = log.Queries };
            string file = Path.Combine(output, scene + "-" + prefab + "-" + timing + ".json");
            File.WriteAllText(file, record.ToString(Newtonsoft.Json.Formatting.None));
        }
        finally
        {
            Obj.DestroyImmediate(root);
            Physics.SyncTransforms();
        }
    }
}
#endif





