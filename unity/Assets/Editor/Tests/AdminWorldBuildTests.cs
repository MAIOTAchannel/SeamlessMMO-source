using System;
using System.IO;
using NUnit.Framework;
using Seamless.Admin;
using UnityEngine;
using System.Linq;

public class AdminWorldBuildTests
{
    [Test]
    public void ContentSceneBuildStripsBootstrapAndPreservesOriginalFile()
    {
        const string original = "Assets/_Client/Scenes/DebugScene.unity";
        byte[] before = File.ReadAllBytes(original);
        using (var scope = new AdminClientContentBuildScope(new[] { original }))
        {
            Assert.That(scope.BuildScenes, Has.Length.EqualTo(2));
            Assert.That(scope.BuildScenes[0], Is.EqualTo(original));
            var content = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(scope.BuildScenes[1], UnityEditor.SceneManagement.OpenSceneMode.Additive);
            try
            {
                var roots = content.GetRootGameObjects();
                Assert.That(roots.Length, Is.GreaterThan(0));
                Assert.That(roots.Any(AdminSceneContentPolicy.ShouldKeepBootstrapRoot), Is.False);
            }
            finally { UnityEditor.SceneManagement.EditorSceneManager.CloseScene(content, true); }
        }
        Assert.That(Directory.Exists(AdminSceneContentPolicy.GeneratedFolder), Is.False);
        Assert.That(File.ReadAllBytes(original), Is.EqualTo(before));
    }

    [Test]
    public void BuildSafeCatalogContainsUniqueEnemyDefinitions()
    {
        AdminEnemyCatalog catalog = Resources.Load<AdminEnemyCatalog>(AdminEnemyCatalog.ResourcePath);
        Assert.That(catalog, Is.Not.Null);
        Assert.That(catalog.Definitions.Count, Is.GreaterThanOrEqualTo(5));
        Assert.That(catalog.Definitions.All(definition => definition != null), Is.True);
        Assert.That(catalog.Definitions.Select(definition => definition.EnemyId).Distinct().Count(), Is.EqualTo(catalog.Definitions.Count));
        Assert.That(catalog.TryGet("enemy01", out EnemyDefinition slime), Is.True);
        Assert.That(slime.PrefabKey, Is.EqualTo("Entity/Enemy01"));
        Assert.That(catalog.TryGet("../../outside", out _), Is.False);
    }

    [Test]
    public void RejectsUnsavedOrUnsupportedWorld()
    {
        Assert.Throws<InvalidDataException>(() => AdminWorldBuildCli.ValidateWorldScenes(null));
        Assert.Throws<InvalidDataException>(() => AdminWorldBuildCli.ValidateWorldScenes(new AdminWorldDocumentDto
        { WorldId = "world", SchemaVersion = 1, Revision = 0 }));
        Assert.Throws<InvalidDataException>(() => AdminWorldBuildCli.ValidateWorldScenes(new AdminWorldDocumentDto
        { WorldId = "world", SchemaVersion = 2, Revision = 1 }));
    }

    [TestCase("../outside")]
    [TestCase("world/child")]
    [TestCase("world\\child")]
    public void RejectsWorldPathTraversal(string worldId)
    {
        Assert.Throws<InvalidDataException>(() => AdminWorldBuildCli.ValidateWorldScenes(new AdminWorldDocumentDto
        { WorldId = worldId, SchemaVersion = 1, Revision = 1 }));
    }

    [Test]
    public void ValidatesClientAndServerScenePair()
    {
        var world = new AdminWorldDocumentDto
        {
            WorldId = "test-world", SchemaVersion = 1, Revision = 1,
            ZoneSpecifications = new[] { new AdminWorldZoneSpecificationDto
            {
                ZoneName = "test-zone", ClientScene = "Assets/_Client/Scenes/DebugScene.unity",
                ServerScene = "Assets/_Server/Scenes/DebugScene_PP.unity",
            } },
        };
        Assert.DoesNotThrow(() => AdminWorldBuildCli.ValidateWorldScenes(world));
        world.ZoneSpecifications[0].ServerScene = "Assets/_Client/Scenes/DebugScene.unity";
        Assert.Throws<InvalidDataException>(() => AdminWorldBuildCli.ValidateWorldScenes(world));
    }
}
