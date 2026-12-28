using UnityEngine;

/// <summary>
/// エンティティ単位の基本効果音再生と、接地移動距離に応じた足音を担当する。
/// 音の発火はクライアント表示のみであり、戦闘や移動の権威状態を変更しない。
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(100)]
public sealed class GameplayAudioEmitter : MonoBehaviour
{
    private const float FootstepDistance = 1.65f;
    private const float FootContactWatchdogDistance = 3.20f;
    private const float FootContactWatchdogMinElapsed = 0.65f;
    private const float TeleportDistance = 3f;
    private const float FootContactBandHeight = 0.045f;
    private const float FootContactRearmHeight = 0.065f;
    internal const float FootstepMinInterval = 0.20f;
    private const float FootContactMotionGrace = 0.15f;
    private const float MinFootMotionSpeed = 0.45f;
    private const float MaxGroundedSlopeUpwardSpeed = 2.20f;
    private const float MaxGroundedAbsoluteUpwardSpeed = 6.50f;
    private const float GroundProbeExtraDistance = 0.24f;
    private const float GroundProbeRadiusScale = 0.45f;
    private const float FootSurfaceRayHeight = 0.25f;
    private const float FootSurfaceRayDistance = 1.2f;
    /// <summary>
    /// 抜けの良い 1ch PCM 足音（RMS 約 -17.2 dBFS）を BGM（約 -27 dBFS）に自然に馴染ませつつ、
    /// 着地音（約 -25.7 dBFS）や戦闘音（約 -22〜-19.6 dBFS）より控えめな歩行時 約 -27.9 dBFS / 走行時 約 -26.7 dBFS に整える基準音量。
    /// </summary>
    private const float FootstepVolume = 0.30f;
    private const float RemoteFootstepScale = 0.65f;
    private const float JumpVolume = 0.46f;
    private const float LandBaseVolume = 0.56f;
    private const float SwingVolume = 0.68f;
    private const float ImpactVolume = 0.78f;
    private const float HurtVolume = 0.54f;
    private const float DodgeVolume = 0.62f;
    private const float GuardVolume = 0.72f;
    private const float HealVolume = 0.68f;
    private const float DeathVolume = 0.78f;
    private const float MinAirTimeForLanding = 0.16f;
    private const float JumpTakeoffVelocityThreshold = 2.5f;
    /// <summary>
    /// AudioListener は三人称カメラ（プレイヤー後方 最大約6m）にある。減衰開始をカメラ距離より手前にすると
    /// 自キャラの音まで約 -13dB 下がり、ほぼ聞こえなくなるため、カメラ距離までは減衰させない。
    /// </summary>
    internal const float MinDistance = 6.5f;
    private const float MaxDistance = 22f;

    private AudioSource _source;
    private AudioSource _foleySource;
    private AudioSource _hurtSource;
    private AudioSource _actionSource;
    private PlayerMovement _movement;
    private CapsuleCollider _capsule;
    private EntityHealth _health;
    private PlayerActionAnimationPresenter _swingPresenter;
    private Animator _footAnimator;
    private Transform _leftFoot;
    private Transform _rightFoot;
    private Vector3 _previousPosition;
    private Vector3 _previousFootContactRootPosition;
    private float _distanceSinceFootstep;
    private float _distanceSinceFootContactStep;
    private float _fallbackSwingAt = -1f;
    private float _lastFootstepAt = float.NegativeInfinity;
    private float _lastFootMotionAt = float.NegativeInfinity;
    private float _footMotionSessionStartedAt = float.NegativeInfinity;
    private float _nextFootContactResolveAt;
    private float _lastPlanarSpeed;
    private bool _hasAirborneState;
    private bool _wasAirborneGrounded;
    private float _airborneSince;
    private float _peakFallSpeed;
    private float _lastJumpAt = float.NegativeInfinity;
    private float _lastLandAt = float.NegativeInfinity;
    private float _previousY;
    private bool _isLocalPlayer;
    private float _nextLocalPlayerCheckAt;
    private bool _hasPreviousPosition;
    private bool _hasPreviousFootContactRootPosition;
    private bool _hasFootContactGroundState;
    private bool _wasFootContactGrounded;
    private bool _hasPendingAttackSwing;
    private readonly RaycastHit[] _groundHits = new RaycastHit[8];
    private readonly RaycastHit[] _footSurfaceHits = new RaycastHit[8];
    private AudioClip _lastFootstepClip;
    private FootContactState _leftFootContact;
    private FootContactState _rightFootContact;

    public static GameplayAudioEmitter Ensure(GameObject entity)
    {
        if (entity == null)
            return null;

        return entity.TryGetComponent(out GameplayAudioEmitter emitter)
            ? emitter
            : entity.AddComponent<GameplayAudioEmitter>();
    }

    private void Awake()
    {
        _movement = GetComponent<PlayerMovement>();
        _health = GetComponent<EntityHealth>();
        _previousPosition = transform.position;
        _previousY = transform.position.y;
        _hasPreviousPosition = true;
    }

    private void OnEnable()
    {
        _previousPosition = transform.position;
        _previousY = transform.position.y;
        _distanceSinceFootstep = 0f;
        _hasPreviousPosition = true;
        _hasAirborneState = false;
        _peakFallSpeed = 0f;
        _lastFootMotionAt = float.NegativeInfinity;
        _footMotionSessionStartedAt = float.NegativeInfinity;
        ResetFootContacts();
    }

    private void OnDisable() => CancelPendingAttackSwing();

    private void OnDestroy() => CancelPendingAttackSwing();

    private void Update()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        RefreshLocalPlayerStatus();
        TrackJumpAndLanding();
        TrackFootsteps();
        UpdatePendingAttackSwing();
#endif
    }

    /// <summary>Animator の LateUpdate 後に骨の接地を読む。骨が使えない対象は Update の距離方式だけを使う。</summary>
    private void LateUpdate()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        TrackFootContacts();
#endif
    }

    /// <summary>
    /// サーバー受理済み攻撃の振り抜きを予約する。人型の有効なアニメーションではそのマーカーを使い、
    /// アニメーションを持たない対象だけ同じ共有時刻を基準にした unscaled timer を使う。
    /// </summary>
    public void BeginAcceptedAttack(PlayerActionAnimationPresenter presenter)
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        CancelPendingAttackSwing();
        if (GameplayAudioCatalog.Load()?.Attack == null)
            return;

        // 予約時に source を作ることで、設定済みの初回音量を再生前から確定させる。
        EnsureSource();
        _hasPendingAttackSwing = true;
        if (presenter != null && presenter.IsPlayingAttack)
        {
            _swingPresenter = presenter;
            _swingPresenter.AttackSwingReached += OnAttackSwingReached;
            return;
        }

        _fallbackSwingAt = Time.unscaledTime + PlayerActionAnimationPresenter.AttackSwingMarkerSeconds;
