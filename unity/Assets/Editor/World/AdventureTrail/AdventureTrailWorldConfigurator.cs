using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Seamless.EditorTools;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// VS-00 の専用 adventure world を、原本 scene を変更せず決定的に生成します。
/// </summary>
public static class AdventureTrailWorldConfigurator
{
    public const string SourceClientScenePath = "Assets/_Client/Scenes/HauntedVillage.unity";
    public const string ClientScenePath = "Assets/_Client/Scenes/AdventureTrailWorld.unity";
    public const string VillageServerScenePath = "Assets/_Server/Scenes/AdventureTrailVillage.unity";
    public const string GrasslandServerScenePath = "Assets/_Server/Scenes/AdventureTrailGrassland.unity";
    public const string LayoutAssetPath = "Assets/_Shared/Adventure/AdventureWorldLayout.asset";
    public const string EnemyLayoutAssetPath = "Assets/_Shared/Adventure/AdventureTrailEnemyFieldLayout.asset";
    public const string GuardianDefinitionAssetPath = "Assets/_Shared/Enemy/Definitions/EnemyTrailGuardian.asset";
    public const string GuardianPrefabAssetPath = "Assets/_Shared/Prefab/TrailGuardian.prefab";
    public const string GuardianPrefabKey = "Entity/TrailGuardian";
    public const string BuildManifestAssetPath = AdventureTrailBuildSceneManifest.AssetPath;
    public static readonly string[] GeneratedScenePaths = { ClientScenePath, VillageServerScenePath, GrasslandServerScenePath };

    public static readonly Vector3 SeamPosition = new(152.96002f, 2.15008f, -110.49097f);
    public static readonly Vector3 GrassNodeBasePosition = new(152.96002f, 2.15008f, -104.49097f);
    public static readonly Vector3 RespawnPosition = new(152.96002f, 2.15008f, -116.49097f);
    public static readonly Vector3 GrasslandRespawnPosition = new(152.96002f, 2.15008f, -106.49097f);
    public static readonly Vector3 GuardianReservedPosition = new(152.96002f, 2.15008f, -60.49097f);

    private static readonly Vector3 RequesterPosition = new(62.96005f, 3.43249f, -159.49103f);
    // route-survey.json の連続経路上の clear point（spawn から西へ 5m）。
    private static readonly Vector3 CraftingStationPosition = new(57.96005f, 3.06657f, -158.49103f);
    private static readonly Vector3 FiberPosition = new(152.96002f, 2.15008f, -98.49097f);
    private static readonly Vector3 PracticeEnemyOnePosition = new(152.96002f, 2.15008f, -82.49097f);
    private static readonly Vector3 PracticeEnemyTwoPosition = new(152.96002f, 2.15008f, -72.49097f);

    // route survey の接続成分 (x=34.96..184.96, z=-250.49..49.51) を覆い、seam の Z 面で分割する。
    private static readonly Bounds VillageBounds = new(new Vector3(110f, 10f, -180.25f), new Vector3(150.1f, 40f, 140.6f));
    private static readonly Bounds GrasslandBounds = new(new Vector3(110f, 10f, -30.25f), new Vector3(150.1f, 40f, 160.6f));
    private static readonly Vector3 BoundarySize = new(150.1f, 40f, 2f);
    public static readonly Vector3 BoundaryCenter = new(VillageBounds.center.x, SeamPosition.y, SeamPosition.z);
    public static readonly float[] BoundaryCoverageSampleXs =
    {
        RequesterPosition.x,
        CraftingStationPosition.x,
        SeamPosition.x,
        VillageBounds.max.x - 0.1f,
    };

    [MenuItem("SeamlessMMO/World/Adventure Trail/Configure VS-00 World")]
    public static void ConfigureFromMenu() => ConfigureAll();

