using UnityEngine;

/// <summary>
/// サーバー権威の投射物（矢）をキネマティックに直進させる軽量コンポーネント。
/// PlayerMovement は使わず、重力・衝突なしで transform.position を毎フレーム直接進める。
/// 寿命が尽きたら移動配信管理・興味管理からの登録解除とエンティティ削除を自ら要求する。
///
/// クライアントでも同一アセンブリにビルドされ Arrow プレハブとして生成され得るため、
/// Server が存在しないインスタンス（クライアント側）では Awake で自身を無効化する。
/// クライアント側での見た目はサーバーが配信する MoveUpdatePacket を ClientMovementSystem が
/// 補間して動かすため、自走を止めても表示上の問題はない。
/// </summary>
public class ProjectileMovement : MonoBehaviour, INpcVelocitySource
{
    /// <summary>命中判定に使う球の半径（m）。細い矢でも高速移動ですり抜けないようにするための太さ。</summary>
    private const float HitProbeRadiusMeters = 0.25f;

    [Tooltip("直進速度。")]
    [SerializeField] private float speed = 15f;
    [Tooltip("生成からの寿命（秒）。")]
    [SerializeField] private float lifetimeSec = 3f;
    [Tooltip("命中判定に使うレイヤーマスク。")]
    [SerializeField] private LayerMask hitMask = ~0;

    private Vector3 _direction = Vector3.forward;
    private float _remainingLifetime;
    private int _entityId = -1;
    private GatewayConnector _gatewayConnector;
    private NpcDirector _npcDirector;
    private bool _initialized;
    private int _damage;
    private CombatFaction _faction = CombatFaction.Neutral;
    private int _ownerEntityId = -1;
    private CombatAuditProjection.AttackOrigin _auditOrigin;
    private readonly RaycastHit[] _hitBuffer = new RaycastHit[8];

    /// <summary>NpcDirector の移動配信管理へ提供する現在速度。</summary>
    public Vector3 Velocity => _direction * speed;

    /// <summary>ゾーン移動時に引き継ぐ残寿命（秒）。</summary>
    public float RemainingLifetimeSec => _remainingLifetime;

    /// <summary>命中時に与えるダメージ。ゾーン移動時に引き継ぐ。</summary>
    public int Damage => _damage;

    /// <summary>発射元の陣営。ゾーン移動時に引き継ぐ。</summary>
    public CombatFaction Faction => _faction;

    /// <summary>発射したエンティティの ID。自分自身へ当たらないようにするために使う。</summary>
    public int OwnerEntityId => _ownerEntityId;

    /// <summary>
    /// サーバー以外のインスタンスでは自走しないよう自身を無効化します。
    /// </summary>
    private void Awake()
    {
        if (Server.Instance == null)
        {
            enabled = false;
            return;
        }

        _remainingLifetime = lifetimeSec;
    }

    /// <summary>
    /// スポーン直後に ServerCombatSystem から呼び出され、進行方向とネットワーク上の身元、
    /// 寿命到達時の後始末に必要な参照を確定させます。
    /// </summary>
    /// <param name="direction">進行方向（内部で正規化する）。</param>
    /// <param name="entityId">NetworkEntityManager が発行したエンティティ ID。</param>
    /// <param name="gatewayConnector">興味管理からの登録解除に使う GatewayConnector。</param>
    /// <param name="npcDirector">移動配信管理からの登録解除に使う NpcDirector。</param>
    public void Initialize(Vector3 direction, int entityId, GatewayConnector gatewayConnector, NpcDirector npcDirector)
    {
        _direction = direction.sqrMagnitude > 0.0001f ? direction.normalized : Vector3.forward;
        _entityId = entityId;
        _gatewayConnector = gatewayConnector;
        _npcDirector = npcDirector;
        _initialized = true;
    }

    /// <summary>
    /// 命中時に必要となる、与ダメージ・発射陣営・発射者を設定します。
    /// 陣営が <see cref="CombatFaction.Neutral"/> の場合、この投射物は誰にもダメージを与えません。
    /// </summary>
    /// <param name="damage">命中時に与えるダメージ。</param>
    /// <param name="faction">発射元の陣営。</param>
    /// <param name="ownerEntityId">発射したエンティティの ID。不明な場合は -1。</param>
    public void ConfigureDamage(int damage, CombatFaction faction, int ownerEntityId, CombatAuditProjection.AttackOrigin auditOrigin = null)
    {
        _damage = Mathf.Max(0, damage);
        _faction = faction;
        _ownerEntityId = ownerEntityId;
        _auditOrigin = auditOrigin;
    }

