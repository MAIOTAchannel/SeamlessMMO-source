using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>
/// 画面中央の白い面で表示する確認ダイアログ。
/// <see cref="FrostUiRoot.Layer.Overlay"/> へ積み、フォーカスを閉じ込める。
/// </summary>
public sealed class FrostConfirmDialog : MonoBehaviour
{
    /// <summary>ScreenStack に積む画面名。</summary>
    public const string ScreenName = "ConfirmDialog";

    private const string UxmlPath = "FrostUI/Overlay/FrostConfirmDialog";

    /// <summary>ダイアログ内の操作項目。</summary>
    public readonly struct Choice
    {
        public string Id { get; }
        public string KeyLabel { get; }
        public string Label { get; }
        public bool Primary { get; }
        public Action Callback { get; }

        public Choice(string id, string keyLabel, string label, bool primary, Action callback)
        {
            Id = id;
            KeyLabel = keyLabel;
            Label = label;
            Primary = primary;
            Callback = callback;
        }
    }

    private FrostUiRoot _uiRoot;
    private VisualElement _root;
    private VisualElement _panel;
    private Label _titleLabel;
    private Label _bodyLabel;
    private VisualElement _actionsHost;
    private Label _hintLabel;

    private readonly List<VisualElement> _buttons = new();
    private readonly List<Choice> _choices = new();
    private Action _onPrimary;
    private Action _onSecondary;
    private Action _onCancel;
    private bool _isOpen;
    private int _focusedIndex;

    /// <summary>稼働中のインスタンス。</summary>
    public static FrostConfirmDialog Instance { get; private set; }

    /// <summary>配置済みの確認ダイアログを返す（Awake 未実行の EditMode テストでも取得できる）。</summary>
    public static FrostConfirmDialog FindActive()
    {
        if (Instance != null)
            return Instance;

        Instance = FindFirstObjectByType<FrostConfirmDialog>();
        return Instance;
    }

    /// <summary>確認ダイアログが開いているか。</summary>
    public bool IsOpen => _isOpen;

    /// <summary>ルート要素（テスト検証用）。</summary>
    public VisualElement RootElement => _root;

    private void Awake()
    {
        Instance = this;
    }

    private void OnDestroy()
    {
        CloseWithoutCallback();
        if (Instance == this)
            Instance = null;
    }

    private void Update()
    {
        if (!_isOpen)
            return;

        Keyboard keyboard = Keyboard.current;
        if (keyboard == null || HudInputGate.IsComposingText)
            return;

        if (_uiRoot?.Stack != null && _uiRoot.Stack.Top != _root)
            return;

        HandleInput(keyboard);
    }

    /// <summary>2 択（決定 / キャンセル）の確認ダイアログを表示する。</summary>
    public void Show(
        string title,
        string body,
        string confirmLabel,
        string cancelLabel,
        Action onConfirm,
        Action onCancel = null)
    {
        var choices = new List<Choice>(2)
        {
            new Choice("confirm-ok", "Enter", string.IsNullOrEmpty(confirmLabel) ? "決定" : confirmLabel, primary: true, onConfirm),
            new Choice("confirm-cancel", "Esc", string.IsNullOrEmpty(cancelLabel) ? FrostText.ConfirmCancel : cancelLabel, primary: false, onCancel),
        };

        ShowChoices(title, body, choices, FrostText.ConfirmKeyHint, onConfirm, null, onCancel);
    }

    /// <summary>未保存変更の 3 択（保存して続行 / 破棄して続行 / キャンセル）を表示する。</summary>
    public void ShowUnsavedChanges(Action onSave, Action onDiscard, Action onCancel = null)
    {
        var choices = new List<Choice>(3);
        if (onSave != null)
            choices.Add(new Choice("confirm-save", "Enter", FrostText.ConfirmSaveAndContinue, primary: true, onSave));

        choices.Add(new Choice(
            "confirm-discard",
            onSave != null ? "X" : "Enter",
            FrostText.ConfirmDiscardAndContinue,
            primary: onSave == null,
            onDiscard));

        choices.Add(new Choice("confirm-cancel", "Esc", FrostText.ConfirmCancel, primary: false, onCancel));

        ShowChoices(
            FrostText.ConfirmUnsavedTitle,
            FrostText.ConfirmUnsavedBody,
            choices,
            onSave != null ? FrostText.ConfirmUnsavedKeyHint : FrostText.ConfirmKeyHint,
            onSave ?? onDiscard,
            onSave != null ? onDiscard : null,
            onCancel);
    }

