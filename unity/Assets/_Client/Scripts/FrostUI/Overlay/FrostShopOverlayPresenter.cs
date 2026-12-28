using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>
/// ショップ・合成台の画面中央オーバーレイ。
/// <see cref="FrostUiRoot.Layer.Overlay"/> へ積み、フォーカスを閉じ込める。
/// </summary>
public sealed class FrostShopOverlayPresenter : MonoBehaviour
{
    /// <summary>ScreenStack に積む画面名。</summary>
    public const string ScreenName = "ShopOverlay";

    private const string UxmlPath = "FrostUI/Overlay/FrostShopOverlay";

    /// <summary>表示中のモード。</summary>
    public enum Mode
    {
        None,
        Shop,
        Crafting,
    }

    private FrostUiRoot _uiRoot;
    private VisualElement _root;
    private VisualElement _panel;
    private Label _titleLabel;
    private Label _goldLabel;
    private Label _subLabel;
    private VisualElement _listHost;
    private VisualElement _closeAction;
    private ClientInventorySystem _inventorySystem;

    private Mode _mode = Mode.None;
    private bool _adventureMode;
    private Action<string> _craftOverride;
    private Action _onClosed;

    /// <summary>稼働中のインスタンス。</summary>
    public static FrostShopOverlayPresenter Instance { get; private set; }

    /// <summary>オーバーレイが開いているか。</summary>
    public bool IsOpen => _mode != Mode.None;

    /// <summary>現在表示中のモード。</summary>
    public Mode CurrentMode => _mode;

    /// <summary>ルート要素（テスト用）。</summary>
    public VisualElement RootElement => _root;

    private void Awake()
    {
        Instance = this;
    }

    private void OnDestroy()
    {
        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged -= OnInventoryChanged;

        Close();
        if (Instance == this)
            Instance = null;
    }

    private void Update()
    {
        if (!IsOpen)
            return;

        Keyboard keyboard = Keyboard.current;
        if (keyboard == null || HudInputGate.IsComposingText)
            return;

        if (_uiRoot?.Stack != null && _uiRoot.Stack.Top != _root)
            return;

        if (keyboard.escapeKey.wasPressedThisFrame)
            Close();
    }

    /// <summary>ショップ画面を開く。</summary>
    public void OpenShop(Action onClosed = null)
    {
        OpenInternal(Mode.Shop, adventureMode: false, craftOverride: null, onClosed);
    }

    /// <summary>合成台画面を開く。</summary>
    public void OpenCrafting(bool adventureMode = false, Action<string> craftOverride = null, Action onClosed = null)
    {
        OpenInternal(Mode.Crafting, adventureMode, craftOverride, onClosed);
    }

    /// <summary>オーバーレイを閉じる。</summary>
    public void Close()
    {
        if (!IsOpen)
            return;

        Action closedCallback = _onClosed;
        _mode = Mode.None;
        _adventureMode = false;
        _craftOverride = null;
        _onClosed = null;

        if (_uiRoot != null && _uiRoot.Stack != null && _uiRoot.Stack.Top == _root)
            _uiRoot.PopScreen();
        else
            _root?.RemoveFromHierarchy();

        closedCallback?.Invoke();
    }

    /// <summary>表示を最新のサーバー配信値で更新する。</summary>
    public void Refresh()
    {
        if (!IsOpen || _root == null)
            return;

        EnsureInventorySystem();
        if (_goldLabel != null)
            _goldLabel.text = FrostCharacterViewModel.FormatGold(_inventorySystem != null ? _inventorySystem.Gold : 0);

        if (_titleLabel != null)
            _titleLabel.text = _mode == Mode.Shop ? FrostText.ShopTitle : FrostText.CraftingTitle;

        if (_listHost == null)
            return;

        _listHost.Clear();
        if (_inventorySystem == null)
        {
            if (_subLabel != null)
                _subLabel.text = "接続情報を待っています。";
            return;
        }

        if (_mode == Mode.Shop)
            RenderShop();
        else
            RenderCrafting();
    }

    private void OpenInternal(Mode mode, bool adventureMode, Action<string> craftOverride, Action onClosed)
    {
        EnsureBuilt();
        EnsureInventorySystem();
        bool wasOpen = IsOpen;
        _mode = mode;
        _adventureMode = adventureMode;
        _craftOverride = craftOverride;
        _onClosed = onClosed;

        if (!wasOpen)
            _uiRoot.PushScreen(ScreenName, _root, FrostUiRoot.Layer.Overlay, modal: true, initialFocus: _closeAction ?? _panel);

        Refresh();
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

        _panel = _root.Q<VisualElement>("overlay-panel");
        _titleLabel = _root.Q<Label>("overlay-title");
        _goldLabel = _root.Q<Label>("overlay-gold");
        _subLabel = _root.Q<Label>("overlay-sub");
        _listHost = _root.Q<VisualElement>("overlay-list");
        _closeAction = _root.Q<VisualElement>("close-action");
        if (_closeAction != null)
        {
            _closeAction.focusable = true;
            _closeAction.RegisterCallback<ClickEvent>(_ => Close());
        }
    }

