using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// エネミー配置ディレクターが、同じレイアウトを重複して実体化しないことを検証するテスト。
/// </summary>
[TestFixture]
public class EnemyFieldDirectorTests
{
    private readonly List<Object> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (Object obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        _createdObjects.Clear();
    }

    [Test]
    public void BuildSpawners_IsIdempotentForTheSameDirector()
    {
        EnemyDefinition definition = CreateAsset<EnemyDefinition>();
        EnemyFieldLayout layout = CreateAsset<EnemyFieldLayout>();
        GetPrivateField<List<EnemyFieldLayout.SpawnerPlacement>>(layout, "placements").Add(
            new EnemyFieldLayout.SpawnerPlacement
            {
                zoneIntId = 1,
                label = "Test",
                definition = definition,
                maxAlive = 2,
                spawnRadius = 3f,
            });

        GameObject directorObject = new("EnemyFieldDirector");
        _createdObjects.Add(directorObject);
        EnemyFieldDirector director = directorObject.AddComponent<EnemyFieldDirector>();
        SetPrivateField(director, "layout", layout);

        director.BuildSpawners(1);
        director.BuildSpawners(1);

        Assert.AreEqual(1, director.Spawners.Count);
        Assert.AreEqual(1, director.transform.childCount);
    }

    [Test]
    public void BuildSpawners_ConvertsAuthoredPlacementToTheServerLocalFrame()
    {
        EnemyDefinition definition = CreateAsset<EnemyDefinition>();
        EnemyFieldLayout layout = CreateAsset<EnemyFieldLayout>();
        GetPrivateField<List<EnemyFieldLayout.SpawnerPlacement>>(layout, "placements").Add(
            new EnemyFieldLayout.SpawnerPlacement
            {
                zoneIntId = 7,
                label = "LocalFrame",
                definition = definition,
                position = new Vector3(110f, 2f, -30f),
                maxAlive = 1,
            });

        GameObject originObject = new("ServerZoneCoordinateOrigin");
        _createdObjects.Add(originObject);
        ServerZoneCoordinateOrigin origin = originObject.AddComponent<ServerZoneCoordinateOrigin>();
        origin.ConfigureForEditor(100d, 0d, -50d);

        GameObject directorObject = new("EnemyFieldDirector");
        _createdObjects.Add(directorObject);
        EnemyFieldDirector director = directorObject.AddComponent<EnemyFieldDirector>();
        SetPrivateField(director, "layout", layout);

        director.BuildSpawners(7);

        Assert.That(director.Spawners, Has.Count.EqualTo(1));
        Assert.That(director.Spawners[0].transform.position, Is.EqualTo(new Vector3(10f, 2f, 20f)));
    }

    private T CreateAsset<T>() where T : ScriptableObject
    {
        T asset = ScriptableObject.CreateInstance<T>();
        _createdObjects.Add(asset);
        return asset;
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"{target.GetType().Name} に {fieldName} が見つかりません。");
        return (T)field.GetValue(target);
    }

    private static void SetPrivateField(object target, string fieldName, object value)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"{target.GetType().Name} に {fieldName} が見つかりません。");
        field.SetValue(target, value);
    }
}
