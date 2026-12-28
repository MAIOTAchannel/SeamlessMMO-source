using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

[TestFixture]
public class AdventureTrailGroundSurveyTests
{
    private const string ExpectedTerrainAssetPath =
        "Assets/Hivemind/HauntedVillage/HDRP (Default)/Art/Terrain/New Terrain.asset";

    [Test]
    public void Survey_ProducesFiniteTerrainOnlyGroundCandidates()
    {
        AdventureTrailGroundSurvey.Survey survey = AdventureTrailGroundSurvey.CreateSurvey();

        Assert.AreEqual(AdventureTrailGroundSurvey.ExpectedProbeCount, survey.probes.Count);
        for (int eastIndex = 0; eastIndex < AdventureTrailGroundSurvey.EastColumnCount; eastIndex++)
        {
            for (int rowIndex = 0; rowIndex < AdventureTrailGroundSurvey.NorthSouthRowCount; rowIndex++)
            {
                int probeIndex = eastIndex * AdventureTrailGroundSurvey.NorthSouthRowCount + rowIndex;
                Vector2 requestedXZ = survey.probes[probeIndex].requestedXZ;
                float expectedX = survey.originSpawnPosition.x +
                                  eastIndex * AdventureTrailGroundSurvey.EastStepMeters;
                float expectedZ = survey.originSpawnPosition.z +
                                  (rowIndex - AdventureTrailGroundSurvey.NorthSouthRowCount / 2) *
                                  AdventureTrailGroundSurvey.NorthSouthStepMeters;
                Assert.That(requestedXZ.x, Is.EqualTo(expectedX).Within(0.001f), $"probe[{probeIndex}] X");
                Assert.That(requestedXZ.y, Is.EqualTo(expectedZ).Within(0.001f), $"probe[{probeIndex}] Z");
            }
        }

        Assert.That(survey.probes.Count(probe => probe.hasGroundHit), Is.GreaterThan(0));
        foreach (AdventureTrailGroundSurvey.ProbeResult probe in survey.probes.Where(probe => probe.hasGroundHit))
        {
            AssertVectorIsFinite(probe.hitPosition);
            AssertVectorIsFinite(probe.normal);
            Assert.That(float.IsNaN(probe.slopeDegrees) || float.IsInfinity(probe.slopeDegrees), Is.False);
            Assert.That(probe.slopeDegrees, Is.InRange(0f, 90f));
            Assert.AreEqual(ExpectedTerrainAssetPath, probe.terrainAssetPath);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<TerrainData>(probe.terrainAssetPath));
            CollectionAssert.IsOrdered(probe.blockingColliderPaths, StringComparer.Ordinal);
        }
    }

    [Test]
    public void Survey_DoesNotLoseClientBlockerWhenAnotherSceneHasMoreThan128Overlaps()
    {
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule = AdventureTrailGroundSurvey.MeasureRuntimeCapsule();
        AdventureTrailGroundSurvey.ProbeResult targetProbe =
            AdventureTrailGroundSurvey.CreateSurvey().probes.First(probe => probe.hasGroundHit);
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene clientScene = default;
        Scene noiseScene = default;
        GameObject targetBlocker = null;
        var foreignBlockers = new System.Collections.Generic.List<GameObject>();
        bool createdNoiseScene = false;

        try
        {
            clientScene = EditorSceneManager.OpenScene(
                AdventureTrailGroundSurvey.ClientScenePath,
                OpenSceneMode.Additive);

            targetBlocker = CreateOverlappingBox(
                "AdventureSurveyTargetBlocker",
                targetProbe.hitPosition,
                clientScene);

            for (int sceneIndex = 0; sceneIndex < SceneManager.sceneCount; sceneIndex++)
            {
                Scene candidate = SceneManager.GetSceneAt(sceneIndex);
                if (candidate != clientScene && candidate.isLoaded)
                {
                    noiseScene = candidate;
                    break;
                }
            }
            if (!noiseScene.IsValid())
            {
                noiseScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                createdNoiseScene = true;
            }

            for (int index = 0; index < 160; index++)
            {
                foreignBlockers.Add(CreateOverlappingBox(
                    $"AdventureSurveyForeignBlocker_{index:D3}",
                    targetProbe.hitPosition,
                    noiseScene));
            }

            Physics.SyncTransforms();
            AdventureTrailGroundSurvey.GetCapsuleAtGround(
                targetProbe.hitPosition,
                runtimeCapsule,
                out Vector3 lowerCenter,
                out Vector3 upperCenter);
            Assert.That(
                Physics.OverlapCapsule(
                    lowerCenter,
                    upperCenter,
                    runtimeCapsule.radiusMeters,
                    runtimeCapsule.collisionMask,
                    QueryTriggerInteraction.Ignore).Length,
                Is.GreaterThan(128),
                "回帰条件として128件を超えるCollider重なりが必要です。");

            AdventureTrailGroundSurvey.Survey crowdedSurvey = AdventureTrailGroundSurvey.CreateSurvey();
            AdventureTrailGroundSurvey.ProbeResult surveyedProbe = crowdedSurvey.probes.Single(probe =>
                Vector2.Distance(probe.requestedXZ, targetProbe.requestedXZ) < 0.001f);

            CollectionAssert.Contains(
                surveyedProbe.blockingColliderPaths,
                "AdventureSurveyTargetBlocker",
                "別sceneの多数ColliderによってClient sceneのblockerを欠落させてはなりません。");
        }
        finally
        {
            if (targetBlocker != null)
                UnityEngine.Object.DestroyImmediate(targetBlocker);
            foreach (GameObject foreignBlocker in foreignBlockers)
            {
                if (foreignBlocker != null)
                    UnityEngine.Object.DestroyImmediate(foreignBlocker);
            }
            if (createdNoiseScene && noiseScene.IsValid() && noiseScene.isLoaded)
                EditorSceneManager.CloseScene(noiseScene, removeScene: true);
            if (clientScene.IsValid() && clientScene.isLoaded)
                EditorSceneManager.CloseScene(clientScene, removeScene: true);
            if (setupBefore.Any(setup => setup.isLoaded && !string.IsNullOrEmpty(setup.path)) &&
                setupBefore.Count(setup => setup.isActive) == 1 &&
                setupBefore.All(setup => !setup.isLoaded || !string.IsNullOrEmpty(setup.path)))
            {
                EditorSceneManager.RestoreSceneManagerSetup(setupBefore);
            }
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void Survey_UsesRuntimeCapsuleRadiusAndCollisionMaskAtBoundary()
    {
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule = AdventureTrailGroundSurvey.MeasureRuntimeCapsule();
        AdventureTrailGroundSurvey.ProbeResult targetProbe =
            AdventureTrailGroundSurvey.CreateSurvey().probes.First(probe => probe.hasGroundHit);
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene clientScene = default;
        GameObject boundaryBlocker = null;

        try
        {
            clientScene = EditorSceneManager.OpenScene(
                AdventureTrailGroundSurvey.ClientScenePath,
                OpenSceneMode.Additive);
            boundaryBlocker = new GameObject("AdventureSurveyRuntimeRadiusBoundary");
            SceneManager.MoveGameObjectToScene(boundaryBlocker, clientScene);
            boundaryBlocker.transform.position = targetProbe.hitPosition + new Vector3(0.48f, 1.05f, 0f);
            BoxCollider boundaryCollider = boundaryBlocker.AddComponent<BoxCollider>();
            boundaryCollider.size = new Vector3(0.02f, 0.5f, 0.2f);
            Physics.SyncTransforms();

            AdventureTrailGroundSurvey.GetCapsuleAtGround(
                targetProbe.hitPosition,
                runtimeCapsule,
                out Vector3 runtimeLower,
                out Vector3 runtimeUpper);
            Assert.That(runtimeCapsule.radiusMeters, Is.EqualTo(0.5f).Within(0.0001f));
            Assert.That(runtimeCapsule.heightMeters, Is.EqualTo(2f).Within(0.0001f));
            Assert.IsTrue(Physics.OverlapCapsule(
                runtimeLower,
                runtimeUpper,
                runtimeCapsule.radiusMeters,
                runtimeCapsule.collisionMask,
                QueryTriggerInteraction.Ignore).Any(collider => collider == boundaryCollider));

            var previousFixedCapsule = new AdventureTrailGroundSurvey.RuntimeCapsuleShape
            {
                axis = Vector3.up,
                radiusMeters = 0.45f,
                heightMeters = 1.8f,
                collisionMask = runtimeCapsule.collisionMask,
            };
            AdventureTrailGroundSurvey.GetCapsuleAtGround(
                targetProbe.hitPosition,
                previousFixedCapsule,
                out Vector3 previousLower,
                out Vector3 previousUpper);
            Assert.IsFalse(Physics.OverlapCapsule(
                previousLower,
                previousUpper,
                previousFixedCapsule.radiusMeters,
                previousFixedCapsule.collisionMask,
                QueryTriggerInteraction.Ignore).Any(collider => collider == boundaryCollider));

            AdventureTrailGroundSurvey.Survey surveyed = AdventureTrailGroundSurvey.CreateSurvey();
            AdventureTrailGroundSurvey.ProbeResult surveyedProbe = surveyed.probes.Single(probe =>
                Vector2.Distance(probe.requestedXZ, targetProbe.requestedXZ) < 0.001f);
            Assert.AreEqual(AdventureTrailGroundSurvey.RuntimePlayerPrefabPath, surveyed.runtimeCapsule.prefabPath);
            Assert.AreEqual(runtimeCapsule.collisionMask, surveyed.runtimeCapsule.collisionMask);
            CollectionAssert.Contains(surveyedProbe.blockingColliderPaths, boundaryBlocker.name);
        }
        finally
        {
            if (boundaryBlocker != null)
                UnityEngine.Object.DestroyImmediate(boundaryBlocker);
            if (clientScene.IsValid() && clientScene.isLoaded)
                EditorSceneManager.CloseScene(clientScene, removeScene: true);
            RestoreSetupWhenSafe(setupBefore);
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void WriteSurvey_IsDeterministicAndPreservesSceneState()
    {
        string firstOutput = Path.Combine(
            Path.GetTempPath(),
            $"adventure-ground-survey-{Guid.NewGuid():N}-1.json");
        string secondOutput = Path.Combine(
            Path.GetTempPath(),
            $"adventure-ground-survey-{Guid.NewGuid():N}-2.json");
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        string clientHashBefore = CalculateAssetHash(AdventureTrailGroundSurvey.ClientScenePath);
        byte[] firstBytes = null;
        byte[] secondBytes = null;
        string clientHashAfter = null;
        SceneSetup[] setupAfter = null;

        try
        {
            AdventureTrailGroundSurvey.WriteSurvey(firstOutput);
            AdventureTrailGroundSurvey.WriteSurvey(secondOutput);
            firstBytes = File.ReadAllBytes(firstOutput);
            secondBytes = File.ReadAllBytes(secondOutput);
            clientHashAfter = CalculateAssetHash(AdventureTrailGroundSurvey.ClientScenePath);
            setupAfter = EditorSceneManager.GetSceneManagerSetup();
        }
        finally
        {
            if (File.Exists(firstOutput))
                File.Delete(firstOutput);
            if (File.Exists(secondOutput))
                File.Delete(secondOutput);
        }

        Assert.IsFalse(File.Exists(firstOutput));
        Assert.IsFalse(File.Exists(secondOutput));
        Assert.IsNotNull(firstBytes);
        Assert.IsNotNull(secondBytes);
        CollectionAssert.AreEqual(firstBytes, secondBytes, "同じ固定gridのJSON出力が決定的ではありません。");
        Assert.That(firstBytes.Length, Is.GreaterThan(0));
        Assert.That(firstBytes.Length < 3 ||
                    firstBytes[0] != 0xEF || firstBytes[1] != 0xBB || firstBytes[2] != 0xBF,
            Is.True,
            "JSONにUTF-8 BOMを付けない。");
        Assert.AreEqual(clientHashBefore, clientHashAfter);
        AssertSceneSetupEqual(setupBefore, setupAfter);
    }

    private static void AssertVectorIsFinite(Vector3 value)
    {
        Assert.IsFalse(float.IsNaN(value.x) || float.IsInfinity(value.x));
        Assert.IsFalse(float.IsNaN(value.y) || float.IsInfinity(value.y));
        Assert.IsFalse(float.IsNaN(value.z) || float.IsInfinity(value.z));
    }

    private static GameObject CreateOverlappingBox(string name, Vector3 groundPosition, Scene scene)
    {
        var gameObject = new GameObject(name);
        if (gameObject.scene != scene)
            SceneManager.MoveGameObjectToScene(gameObject, scene);
        gameObject.transform.position = groundPosition + Vector3.up * 0.9f;
        BoxCollider collider = gameObject.AddComponent<BoxCollider>();
        collider.size = new Vector3(0.5f, 1.8f, 0.5f);
        return gameObject;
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
        Assert.IsNotNull(actual);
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
