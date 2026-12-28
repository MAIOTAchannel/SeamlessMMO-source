using NUnit.Framework;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;

/// <summary>StarterTownの敵モデルを表示専用Prefabのまま登録しないためのアセット配線検証です。</summary>
public sealed class StarterTownEnemyCreatureAssetTests
{
    private static readonly (string Name, string Key, string EnemyId)[] Cases =
    {
        ("StarterTownSlime", "Entity/StarterTownSlime", "startertown_slime"),
        ("StarterTownHornRabbit", "Entity/StarterTownHornRabbit", "startertown_horn_rabbit"),
        ("StarterTownWildBoar", "Entity/StarterTownWildBoar", "startertown_wild_boar"),
    };

    [Test]
    public void GameplayPrefabs_DefinitionsAndAddressablesAreConnected()
    {
        AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
        Assert.That(settings, Is.Not.Null);
        Assert.That(settings.FindGroup(StarterTownEnemyCreatureBuilder.GroupName), Is.Not.Null);

        foreach ((string name, string key, string enemyId) in Cases)
        {
            EnemyDefinition definition = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(
                StarterTownEnemyCreatureBuilder.DefinitionRoot + name + ".asset");
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(
                StarterTownEnemyCreatureBuilder.PrefabRoot + name + ".prefab");
            Assert.That(definition, Is.Not.Null, name + " definition");
            Assert.That(prefab, Is.Not.Null, name + " prefab");
            Assert.That(definition.EnemyId, Is.EqualTo(enemyId));
            Assert.That(definition.PrefabKey, Is.EqualTo(key));
            Assert.That(definition.AttackKind, Is.EqualTo(EnemyAttackKind.Melee));
            Assert.That(definition.AttackWindupSec, Is.EqualTo(CombatAnimationTiming.AttackImpactSeconds));

            Assert.That(prefab.GetComponent<PlayerMovement>(), Is.Not.Null, name + " requires PlayerMovement before EnemySpawner grounds it.");
            Assert.That(prefab.GetComponent<Collider>(), Is.Not.Null, name + " collider");
            Assert.That(prefab.GetComponentsInChildren<Collider>(true), Has.Length.EqualTo(1), name + " visual colliders must not obstruct gameplay movement.");
            Assert.That(prefab.GetComponent<EntityHealth>(), Is.Not.Null, name + " health");
            Assert.That(prefab.GetComponent<CombatIdentity>()?.Faction, Is.EqualTo(CombatFaction.Enemy), name + " faction");
            Assert.That(prefab.GetComponents<EnemyBase>(), Has.Length.EqualTo(1), name + " controller count");

            EnemyCreaturePresentation presentation = prefab.GetComponent<EnemyCreaturePresentation>();
            Assert.That(presentation, Is.Not.Null, name + " presentation");
            Assert.That(presentation.Definition, Is.SameAs(definition), name + " nameplate definition");
            Assert.That(prefab.GetComponentInChildren<Animator>(true), Is.Not.Null, name + " animator");
            EnemyCreatureAudioProfile audio = AssetDatabase.LoadAssetAtPath<EnemyCreatureAudioProfile>(
                StarterTownEnemyCreatureBuilder.AudioRoot + name + "Audio.asset");
            Assert.That(audio?.Spawn, Is.Not.Null, name + " spawn cue");
            Assert.That(audio?.Attack, Is.Not.Null, name + " attack cue");
            Assert.That(audio?.Hurt, Is.Not.Null, name + " hurt cue");
            Assert.That(audio?.Death, Is.Not.Null, name + " death cue");

            string guid = AssetDatabase.AssetPathToGUID(StarterTownEnemyCreatureBuilder.PrefabRoot + name + ".prefab");
            AddressableAssetEntry entry = settings.FindAssetEntry(guid);
            Assert.That(entry, Is.Not.Null, name + " addressable entry");
            Assert.That(entry.address, Is.EqualTo(key));
            Assert.That(entry.parentGroup.Name, Is.EqualTo(StarterTownEnemyCreatureBuilder.GroupName));
        }
    }

    [Test]
    public void FieldLayout_UsesAllThreeDefinitionsAndTerrainSafeScatterRadius()
    {
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(
            StarterTownEnemyCreatureBuilder.LayoutAssetPath);
        Assert.That(layout, Is.Not.Null);
        Assert.That(layout.Placements, Has.Count.EqualTo(Cases.Length));

        foreach (EnemyFieldLayout.SpawnerPlacement placement in layout.Placements)
        {
            Assert.That(placement.definition, Is.Not.Null, placement.label);
            int expectedMaxAlive = placement.definition.EnemyId == "startertown_wild_boar" ? 2 : 3;
            Assert.That(placement.maxAlive, Is.EqualTo(expectedMaxAlive), placement.label);
            Assert.That(placement.spawnRadius, Is.EqualTo(7f), placement.label);
            Assert.That(placement.definition.EnemyId, Does.StartWith("startertown_"), placement.label);
        }
    }
}
