using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// エネミースポナー（ガント 38 番）の枠管理と生成地点解決を検証するテスト。
/// Addressables の実生成は EditMode では走らせられないため、枠の出入りは内部状態を直接操作して確認する。
/// </summary>
[TestFixture]
public class EnemySpawnerTests
{
    private readonly List<GameObject> _createdObjects = new();
    private readonly List<Object> _createdAssets = new();
    private readonly List<int> _entityIds = new();

    [TearDown]
    public void TearDown()
    {
        foreach (int entityId in _entityIds)
            NetworkEntityManager.RemoveEntity(entityId);
        _entityIds.Clear();

        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        foreach (Object asset in _createdAssets)
        {
            if (asset != null)
                Object.DestroyImmediate(asset);
        }

        _createdObjects.Clear();
        _createdAssets.Clear();
    }

    [Test]
    public void Configure_ClampsNegativeValues()
    {
        EnemySpawner spawner = CreateSpawner(Vector3.zero);
        EnemyDefinition definition = CreateDefinition(respawnDelaySec: 5f);

        spawner.Configure(definition, -4, -2f);

        Assert.AreSame(definition, spawner.Definition);
        Assert.AreEqual(0, spawner.MaxAlive);
        Assert.AreEqual(0f, GetPrivateField<float>(spawner, "spawnRadius"), 0.0001f);
    }

    [Test]
    public void AliveCount_TracksRegisteredEnemiesAndInFlightSpawn()
    {
        EnemySpawner spawner = CreateSpawner(Vector3.zero);
        var alive = GetPrivateField<HashSet<int>>(spawner, "_aliveEntityIds");
        alive.Add(11);
        alive.Add(12);

        Assert.AreEqual(2, spawner.AliveCount);

        SetPrivateField(spawner, "_spawnInFlight", true);
        Assert.AreEqual(3, spawner.AliveCount, "生成中の 1 体も枠を占有していないと二重生成になります。");
    }

    [Test]
    public void OnEnemyDied_FreesSlotAndDefersRefillByRespawnDelay()
    {
        EnemySpawner spawner = CreateSpawner(Vector3.zero);
        EnemyDefinition definition = CreateDefinition(respawnDelaySec: 12f);
        spawner.Configure(definition, 3, 5f);

        EnemyBase enemy = CreateEnemy(out int entityId);
        GetPrivateField<HashSet<int>>(spawner, "_aliveEntityIds").Add(entityId);
        spawner.OnEnemyDied(enemy, killerEntityId: 99);

        Assert.AreEqual(0, spawner.AliveCount);
        List<float> pendingRespawns = GetPrivateField<List<float>>(spawner, "_pendingRespawnTimes");
        Assert.AreEqual(1, pendingRespawns.Count);
        Assert.GreaterOrEqual(
            pendingRespawns[0],
            Time.time + 12f - 0.001f,
            "撃破後は定義の respawnDelaySec だけ補充を待つ必要があります。");
    }

    [Test]
    public void OnEnemyDied_KeepsEachRespawnDeadlineIndependent()
    {
        EnemySpawner spawner = CreateSpawner(Vector3.zero);
        EnemyDefinition definition = CreateDefinition(respawnDelaySec: 12f);
        spawner.Configure(definition, 2, 5f);

        EnemyBase firstEnemy = CreateEnemy(out int firstEntityId);
        EnemyBase secondEnemy = CreateEnemy(out int secondEntityId);
        HashSet<int> alive = GetPrivateField<HashSet<int>>(spawner, "_aliveEntityIds");
        alive.Add(firstEntityId);
        alive.Add(secondEntityId);

        spawner.OnEnemyDied(firstEnemy, killerEntityId: 99);
        List<float> pendingRespawns = GetPrivateField<List<float>>(spawner, "_pendingRespawnTimes");
        float firstDeadline = pendingRespawns[0];

        SetPrivateField(definition, "respawnDelaySec", 20f);
        spawner.OnEnemyDied(secondEnemy, killerEntityId: 99);

        Assert.AreEqual(2, pendingRespawns.Count);
        Assert.AreEqual(firstDeadline, pendingRespawns[0], 0.0001f,
            "後から倒れた敵が、先に空いた枠の復活時刻を延長してはいけません。");
        Assert.GreaterOrEqual(pendingRespawns[1], Time.time + 20f - 0.001f);
    }

    [Test]
    public void OnEnemyLeft_FreesSlotWithoutExtendingTheWait()
    {
        EnemySpawner spawner = CreateSpawner(Vector3.zero);
        EnemyDefinition definition = CreateDefinition(respawnDelaySec: 12f);
        spawner.Configure(definition, 3, 5f);

        EnemyBase enemy = CreateEnemy(out int entityId);
        GetPrivateField<HashSet<int>>(spawner, "_aliveEntityIds").Add(entityId);
        SetPrivateField(spawner, "_nextSpawnTime", 1.5f);

        spawner.OnEnemyLeft(enemy);

        Assert.AreEqual(0, spawner.AliveCount);
        Assert.AreEqual(1.5f, GetPrivateField<float>(spawner, "_nextSpawnTime"), 0.0001f);
        Assert.IsEmpty(GetPrivateField<List<float>>(spawner, "_pendingRespawnTimes"));
    }

