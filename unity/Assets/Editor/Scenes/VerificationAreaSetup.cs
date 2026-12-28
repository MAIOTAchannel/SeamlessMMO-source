using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 検証エリア（ガント 39 番）の床とゾーン境界を、<see cref="VerificationAreaLayout"/> の正の寸法へ揃えるエディタ拡張。
///
/// サーバー 2 ゾーンのシーンは本コマンドで適用済み。クライアントシーンは地形の作り込みが進行中のため
/// 自動適用せず、必要になった時点でこのコマンドを手動実行するか、同じ寸法で地形を用意する。
///
/// メニュー: SeamlessMMO/検証エリア/...
/// </summary>
public static class VerificationAreaSetup
{
    private const string ServerZone1ScenePath = "Assets/_Server/Scenes/TestScene.unity";
    private const string ServerZone2ScenePath = "Assets/_Server/Scenes/Zone2.unity";

    /// <summary>
    /// 現在開いているシーンの床（Plane）とゾーン境界を、正の寸法へ揃えます。
    /// どちらのゾーンとして扱うかは、シーン内の GatewayConnector の zoneIntId から判定します。
    /// </summary>
    [MenuItem("SeamlessMMO/Scenes/Verification/Apply Layout to Open Scene")]
    public static void ApplyToOpenScene()
    {
        Scene scene = SceneManager.GetActiveScene();
        if (!scene.IsValid())
        {
            Debug.LogWarning("[VerificationAreaSetup] 有効なシーンが開かれていません。");
            return;
        }

        int zoneIntId = ResolveZoneIntId(scene);
        int changed = Apply(scene, zoneIntId);

        if (changed > 0)
        {
            EditorSceneManager.MarkSceneDirty(scene);
            Debug.Log($"[VerificationAreaSetup] {scene.name}: {changed} 件を正のレイアウトへ更新しました（zoneIntId={zoneIntId}）。保存は手動で行ってください。");
        }
        else
        {
            Debug.Log($"[VerificationAreaSetup] {scene.name}: 既に正のレイアウトと一致しています。");
        }
    }

    /// <summary>
    /// サーバーの 2 ゾーンとクライアントのシーンについて、正の寸法との差分を報告します（変更はしません）。
    /// </summary>
    [MenuItem("SeamlessMMO/Scenes/Verification/Validate Server Scene Layout")]
    public static void VerifyServerScenes()
    {
        foreach ((string path, int zoneIntId) in new[] { (ServerZone1ScenePath, 1), (ServerZone2ScenePath, 2) })
        {
            Scene scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            foreach (string issue in Inspect(scene, zoneIntId))
                Debug.LogWarning($"[VerificationAreaSetup] {path}: {issue}");

            EditorSceneManager.CloseScene(scene, removeScene: true);
        }

        Debug.Log("[VerificationAreaSetup] サーバーシーンの検証が完了しました（警告が無ければ一致しています）。");
    }

    /// <summary>
    /// シーン内の床と境界を正の寸法へ揃え、変更した件数を返します。
    /// </summary>
    /// <param name="scene">対象シーン。</param>
    /// <param name="zoneIntId">このシーンが担当するゾーンの整数 ID。</param>
    /// <returns>変更した Transform の件数。</returns>
    private static int Apply(Scene scene, int zoneIntId)
    {
        int changed = 0;

        Transform ground = FindGroundTransform(scene);
        if (ground != null)
        {
            Vector3 center = GetGroundCenter(zoneIntId);
            var scale = new Vector3(
                VerificationAreaLayout.GroundPlaneScale,
                VerificationAreaLayout.GroundPlaneScale,
                VerificationAreaLayout.GroundPlaneScale);

            if (ground.position != center || ground.localScale != scale)
            {
                Undo.RecordObject(ground, "Apply verification area layout");
                ground.position = center;
                ground.localScale = scale;
                changed++;
            }
        }

        foreach (ZoneBoundaryTrigger boundary in FindComponents<ZoneBoundaryTrigger>(scene))
        {
            Transform boundaryTransform = boundary.transform;
            if (boundaryTransform.position == VerificationAreaLayout.BoundaryCenter &&
                boundaryTransform.localScale == VerificationAreaLayout.BoundarySize)
            {
                continue;
            }

            Undo.RecordObject(boundaryTransform, "Apply verification area layout");
            boundaryTransform.position = VerificationAreaLayout.BoundaryCenter;
            // BoxCollider のサイズを 1 に保つ運用のため、スケール側で大きさを表現する。
            boundaryTransform.localScale = VerificationAreaLayout.BoundarySize;
            changed++;
        }

        return changed;
    }

    /// <summary>
    /// 正の寸法との差分を、人が読める文言の一覧として返します。
    /// </summary>
    /// <param name="scene">対象シーン。</param>
    /// <param name="zoneIntId">このシーンが担当するゾーンの整数 ID。</param>
    /// <returns>差分の説明。差分が無ければ空。</returns>
    private static IEnumerable<string> Inspect(Scene scene, int zoneIntId)
    {
        Transform ground = FindGroundTransform(scene);
        if (ground == null)
        {
            yield return "床（Plane）が見つかりません。";
        }
        else
        {
            Vector3 center = GetGroundCenter(zoneIntId);
            if (ground.position != center)
                yield return $"床の中心が {ground.position} です（期待値 {center}）。";
            if (!Mathf.Approximately(ground.localScale.x, VerificationAreaLayout.GroundPlaneScale))
                yield return $"床のスケールが {ground.localScale.x} です（期待値 {VerificationAreaLayout.GroundPlaneScale}）。";
        }

        foreach (ZoneBoundaryTrigger boundary in FindComponents<ZoneBoundaryTrigger>(scene))
        {
            Transform boundaryTransform = boundary.transform;
            if (boundaryTransform.position != VerificationAreaLayout.BoundaryCenter)
                yield return $"境界 {boundary.name} の中心が {boundaryTransform.position} です（期待値 {VerificationAreaLayout.BoundaryCenter}）。";
            if (boundaryTransform.localScale != VerificationAreaLayout.BoundarySize)
                yield return $"境界 {boundary.name} の大きさが {boundaryTransform.localScale} です（期待値 {VerificationAreaLayout.BoundarySize}）。";
        }
    }

    private static Vector3 GetGroundCenter(int zoneIntId)
        => zoneIntId == 2 ? VerificationAreaLayout.Zone2GroundCenter : VerificationAreaLayout.Zone1GroundCenter;

    /// <summary>
    /// シーン内の GatewayConnector から担当ゾーンを読み取ります。見つからない場合はゾーン 1 とみなします。
    /// </summary>
    /// <param name="scene">対象シーン。</param>
    /// <returns>担当ゾーンの整数 ID。</returns>
    private static int ResolveZoneIntId(Scene scene)
    {
        foreach (GatewayConnector connector in FindComponents<GatewayConnector>(scene))
            return connector.ZoneIntId;

        return 1;
    }

    /// <summary>
    /// 水平方向に最も広い、トリガーではないコライダーを床とみなして返します。
    /// </summary>
    /// <param name="scene">対象シーン。</param>
    /// <returns>床の Transform。見つからない場合は null。</returns>
    private static Transform FindGroundTransform(Scene scene)
    {
        Transform best = null;
        float bestArea = 0f;

        foreach (Collider candidate in FindComponents<Collider>(scene))
        {
            if (candidate.isTrigger)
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
