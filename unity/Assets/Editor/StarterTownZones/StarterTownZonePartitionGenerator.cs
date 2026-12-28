using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Seamless.EditorTools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Stage 2 の StarterTown server scene を、client scene を正本として決定的に分割生成します。
/// これは catalog/build settings を変更しません。Stage 2 の出力は draft launch profile
/// として記録し、実際の有効化は Stage 3 の原子的な移行で行います。
/// </summary>
public static class StarterTownZonePartitionGenerator
{
    public const string ClientScenePath = "Assets/_Client/Scenes/StarterTown/StarterTown.unity";
    public const string LegacyServerScenePath = "Assets/_Server/Scenes/StarterTown.unity";
    public const string OutputDirectory = "Assets/_Server/Scenes/StarterTownZones";
    public const string ReportPath = OutputDirectory + "/startertown-zone-partition-report.json";
    public const string DraftLaunchProfilePath = OutputDirectory + "/startertown-zone-stage2-draft.json";
    public const float ColliderHaloMeters = 30f;
    public const float BoundaryThicknessMeters = 4f;
    public const float BoundaryHeightMeters = 240f;

    private const string SourceEnemyLayoutPath = "Assets/_Shared/EnemyCreatures/StarterTownEnemyFieldLayout.asset";
    private const string BackupProjectRelativeDirectory = "../outputs/startertown-zone-stage2-20260929/generated-backups";

    private static readonly ZoneDefinition[] Zones =
    {
        new("StarterTown", 21, -255f, -10f, -100f, 650f, new Vector3(-34f, 15.1903086f, 33f)),
        new("StarterTownWest", 22, -550f, -255f, -600f, 650f, new Vector3(-295f, 32.76586f, 90f)),
        new("StarterTownEast", 23, -10f, 550f, -600f, 650f, new Vector3(15f, 16.02765f, 35f)),
        new("StarterTownSouth", 24, -255f, -10f, -600f, -100f, new Vector3(-25f, 19.0096989f, -170f)),
    };

    /// <summary>4区画の不変な Stage 2 manifest。境界は下限を含み上限を含みません。</summary>
    public static IReadOnlyList<ZoneDefinition> Manifest => Zones;

    [MenuItem("SeamlessMMO/StarterTown Zones/Generate Stage 2 Server Scenes")]
    public static void GenerateAll()
    {
        if (File.Exists(ToAbsolutePath(StarterTownZoneStage3Installer.InstallationManifestPath)))
            throw new InvalidOperationException("Stage 3 installation is active. Restore Stage 3 before regenerating Stage 2 scenes.");
        EnsureNotPlaying();
        EnsureNoDirtyScenes();
        string manifestError = ValidateManifest();
        if (!string.IsNullOrEmpty(manifestError))
            throw new InvalidOperationException(manifestError);
        EnsureSourceScenesExist();

        SceneSetup[] previousSetup = EditorSceneManager.GetSceneManagerSetup();
        string backupStamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
        var report = new PartitionReport
        {
            generator = nameof(StarterTownZonePartitionGenerator),
            colliderHaloMeters = ColliderHaloMeters,
            sourceClientSceneSha256 = ComputeAssetSha256(ClientScenePath),
            sourceLegacyServerSceneSha256 = ComputeAssetSha256(LegacyServerScenePath),
            sourceEnemyLayoutSha256 = ComputeAssetSha256(SourceEnemyLayoutPath),
            zones = new List<ZoneReport>(),
        };

        try
        {
            foreach (ZoneDefinition zone in Zones)
                report.zones.Add(GenerateZone(zone, backupStamp));

            report.boundaries = CreateBoundaryDefinitions().Select(boundary => boundary.ToReport()).ToList();
            report.draft = CollectDraftManifest();
            BackupIfPresent(DraftLaunchProfilePath, backupStamp);
            EnsureDirectoryForAsset(DraftLaunchProfilePath);
            File.WriteAllText(ToAbsolutePath(DraftLaunchProfilePath), JsonUtility.ToJson(report.draft, true));
            AssetDatabase.ImportAsset(DraftLaunchProfilePath, ImportAssetOptions.ForceUpdate);
            report.validationErrors = ValidateGeneratedOutput();
            if (report.validationErrors.Count != 0)
                throw new InvalidOperationException("Generated StarterTown zones failed validation: " + string.Join(" | ", report.validationErrors));
            AssertSourceHashesUnchanged(report);

            BackupIfPresent(ReportPath, backupStamp);
            EnsureDirectoryForAsset(ReportPath);
            File.WriteAllText(ToAbsolutePath(ReportPath), JsonUtility.ToJson(report, true));
            AssetDatabase.ImportAsset(ReportPath, ImportAssetOptions.ForceUpdate);
            Debug.Log($"[StarterTownZonePartition] Generated {Zones.Length} server scenes. Report: {ReportPath}");
        }
        finally
        {
            EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
        }
    }