    /// <summary>
    /// 別ゾーンから引き継いだ進行方向と残寿命で投射物を初期化します。
    /// </summary>
    /// <param name="velocity">引き継いだ速度。大きさではなく正規化した方向を使用します。</param>
    /// <param name="remainingLifetimeSec">引き継いだ残寿命（秒）。</param>
    /// <param name="entityId">NetworkEntityManager が発行した新しい ID。</param>
    /// <param name="gatewayConnector">興味管理からの登録解除に使う GatewayConnector。</param>
    /// <param name="npcDirector">移動配信管理からの登録解除に使う NpcDirector。</param>
    public void InitializeTransferred(
        Vector3 velocity,
        float remainingLifetimeSec,
        int entityId,
        GatewayConnector gatewayConnector,
        NpcDirector npcDirector)
    {
        Initialize(velocity, entityId, gatewayConnector, npcDirector);
        _remainingLifetime = Mathf.Max(0f, remainingLifetimeSec);
    }

    /// <summary>
    /// 毎フレーム直進させ、寿命が尽きたら自壊（登録解除・削除）を要求します。
    /// </summary>
    private void Update()
    {
        Vector3 step = _direction * speed * Time.deltaTime;
        if (TryHitAlong(transform.position, step))
        {
            Expire();
            return;
        }

        transform.position += step;

        _remainingLifetime -= Time.deltaTime;
        if (_remainingLifetime <= 0f)
            Expire();
    }

    /// <summary>
    /// このフレームの移動区間を球で走査し、最初に当たった相手へダメージを与えます。
    /// 発射者自身・同一陣営・HP を持たない相手はすり抜け、地形に当たった場合はダメージなしで消滅します。
    /// </summary>
    /// <param name="origin">走査の開始座標。</param>
    /// <param name="step">このフレームの移動ベクトル。</param>
    /// <returns>消滅すべき衝突があった場合は <c>true</c>。</returns>
    private bool TryHitAlong(Vector3 origin, Vector3 step)
    {
        float distance = step.magnitude;
        if (distance <= 0f)
            return false;

        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Sphere);
        int hitCount = Physics.SphereCastNonAlloc(
            origin,
            HitProbeRadiusMeters,
            step / distance,
            _hitBuffer,
            distance,
            hitMask,
            QueryTriggerInteraction.Ignore);

        // SphereCastNonAlloc は距離順を保証しないため、手前から順に処理できるよう自前で並べ替える。
        System.Array.Sort(_hitBuffer, 0, hitCount, HitDistanceComparer.Instance);

        for (int i = 0; i < hitCount; i++)
        {
            Collider hitCollider = _hitBuffer[i].collider;
            if (hitCollider == null || hitCollider.transform.IsChildOf(transform))
                continue;

            if (_ownerEntityId >= 0 && ResolveEntityId(hitCollider) == _ownerEntityId)
                continue;

            EntityHealth targetHealth = hitCollider.GetComponentInParent<EntityHealth>();
            if (targetHealth == null)
                return true; // 地形など。ダメージなしで消滅する。

            using (CombatAuditProjection.BeginVerifiedAttack(_auditOrigin))
                if (targetHealth.ApplyDamage(_damage, _ownerEntityId, _faction))
                    return true;

            // 同一陣営・撃破済みなど、ダメージが通らない相手はすり抜けて次の候補を見る。
        }

        return false;
    }

    /// <summary>
    /// <see cref="Physics.SphereCastNonAlloc"/> の結果を近い順に並べ替えるための比較子。
    /// </summary>
    private sealed class HitDistanceComparer : System.Collections.Generic.IComparer<RaycastHit>
    {
        public static readonly HitDistanceComparer Instance = new();

        public int Compare(RaycastHit x, RaycastHit y) => x.distance.CompareTo(y.distance);
    }

    /// <summary>
    /// コライダーの所属エンティティ ID を、親階層をたどって解決します。
    /// </summary>
    /// <param name="hitCollider">走査で当たったコライダー。</param>
    /// <returns>登録済みエンティティの ID。見つからない場合は -1。</returns>
    private static int ResolveEntityId(Collider hitCollider)
    {
        Transform current = hitCollider != null ? hitCollider.transform : null;
        while (current != null)
        {
            int entityId = NetworkEntityManager.GetEntityId(current.gameObject);
            if (entityId >= 0)
                return entityId;

            current = current.parent;
        }

        return -1;
    }

    /// <summary>
    /// 移動配信管理・興味管理からの登録解除とエンティティ削除を要求します。
    /// NetworkEntityManager.RemoveEntity が Addressables インスタンスの解放まで行います。
    /// </summary>
    private void Expire()
    {
        if (!_initialized || _entityId < 0)
            return;

        enabled = false; // 二重発火防止（削除完了までの間、追加の Update を止める）

        int entityId = _entityId;
        _entityId = -1;

        _npcDirector?.UnregisterManagedMovement(entityId);
        _gatewayConnector?.UnregisterNpcEntity(entityId);
        NetworkEntityManager.RemoveEntity(entityId);
    }
}
