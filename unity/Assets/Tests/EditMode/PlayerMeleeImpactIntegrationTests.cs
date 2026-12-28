using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

/// <summary>待機キューから実際のサーバー範囲判定・HP 適用までの結合確認。</summary>
public class PlayerMeleeImpactIntegrationTests
{
    private GameObject _host;
    private GameObject _attacker;
    private GameObject _target;
    private GameObject _replacement;
    private GatewayConnector _gateway;
    private ServerCombatSystem _server;
    private PlayerMeleeWindup _windup;
    private readonly List<int> _ids = new();
    private int _attackerId;

    [SetUp]
    public void SetUp()
    {
        // 通信開始をせず、本番の戦闘メソッドだけを呼び出す。
        _host = new GameObject("ImpactServer");
        _host.SetActive(false);
        _gateway = _host.AddComponent<GatewayConnector>();
        _server = _host.AddComponent<ServerCombatSystem>();
        Field(_server, "_gatewayConnector").SetValue(_server, _gateway);
        _windup = (PlayerMeleeWindup)Field(_server, "_meleeWindup").GetValue(_server);
        _attacker = CreateActor("Attacker", CombatFaction.Player);
        _attackerId = _ids[0];
        ((Dictionary<int, string>)Field(_gateway, "_entitySessions").GetValue(_gateway))[_attackerId] = "impact-test";
        _target = CreateActor("Target", CombatFaction.Enemy);
        ((Dictionary<int, string>)Field(_gateway, "_npcEntities").GetValue(_gateway))[_ids[1]] = "test-enemy";
        _target.transform.position = new Vector3(0f, 0f, 2f);
    }

    private GameObject CreateActor(string name, CombatFaction faction)
    {
        var actor = new GameObject(name);
        CombatIdentity.Ensure(actor, faction);
        EntityHealth.Ensure(actor).Initialize(100);
        _ids.Add(NetworkEntityManager.SpawnEntityOnServer(actor));
        return actor;
    }

    [TearDown]
    public void TearDown()
    {
        foreach (int id in _ids) NetworkEntityManager.RemoveEntity(id);
        _ids.Clear();
        Object.DestroyImmediate(_attacker);
        Object.DestroyImmediate(_target);
        Object.DestroyImmediate(_replacement);
        Object.DestroyImmediate(_host);
    }

    private void Advance(float now) => _windup.Advance(now,
        (id, actor) => (bool)Method("IsPendingAttackerValid").Invoke(_server, new object[] { id, actor }),
        (id, actor, direction) => Method("ApplyPlayerMeleeAttack").Invoke(_server, new object[] { actor.transform.position, direction, id }));

    [Test]
    public void AcceptedNetworkRequestUsesTheDelayedDamagePath()
    {
        float acceptedAt = Time.unscaledTime;
        Method("OnAttackRequestReceived").Invoke(_server, new object[]
        {
            new NetworkPackets.Combat.AttackRequestPacket { EntityId = _attackerId, DirZ = 1f }
        });
        Assert.AreEqual(100, _target.GetComponent<EntityHealth>().CurrentHealth);
        Advance(acceptedAt + 0.24f);
        Assert.AreEqual(100, _target.GetComponent<EntityHealth>().CurrentHealth);
        Advance(acceptedAt + 0.251f);
        Assert.AreEqual(92, _target.GetComponent<EntityHealth>().CurrentHealth);
    }

    [Test]
    public void ActualDamageOccursAtSwingNotAtAcceptanceAndOnlyOnce()
    {
        _windup.Schedule(_attackerId, _attacker, Vector3.forward, 0f);
        Advance(0.24f);
        Assert.AreEqual(100, _target.GetComponent<EntityHealth>().CurrentHealth);
        Advance(0.25f);
        Assert.AreEqual(92, _target.GetComponent<EntityHealth>().CurrentHealth);
        Advance(1f);
        Assert.AreEqual(92, _target.GetComponent<EntityHealth>().CurrentHealth);
    }

    [Test]
    public void UsesAttackerPositionAtImpact()
    {
        _windup.Schedule(_attackerId, _attacker, Vector3.forward, 0f);
        _attacker.transform.position = new Vector3(10f, 0f, 0f);
        Advance(0.25f);
        Assert.AreEqual(100, _target.GetComponent<EntityHealth>().CurrentHealth);
    }

    [Test]
    public void DeadAttackerCannotCompleteWindup()
    {
        _windup.Schedule(_attackerId, _attacker, Vector3.forward, 0f);
        _attacker.GetComponent<EntityHealth>().SetFromServer(0, 100);
        Advance(0.25f);
        Assert.AreEqual(100, _target.GetComponent<EntityHealth>().CurrentHealth);
    }

    [Test]
    public void PrewarmedOrDisconnectedSessionCannotHit()
    {
        _windup.Schedule(_attackerId, _attacker, Vector3.forward, 0f);
        ((HashSet<string>)Field(_gateway, "_prewarmedSessions").GetValue(_gateway)).Add("impact-test");
        Advance(0.25f);
        Assert.AreEqual(100, _target.GetComponent<EntityHealth>().CurrentHealth);
    }

    [Test]
    public void ReusedIdDoesNotTransferPendingAttackToNewObject()
    {
        _windup.Schedule(_attackerId, _attacker, Vector3.forward, 0f);
        _replacement = new GameObject("ReplacementAttacker");
        EntityHealth.Ensure(_replacement).Initialize(100);
        var registry = (Dictionary<int, GameObject>)typeof(NetworkEntityManager)
            .GetField("entities", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        // 元実体を生存させたままIDだけ置換し、参照の照合そのものを検証する。
        registry[_attackerId] = _replacement;
        Advance(0.25f);
        Assert.AreEqual(100, _target.GetComponent<EntityHealth>().CurrentHealth);
    }

    private static FieldInfo Field(object obj, string name) => obj.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
    private static MethodInfo Method(string name) => typeof(ServerCombatSystem).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
}
