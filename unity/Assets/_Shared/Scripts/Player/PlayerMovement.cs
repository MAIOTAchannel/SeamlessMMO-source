using UnityEngine;

[RequireComponent(typeof(CapsuleCollider))]
public class PlayerMovement : MonoBehaviour
{
    private const float SettledVelocitySqrMagnitude = 0.0001f;
    private const int IdleGroundRecheckIntervalFrames = 4;

    [Header("Move")]
    [SerializeField] private float moveSpeed = 6f;
    [SerializeField] private float sprintSpeed = 10f;
    [SerializeField] private float acceleration = 40f;
    [SerializeField] private float deceleration = 55f;

    [Header("Jump / Gravity")]
    [SerializeField] private float gravity = -25f;
    [SerializeField] private float jumpSpeed = 8f;
    [SerializeField] private float groundStickVelocity = -2f;
    [SerializeField, Min(0f)] private float jumpBufferTime = 0.12f;
    [SerializeField, Min(0f)] private float coyoteTime = 0.1f;

    [Header("Collision")]
    [Tooltip("物理判定を行うレイヤーマスク。Ignore Raycast(2), UI(5), TransparentFX(1), Water(4) を除外して無駄な narrowphase を削減する")]
    [SerializeField] private LayerMask collisionMask = ~((1 << 1) | (1 << 2) | (1 << 4) | (1 << 5));
    [SerializeField] private float skinWidth = 0.03f;
    [SerializeField] private float groundProbeDistance = 0.2f;
    [SerializeField] private float maxSlopeAngle = 60f;
    [SerializeField] private int maxSlideIterations = 3;

    private CapsuleCollider capsule;
    private Vector2 currentInput;
    private Vector2 lastNonZeroInput;
    private Vector2 horizontalVelocity;
    private Vector3 velocity;
    private Vector3 groundNormal = Vector3.up;
    private bool jumpRequested;
    private bool sprintRequested;
    private bool isGrounded;
    private float jumpBufferRemaining;
    private float coyoteTimeRemaining;
    private int idleFramesSinceGroundCheck;
#if DEVELOPMENT_BUILD
    private string _physicsTraceEntityFilter;
    private float _nextPhysicsTraceTime;
    private bool _physicsTraceInSimulate;
    private bool _physicsTraceHadHit;
    private RaycastHit _physicsTraceFirstHit;
    private RaycastHit _physicsTraceLastHit;
    private int _physicsTraceHitCount;
    private int _physicsTraceSnapCalls;
    private float _physicsTraceSnapCorrection;
#endif

    public Vector3 Velocity => velocity;
    public bool IsGrounded => isGrounded;
    public bool SimulationPaused { get; private set; }

    /// <summary>通常移動の最高速度。</summary>
    public float MoveSpeed => moveSpeed;

    /// <summary>
    /// 通常移動の最高速度を実行時に差し替えます。
    /// エネミーのように、速度をプレハブではなく定義アセット側で持ち、
    /// 状態（徘徊・追跡）に応じて切り替える利用者のための入口です。
    /// </summary>
    /// <param name="newMoveSpeed">通常移動の最高速度。負値は 0 に丸めます。</param>
    public void SetMoveSpeed(float newMoveSpeed)
    {
        moveSpeed = Mathf.Max(0f, newMoveSpeed);
    }

    /// <summary>
    /// 衝突判定と接地判定で共通利用する CapsuleCollider をキャッシュします。
    /// </summary>
    private void Awake()
    {
        capsule = GetComponent<CapsuleCollider>();
#if DEVELOPMENT_BUILD
        _physicsTraceEntityFilter = LaunchArgs.GetString("-starterTownStage4PhysicsTraceEntity", string.Empty);
#endif
    }

