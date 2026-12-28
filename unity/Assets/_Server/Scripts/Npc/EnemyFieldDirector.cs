using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// <see cref="EnemyFieldLayout"/> を読み込み、自ゾーンに属するスポナーを実行時に組み立てるディレクター（ガント 40 番）。
///
/// シーンの手編集を避けるため、既存の自己ブートストラップ規約（NpcDirector / ServerCombatSystem）に倣い、
/// Server が存在するシーンへ自動的に追加される。レイアウトが見つからない場合は何もせず、
/// 従来どおり <see cref="NpcDirector"/> の単純散布へフォールバックする。
///
/// 仕様は docs/enemy-system-spec.md 10.2 に対応する。
/// </summary>
[DefaultExecutionOrder(-2)]
public class EnemyFieldDirector : MonoBehaviour
{
    /// <summary>Resources から読み込むレイアウトアセットのパス（拡張子なし）。</summary>
    public const string DefaultLayoutResourcePath = "Enemy/EnemyFieldLayout";

    [Tooltip("使用するレイアウト。未設定なら Resources から DefaultLayoutResourcePath を読み込む。")]
    [SerializeField] private EnemyFieldLayout layout;

    private readonly List<EnemyFieldLayout.SpawnerPlacement> _placements = new();
    private readonly List<EnemySpawner> _spawners = new();

    /// <summary>このディレクターが組み立てたスポナー。</summary>
    public IReadOnlyList<EnemySpawner> Spawners => _spawners;

    /// <summary>
    /// scene に明示的に割り当てた layout がある場合は、対象 zone の配置が 0 件でも
    /// <see cref="NpcDirector"/> の旧来ランダム散布を使わない。
    /// </summary>
    /// <remarks>
    /// layout 未指定で Resources の既定 asset を探す既存 scene は、この契約に含めない。
    /// それらは従来どおり、layout が見つからない場合に NpcDirector へフォールバックする。
    /// </remarks>
    public bool SuppressesLegacyFallback => layout != null;

#if UNITY_EDITOR
    /// <summary>専用 server scene の生成時に共有 default layout を明示的に避ける設定入口です。</summary>
    public void ConfigureLayoutForEditor(EnemyFieldLayout value)
    {
        layout = value;
    }
#endif

    /// <summary>
    /// シーンロード後、Server が存在し EnemyFieldDirector が未追加であれば Server の GameObject へ自己追加します。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Server server = FindFirstObjectByType<Server>();
        if (server == null || server.GetComponent<EnemyFieldDirector>() != null)
            return;

        server.gameObject.AddComponent<EnemyFieldDirector>();
    }

    private void Start()
    {
        GatewayConnector connector = FindFirstObjectByType<GatewayConnector>();
        if (connector == null)
        {
            Debug.LogWarning("[EnemyFieldDirector] GatewayConnector が見つからないため、スポナーを配置しません。");
            return;
        }

        BuildSpawners(connector.ZoneIntId);
    }

    /// <summary>
    /// 指定ゾーンの配置一覧から、子オブジェクトとして <see cref="EnemySpawner"/> を作成します。
    /// </summary>
    /// <param name="zoneIntId">このサーバーが担当するゾーンの整数 ID。</param>
    public void BuildSpawners(int zoneIntId)
    {
        // Start 以外から再度呼ばれても、生存数上限を二重に持つスポナーを追加しない。
        if (_spawners.Count > 0)
            return;

        EnemyFieldLayout resolvedLayout = ResolveLayout();
        if (resolvedLayout == null)
        {
            Debug.Log("[EnemyFieldDirector] EnemyFieldLayout が見つからないため、NpcDirector の既定散布に任せます。");
            return;
        }

        resolvedLayout.CopyPlacementsForZone(zoneIntId, _placements);
        if (_placements.Count == 0)
        {
            Debug.LogWarning($"[EnemyFieldDirector] zoneIntId={zoneIntId} に対応する配置がレイアウトにありません。");
            return;
        }

        ServerZoneCoordinateOrigin coordinateOrigin = FindFirstObjectByType<ServerZoneCoordinateOrigin>();
        foreach (EnemyFieldLayout.SpawnerPlacement placement in _placements)
        {
            var spawnerObject = new GameObject($"EnemySpawner_{placement.label}");
            spawnerObject.transform.SetParent(transform, worldPositionStays: true);
            // EnemyFieldLayout は authoring world 座標を保持する。起動済み server scene は local
            // frame なので、Start で生成するスポナーにも同じ固定 origin を引く。
            spawnerObject.transform.position = coordinateOrigin != null
                ? placement.position - coordinateOrigin.LocalOriginAsFloat
                : placement.position;

            EnemySpawner spawner = spawnerObject.AddComponent<EnemySpawner>();
            spawner.Configure(placement.definition, placement.maxAlive, placement.spawnRadius);
            _spawners.Add(spawner);
        }

        Debug.Log($"[EnemyFieldDirector] zoneIntId={zoneIntId} に {_spawners.Count} 基のスポナーを配置しました。");
    }

    /// <summary>
    /// シリアライズ済みのレイアウトを優先し、無ければ Resources から既定のレイアウトを読み込みます。
    /// </summary>
    /// <returns>使用するレイアウト。見つからない場合は null。</returns>
    private EnemyFieldLayout ResolveLayout()
    {
        layout ??= Resources.Load<EnemyFieldLayout>(DefaultLayoutResourcePath);
        return layout;
    }
}
