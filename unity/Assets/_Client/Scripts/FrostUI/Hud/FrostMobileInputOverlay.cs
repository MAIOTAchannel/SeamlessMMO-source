using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

/// <summary>
/// モバイル向けタッチ操作のスティック変位計算（UnityEngine.UIElements 非依存の純粋計算）。
/// </summary>
public static class FrostMobileStickMath
{
    /// <summary>
    /// パネル座標上の変位（Y 下向き正）から Gamepad スティック値（[-1, 1]、Y 上向き正）と
    /// ノブ表示オフセット（パネル座標）を求める。
    /// </summary>
    public static (Vector2 Stick, Vector2 KnobOffset) ComputeStick(Vector2 panelDelta, float maxRange)
    {
        if (maxRange <= 0.0001f)
            return (Vector2.zero, Vector2.zero);

        Vector2 clamped = Vector2.ClampMagnitude(panelDelta, maxRange);
        var stick = new Vector2(clamped.x / maxRange, -clamped.y / maxRange);
        return (stick, clamped);
    }
}

/// <summary>
/// Frost UI Toolkit 版のモバイル操作オーバーレイ。
/// <see cref="FrostUiRoot.Layer.Hud"/> に載るため、<see cref="SafeAreaInsetter"/> の余白を自動適用する。
/// 仮想 Gamepad へ状態を送ることで、デスクトップと同じ入力系（PlayerController / ThirdPersonCamera）を駆動する。
/// </summary>
public sealed class FrostMobileInputOverlay : MonoBehaviour
{
    private const string UxmlPath = "FrostUI/Hud/FrostMobileOverlay";
    private const float StickMaxRange = 70f;

    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private Gamepad _virtualGamepad;
    private GamepadState _state;
    private bool _visible = true;

    private int _leftPointerId = -1;
    private Vector2 _leftOrigin;
    private VisualElement _leftKnob;

    private int _rightPointerId = -1;
    private Vector2 _rightOrigin;
    private VisualElement _rightKnob;

    /// <summary>稼働中のインスタンス。</summary>
    public static FrostMobileInputOverlay Instance { get; private set; }

    /// <summary>現在表示中か。</summary>
    public bool IsVisible => _visible && _view != null && !_view.ClassListContains("frost-hidden");

    /// <summary>ルート要素（テスト検証用）。</summary>
    public VisualElement RootElement => _view;

    /// <summary>現在の仮想ゲームパッド状態（テスト検証用）。</summary>
    public GamepadState CurrentState => _state;

    /// <summary>Frost モバイル操作オーバーレイを常駐生成する。</summary>
    public static FrostMobileInputOverlay EnsureInstance()
    {
        if (Instance != null)
            return Instance;

        var host = new GameObject("FrostMobileInputOverlay");
        if (Application.isPlaying)
            DontDestroyOnLoad(host);

        FrostMobileInputOverlay overlay = host.AddComponent<FrostMobileInputOverlay>();
        overlay.EnsureBuilt();
        return overlay;
    }

    /// <summary>表示 / 非表示を切り替える（タイトル・ログイン画面では隠す）。</summary>
    public void SetVisible(bool visible)
    {
        _visible = visible;
        if (_view != null)
            _view.EnableInClassList("frost-hidden", !visible);

        if (!visible)
            ResetVirtualState();
    }

    /// <summary>テストや外部入力からスティック状態を反映する。</summary>
    public void SetStickInput(bool isLeft, Vector2 panelDelta)
    {
        (Vector2 stick, Vector2 knobOffset) = FrostMobileStickMath.ComputeStick(panelDelta, StickMaxRange);
        if (isLeft)
        {
            _state.leftStick = stick;
            ApplyKnobOffset(_leftKnob, knobOffset);
        }
        else
        {
            _state.rightStick = stick;
            ApplyKnobOffset(_rightKnob, knobOffset);
        }

        FlushGamepadState();
    }

    /// <summary>テストや外部入力から仮想ボタン状態を反映する。</summary>
    public void SetButtonPressed(GamepadButton button, bool pressed)
    {
        _state = _state.WithButton(button, pressed);
        FlushGamepadState();
    }

    private void Awake()
    {
        if (Instance == null)
            Instance = this;
        EnsureBuilt();
    }

    private void OnDisable()
    {
        ResetVirtualState();
        RemoveVirtualGamepad();
    }

    private void OnDestroy()
    {
        ResetVirtualState();
        RemoveVirtualGamepad();
        if (_uiRoot != null && _view != null)
            _uiRoot.UnregisterView(_view);
        if (Instance == this)
            Instance = null;
    }

