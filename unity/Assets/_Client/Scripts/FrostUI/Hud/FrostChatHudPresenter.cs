using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

/// <summary>
/// 左下のチャット HUD。枠を描かず白い文字と影で置き、入力欄だけ白い面（<c>frost-glass</c>）を使う。
/// 入力は Input System の <see cref="Keyboard.onTextInput"/> と IME 通知から組み立て、
/// 変換確定の Enter は <see cref="ChatImeKeyGuard"/> で守る。
/// </summary>
public sealed class FrostChatHudPresenter : MonoBehaviour
{
    private const string PointerRequester = "frost.chat";

    private sealed class LineRow
    {
        public VisualElement Root;
        public Label Sender;
        public Label Body;
    }

    private readonly FrostChatComposeBuffer _compose = new();
    private readonly List<LineRow> _rows = new();
    private readonly Label[] _tabs = new Label[3];
    private ClientChatSystem _chatSystem;
    private ClientSettingsService _settings;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private VisualElement _linesContainer;
    private VisualElement _composeBox;
    private Label _zoneLabel;
    private Label _filterLabel;
    private Label _composeChannel;
    private Label _composeText;
    private Label _emptyLabel;
    private bool _visible = true;
    private bool _composing;
    private bool _dirty = true;
    private int _filterIndex;
    private int _imeActivationRetryFrames;

    private void Start()
    {
        _chatSystem = FindFirstObjectByType<ClientChatSystem>();
        if (_chatSystem == null)
        {
            Debug.LogWarning("[FrostChatHud] ClientChatSystem が見つからないため HUD を表示しません。");
            enabled = false;
            return;
        }

        _uiRoot = FrostUiRoot.EnsureInstance();
        _view = FrostHudView.Attach(_uiRoot, FrostUiRoot.Layer.Hud, "FrostUI/Hud/FrostChat", "chat");
        if (_view == null)
        {
            enabled = false;
            return;
        }

        _tabs[0] = _view.Q<Label>("tab-say");
        _tabs[1] = _view.Q<Label>("tab-party");
        _tabs[2] = _view.Q<Label>("tab-global");
        _tabs[0].text = FrostText.ChatChannelSay;
        _tabs[1].text = FrostText.ChatChannelParty;
        _tabs[2].text = FrostText.ChatChannelGlobal;
        for (int i = 0; i < _tabs.Length; i++)
        {
            int channelIndex = i;
            _tabs[i].AddManipulator(new Clickable(() => SelectChannel(channelIndex)));
        }

        _zoneLabel = _view.Q<Label>("zone-name");
        _filterLabel = _view.Q<Label>("filter");
        _filterLabel.AddManipulator(new Clickable(() => SelectFilter(FrostChatViewModel.NextFilterIndex(_filterIndex))));
        _linesContainer = _view.Q<VisualElement>("lines");
        _composeBox = _view.Q<VisualElement>("compose");
        _composeChannel = _view.Q<Label>("compose-channel");
        _composeText = _view.Q<Label>("compose-text");
        _composeText.enableRichText = true;
        _view.Q<Label>("compose-hint").text = FrostText.ChatInputHint;

        _emptyLabel = new Label(FrostText.ChatEmpty) { pickingMode = PickingMode.Ignore };
        _emptyLabel.AddToClassList("frost-chat__line");
        _emptyLabel.AddToClassList("frost-chat__line--empty");
        _linesContainer.Add(_emptyLabel);

        _chatSystem.ChatReceived += MarkDirty;
        EnsureSettingsSubscription();
        Redraw();
    }

    private void Update()
    {
        if (_view == null)
            return;

        EnsureSettingsSubscription();
        HandleInput();
        if (!_dirty)
            return;

        _dirty = false;
        Redraw();
    }

    private void OnDisable()
    {
        if (_composing)
            StopComposing();

        HudInputGate.SetPointerRequired(PointerRequester, false);
    }

    private void OnDestroy()
    {
        if (_chatSystem != null)
            _chatSystem.ChatReceived -= MarkDirty;

        if (_settings != null)
            _settings.SettingsChanged -= SyncFilterFromSettings;

        if (_composing)
            StopComposing();

        HudInputGate.SetPointerRequired(PointerRequester, false);
        if (_uiRoot != null && _view != null)
            _uiRoot.UnregisterView(_view);
    }

