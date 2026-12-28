using System.Collections.Generic;
using NetworkPackets.Combat;
using Unity.Behavior;
using UnityEngine;

/// <summary>
/// 撃破されたエネミーの後始末と補充を担当する側（スポナー）が実装する通知先。
/// </summary>
public interface IEnemyDeathListener
{
    /// <summary>
    /// 管理下のエネミーが撃破されたときに呼ばれます。
    /// </summary>
    /// <param name="enemy">撃破されたエネミー。</param>
    /// <param name="killerEntityId">とどめを刺したエンティティの ID。不明な場合は -1。</param>
    void OnEnemyDied(EnemyBase enemy, int killerEntityId);

    /// <summary>
    /// 管理下のエネミーが撃破以外の理由（ゾーン移動など）で管理外になったときに呼ばれます。
    /// </summary>
    /// <param name="enemy">離脱したエネミー。</param>
    void OnEnemyLeft(EnemyBase enemy);
}

/// <summary>
/// 全エネミー共通の土台（ガント 34 番）。徘徊・索敵・追跡・攻撃・帰還・撃破の状態遷移と、
/// <see cref="EnemyDefinition"/> の値の適用を一手に引き受ける。
///
/// 種類ごとの差は原則 <see cref="EnemyDefinition"/> の値で表し、
/// データで表せない「当て方」だけを <see cref="ExecuteAttack"/> の実装へ委ねる。
///
/// クライアントでも同一プレハブが生成されうるため、Server が存在しないインスタンスでは
/// Awake で自身を無効化して二重シミュレーションを防ぐ（既存 NPC と同じ規約）。
/// 仕様は docs/enemy-system-spec.md 第 5〜7 章に対応する。
/// </summary>
[DefaultExecutionOrder(-100)]
[RequireComponent(typeof(PlayerMovement))]
public abstract class EnemyBase : MonoBehaviour
{
    /// <summary>索敵の全走査を行う最短間隔（秒）。毎フレームの全走査を避けるための間引き。</summary>
    private const float TargetSearchIntervalSec = 0.25f;
    /// <summary>徘徊目標の床検証に失敗したとき、別のランダム地点を試す最大回数。</summary>
    private const int MaxWanderTargetSamples = 8;
    /// <summary>徘徊目標の床検証で、地点の何 m 上から下向きに探索するか。</summary>
    private const float GroundProbeUpOffset = 2f;
    /// <summary>徘徊目標の床検証で、地点の何 m 下まで床を探すか。</summary>
    private const float GroundProbeDownDistance = 6f;
    /// <summary>向きを標的へ合わせる速さ（度/秒）。</summary>
    private const float TurnSpeedDegPerSec = 720f;

    /// <summary>エネミーの行動状態。</summary>
    public enum EnemyState
    {
        /// <summary>アンカー周辺をあてもなく歩く。</summary>
        Wander,
        /// <summary>標的へ接近する。</summary>
        Chase,
        /// <summary>停止して攻撃する。</summary>
        Attack,
        /// <summary>アンカーへ戻る。戻り切るまで索敵しない。</summary>
        Return,
        /// <summary>撃破済み。以後何もしない。</summary>
        Dead,
    }

    [Tooltip("このエネミーのパラメータ定義。未設定だとプレハブ既定値のまま動くため必ず設定する。")]
    [SerializeField] private EnemyDefinition definition;
    [Tooltip("徘徊目標の床検証に使うレイヤーマスク。")]
    [SerializeField] private LayerMask groundMask = ~0;
    [Tooltip("この Y 座標を下回ったら落下とみなし、アンカーへ復帰させる。")]
    [SerializeField] private float fallRecoveryY = -10f;

    private PlayerMovement _movement;
    private EntityHealth _health;
    private GatewayConnector _gatewayConnector;
    private NpcDirector _npcDirector;
    private IEnemyDeathListener _deathListener;
    private ServerCombatSystem _combatSystem;

    private bool _isServer;
    /// <summary>戦闘システムへ HP を登録済みのエンティティ ID。未登録は -1。</summary>
    private int _registeredHealthEntityId = -1;
    private EnemyBlackboard _blackboard;
    private BehaviorGraphAgent _behaviorGraphAgent;
    private BehaviorGraph _behaviorGraphSource;
    private bool _behaviorGraphInitialized;
    private bool _pendingDeath, _durableAdmissionDeath;
    private EnemyRuntimeTuning _adminTuning = EnemyRuntimeTuning.None;

