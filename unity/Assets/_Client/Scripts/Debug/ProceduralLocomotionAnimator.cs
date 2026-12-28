#if UNITY_EDITOR || (!UNITY_SERVER && DEVELOPMENT_BUILD)
using System.Collections.Generic;
using UnityEngine;

public sealed class ProceduralLocomotionAnimator : MonoBehaviour
{
    private const float MaxMoveSpeed = 10f;
    private const float AvatarFootDepth = 1.16f;

    [SerializeField, Min(0.5f)] private float avatarScale = 1.15f;
    [SerializeField] private float speedSmoothingTime = 0.12f;
    [SerializeField] private float turnSharpness = 12f;
    [SerializeField] private float poseSharpness = 14f;
    [SerializeField] private float strideRate = 1.65f;
    [SerializeField] private float maxLimbSwing = 38f;
    [SerializeField] private float maxForwardLean = 8f;
    [SerializeField] private float maxSideLean = 7f;
    [SerializeField] private float bobHeight = 0.055f;

    private readonly List<Material> _materials = new();
    private PlayerMovement _movement;
    private Transform _yawRoot;
    private Transform _motionRoot;
    private Transform _leftArm;
    private Transform _rightArm;
    private Transform _leftLeg;
    private Transform _rightLeg;
    private Vector3 _lastPosition;
    private float _smoothedSpeed;
    private float _speedVelocity;
    private float _stridePhase;

    public static ProceduralLocomotionAnimator Install(GameObject player)
    {
        ProceduralLocomotionAnimator animator = player.GetComponent<ProceduralLocomotionAnimator>();
        if (animator != null)
        {
            return animator;
        }

        if (player.GetComponentInChildren<SkinnedMeshRenderer>(true) != null ||
            player.GetComponentInChildren<Animator>(true) != null)
        {
            return null;
        }

        Renderer rootRenderer = player.GetComponent<Renderer>();
        if (rootRenderer != null)
        {
            rootRenderer.enabled = false;
        }

        animator = player.AddComponent<ProceduralLocomotionAnimator>();
        animator.BuildAvatar();
        return animator;
    }

    private void Awake()
    {
        _movement = GetComponent<PlayerMovement>();
        _lastPosition = transform.position;
    }

    private void OnEnable()
    {
        _lastPosition = transform.position;
    }

    /// <summary>座標 frame 切替を通常移動として扱わず、姿勢計算の前フレーム位置も移す。</summary>
    public void ApplyCoordinateTranslation(Vector3 translation)
    {
        _lastPosition += translation;
    }

    private void LateUpdate()
    {
        if (_yawRoot == null || Time.deltaTime <= 0f)
        {
            return;
        }

        Vector3 frameVelocity = (transform.position - _lastPosition) / Time.deltaTime;
        _lastPosition = transform.position;

        Vector3 planarVelocity = new(frameVelocity.x, 0f, frameVelocity.z);
        float targetSpeed = planarVelocity.magnitude;
        _smoothedSpeed = Mathf.SmoothDamp(
            _smoothedSpeed,
            targetSpeed,
            ref _speedVelocity,
            speedSmoothingTime,
            Mathf.Infinity,
            Time.deltaTime);

        float speed01 = Mathf.Clamp01(_smoothedSpeed / MaxMoveSpeed);
        float turnBlend = 1f - Mathf.Exp(-turnSharpness * Time.deltaTime);
        if (planarVelocity.sqrMagnitude > 0.0025f)
        {
            Quaternion desiredRotation = Quaternion.LookRotation(planarVelocity.normalized, Vector3.up);
            _yawRoot.rotation = Quaternion.Slerp(_yawRoot.rotation, desiredRotation, turnBlend);
        }

        bool grounded = _movement == null || _movement.IsGrounded;
        if (grounded)
        {
            _stridePhase += _smoothedSpeed * strideRate * Time.deltaTime;
        }

        float poseBlend = 1f - Mathf.Exp(-poseSharpness * Time.deltaTime);
        AnimateBody(planarVelocity, speed01, grounded, poseBlend);
        AnimateLimbs(speed01, grounded, poseBlend);
    }

    private void AnimateBody(Vector3 planarVelocity, float speed01, bool grounded, float blend)
    {
        Vector3 localVelocity = _yawRoot.InverseTransformDirection(planarVelocity);
        float forwardLean = Mathf.Clamp(localVelocity.z / MaxMoveSpeed, -1f, 1f) * maxForwardLean;
        float sideLean = Mathf.Clamp(-localVelocity.x / MaxMoveSpeed, -1f, 1f) * maxSideLean;
        Quaternion targetLean = Quaternion.Euler(forwardLean, 0f, sideLean);
        _motionRoot.localRotation = Quaternion.Slerp(_motionRoot.localRotation, targetLean, blend);

        float bob = grounded ? (Mathf.Cos(_stridePhase * 2f) - 1f) * bobHeight * speed01 : 0f;
        _motionRoot.localPosition = Vector3.Lerp(_motionRoot.localPosition, new Vector3(0f, bob, 0f), blend);
    }

