#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using NUnit.Framework;
using Seamless.Admin;
using UnityEngine;
using UnityEngine.TestTools;

public sealed class ZoneAdminWorldRecordingTests
{
    [UnityTest]
    public IEnumerator RecordWorldLoadEditAndColliderLifetime()
    {
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags statics = BindingFlags.NonPublic | BindingFlags.Static;
        string output = Environment.GetEnvironmentVariable("SEAMLESS_ZONE_ADMIN_WORLD_RECORD");
        if (string.IsNullOrWhiteSpace(output))
            Assert.Ignore("Set SEAMLESS_ZONE_ADMIN_WORLD_RECORD to an output JSON path.");
        Type Find(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name)).First(t => t != null);
        Type runtimeType = Find("AdminWorldRuntime"), connectorType = Find("GatewayConnector");
        var owner = new GameObject("ZoneAdminWorldReference");
        owner.SetActive(false);
        var connector = owner.AddComponent(connectorType);
        var runtime = owner.AddComponent(runtimeType);
        connectorType.GetField("_logicalZoneName", instance).SetValue(connector, "Zone_Default");
        runtimeType.GetField("_connector", instance).SetValue(runtime, connector);
        string startup = Path.GetTempFileName();
        var samples = new List<object>();
        var doc = new AdminWorldDocumentDto
        {
            WorldId = "test", Revision = 26, SourceRevision = 26,
            ZoneSpecifications = new[] { new AdminWorldZoneSpecificationDto {
                ZoneName = "Zone_Default", ClientScene = "Assets/_Client/Scenes/DebugScene.unity",
                ServerScene = "Assets/_Server/Scenes/DebugScene_PP.unity" } },
            Placements = new[] { new AdminWorldPlacementDto {
                ObjectId = "cube", ZoneName = "Zone_Default", Kind = AdminWorldPlacementKind.Object,
                PrefabId = "Admin/Builtin/Cube", Persistent = true, PositionX = 3, PositionY = 423,
                PositionZ = -321, ScaleX = 2 } }
        };
        void Load(AdminWorldDocumentDto source)
        {
            MethodInfo convert = runtimeType.GetMethod("ToWire", statics, null, new[]{typeof(AdminWorldDocumentDto)}, null);
            object[] args = { convert.Invoke(null,new object[]{ source }), null };
            Assert.IsTrue((bool)runtimeType.GetMethod("TryApplyDocument",instance).Invoke(runtime,args), args[1]?.ToString());
        }
        AdminWorldDocumentDto Save()
        {
            object wire = runtimeType.GetMethod("BuildDocument",instance).Invoke(runtime,new object[]{ false });
            return (AdminWorldDocumentDto)runtimeType.GetMethod("ToSharedDocument",instance).Invoke(runtime,new[]{wire,(object)false});
        }
        void Sample(string phase)
        {
            float[] Hits() => Physics.RaycastAll(new Vector3(0,423,-321),Vector3.right,12)
                .Select(h=>h.distance).OrderBy(d=>d).ToArray();
            var before = Hits();
            Physics.SyncTransforms();
            samples.Add(new { phase, beforeSync=before, afterSync=Hits() });
        }
        try
        {
            File.WriteAllText(startup, JsonUtility.ToJson(doc));
            runtimeType.GetField("_worldPath",instance).SetValue(runtime,startup);
            runtimeType.GetMethod("LoadStartupWorld",instance).Invoke(runtime,null);
            var loaded = Save();
            Assert.AreEqual(1,loaded.Placements.Length);
            Assert.AreEqual(26,loaded.Revision);
            Assert.AreEqual("test",loaded.WorldId);
            Assert.AreEqual(doc.ZoneSpecifications[0].ClientScene,loaded.ZoneSpecifications.Single().ClientScene);
            Sample("startup");
            loaded.Placements[0].PositionX=8;
            Load(loaded);
            var edited=Save();
            Assert.AreEqual(8f,edited.Placements.Single().PositionX);
            Sample("replace");
            yield return null;
            Sample("next-frame");
            doc.Placements=Array.Empty<AdminWorldPlacementDto>();
            Load(doc);
            Assert.IsEmpty(Save().Placements);
            Sample("delete");
            yield return null;
            Sample("next-frame-after-delete");
            Load(edited);
            Sample("restore");
            Assert.AreEqual(8f,Save().Placements.Single().PositionX);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
            File.WriteAllText(output,JsonConvert.SerializeObject(new { samples, saved=edited },Formatting.Indented));
        }
        finally
        {
            doc.Placements=Array.Empty<AdminWorldPlacementDto>();
            try { Load(doc); }
            finally { File.Delete(startup); UnityEngine.Object.Destroy(owner); }
        }
    }
}
#endif
