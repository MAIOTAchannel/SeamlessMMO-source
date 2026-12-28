using System;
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
public class AdventureTrailRouteSurveyTests
{
    private const float CanonicalFloatEpsilon = 0.0001f;

    [Test]
    public void RuntimeReportPrecision_CanonicalizesSubCentimeterPhysicsJitterWithoutChangingToleranceDecisions()
    {
        Assert.That(AdventureTrailRouteSurvey.CanonicalizeRuntimeReportDistance(58.001415f), Is.EqualTo(58f).Within(CanonicalFloatEpsilon));
        Assert.That(AdventureTrailRouteSurvey.CanonicalizeRuntimeReportDistance(58.001426f), Is.EqualTo(58f).Within(CanonicalFloatEpsilon));
        Assert.That(AdventureTrailRouteSurvey.CanonicalizeRuntimeReportDistance(-131.600372f), Is.EqualTo(-131.6f).Within(CanonicalFloatEpsilon));
        Assert.That(AdventureTrailRouteSurvey.CanonicalizeRuntimeReportDistance(-131.600509f), Is.EqualTo(-131.6f).Within(CanonicalFloatEpsilon));
        Assert.That(AdventureTrailRouteSurvey.CanonicalizeRuntimeReportDistance(0.116974f), Is.EqualTo(0.12f).Within(CanonicalFloatEpsilon));
        Assert.That(AdventureTrailRouteSurvey.CanonicalizeRuntimeReportDistance(0.117106f), Is.EqualTo(0.12f).Within(CanonicalFloatEpsilon));

        // 到達判定は report 値でなく raw 値を使う。非到達 edge も表示上は許容値外に残す。
        Assert.That(0.2049f <= 0.2f, Is.False);
        Assert.That(
            AdventureTrailRouteSurvey.CanonicalizeRemainingDistanceForReport(0.2049f, reachedWaypoint: false),
            Is.EqualTo(0.21f).Within(CanonicalFloatEpsilon));
    }

