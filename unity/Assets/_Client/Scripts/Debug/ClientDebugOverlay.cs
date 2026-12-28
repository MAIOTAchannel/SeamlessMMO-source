using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;

/// <summary>Read-only development tools, independent of gameplay UI mode and login state.</summary>
public sealed class ClientDebugOverlay : MonoBehaviour
{
    private FrostInputScope _input;
    private readonly ClientDebugLogBuffer _logs = new ClientDebugLogBuffer();
    private UIDocument _document;
    private PanelSettings _settings;
    private VisualElement _logPanel;
    private VisualElement _statsPanel;
    private ScrollView _scroll;
    private Label _logText;
    private Label _stats;
    private Label _count;
    private TextField _search;
    private ClientDebugBoundaryView _boundaries;
    private Client _client;
    private bool _warningsOnly;
    private bool _paused;
    private bool _logsVisible;
    private bool _wasFrontendBlocking;
    private bool _statsVisible = true;
    private int _shownVersion = -1;
    private int _olderOffset;
    private float _nextRefresh;
    private float _elapsed;
    private int _frames;
    private float _fps;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Install()
    {
#if !UNITY_SERVER && (UNITY_EDITOR || DEVELOPMENT_BUILD)
        if (FindFirstObjectByType<ClientDebugOverlay>() != null) return;
        var host = new GameObject(nameof(ClientDebugOverlay));
        DontDestroyOnLoad(host);
        host.AddComponent<ClientDebugOverlay>();
#endif
    }

    private void Awake()
    {
        _input = new FrostInputScope("debug-client");
        _boundaries = gameObject.AddComponent<ClientDebugBoundaryView>();
        _settings = FrostPanelFactory.CreatePanelSettings("ClientDebugPanel", 1000);
        _document = gameObject.AddComponent<UIDocument>();
        _document.panelSettings = _settings;
        VisualElement root = _document.rootVisualElement;
        root.pickingMode = PickingMode.Ignore;
        root.AddToClassList("debug-root");
        StyleSheet debugSheet = Resources.Load<StyleSheet>("FrostUI/Debug/FrostClientDebug");
        if (debugSheet != null)
            root.styleSheets.Add(debugSheet);
        _statsPanel = Panel(root, "debug-stats", "DEBUG CLIENT   F6 ログ / F7 境界 / F9 診断");
        _statsPanel.pickingMode = PickingMode.Ignore;
        _stats = new Label();
        _stats.pickingMode = PickingMode.Ignore;
        _statsPanel.Add(_stats);
        _logPanel = Panel(root, "debug-log", "クライアントログ   F6 で閉じる");
        var tools = new VisualElement();
        tools.AddToClassList("debug-toolbar");
        _logPanel.Add(tools);
        _search = new TextField { tooltip = "ログ本文を検索" };
        _search.AddToClassList("debug-search");
        _search.RegisterValueChangedCallback(_ => { _shownVersion = -1; _olderOffset = 0; });
        tools.Add(_search);
        var warnings = new Toggle("警告・エラーのみ");
        warnings.RegisterValueChangedCallback(e => { _warningsOnly = e.newValue; _shownVersion = -1; _olderOffset = 0; });
        tools.Add(warnings);
        var pause = new Toggle("表示を停止");
        pause.RegisterValueChangedCallback(e => { _paused = e.newValue; _shownVersion = -1; });
        tools.Add(pause);
        tools.Add(new Button(() => { _logs.Clear(); _logText.text = string.Empty; _shownVersion = -1; }) { text = "消去" });
        tools.Add(new Button(() => SetLogsVisible(false)) { text = "閉じる" });
        _count = new Label("最大500件 / メモリ内のみ / 既知の機密項目を含む本文を非表示");
        _logPanel.Add(_count);
        var navigation = new VisualElement();
        navigation.AddToClassList("debug-toolbar");
        navigation.Add(new Button(() => { _olderOffset += 50; _shownVersion = -1; }) { text = "前の50件" });
        navigation.Add(new Button(() => { _olderOffset = Mathf.Max(0, _olderOffset - 50); _shownVersion = -1; }) { text = "次の50件" });
        navigation.Add(new Button(() => { _olderOffset = 0; _shownVersion = -1; }) { text = "最新" });
        _logPanel.Add(navigation);
        _scroll = new ScrollView(ScrollViewMode.Vertical);
        _scroll.AddToClassList("debug-scroll");
        _logText = new Label { enableRichText = false };
        _logText.AddToClassList("debug-log-text");
        _scroll.Add(_logText);
        _logPanel.Add(_scroll);
        SetLogsVisible(false);
    }

    private static VisualElement Panel(VisualElement root, string className, string title)
    {
        var panel = new VisualElement();
        panel.AddToClassList("debug-panel");
        panel.AddToClassList(className);
        var heading = new Label(title) { pickingMode = PickingMode.Ignore };
        heading.AddToClassList("debug-heading");
        panel.Add(heading);
        root.Add(panel);
        return panel;
    }

