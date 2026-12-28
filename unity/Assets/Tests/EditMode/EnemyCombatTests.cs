using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

/// <summary>
/// エネミー共通クラス（<see cref="EnemyBase"/>）と戦闘の基礎（陣営・HP・近接判定）の退行を検出するテスト。
/// EditMode では Awake が走らないため、依存はリフレクションで注入する。
/// </summary>
[TestFixture]
public class EnemyCombatTests
{
    private readonly List<GameObject> _createdObjects = new();
    private readonly List<int> _entityIds = new();
    private readonly List<Object> _createdAssets = new();

    [Test]
    public void LootDropMaterial_LoadsWithUrpUnlitShaderAndGoldTint()
    {
        Material material = Resources.Load<Material>("LootDrop");
        Assert.That(material, Is.Not.Null);
        Assert.That(material.shader.name, Is.EqualTo("Universal Render Pipeline/Unlit"));
        Assert.That((Color32)material.GetColor("_BaseColor"), Is.EqualTo((Color32)new Color(1f, 0.72f, 0.12f, 1f)));
    }

    [TestCase("enemy01")]
    [TestCase("startertown_slime")]
    public void LootDropVisual_ShowsJellyMeshForSlime(string enemyId)
    {
        MethodInfo show = typeof(ClientCombatSystem).Assembly.GetType("LootDropVisual")
            .GetMethod("Show", BindingFlags.Public | BindingFlags.Static);
        Vector3 position = new Vector3(1f, 2f, 3f);
        show.Invoke(null, new object[] { position, enemyId });

        GameObject visual = GameObject.Find("SlimeJellyDropVisual");
        Assert.That(visual, Is.Not.Null);
        _createdObjects.Add(visual);
        Assert.That(visual.transform.position, Is.EqualTo(position));
        Assert.That(visual.GetComponent<Collider>(), Is.Null);
        Vector3 size = visual.GetComponent<MeshFilter>().sharedMesh.bounds.size;
        Assert.That(size.x, Is.EqualTo(0.52f).Within(0.01f));
        Assert.That(size.y, Is.EqualTo(0.23f).Within(0.01f));
        Assert.That(size.z, Is.EqualTo(0.36f).Within(0.01f));
        Assert.That(visual.GetComponent<MeshRenderer>().sharedMaterial.name, Is.EqualTo("SlimeJellyGel"));
    }

    [TearDown]
    public void TearDown()
    {
        foreach (int entityId in _entityIds)
            NetworkEntityManager.RemoveEntity(entityId);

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

        _entityIds.Clear();
        _createdObjects.Clear();
        _createdAssets.Clear();
    }

    // -------------------------------------------------------------------------
    // 陣営と HP
    // -------------------------------------------------------------------------

    [Test]
    public void IsHostile_OnlyDiffersAcrossNonNeutralFactions()
    {
        Assert.IsTrue(CombatIdentity.IsHostile(CombatFaction.Player, CombatFaction.Enemy));
        Assert.IsTrue(CombatIdentity.IsHostile(CombatFaction.Enemy, CombatFaction.Player));
        Assert.IsFalse(CombatIdentity.IsHostile(CombatFaction.Enemy, CombatFaction.Enemy));
        Assert.IsFalse(CombatIdentity.IsHostile(CombatFaction.Neutral, CombatFaction.Player));
        Assert.IsFalse(CombatIdentity.IsHostile(CombatFaction.Player, CombatFaction.Neutral));
    }

    [Test]
    public void Ensure_KeepsExistingFactionAndAddsMissingComponent()
    {
        GameObject obj = CreateGameObject("FactionTarget");

        CombatIdentity first = CombatIdentity.Ensure(obj, CombatFaction.Enemy);
        CombatIdentity second = CombatIdentity.Ensure(obj, CombatFaction.Player);

        Assert.AreSame(first, second);
        Assert.AreEqual(CombatFaction.Enemy, second.Faction);
    }

