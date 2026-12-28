using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>
/// 指定した <see cref="EnemyDefinition"/> のエネミーを、自身の周囲へ一定数まで沸かせ続けるスポナー（ガント 38 番）。
///
/// 生存数は <see cref="maxAlive"/> で頭打ちにし、撃破・ゾーン離脱で空いた枠を時間差で補充する。
/// 生成したエネミーの後始末（興味管理・移動配信・エンティティ登録の解除）は <see cref="EnemyBase"/> 側が行うため、
/// このクラスは「枠の管理」と「どこに沸かせるか」だけに責任を持つ。
///
/// 仕様は docs/enemy-system-spec.md 10.1 に対応する。
/// </summary>
public class EnemySpawner : MonoBehaviour, IEnemyDeathListener
{
    /// <summary>生成地点の床検証で、地点の何 m 上から下向きに探索するか。</summary>
    private const float GroundProbeUpOffset = 3f;
    /// <summary>生成地点の床検証で、地点の何 m 下まで床を探すか。</summary>
    private const float GroundProbeDownDistance = 10f;
    /// <summary>
    /// 床の上、何 m の高さへ仮置きするか。
    ///
    /// これはあくまで仮の高さで、最終的な足元は生成後の <see cref="PlaceOnGround"/> が
    /// 実際のカプセルの大きさから決める。プレハブの当たり判定は原点を中心に置かれており、
    /// 大きく育てた個体（Guardian は scale 1.4 なので原点から 1.4 m 下まで伸びる）では
    /// 固定値の余裕を超えて床へ食い込む。食い込んだ状態は CapsuleCast が重なりを
    /// 報告しないせいで「接地していない」と判定され続け、地面をすり抜けて落ちていく。
    /// </summary>
    private const float SpawnHeightAboveGround = 1.2f;
    /// <summary>床が見つからず生成を諦めた場合に、次を試すまでの秒数。</summary>
    private const float GroundSearchRetryIntervalSec = 1f;
    /// <summary>生成地点の候補を試す最大回数。</summary>
    private const int MaxSpawnPositionSamples = 12;

    [Tooltip("沸かせるエネミーの定義。未設定のスポナーは何もしない。")]
    [SerializeField] private EnemyDefinition definition;
    [Tooltip("同時に生存できる数。")]
    [Min(0)]
    [SerializeField] private int maxAlive = 3;
    [Tooltip("このスポナーの位置を中心とした散布半径。")]
    [Min(0f)]
    [SerializeField] private float spawnRadius = 6f;
    [Tooltip("起動から最初の生成までの秒数。")]
    [Min(0f)]
    [SerializeField] private float initialSpawnDelaySec = 0.5f;
    [Tooltip("空き枠を続けて埋めるときの生成間隔（秒）。")]
    [Min(0f)]
    [SerializeField] private float spawnIntervalSec = 1f;
    [Tooltip("生成地点の床検証に使うレイヤーマスク。既定では Default レイヤーだけを床として扱う。")]
    [SerializeField] private LayerMask groundMask = 1 << 0;

    private GatewayConnector _gatewayConnector;
    private NpcDirector _npcDirector;
    private float _nextSpawnTime;
    private bool _spawnInFlight;
    private bool _destroyed;
    private long _spawnGeneration;

    /// <summary>このスポナーが生存を把握しているエネミーの entityId。</summary>
    private readonly HashSet<int> _aliveEntityIds = new();
    /// <summary>entityId → スポーン世代。撃破が遅れて届いても別個体の encounter と混同しない。</summary>
    private readonly Dictionary<int, long> _spawnGenerationByEntityId = new();
    /// <summary>撃破された各枠を補充できる時刻。枠ごとに待機時間を独立させる。</summary>
    private readonly List<float> _pendingRespawnTimes = new();

    /// <summary>沸かせるエネミーの定義。</summary>
    public EnemyDefinition Definition => definition;

    /// <summary>同時に生存できる数。</summary>
    public int MaxAlive => maxAlive;

