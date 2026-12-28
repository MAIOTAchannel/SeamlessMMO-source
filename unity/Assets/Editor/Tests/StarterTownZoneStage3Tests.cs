using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[TestFixture]
public sealed class StarterTownZoneStage3Tests
{
    [Test]
    public void Ownership_UsesFinalHalfOpenRectanglesAtBothTJunctions()
    {
        AssertOwner(new Vector3(-255f, 20f, -100f), "StarterTown");
        AssertOwner(new Vector3(-255.01f, 20f, -100f), "StarterTownWest");
        AssertOwner(new Vector3(-255f, 20f, -100.01f), "StarterTownSouth");
        AssertOwner(new Vector3(-255.01f, 20f, -100.01f), "StarterTownWest");
        AssertOwner(new Vector3(-10f, 20f, -100f), "StarterTownEast");
        AssertOwner(new Vector3(-10.01f, 20f, -100f), "StarterTown");
        AssertOwner(new Vector3(-10f, 20f, -100.01f), "StarterTownEast");
        AssertOwner(new Vector3(-10.01f, 20f, -100.01f), "StarterTownSouth");
        Assert.That(StarterTownZoneTopology.TryResolveOwner(new Vector3(550f, 20f, 0f), out _), Is.False);
        Assert.That(StarterTownZoneTopology.TryResolveOwner(new Vector3(0f, 20f, 650f), out _), Is.False);
    }

