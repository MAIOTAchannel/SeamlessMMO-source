using System;
using System.IO;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

/// <summary>StarterTown 用の敵定義、ゲームプレイPrefab、Addressables、配置レイアウトを決定的に作成します。</summary>
public static class StarterTownEnemyCreatureBuilder
{
    public const string Root = "Assets/_Shared/EnemyCreatures/";
    public const string DefinitionRoot = Root + "Definitions/";
    public const string PrefabRoot = Root + "Prefabs/";
    public const string LayoutAssetPath = Root + "StarterTownEnemyFieldLayout.asset";
    public const string AudioRoot = "Assets/_Client/Art/EnemyCreatures/Audio/";
    public const string GroupName = "StarterTownEnemyCreatures";
    public const int DefaultZoneIntId = 21;

    private const string BasePrefabPath = "Assets/_Shared/Prefab/Enemy01.prefab";
    private const string BehaviorTemplatePath = "Assets/_Shared/Enemy/Definitions/Enemy01_Slime.asset";
    private const string AudioClipRoot = AudioRoot + "Clips/";

    private readonly struct CreatureSpec
    {
        public CreatureSpec(string name, string visualPath, string enemyId, string displayName, string key,
            int health, int experience, float respawn, float moveSpeed, float detection, float damage,
            float colliderRadius, float colliderHeight, Vector3 position, string label, float pitch)
        {
            Name = name;
            VisualPath = visualPath;
            EnemyId = enemyId;
            DisplayName = displayName;
            Key = key;
            Health = health;
            Experience = experience;
            Respawn = respawn;
            MoveSpeed = moveSpeed;
            Detection = detection;
            Damage = damage;
            ColliderRadius = colliderRadius;
            ColliderHeight = colliderHeight;
            Position = position;
            Label = label;
            Pitch = pitch;
        }

        public string Name { get; }
        public string VisualPath { get; }
        public string EnemyId { get; }
        public string DisplayName { get; }
        public string Key { get; }
        public int Health { get; }
        public int Experience { get; }
        public float Respawn { get; }
        public float MoveSpeed { get; }
        public float Detection { get; }
        public float Damage { get; }
        public float ColliderRadius { get; }
        public float ColliderHeight { get; }
        public Vector3 Position { get; }
        public string Label { get; }
        public float Pitch { get; }
        public string DefinitionPath => DefinitionRoot + Name + ".asset";
        public string PrefabPath => PrefabRoot + Name + ".prefab";
        public string AudioPath => AudioRoot + Name + "Audio.asset";
        public string AudioStem => Name.Replace("StarterTown", string.Empty);
    }

    private static readonly CreatureSpec[] Creatures =
    {
        new("StarterTownSlime", "Assets/_Client/Art/EnemyCreatures/Prefabs/Slime.prefab", "startertown_slime", "Slime", "Entity/StarterTownSlime",
            24, 12, 12f, 2.4f, 10f, 4f, .68f, 1.04f, new Vector3(15f, 15f, 35f), "east_meadow_slime", 1.45f),
        new("StarterTownHornRabbit", "Assets/_Client/Art/EnemyCreatures/Prefabs/HornRabbit.prefab", "startertown_horn_rabbit", "Horn Rabbit", "Entity/StarterTownHornRabbit",
            34, 18, 16f, 3.1f, 12f, 6f, .42f, .95f, new Vector3(-25f, 17.98f, -170f), "south_glade_horn_rabbit", 1.25f),
        new("StarterTownWildBoar", "Assets/_Client/Art/EnemyCreatures/Prefabs/WildBoar.prefab", "startertown_wild_boar", "Wild Boar", "Entity/StarterTownWildBoar",
            52, 26, 22f, 2.7f, 13f, 9f, .32056f, 1.3826f, new Vector3(-295f, 31.74f, 90f), "west_woodland_wild_boar", .78f),
    };

    [MenuItem("SeamlessMMO/Enemy Creatures/Configure StarterTown Enemies")]
    public static void ConfigureFromMenu() => ConfigureAssets(DefaultZoneIntId);