    [Test]
    public void Survey_FindsAtLeastOneContinuousRouteAndEveryReportedEdgePasses()
    {
        AdventureTrailRouteSurvey.Survey survey = AdventureTrailRouteSurvey.CreateSurvey();

        Assert.AreEqual("target_scene_terrain_or_upward_scene_collider_surface; multilayer_reachability_excludes_roofs", survey.acceptanceCriteria.groundRule);
        Assert.That(survey.grid.totalPoints, Is.GreaterThanOrEqualTo(survey.grid.columns * survey.grid.rows));
        Assert.That(survey.grid.walkablePoints, Is.GreaterThan(0));
        Assert.That(survey.grid.connectedPoints, Is.GreaterThan(0));
        Assert.IsTrue(survey.grid.connectedComponent.available);
        Assert.That(survey.eastCandidates, Is.Not.Empty);
        Assert.That(survey.recommendedEastCandidateIndex, Is.GreaterThanOrEqualTo(0));

        AdventureTrailRouteSurvey.RouteCandidate route = survey.eastCandidates[survey.recommendedEastCandidateIndex];
        Assert.IsTrue(route.routeFound, route.failureReason);
        Assert.That(
            survey.grid.connectedComponent.furthestEast.x,
            Is.GreaterThanOrEqualTo(route.endpoint.x),
            "連結成分の最東端は、採用した東側候補より東まで到達している必要があります。");
        Assert.That(route.path.Count, Is.GreaterThan(1));
        Assert.AreEqual(route.path.Count - 1, route.edges.Count);
        Assert.IsTrue(route.runtimeValidation.executed);
        Assert.IsTrue(route.runtimeValidation.reachedEndpoint, route.runtimeValidation.failureReason);
        Assert.IsTrue(survey.runtimeSearch.converged, survey.runtimeSearch.failureReason);
        Assert.IsFalse(survey.runtimeSearch.exhausted);
        Assert.IsFalse(survey.runtimeSearch.inconclusive);
        Assert.AreEqual(route.edges.Count, route.runtimeValidation.edges.Count);
        Assert.That(route.runtimeValidation.totalTicks, Is.GreaterThan(0));
        foreach (AdventureTrailRouteSurvey.RuntimeEdgeValidation runtimeEdge in route.runtimeValidation.edges)
        {
            Assert.IsTrue(runtimeEdge.reachedWaypoint, $"edge {runtimeEdge.edgeIndex}: {runtimeEdge.remainingPlanarDistanceMeters}m");
            Assert.That(runtimeEdge.ticks, Is.GreaterThan(0));
            Assert.That(runtimeEdge.remainingPlanarDistanceMeters, Is.LessThanOrEqualTo(0.2f));
        }
        AdventureTrailRouteSurvey.RuntimeReplaySafety safety = route.runtimeValidation.safety;
        Assert.IsTrue(safety.finalSettled);
        Assert.IsTrue(safety.finalGrounded);
        Assert.IsTrue(safety.finalSupportHeightConsistent);
        Assert.IsFalse(safety.voidDetected);
        Assert.IsFalse(safety.penetrationDetected);
        Assert.IsTrue(safety.allAirborneExcursionsRegrounded);
        foreach (AdventureTrailRouteSurvey.RuntimeAirborneExcursion excursion in safety.airborneExcursions)
        {
            Assert.IsTrue(excursion.regrounded);
            Assert.That(excursion.ticks, Is.LessThanOrEqualTo(safety.maximumAirborneTicks));
            Assert.That(excursion.planarDistanceMeters, Is.LessThanOrEqualTo(safety.maximumAirbornePlanarDistanceMeters));
            Assert.IsFalse(excursion.exceededTickLimit);
            Assert.IsFalse(excursion.exceededPlanarDistanceLimit);
        }
        for (int index = 0; index < survey.eastCandidates.Count; index++)
        {
            if (index == survey.recommendedEastCandidateIndex)
                continue;
            AdventureTrailRouteSurvey.RouteCandidate summary = survey.eastCandidates[index];
            Assert.IsEmpty(summary.path);
            Assert.IsEmpty(summary.edges);
            Assert.IsEmpty(summary.runtimeValidation.edges);
        }
        Assert.That(JsonUtility.ToJson(survey, prettyPrint: false).Length, Is.LessThan(300_000));
        Assert.IsTrue(survey.placementCandidates.seam.available);
        Assert.IsTrue(survey.placementCandidates.node.available);
        Assert.IsTrue(survey.placementCandidates.respawn.available);

        foreach (AdventureTrailRouteSurvey.RouteEdge edge in route.edges)
        {
            Assert.That(edge.planarDistanceMeters, Is.EqualTo(AdventureTrailRouteSurvey.GridStepMeters).Within(0.01f));
            Assert.That(edge.endpointMaximumSlopeDegrees, Is.LessThanOrEqualTo(survey.acceptanceCriteria.maximumTerrainSlopeDegrees));
            Assert.That(edge.uphillStepMeters, Is.LessThanOrEqualTo(AdventureTrailRouteSurvey.MaxUphillStepMeters));
            Assert.That(edge.downhillDropMeters, Is.LessThanOrEqualTo(AdventureTrailRouteSurvey.MaxDownhillDropMeters));
            Assert.IsTrue(edge.slopePasses);
            Assert.IsTrue(edge.stepPasses);
            Assert.IsTrue(edge.colliderPasses, string.Join(", ", edge.blockingColliderPaths));
            Assert.IsEmpty(edge.blockingColliderPaths);
        }
    }

