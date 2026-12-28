using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[TestFixture]
public sealed class AdventureTrailWorldSceneTests
{
    private const string HivemindScenePath = "Assets/Hivemind/HauntedVillage/HDRP (Default)/Scenes/LV_HauntedVillage.unity";
    private const string HauntedVillageScenePath = "Assets/_Client/Scenes/HauntedVillage.unity";
    private const string GrasslandScenePath = "Assets/_Client/Scenes/Grassland.unity";
    // 元シーンは他機能でも更新されるため固定ハッシュを持たず、生成前後で内容が変わらないことだけを検証する。
    private static readonly string[] SourceScenePaths = { HivemindScenePath, HauntedVillageScenePath, GrasslandScenePath };

    [SetUp]
    public void SetUp()
    {
        // 生成済み asset の有無や先行 test に依存せず、各 test を clean checkout 相当の構成から始める。
        AdventureTrailWorldConfigurator.ConfigureAll();
    }

    [Test]
    public void GeneratedClient_RetainsOriginalMaterialsAfterConfigureAll()
    {
        Scene scene = Open(AdventureTrailWorldConfigurator.ClientScenePath);
        try
        {
            var terrainMaterial = AssetDatabase.LoadAssetAtPath<Material>(AssetDatabase.GUIDToAssetPath("2cbdfc8d9268d1e47b49acdfde58bdeb"));
            var mountainMaterial = AssetDatabase.LoadAssetAtPath<Material>(AssetDatabase.GUIDToAssetPath("abc00000000005274674220230374627"));
            Assert.That(terrainMaterial, Is.Not.Null);
            Assert.That(mountainMaterial, Is.Not.Null);
            Assert.That(Find<Terrain>(scene).Count(t => t.materialTemplate == terrainMaterial), Is.EqualTo(1));
            var mountainRenderers = Find<Renderer>(scene).Where(r =>
            {
                var source = PrefabUtility.GetCorrespondingObjectFromSource(r);
                return source && AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source)) == "abc00000000018436674492772112239";
            });
            Assert.That(mountainRenderers.Sum(r => r.sharedMaterials.Count(m => m == mountainMaterial)), Is.EqualTo(2));
        }
        finally { EditorSceneManager.CloseScene(scene, true); }
    }

    [Test]
    public void GeneratedLayout_HasValidatedZonesNodesAndMeasuredRouteAnchors()
    {
        AdventureWorldLayout layout = AssetDatabase.LoadAssetAtPath<AdventureWorldLayout>(
            AdventureTrailWorldConfigurator.LayoutAssetPath);
        Assert.That(layout, Is.Not.Null);
        Assert.That(layout.ValidateLayout(), Is.Empty);

        Assert.That(layout.TryGetZone(AdventureWorldLayout.VillageZoneName, out AdventureWorldLayout.ZoneDefinition village), Is.True);
        Assert.That(layout.TryGetZone(AdventureWorldLayout.GrasslandZoneName, out AdventureWorldLayout.ZoneDefinition grassland), Is.True);
        Assert.That(village.ZoneIntId, Is.EqualTo(11));
        Assert.That(grassland.ZoneIntId, Is.EqualTo(12));
        Assert.That(village.RespawnAnchor, Is.EqualTo(AdventureTrailWorldConfigurator.RespawnPosition));
        Assert.That(grassland.RespawnAnchor, Is.EqualTo(AdventureTrailWorldConfigurator.GrasslandRespawnPosition));
        Assert.That(village.Bounds.Contains(AdventureTrailWorldConfigurator.SeamPosition), Is.True);
        Assert.That(grassland.Bounds.Contains(AdventureTrailWorldConfigurator.SeamPosition), Is.True);

        Assert.That(layout.TryGetNode(AdventureWorldLayout.IronOreNodeId, out AdventureWorldLayout.NodeDefinition ore), Is.True);
        Assert.That(ore.WorldPosition, Is.EqualTo(AdventureTrailWorldConfigurator.GrassNodeBasePosition));
        Assert.That(layout.Nodes.All(node =>
        {
            Assert.That(layout.TryGetZone(node.ZoneName, out AdventureWorldLayout.ZoneDefinition zone), Is.True);
            return zone.Bounds.Contains(node.WorldPosition);
        }), Is.True);
    }

    [Test]
    public void ClientAndServers_HaveMatchingNodesAndDedicatedAuthoritativeTopology()
    {
        Scene clientScene = Open(AdventureTrailWorldConfigurator.ClientScenePath);
        Scene villageScene = Open(AdventureTrailWorldConfigurator.VillageServerScenePath);
        Scene grasslandScene = Open(AdventureTrailWorldConfigurator.GrasslandServerScenePath);
        try
        {
            Client client = Find<Client>(clientScene).Single();
            Assert.That(Find<ZoneDrainController>(clientScene), Is.Empty);
            Assert.That(ReadString(client, "initialZoneName"), Is.EqualTo(AdventureWorldLayout.VillageZoneName));
            Assert.That(Find<PlayerSpawnPoint>(clientScene).Single().Position,
                Is.EqualTo(AdventureTrailWorldConfigurator.RespawnPosition));

            AssertServerScene(villageScene, AdventureWorldLayout.VillageZoneName, 11,
                AdventureTrailWorldConfigurator.RespawnPosition, Vector3.forward,
                AdventureWorldLayout.GrasslandZoneName);
            AssertServerScene(grasslandScene, AdventureWorldLayout.GrasslandZoneName, 12,
                AdventureTrailWorldConfigurator.GrasslandRespawnPosition, Vector3.back,
                AdventureWorldLayout.VillageZoneName);

            Dictionary<string, Vector3> clientNodes = Find<AdventureTrailNodeMarker>(clientScene)
                .ToDictionary(marker => marker.NodeId, marker => marker.transform.position);
            Assert.That(clientNodes.Keys, Is.EquivalentTo(new[]
            {
                AdventureWorldLayout.RequesterNodeId,
                AdventureWorldLayout.CraftingStationNodeId,
                AdventureWorldLayout.IronOreNodeId,
                AdventureWorldLayout.FiberNodeId,
            }));
            Assert.That(Find<AdventureTrailNodeMarker>(villageScene).Select(marker => marker.NodeId),
                Is.EquivalentTo(new[] { AdventureWorldLayout.RequesterNodeId, AdventureWorldLayout.CraftingStationNodeId }));
            Assert.That(Find<AdventureTrailNodeMarker>(grasslandScene).Select(marker => marker.NodeId),
                Is.EquivalentTo(new[] { AdventureWorldLayout.IronOreNodeId, AdventureWorldLayout.FiberNodeId }));
            foreach (AdventureTrailNodeMarker marker in Find<AdventureTrailNodeMarker>(villageScene)
                         .Concat(Find<AdventureTrailNodeMarker>(grasslandScene)))
                Assert.That(marker.transform.position, Is.EqualTo(clientNodes[marker.NodeId]));

            AdventureTrailNodeMarker requester = Find<AdventureTrailNodeMarker>(clientScene)
                .Single(marker => marker.NodeId == AdventureWorldLayout.RequesterNodeId);
            Assert.That(requester.QuestContentIds,
                Is.EquivalentTo(new[] { "q_trail_preparation", "q_trail_guardian" }),
                "同じ依頼人 Node が導入と守護者の両方の受注/報告を担う。");
            Assert.That(clientScene.GetRootGameObjects().Count(root => root.name == "AdventureTrail_Sign_DisplayOnly"), Is.EqualTo(1));
            Assert.That(clientScene.GetRootGameObjects().Count(root => root.name == "AdventureTrail_GuardianReserved"), Is.EqualTo(1));
            foreach (Vector3 position in clientNodes.Values.Append(AdventureTrailWorldConfigurator.RespawnPosition)
                         .Append(AdventureTrailWorldConfigurator.GrasslandRespawnPosition)
                         .Append(AdventureTrailWorldConfigurator.GuardianReservedPosition))
                AssertTerrainAndRuntimeCapsuleClear(clientScene, position);
        }
        finally
        {
            Close(clientScene);
            Close(villageScene);
            Close(grasslandScene);
        }
    }

    [Test]
    public void DedicatedEnemyLayout_ContainsPracticeEnemy01AndDedicatedTrailGuardian()
    {
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(
            AdventureTrailWorldConfigurator.EnemyLayoutAssetPath);
        Assert.That(layout, Is.Not.Null);
        Assert.That(layout.Placements, Has.Count.EqualTo(3));
        foreach (EnemyFieldLayout.SpawnerPlacement placement in layout.Placements.Where(placement => placement.definition.EnemyId == "enemy01"))
        {
            Assert.That(placement.zoneIntId, Is.EqualTo(AdventureWorldLayout.GrasslandZoneIntId));
            Assert.That(placement.definition.EnemyId, Is.EqualTo("enemy01"));
            Assert.That(placement.maxAlive, Is.EqualTo(1));
            Assert.That(placement.spawnRadius, Is.Zero);
        }

        EnemyDefinition guardian = AssetDatabase.LoadAssetAtPath<EnemyDefinition>(
            AdventureTrailWorldConfigurator.GuardianDefinitionAssetPath);
        Assert.That(guardian, Is.Not.Null);
        Assert.That(guardian.EnemyId, Is.EqualTo("enemy_trail_guardian"));
        Assert.That(guardian.MaxHealth, Is.EqualTo(160));
        Assert.That(guardian.ExperienceReward, Is.EqualTo(30));
        Assert.That(guardian.RespawnDelaySec, Is.EqualTo(30f));
        Assert.That(guardian.AttackWindupSec, Is.EqualTo(1.2f));
        Assert.That(guardian.AttackCooldownSec, Is.EqualTo(2.3f));
        Assert.That(guardian.AttackRecoverySec, Is.EqualTo(1f));
        Assert.That(guardian.AttackDamage, Is.EqualTo(18));
        Assert.That(guardian.AttackRange, Is.EqualTo(2.6f));
        Assert.That(guardian.MeleeHalfAngleDeg, Is.EqualTo(50f));
        Assert.That(layout.Placements.Single(placement => placement.definition == guardian).position,
            Is.EqualTo(AdventureTrailWorldConfigurator.GuardianReservedPosition));
        float planarDistance = Vector2.Distance(
            new Vector2(AdventureTrailWorldConfigurator.RespawnPosition.x, AdventureTrailWorldConfigurator.RespawnPosition.z),
            new Vector2(AdventureTrailWorldConfigurator.GuardianReservedPosition.x, AdventureTrailWorldConfigurator.GuardianReservedPosition.z));
        Assert.That(planarDistance, Is.GreaterThan(guardian.DetectionRadius));
        Assert.That(planarDistance, Is.GreaterThan(guardian.AttackRange));
        Assert.That(Vector2.Distance(
            new Vector2(AdventureTrailWorldConfigurator.GrasslandRespawnPosition.x, AdventureTrailWorldConfigurator.GrasslandRespawnPosition.z),
            new Vector2(AdventureTrailWorldConfigurator.GuardianReservedPosition.x, AdventureTrailWorldConfigurator.GuardianReservedPosition.z)),
            Is.GreaterThan(guardian.DetectionRadius));

        Scene scene = Open(AdventureTrailWorldConfigurator.ClientScenePath);
        try
        {
            foreach (EnemyFieldLayout.SpawnerPlacement placement in layout.Placements)
                AssertTerrainAndRuntimeCapsuleClear(scene, placement.position);
        }
        finally
        {
            Close(scene);
        }
    }

    [Test]
    public void DedicatedEnemyRuntimePlan_SuppressesVillageFallbackAndBuildsGuardianAlongsidePracticeEnemies()
    {
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(
            AdventureTrailWorldConfigurator.EnemyLayoutAssetPath);
        Assert.That(layout, Is.Not.Null);

        var fieldObject = new GameObject("AdventureTrailWorldSceneTests_EnemyFieldDirector");
        try
        {
            EnemyFieldDirector director = fieldObject.AddComponent<EnemyFieldDirector>();
            director.ConfigureLayoutForEditor(layout);

            director.BuildSpawners(AdventureWorldLayout.VillageZoneIntId);
            Assert.That(director.Spawners, Is.Empty, "Village の明示 layout は敵 0 体を正本とする。");
            Assert.That(NpcDirector.ShouldSpawnLegacyEnemies(director, director.Spawners.Count > 0), Is.False,
                "空の明示 layout が NpcDirector.Start の旧来ランダム散布を許してはならない。");

            director.BuildSpawners(AdventureWorldLayout.GrasslandZoneIntId);
            Assert.That(director.Spawners, Has.Count.EqualTo(3));
            Assert.That(NpcDirector.ShouldSpawnLegacyEnemies(director, director.Spawners.Count > 0), Is.False);
            Assert.That(director.Spawners.Count(spawner => spawner.Definition.EnemyId == "enemy01"), Is.EqualTo(2));
            Assert.That(director.Spawners.Single(spawner => spawner.Definition.EnemyId == "enemy_trail_guardian")
                .Definition.RespawnDelaySec, Is.EqualTo(30f));
        }
        finally
        {
            Object.DestroyImmediate(fieldObject);
        }

        var unconfiguredObject = new GameObject("AdventureTrailWorldSceneTests_UnconfiguredEnemyFieldDirector");
        try
        {
            EnemyFieldDirector unconfigured = unconfiguredObject.AddComponent<EnemyFieldDirector>();
            Assert.That(NpcDirector.ShouldSpawnLegacyEnemies(unconfigured, false), Is.True,
                "既存 scene の layout 未指定 fallback は維持する。");
        }
        finally
        {
            Object.DestroyImmediate(unconfiguredObject);
        }
    }

    [Test]
    public void BuildSettings_ListsTheDedicatedClientAndBothServerZones()
    {
        BuildSettingsStore.Data settings = BuildSettingsStore.Load();
        Assert.That(settings.clientScenes.paths, Is.EqualTo(new[] { AdventureTrailWorldConfigurator.ClientScenePath }));
        Assert.That(settings.clientScenes.enabled, Is.EqualTo(new[] { true }));
        Assert.That(settings.serverScenes.paths, Is.EqualTo(new[]
        {
            AdventureTrailWorldConfigurator.VillageServerScenePath,
            AdventureTrailWorldConfigurator.GrasslandServerScenePath,
        }));
        Assert.That(settings.serverScenes.enabled, Is.EqualTo(new[] { true, true }));
    }

    [Test]
    public void BuildSceneManifest_RestoresDedicatedMappingWithoutIgnoredLocalSettings()
    {
        AdventureTrailBuildSceneManifest manifest = AssetDatabase.LoadAssetAtPath<AdventureTrailBuildSceneManifest>(
            AdventureTrailWorldConfigurator.BuildManifestAssetPath);
        Assert.That(manifest, Is.Not.Null, "専用 build scene mapping の追跡正本が必要です。");
        Assert.That(manifest.ClientScenePaths, Is.EqualTo(new[] { AdventureTrailWorldConfigurator.ClientScenePath }));
        Assert.That(manifest.ServerScenePaths, Is.EqualTo(new[]
        {
            AdventureTrailWorldConfigurator.VillageServerScenePath,
            AdventureTrailWorldConfigurator.GrasslandServerScenePath,
        }));

        string settingsPath = Path.GetFullPath(BuildSettingsStore.SettingsPath);
        bool existed = File.Exists(settingsPath);
        byte[] previousContents = existed ? File.ReadAllBytes(settingsPath) : null;
        try
        {
            if (existed)
                File.Delete(settingsPath);

            BuildSettingsStore.Data regenerated = BuildSettingsStore.Load();
            // 通常ビルドの既定値は frontend と StarterTown の client を先頭に置き、その後に manifest の client を続ける。
            Assert.That(regenerated.clientScenes.paths, Is.EqualTo(new[]
            {
                "Assets/_Client/Scenes/StartScene.unity",
                "Assets/_Client/Scenes/LoginScene.unity",
                "Assets/_Client/Scenes/StarterTown/StarterTown.unity",
            }.Concat(manifest.ClientScenePaths)));
            Assert.That(regenerated.serverScenes.paths, Is.EqualTo(manifest.ServerScenePaths));
            Assert.That(regenerated.clientScenes.enabled, Is.EqualTo(new[] { true, true, true, true }));
            Assert.That(regenerated.serverScenes.enabled, Is.EqualTo(new[] { true, true }));
            // JSON が無い新しいチェックアウトでも、セル分割の既定値は追跡対象の manifest から復元される。
            Assert.That(regenerated.streamedClientScenes, Is.EqualTo(manifest.StreamedClientScenePaths));
            Assert.That(regenerated.streamedClientScenes, Is.EqualTo(new[] { AdventureTrailWorldConfigurator.ClientScenePath }));
        }
        finally
        {
            if (existed)
                File.WriteAllBytes(settingsPath, previousContents);
            else if (File.Exists(settingsPath))
                File.Delete(settingsPath);
        }
    }

    [Test]
    public void BuildSceneManifest_DoesNotOverwriteAnExistingUserSceneSelection()
    {
        string settingsPath = Path.GetFullPath(BuildSettingsStore.SettingsPath);
        bool existed = File.Exists(settingsPath);
        byte[] previousContents = existed ? File.ReadAllBytes(settingsPath) : null;
        try
        {
            var userSelection = BuildSettingsStore.CreateDefault();
            userSelection.clientScenes.paths.Add("Assets/_Client/Scenes/HauntedVillage.unity");
            userSelection.clientScenes.enabled.Add(false);
            userSelection.serverScenes.paths.Add("Assets/_Server/Scenes/HauntedVillage.unity");
            userSelection.serverScenes.enabled.Add(true);
            BuildSettingsStore.Save(userSelection);

            BuildSettingsStore.Data loaded = BuildSettingsStore.Load();
            Assert.That(loaded.clientScenes.paths, Is.EqualTo(userSelection.clientScenes.paths));
            Assert.That(loaded.clientScenes.enabled, Is.EqualTo(userSelection.clientScenes.enabled));
            Assert.That(loaded.serverScenes.paths, Is.EqualTo(userSelection.serverScenes.paths));
            Assert.That(loaded.serverScenes.enabled, Is.EqualTo(userSelection.serverScenes.enabled));
        }
        finally
        {
            if (existed)
                File.WriteAllBytes(settingsPath, previousContents);
            else if (File.Exists(settingsPath))
                File.Delete(settingsPath);
        }
    }

    [Test]
    public void ConfigureAll_IsDeterministicAndDoesNotModifySourceScenes()
    {
        Dictionary<string, string> sourceBefore = SourceSceneHashes();
        Dictionary<string, string> before = GeneratedConfigurationHashes();
        string semanticFingerprint = ComputeGeneratedSemanticFingerprint();
        AdventureTrailWorldConfigurator.ConfigureAll();
        AssertSourceSceneHashes(sourceBefore);
        Dictionary<string, string> after = GeneratedConfigurationHashes();
        Assert.That(after.Keys, Is.EquivalentTo(before.Keys));
        foreach ((string path, string hash) in before)
            Assert.That(after[path], Is.EqualTo(hash), path + " changed on deterministic regeneration.");
        Assert.That(ComputeGeneratedSemanticFingerprint(), Is.EqualTo(semanticFingerprint),
            "generated scene topology / coordinates / filtering changed on deterministic regeneration.");
    }

    private static void AssertServerScene(Scene scene, string zoneName, int zoneIntId, Vector3 respawn,
        Vector3 transferDirection, string targetZoneName)
    {
        Assert.That(Find<Server>(scene), Has.Count.EqualTo(1));
        Assert.That(Find<GatewayConnector>(scene), Has.Count.EqualTo(1));
        Assert.That(Find<ZoneManagerRegistrar>(scene).Single().ZoneName, Is.EqualTo(zoneName));
        GatewayConnector gateway = Find<GatewayConnector>(scene).Single();
        ZoneDrainController drain = Find<ZoneDrainController>(scene).Single();
        Assert.That(drain.enabled, Is.True);
        Assert.That(drain.gameObject, Is.SameAs(gateway.gameObject));
        Assert.That(drain.gameObject, Is.SameAs(Find<ZoneManagerRegistrar>(scene).Single().gameObject));
        Assert.That(gateway.ZoneIntId, Is.EqualTo(zoneIntId));
        Assert.That(ReadObject<AdventureWorldLayout>(gateway, "adventureWorldLayout"), Is.EqualTo(
            AssetDatabase.LoadAssetAtPath<AdventureWorldLayout>(AdventureTrailWorldConfigurator.LayoutAssetPath)),
            "専用 scene の AdventureMode は client 申告や Zone 名の推測でなく、server の layout 登録から決める。");
        Assert.That(ReadVector3(gateway, "playerRespawnPosition"), Is.EqualTo(respawn));
        Assert.That(ReadFloat(gateway, "playerRespawnDelaySec"), Is.EqualTo(3f));

        PlayerSpawnPoint spawn = Find<PlayerSpawnPoint>(scene).Single();
        Assert.That(spawn.Position, Is.EqualTo(respawn));
        Assert.That(Find<ServerMovementSystem>(scene).Single().SpawnPointForEditor, Is.SameAs(spawn));

        ZoneBoundaryTrigger boundary = Find<ZoneBoundaryTrigger>(scene).Single();
        Assert.That(boundary.transform.position, Is.EqualTo(AdventureTrailWorldConfigurator.BoundaryCenter));
        Assert.That(ReadString(boundary, "targetZoneName"), Is.EqualTo(targetZoneName));
        Assert.That(ReadVector3(boundary, "transferExitDirection"), Is.EqualTo(transferDirection));
        Assert.That(boundary.GetComponent<BoxCollider>().isTrigger, Is.True);
        foreach (float sampleX in AdventureTrailWorldConfigurator.BoundaryCoverageSampleXs)
        {
            Vector3 seamSample = new(sampleX, AdventureTrailWorldConfigurator.SeamPosition.y,
                AdventureTrailWorldConfigurator.SeamPosition.z);
            Assert.That(boundary.GetComponent<BoxCollider>().bounds.Contains(seamSample), Is.True,
                $"walkable seam sample x={sampleX:F2} is uncovered.");
            Assert.That(ZoneBoundaryTrigger.IsExitTowardTransfer(
                AdventureTrailWorldConfigurator.BoundaryCenter,
                seamSample + transferDirection * 0.1f,
                transferDirection,
                0.05f,
                Vector3.right), Is.True, $"x={sampleX:F2} forward exit must transfer.");
            Assert.That(ZoneBoundaryTrigger.IsExitTowardTransfer(
                AdventureTrailWorldConfigurator.BoundaryCenter,
                seamSample - transferDirection * 0.1f,
                transferDirection,
                0.05f,
                Vector3.right), Is.False, $"x={sampleX:F2} source-side exit must not transfer.");
        }
        Assert.That(boundary.GetComponent<BoxCollider>().bounds.Contains(respawn), Is.False);
        AssertTerrainAndRuntimeCapsuleClear(scene, respawn);
        foreach (AdventureTrailNodeMarker marker in Find<AdventureTrailNodeMarker>(scene))
        {
            Assert.That(boundary.GetComponent<BoxCollider>().bounds.Contains(marker.transform.position), Is.False);
            AssertTerrainAndRuntimeCapsuleClear(scene, marker.transform.position);
        }

        EnemyFieldDirector director = Find<EnemyFieldDirector>(scene).Single();
        Assert.That(ReadObject<EnemyFieldLayout>(director, "layout"), Is.EqualTo(
            AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(AdventureTrailWorldConfigurator.EnemyLayoutAssetPath)));
        Assert.That(Find<EnemySpawner>(scene), Is.Empty, "手配置の legacy spawner は専用 server scene に持ち込まない。");
        Assert.That(Find<Renderer>(scene), Is.Empty);
        Assert.That(Find<Collider>(scene).Count, Is.GreaterThan(100));
    }

    // 生成 asset の byte hash は安定する。scene YAML は Unity が新規 object の local file ID を
    // 振り直すが、ConfigureAll が SceneYamlCanonicalizer で意味上同一なら以前のバイト列へ戻すため、
    // 再生成後も byte hash が一致することを要求する（コミット済み scene に差分を出さない保証）。
    private static Dictionary<string, string> GeneratedConfigurationHashes()
        => new[]
        {
            AdventureTrailWorldConfigurator.LayoutAssetPath,
            AdventureTrailWorldConfigurator.EnemyLayoutAssetPath,
            AdventureTrailWorldConfigurator.BuildManifestAssetPath,
        }.Concat(AdventureTrailWorldConfigurator.GeneratedScenePaths).ToDictionary(path => path, ComputeSha256);

    private static Dictionary<string, string> SourceSceneHashes()
        => SourceScenePaths.ToDictionary(path => path, ComputeSha256, System.StringComparer.Ordinal);

    private static void AssertSourceSceneHashes(Dictionary<string, string> expected)
    {
        foreach ((string path, string hash) in expected)
            Assert.That(ComputeSha256(path), Is.EqualTo(hash), path + " was modified by ConfigureAll.");
    }

    private static string ComputeGeneratedSemanticFingerprint()
    {
        var lines = new List<string>();
        AdventureWorldLayout layout = AssetDatabase.LoadAssetAtPath<AdventureWorldLayout>(AdventureTrailWorldConfigurator.LayoutAssetPath);
        foreach (AdventureWorldLayout.ZoneDefinition zone in layout.Zones.OrderBy(zone => zone.ZoneName, System.StringComparer.Ordinal))
            lines.Add($"zone|{zone.ZoneName}|{zone.ZoneIntId}|{zone.Bounds.center}|{zone.Bounds.size}|{zone.RespawnAnchor}");
        foreach (AdventureWorldLayout.NodeDefinition node in layout.Nodes.OrderBy(node => node.NodeId, System.StringComparer.Ordinal))
            lines.Add($"node|{node.NodeId}|{node.ZoneName}|{node.InteractionKind}|{node.WorldPosition}|{node.Radius}|{node.ContentId}");

        foreach (string path in new[]
                 {
                     AdventureTrailWorldConfigurator.ClientScenePath,
                     AdventureTrailWorldConfigurator.VillageServerScenePath,
                     AdventureTrailWorldConfigurator.GrasslandServerScenePath,
                 })
        {
            Scene scene = Open(path);
            try
            {
                lines.Add($"scene|{path}|roots={scene.rootCount}|server={Find<Server>(scene).Count}|gateway={Find<GatewayConnector>(scene).Count}|legacySpawner={Find<EnemySpawner>(scene).Count}");
                foreach (AdventureTrailNodeMarker marker in Find<AdventureTrailNodeMarker>(scene).OrderBy(marker => marker.NodeId, System.StringComparer.Ordinal))
                    lines.Add($"marker|{path}|{marker.NodeId}|{marker.transform.position}");
                foreach (ZoneBoundaryTrigger boundary in Find<ZoneBoundaryTrigger>(scene))
                {
                    BoxCollider box = boundary.GetComponent<BoxCollider>();
                    lines.Add($"boundary|{path}|{boundary.transform.position}|{box.size}|{ReadString(boundary, "targetZoneName")}|{ReadVector3(boundary, "transferExitDirection")}");
                }
                foreach (EnemyFieldDirector director in Find<EnemyFieldDirector>(scene))
                    lines.Add($"field|{path}|{ReadObject<EnemyFieldLayout>(director, "layout").name}");
            }
            finally
            {
                Close(scene);
            }
        }

        lines.Sort(System.StringComparer.Ordinal);
        using SHA256 hash = SHA256.Create();
        return string.Concat(hash.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", lines)))
            .Select(value => value.ToString("X2")));
    }

    private static Scene Open(string path) => EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);

    private static void Close(Scene scene)
    {
        if (scene.IsValid() && scene.isLoaded)
            EditorSceneManager.CloseScene(scene, true);
    }

    private static List<T> Find<T>(Scene scene) where T : Component
        => scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<T>(true)).ToList();

    private static string ReadString(Object target, string name)
        => new SerializedObject(target).FindProperty(name).stringValue;

    private static float ReadFloat(Object target, string name)
        => new SerializedObject(target).FindProperty(name).floatValue;

    private static Vector3 ReadVector3(Object target, string name)
        => new SerializedObject(target).FindProperty(name).vector3Value;

    private static T ReadObject<T>(Object target, string name) where T : Object
        => (T)new SerializedObject(target).FindProperty(name).objectReferenceValue;

    private static void AssertTerrainAndRuntimeCapsuleClear(Scene scene, Vector3 position)
    {
        Ray ray = new(position + Vector3.up * 20f, Vector3.down);
        bool hitGround = false;
        RaycastHit nearest = default;
        foreach (Collider candidate in Find<Collider>(scene))
        {
            if (candidate == null || !candidate.enabled || candidate.isTrigger ||
                !candidate.Raycast(ray, out RaycastHit hit, 40f) ||
                Vector3.Angle(hit.normal, Vector3.up) > 60f ||
                (hitGround && hit.distance >= nearest.distance))
                continue;
            hitGround = true;
            nearest = hit;
        }

        Assert.That(hitGround, Is.True, $"{position} has no upward scene-collider support.");
        Assert.That(Mathf.Abs(nearest.point.y - position.y), Is.LessThan(0.15f), $"{position} ground height changed.");
        Assert.That(Vector3.Angle(nearest.normal, Vector3.up), Is.LessThanOrEqualTo(60f));

        AdventureTrailGroundSurvey.RuntimeCapsuleShape capsule = AdventureTrailGroundSurvey.MeasureRuntimeCapsule();
        AdventureTrailGroundSurvey.GetCapsuleAtGround(nearest.point, capsule, out Vector3 lower, out Vector3 upper);
        Physics.SyncTransforms();
        foreach (Collider collider in Physics.OverlapCapsule(lower, upper, capsule.radiusMeters,
                     capsule.collisionMask, QueryTriggerInteraction.Ignore))
        {
            if (collider == null || collider.gameObject.scene != scene || collider is TerrainCollider ||
                collider == nearest.collider)
                continue;
            Assert.Fail($"{position} runtime capsule overlaps body collider '{collider.name}'.");
        }
    }

    private static string ComputeSha256(string path)
    {
        using SHA256 hash = SHA256.Create();
        using FileStream stream = File.OpenRead(path);
        return string.Concat(hash.ComputeHash(stream).Select(value => value.ToString("X2")));
    }

}