    [Test]
    public void TransferTarget_FollowsActualPositionForEveryAdjacentOwnershipChangeAndRejectsFastNonAdjacentCross()
    {
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTown", new Vector3(-300f, 10f, 0f)), Is.EqualTo("StarterTownWest"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTown", new Vector3(30f, 10f, 0f)), Is.EqualTo("StarterTownEast"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTown", new Vector3(-100f, 10f, -200f)), Is.EqualTo("StarterTownSouth"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownWest", new Vector3(-100f, 10f, 0f)), Is.EqualTo("StarterTown"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownWest", new Vector3(-100f, 10f, -200f)), Is.EqualTo("StarterTownSouth"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownEast", new Vector3(-100f, 10f, 0f)), Is.EqualTo("StarterTown"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownEast", new Vector3(-100f, 10f, -200f)), Is.EqualTo("StarterTownSouth"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownSouth", new Vector3(-100f, 10f, 0f)), Is.EqualTo("StarterTown"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownSouth", new Vector3(-300f, 10f, -200f)), Is.EqualTo("StarterTownWest"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownSouth", new Vector3(30f, 10f, -200f)), Is.EqualTo("StarterTownEast"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTownWest", new Vector3(30f, 10f, 0f)), Is.Empty,
            "West to East is not one of the five Stage 3 adjacency pairs, so the source fails closed before Gateway rejects it.");
        Assert.That(StarterTownZoneRoutingPolicy.ResolveTransferTarget("StarterTown", new Vector3(-100f, 10f, 0f)), Is.Empty);
    }

    [Test]
    public void PrewarmAndTransferGate_AreDeterministicAtTJunctionAndRejectDuplicateRequests()
    {
        Assert.That(StarterTownZoneRoutingPolicy.ResolvePrewarmTarget(
            "StarterTown", new Vector3(-254f, 10f, -99f), Vector3.left, 30f), Is.EqualTo("StarterTownWest"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolvePrewarmTarget(
            "StarterTown", new Vector3(-11f, 10f, -99f), Vector3.right, 30f), Is.EqualTo("StarterTownEast"));
        Assert.That(StarterTownZoneRoutingPolicy.ResolvePrewarmTarget(
            "StarterTown", new Vector3(-100f, 10f, -99f), Vector3.back, 30f), Is.EqualTo("StarterTownSouth"));

        Assert.That(StarterTownZoneRoutingPolicy.ShouldIssueTransfer("StarterTownWest", string.Empty, 0f, 3f), Is.True);
        Assert.That(StarterTownZoneRoutingPolicy.ShouldIssueTransfer("StarterTownWest", "StarterTownWest", 2.99f, 3f), Is.False);
        Assert.That(StarterTownZoneRoutingPolicy.ShouldIssueTransfer("StarterTownEast", "StarterTownWest", 2.99f, 3f), Is.False,
            "An in-flight request suppresses all duplicate targets until its bounded lifetime expires.");
        Assert.That(StarterTownZoneRoutingPolicy.ShouldIssueTransfer("StarterTownWest", "StarterTownWest", 3f, 3f), Is.True);
    }

    [Test]
    public void OptInComponents_RejectUnknownZonesAndPreserveInstalledZoneIdentity()
    {
        var root = new GameObject("StarterTownZoneStage3Test");
        try
        {
            var router = root.AddComponent<StarterTownZoneRouter>();
            router.ConfigureForEditor("StarterTownSouth", 24);
            Assert.That(router.LogicalZoneName, Is.EqualTo("StarterTownSouth"));
            Assert.That(router.ZoneIntId, Is.EqualTo(24));

            var guard = root.AddComponent<StarterTownEnemyOwnershipGuard>();
            guard.ConfigureForEditor("StarterTownSouth");
            Assert.That(guard.LogicalZoneName, Is.EqualTo("StarterTownSouth"));
            Assert.Throws<System.ArgumentException>(() => router.ConfigureForEditor("OtherZone", 99));
        }
        finally
        {
            Object.DestroyImmediate(root);
        }
    }

    [Test]
    public void InstallationManifest_MapsFourLogicalZonesToSharedStarterTownClientServerFiles()
    {
        string json = StarterTownZoneStage3Installer.CreateInstallationManifestJson();
        Assert.That(json, Does.Contain("\"schemaVersion\": 1"));
        Assert.That(json, Does.Contain("\"stage\": \"startertown-zone-stage3\""));
        Assert.That(json, Does.Contain("\"launchEnabled\": true"));
        Assert.That(json, Does.Contain("\"runtimeEnabled\": true"));
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
        {
            Assert.That(json, Does.Contain($"\"logicalName\": \"{zone.ZoneName}\""));
            Assert.That(json, Does.Contain($"\"scenePath\": \"{zone.ScenePath}\""));
            Assert.That(json, Does.Contain($"\"runtimeZoneIntId\": {zone.ZoneIntId}"));
        }
        Assert.That(StarterTownZonePartitionGenerator.Manifest.Select(zone => zone.ScenePath).Distinct().Count(), Is.EqualTo(4));
    }

    [Test]
    public void ClientBuildScenes_PreserveFrontendAndSelectStarterTownAsFirstGameplayScene()
    {
        Assert.That(StarterTownZoneStage3Installer.ClientBuildScenes, Is.EqualTo(new[]
        {
            "Assets/_Client/Scenes/StartScene.unity",
            "Assets/_Client/Scenes/LoginScene.unity",
            StarterTownZonePartitionGenerator.ClientScenePath,
        }));
    }

    [Test]
    public void AdminCatalogBuildPreprocessor_UsesActiveStage3ManifestAndRejectsInvalidProfile()
    {
        var legacy = AdminEnemyCatalogBuilder.CreateWorldSceneEntries(null);
        Assert.That(legacy.Single(entry => entry.ZoneName == "StarterTown").ServerScene,
            Is.EqualTo(StarterTownZonePartitionGenerator.LegacyServerScenePath));

        string manifest = StarterTownZoneStage3Installer.CreateInstallationManifestJson();
        var stage3 = AdminEnemyCatalogBuilder.CreateWorldSceneEntries(manifest);
        Assert.That(stage3.Length, Is.EqualTo(legacy.Length + 3));
        Assert.That(stage3.Where(entry => !entry.ZoneName.StartsWith("StarterTown"))
            .Select(entry => (entry.ZoneName, entry.ClientScene, entry.ServerScene)),
            Is.EqualTo(legacy.Where(entry => !entry.ZoneName.StartsWith("StarterTown"))
                .Select(entry => (entry.ZoneName, entry.ClientScene, entry.ServerScene))));
        foreach (StarterTownZonePartitionGenerator.ZoneDefinition zone in StarterTownZonePartitionGenerator.Manifest)
        {
            var entry = stage3.Single(candidate => candidate.ZoneName == zone.ZoneName);
            Assert.That(entry.ClientScene, Is.EqualTo(StarterTownZonePartitionGenerator.ClientScenePath));
            Assert.That(entry.ServerScene, Is.EqualTo(zone.ScenePath));
        }
        Assert.Throws<InvalidDataException>(() => AdminEnemyCatalogBuilder.CreateWorldSceneEntries("{}"));
        Assert.Throws<InvalidDataException>(() => AdminEnemyCatalogBuilder.CreateWorldSceneEntries(
            manifest.Replace("\"runtimeEnabled\": true", "\"runtimeEnabled\": false")));
        Assert.Throws<InvalidDataException>(() => AdminEnemyCatalogBuilder.CreateWorldSceneEntries(
            manifest.Replace("StarterTownWest.unity", "StarterTown.unity")));
    }

    [Test]
    public void ClientInstaller_AddsCorePacketHandlersOnceAndKeepsOnlineLogin()
    {
        SceneSetup[] setup = EditorSceneManager.GetSceneManagerSetup();
        if (SceneManager.GetAllScenes().Any(current => current.isLoaded && current.isDirty))
            Assert.Ignore("Save dirty scenes before running the Stage 3 client installer test.");
        Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        try
        {
            StarterTownZoneStage3Installer.ConfigureClientRuntimeForEditor(scene);
            StarterTownZoneStage3Installer.ConfigureClientRuntimeForEditor(scene);
            Client client = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Client>(true)).Single();
            Assert.That(scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<ClientEntitySystem>(true)).Count(), Is.EqualTo(1));
            Assert.That(scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<ClientMovementSystem>(true)).Count(), Is.EqualTo(1));
            Assert.That(client.GetComponent<ClientZoneCoordinateFrame>(), Is.Not.Null);
            Assert.That(scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<AdminZoneSceneResolver>(true)).Count(), Is.EqualTo(1));
            Assert.That(client.GetComponent<AdminZoneSceneResolver>(), Is.Not.Null);
            Assert.That(client.gameObject.name, Is.EqualTo("NetworkManager"));
            var serialized = new SerializedObject(client);
            Assert.That(serialized.FindProperty("initialZoneName").stringValue, Is.EqualTo("StarterTown"));
            Assert.That(serialized.FindProperty("useDevToken").boolValue, Is.False);
            Assert.That(serialized.FindProperty("skipTitleScreen").boolValue, Is.False);
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.CloseScene(scene, true);
            if (setup.Any(previous => previous.isLoaded && previous.isActive))
                EditorSceneManager.RestoreSceneManagerSetup(setup);
            else
                EditorSceneManager.OpenScene(StarterTownZonePartitionGenerator.ClientScenePath, OpenSceneMode.Single);
        }
    }

    private static void AssertOwner(Vector3 position, string expected)
    {
        Assert.That(StarterTownZoneTopology.TryResolveOwner(position, out StarterTownZoneTopology.Zone owner), Is.True, position.ToString());
        Assert.That(owner.Name, Is.EqualTo(expected), position.ToString());
    }
}
