using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// アクションMMORPG向けの3人称オービットカメラ。
/// ターゲット（自分のプレイヤー）の周囲を yaw/pitch/distance で球面追従し、
/// マウスで回転・ズーム、壁にめり込まないよう SphereCast で手前に引き込む。
/// owner のプレイヤーがスポーンした時のみ <see cref="SetTarget"/> でバインドされる。
/// </summary>
[RequireComponent(typeof(Camera))]
public class ThirdPersonCamera : MonoBehaviour
{
    /// <summary>カメラ回転の操作スタイル。</summary>
    public enum RotateMode
    {
        /// <summary>常時マウスで回転（カーソルロック）。アクション型の操作感。</summary>
        AlwaysRotate,
        /// <summary>右クリック押下中のみ回転。従来MMO型の操作感。</summary>
        HoldRightMouse,
    }

    // シーン内に1つだけ存在する想定の簡易シングルトン。
    public static ThirdPersonCamera Instance { get; private set; }

    [Header("Target")]
    [Tooltip("追従対象。owner プレイヤーのスポーン時に SetTarget で設定される。")]
    [SerializeField] private Transform target;
    [Tooltip("注視点の高さオフセット（肩〜頭あたり）。")]
    [SerializeField] private float pivotHeight = 0.65f;
    [Tooltip("注視点の左右オフセット。0で中央、正で右肩寄り。")]
    [SerializeField] private float pivotSideOffset = 0f;

    [Header("Distance / Zoom")]
    [SerializeField] private float distance = 5f;
    [SerializeField] private float minDistance = 1.5f;
    [SerializeField] private float maxDistance = 6f;
    [SerializeField] private float zoomSpeed = 1.0f;

    [Header("Rotation")]
    [SerializeField] private RotateMode rotateMode = RotateMode.AlwaysRotate;
    [SerializeField] private float yawSpeed = 0.18f;
    [SerializeField] private float pitchSpeed = 0.12f;
    [Tooltip("モバイル用の視点スティック最大偏向時の回転速度 (deg/sec)。")]
    [SerializeField] private float lookStickYawSpeed = 200f;
    [Tooltip("モバイル用の視点スティック最大偏向時の俯仰速度 (deg/sec)。")]
    [SerializeField] private float lookStickPitchSpeed = 120f;
    [SerializeField] private float minPitch = -30f;
    [SerializeField] private float maxPitch = 75f;
    [Tooltip("初期 pitch（見下ろし角）。")]
    [SerializeField] private float initialPitch = 20f;

    [Header("Player Settings")]
    [Tooltip("設定画面の感度倍率。Inspector の yaw / pitch 速度を基準にする。")]
    [SerializeField] private float settingsSensitivity = 1f;
    [SerializeField] private bool invertVertical;

    [Header("Smoothing")]
    [Tooltip("注視点追従のスムージング時間。0でスナップ。")]
    [SerializeField] private float followDamping = 0.05f;

    [Header("Collision")]
    [SerializeField] private LayerMask collisionMask = ~0;
    [SerializeField] private float collisionRadius = 0.25f;
    [Tooltip("壁から離す余裕。")]
    [SerializeField] private float collisionBuffer = 0.15f;
    [Tooltip("引き込み後の戻り（距離回復）速度。")]
    [SerializeField] private float collisionRecoverSpeed = 8f;
    private bool collisionEnabled = true;
    private bool screenShakeEnabled = true;
    private float shakeStrength;

    private float yaw;
    private float pitch;
    private float currentDistance;
    private Vector3 pivotVelocity;
    private Vector3 smoothedPivot;
    private bool pivotInitialized;
    // 衝突判定で自分自身に当たらないよう、ターゲットのコライダーをキャッシュしておく。
    private Collider[] targetColliders = System.Array.Empty<Collider>();

    /// <summary>
    /// シーン内で有効なカメラ制御を 1 つに制限し、初期ピッチと追従距離を Inspector 設定から確定します。
    /// </summary>
    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;