    [Test]
    public void ApplyDamage_ReducesHealthAndRaisesDiedOnce()
    {
        EntityHealth health = CreateHealth("Victim", CombatFaction.Enemy, maxHealth: 10);
        int damagedCount = 0;
        int diedCount = 0;
        health.Damaged += (_, _, _) => damagedCount++;
        health.Died += (_, _) => diedCount++;

        Assert.IsTrue(health.ApplyDamage(4, 7, CombatFaction.Player));
        Assert.AreEqual(6, health.CurrentHealth);
        Assert.IsFalse(health.IsDead);

        Assert.IsTrue(health.ApplyDamage(99, 7, CombatFaction.Player));
        Assert.AreEqual(0, health.CurrentHealth);
        Assert.IsTrue(health.IsDead);

        // 撃破後の追撃は無視され、Died は 1 度だけ発火する。
        Assert.IsFalse(health.ApplyDamage(5, 7, CombatFaction.Player));
        Assert.AreEqual(2, damagedCount);
        Assert.AreEqual(1, diedCount);
    }

    [Test]
    public void ApplyDamage_IgnoresSameFactionAndNonPositiveAmounts()
    {
        EntityHealth health = CreateHealth("FriendlyFire", CombatFaction.Enemy, maxHealth: 10);

        Assert.IsFalse(health.ApplyDamage(5, 1, CombatFaction.Enemy));
        Assert.IsFalse(health.ApplyDamage(5, 1, CombatFaction.Neutral));
        Assert.IsFalse(health.ApplyDamage(0, 1, CombatFaction.Player));
        Assert.IsFalse(health.ApplyDamage(-3, 1, CombatFaction.Player));
        Assert.AreEqual(10, health.CurrentHealth);
    }

    [Test]
    public void LethalAdmission_HoldsEveryDeathEffectUntilExactDurableCompletion()
    {
        EntityHealth health = CreateHealth("Pending", CombatFaction.Enemy, maxHealth: 10);
        int damaged = 0, died = 0, filters = 0;
        System.Action<bool> completion = null;
        health.DamageFilter = (_, amount, _, _) => { filters++; return amount; };
        health.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(callback => { completion = callback; return true; }, _ => Assert.Fail("lethal admission must not cancel after commit"));
        health.Damaged += (_, _, _) => damaged++;
        health.Died += (_, _) => died++;

        Assert.IsTrue(health.ApplyDamage(10, 7, CombatFaction.Player));
        Assert.AreEqual(1, filters); Assert.IsTrue(health.IsPendingDeath); Assert.IsFalse(health.IsDead);
        Assert.AreEqual(10, health.CurrentHealth); Assert.AreEqual(0, damaged); Assert.AreEqual(0, died);
        Assert.IsFalse(health.ApplyDamage(1, 8, CombatFaction.Player)); Assert.IsFalse(health.ApplyHeal(1));
        health.SetFromServer(1, 20); health.UpdateMaxHealth(20); health.Initialize(20, 20);
        Assert.AreEqual(10, health.CurrentHealth); Assert.AreEqual(10, health.MaxHealth);
        completion(true); Assert.IsFalse(health.IsPendingDeath); Assert.IsTrue(health.IsDead);
        completion(false); Assert.AreEqual(1, damaged); Assert.AreEqual(1, died);
    }

    [Test]
    public void SynchronousDurableAdmissionCompletionCannotReopenPendingDeath()
    {
        EntityHealth health = CreateHealth("SynchronousDurable", CombatFaction.Enemy, maxHealth: 10);
        int damaged = 0, died = 0;
        health.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(completed => { completed(true); return true; }, _ => Assert.Fail("durable commit must not cancel"));
        health.Damaged += (_, _, _) => damaged++;
        health.Died += (_, _) => died++;

        Assert.That(health.ApplyDamage(10, 7, CombatFaction.Player), Is.True);
        Assert.That(health.IsPendingDeath, Is.False);
        Assert.That(health.IsDead, Is.True);
        Assert.That(health.CurrentHealth, Is.EqualTo(0));
        Assert.That(damaged, Is.EqualTo(1)); Assert.That(died, Is.EqualTo(1));
    }

    [Test]
    public void DamageAdmission_ReservesBeforeFilterAndCancelsOnNonLethalZeroAndFilterFailure()
    {
        EntityHealth health = CreateHealth("Reservation", CombatFaction.Enemy, maxHealth: 10);
        int reserved = 0, canceled = 0;
        health.DamageAdmission = (_, _, _, _) =>
        {
            reserved++;
            return new EntityHealthDamageAdmission(_ => false, settled => { canceled++; settled(true); });
        };

        health.DamageFilter = (_, _, _, _) => 3;
        Assert.IsTrue(health.ApplyDamage(3, 7, CombatFaction.Player));
        Assert.AreEqual(7, health.CurrentHealth);
        Assert.AreEqual(1, reserved); Assert.AreEqual(1, canceled);

        health.DamageFilter = (_, _, _, _) => 0;
        Assert.IsTrue(health.ApplyDamage(3, 7, CombatFaction.Player));
        Assert.AreEqual(7, health.CurrentHealth);
        Assert.AreEqual(2, reserved); Assert.AreEqual(2, canceled);

        health.DamageFilter = (_, _, _, _) => throw new System.InvalidOperationException("filter");
        Assert.Throws<System.InvalidOperationException>(() => health.ApplyDamage(3, 7, CombatFaction.Player));
        Assert.AreEqual(3, reserved); Assert.AreEqual(3, canceled);
    }

