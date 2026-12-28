using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// NetworkEntityManager の既存の登録、取得、削除動作を検証するテスト。
/// </summary>
[TestFixture]
public class NetworkEntityManagerTests
{
    private static int nextCustomEntityId = int.MinValue;

    private readonly List<GameObject> createdObjects = new List<GameObject>();

    /// <summary>
    /// テストで生成した GameObject を即時破棄し、静的なエンティティ管理状態を次のテストへ残さないようにします。
    /// </summary>
    [TearDown]
    public void TearDown()
    {
        foreach (GameObject obj in createdObjects)
        {
            if (obj != null)
            {
                Object.DestroyImmediate(obj);
            }
        }

        createdObjects.Clear();
    }

    /// <summary>
    /// 連続してサーバースポーンしたエンティティへ、重複せず 1 ずつ増える ID が発行されることを確認します。
    /// </summary>
    [Test]
    public void SpawnEntityOnServer_ReturnsMonotonicallyIncreasingIds()
    {
        using (new AllocatorStateScope())
        {
            GameObject first = CreateGameObject("NetworkEntityManagerTests_First");
            GameObject second = CreateGameObject("NetworkEntityManagerTests_Second");
            int id1 = 0;
            int id2 = 0;
            bool firstSpawned = false;
            bool secondSpawned = false;
            try
            {
                id1 = NetworkEntityManager.SpawnEntityOnServer(first);
                firstSpawned = true;
                id2 = NetworkEntityManager.SpawnEntityOnServer(second);
                secondSpawned = true;

                Assert.AreEqual(id1 + 1, id2);
            }
            finally
            {
                if (firstSpawned) NetworkEntityManager.RemoveEntity(id1, recycle: false);
                if (secondSpawned) NetworkEntityManager.RemoveEntity(id2, recycle: false);
            }
        }
    }

    [Test]
    public void SpawnEntityOnServer_ReusesNonConsecutiveFreeIdsWithoutCollidingWithActiveId()
    {
        using (new AllocatorStateScope())
        {
            int firstId = 0;
            int activeId = 0;
            int thirdId = 0;
            int firstReusedId = 0;
            int secondReusedId = 0;
            bool active = false;
            bool firstReused = false;
            bool secondReused = false;
            try
            {
                firstId = NetworkEntityManager.SpawnEntityOnServer(CreateGameObject("NetworkEntityManagerTests_FreeFirst"));
                activeId = NetworkEntityManager.SpawnEntityOnServer(CreateGameObject("NetworkEntityManagerTests_Active"));
                active = true;
                thirdId = NetworkEntityManager.SpawnEntityOnServer(CreateGameObject("NetworkEntityManagerTests_FreeThird"));
                NetworkEntityManager.RemoveEntity(firstId);
                NetworkEntityManager.RemoveEntity(thirdId);

                firstReusedId = NetworkEntityManager.SpawnEntityOnServer(CreateGameObject("NetworkEntityManagerTests_ReusedFirst"));
                firstReused = true;
                secondReusedId = NetworkEntityManager.SpawnEntityOnServer(CreateGameObject("NetworkEntityManagerTests_ReusedThird"));
                secondReused = true;

                Assert.AreEqual(firstId, firstReusedId);
                Assert.AreEqual(thirdId, secondReusedId);
                Assert.AreNotEqual(activeId, firstReusedId);
                Assert.AreNotEqual(activeId, secondReusedId);
            }
            finally
            {
                if (active) NetworkEntityManager.RemoveEntity(activeId, recycle: false);
                if (firstReused) NetworkEntityManager.RemoveEntity(firstReusedId, recycle: false);
                if (secondReused) NetworkEntityManager.RemoveEntity(secondReusedId, recycle: false);
            }
        }
    }

