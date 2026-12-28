using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[TestFixture]
public class AdventureTrailSceneSurveyTests
{
    private static readonly Vector3 HauntedVillageSpawn = new(62.96f, 4.47f, -159.491f);

    [Test]
    public void Survey_CapturesCurrentHauntedVillageBaseline()
    {
        AdventureTrailSceneSurvey.Survey survey = AdventureTrailSceneSurvey.CreateSurvey();

        Assert.IsTrue(survey.client.hasPlayerSpawn);
        Assert.That(Vector3.Distance(survey.client.playerSpawnPosition, HauntedVillageSpawn), Is.LessThan(0.001f));
        Assert.That(survey.client.terrains, Is.Not.Empty);
        Assert.IsTrue(survey.client.terrains.Any(terrain => terrain.hasTerrainCollider));

        Assert.AreEqual("HauntedVillage", survey.server.zoneName);
        Assert.AreEqual(1, survey.server.zoneIntId);
        Assert.That(Vector3.Distance(survey.server.respawnPosition, HauntedVillageSpawn), Is.LessThan(0.001f));
        Assert.That(survey.server.terrains, Is.Not.Empty);
        Assert.IsTrue(survey.server.terrains.Any(terrain => terrain.hasTerrainCollider));
        Assert.That(survey.server.boundaries, Is.Not.Empty);
        Assert.IsTrue(survey.server.boundaries.Any(boundary => boundary.targetZoneName == "Zone_2"));
        Assert.That(survey.server.spawners.Any(spawner => spawner.enemyId == "enemy01" && spawner.attackDamage == 4));
        const string expectedLayoutPath = "Assets/_Shared/Resources/Enemy/EnemyFieldLayout.asset";
        Assert.AreEqual(expectedLayoutPath, survey.server.enemyFieldLayoutPath);
        Assert.NotNull(UnityEditor.AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(expectedLayoutPath));
    }

    [Test]
    public void WriteSurvey_WritesReadableJsonAndLeavesScenesUnmodified()
    {
        string outputPath1 = Path.Combine(Path.GetTempPath(), $"adventure-scene-survey-{Guid.NewGuid():N}-1.json");
        string outputPath2 = Path.Combine(Path.GetTempPath(), $"adventure-scene-survey-{Guid.NewGuid():N}-2.json");
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        string clientHashBefore = CalculateAssetHash(AdventureTrailSceneSurvey.ClientScenePath);
        string serverHashBefore = CalculateAssetHash(AdventureTrailSceneSurvey.ServerScenePath);
        try
        {
            AdventureTrailSceneSurvey.WriteSurvey(outputPath1);
            AdventureTrailSceneSurvey.WriteSurvey(outputPath2);

            Assert.IsTrue(File.Exists(outputPath1));
            Assert.IsTrue(File.Exists(outputPath2));
            byte[] firstBytes = File.ReadAllBytes(outputPath1);
            byte[] secondBytes = File.ReadAllBytes(outputPath2);
            CollectionAssert.AreEqual(firstBytes, secondBytes, "同じsceneからのJSON出力が決定的ではありません。");

            string json = File.ReadAllText(outputPath1);
            Assert.That(json, Does.Contain(AdventureTrailSceneSurvey.ClientScenePath));
            Assert.That(json, Does.Contain(AdventureTrailSceneSurvey.ServerScenePath));
            Assert.That(json, Does.Contain("HauntedVillage"));
            Assert.That(json, Does.Contain("enemy01"));

            Assert.AreEqual(clientHashBefore, CalculateAssetHash(AdventureTrailSceneSurvey.ClientScenePath));
            Assert.AreEqual(serverHashBefore, CalculateAssetHash(AdventureTrailSceneSurvey.ServerScenePath));
            AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
        }
        finally
        {
            if (File.Exists(outputPath1))
                File.Delete(outputPath1);
            if (File.Exists(outputPath2))
                File.Delete(outputPath2);
        }
    }

