using UnityEngine;
using UnityEngine.InputSystem;

public class PlayerController : MonoBehaviour
{
    public static Vector2 inputVector;
    public static float isJumping;
    public static bool isSprinting;

    private Client _client;
    private bool _sprintToggled;
    private bool _autoRun;
    private Vector2 _rawMoveInput;
    private InputAction _sprintAction;

    // Start is called once before the first execution of Update after the MonoBehaviour is created
    /// <summary>
    /// Input System の Send Messages 互換コンポーネントとして存在しますが、開始時に保持すべき状態はありません。
    /// </summary>
    void Start()
    {
        ClientSettingsService.Instance?.ApplyInputBindings();
    }

    // Update is called once per frame
    /// <summary>
    /// 左クリック攻撃・LeftAlt 回避はアクションマップを介さず直接ポーリングし、押下フレームで要求を送信します。
    /// 移動・ジャンプ入力はコールバックで直接共有されるため、ここでは扱いません。
    /// </summary>
    void Update()
    {
        if (!IsInputOwner())
            return;

        ClientSettingsService settings = ClientSettingsService.Instance;
        bool autoRunEnabled = settings != null && settings.GetSettingValue(ClientSettingId.AutoRun) > 0f;
        bool toggleSprintEnabled = settings != null && settings.GetSettingValue(ClientSettingId.ToggleSprint) > 0f;
        if (!toggleSprintEnabled && _sprintToggled)
        {
            _sprintToggled = false;
            isSprinting = false;
        }

        // 押し続け方式はコールバックの取りこぼしに左右されないよう、バインド先コントロールの押下状態を毎フレーム直接読む。
        // InputAction.IsPressed() はバインド再解決（ApplyBindingOverride）で押したまま false に戻るため使わない。
        // 切替方式は押下エッジを OnSprint で扱う。
        if (_sprintAction == null && TryGetComponent(out PlayerInput playerInput) && playerInput.actions != null)
            _sprintAction = playerInput.actions.FindAction("Sprint", throwIfNotFound: false);
        if (_sprintAction != null)
            isSprinting = ResolvePolledSprintState(toggleSprintEnabled, IsAnyBoundControlPressed(_sprintAction), isSprinting);

        bool modalOpen = HudInputGate.IsModalOpen;
        Keyboard keyboard = Keyboard.current;
        Key autoRunKey = settings != null ? settings.GetBoundKey(ClientSettingId.AutoRunKey) : Key.None;
        if (!modalOpen && autoRunEnabled && keyboard != null && autoRunKey != Key.None && keyboard[autoRunKey].wasPressedThisFrame)
            _autoRun = !_autoRun;

        inputVector = ResolveAutoRunInput(_rawMoveInput, autoRunEnabled, _autoRun, modalOpen, out _autoRun);
        if (modalOpen)
            return;

        _client ??= FindFirstObjectByType<Client>();
        if (keyboard != null && keyboard.leftAltKey.wasPressedThisFrame)
            _client?.SendDodgeRequest(GetDodgeDirection());

        Mouse mouse = Mouse.current;
        if (mouse != null && mouse.leftButton.wasPressedThisFrame)
        {
            _client?.SendAttackRequest(GetAttackDirection());
            return;
        }

        // モバイル端末などマウスが無い環境では、オーバーレイの仮想 Gamepad を使う。
        // On-Screen Button が <Gamepad>/buttonWest (Attack)・buttonEast (Dodge) を駆動する。
        Gamepad gamepad = MobileGamepad();
        if (gamepad != null)
        {
            if (gamepad.buttonWest.wasPressedThisFrame)
                _client?.SendAttackRequest(GetAttackDirection());
            if (gamepad.buttonEast.wasPressedThisFrame)
                _client?.SendDodgeRequest(GetDodgeDirection());
        }
    }

    /// <summary>
    /// モバイル用オーバーレイ（MobileInputOverlay）が駆動する仮想 Gamepad を返します。
    /// マウスとキーボードが揃うデスクトップでは null（オーバーレイ無し）を返します。
    /// -touchOverlay 指定時はデスクトップでも仮想 Gamepad を返します。
    /// </summary>
    public static Gamepad MobileGamepad()
    {
        if (!MobileInputOverlay.ShouldCreate && Mouse.current != null && Keyboard.current != null)
            return null;
        return Gamepad.all.Count > 0 ? Gamepad.all[0] : null;
    }

    /// <summary>
    /// カメラの水平前方向を攻撃方向として採用し、カメラが未取得の場合は自身の水平前方向へフォールバックします。
    /// </summary>
    /// <returns>攻撃方向として使用するワールド空間ベクトル。</returns>
    private Vector3 GetAttackDirection()
    {
        ThirdPersonCamera camera = ThirdPersonCamera.Instance;
        if (camera != null)
            return camera.PlanarForward;

        Vector3 forward = transform.forward;
        forward.y = 0f;
        return forward.sqrMagnitude > 0.0001f ? forward.normalized : Vector3.forward;
    }

    /// <summary>移動入力のある場合はそのカメラ基準方向、なければ現在の前方へ回避します。</summary>
    private Vector3 GetDodgeDirection()
    {
        Vector2 input = inputVector;
        ThirdPersonCamera camera = ThirdPersonCamera.Instance;
        if (camera != null && input.sqrMagnitude > 0.0001f)
        {
            Vector3 direction = camera.PlanarRight * input.x + camera.PlanarForward * input.y;
            if (direction.sqrMagnitude > 0.0001f)
                return direction.normalized;
        }

        return GetAttackDirection();
    }

