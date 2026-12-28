using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>
/// Frost 統合メニューの枠。上部に 11 タブと所持金、左に霧の空と 3D アバター、右に白いガラスシートを置く。
/// </summary>
public sealed class FrostMenuShellPresenter : MonoBehaviour
{
    /// <summary>ScreenStack に積む画面名。</summary>
    public const string ScreenName = "Menu";

    private const string UxmlPath = "FrostUI/Menu/FrostMenuShell";

    private readonly List<IFrostMenuPage> _pages = new();
    private readonly List<VisualElement> _pageViews = new();
    private readonly List<VisualElement> _pageOverlays = new();
    private readonly List<string> _tabTitles = new();

    private FrostUiRoot _uiRoot;
    private VisualElement _root;
    private FrostTabs _tabs;
    private Label _goldLabel;
    private VisualElement _stage;
    private FrostAvatarView _avatarView;
    private VisualElement _leftOverlayHost;
    private VisualElement _sheet;
    private VisualElement _pageHost;
    private Label _keyHintLabel;
    private ClientInventorySystem _inventorySystem;

    private bool _isOpen;
    private int _selectedIndex = -1;
    private bool _switchingTab;
    private int _suppressInputFrame = -1;

    /// <summary>現在稼働中のメニュー枠。</summary>
    public static FrostMenuShellPresenter Instance { get; private set; }

    /// <summary>メニューが開いているか。</summary>
    public bool IsOpen => _isOpen;

    /// <summary>選択中のタブ番号。</summary>
    public int SelectedTabIndex => _selectedIndex;

    /// <summary>登録済みページ一覧。</summary>
    public IReadOnlyList<IFrostMenuPage> Pages => _pages;

    /// <summary>メニューのルート要素（テスト検証用）。</summary>
    public VisualElement RootElement => _root;

    /// <summary>アバター表示要素。</summary>
    public FrostAvatarView AvatarView => _avatarView;

    /// <summary>
    /// 未保存の変更がある状態でタブ切替・閉じる操作が来たときの確認ハンドラ。
    /// 引数の <see cref="Action"/> を呼ぶと操作を続行する（F9 の確認ダイアログが接続する）。
    /// 未設定なら即座に破棄して続行する。
    /// </summary>
    public Action<Action> UnsavedChangesGuard { get; set; }

    private void Awake()
    {
        Instance = this;
    }

    private void Start()
    {
        EnsureBuilt();
    }

    private void OnDestroy()
    {
        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged -= OnInventoryChanged;

        CloseImmediate();
        _avatarView?.Release();
        if (Instance == this)
            Instance = null;
    }

    private void Update()
    {
        EnsureInventorySubscription();
        HandleInput();
        if (_isOpen && _avatarView != null)
            _avatarView.Refresh();
    }

    /// <summary>初期化されていなければメニュー枠と登録ページを構築する。</summary>
    public void EnsureBuilt()
    {
        if (_root != null)
            return;

        _uiRoot = FrostUiRoot.EnsureInstance();
        VisualTreeAsset template = Resources.Load<VisualTreeAsset>(UxmlPath);
        if (template != null)
        {
            _root = template.Instantiate();
            _root.AddToClassList("frost-menu");
        }
        else
        {
            _root = BuildFallbackTree();
        }

        VisualElement skyHost = _root.Q<VisualElement>("sky-host");
        if (skyHost != null && skyHost.childCount == 0)
            skyHost.Add(new FrostSkyBackground());

        VisualElement tabsHost = _root.Q<VisualElement>("tabs-host");
        _tabs = new FrostTabs { name = "menu-tabs" };
        _tabs.SelectedChanged += OnTabSelected;
        tabsHost?.Add(_tabs);

        _goldLabel = _root.Q<Label>("gold");
        _stage = _root.Q<VisualElement>("stage");
        VisualElement avatarHost = _root.Q<VisualElement>("avatar-host");
        _avatarView = new FrostAvatarView { name = "frost-avatar-view" };
        avatarHost?.Add(_avatarView);

        _leftOverlayHost = _root.Q<VisualElement>("left-overlay");
        _sheet = _root.Q<VisualElement>("sheet");
        _pageHost = _root.Q<VisualElement>("page-host");
        _keyHintLabel = _root.Q<Label>("key-hint");

        CollectPages();
        RefreshGold();
    }

    /// <summary>外部からページ一覧を再構築する（テストや動的追加後用）。</summary>
    public void RebuildPages()
    {
        EnsureBuilt();
        CollectPages();
    }

