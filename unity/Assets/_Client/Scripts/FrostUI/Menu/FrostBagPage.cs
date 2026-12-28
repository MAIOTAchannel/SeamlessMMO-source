using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>
/// Frost 統合メニューの「バッグ」ページ。
/// アバター寄りのカメラの横へ防御比較を重ね、右シートに分類・並び順・6 列アイコン格子・詳細欄を表示する。
/// </summary>
public sealed class FrostBagPage : MonoBehaviour, IFrostMenuPage
{
    private const string UxmlPath = "FrostUI/Menu/FrostBagPage";

    private static readonly (InventoryFilter Filter, string Label)[] FilterOptions =
    {
        (InventoryFilter.All, "すべて"),
        (InventoryFilter.Equipment, "装備"),
        (InventoryFilter.Consumable, "消耗品"),
        (InventoryFilter.Material, "素材"),
    };

    private static readonly (InventorySortField Field, string Label)[] SortOptions =
    {
        (InventorySortField.Name, "名前"),
        (InventorySortField.Count, "個数"),
        (InventorySortField.Category, "カテゴリ"),
    };

    private readonly List<Button> _filterButtons = new();
    private readonly List<Button> _sortButtons = new();
    private readonly List<FrostBagTileState> _tiles = new();
    private readonly List<FrostItemTile> _tileElements = new();

    private ClientInventorySystem _inventorySystem;
    private VisualElement _root;
    private VisualElement _filterRow;
    private Label _kindCountLabel;
    private VisualElement _sortRow;
    private Button _sortDirButton;
    private Label _emptyLabel;
    private VisualElement _tileGrid;
    private Label _detailName;
    private Label _detailMeta;
    private Label _detailDiff;
    private Label _detailStack;
    private Label _detailEquipped;
    private VisualElement _primaryAction;
    private Label _primaryActionLabel;
    private Label _discardHint;
    private Label _leftOverlayDiff;

    private InventoryFilter _filter = InventoryFilter.All;
    private InventorySortField _sortField = InventorySortField.Name;
    private bool _ascending = true;
    private int _selectedIndex = -1;
    private string _selectedItemId = string.Empty;
    private bool _isOpen;

    public string PageId => "bag";
    public string TabTitle => FrostText.MenuTabTitles[1];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.CloseUp;
    public string KeyHint => FrostText.BagKeyHint;
    public bool HasUnsavedChanges => false;

    /// <summary>現在表示中のタイル一覧（テスト用）。</summary>
    public IReadOnlyList<FrostBagTileState> DisplayedTiles => _tiles;

    /// <summary>現在選択中のアイテム ID（テスト用）。</summary>
    public string SelectedItemId => _selectedItemId;

    private void OnDestroy()
    {
        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged -= OnInventoryChanged;
    }

    public VisualElement BuildView()
    {
        if (_root != null)
            return _root;

        VisualTreeAsset template = Resources.Load<VisualTreeAsset>(UxmlPath);
        if (template != null)
        {
            _root = template.Instantiate();
            _root.AddToClassList("frost-bag");
        }
        else
        {
            _root = BuildFallbackTree();
        }

        _filterRow = _root.Q<VisualElement>("filter-row");
        _kindCountLabel = _root.Q<Label>("kind-count");
        _sortRow = _root.Q<VisualElement>("sort-row");
        _sortDirButton = _root.Q<Button>("sort-dir-btn");
        _emptyLabel = _root.Q<Label>("empty-label");
        _tileGrid = _root.Q<VisualElement>("tile-grid");
        _detailName = _root.Q<Label>("detail-name");
        _detailMeta = _root.Q<Label>("detail-meta");
        _detailDiff = _root.Q<Label>("detail-diff");
        _detailStack = _root.Q<Label>("detail-stack");
        _detailEquipped = _root.Q<Label>("detail-equipped");
        _primaryAction = _root.Q<VisualElement>("primary-action");
        _primaryActionLabel = _root.Q<Label>("primary-action-label");
        _discardHint = _root.Q<Label>("discard-hint");

        if (_emptyLabel != null)
            _emptyLabel.text = FrostText.BagEmpty;
        if (_discardHint != null)
            _discardHint.text = FrostText.BagDiscardHint;

        BuildFilterButtons();
        BuildSortButtons();

        if (_sortDirButton != null)
        {
            _sortDirButton.clicked += () =>
            {
                _ascending = !_ascending;
                Refresh();
            };
        }

        if (_primaryAction != null)
        {
            _primaryAction.focusable = true;
            _primaryAction.RegisterCallback<ClickEvent>(_ => ExecutePrimaryAction());
        }

        return _root;
    }