    /// <summary>
    /// Input System から受け取った二軸入力を、ネットワーク送信用の最新値として保持します。
    /// </summary>
    /// <param name="value">設定する値。</param>
    public void OnMove(InputValue value)
    {
        if (!IsInputOwner())
            return;

        _rawMoveInput = value.Get<Vector2>();
        inputVector = ResolveAutoRunInput(
            _rawMoveInput,
            ClientSettingsService.Instance != null && ClientSettingsService.Instance.GetSettingValue(ClientSettingId.AutoRun) > 0f,
            _autoRun,
            HudInputGate.IsModalOpen,
            out _autoRun);
    }

    /// <summary>
    /// ボタンの押下状態を、次の入力パケットで消費されるジャンプフラグへ変換します。
    /// </summary>
    /// <param name="value">設定する値。</param>
    public void OnJump(InputValue value)
    {
        if (!IsInputOwner())
            return;
        isJumping = value.isPressed ? 1f : 0f;
    }

    /// <summary>
    /// ダッシュアクションの押下状態を共有入力へ反映します。
    /// </summary>
    /// <param name="value">Input Systemから渡される入力値。</param>
    public void OnSprint(InputValue value)
    {
        if (!IsInputOwner())
            return;

        bool toggle = ClientSettingsService.Instance != null && ClientSettingsService.Instance.GetSettingValue(ClientSettingId.ToggleSprint) > 0f;
        isSprinting = ResolveSprintState(toggle, value.isPressed, _sprintToggled, out _sprintToggled);
    }

    /// <summary>
    /// ダッシュの押下状態から実際のダッシュ状態を決める、EditModeでも検証可能な純粋処理。
    /// Sprint アクションは Press(behavior=2) で押下・解放の両方が届くため、切替方式は押下時のみ反転し、解放では状態を保つ。
    /// </summary>
    public static bool ResolveSprintState(bool toggleMode, bool isPressed, bool toggled, out bool resolvedToggled)
    {
        resolvedToggled = toggleMode && isPressed ? !toggled : toggled;
        return toggleMode ? resolvedToggled : isPressed;
    }

    /// <summary>
    /// アクションに解決済みのコントロールのいずれかが押下点以上なら true を返します。
    /// デバイスの現在状態を読むため、アクションの内部状態のリセットに影響されません。
    /// </summary>
    public static bool IsAnyBoundControlPressed(InputAction action)
    {
        if (action == null)
            return false;

        var controls = action.controls;
        for (int i = 0; i < controls.Count; i++)
        {
            InputControl control = controls[i];
            if (control != null && control.device != null && control.device.enabled && control.IsPressed())
                return true;
        }

        return false;
    }

    /// <summary>
    /// 押し続け方式ではアクションの現在の押下状態をそのまま採用し、切替方式では現在の状態を保つ純粋処理。
    /// </summary>
    public static bool ResolvePolledSprintState(bool toggleMode, bool actionPressed, bool currentSprinting)
    {
        return toggleMode ? currentSprinting : actionPressed;
    }

    /// <summary>
    /// 設定の再適用時に、切替方式で保持していたダッシュだけを解除する純粋処理。
    /// 設定サービスは毎秒この処理を呼ぶため、押し続け方式で押下中のダッシュは解除しない。
    /// </summary>
    public static bool ResolveSprintAfterSettingsApply(bool toggleSprintEnabled, bool isSprinting, bool toggled, out bool resolvedToggled)
    {
        if (!toggleSprintEnabled && toggled)
        {
            resolvedToggled = false;
            return false;
        }

        resolvedToggled = toggled;
        return isSprinting;
    }

    private bool IsInputOwner()
    {
        _client ??= FindFirstObjectByType<Client>();
        if (_client == null)
            return true;
        if (!_client.HasLocalEntity)
            return false;
        return NetworkEntityManager.GetEntity(_client.LocalEntityId) == gameObject;
    }

    /// <summary>設定変更時に保持型入力を安全に解除する。</summary>
    public void ApplyControlSettings(bool toggleSprintEnabled, bool autoRunEnabled)
    {
        isSprinting = ResolveSprintAfterSettingsApply(toggleSprintEnabled, isSprinting, _sprintToggled, out _sprintToggled);
        if (!autoRunEnabled)
            _autoRun = false;
        inputVector = ResolveAutoRunInput(_rawMoveInput, autoRunEnabled, _autoRun, HudInputGate.IsModalOpen, out _autoRun);
    }

    /// <summary>生の移動入力へ自動前進を合成する、EditModeでも検証可能な純粋処理。</summary>
    public static Vector2 ResolveAutoRunInput(Vector2 rawInput, bool featureEnabled, bool autoRunActive, bool modalOpen, out bool resolvedAutoRunActive)
    {
        resolvedAutoRunActive = featureEnabled && autoRunActive && !modalOpen && rawInput.y >= -0.01f;
        if (modalOpen)
            return Vector2.zero;

        Vector2 resolved = Vector2.ClampMagnitude(rawInput, 1f);
        if (resolvedAutoRunActive && resolved.y <= 0f)
            resolved.y = 1f;
        return Vector2.ClampMagnitude(resolved, 1f);
    }

}
