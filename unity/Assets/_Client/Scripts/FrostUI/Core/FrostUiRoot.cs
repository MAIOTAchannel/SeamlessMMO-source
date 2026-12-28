using System;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>Frost UI のランタイム UI Toolkit ルート。UIDocument は1つだけ持つ。</summary>
public sealed class FrostUiRoot : MonoBehaviour
{
    /// <summary>表示先レイヤー。DOM 上の順序は下から world, hud, menu, overlay, debug。</summary>
    public enum Layer
    {
        /// <summary>ワールドに紐づく表示（名札、ダメージ数字など）。</summary>
        World,

        /// <summary>常時表示する HUD。</summary>
        Hud,

        /// <summary>メニュー画面。</summary>
        Menu,

        /// <summary>ショップや確認ダイアログなど最前面の画面。</summary>
        Overlay,

        /// <summary>デバッグ表示。</summary>
        Debug,
    }

    private readonly VisualElement[] _layers = new VisualElement[5];
    private GameObject _documentHost;
    private PanelSettings _panelSettings;
    private UIDocument _document;
    private SafeAreaInsetter[] _insetters;
    private ScreenStack _stack;
    private FrostInputGate _inputGate;

    /// <summary>現在のルート。なければ <see langword="null"/>。</summary>
    public static FrostUiRoot Instance { get; private set; }

    /// <summary>
    /// 現在のルートを返す。なければ、シーン遷移で消えない GameObject に作る。
    /// タイトルとゲームシーンが別シーンでも、同じルートを共有するために使う。
    /// </summary>
    public static FrostUiRoot EnsureInstance()
    {
        if (Instance != null)
            return Instance;

        var host = new GameObject("FrostUiRoot");
        if (Application.isPlaying)
            DontDestroyOnLoad(host);

        FrostUiRoot root = host.AddComponent<FrostUiRoot>();
        root.EnsureInitialized();
        return root;
    }

    /// <summary>作成した UI Document。</summary>
    public UIDocument Document
    {
        get
        {
            EnsureInitialized();
            return _document;
        }
    }

    /// <summary>メニューや overlay の画面スタック。</summary>
    public ScreenStack Stack
    {
        get
        {
            EnsureInitialized();
            return _stack;
        }
    }

    /// <summary>入力ゲート。</summary>
    public FrostInputGate InputGate
    {
        get
        {
            EnsureInitialized();
            return _inputGate;
        }
    }

    /// <summary>指定したレイヤーを返す。</summary>
    public VisualElement GetLayer(Layer layer)
    {
        EnsureInitialized();
        return _layers[(int)layer];
    }

    /// <summary>ビューを指定レイヤーへ登録する。</summary>
    public void RegisterView(Layer layer, VisualElement view)
    {
        if (view == null)
            throw new ArgumentNullException(nameof(view));

        GetLayer(layer).Add(view);
    }

    /// <summary>登録済みビューをルートから取り外す。</summary>
    public void UnregisterView(VisualElement view)
    {
        if (view == null)
            return;

        FrostHudLayoutManager.Unregister(view);
        view.RemoveFromHierarchy();
    }

    /// <summary>設定画面の HUD スケール・透明度・文字サイズ・高コントラスト・動きの軽減を Frost ルートへ反映する。</summary>
    public void ApplyDisplaySettings(ClientMenuSettings settings)
    {
        if (settings == null)
            return;

        EnsureInitialized();
        float hudScale = Mathf.Clamp(settings.GetValue(ClientSettingId.HudScale), 0.75f, 1.5f);
        if (_panelSettings != null)
        {
            _panelSettings.referenceResolution = new Vector2Int(
                Mathf.Max(640, Mathf.RoundToInt(1920f / hudScale)),
                Mathf.Max(360, Mathf.RoundToInt(1080f / hudScale)));
        }

        VisualElement root = _document?.rootVisualElement;
        if (root != null)
        {
            root.EnableInClassList("frost-large-text", settings.GetValue(ClientSettingId.LargeText) > 0f);
            root.EnableInClassList("frost-high-contrast", settings.GetValue(ClientSettingId.HighContrast) > 0f);
            root.EnableInClassList("frost-reduce-motion", settings.GetValue(ClientSettingId.ReduceMotion) > 0f);
        }

        VisualElement hudLayer = _layers[(int)Layer.Hud];
        if (hudLayer != null)
            hudLayer.style.opacity = Mathf.Clamp(settings.GetValue(ClientSettingId.HudOpacity), 0.2f, 1f);
    }

