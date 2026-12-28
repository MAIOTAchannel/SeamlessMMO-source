using System.Collections.Generic;
using System.Threading.Tasks;
using NetworkPackets.Movement;
using UnityEngine;

/// <summary>
/// PlayerMovement を持たない NPC（矢などの投射物）が、自身の現在速度を NpcDirector の
/// 移動配信管理へ提供するためのインターフェース。実装していない場合、配信パケットの速度は 0 として扱われる。
/// </summary>
public interface INpcVelocitySource
{
    Vector3 Velocity { get; }
}

/// <summary>
/// サーバーシーンで徘徊敵（EnemyAI）を統括生成し、管理下の NPC の移動更新を配信するディレクター。
/// シーン編集を避けるため、ThirdPersonCamera が Main Camera へ動的 AddComponent する既存慣習に倣い、
/// Server が存在するシーンへ自己ブートストラップする。
///
/// ServerCombatSystem が生成する矢のような外部生成 NPC も、RegisterManagedMovement で
/// このコンポーネントの配信管理へ乗せられる（配信ロジックの重複を避けるため）。
/// </summary>
[DefaultExecutionOrder(-1)]
public class NpcDirector : MonoBehaviour
{
    private const string EnemyPrefabKey = "Entity/Enemy";
    private const float SpawnHeightAboveGround = 1.5f;
    private const float SpawnSafetyMargin = 0.5f;
    private const float MinimumGroundHorizontalSize = 0.001f;

    [Header("Enemy Spawn")]
    [Tooltip("起動時にスポーンする敵の数。")]
    [SerializeField] private int enemyCount = 3;
    [Tooltip("敵スポーン範囲の中心（プレイヤー初期位置 (0,1.5,0) と干渉しない場所）。")]
    [SerializeField] private Vector3 spawnAreaCenter = new(8f, 1.5f, 8f);
    [Tooltip("敵スポーン範囲の半径。")]
    [SerializeField] private float spawnAreaRadius = 5f;

    private GatewayConnector _gatewayConnector;

    /// <summary>移動配信管理下の全 NPC（自前スポーンの敵 + 外部登録の矢など）。</summary>
    private readonly Dictionary<int, GameObject> _managedNpcs = new();

    /// <summary>自身がスポーン・所有する NPC（OnDestroy で後始末する対象）。</summary>
    private readonly HashSet<int> _ownedEntityIds = new();

    /// <summary>PlayerMovement 搭載 NPC のうち、直近で静止済み最終配信を送り終えた ID。</summary>
    private readonly HashSet<int> _settledNpcs = new();

    private bool _destroyed;

    /// <summary>
    /// シーンロード後、Server が存在し NpcDirector が未追加であれば Server の GameObject へ自己追加します。
    /// シーンファイルを直接編集せずに済ませるための起動フック。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Server server = FindFirstObjectByType<Server>();
        if (server == null || server.GetComponent<NpcDirector>() != null)
            return;

