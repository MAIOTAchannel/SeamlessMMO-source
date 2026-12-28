#if UNITY_EDITOR || (!UNITY_SERVER && DEVELOPMENT_BUILD)
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

[RequireComponent(typeof(PlayerMovement))]
public sealed class OfflineDebugPlayerController : MonoBehaviour
{
    [SerializeField, Range(0.1f, 1f)] private float walkSpeedScale = 0.45f;
    [SerializeField] private float _fallThresholdY = PlayerFallRecovery.DefaultFallThresholdY;

    private PlayerMovement _movement;
    private Vector3 _spawnPosition;

    private void Awake()
    {
        _spawnPosition = transform.position;
        _movement = GetComponent<PlayerMovement>();
        _movement.enabled = false;
        _movement.SetSimulationPaused(false);
    }

    public void Initialize(Vector3 spawnPosition, float fallThresholdY)
    {
        _spawnPosition = spawnPosition;
        _fallThresholdY = fallThresholdY;
    }

    private void Update()
    {
        if (_movement == null)
        {
            return;
        }

        // 統合メニューを操作している間は、キーボード・ゲームパッドの入力をローカル移動へ渡さない。
        // フォールリカバリーだけは入力とは無関係の安全処理なので、下で引き続き実行する。
        if (!ShouldProcessGameplayInput(HudInputGate.IsModalOpen))
        {
            PlayerFallRecovery.TryRecover(_movement, _spawnPosition, _fallThresholdY);
            return;
        }

        if (Time.deltaTime > 0f)
        {
            Vector2 input = ReadMoveInput();
            bool sprint = IsSprinting();
            if (!sprint && IsWalking())
            {
                input *= walkSpeedScale;
            }

            Vector2 worldInput = ToCameraRelativeInput(input);
            _movement.Move(worldInput.x, worldInput.y, JumpPressed(), sprint, Time.deltaTime);
        }

        if (PlayerFallRecovery.TryRecover(_movement, _spawnPosition, _fallThresholdY))
        {
            return;
        }
    }

    /// <summary>モーダルを開いている間は、開発用ローカル操作もゲームプレイ入力として無効化する。</summary>
    public static bool ShouldProcessGameplayInput(bool isModalOpen) => !isModalOpen;

    private static Vector2 ReadMoveInput()
    {
        Vector2 keyboardInput = Vector2.zero;
        Keyboard keyboard = Keyboard.current;
        if (keyboard != null)
        {
            keyboardInput.x = ReadAxis(keyboard.aKey, keyboard.leftArrowKey, keyboard.dKey, keyboard.rightArrowKey);
            keyboardInput.y = ReadAxis(keyboard.sKey, keyboard.downArrowKey, keyboard.wKey, keyboard.upArrowKey);
        }

        Vector2 gamepadInput = Gamepad.current?.leftStick.ReadValue() ?? Vector2.zero;
        Vector2 input = gamepadInput.sqrMagnitude > keyboardInput.sqrMagnitude ? gamepadInput : keyboardInput;
        return Vector2.ClampMagnitude(input, 1f);
    }

    private static float ReadAxis(KeyControl negativePrimary, KeyControl negativeAlternate, KeyControl positivePrimary, KeyControl positiveAlternate)
    {
        float negative = negativePrimary.isPressed || negativeAlternate.isPressed ? 1f : 0f;
        float positive = positivePrimary.isPressed || positiveAlternate.isPressed ? 1f : 0f;
        return positive - negative;
    }

    private static Vector2 ToCameraRelativeInput(Vector2 input)
    {
        if (input.sqrMagnitude <= 0.0001f)
        {
            return Vector2.zero;
        }

        ThirdPersonCamera camera = ThirdPersonCamera.Instance;
        if (camera == null)
        {
            return input;
        }

        Vector3 worldDirection = camera.PlanarRight * input.x + camera.PlanarForward * input.y;
        return Vector2.ClampMagnitude(new Vector2(worldDirection.x, worldDirection.z), 1f);
    }

    private static bool JumpPressed()
    {
        return (Keyboard.current != null && Keyboard.current.spaceKey.wasPressedThisFrame) ||
            (Gamepad.current != null && Gamepad.current.buttonSouth.wasPressedThisFrame);
    }

    private static bool IsWalking()
    {
        Keyboard keyboard = Keyboard.current;
        bool keyboardWalk = keyboard != null && (keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed);
        bool gamepadWalk = Gamepad.current != null && Gamepad.current.rightStickButton.isPressed;
        return keyboardWalk || gamepadWalk;
    }

    private static bool IsSprinting()
    {
        bool keyboardSprint = Keyboard.current != null && Keyboard.current.leftShiftKey.isPressed;
        bool gamepadSprint = Gamepad.current != null && Gamepad.current.leftStickButton.isPressed;
        return keyboardSprint || gamepadSprint;
    }
}
#endif
