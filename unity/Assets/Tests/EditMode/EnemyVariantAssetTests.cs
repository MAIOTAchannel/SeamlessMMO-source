using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine.AddressableAssets;
using UnityEngine.TestTools;
using UnityEngine;

/// <summary>
/// エネミー 01〜03（ガント 35〜37 番）のアセット構成が、仕様どおりに配線されていることを検証するテスト。
/// プレハブ・定義アセット・Addressables キーの三点がずれると実行時にしか気付けないため、ここで固定する。
/// </summary>
[TestFixture]
public class EnemyVariantAssetTests
{
    private const string PrefabRoot = "Assets/_Shared/Prefab/";
    private const string DefinitionRoot = "Assets/_Shared/Enemy/Definitions/";

    private static readonly object[] VariantCases =
    {
        // プレハブ名, 定義アセット名, Addressables キー, 近接かどうか, 最大 HP
        new object[] { "Enemy01", "Enemy01_Slime", "Entity/Enemy01", true, 20 },
        new object[] { "Enemy02", "Enemy02_Archer", "Entity/Enemy02", false, 25 },
        new object[] { "Enemy03", "Enemy03_Guardian", "Entity/Enemy03", true, 80 },
    };

    [TestCaseSource(nameof(VariantCases))]
    public void Variant_PrefabDefinitionAndAddressKeyAreConsistent(
        string prefabName,
        string definitionName,
        string addressableKey,
        bool isMelee,
        int maxHealth)
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabRoot + prefabName + ".prefab");
        Assert.IsNotNull(prefab, $"{prefabName}.prefab が見つかりません。");

        var enemy = prefab.GetComponent<EnemyBase>();
        Assert.IsNotNull(enemy, $"{prefabName} に EnemyBase 派生が付いていません。");
        Assert.AreEqual(
            isMelee,
            enemy is MeleeEnemy,
            $"{prefabName} の攻撃実装が仕様と一致しません。");

        EnemyDefinition definition = GetPrivateField<EnemyDefinition>(enemy, "definition");
        Assert.IsNotNull(definition, $"{prefabName} に EnemyDefinition が設定されていません。");

        EnemyDefinition expected =
            AssetDatabase.LoadAssetAtPath<EnemyDefinition>(DefinitionRoot + definitionName + ".asset");
        Assert.IsNotNull(expected, $"{definitionName}.asset が見つかりません。");
        Assert.AreSame(expected, definition, $"{prefabName} が想定と違う定義を参照しています。");

        Assert.AreEqual(addressableKey, definition.PrefabKey);
        Assert.AreEqual(maxHealth, definition.MaxHealth);
        Assert.AreEqual(1, definition.Level, "既存敵は明示設定されるまで定義上の既定Lv.1で表示する。");
        Assert.AreEqual(
            isMelee ? EnemyAttackKind.Melee : EnemyAttackKind.Ranged,
            definition.AttackKind);

        // サーバー権威の移動と、投射物の命中判定に必要な最低限のコンポーネント。
        Assert.IsNotNull(prefab.GetComponent<PlayerMovement>(), $"{prefabName} に PlayerMovement がありません。");
        Assert.IsNotNull(prefab.GetComponent<Collider>(), $"{prefabName} に Collider がありません。");

        var identity = prefab.GetComponent<CombatIdentity>();
        Assert.IsNotNull(identity, $"{prefabName} に CombatIdentity がありません。");
        Assert.AreEqual(CombatFaction.Enemy, identity.Faction);
    }

    [TestCaseSource(nameof(VariantCases))]
    public void Variant_IsRegisteredInAddressables(
        string prefabName,
        string definitionName,
        string addressableKey,
        bool isMelee,
        int maxHealth)
    {
        AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
        Assert.IsNotNull(settings, "Addressables の設定が見つかりません。");

        string guid = AssetDatabase.AssetPathToGUID(PrefabRoot + prefabName + ".prefab");
        Assert.IsFalse(string.IsNullOrEmpty(guid), $"{prefabName}.prefab の GUID を解決できません。");

        AddressableAssetEntry entry = settings.FindAssetEntry(guid);
        Assert.IsNotNull(entry, $"{prefabName}.prefab が Addressables に登録されていません。");
        Assert.AreEqual(addressableKey, entry.address);
    }

    [Test]
    public void TrailGuardian_DedicatedAddressablePrefabInstantiatesItsOwnController()
    {
        const string guardianPrefabPath = PrefabRoot + "TrailGuardian.prefab";
        const string guardianDefinitionPath = DefinitionRoot + "EnemyTrailGuardian.asset";
        const string guardianAddress = "Entity/TrailGuardian";
        EnemyDefinition guardian = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(guardianDefinitionPath);
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(guardianPrefabPath);
        Assert.IsNotNull(guardian);
        Assert.IsNotNull(prefab);
        Assert.AreEqual(PrefabAssetType.Regular, PrefabUtility.GetPrefabAssetType(prefab),
            "guardian は Enemy03 variant ではなく standalone prefab とし、基底 MeleeEnemy を継承しない。");
        Assert.AreEqual(guardianAddress, guardian.PrefabKey);

        AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
        Assert.IsNotNull(settings);
        AddressableAssetEntry entry = settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(guardianPrefabPath));
        Assert.IsNotNull(entry);
        Assert.AreEqual(guardianAddress, entry.address);

        GameObject instance = null;
        try
        {
            instance = PrefabUtility.InstantiatePrefab(prefab) as GameObject;
            Assert.IsNotNull(instance, "専用 guardian prefab は runtime scene に instantiate できる必要がある。");
            Assert.IsTrue(instance.scene.IsValid());
            TrailGuardianEnemy controller = instance.GetComponent<TrailGuardianEnemy>();
            Assert.IsNotNull(controller);
            EnemyBase[] enemyControllers = instance.GetComponents<EnemyBase>();
            Assert.That(enemyControllers, Has.Length.EqualTo(1),
                "guardian の EntityHealth death/outbox 購読は専用 controller 一つだけでなければならない。");
            Assert.AreSame(controller, enemyControllers[0]);
            Assert.AreSame(controller, instance.GetComponent<EnemyBase>());
            Assert.That(instance.GetComponents<EntityHealth>(), Has.Length.EqualTo(1));
            Assert.False(controller.TryBuildTelegraphSnapshot(out _),
                "新規 instantiate は専用 telegraph state を持つが、前世代の action を引き継がない。");
            Assert.AreSame(controller, EnemySpawner.EnsureEnemyController(instance, guardian));
        }
        finally
        {
            if (instance != null)
                Object.DestroyImmediate(instance);
        }
    }

    [TestCase("Assets/_Shared/EnemyCreatures/Prefabs/StarterTownSlime.prefab", "Entity/StarterTownSlime", true)]
    [TestCase("Assets/_Shared/EnemyCreatures/Prefabs/StarterTownSlime.prefab", "Entity/StarterTownSlime", false)]
    [TestCase(PrefabRoot + "TrailGuardian.prefab", "Entity/TrailGuardian", true)]
    public void EnemyNameplate_UsesPrefabDefinitionAndAuthoritativeHealth(string prefabPath, string address, bool healthArrivesBeforeSpawn)
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
        Assert.IsNotNull(prefab);
        EnemyDefinition definition = prefab.GetComponent<EnemyCreaturePresentation>()?.Definition
            ?? prefab.GetComponent<EnemyBase>()?.Definition;
        Assert.IsNotNull(definition);

        const int entityId = 980101;
        var host = new GameObject("NameplateTest");
        GameObject enemy = null;
        var previousInstantiate = NetworkEntitySpawner.EditorInstantiateOverride;
        try
        {
            FrostWorldOverlayPresenter.ResetForTests();
            host.AddComponent<ClientZoneCoordinateFrame>();
            var entitySystem = host.AddComponent<ClientEntitySystem>();
            var combatSystem = host.AddComponent<ClientCombatSystem>();
            var overlay = host.AddComponent<FrostWorldOverlayPresenter>();
            var camera = host.AddComponent<Camera>();
            var healthPacket = new EntityHealthPacket { EntityId = entityId, CurrentHealth = 5, MaxHealth = 20 };
            MethodInfo receiveHealth = typeof(ClientCombatSystem).GetMethod(
                "OnEntityHealthReceived", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(receiveHealth);

            NetworkEntitySpawner.EditorInstantiateOverride = (key, position, rotation, parent, tracked, owner) =>
            {
                Assert.That(key, Is.EqualTo(address));
                enemy = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
                return Task.FromResult(enemy);
            };

            if (healthArrivesBeforeSpawn)
                receiveHealth.Invoke(combatSystem, new object[] { healthPacket });
            entitySystem.OnSpawnEntityReceived(new SpawnEntityPacket { EntityId = entityId, EntityType = address });
            Assert.IsNotNull(enemy);
            Assert.That(NetworkEntityManager.GetEntity(entityId), Is.SameAs(enemy));
            if (!healthArrivesBeforeSpawn)
                receiveHealth.Invoke(combatSystem, new object[] { healthPacket });

            MethodInfo updateNameplates = typeof(FrostWorldOverlayPresenter).GetMethod(
                "UpdateNameplates", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(updateNameplates);
            updateNameplates.Invoke(overlay, new object[] { camera, new Rect(0, 0, 1280, 720), true });
            var candidates = GetPrivateField<List<FrostNameplateCandidate>>(overlay, "_candidateBuffer");
            List<FrostNameplateDisplay> visible = FrostNameplatePool.SelectVisible(candidates);
            Assert.That(visible, Has.Count.EqualTo(1));
            Assert.That(visible[0].Key, Is.EqualTo(enemy.GetInstanceID()));
            Assert.That(visible[0].Title, Is.EqualTo($"{definition.DisplayName}  Lv.{definition.Level}"));
            Assert.That(visible[0].HpRatio, Is.EqualTo(0.25f).Within(0.0001f));
        }
        finally
        {
            NetworkEntitySpawner.EditorInstantiateOverride = previousInstantiate;
            NetworkEntityManager.RemoveEntity(entityId, recycle: false);
            FrostWorldOverlayPresenter.ResetForTests();
            if (enemy != null) Object.DestroyImmediate(enemy);
            Object.DestroyImmediate(host);
        }
    }

    [UnityTest]
    public System.Collections.IEnumerator TrailGuardian_AddressablesRuntimeLoadAndInstantiate_ProvidesDedicatedController()
    {
        const string guardianAddress = "Entity/TrailGuardian";
        var load = Addressables.LoadAssetAsync<GameObject>(guardianAddress);
        yield return load;
        Assert.IsNotNull(load.Result, "runtime Addressables load が guardian key を解決できません。");
        Assert.IsNotNull(load.Result.GetComponent<TrailGuardianEnemy>());

        var instantiate = Addressables.InstantiateAsync(guardianAddress);
        yield return instantiate;
        GameObject instance = instantiate.Result;
        try
        {
            Assert.IsNotNull(instance);
            TrailGuardianEnemy controller = instance.GetComponent<TrailGuardianEnemy>();
            Assert.IsNotNull(controller);
            Assert.That(instance.GetComponents<EnemyBase>(), Has.Length.EqualTo(1),
                "Addressables runtime instantiate 後にも EnemyBase 派生は guardian 専用の一つだけである。");
            Assert.AreSame(controller, instance.GetComponent<EnemyBase>());
            Assert.That(instance.GetComponents<EntityHealth>(), Has.Length.EqualTo(1));
            Assert.False(controller.TryBuildTelegraphSnapshot(out _));
        }
        finally
        {
            if (instantiate.IsValid())
                Addressables.ReleaseInstance(instantiate);
            if (load.IsValid())
                Addressables.Release(load);
        }
    }

    /// <summary>
    /// 3 種が「硬さ」と「距離の詰め方」で実際に差別化されていることを、代表値の大小関係で確認します。
    /// 数値そのものではなく役割の関係だけを固定し、41 番でのバランス調整を妨げないようにしています。
    /// </summary>
    [Test]
    public void Variants_AreDifferentiatedByRoles()
    {
        EnemyDefinition slime = LoadDefinition("Enemy01_Slime");
        EnemyDefinition archer = LoadDefinition("Enemy02_Archer");
        EnemyDefinition guardian = LoadDefinition("Enemy03_Guardian");

        // ガーディアンが最も硬く、スライムが最も柔らかい。
        Assert.Greater(guardian.MaxHealth, archer.MaxHealth);
        Assert.Greater(archer.MaxHealth, slime.MaxHealth);

        // スライムが最も速く、ガーディアンが最も遅い。
        Assert.Greater(slime.MoveSpeed, archer.MoveSpeed);
        Assert.Greater(archer.MoveSpeed, guardian.MoveSpeed);

        // アーチャーだけが遠距離から攻撃できる。
        Assert.Greater(archer.AttackRange, slime.AttackRange);
        Assert.Greater(archer.AttackRange, guardian.AttackRange);
        Assert.Greater(archer.DetectionRadius, guardian.DetectionRadius);

        // ガーディアンは遅くて硬い代わりに一撃が重い。
        Assert.Greater(guardian.AttackDamage, archer.AttackDamage);
        Assert.Greater(guardian.AttackWindupSec, slime.AttackWindupSec);

        // すべての定義で索敵 <= 追跡打ち切り <= リーシュ の順序が保たれている。
        foreach (EnemyDefinition definition in new[] { slime, archer, guardian })
        {
            Assert.Greater(definition.ExperienceReward, 0, definition.EnemyId);
            Assert.LessOrEqual(definition.DetectionRadius, definition.DeaggroRadius, definition.EnemyId);
            Assert.LessOrEqual(definition.DeaggroRadius, definition.LeashRadius, definition.EnemyId);
            Assert.LessOrEqual(definition.MinRetargetIntervalSec, definition.MaxRetargetIntervalSec, definition.EnemyId);
        }
    }

    private static EnemyDefinition LoadDefinition(string definitionName)
    {
        var definition = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(DefinitionRoot + definitionName + ".asset");
        Assert.IsNotNull(definition, $"{definitionName}.asset が見つかりません。");
        return definition;
    }

    private static T GetPrivateField<T>(object target, string fieldName)
    {
        System.Type type = target.GetType();
        while (type != null)
        {
            FieldInfo field = type.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null)
                return (T)field.GetValue(target);
            type = type.BaseType;
        }

        Assert.Fail($"{target.GetType().Name} に {fieldName} が見つかりません。");
        return default;
    }
}