    /// <summary>manifest の穴、重複、ID 重複、境界定義を検査します。空文字列は有効です。</summary>
    public static string ValidateManifest()
    {
        if (Zones.Length != 4)
            return "Stage 2 requires exactly four zones.";
        if (Zones.Select(zone => zone.ZoneName).Distinct(StringComparer.Ordinal).Count() != Zones.Length)
            return "Zone names must be unique.";
        if (Zones.Select(zone => zone.ZoneIntId).Distinct().Count() != Zones.Length)
            return "Zone ids must be unique.";
        if (Zones.Any(zone => zone.MinX >= zone.MaxX || zone.MinZ >= zone.MaxZ))
            return "Every zone must have positive X and Z extent.";
        if (Zones.Any(zone => zone.Origin != Vector3.zero))
            return "Stage 2 requires a zero coordinate origin for every zone.";

        const float minX = -550f;
        const float maxX = 550f;
        const float minZ = -600f;
        const float maxZ = 650f;
        const float step = 5f;
        for (float x = minX; x < maxX; x += step)
        for (float z = minZ; z < maxZ; z += step)
        {
            int owners = Zones.Count(zone => zone.Contains(new Vector2(x + 0.5f * step, z + 0.5f * step)));
            if (owners != 1)
                return $"Manifest does not tile ({x}, {z}); owners={owners}.";
        }

        if (CreateBoundaryDefinitions().Count != 10)
            return "Stage 2 requires two directed boundary triggers for each of five adjacent pairs.";
        return string.Empty;
    }

    /// <summary>Collider の world bounds を halo 付きの zone bounds と比較する純粋な分類です。</summary>
    public static bool ShouldRetainStaticCollider(Collider collider, ZoneDefinition zone, float haloMeters = ColliderHaloMeters)
    {
        if (collider == null)
            return false;
        if (collider is TerrainCollider)
            return true;
        return IntersectsPlanar(collider.bounds, zone, haloMeters);
    }

    /// <summary>world-bounds 比較用。root pivot は判定に使いません。</summary>
    public static bool IntersectsPlanar(Bounds worldBounds, ZoneDefinition zone, float haloMeters = ColliderHaloMeters)
    {
        if (haloMeters < 0f)
            throw new ArgumentOutOfRangeException(nameof(haloMeters));
        return worldBounds.max.x >= zone.MinX - haloMeters &&
               worldBounds.min.x <= zone.MaxX + haloMeters &&
               worldBounds.max.z >= zone.MinZ - haloMeters &&
               worldBounds.min.z <= zone.MaxZ + haloMeters;
    }

    /// <summary>5 隣接組を両方向へ展開した、Stage 2 の 10 trigger 定義です。</summary>
    public static IReadOnlyList<BoundaryDefinition> CreateBoundaryDefinitions()
    {
        return new[]
        {
            // Horizontal endpoints stop at vertical trigger faces. Vertical segments meet the
            // logical Z=-100 seam so diagonals cannot slip through either three-way junction.
            // Different targets only touch at faces; they have no positive-area XZ overlap.
            Boundary("StarterTown", "StarterTownWest", new Vector3(-255f, 100f, 275f), new Vector3(BoundaryThicknessMeters, 400f, 750f), Vector3.left),
            Boundary("StarterTownWest", "StarterTown", new Vector3(-255f, 100f, 275f), new Vector3(BoundaryThicknessMeters, 400f, 750f), Vector3.right),
            Boundary("StarterTown", "StarterTownEast", new Vector3(-10f, 100f, 275f), new Vector3(BoundaryThicknessMeters, 400f, 750f), Vector3.right),
            Boundary("StarterTownEast", "StarterTown", new Vector3(-10f, 100f, 275f), new Vector3(BoundaryThicknessMeters, 400f, 750f), Vector3.left),
            Boundary("StarterTown", "StarterTownSouth", new Vector3(-132.5f, 100f, -100f), new Vector3(241f, 400f, BoundaryThicknessMeters), Vector3.back),
            Boundary("StarterTownSouth", "StarterTown", new Vector3(-132.5f, 100f, -100f), new Vector3(241f, 400f, BoundaryThicknessMeters), Vector3.forward),
            Boundary("StarterTownSouth", "StarterTownWest", new Vector3(-255f, 100f, -350f), new Vector3(BoundaryThicknessMeters, 400f, 500f), Vector3.left),
            Boundary("StarterTownWest", "StarterTownSouth", new Vector3(-255f, 100f, -350f), new Vector3(BoundaryThicknessMeters, 400f, 500f), Vector3.right),
            Boundary("StarterTownSouth", "StarterTownEast", new Vector3(-10f, 100f, -350f), new Vector3(BoundaryThicknessMeters, 400f, 500f), Vector3.right),
            Boundary("StarterTownEast", "StarterTownSouth", new Vector3(-10f, 100f, -350f), new Vector3(BoundaryThicknessMeters, 400f, 500f), Vector3.left),
        };
    }

