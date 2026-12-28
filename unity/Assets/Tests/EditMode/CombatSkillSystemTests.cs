using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Zone;
using NUnit.Framework;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 攻撃力反映、10種類の戦闘スキル効果、計算順序、最大HP制限、防御・反射・シールドの包括的 EditMode テスト。
/// </summary>
[TestFixture]
public class CombatSkillSystemTests
{
    private readonly List<GameObject> _createdObjects = new();
    private readonly List<int> _entityIds = new();

    [TearDown]
    public void TearDown()
    {
        foreach (int entityId in _entityIds)
        {
            NetworkEntityManager.RemoveEntity(entityId);
        }

        foreach (GameObject obj in _createdObjects)
        {
            if (obj != null)
            {
                Object.DestroyImmediate(obj);
            }
        }

        _entityIds.Clear();
        _createdObjects.Clear();
    }

    private GameObject CreateEntityObject(string name, CombatFaction faction, int maxHealth, int currentHealth = -1)
    {
        var obj = new GameObject(name);
        _createdObjects.Add(obj);

        CombatIdentity.Ensure(obj, faction);
        var health = EntityHealth.Ensure(obj);
        health.Initialize(maxHealth, currentHealth);

        int id = NetworkEntityManager.SpawnEntityOnServer(obj);
        _entityIds.Add(id);
        return obj;
    }

    // -------------------------------------------------------------------------
    // 1. 攻撃力反映と基本計算式 (PlayerCombatState.CalculateOutgoingDamage)
    // -------------------------------------------------------------------------

    [Test]
    public void CalculateOutgoingDamage_BaseAttackReflected_WithRoundingAndMinimumOne()
    {
        var obj = CreateEntityObject("Player", CombatFaction.Player, 100);
        var state = PlayerCombatState.Ensure(obj);

        // 基本攻撃力 10
        state.SetBaseStats(attack: 10, maxHealth: 100);
        Assert.AreEqual(10, state.CalculateOutgoingDamage(1.0f));

        // 基本攻撃力 12, PowerStrike 倍率 1.8f -> 12 * 1.8 = 21.6 -> 22
        state.SetBaseStats(attack: 12, maxHealth: 100);
        Assert.AreEqual(22, state.CalculateOutgoingDamage(1.8f));

        // 基本攻撃力 14, Cleave 倍率 1.4f -> 14 * 1.4 = 19.6 -> 20
        state.SetBaseStats(attack: 14, maxHealth: 100);
        Assert.AreEqual(20, state.CalculateOutgoingDamage(1.4f));

        // 攻撃力 0 または極小倍率でも最低保証 1
        state.SetBaseStats(attack: 0, maxHealth: 100);
        Assert.AreEqual(1, state.CalculateOutgoingDamage(1.0f));

        state.SetBaseStats(attack: 1, maxHealth: 100);
        Assert.AreEqual(1, state.CalculateOutgoingDamage(0.01f));
    }

    [Test]
    public void CalculateOutgoingDamage_WithBerserkBuff_AppliesMultiplier()
    {
        var obj = CreateEntityObject("Player", CombatFaction.Player, 100);
        var state = PlayerCombatState.Ensure(obj);
        state.SetBaseStats(attack: 10, maxHealth: 100);

        // Berserk: 攻撃力 +25% (ValuePercent = 25)
        state.ApplyBerserk(valuePercent: 25, durationSec: 5f);

        // 10 * 1.25 = 12.5 -> 13
        Assert.AreEqual(13, state.CalculateOutgoingDamage(1.0f));

        // Berserk + PowerStrike (1.8x) -> 12.5 * 1.8 = 22.5 -> 23
        Assert.AreEqual(23, state.CalculateOutgoingDamage(1.8f));

        // 効果解除
        state.ResetEffects();
        Assert.AreEqual(10, state.CalculateOutgoingDamage(1.0f));
    }

    // -------------------------------------------------------------------------
    // 2. 被ダメージ計算順序・Guard・Barrier・Counter (PlayerCombatState.ProcessIncomingDamage)
    // -------------------------------------------------------------------------