    /// <summary>このエネミーのパラメータ定義。</summary>
    public EnemyDefinition Definition => definition;

    /// <summary>現在の行動状態。</summary>
    public EnemyState State => _blackboard != null ? _blackboard.State : EnemyState.Wander;

    /// <summary>このエネミーの HP。</summary>
    public EntityHealth Health => _health;

    /// <summary>徘徊と帰還の基準になる座標。</summary>
    public Vector3 Anchor => _blackboard != null ? _blackboard.Anchor : transform.position;

    /// <summary>現在の標的のエンティティ ID。標的が無い場合は -1。</summary>
    public int TargetEntityId => _blackboard != null ? _blackboard.TargetEntityId : -1;

    /// <summary>ネットワーク上のこのエネミーの ID。未登録の場合は -1。</summary>
    public int EntityId => NetworkEntityManager.GetEntityId(gameObject);
    protected EnemyBlackboard Blackboard => _blackboard;
    protected PlayerMovement Movement => _movement;

    /// <summary>ゾーン管理者がこの実体だけへ適用した値。定義アセットは変更しません。</summary>
    public EnemyRuntimeTuning AdminTuning => _adminTuning;

    /// <summary>
    /// 共有定義を壊さず、実行中の個体に管理用チューニングを反映します。
    /// </summary>
    public void ApplyAdminTuning(EnemyRuntimeTuning tuning)
    {
        _adminTuning = tuning.Clamp();
        if (_health != null)
            _health.Initialize(ResolvedMaxHealth, Mathf.Min(_health.CurrentHealth, ResolvedMaxHealth));
        ApplyDefinitionToMovement();
    }

    /// <summary>
    /// Gateway 側の通常撃破報酬を使わない個体に設定する。
    /// </summary>
    public bool SuppressGatewayKillReward { get; set; }

    internal bool IsDead => _blackboard != null && _blackboard.State == EnemyState.Dead;
    internal bool HasFallen => transform.position.y < fallRecoveryY;
    internal bool IsReturning => State == EnemyState.Return;
    internal bool IsAttacking => State == EnemyState.Attack;
    internal bool IsChasing => State == EnemyState.Chase;
    internal bool IsWandering => State == EnemyState.Wander;

    /// <summary>
    /// サーバー以外のインスタンスでは行動シミュレーションを行わないよう自身を無効化します。
    /// サーバーでは起動位置をアンカーとして記録し、定義の値を適用して徘徊を開始します。
    /// </summary>
    protected virtual void Awake()
    {
        _movement = GetComponent<PlayerMovement>();
        _behaviorGraphAgent = GetComponent<BehaviorGraphAgent>();

        // 共有 Prefab 側の Agent はクライアントを含めて自動実行させない。
        // EnemyBase (-100) は Agent (-50) より先に Awake されるため、初回 tick 前に止められる。
        if (_behaviorGraphAgent != null)
            _behaviorGraphAgent.enabled = false;

        _isServer = Server.Instance != null;

        if (!_isServer)
        {
            enabled = false;
            return;
        }

        // 共有表示 Prefab へは EnemyBase を含めず、EnemySpawner が生成後に種類別AIを
        // 付与する。Configure が同フレームで定義を渡すまで初期化しないことで、null 定義の
        // graph/HP を一瞬だけ採用したり不要なエラーを出すことを防ぐ。
        if (definition == null)
            return;

        InitializeBehaviorGraph();
        SetUpCombatComponents();
        ApplyDefinitionToMovement();
        PickNewWanderTarget();
    }

    private void Start()
    {
        if (!_isServer)
            return;

        ResolveDependencies();
        RegisterHealthWithCombatSystem();
    }