    [Test]
    public void DamageAdmission_RejectionPreventsEveryDamageCallerFromEnteringFilter()
    {
        EntityHealth health = CreateHealth("Rejected", CombatFaction.Enemy, maxHealth: 10);
        bool filterCalled = false;
        health.DamageAdmission = (_, _, _, _) => null;
        health.DamageFilter = (_, _, _, _) => { filterCalled = true; return 10; };

        Assert.IsFalse(health.ApplyDamage(10, 7, CombatFaction.Player));
        Assert.IsFalse(filterCalled);
        Assert.AreEqual(10, health.CurrentHealth);
        Assert.IsFalse(health.IsPendingDeath);
    }

    [Test]
    public void ServerCombatSystemAdmissionRejectionStopsTheAuthoritativeDamageEntryBeforeFilter()
    {
        ServerCombatSystem combat = CreateGameObject("CombatSystem").AddComponent<ServerCombatSystem>();
        EntityHealth health = CreateHealth("AuthoritativeRejected", CombatFaction.Enemy, maxHealth: 10);
        int filters = 0, damaged = 0, died = 0;
        health.DamageAdmission = (_, _, _, _) => null;
        health.DamageFilter = (_, _, _, _) => { filters++; return 10; };
        health.Damaged += (_, _, _) => damaged++; health.Died += (_, _) => died++;

        Assert.That(combat.ApplyAuthoritativeDamage(health, 10, 7, CombatFaction.Player), Is.False);
        Assert.That(filters, Is.EqualTo(0)); Assert.That(health.CurrentHealth, Is.EqualTo(10));
        Assert.That(damaged, Is.EqualTo(0)); Assert.That(died, Is.EqualTo(0));
    }