    /// <summary>現在このスポナーが把握している生存数（生成中の 1 体を含む）。</summary>
    public int AliveCount => _aliveEntityIds.Count + (_spawnInFlight ? 1 : 0);

    /// <summary>このスポナーが現在管理している個体かを返します。</summary>
    public bool Owns(EnemyBase enemy) => enemy != null && _aliveEntityIds.Contains(enemy.EntityId);

    /// <summary>管理ワールドから復元したときにスポナーを同定する永続 ID。</summary>
    public string AdminWorldObjectId { get; set; }

    /// <summary>スポーン済み個体と、このスポナー固有の単調増加世代。</summary>
    public event System.Action<EnemyBase, long> EnemySpawned;
    /// <summary>撃破通知。共有ボス側が encounter の終了処理へ接続するために使う。</summary>
    public event System.Action<EnemyBase, int, long> EnemyDied;

    /// <summary>
    /// レイアウトアセットなど外部から、沸かせる内容と範囲を実行時に確定させます。
    /// </summary>
    /// <param name="newDefinition">沸かせるエネミーの定義。</param>
    /// <param name="newMaxAlive">同時生存数。</param>
    /// <param name="newSpawnRadius">散布半径。</param>
    public void Configure(EnemyDefinition newDefinition, int newMaxAlive, float newSpawnRadius)
    {
        definition = newDefinition;
        maxAlive = Mathf.Max(0, newMaxAlive);
        spawnRadius = Mathf.Max(0f, newSpawnRadius);
    }

    /// <summary>既存の定義アセットに書き込まず、このスポナーの補充待ちだけを変更します。</summary>
    public void ApplyAdminRespawnDelay(float seconds)
    {
        _adminRespawnDelaySec = seconds >= 0f ? seconds : -1f;
    }

    private float _adminRespawnDelaySec = -1f;

    private void Start()
    {
        _gatewayConnector = FindFirstObjectByType<GatewayConnector>();
        _npcDirector = FindFirstObjectByType<NpcDirector>();
        _nextSpawnTime = Time.time + initialSpawnDelaySec;
    }

    /// <summary>
    /// 空き枠があり、かつ補充時刻に達していれば 1 体だけ生成を開始します。
    /// 生成は非同期なので、完了までは <see cref="_spawnInFlight"/> で二重生成を防ぎます。
    /// </summary>
    private void Update()
    {
        if (definition == null || Server.Instance == null)
            return;

        if (_spawnInFlight || AliveCount >= maxAlive || Time.time < _nextSpawnTime)
            return;

        int readyRespawnIndex = FindReadyRespawnIndex();
        bool hasUnreservedSlot = AliveCount + _pendingRespawnTimes.Count < maxAlive;
        if (readyRespawnIndex < 0 && !hasUnreservedSlot)
            return;

        _nextSpawnTime = Time.time + spawnIntervalSec;

        if (!TryResolveSpawnPosition(out Vector3 spawnPosition))
        {
            // 床が見つからない位置に置かれている可能性があるため、間隔を空けて再試行する。
            _nextSpawnTime = Time.time + GroundSearchRetryIntervalSec;
            ThrottledLog.Warn(
                GetInstanceID(),
                $"[EnemySpawner] {name}: 床のある生成地点が見つかりませんでした（radius={spawnRadius}）。",
                5f);
            return;
        }

        if (readyRespawnIndex >= 0)
            _pendingRespawnTimes.RemoveAt(readyRespawnIndex);

        _spawnInFlight = true;
        _ = SpawnOneAsync(spawnPosition);
    }