    /// <summary>メニューを開く。<paramref name="tabIndex"/> が 0 以上ならそのタブを選ぶ。</summary>
    public void Open(int tabIndex = -1)
    {
        EnsureBuilt();
        if (_pages.Count == 0)
            CollectPages();

        if (!_isOpen)
        {
            _isOpen = true;
            _suppressInputFrame = Time.frameCount;
            _uiRoot.PushScreen(ScreenName, _root, FrostUiRoot.Layer.Menu, modal: true, initialFocus: _tabs);
        }

        RefreshGold();
        int target = tabIndex >= 0 && tabIndex < _pages.Count
            ? tabIndex
            : (_selectedIndex >= 0 && _selectedIndex < _pages.Count ? _selectedIndex : 0);
        ApplyPageSelection(target, forceNotify: true);
    }

    /// <summary>メニューを閉じる。未保存の変更がある場合は <see cref="UnsavedChangesGuard"/> へ委ねる。</summary>
    public void Close(bool force = false)
    {
        if (!_isOpen)
            return;

        IFrostMenuPage active = ActivePage();
        if (!force && active != null && active.HasUnsavedChanges)
        {
            ConfirmLeaveCurrentPage(active, CloseImmediate);
            return;
        }

        CloseImmediate();
    }

    /// <summary>ページ ID またはタブ名（例: "character" / "キャラクター" / "クエスト"）でメニューを開く。</summary>
    public bool TryOpenPage(string pageIdOrTitle)
    {
        if (string.IsNullOrEmpty(pageIdOrTitle))
            return false;

        EnsureBuilt();
        int index = FindPageIndex(pageIdOrTitle);
        if (index < 0)
            return false;

        Open(index);
        return true;
    }

    /// <summary>指定タブへ切り替える（未保存チェックあり）。</summary>
    public void RequestSelectTab(int index)
    {
        if (index < 0 || index >= _pages.Count || index == _selectedIndex)
            return;

        IFrostMenuPage active = ActivePage();
        if (_isOpen && active != null && active.HasUnsavedChanges)
        {
            ConfirmLeaveCurrentPage(active, () => ApplyPageSelection(index, forceNotify: false));
            return;
        }

        ApplyPageSelection(index, forceNotify: false);
    }

    /// <summary>UI配置編集中の半透過・操作透過表示を切り替える。</summary>
    public void SetLayoutEditingPresentation(bool active)
    {
        if (_root == null)
            return;

        _root.EnableInClassList("frost-menu--layout-edit", active);
        _root.pickingMode = active ? PickingMode.Ignore : PickingMode.Position;
        VisualElement menuShell = _root.Q<VisualElement>("menu-shell");
        if (menuShell != null)
            menuShell.pickingMode = active ? PickingMode.Ignore : PickingMode.Position;
        VisualElement body = _root.Q<VisualElement>("body");
        if (body != null)
            body.pickingMode = active ? PickingMode.Ignore : PickingMode.Position;
    }

    private void ConfirmLeaveCurrentPage(IFrostMenuPage active, Action onConfirmed)
    {
        if (UnsavedChangesGuard != null)
        {
            UnsavedChangesGuard(() =>
            {
                active.DiscardUnsavedChanges();
                onConfirmed?.Invoke();
            });
            return;
        }

        FrostConfirmDialog confirmDialog = FrostConfirmDialog.FindActive();
        if (confirmDialog != null)
        {
            Action onSave = active is IFrostSaveableMenuPage saveable
                ? () =>
                {
                    saveable.SaveUnsavedChanges();
                    onConfirmed?.Invoke();
                }
                : null;

            confirmDialog.ShowUnsavedChanges(
                onSave,
                onDiscard: () =>
                {
                    active.DiscardUnsavedChanges();
                    onConfirmed?.Invoke();
                },
                onCancel: null);
            return;
        }

        active.DiscardUnsavedChanges();
        onConfirmed?.Invoke();
    }

    private void CloseImmediate()
    {
        if (!_isOpen)
            return;

        SetLayoutEditingPresentation(false);
        ActivePage()?.OnClosed();
        _avatarView?.Release();
        _isOpen = false;
        if (_uiRoot != null && _uiRoot.Stack != null && _uiRoot.Stack.Top == _root)
            _uiRoot.PopScreen();
        else
            _root?.RemoveFromHierarchy();
    }