    /// <summary>主操作（決定 / 保存）を実行して閉じる。</summary>
    public void ConfirmPrimary()
    {
        if (!_isOpen)
            return;

        Action callback = _onPrimary;
        CloseWithoutCallback();
        callback?.Invoke();
    }

    /// <summary>副操作（破棄など）を実行して閉じる。</summary>
    public void ConfirmSecondary()
    {
        if (!_isOpen || _onSecondary == null)
            return;

        Action callback = _onSecondary;
        CloseWithoutCallback();
        callback?.Invoke();
    }

    /// <summary>キャンセルして閉じる。</summary>
    public void Cancel()
    {
        if (!_isOpen)
            return;

        Action callback = _onCancel;
        CloseWithoutCallback();
        callback?.Invoke();
    }

    /// <summary>テスト・キーボード共用入力処理。</summary>
    public bool HandleInput(Keyboard keyboard)
    {
        if (!_isOpen || keyboard == null)
            return false;

        if (keyboard.escapeKey.wasPressedThisFrame)
        {
            Cancel();
            return true;
        }

        if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
        {
            if (_focusedIndex >= 0 && _focusedIndex < _choices.Count)
                InvokeChoice(_focusedIndex);
            else
                ConfirmPrimary();
            return true;
        }

        if (_onSecondary != null && keyboard.xKey.wasPressedThisFrame)
        {
            ConfirmSecondary();
            return true;
        }

        if (_buttons.Count > 1 && (keyboard.leftArrowKey.wasPressedThisFrame || keyboard.rightArrowKey.wasPressedThisFrame || keyboard.tabKey.wasPressedThisFrame))
        {
            int delta = keyboard.leftArrowKey.wasPressedThisFrame ? -1 : 1;
            _focusedIndex = FrostTabs.Wrap(_focusedIndex, delta, _buttons.Count);
            _buttons[_focusedIndex].Focus();
            return true;
        }

        return false;
    }

    private void ShowChoices(
        string title,
        string body,
        List<Choice> choices,
        string hint,
        Action onPrimary,
        Action onSecondary,
        Action onCancel)
    {
        EnsureBuilt();
        bool wasOpen = _isOpen;
        _isOpen = true;
        _onPrimary = onPrimary;
        _onSecondary = onSecondary;
        _onCancel = onCancel;
        _focusedIndex = 0;

        if (_titleLabel != null)
            _titleLabel.text = title ?? string.Empty;
        if (_bodyLabel != null)
            _bodyLabel.text = body ?? string.Empty;
        if (_hintLabel != null)
            _hintLabel.text = hint ?? FrostText.ConfirmKeyHint;

        _buttons.Clear();
        _choices.Clear();
        _actionsHost?.Clear();

        for (int i = 0; i < choices.Count; i++)
        {
            Choice choice = choices[i];
            _choices.Add(choice);
            int captured = i;
            VisualElement btn = CreateButton(choice, () => InvokeChoice(captured));
            _buttons.Add(btn);
            _actionsHost?.Add(btn);
        }

        Focusable initialFocus = _buttons.Count > 0 ? _buttons[0] : _panel;
        if (!wasOpen)
            _uiRoot.PushScreen(ScreenName, _root, FrostUiRoot.Layer.Overlay, modal: true, initialFocus: initialFocus);
        else
            initialFocus?.Focus();
    }

    private void InvokeChoice(int index)
    {
        if (!_isOpen || index < 0 || index >= _choices.Count)
            return;

        Action callback = _choices[index].Callback;
        CloseWithoutCallback();
        callback?.Invoke();
    }

