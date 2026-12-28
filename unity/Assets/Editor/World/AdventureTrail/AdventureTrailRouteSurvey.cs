using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// HauntedVillage の spawn から東端候補までを、実際の TerrainCollider と scene 内 Collider で
/// 再現可能に調査するための Editor 専用ルートサーベイです。
/// Terrain とscene内Colliderの上向き面を複数layerとして保持し、spawnから連結した面だけを経路に採用します。
/// </summary>
public static class AdventureTrailRouteSurvey
{
    internal const string ClientScenePath = AdventureTrailGroundSurvey.ClientScenePath;
    internal const string OutputArgument = "-adventureRouteSurveyOutput";
    internal const float GridStepMeters = 1f;
    internal const float WestExtensionMeters = 28f;
    internal const float EastCandidateDistanceMeters = 90f;
    internal const float EastSearchExtensionMeters = 122f;
    internal const float SouthSearchExtensionMeters = 91f;
    internal const float NorthSearchExtensionMeters = 209f;
    internal const float EastCandidateSpacingMeters = 10f;
    internal const float MaxUphillStepMeters = 0.55f;
    internal const float MaxDownhillDropMeters = 2f;

    private const float ProbeHeightMarginMeters = 100f;
    private const float RuntimeWaypointToleranceMeters = 0.2f;
    // PhysX の replay 結果はサーベイの判定には raw float を使う。一方、JSON は人間が
    // ルートを確認するための報告なので、sub-centimetre の broadphase 揺らぎを記録しない。
    // 到達判定の境界を丸め値に依存させないため、これは report を作る最後だけで適用する。
    internal const float RuntimeReportPrecisionMeters = 0.01f;
    private const int RuntimeMaximumTicksPerEdge = 120;
    private const int RuntimeStalledTickThreshold = 30;
    internal const int RuntimeMaximumReSearchAttempts = 8;
    internal const int RuntimeMaximumSettleTicks = 25;
    private const int RuntimeAirborneTickMargin = 2;
    internal const float RuntimeMaximumSupportPenetrationMeters = 0.15f;
    internal const float RuntimeVoidProbeDistanceMeters = 5f;

    [Serializable]
    public sealed class Survey
    {
        public string scenePath;
        public Vector3 originSpawnPosition;
        public AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule = new();
        public CoordinateCandidate selectedSpawnSurface = new();
        public AcceptanceCriteria acceptanceCriteria = new();
        public GridSummary grid = new();
        public List<RouteCandidate> eastCandidates = new();
        public int runtimeRejectedEdgeCount;
        public RuntimeSearchSummary runtimeSearch = new();
        public int recommendedEastCandidateIndex = -1;
        public PlacementCandidates placementCandidates = new();
    }

    [Serializable]
    public sealed class AcceptanceCriteria
    {
        public string groundRule = "target_scene_terrain_or_upward_scene_collider_surface; multilayer_reachability_excludes_roofs";
        public float gridStepMeters = GridStepMeters;
        public float maximumTerrainSlopeDegrees;
        public float maximumUphillStepMeters = MaxUphillStepMeters;
        public float maximumDownhillDropMeters = MaxDownhillDropMeters;
        public float capsuleRadiusMeters;
        public float capsuleHeightMeters;
        public int collisionMask;
        public float skinWidthMeters;
        public string colliderRule = "target_scene_non_terrain_body_overlap_blocks; foot_support_surfaces_do_not_block";
    }

    [Serializable]
    public sealed class GridSummary
    {
        public int columns;
        public int rows;
        public int totalPoints;
        public int walkablePoints;
        public int connectedPoints;
        public ConnectedComponentExtent connectedComponent = new();
        public List<ReasonCount> rejectedPointReasons = new();
        public List<ReasonCount> rejectedEdgeReasons = new();
    }

    [Serializable]
    public sealed class ReasonCount
    {
        public string reason;
        public int count;
    }

    [Serializable]
    public sealed class ConnectedComponentExtent
    {
        public bool available;
        public Vector3 minimum;
        public Vector3 maximum;
        public Vector3 furthestEast;
        public float furthestEastDistanceFromSpawnMeters;
    }

    [Serializable]
    public sealed class RouteCandidate
    {
        public Vector2 requestedXZ;
        public Vector3 endpoint;
        public bool endpointWalkable;
        public string endpointGroundSource;
        public bool routeFound;
        public string failureReason;
        public List<Vector3> path = new();
        [NonSerialized] public List<int> pointIndexes = new();
        public List<RouteEdge> edges = new();
        public RuntimeRouteValidation runtimeValidation = new();
    }

    [Serializable]
    public sealed class RouteEdge
    {
        public Vector3 from;
        public Vector3 to;
        public float planarDistanceMeters;
        public float heightDifferenceMeters;
        public float uphillStepMeters;
        public float downhillDropMeters;
        public float endpointMaximumSlopeDegrees;
        public string fromGroundSource;
        public string toGroundSource;
        public bool slopePasses;
        public bool stepPasses;
        public bool colliderPasses;
        public List<string> blockingColliderPaths = new();
    }

    [Serializable]
    public sealed class RuntimeRouteValidation
    {
        public bool executed;
        public bool reachedEndpoint;
        public int totalTicks;
        public string failureReason;
        public List<RuntimeEdgeValidation> edges = new();
        public RuntimeReplaySafety safety = new();
    }

    [Serializable]
    public sealed class RuntimeEdgeValidation
    {
        public int edgeIndex;
        public Vector3 targetGroundPosition;
        public Vector3 finalPlayerPosition;
        public float remainingPlanarDistanceMeters;
        public int ticks;
        public bool reachedWaypoint;
        public bool groundedAtEnd;
        public bool stoppedBeforeWaypoint;
    }

    [Serializable]
    public sealed class RuntimeSearchSummary
    {
        public int maximumReSearchAttempts = RuntimeMaximumReSearchAttempts;
        public int searchPasses;
        public int reSearchAttempts;
        public bool converged;
        public bool exhausted;
        public bool inconclusive;
        public string failureReason;
    }

    [Serializable]
    public sealed class RuntimeReplaySafety
    {
        public float downhillDropContractMeters = MaxDownhillDropMeters;
        public float fixedDeltaTimeSeconds;
        public float gravityMetersPerSecondSquared;
        public float moveSpeedMetersPerSecond;
        public int airborneTickMargin = RuntimeAirborneTickMargin;
        public int maximumAirborneTicks;
        public float maximumAirbornePlanarDistanceMeters;
        public int maximumSettleTicks = RuntimeMaximumSettleTicks;
        public float maximumSupportPenetrationMeters = RuntimeMaximumSupportPenetrationMeters;
        public float voidProbeDistanceMeters = RuntimeVoidProbeDistanceMeters;
        public int finalSettleTicks;
        public bool finalSettled;
        public bool finalGrounded;
        public bool finalSupportHeightConsistent;
        public bool voidDetected;
        public bool penetrationDetected;
        public bool allAirborneExcursionsRegrounded = true;
        public List<RuntimeAirborneExcursion> airborneExcursions = new();
    }

    [Serializable]
    public sealed class RuntimeAirborneExcursion
    {
        public int startTick;
        public int endTick;
        public int ticks;
        public float planarDistanceMeters;
        public bool regrounded;
        public bool exceededTickLimit;
        public bool exceededPlanarDistanceLimit;
    }