    /// <summary>
    /// 入力とジャンプ予約を破棄して指定位置へ移し、必要に応じて水平速度だけを維持したうえで接地状態を再評価します。
    /// </summary>
    /// <param name="position">使用する位置。</param>
    /// <param name="preserveHorizontalVelocity">preserveHorizontalVelocity。</param>
    public void Teleport(Vector3 position, bool preserveHorizontalVelocity = false)
    {
        Vector2 preservedHorizontalVelocity = horizontalVelocity;
        transform.position = position;
        currentInput = Vector2.zero;
        horizontalVelocity = preserveHorizontalVelocity ? preservedHorizontalVelocity : Vector2.zero;
        velocity = preserveHorizontalVelocity
            ? new Vector3(horizontalVelocity.x, 0f, horizontalVelocity.y)
            : Vector3.zero;
        jumpRequested = false;
        sprintRequested = false;
        jumpBufferRemaining = 0f;
        coyoteTimeRemaining = 0f;
        UpdateGrounded();
        if (isGrounded && velocity.y > groundStickVelocity)
            velocity.y = groundStickVelocity;
    }

    /// <summary>
    /// 外部から引き継いだ速度を適用し、接地中の下向き速度は地面へ張り付く値を超えないよう補正します。
    /// </summary>
    /// <param name="value">設定する値。</param>
    public void SetVelocity(Vector3 value)
    {
        velocity = value;
        horizontalVelocity = new Vector2(value.x, value.z);
        if (isGrounded && velocity.y <= 0f)
            velocity.y = Mathf.Min(velocity.y, groundStickVelocity);
    }

    /// <summary>
    /// ゾーン移動などで床へわずかに食い込んだ状態からでも、安全な接地位置へ戻す。
    /// CapsuleCast は初期重なりを検出しないため、上方からの Raycast を使用する。
    /// </summary>
    public bool SnapToGround(float maxDistance = 2f)
        => SnapToGroundCore(maxDistance, null);

    /// <summary>権威位置の足元だけを探索し、別の階の床へ接地補正を移さないクライアント用回復。</summary>
    public bool SnapToGroundNearReference(float referenceRootY, float maxDistance = 0.25f)
    {
        if (float.IsNaN(referenceRootY) || float.IsInfinity(referenceRootY) ||
            float.IsNaN(maxDistance) || float.IsInfinity(maxDistance) || maxDistance <= 0f)
            return false;
        return SnapToGroundCore(maxDistance, referenceRootY);
    }

    private bool SnapToGroundCore(float maxDistance, float? referenceRootY)
    {
#if DEVELOPMENT_BUILD
        if (_physicsTraceInSimulate) _physicsTraceSnapCalls++;
#endif
        GetCapsulePoints(transform.position, out Vector3 point1, out Vector3 point2, out float radius);

        float capsuleTop = Mathf.Max(point1.y, point2.y) + radius;
        float capsuleBottom = Mathf.Min(point1.y, point2.y) - radius;
        float castPadding = Mathf.Max(maxDistance, 0f);
        Vector3 origin = new Vector3(
            (point1.x + point2.x) * 0.5f,
            capsuleTop + castPadding,
            (point1.z + point2.z) * 0.5f);
        float castDistance = (capsuleTop - capsuleBottom) + castPadding * 2f;
        if (referenceRootY.HasValue)
        {
            float referenceBottom = capsuleBottom + referenceRootY.Value - transform.position.y;
            origin.y = referenceBottom + castPadding;
            castDistance = castPadding * 2f;
            if (float.IsNaN(referenceBottom) || float.IsInfinity(referenceBottom) ||
                float.IsNaN(capsuleBottom) || float.IsInfinity(capsuleBottom) ||
                float.IsNaN(radius) || float.IsInfinity(radius) || radius <= 0f ||
                float.IsNaN(origin.x) || float.IsInfinity(origin.x) ||
                float.IsNaN(origin.z) || float.IsInfinity(origin.z) ||
                float.IsNaN(origin.y) || float.IsInfinity(origin.y) ||
                float.IsNaN(castDistance) || float.IsInfinity(castDistance))
                return false;
        }

        bool wasEnabled = capsule.enabled;
        capsule.enabled = false;
        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Ray);
        bool didHit = Physics.Raycast(
            origin,
            Vector3.down,
            out RaycastHit hit,
            castDistance,
            collisionMask,
            QueryTriggerInteraction.Ignore);
        capsule.enabled = wasEnabled;

        if (!didHit || Vector3.Angle(hit.normal, Vector3.up) > maxSlopeAngle)
        {
            return false;
        }