    /// <summary>画面を指定レイヤーに載せ、スタックの最上位にする。</summary>
    public void PushScreen(string name, VisualElement screen, Layer layer = Layer.Menu, bool modal = true, Focusable initialFocus = null)
    {
        EnsureInitialized();
        if (screen.parent != GetLayer(layer))
            GetLayer(layer).Add(screen);

        _stack.Push(screen, name, modal, initialFocus);
        if (!string.Equals(name, "frontend", StringComparison.Ordinal))
            GameplayUiAudio.PlayMenuOpen();
    }

    /// <summary>最上位の画面を閉じてレイヤーから取り外す。</summary>
    public VisualElement PopScreen()
    {
        EnsureInitialized();
        string poppedName = _stack.TopName;
        VisualElement screen = _stack.Pop();
        screen?.RemoveFromHierarchy();
        if (screen != null && !string.Equals(poppedName, "frontend", StringComparison.Ordinal))
            GameplayUiAudio.PlayMenuClose();
        return screen;
    }

    private void Awake() => EnsureInitialized();

    private void EnsureInitialized()
    {
        if (Instance == null)
            Instance = this;
        CreateDocument();
    }

    private void OnEnable()
    {
        if (_stack != null && _inputGate == null)
            _inputGate = new FrostInputGate(_stack);
    }

    private void OnDisable()
    {
        _inputGate?.Dispose();
        _inputGate = null;
    }

    private void Update()
    {
        if (_insetters == null)
            return;

        foreach (SafeAreaInsetter insetter in _insetters)
            insetter.Tick();
    }

    private void OnDestroy()
    {
        _inputGate?.Dispose();
        _inputGate = null;
        if (Instance == this)
            Instance = null;

        if (_documentHost != null)
            FrostPanelFactory.DestroyRuntimeObject(_documentHost);
        if (_panelSettings != null)
            FrostPanelFactory.DestroyRuntimeObject(_panelSettings);
    }

    private void CreateDocument()
    {
        if (_document != null)
            return;

        _documentHost = new GameObject("FrostUiDocument");
        _documentHost.transform.SetParent(transform, false);
        _document = _documentHost.AddComponent<UIDocument>();
        _panelSettings = FrostPanelFactory.CreatePanelSettings("FrostUiPanelSettings");
        _document.panelSettings = _panelSettings;

        VisualElement root = _document.rootVisualElement;
        root.name = "frost-root";
        root.AddToClassList("frost-root");
        root.pickingMode = PickingMode.Ignore;
        root.RegisterCallback<ClickEvent>(OnRootClickAudio, TrickleDown.TrickleDown);
        root.RegisterCallback<PointerEnterEvent>(OnRootHoverAudio, TrickleDown.TrickleDown);
        string[] names = { "world", "hud", "menu", "overlay", "debug" };
        for (int i = 0; i < names.Length; i++)
        {
            var layer = new VisualElement { name = names[i] + "-layer" };
            layer.AddToClassList("frost-layer");
            layer.pickingMode = PickingMode.Ignore;
            _layers[i] = layer;
            root.Add(layer);
        }

        // セーフエリアは hud・menu・overlay だけに反映する。
        _insetters = new[]
        {
            new SafeAreaInsetter(_layers[(int)Layer.Hud]),
            new SafeAreaInsetter(_layers[(int)Layer.Menu]),
            new SafeAreaInsetter(_layers[(int)Layer.Overlay]),
        };

        _stack = new ScreenStack(
            () => root.panel?.focusController?.focusedElement,
            element => element?.Focus());
        if (isActiveAndEnabled)
            _inputGate = new FrostInputGate(_stack);
    }

    private static void OnRootClickAudio(ClickEvent evt)
    {
        if (!Application.isPlaying || evt.target is not VisualElement current)
            return;

        while (current != null)
        {
            if (current.ClassListContains("frost-tab"))
                return;

            if (current is Button button)
            {
                if (!button.enabledInHierarchy)
                {
                    GameplayUiAudio.PlayError();
                    return;
                }

                string n = button.name ?? string.Empty;
                if (n.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("cancel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("back", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("quit", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    GameplayUiAudio.PlayCancel();
                }
                else if (button.ClassListContains("frost-btn--primary") ||
                         n.IndexOf("start", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         n.IndexOf("submit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         n.IndexOf("confirm", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    GameplayUiAudio.PlayConfirm();
                }
                else
                {
                    GameplayUiAudio.PlayClick();
                }

                return;
            }

            if (current is Toggle || current is RadioButton || current.ClassListContains("frost-item-tile"))
            {
                if (current.enabledInHierarchy)
                    GameplayUiAudio.PlayClick();
                return;
            }

            current = current.parent;
        }
    }

    private static void OnRootHoverAudio(PointerEnterEvent evt)
    {
        if (!Application.isPlaying || evt.target is not VisualElement target || !target.enabledInHierarchy)
            return;

        if (target is Button || target.ClassListContains("frost-tab"))
            GameplayUiAudio.PlayHover();
    }
}
