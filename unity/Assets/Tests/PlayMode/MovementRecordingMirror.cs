// Query reconstruction copy of PlayerMovement for PlayMode capture. The original supplies the expected trajectory.
using UnityEngine;

[RequireComponent(typeof(CapsuleCollider))]
internal sealed class MovementRecordingMirror : MonoBehaviour
{
    private const float SettledVelocitySqrMagnitude = 0.0001f;
    private const int IdleGroundRecheckIntervalFrames = 4;

    [Header("Move")]
    [SerializeField]
    private float moveSpeed = 6f;
    [SerializeField]
    private float sprintSpeed = 10f;
    [SerializeField]
    private float acceleration = 40f;
    [SerializeField]
    private float deceleration = 55f;

    [Header("Jump / Gravity")]
    [SerializeField]
    private float gravity = -25f;
    [SerializeField]
    private float jumpSpeed = 8f;
    [SerializeField]
    private float groundStickVelocity = -2f;
    [SerializeField, Min(0f)]
    private float jumpBufferTime = 0.12f;
    [SerializeField, Min(0f)]
    private float coyoteTime = 0.1f;

    [Header("Collision")]
    [Tooltip("物理判定を行うレイヤーマスク。Ignore Raycast(2), UI(5), TransparentFX(1), Water(4) を除外して無駄な " +
             "narrowphase を削減する")]
    [SerializeField]
    private LayerMask collisionMask = ~((1 << 1) | (1 << 2) | (1 << 4) | (1 << 5));
    [SerializeField]
    private float skinWidth = 0.03f;
    [SerializeField]
    private float groundProbeDistance = 0.2f;
    [SerializeField]
    private float maxSlopeAngle = 60f;
    [SerializeField]
    private int maxSlideIterations = 3;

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

    internal MovementQueryLog Log;
    internal bool JumpConsumed;
    public Vector3 Velocity => velocity;
    public bool IsGrounded => isGrounded;
    public bool SimulationPaused { get; private set; }

    public float MoveSpeed => moveSpeed;

    private void Awake()
    {
        capsule = GetComponent<CapsuleCollider>();
    }

    public bool SnapToGround(float maxDistance = 2f) => SnapToGroundCore(maxDistance, null);

    public bool SnapToGroundNearReference(float referenceRootY, float maxDistance = 0.25f)
    {
        if (float.IsNaN(referenceRootY) || float.IsInfinity(referenceRootY) || float.IsNaN(maxDistance) ||
            float.IsInfinity(maxDistance) || maxDistance <= 0f)
            return false;
        return SnapToGroundCore(maxDistance, referenceRootY);
    }

    private bool SnapToGroundCore(float maxDistance, float? referenceRootY)
    {
        GetCapsulePoints(transform.position, out Vector3 point1, out Vector3 point2, out float radius);

        float capsuleTop = Mathf.Max(point1.y, point2.y) + radius;
        float capsuleBottom = Mathf.Min(point1.y, point2.y) - radius;
        float castPadding = Mathf.Max(maxDistance, 0f);
        Vector3 origin =
            new Vector3((point1.x + point2.x) * 0.5f, capsuleTop + castPadding, (point1.z + point2.z) * 0.5f);
        float castDistance = (capsuleTop - capsuleBottom) + castPadding * 2f;
        if (referenceRootY.HasValue)
        {
            float referenceBottom = capsuleBottom + referenceRootY.Value - transform.position.y;
            origin.y = referenceBottom + castPadding;
            castDistance = castPadding * 2f;
            if (float.IsNaN(referenceBottom) || float.IsInfinity(referenceBottom) || float.IsNaN(capsuleBottom) ||
                float.IsInfinity(capsuleBottom) || float.IsNaN(radius) || float.IsInfinity(radius) || radius <= 0f ||
                float.IsNaN(origin.x) || float.IsInfinity(origin.x) || float.IsNaN(origin.z) ||
                float.IsInfinity(origin.z) || float.IsNaN(origin.y) || float.IsInfinity(origin.y) ||
                float.IsNaN(castDistance) || float.IsInfinity(castDistance))
                return false;
        }

        bool wasEnabled = capsule.enabled;
        capsule.enabled = false;

        bool didHit = Log.Raycast(origin, Vector3.down, out RaycastHit hit, castDistance, collisionMask,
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
        transform.position += Vector3.up * correction;
        velocity.y = groundStickVelocity;
        isGrounded = true;
        groundNormal = hit.normal;
        return true;
    }

    internal void SimulatePendingInput(float deltaTime)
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
        bool isSettled =
            isGrounded && velocity.sqrMagnitude < SettledVelocitySqrMagnitude && inputIsZero && !hasJumpRequest;

        if (!isSettled)
        {
            idleFramesSinceGroundCheck = 0;
            return false;
        }

        idleFramesSinceGroundCheck++;
        if (idleFramesSinceGroundCheck < IdleGroundRecheckIntervalFrames)
        {

            return true;
        }

        idleFramesSinceGroundCheck = 0;
        return false;
    }