    private void CollectPages()
    {
        _pages.Clear();
        _pageViews.Clear();
        _pageOverlays.Clear();
        _tabTitles.Clear();
        _pageHost?.Clear();
        _leftOverlayHost?.Clear();

        var foundByTitle = new Dictionary<string, IFrostMenuPage>(StringComparer.Ordinal);
        MonoBehaviour[] components = GetComponents<MonoBehaviour>();
        for (int i = 0; i < components.Length; i++)
        {
            if (components[i] is IFrostMenuPage page && !string.IsNullOrEmpty(page.TabTitle))
                foundByTitle[page.TabTitle] = page;
        }

        for (int i = 0; i < FrostText.MenuTabTitles.Length; i++)
        {
            string title = FrostText.MenuTabTitles[i];
            if (!foundByTitle.TryGetValue(title, out IFrostMenuPage page))
                page = new PlaceholderMenuPage(title);

            RegisterPageInternal(page);
        }

        _switchingTab = true;
        _tabs.SetTabs(_tabTitles);
        _switchingTab = false;
        _selectedIndex = -1;
        if (_pages.Count > 0)
            ApplyPageSelection(0, forceNotify: false);
    }

    private void RegisterPageInternal(IFrostMenuPage page)
    {
        _pages.Add(page);
        _tabTitles.Add(page.TabTitle);

        VisualElement view = page.BuildView() ?? new VisualElement();
        view.AddToClassList("frost-hidden");
        _pageHost?.Add(view);
        _pageViews.Add(view);

        VisualElement overlay = page.BuildLeftOverlay();
        if (overlay != null)
        {
            overlay.AddToClassList("frost-hidden");
            _leftOverlayHost?.Add(overlay);
        }

        _pageOverlays.Add(overlay);
    }

    private void OnTabSelected(int index)
    {
        if (_switchingTab)
            return;

        if (index == _selectedIndex)
            return;

        IFrostMenuPage active = ActivePage();
        if (_isOpen && active != null && active.HasUnsavedChanges)
        {
            // タブ表示を現在位置へ戻してから確認する。
            _switchingTab = true;
            _tabs.Select(_selectedIndex);
            _switchingTab = false;
            ConfirmLeaveCurrentPage(active, () => ApplyPageSelection(index, forceNotify: false));
            return;
        }

        ApplyPageSelection(index, forceNotify: false);
    }

    private void ApplyPageSelection(int index, bool forceNotify)
    {
        if (index < 0 || index >= _pages.Count)
            return;

        if (_selectedIndex == index && !forceNotify)
            return;

        if (_isOpen && _selectedIndex >= 0 && _selectedIndex < _pages.Count && _selectedIndex != index)
            _pages[_selectedIndex].OnClosed();

        _selectedIndex = index;
        _switchingTab = true;
        _tabs.Select(index);
        _switchingTab = false;

        for (int i = 0; i < _pageViews.Count; i++)
        {
            bool active = i == index;
            _pageViews[i]?.EnableInClassList("frost-hidden", !active);
            _pageOverlays[i]?.EnableInClassList("frost-hidden", !active);
        }

        IFrostMenuPage current = _pages[index];
        bool hideStage = current.AvatarCameraMode == FrostAvatarCameraMode.Hidden;
        _stage?.EnableInClassList("frost-hidden", hideStage);
        _sheet?.EnableInClassList("frost-menu__sheet--wide", hideStage);
        if (_avatarView != null)
        {
            _avatarView.SetCameraMode(current.AvatarCameraMode);
            if (_isOpen && !hideStage)
                _avatarView.Refresh(force: true);
        }

        if (_keyHintLabel != null)
        {
            _keyHintLabel.text = string.IsNullOrEmpty(current.KeyHint)
                ? FrostText.MenuDefaultKeyHint
                : current.KeyHint;
        }

        if (_isOpen)
        {
            current.OnOpened();
            current.Refresh();
        }
    }

    private void HandleInput()
    {
        Keyboard keyboard = Keyboard.current;
        if (keyboard == null)
            return;

        if (HudInputGate.IsComposingText)
            return;

        // 自分より上位のオーバーレイ（ショップや確認ダイアログ等）が開いているときは入力を譲る。
        if (_isOpen && _uiRoot?.Stack != null && _uiRoot.Stack.Top != _root)
            return;

        if (!_isOpen && HudInputGate.IsModalOpen)
            return;

        Key menuKey = ClientSettingsService.Instance != null
            ? ClientSettingsService.Instance.GetBoundKey(ClientSettingId.MenuKey)
            : Key.Escape;

        if (menuKey != Key.None && keyboard[menuKey].wasPressedThisFrame)
        {
            if (_isOpen)
                Close();
            else
                Open();
            return;
        }

        if (!_isOpen)
            return;

        if (Time.frameCount == _suppressInputFrame)
            return;

        if (menuKey != Key.Escape && keyboard.escapeKey.wasPressedThisFrame)
        {
            Close();
            return;
        }

        if (!IsTextFieldFocused())
        {
            if (keyboard.qKey.wasPressedThisFrame)
            {
                RequestSelectTab(FrostTabs.Wrap(_selectedIndex, -1, _pages.Count));
                return;
            }

            if (keyboard.eKey.wasPressedThisFrame)
            {
                RequestSelectTab(FrostTabs.Wrap(_selectedIndex, 1, _pages.Count));
                return;
            }
        }

        IFrostMenuPage active = ActivePage();
        if (active != null && active.HandleInput(keyboard))
            active.Refresh();
    }