    /// <summary>
    /// スポナーや転送処理から、定義・依存・開始 HP をまとめて確定させます。
    /// Awake 後の呼び出しを想定しており、アンカーは現在位置で採り直します。
    /// </summary>
    /// <param name="newDefinition">適用する定義。null の場合はシリアライズ済みの定義を維持します。</param>
    /// <param name="deathListener">撃破・離脱の通知先。null 可。</param>
    /// <param name="startHealth">開始 HP。負値なら定義の最大値から開始します。</param>
    public void Configure(EnemyDefinition newDefinition, IEnemyDeathListener deathListener, int startHealth = -1)
    {
        if (_health != null && (_health.IsPendingDeath || _health.HasDamageAdmissionInFlight))
            return;
        if (newDefinition != null)
            definition = newDefinition;

        _deathListener = deathListener;

        // Awake 後に Configure される共有 Prefab も、クライアントでは AI を初期化しない。
        // Blackboard はサーバー上の BehaviorGraphAgent 専用なので、ここで早期 return する。
        if (!_isServer)
        {
            if (_behaviorGraphAgent != null)
                _behaviorGraphAgent.enabled = false;
            return;
        }

        InitializeBehaviorGraph();
        _blackboard.Anchor = transform.position;

        SetUpCombatComponents(startHealth);
        ApplyDefinitionToMovement();
        PickNewWanderTarget();
        ResolveDependencies();
        RegisterHealthWithCombatSystem();
    }

    /// <summary>
    /// 撃破ではない理由（ゾーン移動など）でこの個体が管理外になったことをスポナーへ通知し、
    /// HP の配信登録も解除します。実体の破棄は呼び出し側の責務です。
    /// </summary>
    public virtual void NotifyLeftZone()
    {
        _deathListener?.OnEnemyLeft(this);
        _deathListener = null;

        ResolveDependencies();
        if (_registeredHealthEntityId >= 0)
        {
            _combatSystem?.UnregisterHealth(_registeredHealthEntityId);
            _registeredHealthEntityId = -1;
        }
    }

    /// <summary>
    /// HP と陣営のコンポーネントを用意し、撃破イベントを購読します。
    /// </summary>
    /// <param name="startHealth">開始 HP。負値なら最大値から開始します。</param>
    private void SetUpCombatComponents(int startHealth = -1)
    {
        CombatIdentity.Ensure(gameObject, CombatFaction.Enemy);

        EntityHealth health = EntityHealth.Ensure(gameObject);
        if (_health != health)
        {
            if (_health != null)
            {
                _health.Died -= OnHealthDied;
                _health.PendingDeathStarted -= OnPendingDeathStarted;
            }
            _health = health;
            _health.Died += OnHealthDied;
            _health.PendingDeathStarted += OnPendingDeathStarted;
        }

        _health.Initialize(ResolvedMaxHealth, startHealth);
        ResolveDependencies();
        _health.DamageAdmission = _gatewayConnector != null && _gatewayConnector.RequiresEnemyKilledAdmission && definition != null
            ? ReserveEnemyKilledAdmission
            : null;
    }

    /// <summary>
    /// 定義の徘徊速度を <see cref="PlayerMovement"/> へ反映します。
    /// 追跡・帰還時の速度は <see cref="ApplyMoveSpeed"/> が状態遷移に応じて切り替えます。
    /// </summary>
    private void ApplyDefinitionToMovement()
    {
        _blackboard.AppliedMoveSpeed = float.NaN;
        ApplyMoveSpeed(chasing: false);
    }

    /// <summary>
    /// 徘徊速度と追跡速度（徘徊速度 × 倍率）を切り替えます。値が変わらない場合は何もしません。
    /// </summary>
    /// <param name="chasing">追跡・帰還中で倍率を掛けた速度を使う場合は <c>true</c>。</param>
    private void ApplyMoveSpeed(bool chasing)
    {
        if (definition == null || _movement == null)
            return;

        float speed = chasing
            ? ResolvedMoveSpeed * definition.ChaseSpeedMultiplier
            : ResolvedMoveSpeed;

        if (Mathf.Approximately(speed, _blackboard.AppliedMoveSpeed))
            return;

        _blackboard.AppliedMoveSpeed = speed;
        _movement.SetMoveSpeed(speed);
    }

    private void ResolveDependencies()
    {
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _npcDirector ??= FindFirstObjectByType<NpcDirector>();
        _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
    }

    /// <summary>
    /// エンティティ ID が採番済みであれば、HP を戦闘システムの配信対象として一度だけ登録します。
    /// </summary>
    private void RegisterHealthWithCombatSystem()
    {
        if (_combatSystem == null || _health == null)
            return;

        int entityId = EntityId;
        if (entityId < 0 || entityId == _registeredHealthEntityId)
            return;

        _registeredHealthEntityId = entityId;
        _combatSystem.RegisterHealth(entityId, _health);
    }