    public VisualElement BuildLeftOverlay()
    {
        _leftOverlayDiff = new Label { name = "bag-left-diff", pickingMode = PickingMode.Ignore };
        _leftOverlayDiff.AddToClassList("frost-bag__overlay-diff");
        _leftOverlayDiff.AddToClassList("frost-hidden");
        return _leftOverlayDiff;
    }

    public void OnOpened()
    {
        _isOpen = true;
        EnsureInventorySystem();
        Refresh();
    }

    public void OnClosed()
    {
        _isOpen = false;
    }

    public void DiscardUnsavedChanges() { }

    public void Refresh()
    {
        if (_root == null)
            return;

        EnsureInventorySystem();
        SyncFilterAndSortButtons();

        IReadOnlyList<ClientInventorySlotView> rawSlots = _inventorySystem != null
            ? _inventorySystem.GetSlots()
            : Array.Empty<ClientInventorySlotView>();
        IReadOnlyList<ClientItemDisplayView> catalog = _inventorySystem != null
            ? _inventorySystem.GetItemDisplayEntries()
            : Array.Empty<ClientItemDisplayView>();

        IReadOnlyList<GroupedInventoryListEntry> allEntries = InventoryListViewModel.BuildGrouped(
            rawSlots, catalog, InventoryFilter.All, _sortField, _ascending);
        if (_kindCountLabel != null)
            _kindCountLabel.text = $"所持種類数: {allEntries.Count}";

        List<FrostBagTileState> tiles = FrostBagViewModel.BuildTiles(
            rawSlots,
            catalog,
            _filter,
            _sortField,
            _ascending,
            slot => _inventorySystem != null ? _inventorySystem.GetEquipped(slot) : string.Empty);

        _tiles.Clear();
        _tiles.AddRange(tiles);
        ResolveSelectionAfterReload();
        RebuildGrid();
        RefreshDetail(catalog);
    }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null || _tiles.Count == 0)
            return false;

        int next = _selectedIndex;
        if (keyboard.leftArrowKey.wasPressedThisFrame)
            next = Mathf.Max(0, (_selectedIndex < 0 ? 0 : _selectedIndex) - 1);
        else if (keyboard.rightArrowKey.wasPressedThisFrame)
            next = Mathf.Min(_tiles.Count - 1, (_selectedIndex < 0 ? 0 : _selectedIndex) + 1);
        else if (keyboard.upArrowKey.wasPressedThisFrame)
            next = Mathf.Max(0, (_selectedIndex < 0 ? 0 : _selectedIndex) - FrostBagViewModel.GridColumns);
        else if (keyboard.downArrowKey.wasPressedThisFrame)
            next = Mathf.Min(_tiles.Count - 1, (_selectedIndex < 0 ? 0 : _selectedIndex) + FrostBagViewModel.GridColumns);

        if (next != _selectedIndex && next >= 0 && next < _tiles.Count)
        {
            SelectIndex(next);
            return true;
        }

        if (keyboard.fKey.wasPressedThisFrame)
        {
            ExecutePrimaryAction();
            return true;
        }

        return false;
    }

    /// <summary>分類フィルタを変更する。</summary>
    public void SetFilter(InventoryFilter filter)
    {
        _filter = filter;
        Refresh();
    }

    /// <summary>並び順を変更する。</summary>
    public void SetSort(InventorySortField field, bool ascending)
    {
        _sortField = field;
        _ascending = ascending;
        Refresh();
    }

    /// <summary>指定タイルを選択する。</summary>
    public void SelectIndex(int index)
    {
        if (index < 0 || index >= _tiles.Count)
        {
            _selectedIndex = -1;
            _selectedItemId = string.Empty;
        }
        else
        {
            _selectedIndex = index;
            _selectedItemId = _tiles[index].ItemId;
        }

        for (int i = 0; i < _tileElements.Count; i++)
            _tileElements[i].SetSelected(i == _selectedIndex);

        IReadOnlyList<ClientItemDisplayView> catalog = _inventorySystem != null
            ? _inventorySystem.GetItemDisplayEntries()
            : Array.Empty<ClientItemDisplayView>();
        RefreshDetail(catalog);
    }

    private void ExecutePrimaryAction()
    {
        if (_inventorySystem == null || _selectedIndex < 0 || _selectedIndex >= _tiles.Count)
            return;

        FrostBagTileState tile = _tiles[_selectedIndex];
        bool equipable = tile.Category == ClientItemCategory.Equipment && tile.EquipSlot.HasValue;
        if (equipable && !IsAdventureEquipAllowed(tile.PrimarySlotIndex))
            return;

        _inventorySystem.RequestPrimaryAction(tile.PrimarySlotIndex);
    }

    /// <summary>指定アイテムを選択状態にする（受入試験・自動操作用）。</summary>
    public bool TrySelectItemForPrimaryAction(string itemId, out string readiness)
    {
        if (string.IsNullOrEmpty(itemId))
        {
            readiness = "invalid-item-id";
            return false;
        }

        if (_root == null || !_isOpen)
        {
            readiness = "bag-page-not-open";
            return false;
        }

        Refresh();
        for (int i = 0; i < _tiles.Count; i++)
        {
            if (!string.Equals(_tiles[i].ItemId, itemId, StringComparison.Ordinal))
                continue;

            SelectIndex(i);
            readiness = "bag-row-selected";
            return true;
        }

        readiness = "bag-item-not-found";
        return false;
    }

    /// <summary>選択中アイテムの主操作を実行する（受入試験・自動操作用）。</summary>
    public bool TryClickSelectedPrimaryAction(string itemId, out string readiness)
    {
        if (_inventorySystem == null)
        {
            readiness = "inventory-not-ready";
            return false;
        }

        if (_selectedIndex < 0 || _selectedIndex >= _tiles.Count ||
            !string.Equals(_tiles[_selectedIndex].ItemId, itemId, StringComparison.Ordinal))
        {
            readiness = "bag-item-not-selected";
            return false;
        }

        FrostBagTileState tile = _tiles[_selectedIndex];
        bool equipable = tile.Category == ClientItemCategory.Equipment && tile.EquipSlot.HasValue;
        if (equipable && !IsAdventureEquipAllowed(tile.PrimarySlotIndex))
        {
            readiness = "adventure-equip-blocked";
            return false;
        }

        ExecutePrimaryAction();
        readiness = "bag-primary-action-clicked";
        return true;
    }

    private bool IsAdventureEquipAllowed(int slotIndex)
    {
        Client client = FindFirstObjectByType<Client>();
        return client == null || !client.IsAdventureOperationMode || client.CanRequestAdventureEquip(slotIndex);
    }

    private void BuildFilterButtons()
    {
        _filterButtons.Clear();
        _filterRow?.Clear();
        if (_filterRow == null)
            return;

        for (int i = 0; i < FilterOptions.Length; i++)
        {
            InventoryFilter filter = FilterOptions[i].Filter;
            var btn = new Button(() => SetFilter(filter))
            {
                name = "filter-" + filter,
                text = FilterOptions[i].Label,
            };
            btn.AddToClassList("frost-bag__chip");
            _filterButtons.Add(btn);
            _filterRow.Add(btn);
        }
    }

    private void BuildSortButtons()
    {
        _sortButtons.Clear();
        _sortRow?.Clear();
        if (_sortRow == null)
            return;

        for (int i = 0; i < SortOptions.Length; i++)
        {
            InventorySortField field = SortOptions[i].Field;
            var btn = new Button(() =>
            {
                _sortField = field;
                Refresh();
            })
            {
                name = "sort-" + field,
                text = SortOptions[i].Label,
            };
            btn.AddToClassList("frost-bag__chip");
            _sortButtons.Add(btn);
            _sortRow.Add(btn);
        }
    }

    private void SyncFilterAndSortButtons()
    {
        for (int i = 0; i < _filterButtons.Count; i++)
            _filterButtons[i].EnableInClassList("frost-bag__chip--active", FilterOptions[i].Filter == _filter);

        for (int i = 0; i < _sortButtons.Count; i++)
            _sortButtons[i].EnableInClassList("frost-bag__chip--active", SortOptions[i].Field == _sortField);

        if (_sortDirButton != null)
            _sortDirButton.text = _ascending ? "昇順" : "降順";
    }

    private void ResolveSelectionAfterReload()
    {
        if (!string.IsNullOrEmpty(_selectedItemId))
        {
            for (int i = 0; i < _tiles.Count; i++)
            {
                if (string.Equals(_tiles[i].ItemId, _selectedItemId, StringComparison.Ordinal))
                {
                    _selectedIndex = i;
                    return;
                }
            }
        }

        if (_tiles.Count > 0)
        {
            _selectedIndex = 0;
            _selectedItemId = _tiles[0].ItemId;
        }
        else
        {
            _selectedIndex = -1;
            _selectedItemId = string.Empty;
        }
    }

    private void RebuildGrid()
    {
        _tileElements.Clear();
        _tileGrid?.Clear();

        bool empty = _tiles.Count == 0;
        _emptyLabel?.EnableInClassList("frost-hidden", !empty);
        if (_tileGrid == null || empty)
            return;

        for (int i = 0; i < _tiles.Count; i++)
        {
            int idx = i;
            FrostBagTileState state = _tiles[i];
            var tile = new FrostItemTile { name = "bag-tile-" + i };
            tile.AddToClassList("frost-bag__tile");
            tile.SetItem(state.Name, state.IconKey, (int)Math.Min(int.MaxValue, state.TotalCount), state.IsEquipped, state.TileCategory);
            tile.SetSelected(i == _selectedIndex);
            tile.RegisterCallback<ClickEvent>(evt => OnTileClicked(idx, evt.shiftKey));
            _tileElements.Add(tile);
            _tileGrid.Add(tile);
        }
    }

    private void OnTileClicked(int index, bool shiftPressed)
    {
        if (index < 0 || index >= _tiles.Count)
            return;

        Keyboard keyboard = Keyboard.current;
        bool discard = shiftPressed || (keyboard != null && (keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed));
        if (discard)
        {
            _inventorySystem?.RequestDiscard(_tiles[index].PrimarySlotIndex);
            return;
        }

        SelectIndex(index);
    }

    private void RefreshDetail(IReadOnlyList<ClientItemDisplayView> catalog)
    {
        FrostBagTileState? selected = _selectedIndex >= 0 && _selectedIndex < _tiles.Count
            ? _tiles[_selectedIndex]
            : (FrostBagTileState?)null;
        bool adventureAllowed = !selected.HasValue || IsAdventureEquipAllowed(selected.Value.PrimarySlotIndex);

        FrostBagDetailState detail = FrostBagViewModel.BuildDetail(
            selected,
            catalog,
            slot => _inventorySystem != null ? _inventorySystem.GetEquipped(slot) : string.Empty,
            slot => _inventorySystem != null ? _inventorySystem.GetEquippedFlatDefense(slot) : 0,
            adventureAllowed);

        if (_detailName != null) _detailName.text = detail.Name;
        if (_detailMeta != null) _detailMeta.text = detail.CategoryAndSlotText;
        if (_detailStack != null) _detailStack.text = detail.StackText;

        if (_detailDiff != null)
        {
            bool hasDiff = !string.IsNullOrEmpty(detail.DefenseDiffText);
            _detailDiff.text = detail.DefenseDiffText;
            _detailDiff.EnableInClassList("frost-hidden", !hasDiff);
            _detailDiff.EnableInClassList("frost-bag__detail-diff--up", detail.DefenseDelta > 0);
            _detailDiff.EnableInClassList("frost-bag__detail-diff--down", detail.DefenseDelta < 0);
        }

        if (_detailEquipped != null)
        {
            bool hasEquipped = !string.IsNullOrEmpty(detail.CurrentEquippedText);
            _detailEquipped.text = detail.CurrentEquippedText;
            _detailEquipped.EnableInClassList("frost-hidden", !hasEquipped);
        }

        if (_primaryActionLabel != null)
            _primaryActionLabel.text = detail.PrimaryActionLabel;
        _primaryAction?.EnableInClassList("frost-page__action--disabled", !detail.PrimaryActionEnabled);

        if (_leftOverlayDiff != null)
        {
            bool showOverlay = !string.IsNullOrEmpty(detail.LeftOverlayDiffText);
            _leftOverlayDiff.text = detail.LeftOverlayDiffText;
            _leftOverlayDiff.EnableInClassList("frost-hidden", !showOverlay);
        }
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
        if (_isOpen)
            Refresh();
    }

    private static VisualElement BuildFallbackTree()
    {
        var root = new VisualElement { name = "bag-page" };
        root.AddToClassList("frost-bag");
        root.Add(new VisualElement { name = "filter-row" });
        root.Add(new Label { name = "kind-count" });
        root.Add(new VisualElement { name = "sort-row" });
        root.Add(new Button { name = "sort-dir-btn" });
        root.Add(new Label { name = "empty-label" });
        root.Add(new VisualElement { name = "tile-grid" });
        root.Add(new Label { name = "detail-name" });
        root.Add(new Label { name = "detail-meta" });
        root.Add(new Label { name = "detail-diff" });
        root.Add(new Label { name = "detail-stack" });
        root.Add(new Label { name = "detail-equipped" });
        var action = new VisualElement { name = "primary-action" };
        action.Add(new Label { name = "primary-action-label" });
        root.Add(action);
        root.Add(new Label { name = "discard-hint" });
        return root;
    }
}