    /// <summary>対象ServerのzoneIntIdを明示して、StarterTown専用アセット群を生成します。</summary>
    public static void ConfigureAssets(int zoneIntId)
    {
        if (zoneIntId < 0)
            throw new ArgumentOutOfRangeException(nameof(zoneIntId));

        EnemyDefinition behaviorTemplate = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(BehaviorTemplatePath)
            ?? throw new InvalidOperationException($"Enemy definition template was not found: {BehaviorTemplatePath}");
        GameObject basePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BasePrefabPath)
            ?? throw new InvalidOperationException($"Enemy gameplay prefab template was not found: {BasePrefabPath}");

        var definitions = new EnemyDefinition[Creatures.Length];
        for (int index = 0; index < Creatures.Length; index++)
        {
            definitions[index] = CreateDefinition(Creatures[index], behaviorTemplate);
            AssetDatabase.SaveAssetIfDirty(definitions[index]);
        }

        for (int index = 0; index < Creatures.Length; index++)
        {
            EnemyCreatureAudioProfile audio = CreateAudioProfile(Creatures[index]);
            CreateGameplayPrefab(Creatures[index], definitions[index], audio, basePrefab);
        }

        ConfigureAddressables();
        CreateLayout(zoneIntId, definitions);
        AssetDatabase.Refresh();
    }

    private static EnemyDefinition CreateDefinition(CreatureSpec spec, EnemyDefinition template)
    {
        EnsureDirectory(spec.DefinitionPath);
        EnemyDefinition definition = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(spec.DefinitionPath);
        if (definition == null)
        {
            definition = ScriptableObject.CreateInstance<EnemyDefinition>();
            AssetDatabase.CreateAsset(definition, spec.DefinitionPath);
        }

        Set(definition, "enemyId", spec.EnemyId);
        Set(definition, "displayName", spec.DisplayName);
        Set(definition, "level", spec.Name == "StarterTownSlime" ? 1 : spec.Name == "StarterTownHornRabbit" ? 2 : 3);
        Set(definition, "prefabKey", spec.Key);
        Set(definition, "maxHealth", spec.Health);
        Set(definition, "experienceReward", spec.Experience);
        Set(definition, "respawnDelaySec", spec.Respawn);
        Set(definition, "moveSpeed", spec.MoveSpeed);
        Set(definition, "chaseSpeedMultiplier", 1.45f);
        Set(definition, "wanderRadius", 7f);
        Set(definition, "minRetargetIntervalSec", 1.5f);
        Set(definition, "maxRetargetIntervalSec", 4f);
        Set(definition, "arrivalDistance", .5f);
        Set(definition, "detectionRadius", spec.Detection);
        Set(definition, "deaggroRadius", spec.Detection + 6f);
        Set(definition, "leashRadius", spec.Detection + 12f);
        Set(definition, "attackKind", (int)EnemyAttackKind.Melee);
        Set(definition, "attackRange", spec.Name == "StarterTownWildBoar" ? 2.1f : 1.7f);
        Set(definition, "attackCooldownSec", spec.Name == "StarterTownWildBoar" ? 1.7f : 1.35f);
        Set(definition, "attackWindupSec", CombatAnimationTiming.AttackImpactSeconds);
        Set(definition, "attackRecoverySec", .1f);
        Set(definition, "attackDamage", Mathf.RoundToInt(spec.Damage));
        Set(definition, "meleeHalfAngleDeg", 70f);
        CopyReference(template, "behaviorGraph", definition, "behaviorGraph");
        return definition;
    }

    private static EnemyCreatureAudioProfile CreateAudioProfile(CreatureSpec spec)
    {
        EnsureDirectory(spec.AudioPath);
        EnemyCreatureAudioProfile profile = AssetDatabase.LoadAssetAtPath<EnemyCreatureAudioProfile>(spec.AudioPath);
        if (profile == null)
        {
            profile = ScriptableObject.CreateInstance<EnemyCreatureAudioProfile>();
            AssetDatabase.CreateAsset(profile, spec.AudioPath);
        }

        profile.Spawn = LoadCue(spec, "Spawn");
        profile.Attack = LoadCue(spec, "Attack");
        profile.Hurt = LoadCue(spec, "Hurt");
        profile.Death = LoadCue(spec, "Death");
        profile.SpawnVolume = .22f;
        profile.AttackVolume = .42f;
        profile.HurtVolume = .35f;
        profile.DeathVolume = .48f;
        profile.Pitch = spec.Pitch;
        EditorUtility.SetDirty(profile);
        AssetDatabase.SaveAssetIfDirty(profile);
        return profile;
    }

    private static AudioClip LoadCue(CreatureSpec spec, string eventName)
    {
        string path = AudioClipRoot + spec.AudioStem + eventName + ".wav";
        AudioImporter importer = AssetImporter.GetAtPath(path) as AudioImporter;
        if (importer == null)
            throw new InvalidOperationException($"StarterTown creature cue was not found: {path}");

        importer.forceToMono = true;
        AudioImporterSampleSettings settings = importer.defaultSampleSettings;
        settings.preloadAudioData = true;
        settings.loadType = AudioClipLoadType.DecompressOnLoad;
        settings.compressionFormat = AudioCompressionFormat.PCM;
        settings.sampleRateSetting = AudioSampleRateSetting.OverrideSampleRate;
        settings.sampleRateOverride = 24000;
        importer.defaultSampleSettings = settings;
        importer.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<AudioClip>(path)
            ?? throw new InvalidOperationException($"StarterTown creature cue could not be imported: {path}");
    }

    private static void CreateGameplayPrefab(CreatureSpec spec, EnemyDefinition definition,
        EnemyCreatureAudioProfile audioProfile, GameObject basePrefab)
    {
        EnsureDirectory(spec.PrefabPath);
        GameObject visualPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(spec.VisualPath)
            ?? throw new InvalidOperationException($"Enemy visual prefab was not found: {spec.VisualPath}");
        GameObject instance = PrefabUtility.InstantiatePrefab(basePrefab) as GameObject;
        if (instance == null)
            throw new InvalidOperationException($"Could not instantiate gameplay template: {BasePrefabPath}");
        try
        {
            instance.name = spec.Name;
            PrefabUtility.UnpackPrefabInstance(instance, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            foreach (Renderer renderer in instance.GetComponentsInChildren<Renderer>(true))
                if (renderer.transform == instance.transform)
                    UnityEngine.Object.DestroyImmediate(renderer);
            foreach (MeshFilter filter in instance.GetComponents<MeshFilter>())
                UnityEngine.Object.DestroyImmediate(filter);

            EnemyBase enemy = instance.GetComponent<EnemyBase>()
                ?? throw new InvalidOperationException("Gameplay template is missing EnemyBase.");
            Set(enemy, "definition", definition);
            if (instance.GetComponent<PlayerMovement>() == null)
                instance.AddComponent<PlayerMovement>();
            EntityHealth health = instance.GetComponent<EntityHealth>() ?? instance.AddComponent<EntityHealth>();
            Set(health, "maxHealth", definition.MaxHealth);
            Set(health, "currentHealth", -1);
            CombatIdentity identity = instance.GetComponent<CombatIdentity>() ?? instance.AddComponent<CombatIdentity>();
            identity.SetFaction(CombatFaction.Enemy);
            CapsuleCollider capsule = instance.GetComponent<CapsuleCollider>()
                ?? throw new InvalidOperationException("Gameplay template is missing CapsuleCollider.");
            capsule.radius = spec.ColliderRadius;
            capsule.height = Mathf.Max(spec.ColliderHeight, spec.ColliderRadius * 2f);
            capsule.center = new Vector3(0f, capsule.height * .5f, 0f);
            instance.transform.localScale = Vector3.one;

            GameObject visual = PrefabUtility.InstantiatePrefab(visualPrefab) as GameObject;
            if (visual == null)
                throw new InvalidOperationException($"Could not instantiate enemy visual: {spec.VisualPath}");
            visual.transform.SetParent(instance.transform, false);
            visual.name = "Visual";
            foreach (Collider collider in visual.GetComponentsInChildren<Collider>(true))
                UnityEngine.Object.DestroyImmediate(collider);

            EnemyCreaturePresentation presentation = instance.GetComponent<EnemyCreaturePresentation>()
                ?? instance.AddComponent<EnemyCreaturePresentation>();
            Set(presentation, "definition", definition);
            Set(presentation, "audioProfile", audioProfile);
            Animator animator = visual.GetComponentInChildren<Animator>(true)
                ?? throw new InvalidOperationException($"Enemy visual is missing Animator: {spec.VisualPath}");
            Set(presentation, "animator", animator);

            PrefabUtility.SaveAsPrefabAsset(instance, spec.PrefabPath);
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(instance);
        }
    }

    private static void ConfigureAddressables()
    {
        AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings
            ?? throw new InvalidOperationException("Addressables settings are unavailable.");
        AddressableAssetGroup group = settings.FindGroup(GroupName) ?? settings.CreateGroup(
            GroupName, false, false, false, null, typeof(BundledAssetGroupSchema), typeof(ContentUpdateGroupSchema));
        foreach (CreatureSpec spec in Creatures)
        {
            string guid = AssetDatabase.AssetPathToGUID(spec.PrefabPath);
            if (string.IsNullOrWhiteSpace(guid))
                throw new InvalidOperationException($"Could not resolve prefab GUID: {spec.PrefabPath}");
            AddressableAssetEntry entry = settings.CreateOrMoveEntry(guid, group);
            entry.address = spec.Key;
        }
        EditorUtility.SetDirty(settings);
        AssetDatabase.SaveAssetIfDirty(settings);
        EditorUtility.SetDirty(group);
        AssetDatabase.SaveAssetIfDirty(group);
        foreach (AddressableAssetGroupSchema schema in group.Schemas)
            AssetDatabase.SaveAssetIfDirty(schema);
    }

    private static void CreateLayout(int zoneIntId, EnemyDefinition[] definitions)
    {
        EnsureDirectory(LayoutAssetPath);
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(LayoutAssetPath);
        if (layout == null)
        {
            layout = ScriptableObject.CreateInstance<EnemyFieldLayout>();
            AssetDatabase.CreateAsset(layout, LayoutAssetPath);
        }

        var serialized = new SerializedObject(layout);
        SerializedProperty placements = serialized.FindProperty("placements");
        placements.arraySize = Creatures.Length;
        for (int index = 0; index < Creatures.Length; index++)
        {
            SerializedProperty placement = placements.GetArrayElementAtIndex(index);
            placement.FindPropertyRelative("zoneIntId").intValue = zoneIntId;
            placement.FindPropertyRelative("label").stringValue = Creatures[index].Label;
            placement.FindPropertyRelative("position").vector3Value = Creatures[index].Position;
            placement.FindPropertyRelative("definition").objectReferenceValue = definitions[index];
            placement.FindPropertyRelative("maxAlive").intValue = Creatures[index].Name == "StarterTownWildBoar" ? 2 : 3;
            placement.FindPropertyRelative("spawnRadius").floatValue = 7f;
        }
        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(layout);
        AssetDatabase.SaveAssetIfDirty(layout);
    }

    private static void Set(UnityEngine.Object target, string name, object value)
    {
        var serialized = new SerializedObject(target);
        SerializedProperty property = serialized.FindProperty(name)
            ?? throw new InvalidOperationException($"Serialized field '{name}' was not found on {target.GetType().Name}.");
        switch (value)
        {
            case string stringValue: property.stringValue = stringValue; break;
            case int intValue: property.intValue = intValue; break;
            case float floatValue: property.floatValue = floatValue; break;
            case UnityEngine.Object reference: property.objectReferenceValue = reference; break;
            default: throw new ArgumentException($"Unsupported value type: {value?.GetType().Name}", nameof(value));
        }
        serialized.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void CopyReference(UnityEngine.Object source, string sourceName, UnityEngine.Object target, string targetName)
    {
        SerializedProperty sourceProperty = new SerializedObject(source).FindProperty(sourceName);
        var targetSerialized = new SerializedObject(target);
        SerializedProperty targetProperty = targetSerialized.FindProperty(targetName);
        if (sourceProperty == null || targetProperty == null)
            throw new InvalidOperationException($"Could not copy reference {sourceName} -> {targetName}.");
        targetProperty.objectReferenceValue = sourceProperty.objectReferenceValue;
        targetSerialized.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void EnsureDirectory(string assetPath)
    {
        string path = Path.GetDirectoryName(assetPath);
        if (!string.IsNullOrWhiteSpace(path))
            Directory.CreateDirectory(path);
    }
}