#endif
    }

    /// <summary>旧呼び出しとの互換用。Attack は即時音ではなく受理済み振り抜きとして扱う。</summary>
    public void PlayAttack()
    {
        BeginAcceptedAttack(null);
    }

    /// <summary>サーバー確定の正ダメージ通知に合わせ、対象材質の命中音と被弾音を別 source で再生する。</summary>
    public void PlayConfirmedDamage()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        if (catalog == null)
            return;

        PlayCombat(EnsureSource(), catalog.ResolveImpactClip(ResolveImpactSurface(gameObject)), ImpactVolume);
        PlayCombat(EnsureHurtSource(), catalog.Hurt, HurtVolume);
#endif
    }

    /// <summary>旧呼び出しとの互換用。材質命中音を伴わない対象自身の被弾音だけを鳴らす。</summary>
    public void PlayHurt()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        PlayCombat(EnsureHurtSource(), GameplayAudioCatalog.Load()?.Hurt, HurtVolume);
#endif
    }

    /// <summary>
    /// サーバー受理済み回避アクションの風切り音を子 Foley source で鳴らす。
    /// 既存テスト契約のためルート GameObject には AudioSource を追加しない。
    /// </summary>
    public void PlayDodge()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        AudioClip clip = GameplayAudioCatalog.Load()?.Dodge;
        if (clip == null)
            return;
        PlayWithPitch(EnsureFoleySource(), clip, DodgeVolume, Random.Range(0.95f, 1.05f));
#endif
    }

    /// <summary>サーバー受理済み防御アクションの盾・防護音を子 Action source で鳴らす。</summary>
    public void PlayGuard()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        AudioClip clip = GameplayAudioCatalog.Load()?.Guard;
        if (clip == null)
            return;
        PlayCombat(EnsureActionSource(), clip, GuardVolume, pitchMin: 0.96f, pitchMax: 1.04f);
#endif
    }

    /// <summary>サーバー受理済み回復アクションの癒し音を子 Action source で鳴らす。</summary>
    public void PlayHeal()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        AudioClip clip = GameplayAudioCatalog.Load()?.Heal;
        if (clip == null)
            return;
        PlayWithPitch(EnsureActionSource(), clip, HealVolume, Random.Range(0.98f, 1.02f));
#endif
    }

    /// <summary>プレイヤー死亡時の専用効果音を子 Action source で鳴らす。</summary>
    public void PlayDeath()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        AudioClip clip = GameplayAudioCatalog.Load()?.PlayerDeath;
        if (clip == null)
            return;
        PlayCombat(EnsureActionSource(), clip, DeathVolume, pitchMin: 0.98f, pitchMax: 1.02f);
#endif
    }

    /// <summary>ジャンプ離陸時の軽い効果音を子 Foley source で鳴らす。</summary>
    public void PlayJump()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        AudioClip clip = GameplayAudioCatalog.Load()?.Jump;
        if (clip == null)
            return;
        float scale = _isLocalPlayer ? 1f : RemoteFootstepScale;
        PlayWithPitch(EnsureFoleySource(), clip, JumpVolume * scale, Random.Range(0.95f, 1.05f));
#endif
    }

    /// <summary>落下速度に応じた着地衝撃音を子 Foley source で鳴らす。</summary>
    public void PlayLand(float fallSpeed)
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        AudioClip clip = GameplayAudioCatalog.Load()?.Land;
        if (clip == null)
            return;
        float gain = ComputeLandingGain(fallSpeed, LandBaseVolume) * (_isLocalPlayer ? 1f : RemoteFootstepScale);
        PlayWithPitch(EnsureFoleySource(), clip, gain, Random.Range(0.93f, 1.04f));
#endif
    }

    /// <summary>受理済み Attack の予約を中止し、後続の別アクションや死亡に音を持ち越さない。</summary>
    public void CancelPendingAttackSwing()
    {
        if (_swingPresenter != null)
            _swingPresenter.AttackSwingReached -= OnAttackSwingReached;
        _swingPresenter = null;
        _fallbackSwingAt = -1f;
        _hasPendingAttackSwing = false;
    }

    /// <summary>EditMode 検証用の予約状態。再生可否やネットワーク状態は表さない。</summary>
    public bool HasPendingAttackSwing => _hasPendingAttackSwing;

    /// <summary>材質プロファイルが無い対象は肉体として扱い、装備や防御状態から推測しない。</summary>
    public static GameplayAudioImpactSurface ResolveImpactSurface(GameObject entity) =>
        entity != null && entity.TryGetComponent(out GameplayAudioImpactProfile profile)
            ? profile.Surface
            : GameplayAudioImpactSurface.Flesh;

    private void RefreshLocalPlayerStatus()
    {
        if (Time.unscaledTime < _nextLocalPlayerCheckAt)
            return;

        bool local = false;
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.HasLocalEntity)
        {
            local = NetworkEntityManager.GetEntity(client.LocalEntityId) == gameObject;
        }
        else if (TryGetComponent(out PlayerController controller) && controller.isActiveAndEnabled)
        {
            local = true;
        }
#if UNITY_EDITOR || (!UNITY_SERVER && DEVELOPMENT_BUILD)
        else if (TryGetComponent(out OfflineDebugPlayerController offlineController) && offlineController.isActiveAndEnabled)
        {
            local = true;
        }