    /// <summary>
    /// 明示 ID で登録した参照が、同じ ID の検索で同一インスタンスとして得られることを確認します。
    /// </summary>
    [Test]
    public void RegisterEntity_ThenGetEntity_ReturnsSameObject()
    {
        int id = NextCustomEntityId();
        GameObject obj = CreateGameObject("NetworkEntityManagerTests_Register");

        NetworkEntityManager.RegisterEntity(id, obj);

        Assert.AreSame(obj, NetworkEntityManager.GetEntity(id));

        NetworkEntityManager.RemoveEntity(id);
    }

    /// <summary>
    /// 登録解除後は元の ID から参照できず、管理対象にも残らないことを確認します。
    /// </summary>
    [Test]
    public void RemoveEntity_ThenGetEntity_ReturnsNull()
    {
        int id = NextCustomEntityId();
        GameObject obj = CreateGameObject("NetworkEntityManagerTests_Remove");

        NetworkEntityManager.RegisterEntity(id, obj);
        NetworkEntityManager.RemoveEntity(id);

        Assert.IsNull(NetworkEntityManager.GetEntity(id));
    }

    /// <summary>
    /// ID の付け替えで GameObject を破棄せず、新 ID だけから同一インスタンスを参照できることを確認します。
    /// </summary>
    [Test]
    public void TryReassignEntityId_MovesExistingObjectWithoutDestroyingIt()
    {
        int oldId = NextCustomEntityId();
        int newId = NextCustomEntityId();
        GameObject obj = CreateGameObject("NetworkEntityManagerTests_Reassign");

        NetworkEntityManager.RegisterEntity(oldId, obj);

        Assert.IsTrue(NetworkEntityManager.TryReassignEntityId(oldId, newId));
        Assert.IsNull(NetworkEntityManager.GetEntity(oldId));
        Assert.AreSame(obj, NetworkEntityManager.GetEntity(newId));

        NetworkEntityManager.RemoveEntity(newId);
    }

    /// <summary>
    /// サーバー側の自動採番と衝突しない負数領域から、テスト専用 ID を順番に払い出します。
    /// </summary>
    /// <returns>処理結果。</returns>
    private static int NextCustomEntityId()
    {
        return nextCustomEntityId++;
    }

    /// <summary>
    /// 後処理対象へ必ず記録したうえで、テスト用 GameObject を生成します。
    /// </summary>
    /// <param name="name">name。</param>
    /// <returns>処理結果。</returns>
    private GameObject CreateGameObject(string name)
    {
        var obj = new GameObject(name);
        createdObjects.Add(obj);
        return obj;
    }

    private sealed class AllocatorStateScope : System.IDisposable
    {
        private readonly Queue<int> freeLocalIds;
        private readonly int[] savedFreeLocalIds;
        private readonly FieldInfo nextLocalIdField;
        private readonly int savedNextLocalId;
        private readonly FieldInfo serverZoneIdField;
        private readonly int savedServerZoneId;

        internal AllocatorStateScope()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo freeLocalIdsField = typeof(NetworkEntityManager).GetField("freeLocalIds", flags);
            nextLocalIdField = typeof(NetworkEntityManager).GetField("nextLocalId", flags);
            serverZoneIdField = typeof(NetworkEntityManager).GetField("serverZoneId", flags);
            if (freeLocalIdsField == null || nextLocalIdField == null || serverZoneIdField == null)
                throw new System.InvalidOperationException("NetworkEntityManager allocator fields were not found.");
            freeLocalIds = (Queue<int>)freeLocalIdsField.GetValue(null);
            savedFreeLocalIds = freeLocalIds.ToArray();
            savedNextLocalId = (int)nextLocalIdField.GetValue(null);
            savedServerZoneId = (int)serverZoneIdField.GetValue(null);
            freeLocalIds.Clear();
            serverZoneIdField.SetValue(null, 1);
        }

        public void Dispose()
        {
            freeLocalIds.Clear();
            foreach (int id in savedFreeLocalIds) freeLocalIds.Enqueue(id);
            nextLocalIdField.SetValue(null, savedNextLocalId);
            serverZoneIdField.SetValue(null, savedServerZoneId);
        }
    }
}
