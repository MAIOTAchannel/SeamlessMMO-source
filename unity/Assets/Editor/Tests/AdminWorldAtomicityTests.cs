using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using Seamless.Admin;
using UnityEngine;

public sealed class AdminWorldAtomicityTests
{
    [TestCase(AdminWorldPlacementKind.Object, "Unknown/Prefab", "")]
    [TestCase(AdminWorldPlacementKind.Spawner, "Entity/Enemy01", "missing-definition")]
    public void UnavailableSavedAssetKeepsExistingObjectsAndRevision(AdminWorldPlacementKind kind, string prefab, string enemy)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var owner = new GameObject("AdminAtomicLoadTest");
        var oldObject = new GameObject("ExistingWorldObject");
        var runtime = owner.AddComponent<AdminWorldRuntime>();
        var objects = (IDictionary)typeof(AdminWorldRuntime).GetField("_objects", flags).GetValue(runtime);
        try
        {
            Type valueType = typeof(AdminWorldRuntime).GetNestedType("RuntimeObject", BindingFlags.NonPublic);
            object value = Activator.CreateInstance(valueType);
            valueType.GetField("EntityId").SetValue(value, -1);
            valueType.GetField("Object").SetValue(value, oldObject);
            objects.Add("existing", value);
            typeof(AdminWorldRuntime).GetField("_revision", flags).SetValue(runtime, 27L);
            var document = new AdminWorldDocumentDto
            {
                WorldId = "test", Revision = 2, SourceRevision = 5,
                ZoneSpecifications = new[] { new AdminWorldZoneSpecificationDto { ZoneName = "Zone_Default", ClientScene = "Assets/_Client/Scenes/DebugScene.unity", ServerScene = "Assets/_Server/Scenes/DebugScene_PP.unity" } },
                Placements = new[] { new AdminWorldPlacementDto { ObjectId = "replacement", ZoneName = "Zone_Default", Kind = kind, Persistent = true, PrefabId = prefab, EnemyDefinitionId = enemy, SpawnMaxAlive = 1, SpawnRadius = 1 } },
            };
            MethodInfo converter = typeof(AdminWorldRuntime).GetMethod("ToWire", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(AdminWorldDocumentDto) }, null);
            object wire = converter.Invoke(null, new object[] { document });
            object[] arguments = { wire, null };
            bool applied = (bool)typeof(AdminWorldRuntime).GetMethod("TryApplyDocument", flags).Invoke(runtime, arguments);
            Assert.That(applied, Is.False);
            Assert.That(arguments[1], Is.Not.Null.And.Not.Empty);
            Assert.That(objects.Count, Is.EqualTo(1));
            Assert.That(objects.Contains("existing"), Is.True);
            Assert.That(oldObject != null && oldObject.activeSelf, Is.True);
            Assert.That(typeof(AdminWorldRuntime).GetField("_revision", flags).GetValue(runtime), Is.EqualTo(27L));
        }
        finally
        {
            objects.Clear();
            UnityEngine.Object.DestroyImmediate(oldObject);
            UnityEngine.Object.DestroyImmediate(owner);
        }
    }
}