    [Test]
    public void Survey_PreservesPreloadedClientAndServerSceneSetupAndDirtyState()
    {
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene client = SceneManager.GetSceneByPath(AdventureTrailSceneSurvey.ClientScenePath);
        Scene server = SceneManager.GetSceneByPath(AdventureTrailSceneSurvey.ServerScenePath);
        bool clientOpenedByTest = false;
        bool serverOpenedByTest = false;

        try
        {
            if (!client.IsValid() || !client.isLoaded)
            {
                client = EditorSceneManager.OpenScene(AdventureTrailSceneSurvey.ClientScenePath, OpenSceneMode.Additive);
                clientOpenedByTest = true;
            }
            if (!server.IsValid() || !server.isLoaded)
            {
                server = EditorSceneManager.OpenScene(AdventureTrailSceneSurvey.ServerScenePath, OpenSceneMode.Additive);
                serverOpenedByTest = true;
            }

            if (clientOpenedByTest)
                EditorSceneManager.MarkSceneDirty(client);
            if (serverOpenedByTest)
                EditorSceneManager.MarkSceneDirty(server);
            SceneSetup[] preloadedSetup = EditorSceneManager.GetSceneManagerSetup();
            bool clientDirtyBeforeSurvey = client.isDirty;
            bool serverDirtyBeforeSurvey = server.isDirty;

            AdventureTrailSceneSurvey.CreateSurvey();

            AssertSceneSetupEqual(preloadedSetup, EditorSceneManager.GetSceneManagerSetup());
            Assert.IsTrue(SceneManager.GetSceneByPath(AdventureTrailSceneSurvey.ClientScenePath).isLoaded);
            Assert.IsTrue(SceneManager.GetSceneByPath(AdventureTrailSceneSurvey.ServerScenePath).isLoaded);
            Assert.AreEqual(clientDirtyBeforeSurvey, client.isDirty, "preload済みClient sceneのdirty状態を変えてはなりません。");
            Assert.AreEqual(serverDirtyBeforeSurvey, server.isDirty, "preload済みServer sceneのdirty状態を変えてはなりません。");
        }
        finally
        {
            if (serverOpenedByTest && server.IsValid() && server.isLoaded)
                EditorSceneManager.CloseScene(server, removeScene: true);
            if (clientOpenedByTest && client.IsValid() && client.isLoaded)
                EditorSceneManager.CloseScene(client, removeScene: true);
            RestoreSetupWhenSafe(setupBefore);
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    private static string CalculateAssetHash(string assetPath)
    {
        string fullPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", assetPath));
        using var stream = File.OpenRead(fullPath);
        using SHA256 sha256 = SHA256.Create();
        return Convert.ToBase64String(sha256.ComputeHash(stream));
    }

    private static void AssertSceneSetupEqual(SceneSetup[] expected, SceneSetup[] actual)
    {
        Assert.AreEqual(expected.Length, actual.Length, "scene数が変化しました。");
        for (int index = 0; index < expected.Length; index++)
        {
            Assert.AreEqual(expected[index].path, actual[index].path, $"scene[{index}]のpathが変化しました。");
            Assert.AreEqual(expected[index].isLoaded, actual[index].isLoaded, $"scene[{index}]のloaded状態が変化しました。");
            Assert.AreEqual(expected[index].isActive, actual[index].isActive, $"scene[{index}]のactive状態が変化しました。");
        }
    }

    private static void RestoreSetupWhenSafe(SceneSetup[] setupBefore)
    {
        if (setupBefore.Any(setup => setup.isLoaded && !string.IsNullOrEmpty(setup.path)) &&
            setupBefore.Count(setup => setup.isActive) == 1 &&
            setupBefore.All(setup => !setup.isLoaded || !string.IsNullOrEmpty(setup.path)))
        {
            EditorSceneManager.RestoreSceneManagerSetup(setupBefore);
        }
    }
}