        pitch = initialPitch;
        currentDistance = distance;
        ClientSettingsService.Instance?.ApplyCamera(this);
    }

    /// <summary>
    /// 自身が共有インスタンスだった場合だけ参照を解除し、操作不能を避けるためカーソルを解放します。
    /// </summary>
    private void OnDestroy()
    {
        if (Instance == this)
        {
            Instance = null;
            // カーソル状態を元に戻しておく。
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }

    /// <summary>追従対象を設定する（owner プレイヤーのスポーン時に呼ばれる）。</summary>
    public void SetTarget(Transform t)
    {
        target = t;
        pivotInitialized = false;
        // 壁判定で自分自身に当たらないよう、ターゲット配下のコライダーを取得しておく。
        targetColliders = t != null
            ? t.GetComponentsInChildren<Collider>(true)
            : System.Array.Empty<Collider>();
    }

    /// <summary>追従対象を解除する（owner の despawn 時など）。</summary>
    public void ClearTarget()
    {
        target = null;
        targetColliders = System.Array.Empty<Collider>();
    }

    /// <summary>座標 frame 切替時に transform と別に保持する平滑化 pivot も同じ差分へ移す。</summary>
    public void ApplyCoordinateTranslation(Vector3 translation)
    {
        if (translation == Vector3.zero)
            return;

        smoothedPivot += translation;
    }

    /// <summary>
    /// 設定画面からカメラ操作感と視野角を即時変更する。感度は Inspector の基本速度へ倍率として掛けるため、
    /// マップ・キャラクターごとに調整済みの基本値を壊さない。
    /// </summary>
    public void ApplySettings(float sensitivity, bool invertY, RotateMode mode, float fieldOfView)
    {
        settingsSensitivity = Mathf.Clamp(sensitivity, ClientMenuSettings.MinCameraSensitivity, ClientMenuSettings.MaxCameraSensitivity);
        invertVertical = invertY;
        rotateMode = mode;

        Camera cameraComponent = GetComponent<Camera>();
        if (cameraComponent != null)
            cameraComponent.fieldOfView = Mathf.Clamp(fieldOfView, ClientMenuSettings.MinFieldOfView, ClientMenuSettings.MaxFieldOfView);
    }

    /// <summary>設定画面から距離・肩位置・追従と衝突判定を安全な既存範囲へ反映する。</summary>
    public void ApplyPresentationSettings(float requestedDistance, float shoulderOffset, float requestedDamping, bool enableCollision, bool reduceMotion, bool enableScreenShake)
    {
        distance = Mathf.Clamp(requestedDistance, minDistance, maxDistance);
        pivotSideOffset = Mathf.Clamp(shoulderOffset, -1f, 1f);
        float clampedDamping = Mathf.Clamp(requestedDamping, 0f, 0.5f);
        followDamping = reduceMotion ? Mathf.Max(clampedDamping, 0.2f) : clampedDamping;
        collisionEnabled = enableCollision;
        screenShakeEnabled = enableScreenShake && !reduceMotion;
    }

    /// <summary>演出から安全に呼べる一時的なカメラ揺れを追加する。</summary>
    public void AddShake(float strength) { if (screenShakeEnabled) shakeStrength = Mathf.Max(shakeStrength, Mathf.Max(0f, strength)); }

    /// <summary>yaw のみから求めた水平面の前方ベクトル。移動のカメラ基準化に使う。</summary>
    public Vector3 PlanarForward
    {
        get
        {
            float rad = yaw * Mathf.Deg2Rad;
            return new Vector3(Mathf.Sin(rad), 0f, Mathf.Cos(rad));
        }
    }

    /// <summary>yaw のみから求めた水平面の右方向ベクトル。</summary>
    public Vector3 PlanarRight
    {
        get
        {
            Vector3 f = PlanarForward;
            return new Vector3(f.z, 0f, -f.x);
        }
    }

    /// <summary>
    /// プレイヤー移動後の注視点を平滑化し、入力回転・ズーム・壁衝突を反映した最終カメラ姿勢を決定します。
    /// </summary>
    private void LateUpdate()
    {
        if (target == null)
        {
            return;
        }

        bool rotating = UpdateCursorAndRotationGate();
        ReadMouseInput(rotating);

        // 注視点（pivot）を算出してスムージング。
        Vector3 desiredPivot = target.position
            + Vector3.up * pivotHeight
            + PlanarRight * pivotSideOffset;

        if (!pivotInitialized)
        {
            smoothedPivot = desiredPivot;
            pivotVelocity = Vector3.zero;
            pivotInitialized = true;
        }
        else if (followDamping > 0f)
        {
            smoothedPivot = Vector3.SmoothDamp(smoothedPivot, desiredPivot, ref pivotVelocity, followDamping);
        }
        else
        {
            smoothedPivot = desiredPivot;
        }

        // yaw/pitch から希望カメラ位置を求める。
        Quaternion rotation = Quaternion.Euler(pitch, yaw, 0f);
        Vector3 backDir = rotation * Vector3.back;
        Vector3 desiredCameraPos = smoothedPivot + backDir * distance;

        // 壁との衝突回避：pivot から希望位置へ SphereCast し、当たれば手前に寄せる。
        // キャスト中は自分自身のコライダーを無効化して誤検知を防ぐ。
        float targetDistance = distance;
        bool blocked = false;
        RaycastHit hit = default;
        if (collisionEnabled)
        {
            SetTargetCollidersEnabled(false);
            blocked = Physics.SphereCast(smoothedPivot, collisionRadius, backDir, out hit,
                distance, collisionMask, QueryTriggerInteraction.Ignore);
            SetTargetCollidersEnabled(true);
        }
        if (blocked)
        {
            targetDistance = Mathf.Max(minDistance, hit.distance - collisionBuffer);
        }

        // 引き込みは即時、戻りはスムーズに。
        if (targetDistance < currentDistance)
        {
            currentDistance = targetDistance;
        }
        else
        {
            currentDistance = Mathf.MoveTowards(currentDistance, targetDistance, collisionRecoverSpeed * Time.deltaTime);
        }

        Vector3 finalPos = smoothedPivot + backDir * currentDistance;
        if (shakeStrength > 0.001f)
        {
            finalPos += UnityEngine.Random.insideUnitSphere * shakeStrength;
            shakeStrength = Mathf.MoveTowards(shakeStrength, 0f, Time.deltaTime * 2f);
        }
        transform.position = finalPos;
        transform.rotation = rotation;
    }

    /// <summary>
    /// 操作モードに応じてカーソルのロック状態を更新し、今フレーム回転入力を受け付けるか返す。
    /// </summary>
    private bool UpdateCursorAndRotationGate()
    {
        Mouse mouse = Mouse.current;
        Keyboard keyboard = Keyboard.current;

        // HUD のパネルが開いている間はクリックさせたいので、常にカーソルを解放する。
        // AlwaysRotate ではカーソルが画面中央へロックされたままになり、
        // Alt を押し続けないと HUD を一切クリックできなくなるため。
        if (HudInputGate.WantsPointer)
        {
            SetCursorLocked(false);
            return false;
        }

        if (rotateMode == RotateMode.HoldRightMouse)
        {
            // マウスが無い環境（モバイル）では右ボタン相当がないため AlwaysRotate 扱いで回転を許可する。
            if (Mouse.current == null)
            {
                SetCursorLocked(false);
                return true;
            }
            bool held = mouse != null && mouse.rightButton.isPressed;
            SetCursorLocked(held);
            return held;
        }

        // AlwaysRotate：Alt 押下中は一時的にカーソル解放して UI 操作などを許可。
        bool freeLook = keyboard != null
            && (keyboard.leftAltKey.isPressed || keyboard.rightAltKey.isPressed);
        bool rotating = !freeLook;
        SetCursorLocked(rotating);
        return rotating;
    }

    /// <summary>壁判定中だけターゲット自身のコライダーを切り替える。</summary>
    private void SetTargetCollidersEnabled(bool enabled)
    {
        for (int i = 0; i < targetColliders.Length; i++)
        {
            Collider c = targetColliders[i];
            if (c != null)
            {
                c.enabled = enabled;
            }
        }
    }

    /// <summary>
    /// 回転操作中だけカーソルを画面中央へ拘束し、UI 操作時は表示状態へ戻します。
    /// </summary>
    /// <param name="locked">locked。</param>
    private void SetCursorLocked(bool locked)
    {
        Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !locked;
    }

    /// <summary>
    /// 回転が許可されたフレームだけ yaw/pitch を更新し、ポインター要求がない時だけスクロールから追従距離を変更します。
    /// </summary>
    /// <param name="rotating">rotating。</param>
    private void ReadMouseInput(bool rotating)
    {
        Mouse mouse = Mouse.current;
        if (mouse == null)
        {
            // モバイル端末などマウスが無い環境では、オーバーレイの仮想 Gamepad rightStick で視点を回す。
            Gamepad gamepad = PlayerController.MobileGamepad();
            if (rotating && gamepad != null)
            {
                Vector2 stick = gamepad.rightStick.ReadValue();
                if (stick.sqrMagnitude > 0.0001f)
                {
                    yaw += stick.x * lookStickYawSpeed * settingsSensitivity * Time.deltaTime;
                    float verticalDirection = invertVertical ? 1f : -1f;
                    pitch += stick.y * lookStickPitchSpeed * settingsSensitivity * verticalDirection * Time.deltaTime;
                    pitch = Mathf.Clamp(pitch, minPitch, maxPitch);
                }
            }
            return;
        }

        if (rotating)
        {
            Vector2 delta = mouse.delta.ReadValue();
            yaw += delta.x * yawSpeed * settingsSensitivity;
            float verticalDirection = invertVertical ? 1f : -1f;
            pitch += delta.y * pitchSpeed * settingsSensitivity * verticalDirection;
            pitch = Mathf.Clamp(pitch, minPitch, maxPitch);
        }

        distance = ResolveZoomDistance(
            distance,
            mouse.scroll.ReadValue().y,
            zoomSpeed,
            minDistance,
            maxDistance,
            HudInputGate.WantsPointer || HudInputGate.IsModalOpen);
    }

    /// <summary>
    /// スクロールによるズームを解決する。メニューやクリック可能 HUD がポインターを要求している間は
    /// ワールドカメラへ入力を流さず、ScrollRect 等の UI 操作だけに使う。
    /// </summary>
    public static float ResolveZoomDistance(
        float currentDistance,
        float scroll,
        float zoomSpeed,
        float minDistance,
        float maxDistance,
        bool isPointerInputBlocked)
    {
        if (isPointerInputBlocked || Mathf.Abs(scroll) <= 0.01f)
            return currentDistance;

        // scroll は環境差が大きいため、量ではなく符号だけを扱う。
        return Mathf.Clamp(
            currentDistance - Mathf.Sign(scroll) * zoomSpeed,
            minDistance,
            maxDistance);
    }
}