    [Test]
    public void ProcessIncomingDamage_Guard_ReducesDamageByPercentage()
    {
        var obj = CreateEntityObject("Player", CombatFaction.Player, 100);
        var state = PlayerCombatState.Ensure(obj);

        // Guard: 被ダメージ 40% 軽減
        state.ApplyGuard(reductionPercent: 40, durationSec: 5f);

        // 20 ダメージ -> 40%軽減 (8軽減) -> 残り 12
        int finalDamage = state.ProcessIncomingDamage(20, CombatFaction.Enemy, out bool reflected, out int reflectedDamage);
        Assert.IsFalse(reflected);
        Assert.AreEqual(0, reflectedDamage);
        Assert.AreEqual(12, finalDamage);
    }

    [Test]
    public void ProcessIncomingDamage_Barrier_AbsorbsDamageCompletelyOrPartially()
    {
        var obj = CreateEntityObject("Player", CombatFaction.Player, 100);
        var state = PlayerCombatState.Ensure(obj);

        // Barrier: 30 吸収シールド
        state.ApplyBarrier(shieldAmount: 30, durationSec: 5f);
        Assert.AreEqual(30, state.BarrierAmount);

        // 20 ダメージ -> 全て吸収、残りシールド 10、本体ダメージ 0
        int finalDamage1 = state.ProcessIncomingDamage(20, CombatFaction.Enemy, out _, out _);
        Assert.AreEqual(0, finalDamage1);
        Assert.AreEqual(10, state.BarrierAmount);

        // さらに 20 ダメージ -> 残り 10 吸収、本体ダメージ 10、シールド 0
        int finalDamage2 = state.ProcessIncomingDamage(20, CombatFaction.Enemy, out _, out _);
        Assert.AreEqual(10, finalDamage2);
        Assert.AreEqual(0, state.BarrierAmount);
    }

    [Test]
    public void ProcessIncomingDamage_PipelineOrder_CounterBeforeBarrierBeforeGuard()
    {
        var obj = CreateEntityObject("Player", CombatFaction.Player, 100);
        var state = PlayerCombatState.Ensure(obj);

        // 1. Barrier 10 + Guard 50% の複合
        state.ApplyBarrier(shieldAmount: 10, durationSec: 5f);
        state.ApplyGuard(reductionPercent: 50, durationSec: 5f);

        // 20 ダメージ: まず Barrier で 10 吸収 -> 残り 10 を Guard で 50% 軽減 -> 5 ダメージ
        int finalDamage = state.ProcessIncomingDamage(20, CombatFaction.Enemy, out bool reflected, out int reflectedDmg);
        Assert.IsFalse(reflected);
        Assert.AreEqual(0, reflectedDmg);
        Assert.AreEqual(5, finalDamage);
        Assert.AreEqual(0, state.BarrierAmount);

        // 2. Counter の構え: 被弾時に自身の攻撃力相当を反射し自身は 0
        state.ApplyCounterStance(durationSec: 5f);
        Assert.IsTrue(state.HasCounterStance);

        int counterFinalDamage = state.ProcessIncomingDamage(25, CombatFaction.Enemy, out bool counterReflected, out int counterReflectedDmg);
        Assert.IsTrue(counterReflected);
        Assert.AreEqual(10, counterReflectedDmg); // BaseAttack 相当を反射
        Assert.AreEqual(0, counterFinalDamage);
        // Counter は 1 回の発動で消費される
        Assert.IsFalse(state.HasCounterStance);
    }

    [Test]
    public void ProcessIncomingDamage_PipelineOrder_AppliesFlatDefenseAfterBarrierBeforeGuard()
    {
        int noBarrier = 0;
        PlayerCombatState.IncomingDamageResult unguarded = PlayerCombatState.ProcessIncomingDamage(
            18, ref noBarrier, false, false, 0f, false, 10, 3);
        Assert.AreEqual(15, unguarded.FinalDamageToHealth);

        int barrier = 5;
        PlayerCombatState.IncomingDamageResult guarded = PlayerCombatState.ProcessIncomingDamage(
            18, ref barrier, true, true, 0.5f, false, 10, 3);
        Assert.AreEqual(0, barrier);
        Assert.AreEqual(5, guarded.FinalDamageToHealth);
    }