    private bool IsTextFieldFocused()
    {
        Focusable focused = _root?.panel?.focusController?.focusedElement;
        return focused is TextInputBaseField<string>;
    }

    private IFrostMenuPage ActivePage()
        => _selectedIndex >= 0 && _selectedIndex < _pages.Count ? _pages[_selectedIndex] : null;

    private int FindPageIndex(string pageIdOrTitle)
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            if (string.Equals(_pages[i].PageId, pageIdOrTitle, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(_pages[i].TabTitle, pageIdOrTitle, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private void EnsureInventorySubscription()
    {
        ClientInventorySystem current = GetComponent<ClientInventorySystem>() ?? FindFirstObjectByType<ClientInventorySystem>();
        if (current == _inventorySystem)
            return;

        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged -= OnInventoryChanged;

        _inventorySystem = current;
        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged += OnInventoryChanged;

        RefreshGold();
    }

    private void OnInventoryChanged()
    {
        RefreshGold();
    }

    private void RefreshGold()
    {
        if (_goldLabel == null)
            return;

        long gold = _inventorySystem != null ? _inventorySystem.Gold : 0;
        _goldLabel.text = FrostCharacterViewModel.FormatGold(gold);
    }

    private static VisualElement BuildFallbackTree()
    {
        var root = new VisualElement { name = "menu-shell" };
        root.AddToClassList("frost-menu");
        var skyHost = new VisualElement { name = "sky-host", pickingMode = PickingMode.Ignore };
        skyHost.AddToClassList("frost-menu__bg");
        var top = new VisualElement { name = "top-bar" };
        top.AddToClassList("frost-menu__top");
        var tabsHost = new VisualElement { name = "tabs-host" };
        tabsHost.AddToClassList("frost-menu__tabs");
        var gold = new Label { name = "gold" };
        gold.AddToClassList("frost-menu__gold");
        top.Add(tabsHost);
        top.Add(gold);

        var body = new VisualElement { name = "body" };
        body.AddToClassList("frost-menu__body");
        var stage = new VisualElement { name = "stage" };
        stage.AddToClassList("frost-menu__stage");
        var avatarHost = new VisualElement { name = "avatar-host" };
        avatarHost.AddToClassList("frost-avatar");
        var leftOverlay = new VisualElement { name = "left-overlay", pickingMode = PickingMode.Ignore };
        leftOverlay.AddToClassList("frost-menu__left-overlay");
        stage.Add(avatarHost);
        stage.Add(leftOverlay);

        var sheet = new VisualElement { name = "sheet" };
        sheet.AddToClassList("frost-menu__sheet");
        sheet.AddToClassList("frost-glass");
        var pageHost = new VisualElement { name = "page-host" };
        pageHost.AddToClassList("frost-menu__page-host");
        sheet.Add(pageHost);

        body.Add(stage);
        body.Add(sheet);

        var footer = new VisualElement { name = "footer", pickingMode = PickingMode.Ignore };
        footer.AddToClassList("frost-menu__footer");
        var keyHint = new Label { name = "key-hint", pickingMode = PickingMode.Ignore };
        keyHint.AddToClassList("frost-menu__keyhint");
        footer.Add(keyHint);

        root.Add(skyHost);
        root.Add(top);
        root.Add(body);
        root.Add(footer);
        return root;
    }

    private sealed class PlaceholderMenuPage : IFrostMenuPage
    {
        public PlaceholderMenuPage(string tabTitle)
        {
            TabTitle = tabTitle;
            PageId = tabTitle;
        }

        public string PageId { get; }
        public string TabTitle { get; }
        public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
        public string KeyHint => FrostText.MenuDefaultKeyHint;
        public bool HasUnsavedChanges => false;

        public VisualElement BuildView()
        {
            var root = new VisualElement();
            root.AddToClassList("frost-page");
            var title = new Label(TabTitle);
            title.AddToClassList("frost-page__title");
            var note = new Label(FrostText.PagePreparing);
            note.AddToClassList("frost-page__sub");
            root.Add(title);
            root.Add(note);
            return root;
        }

        public VisualElement BuildLeftOverlay() => null;
        public void OnOpened() { }
        public void OnClosed() { }
        public void Refresh() { }
        public void DiscardUnsavedChanges() { }
        public bool HandleInput(Keyboard keyboard) => false;
    }
}