    [Test]
    public void ProjectileAdmissionRejectionPassesThroughButACommittedPendingLethalHitIsConsumed()
    {
        EntityHealth target = CreateHealth("ProjectileTarget", CombatFaction.Enemy, maxHealth: 10);
        target.gameObject.AddComponent<CapsuleCollider>();
        target.transform.position = Vector3.zero;
        GameObject projectileObject = CreateGameObject("Projectile"); projectileObject.transform.position = new Vector3(0f, 0f, -2f);
        ProjectileMovement projectile = projectileObject.AddComponent<ProjectileMovement>();
        projectile.ConfigureDamage(10, CombatFaction.Player, 7);
        MethodInfo tryHit = typeof(ProjectileMovement).GetMethod("TryHitAlong", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(tryHit, Is.Not.Null);
        int filters = 0, damaged = 0, died = 0;
        target.DamageAdmission = (_, _, _, _) => null;
        target.DamageFilter = (_, _, _, _) => { filters++; return 10; };
        target.Damaged += (_, _, _) => damaged++; target.Died += (_, _) => died++;
        Physics.SyncTransforms();

        Assert.That((bool)tryHit.Invoke(projectile, new object[] { projectile.transform.position, Vector3.forward * 4f }), Is.False);
        Assert.That(filters, Is.EqualTo(0)); Assert.That(target.CurrentHealth, Is.EqualTo(10));
        Assert.That(damaged, Is.EqualTo(0)); Assert.That(died, Is.EqualTo(0));

        target.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(completed => { completed(true); return true; }, _ => Assert.Fail("committed projectile admission must not cancel"));
        Assert.That((bool)tryHit.Invoke(projectile, new object[] { projectile.transform.position, Vector3.forward * 4f }), Is.True);
        Assert.That(target.IsDead, Is.True);
    }

    [Test]
    public void PlayerCounterReflectionAdmissionRejectionLeavesTheEnemyBeforeItsFilter()
    {
        GameObject playerObject = CreateGameObject("CounterPlayer"); CombatIdentity.Ensure(playerObject, CombatFaction.Player);
        EntityHealth player = playerObject.AddComponent<EntityHealth>(); player.Initialize(20);
        int playerId = NetworkEntityManager.SpawnEntityOnServer(playerObject); _entityIds.Add(playerId);
        PlayerCombatState state = PlayerCombatState.Ensure(playerObject); state.SetBaseStats(attack: 8, maxHealth: 20); state.SetupWithHealth(player); state.ApplyCounterStance(5f);

        GameObject enemyObject = CreateGameObject("CounterEnemy"); CombatIdentity.Ensure(enemyObject, CombatFaction.Enemy);
        EntityHealth enemy = enemyObject.AddComponent<EntityHealth>(); enemy.Initialize(20);
        int enemyId = NetworkEntityManager.SpawnEntityOnServer(enemyObject); _entityIds.Add(enemyId);
        int filters = 0, damaged = 0, died = 0;
        enemy.DamageAdmission = (_, _, _, _) => null;
        enemy.DamageFilter = (_, _, _, _) => { filters++; return 8; };
        enemy.Damaged += (_, _, _) => damaged++; enemy.Died += (_, _) => died++;

        Assert.That(player.ApplyDamage(5, enemyId, CombatFaction.Enemy), Is.True);
        Assert.That(enemy.CurrentHealth, Is.EqualTo(20)); Assert.That(filters, Is.EqualTo(0));
        Assert.That(damaged, Is.EqualTo(0)); Assert.That(died, Is.EqualTo(0));
    }

    [Test]
    public void CancellationKeepsReuseFenceUntilItsExactMainLoopCompletion()
    {
        EntityHealth health = CreateHealth("CancelFence", CombatFaction.Enemy, maxHealth: 10);
        System.Action<bool> canceled = null;
        long generation = health.Generation;
        health.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(_ => false, settled => canceled = settled);
        health.DamageFilter = (_, _, _, _) => 0;

        Assert.IsTrue(health.ApplyDamage(1, 7, CombatFaction.Player));
        Assert.That(canceled, Is.Not.Null);
        health.Initialize(20, 20); Assert.That(health.Generation, Is.EqualTo(generation));
        canceled(false); health.Initialize(20, 20); Assert.That(health.Generation, Is.EqualTo(generation));
        canceled(true); health.Initialize(20, 20); Assert.That(health.Generation, Is.EqualTo(generation + 1));
    }

    [Test]
    public void ThrowingCancelPreservesNonLethalAndZeroDamageSemanticsButRetainsTheReuseFence()
    {
        EntityHealth nonLethal = CreateHealth("CancelThrowNonLethal", CombatFaction.Enemy, maxHealth: 10);
        nonLethal.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(_ => false, _ => throw new System.InvalidOperationException("cancel"));
        nonLethal.DamageFilter = (_, _, _, _) => 3;
        Assert.DoesNotThrow(() => Assert.That(nonLethal.ApplyDamage(3, 7, CombatFaction.Player), Is.True));
        Assert.That(nonLethal.CurrentHealth, Is.EqualTo(7)); nonLethal.Initialize(20, 20); Assert.That(nonLethal.CurrentHealth, Is.EqualTo(7));

        EntityHealth zero = CreateHealth("CancelThrowZero", CombatFaction.Enemy, maxHealth: 10);
        zero.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(_ => false, _ => throw new System.InvalidOperationException("cancel"));
        zero.DamageFilter = (_, _, _, _) => 0;
        Assert.DoesNotThrow(() => Assert.That(zero.ApplyDamage(3, 7, CombatFaction.Player), Is.True));
        Assert.That(zero.CurrentHealth, Is.EqualTo(10)); zero.Initialize(20, 20); Assert.That(zero.CurrentHealth, Is.EqualTo(10));
    }

    [Test]
    public void ThrowingCommitIsContainedAsAnUncertainPendingDeathWithoutCanceling()
    {
        EntityHealth health = CreateHealth("CommitThrow", CombatFaction.Enemy, maxHealth: 10);
        int damaged = 0, died = 0, canceled = 0;
        health.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(_ => throw new System.InvalidOperationException("commit"), _ => canceled++);
        health.Damaged += (_, _, _) => damaged++; health.Died += (_, _) => died++;

        Assert.DoesNotThrow(() => Assert.That(health.ApplyDamage(10, 7, CombatFaction.Player), Is.True));
        Assert.IsTrue(health.IsPendingDeath); Assert.IsFalse(health.IsDead); Assert.That(health.CurrentHealth, Is.EqualTo(10));
        Assert.That(damaged, Is.EqualTo(0)); Assert.That(died, Is.EqualTo(0)); Assert.That(canceled, Is.EqualTo(0));
        health.Initialize(20, 20); Assert.That(health.CurrentHealth, Is.EqualTo(10));
    }

    [Test]
    public void NonDurableCompletionKeepsPendingAndIgnoresASecondCompletion()
    {
        EntityHealth health = CreateHealth("NonDurable", CombatFaction.Enemy, maxHealth: 10);
        System.Action<bool> completion = null; int died = 0;
        health.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(callback => { completion = callback; return true; }, _ => { });
        health.Died += (_, _) => died++;
        Assert.IsTrue(health.ApplyDamage(10, 7, CombatFaction.Player));
        completion(false); completion(true);
        Assert.IsTrue(health.IsPendingDeath); Assert.IsFalse(health.IsDead); Assert.That(died, Is.EqualTo(0));
    }

    [Test]
    public void FailedLethalCommitStaysPendingAndConsumesTheHit()
    {
        EntityHealth health = CreateHealth("CommitFailure", CombatFaction.Enemy, maxHealth: 10);
        int pending = 0;
        health.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(_ => false, _ => { });
        health.PendingDeathStarted += (_, _, _) => pending++;

        Assert.IsTrue(health.ApplyDamage(10, 7, CombatFaction.Player));
        Assert.That(pending, Is.EqualTo(1)); Assert.IsTrue(health.IsPendingDeath); Assert.IsFalse(health.IsDead);
        Assert.IsFalse(health.ApplyDamage(1, 7, CombatFaction.Player));
    }

    [Test]
    public void SetFromServer_ClampsWithoutRaisingEvents()
    {
        EntityHealth health = CreateHealth("ClientMirror", CombatFaction.Enemy, maxHealth: 10);
        health.Damaged += (_, _, _) => Assert.Fail("クライアント反映で Damaged が発火してはいけません。");
        health.Died += (_, _) => Assert.Fail("クライアント反映で Died が発火してはいけません。");

        health.SetFromServer(999, 20);
        Assert.AreEqual(20, health.MaxHealth);
        Assert.AreEqual(20, health.CurrentHealth);

        health.SetFromServer(-5, 20);
        Assert.AreEqual(0, health.CurrentHealth);
    }

    // -------------------------------------------------------------------------
    // 索敵
    // -------------------------------------------------------------------------

    [Test]
    public void FindNearestEntityId_ReturnsClosestEntityWithinRange()
    {
        int fartherId = RegisterEntity("FartherPlayer", new Vector3(3f, 0f, 0f));
        int nearestId = RegisterEntity("NearestPlayer", new Vector3(1f, 0f, 0f));
        int outsideId = RegisterEntity("OutsidePlayer", new Vector3(20f, 0f, 0f));
        var entityIds = new List<int> { fartherId, outsideId, nearestId };

        Assert.AreEqual(nearestId, InvokeFindNearestEntityId(Vector3.zero, 8f, entityIds));
    }

    [Test]
    public void FindNearestEntityId_SkipsDeadEntities()
    {
        int deadId = RegisterEntity("DeadPlayer", new Vector3(1f, 0f, 0f));
        int aliveId = RegisterEntity("AlivePlayer", new Vector3(4f, 0f, 0f));

        EntityHealth deadHealth = NetworkEntityManager.GetEntity(deadId).AddComponent<EntityHealth>();
        deadHealth.Initialize(10, 0);

        Assert.AreEqual(aliveId, InvokeFindNearestEntityId(Vector3.zero, 8f, new List<int> { deadId, aliveId }));
    }

    [Test]
    public void FindNearestEntityId_ReturnsMinusOneWhenNothingIsInRange()
    {
        int outsideId = RegisterEntity("OutsidePlayer", new Vector3(20f, 0f, 0f));

        Assert.AreEqual(-1, InvokeFindNearestEntityId(Vector3.zero, 8f, new List<int> { outsideId }));
    }

    [Test]
    public void CopyAttackablePlayerEntityIdsTo_IncludesActiveAndPlayerGhostOnly()
    {
        GatewayConnector connector = CreateGameObject("AttackableGatewayConnector").AddComponent<GatewayConnector>();
        var sessions = GetPrivateField<Dictionary<string, int>>(connector, "_sessionEntities");
        var prewarmed = GetPrivateField<HashSet<string>>(connector, "_prewarmedSessions");
        sessions.Add("active", 101);
        sessions.Add("prewarmed", 102);
        prewarmed.Add("prewarmed");
        connector.RegisterGhostEntity(201, GatewayConnector.PlayerPrefabKey);
        connector.RegisterGhostEntity(202, "Entity/Enemy");
        var destination = new List<int> { -1 };

        connector.CopyAttackablePlayerEntityIdsTo(destination);

        CollectionAssert.AreEquivalent(new[] { 101, 201 }, destination);
    }

    // -------------------------------------------------------------------------
    // 近接攻撃の当たり判定
    // -------------------------------------------------------------------------

    [Test]
    public void ConfigureDefersUntilTheNonLethalCancellationHasDrained()
    {
        EnemyDefinition original = CreateDefinition(attackRange: 2f, attackDamage: 7, meleeHalfAngleDeg: 60f);
        EnemyDefinition replacement = CreateDefinition(attackRange: 4f, attackDamage: 9, meleeHalfAngleDeg: 60f);
        MeleeEnemy enemy = CreateMeleeEnemy(original, Vector3.zero, Quaternion.identity);
        EntityHealth health = enemy.gameObject.AddComponent<EntityHealth>(); CombatIdentity.Ensure(enemy.gameObject, CombatFaction.Enemy); health.Initialize(10);
        SetPrivateField(enemy, "_health", health);
        System.Action<bool> canceled = null;
        health.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(_ => false, settled => canceled = settled);
        health.DamageFilter = (_, _, _, _) => 0;
        Assert.IsTrue(health.ApplyDamage(1, 7, CombatFaction.Player));

        enemy.Configure(replacement, null);
        Assert.AreSame(original, enemy.Definition);
        canceled(true);
        enemy.Configure(replacement, null);
        Assert.AreSame(replacement, enemy.Definition);
    }

    [Test]
    public void PendingDeathBlocksTheDirectEnemyAttackEntry()
    {
        EnemyDefinition definition = CreateDefinition(attackRange: 2f, attackDamage: 7, meleeHalfAngleDeg: 60f);
        MeleeEnemy enemy = CreateMeleeEnemy(definition, Vector3.zero, Quaternion.identity);
        EntityHealth enemyHealth = enemy.gameObject.AddComponent<EntityHealth>();
        CombatIdentity.Ensure(enemy.gameObject, CombatFaction.Enemy); enemyHealth.Initialize(10);
        SetPrivateField(enemy, "_health", enemyHealth);
        enemyHealth.DamageAdmission = (_, _, _, _) => new EntityHealthDamageAdmission(_ => false, _ => { });
        Assert.IsTrue(enemyHealth.ApplyDamage(10, 7, CombatFaction.Player));
        EntityHealth target = CreateHealth("PendingAttackTarget", CombatFaction.Player, maxHealth: 20);
        target.transform.position = new Vector3(0f, 0f, 1.5f);

        InvokeExecuteAttack(enemy, target.gameObject);
        Assert.That(target.CurrentHealth, Is.EqualTo(20));
    }

    [Test]
    public void MeleeAttack_AppliesDamageWhenTargetIsInFrontAndInRange()
    {
        EnemyDefinition definition = CreateDefinition(attackRange: 2f, attackDamage: 7, meleeHalfAngleDeg: 60f);
        MeleeEnemy enemy = CreateMeleeEnemy(definition, Vector3.zero, Quaternion.identity);
        EntityHealth target = CreateHealth("MeleeTarget", CombatFaction.Player, maxHealth: 20);
        target.transform.position = new Vector3(0f, 0f, 1.5f);

        InvokeExecuteAttack(enemy, target.gameObject);

        Assert.AreEqual(13, target.CurrentHealth);
    }

    [Test]
    public void MeleeAttack_MissesWhenTargetIsBehind()
    {
        EnemyDefinition definition = CreateDefinition(attackRange: 2f, attackDamage: 7, meleeHalfAngleDeg: 60f);
        MeleeEnemy enemy = CreateMeleeEnemy(definition, Vector3.zero, Quaternion.identity);
        EntityHealth target = CreateHealth("BehindTarget", CombatFaction.Player, maxHealth: 20);
        target.transform.position = new Vector3(0f, 0f, -1.5f);

        InvokeExecuteAttack(enemy, target.gameObject);

        Assert.AreEqual(20, target.CurrentHealth);
    }

    [Test]
    public void MeleeAttack_MissesWhenTargetIsBeyondRangeTolerance()
    {
        EnemyDefinition definition = CreateDefinition(attackRange: 2f, attackDamage: 7, meleeHalfAngleDeg: 60f);
        MeleeEnemy enemy = CreateMeleeEnemy(definition, Vector3.zero, Quaternion.identity);
        EntityHealth target = CreateHealth("FarTarget", CombatFaction.Player, maxHealth: 20);
        // 攻撃可能距離 2m + 猶予 0.5m を超えた位置。
        target.transform.position = new Vector3(0f, 0f, 3f);

        InvokeExecuteAttack(enemy, target.gameObject);

        Assert.AreEqual(20, target.CurrentHealth);
    }

    [Test]
    public void MeleeAttack_DoesNotDamageSameFactionTarget()
    {
        EnemyDefinition definition = CreateDefinition(attackRange: 2f, attackDamage: 7, meleeHalfAngleDeg: 60f);
        MeleeEnemy enemy = CreateMeleeEnemy(definition, Vector3.zero, Quaternion.identity);
        EntityHealth target = CreateHealth("AlliedEnemy", CombatFaction.Enemy, maxHealth: 20);
        target.transform.position = new Vector3(0f, 0f, 1.5f);

        InvokeExecuteAttack(enemy, target.gameObject);

        Assert.AreEqual(20, target.CurrentHealth);
    }

    // -------------------------------------------------------------------------
    // 定義アセット
    // -------------------------------------------------------------------------

    [Test]
    public void Definition_ClampsInconsistentRadiiAndIntervals()
    {
        EnemyDefinition definition = CreateDefinition(attackRange: 2f, attackDamage: 5, meleeHalfAngleDeg: 60f);
        SetPrivateField(definition, "detectionRadius", 20f);
        SetPrivateField(definition, "deaggroRadius", 5f);
        SetPrivateField(definition, "leashRadius", 1f);
        SetPrivateField(definition, "minRetargetIntervalSec", 4f);
        SetPrivateField(definition, "maxRetargetIntervalSec", 1f);

        Assert.AreEqual(20f, definition.DeaggroRadius, 0.0001f);
        Assert.AreEqual(20f, definition.LeashRadius, 0.0001f);
        Assert.AreEqual(4f, definition.MaxRetargetIntervalSec, 0.0001f);
    }

    [Test]
    public void EnemyPrefab_UsesRangedEnemyWithDefinition()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Enemy.prefab");
        Assert.IsNotNull(prefab);

        var enemy = prefab.GetComponent<RangedEnemy>();
        Assert.IsNotNull(enemy, "Enemy.prefab に RangedEnemy が付いていません。");

        EnemyDefinition definition = GetPrivateField<EnemyDefinition>(enemy, "definition");
        Assert.IsNotNull(definition, "Enemy.prefab の RangedEnemy に EnemyDefinition が設定されていません。");
        Assert.AreEqual("Entity/Enemy", definition.PrefabKey);
        Assert.AreEqual(EnemyAttackKind.Ranged, definition.AttackKind);
    }

