using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 検証エリアのどこに、どのエネミーを、何体まで沸かせるかの一覧（ガント 40 番）。
///
/// シーンを直接編集せずにスポナー配置を管理するためのデータで、
/// <see cref="EnemyFieldDirector"/> が起動時に自ゾーン分だけを読み出して
/// <c>EnemySpawner</c> を組み立てる。仕様は docs/enemy-system-spec.md 10.2 に対応する。
/// </summary>
[CreateAssetMenu(fileName = "EnemyFieldLayout", menuName = "SeamlessMMO/Enemy Field Layout")]
public class EnemyFieldLayout : ScriptableObject
{
    /// <summary>スポナー 1 基分の配置設定。</summary>
    [Serializable]
    public class SpawnerPlacement
    {
        [Tooltip("このスポナーを配置するゾーンの整数 ID（GatewayConnector.ZoneIntId と一致するもの）。")]
        public int zoneIntId = 1;
        [Tooltip("シーンビューで区別するための名前。")]
        public string label = "Spawner";
        [Tooltip("スポナーのワールド座標。床の上であること。")]
        public Vector3 position;
        [Tooltip("沸かせるエネミーの定義。")]
        public EnemyDefinition definition;
        [Min(0)]
        [Tooltip("同時生存数。")]
        public int maxAlive = 3;
        [Min(0f)]
        [Tooltip("散布半径。")]
        public float spawnRadius = 6f;
    }

    [Tooltip("この検証エリアに置くスポナーの一覧。")]
    [SerializeField] private List<SpawnerPlacement> placements = new();

    /// <summary>配置一覧（読み取り専用）。</summary>
    public IReadOnlyList<SpawnerPlacement> Placements => placements;

    /// <summary>
    /// 指定ゾーンに属する配置だけを、呼び出し側が再利用するリストへコピーします。
    /// </summary>
    /// <param name="zoneIntId">対象ゾーンの整数 ID。</param>
    /// <param name="destination">コピー先。既存要素は消去されます。</param>
    public void CopyPlacementsForZone(int zoneIntId, List<SpawnerPlacement> destination)
    {
        destination.Clear();
        foreach (SpawnerPlacement placement in placements)
        {
            if (placement != null && placement.zoneIntId == zoneIntId && placement.definition != null)
                destination.Add(placement);
        }
    }
}