    private void CloseWithoutCallback()
    {
        if (!_isOpen)
            return;

        _isOpen = false;
        _onPrimary = null;
        _onSecondary = null;
        _onCancel = null;
        _choices.Clear();
        _buttons.Clear();

        if (_uiRoot != null && _uiRoot.Stack != null && _uiRoot.Stack.Top == _root)
            _uiRoot.PopScreen();
        else
            _root?.RemoveFromHierarchy();
    }

    private void EnsureBuilt()
    {
        if (_root != null)
            return;

        _uiRoot = FrostUiRoot.EnsureInstance();
        VisualTreeAsset template = Resources.Load<VisualTreeAsset>(UxmlPath);
        if (template != null)
        {
            _root = template.Instantiate();
            _root.AddToClassList("frost-overlay");
        }
        else
        {
            _root = BuildFallbackTree();
        }

        _panel = _root.Q<VisualElement>("confirm-panel");
        _titleLabel = _root.Q<Label>("confirm-title");
        _bodyLabel = _root.Q<Label>("confirm-body");
        _actionsHost = _root.Q<VisualElement>("confirm-actions");
        _hintLabel = _root.Q<Label>("confirm-hint");

        // フォーカスをダイアログ内へ閉じ込める（Tab / ゲームパッド移動で背後のメニューへ抜けないようにする）。
        _root.RegisterCallback<NavigationMoveEvent>(evt =>
        {
            if (!_isOpen || _buttons.Count == 0)
                return;

            if (evt.direction == NavigationMoveEvent.Direction.Left || evt.direction == NavigationMoveEvent.Direction.Up)
            {
                _focusedIndex = FrostTabs.Wrap(_focusedIndex, -1, _buttons.Count);
                _buttons[_focusedIndex].Focus();
                evt.StopPropagation();
            }
            else if (evt.direction == NavigationMoveEvent.Direction.Right || evt.direction == NavigationMoveEvent.Direction.Down)
            {
                _focusedIndex = FrostTabs.Wrap(_focusedIndex, 1, _buttons.Count);
                _buttons[_focusedIndex].Focus();
                evt.StopPropagation();
            }
        });
        _root.RegisterCallback<NavigationCancelEvent>(evt =>
        {
            if (!_isOpen)
                return;

            Cancel();
            evt.StopPropagation();
        });
    }

    private static VisualElement CreateButton(Choice choice, Action onClick)
    {
        var btn = new VisualElement { name = choice.Id, focusable = true };
        btn.AddToClassList("frost-confirm__btn");
        if (choice.Primary)
            btn.AddToClassList("frost-confirm__btn--primary");

        var keyChip = new Label(choice.KeyLabel) { pickingMode = PickingMode.Ignore };
        keyChip.AddToClassList("frost-key");
        keyChip.AddToClassList("frost-key--small");

        var text = new Label(choice.Label) { pickingMode = PickingMode.Ignore };
        text.AddToClassList("frost-confirm__btn-label");

        btn.Add(keyChip);
        btn.Add(text);
        btn.RegisterCallback<ClickEvent>(_ => onClick?.Invoke());
        btn.RegisterCallback<NavigationSubmitEvent>(evt =>
        {
            onClick?.Invoke();
            evt.StopPropagation();
        });
        return btn;
    }

    private static VisualElement BuildFallbackTree()
    {
        var root = new VisualElement { name = "confirm-overlay" };
        root.AddToClassList("frost-overlay");
        var panel = new VisualElement { name = "confirm-panel" };
        panel.AddToClassList("frost-overlay__panel");
        panel.AddToClassList("frost-overlay__panel--confirm");
        panel.AddToClassList("frost-glass");
        panel.Add(new Label { name = "confirm-title" });
        panel.Add(new Label { name = "confirm-body" });
        panel.Add(new VisualElement { name = "confirm-actions" });
        panel.Add(new Label { name = "confirm-hint" });
        root.Add(panel);
        return root;
    }
}