    [Serializable]
    public sealed class PlacementCandidates
    {
        public CoordinateCandidate seam = new();
        public CoordinateCandidate node = new();
        public CoordinateCandidate respawn = new();
    }

    [Serializable]
    public sealed class CoordinateCandidate
    {
        public bool available;
        public string selectionRule;
        public Vector3 position;
    }

    private sealed class TerrainTarget
    {
        public TerrainCollider collider;
        public string hierarchyPath;
    }

    private sealed class GridPoint
    {
        public int index;
        public int column;
        public int row;
        public Vector2 requestedXZ;
        public Vector3 position;
        public float slopeDegrees;
        public string groundSource;
        public Collider supportCollider;
        public bool walkable;
        public string failureReason;
        public List<string> blockingColliderPaths = new();
    }

    private readonly struct ColliderEnabledState
    {
        public ColliderEnabledState(Collider collider, bool enabled)
        {
            Collider = collider;
            Enabled = enabled;
        }

        public Collider Collider { get; }
        public bool Enabled { get; }
    }

    /// <summary><c>-executeMethod AdventureTrailRouteSurvey.Run</c> 用のCLI入口です。</summary>
    public static void Run()
    {
        WriteSurvey(ReadRequiredAbsoluteArgument(Environment.GetCommandLineArgs(), OutputArgument));
    }

    internal static Survey CreateSurvey()
    {
        Scene scene = default;
        bool openedBySurvey = false;
        try
        {
            scene = SceneManager.GetSceneByPath(ClientScenePath);
            if (!scene.IsValid() || !scene.isLoaded)
            {
                scene = EditorSceneManager.OpenScene(ClientScenePath, OpenSceneMode.Additive);
                openedBySurvey = true;
            }

            Physics.SyncTransforms();
            return SurveyScene(scene);
        }
        finally
        {
            if (openedBySurvey && scene.IsValid() && scene.isLoaded)
                EditorSceneManager.CloseScene(scene, removeScene: true);
            // runtime route validation creates and destroys a Player prefab. 直後の2回目 survey が
            // 破棄済み capsule の PhysX broadphase state を拾わないよう、scene close 後まで
            // 明示同期して同一入力の JSON を byte-identical に保つ。
            Physics.SyncTransforms();
        }
    }