    [Test]
    public void TryResolveSpawnPosition_ReturnsPointAboveGround()
    {
        GameObject groundObject = CreateGameObject("SpawnGround");
        groundObject.transform.position = new Vector3(0f, 2f, 0f);
        BoxCollider ground = groundObject.AddComponent<BoxCollider>();
        ground.size = new Vector3(30f, 0.5f, 30f);
        Physics.SyncTransforms();

        EnemySpawner spawner = CreateSpawner(new Vector3(0f, 3f, 0f));
        spawner.Configure(CreateDefinition(respawnDelaySec: 5f), 1, 5f);

        Random.State previousRandomState = Random.state;
        try
        {
            Random.InitState(12345);
            Assert.IsTrue(InvokeTryResolveSpawnPosition(spawner, out Vector3 spawnPosition));
            Assert.AreEqual(ground.bounds.max.y + 1.2f, spawnPosition.y, 0.01f);
            Assert.That(spawnPosition.x, Is.InRange(-5f, 5f));
            Assert.That(spawnPosition.z, Is.InRange(-5f, 5f));
            Assert.Greater(new Vector2(spawnPosition.x, spawnPosition.z).sqrMagnitude, 0.01f,
                "平坦な床でもスポナー中心以外のランダム地点を選ぶ必要があります。");
        }
        finally
        {
            Random.state = previousRandomState;
        }
    }

    [Test]
    public void TryResolveSpawnPosition_IgnoresPlayerLayerCollider()
    {
        GameObject groundObject = CreateGameObject("SpawnGround");
        groundObject.transform.position = Vector3.zero;
        BoxCollider ground = groundObject.AddComponent<BoxCollider>();
        ground.size = new Vector3(30f, 0.5f, 30f);

        GameObject entityObject = CreateGameObject("ExistingEnemyCollider");
        entityObject.layer = LayerMask.NameToLayer("Player");
        entityObject.transform.position = new Vector3(0f, 2f, 0f);
        BoxCollider entityCollider = entityObject.AddComponent<BoxCollider>();
        entityCollider.size = new Vector3(4f, 2f, 4f);
        Physics.SyncTransforms();

        EnemySpawner spawner = CreateSpawner(new Vector3(0f, 3f, 0f));
        spawner.Configure(CreateDefinition(respawnDelaySec: 5f), 1, 0f);

        Assert.IsTrue(InvokeTryResolveSpawnPosition(spawner, out Vector3 spawnPosition));
        Assert.AreEqual(ground.bounds.max.y + 1.2f, spawnPosition.y, 0.01f,
            "既存エンティティの Collider を床として扱ってはいけません。");
    }

    [Test]
    public void TryResolveSpawnPosition_FailsWithoutGround()
    {
        EnemySpawner spawner = CreateSpawner(new Vector3(500f, 500f, 500f));
        spawner.Configure(CreateDefinition(respawnDelaySec: 5f), 1, 3f);

        Assert.IsFalse(InvokeTryResolveSpawnPosition(spawner, out _));
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private EnemySpawner CreateSpawner(Vector3 position)
    {
        GameObject obj = CreateGameObject("EnemySpawner");
        obj.transform.position = position;
        return obj.AddComponent<EnemySpawner>();
    }

    private EnemyBase CreateEnemy(out int entityId)
    {
        GameObject obj = CreateGameObject("SpawnedEnemy");
        obj.AddComponent<CapsuleCollider>();
        obj.AddComponent<PlayerMovement>();
        MeleeEnemy enemy = obj.AddComponent<MeleeEnemy>();
        entityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        _entityIds.Add(entityId);
        return enemy;
    }

    private EnemyDefinition CreateDefinition(float respawnDelaySec)
    {
        var definition = ScriptableObject.CreateInstance<EnemyDefinition>();
        _createdAssets.Add(definition);
        SetPrivateField(definition, "respawnDelaySec", respawnDelaySec);
        return definition;
    }

    private static bool InvokeTryResolveSpawnPosition(EnemySpawner spawner, out Vector3 spawnPosition)
    {
        MethodInfo method = typeof(EnemySpawner).GetMethod(
            "TryResolveSpawnPosition",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);

        var args = new object[] { null };
        bool resolved = (bool)method.Invoke(spawner, args);
        spawnPosition = (Vector3)args[0];
        return resolved;
    }

    private GameObject CreateGameObject(string name)
    {
        var obj = new GameObject(name);
        _createdObjects.Add(obj);
        return obj;
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        FieldInfo field = FindField(target.GetType(), fieldName);
        Assert.IsNotNull(field, $"{target.GetType().Name} に {fieldName} が見つかりません。");
        return (T)field.GetValue(target);
    }

    private static void SetPrivateField(object target, string fieldName, object value)
    {
        FieldInfo field = FindField(target.GetType(), fieldName);
        Assert.IsNotNull(field, $"{target.GetType().Name} に {fieldName} が見つかりません。");
        field.SetValue(target, value);
    }

    private static FieldInfo FindField(System.Type type, string fieldName)
    {
        while (type != null)
        {
            FieldInfo field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null)
                return field;
            type = type.BaseType;
        }

        return null;
    }
}
