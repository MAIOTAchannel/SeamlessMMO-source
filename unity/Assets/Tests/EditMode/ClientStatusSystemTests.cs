using System.Collections.Generic;
using System.Reflection;
using LiteNetLib.Utils;
using NUnit.Framework;
using UnityEngine;

/// <summary>
/// クライアント側のステータス状態保持と、パケットの往復変換を検証するテスト。
///
/// レベル・派生ステータスの計算はサーバー側（backend/gateway/GatewayServer.Tests）で固定しているため、
/// ここでは「サーバーが送ってきた値をそのまま反映できているか」だけを見る。
/// </summary>
[TestFixture]
public class ClientStatusSystemTests
{
    private readonly List<GameObject> _createdObjects = new();

    [TearDown]
    public void TearDown()
    {
        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
                Object.DestroyImmediate(obj);
        }

        _createdObjects.Clear();
    }

    [Test]
    public void DefaultState_IsLevel1WithBaseStats()
    {
        ClientStatusSystem system = CreateSystem();

        Assert.AreEqual(1, system.Level);
        Assert.AreEqual(0, system.Experience);
        Assert.AreEqual(100, system.ExperienceToNextLevel);
        Assert.AreEqual(100, system.MaxHealth);
        Assert.AreEqual(10, system.Attack);
    }

    [Test]
    public void StatusState_UpdatesAllFields()
    {
        ClientStatusSystem system = CreateSystem();

        SendState(system, level: 3, experience: 40, toNext: 300, maxHealth: 140, attack: 14);

        Assert.AreEqual(3, system.Level);
        Assert.AreEqual(40, system.Experience);
        Assert.AreEqual(300, system.ExperienceToNextLevel);
        Assert.AreEqual(140, system.MaxHealth);
        Assert.AreEqual(14, system.Attack);
    }

    [Test]
    public void StatusChanged_FiresOnEachStateUpdate()
    {
        ClientStatusSystem system = CreateSystem();
        int changes = 0;
        system.StatusChanged += () => changes++;

        SendState(system, 1, 50, 100, 100, 10);
        SendState(system, 2, 0, 200, 120, 12);

        Assert.AreEqual(2, changes);
    }

    [Test]
    public void CombatHealth_UpdatesHudStateAndRaisesStatusChanged()
    {
        ClientStatusSystem system = CreateSystem();
        int changes = 0;
        system.StatusChanged += () => changes++;

        system.ApplyCombatHealth(currentHealth: 37, maxHealth: 140);

        Assert.AreEqual(37, system.CurrentHealth);
        Assert.AreEqual(140, system.MaxHealth);
        Assert.AreEqual(1, changes);
    }

    // -------------------------------------------------------------------------
    // パケットの往復変換
    // -------------------------------------------------------------------------

    [Test]
    public void StatusStatePacket_RoundTrips_AllFields()
    {
        var packet = new StatusStatePacket
        {
            Level = 5,
            Experience = 120,
            ExperienceToNextLevel = 500,
            MaxHealth = 180,
            Attack = 18,
        };

        StatusStatePacket received = RoundTrip(packet);

        Assert.AreEqual(packet.Level, received.Level);
        Assert.AreEqual(packet.Experience, received.Experience);
        Assert.AreEqual(packet.ExperienceToNextLevel, received.ExperienceToNextLevel);
        Assert.AreEqual(packet.MaxHealth, received.MaxHealth);
        Assert.AreEqual(packet.Attack, received.Attack);
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private ClientStatusSystem CreateSystem()
    {
        var obj = new GameObject("ClientStatusSystem");
        _createdObjects.Add(obj);
        return obj.AddComponent<ClientStatusSystem>();
    }

    private static void SendState(
        ClientStatusSystem system, int level, int experience, int toNext, int maxHealth, int attack)
    {
        Invoke(system, "OnStatusState", new StatusStatePacket
        {
            Level = level,
            Experience = experience,
            ExperienceToNextLevel = toNext,
            MaxHealth = maxHealth,
            Attack = attack,
        });
    }

    private static void Invoke(ClientStatusSystem system, string methodName, object packet)
    {
        MethodInfo method = typeof(ClientStatusSystem).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method, $"{methodName} が見つかりません。");
        method.Invoke(system, new[] { packet });
    }

    private static T RoundTrip<T>(T packet) where T : class, new()
    {
        var processor = new NetPacketProcessor();
        var writer = new NetDataWriter();

        processor.Write(writer, packet);

        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        T received = null;

        processor.SubscribeReusable<T>(h => { received = h; });
        processor.ReadAllPackets(reader);

        Assert.IsNotNull(received);
        return received;
    }
}