    /// <summary>
    /// Addressables からエネミーを 1 体生成し、エンティティ登録・興味管理・移動配信・撃破通知の
    /// 受け取りまでを結線します。
    /// </summary>
    /// <param name="spawnPosition">生成するワールド座標。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    private async Task SpawnOneAsync(Vector3 spawnPosition)
    {
        EnemyDefinition spawningDefinition = definition;
        GameObject obj = null;

        try
        {
            obj = await NetworkEntitySpawner.InstantiateAsync(spawningDefinition.PrefabKey, spawnPosition);
        }
        finally
        {
            _spawnInFlight = false;
        }

        if (obj == null)
            return;

        if (_destroyed || this == null)
        {
            NetworkEntitySpawner.Release(obj);
            return;
        }

        // エンティティ ID を配る前に足元を確定させる。ここで直しておかないと、
        // 床へ食い込んだ座標がそのまま初期位置としてクライアントへ配信される。
        PlaceOnGround(obj);

        int entityId = NetworkEntityManager.SpawnEntityOnServer(obj);

        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.RegisterNpcEntity(entityId, spawningDefinition.PrefabKey);

        _npcDirector ??= FindFirstObjectByType<NpcDirector>();
        _npcDirector?.RegisterManagedMovement(entityId, obj);

        _aliveEntityIds.Add(entityId);

        EnemyBase enemy = EnsureEnemyController(obj, spawningDefinition);
        if (enemy != null)
        {
            enemy.Configure(spawningDefinition, this);
            long generation = ++_spawnGeneration;
            _spawnGenerationByEntityId[entityId] = generation;
            EnemySpawned?.Invoke(enemy, generation);
        }
        else
        {
            ThrottledLog.Warn(
                GetInstanceID(),
                $"[EnemySpawner] {name}: {spawningDefinition.PrefabKey} に EnemyBase がありません。撃破・補充は機能しません。");
        }
    }

    /// <summary>
    /// 共有表示 Prefab にはサーバー専用スクリプトを埋め込まないため、権威ゾーンだけで
    /// 定義に対応する AI を付与します。TrailGuardian は専用 Addressables prefab なので、
    /// enemy03 を動的に差し替えず prefab 上の専用 controller を必須にします。
    /// </summary>
    internal static EnemyBase EnsureEnemyController(GameObject obj, EnemyDefinition spawningDefinition)
    {
        if (spawningDefinition != null && spawningDefinition.EnemyId == TrailGuardianEnemy.EnemyId)
        {
            EnemyBase[] controllers = obj.GetComponents<EnemyBase>();
            if (controllers.Length == 1 && controllers[0] is TrailGuardianEnemy guardian)
                return guardian;
            Debug.LogError("[EnemySpawner] Entity/TrailGuardian prefab must contain exactly one TrailGuardianEnemy controller.");
            return null;
        }
        if (obj.TryGetComponent(out EnemyBase existing))
            return existing;

        return spawningDefinition != null && spawningDefinition.AttackKind == EnemyAttackKind.Ranged
            ? obj.AddComponent<RangedEnemy>()
            : obj.AddComponent<MeleeEnemy>();
    }

    /// <summary>
    /// 生成直後のエネミーを、実際の当たり判定の大きさに合わせて床へ載せ直します。
    ///
    /// <see cref="SpawnHeightAboveGround"/> は個体の大きさを知らない固定値なので、
    /// 大きい個体はこの時点で床へ食い込んでいる。<see cref="PlayerMovement.SnapToGround"/> は
    /// 上からの Raycast で床を探すため、食い込んだ状態からでも正しい高さへ戻せる。
    /// </summary>
    /// <param name="spawned">生成したエネミーの GameObject。</param>
    private void PlaceOnGround(GameObject spawned)
    {
        if (!spawned.TryGetComponent(out PlayerMovement movement))
            return;

        if (movement.SnapToGround())
            return;

        ThrottledLog.Warn(
            GetInstanceID(),
            $"[EnemySpawner] {name}: {spawned.name} の足元を床へ載せられませんでした。",
            5f);
    }

    /// <summary>
    /// 撃破されたエネミーを生存枠から外し、定義のリスポーン待ち時間の後に補充されるようにします。
    /// </summary>
    /// <param name="enemy">撃破されたエネミー。</param>
    /// <param name="killerEntityId">とどめを刺したエンティティの ID。</param>
    public void OnEnemyDied(EnemyBase enemy, int killerEntityId)
    {
        if (enemy != null && _spawnGenerationByEntityId.TryGetValue(enemy.EntityId, out long generation))
            EnemyDied?.Invoke(enemy, killerEntityId, generation);
        if (!ReleaseSlot(enemy))
            return;

        float delay = _adminRespawnDelaySec >= 0f ? _adminRespawnDelaySec : (definition != null ? definition.RespawnDelaySec : spawnIntervalSec);
        if (AliveCount + _pendingRespawnTimes.Count < maxAlive)
            _pendingRespawnTimes.Add(Time.time + delay);
    }