    private void RenderShop()
    {
        if (_subLabel != null)
            _subLabel.text = "商品または売却品をクリックして売買します。";

        AddSectionHeading("購入");
        List<FrostShopBuyRowState> buyRows = FrostShopViewModel.BuildBuyRows(_inventorySystem.GetShopEntries());
        if (buyRows.Count == 0)
        {
            AddNote("商品を読み込み中です");
        }
        else
        {
            for (int i = 0; i < buyRows.Count; i++)
            {
                FrostShopBuyRowState rowState = buyRows[i];
                string itemId = rowState.ItemId;
                AddRow("shop-buy-" + i, rowState.Title, rowState.SubText, rowState.PriceText,
                    () => _inventorySystem.RequestBuy(itemId));
            }
        }

        AddSectionHeading("売却");
        List<FrostShopSellRowState> sellRows = FrostShopViewModel.BuildSellRows(
            _inventorySystem.GetSlots(),
            _inventorySystem.GetItemDisplayEntries(),
            _inventorySystem.GetShopEntries());
        if (sellRows.Count == 0)
        {
            AddNote("売却できる所持品がありません");
        }
        else
        {
            for (int i = 0; i < sellRows.Count; i++)
            {
                FrostShopSellRowState rowState = sellRows[i];
                int slotIndex = rowState.SlotIndex;
                AddRow("shop-sell-" + i, rowState.Title, string.Empty, rowState.PriceText,
                    () => _inventorySystem.RequestSell(slotIndex));
            }
        }
    }

    private void RenderCrafting()
    {
        if (_subLabel != null)
        {
            _subLabel.text = _adventureMode
                ? "旅人の胴当てを仕立てます。素材数と防御比較はサーバー配信値です。"
                : "レシピを選んで合成を要求します。結果はサーバーの所持品同期で確定します。";
        }

        string filterId = _adventureMode ? AdventureWorldLayout.CraftingStationContentId : null;
        List<FrostCraftRecipeRowState> rows = FrostShopViewModel.BuildCraftRows(
            _inventorySystem.GetRecipes(),
            id => _inventorySystem.TryGetItemDisplay(id, out ClientItemDisplayView def) ? def : null,
            id => _inventorySystem.GetItemCount(id),
            _inventorySystem.GetEquippedFlatDefense(ClientEquipmentSlot.Body),
            filterId);

        if (rows.Count == 0)
        {
            AddNote("レシピを読み込み中です");
            return;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            FrostCraftRecipeRowState rowState = rows[i];
            string recipeId = rowState.RecipeId;
            AddRow("craft-recipe-" + i, rowState.Title, rowState.DetailText, "合成", () =>
            {
                if (_craftOverride != null)
                    _craftOverride(recipeId);
                else
                    _inventorySystem.RequestCraft(recipeId);
            });
        }
    }

    private void AddSectionHeading(string text)
    {
        var label = new Label(text);
        label.AddToClassList("frost-overlay__section");
        _listHost.Add(label);
    }

    private void AddNote(string text)
    {
        var label = new Label(text);
        label.AddToClassList("frost-note");
        _listHost.Add(label);
    }

    /// <summary>表示中の行をクリック相当で実行する（テスト検証用）。</summary>
    internal bool TryInvokeRow(string name)
    {
        VisualElement row = _listHost?.Q<VisualElement>(name);
        if (row?.userData is not Action action)
            return false;

        action.Invoke();
        return true;
    }

    private void AddRow(string name, string title, string subText, string rightText, Action onClick)
    {
        var row = new VisualElement { name = name, focusable = true, userData = onClick };
        row.AddToClassList("frost-row");
        row.RegisterCallback<ClickEvent>(_ => onClick?.Invoke());

        var left = new VisualElement { pickingMode = PickingMode.Ignore };
        left.AddToClassList("frost-overlay__row-left");
        var titleLabel = new Label(title) { pickingMode = PickingMode.Ignore };
        titleLabel.AddToClassList("frost-overlay__row-title");
        left.Add(titleLabel);

        if (!string.IsNullOrEmpty(subText))
        {
            var subLabel = new Label(subText) { pickingMode = PickingMode.Ignore };
            subLabel.AddToClassList("frost-overlay__row-sub");
            left.Add(subLabel);
        }

        var priceLabel = new Label(rightText) { pickingMode = PickingMode.Ignore };
        priceLabel.AddToClassList("frost-overlay__row-price");

        row.Add(left);
        row.Add(priceLabel);
        _listHost.Add(row);
    }

    private void EnsureInventorySystem()
    {
        ClientInventorySystem current = GetComponent<ClientInventorySystem>() ?? FindFirstObjectByType<ClientInventorySystem>();
        if (current == _inventorySystem)
            return;

        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged -= OnInventoryChanged;
        _inventorySystem = current;
        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged += OnInventoryChanged;
    }

    private void OnInventoryChanged()
    {
        if (IsOpen)
            Refresh();
    }

    private static VisualElement BuildFallbackTree()
    {
        var root = new VisualElement { name = "shop-overlay" };
        root.AddToClassList("frost-overlay");
        var panel = new VisualElement { name = "overlay-panel" };
        panel.AddToClassList("frost-overlay__panel");
        panel.AddToClassList("frost-glass");
        panel.Add(new Label { name = "overlay-title" });
        panel.Add(new Label { name = "overlay-gold" });
        panel.Add(new Label { name = "overlay-sub" });
        panel.Add(new VisualElement { name = "overlay-list" });
        var close = new VisualElement { name = "close-action" };
        panel.Add(close);
        root.Add(panel);
        return root;
    }
}
