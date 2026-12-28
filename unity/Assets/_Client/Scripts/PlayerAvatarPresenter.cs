using UnityEngine;

/// <summary>
/// プレイヤーの移動状態を見た目の向きと Humanoid Animator へ反映します。
/// </summary>
[DisallowMultipleComponent]
public sealed class PlayerAvatarPresenter : MonoBehaviour
{
    private const float MaxVisualSpeed = 10f;
    private static readonly int SpeedHash = Animator.StringToHash("Speed");
    private static readonly int GroundedHash = Animator.StringToHash("Grounded");
    private static readonly int VerticalSpeedHash = Animator.StringToHash("VerticalSpeed");

    [SerializeField] private Transform _visualRoot;
    [SerializeField, Min(0.1f)] private float _teleportDistance = 3f;
    [SerializeField, Min(0f)] private float _turnSharpness = 14f;
    [SerializeField, Min(0f)] private float _speedDampTime = 0.1f;
    [SerializeField, Min(0f)] private float _groundProbeDistance = 0.2f;
    [SerializeField, Range(0.1f, 0.9f)] private float _groundProbeRadiusScale = 0.45f;
    [SerializeField, Range(0f, 89f)] private float _maxGroundAngle = 60f;
    [SerializeField] private LayerMask _groundLayers = ~0;

    private PlayerMovement _movement;
    private CapsuleCollider _capsuleCollider;
    private Animator _animator;
    private Vector3 _lastPosition;
    private readonly RaycastHit[] _groundHits = new RaycastHit[8];

    private void Awake()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        enabled = false;
#else
        _movement = GetComponent<PlayerMovement>();
        _capsuleCollider = GetComponent<CapsuleCollider>();
        if (_visualRoot == null)
        {
            Animator childAnimator = GetComponentInChildren<Animator>(true);
            _visualRoot = childAnimator != null ? childAnimator.transform : null;
        }

        if (_visualRoot == null)
        {
            enabled = false;
            return;
        }

        _animator = _visualRoot.GetComponentInChildren<Animator>(true);
        if (_animator == null || _animator.runtimeAnimatorController == null)
        {
            enabled = false;
            return;
        }

        _animator.applyRootMotion = false;
        _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _lastPosition = transform.position;
        ApplyAnimatorParameters(Vector3.zero, true, 0f);
#endif
    }

    private void OnEnable()
    {
        _lastPosition = transform.position;
    }

    /// <summary>座標 frame 切替を移動量として誤認しないよう、前フレーム位置も同じ差分へ移す。</summary>
    public void ApplyCoordinateTranslation(Vector3 translation)
    {
        _lastPosition += translation;
    }

    private void LateUpdate()
    {
#if !UNITY_SERVER || UNITY_EDITOR
        if (_visualRoot == null || _animator == null || Time.deltaTime <= 0f)
        {
            return;
        }

        Vector3 displacement = transform.position - _lastPosition;
        _lastPosition = transform.position;
        if (displacement.sqrMagnitude > _teleportDistance * _teleportDistance)
        {
            ApplyAnimatorParameters(Vector3.zero, ResolveGrounded(), Time.deltaTime);
            return;
        }

        Vector3 observedVelocity = displacement / Time.deltaTime;
        Vector3 animationVelocity = ResolveAnimationVelocity(observedVelocity);
        bool grounded = ResolveGrounded();
        Vector3 planarVelocity = new(animationVelocity.x, 0f, animationVelocity.z);

        if (TryGetComponent(out PlayerActionAnimationPresenter action) && action.TryGetActionFacing(out Quaternion attackFacing))
        {
            _visualRoot.rotation = attackFacing;
        }
        else if (planarVelocity.sqrMagnitude > 0.0025f)
        {
            Quaternion desiredRotation = Quaternion.LookRotation(planarVelocity.normalized, Vector3.up);
            float turnBlend = 1f - Mathf.Exp(-_turnSharpness * Time.deltaTime);
            _visualRoot.rotation = Quaternion.Slerp(_visualRoot.rotation, desiredRotation, turnBlend);
        }

        ApplyAnimatorParameters(animationVelocity, grounded, Time.deltaTime);
#endif
    }

    private bool HasReliableMovementVelocity()
    {
        if (_movement == null)
        {
            return false;
        }

        // リモートプレイヤーは位置補間だけで PlayerMovement.Velocity が更新されないため、ゼロなら観測速度を使います。
        return _movement.Velocity.sqrMagnitude > 0.0001f;
    }

    private Vector3 ResolveAnimationVelocity(Vector3 observedVelocity)
    {
        return HasReliableMovementVelocity() ? _movement.Velocity : observedVelocity;
    }

    private bool ResolveGrounded()
    {
        if (_movement != null && _movement.IsGrounded)
        {
            return true;
        }

        return HasPhysicalGroundSupport();
    }

    private bool HasPhysicalGroundSupport()
    {
        if (_capsuleCollider == null || !_capsuleCollider.enabled)
        {
            return false;
        }

        Bounds bounds = _capsuleCollider.bounds;
        float horizontalExtent = Mathf.Min(bounds.extents.x, bounds.extents.z);
        float radius = Mathf.Max(horizontalExtent * _groundProbeRadiusScale, 0.01f);
        float distance = Mathf.Max(bounds.extents.y - radius, 0f) + _groundProbeDistance;
        int layerMask = _groundLayers.value & ~(1 << gameObject.layer);
        int hitCount = Physics.SphereCastNonAlloc(
            bounds.center,
            radius,
            Vector3.down,
            _groundHits,
            distance,
            layerMask,
            QueryTriggerInteraction.Ignore);

        for (int index = 0; index < hitCount; index++)
        {
            RaycastHit hit = _groundHits[index];
            if (hit.transform == null ||
                hit.transform == transform ||
                hit.transform.IsChildOf(transform))
            {
                continue;
            }

            if (Vector3.Angle(hit.normal, Vector3.up) <= _maxGroundAngle)
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyAnimatorParameters(Vector3 velocity, bool grounded, float deltaTime)
    {
        Vector2 planarVelocity = new(velocity.x, velocity.z);
        float speed = Mathf.Min(planarVelocity.magnitude, MaxVisualSpeed);
        _animator.SetFloat(SpeedHash, speed, _speedDampTime, deltaTime);
        _animator.SetBool(GroundedHash, grounded);
        _animator.SetFloat(VerticalSpeedHash, velocity.y);
    }
}