    [Test]
    public void ProcessIncomingDamage_CompleteCounterOrBarrierAbsorptionRemainsZero_ButDefenseLeavesOne()
    {
        int counterBarrier = 10;
        PlayerCombatState.IncomingDamageResult countered = PlayerCombatState.ProcessIncomingDamage(
            8, ref counterBarrier, true, true, 0.5f, true, 10, 3);
        Assert.IsTrue(countered.Countered);
        Assert.AreEqual(0, countered.FinalDamageToHealth);

        int fullBarrier = 8;
        PlayerCombatState.IncomingDamageResult absorbed = PlayerCombatState.ProcessIncomingDamage(
            8, ref fullBarrier, true, false, 0f, false, 10, 3);
        Assert.AreEqual(0, absorbed.FinalDamageToHealth);

        int noBarrier = 0;
        PlayerCombatState.IncomingDamageResult minimum = PlayerCombatState.ProcessIncomingDamage(
            2, ref noBarrier, false, true, 0.5f, false, 10, 3);
        Assert.AreEqual(1, minimum.FinalDamageToHealth);
        Assert.AreEqual(0, minimum.GuardMitigated, "FlatDefense で 0 になった残余を Guard が負にしてはならない。");
    }

    [Test]
    public void ProcessIncomingDamage_InstanceApi_UsesCurrentFlatDefense()
    {
        GameObject player = CreateEntityObject("Player", CombatFaction.Player, 100);
        PlayerCombatState state = PlayerCombatState.Ensure(player);
        state.SetFlatDefense(3);

        int finalDamage = state.ProcessIncomingDamage(18, CombatFaction.Enemy, out bool reflected, out int reflectedDamage);

        Assert.IsFalse(reflected);
        Assert.AreEqual(0, reflectedDamage);
        Assert.AreEqual(15, finalDamage);
    }

    [Test]
    public void FlatDefense_OnlyChangesPlayerIncomingDamage_AndNeverHealsOrRevives()
    {
        GameObject player = CreateEntityObject("Player", CombatFaction.Player, 100, 40);
        EntityHealth playerHealth = player.GetComponent<EntityHealth>();
        PlayerCombatState playerState = PlayerCombatState.Ensure(player);
        playerState.SetFlatDefense(3);
        playerState.SetupWithHealth(playerHealth);

        Assert.AreEqual(40, playerHealth.CurrentHealth, "装備反映で HP を回復してはならない。");
        Assert.IsTrue(playerHealth.ApplyDamage(18, -1, CombatFaction.Enemy));
        Assert.AreEqual(25, playerHealth.CurrentHealth);

        Assert.IsTrue(playerHealth.ApplyDamage(28, -1, CombatFaction.Enemy));
        Assert.IsTrue(playerHealth.IsDead);
        playerState.SetFlatDefense(0);
        Assert.IsTrue(playerHealth.IsDead, "装備変更で死亡状態を解除してはならない。");

        GameObject enemy = CreateEntityObject("Enemy", CombatFaction.Enemy, 100);
        EntityHealth enemyHealth = enemy.GetComponent<EntityHealth>();
        Assert.IsTrue(enemyHealth.ApplyDamage(18, -1, CombatFaction.Player));
        Assert.AreEqual(82, enemyHealth.CurrentHealth, "敵の被ダメージを変更してはならない。");
    }

    // -------------------------------------------------------------------------
    // 3. EntityHealth の回復制限と最大HP更新
    // -------------------------------------------------------------------------

    [Test]
    public void EntityHealth_ApplyHeal_CapsAtMaxHealth_AndDoesNotHealDead()
    {
        var obj = CreateEntityObject("Player", CombatFaction.Player, 100, 50);
        var health = obj.GetComponent<EntityHealth>();

        Assert.AreEqual(50, health.CurrentHealth);

        // 30 回復 -> 80
        health.ApplyHeal(30);
        Assert.AreEqual(80, health.CurrentHealth);

        // さらに 30 回復 -> 100 (MaxHealth を超えない)
        health.ApplyHeal(30);
        Assert.AreEqual(100, health.CurrentHealth);

        // 撃破
        health.ApplyDamage(100, -1, CombatFaction.Enemy);
        Assert.AreEqual(0, health.CurrentHealth);
        Assert.IsTrue(health.IsDead);

        // 死亡中は回復しない
        health.ApplyHeal(50);
        Assert.AreEqual(0, health.CurrentHealth);
    }

