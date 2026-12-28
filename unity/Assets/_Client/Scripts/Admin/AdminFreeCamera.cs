using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Gateway が許可した管理者だけが切り替えられる、クライアント局所の自由カメラです。
/// 観測座標は AdminClientSystem が別途送るため、ここからプレイヤーや世界の状態を変更しません。
/// </summary>
[RequireComponent(typeof(Camera))]
public sealed class AdminFreeCamera : MonoBehaviour
{
    private const float MinimumSpeed = 1f;
    private const float MaximumSpeed = 200f;
    private const float MinimumPitch = -85f;
    private const float MaximumPitch = 85f;

    [SerializeField] private float _moveSpeed = 12f;
    [SerializeField] private float _lookSensitivity = 0.12f;
    [SerializeField] private float _wheelSpeed = 0.2f;

    private ThirdPersonCamera _thirdPerson;
    private PlayerController _playerController;
    private bool _thirdPersonWasEnabled;
    private bool _playerControllerWasEnabled;
    private bool _active;
    private float _yaw;
    private float _pitch;

    public bool IsActive => _active;

    public void SetActive(bool active)
    {
        if (_active == active)
            return;
        _active = active;
        _thirdPerson ??= GetComponent<ThirdPersonCamera>();
        _playerController ??= FindFirstObjectByType<PlayerController>();
        if (_thirdPerson != null)
        {
            if (active)
            {
                _thirdPersonWasEnabled = _thirdPerson.enabled;
                _thirdPerson.enabled = false;
            }
            else
            {
                _thirdPerson.enabled = _thirdPersonWasEnabled;
            }
        }
        if (_playerController != null)
        {
            if (active)
            {
                _playerControllerWasEnabled = _playerController.enabled;
                _playerController.enabled = false;
            }
            else
            {
                _playerController.enabled = _playerControllerWasEnabled;
            }
        }

        if (active)
        {
            Vector3 euler = transform.rotation.eulerAngles;
            _yaw = euler.y;
            _pitch = euler.x > 180f ? euler.x - 360f : euler.x;
        }
        else
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }

    private void OnDisable()
    {
        SetActive(false);
    }

    private void Update()
    {
        if (!_active)
            return;

        if (HudInputGate.WantsPointer)
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            return;
        }

        Keyboard keyboard = Keyboard.current;
        Mouse mouse = Mouse.current;
        if (keyboard == null || mouse == null)
            return;

        if (mouse.rightButton.isPressed)
        {
            Vector2 delta = mouse.delta.ReadValue();
            _yaw += delta.x * _lookSensitivity;
            _pitch = Mathf.Clamp(_pitch - delta.y * _lookSensitivity, MinimumPitch, MaximumPitch);
            transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
        }
        else
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        float speed = Mathf.Clamp(_moveSpeed + mouse.scroll.ReadValue().y * _wheelSpeed, MinimumSpeed, MaximumSpeed);
        _moveSpeed = speed;
        Vector3 local = new(
            (keyboard.dKey.isPressed ? 1f : 0f) - (keyboard.aKey.isPressed ? 1f : 0f),
            (keyboard.eKey.isPressed ? 1f : 0f) - (keyboard.qKey.isPressed ? 1f : 0f),
            (keyboard.wKey.isPressed ? 1f : 0f) - (keyboard.sKey.isPressed ? 1f : 0f));
        if (local.sqrMagnitude > 1f)
            local.Normalize();
        transform.position += transform.TransformDirection(local) * (speed * Time.unscaledDeltaTime);
    }

    public void Focus(Vector3 position, float distance = 8f)
    {
        transform.position = position - transform.forward * Mathf.Max(1f, distance);
    }
}