    internal static void WriteSurvey(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath) || !Path.IsPathRooted(outputPath))
            throw new ArgumentException("出力先には絶対パスが必要です。", nameof(outputPath));

        string fullPath = Path.GetFullPath(outputPath);
        string directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            throw new ArgumentException("出力先ディレクトリを解決できません。", nameof(outputPath));

        Directory.CreateDirectory(directory);
        File.WriteAllText(
            fullPath,
            JsonUtility.ToJson(CreatePersistedSceneSurveyForWrite(), prettyPrint: false),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// ファイル書き出しは、現在 Editor にロードされている client scene や、直前に CloseScene された
    /// scene の PhysX broadphase を入力にしてはならない。正本 scene の一時 asset copy を専用 scene として
    /// 開くことで、調査対象を保存済みの scene 内容だけに固定する。通常の <see cref="CreateSurvey"/> は
    /// テストが追加した fixture collider を観測する用途があるため、この隔離を適用しない。
    /// </summary>
    private static Survey CreatePersistedSceneSurveyForWrite()
    {
        string temporaryScenePath = $"Assets/__AdventureTrailRouteSurvey_{Guid.NewGuid():N}.unity";
        Scene scene = default;
        bool copiedScene = false;
        List<ColliderEnabledState> disabledForeignColliders = null;
        try
        {
            if (!AssetDatabase.CopyAsset(ClientScenePath, temporaryScenePath))
                throw new InvalidOperationException($"route survey 用 scene copy を作成できません: {temporaryScenePath}");
            copiedScene = true;
            AssetDatabase.ImportAsset(temporaryScenePath, ImportAssetOptions.ForceSynchronousImport);
            scene = EditorSceneManager.OpenScene(temporaryScenePath, OpenSceneMode.Additive);
            // PlayerMovement の CapsuleCast/Raycast は global Physics API を使う。query 結果を
            // scene で後から filter するだけでは runtime replay 中に foreign scene collider が
            // 移動を止め得るため、書き出しの短い臨界区間だけ非対象 Collider を退避する。
            disabledForeignColliders = new List<ColliderEnabledState>();
            DisableForeignColliders(scene, disabledForeignColliders);
            Physics.SyncTransforms();
            Survey survey = SurveyScene(scene);
            StabilizePersistedRuntimeDiagnostics(survey);
            return survey;
        }
        finally
        {
            // CloseScene / collider復元 / asset削除のどれかが失敗しても、後続 cleanup を
            // 飛ばさない。foreign collider の enabled state を優先して必ず復元する。
            try
            {
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.CloseScene(scene, removeScene: true);
            }
            finally
            {
                try
                {
                    RestoreColliderStates(disabledForeignColliders);
                }
                finally
                {
                    try
                    {
                        if (copiedScene)
                            AssetDatabase.DeleteAsset(temporaryScenePath);
                    }
                    finally
                    {
                        // copy scene の Collider と runtime Player を同じ editor process の次回 survey へ残さない。
                        Physics.SyncTransforms();
                    }
                }
            }
        }
    }

    /// <summary>
    /// <see cref="WriteSurvey"/> の永続 JSON は、route の採否を説明する safety contract だけを
    /// 保存する。Airborne excursion の開始/終了 tick は PhysX broadphase の sub-tick 差で変化し、
    /// acceptance 判定（到達、void/penetration、各閾値超過）に使われない診断詳細であるため、
    /// 出力モデルから除外する。<see cref="CreateSurvey"/> は対話的な原因調査用に生の trace を
    /// 保持する。
    /// </summary>
    private static void StabilizePersistedRuntimeDiagnostics(Survey survey)
    {
        foreach (RouteCandidate candidate in survey.eastCandidates)
            candidate.runtimeValidation.safety.airborneExcursions.Clear();
    }

    private static void DisableForeignColliders(Scene targetScene, ICollection<ColliderEnabledState> states)
    {
        foreach (Collider collider in UnityEngine.Object.FindObjectsByType<Collider>(
                     FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (collider == null || collider.gameObject.scene == targetScene || !collider.enabled)
                continue;
            states.Add(new ColliderEnabledState(collider, enabled: true));
            collider.enabled = false;
        }
    }

    private static void RestoreColliderStates(IReadOnlyList<ColliderEnabledState> states)
    {
        if (states == null)
            return;
        foreach (ColliderEnabledState state in states)
        {
            if (state.Collider != null)
                state.Collider.enabled = state.Enabled;
        }
    }

    private static Survey SurveyScene(Scene scene)
    {
        PlayerSpawnPoint spawn = FindSingle<PlayerSpawnPoint>(scene);
        List<TerrainTarget> terrains = CollectTerrainTargets(scene);
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule = AdventureTrailGroundSurvey.MeasureRuntimeCapsule();
        if (terrains.Count == 0)
            throw new InvalidOperationException($"{scene.path} に有効な TerrainCollider がありません。");

        float rayOriginY = float.NegativeInfinity;
        float rayEndY = float.PositiveInfinity;
        foreach (TerrainTarget terrain in terrains)
        {
            rayOriginY = Mathf.Max(rayOriginY, terrain.collider.bounds.max.y + ProbeHeightMarginMeters);
            rayEndY = Mathf.Min(rayEndY, terrain.collider.bounds.min.y - ProbeHeightMarginMeters);
        }

        int columns = Mathf.RoundToInt((WestExtensionMeters + EastSearchExtensionMeters) / GridStepMeters) + 1;
        int rows = Mathf.RoundToInt((SouthSearchExtensionMeters + NorthSearchExtensionMeters) / GridStepMeters) + 1;
        int spawnColumn = Mathf.RoundToInt(WestExtensionMeters / GridStepMeters);
        int spawnRow = Mathf.RoundToInt(SouthSearchExtensionMeters / GridStepMeters);
        var cells = new List<GridPoint>[columns * rows];
        var points = new List<GridPoint>();
        var pointReasons = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int column = 0; column < columns; column++)
        {
            float x = spawn.Position.x + (column - spawnColumn) * GridStepMeters;
            for (int row = 0; row < rows; row++)
            {
                float z = spawn.Position.z + (row - spawnRow) * GridStepMeters;
                List<GridPoint> cell = ProbeSurfaces(
                    scene,
                    terrains,
                    new Vector2(x, z),
                    rayOriginY,
                    rayOriginY - rayEndY,
                    runtimeCapsule);
                cells[ToIndex(column, row, rows)] = cell;
                foreach (GridPoint point in cell)
                {
                    point.index = points.Count;
                    point.column = column;
                    point.row = row;
                    points.Add(point);
                    if (!point.walkable)
                        AddReason(pointReasons, point.failureReason);
                }
            }
        }

        GridPoint spawnPoint = FindSpawnSurface(
            cells[ToIndex(spawnColumn, spawnRow, rows)],
            spawn.Position,
            runtimeCapsule);
        if (spawnPoint == null)
        {
            throw new InvalidOperationException(
                $"spawn {spawn.Position} に到達可能な上向き surface がありません。");
        }

        int[] previous = new int[points.Count];
        bool[] connected = null;
        Dictionary<string, int> edgeReasons = null;
        List<RouteCandidate> eastCandidates = null;
        var runtimeRejectedEdges = new HashSet<long>();
        var runtimeSearch = new RuntimeSearchSummary();
        int eastColumn = spawnColumn + Mathf.RoundToInt(EastCandidateDistanceMeters / GridStepMeters);
        int candidateSpacing = Mathf.RoundToInt(EastCandidateSpacingMeters / GridStepMeters);
        for (int searchPass = 0; searchPass <= RuntimeMaximumReSearchAttempts; searchPass++)
        {
            runtimeSearch.searchPasses++;
            Array.Fill(previous, -1);
            connected = FindConnectedPoints(
                scene,
                points,
                cells,
                columns,
                rows,
                spawnPoint,
                previous,
                runtimeCapsule,
                runtimeRejectedEdges,
                out edgeReasons);
            eastCandidates = CreateEastCandidates(
                points, cells, connected, previous, rows, eastColumn, candidateSpacing, scene, runtimeCapsule);

            int geometryCandidateIndex = SelectRecommendedCandidate(eastCandidates);
            if (geometryCandidateIndex < 0)
            {
                runtimeSearch.inconclusive = true;
                runtimeSearch.failureReason = "no_geometry_candidate_remains_after_runtime_edge_rejection";
                break;
            }

            RouteCandidate selectedGeometryCandidate = eastCandidates[geometryCandidateIndex];
            ValidateRuntimeRoute(scene, selectedGeometryCandidate, runtimeCapsule);
            if (selectedGeometryCandidate.runtimeValidation.reachedEndpoint)
            {
                runtimeSearch.converged = true;
                break;
            }
            int failedEdgeIndex = selectedGeometryCandidate.runtimeValidation.edges.Count - 1;
            if (failedEdgeIndex < 0 || failedEdgeIndex + 1 >= selectedGeometryCandidate.pointIndexes.Count)
            {
                runtimeSearch.inconclusive = true;
                runtimeSearch.failureReason = "runtime_failure_edge_could_not_be_mapped_to_graph";
                break;
            }
            if (searchPass >= RuntimeMaximumReSearchAttempts)
            {
                runtimeSearch.exhausted = true;
                runtimeSearch.inconclusive = true;
                runtimeSearch.failureReason = "runtime_failure_remains_after_maximum_research_attempts";
                break;
            }
            if (!runtimeRejectedEdges.Add(ToUndirectedEdgeKey(
                    selectedGeometryCandidate.pointIndexes[failedEdgeIndex],
                    selectedGeometryCandidate.pointIndexes[failedEdgeIndex + 1])))
            {
                runtimeSearch.inconclusive = true;
                runtimeSearch.failureReason = "runtime_failure_edge_was_already_rejected";
                break;
            }
            runtimeSearch.reSearchAttempts++;
        }

        var survey = new Survey
        {
            scenePath = ClientScenePath,
            originSpawnPosition = spawn.Position,
            runtimeCapsule = runtimeCapsule,
            selectedSpawnSurface = CreateCoordinateCandidate(spawnPoint.position, spawnPoint.groundSource),
            acceptanceCriteria = new AcceptanceCriteria
            {
                maximumTerrainSlopeDegrees = runtimeCapsule.maximumSlopeDegrees,
                maximumUphillStepMeters = MaxUphillStepMeters,
                maximumDownhillDropMeters = MaxDownhillDropMeters,
                capsuleRadiusMeters = runtimeCapsule.radiusMeters,
                capsuleHeightMeters = runtimeCapsule.heightMeters,
                collisionMask = runtimeCapsule.collisionMask,
                skinWidthMeters = runtimeCapsule.skinWidthMeters,
            },
            grid = new GridSummary
            {
                columns = columns,
                rows = rows,
                totalPoints = points.Count,
                walkablePoints = CountTrue(points, point => point.walkable),
                connectedPoints = CountTrue(connected),
                connectedComponent = DescribeConnectedComponent(points, connected, spawn.Position),
                rejectedPointReasons = ToSortedReasonCounts(pointReasons),
                rejectedEdgeReasons = ToSortedReasonCounts(edgeReasons),
            },
        };

        survey.eastCandidates = eastCandidates;
        survey.runtimeRejectedEdgeCount = runtimeRejectedEdges.Count;
        survey.runtimeSearch = runtimeSearch;
        survey.recommendedEastCandidateIndex = runtimeSearch.converged
            ? SelectRecommendedRuntimeCandidate(survey.eastCandidates)
            : -1;
        SummarizeUnselectedCandidates(survey.eastCandidates, survey.recommendedEastCandidateIndex);
        PopulatePlacementCandidates(survey, points, connected, columns, rows, eastColumn, spawnRow);
        return survey;
    }

    private static List<GridPoint> ProbeSurfaces(
        Scene scene,
        IReadOnlyList<TerrainTarget> terrains,
        Vector2 requestedXZ,
        float rayOriginY,
        float rayDistance,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        var results = new List<GridPoint>();
        var ray = new Ray(new Vector3(requestedXZ.x, rayOriginY, requestedXZ.y), Vector3.down);
        var hits = new List<RaycastHit>();
        foreach (TerrainTarget terrain in terrains)
        {
            if (!terrain.collider.Raycast(ray, out RaycastHit hit, rayDistance))
                continue;
            hits.Add(hit);
        }
        foreach (RaycastHit hit in Physics.RaycastAll(ray, rayDistance, Physics.AllLayers, QueryTriggerInteraction.Ignore))
        {
            if (hit.collider != null && hit.collider.gameObject.scene == scene && hit.collider is not TerrainCollider)
                hits.Add(hit);
        }
        hits.Sort((left, right) =>
        {
            int distanceComparison = left.distance.CompareTo(right.distance);
            return distanceComparison != 0 ? distanceComparison : string.CompareOrdinal(GetHierarchyPath(left.collider.transform), GetHierarchyPath(right.collider.transform));
        });
        foreach (RaycastHit hit in hits)
        {
            if (hit.collider == null || Vector3.Angle(hit.normal, Vector3.up) > runtimeCapsule.maximumSlopeDegrees)
                continue;
            if (results.Exists(point => point.supportCollider == hit.collider && Mathf.Abs(point.position.y - hit.point.y) < 0.01f))
                continue;

            var point = new GridPoint
            {
                requestedXZ = requestedXZ,
                position = hit.point,
                slopeDegrees = Vector3.Angle(hit.normal, Vector3.up),
                groundSource = hit.collider is TerrainCollider ? "terrain" : "scene_collider_surface",
                supportCollider = hit.collider,
            };
            AdventureTrailGroundSurvey.GetCapsuleAtGround(point.position, runtimeCapsule, out Vector3 lower, out Vector3 upper);
            var uniqueBlockers = new HashSet<string>(StringComparer.Ordinal);
            foreach (Collider collider in Physics.OverlapCapsule(
                         lower,
                         upper,
                         runtimeCapsule.radiusMeters,
                         runtimeCapsule.collisionMask,
                         QueryTriggerInteraction.Ignore))
            {
                if (IsBodyBlockingCollider(collider, scene, point.supportCollider))
                    uniqueBlockers.Add(GetHierarchyPath(collider.transform));
            }
            if (uniqueBlockers.Count != 0)
            {
                point.blockingColliderPaths.AddRange(uniqueBlockers);
                point.blockingColliderPaths.Sort(StringComparer.Ordinal);
                point.failureReason = "body_collider_overlap";
            }
            else
            {
                point.walkable = true;
            }
            results.Add(point);
        }
        if (results.Count == 0)
        {
            results.Add(new GridPoint { requestedXZ = requestedXZ, failureReason = "walkable_upward_surface_missing" });
        }
        return results;
    }

    private static bool[] FindConnectedPoints(
        Scene scene,
        IReadOnlyList<GridPoint> points,
        IReadOnlyList<List<GridPoint>> cells,
        int columns,
        int rows,
        GridPoint spawnPoint,
        int[] previous,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule,
        ISet<long> runtimeRejectedEdges,
        out Dictionary<string, int> edgeReasons)
    {
        var connected = new bool[points.Count];
        edgeReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var queue = new Queue<int>();
        connected[spawnPoint.index] = true;
        queue.Enqueue(spawnPoint.index);

        // 東、南、北、西の固定順で、同距離の経路も常に同じ predecessor を選ぶ。
        int[] columnOffsets = { 1, 0, 0, -1 };
        int[] rowOffsets = { 0, -1, 1, 0 };
        while (queue.Count != 0)
        {
            int current = queue.Dequeue();
            int column = points[current].column;
            int row = points[current].row;
            for (int direction = 0; direction < columnOffsets.Length; direction++)
            {
                int nextColumn = column + columnOffsets[direction];
                int nextRow = row + rowOffsets[direction];
                if (nextColumn < 0 || nextColumn >= columns || nextRow < 0 || nextRow >= rows)
                    continue;

                foreach (GridPoint nextPoint in cells[ToIndex(nextColumn, nextRow, rows)])
                {
                    int next = nextPoint.index;
                    if (connected[next] || !nextPoint.walkable)
                        continue;
                    if (runtimeRejectedEdges.Contains(ToUndirectedEdgeKey(current, next)))
                    {
                        AddReason(edgeReasons, "runtime_player_failed_continuous_replay");
                        continue;
                    }

                    RouteEdge edge = InspectEdge(scene, points[current], nextPoint, runtimeCapsule);
                    if (!edge.slopePasses || !edge.stepPasses || !edge.colliderPasses)
                    {
                        AddReason(edgeReasons, EdgeFailureReason(edge));
                        continue;
                    }

                    connected[next] = true;
                    previous[next] = current;
                    queue.Enqueue(next);
                }
            }
        }

        return connected;
    }

    private static GridPoint FindSpawnSurface(
        IReadOnlyList<GridPoint> surfaces,
        Vector3 spawnPosition,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        GridPoint selected = null;
        float selectedVerticalDistance = float.PositiveInfinity;
        foreach (GridPoint surface in surfaces)
        {
            if (!surface.walkable)
                continue;
            float verticalDistance = Mathf.Abs(
                AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(surface.position, runtimeCapsule).y -
                spawnPosition.y);
            if (verticalDistance < selectedVerticalDistance ||
                (Mathf.Approximately(verticalDistance, selectedVerticalDistance) &&
                 string.CompareOrdinal(surface.groundSource, selected?.groundSource) < 0))
            {
                selected = surface;
                selectedVerticalDistance = verticalDistance;
            }
        }
        return selected;
    }

    private static List<RouteCandidate> CreateEastCandidates(
        IReadOnlyList<GridPoint> points,
        IReadOnlyList<List<GridPoint>> cells,
        IReadOnlyList<bool> connected,
        IReadOnlyList<int> previous,
        int rows,
        int eastColumn,
        int candidateSpacing,
        Scene scene,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        var candidates = new List<RouteCandidate>();
        for (int row = 0; row < rows; row += candidateSpacing)
            candidates.Add(CreateCandidate(
                points, cells, connected, previous, rows, eastColumn, row, scene, runtimeCapsule));
        if ((rows - 1) % candidateSpacing != 0)
            candidates.Add(CreateCandidate(
                points, cells, connected, previous, rows, eastColumn, rows - 1, scene, runtimeCapsule));
        return candidates;
    }

    private static RouteCandidate CreateCandidate(
        IReadOnlyList<GridPoint> points,
        IReadOnlyList<List<GridPoint>> cells,
        IReadOnlyList<bool> connected,
        IReadOnlyList<int> previous,
        int rows,
        int column,
        int row,
        Scene scene,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        List<GridPoint> endpointSurfaces = cells[ToIndex(column, row, rows)];
        GridPoint endpoint = null;
        foreach (GridPoint surface in endpointSurfaces)
        {
            if (surface.walkable && connected[surface.index])
            {
                endpoint = surface;
                break;
            }
        }
        endpoint ??= endpointSurfaces.Find(surface => surface.walkable) ?? endpointSurfaces[0];
        var candidate = new RouteCandidate
        {
            requestedXZ = endpoint.requestedXZ,
            endpoint = endpoint.position,
            endpointWalkable = endpoint.walkable,
            endpointGroundSource = endpoint.groundSource,
        };
        if (!endpoint.walkable)
        {
            candidate.failureReason = endpoint.failureReason;
            return candidate;
        }

        if (!connected[endpoint.index])
        {
            candidate.failureReason = "no_connected_path_from_spawn";
            return candidate;
        }

        var reversePath = new List<int>();
        for (int current = endpoint.index; current >= 0; current = previous[current])
            reversePath.Add(current);
        reversePath.Reverse();
        foreach (int pointIndex in reversePath)
        {
            candidate.path.Add(points[pointIndex].position);
            candidate.pointIndexes.Add(pointIndex);
        }
        for (int pathIndex = 1; pathIndex < reversePath.Count; pathIndex++)
            candidate.edges.Add(InspectEdge(
                scene,
                points[reversePath[pathIndex - 1]],
                points[reversePath[pathIndex]],
                runtimeCapsule));

        candidate.routeFound = true;
        return candidate;
    }

    private static RouteEdge InspectEdge(
        Scene scene,
        GridPoint from,
        GridPoint to,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        Vector3 planarDelta = to.position - from.position;
        planarDelta.y = 0f;
        float planarDistance = planarDelta.magnitude;
        float verticalDifference = to.position.y - from.position.y;
        float heightDifference = Mathf.Abs(verticalDifference);
        float edgeSlope = planarDistance <= 0.0001f
            ? 0f
            : Mathf.Atan2(heightDifference, planarDistance) * Mathf.Rad2Deg;
        var edge = new RouteEdge
        {
            from = from.position,
            to = to.position,
            planarDistanceMeters = planarDistance,
            heightDifferenceMeters = heightDifference,
            uphillStepMeters = Mathf.Max(verticalDifference, 0f),
            downhillDropMeters = Mathf.Max(-verticalDifference, 0f),
            endpointMaximumSlopeDegrees = Mathf.Max(from.slopeDegrees, to.slopeDegrees),
            fromGroundSource = from.groundSource,
            toGroundSource = to.groundSource,
            slopePasses = edgeSlope <= runtimeCapsule.maximumSlopeDegrees &&
                          Mathf.Max(from.slopeDegrees, to.slopeDegrees) <= runtimeCapsule.maximumSlopeDegrees,
            stepPasses = verticalDifference <= MaxUphillStepMeters &&
                         -verticalDifference <= MaxDownhillDropMeters,
        };

        if (!edge.slopePasses || !edge.stepPasses || planarDistance <= 0.0001f)
        {
            edge.colliderPasses = false;
            return edge;
        }

        AdventureTrailGroundSurvey.GetCapsuleAtGround(from.position, runtimeCapsule, out Vector3 lower, out Vector3 upper);
        var uniqueBlockers = new HashSet<string>(StringComparer.Ordinal);
        foreach (RaycastHit hit in Physics.CapsuleCastAll(
                     lower,
                     upper,
                     runtimeCapsule.radiusMeters,
                     planarDelta / planarDistance,
                     planarDistance + runtimeCapsule.skinWidthMeters,
                     runtimeCapsule.collisionMask,
                     QueryTriggerInteraction.Ignore))
        {
            if (IsBodyBlockingCollider(hit.collider, scene, from.supportCollider, to.supportCollider))
                uniqueBlockers.Add(GetHierarchyPath(hit.collider.transform));
        }

        edge.blockingColliderPaths.AddRange(uniqueBlockers);
        edge.blockingColliderPaths.Sort(StringComparer.Ordinal);
        edge.colliderPasses = edge.blockingColliderPaths.Count == 0;
        return edge;
    }

    /// <summary>実行時 PlayerMovement と同じCapsule形状・maskで、テスト用に単一edgeを検査します。</summary>
    internal static RouteEdge InspectRuntimeEdgeForTesting(Scene scene, Vector3 fromGround, Vector3 toGround)
    {
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule = AdventureTrailGroundSurvey.MeasureRuntimeCapsule();
        return InspectEdge(
            scene,
            new GridPoint { position = fromGround, slopeDegrees = 0f },
            new GridPoint { position = toGround, slopeDegrees = 0f },
            runtimeCapsule);
    }

    private static bool IsBodyBlockingCollider(
        Collider collider,
        Scene scene,
        Collider groundSupportCollider,
        Collider adjacentSupportCollider = null)
    {
        if (collider == null || !collider.enabled || collider.isTrigger || collider is TerrainCollider)
            return false;
        if (collider.gameObject.scene != scene)
            return false;

        if (collider == groundSupportCollider || collider == adjacentSupportCollider)
            return false;

        return true;
    }

    private static void PopulatePlacementCandidates(
        Survey survey,
        IReadOnlyList<GridPoint> points,
        IReadOnlyList<bool> connected,
        int columns,
        int rows,
        int eastColumn,
        int spawnRow)
    {
        if (survey.recommendedEastCandidateIndex < 0)
            return;

        RouteCandidate route = survey.eastCandidates[survey.recommendedEastCandidateIndex];
        survey.placementCandidates.seam = CreateCoordinateCandidate(route.endpoint, "recommended_reachable_east_endpoint");
        survey.placementCandidates.node = SelectNearestConnectedCoordinate(
            points,
            connected,
            columns,
            rows,
            route.endpoint + Vector3.forward * 6f,
            "nearest_reachable_point_6m_north_of_seam");
        survey.placementCandidates.respawn = SelectNearestConnectedCoordinate(
            points,
            connected,
            columns,
            rows,
            route.endpoint + Vector3.back * 6f,
            "nearest_reachable_point_6m_south_of_seam; enemy_clearance_not_evaluated");
    }

    private static CoordinateCandidate SelectNearestConnectedCoordinate(
        IReadOnlyList<GridPoint> points,
        IReadOnlyList<bool> connected,
        int columns,
        int rows,
        Vector3 preferred,
        string selectionRule)
    {
        int selected = -1;
        float selectedDistance = float.PositiveInfinity;
        for (int index = 0; index < points.Count; index++)
        {
            if (!connected[index])
                continue;
            float distance = (points[index].position - preferred).sqrMagnitude;
            if (distance < selectedDistance || (Mathf.Approximately(distance, selectedDistance) && index < selected))
            {
                selected = index;
                selectedDistance = distance;
            }
        }

        return selected >= 0
            ? CreateCoordinateCandidate(points[selected].position, selectionRule)
            : new CoordinateCandidate { selectionRule = selectionRule };
    }

    private static CoordinateCandidate CreateCoordinateCandidate(Vector3 position, string selectionRule)
    {
        return new CoordinateCandidate { available = true, position = position, selectionRule = selectionRule };
    }

    private static int SelectRecommendedCandidate(IReadOnlyList<RouteCandidate> candidates)
    {
        int selected = -1;
        int selectedLength = int.MaxValue;
        float selectedZDistance = float.PositiveInfinity;
        for (int index = 0; index < candidates.Count; index++)
        {
            RouteCandidate candidate = candidates[index];
            if (!candidate.routeFound)
                continue;
            int pathLength = candidate.path.Count;
            float zDistance = Mathf.Abs(candidate.endpoint.z - candidates[candidates.Count / 2].requestedXZ.y);
            if (pathLength < selectedLength || (pathLength == selectedLength && zDistance < selectedZDistance))
            {
                selected = index;
                selectedLength = pathLength;
                selectedZDistance = zDistance;
            }
        }
        return selected;
    }

    private static int SelectRecommendedRuntimeCandidate(IReadOnlyList<RouteCandidate> candidates)
    {
        int selected = -1;
        int selectedTicks = int.MaxValue;
        for (int index = 0; index < candidates.Count; index++)
        {
            RouteCandidate candidate = candidates[index];
            if (!candidate.routeFound || !candidate.runtimeValidation.reachedEndpoint)
                continue;

            if (candidate.runtimeValidation.totalTicks < selectedTicks)
            {
                selected = index;
                selectedTicks = candidate.runtimeValidation.totalTicks;
            }
        }
        return selected;
    }

    private static void SummarizeUnselectedCandidates(
        IReadOnlyList<RouteCandidate> candidates,
        int recommendedIndex)
    {
        for (int index = 0; index < candidates.Count; index++)
        {
            if (index == recommendedIndex)
                continue;

            candidates[index].path.Clear();
            candidates[index].edges.Clear();
            candidates[index].runtimeValidation.edges.Clear();
        }
    }

    private static void ValidateRuntimeRoute(
        Scene scene,
        RouteCandidate candidate,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        RuntimeRouteValidation validation = candidate.runtimeValidation;
        validation.executed = true;
        RuntimeReplaySafety safety = validation.safety;
        GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(AdventureTrailGroundSurvey.RuntimePlayerPrefabPath);
        GameObject player = null;
        RuntimeAirborneExcursion airborne = null;
        try
        {
            player = PrefabUtility.InstantiatePrefab(prefab, scene) as GameObject;
            if (player == null)
                throw new InvalidOperationException("runtime Player prefabを生成できません。");
            PlayerMovement movement = player.GetComponent<PlayerMovement>();
            if (movement == null)
                throw new InvalidOperationException("runtime Player prefabにPlayerMovementがありません。");
            ConfigureRuntimeSafetyLimits(safety, movement);

            player.transform.position = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(candidate.path[0], runtimeCapsule);
            Physics.SyncTransforms();
            movement.Teleport(player.transform.position);
            if (!TrackRuntimeSafety(
                    scene, player, movement, runtimeCapsule, validation, safety,
                    ref airborne, player.transform.position, out string initialSafetyFailure))
            {
                validation.failureReason = initialSafetyFailure;
                return;
            }
            for (int edgeIndex = 1; edgeIndex < candidate.path.Count; edgeIndex++)
            {
                Vector3 targetRoot = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(candidate.path[edgeIndex], runtimeCapsule);
                var edge = new RuntimeEdgeValidation { edgeIndex = edgeIndex - 1, targetGroundPosition = candidate.path[edgeIndex] };
                float previousRemaining = float.PositiveInfinity;
                int stalledTicks = 0;
                for (int tick = 0; tick < RuntimeMaximumTicksPerEdge; tick++)
                {
                    Vector3 delta = targetRoot - player.transform.position;
                    delta.y = 0f;
                    float remaining = delta.magnitude;
                    if (remaining <= RuntimeWaypointToleranceMeters)
                    {
                        edge.reachedWaypoint = true;
                        break;
                    }

                    Physics.SyncTransforms();
                    Vector3 beforeMove = player.transform.position;
                    movement.Move(delta.x / remaining, delta.z / remaining, jump: false, deltaTime: Time.fixedDeltaTime);
                    Physics.SyncTransforms();
                    edge.ticks++;
                    validation.totalTicks++;
                    if (!TrackRuntimeSafety(
                            scene, player, movement, runtimeCapsule, validation, safety,
                            ref airborne, beforeMove, out string safetyFailure))
                    {
                        edge.finalPlayerPosition = player.transform.position;
                        validation.failureReason = safetyFailure;
                        validation.edges.Add(edge);
                        return;
                    }
                    Vector3 afterDelta = targetRoot - player.transform.position;
                    afterDelta.y = 0f;
                    float afterRemaining = afterDelta.magnitude;
                    stalledTicks = afterRemaining >= previousRemaining - 0.001f ? stalledTicks + 1 : 0;
                    previousRemaining = afterRemaining;
                    if (stalledTicks >= RuntimeStalledTickThreshold)
                    {
                        edge.stoppedBeforeWaypoint = true;
                        break;
                    }
                }

                Vector3 finalDelta = targetRoot - player.transform.position;
                finalDelta.y = 0f;
                edge.remainingPlanarDistanceMeters = finalDelta.magnitude;
                edge.finalPlayerPosition = player.transform.position;
                edge.groundedAtEnd = movement.IsGrounded;
                edge.reachedWaypoint |= edge.remainingPlanarDistanceMeters <= RuntimeWaypointToleranceMeters;
                validation.edges.Add(edge);
                if (!edge.reachedWaypoint)
                {
                    validation.failureReason = edge.stoppedBeforeWaypoint
                        ? "runtime_player_stopped_before_waypoint"
                        : "runtime_player_did_not_reach_waypoint_within_tick_limit";
                    return;
                }
            }

            for (int tick = 0; tick < RuntimeMaximumSettleTicks; tick++)
            {
                Physics.SyncTransforms();
                Vector3 beforeMove = player.transform.position;
                movement.Move(0f, 0f, jump: false, deltaTime: Time.fixedDeltaTime);
                Physics.SyncTransforms();
                safety.finalSettleTicks++;
                validation.totalTicks++;
                if (!TrackRuntimeSafety(
                        scene, player, movement, runtimeCapsule, validation, safety,
                        ref airborne, beforeMove, out string safetyFailure))
                {
                    validation.failureReason = safetyFailure;
                    return;
                }

                if (movement.IsGrounded && TryGetRuntimeSupportHeight(
                        scene, player, runtimeCapsule, out float supportY) &&
                    IsSupportHeightConsistent(player.transform.position, supportY, runtimeCapsule))
                {
                    safety.finalGrounded = true;
                    safety.finalSupportHeightConsistent = true;
                    safety.finalSettled = true;
                    break;
                }
            }

            if (airborne != null)
            {
                airborne.endTick = validation.totalTicks;
                safety.allAirborneExcursionsRegrounded = false;
            }
            if (!safety.finalSettled)
            {
                validation.failureReason = "runtime_final_settle_did_not_ground_on_consistent_support";
                return;
            }
            validation.reachedEndpoint = !safety.voidDetected && !safety.penetrationDetected &&
                safety.allAirborneExcursionsRegrounded;
        }
        finally
        {
            CanonicalizeRuntimeReport(validation);
            if (player != null)
                UnityEngine.Object.DestroyImmediate(player);
            // DestroyImmediate した PlayerMovement/CapsuleCollider を次の candidate/survey へ
            // 持ち越さない。WriteSurvey の連続実行は同一 process の PhysicsScene を共有する。
            Physics.SyncTransforms();
        }
    }

    private static bool TrackRuntimeSafety(
        Scene scene,
        GameObject player,
        PlayerMovement movement,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule,
        RuntimeRouteValidation validation,
        RuntimeReplaySafety safety,
        ref RuntimeAirborneExcursion airborne,
        Vector3 previousPosition,
        out string failureReason)
    {
        failureReason = null;
        if (!TryGetRuntimeSupportHeight(scene, player, runtimeCapsule, out float supportY))
        {
            safety.voidDetected = true;
            failureReason = "runtime_void_or_missing_support_within_probe_distance";
            return false;
        }
        if (!IsAboveSupportWithoutPenetration(player.transform.position, supportY, runtimeCapsule))
        {
            safety.penetrationDetected = true;
            failureReason = "runtime_player_penetrated_below_support_height";
            return false;
        }

        if (movement.IsGrounded)
        {
            if (airborne != null)
            {
                airborne.endTick = validation.totalTicks;
                airborne.regrounded = true;
                airborne = null;
            }
            return true;
        }

        if (airborne == null)
        {
            airborne = new RuntimeAirborneExcursion { startTick = validation.totalTicks };
            safety.airborneExcursions.Add(airborne);
        }

        airborne.ticks++;
        airborne.planarDistanceMeters += PlanarDistance(previousPosition, player.transform.position);
        airborne.exceededTickLimit = airborne.ticks > safety.maximumAirborneTicks;
        airborne.exceededPlanarDistanceLimit =
            airborne.planarDistanceMeters > safety.maximumAirbornePlanarDistanceMeters;
        if (airborne.exceededTickLimit || airborne.exceededPlanarDistanceLimit)
        {
            safety.allAirborneExcursionsRegrounded = false;
            failureReason = airborne.exceededTickLimit
                ? "runtime_airborne_tick_limit_exceeded"
                : "runtime_airborne_planar_distance_limit_exceeded";
            return false;
        }
        return true;
    }

    /// <summary>
    /// runtime replay が JSON に公開する測定値を centimetre 単位に固定する。
    /// これは出力の再現性のためだけの表現変換であり、移動・安全・到達の判定は必ず
    /// 正規化前の PhysX 値で完了してから呼び出す。
    /// </summary>
    private static void CanonicalizeRuntimeReport(RuntimeRouteValidation validation)
    {
        foreach (RuntimeEdgeValidation edge in validation.edges)
        {
            edge.finalPlayerPosition = CanonicalizeRuntimeReportPosition(edge.finalPlayerPosition);
            edge.remainingPlanarDistanceMeters = CanonicalizeRemainingDistanceForReport(
                edge.remainingPlanarDistanceMeters,
                edge.reachedWaypoint);
        }

        foreach (RuntimeAirborneExcursion excursion in validation.safety.airborneExcursions)
            excursion.planarDistanceMeters = CanonicalizeRuntimeReportDistance(excursion.planarDistanceMeters);
    }

    internal static float CanonicalizeRuntimeReportDistance(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
            return value;
        return Mathf.Round(value / RuntimeReportPrecisionMeters) * RuntimeReportPrecisionMeters;
    }

    internal static float CanonicalizeRemainingDistanceForReport(float value, bool reachedWaypoint)
    {
        float canonical = CanonicalizeRuntimeReportDistance(value);
        // 失敗した edge を 0.2049m -> 0.20m と表示すると、JSON の読み手には許容値内に
        // 見える。判定自体は raw 値で済んでいるが、報告値もその結論を曖昧にしない。
        if (!reachedWaypoint && value > 0f && canonical <= RuntimeWaypointToleranceMeters)
            return RuntimeWaypointToleranceMeters + RuntimeReportPrecisionMeters;
        return canonical;
    }

    private static Vector3 CanonicalizeRuntimeReportPosition(Vector3 position)
    {
        return new Vector3(
            CanonicalizeRuntimeReportDistance(position.x),
            CanonicalizeRuntimeReportDistance(position.y),
            CanonicalizeRuntimeReportDistance(position.z));
    }

    private static bool TryGetRuntimeSupportHeight(
        Scene scene,
        GameObject player,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule,
        out float supportY)
    {
        supportY = 0f;
        CapsuleCollider playerCollider = player.GetComponent<CapsuleCollider>();
        bool wasEnabled = playerCollider != null && playerCollider.enabled;
        if (playerCollider != null)
            playerCollider.enabled = false;
        try
        {
            Vector3 origin = player.transform.position + Vector3.up * runtimeCapsule.heightMeters;
            RaycastHit[] hits = Physics.RaycastAll(
                origin,
                Vector3.down,
                runtimeCapsule.heightMeters + RuntimeVoidProbeDistanceMeters,
                runtimeCapsule.collisionMask,
                QueryTriggerInteraction.Ignore);
            Array.Sort(hits, (left, right) => left.distance.CompareTo(right.distance));
            foreach (RaycastHit hit in hits)
            {
                if (hit.collider != null && hit.collider.gameObject.scene == scene)
                {
                    supportY = hit.point.y;
                    return true;
                }
            }
            return false;
        }
        finally
        {
            if (playerCollider != null)
                playerCollider.enabled = wasEnabled;
        }
    }

    private static void ConfigureRuntimeSafetyLimits(RuntimeReplaySafety safety, PlayerMovement movement)
    {
        var serializedMovement = new SerializedObject(movement);
        SerializedProperty gravityProperty = serializedMovement.FindProperty("gravity");
        if (gravityProperty == null || Mathf.Abs(gravityProperty.floatValue) <= 0.0001f)
            throw new InvalidOperationException("PlayerMovement のgravity設定が見つかりません。");

        safety.fixedDeltaTimeSeconds = Time.fixedDeltaTime;
        safety.gravityMetersPerSecondSquared = Mathf.Abs(gravityProperty.floatValue);
        safety.moveSpeedMetersPerSecond = movement.MoveSpeed;
        float fallSeconds = Mathf.Sqrt(2f * MaxDownhillDropMeters / safety.gravityMetersPerSecondSquared);
        safety.maximumAirborneTicks = Mathf.CeilToInt(fallSeconds / safety.fixedDeltaTimeSeconds) + RuntimeAirborneTickMargin;
        safety.maximumAirbornePlanarDistanceMeters =
            safety.moveSpeedMetersPerSecond * safety.fixedDeltaTimeSeconds * safety.maximumAirborneTicks;
    }

    private static bool IsAboveSupportWithoutPenetration(
        Vector3 playerPosition,
        float supportY,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        float expectedRootY = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(
            new Vector3(playerPosition.x, supportY, playerPosition.z), runtimeCapsule).y;
        return playerPosition.y >= expectedRootY - RuntimeMaximumSupportPenetrationMeters;
    }

    private static bool IsSupportHeightConsistent(
        Vector3 playerPosition,
        float supportY,
        AdventureTrailGroundSurvey.RuntimeCapsuleShape runtimeCapsule)
    {
        float expectedRootY = AdventureTrailGroundSurvey.GetCapsuleRootPositionAtGround(
            new Vector3(playerPosition.x, supportY, playerPosition.z), runtimeCapsule).y;
        return Mathf.Abs(playerPosition.y - expectedRootY) <= RuntimeMaximumSupportPenetrationMeters;
    }

    private static float PlanarDistance(Vector3 from, Vector3 to)
    {
        Vector3 delta = to - from;
        delta.y = 0f;
        return delta.magnitude;
    }

    private static string EdgeFailureReason(RouteEdge edge)
    {
        if (!edge.slopePasses)
            return "edge_slope_exceeds_limit";
        if (!edge.stepPasses)
            return "adjacent_height_difference_exceeds_limit";
        return "edge_body_collider_blocked";
    }

    private static int ToIndex(int column, int row, int rows) => column * rows + row;

    private static long ToUndirectedEdgeKey(int first, int second)
    {
        uint low = (uint)Mathf.Min(first, second);
        uint high = (uint)Mathf.Max(first, second);
        return ((long)low << 32) | high;
    }

    internal sealed class RuntimeRetryFixtureResult
    {
        public RuntimeSearchSummary search = new();
        public int rejectedEdgeCount;
        public List<int> selectedPath = new();
    }

    /// <summary>
    /// 再探索制御の回帰テスト用。最短primary routeのruntime停止edgeを無向除外し、
    /// alternative routeを再BFSするケースと、初回＋8再探索で尽きるケースを固定します。
    /// </summary>
    internal static RuntimeRetryFixtureResult RunRuntimeRetryFixtureForTesting(bool exhaustAllRoutes)
    {
        int routeCount = exhaustAllRoutes ? RuntimeMaximumReSearchAttempts + 1 : 2;
        var rejected = new HashSet<long>();
        var result = new RuntimeRetryFixtureResult();
        for (int pass = 0; pass <= RuntimeMaximumReSearchAttempts; pass++)
        {
            result.search.searchPasses++;
            List<int> path = FindRetryFixturePath(routeCount, rejected);
            if (path.Count == 0)
            {
                result.search.inconclusive = true;
                result.search.failureReason = "retry_fixture_no_remaining_geometry_path";
                break;
            }

            int intermediate = path[1];
            bool shouldFail = exhaustAllRoutes || intermediate == 1;
            if (!shouldFail)
            {
                result.search.converged = true;
                result.selectedPath = path;
                break;
            }

            if (pass >= RuntimeMaximumReSearchAttempts)
            {
                result.search.exhausted = true;
                result.search.inconclusive = true;
                result.search.failureReason = "runtime_failure_remains_after_maximum_research_attempts";
                break;
            }

            if (!rejected.Add(ToUndirectedEdgeKey(path[0], path[1])))
            {
                result.search.inconclusive = true;
                result.search.failureReason = "runtime_failure_edge_was_already_rejected";
                break;
            }
            result.search.reSearchAttempts++;
        }
        result.rejectedEdgeCount = rejected.Count;
        return result;
    }

    private static List<int> FindRetryFixturePath(int routeCount, ISet<long> rejected)
    {
        int goal = routeCount + 1;
        var previous = new int[goal + 1];
        Array.Fill(previous, -1);
        var queue = new Queue<int>();
        queue.Enqueue(0);
        previous[0] = 0;
        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            if (current == goal)
                break;
            if (current == 0)
            {
                for (int intermediate = 1; intermediate <= routeCount; intermediate++)
                {
                    if (rejected.Contains(ToUndirectedEdgeKey(current, intermediate)))
                        continue;
                    previous[intermediate] = current;
                    queue.Enqueue(intermediate);
                }
            }
            else if (current <= routeCount &&
                     !rejected.Contains(ToUndirectedEdgeKey(current, goal)) && previous[goal] < 0)
            {
                previous[goal] = current;
                queue.Enqueue(goal);
            }
        }
        if (previous[goal] < 0)
            return new List<int>();

        var result = new List<int>();
        for (int current = goal; current != 0; current = previous[current])
            result.Add(current);
        result.Add(0);
        result.Reverse();
        return result;
    }

    private static void AddReason(IDictionary<string, int> reasons, string reason)
    {
        if (string.IsNullOrEmpty(reason))
            return;
        reasons.TryGetValue(reason, out int count);
        reasons[reason] = count + 1;
    }

    private static List<ReasonCount> ToSortedReasonCounts(IReadOnlyDictionary<string, int> reasons)
    {
        var result = new List<ReasonCount>();
        foreach (KeyValuePair<string, int> reason in reasons)
            result.Add(new ReasonCount { reason = reason.Key, count = reason.Value });
        result.Sort((left, right) => string.CompareOrdinal(left.reason, right.reason));
        return result;
    }

    private static int CountTrue(IReadOnlyList<bool> values)
    {
        int count = 0;
        foreach (bool value in values)
            if (value)
                count++;
        return count;
    }

    private static int CountTrue(IReadOnlyList<GridPoint> values, Func<GridPoint, bool> predicate)
    {
        int count = 0;
        foreach (GridPoint value in values)
            if (predicate(value))
                count++;
        return count;
    }

    private static ConnectedComponentExtent DescribeConnectedComponent(
        IReadOnlyList<GridPoint> points,
        IReadOnlyList<bool> connected,
        Vector3 spawnPosition)
    {
        var result = new ConnectedComponentExtent();
        bool hasPoint = false;
        foreach (GridPoint point in points)
        {
            if (!connected[point.index])
                continue;

            if (!hasPoint)
            {
                result.available = true;
                result.minimum = point.position;
                result.maximum = point.position;
                result.furthestEast = point.position;
                hasPoint = true;
                continue;
            }

            result.minimum = Vector3.Min(result.minimum, point.position);
            result.maximum = Vector3.Max(result.maximum, point.position);
            if (point.position.x > result.furthestEast.x)
            {
                result.furthestEast = point.position;
            }
        }

        if (hasPoint)
            result.furthestEastDistanceFromSpawnMeters = Vector3.Distance(result.furthestEast, spawnPosition);
        return result;
    }

    private static List<TerrainTarget> CollectTerrainTargets(Scene scene)
    {
        var results = new List<TerrainTarget>();
        foreach (TerrainCollider collider in FindComponents<TerrainCollider>(scene))
        {
            if (!collider.enabled || collider.terrainData == null || !collider.gameObject.activeInHierarchy)
                continue;
            results.Add(new TerrainTarget { collider = collider, hierarchyPath = GetHierarchyPath(collider.transform) });
        }
        results.Sort((left, right) => string.CompareOrdinal(left.hierarchyPath, right.hierarchyPath));
        return results;
    }

    private static T FindSingle<T>(Scene scene) where T : Component
    {
        T result = null;
        int count = 0;
        foreach (T component in FindComponents<T>(scene))
        {
            result = component;
            count++;
        }
        if (count != 1)
            throw new InvalidOperationException($"{scene.path} の {typeof(T).Name} は1件である必要があります（現在 {count} 件）。");
        return result;
    }

    private static IEnumerable<T> FindComponents<T>(Scene scene) where T : Component
    {
        foreach (GameObject root in scene.GetRootGameObjects())
            foreach (T component in root.GetComponentsInChildren<T>(includeInactive: true))
                yield return component;
    }

    private static string GetHierarchyPath(Transform transform)
    {
        string path = transform.name;
        while (transform.parent != null)
        {
            transform = transform.parent;
            path = transform.name + "/" + path;
        }
        return path;
    }

    private static string ReadRequiredAbsoluteArgument(IReadOnlyList<string> arguments, string argumentName)
    {
        for (int index = 0; index < arguments.Count - 1; index++)
        {
            if (!string.Equals(arguments[index], argumentName, StringComparison.OrdinalIgnoreCase))
                continue;
            string value = arguments[index + 1];
            if (!string.IsNullOrWhiteSpace(value) && Path.IsPathRooted(value))
                return value;
            throw new ArgumentException($"{argumentName} には絶対パスを指定してください。");
        }
        throw new ArgumentException($"必須引数 {argumentName} がありません。");
    }
}