    [Test]
    public void EntityHealth_UpdateMaxHealth_PreservesMissingHealth()
    {
        var obj = CreateEntityObject("Player", CombatFaction.Player, 100, 60);
        var health = obj.GetComponent<EntityHealth>();

        // 100 中 60 (40 ダメージを受けている状態)
        Assert.AreEqual(60, health.CurrentHealth);
        Assert.AreEqual(100, health.MaxHealth);

        // MaxHealth を 150 に増やす -> 40 減った状態を維持し 110 になる
        health.UpdateMaxHealth(150);
        Assert.AreEqual(150, health.MaxHealth);
        Assert.AreEqual(110, health.CurrentHealth);
    }

    // -------------------------------------------------------------------------
    // 4. ServerSkillCombatSystem 本番配線・検証・全10スキル本番値テスト
    // -------------------------------------------------------------------------

    [Test]
    public void ServerSkillCombatSystem_Bootstrap_AddsComponentToServer()
    {
        var serverObj = new GameObject("Server");
        _createdObjects.Add(serverObj);
        serverObj.AddComponent<Server>();

        // Bootstrap メソッドを実行（AfterSceneLoad の自己配線）
        var method = typeof(ServerSkillCombatSystem).GetMethod("Bootstrap",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.IsNotNull(method, "Bootstrap method not found on ServerSkillCombatSystem");
        method.Invoke(null, null);

        var system = serverObj.GetComponent<ServerSkillCombatSystem>();
        Assert.IsNotNull(system, "ServerSkillCombatSystem was not added to Server by Bootstrap");
    }

    [Test]
    public void ServerSkillCombatSystem_ExecuteSkill_RejectsPrewarmedSession()
    {
        var systemObj = new GameObject("Systems");
        _createdObjects.Add(systemObj);
        var gatewayObj = new GameObject("GatewayConnector");
        _createdObjects.Add(gatewayObj);
        var connector = gatewayObj.AddComponent<GatewayConnector>();
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 20, maxHealth: 100);

        // prewarm セッションとして登録
        SetSessionEntity(connector, "prewarm-session", playerId, isPrewarm: true);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "prewarm-session",
            SkillId = "skill_guard",
            ExecutionId = 201,
            EffectKind = 2,
            DurationSec = 5.0f,
            ValuePercent = 0.50f,
        };