        server.gameObject.AddComponent<NpcDirector>();
    }

    /// <summary>
    /// GatewayConnector を解決し、初期の徘徊敵をスポーンします。
    /// </summary>
    private void Start()
    {
        _gatewayConnector = GetComponent<GatewayConnector>();
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();

        // EnemySpawner（ガント 38 番）が配置されている scene では、そちらが配置と補充を管理する。
        // 専用 layout が明示されている場合は、対象 zone の配置が 0 件でもその空配置を正本とする。
        // layout 未指定の既存 scene だけは、従来どおりスポナー 0 件ならランダム散布へフォールバックする。
        EnemyFieldDirector fieldDirector = FindFirstObjectByType<EnemyFieldDirector>();
        if (!ShouldSpawnLegacyEnemies(fieldDirector, FindFirstObjectByType<EnemySpawner>() != null))
        {
            Debug.Log("[NpcDirector] EnemyFieldDirector が専用配置を管理するため、既定の敵スポーンは行いません。");
            return;
        }

        ResolveSpawnAreaFromGround();
        _ = SpawnInitialEnemiesAsync();
    }

    /// <summary>
    /// <see cref="Start"/> の legacy enemy 散布判定です。明示 layout の空 zone は有効な配置結果なので、
    /// 既定散布へ戻さないことをテスト可能な形で固定します。
    /// </summary>
    public static bool ShouldSpawnLegacyEnemies(EnemyFieldDirector fieldDirector, bool hasFieldSpawner)
        => !hasFieldSpawner && (fieldDirector == null || !fieldDirector.SuppressesLegacyFallback);

    private void ResolveSpawnAreaFromGround()
    {
        Collider largestGround = null;
        float largestHorizontalArea = 0f;

        foreach (Collider candidate in FindObjectsByType<Collider>(FindObjectsSortMode.None))
        {
            if (candidate == null || !candidate.enabled || !candidate.gameObject.activeInHierarchy || candidate.isTrigger)
                continue;

            Bounds bounds = candidate.bounds;
            float minimumHorizontalSize = Mathf.Min(bounds.size.x, bounds.size.z);
            if (minimumHorizontalSize <= MinimumGroundHorizontalSize || bounds.size.y > minimumHorizontalSize)
                continue;

            float horizontalArea = bounds.size.x * bounds.size.z;
            if (horizontalArea <= largestHorizontalArea)
                continue;

            largestHorizontalArea = horizontalArea;
            largestGround = candidate;
        }

        if (largestGround == null)
            return;

        Bounds groundBounds = largestGround.bounds;
        spawnAreaCenter = new Vector3(
            groundBounds.center.x,
            groundBounds.max.y + SpawnHeightAboveGround,
            groundBounds.center.z);
        spawnAreaRadius = Mathf.Max(
            0f,
            Mathf.Min(groundBounds.extents.x, groundBounds.extents.z) - SpawnSafetyMargin);
    }

    /// <summary>
    /// enemyCount 体の敵を Addressables から生成し、サーバーエンティティ登録と興味管理登録、
    /// 移動配信管理への登録までを行います。
    /// </summary>
    private async Task SpawnInitialEnemiesAsync()
    {
        for (int i = 0; i < enemyCount; i++)
        {
            Vector2 offset = Random.insideUnitCircle * spawnAreaRadius;
            Vector3 pos = spawnAreaCenter + new Vector3(offset.x, 0f, offset.y);

            GameObject obj = await NetworkEntitySpawner.InstantiateAsync(EnemyPrefabKey, pos);
            if (_destroyed)
            {
                NetworkEntitySpawner.Release(obj);
                return;
            }

            if (obj == null)
                continue;

            int id = NetworkEntityManager.SpawnEntityOnServer(obj);
            _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
            _gatewayConnector?.RegisterNpcEntity(id, EnemyPrefabKey);

            _managedNpcs[id] = obj;
            _ownedEntityIds.Add(id);
        }
    }

    /// <summary>
    /// 外部（ServerCombatSystem など）が生成・登録済みの NPC を移動配信管理に乗せます。
    /// entityId は事前に NetworkEntityManager.SpawnEntityOnServer / GatewayConnector.RegisterNpcEntity
    /// 済みであることを前提とします。生成・興味管理登録・後始末は引き続き呼び出し側の責務です。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="obj">移動配信の対象となるゲームオブジェクト。</param>
    public void RegisterManagedMovement(int entityId, GameObject obj)
    {
        if (obj == null)
            return;

        _managedNpcs[entityId] = obj;
    }

    /// <summary>
    /// 外部で生成された NPC を移動配信管理へ登録し、このディレクターの後始末対象として引き取ります。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="obj">管理対象のゲームオブジェクト。</param>
    public void RegisterOwnedNpc(int entityId, GameObject obj)
    {
        if (obj == null)
            return;

        _managedNpcs[entityId] = obj;
        _ownedEntityIds.Add(entityId);
    }

    /// <summary>
    /// 登録した NPC を移動配信管理と所有対象から外します。
    /// GatewayConnector.UnregisterNpcEntity や NetworkEntityManager.RemoveEntity の呼び出しは、
    /// 引き続き呼び出し側の責務です。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    public void UnregisterManagedMovement(int entityId)
    {
        _managedNpcs.Remove(entityId);
        _ownedEntityIds.Remove(entityId);
        _settledNpcs.Remove(entityId);
    }

    /// <summary>
    /// 管理下の全 NPC の現在座標・速度を収集し、GatewayConnector 経由で可視ビューワーへ配信します。
    /// PlayerMovement 搭載の NPC（徘徊敵）は ServerMovementSystem と同様の静止検出で配信を間引き、
    /// それ以外（矢など）は寿命が尽きるまで毎フレーム配信します。
    /// </summary>
    private void LateUpdate()
    {
        if (_managedNpcs.Count == 0)
            return;

        using var phase = ZoneServerMetrics.MeasureFramePhase(ZoneFramePhase.Npc);

        List<int> deadIds = null;
        foreach (var pair in _managedNpcs)
        {
            GameObject obj = pair.Value;
            if (obj == null)
            {
                (deadIds ??= new List<int>()).Add(pair.Key);
                continue;
            }

            BroadcastNpcMovement(pair.Key, obj);
        }

        if (deadIds == null)
            return;

        foreach (int id in deadIds)
        {
            _managedNpcs.Remove(id);
            _settledNpcs.Remove(id);
            if (_ownedEntityIds.Remove(id))
                _gatewayConnector?.UnregisterNpcEntity(id);
        }
    }

    /// <summary>
    /// 1体の NPC の座標・速度から MoveUpdatePacket を組み立て、静止検出のある NPC は
    /// 静止直前の 1 回だけ forceSend で配信して以後の配信を止め、それ以外は毎フレーム配信します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="obj">配信対象のゲームオブジェクト。</param>
    /// <summary>毎フレームの NPC 移動配信で使い回すパケット。配信は同期に完結する。</summary>
    private readonly MoveUpdatePacket _reusableMovePacket = new();

    private void BroadcastNpcMovement(int entityId, GameObject obj)
    {
        Vector3 position = obj.transform.position;
        Vector3 velocity = obj.TryGetComponent(out INpcVelocitySource velocitySource)
            ? velocitySource.Velocity
            : Vector3.zero;

        // 毎フレーム NPC ごとに作らない。PublishMovementUpdate は同期に書き切るので使い回せる
        // （ServerMovementSystem と同じ手当て。ここだけ取り残されていた）。
        MoveUpdatePacket packet = _reusableMovePacket;
        packet.EntityId  = entityId;
        packet.PositionX = position.x;
        packet.PositionY = position.y;
        packet.PositionZ = position.z;
        packet.velocityX = velocity.x;
        packet.velocityY = velocity.y;
        packet.velocityZ = velocity.z;

        if (!obj.TryGetComponent(out PlayerMovement movement))
        {
            // PlayerMovement を持たない NPC（矢など）は静止判定を行わず毎フレーム配信する。
            _gatewayConnector?.PublishMovementUpdate(entityId, packet, forceSend: false);
            return;
        }

        packet.velocityX = movement.Velocity.x;
        packet.velocityY = movement.Velocity.y;
        packet.velocityZ = movement.Velocity.z;

        bool isSettled = movement.IsGrounded && movement.Velocity.sqrMagnitude < 0.0001f;
        if (isSettled)
        {
            if (_settledNpcs.Add(entityId))
                _gatewayConnector?.PublishMovementUpdate(entityId, packet, forceSend: true);
            return;
        }

        _settledNpcs.Remove(entityId);
        _gatewayConnector?.PublishMovementUpdate(entityId, packet, forceSend: false);
    }

    /// <summary>
    /// 自身が所有する NPC（自前スポーンの敵）をすべて興味管理から解除し、エンティティを削除します。
    /// 外部登録された NPC（矢など）のライフサイクルはこの後始末の対象外です（呼び出し側が別途管理）。
    /// </summary>
    private void OnDestroy()
    {
        _destroyed = true;

        foreach (int id in _ownedEntityIds)
        {
            _gatewayConnector?.UnregisterNpcEntity(id);
            NetworkEntityManager.RemoveEntity(id);
        }

        _ownedEntityIds.Clear();
        _managedNpcs.Clear();
        _settledNpcs.Clear();
    }
}