    private void MarkDirty() => _dirty = true;

    private void SelectChannel(int index)
    {
        _compose.SelectChannel(index);
        _dirty = true;
    }

    private void SelectFilter(int index)
    {
        _filterIndex = FrostChatViewModel.NormalizeFilterIndex(index);
        _settings?.SetSettingValue(ClientSettingId.ChatLogFilter, _filterIndex);
        _dirty = true;
    }

    private void SetVisible(bool visible)
    {
        _visible = visible;
        _view?.EnableInClassList("frost-hidden", !visible);
        UpdatePointerRequest();
    }

    private void HandleInput()
    {
        Keyboard keyboard = Keyboard.current;
        if (keyboard == null)
            return;

        if (_composing)
        {
            HandleComposingInput(keyboard);
            return;
        }

        if (HudInputGate.IsModalOpen)
            return;

        if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
        {
            StartComposing();
            return;
        }

        if (keyboard.cKey.wasPressedThisFrame)
            SetVisible(!_visible);
    }

    private void HandleComposingInput(Keyboard keyboard)
    {
        EnsureImeInputIsEnabled(keyboard);

        bool hasCommandKey = keyboard.escapeKey.wasPressedThisFrame ||
            keyboard.tabKey.wasPressedThisFrame ||
            keyboard.backspaceKey.wasPressedThisFrame ||
            keyboard.enterKey.wasPressedThisFrame ||
            keyboard.numpadEnterKey.wasPressedThisFrame;
        if (_compose.ConsumeCommandKeysThisUpdate(hasCommandKey))
            return;

        if (keyboard.escapeKey.wasPressedThisFrame)
        {
            StopComposing();
            _dirty = true;
            return;
        }

        if (keyboard.tabKey.wasPressedThisFrame)
        {
            _compose.CycleChannel();
            _dirty = true;
            return;
        }

        if (keyboard.backspaceKey.wasPressedThisFrame && _compose.Backspace())
            _dirty = true;

        if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
        {
            _chatSystem.SendChat(_compose.Channel, _compose.CommittedText);
            StopComposing();
            _dirty = true;
        }
    }

    private void StartComposing()
    {
        _composing = true;
        if (!_visible)
            SetVisible(true);

        _compose.ClearInput();
        SetComposingGate(true);
        UpdatePointerRequest();

        Keyboard keyboard = Keyboard.current;
        if (keyboard != null)
        {
            keyboard.onTextInput += OnTextInput;
            keyboard.onIMECompositionChange += OnImeCompositionChange;
            _imeActivationRetryFrames = 2;
            EnsureImeInputIsEnabled(keyboard);
        }

        _dirty = true;
    }

    private void StopComposing()
    {
        _composing = false;
        _imeActivationRetryFrames = 0;
        _compose.ClearInput();
        SetComposingGate(false);
        UpdatePointerRequest();

        Keyboard keyboard = Keyboard.current;
        if (keyboard != null)
        {
            keyboard.onTextInput -= OnTextInput;
            keyboard.onIMECompositionChange -= OnImeCompositionChange;
            keyboard.SetIMEEnabled(false);
        }
    }

    private void SetComposingGate(bool composing)
    {
        if (_uiRoot?.InputGate != null)
            _uiRoot.InputGate.SetComposingText(composing);
        else
            HudInputGate.IsComposingText = composing;
    }

    private void UpdatePointerRequest()
        => HudInputGate.SetPointerRequired(PointerRequester, FrostChatViewModel.ShouldRequestPointer(_visible, _composing));

    private void EnsureImeInputIsEnabled(Keyboard keyboard)
    {
        if (!_composing || keyboard == null)
            return;

        if (!keyboard.imeSelected.isPressed)
            keyboard.SetIMEEnabled(true);

        keyboard.SetIMECursorPosition(ResolveImeCursorPosition());
        if (_imeActivationRetryFrames <= 0)
            return;

        _imeActivationRetryFrames--;
        WindowsImeSupport.TryOpenCurrentIme();
    }

    private Vector2 ResolveImeCursorPosition()
    {
        if (_composeBox != null && _composeBox.worldBound.width > 0f && _composeBox.panel?.visualTree != null)
        {
            Rect rect = _composeBox.worldBound;
            Rect panelRect = _composeBox.panel.visualTree.layout;
            if (panelRect.width > 0f && panelRect.height > 0f)
                return new Vector2(
                    rect.xMin / panelRect.width * Screen.width,
                    rect.yMax / panelRect.height * Screen.height);
        }

        return new Vector2(56f, Mathf.Max(0f, Screen.height - 56f));
    }