        // entityId 直接指定のオーバーロードでも prewarm 拒否される
        var (success, reason) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsFalse(success);
        Assert.AreEqual("Prewarmed", reason);
        Assert.IsFalse(playerState.HasGuard);
    }

    [Test]
    public void ServerSkillCombatSystem_ExecuteSkill_RejectsDeadPlayer()
    {
        var systemObj = new GameObject("Systems");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100, 0); // HP 0 = 死亡
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var health = playerObj.GetComponent<EntityHealth>();
        Assert.IsTrue(health.IsDead);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-dead",
            SkillId = "skill_heal",
            ExecutionId = 202,
            EffectKind = 3,
            ValuePercent = 0.35f,
        };

        var (success, reason) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsFalse(success);
        Assert.AreEqual("Dead", reason);
        Assert.AreEqual(0, health.CurrentHealth);
    }

    [Test]
    public void ServerSkillCombatSystem_ExecuteSkill_RejectsInvalidValues()
    {
        var systemObj = new GameObject("Systems");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);

        // NaN
        var (nanSuccess, nanReason) = skillSystem.ExecuteSkill(playerId, new ExecuteSkillPacket
        {
            SessionId = "s1",
            SkillId = "skill_power_strike",
            ExecutionId = 203,
            EffectKind = 1,
            PowerMultiplier = float.NaN,
        });
        Assert.IsFalse(nanSuccess);
        Assert.AreEqual("InvalidValue", nanReason);

        // 過大値（上限超過）
        var excessivePackets = new[]
        {
            new ExecuteSkillPacket { SessionId = "s1", SkillId = "s", ExecutionId = 204, EffectKind = 1, PowerMultiplier = 999.0f },
            new ExecuteSkillPacket { SessionId = "s1", SkillId = "s", ExecutionId = 205, EffectKind = 1, Range = 999.0f },
            new ExecuteSkillPacket { SessionId = "s1", SkillId = "s", ExecutionId = 206, EffectKind = 1, HalfAngleDeg = 999.0f },
            new ExecuteSkillPacket { SessionId = "s1", SkillId = "s", ExecutionId = 207, EffectKind = 1, ValuePercent = 999.0f },
            new ExecuteSkillPacket { SessionId = "s1", SkillId = "s", ExecutionId = 208, EffectKind = 1, Distance = 999.0f },
            new ExecuteSkillPacket { SessionId = "s1", SkillId = "s", ExecutionId = 209, EffectKind = 1, DurationSec = 9999.0f },
            new ExecuteSkillPacket { SessionId = "s1", SkillId = "s", ExecutionId = 210, EffectKind = 1, PowerMultiplier = -1.0f },
        };

        foreach (var p in excessivePackets)
        {
            var (exSuccess, exReason) = skillSystem.ExecuteSkill(playerId, p);
            Assert.IsFalse(exSuccess, $"Expected rejection for packet with executionId={p.ExecutionId}");
            Assert.AreEqual("InvalidValue", exReason);
        }

        // 未知の EffectKind 999
        var (unknownSuccess, unknownReason) = skillSystem.ExecuteSkill(playerId, new ExecuteSkillPacket
        {
            SessionId = "s1",
            SkillId = "unknown_skill",
            ExecutionId = 211,
            EffectKind = 999,
        });
        Assert.IsFalse(unknownSuccess);
        Assert.AreEqual("UnknownEffectKind", unknownReason);
    }

    // --- 本番値による10スキル効果テスト ---

    [Test]
    public void ServerSkillCombatSystem_PowerStrike_AppliesProductionParameters()
    {
        // PowerStrike 本番値: 1.75倍, 3.0m, 65度
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var combatSystem = systemObj.AddComponent<ServerCombatSystem>();
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        playerObj.transform.position = Vector3.zero;
        playerObj.transform.rotation = Quaternion.identity;
        int playerId = NetworkEntityManager.GetEntityId(playerObj);

        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 20, maxHealth: 100);
        playerState.SetupWithHealth(playerObj.GetComponent<EntityHealth>());

        var enemyObj = CreateEntityObject("Enemy", CombatFaction.Enemy, 100);
        enemyObj.transform.position = new Vector3(0f, 0f, 2f);
        var enemyHealth = enemyObj.GetComponent<EntityHealth>();
        int enemyId = NetworkEntityManager.GetEntityId(enemyObj);

        combatSystem.RegisterHealth(playerId, playerObj.GetComponent<EntityHealth>());
        combatSystem.RegisterHealth(enemyId, enemyHealth);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_power_strike",
            ExecutionId = 301,
            EffectKind = 1,
            Attack = 20,
            MaxHealth = 100,
            PowerMultiplier = 1.75f,
            Range = 3.0f,
            HalfAngleDeg = 65.0f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);

        // 20 * 1.75 = 35 ダメージ -> 残り 65
        Assert.AreEqual(65, enemyHealth.CurrentHealth);

        // 重複実行防止 (同一 ExecutionId は失敗)
        var (dupSuccess, dupReason) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsFalse(dupSuccess);
        Assert.AreEqual("Duplicate", dupReason);
        Assert.AreEqual(65, enemyHealth.CurrentHealth);
    }

    [Test]
    public void ServerSkillPowerStrikeAdmissionRejectionStopsBeforeTheEnemyFilter()
    {
        var systemObj = new GameObject("RejectedSkillSystem"); _createdObjects.Add(systemObj);
        var combatSystem = systemObj.AddComponent<ServerCombatSystem>();
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();
        var playerObj = CreateEntityObject("RejectedSkillPlayer", CombatFaction.Player, 100);
        playerObj.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        PlayerCombatState playerState = PlayerCombatState.Ensure(playerObj); playerState.SetBaseStats(attack: 20, maxHealth: 100);
        var enemyObj = CreateEntityObject("RejectedSkillEnemy", CombatFaction.Enemy, 100);
        enemyObj.transform.position = new Vector3(0f, 0f, 2f);
        EntityHealth enemyHealth = enemyObj.GetComponent<EntityHealth>(); int enemyId = NetworkEntityManager.GetEntityId(enemyObj);
        int filters = 0, damaged = 0, died = 0;
        enemyHealth.DamageAdmission = (_, _, _, _) => null;
        enemyHealth.DamageFilter = (_, _, _, _) => { filters++; return 100; };
        enemyHealth.Damaged += (_, _, _) => damaged++; enemyHealth.Died += (_, _) => died++;
        combatSystem.RegisterHealth(playerId, playerObj.GetComponent<EntityHealth>()); combatSystem.RegisterHealth(enemyId, enemyHealth);

        var packet = new ExecuteSkillPacket { SessionId = "session-rejected", SkillId = "skill_power_strike", ExecutionId = 891, EffectKind = 1, Attack = 20, MaxHealth = 100, PowerMultiplier = 1.75f, Range = 3f, HalfAngleDeg = 65f };
        Assert.That(skillSystem.ExecuteSkill(playerId, packet).success, Is.True);
        Assert.That(filters, Is.EqualTo(0)); Assert.That(enemyHealth.CurrentHealth, Is.EqualTo(100));
        Assert.That(damaged, Is.EqualTo(0)); Assert.That(died, Is.EqualTo(0));
    }

    [Test]
    public void ServerSkillCombatSystem_Guard_AppliesProductionParameters()
    {
        // Guard 本番値: 5.0秒, 50%軽減 (0.50)
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var health = playerObj.GetComponent<EntityHealth>();
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 10, maxHealth: 100);
        playerState.SetupWithHealth(health);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_guard",
            ExecutionId = 302,
            EffectKind = 2,
            DurationSec = 5.0f,
            ValuePercent = 0.50f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);
        Assert.IsTrue(playerState.HasGuard);

        // 20 ダメージを受ける -> 50% 軽減で 10 ダメージ (残り 90)
        health.ApplyDamage(20, -1, CombatFaction.Enemy);
        Assert.AreEqual(90, health.CurrentHealth);
    }

    [Test]
    public void ServerSkillCombatSystem_Heal_AppliesProductionParameters()
    {
        // Heal 本番値: 最大HPの 35% 即時回復 (0.35)
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100, 40);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var health = playerObj.GetComponent<EntityHealth>();
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 10, maxHealth: 100);
        playerState.SetupWithHealth(health);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_heal",
            ExecutionId = 303,
            EffectKind = 3,
            Attack = 10,
            MaxHealth = 100,
            ValuePercent = 0.35f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);

        // 40 + (100 * 0.35 = 35) = 75
        Assert.AreEqual(75, health.CurrentHealth);
    }

    [Test]
    public void ServerSkillCombatSystem_Cleave_AppliesProductionParameters()
    {
        // Cleave 本番値: 1.0倍, 3.5m, 120度
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var combatSystem = systemObj.AddComponent<ServerCombatSystem>();
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        playerObj.transform.position = Vector3.zero;
        playerObj.transform.rotation = Quaternion.identity;
        int playerId = NetworkEntityManager.GetEntityId(playerObj);

        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 20, maxHealth: 100);
        playerState.SetupWithHealth(playerObj.GetComponent<EntityHealth>());

        var enemy1 = CreateEntityObject("Enemy1", CombatFaction.Enemy, 100);
        enemy1.transform.position = new Vector3(-1.5f, 0f, 2.5f);
        var enemy1Health = enemy1.GetComponent<EntityHealth>();

        var enemy2 = CreateEntityObject("Enemy2", CombatFaction.Enemy, 100);
        enemy2.transform.position = new Vector3(1.5f, 0f, 2.5f);
        var enemy2Health = enemy2.GetComponent<EntityHealth>();

        combatSystem.RegisterHealth(playerId, playerObj.GetComponent<EntityHealth>());
        combatSystem.RegisterHealth(NetworkEntityManager.GetEntityId(enemy1), enemy1Health);
        combatSystem.RegisterHealth(NetworkEntityManager.GetEntityId(enemy2), enemy2Health);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_cleave",
            ExecutionId = 304,
            EffectKind = 4,
            Attack = 20,
            MaxHealth = 100,
            PowerMultiplier = 1.0f,
            Range = 3.5f,
            HalfAngleDeg = 120.0f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);

        // 20 * 1.0 = 20 ダメージが両方に入る
        Assert.AreEqual(80, enemy1Health.CurrentHealth);
        Assert.AreEqual(80, enemy2Health.CurrentHealth);
    }

    [Test]
    public void ServerSkillCombatSystem_Berserk_AppliesProductionParameters()
    {
        // Berserk 本番値: 8.0秒, 与ダメ150% (1.50)
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 20, maxHealth: 100);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_berserk",
            ExecutionId = 305,
            EffectKind = 5,
            DurationSec = 8.0f,
            ValuePercent = 1.50f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);
        Assert.IsTrue(playerState.HasBerserk);

        // 20 * 1.5 = 30 ダメージ
        Assert.AreEqual(30, playerState.CalculateOutgoingDamage(1.0f));
    }

    [Test]
    public void ServerSkillCombatSystem_Counter_AppliesProductionParameters()
    {
        // Counter 本番値: 2.0秒構え、被弾無効化 + 自身の Attack (20) 相当反射
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var combatSystem = systemObj.AddComponent<ServerCombatSystem>();
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var health = playerObj.GetComponent<EntityHealth>();
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 20, maxHealth: 100);
        playerState.SetupWithHealth(health);

        var enemyObj = CreateEntityObject("Enemy", CombatFaction.Enemy, 100);
        var enemyHealth = enemyObj.GetComponent<EntityHealth>();
        int enemyId = NetworkEntityManager.GetEntityId(enemyObj);

        combatSystem.RegisterHealth(playerId, health);
        combatSystem.RegisterHealth(enemyId, enemyHealth);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_counter",
            ExecutionId = 306,
            EffectKind = 6,
            DurationSec = 2.0f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);
        Assert.IsTrue(playerState.HasCounterStance);

        // 敵からの被弾 30 を受ける -> Counter 発動で被ダメージ 0、敵へ 20 反射
        health.ApplyDamage(30, enemyId, CombatFaction.Enemy);
        Assert.AreEqual(100, health.CurrentHealth); // 被ダメ 0
        Assert.AreEqual(80, enemyHealth.CurrentHealth); // 敵が 20 反射ダメージ
        Assert.IsFalse(playerState.HasCounterStance); // Counter は消費されて解除
    }

    [Test]
    public void ServerSkillCombatSystem_Barrier_AppliesProductionParameters()
    {
        // Barrier 本番値: Attack * 2.0 シールド, 8.0秒
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var health = playerObj.GetComponent<EntityHealth>();
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 20, maxHealth: 100);
        playerState.SetupWithHealth(health);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_barrier",
            ExecutionId = 307,
            EffectKind = 7,
            Attack = 20,
            DurationSec = 8.0f,
            ValuePercent = 2.0f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);

        // シールド量 = 20 * 2.0 = 40
        Assert.AreEqual(40, playerState.BarrierAmount);

        // 50 ダメージを受ける -> 40 シールド吸収、残り 10 が HP から減る (100 - 10 = 90)
        health.ApplyDamage(50, -1, CombatFaction.Enemy);
        Assert.AreEqual(90, health.CurrentHealth);
        Assert.AreEqual(0, playerState.BarrierAmount);
    }

    [Test]
    public void ServerSkillCombatSystem_Regeneration_AppliesProductionParameters()
    {
        // Regeneration 本番値: 最大HPの 5% 回復 (0.05), 6.0秒
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100, 40);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var health = playerObj.GetComponent<EntityHealth>();
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 10, maxHealth: 100);
        playerState.SetupWithHealth(health);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_regeneration",
            ExecutionId = 308,
            EffectKind = 8,
            Attack = 10,
            MaxHealth = 100,
            ValuePercent = 0.05f,
            DurationSec = 6.0f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);

        // 1秒経過で 5% = 5 回復
        int healed = playerState.TickRegeneration(Time.unscaledTime + 1.05f);
        Assert.AreEqual(5, healed);
        health.ApplyHeal(healed);
        Assert.AreEqual(45, health.CurrentHealth);
    }

    [Test]
    public void ServerSkillCombatSystem_Purify_AppliesProductionParameters()
    {
        // Purify 本番値: 最大HPの 20% 回復 (0.20) + 不利効果解除
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100, 40);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);
        var health = playerObj.GetComponent<EntityHealth>();
        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 10, maxHealth: 100);
        playerState.SetupWithHealth(health);
        playerState.SetNegativeEffect(true);
        Assert.IsTrue(playerState.HasNegativeEffect);

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_purify",
            ExecutionId = 309,
            EffectKind = 9,
            Attack = 10,
            MaxHealth = 100,
            ValuePercent = 0.20f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);

        // 不利効果解除
        Assert.IsFalse(playerState.HasNegativeEffect);

        // 40 + (100 * 0.20 = 20) = 60
        Assert.AreEqual(60, health.CurrentHealth);
    }

    [Test]
    public void ServerSkillCombatSystem_Dash_AppliesProductionParameters()
    {
        // Dash 本番値: Distance 6.0m
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        playerObj.AddComponent<PlayerMovement>();
        playerObj.AddComponent<CharacterController>();
        var health = playerObj.GetComponent<EntityHealth>();
        int playerId = NetworkEntityManager.GetEntityId(playerObj);

        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.SetBaseStats(attack: 10, maxHealth: 100);
        playerObj.transform.position = Vector3.zero;
        playerObj.transform.rotation = Quaternion.identity;

        var packet = new ExecuteSkillPacket
        {
            SessionId = "session-1",
            SkillId = "skill_dash",
            ExecutionId = 310,
            EffectKind = 10,
            Distance = 6.0f,
        };

        var (success, _) = skillSystem.ExecuteSkill(playerId, packet);
        Assert.IsTrue(success);

        // 前方移動
        Assert.Greater(playerObj.transform.position.z, 0f);

        // 無敵なし
        bool damaged = health.ApplyDamage(10, -1, CombatFaction.Enemy);
        Assert.IsTrue(damaged);
        Assert.AreEqual(90, health.CurrentHealth);
    }

    [Test]
    public void ServerSkillCombatSystem_UnregisterPlayer_CleansUpAllEffects()
    {
        var systemObj = new GameObject("ServerSkillCombatSystem");
        _createdObjects.Add(systemObj);
        var skillSystem = systemObj.AddComponent<ServerSkillCombatSystem>();

        var playerObj = CreateEntityObject("Player", CombatFaction.Player, 100);
        int playerId = NetworkEntityManager.GetEntityId(playerObj);

        var playerState = PlayerCombatState.Ensure(playerObj);
        playerState.ApplyGuard(0.50f, 10f);
        playerState.ApplyBarrier(50, 10f);
        playerState.ApplyBerserk(10f, 1.50f, Time.unscaledTime);
        playerState.ApplyCounterStance(10f);

        Assert.IsTrue(playerState.HasGuard);
        Assert.AreEqual(50, playerState.BarrierAmount);
        Assert.IsTrue(playerState.HasBerserk);
        Assert.IsTrue(playerState.HasCounterStance);

        skillSystem.UnregisterPlayer(playerId);

        Assert.IsFalse(playerState.HasGuard);
        Assert.AreEqual(0, playerState.BarrierAmount);
        Assert.IsFalse(playerState.HasBerserk);
        Assert.IsFalse(playerState.HasCounterStance);
    }

    private static void SetSessionEntity(GatewayConnector connector, string sessionId, int entityId, bool isPrewarm = false)
    {
        var bindingFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var sessionEntitiesField = typeof(GatewayConnector).GetField("_sessionEntities", bindingFlags);
        var sessionEntities = (Dictionary<string, int>)sessionEntitiesField.GetValue(connector);
        sessionEntities[sessionId] = entityId;

        if (isPrewarm)
        {
            var prewarmedField = typeof(GatewayConnector).GetField("_prewarmedSessions", bindingFlags);
            var prewarmed = (HashSet<string>)prewarmedField.GetValue(connector);
            prewarmed.Add(sessionId);
        }
    }
}
