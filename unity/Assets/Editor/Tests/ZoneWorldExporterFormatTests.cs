using NUnit.Framework;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
public class ZoneWorldExporterFormatTests
{
    [Test]
    public void ConnectorExportsConfiguredRespawnDelayAndMaximumHealth()
    {
        var scene = EditorSceneManager.NewPreviewScene();
        try
        {
            var obj = new GameObject("Respawn settings");
            SceneManager.MoveGameObjectToScene(obj, scene);
            var server = obj.AddComponent<Server>();
            using (var serverFields = new SerializedObject(server))
            {
                serverFields.FindProperty("connectionKey").stringValue = "fixture-custom";
                serverFields.ApplyModifiedPropertiesWithoutUndo();
                Assert.AreEqual("fixture-custom", new ZoneWorldExporter().Fields(server)["connectionKey"]);
            }
            var connector = obj.AddComponent<GatewayConnector>();
            using var serialized = new SerializedObject(connector);
            serialized.FindProperty("playerRespawnDelaySec").floatValue = 1.25f;
            serialized.FindProperty("playerMaxHealth").intValue = 237;
            serialized.FindProperty("zoneOutboxStorageRoot").stringValue = "fixture-path";
            serialized.FindProperty("zoneOutboxLeaseAddress").stringValue = " ";
            serialized.ApplyModifiedPropertiesWithoutUndo();
            var fields = new ZoneWorldExporter().Fields(connector);
            Assert.AreEqual(1.25d, fields["playerRespawnDelaySec"]);
            Assert.AreEqual(237L, fields["playerMaxHealth"]);
            Assert.AreEqual(true, fields["zoneOutboxStorageRootConfigured"]);
            Assert.AreEqual(false, fields["zoneOutboxLeaseAddressConfigured"]);
            Assert.False(fields.ContainsKey("serverSecret"));
            Assert.False(fields.ContainsKey("zoneOutboxStorageRoot"));
            Assert.False(fields.ContainsKey("zoneOutboxLeaseAddress"));
            CollectionAssert.AreEquivalent(new[] {
                "zoneIntId", "adventureWorldLayout", "playerMaxHealth",
                "playerRespawnDelaySec", "playerRespawnPosition", "maximumPlayerVisibilityDistance",
                "maximumVisibleOtherPlayers", "visibilityHysteresis", "maximumVisibleGhosts",
                "interestRefreshIntervalSec", "nearTierMaxDistance", "midTierMaxDistance",
                "nearTierDivisor", "midTierDivisor", "farTierDivisor",
                "drainWaveIntervalSec", "drainWaveMaxIntervalSec", "zoneOutboxMaximumActivePlacements",
                "zoneOutboxMaximumPendingEvents", "zoneOutboxMaximumPendingPayloadBytes", "zoneOutboxMaximumOldestAgeSeconds",
                "zoneOutboxMaximumJournalBytes", "zoneOutboxStorageRootConfigured", "zoneOutboxLeaseAddressConfigured",
            }, fields.Keys);
        }
        finally { EditorSceneManager.ClosePreviewScene(scene); }
    }

    [Test]
    public void AdminCatalogRetainsFirstMatchOrderAndProducesTheSameBytes()
    {
        var definitions = new[] { ("same", "b"), ("same", "a") };
        var scenes = new[] { ("B", "clientB", "serverB"), ("A", "clientA", "serverA") };
        var bytes = ZoneWorldExporterFormat.AdminCatalog(definitions, scenes);
        var json = ZoneWorldExporterFormat.Utf8.GetString(bytes);
        Assert.That(json.IndexOf("\"b\"", System.StringComparison.Ordinal), Is.LessThan(json.IndexOf("\"a\"", System.StringComparison.Ordinal)));
        Assert.That(json.IndexOf("clientB", System.StringComparison.Ordinal), Is.LessThan(json.IndexOf("clientA", System.StringComparison.Ordinal)));
        Assert.AreEqual(ZoneWorldExporterFormat.Digest(bytes),
                        ZoneWorldExporterFormat.Digest(ZoneWorldExporterFormat.AdminCatalog(definitions, scenes)));
    }

    [Test] public void StableIdIncludesInstancePath() =>
        Assert.AreEqual("abc/17/2/5", ZoneWorldExporterFormat.StableId("abc",17,"2/5"));
    [Test] public void GeometryHeaderIsLittleEndian() =>
        CollectionAssert.AreEqual(new byte[]{83,90,87,68,1,0,0,0,0,0,0,0},new ZoneWorldExporterFormat.Geometry().Bytes());
    [Test] public void DictionaryOrderDoesNotChangeDigest()
    {
        var a=new Dictionary<string,int>{{"b",1},{"a",2}};
        var b=new Dictionary<string,int>{{"a",2},{"b",1}};
        string Hash(object v)=>ZoneWorldExporterFormat.Digest(ZoneWorldExporterFormat.Utf8.GetBytes(ZoneWorldExporterFormat.Json(v)));
        Assert.AreEqual(Hash(a),Hash(b));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void PreviewBakeClearsEditorPointerAndPreservesRuntimeConfiguration(bool withMarker)
    {
        var scene=EditorSceneManager.NewPreviewScene();
        try
        {
            GameObject InPreview(string name)
            {
                var obj=new GameObject(name);
                SceneManager.MoveGameObjectToScene(obj,scene);
                return obj;
            }
            var system=InPreview("Systems").AddComponent<ServerMovementSystem>();
            var position=new Vector3(12f,3f,-8f);
            float threshold=0f;
            if(withMarker)
            {
                var marker=InPreview("Marker").AddComponent<PlayerSpawnPoint>();
                marker.transform.position=position;
                threshold=marker.FallThresholdY;
                system.AssignSpawnPointForEditor(marker);
            }
            ZoneWorldExporter.BakePreviewScene(scene);
            using var so=new SerializedObject(system);
            var pointer=so.FindProperty("_spawnPoint");
            Assert.IsNull(pointer.objectReferenceValue);
            Assert.AreEqual(0,pointer.objectReferenceInstanceIDValue);
            Assert.AreEqual(withMarker,so.FindProperty("_hasBakedSpawnPosition").boolValue);
            if(withMarker)
            {
                Assert.AreEqual(position,so.FindProperty("_bakedSpawnPosition").vector3Value);
                Assert.AreEqual(threshold,so.FindProperty("_fallThresholdY").floatValue);
            }
        }
        finally { EditorSceneManager.ClosePreviewScene(scene); }
    }}