    /// <summary>
    /// 個体固有の Unity Behavior Graph を初期化します。同じ Graph を再設定しても
    /// インスタンスを作り直さないため、Configure 時も進行中の攻撃・徘徊状態を保持します。
    /// </summary>
    private void InitializeBehaviorGraph()
    {
        BehaviorGraph graph = definition != null ? definition.BehaviorGraph : null;
        if (_behaviorGraphInitialized && _behaviorGraphSource == graph)
            return;

        if (graph == null)
        {
            Debug.LogError(
                $"[EnemyBase] {name}: EnemyDefinition に Unity Behavior Graph が割り当てられていません。サーバー AI を停止します。",
                definition != null ? definition : this);
            if (_behaviorGraphAgent != null)
                _behaviorGraphAgent.enabled = false;
            _blackboard ??= new EnemyBlackboard(null, transform.position);
            _behaviorGraphSource = null;
            _behaviorGraphInitialized = true;
            return;
        }

        _behaviorGraphAgent ??= gameObject.AddComponent<BehaviorGraphAgent>();
        _behaviorGraphAgent.enabled = false;
        _behaviorGraphAgent.Graph = graph;
        _behaviorGraphAgent.Init();

        var graphBlackboard = new EnemyBlackboard(_behaviorGraphAgent, transform.position);
        if (!graphBlackboard.HasRequiredVariables(out string missingVariable))
        {
            Debug.LogError(
                $"[EnemyBase] {name}: Unity Behavior Graph '{graph.name}' に必須 Blackboard '{missingVariable}' がありません。サーバー AI を停止します。",
                graph);
            _behaviorGraphAgent.enabled = false;
            _blackboard ??= new EnemyBlackboard(null, transform.position);
            _behaviorGraphSource = graph;
            _behaviorGraphInitialized = true;
            return;
        }

        _blackboard = graphBlackboard;
        _behaviorGraphSource = graph;
        _behaviorGraphInitialized = true;
        _behaviorGraphAgent.enabled = true;
    }

    /// <summary>Agent の Update（-50）より前に、HP 配信登録などのサーバー保守を行います。</summary>
    private void Update()
    {
        if (!_isServer || IsDeathPending)
            return;

        // エンティティ ID の採番は Awake/Start より後になりうるため、登録できるまで毎フレーム試みる。
        if (_registeredHealthEntityId < 0)
        {
            ResolveDependencies();
            RegisterHealthWithCombatSystem();
        }

    }

    // -------------------------------------------------------------------------
    // Unity Behavior のアクション実装
    // -------------------------------------------------------------------------