    /// <summary>UI を未構築なら構築する。</summary>
    public void EnsureBuilt()
    {
        if (Instance == null)
            Instance = this;
        if (_view != null)
            return;

        _uiRoot = FrostUiRoot.EnsureInstance();
        _view = FrostHudView.Attach(_uiRoot, FrostUiRoot.Layer.Hud, UxmlPath, "mobile-overlay");
        if (_view == null)
            return;

        _view.EnableInClassList("frost-hidden", !_visible);

        VisualElement leftStick = _view.Q<VisualElement>("left-stick");
        _leftKnob = _view.Q<VisualElement>("left-stick-knob");
        BindStick(leftStick, isLeft: true);

        VisualElement rightStick = _view.Q<VisualElement>("right-stick");
        _rightKnob = _view.Q<VisualElement>("right-stick-knob");
        BindStick(rightStick, isLeft: false);

        BindButton(_view.Q<VisualElement>("btn-sprint"), GamepadButton.LeftStick);
        BindButton(_view.Q<VisualElement>("btn-jump"), GamepadButton.South);
        BindButton(_view.Q<VisualElement>("btn-attack"), GamepadButton.West);
        BindButton(_view.Q<VisualElement>("btn-dodge"), GamepadButton.East);
    }

    private void BindStick(VisualElement stickEl, bool isLeft)
    {
        if (stickEl == null)
            return;

        stickEl.RegisterCallback<PointerDownEvent>(evt =>
        {
            if (isLeft)
            {
                _leftPointerId = evt.pointerId;
                _leftOrigin = evt.position;
            }
            else
            {
                _rightPointerId = evt.pointerId;
                _rightOrigin = evt.position;
            }

            stickEl.CapturePointer(evt.pointerId);
            SetStickInput(isLeft, Vector2.zero);
            evt.StopPropagation();
        });

        stickEl.RegisterCallback<PointerMoveEvent>(evt =>
        {
            int activeId = isLeft ? _leftPointerId : _rightPointerId;
            if (evt.pointerId != activeId)
                return;

            Vector2 origin = isLeft ? _leftOrigin : _rightOrigin;
            SetStickInput(isLeft, (Vector2)evt.position - origin);
            evt.StopPropagation();
        });

        stickEl.RegisterCallback<PointerUpEvent>(evt =>
        {
            ReleaseStick(stickEl, isLeft, evt.pointerId);
            evt.StopPropagation();
        });

        stickEl.RegisterCallback<PointerCaptureOutEvent>(_ =>
        {
            ReleaseStick(stickEl, isLeft, isLeft ? _leftPointerId : _rightPointerId);
        });
    }

    private void ReleaseStick(VisualElement stickEl, bool isLeft, int pointerId)
    {
        int activeId = isLeft ? _leftPointerId : _rightPointerId;
        if (activeId < 0 || pointerId != activeId)
            return;

        if (isLeft)
            _leftPointerId = -1;
        else
            _rightPointerId = -1;

        if (stickEl.HasPointerCapture(pointerId))
            stickEl.ReleasePointer(pointerId);

        SetStickInput(isLeft, Vector2.zero);
    }

    private void BindButton(VisualElement buttonEl, GamepadButton button)
    {
        if (buttonEl == null)
            return;

        buttonEl.RegisterCallback<PointerDownEvent>(evt =>
        {
            buttonEl.CapturePointer(evt.pointerId);
            buttonEl.AddToClassList("frost-mobile__btn--pressed");
            SetButtonPressed(button, true);
            evt.StopPropagation();
        });

        buttonEl.RegisterCallback<PointerUpEvent>(evt =>
        {
            if (buttonEl.HasPointerCapture(evt.pointerId))
                buttonEl.ReleasePointer(evt.pointerId);
            buttonEl.RemoveFromClassList("frost-mobile__btn--pressed");
            SetButtonPressed(button, false);
            evt.StopPropagation();
        });

        buttonEl.RegisterCallback<PointerCaptureOutEvent>(_ =>
        {
            buttonEl.RemoveFromClassList("frost-mobile__btn--pressed");
            SetButtonPressed(button, false);
        });
    }

    private void EnsureVirtualGamepad()
    {
        if (_virtualGamepad != null && _virtualGamepad.added)
            return;

        _virtualGamepad = InputSystem.AddDevice<Gamepad>("FrostVirtualGamepad");
    }

    private void RemoveVirtualGamepad()
    {
        if (_virtualGamepad != null && _virtualGamepad.added)
            InputSystem.RemoveDevice(_virtualGamepad);
        _virtualGamepad = null;
    }

    private void FlushGamepadState()
    {
        if (!Application.isPlaying)
            return;

        EnsureVirtualGamepad();
        if (_virtualGamepad != null)
            InputSystem.QueueStateEvent(_virtualGamepad, _state);
    }

    private void ResetVirtualState()
    {
        _leftPointerId = -1;
        _rightPointerId = -1;
        _state = default;
        ApplyKnobOffset(_leftKnob, Vector2.zero);
        ApplyKnobOffset(_rightKnob, Vector2.zero);
        if (_virtualGamepad != null && _virtualGamepad.added)
            InputSystem.QueueStateEvent(_virtualGamepad, _state);
    }

    private static void ApplyKnobOffset(VisualElement knob, Vector2 offset)
    {
        if (knob == null)
            return;

        // スティックノブの追従はランタイム座標オフセット。
        knob.style.translate = new Translate(offset.x, offset.y, 0f);
    }
}