        float correction = hit.point.y + skinWidth - capsuleBottom;
        if (referenceRootY.HasValue &&
            Mathf.Abs(transform.position.y + correction - referenceRootY.Value) > castPadding)
            return false; // Do not mutate position, velocity or grounded state for a rejected floor.
#if DEVELOPMENT_BUILD
        if (_physicsTraceInSimulate) _physicsTraceSnapCorrection += correction;
#endif
        transform.position += Vector3.up * correction;
        velocity.y = groundStickVelocity;
        isGrounded = true;
        groundNormal = hit.normal;
        return true;
    }

    /// <summary>
    /// クライアント補間など外部駆動へ切り替える際に自走を停止し、停止前の入力が後で再生されないよう消去します。
    /// </summary>
    /// <param name="paused">paused。</param>
    public void SetSimulationPaused(bool paused)
    {
        bool wasPaused = SimulationPaused;
        SimulationPaused = paused;
        currentInput = Vector2.zero;
        jumpRequested = false;
        sprintRequested = false;
        jumpBufferRemaining = 0f;
        coyoteTimeRemaining = 0f;

        if (wasPaused && !paused)
        {
            // 停止中に足場や座標が変わっている可能性があるため、解除後は古い接地状態を信用せず次フレームで再確認する。
            idleFramesSinceGroundCheck = IdleGroundRecheckIntervalFrames - 1;
        }
    }

    /// <summary>
    /// サーバー権威モードでは蓄積入力を 1 フレーム分だけシミュレートし、ジャンプと移動入力を消費します。
    /// </summary>
    private void Update()
    {
        SimulatePendingInput(Time.deltaTime);
    }

    private void SimulatePendingInput(float deltaTime)
    {
        if (SimulationPaused)
        {
            currentInput = Vector2.zero;
            jumpRequested = false;
            sprintRequested = false;
            return;
        }

        if (!ShouldSkipIdleSimulation())
        {
            using (ZoneServerMetrics.MeasurePerEntityFramePhase(ZoneFramePhase.Simulate))
                Simulate(currentInput, jumpRequested, sprintRequested, deltaTime);
        }

        jumpRequested = false;
        sprintRequested = false;
        currentInput = Vector2.zero;
    }

    private bool ShouldSkipIdleSimulation()
    {
        bool inputIsZero = currentInput.x == 0f && currentInput.y == 0f;
        bool hasJumpRequest = jumpRequested || jumpBufferRemaining > 0f;
        bool isSettled = isGrounded &&
            velocity.sqrMagnitude < SettledVelocitySqrMagnitude &&
            inputIsZero &&
            !hasJumpRequest;

        if (!isSettled)
        {
            idleFramesSinceGroundCheck = 0;
            return false;
        }

        idleFramesSinceGroundCheck++;
        if (idleFramesSinceGroundCheck < IdleGroundRecheckIntervalFrames)
        {
            // 接地確認を完全に止めると消えた足場の上で永久に静止するため、検知遅延を短く抑えつつ
            // 静止時の CapsuleCast を約 75% 削減できる 4 フレームごとの再確認に留める。
            return true;
        }

        idleFramesSinceGroundCheck = 0;
        return false;
    }

    /// <summary>
    /// 次の自動シミュレーションで使う移動量を正規化し、短時間のジャンプ押下を失わないよう要求を累積します。
    /// </summary>
    /// <param name="inputX">入力X。</param>
    /// <param name="inputY">入力Y。</param>
    /// <param name="jump">jump。</param>
    public void SetInput(float inputX, float inputY, bool jump)
    {
        SetInput(inputX, inputY, jump, false);
    }

    /// <summary>
    /// 次の自動シミュレーションで使う移動、ジャンプ、ダッシュ入力を設定します。
    /// </summary>
    /// <param name="inputX">ワールドX方向の入力。</param>
    /// <param name="inputY">ワールドZ方向の入力。</param>
    /// <param name="jump">ジャンプ入力が発生した場合は <c>true</c>。</param>
    /// <param name="sprint">ダッシュを継続する場合は <c>true</c>。</param>
    public void SetInput(float inputX, float inputY, bool jump, bool sprint)
    {
        currentInput = Vector2.ClampMagnitude(new Vector2(inputX, inputY), 1f);
        if (currentInput.sqrMagnitude > 0.0001f)
            lastNonZeroInput = currentInput.normalized;
        jumpRequested |= jump;
        sprintRequested = sprint;
    }

    /// <summary>
    /// クライアント予測など外部更新から、指定 deltaTime だけ共有の移動シミュレーションを直接進めます。
    /// </summary>
    /// <param name="inputX">入力X。</param>
    /// <param name="inputY">入力Y。</param>
    /// <param name="jump">jump。</param>
    /// <param name="deltaTime">deltaTime。</param>
    public void Move(float inputX, float inputY, bool jump, float deltaTime)
    {
        Move(inputX, inputY, jump, false, deltaTime);
    }

    /// <summary>
    /// 指定時間だけ移動、ジャンプ、ダッシュ入力を直接シミュレーションします。
    /// </summary>
    /// <param name="inputX">ワールドX方向の入力。</param>
    /// <param name="inputY">ワールドZ方向の入力。</param>
    /// <param name="jump">ジャンプ入力が発生した場合は <c>true</c>。</param>
    /// <param name="sprint">ダッシュを継続する場合は <c>true</c>。</param>
    /// <param name="deltaTime">シミュレーション時間。</param>
    public void Move(float inputX, float inputY, bool jump, bool sprint, float deltaTime)
    {
        Vector2 input = Vector2.ClampMagnitude(new Vector2(inputX, inputY), 1f);
        if (input.sqrMagnitude > 0.0001f)
            lastNonZeroInput = input.normalized;
        Simulate(input, jump, sprint, deltaTime);
    }

    /// <summary>
    /// 最新の移動入力方向を取得します。入力が無ければ正面（transform.forward）の水平方向を返します。
    /// スキルの突進（Dash）などで参照します。
    /// </summary>
    public Vector3 GetLatestInputOrForward()
    {
        if (lastNonZeroInput.sqrMagnitude > 0.0001f)
            return new Vector3(lastNonZeroInput.x, 0f, lastNonZeroInput.y).normalized;

        Vector3 forward = transform.forward;
        forward.y = 0f;
        return forward.sqrMagnitude > 0.0001f ? forward.normalized : Vector3.forward;
    }

    /// <summary>
    /// サーバーが受理した回避を、通常移動と同じ CapsuleCast の衝突処理で即時に適用します。
    /// 壁や斜面へめり込まず、実移動量は指定距離を超えません。
    /// </summary>
    /// <param name="direction">回避する水平ワールド方向。</param>
    /// <param name="distance">試行する最大距離。</param>
    /// <returns>実際に移動できた距離。</returns>
    public float Dodge(Vector3 direction, float distance)
    {
        Vector3 planar = new Vector3(direction.x, 0f, direction.z);
        float clampedDistance = ClampDodgeDistance(distance);
        if (planar.sqrMagnitude <= 0.0001f || clampedDistance <= 0f)
            return 0f;

        Vector3 before = transform.position;
        transform.position = MoveWithCollision(before, planar.normalized * clampedDistance);
        horizontalVelocity = Vector2.zero;
        velocity.x = 0f;
        velocity.z = 0f;
        UpdateGrounded();
        return Vector3.Distance(before, transform.position);
    }

    /// <summary>EditMode でも検証可能な回避距離の安全な正規化。</summary>
    public static float ClampDodgeDistance(float distance) =>
        float.IsNaN(distance) || float.IsInfinity(distance) ? 0f : Mathf.Clamp(distance, 0f, 12f);

    /// <summary>
    /// 接地判定、速度更新、衝突スライド、移動後の再接地を一定の順序で実行し、サーバーと予測側の挙動を揃えます。
    /// </summary>
    /// <param name="input">入力。</param>
    /// <param name="jump">jump。</param>
    /// <param name="deltaTime">deltaTime。</param>
    private void Simulate(Vector2 input, bool jump, bool sprint, float deltaTime)
    {
        if (deltaTime <= 0f)
        {
            return;
        }

#if DEVELOPMENT_BUILD
        _physicsTraceInSimulate = !string.IsNullOrEmpty(_physicsTraceEntityFilter);
        Vector3 simulationStart = transform.position;
        if (_physicsTraceInSimulate)
        {
            _physicsTraceSnapCalls = 0;
            _physicsTraceSnapCorrection = 0f;
            _physicsTraceHadHit = false;
            _physicsTraceHitCount = 0;
        }
#endif
        bool wasGrounded = isGrounded;
        UpdateGrounded();
        bool shouldJump = ShouldStartJump(jump, deltaTime);
        UpdateVelocity(input, shouldJump, sprint, deltaTime);

        Vector3 movement = velocity * deltaTime;
        if (movement.sqrMagnitude > 0.000001f)
        {
            Vector3 movementStart = transform.position;
            Vector3 nextPosition = MoveWithCollision(movementStart, movement);
            transform.position = nextPosition;

            // 実際に移動した場合、またはジャンプ/空中挙動があった場合のみ再度の接地判定を行う
            UpdateGrounded();
#if DEVELOPMENT_BUILD
            TracePhysicsStall(input, simulationStart, movementStart, nextPosition, movement, deltaTime);
#endif
        }
        else if (wasGrounded && isGrounded && !shouldJump)
        {
            // 静止かつ接地継続なら再度の UpdateGrounded は不要（物理クエリを削減）
        }
#if DEVELOPMENT_BUILD
        _physicsTraceInSimulate = false;
#endif
    }

    /// <summary>
    /// 加減速・ジャンプ・重力を速度へ反映し、斜面上では接地面に沿うよう水平成分を投影します。
    /// </summary>
    /// <param name="input">入力。</param>
    /// <param name="jump">jump。</param>
    /// <param name="deltaTime">deltaTime。</param>
    private void UpdateVelocity(Vector2 input, bool jump, bool sprint, float deltaTime)
    {
        Vector3 wishDirection = new Vector3(input.x, 0f, input.y);
        float targetMoveSpeed = sprint ? sprintSpeed : moveSpeed;
        Vector2 targetHorizontalVelocity = new Vector2(wishDirection.x, wishDirection.z) * targetMoveSpeed;
        float rate = targetHorizontalVelocity.sqrMagnitude > 0.0001f ? acceleration : deceleration;

        horizontalVelocity = Vector2.MoveTowards(
            horizontalVelocity,
            targetHorizontalVelocity,
            rate * deltaTime);

        velocity.x = horizontalVelocity.x;
        velocity.z = horizontalVelocity.y;

        if (isGrounded)
        {
            if (jump)
            {
                velocity.y = jumpSpeed;
                isGrounded = false;
                groundNormal = Vector3.up;
            }
            else if (horizontalVelocity.sqrMagnitude > 0.0001f &&
                Vector3.Angle(groundNormal, Vector3.up) > 0.1f)
            {
                Vector3 horizontal = new Vector3(horizontalVelocity.x, 0f, horizontalVelocity.y);
                velocity = ProjectOnWalkableSlopePreservingHeading(horizontal, groundNormal);
            }
            else
            {
                velocity.y = groundStickVelocity;
            }
        }
        else
        {
            velocity.y += gravity * deltaTime;
        }
    }

    private bool ShouldStartJump(bool jump, float deltaTime)
    {
        jumpBufferRemaining = jump
            ? jumpBufferTime
            : Mathf.Max(jumpBufferRemaining - deltaTime, 0f);
        coyoteTimeRemaining = isGrounded
            ? coyoteTime
            : Mathf.Max(coyoteTimeRemaining - deltaTime, 0f);

        bool hasJumpRequest = jump || jumpBufferRemaining > 0f;
        bool canJump = isGrounded || coyoteTimeRemaining > 0f;
        if (!hasJumpRequest || !canJump)
        {
            return false;
        }

        jumpBufferRemaining = 0f;
        coyoteTimeRemaining = 0f;
        return true;
    }

    /// <summary>
    /// CapsuleCast で衝突手前まで進み、残り移動を接触面へ投影して限られた回数だけ滑らせます。
    /// </summary>
    /// <param name="position">使用する位置。</param>
    /// <param name="movement">移動。</param>
    /// <returns>処理結果。</returns>
    private Vector3 MoveWithCollision(Vector3 position, Vector3 movement)
    {
#if DEVELOPMENT_BUILD
        if (_physicsTraceInSimulate) _physicsTraceHadHit = false;
#endif
        if (movement.sqrMagnitude <= 0.000001f)
        {
            return position;
        }

        Vector3 remaining = movement;

        for (int i = 0; i < maxSlideIterations; i++)
        {
            float distance = remaining.magnitude;
            if (distance <= 0.0001f)
            {
                break;
            }

            Vector3 direction = remaining / distance;
            if (!CastCapsule(position, direction, distance + skinWidth, out RaycastHit hit))
            {
                position += remaining;
                break;
            }
#if DEVELOPMENT_BUILD
            if (_physicsTraceInSimulate && !_physicsTraceHadHit)
            {
                _physicsTraceHadHit = true;
                _physicsTraceFirstHit = hit;
            }
            if (_physicsTraceInSimulate)
            {
                _physicsTraceLastHit = hit;
                _physicsTraceHitCount++;
            }
#endif

            float moveDistance = Mathf.Max(hit.distance - skinWidth, 0f);
            position += direction * moveDistance;

            if (hit.normal.y < -0.1f && velocity.y > 0f)
            {
                velocity.y = 0f;
            }
            else if (hit.normal.y > 0.1f && velocity.y < 0f)
            {
                velocity.y = 0f;
            }

            Vector3 leftover = direction * Mathf.Max(distance - moveDistance, 0f);
            float surfaceAngle = Vector3.Angle(hit.normal, Vector3.up);
            remaining = surfaceAngle <= maxSlopeAngle
                ? ProjectOnWalkableSlopePreservingHeading(leftover, hit.normal)
                : Vector3.ProjectOnPlane(leftover, hit.normal);
        }

        return position;
    }