    // -------------------------------------------------------------------------
    // スポーン範囲
    // -------------------------------------------------------------------------

    [Test]
    public void ResolveSpawnAreaFromGround_UsesLargestNonTriggerGroundBounds()
    {
        GameObject groundObject = CreateGameObject("Ground");
        groundObject.transform.position = new Vector3(10f, 0f, 0f);
        BoxCollider ground = groundObject.AddComponent<BoxCollider>();
        ground.size = new Vector3(12.5f, 0.1f, 12.5f);

        GameObject boundaryObject = CreateGameObject("Boundary");
        BoxCollider boundary = boundaryObject.AddComponent<BoxCollider>();
        boundary.size = new Vector3(1f, 4f, 20f);
        boundary.isTrigger = true;

        GameObject wallObject = CreateGameObject("LargeVerticalWall");
        wallObject.transform.position = new Vector3(-30f, 10f, 0f);
        BoxCollider wall = wallObject.AddComponent<BoxCollider>();
        wall.size = new Vector3(100f, 20f, 2f);

        NpcDirector director = CreateGameObject("NpcDirector").AddComponent<NpcDirector>();
        MethodInfo method = typeof(NpcDirector).GetMethod(
            "ResolveSpawnAreaFromGround",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        method.Invoke(director, null);

        Vector3 center = GetPrivateField<Vector3>(director, "spawnAreaCenter");
        float radius = GetPrivateField<float>(director, "spawnAreaRadius");
        Assert.AreEqual(10f, center.x, 0.0001f);
        Assert.AreEqual(ground.bounds.max.y + 1.5f, center.y, 0.0001f);
        Assert.AreEqual(0f, center.z, 0.0001f);
        Assert.AreEqual(5.75f, radius, 0.0001f);

        for (int i = 0; i < 16; i++)
        {
            float angle = i * Mathf.PI * 2f / 16f;
            Vector3 candidate = center + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * radius;
            Assert.That(candidate.x, Is.InRange(ground.bounds.min.x, ground.bounds.max.x));
            Assert.That(candidate.z, Is.InRange(ground.bounds.min.z, ground.bounds.max.z));
        }
    }

    [Test]
    public void ResolveSpawnAreaFromGround_PreservesSerializedFallbackWithoutGround()
    {
        NpcDirector director = CreateGameObject("FallbackNpcDirector").AddComponent<NpcDirector>();
        var fallbackCenter = new Vector3(2f, 3f, 4f);
        const float fallbackRadius = 7f;
        SetPrivateField(director, "spawnAreaCenter", fallbackCenter);
        SetPrivateField(director, "spawnAreaRadius", fallbackRadius);

        MethodInfo method = typeof(NpcDirector).GetMethod(
            "ResolveSpawnAreaFromGround",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        method.Invoke(director, null);

        Assert.AreEqual(fallbackCenter, GetPrivateField<Vector3>(director, "spawnAreaCenter"));
        Assert.AreEqual(fallbackRadius, GetPrivateField<float>(director, "spawnAreaRadius"));
    }

    // -------------------------------------------------------------------------
    // ヘルパー
    // -------------------------------------------------------------------------

    private int RegisterEntity(string name, Vector3 position)
    {
        GameObject obj = CreateGameObject(name);
        obj.transform.position = position;
        int entityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        _entityIds.Add(entityId);
        return entityId;
    }

    private EntityHealth CreateHealth(string name, CombatFaction faction, int maxHealth)
    {
        GameObject obj = CreateGameObject(name);
        CombatIdentity.Ensure(obj, faction);
        EntityHealth health = obj.AddComponent<EntityHealth>();
        health.Initialize(maxHealth);
        return health;
    }

    private EnemyDefinition CreateDefinition(float attackRange, int attackDamage, float meleeHalfAngleDeg)
    {
        var definition = ScriptableObject.CreateInstance<EnemyDefinition>();
        _createdAssets.Add(definition);
        SetPrivateField(definition, "attackRange", attackRange);
        SetPrivateField(definition, "attackDamage", attackDamage);
        SetPrivateField(definition, "meleeHalfAngleDeg", meleeHalfAngleDeg);
        return definition;
    }

    /// <summary>
    /// EditMode では Awake が走らないため、近接判定に必要な定義だけを注入したエネミーを組み立てます。
    /// </summary>
    private MeleeEnemy CreateMeleeEnemy(EnemyDefinition definition, Vector3 position, Quaternion rotation)
    {
        GameObject obj = CreateGameObject("MeleeEnemy");
        obj.transform.SetPositionAndRotation(position, rotation);
        obj.AddComponent<CapsuleCollider>();
        obj.AddComponent<PlayerMovement>();
        MeleeEnemy enemy = obj.AddComponent<MeleeEnemy>();
        SetPrivateField(enemy, "definition", definition);
        return enemy;
    }

    private static void InvokeExecuteAttack(EnemyBase enemy, GameObject target)
    {
        MethodInfo method = typeof(EnemyBase).GetMethod(
            "ExecuteAttack",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        method.Invoke(enemy, new object[] { target });
    }

    private static int InvokeFindNearestEntityId(Vector3 origin, float range, List<int> entityIds)
    {
        MethodInfo method = typeof(EnemyBase).GetMethod(
            "FindNearestEntityId",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.IsNotNull(method);
        return (int)method.Invoke(null, new object[] { origin, range, entityIds });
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

    /// <summary>
    /// 基底クラス（EnemyBase など）で宣言された private フィールドも辿れるように継承階層を遡ります。
    /// </summary>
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