    [MenuItem("SeamlessMMO/World/Adventure Trail/Configure Coordinate Origins Only")]
    public static void ConfigureCoordinateOriginsOnly()
    {
        SceneSetup[] previousSetup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            ConfigureCoordinateOriginOnly(VillageServerScenePath, VillageBounds.center);
            ConfigureCoordinateOriginOnly(GrasslandServerScenePath, GrasslandBounds.center);
            AssetDatabase.SaveAssets();
        }
        finally
        {
            if (previousSetup.Length > 0)
                EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
        }
    }

    /// <summary>batchmode 用の入口です。</summary>
    public static void ConfigureAll()
    {
        if (!File.Exists(SourceClientScenePath))
            throw new FileNotFoundException("Adventure source client scene was not found.", SourceClientScenePath);

        SceneSetup[] previousSetup = EditorSceneManager.GetSceneManagerSetup();
        // 生成 scene は保存のたびに新規 object の local fileID が変わる。意味上同一なら以前のバイト列へ戻し、
        // EditMode の ConfigureAll がコミット済み scene に差分を出さないようにする。
        var previousScenes = GeneratedScenePaths.ToDictionary(path => path, SceneYamlCanonicalizer.ReadIfExists);
        try
        {
            AdventureWorldLayout layout = CreateLayoutAsset();
            // scene へ PPtr を書く前に asset を保存・再取得する。CreateAsset/serialized 更新と
            // ConvertScene が同じ editor tick に続く場合でも、scene YAML が一時 native object を
            // 指して load 時 null になることを許さない。
            EditorUtility.SetDirty(layout);
            AssetDatabase.SaveAssets();
            AssetDatabase.ImportAsset(LayoutAssetPath, ImportAssetOptions.ForceUpdate);
            layout = AssetDatabase.LoadAssetAtPath<AdventureWorldLayout>(LayoutAssetPath)
                ?? throw new InvalidOperationException("Authoritative AdventureWorldLayout asset could not be reloaded.");
            GameObject guardianPrefab = CreateGuardianPrefabAsset();
            ConfigureGuardianAddressable(guardianPrefab);
            EnemyDefinition guardian = CreateGuardianDefinitionAsset();
            EnemyFieldLayout enemyLayout = CreateEnemyLayoutAsset(guardian);
            AdventureTrailBuildSceneManifest buildManifest = CreateBuildSceneManifestAsset();
            CreateClientScene(layout);
            CreateServerScene(VillageServerScenePath, layout, enemyLayout,
                AdventureWorldLayout.VillageZoneName, AdventureWorldLayout.VillageZoneIntId, RespawnPosition, Vector3.forward);
            CreateServerScene(GrasslandServerScenePath, layout, enemyLayout,
                AdventureWorldLayout.GrasslandZoneName, AdventureWorldLayout.GrasslandZoneIntId, GrasslandRespawnPosition, Vector3.back);
            ConfigureBuildSceneLists(buildManifest);
            AssetDatabase.SaveAssets();
            foreach ((string path, byte[] previous) in previousScenes)
                SceneYamlCanonicalizer.RestoreIfEquivalent(path, previous);
            AssetDatabase.Refresh();
        }
        finally
        {
            // 呼出元の scene setup（loaded/active/dirty state）を必ず復元する。
            // batchmode では開始時に scene が一つも無いことがある。この場合に最後に開いた
            // AdventureTrail の scene を残すと、後続 EditMode の Physics.* がその Terrain を
            // ambient collider として拾ってしまうため、collider を持たない空 scene を明示的に
            // active scene とする。
            if (previousSetup.Any(setup => setup.isLoaded))
                EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            else
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            Physics.SyncTransforms();
        }
    }

    private static AdventureWorldLayout CreateLayoutAsset()
    {
        EnsureDirectoryForAsset(LayoutAssetPath);
        AdventureWorldLayout layout = AssetDatabase.LoadAssetAtPath<AdventureWorldLayout>(LayoutAssetPath);
        if (layout == null)
        {
            layout = ScriptableObject.CreateInstance<AdventureWorldLayout>();
            AssetDatabase.CreateAsset(layout, LayoutAssetPath);
        }

        var serialized = new SerializedObject(layout);
        SerializedProperty zones = serialized.FindProperty("zones");
        zones.arraySize = 2;
        ConfigureZone(zones.GetArrayElementAtIndex(0), AdventureWorldLayout.VillageZoneName,
            AdventureWorldLayout.VillageZoneIntId, VillageBounds, RespawnPosition);
        ConfigureZone(zones.GetArrayElementAtIndex(1), AdventureWorldLayout.GrasslandZoneName,
            AdventureWorldLayout.GrasslandZoneIntId, GrasslandBounds, GrasslandRespawnPosition);

        SerializedProperty nodes = serialized.FindProperty("nodes");
        nodes.arraySize = 4;
        ConfigureNode(nodes.GetArrayElementAtIndex(0), AdventureWorldLayout.RequesterNodeId,
            AdventureInteractionKind.QuestRequester, AdventureWorldLayout.VillageZoneName,
            RequesterPosition, 2f, AdventureWorldLayout.RequesterContentId);
        ConfigureNode(nodes.GetArrayElementAtIndex(1), AdventureWorldLayout.CraftingStationNodeId,
            AdventureInteractionKind.CraftingStation, AdventureWorldLayout.VillageZoneName,
            CraftingStationPosition, 2f, AdventureWorldLayout.CraftingStationContentId);
        ConfigureNode(nodes.GetArrayElementAtIndex(2), AdventureWorldLayout.IronOreNodeId,
            AdventureInteractionKind.GatheringPoint, AdventureWorldLayout.GrasslandZoneName,
            GrassNodeBasePosition, 2f, AdventureWorldLayout.IronOreContentId);
        ConfigureNode(nodes.GetArrayElementAtIndex(3), AdventureWorldLayout.FiberNodeId,
            AdventureInteractionKind.GatheringPoint, AdventureWorldLayout.GrasslandZoneName,
            FiberPosition, 2f, AdventureWorldLayout.FiberContentId);
        serialized.ApplyModifiedPropertiesWithoutUndo();

        IReadOnlyList<string> errors = layout.ValidateLayout();
        if (errors.Count != 0)
            throw new InvalidOperationException("AdventureWorldLayout validation failed: " + string.Join(" | ", errors));
        return layout;
    }

    private static EnemyDefinition CreateGuardianDefinitionAsset()
    {
        EnsureDirectoryForAsset(GuardianDefinitionAssetPath);
        EnemyDefinition guardian = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(GuardianDefinitionAssetPath);
        if (guardian == null)
        {
            guardian = ScriptableObject.CreateInstance<EnemyDefinition>();
            AssetDatabase.CreateAsset(guardian, GuardianDefinitionAssetPath);
        }

        EnemyDefinition template = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(
            "Assets/_Shared/Enemy/Definitions/Enemy03_Guardian.asset");
        if (template == null)
            throw new InvalidOperationException("Enemy03_Guardian definition is required as the guardian behavior graph template.");

        SetSerialized(guardian, "enemyId", TrailGuardianEnemy.EnemyId);
        SetSerialized(guardian, "displayName", "Trail Guardian");
        SetSerialized(guardian, "prefabKey", GuardianPrefabKey);
        SetSerialized(guardian, "maxHealth", 160);
        SetSerialized(guardian, "experienceReward", 30);
        SetSerialized(guardian, "respawnDelaySec", 30f);
        SetSerialized(guardian, "moveSpeed", 1.4f);
        SetSerialized(guardian, "chaseSpeedMultiplier", 1.2f);
        SetSerialized(guardian, "wanderRadius", 5f);
        SetSerialized(guardian, "minRetargetIntervalSec", 3f);
        SetSerialized(guardian, "maxRetargetIntervalSec", 6f);
        SetSerialized(guardian, "arrivalDistance", 0.6f);
        SetSerialized(guardian, "detectionRadius", 12f);
        SetSerialized(guardian, "deaggroRadius", 18f);
        SetSerialized(guardian, "leashRadius", 24f);
        SetSerialized(guardian, "attackRange", 2.6f);
        SetSerialized(guardian, "attackCooldownSec", 2.3f);
        SetSerialized(guardian, "attackRecoverySec", 1f);
        SetSerialized(guardian, "attackWindupSec", 1.2f);
        SetSerialized(guardian, "attackDamage", 18);
        SetSerialized(guardian, "meleeHalfAngleDeg", 50f);
        CopySerializedReference(template, "behaviorGraph", guardian, "behaviorGraph");
        return guardian;
    }

    private static GameObject CreateGuardianPrefabAsset()
    {
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(GuardianPrefabAssetPath);
        if (prefab != null)
            return prefab;
        GameObject template = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/_Shared/Prefab/Enemy03.prefab");
        if (template == null)
            throw new InvalidOperationException("Enemy03 prefab is required as the Trail Guardian visual template.");
        GameObject instance = (GameObject)PrefabUtility.InstantiatePrefab(template);
        try
        {
            instance.name = "TrailGuardian";
            // Variant の component removal override は Addressables runtime instantiate で
            // Enemy03 の MeleeEnemy を残す経路がある。visual/physics 共通部を standalone copy に
            // してから controller を置換し、EntityHealth.Died/outbox 購読を一意に保つ。
            PrefabUtility.UnpackPrefabInstance(instance, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            foreach (EnemyBase inheritedController in instance.GetComponents<EnemyBase>())
                UnityEngine.Object.DestroyImmediate(inheritedController);
            instance.AddComponent<TrailGuardianEnemy>();
            return PrefabUtility.SaveAsPrefabAsset(instance, GuardianPrefabAssetPath);
        }
        finally { UnityEngine.Object.DestroyImmediate(instance); }
    }

    private static void ConfigureGuardianAddressable(GameObject guardianPrefab)
    {
        AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
        if (settings == null || settings.DefaultGroup == null || guardianPrefab == null)
            throw new InvalidOperationException("Addressables settings/default group or TrailGuardian prefab is unavailable.");

        string guid = AssetDatabase.AssetPathToGUID(GuardianPrefabAssetPath);
        if (string.IsNullOrWhiteSpace(guid))
            throw new InvalidOperationException("TrailGuardian prefab GUID is unavailable.");

        AddressableAssetEntry entry = settings.FindAssetEntry(guid) ?? settings.CreateOrMoveEntry(guid, settings.DefaultGroup);
        entry.address = GuardianPrefabKey;
        EditorUtility.SetDirty(settings);
    }

    private static EnemyFieldLayout CreateEnemyLayoutAsset(EnemyDefinition guardian)
    {
        EnsureDirectoryForAsset(EnemyLayoutAssetPath);
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(EnemyLayoutAssetPath);
        if (layout == null)
        {
            layout = ScriptableObject.CreateInstance<EnemyFieldLayout>();
            AssetDatabase.CreateAsset(layout, EnemyLayoutAssetPath);
        }

        EnemyDefinition slime = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(
            "Assets/_Shared/Enemy/Definitions/Enemy01_Slime.asset");
        if (slime == null)
            throw new InvalidOperationException("Enemy01_Slime definition is required for the VS-00 practice field.");

        var serialized = new SerializedObject(layout);
        SerializedProperty placements = serialized.FindProperty("placements");
        placements.arraySize = 3;
        ConfigurePlacement(placements.GetArrayElementAtIndex(0), AdventureWorldLayout.GrasslandZoneIntId,
            "trail_practice_enemy01_a", PracticeEnemyOnePosition, slime);
        ConfigurePlacement(placements.GetArrayElementAtIndex(1), AdventureWorldLayout.GrasslandZoneIntId,
            "trail_practice_enemy01_b", PracticeEnemyTwoPosition, slime);
        ConfigurePlacement(placements.GetArrayElementAtIndex(2), AdventureWorldLayout.GrasslandZoneIntId,
            "trail_guardian", GuardianReservedPosition, guardian);
        serialized.ApplyModifiedPropertiesWithoutUndo();
        return layout;
    }

    private static AdventureTrailBuildSceneManifest CreateBuildSceneManifestAsset()
    {
        EnsureDirectoryForAsset(BuildManifestAssetPath);
        AdventureTrailBuildSceneManifest manifest = AssetDatabase.LoadAssetAtPath<AdventureTrailBuildSceneManifest>(BuildManifestAssetPath);
        if (manifest == null)
        {
            manifest = ScriptableObject.CreateInstance<AdventureTrailBuildSceneManifest>();
            AssetDatabase.CreateAsset(manifest, BuildManifestAssetPath);
        }

        manifest.ConfigureForEditor(
            new[] { ClientScenePath },
            new[] { VillageServerScenePath, GrasslandServerScenePath });
        // 再生成しても、新規チェックアウトのビルドで分割されるよう既定値を保つ。
        manifest.ConfigureStreamedClientScenesForEditor(new[] { ClientScenePath });
        EditorUtility.SetDirty(manifest);
        return manifest;
    }

    private static void CreateClientScene(AdventureWorldLayout layout)
    {
        ReplaceGeneratedAsset(SourceClientScenePath, ClientScenePath);
        Scene scene = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Single);
        ConfigureClientScene(scene, layout);
        SaveScene(scene, ClientScenePath);
    }

    private static void CreateServerScene(
        string outputPath,
        AdventureWorldLayout layout,
        EnemyFieldLayout enemyLayout,
        string zoneName,
        int zoneIntId,
        Vector3 zoneRespawnPosition,
        Vector3 transferDirection)
    {
        Scene scene = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Single);
        ClientToServerSceneConverter.ConvertScene(scene, default);
        ConfigureServerScene(scene, layout, enemyLayout, zoneName, zoneIntId, zoneRespawnPosition, transferDirection);
        SaveScene(scene, outputPath);
        AssertSavedServerLayout(outputPath, layout);
    }

    private static void ConfigureClientScene(Scene scene, AdventureWorldLayout layout)
    {
        Client client = FindInScene<Client>(scene).SingleOrDefault();
        if (client == null)
            throw new InvalidOperationException("Adventure client source must contain exactly one Client component.");
        SetSerialized(client, "initialZoneName", AdventureWorldLayout.VillageZoneName);

        PlayerSpawnPoint spawn = FindInScene<PlayerSpawnPoint>(scene).SingleOrDefault();
        if (spawn == null)
            throw new InvalidOperationException("Adventure client source must contain exactly one PlayerSpawnPoint.");
        spawn.transform.position = RespawnPosition;

        ConfigureSceneMarkers(scene, layout);
    }

    /// <summary>
    /// GatewayConnector の layout reference はAdventureModeのserver権威であるため、YAML文字列だけで
    /// 完了扱いにせず、保存直後にUnityが実際に解決できる object reference かを検証する。
    /// </summary>
    private static void AssertSavedServerLayout(string scenePath, AdventureWorldLayout expectedLayout)
    {
        Scene savedScene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
        GatewayConnector gateway = FindInScene<GatewayConnector>(savedScene).SingleOrDefault();
        if (gateway == null)
            throw new InvalidOperationException($"Generated server scene '{scenePath}' is missing GatewayConnector.");

        ZoneDrainController drain = FindInScene<ZoneDrainController>(savedScene).SingleOrDefault();
        if (drain == null || !drain.enabled || drain.gameObject != gateway.gameObject)
            throw new InvalidOperationException($"Generated server scene '{scenePath}' has invalid drain wiring.");

        var serialized = new SerializedObject(gateway);
        SerializedProperty layout = serialized.FindProperty("adventureWorldLayout");
        if (layout == null || layout.objectReferenceValue != expectedLayout)
            throw new InvalidOperationException(
                $"Generated server scene '{scenePath}' did not persist the authoritative AdventureWorldLayout reference.");
    }

    private static void ConfigureServerScene(
        Scene scene,
        AdventureWorldLayout layout,
        EnemyFieldLayout enemyLayout,
        string zoneName,
        int zoneIntId,
        Vector3 zoneRespawnPosition,
        Vector3 transferDirection)
    {
        Server server = FindInScene<Server>(scene).SingleOrDefault();
        GatewayConnector gateway = FindInScene<GatewayConnector>(scene).SingleOrDefault();
        ZoneManagerRegistrar registrar = FindInScene<ZoneManagerRegistrar>(scene).SingleOrDefault();
        ServerMovementSystem movement = FindInScene<ServerMovementSystem>(scene).SingleOrDefault();
        PlayerSpawnPoint spawn = FindInScene<PlayerSpawnPoint>(scene).SingleOrDefault();
        if (server == null || gateway == null || registrar == null || movement == null || spawn == null)
            throw new InvalidOperationException($"Converted server scene '{scene.path}' is missing an authoritative required component.");

        gateway.ConfigureAdventureWorldForEditor(layout, zoneIntId, zoneRespawnPosition, 3f);
        ConfigureCoordinateOrigin(server.gameObject, zoneName == AdventureWorldLayout.VillageZoneName
            ? VillageBounds.center : GrasslandBounds.center);
        AssertGatewayLayoutReference(gateway, layout, scene.path);
        SetSerialized(registrar, "zoneName", zoneName);
        // ConvertScene 後の server component は source scene 由来の serialized state を持つ。
        // layout ref は専用 scene の Zone 登録権威そのものなので、ApplyModifiedProperties だけに
        // 依存せず component/scene を明示的に dirty にして SaveScene で必ず永続化する。
        EditorUtility.SetDirty(gateway);
        EditorUtility.SetDirty(registrar);
        EditorSceneManager.MarkSceneDirty(scene);
        spawn.transform.position = zoneRespawnPosition;
        movement.AssignSpawnPointForEditor(spawn);

        RemoveForeignZoneMarkers(scene, zoneName);

        foreach (ZoneBoundaryTrigger boundary in FindInScene<ZoneBoundaryTrigger>(scene))
            UnityEngine.Object.DestroyImmediate(boundary.gameObject);
        foreach (EnemySpawner spawner in FindInScene<EnemySpawner>(scene))
            UnityEngine.Object.DestroyImmediate(spawner.gameObject);
        foreach (EnemyFieldDirector director in FindInScene<EnemyFieldDirector>(scene))
            UnityEngine.Object.DestroyImmediate(director);

        EnemyFieldDirector fieldDirector = server.gameObject.AddComponent<EnemyFieldDirector>();
        fieldDirector.ConfigureLayoutForEditor(enemyLayout);
        EditorUtility.SetDirty(fieldDirector);
        CreateBoundary(scene, zoneName == AdventureWorldLayout.VillageZoneName
            ? AdventureWorldLayout.GrasslandZoneName
            : AdventureWorldLayout.VillageZoneName, transferDirection);
    }

    private static void AssertGatewayLayoutReference(GatewayConnector gateway, AdventureWorldLayout expectedLayout, string scenePath)
    {
        var serialized = new SerializedObject(gateway);
        SerializedProperty property = serialized.FindProperty("adventureWorldLayout");
        if (property == null || property.objectReferenceValue != expectedLayout)
            throw new InvalidOperationException(
                $"Server scene '{scenePath}' did not accept the authoritative AdventureWorldLayout reference.");

        if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(expectedLayout, out string guid, out long localFileId) ||
            string.IsNullOrEmpty(guid) || localFileId <= 0)
            throw new InvalidOperationException("Authoritative AdventureWorldLayout has no valid asset GUID/local file ID.");
    }

    private static void ConfigureCoordinateOriginOnly(string scenePath, Vector3 worldCenter)
    {
        Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
        Server server = FindInScene<Server>(scene).SingleOrDefault()
            ?? throw new InvalidOperationException($"Server scene '{scenePath}' does not contain Server.");
        ConfigureCoordinateOrigin(server.gameObject, worldCenter);
        EditorSceneManager.MarkSceneDirty(scene);
        if (!EditorSceneManager.SaveScene(scene))
            throw new InvalidOperationException($"Could not save coordinate origin for '{scenePath}'.");
    }

    private static void ConfigureCoordinateOrigin(GameObject serverObject, Vector3 worldCenter)
    {
        ServerZoneCoordinateOrigin origin = serverObject.GetComponent<ServerZoneCoordinateOrigin>();
        if (origin == null)
            origin = serverObject.AddComponent<ServerZoneCoordinateOrigin>();
        // Keep Y in the scene's established gravity/fall frame; X/Z are the horizontal zone origin.
        origin.ConfigureForEditor(worldCenter.x, 0d, worldCenter.z);
        EditorUtility.SetDirty(origin);
    }

    private static void ConfigureSceneMarkers(Scene scene, AdventureWorldLayout layout)
    {
        foreach (AdventureTrailNodeMarker marker in FindInScene<AdventureTrailNodeMarker>(scene))
            UnityEngine.Object.DestroyImmediate(marker.gameObject);
        foreach (GameObject root in scene.GetRootGameObjects().Where(root => root.name == "AdventureTrail_GuardianReserved" || root.name == "AdventureTrail_Sign_DisplayOnly"))
            UnityEngine.Object.DestroyImmediate(root);

        CreateNodeMarker(scene, layout, AdventureWorldLayout.RequesterNodeId, RequesterPosition,
            AdventureWorldLayout.RequesterContentId, "q_trail_guardian");
        CreateNodeMarker(scene, layout, AdventureWorldLayout.CraftingStationNodeId, CraftingStationPosition);
        CreateNodeMarker(scene, layout, AdventureWorldLayout.IronOreNodeId, GrassNodeBasePosition);
        CreateNodeMarker(scene, layout, AdventureWorldLayout.FiberNodeId, FiberPosition);

        var sign = new GameObject("AdventureTrail_Sign_DisplayOnly");
        SceneManager.MoveGameObjectToScene(sign, scene);
        sign.transform.position = RequesterPosition + new Vector3(2f, 0f, 0f);
        AdventureTrailQuestSignPresenter signPresenter = sign.AddComponent<AdventureTrailQuestSignPresenter>();
        signPresenter.ConfigureForEditor(AdventureWorldLayout.RequesterNodeId);
        EditorUtility.SetDirty(signPresenter);

        var guardian = new GameObject("AdventureTrail_GuardianReserved");
        SceneManager.MoveGameObjectToScene(guardian, scene);
        guardian.transform.position = GuardianReservedPosition;
    }

    private static void RemoveForeignZoneMarkers(Scene scene, string zoneName)
    {
        foreach (AdventureTrailNodeMarker marker in FindInScene<AdventureTrailNodeMarker>(scene))
        {
            if (marker.Layout != null && marker.Layout.TryGetNode(marker.NodeId, out AdventureWorldLayout.NodeDefinition node) &&
                !string.Equals(node.ZoneName, zoneName, StringComparison.Ordinal))
            {
                UnityEngine.Object.DestroyImmediate(marker.gameObject);
            }
        }

        bool village = string.Equals(zoneName, AdventureWorldLayout.VillageZoneName, StringComparison.Ordinal);
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            if ((!village && root.name == "AdventureTrail_Sign_DisplayOnly") ||
                (village && root.name == "AdventureTrail_GuardianReserved"))
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }
    }

    private static void CreateNodeMarker(Scene scene, AdventureWorldLayout layout, string nodeId, Vector3 position, params string[] questIds)
    {
        var markerObject = new GameObject($"AdventureTrail_Node_{nodeId}");
        SceneManager.MoveGameObjectToScene(markerObject, scene);
        markerObject.transform.position = position;
        AdventureTrailNodeMarker marker = markerObject.AddComponent<AdventureTrailNodeMarker>();
        marker.ConfigureForEditor(layout, nodeId, questIds);
        EditorUtility.SetDirty(marker);
    }

    private static void CreateBoundary(Scene scene, string targetZoneName, Vector3 transferDirection)
    {
        var boundaryObject = new GameObject("AdventureTrail_ZoneBoundary");
        SceneManager.MoveGameObjectToScene(boundaryObject, scene);
        boundaryObject.transform.position = BoundaryCenter;
        BoxCollider collider = boundaryObject.AddComponent<BoxCollider>();
        collider.isTrigger = true;
        collider.size = BoundarySize;
        ZoneBoundaryTrigger boundary = boundaryObject.AddComponent<ZoneBoundaryTrigger>();
        SetSerialized(boundary, "targetZoneName", targetZoneName);
        SetSerialized(boundary, "transferExitDirection", transferDirection);
        SetSerialized(boundary, "minExitDistance", 0.05f);
    }

    private static void ConfigureBuildSceneLists(AdventureTrailBuildSceneManifest manifest)
    {
        BuildSettingsStore.Data settings = BuildSettingsStore.Load();
        settings.clientScenes.paths = new List<string>(manifest.ClientScenePaths);
        settings.clientScenes.enabled = new List<bool> { true };
        settings.serverScenes.paths = new List<string>(manifest.ServerScenePaths);
        settings.serverScenes.enabled = new List<bool> { true, true };
        settings.Normalize();
        BuildSettingsStore.Save(settings);
    }

    private static void ConfigureZone(SerializedProperty zone, string name, int id, Bounds bounds, Vector3 respawn)
    {
        zone.FindPropertyRelative("zoneName").stringValue = name;
        zone.FindPropertyRelative("zoneIntId").intValue = id;
        zone.FindPropertyRelative("bounds").boundsValue = bounds;
        zone.FindPropertyRelative("respawnAnchor").vector3Value = respawn;
    }

    private static void ConfigureNode(SerializedProperty node, string id, AdventureInteractionKind kind,
        string zoneName, Vector3 position, float radius, string contentId)
    {
        node.FindPropertyRelative("nodeId").stringValue = id;
        node.FindPropertyRelative("interactionKind").enumValueIndex = (int)kind;
        node.FindPropertyRelative("zoneName").stringValue = zoneName;
        node.FindPropertyRelative("worldPosition").vector3Value = position;
        node.FindPropertyRelative("radius").floatValue = radius;
        node.FindPropertyRelative("contentId").stringValue = contentId;
    }

    private static void ConfigurePlacement(SerializedProperty placement, int zoneIntId, string label,
        Vector3 position, EnemyDefinition definition)
    {
        placement.FindPropertyRelative("zoneIntId").intValue = zoneIntId;
        placement.FindPropertyRelative("label").stringValue = label;
        placement.FindPropertyRelative("position").vector3Value = position;
        placement.FindPropertyRelative("definition").objectReferenceValue = definition;
        placement.FindPropertyRelative("maxAlive").intValue = 1;
        placement.FindPropertyRelative("spawnRadius").floatValue = 0f;
    }

    private static void SetSerialized(UnityEngine.Object target, string name, object value)
    {
        var serialized = new SerializedObject(target);
        SerializedProperty property = serialized.FindProperty(name);
        if (property == null)
            throw new InvalidOperationException($"Serialized field '{name}' was not found on {target.GetType().Name}.");
        switch (value)
        {
            case string stringValue:
                property.stringValue = stringValue;
                break;
            case int intValue:
                property.intValue = intValue;
                break;
            case float floatValue:
                property.floatValue = floatValue;
                break;
            case Vector3 vectorValue:
                property.vector3Value = vectorValue;
                break;
            case UnityEngine.Object reference:
                property.objectReferenceValue = reference;
                break;
            default:
                throw new ArgumentException($"Unsupported serialized value type {value?.GetType().Name}.", nameof(value));
        }
        serialized.ApplyModifiedPropertiesWithoutUndo();
    }

    /// <summary>
    /// Editor assembly が個別の runtime package 型へ直接依存しないよう、既存assetの
    /// object reference をシリアライズ済みフィールドとして複製します。
    /// </summary>
    private static void CopySerializedReference(
        UnityEngine.Object source,
        string sourceName,
        UnityEngine.Object target,
        string targetName)
    {
        SerializedProperty sourceProperty = new SerializedObject(source).FindProperty(sourceName);
        var targetSerialized = new SerializedObject(target);
        SerializedProperty targetProperty = targetSerialized.FindProperty(targetName);
        if (sourceProperty == null || targetProperty == null)
            throw new InvalidOperationException($"Serialized reference copy failed: {sourceName} -> {targetName}.");
        targetProperty.objectReferenceValue = sourceProperty.objectReferenceValue;
        targetSerialized.ApplyModifiedPropertiesWithoutUndo();
    }

    private static void ReplaceGeneratedAsset(string sourcePath, string destinationPath)
    {
        EnsureDirectoryForAsset(destinationPath);
        if (AssetDatabase.LoadMainAssetAtPath(destinationPath) == null)
        {
            if (!AssetDatabase.CopyAsset(sourcePath, destinationPath))
                throw new InvalidOperationException($"Could not copy '{sourcePath}' to '{destinationPath}'.");
            return;
        }

        // 出力 scene の .meta/GUID を維持し、scene内の参照 hash が再生成ごとに変わらないようにする。
        FileUtil.ReplaceFile(ToAbsolutePath(sourcePath), ToAbsolutePath(destinationPath));
        AssetDatabase.ImportAsset(destinationPath, ImportAssetOptions.ForceUpdate);
    }

    private static void SaveScene(Scene scene, string path)
    {
        if (!EditorSceneManager.SaveScene(scene, path, true))
            throw new InvalidOperationException($"Could not save generated scene '{path}'.");
    }

    private static void EnsureDirectoryForAsset(string assetPath)
    {
        string absoluteDirectory = Path.Combine(Directory.GetCurrentDirectory(), Path.GetDirectoryName(assetPath) ?? string.Empty);
        Directory.CreateDirectory(absoluteDirectory);
    }

    private static string ToAbsolutePath(string assetPath)
        => Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), assetPath));

    private static List<T> FindInScene<T>(Scene scene) where T : Component
        => scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<T>(true)).ToList();
}