#if DEVELOPMENT_BUILD
    private void TracePhysicsStall(Vector2 input, Vector3 simulationStart, Vector3 start, Vector3 end,
        Vector3 attemptedMovement, float deltaTime)
    {
        if (!_physicsTraceInSimulate || input.sqrMagnitude <= 0.0001f ||
            new Vector2(velocity.x, velocity.z).sqrMagnitude <= 0.04f ||
            ((end - start).sqrMagnitude >= 0.0001f &&
             (transform.position - simulationStart).sqrMagnitude >= 0.0001f) ||
            Time.unscaledTime < _nextPhysicsTraceTime)
            return;
        _nextPhysicsTraceTime = Time.unscaledTime + 1f;

        try
        {
            int entityId = NetworkEntityManager.GetEntityId(gameObject);
            if (entityId < 0 ||
                (!string.Equals(_physicsTraceEntityFilter, "all", System.StringComparison.OrdinalIgnoreCase) &&
                 (!int.TryParse(_physicsTraceEntityFilter, out int requestedId) || requestedId != entityId)))
                return;

            GetCapsulePoints(start, out Vector3 point1, out Vector3 point2, out float worldRadius);
            Collider hitCollider = _physicsTraceHadHit ? _physicsTraceFirstHit.collider : null;
            string hitName = hitCollider != null ? hitCollider.name : "none";
            int hitLayer = hitCollider != null ? hitCollider.gameObject.layer : -1;
            string hitType = hitCollider != null ? hitCollider.GetType().Name : "none";
            Vector3 hitNormal = _physicsTraceHadHit ? _physicsTraceFirstHit.normal : default;
            float hitDistance = _physicsTraceHadHit ? _physicsTraceFirstHit.distance : -1f;
            Collider lastHitCollider = _physicsTraceHadHit ? _physicsTraceLastHit.collider : null;
            Vector3 hitPosition = hitCollider != null ? hitCollider.transform.position : default;
            Vector3 hitScale = hitCollider != null ? hitCollider.transform.lossyScale : default;
            TerrainData hitTerrainData = (lastHitCollider as TerrainCollider)?.terrainData ??
                (hitCollider as TerrainCollider)?.terrainData;
            Debug.Log($"STAGE4_PHYSICS_TRACE utc={System.DateTime.UtcNow:O} entity={entityId} " +
                $"dt={deltaTime:F4} input=({input.x:F3},{input.y:F3}) attempted={attemptedMovement.ToString("F4")} " +
                $"simulationStart={simulationStart.ToString("F4")} start={start.ToString("F4")} " +
                $"end={end.ToString("F4")} final={transform.position.ToString("F4")} " +
                $"velocity={velocity.ToString("F4")} grounded={isGrounded} groundNormal={groundNormal.ToString("F4")} " +
                $"snapCalls={_physicsTraceSnapCalls} snapCorrection={_physicsTraceSnapCorrection:F4} " +
                $"hitCount={_physicsTraceHitCount} hitName={hitName} hitLayer={hitLayer} hitType={hitType} " +
                $"hitDistance={hitDistance:F4} hitNormal={hitNormal.ToString("F4")} " +
                $"lastHitName={(lastHitCollider != null ? lastHitCollider.name : "none")} " +
                $"lastHitLayer={(lastHitCollider != null ? lastHitCollider.gameObject.layer : -1)} " +
                $"lastHitType={(lastHitCollider != null ? lastHitCollider.GetType().Name : "none")} " +
                $"lastHitDistance={(_physicsTraceHadHit ? _physicsTraceLastHit.distance : -1f):F4} " +
                $"lastHitNormal={(_physicsTraceHadHit ? _physicsTraceLastHit.normal : default).ToString("F4")} " +
                $"hitPosition={hitPosition.ToString("F4")} hitScale={hitScale.ToString("F4")} " +
                $"terrainData={hitTerrainData?.name ?? "none"} terrainDataId={(hitTerrainData != null ? hitTerrainData.GetInstanceID() : 0)} " +
                $"terrainSize={(hitTerrainData != null ? hitTerrainData.size.ToString("F4") : "none")} " +
                $"capsulePoint1={point1.ToString("F4")} capsulePoint2={point2.ToString("F4")} worldRadius={worldRadius:F4} " +
                $"capsuleCenter={capsule.center.ToString("F4")} capsuleHeight={capsule.height:F4} " +
                $"capsuleRadius={capsule.radius:F4} capsuleDirection={capsule.direction} " +
                $"rotation={transform.rotation.eulerAngles.ToString("F4")} scale={transform.lossyScale.ToString("F4")}");
        }
        catch (System.Exception) { /* Development diagnostics must not change simulation. */ }
    }