    private void OnEnable()
    {
        Application.logMessageReceived += Capture;
        if (_input == null) _input = new FrostInputScope("debug-client");
        if (_document != null) _document.rootVisualElement.EnableInClassList("frost-hidden", false);
        if (_logPanel != null) SetLogsVisible(_logsVisible);
    }
    private void Capture(string message, string stack, LogType type) =>
        _logs.Add(type == LogType.Exception || type == LogType.Error ? message + "\n" + stack : message, type);

    private void Update()
    {
        bool frontendBlocking = FrontendBlocking.IsBlocking;
        // Legacy frontend clears shared input flags on exit. Release our snapshot at that boundary.
        if (_wasFrontendBlocking && !frontendBlocking && _logsVisible) SetLogsVisible(false);
        _wasFrontendBlocking = frontendBlocking;
        Keyboard keyboard = Keyboard.current;
        bool searching = _logsVisible && _search != null && _search.panel?.focusController?.focusedElement is TextElement;
        // Frontend screens set the composing gate for their entire lifetime, even without text focus.
        bool hotkeysAllowed = !HudInputGate.IsComposingText || frontendBlocking;
        if (keyboard != null)
        {
            // Always allow closing our own window, even while its search field has focus.
            if (keyboard.f6Key.wasPressedThisFrame && (_logsVisible || hotkeysAllowed)) SetLogsVisible(!_logsVisible);
            if (hotkeysAllowed && !searching)
            {
                if (keyboard.f7Key.wasPressedThisFrame) _boundaries.Visible = !_boundaries.Visible;
                if (keyboard.f9Key.wasPressedThisFrame) { _statsVisible = !_statsVisible; _statsPanel.EnableInClassList("frost-hidden", !_statsVisible); }
            }
        }
        _elapsed += Time.unscaledDeltaTime;
        _frames++;
        if (Time.unscaledTime < _nextRefresh) return;
        _nextRefresh = Time.unscaledTime + 0.25f;
        if (_client == null) _client = FindFirstObjectByType<Client>();
        _fps = _elapsed > 0 ? _frames / _elapsed : 0;
        _elapsed = 0; _frames = 0;
        if (_statsVisible) RefreshStats();
        if (_logsVisible && !_paused && _shownVersion != _logs.Version)
        {
            var entries = _logs.Snapshot(_search.value, _warningsOnly);
            _olderOffset = Mathf.Clamp(_olderOffset, 0, Mathf.Max(0, entries.Length - 1));
            int end = entries.Length - _olderOffset;
            int start = Mathf.Max(0, end - 50);
            var text = new StringBuilder();
            for (int i = start; i < end; i++)
            {
                var entry = entries[i];
                text.AppendLine($"{entry.Time:HH:mm:ss.fff} [{entry.Type}] {entry.Message}");
            }
            _logText.text = text.ToString();
            _shownVersion = _logs.Version;
            _count.text = $"表示 {start + (end > 0 ? 1 : 0)}–{end} / 該当 {entries.Length} / 保持 {_logs.Count} (上限500)   既知の機密項目を非表示";
        }
    }

    private void RefreshStats()
    {
        var text = new StringBuilder();
        text.AppendLine($"FPS {_fps:0.0} / {(_fps > 0 ? 1000 / _fps : 0):0.0} ms    Scene: {SceneManager.GetActiveScene().name}");
        text.AppendLine(FrostDiagnosticsHudPresenter.BuildDiagnosticsText(_client));
        if (_client != null)
        {
            text.AppendLine($"Session: {_client.CurrentSessionState}");
            var player = NetworkEntityManager.GetEntity(_client.LocalEntityId);
            if (player != null)
            {
                Vector3 p = player.transform.position;
                text.AppendLine($"Local: {p.x:F2}, {p.y:F2}, {p.z:F2}");
                var frame = _client.GetComponent<ClientZoneCoordinateFrame>();
                if (frame != null && frame.TryGetCurrentFrame(out var f))
                    text.AppendLine($"World: {f.OriginX + p.x:F2}, {f.OriginY + p.y:F2}, {f.OriginZ + p.z:F2}");
                else text.AppendLine("World: 座標原点未確定");
            }
            else text.AppendLine("Player: 未生成");
        }
        text.Append(_boundaries.Status);
        _stats.text = text.ToString();
    }

    /// <summary>ログパネルの表示切替（テスト検証用にも公開）。</summary>
    public void SetLogsVisible(bool visible)
    {
        _logsVisible = visible;
        if (!visible) _search?.Blur();
        _logPanel?.EnableInClassList("frost-hidden", !visible);
        _input?.SetPointerRequired(visible);
        _input?.SetModalOpen(visible);
        _input?.SetComposingText(visible);
        if (visible && _client != null) _client.StopGameplayInputImmediately();
    }

    private void OnDisable()
    {
        Application.logMessageReceived -= Capture;
        _input?.Dispose();
        _input = null;
        if (_document != null) _document.rootVisualElement.EnableInClassList("frost-hidden", true);
        if (_boundaries != null) _boundaries.Visible = false;
    }

    private void OnDestroy()
    {
        if (_settings != null) FrostPanelFactory.DestroyRuntimeObject(_settings);
    }
}