    private void OnImeCompositionChange(IMECompositionString composition)
    {
        _compose.SetComposition(composition.ToString());
        _dirty = true;
    }

    private void OnTextInput(char c)
    {
        if (_compose.AppendChar(c))
            _dirty = true;
    }

    private void EnsureSettingsSubscription()
    {
        ClientSettingsService service = ClientSettingsService.Instance;
        if (service == _settings)
            return;

        if (_settings != null)
            _settings.SettingsChanged -= SyncFilterFromSettings;

        _settings = service;
        if (_settings != null)
        {
            _settings.SettingsChanged += SyncFilterFromSettings;
            SyncFilterFromSettings();
            return;
        }

        _filterIndex = FrostChatViewModel.NormalizeFilterIndex(ClientSettingsCatalog.Get(ClientSettingId.ChatLogFilter).DefaultValue);
        _dirty = true;
    }

    private void SyncFilterFromSettings()
    {
        if (_settings == null)
            return;

        _filterIndex = FrostChatViewModel.NormalizeFilterIndex(_settings.GetSettingValue(ClientSettingId.ChatLogFilter));
        _dirty = true;
    }

    private void Redraw()
    {
        if (_view == null || _chatSystem == null)
            return;

        for (int i = 0; i < _tabs.Length; i++)
            _tabs[i].EnableInClassList("frost-chat__tab--active", i == _compose.ChannelIndex);

        IReadOnlyList<ClientChatLine> allLines = _chatSystem.Lines;
        string zone = FrostChatViewModel.LatestZoneName(allLines);
        _zoneLabel.text = zone;
        _zoneLabel.EnableInClassList("frost-hidden", string.IsNullOrEmpty(zone));

        _filterLabel.text = FrostChatViewModel.FormatFilterLabel(_filterIndex);
        _filterLabel.EnableInClassList("frost-chat__filter--filtered", _filterIndex != 0);

        List<FrostChatLineState> visible = FrostChatViewModel.BuildVisibleLines(allLines, _filterIndex);
        _emptyLabel.EnableInClassList("frost-hidden", allLines.Count > 0);
        while (_rows.Count < visible.Count)
            _rows.Add(CreateRow());

        for (int i = 0; i < _rows.Count; i++)
        {
            LineRow row = _rows[i];
            row.Root.EnableInClassList("frost-hidden", i >= visible.Count);
            if (i >= visible.Count)
                continue;

            FrostChatLineState state = visible[i];
            row.Sender.text = state.Prefix;
            row.Body.text = state.Body;
            row.Root.EnableInClassList("frost-chat__line--activity", state.Tone == FrostChatLineTone.Activity);
            row.Sender.EnableInClassList("frost-chat__sender--party", state.Tone == FrostChatLineTone.Party);
            row.Sender.EnableInClassList("frost-chat__sender--global", state.Tone == FrostChatLineTone.Global);
            row.Sender.EnableInClassList("frost-chat__sender--system", state.Tone == FrostChatLineTone.System);
            row.Sender.EnableInClassList("frost-chat__sender--activity", state.Tone == FrostChatLineTone.Activity);
        }

        _composeBox.EnableInClassList("frost-hidden", !_composing);
        if (_composing)
        {
            _composeChannel.text = $"[{FrostChatViewModel.DescribeChannel(_compose.Channel)}]";
            _composeText.text = _compose.BuildDisplayText();
            Keyboard.current?.SetIMECursorPosition(ResolveImeCursorPosition());
        }
    }

    private LineRow CreateRow()
    {
        var row = new LineRow { Root = new VisualElement { pickingMode = PickingMode.Ignore } };
        row.Root.AddToClassList("frost-chat__line");
        row.Sender = new Label { pickingMode = PickingMode.Ignore };
        row.Sender.AddToClassList("frost-chat__sender");
        row.Body = new Label { pickingMode = PickingMode.Ignore };
        row.Body.AddToClassList("frost-chat__body");
        row.Root.Add(row.Sender);
        row.Root.Add(row.Body);
        _linesContainer.Add(row.Root);
        return row;
    }
}