#endif

    private static Vector3 ProjectOnWalkableSlopePreservingHeading(Vector3 movement, Vector3 surfaceNormal)
    {
        Vector3 horizontal = new Vector3(movement.x, 0f, movement.z);
        float horizontalSpeed = horizontal.magnitude;
        if (horizontalSpeed <= 0.0001f)
        {
            return Vector3.zero;
        }

        if (surfaceNormal.y <= 0.0001f)
        {
            return Vector3.ProjectOnPlane(movement, surfaceNormal);
        }

        Vector3 tangent = horizontal;
        tangent.y = -Vector3.Dot(horizontal, surfaceNormal) / surfaceNormal.y;
        float normalVelocity = Mathf.Abs(Vector3.Dot(movement.normalized, surfaceNormal));
        float targetSpeed = normalVelocity <= 0.001f ? movement.magnitude : horizontalSpeed;
        return tangent.normalized * targetSpeed;
    }

    /// <summary>
    /// 足元への短い CapsuleCast と最大斜度から、現在立てる地面かどうかとその法線を更新します。
    /// </summary>
    private void UpdateGrounded()
    {
        isGrounded = false;
        groundNormal = Vector3.up;

        if (velocity.y > 0f)
        {
            return;
        }

        if (!CastCapsule(transform.position, Vector3.down, groundProbeDistance + skinWidth, out RaycastHit hit))
        {
            // CapsuleCast は**開始時点で重なっている Collider を返さない**。床へ食い込んだまま
            // だと接地判定が永久に false になり、重力が積み上がって地面をすり抜けて落ち続ける。
            // 生成位置がカプセルの下半分より低い（＝大きく育てたエネミー）ときに起きる。
            // 重なりを見つけたら、上からの Raycast で床の上へ戻す。
            if (IsOverlappingGeometry())
            {
                SnapToGround();
            }

            return;
        }

        float groundAngle = Vector3.Angle(hit.normal, Vector3.up);
        if (groundAngle <= maxSlopeAngle)
        {
            isGrounded = true;
            groundNormal = hit.normal;
        }
    }

    /// <summary>
    /// 現在位置のカプセルが、衝突対象のジオメトリと重なっているかを返します。
    ///
    /// <see cref="Physics.CapsuleCast"/> は開始時点の重なりを報告しないため、
    /// 接地判定が空振りしたときに「浮いている」のか「めり込んでいる」のかを
    /// 区別する手段としてこれが要る。
    /// </summary>
    /// <returns>重なっている場合は <c>true</c>。</returns>
    private bool IsOverlappingGeometry()
    {
        GetCapsulePoints(transform.position, out Vector3 point1, out Vector3 point2, out float radius);

        bool wasEnabled = capsule.enabled;
        capsule.enabled = false;
        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Check);
        bool overlapping = Physics.CheckCapsule(
            point1, point2, radius, collisionMask, QueryTriggerInteraction.Ignore);
        capsule.enabled = wasEnabled;

        return overlapping;
    }

    /// <summary>
    /// 自身の Collider を一時的に無効化して自己衝突を避け、現在形状とレイヤー条件で CapsuleCast を行います。
    /// </summary>
    /// <param name="position">使用する位置。</param>
    /// <param name="direction">direction。</param>
    /// <param name="distance">distance。</param>
    /// <param name="hit">hit。</param>
    /// <returns>条件を満たす場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    private bool CastCapsule(Vector3 position, Vector3 direction, float distance, out RaycastHit hit)
    {
        GetCapsulePoints(position, out Vector3 point1, out Vector3 point2, out float radius);

        bool wasEnabled = capsule.enabled;
        capsule.enabled = false;
        ZoneServerMetrics.IncrementPhysicsCast(PhysicsCastType.Capsule);
        bool didHit = Physics.CapsuleCast(
            point1,
            point2,
            radius,
            direction,
            out hit,
            distance,
            collisionMask,
            QueryTriggerInteraction.Ignore);
        capsule.enabled = wasEnabled;

        return didHit;
    }

    /// <summary>
    /// Transform の回転・非一様スケールと Collider 設定を反映し、ワールド空間の両端点と半径を算出します。
    /// </summary>
    /// <param name="position">使用する位置。</param>
    /// <param name="point1">point1。</param>
    /// <param name="point2">point2。</param>
    /// <param name="radius">radius。</param>
    private void GetCapsulePoints(Vector3 position, out Vector3 point1, out Vector3 point2, out float radius)
    {
        capsule ??= GetComponent<CapsuleCollider>();
        if (capsule == null)
        {
            radius = 0.5f;
            point1 = position + Vector3.up * 1.5f;
            point2 = position + Vector3.up * 0.5f;
            return;
        }

        Vector3 scale = transform.lossyScale;
        Vector3 center = position + transform.rotation * Vector3.Scale(capsule.center, scale);
        Vector3 axis = GetCapsuleAxis();
        float height = GetScaledCapsuleHeight(scale);

        radius = GetScaledCapsuleRadius(scale);
        float halfSegment = Mathf.Max((height * 0.5f) - radius, 0f);

        point1 = center + axis * halfSegment;
        point2 = center - axis * halfSegment;
    }

    /// <summary>
    /// CapsuleCollider の direction 設定を Transform の右・上・前方向へ対応付けます。
    /// </summary>
    /// <returns>取得したCapsuleAxis。</returns>
    private Vector3 GetCapsuleAxis()
    {
        switch (capsule.direction)
        {
            case 0:
                return transform.right;
            case 2:
                return transform.forward;
            default:
                return transform.up;
        }
    }

    /// <summary>
    /// カプセルの長軸に対応する lossyScale だけを高さへ適用します。
    /// </summary>
    /// <param name="scale">scale。</param>
    /// <returns>取得したScaledCapsuleHeight。</returns>
    private float GetScaledCapsuleHeight(Vector3 scale)
    {
        switch (capsule.direction)
        {
            case 0:
                return capsule.height * Mathf.Abs(scale.x);
            case 2:
                return capsule.height * Mathf.Abs(scale.z);
            default:
                return capsule.height * Mathf.Abs(scale.y);
        }
    }

    /// <summary>
    /// 長軸以外の 2 軸から大きいスケールを採用し、変形後も衝突形状を覆う半径を求めます。
    /// </summary>
    /// <param name="scale">scale。</param>
    /// <returns>取得したScaledCapsuleRadius。</returns>
    private float GetScaledCapsuleRadius(Vector3 scale)
    {
        switch (capsule.direction)
        {
            case 0:
                return capsule.radius * Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z));
            case 2:
                return capsule.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
            default:
                return capsule.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.z));
        }
    }
}