    internal Node.Status TickDeadSafety()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return Node.Status.Running; }
        _movement.SetInput(0f, 0f, false);
        return Node.Status.Running;
    }

    internal Node.Status TickFallRecovery()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return Node.Status.Running; }
        _movement.Teleport(_blackboard.Anchor);
        EnterWander();
        return Node.Status.Success;
    }

    internal Node.Status TickWander()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return Node.Status.Running; }
        Vector3 toTarget = HorizontalOffsetTo(_blackboard.WanderTarget);
        float arrivalDistance = definition != null ? definition.ArrivalDistance : 0.5f;

        if (toTarget.magnitude < arrivalDistance || Time.time >= _blackboard.NextRetargetTime)
        {
            PickNewWanderTarget();
            toTarget = HorizontalOffsetTo(_blackboard.WanderTarget);
        }

        MoveHorizontally(toTarget, arrivalDistance, chasing: false);
        return Node.Status.Running;
    }

    internal Node.Status EnterChase()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return Node.Status.Running; }
        _blackboard.State = EnemyState.Chase;
        return Node.Status.Success;
    }

    internal Node.Status TickChase()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return Node.Status.Running; }
        GameObject target = ResolveTarget();
        if (target == null)
        {
            EnterReturn();
            return Node.Status.Success;
        }

        float distance = HorizontalOffsetTo(target.transform.position).magnitude;
        if (distance > DeaggroRadius || IsBeyondLeash())
        {
            EnterReturn();
            return Node.Status.Success;
        }

        if (distance <= AttackRange)
        {
            EnterAttack();
            return Node.Status.Success;
        }

        MoveHorizontally(HorizontalOffsetTo(target.transform.position), AttackRange * 0.9f, chasing: true);
        return Node.Status.Running;
    }

    internal virtual Node.Status TickAttack()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return Node.Status.Running; }
        GameObject target = ResolveTarget();
        if (target == null)
        {
            EnterReturn();
            return Node.Status.Success;
        }

        if (IsBeyondLeash())
        {
            EnterReturn();
            return Node.Status.Success;
        }

        float distance = HorizontalOffsetTo(target.transform.position).magnitude;
        if (distance > AttackRange)
        {
            _blackboard.WindupStarted = false;
            _blackboard.State = EnemyState.Chase;
            return Node.Status.Success;
        }

        _movement.SetInput(0f, 0f, false);
        FaceTowards(target.transform.position);

        float now = Time.unscaledTime;
        if (now < _blackboard.NextAttackReadyTime)
            return Node.Status.Running;

        if (!_blackboard.WindupStarted)
        {
            _blackboard.WindupStarted = true;
            _blackboard.AttackReleaseTime = now + (definition != null ? definition.AttackWindupSec : 0f);
            // 敵の攻撃開始もプレイヤーと同じ server-authoritative action 通知へ載せる。
            // 命中可否は従来どおり windup 完了後の AttackStrategy が決める。
            CombatSystem?.BroadcastAcceptedAction(EntityId, CombatActionKind.Attack, transform.forward);
            return Node.Status.Running;
        }

        if (now < _blackboard.AttackReleaseTime)
            return Node.Status.Running;

        _blackboard.WindupStarted = false;
        _blackboard.NextAttackReadyTime = now + ResolvedAttackCooldownSec;
        ExecuteAttack(target);
        return Node.Status.Running;
    }

    internal virtual void AbortAttack()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return; }
        // Reactive composite が Attack 枝を中断した場合は、次に Attack へ戻ったときに
        // 中断前の windup を再利用しない。
        _blackboard.WindupStarted = false;
    }

    internal Node.Status TickReturn()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return Node.Status.Running; }
        Vector3 toAnchor = HorizontalOffsetTo(_blackboard.Anchor);
        float arrivalDistance = definition != null ? definition.ArrivalDistance : 0.5f;

        if (toAnchor.magnitude < arrivalDistance)
        {
            EnterWander();
            return Node.Status.Success;
        }

        MoveHorizontally(toAnchor, arrivalDistance, chasing: true);
        return Node.Status.Running;
    }

    // -------------------------------------------------------------------------
    // 状態遷移
    // -------------------------------------------------------------------------

    internal void EnterWander()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return; }
        _blackboard.State = EnemyState.Wander;
        _blackboard.TargetEntityId = -1;
        _blackboard.WindupStarted = false;
        PickNewWanderTarget();
    }

    internal virtual void EnterReturn()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return; }
        _blackboard.State = EnemyState.Return;
        _blackboard.TargetEntityId = -1;
        _blackboard.WindupStarted = false;
    }

    internal void EnterAttack()
    {
        if (IsDeathPending) { StopPendingDeathAi(); return; }
        _blackboard.State = EnemyState.Attack;
        _blackboard.WindupStarted = false;
        _movement.SetInput(0f, 0f, false);
    }

    /// <summary>
    /// 撃破時に入力と当たり判定を止め、撃破通知の配信とスポナーへの通知を行ってから実体を破棄します。
    /// </summary>
    /// <param name="health">撃破された HP コンポーネント。</param>
    /// <param name="killerEntityId">とどめを刺したエンティティの ID。</param>
    private void OnHealthDied(EntityHealth health, int killerEntityId)
    {
        if (_blackboard.State == EnemyState.Dead && !_pendingDeath)
            return;

        _pendingDeath = false;
        bool durableAdmissionDeath = _durableAdmissionDeath;
        _durableAdmissionDeath = false;
        _blackboard.State = EnemyState.Dead;
        OnBeforeDeath(killerEntityId);
        _blackboard.TargetEntityId = -1;
        _blackboard.WindupStarted = false;
        _movement.SetInput(0f, 0f, false);

        foreach (Collider bodyCollider in GetComponentsInChildren<Collider>(true))
            bodyCollider.enabled = false;

        int entityId = EntityId;
        ResolveDependencies();
        _combatSystem?.BroadcastDeath(entityId, killerEntityId);

        // クエスト進行とプレイヤー経験値は Gateway 側の状態なので、撃破結果をまとめて報告する。
        if (definition != null && !durableAdmissionDeath && !SuppressGatewayKillReward)
        {
            int spawnGeneration = this is TrailGuardianEnemy guardian
                ? guardian.SpawnGeneration
                : 0;
            _gatewayConnector?.ReportEnemyDefeated(
                killerEntityId,
                definition.EnemyId,
                ResolvedExperienceReward,
                EntityId,
                spawnGeneration);
        }

        IEnemyDeathListener listener = _deathListener;
        _deathListener = null;
        listener?.OnEnemyDied(this, killerEntityId);

        Despawn(entityId);
    }

    private void OnPendingDeathStarted(EntityHealth health, int killerEntityId, long generation)
    {
        if (health != _health || health.Generation != generation)
            return;
        _pendingDeath = true;
        _durableAdmissionDeath = true;
        _blackboard.TargetEntityId = -1;
        _blackboard.WindupStarted = false;
        _movement.SetInput(0f, 0f, false);
        if (_behaviorGraphAgent != null)
            _behaviorGraphAgent.enabled = false;
    }

    private EntityHealthDamageAdmission ReserveEnemyKilledAdmission(EntityHealth health, int damage, int killerEntityId, CombatFaction attackerFaction)
    {
        if (!_isServer || health != _health || definition == null || attackerFaction != CombatFaction.Player || _gatewayConnector == null)
            return null;
        int entityId = EntityId;
        long generation = health.Generation;
        EntityHealthDamageAdmission reserved = _gatewayConnector.TryReserveEnemyKilledAdmission(killerEntityId, definition.EnemyId);
        if (reserved == null)
            return null;
        return new EntityHealthDamageAdmission(completed => reserved.TryCommit(durable =>
        {
            if (durable && health == _health && health.Generation == generation && EntityId == entityId)
                completed(true);
            else
                completed(false);
        }), reserved.Cancel);
    }

    /// <summary>
    /// 撃破を外部へ通知する直前に個別の攻撃状態を破棄するフックです。
    /// </summary>
    protected virtual void OnBeforeDeath(int killerEntityId)
    {
    }

    /// <summary>
    /// 移動配信・興味管理・エンティティ登録からこの個体を取り除きます。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。未登録の場合は GameObject のみ破棄します。</param>
    private void Despawn(int entityId)
    {
        if (entityId < 0)
        {
            NetworkEntitySpawner.Release(gameObject);
            return;
        }

        _combatSystem?.UnregisterHealth(entityId);
        _npcDirector?.UnregisterManagedMovement(entityId);
        _gatewayConnector?.UnregisterNpcEntity(entityId);
        NetworkEntityManager.RemoveEntity(entityId);
    }

    protected virtual void OnDestroy()
    {
        if (_health != null)
        {
            _health.Died -= OnHealthDied;
            _health.PendingDeathStarted -= OnPendingDeathStarted;
        }
    }

    // -------------------------------------------------------------------------
    // 索敵・移動のヘルパー
    // -------------------------------------------------------------------------

    /// <summary>
    /// 索敵半径内で最も近い敵対プレイヤーを探して標的にします。走査は一定間隔へ間引きます。
    /// </summary>
    /// <returns>標的を獲得している場合は <c>true</c>。</returns>
    internal bool TryAcquireTarget()
    {
        if (_blackboard.TargetEntityId >= 0 && NetworkEntityManager.GetEntity(_blackboard.TargetEntityId) != null)
            return true;

        float now = Time.unscaledTime;
        if (now < _blackboard.NextTargetSearchTime)
            return false;

        _blackboard.NextTargetSearchTime = now + TargetSearchIntervalSec;

        ResolveDependencies();
        if (_gatewayConnector == null)
            return false;

        _gatewayConnector.CopyAttackablePlayerEntityIdsTo(_blackboard.AttackableEntityIds);
        _blackboard.TargetEntityId = FindNearestEntityId(transform.position, DetectionRadius, _blackboard.AttackableEntityIds);
        return _blackboard.TargetEntityId >= 0;
    }

    /// <summary>
    /// 現在の標的の GameObject を取得します。消滅・撃破済みの場合は標的を外して null を返します。
    /// </summary>
    /// <returns>標的の GameObject。標的が無い場合は null。</returns>
    protected GameObject ResolveTarget()
    {
        if (_blackboard.TargetEntityId < 0)
            return null;

        GameObject target = NetworkEntityManager.GetEntity(_blackboard.TargetEntityId);
        if (target == null)
        {
            _blackboard.TargetEntityId = -1;
            return null;
        }

        if (target.TryGetComponent(out EntityHealth targetHealth) && targetHealth.IsDead)
        {
            _blackboard.TargetEntityId = -1;
            return null;
        }

        return target;
    }

    /// <summary>
    /// 指定の候補群から、原点に最も近く範囲内にあるエンティティ ID を返します。
    /// </summary>
    /// <param name="origin">距離の基準となる座標。</param>
    /// <param name="range">許容する最大距離。</param>
    /// <param name="entityIds">候補となるエンティティ ID の一覧。</param>
    /// <returns>最も近い候補の ID。該当が無い場合は -1。</returns>
    private static int FindNearestEntityId(Vector3 origin, float range, List<int> entityIds)
    {
        float nearestDistanceSq = Mathf.Max(0f, range);
        nearestDistanceSq *= nearestDistanceSq;
        int nearestId = -1;

        foreach (int entityId in entityIds)
        {
            GameObject candidate = NetworkEntityManager.GetEntity(entityId);
            if (candidate == null)
                continue;

            if (candidate.TryGetComponent(out EntityHealth candidateHealth) && candidateHealth.IsDead)
                continue;

            float distanceSq = (candidate.transform.position - origin).sqrMagnitude;
            if (distanceSq <= nearestDistanceSq)
            {
                nearestDistanceSq = distanceSq;
                nearestId = entityId;
            }
        }

        return nearestId;
    }

    /// <summary>
    /// アンカーからの距離がリーシュ半径を超えているかを判定します。
    /// </summary>
    /// <returns>超えている場合は <c>true</c>。</returns>
    protected bool IsBeyondLeash()
    {
        return HorizontalOffsetTo(_blackboard.Anchor).sqrMagnitude > LeashRadius * LeashRadius;
    }

    /// <summary>
    /// 目標方向へ水平入力を与えます。停止距離以内なら入力を切って停止します。
    /// </summary>
    /// <param name="horizontalOffset">目標への水平オフセット。</param>
    /// <param name="stopDistance">この距離以内なら停止する。</param>
    /// <param name="chasing">追跡速度（定義の倍率側）を使う場合は <c>true</c>。</param>
    private void MoveHorizontally(Vector3 horizontalOffset, float stopDistance, bool chasing)
    {
        ApplyMoveSpeed(chasing);

        float distance = horizontalOffset.magnitude;
        if (distance < stopDistance)
        {
            _movement.SetInput(0f, 0f, false);
            return;
        }

        Vector3 direction = horizontalOffset / distance;
        FaceTowards(transform.position + horizontalOffset);
        _movement.SetInput(direction.x, direction.z, false);
    }

    /// <summary>
    /// 指定座標の水平方向へ向きを回します。近接判定の正面角度と投射物の初期方向に使います。
    /// </summary>
    /// <param name="worldPosition">向く先のワールド座標。</param>
    protected void FaceTowards(Vector3 worldPosition)
    {
        Vector3 direction = worldPosition - transform.position;
        direction.y = 0f;
        if (direction.sqrMagnitude < 0.0001f)
            return;

        transform.rotation = Quaternion.RotateTowards(
            transform.rotation,
            Quaternion.LookRotation(direction, Vector3.up),
            TurnSpeedDegPerSec * Time.deltaTime);
    }

    /// <summary>
    /// 現在位置から指定座標への水平オフセット（Y 成分は 0）を求めます。
    /// </summary>
    /// <param name="worldPosition">対象のワールド座標。</param>
    /// <returns>水平オフセット。</returns>
    private Vector3 HorizontalOffsetTo(Vector3 worldPosition)
    {
        Vector3 offset = worldPosition - transform.position;
        offset.y = 0f;
        return offset;
    }

    /// <summary>
    /// アンカー中心・徘徊半径内で、下に床がある地点を新しい徘徊目標として選びます。
    /// 床が見つからない場合はアンカーへ戻る目標にします。
    /// </summary>
    private void PickNewWanderTarget()
    {
        _blackboard.WanderTarget = _blackboard.Anchor;
        float radius = definition != null ? definition.WanderRadius : 6f;

        for (int i = 0; i < MaxWanderTargetSamples; i++)
        {
            Vector2 offset = UnityEngine.Random.insideUnitCircle * radius;
            Vector3 candidate = _blackboard.Anchor + new Vector3(offset.x, 0f, offset.y);
            if (HasGroundBelow(candidate))
            {
                _blackboard.WanderTarget = candidate;
                break;
            }
        }

        float minInterval = definition != null ? definition.MinRetargetIntervalSec : 2f;
        float maxInterval = definition != null ? definition.MaxRetargetIntervalSec : 5f;
        _blackboard.NextRetargetTime = Time.time + UnityEngine.Random.Range(minInterval, maxInterval);
    }

    /// <summary>
    /// 指定地点の下に歩ける床があるかを、少し上からの下向き Raycast で判定します。
    /// </summary>
    /// <param name="position">検証するワールド座標。</param>
    /// <returns>床が見つかった場合は <c>true</c>。</returns>
    private bool HasGroundBelow(Vector3 position)
    {
        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Ray);
        return Physics.Raycast(
            position + Vector3.up * GroundProbeUpOffset,
            Vector3.down,
            GroundProbeUpOffset + GroundProbeDownDistance,
            groundMask,
            QueryTriggerInteraction.Ignore);
    }

    // -------------------------------------------------------------------------
    // 定義値のアクセサ（未設定でも動くよう既定値へフォールバックする）
    // -------------------------------------------------------------------------

    /// <summary>索敵半径。</summary>
    protected float DetectionRadius => _adminTuning.DetectionRadius >= 0f ? _adminTuning.DetectionRadius : (definition != null ? definition.DetectionRadius : 12f);
    /// <summary>追跡を打ち切る距離。</summary>
    protected float DeaggroRadius => definition != null ? definition.DeaggroRadius : 18f;
    /// <summary>アンカーから強制帰還する距離。</summary>
    protected float LeashRadius => definition != null ? definition.LeashRadius : 25f;
    /// <summary>攻撃可能距離。</summary>
    protected float AttackRange => definition != null ? definition.AttackRange : 2f;
    /// <summary>与ダメージ。</summary>
    protected int AttackDamage => _adminTuning.AttackDamage >= 0 ? _adminTuning.AttackDamage : (definition != null ? definition.AttackDamage : 5);

    private int ResolvedMaxHealth => _adminTuning.MaxHealth >= 1 ? _adminTuning.MaxHealth : (definition != null ? definition.MaxHealth : 1);
    private int ResolvedExperienceReward => _adminTuning.ExperienceReward >= 0 ? _adminTuning.ExperienceReward : (definition != null ? definition.ExperienceReward : 0);
    private float ResolvedMoveSpeed => _adminTuning.MoveSpeed >= 0f ? _adminTuning.MoveSpeed : (definition != null ? definition.MoveSpeed : 2f);
    private float ResolvedAttackCooldownSec => _adminTuning.AttackCooldownSec >= 0f ? _adminTuning.AttackCooldownSec : (definition != null ? definition.AttackCooldownSec : 1.5f);

    /// <summary>依存解決済みの GatewayConnector。サブクラスの攻撃実装が参照する。</summary>
    protected GatewayConnector Connector => _gatewayConnector;

    /// <summary>依存解決済みの ServerCombatSystem。サブクラスの攻撃実装が参照する。</summary>
    protected ServerCombatSystem CombatSystem => _combatSystem;

    /// <summary>種別固有の攻撃を提供する戦略。Melee / Ranged はそれぞれ独立して差し替えられる。</summary>
    protected abstract IEnemyAttackStrategy AttackStrategy { get; }

    /// <summary>Behavior ノードから、クールダウン更新済みの実攻撃を委譲します。</summary>
    protected void ExecuteAttack(GameObject target)
    {
        if (IsDeathPending) { StopPendingDeathAi(); return; }
        AttackStrategy?.Execute(this, target);
    }

    private bool IsDeathPending => _pendingDeath || (_health != null && _health.IsPendingDeath);

    private void StopPendingDeathAi()
    {
        if (_movement != null)
            _movement.SetInput(0f, 0f, false);
        if (_blackboard != null)
        {
            _blackboard.TargetEntityId = -1;
            _blackboard.WindupStarted = false;
        }
    }
}