#endif

        // オフラインデバッグ用コントローラは Instantiate 直後に動的に AddComponent されるため、
        // 未確定の間は短周期で確認して初回歩行からローカル扱いにする。
        _nextLocalPlayerCheckAt = Time.unscaledTime + (local ? 1.0f : 0.25f);

        if (local == _isLocalPlayer)
            return;

        _isLocalPlayer = local;
        ApplyOcclusionBypass(_source);
        ApplyOcclusionBypass(_hurtSource);
        ApplyOcclusionBypass(_foleySource);
        ApplyOcclusionBypass(_actionSource);
    }

    private void TrackJumpAndLanding()
    {
        _movement ??= GetComponent<PlayerMovement>();
        _health ??= GetComponent<EntityHealth>();
        if (_movement == null || (_health != null && _health.IsDead))
        {
            _hasAirborneState = false;
            _peakFallSpeed = 0f;
            _previousY = transform.position.y;
            return;
        }

        float dt = Time.unscaledDeltaTime;
        float currentY = transform.position.y;
        float verticalVelocity = !_movement.SimulationPaused
            ? _movement.Velocity.y
            : (dt > 0.0001f ? (currentY - _previousY) / dt : 0f);
        _previousY = currentY;

        bool grounded = !_movement.SimulationPaused
            ? IsGroundedForActiveMovement()
            : IsGroundedForFootsteps(1f);

        if (!_hasAirborneState)
        {
            _hasAirborneState = true;
            _wasAirborneGrounded = grounded;
            _airborneSince = Time.unscaledTime;
            _peakFallSpeed = 0f;
            return;
        }

        if (_wasAirborneGrounded && !grounded)
        {
            _wasAirborneGrounded = false;
            _airborneSince = Time.unscaledTime;
            _peakFallSpeed = 0f;
            if (verticalVelocity >= JumpTakeoffVelocityThreshold && Time.unscaledTime - _lastJumpAt >= 0.25f)
            {
                _lastJumpAt = Time.unscaledTime;
                PlayJump();
            }
            return;
        }

        if (!grounded)
        {
            if (verticalVelocity < 0f)
                _peakFallSpeed = Mathf.Max(_peakFallSpeed, -verticalVelocity);
            return;
        }

        if (!_wasAirborneGrounded && grounded)
        {
            _wasAirborneGrounded = true;
            float airDuration = Time.unscaledTime - _airborneSince;
            if (airDuration >= MinAirTimeForLanding && Time.unscaledTime - _lastLandAt >= 0.20f)
            {
                _lastLandAt = Time.unscaledTime;
                _lastFootstepAt = Time.unscaledTime;
                PlayLand(_peakFallSpeed);
            }
            _peakFallSpeed = 0f;
        }
    }

    private void TrackFootsteps()
    {
        if (!ShouldUseDistanceFootstepFallback(HasValidFootContacts()))
        {
            // 骨接地へ切り替わった瞬間に距離の余りを鳴らさず、二重発火を防ぐ。
            _distanceSinceFootstep = 0f;
            return;
        }

        if (_movement == null)
            _movement = GetComponent<PlayerMovement>();
        if (_health == null)
            _health = GetComponent<EntityHealth>();

        Vector3 currentPosition = transform.position;
        if (!_hasPreviousPosition)
        {
            _previousPosition = currentPosition;
            _hasPreviousPosition = true;
            return;
        }

        float planarDelta = PlanarDistance(_previousPosition, currentPosition);
        if (Time.unscaledDeltaTime > 0.0001f && float.IsFinite(planarDelta) && planarDelta < TeleportDistance)
            _lastPlanarSpeed = planarDelta / Time.unscaledDeltaTime;

        bool isDead = _health != null && _health.IsDead;
        if (isDead)
            CancelPendingAttackSwing();
        // 補間更新の合間には同じ座標のフレームが挟まる。そこで蓄積を消すと、
        // 実移動が十分あっても足音距離へ届かない。停止自体は音を鳴らさず、死亡だけは即時に捨てる。
        if (planarDelta <= 0.0001f)
        {
            _previousPosition = currentPosition;
            if (isDead)
                _distanceSinceFootstep = 0f;
            return;
        }

        bool grounded = IsGroundedForFootsteps(planarDelta);
        float delta = ResolveGroundedFootstepDistance(
            _previousPosition,
            currentPosition,
            grounded,
            isDead,
            TeleportDistance);
        _previousPosition = currentPosition;

        // 空中、死亡、または座標転送では着地・転送直後の誤発火を防ぐため蓄積も捨てる。
        if (delta <= 0f)
        {
            if (!grounded || isDead ||
                planarDelta >= TeleportDistance)
                _distanceSinceFootstep = 0f;
            return;
        }

        _distanceSinceFootstep += delta;
        if (_distanceSinceFootstep < FootstepDistance)
            return;

        // 1 フレームで複数回を鳴らさず、次の通常移動に余りを繰り越す。
        _distanceSinceFootstep -= FootstepDistance;
        PlayFootstep(ResolveFootstepSurfaceAt(GetFallbackFootstepContactPosition()));
    }

    private void PlayFootstep(GameplayAudioFootstepSurface surface = GameplayAudioFootstepSurface.Default)
    {
        AudioClip[] clips = GameplayAudioCatalog.Load()?.ResolveFootsteps(surface);
        if (clips == null || clips.Length == 0)
            return;

        int usableCount = 0;
        for (int i = 0; i < clips.Length; i++)
            if (clips[i] != null)
                usableCount++;
        if (usableCount == 0)
            return;

        int selected = Random.Range(0, clips.Length);
        for (int attempts = 0; clips[selected] == null && attempts < clips.Length; attempts++)
            selected = (selected + 1) % clips.Length;
        if (clips[selected] == null)
            return;

        if (usableCount > 1 && clips[selected] == _lastFootstepClip)
        {
            for (int offset = 1; offset < clips.Length; offset++)
            {
                int alternative = (selected + offset) % clips.Length;
                if (clips[alternative] != null && clips[alternative] != _lastFootstepClip)
                {
                    selected = alternative;
                    break;
                }
            }
        }

        _lastFootstepClip = clips[selected];
        float speed = _movement != null && !_movement.SimulationPaused
            ? new Vector2(_movement.Velocity.x, _movement.Velocity.z).magnitude
            : _lastPlanarSpeed;
        float dynamicScale = ComputeFootstepSpeedScale(speed, _isLocalPlayer) * Random.Range(0.92f, 1.08f);
        PlayWithPitch(EnsureFoleySource(), clips[selected], FootstepVolume * dynamicScale, Random.Range(0.94f, 1.06f));
    }

    private bool HasValidFootContacts()
    {
        if (_footAnimator != null && _footAnimator.isActiveAndEnabled &&
            _footAnimator.runtimeAnimatorController != null && _footAnimator.isHuman &&
            _leftFoot != null && _rightFoot != null)
            return true;
        if (Time.unscaledTime < _nextFootContactResolveAt)
            return false;

        _nextFootContactResolveAt = Time.unscaledTime + 0.5f;
        _footAnimator = GetComponentInChildren<Animator>(true);
        if (_footAnimator == null || !_footAnimator.isActiveAndEnabled ||
            _footAnimator.runtimeAnimatorController == null || !_footAnimator.isHuman)
        {
            _leftFoot = null;
            _rightFoot = null;
            return false;
        }

        _leftFoot = _footAnimator.GetBoneTransform(HumanBodyBones.LeftFoot);
        _rightFoot = _footAnimator.GetBoneTransform(HumanBodyBones.RightFoot);
        return _leftFoot != null && _rightFoot != null;
    }

    private void TrackFootContacts() => TrackFootContactsAt(Time.unscaledTime, Time.unscaledDeltaTime);

    internal void TrackFootContactsAt(float now, float dt)
    {
        if (!HasValidFootContacts())
            return;

        _health ??= GetComponent<EntityHealth>();
        bool isDead = _health != null && _health.IsDead;
        bool isGrounded = !isDead && IsGroundedForFootContacts();
        Vector3 currentRootPosition = transform.position;
        if (!_hasPreviousFootContactRootPosition)
        {
            _previousFootContactRootPosition = currentRootPosition;
            _hasPreviousFootContactRootPosition = true;
            _hasFootContactGroundState = true;
            _wasFootContactGrounded = isGrounded;
            InitializeFootContacts();
            return;
        }

        float planarDelta = PlanarDistance(_previousFootContactRootPosition, currentRootPosition);
        _previousFootContactRootPosition = currentRootPosition;
        if (!float.IsFinite(planarDelta) || planarDelta >= TeleportDistance || isDead)
        {
            ResetFootContacts();
            return;
        }

        _movement ??= GetComponent<PlayerMovement>();
        bool hasAuthoritativeSpeed = _movement != null && !_movement.SimulationPaused;
        float authoritativeSpeed = hasAuthoritativeSpeed
            ? new Vector2(_movement.Velocity.x, _movement.Velocity.z).magnitude
            : 0f;
        if (dt > 0.0001f && (hasAuthoritativeSpeed || planarDelta > 0.0001f))
            _lastPlanarSpeed = hasAuthoritativeSpeed ? authoritativeSpeed : planarDelta / dt;
        bool movingNow = IsActiveFootMotion(planarDelta, dt, authoritativeSpeed, hasAuthoritativeSpeed);
        if (movingNow)
            _lastFootMotionAt = now;

        if (!_hasFootContactGroundState)
        {
            _hasFootContactGroundState = true;
            _wasFootContactGrounded = isGrounded;
            _footMotionSessionStartedAt = float.NegativeInfinity;
            InitializeFootContacts();
            return;
        }

        if (!isGrounded)
        {
            _wasFootContactGrounded = false;
            _distanceSinceFootContactStep = 0f;
            _footMotionSessionStartedAt = float.NegativeInfinity;
            ResetFootContactStates();
            return;
        }

        if (!_wasFootContactGrounded)
        {
            // ジャンプ着地音は TrackJumpAndLanding が担当する。段差や微斜面での再接地時に
            // 余分な足音を重ねないよう、ここでは接地基準だけを初期化する。
            _wasFootContactGrounded = true;
            _distanceSinceFootContactStep = 0f;
            _footMotionSessionStartedAt = float.NegativeInfinity;
            InitializeFootContacts();
            return;
        }

        if ((hasAuthoritativeSpeed && !movingNow) || !HasRecentFootMotion(now - _lastFootMotionAt))
        {
            // 待機・減速停止・攻撃の脚揺れは接地とみなさず、次の実移動から新しい歩行周期を測る。
            _distanceSinceFootContactStep = 0f;
            _footMotionSessionStartedAt = float.NegativeInfinity;
            if (!hasAuthoritativeSpeed)
                _lastPlanarSpeed = 0f;
            InitializeFootContacts();
            return;
        }

        if (float.IsNegativeInfinity(_footMotionSessionStartedAt))
            _footMotionSessionStartedAt = now;

        _distanceSinceFootContactStep += planarDelta;
        ProcessFootContactAt(_leftFoot, ref _leftFootContact, now);
        ProcessFootContactAt(_rightFoot, ref _rightFootContact, now);

        // 歩行ブレンド等で足首の上下幅が一時的に小さい場合でも無音化しないための安全フォールバック。
        // 歩き出し直後や通常の 0.50s 歩行周期へ割り込まないよう、移動開始時刻と直前足音の遅い方を基準にする。
        if (ShouldTriggerFootContactWatchdog(
                _distanceSinceFootContactStep,
                now,
                _lastFootstepAt,
                _footMotionSessionStartedAt))
        {
            TryPlayFootstepAt(GetFallbackFootstepContactPosition(), now);
        }
    }

    private bool IsGroundedForFootContacts()
    {
        _movement ??= GetComponent<PlayerMovement>();
        if (_movement == null)
            return false;
        if (!_movement.SimulationPaused)
            return IsGroundedForActiveMovement();

        // 接地中に足が動かないフレームもあるので、距離用の静止判定を使わずに probe する。
        return IsGroundedForFootsteps(1f);
    }

    private void InitializeFootContacts()
    {
        _leftFootContact = FootContactState.Create(GetRootRelativeFootHeight(_leftFoot));
        _rightFootContact = FootContactState.Create(GetRootRelativeFootHeight(_rightFoot));
    }

    private void ResetFootContacts()
    {
        _hasFootContactGroundState = false;
        _wasFootContactGrounded = false;
        _hasPreviousFootContactRootPosition = false;
        _distanceSinceFootContactStep = 0f;
        _footMotionSessionStartedAt = float.NegativeInfinity;
        ResetFootContactStates();
    }

    private void ResetFootContactStates()
    {
        _leftFootContact = default;
        _rightFootContact = default;
    }

    private void ProcessFootContactAt(Transform foot, ref FootContactState state, float now)
    {
        float currentHeight = GetRootRelativeFootHeight(foot);
        if (!float.IsFinite(currentHeight))
            return;
        if (!state.Initialized)
        {
            state = FootContactState.Create(currentHeight);
            return;
        }

        if (!state.Armed && ShouldRearmFootContact(currentHeight, state.ContactHeight))
        {
            state.Armed = true;
            state.Descending = false;
        }
        else if (state.Armed && currentHeight < state.PreviousHeight - 0.0005f)
        {
            state.Descending = true;
        }

        float elapsed = now - _lastFootstepAt;
        bool crossedContactBand = state.Armed &&
                                  currentHeight < state.PreviousHeight &&
                                  state.PreviousHeight > state.ContactHeight + FootContactBandHeight &&
                                  currentHeight <= state.ContactHeight + FootContactBandHeight;
        if (ShouldEmitFootContact(
                state.PreviousHeight,
                currentHeight,
                state.ContactHeight,
                state.Armed,
                elapsed,
                FootstepMinInterval))
        {
            state.Armed = false;
            state.Descending = false;
            // ContactHeight が下方向へ張り付き続けないよう、現在の歩行モーションの接地高へ緩やかに追従させる。
            state.ContactHeight = currentHeight < state.ContactHeight
                ? currentHeight
                : Mathf.Lerp(state.ContactHeight, currentHeight, 0.35f);
            TryPlayFootstepAt(foot.position, now);
        }
        else if (crossedContactBand)
        {
            // 最小間隔内で接地帯を通過した足はすでに着地済みのため再武装を解除し、
            // 後続のつま先離地で遅れた二重足音が鳴るのを防ぐ。
            state.Armed = false;
            state.Descending = false;
            state.ContactHeight = currentHeight < state.ContactHeight
                ? currentHeight
                : Mathf.Lerp(state.ContactHeight, currentHeight, 0.35f);
        }
        else if (ShouldEmitFootContactAtLocalMinimum(
                     state.PreviousHeight,
                     currentHeight,
                     state.ContactHeight,
                     state.Armed,
                     state.Descending,
                     elapsed,
                     FootstepMinInterval))
        {
            // 待機→歩行や走行→歩行の切替で足底基準がずれた場合でも、下降折り返し点で接地基準を再校正して鳴らす。
            state.ContactHeight = state.PreviousHeight;
            state.Armed = false;
            state.Descending = false;
            TryPlayFootstepAt(foot.position, now);
        }
        else if (currentHeight < state.ContactHeight)
        {
            // Root/capsule/アバターの相対 offset を仮定せず、実際の低い足位置へ基準を追従させる。
            state.ContactHeight = currentHeight;
        }

        state.PreviousHeight = currentHeight;
    }

    private float GetRootRelativeFootHeight(Transform foot) => foot != null
        ? transform.InverseTransformPoint(foot.position).y
        : float.NaN;

    private void TryPlayFootstepAt(Vector3 contactPosition, float now)
    {
        if (now - _lastFootstepAt < FootstepMinInterval)
            return;

        _lastFootstepAt = now;
        _distanceSinceFootContactStep = 0f;
        PlayFootstep(ResolveFootstepSurfaceAt(contactPosition));
    }

    private Vector3 GetFallbackFootstepContactPosition()
    {
        _capsule ??= GetComponent<CapsuleCollider>();
        if (_capsule == null)
            return transform.position;
        Bounds bounds = _capsule.bounds;
        return new Vector3(bounds.center.x, bounds.min.y, bounds.center.z);
    }

    private GameplayAudioFootstepSurface ResolveFootstepSurfaceAt(Vector3 contactPosition)
    {
        int hitCount = Physics.RaycastNonAlloc(
            contactPosition + Vector3.up * FootSurfaceRayHeight,
            Vector3.down,
            _footSurfaceHits,
            FootSurfaceRayDistance,
            Physics.DefaultRaycastLayers,
            QueryTriggerInteraction.Ignore);
        RaycastHit closestHit = default;
        bool hasClosestHit = false;
        for (int index = 0; index < hitCount; index++)
        {
            RaycastHit hit = _footSurfaceHits[index];
            Collider collider = hit.collider;
            if (collider == null || collider.transform.root == transform.root)
                continue;
            if (!hasClosestHit || hit.distance < closestHit.distance)
            {
                closestHit = hit;
                hasClosestHit = true;
            }
        }

        Vector3 samplePoint = hasClosestHit ? closestHit.point : contactPosition;
        if (IsFootSubmergedInWater(hasClosestHit ? closestHit.collider : null, samplePoint))
            return GameplayAudioFootstepSurface.Water;

        return hasClosestHit
            ? ResolveFootstepSurface(closestHit.collider, closestHit.point)
            : GameplayAudioFootstepSurface.Default;
    }

    private bool IsFootSubmergedInWater(Collider groundCollider, Vector3 samplePoint)
    {
        if (groundCollider != null && GameplayAudioWaterField.IsPointSubmergedInWater(groundCollider.gameObject.scene, samplePoint))
            return true;
        if (GameplayAudioWaterField.IsPointSubmergedInWater(gameObject.scene, samplePoint))
            return true;
        return GameplayAudioWorldRuntime.TryGetActiveAcousticScene(out UnityEngine.SceneManagement.Scene activeScene) &&
               GameplayAudioWaterField.IsPointSubmergedInWater(activeScene, samplePoint);
    }

    /// <summary>Marker、TerrainLayer、Material の順で直接参照だけを用い、名前や防具からは推測しない。</summary>
    public static GameplayAudioFootstepSurface ResolveFootstepSurface(Collider collider, Vector3 contactPoint)
    {
        if (collider == null)
            return GameplayAudioFootstepSurface.Default;
        if (collider.GetComponentInParent<GameplayAudioSurfaceMarker>() is { } marker)
            return marker.Surface;
        if (GameplayAudioSurfaceRegion.TryResolve(collider.gameObject.scene, contactPoint, out GameplayAudioFootstepSurface regionSurface))
            return regionSurface;

        GameplayAudioSurfaceCatalog catalog = GameplayAudioSurfaceCatalog.Load();
        if (catalog == null)
            return GameplayAudioFootstepSurface.Default;
        Terrain terrain = collider.GetComponent<Terrain>() ?? collider.GetComponentInParent<Terrain>();
        if (terrain != null)
            return ResolveTerrainSurface(catalog, terrain, contactPoint);

        Renderer renderer = collider.GetComponent<Renderer>() ?? collider.GetComponentInParent<Renderer>();
        if (renderer == null)
            return GameplayAudioFootstepSurface.Default;
        Material[] materials = renderer.sharedMaterials;
        for (int index = 0; index < materials.Length; index++)
        {
            GameplayAudioFootstepSurface surface = catalog.ResolveMaterial(materials[index]);
            if (surface != GameplayAudioFootstepSurface.Default)
                return surface;
        }
        return GameplayAudioFootstepSurface.Default;
    }

    private static GameplayAudioFootstepSurface ResolveTerrainSurface(
        GameplayAudioSurfaceCatalog catalog,
        Terrain terrain,
        Vector3 contactPoint)
    {
        TerrainData terrainData = terrain.terrainData;
        if (terrainData == null || terrainData.alphamapWidth == 0 || terrainData.alphamapHeight == 0)
            return GameplayAudioFootstepSurface.Default;
        Vector3 terrainLocal = contactPoint - terrain.transform.position;
        float normalizedX = terrainData.size.x > 0f ? Mathf.Clamp01(terrainLocal.x / terrainData.size.x) : 0f;
        float normalizedZ = terrainData.size.z > 0f ? Mathf.Clamp01(terrainLocal.z / terrainData.size.z) : 0f;
        int x = Mathf.Min(terrainData.alphamapWidth - 1, Mathf.FloorToInt(normalizedX * terrainData.alphamapWidth));
        int z = Mathf.Min(terrainData.alphamapHeight - 1, Mathf.FloorToInt(normalizedZ * terrainData.alphamapHeight));
        float[,,] weights = terrainData.GetAlphamaps(x, z, 1, 1);
        int dominantLayer = 0;
        for (int index = 1; index < weights.GetLength(2); index++)
            if (weights[0, 0, index] > weights[0, 0, dominantLayer])
                dominantLayer = index;
        TerrainLayer[] layers = terrainData.terrainLayers;
        return dominantLayer < layers.Length
            ? catalog.ResolveTerrainLayer(layers[dominantLayer])
            : GameplayAudioFootstepSurface.Default;
    }

    /// <summary>下降して接地帯を横切り、再アーム済みかつ直前の足音と十分離れている時だけ発火する。</summary>
    public static bool ShouldEmitFootContact(
        float previousHeight,
        float currentHeight,
        float contactHeight,
        bool isArmed,
        float secondsSinceLastFootstep,
        float minimumInterval) =>
        isArmed && float.IsFinite(previousHeight) && float.IsFinite(currentHeight) && float.IsFinite(contactHeight) &&
        currentHeight < previousHeight && previousHeight > contactHeight + FootContactBandHeight &&
        currentHeight <= contactHeight + FootContactBandHeight &&
        secondsSinceLastFootstep >= Mathf.Max(0f, minimumInterval);

    /// <summary>
    /// 待機・歩行・走行の切替で足底基準が一時的に低めへずれた場合でも、
    /// 接地帯より上で再アーム後に下降して最下点で折り返した瞬間に接地を検出する pure helper。
    /// </summary>
    public static bool ShouldEmitFootContactAtLocalMinimum(
        float previousHeight,
        float currentHeight,
        float contactHeight,
        bool isArmed,
        bool wasDescending,
        float secondsSinceLastFootstep,
        float minimumInterval) =>
        isArmed && wasDescending &&
        float.IsFinite(previousHeight) && float.IsFinite(currentHeight) && float.IsFinite(contactHeight) &&
        currentHeight > previousHeight + 0.0005f &&
        previousHeight > contactHeight + FootContactBandHeight &&
        previousHeight <= contactHeight + FootContactRearmHeight * 1.35f &&
        secondsSinceLastFootstep >= Mathf.Max(0f, minimumInterval);

    /// <summary>接地後、足が十分持ち上がった場合だけ次の接地を許可する。</summary>
    public static bool ShouldRearmFootContact(float currentHeight, float contactHeight) =>
        float.IsFinite(currentHeight) && float.IsFinite(contactHeight) &&
        currentHeight >= contactHeight + FootContactRearmHeight;

    /// <summary>
    /// 骨接地が長時間発火しない場合の安全フォールバック条件を判定する pure helper。
    /// 歩き出し直後や通常の 0.50s 歩行周期に割り込まないよう、直前足音と移動開始時刻の遅い方を基準にする。
    /// </summary>
    public static bool ShouldTriggerFootContactWatchdog(
        float accumulatedDistance,
        float now,
        float lastFootstepAt,
        float motionStartedAt)
    {
        if (!float.IsFinite(accumulatedDistance) || !float.IsFinite(now))
            return false;
        float anchor = Mathf.Max(lastFootstepAt, motionStartedAt);
        if (!float.IsFinite(anchor))
            return false;
        return accumulatedDistance >= FootContactWatchdogDistance &&
               (now - anchor) >= FootContactWatchdogMinElapsed;
    }

    /// <summary>有効な人型両足がある時は骨接地を優先し、距離方式と同じフレームで鳴らさない。</summary>
    public static bool ShouldUseDistanceFootstepFallback(bool hasValidFootContacts) => !hasValidFootContacts;

    /// <summary>補間の静止フレームを短時間だけ許可し、待機や攻撃の脚揺れでは接地音を鳴らさない。</summary>
    public static bool HasRecentFootMotion(float secondsSincePlanarMotion) =>
        float.IsFinite(secondsSincePlanarMotion) && secondsSincePlanarMotion <= FootContactMotionGrace;

    /// <summary>減速停止や微小ドリフトでの誤発火を防ぎ、実際の歩行・走行移動だけを許可する。</summary>
    public static bool IsActiveFootMotion(
        float planarDelta,
        float deltaTime,
        float authoritativeHorizontalSpeed,
        bool hasAuthoritativeSpeed)
    {
        if (hasAuthoritativeSpeed)
            return float.IsFinite(authoritativeHorizontalSpeed) && authoritativeHorizontalSpeed >= MinFootMotionSpeed;
        if (!float.IsFinite(planarDelta) || planarDelta <= 0.0001f)
            return false;
        if (float.IsFinite(deltaTime) && deltaTime > 0.0001f)
            return (planarDelta / deltaTime) >= MinFootMotionSpeed;
        return planarDelta >= 0.004f;
    }

    /// <summary>斜面歩行時の上向き速度を空中扱いせず、明確なジャンプ離陸だけを除外する。</summary>
    public static bool IsGroundedVelocityForFootContacts(float verticalVelocity) =>
        float.IsFinite(verticalVelocity) && verticalVelocity <= MaxGroundedSlopeUpwardSpeed;

    /// <summary>
    /// 地形法線に対する離脱速度で接地可否を判定する pure helper。
    /// 坂道をダッシュで登る際の上向き y 速度（例: +20° 10m/s → vy=3.42m/s）は法線成分がほぼ 0 のため接地維持し、
    /// ジャンプ離陸（法線成分 > 2.2m/s）は即座に空中と判定する。
    /// </summary>
    public static bool IsGroundedVelocityOnSlope(Vector3 velocity, Vector3 groundNormal)
    {
        if (!float.IsFinite(velocity.x) || !float.IsFinite(velocity.y) || !float.IsFinite(velocity.z))
            return false;
        if (!float.IsFinite(groundNormal.x) || !float.IsFinite(groundNormal.y) || !float.IsFinite(groundNormal.z) ||
            groundNormal.sqrMagnitude < 0.0001f)
            return IsGroundedVelocityForFootContacts(velocity.y);

        float separatingSpeed = Vector3.Dot(velocity, groundNormal.normalized);
        return separatingSpeed <= MaxGroundedSlopeUpwardSpeed &&
               velocity.y <= MaxGroundedAbsoluteUpwardSpeed;
    }

    private struct FootContactState
    {
        public float PreviousHeight;
        public float ContactHeight;
        public bool Initialized;
        public bool Armed;
        public bool Descending;

        public static FootContactState Create(float height) => new()
        {
            PreviousHeight = height,
            ContactHeight = height,
            Initialized = float.IsFinite(height),
            Armed = false,
            Descending = false,
        };
    }

    /// <summary>
    /// オフライン移動では PlayerMovement.IsGrounded を優先しつつ、登坂フレームの velocity.y > 0 で
    /// 一時的に false になった場合も物理 Capsule 接地と斜面法線速度で接地継続を判定する。
    /// </summary>
    private bool IsGroundedForActiveMovement()
    {
        Vector3 velocity = _movement.Velocity;
        if (_movement.IsGrounded && IsGroundedVelocityForFootContacts(velocity.y))
            return true;

        return TryProbeGroundSupport(out Vector3 groundNormal) &&
               IsGroundedVelocityOnSlope(velocity, groundNormal);
    }

    /// <summary>
    /// オフライン移動は PlayerMovement と物理斜面フォールバックを使う。オンラインでは所有者・リモートの両方が
    /// 補間/予測のため SimulationPaused になるので、実際の Capsule と床だけを非破壊で確認する。
    /// </summary>
    private bool IsGroundedForFootsteps(float planarDelta)
    {
        _movement ??= GetComponent<PlayerMovement>();
        if (_movement == null)
            return false;

        if (!_movement.SimulationPaused)
            return IsGroundedForActiveMovement();

        if (planarDelta <= 0.0001f)
            return false;

        return TryProbeGroundSupport(out Vector3 groundNormal) &&
               IsGroundedVelocityOnSlope(_movement.Velocity, groundNormal);
    }

    private bool TryProbeGroundSupport(out Vector3 groundNormal)
    {
        groundNormal = Vector3.up;
        _capsule ??= GetComponent<CapsuleCollider>();
        if (_capsule == null || !_capsule.enabled)
            return false;

        Bounds bounds = _capsule.bounds;
        float radius = Mathf.Max(0.02f, Mathf.Min(bounds.extents.x, bounds.extents.z) * GroundProbeRadiusScale);
        float castDistance = Mathf.Max(bounds.extents.y - radius, 0f) + GroundProbeExtraDistance;
        int hitCount = Physics.SphereCastNonAlloc(
            bounds.center,
            radius,
            Vector3.down,
            _groundHits,
            castDistance,
            Physics.DefaultRaycastLayers,
            QueryTriggerInteraction.Ignore);

        bool found = false;
        float closestDistance = float.PositiveInfinity;
        for (int index = 0; index < hitCount; index++)
        {
            RaycastHit hit = _groundHits[index];
            Collider collider = hit.collider;
            if (collider == null || collider.transform.root == transform.root)
                continue;
            if (hit.normal.y < 0.5f)
                continue;
            if (hit.distance < closestDistance)
            {
                closestDistance = hit.distance;
                groundNormal = hit.normal;
                found = true;
            }
        }

        return found;
    }

    private void UpdatePendingAttackSwing()
    {
        if (!_hasPendingAttackSwing)
            return;

        if (_swingPresenter != null)
        {
            if (!_swingPresenter.IsPlayingAttack)
                CancelPendingAttackSwing();
            return;
        }

        if (_fallbackSwingAt >= 0f && Time.unscaledTime >= _fallbackSwingAt)
            CompletePendingAttackSwing();
        else if (_fallbackSwingAt < 0f)
            CancelPendingAttackSwing();
    }

    private void OnAttackSwingReached() => CompletePendingAttackSwing();

    private void CompletePendingAttackSwing()
    {
        if (!_hasPendingAttackSwing)
            return;

        _health ??= GetComponent<EntityHealth>();
        if (_health != null && _health.IsDead)
        {
            CancelPendingAttackSwing();
            return;
        }

        CancelPendingAttackSwing();
        PlayCombat(EnsureSource(), GameplayAudioCatalog.Load()?.Attack, SwingVolume);
    }

    private bool PlayCombat(AudioSource source, AudioClip clip, float baseVolume, float pitchMin = 0.95f, float pitchMax = 1.05f)
    {
        if (source == null || clip == null || !source.isActiveAndEnabled || source.mute ||
            ResolveSoundEffectVolume(1f, GetCurrentSettings()) <= 0f ||
            AudioListener.pause || AudioListener.volume <= 0f)
            return false;
        AudioListener listener = GameplayAudioVoiceBudget.ActiveListener();
        float distance = listener != null ? Vector3.Distance(transform.position, listener.transform.position) : float.PositiveInfinity;
        if (!GameplayAudioVoiceBudget.TryReserve(source, clip, baseVolume, distance, out float limitedGain))
            return false;
        bool played = PlayWithPitch(source, clip, limitedGain, Random.Range(pitchMin, pitchMax));
        if (played)
        {
            GameplayAudioWorldRuntime.NotifyCombatPlayback(transform.position);
            GameplayBgmRuntime.NotifyCombatActivity(transform.position);
        }
        return played;
    }

    private bool Play(AudioSource source, AudioClip clip, float baseVolume) =>
        PlayWithPitch(source, clip, baseVolume, 1f);

    private bool PlayWithPitch(AudioSource source, AudioClip clip, float baseVolume, float pitch)
    {
        if (source == null || clip == null || !source.isActiveAndEnabled || source.mute)
            return false;

        source.volume = ResolveSoundEffectVolume(1f, GetCurrentSettings());
        if (source.volume <= 0f)
            return false;
        source.pitch = Mathf.Clamp(pitch, 0.7f, 1.4f);
        source.PlayOneShot(clip, Mathf.Max(0f, baseVolume));
        return true;
    }

    private AudioSource EnsureSource()
    {
        if (_source != null)
            return _source;

        _source = gameObject.AddComponent<AudioSource>();
        ConfigureSource(_source, _isLocalPlayer);
        if (!TryGetComponent(out ClientAudioCategory _))
            gameObject.AddComponent<ClientAudioCategory>();

        // 新規 Source は次の動的更新を待たず、現在の SE 音量を初回再生から反映する。
        RegisterDynamicAudioSource(_source, 1f);
        return _source;
    }

    private AudioSource EnsureHurtSource()
    {
        if (_hurtSource != null)
            return _hurtSource;

        GameObject child = new("GameplayHurtAudio");
        child.transform.SetParent(transform, false);
        _hurtSource = child.AddComponent<AudioSource>();
        ConfigureSource(_hurtSource, _isLocalPlayer);
        child.AddComponent<ClientAudioCategory>();
        RegisterDynamicAudioSource(_hurtSource, 1f);
        return _hurtSource;
    }

    private AudioSource EnsureFoleySource()
    {
        if (_foleySource != null) return _foleySource;
        GameObject child = new("GameplayFoleyAudio");
        child.transform.SetParent(transform, false);
        _foleySource = child.AddComponent<AudioSource>();
        ConfigureSource(_foleySource, _isLocalPlayer);
        _foleySource.priority = 128;
        _foleySource.outputAudioMixerGroup = GameplayAudioCatalog.Load()?.FoleyMixerGroup;
        child.AddComponent<ClientAudioCategory>();
        RegisterDynamicAudioSource(_foleySource, 1f);
        return _foleySource;
    }

    private AudioSource EnsureActionSource()
    {
        if (_actionSource != null) return _actionSource;
        GameObject child = new("GameplayActionAudio");
        child.transform.SetParent(transform, false);
        _actionSource = child.AddComponent<AudioSource>();
        ConfigureSource(_actionSource, _isLocalPlayer);
        _actionSource.priority = 72;
        child.AddComponent<ClientAudioCategory>();
        RegisterDynamicAudioSource(_actionSource, 1f);
        return _actionSource;
    }

    private void ApplyOcclusionBypass(AudioSource source)
    {
        if (source == null)
            return;
        if (source.TryGetComponent(out GameplayAudioSpatialSource spatial))
            spatial.SetBypassOcclusion(_isLocalPlayer);
    }

    private static ClientMenuSettings GetCurrentSettings()
    {
        ClientSettingsService service = ClientSettingsService.Instance;
        return service != null ? service.Settings : null;
    }

    private static void RegisterDynamicAudioSource(AudioSource source, float baseVolume)
    {
        ClientSettingsService service = ClientSettingsService.Instance;
        if (service != null)
            service.RegisterDynamicAudioSource(source, baseVolume);
    }

    private static void ConfigureSource(AudioSource source, bool bypassOcclusion = false)
    {
        source.playOnAwake = false;
        source.spatialBlend = 1f;
        source.dopplerLevel = 0f;
        source.minDistance = MinDistance;
        source.maxDistance = MaxDistance;
        source.rolloffMode = AudioRolloffMode.Logarithmic;
        source.volume = 1f;
        source.priority = 64;
        source.outputAudioMixerGroup = GameplayAudioCatalog.Load()?.CombatMixerGroup;
        GameplayAudioSpatialSource.Configure(source, bypassOcclusion);
    }

    /// <summary>落下速度から着地音の自然な音量係数を計算する pure helper。</summary>
    public static float ComputeLandingGain(float fallSpeed, float baseVolume)
    {
        float speed = float.IsFinite(fallSpeed) ? Mathf.Max(0f, fallSpeed) : 0f;
        float t = Mathf.InverseLerp(2.5f, 14f, speed);
        float scale = Mathf.Lerp(0.55f, 1.15f, t);
        return Mathf.Max(0f, baseVolume) * scale;
    }

    /// <summary>歩行・疾走速度と自他区分から足音音量係数を計算する pure helper。</summary>
    public static float ComputeFootstepSpeedScale(float planarSpeed, bool isLocalPlayer)
    {
        float speed = float.IsFinite(planarSpeed) ? Mathf.Max(0f, planarSpeed) : 5f;
        float speedScale = speed <= 0.01f
            ? 1f
            : Mathf.Lerp(0.84f, 1.12f, Mathf.InverseLerp(2.5f, 9.5f, speed));
        return speedScale * (isLocalPlayer ? 1f : RemoteFootstepScale);
    }

    /// <summary>接地している通常移動だけを、足音距離へ加算する pure helper。</summary>
    public static float ResolveGroundedFootstepDistance(
        Vector3 previousPosition,
        Vector3 currentPosition,
        bool isGrounded,
        bool isDead,
        float teleportDistance)
    {
        if (!isGrounded || isDead)
            return 0f;

        float distance = PlanarDistance(previousPosition, currentPosition);
        return !float.IsFinite(distance) || distance >= Mathf.Max(0.01f, teleportDistance) ? 0f : distance;
    }

    /// <summary>AudioListener の MasterVolume と重複させず、カテゴリ側の SE 音量だけを掛ける。</summary>
    public static float ResolveSoundEffectVolume(float baseVolume, ClientMenuSettings settings)
    {
        float effectVolume = settings != null
            ? settings.GetValue(ClientSettingId.SoundEffectVolume)
            : 1f;
        return Mathf.Max(0f, baseVolume) * Mathf.Clamp01(effectVolume);
    }

    private static float PlanarDistance(Vector3 previousPosition, Vector3 currentPosition)
    {
        float deltaX = currentPosition.x - previousPosition.x;
        float deltaZ = currentPosition.z - previousPosition.z;
        if (!float.IsFinite(deltaX) || !float.IsFinite(deltaZ))
            return float.PositiveInfinity;
        return Mathf.Sqrt(deltaX * deltaX + deltaZ * deltaZ);
    }
}

/// <summary>
/// シーン編集なしで、オンライン・オフライン双方の PlayerMovement に足音 emitter を付与する起動フック。
/// </summary>
internal sealed class GameplayAudioRuntime : MonoBehaviour
{
    private static GameplayAudioRuntime _instance;
    private float _nextDiscoveryTime;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (_instance != null)
            return;

        GameObject host = new("GameplayAudioRuntime");
        DontDestroyOnLoad(host);
        _instance = host.AddComponent<GameplayAudioRuntime>();
#endif
    }

    private void Update()
    {
        if (Time.unscaledTime < _nextDiscoveryTime)
            return;

        _nextDiscoveryTime = Time.unscaledTime + 0.5f;
        foreach (PlayerMovement movement in FindObjectsByType<PlayerMovement>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            GameplayAudioEmitter.Ensure(movement.gameObject);
    }

    private void OnDestroy()
    {
        if (_instance == this)
            _instance = null;
    }
}