    /// <summary>
    /// ゾーン移動などで管理外になったエネミーを生存枠から外します。撃破ではないため待ち時間は伸ばしません。
    /// </summary>
    /// <param name="enemy">離脱したエネミー。</param>
    public void OnEnemyLeft(EnemyBase enemy)
    {
        ReleaseSlot(enemy);
    }

    private bool ReleaseSlot(EnemyBase enemy)
    {
        if (enemy == null)
            return false;

        _spawnGenerationByEntityId.Remove(enemy.EntityId);
        return _aliveEntityIds.Remove(enemy.EntityId);
    }

    /// <summary>
    /// 待機期限を迎えた補充枠のうち、最も古いものを返します。
    /// </summary>
    /// <returns>補充可能な要素のインデックス。まだ期限前なら -1。</returns>
    private int FindReadyRespawnIndex()
    {
        int readyIndex = -1;
        float earliestTime = float.MaxValue;

        for (int i = 0; i < _pendingRespawnTimes.Count; i++)
        {
            float dueTime = _pendingRespawnTimes[i];
            if (dueTime <= Time.time && dueTime < earliestTime)
            {
                earliestTime = dueTime;
                readyIndex = i;
            }
        }

        return readyIndex;
    }

    /// <summary>
    /// 散布半径内で、下に床がある地点を探します。
    /// </summary>
    /// <param name="spawnPosition">見つかった生成座標。</param>
    /// <returns>床のある地点が見つかった場合は <c>true</c>。</returns>
    private bool TryResolveSpawnPosition(out Vector3 spawnPosition)
    {
        Vector3 origin = transform.position;

        for (int i = 0; i < MaxSpawnPositionSamples; i++)
        {
            // 先にランダム地点を試し、最後だけ中心をフォールバックにする。
            // 中心を最初にすると平坦な床では必ず成功し、spawnRadius が実質無効になる。
            Vector2 offset = i == MaxSpawnPositionSamples - 1
                ? Vector2.zero
                : Random.insideUnitCircle * spawnRadius;
            var candidate = new Vector3(origin.x + offset.x, origin.y, origin.z + offset.y);

            ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Ray);
            if (!Physics.Raycast(
                    candidate + Vector3.up * GroundProbeUpOffset,
                    Vector3.down,
                    out RaycastHit hit,
                    GroundProbeUpOffset + GroundProbeDownDistance,
                    groundMask,
                    QueryTriggerInteraction.Ignore))
            {
                continue;
            }

            spawnPosition = hit.point + Vector3.up * SpawnHeightAboveGround;
            return true;
        }

        spawnPosition = default;
        return false;
    }

    /// <summary>
    /// 生存中のエネミーをすべて興味管理・エンティティ登録から外します。
    /// シーン終了時に配信対象だけが残るのを防ぎます。
    /// </summary>
    private void OnDestroy()
    {
        _destroyed = true;

        foreach (int entityId in _aliveEntityIds)
        {
            _npcDirector?.UnregisterManagedMovement(entityId);
            _gatewayConnector?.UnregisterNpcEntity(entityId);
            NetworkEntityManager.RemoveEntity(entityId);
        }

        _aliveEntityIds.Clear();
        _spawnGenerationByEntityId.Clear();
        _pendingRespawnTimes.Clear();
    }

    /// <summary>
    /// 散布半径をシーンビューで確認できるようにします。
    /// </summary>
    private void OnDrawGizmosSelected()
    {
        Gizmos.color = new Color(0.9f, 0.3f, 0.3f, 0.35f);
        Gizmos.DrawWireSphere(transform.position, spawnRadius);
    }
}