    [Test]
    public void Survey_UsesTerrainAsGroundAndDoesNotTreatFootLevelRoadAsABodyBlocker()
    {
        AdventureTrailRouteSurvey.Survey baseline = AdventureTrailRouteSurvey.CreateSurvey();
        Vector3 terrainGround = GetRecommendedRoute(baseline).path[0];
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene clientScene = default;
        GameObject road = null;
        GameObject roof = null;

        try
        {
            clientScene = EditorSceneManager.OpenScene(
                AdventureTrailRouteSurvey.ClientScenePath,
                OpenSceneMode.Additive);
            road = CreateBox(
                "AdventureRouteSurveyFootLevelRoad",
                terrainGround + Vector3.up * 0.1f,
                new Vector3(0.4f, 0.2f, 0.4f),
                clientScene);
            roof = CreateBox(
                "AdventureRouteSurveyRoof",
                terrainGround + Vector3.up * 5f,
                new Vector3(2f, 0.2f, 2f),
                clientScene);
            Physics.SyncTransforms();

            AdventureTrailRouteSurvey.Survey surveyed = AdventureTrailRouteSurvey.CreateSurvey();
            AdventureTrailRouteSurvey.RouteCandidate route = surveyed.eastCandidates
                .First(candidate => candidate.routeFound);

            Assert.That(
                surveyed.selectedSpawnSurface.position.y,
                Is.LessThan(roof.transform.position.y - 1f),
                "非Terrainの屋根Colliderをspawnから到達可能なgroundとして採用してはなりません。");
            Assert.IsTrue(route.routeFound, "足元より低い路面Colliderをbody blockerとして扱ってはなりません。");
        }
        finally
        {
            if (road != null)
                UnityEngine.Object.DestroyImmediate(road);
            if (roof != null)
                UnityEngine.Object.DestroyImmediate(roof);
            if (clientScene.IsValid() && clientScene.isLoaded)
                EditorSceneManager.CloseScene(clientScene, removeScene: true);
            RestoreSetupWhenSafe(setupBefore);
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void RuntimeCapsuleCast_IsConservativeForLowObstacle_PlayerMovementReachesWaypoint()
    {
        AdventureTrailRouteSurvey.Survey baseline = AdventureTrailRouteSurvey.CreateSurvey();
        AdventureTrailRouteSurvey.RouteEdge routeEdge = GetRecommendedRoute(baseline).edges.First();
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene clientScene = default;
        GameObject lowObstacle = null;

        try
        {
            clientScene = EditorSceneManager.OpenScene(
                AdventureTrailRouteSurvey.ClientScenePath,
                OpenSceneMode.Additive);
            AdventureTrailRouteSurvey.RouteEdge beforeObstacle =
                AdventureTrailRouteSurvey.InspectRuntimeEdgeForTesting(clientScene, routeEdge.from, routeEdge.to);
            Assert.IsTrue(beforeObstacle.colliderPasses, string.Join(", ", beforeObstacle.blockingColliderPaths));

            Vector3 planarDirection = routeEdge.to - routeEdge.from;
            planarDirection.y = 0f;
            planarDirection.Normalize();
            bool travelsEastWest = Mathf.Abs(planarDirection.x) > Mathf.Abs(planarDirection.z);
            AdventureTrailGroundSurvey.RuntimeCapsuleShape capsule = AdventureTrailGroundSurvey.MeasureRuntimeCapsule();
            Vector3 startRoot = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(routeEdge.from, capsule);
            lowObstacle = CreateBox(
                "AdventureRouteSurveyLowObstacle",
                startRoot + planarDirection * 0.5f + Vector3.up * 0.25f,
                travelsEastWest ? new Vector3(0.3f, 0.5f, 2f) : new Vector3(2f, 0.5f, 0.3f),
                clientScene);
            Physics.SyncTransforms();

            AdventureTrailRouteSurvey.RouteEdge afterObstacle =
                AdventureTrailRouteSurvey.InspectRuntimeEdgeForTesting(clientScene, routeEdge.from, routeEdge.to);
            Assert.IsFalse(afterObstacle.colliderPasses, "geometry候補生成は0.5mの非support障害物を保守的に除外します。");
            CollectionAssert.Contains(afterObstacle.blockingColliderPaths, lowObstacle.name);

            MovementReplay replay = ReplayNormalMove(clientScene, routeEdge.from, routeEdge.to);
            Assert.IsTrue(
                replay.reachedWaypoint,
                $"0.5m障害物は実PlayerMovementが通常Moveで越えられる実測です。fixed tick progress: {string.Join(", ", replay.progressByTick)}; grounded: {string.Join(", ", replay.groundedByTick)}");
        }
        finally
        {
            if (lowObstacle != null)
                UnityEngine.Object.DestroyImmediate(lowObstacle);
            if (clientScene.IsValid() && clientScene.isLoaded)
                EditorSceneManager.CloseScene(clientScene, removeScene: true);
            RestoreSetupWhenSafe(setupBefore);
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void RuntimeCapsuleAndPlayerMovement_RejectHighBodyBlocker()
    {
        AdventureTrailRouteSurvey.RouteEdge routeEdge = GetFirstRouteEdge();
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene clientScene = default;
        GameObject blocker = null;

        try
        {
            clientScene = EditorSceneManager.OpenScene(AdventureTrailRouteSurvey.ClientScenePath, OpenSceneMode.Additive);
            Vector3 direction = GetPlanarDirection(routeEdge);
            Vector3 startRoot = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(
                routeEdge.from,
                AdventureTrailGroundSurvey.MeasureRuntimeCapsule());
            blocker = CreateBodyBlocker("AdventureRouteSurveyHighBodyBlocker", startRoot + direction * 0.8f, direction);
            SceneManager.MoveGameObjectToScene(blocker, clientScene);
            Physics.SyncTransforms();

            AdventureTrailRouteSurvey.RouteEdge edge =
                AdventureTrailRouteSurvey.InspectRuntimeEdgeForTesting(clientScene, routeEdge.from, routeEdge.to);
            Assert.IsFalse(edge.colliderPasses);
            CollectionAssert.Contains(edge.blockingColliderPaths, blocker.name);

            MovementReplay replay = ReplayNormalMove(clientScene, routeEdge.from, routeEdge.to);
            Assert.IsFalse(replay.reachedWaypoint, $"high blockerを通常Moveで通過しました: {string.Join(", ", replay.progressByTick)}");
            Assert.That(replay.progressByTick.Last(), Is.LessThan(0.5f));
        }
        finally
        {
            if (blocker != null)
                UnityEngine.Object.DestroyImmediate(blocker);
            if (clientScene.IsValid() && clientScene.isLoaded)
                EditorSceneManager.CloseScene(clientScene, removeScene: true);
            RestoreSetupWhenSafe(setupBefore);
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void RuntimeCapsuleAndPlayerMovement_RejectNarrowerThanRuntimeDiameterGap()
    {
        AdventureTrailRouteSurvey.RouteEdge routeEdge = GetFirstRouteEdge();
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene clientScene = default;
        GameObject firstWall = null;
        GameObject secondWall = null;

        try
        {
            clientScene = EditorSceneManager.OpenScene(AdventureTrailRouteSurvey.ClientScenePath, OpenSceneMode.Additive);
            Vector3 direction = GetPlanarDirection(routeEdge);
            Vector3 lateral = new Vector3(-direction.z, 0f, direction.x);
            Vector3 startRoot = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(
                routeEdge.from,
                AdventureTrailGroundSurvey.MeasureRuntimeCapsule());
            Vector3 gateCenter = startRoot + direction * 0.8f;
            // 内側の面間は0.8mで、runtime Capsule の直径1.0mより狭い。
            firstWall = CreateNarrowGateWall("AdventureRouteSurveyNarrowGapA", gateCenter + lateral * 0.65f, direction);
            secondWall = CreateNarrowGateWall("AdventureRouteSurveyNarrowGapB", gateCenter - lateral * 0.65f, direction);
            SceneManager.MoveGameObjectToScene(firstWall, clientScene);
            SceneManager.MoveGameObjectToScene(secondWall, clientScene);
            Physics.SyncTransforms();

            AdventureTrailRouteSurvey.RouteEdge edge =
                AdventureTrailRouteSurvey.InspectRuntimeEdgeForTesting(clientScene, routeEdge.from, routeEdge.to);
            Assert.IsFalse(edge.colliderPasses);
            CollectionAssert.Contains(edge.blockingColliderPaths, firstWall.name);
            CollectionAssert.Contains(edge.blockingColliderPaths, secondWall.name);

            MovementReplay replay = ReplayNormalMove(clientScene, routeEdge.from, routeEdge.to);
            Assert.IsFalse(replay.reachedWaypoint, $"0.8m gapを通常Moveで通過しました: {string.Join(", ", replay.progressByTick)}");
            Assert.That(replay.progressByTick.Last(), Is.LessThan(0.5f));
        }
        finally
        {
            if (firstWall != null)
                UnityEngine.Object.DestroyImmediate(firstWall);
            if (secondWall != null)
                UnityEngine.Object.DestroyImmediate(secondWall);
            if (clientScene.IsValid() && clientScene.isLoaded)
                EditorSceneManager.CloseScene(clientScene, removeScene: true);
            RestoreSetupWhenSafe(setupBefore);
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void WriteSurvey_IsDeterministicAndPreservesHauntedVillageScene()
    {
        string firstOutput = Path.Combine(Path.GetTempPath(), $"adventure-route-survey-{Guid.NewGuid():N}-1.json");
        string secondOutput = Path.Combine(Path.GetTempPath(), $"adventure-route-survey-{Guid.NewGuid():N}-2.json");
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        string clientHashBefore = CalculateAssetHash(AdventureTrailRouteSurvey.ClientScenePath);
        byte[] firstBytes = null;
        byte[] secondBytes = null;

        try
        {
            AdventureTrailRouteSurvey.WriteSurvey(firstOutput);
            AdventureTrailRouteSurvey.WriteSurvey(secondOutput);
            firstBytes = File.ReadAllBytes(firstOutput);
            secondBytes = File.ReadAllBytes(secondOutput);
        }
        finally
        {
            if (File.Exists(firstOutput))
                File.Delete(firstOutput);
            if (File.Exists(secondOutput))
                File.Delete(secondOutput);
        }

        CollectionAssert.AreEqual(
            firstBytes,
            secondBytes,
            DescribeFirstJsonDifference(firstBytes, secondBytes));
        AdventureTrailRouteSurvey.Survey persisted = JsonUtility.FromJson<AdventureTrailRouteSurvey.Survey>(
            Encoding.UTF8.GetString(firstBytes));
        AdventureTrailRouteSurvey.RouteCandidate persistedRoute = GetRecommendedRoute(persisted);
        Assert.That(persistedRoute.runtimeValidation.safety.airborneExcursions, Is.Empty,
            "WriteSurvey は非決定的な sub-tick airborne trace を永続 JSON に含めない。");
        Assert.That(persistedRoute.runtimeValidation.reachedEndpoint, Is.True);
        Assert.That(persistedRoute.runtimeValidation.safety.allAirborneExcursionsRegrounded, Is.True);
        Assert.That(persistedRoute.runtimeValidation.safety.voidDetected, Is.False);
        Assert.That(persistedRoute.runtimeValidation.safety.penetrationDetected, Is.False);
        Assert.That(persistedRoute.runtimeValidation.safety.maximumAirborneTicks, Is.GreaterThan(0));
        Assert.That(persistedRoute.runtimeValidation.safety.maximumAirbornePlanarDistanceMeters, Is.GreaterThan(0f));
        Assert.That(firstBytes, Is.Not.Null.And.Not.Empty);
        Assert.That(File.Exists(firstOutput), Is.False);
        Assert.That(File.Exists(secondOutput), Is.False);
        Assert.AreEqual(clientHashBefore, CalculateAssetHash(AdventureTrailRouteSurvey.ClientScenePath));
        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void WriteSurvey_ExcludesAnOverlappingForeignSceneColliderFromRuntimeReplay()
    {
        string baselineOutput = Path.Combine(Path.GetTempPath(), $"adventure-route-survey-{Guid.NewGuid():N}-baseline.json");
        string foreignOutput = Path.Combine(Path.GetTempPath(), $"adventure-route-survey-{Guid.NewGuid():N}-foreign.json");
        string foreignSceneAssetPath = $"Assets/__AdventureTrailRouteSurveyForeign_{Guid.NewGuid():N}.unity";
        SceneSetup[] setupBefore = EditorSceneManager.GetSceneManagerSetup();
        Scene foreignScene = default;
        GameObject foreignBlocker = null;
        bool copiedForeignScene = false;
        try
        {
            AdventureTrailRouteSurvey.WriteSurvey(baselineOutput);
            AdventureTrailRouteSurvey.Survey baseline = AdventureTrailRouteSurvey.CreateSurvey();
            AdventureTrailRouteSurvey.RouteCandidate route = GetRecommendedRoute(baseline);
            Vector3 start = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(
                route.path[0], AdventureTrailGroundSurvey.MeasureRuntimeCapsule());

            if (!AssetDatabase.CopyAsset(AdventureTrailRouteSurvey.ClientScenePath, foreignSceneAssetPath))
                throw new InvalidOperationException("foreign physics fixture scene を作成できません。");
            copiedForeignScene = true;
            AssetDatabase.ImportAsset(foreignSceneAssetPath, ImportAssetOptions.ForceSynchronousImport);
            foreignScene = EditorSceneManager.OpenScene(foreignSceneAssetPath, OpenSceneMode.Additive);
            foreignBlocker = CreateBox("ForeignRouteSurveyBlocker", start, new Vector3(4f, 4f, 4f), foreignScene);
            Physics.SyncTransforms();
            AdventureTrailRouteSurvey.WriteSurvey(foreignOutput);

            CollectionAssert.AreEqual(File.ReadAllBytes(baselineOutput), File.ReadAllBytes(foreignOutput),
                "foreign scene の overlap collider が route runtime replay を変えてはならない。");
            Assert.That(foreignBlocker.GetComponent<Collider>().enabled, Is.True,
                "survey は退避した foreign collider を必ず元の enabled state へ戻す。");
        }
        finally
        {
            if (foreignBlocker != null)
                UnityEngine.Object.DestroyImmediate(foreignBlocker);
            if (foreignScene.IsValid() && foreignScene.isLoaded)
                EditorSceneManager.CloseScene(foreignScene, removeScene: true);
            if (copiedForeignScene)
                AssetDatabase.DeleteAsset(foreignSceneAssetPath);
            if (File.Exists(baselineOutput))
                File.Delete(baselineOutput);
            if (File.Exists(foreignOutput))
                File.Delete(foreignOutput);
            RestoreSetupWhenSafe(setupBefore);
        }

        AssertSceneSetupEqual(setupBefore, EditorSceneManager.GetSceneManagerSetup());
    }

    [Test]
    public void RuntimeRetry_ExcludesStoppedUndirectedEdgeAndSelectsAlternativeRoute()
    {
        AdventureTrailRouteSurvey.RuntimeRetryFixtureResult result =
            AdventureTrailRouteSurvey.RunRuntimeRetryFixtureForTesting(exhaustAllRoutes: false);

        Assert.IsTrue(result.search.converged, result.search.failureReason);
        Assert.IsFalse(result.search.exhausted);
        Assert.IsFalse(result.search.inconclusive);
        Assert.AreEqual(2, result.search.searchPasses, "初回探索と一回の再探索が必要です。");
        Assert.AreEqual(1, result.search.reSearchAttempts);
        Assert.AreEqual(1, result.rejectedEdgeCount);
        CollectionAssert.AreEqual(new[] { 0, 2, 3 }, result.selectedPath);
    }

    [Test]
    public void RuntimeRetry_ReportsInconclusiveWhenInitialAndEightReSearchesExhaust()
    {
        AdventureTrailRouteSurvey.RuntimeRetryFixtureResult result =
            AdventureTrailRouteSurvey.RunRuntimeRetryFixtureForTesting(exhaustAllRoutes: true);

        Assert.IsFalse(result.search.converged);
        Assert.IsTrue(result.search.exhausted);
        Assert.IsTrue(result.search.inconclusive);
        Assert.AreEqual(9, result.search.searchPasses, "初回＋最大8回の再探索です。");
        Assert.AreEqual(8, result.search.reSearchAttempts);
        Assert.AreEqual(8, result.rejectedEdgeCount);
        Assert.IsEmpty(result.selectedPath);
    }

    private static GameObject CreateBox(string name, Vector3 position, Vector3 size, Scene scene)
    {
        var gameObject = new GameObject(name);
        if (gameObject.scene != scene)
            SceneManager.MoveGameObjectToScene(gameObject, scene);
        gameObject.transform.position = position;
        gameObject.AddComponent<BoxCollider>().size = size;
        return gameObject;
    }

    private static AdventureTrailRouteSurvey.RouteEdge GetFirstRouteEdge()
    {
        AdventureTrailRouteSurvey.Survey survey = AdventureTrailRouteSurvey.CreateSurvey();
        return GetRecommendedRoute(survey).edges.First();
    }

    private static AdventureTrailRouteSurvey.RouteCandidate GetRecommendedRoute(
        AdventureTrailRouteSurvey.Survey survey)
    {
        Assert.That(survey.recommendedEastCandidateIndex, Is.GreaterThanOrEqualTo(0),
            $"runtime route survey is not conclusive: {survey.runtimeSearch.failureReason}");
        return survey.eastCandidates[survey.recommendedEastCandidateIndex];
    }

    private static Vector3 GetPlanarDirection(AdventureTrailRouteSurvey.RouteEdge edge)
    {
        Vector3 direction = edge.to - edge.from;
        direction.y = 0f;
        return direction.normalized;
    }

    private static GameObject CreateBodyBlocker(string name, Vector3 center, Vector3 direction)
    {
        bool eastWest = Mathf.Abs(direction.x) > Mathf.Abs(direction.z);
        return CreateBox(
            name,
            center,
            eastWest ? new Vector3(0.3f, 2f, 2f) : new Vector3(2f, 2f, 0.3f),
            SceneManager.GetActiveScene());
    }

    private static GameObject CreateNarrowGateWall(string name, Vector3 center, Vector3 direction)
    {
        bool eastWest = Mathf.Abs(direction.x) > Mathf.Abs(direction.z);
        return CreateBox(
            name,
            center,
            eastWest ? new Vector3(0.3f, 2f, 0.5f) : new Vector3(0.5f, 2f, 0.3f),
            SceneManager.GetActiveScene());
    }

    private sealed class MovementReplay
    {
        public bool reachedWaypoint;
        public List<float> progressByTick = new();
        public List<bool> groundedByTick = new();
    }

    private static MovementReplay ReplayNormalMove(Scene scene, Vector3 startGround, Vector3 targetGround)
    {
        Assert.That(Time.fixedDeltaTime, Is.EqualTo(0.02f).Within(0.0001f));
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AdventureTrailGroundSurvey.RuntimePlayerPrefabPath);
        GameObject player = null;
        try
        {
            player = PrefabUtility.InstantiatePrefab(prefab, scene) as GameObject;
            Assert.IsNotNull(player);
            PlayerMovement movement = player.GetComponent<PlayerMovement>();
            Assert.IsNotNull(movement);
            AdventureTrailGroundSurvey.RuntimeCapsuleShape capsule = AdventureTrailGroundSurvey.MeasureRuntimeCapsule();
            Vector3 startRoot = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(startGround, capsule);
            Vector3 targetRoot = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(targetGround, capsule);
            player.transform.position = startRoot;
            Physics.SyncTransforms();
            movement.Teleport(startRoot);
            movement.SnapToGround();
            Physics.SyncTransforms();

            var replay = new MovementReplay();
            Vector3 start = player.transform.position;
            Vector3 initialDirection = targetRoot - start;
            initialDirection.y = 0f;
            initialDirection.Normalize();
            for (int tick = 0; tick < 120; tick++)
            {
                Vector3 delta = targetRoot - player.transform.position;
                delta.y = 0f;
                if (delta.magnitude <= 0.2f)
                {
                    replay.reachedWaypoint = true;
                    break;
                }

                Physics.SyncTransforms();
                movement.Move(delta.x / delta.magnitude, delta.z / delta.magnitude, jump: false, deltaTime: Time.fixedDeltaTime);
                Physics.SyncTransforms();
                replay.progressByTick.Add(Vector3.Dot(player.transform.position - start, initialDirection));
                replay.groundedByTick.Add(movement.IsGrounded);
            }
            return replay;
        }
        finally
        {
            if (player != null)
                UnityEngine.Object.DestroyImmediate(player);
        }
    }

    private static string CalculateAssetHash(string assetPath)
    {
        string fullPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", assetPath));
        using var stream = File.OpenRead(fullPath);
        using SHA256 sha256 = SHA256.Create();
        return Convert.ToBase64String(sha256.ComputeHash(stream));
    }

    private static string DescribeFirstJsonDifference(byte[] expected, byte[] actual)
    {
        if (expected == null || actual == null)
            return "同じsceneからのルートJSONが決定的ではありません。出力の一方がnullです。";

        int firstDifference = 0;
        int commonLength = Math.Min(expected.Length, actual.Length);
        while (firstDifference < commonLength && expected[firstDifference] == actual[firstDifference])
            firstDifference++;

        int contextStart = Math.Max(0, firstDifference - 180);
        int expectedContextLength = Math.Min(expected.Length - contextStart, 360);
        int actualContextLength = Math.Min(actual.Length - contextStart, 360);
        string expectedContext = Encoding.UTF8.GetString(expected, contextStart, expectedContextLength);
        string actualContext = Encoding.UTF8.GetString(actual, contextStart, actualContextLength);
        string expectedByte = firstDifference < expected.Length
            ? expected[firstDifference].ToString()
            : "<end>";
        string actualByte = firstDifference < actual.Length
            ? actual[firstDifference].ToString()
            : "<end>";

        return "同じsceneからのルートJSONが決定的ではありません。" +
            $" firstDifference={firstDifference}, expectedLength={expected.Length}, actualLength={actual.Length}, " +
            $"expectedByte={expectedByte}, actualByte={actualByte}, " +
            $"expectedContext={expectedContext}, actualContext={actualContext}";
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
}