    public void SetInput(float inputX, float inputY, bool jump)
    {
        SetInput(inputX, inputY, jump, false);
    }

    public void SetInput(float inputX, float inputY, bool jump, bool sprint)
    {
        currentInput = Vector2.ClampMagnitude(new Vector2(inputX, inputY), 1f);
        if (currentInput.sqrMagnitude > 0.0001f)
            lastNonZeroInput = currentInput.normalized;
        jumpRequested |= jump;
        sprintRequested = sprint;
    }

    private void Simulate(Vector2 input, bool jump, bool sprint, float deltaTime)
    {
        if (deltaTime <= 0f)
        {
            return;
        }

        bool wasGrounded = isGrounded;
        UpdateGrounded();
        bool shouldJump = ShouldStartJump(jump, deltaTime);
        JumpConsumed = shouldJump;
        UpdateVelocity(input, shouldJump, sprint, deltaTime);

        Vector3 movement = velocity * deltaTime;
        if (movement.sqrMagnitude > 0.000001f)
        {
            Vector3 movementStart = transform.position;
            Vector3 nextPosition = MoveWithCollision(movementStart, movement);
            transform.position = nextPosition;

            UpdateGrounded();
        }
        else if (wasGrounded && isGrounded && !shouldJump)
        {
        }
    }

    private void UpdateVelocity(Vector2 input, bool jump, bool sprint, float deltaTime)
    {
        Vector3 wishDirection = new Vector3(input.x, 0f, input.y);
        float targetMoveSpeed = sprint ? sprintSpeed : moveSpeed;
        Vector2 targetHorizontalVelocity = new Vector2(wishDirection.x, wishDirection.z) * targetMoveSpeed;
        float rate = targetHorizontalVelocity.sqrMagnitude > 0.0001f ? acceleration : deceleration;

        horizontalVelocity = Vector2.MoveTowards(horizontalVelocity, targetHorizontalVelocity, rate * deltaTime);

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
            else if (horizontalVelocity.sqrMagnitude > 0.0001f && Vector3.Angle(groundNormal, Vector3.up) > 0.1f)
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
        jumpBufferRemaining = jump ? jumpBufferTime : Mathf.Max(jumpBufferRemaining - deltaTime, 0f);
        coyoteTimeRemaining = isGrounded ? coyoteTime : Mathf.Max(coyoteTimeRemaining - deltaTime, 0f);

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

    private Vector3 MoveWithCollision(Vector3 position, Vector3 movement)
    {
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
            remaining = surfaceAngle <= maxSlopeAngle ? ProjectOnWalkableSlopePreservingHeading(leftover, hit.normal)
                                                      : Vector3.ProjectOnPlane(leftover, hit.normal);
        }

        return position;
    }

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

    private bool IsOverlappingGeometry()
    {
        GetCapsulePoints(transform.position, out Vector3 point1, out Vector3 point2, out float radius);

        bool wasEnabled = capsule.enabled;
        capsule.enabled = false;

        bool overlapping = Log.CheckCapsule(point1, point2, radius, collisionMask, QueryTriggerInteraction.Ignore);
        capsule.enabled = wasEnabled;

        return overlapping;
    }

    private bool CastCapsule(Vector3 position, Vector3 direction, float distance, out RaycastHit hit)
    {
        GetCapsulePoints(position, out Vector3 point1, out Vector3 point2, out float radius);

        bool wasEnabled = capsule.enabled;
        capsule.enabled = false;

        bool didHit = Log.CapsuleCast(point1, point2, radius, direction, out hit, distance, collisionMask,
                                      QueryTriggerInteraction.Ignore);
        capsule.enabled = wasEnabled;

        return didHit;
    }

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
