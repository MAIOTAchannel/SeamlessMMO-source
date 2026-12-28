using UnityEngine;

/// <summary>
/// アバタープレビュー用の専用レイヤー隔離・カメラ計算・ローカル実体解決をまとめた純粋ヘルパー。
/// </summary>
public static class FrostAvatarPreviewHelpers
{
    /// <summary>通常のワールドカメラが描画しない、プレビュー専用レイヤー。</summary>
    public const int PreviewLayer = 31;

    /// <summary>キャラクター全身用の縦長 RenderTexture 幅。</summary>
    public const int PreviewTextureWidth = 384;

    /// <summary>キャラクター全身用の縦長 RenderTexture 高さ。</summary>
    public const int PreviewTextureHeight = 512;

    /// <summary>プレビュー描画領域に使う標準縦横比。</summary>
    public const float PreviewAspectRatio = (float)PreviewTextureWidth / PreviewTextureHeight;

    /// <summary>専用ライトの強さ。ワールド照明より明るくしすぎない。</summary>
    public const float PreviewLightIntensity = 0.7f;

    /// <summary>プレビューカメラの標準視野角。</summary>
    public const float PreviewDefaultFieldOfView = 30f;

    /// <summary>ホイールズームで許容する最も寄った視野角。</summary>
    public const float PreviewMinimumFieldOfView = 20f;

    /// <summary>ホイールズームで許容する最も引いた視野角。</summary>
    public const float PreviewMaximumFieldOfView = 42f;

    /// <summary>ホイール 1 方向入力あたりの視野角変化。</summary>
    public const float PreviewZoomDegreesPerScrollUnit = 2.5f;

    /// <summary>全身をステージいっぱいに見栄えよく収めるフレーミング距離の倍率。</summary>
    public const float PreviewFramingPadding = 1.0f;

    private static readonly int SpeedHash = Animator.StringToHash("Speed");
    private static readonly int GroundedHash = Animator.StringToHash("Grounded");
    private static readonly int VerticalSpeedHash = Animator.StringToHash("VerticalSpeed");

    /// <summary>基準姿勢へ水平ヨー角を重ねる。</summary>
    public static Quaternion CalculatePreviewRotation(Quaternion baseLocalRotation, float yawDegrees)
        => Quaternion.Euler(0f, yawDegrees, 0f) * baseLocalRotation;

    /// <summary>
    /// ホイール方向から、範囲内に収まるプレビュー専用カメラの視野角を求める。
    /// マウスホイールとトラックパッドで delta の大きさが異なるため符号だけを使う。
    /// </summary>
    public static float CalculatePreviewFieldOfView(float currentFieldOfView, float verticalScrollDelta)
        => Mathf.Clamp(
            currentFieldOfView - Mathf.Sign(verticalScrollDelta) * PreviewZoomDegreesPerScrollUnit,
            PreviewMinimumFieldOfView,
            PreviewMaximumFieldOfView);

    /// <summary>
    /// キャラクター全身を収める基準距離を求める。保存済みのズーム FOV ではなく標準 FOV を基準にする。
    /// </summary>
    public static float CalculatePreviewFramingDistance(float visualExtent)
    {
        float extent = Mathf.Max(visualExtent, 0.5f);
        return extent / Mathf.Tan(PreviewDefaultFieldOfView * 0.5f * Mathf.Deg2Rad) * PreviewFramingPadding;
    }

    /// <summary>
    /// エンティティの子から visual root を解決する。Animator が無いオフライン用の
    /// procedural avatar では、最初の Renderer を含む entity 直下の子を使う。
    /// </summary>
    public static Transform FindVisualRoot(GameObject entity)
    {
        if (entity == null)
            return null;

        Animator animator = entity.GetComponentInChildren<Animator>(true);
        Transform visualLeaf = animator != null ? animator.transform : null;
        if (visualLeaf == null)
        {
            Renderer renderer = entity.GetComponentInChildren<Renderer>(true);
            visualLeaf = renderer != null ? renderer.transform : null;
        }

        if (visualLeaf == null)
            return null;

        Transform visualRoot = visualLeaf;
        while (visualRoot.parent != null && visualRoot.parent != entity.transform)
            visualRoot = visualRoot.parent;

        return visualRoot;
    }

    /// <summary>
    /// 通常接続では Client のローカルエンティティを使う。未接続時はオフラインデバッグ実体をフォールバックにする。
    /// </summary>
    public static GameObject ResolvePreviewSource(out int sourceIdentity)
    {
        Client client = Object.FindFirstObjectByType<Client>();
        if (client != null)
        {
            if (client.HasLocalEntity)
            {
                GameObject networkEntity = NetworkEntityManager.GetEntity(client.LocalEntityId);
                if (networkEntity != null)
                {
                    sourceIdentity = client.LocalEntityId;
                    return networkEntity;
                }
            }

            if (client.HasLocalEntity || !string.IsNullOrEmpty(client.SessionId))
            {
                sourceIdentity = -1;
                return null;
            }
        }

        MonoBehaviour[] behaviours = Object.FindObjectsByType<MonoBehaviour>(
            FindObjectsInactive.Exclude,
            FindObjectsSortMode.None);
        for (int index = 0; index < behaviours.Length; index++)
        {
            MonoBehaviour behaviour = behaviours[index];
            if (behaviour == null)
                continue;

            string typeName = behaviour.GetType().Name;
            if (typeName != "OfflineDebugPlayerController" &&
                typeName != "ProceduralLocomotionAnimator")
            {
                continue;
            }

            if (behaviour.gameObject.name != "Offline Debug Player")
                continue;

            sourceIdentity = behaviour.gameObject.GetInstanceID();
            return behaviour.gameObject;
        }

        sourceIdentity = -1;
        return null;
    }

    /// <summary>
    /// プレビュー複製物を専用レイヤーへ隔離し、物理・音声・任意の MonoBehaviour を停止する。
    /// Animator と Renderer は外見表示のため残す。
    /// </summary>
    public static void PrepareVisualCloneForPreview(GameObject visual)
    {
        if (visual == null)
            return;

        foreach (Transform child in visual.GetComponentsInChildren<Transform>(true))
            child.gameObject.layer = PreviewLayer;

        foreach (Collider collider in visual.GetComponentsInChildren<Collider>(true))
            collider.enabled = false;

        foreach (CharacterController controller in visual.GetComponentsInChildren<CharacterController>(true))
            controller.enabled = false;

        foreach (Rigidbody body in visual.GetComponentsInChildren<Rigidbody>(true))
        {
            body.detectCollisions = false;
            body.isKinematic = true;
        }

        foreach (AudioSource audioSource in visual.GetComponentsInChildren<AudioSource>(true))
            audioSource.enabled = false;

        foreach (MonoBehaviour behaviour in visual.GetComponentsInChildren<MonoBehaviour>(true))
            behaviour.enabled = false;

        foreach (Animator animator in visual.GetComponentsInChildren<Animator>(true))
            NormalizePreviewAnimator(animator);
    }

    /// <summary>
    /// プレビュー用 Animator を接地・静止状態へ正規化する。
    /// </summary>
    public static void NormalizePreviewAnimator(Animator animator)
    {
        if (animator == null)
            return;

        animator.applyRootMotion = false;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        animator.enabled = true;

        if (animator.runtimeAnimatorController == null)
            return;

        animator.Rebind();
        animator.SetBool(GroundedHash, true);
        animator.SetFloat(SpeedHash, 0f);
        animator.SetFloat(VerticalSpeedHash, 0f);
        animator.Update(0f);
    }
}
