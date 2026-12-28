using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 拡大した検証エリア（ガント 39 番）と、そこへのスポナー配置（ガント 40 番）の整合を検証するテスト。
///
/// 床の広さ・境界の位置・スポナー座標がずれると、実機で「床が無い場所を歩く」「境界を跨げない」
/// といった形でしか気付けないため、寸法をここで固定する。
/// </summary>
[TestFixture]
public class EnemyFieldLayoutTests
{
    private const string Zone1ScenePath = "Assets/_Server/Scenes/TestScene.unity";
    private const string Zone2ScenePath = "Assets/_Server/Scenes/Zone2.unity";
    private const string LayoutAssetPath = "Assets/_Shared/Resources/Enemy/EnemyFieldLayout.asset";

    [TestCase(Zone1ScenePath, 1)]
    [TestCase(Zone2ScenePath, 2)]
    public void ServerScene_GroundAndBoundaryMatchTheCanonicalLayout(string scenePath, int zoneIntId)
    {
        Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
        try
        {
            Vector3 expectedCenter = zoneIntId == 2
                ? VerificationAreaLayout.Zone2GroundCenter
                : VerificationAreaLayout.Zone1GroundCenter;

            Transform ground = FindGround(scene);
            Assert.IsNotNull(ground, $"{scenePath} に床が見つかりません。");
            Assert.AreEqual(expectedCenter.x, ground.position.x, 0.001f);
            Assert.AreEqual(expectedCenter.z, ground.position.z, 0.001f);
            Assert.AreEqual(VerificationAreaLayout.GroundPlaneScale, ground.localScale.x, 0.001f);
            Assert.AreEqual(VerificationAreaLayout.GroundPlaneScale, ground.localScale.z, 0.001f);

            var boundaries = new List<ZoneBoundaryTrigger>(FindComponents<ZoneBoundaryTrigger>(scene));
            Assert.IsNotEmpty(boundaries, $"{scenePath} にゾーン境界がありません。");
            foreach (ZoneBoundaryTrigger boundary in boundaries)
            {
                Assert.AreEqual(VerificationAreaLayout.BoundaryCenter, boundary.transform.position);
                Assert.AreEqual(VerificationAreaLayout.BoundarySize, boundary.transform.localScale);
            }
        }
        finally
        {
            EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }

    /// <summary>
    /// 境界ボリュームが両ゾーンの床の重なりの内側に完全に収まっていることを確認します。
    /// はみ出していると、境界にいるのに片方のゾーンでは床が無い状態になります。
    /// </summary>
    [Test]
    public void Boundary_SitsInsideTheOverlapOfBothGrounds()
    {
        Bounds boundary = VerificationAreaLayout.GetBoundaryBounds();
        Bounds zone1 = VerificationAreaLayout.GetGroundBounds(VerificationAreaLayout.Zone1GroundCenter);
        Bounds zone2 = VerificationAreaLayout.GetGroundBounds(VerificationAreaLayout.Zone2GroundCenter);

        float overlapMinX = Mathf.Max(zone1.min.x, zone2.min.x);
        float overlapMaxX = Mathf.Min(zone1.max.x, zone2.max.x);
        Assert.Greater(overlapMaxX, overlapMinX, "2 ゾーンの床が重なっていません。");

        Assert.GreaterOrEqual(boundary.min.x, overlapMinX, "境界が重なり領域より手前へはみ出しています。");
        Assert.LessOrEqual(boundary.max.x, overlapMaxX, "境界が重なり領域より奥へはみ出しています。");
        Assert.GreaterOrEqual(boundary.min.z, Mathf.Max(zone1.min.z, zone2.min.z));
        Assert.LessOrEqual(boundary.max.z, Mathf.Min(zone1.max.z, zone2.max.z));
    }

    [Test]
    public void PlayerSpawn_IsInsideZone1AndOutsideTheBoundary()
    {
        Assert.IsTrue(
            VerificationAreaLayout.IsInsideGround(
                VerificationAreaLayout.Zone1GroundCenter,
                VerificationAreaLayout.PlayerSpawnPosition,
                margin: 2f),
            "プレイヤー初期位置がゾーン 1 の床の外です。");

        Assert.IsFalse(
            VerificationAreaLayout.GetBoundaryBounds().Contains(VerificationAreaLayout.PlayerSpawnPosition),
            "プレイヤー初期位置が境界ボリュームの中にあると、参加直後に転送されてしまいます。");
    }

    [Test]
    public void Layout_IsLoadableFromResourcesAtTheDirectorPath()
    {
        var layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(LayoutAssetPath);
        Assert.IsNotNull(layout, $"{LayoutAssetPath} が見つかりません。");

        // EnemyFieldDirector が Resources.Load で引く既定パスと、アセットの実配置が一致していること。
        Assert.IsTrue(
            LayoutAssetPath.EndsWith("Resources/" + EnemyFieldDirector.DefaultLayoutResourcePath + ".asset"),
            $"レイアウトの配置が EnemyFieldDirector.DefaultLayoutResourcePath と一致しません: {LayoutAssetPath}");
    }

    [TestCase(1)]
    [TestCase(2)]
    public void Layout_PlacementsStayOnTheGroundAndClearTheBoundary(int zoneIntId)
    {
        EnemyFieldLayout layout = LoadLayout();
        Vector3 groundCenter = zoneIntId == 2
            ? VerificationAreaLayout.Zone2GroundCenter
            : VerificationAreaLayout.Zone1GroundCenter;

        var placements = new List<EnemyFieldLayout.SpawnerPlacement>();
        layout.CopyPlacementsForZone(zoneIntId, placements);
        Assert.IsNotEmpty(placements, $"zoneIntId={zoneIntId} の配置がありません。");

        foreach (EnemyFieldLayout.SpawnerPlacement placement in placements)
        {
            Assert.IsNotNull(placement.definition, $"{placement.label} に定義が設定されていません。");
            Assert.Greater(placement.maxAlive, 0, $"{placement.label} の同時生存数が 0 です。");

            // 散布半径ぶんの余白を取っても床の内側に収まること。
            Assert.IsTrue(
                VerificationAreaLayout.IsInsideGround(groundCenter, placement.position, placement.spawnRadius),
                $"{placement.label} は散布半径 {placement.spawnRadius} を含めると床からはみ出します（pos={placement.position}）。");

            // スポナー自体が境界の中にあると、沸いた直後に転送されてしまう。
            Assert.IsFalse(
                VerificationAreaLayout.GetBoundaryBounds().Contains(
                    new Vector3(placement.position.x, VerificationAreaLayout.BoundaryCenter.y, placement.position.z)),
                $"{placement.label} が境界ボリュームの中にあります（pos={placement.position}）。");
        }
    }

    /// <summary>
    /// 検証の狙いどおり、両ゾーンにエネミー 3 種すべてが存在することを確認します。
    /// </summary>
    [Test]
    public void Layout_CoversAllThreeVariantsInBothZones()
    {
        EnemyFieldLayout layout = LoadLayout();

        foreach (int zoneIntId in new[] { 1, 2 })
        {
            var placements = new List<EnemyFieldLayout.SpawnerPlacement>();
            layout.CopyPlacementsForZone(zoneIntId, placements);

            var enemyIds = new HashSet<string>();
            foreach (EnemyFieldLayout.SpawnerPlacement placement in placements)
                enemyIds.Add(placement.definition.EnemyId);

            CollectionAssert.IsSupersetOf(
                enemyIds,
                new[] { "enemy01", "enemy02", "enemy03" },
                $"zoneIntId={zoneIntId} に 3 種すべてが配置されていません。");
        }
    }

    private static EnemyFieldLayout LoadLayout()
    {
        var layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(LayoutAssetPath);
        Assert.IsNotNull(layout, $"{LayoutAssetPath} が見つかりません。");
        return layout;
    }

    private static Transform FindGround(Scene scene)
    {
        Transform best = null;
        float bestArea = 0f;

        foreach (Collider candidate in FindComponents<Collider>(scene))
        {
            // The synchronized client Terrain is the authoritative world collision surface,
            // while this test verifies the smaller canonical enemy-field Plane layout.
            if (candidate.isTrigger || candidate is TerrainCollider)
                continue;

            Bounds bounds = candidate.bounds;
            float minimumHorizontalSize = Mathf.Min(bounds.size.x, bounds.size.z);
            if (minimumHorizontalSize <= 0.001f || bounds.size.y > minimumHorizontalSize)
                continue;

            float area = bounds.size.x * bounds.size.z;
            if (area <= bestArea)
                continue;

            bestArea = area;
            best = candidate.transform;
        }

        return best;
    }

    private static IEnumerable<T> FindComponents<T>(Scene scene) where T : Component
    {
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            foreach (T component in root.GetComponentsInChildren<T>(includeInactive: true))
                yield return component;
        }
    }
}
