using UnityEngine;

/// <summary>
/// ヘッドレスサーバー(UNITY_SERVER)では描画を担う Terrain コンポーネントを取り除き、
/// 当たり判定用の TerrainCollider のみ残す。クライアントでは何もしない。
///
/// 地形の物理（PlayerMovement の CapsuleCast による接地・衝突）はサーバー権威のため、
/// TerrainCollider は維持する必要がある。TerrainCollider は Terrain とは独立して
/// terrainData を参照するので、Terrain コンポーネントだけ破棄しても当たり判定は機能する。
///
/// NetworkEntitySpawner の描画ストリップはスポーンエンティティ向けで、シーン配置の
/// Terrain は対象外。そのためシーンオブジェクト側にこのコンポーネントを付けて対処する。
/// </summary>
[RequireComponent(typeof(TerrainCollider))]
public class ServerTerrainStripper : MonoBehaviour
{
    /// <summary>
    /// Dedicated Server ビルドだけ描画用 Terrain を除去し、物理判定に必要な TerrainCollider は残します。
    /// </summary>
    private void Awake()
    {
#if UNITY_SERVER
        // 描画を担う Terrain コンポーネントのみ除去（ツリー/ディテール/ヒートマップ描画を含む）。
        // TerrainCollider は RequireComponent で保証され、ここでは触らない。
        Terrain terrain = GetComponent<Terrain>();
        if (terrain != null)
        {
            Destroy(terrain);
        }
#endif
    }
}