    private static ZoneReport GenerateZone(ZoneDefinition zone, string backupStamp)
    {
        string scenePath = zone.ScenePath;
        ReplaceGeneratedSceneFromClient(scenePath, backupStamp);
        BackupIfPresent(zone.LayoutPath, backupStamp);

        Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
        try
        {
            ClientToServerSceneConverter.ConvertScene(scene, default);
            StripExcludedRoots(scene);
            int terrainColliderCount = FindInScene<TerrainCollider>(scene).Count;
            int removedEnvironmentColliders = PartitionEnvironmentColliders(scene, zone);
            PruneEmptyPresentationObjects(scene);
            EnemyFieldLayout layout = CreateZoneEnemyLayout(zone);
            ConfigureAuthoritativeComponents(scene, zone, layout);
            CreateSceneBoundaries(scene, zone);
            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene))
                throw new IOException($"Could not save generated zone scene '{scenePath}'.");
            AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceUpdate);
            return new ZoneReport
            {
                zoneName = zone.ZoneName,
                zoneIntId = zone.ZoneIntId,
                scenePath = scenePath,
                layoutPath = zone.LayoutPath,
                sceneSha256 = ComputeAssetSha256(scenePath),
                layoutSha256 = ComputeAssetSha256(zone.LayoutPath),
                retainedTerrainColliderCount = terrainColliderCount,
                removedEnvironmentColliderCount = removedEnvironmentColliders,
                retainedEnvironmentColliderCount = FindInScene<Collider>(scene).Count(collider => collider is TerrainCollider || !HasDynamicBody(collider)),
                boundaryCount = CreateBoundaryDefinitions().Count(boundary => boundary.SourceZoneName == zone.ZoneName),
                terrainDataAssetPaths = FindInScene<TerrainCollider>(scene).Select(collider => collider.terrainData == null
                    ? string.Empty : AssetDatabase.GetAssetPath(collider.terrainData)).OrderBy(path => path, StringComparer.Ordinal).ToList(),
                retainedColliderHierarchyPaths = FindInScene<Collider>(scene).Select(collider => GetHierarchyPath(collider.transform))
                    .OrderBy(path => path, StringComparer.Ordinal).ToList(),
            };
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.CloseScene(scene, true);
        }
    }

    private static void ConfigureAuthoritativeComponents(Scene scene, ZoneDefinition zone, EnemyFieldLayout layout)
    {
        Server server = FindInScene<Server>(scene).SingleOrDefault()
            ?? throw new InvalidOperationException($"Converted scene '{scene.path}' does not have exactly one Server.");
        GatewayConnector gateway = FindInScene<GatewayConnector>(scene).SingleOrDefault()
            ?? throw new InvalidOperationException($"Converted scene '{scene.path}' does not have exactly one GatewayConnector.");
        ZoneManagerRegistrar registrar = FindInScene<ZoneManagerRegistrar>(scene).SingleOrDefault()
            ?? throw new InvalidOperationException($"Converted scene '{scene.path}' does not have exactly one ZoneManagerRegistrar.");
        ServerMovementSystem movement = FindInScene<ServerMovementSystem>(scene).SingleOrDefault()
            ?? throw new InvalidOperationException($"Converted scene '{scene.path}' does not have exactly one ServerMovementSystem.");
        PlayerSpawnPoint spawn = FindInScene<PlayerSpawnPoint>(scene).SingleOrDefault()
            ?? throw new InvalidOperationException($"Converted scene '{scene.path}' does not have exactly one PlayerSpawnPoint.");

        spawn.transform.position = zone.SafeSpawnPosition;
        movement.AssignSpawnPointForEditor(spawn);
        SetSerialized(gateway, "zoneIntId", zone.ZoneIntId);
        SetSerialized(gateway, "playerRespawnPosition", spawn.Position);
        SetSerialized(registrar, "zoneName", zone.ZoneName);

        ServerZoneCoordinateOrigin origin = server.GetComponent<ServerZoneCoordinateOrigin>() ?? server.gameObject.AddComponent<ServerZoneCoordinateOrigin>();
        origin.ConfigureForEditor(0d, 0d, 0d);

        foreach (EnemyFieldDirector existing in FindInScene<EnemyFieldDirector>(scene))
            UnityEngine.Object.DestroyImmediate(existing);
        EnemyFieldDirector director = server.gameObject.AddComponent<EnemyFieldDirector>();
        director.ConfigureLayoutForEditor(layout);

        EditorUtility.SetDirty(server);
        EditorUtility.SetDirty(gateway);
        EditorUtility.SetDirty(registrar);
        EditorUtility.SetDirty(movement);
        EditorUtility.SetDirty(spawn);
        EditorUtility.SetDirty(origin);
        EditorUtility.SetDirty(director);
    }

    private static EnemyFieldLayout CreateZoneEnemyLayout(ZoneDefinition zone)
    {
        EnemyFieldLayout source = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(SourceEnemyLayoutPath)
            ?? throw new InvalidOperationException($"Required source enemy layout is missing: {SourceEnemyLayoutPath}");
        EnsureDirectoryForAsset(zone.LayoutPath);
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(zone.LayoutPath);
        if (layout == null)
        {
            layout = ScriptableObject.CreateInstance<EnemyFieldLayout>();
            AssetDatabase.CreateAsset(layout, zone.LayoutPath);
        }

        string expectedLabel = ExpectedEnemySourceLabel(zone);
        EnemyFieldLayout.SpawnerPlacement[] matching = string.IsNullOrEmpty(expectedLabel)
            ? Array.Empty<EnemyFieldLayout.SpawnerPlacement>()
            : source.Placements.Where(placement => placement != null && placement.label == expectedLabel).ToArray();
        if (!string.IsNullOrEmpty(expectedLabel) && (matching.Length != 1 || matching[0].definition == null))
            throw new InvalidOperationException($"Source enemy layout must contain exactly one valid '{expectedLabel}' placement for {zone.ZoneName}.");
        EnemyFieldLayout.SpawnerPlacement sourcePlacement = matching.SingleOrDefault();
        var serialized = new SerializedObject(layout);
        SerializedProperty placements = serialized.FindProperty("placements");
        if (sourcePlacement == null)
        {
            placements.arraySize = 0; // Town has an explicit empty layout and suppresses legacy fallback.
        }
        else
        {
            placements.arraySize = 1;
            SerializedProperty placement = placements.GetArrayElementAtIndex(0);
            placement.FindPropertyRelative("zoneIntId").intValue = zone.ZoneIntId;
            placement.FindPropertyRelative("label").stringValue = sourcePlacement.label;
            placement.FindPropertyRelative("position").vector3Value = sourcePlacement.position;
            placement.FindPropertyRelative("definition").objectReferenceValue = sourcePlacement.definition;
            placement.FindPropertyRelative("maxAlive").intValue = sourcePlacement.maxAlive;
            placement.FindPropertyRelative("spawnRadius").floatValue = sourcePlacement.spawnRadius;
        }
        serialized.ApplyModifiedPropertiesWithoutUndo();
        EditorUtility.SetDirty(layout);
        AssetDatabase.SaveAssetIfDirty(layout);
        return layout;
    }

    private static int PartitionEnvironmentColliders(Scene scene, ZoneDefinition zone)
    {
        int removed = 0;
        foreach (Collider collider in FindInScene<Collider>(scene).ToArray())
        {
            if (collider == null || collider is TerrainCollider)
                continue;
            if (HasDynamicBody(collider))
                throw new InvalidOperationException($"Unexpected dynamic collider survived client conversion: {GetHierarchyPath(collider.transform)}. " +
                    "Stage 2 only partitions environment colliders and will not duplicate a dynamic object.");
            if (ShouldRetainStaticCollider(collider, zone))
                continue;
            UnityEngine.Object.DestroyImmediate(collider);
            removed++;
        }
        return removed;
    }

    private static void StripExcludedRoots(Scene scene)
    {
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            bool keepTerrain = root.GetComponentsInChildren<TerrainCollider>(true).Length > 0;
            bool containsServer = root.GetComponentsInChildren<Component>(true).Any(component => component != null &&
                component.GetType().Assembly.GetName().Name == "Seamless.Server");
            bool excluded = root.CompareTag("EditorOnly") || root.name == "28_Player_Scale_Reference_EDITOR_ONLY" ||
                            (!root.activeSelf && !keepTerrain && !containsServer);
            if (excluded)
                UnityEngine.Object.DestroyImmediate(root);
        }
    }

    private static void PruneEmptyPresentationObjects(Scene scene)
    {
        Transform[] transforms = scene.GetRootGameObjects()
            .SelectMany(root => root.GetComponentsInChildren<Transform>(true))
            .OrderByDescending(transform => GetHierarchyPath(transform).Count(character => character == '/'))
            .ToArray();
        foreach (Transform transform in transforms)
        {
            if (transform == null || transform.childCount != 0)
                continue;
            Component[] components = transform.GetComponents<Component>();
            if (components.All(component => component is Transform))
                UnityEngine.Object.DestroyImmediate(transform.gameObject);
        }
    }

    private static void CreateSceneBoundaries(Scene scene, ZoneDefinition zone)
    {
        foreach (ZoneBoundaryTrigger existing in FindInScene<ZoneBoundaryTrigger>(scene))
            UnityEngine.Object.DestroyImmediate(existing.gameObject);
        foreach (BoundaryDefinition definition in CreateBoundaryDefinitions().Where(boundary => boundary.SourceZoneName == zone.ZoneName))
        {
            var boundaryObject = new GameObject($"StarterTownZoneBoundary_{definition.TargetZoneName}");
            SceneManager.MoveGameObjectToScene(boundaryObject, scene);
            boundaryObject.transform.position = definition.Center;
            BoxCollider box = boundaryObject.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = definition.Size;
            ZoneBoundaryTrigger trigger = boundaryObject.AddComponent<ZoneBoundaryTrigger>();
            SetSerialized(trigger, "targetZoneName", definition.TargetZoneName);
            SetSerialized(trigger, "transferExitDirection", definition.TransferExitDirection);
            SetSerialized(trigger, "allowNpcTransfer", false);
            SetSerialized(trigger, "minExitDistance", 0.05f);
        }
    }

    private static List<string> ValidateGeneratedOutput()
    {
        var errors = new List<string>();
        foreach (ZoneDefinition zone in Zones)
        {
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(zone.ScenePath) == null)
            {
                errors.Add($"Missing generated scene: {zone.ScenePath}");
                continue;
            }
            if (AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(zone.LayoutPath) == null)
                errors.Add($"Missing generated layout: {zone.LayoutPath}");
        }
        if (errors.Count != 0)
            return errors;

        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            foreach (ZoneDefinition zone in Zones)
            {
                Scene scene = EditorSceneManager.OpenScene(zone.ScenePath, OpenSceneMode.Single);
                try
                {
                    GatewayConnector gateway = FindInScene<GatewayConnector>(scene).SingleOrDefault();
                    ZoneManagerRegistrar registrar = FindInScene<ZoneManagerRegistrar>(scene).SingleOrDefault();
                    ServerZoneCoordinateOrigin origin = FindInScene<ServerZoneCoordinateOrigin>(scene).SingleOrDefault();
                    EnemyFieldDirector director = FindInScene<EnemyFieldDirector>(scene).SingleOrDefault();
                    int expectedBoundaries = CreateBoundaryDefinitions().Count(boundary => boundary.SourceZoneName == zone.ZoneName);
                    if (gateway == null || gateway.ZoneIntId != zone.ZoneIntId)
                        errors.Add($"{zone.ZoneName}: GatewayConnector zoneIntId is not {zone.ZoneIntId}.");
                    if (registrar == null || registrar.ZoneName != zone.ZoneName)
                        errors.Add($"{zone.ZoneName}: ZoneManagerRegistrar zoneName is not {zone.ZoneName}.");
                    if (origin == null || origin.OriginX != 0d || origin.OriginY != 0d || origin.OriginZ != 0d)
                        errors.Add($"{zone.ZoneName}: coordinate origin is not zero.");
                    if (director == null || ReadObjectReference(director, "layout") != AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(zone.LayoutPath))
                        errors.Add($"{zone.ZoneName}: EnemyFieldDirector lacks its explicit zone layout.");
                    if (FindInScene<ZoneBoundaryTrigger>(scene).Count != expectedBoundaries)
                        errors.Add($"{zone.ZoneName}: expected {expectedBoundaries} directed boundary triggers.");
                    ValidateSceneBoundaries(scene, zone, errors);
                    if (FindInScene<ZoneBoundaryTrigger>(scene).Any(trigger => ReadBool(trigger, "allowNpcTransfer")))
                        errors.Add($"{zone.ZoneName}: NPC transfer must remain disabled in Stage 2.");
                    ValidateZoneEnemyLayout(zone, errors);
                    if (FindInScene<TerrainCollider>(scene).Count == 0)
                        errors.Add($"{zone.ZoneName}: no TerrainCollider survived conversion.");
                    foreach (Collider collider in FindInScene<Collider>(scene))
                    {
                        if (collider is TerrainCollider)
                            continue;
                        if (HasDynamicBody(collider))
                            errors.Add($"{zone.ZoneName}: dynamic collider was retained: {GetHierarchyPath(collider.transform)}.");
                        else if (!ShouldRetainStaticCollider(collider, zone))
                            errors.Add($"{zone.ZoneName}: collider escaped halo classification: {GetHierarchyPath(collider.transform)}.");
                    }
                }
                finally
                {
                    EditorSceneManager.CloseScene(scene, true);
                }
            }
        }
        finally
        {
            EditorSceneManager.RestoreSceneManagerSetup(setup);
        }
        return errors;
    }

    private static DraftLaunchProfile CollectDraftManifest()
    {
        Scene source = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Single);
        try
        {
            var profile = new DraftLaunchProfile
            {
                schemaVersion = 1,
                stage = "stage2-draft",
                status = "draft",
                launchEnabled = false,
                runtimeEnabled = false,
                colliderHaloStatus = "provisional-unvalidated",
                commonClientScene = ClientScenePath,
                sourceClientSceneSha256 = ComputeAssetSha256(ClientScenePath),
                sourceLegacyServerSceneSha256 = ComputeAssetSha256(LegacyServerScenePath),
                sourceEnemyLayoutSha256 = ComputeAssetSha256(SourceEnemyLayoutPath),
                zones = Zones.Select(zone => DraftZone.From(zone)).ToList(),
                gatheringPoints = new List<DraftGatheringPoint>(),
                townServicePoints = new List<DraftTownServicePoint>(),
            };
            var gatheringNames = new Dictionary<string, (string LegacyNodeId, string MaterialId)>(StringComparer.Ordinal)
            {
                ["WorldGatherWood"] = ("forest-tree", "material_wood"),
                ["WorldGatherIronOre"] = ("iron-vein", "material_iron_ore"),
                ["WorldGatherHerb"] = ("herb-patch", "material_herb"),
                ["WorldGatherFiber"] = ("fiber-bush", "material_fiber"),
                ["WorldGatherCrystal"] = ("crystal-vein", "material_crystal"),
            };
            Transform[] gatheringTransforms = source.GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<Transform>(true))
                .Where(transform => gatheringNames.ContainsKey(transform.name))
                .OrderBy(GetHierarchyPath, StringComparer.Ordinal)
                .ToArray();
            var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (Transform transform in gatheringTransforms)
            {
                (string legacyNodeId, string materialId) = gatheringNames[transform.name];
                occurrences.TryGetValue(transform.name, out int occurrence);
                occurrence++;
                occurrences[transform.name] = occurrence;
                ZoneDefinition owner = ResolveOwner(transform.position);
                profile.gatheringPoints.Add(new DraftGatheringPoint
                {
                    draftNodeId = $"startertown-stage2-{legacyNodeId}-{occurrence:D2}",
                    legacyGenericNodeId = legacyNodeId,
                    materialId = materialId,
                    sourceObjectName = transform.name,
                    ownerZoneName = owner.ZoneName,
                    ownerZoneIntId = owner.ZoneIntId,
                    worldPosition = transform.position,
                    interactionRadiusMeters = 4f,
                    hierarchyPath = GetHierarchyPath(transform),
                });
            }
            foreach (TownServicePoint service in FindInScene<TownServicePoint>(source).OrderBy(service => GetHierarchyPath(service.transform), StringComparer.Ordinal))
            {
                profile.townServicePoints.Add(new DraftTownServicePoint
                {
                    serviceKind = service.ServiceKind.ToString(),
                    japaneseLabel = service.JapaneseLabel,
                    ownerZoneName = ResolveOwner(service.transform.position).ZoneName,
                    worldPosition = service.transform.position,
                    hierarchyPath = GetHierarchyPath(service.transform),
                });
            }
            ValidateDraftManifest(profile, occurrences);
            return profile;
        }
        finally
        {
            if (source.IsValid() && source.isLoaded)
                EditorSceneManager.CloseScene(source, true);
        }
    }

    private static ZoneDefinition ResolveOwner(Vector3 worldPosition)
    {
        ZoneDefinition owner = Zones.SingleOrDefault(zone => zone.Contains(new Vector2(worldPosition.x, worldPosition.z)));
        if (owner == null)
            throw new InvalidOperationException($"No Stage 2 zone owns source position {worldPosition}.");
        return owner;
    }

    private static void ValidateDraftManifest(DraftLaunchProfile profile, IReadOnlyDictionary<string, int> occurrences)
    {
        string[] requiredNames = { "WorldGatherWood", "WorldGatherIronOre", "WorldGatherHerb", "WorldGatherFiber", "WorldGatherCrystal" };
        if (profile.gatheringPoints.Count != 15 || requiredNames.Any(name => !occurrences.TryGetValue(name, out int count) || count != 3))
            throw new InvalidOperationException("Source scene must contain exactly three nested gathering transforms for each of Wood, IronOre, Herb, Fiber, and Crystal.");
        if (profile.gatheringPoints.Select(point => point.draftNodeId).Distinct(StringComparer.Ordinal).Count() != 15 ||
            profile.gatheringPoints.Select(point => point.hierarchyPath).Distinct(StringComparer.Ordinal).Count() != 15 ||
            profile.gatheringPoints.Any(point => string.IsNullOrWhiteSpace(point.ownerZoneName) || point.ownerZoneIntId <= 0 ||
                point.interactionRadiusMeters != 4f))
            throw new InvalidOperationException("Gathering draft descriptors must have unique IDs, unique hierarchy paths, and exactly one owner.");
        string[] canonicalMaterialIds = { "material_wood", "material_iron_ore", "material_herb", "material_fiber", "material_crystal" };
        if (profile.gatheringPoints.Any(point => !canonicalMaterialIds.Contains(point.materialId, StringComparer.Ordinal)))
            throw new InvalidOperationException("Gathering draft uses a non-canonical material ID.");
        if (profile.townServicePoints.Count != 5 || profile.townServicePoints.Any(point => string.IsNullOrWhiteSpace(point.ownerZoneName)))
            throw new InvalidOperationException("Source scene must contain five owned TownServicePoint draft descriptors.");
        var expectedOwners = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["StarterTown"] = 10,
            ["StarterTownWest"] = 2,
            ["StarterTownEast"] = 3,
            ["StarterTownSouth"] = 0,
        };
        foreach ((string zoneName, int expectedCount) in expectedOwners)
            if (profile.gatheringPoints.Count(point => point.ownerZoneName == zoneName) != expectedCount)
                throw new InvalidOperationException($"Gathering draft owner count for {zoneName} differs from the Stage 2 source survey.");
    }

    private static void ValidateZoneEnemyLayout(ZoneDefinition zone, List<string> errors)
    {
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(zone.LayoutPath);
        if (layout == null)
            return;
        string expectedLabel = ExpectedEnemySourceLabel(zone);
        if (string.IsNullOrEmpty(expectedLabel))
        {
            if (layout.Placements.Count != 0)
                errors.Add($"{zone.ZoneName}: Town must retain an explicit empty enemy layout.");
            return;
        }
        if (layout.Placements.Count != 1 || layout.Placements[0] == null || layout.Placements[0].label != expectedLabel ||
            layout.Placements[0].zoneIntId != zone.ZoneIntId || layout.Placements[0].definition == null)
            errors.Add($"{zone.ZoneName}: explicit enemy layout is not exactly the expected {expectedLabel} placement.");
    }

    private static void ValidateSceneBoundaries(Scene scene, ZoneDefinition zone, List<string> errors)
    {
        BoundaryDefinition[] expected = CreateBoundaryDefinitions().Where(boundary => boundary.SourceZoneName == zone.ZoneName).ToArray();
        foreach (BoundaryDefinition definition in expected)
        {
            ZoneBoundaryTrigger[] matches = FindInScene<ZoneBoundaryTrigger>(scene)
                .Where(trigger => ReadString(trigger, "targetZoneName") == definition.TargetZoneName).ToArray();
            if (matches.Length != 1)
            {
                errors.Add($"{zone.ZoneName}: expected one boundary targeting {definition.TargetZoneName}.");
                continue;
            }
            ZoneBoundaryTrigger trigger = matches[0];
            BoxCollider box = trigger.GetComponent<BoxCollider>();
            if (box == null || !box.isTrigger || trigger.transform.position != definition.Center || box.size != definition.Size ||
                ReadVector3(trigger, "transferExitDirection") != definition.TransferExitDirection || ReadBool(trigger, "allowNpcTransfer"))
                errors.Add($"{zone.ZoneName}: boundary to {definition.TargetZoneName} does not match the manifest geometry/direction.");
        }
    }

    private static string ExpectedEnemySourceLabel(ZoneDefinition zone) => zone.ZoneIntId switch
    {
        22 => "west_woodland_wild_boar",
        23 => "east_meadow_slime",
        24 => "south_glade_horn_rabbit",
        21 => string.Empty,
        _ => throw new ArgumentOutOfRangeException(nameof(zone)),
    };

    private static void AssertSourceHashesUnchanged(PartitionReport report)
    {
        if (ComputeAssetSha256(ClientScenePath) != report.sourceClientSceneSha256 ||
            ComputeAssetSha256(LegacyServerScenePath) != report.sourceLegacyServerSceneSha256 ||
            ComputeAssetSha256(SourceEnemyLayoutPath) != report.sourceEnemyLayoutSha256)
            throw new InvalidOperationException("Generation changed a protected source scene or source enemy layout; generated output was not activated.");
    }

    private static BoundaryDefinition Boundary(string source, string target, Vector3 center, Vector3 size, Vector3 direction)
        => new(source, target, center, size, direction);

    private static bool HasDynamicBody(Collider collider) => collider.attachedRigidbody != null;

    private static void EnsureNotPlaying()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
            throw new InvalidOperationException("Stop Play mode before generating StarterTown zone scenes.");
    }

    private static void EnsureNoDirtyScenes()
    {
        foreach (Scene scene in SceneManager.GetAllScenes())
            if (scene.isLoaded && scene.isDirty)
                throw new InvalidOperationException($"Save or discard the currently dirty scene before generating: {scene.path}");
    }

    private static void EnsureSourceScenesExist()
    {
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(ClientScenePath) == null)
            throw new InvalidOperationException($"Client source scene is missing: {ClientScenePath}");
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(LegacyServerScenePath) == null)
            throw new InvalidOperationException($"Legacy server scene is missing: {LegacyServerScenePath}");
    }

    private static void BackupIfPresent(string assetPath, string stamp)
    {
        string source = ToAbsolutePath(assetPath);
        if (!File.Exists(source))
            return;
        string backupPath = Path.Combine(ProjectOutputBackupRoot, stamp, assetPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath) ?? throw new IOException("Backup directory is invalid."));
        File.Copy(source, backupPath, true);
        string sourceMeta = source + ".meta";
        if (File.Exists(sourceMeta))
            File.Copy(sourceMeta, backupPath + ".meta", true);
    }

    private static void ReplaceGeneratedSceneFromClient(string outputPath, string backupStamp)
    {
        BackupIfPresent(outputPath, backupStamp);
        EnsureDirectoryForAsset(outputPath);
        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(outputPath) == null)
        {
            if (!AssetDatabase.CopyAsset(ClientScenePath, outputPath))
                throw new IOException($"Could not create generated scene '{outputPath}' from '{ClientScenePath}'.");
        }
        else
        {
            File.Copy(ToAbsolutePath(ClientScenePath), ToAbsolutePath(outputPath), true);
            AssetDatabase.ImportAsset(outputPath, ImportAssetOptions.ForceUpdate);
        }
    }

    private static void EnsureDirectoryForAsset(string assetPath)
    {
        string directory = Path.GetDirectoryName(ToAbsolutePath(assetPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            AssetDatabase.Refresh();
        }
    }

    private static string ComputeAssetSha256(string assetPath)
    {
        using SHA256 sha256 = SHA256.Create();
        using FileStream stream = File.OpenRead(ToAbsolutePath(assetPath));
        return BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static string ToAbsolutePath(string assetPath)
        => Path.GetFullPath(Path.Combine(Application.dataPath, "..", assetPath));

    private static string ProjectOutputBackupRoot
        => Path.GetFullPath(Path.Combine(Application.dataPath, "..", BackupProjectRelativeDirectory));

    private static string GetHierarchyPath(Transform transform)
    {
        var names = new Stack<string>();
        for (Transform current = transform; current != null; current = current.parent)
            names.Push(current.name);
        return string.Join("/", names);
    }

    private static List<T> FindInScene<T>(Scene scene) where T : Component
        => scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<T>(true)).ToList();

    private static void SetSerialized(UnityEngine.Object target, string propertyName, object value)
    {
        var serialized = new SerializedObject(target);
        SerializedProperty property = serialized.FindProperty(propertyName)
            ?? throw new InvalidOperationException($"Serialized field '{propertyName}' was not found on {target.GetType().Name}.");
        switch (value)
        {
            case string stringValue: property.stringValue = stringValue; break;
            case int intValue: property.intValue = intValue; break;
            case float floatValue: property.floatValue = floatValue; break;
            case bool boolValue: property.boolValue = boolValue; break;
            case Vector3 vectorValue: property.vector3Value = vectorValue; break;
            default: throw new ArgumentException($"Unsupported serialized type {value?.GetType().Name}.", nameof(value));
        }
        serialized.ApplyModifiedPropertiesWithoutUndo();
    }

    private static UnityEngine.Object ReadObjectReference(UnityEngine.Object target, string propertyName)
        => new SerializedObject(target).FindProperty(propertyName)?.objectReferenceValue;

    private static bool ReadBool(UnityEngine.Object target, string propertyName)
        => new SerializedObject(target).FindProperty(propertyName)?.boolValue ?? true;

    private static string ReadString(UnityEngine.Object target, string propertyName)
        => new SerializedObject(target).FindProperty(propertyName)?.stringValue;

    private static Vector3 ReadVector3(UnityEngine.Object target, string propertyName)
        => new SerializedObject(target).FindProperty(propertyName)?.vector3Value ?? Vector3.positiveInfinity;

    [Serializable]
    public sealed class ZoneDefinition
    {
        public ZoneDefinition(string zoneName, int zoneIntId, float minX, float maxX, float minZ, float maxZ, Vector3 safeSpawnPosition)
        {
            ZoneName = zoneName;
            ZoneIntId = zoneIntId;
            MinX = minX;
            MaxX = maxX;
            MinZ = minZ;
            MaxZ = maxZ;
            SafeSpawnPosition = safeSpawnPosition;
        }

        public string ZoneName { get; }
        public int ZoneIntId { get; }
        public float MinX { get; }
        public float MaxX { get; }
        public float MinZ { get; }
        public float MaxZ { get; }
        public Vector3 SafeSpawnPosition { get; }
        public Vector3 Origin => Vector3.zero;
        public string ScenePath => OutputDirectory + "/" + (ZoneIntId == 21 ? "StarterTownCore" : ZoneName) + ".unity";
        public string LayoutPath => OutputDirectory + "/Layouts/" + ZoneName + "EnemyFieldLayout.asset";

        public bool Contains(Vector2 position) => position.x >= MinX && position.x < MaxX && position.y >= MinZ && position.y < MaxZ;
    }

    [Serializable]
    public sealed class BoundaryDefinition
    {
        public BoundaryDefinition(string sourceZoneName, string targetZoneName, Vector3 center, Vector3 size, Vector3 transferExitDirection)
        {
            SourceZoneName = sourceZoneName;
            TargetZoneName = targetZoneName;
            Center = center;
            Size = size;
            TransferExitDirection = transferExitDirection;
        }

        public string SourceZoneName { get; }
        public string TargetZoneName { get; }
        public Vector3 Center { get; }
        public Vector3 Size { get; }
        public Vector3 TransferExitDirection { get; }

        internal BoundaryReport ToReport() => new()
        {
            sourceZoneName = SourceZoneName,
            targetZoneName = TargetZoneName,
            center = Center,
            size = Size,
            transferExitDirection = TransferExitDirection,
            allowNpcTransfer = false,
        };
    }

    [Serializable] private sealed class PartitionReport
    {
        public string generator;
        public float colliderHaloMeters;
        public string sourceClientSceneSha256;
        public string sourceLegacyServerSceneSha256;
        public string sourceEnemyLayoutSha256;
        public List<ZoneReport> zones;
        public List<BoundaryReport> boundaries;
        public DraftLaunchProfile draft;
        public List<string> validationErrors;
    }

    [Serializable] private sealed class ZoneReport
    {
        public string zoneName;
        public int zoneIntId;
        public string scenePath;
        public string layoutPath;
        public string sceneSha256;
        public string layoutSha256;
        public int retainedTerrainColliderCount;
        public int removedEnvironmentColliderCount;
        public int retainedEnvironmentColliderCount;
        public int boundaryCount;
        public List<string> terrainDataAssetPaths;
        public List<string> retainedColliderHierarchyPaths;
    }

    [Serializable] internal sealed class BoundaryReport
    {
        public string sourceZoneName;
        public string targetZoneName;
        public Vector3 center;
        public Vector3 size;
        public Vector3 transferExitDirection;
        public bool allowNpcTransfer;
    }

    [Serializable] private sealed class DraftLaunchProfile
    {
        public int schemaVersion;
        public string stage;
        public string status;
        public bool launchEnabled;
        public bool runtimeEnabled;
        public string colliderHaloStatus;
        public string commonClientScene;
        public string sourceClientSceneSha256;
        public string sourceLegacyServerSceneSha256;
        public string sourceEnemyLayoutSha256;
        public List<DraftZone> zones;
        public List<DraftGatheringPoint> gatheringPoints;
        public List<DraftTownServicePoint> townServicePoints;
    }

    [Serializable] private sealed class DraftZone
    {
        public string zoneName;
        public int zoneIntId;
        public float minX;
        public float maxX;
        public float minZ;
        public float maxZ;
        public Vector3 origin;
        public Vector3 safeSpawnPosition;
        public string serverScene;
        public string[] neighbors;

        public static DraftZone From(ZoneDefinition zone) => new()
        {
            zoneName = zone.ZoneName,
            zoneIntId = zone.ZoneIntId,
            minX = zone.MinX,
            maxX = zone.MaxX,
            minZ = zone.MinZ,
            maxZ = zone.MaxZ,
            origin = zone.Origin,
            safeSpawnPosition = zone.SafeSpawnPosition,
            serverScene = zone.ScenePath,
            neighbors = CreateBoundaryDefinitions().Where(boundary => boundary.SourceZoneName == zone.ZoneName)
                .Select(boundary => boundary.TargetZoneName).OrderBy(name => name, StringComparer.Ordinal).ToArray(),
        };
    }

    [Serializable] private sealed class DraftGatheringPoint
    {
        public string draftNodeId;
        public string legacyGenericNodeId;
        public string materialId;
        public string sourceObjectName;
        public string ownerZoneName;
        public int ownerZoneIntId;
        public Vector3 worldPosition;
        public float interactionRadiusMeters;
        public string hierarchyPath;
    }

    [Serializable] private sealed class DraftTownServicePoint
    {
        public string serviceKind;
        public string japaneseLabel;
        public string ownerZoneName;
        public Vector3 worldPosition;
        public string hierarchyPath;
    }
}