    private void AnimateLimbs(float speed01, bool grounded, float blend)
    {
        float swing = grounded ? Mathf.Sin(_stridePhase) * maxLimbSwing * speed01 : 0f;
        float leftLegAngle = grounded ? swing : -18f;
        float rightLegAngle = grounded ? -swing : 28f;
        float leftArmAngle = grounded ? -swing * 0.8f : -28f;
        float rightArmAngle = grounded ? swing * 0.8f : -28f;

        SetLocalPose(_leftLeg, Quaternion.Euler(leftLegAngle, 0f, 0f), blend);
        SetLocalPose(_rightLeg, Quaternion.Euler(rightLegAngle, 0f, 0f), blend);
        SetLocalPose(_leftArm, Quaternion.Euler(leftArmAngle, 0f, 0f), blend);
        SetLocalPose(_rightArm, Quaternion.Euler(rightArmAngle, 0f, 0f), blend);
    }

    private static void SetLocalPose(Transform target, Quaternion rotation, float blend)
    {
        target.localRotation = Quaternion.Slerp(target.localRotation, rotation, blend);
    }

    private void BuildAvatar()
    {
        Material bodyMaterial = CreateMaterial(new Color(0.08f, 0.35f, 0.85f));
        Material accentMaterial = CreateMaterial(new Color(0.03f, 0.08f, 0.16f));
        Material skinMaterial = CreateMaterial(new Color(0.88f, 0.62f, 0.42f));

        _yawRoot = CreateNode("Avatar Yaw", transform).transform;
        _yawRoot.localScale = Vector3.one * avatarScale;
        _yawRoot.localPosition = Vector3.up * (AvatarFootDepth * avatarScale - 1f);
        _motionRoot = CreateNode("Avatar Motion", _yawRoot).transform;

        CreatePart("Torso", PrimitiveType.Capsule, _motionRoot, new Vector3(0f, 0.35f, 0f), new Vector3(0.48f, 0.58f, 0.32f), bodyMaterial);
        CreatePart("Hips", PrimitiveType.Cube, _motionRoot, new Vector3(0f, -0.28f, 0f), new Vector3(0.64f, 0.22f, 0.38f), accentMaterial);
        CreatePart("Head", PrimitiveType.Sphere, _motionRoot, new Vector3(0f, 1.06f, 0f), Vector3.one * 0.42f, skinMaterial);

        _leftArm = CreateLimb("Left Arm", _motionRoot, new Vector3(-0.48f, 0.72f, 0f), 0.62f, 0.15f, bodyMaterial);
        _rightArm = CreateLimb("Right Arm", _motionRoot, new Vector3(0.48f, 0.72f, 0f), 0.62f, 0.15f, bodyMaterial);
        _leftLeg = CreateLimb("Left Leg", _motionRoot, new Vector3(-0.2f, -0.34f, 0f), 0.82f, 0.19f, accentMaterial);
        _rightLeg = CreateLimb("Right Leg", _motionRoot, new Vector3(0.2f, -0.34f, 0f), 0.82f, 0.19f, accentMaterial);
    }

    private Transform CreateLimb(string name, Transform parent, Vector3 pivotPosition, float length, float width, Material material)
    {
        Transform pivot = CreateNode(name, parent).transform;
        pivot.localPosition = pivotPosition;
        CreatePart(
            $"{name} Mesh",
            PrimitiveType.Capsule,
            pivot,
            new Vector3(0f, -length * 0.5f, 0f),
            new Vector3(width, length * 0.5f, width),
            material);
        return pivot;
    }

    private static GameObject CreateNode(string name, Transform parent)
    {
        GameObject node = new(name);
        node.transform.SetParent(parent, false);
        return node;
    }

    private static void CreatePart(
        string name,
        PrimitiveType primitiveType,
        Transform parent,
        Vector3 localPosition,
        Vector3 localScale,
        Material material)
    {
        GameObject part = GameObject.CreatePrimitive(primitiveType);
        part.name = name;
        part.transform.SetParent(parent, false);
        part.transform.localPosition = localPosition;
        part.transform.localScale = localScale;

        if (part.TryGetComponent(out Collider collider))
        {
            collider.enabled = false;
            DestroyRuntimeObject(collider);
        }

        part.GetComponent<Renderer>().sharedMaterial = material;
    }

    private Material CreateMaterial(Color color)
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
        Material material = new(shader)
        {
            color = color,
        };

        if (material.HasProperty("_BaseColor"))
        {
            material.SetColor("_BaseColor", color);
        }

        _materials.Add(material);
        return material;
    }

    private void OnDestroy()
    {
        foreach (Material material in _materials)
        {
            if (material != null)
            {
                DestroyRuntimeObject(material);
            }
        }
    }

    private static void DestroyRuntimeObject(Object target)
    {
        if (Application.isPlaying)
        {
            Destroy(target);
        }
        else
        {
            DestroyImmediate(target);
        }
    }
}
#endif
