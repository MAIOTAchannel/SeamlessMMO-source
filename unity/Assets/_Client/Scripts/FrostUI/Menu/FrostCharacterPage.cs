using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>
/// Frost 統合メニューの「キャラクター」ページ。
/// 左側オーバーレイに 3 部位の装備タイル（クリックで外す）、右シートにステータス・職切替・スキル枠 6 箇所・装備候補・スキル一覧を表示する。
/// サーバー配信値のみを描画し、操作時は要求パケット送信のみを行う。
/// </summary>
public sealed class FrostCharacterPage : MonoBehaviour, IFrostMenuPage
{
    private const string UxmlPath = "FrostUI/Menu/FrostCharacterPage";
    private const float CooldownRefreshIntervalSec = 0.2f;

    private static readonly Key[] LoadoutSlotKeys =
    {
        Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6,
    };

    private readonly List<Button> _classButtons = new();
    private readonly List<FrostSkillOrb> _loadoutOrbs = new();
    private readonly List<EquipSlotView> _equipSlotViews = new();
    private readonly List<FrostEquipCandidateState> _flatCandidates = new();
    private readonly List<FrostCharacterSkillRowState> _skillRows = new();

    private ClientStatusSystem _statusSystem;
    private ClientSkillSystem _skillSystem;
    private ClientInventorySystem _inventorySystem;

    private VisualElement _root;
    private Label _classTitle;
    private Label _levelLabel;
    private Label _expValueLabel;
    private FrostBar _expBar;
    private Label _statHp;
    private Label _statMp;
    private Label _statAtk;
    private Label _statDef;
    private VisualElement _classSelector;
    private VisualElement _loadoutRow;
    private Label _equipHeading;
    private VisualElement _equipCandidateList;
    private VisualElement _skillList;

    private int _selectedSkillIndex;
    private int _armedLoadoutSlot = -1;
    private ClientEquipmentSlot? _selectedEquipSlot;
    private bool _isOpen;
    private float _nextCooldownRefresh;

    public string PageId => "character";
    public string TabTitle => FrostText.MenuTabTitles[0];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.FullBody;
    public string KeyHint => FrostText.CharacterKeyHint;
    public bool HasUnsavedChanges => false;

    /// <summary>テスト用：選択中のスキル行番号。</summary>
    public int SelectedSkillIndex => _selectedSkillIndex;

    /// <summary>テスト用：割当待機中のスキル枠番号（-1 は未選択）。</summary>
    public int ArmedLoadoutSlot => _armedLoadoutSlot;

    /// <summary>テスト用：選択中の装備部位（未選択時は null）。</summary>
    public ClientEquipmentSlot? SelectedEquipSlot => _selectedEquipSlot;

    private void OnDestroy()
    {
        UnsubscribeSystems();
    }

    public VisualElement BuildView()
    {
        if (_root != null)
            return _root;

        VisualTreeAsset template = Resources.Load<VisualTreeAsset>(UxmlPath);
        if (template != null)
        {
            _root = template.Instantiate();
            _root.AddToClassList("frost-char");
        }
        else
        {
            _root = BuildFallbackTree();
        }

        _classTitle = _root.Q<Label>("class-title");
        _levelLabel = _root.Q<Label>("level");
        _expValueLabel = _root.Q<Label>("exp-value");
        VisualElement expHost = _root.Q<VisualElement>("exp-bar-host");
        _expBar = new FrostBar { name = "exp-bar" };
        _expBar.AddToClassList("frost-bar--exp");
        expHost?.Add(_expBar);

        _statHp = _root.Q<Label>("stat-hp");
        _statMp = _root.Q<Label>("stat-mp");
        _statAtk = _root.Q<Label>("stat-atk");
        _statDef = _root.Q<Label>("stat-def");

        _classSelector = _root.Q<VisualElement>("class-selector");
        BuildClassButtons();

        _loadoutRow = _root.Q<VisualElement>("loadout-row");
        BuildLoadoutOrbs();

        _equipHeading = _root.Q<Label>("equip-heading");
        _equipCandidateList = _root.Q<VisualElement>("equip-candidates");
        _skillList = _root.Q<VisualElement>("skill-list");

        return _root;
    }

    public VisualElement BuildLeftOverlay()
    {
        _equipSlotViews.Clear();
        var container = new VisualElement { name = "equip-slots" };
        container.AddToClassList("frost-char__equip-slots");

        ClientEquipmentSlot[] slots =
        {
            ClientEquipmentSlot.Weapon,
            ClientEquipmentSlot.Head,
            ClientEquipmentSlot.Body,
        };

        for (int i = 0; i < slots.Length; i++)
        {
            ClientEquipmentSlot slot = slots[i];
            var row = new VisualElement { name = "equip-slot-" + slot, focusable = true };
            row.AddToClassList("frost-char__equip-slot");
            row.RegisterCallback<ClickEvent>(_ => OnEquipSlotClicked(slot));

            var tile = new FrostItemTile { name = "equip-tile-" + slot };

            var meta = new VisualElement { pickingMode = PickingMode.Ignore };
            meta.AddToClassList("frost-char__equip-meta");
            var slotLabel = new Label(FrostCharacterViewModel.SlotLabel(slot)) { pickingMode = PickingMode.Ignore };
            slotLabel.AddToClassList("frost-char__equip-slot-name");
            var itemName = new Label(FrostText.EquipNone) { name = "equip-name-" + slot, pickingMode = PickingMode.Ignore };
            itemName.AddToClassList("frost-char__equip-item-name");
            meta.Add(slotLabel);
            meta.Add(itemName);

            row.Add(tile);
            row.Add(meta);
            container.Add(row);

            _equipSlotViews.Add(new EquipSlotView(slot, row, tile, itemName));
        }

        return container;
    }

    public void OnOpened()
    {
        _isOpen = true;
        _armedLoadoutSlot = -1;
        _selectedEquipSlot = null;
        _nextCooldownRefresh = 0f;
        EnsureSystems();
        Refresh();
    }

    public void OnClosed()
    {
        _isOpen = false;
        _armedLoadoutSlot = -1;
        _selectedEquipSlot = null;
    }

    public void DiscardUnsavedChanges() { }

    public void Refresh()
    {
        if (_root == null)
            return;

        EnsureSystems();
        RefreshStatus();
        RefreshEquipment();
        RefreshLoadout();
        RefreshSkills();
    }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null)
            return false;

        EnsureSystems();
        bool dirty = false;

        if (Time.unscaledTime >= _nextCooldownRefresh)
        {
            _nextCooldownRefresh = Time.unscaledTime + CooldownRefreshIntervalSec;
            dirty = true;
        }

        if (_skillSystem == null || _skillRows.Count == 0)
            return dirty;

        if (keyboard.upArrowKey.wasPressedThisFrame)
        {
            _selectedSkillIndex = Mathf.Clamp(_selectedSkillIndex - 1, 0, _skillRows.Count - 1);
            dirty = true;
        }
        else if (keyboard.downArrowKey.wasPressedThisFrame)
        {
            _selectedSkillIndex = Mathf.Clamp(_selectedSkillIndex + 1, 0, _skillRows.Count - 1);
            dirty = true;
        }

        if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
        {
            int idx = Mathf.Clamp(_selectedSkillIndex, 0, _skillRows.Count - 1);
            if (_skillRows[idx].IsLearned)
                _skillSystem.RequestUse(_skillRows[idx].SkillId);
            return true;
        }

        bool clear = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed;
        for (int slot = 0; slot < LoadoutSlotKeys.Length; slot++)
        {
            if (!keyboard[LoadoutSlotKeys[slot]].wasPressedThisFrame)
                continue;

            if (clear)
            {
                _skillSystem.RequestAssignSlot(slot, string.Empty);
                return true;
            }

            int idx = Mathf.Clamp(_selectedSkillIndex, 0, _skillRows.Count - 1);
            if (_skillRows[idx].IsLearned)
            {
                _skillSystem.RequestAssignSlot(slot, _skillRows[idx].SkillId);
                return true;
            }
        }

        return dirty;
    }

    private void BuildClassButtons()
    {
        _classButtons.Clear();
        _classSelector?.Clear();
        if (_classSelector == null)
            return;

        for (int i = 0; i < FrostCharacterViewModel.SelectableClasses.Length; i++)
        {
            ClientCharacterClass targetClass = FrostCharacterViewModel.SelectableClasses[i];
            var btn = new Button(() => _statusSystem?.RequestClassChange(targetClass))
            {
                name = "class-btn-" + targetClass,
                text = FrostPartyHudViewModel.ClassLabel(targetClass),
            };
            btn.AddToClassList("frost-char__class-btn");
            _classButtons.Add(btn);
            _classSelector.Add(btn);
        }
    }

    private void BuildLoadoutOrbs()
    {
        _loadoutOrbs.Clear();
        _loadoutRow?.Clear();
        if (_loadoutRow == null)
            return;

        for (int i = 0; i < FrostSkillBarViewModel.SlotCount; i++)
        {
            int slotIndex = i;
            var orb = new FrostSkillOrb { name = "loadout-orb-" + i };
            orb.focusable = true;
            orb.RegisterCallback<ClickEvent>(_ => OnLoadoutOrbClicked(slotIndex));
            _loadoutOrbs.Add(orb);
            _loadoutRow.Add(orb);
        }
    }

    private void RefreshStatus()
    {
        int totalDefense = 0;
        if (_inventorySystem != null)
        {
            totalDefense = _inventorySystem.GetEquippedFlatDefense(ClientEquipmentSlot.Weapon)
                         + _inventorySystem.GetEquippedFlatDefense(ClientEquipmentSlot.Head)
                         + _inventorySystem.GetEquippedFlatDefense(ClientEquipmentSlot.Body);
        }

        FrostCharacterStatusState state = _statusSystem != null
            ? FrostCharacterViewModel.BuildStatus(
                _statusSystem.Class,
                _statusSystem.Level,
                _statusSystem.Experience,
                _statusSystem.ExperienceToNextLevel,
                _statusSystem.MaxHealth,
                _statusSystem.MaxMana,
                _statusSystem.Attack,
                totalDefense)
            : FrostCharacterViewModel.BuildStatus(ClientCharacterClass.Adventurer, 1, 0, 100, 100, 50, 10, totalDefense);

        if (_classTitle != null) _classTitle.text = state.ClassLabel;
        if (_levelLabel != null) _levelLabel.text = state.LevelText;
        if (_expValueLabel != null) _expValueLabel.text = state.ExpText;
        _expBar?.SetValue(state.ExpRatio, 1f);
        if (_statHp != null) _statHp.text = state.MaxHealthText;
        if (_statMp != null) _statMp.text = state.MaxManaText;
        if (_statAtk != null) _statAtk.text = state.AttackText;
        if (_statDef != null) _statDef.text = state.DefenseText;

        for (int i = 0; i < _classButtons.Count; i++)
        {
            bool active = FrostCharacterViewModel.SelectableClasses[i] == state.CharacterClass;
            _classButtons[i].EnableInClassList("frost-char__class-btn--active", active);
        }
    }

    private void RefreshEquipment()
    {
        List<FrostEquipSlotState> slots = _inventorySystem != null
            ? FrostCharacterViewModel.BuildEquipment(
                _inventorySystem.GetSlots(),
                _inventorySystem.GetItemDisplayEntries(),
                _inventorySystem.GetEquipped,
                _inventorySystem.GetEquippedFlatDefense)
            : FrostCharacterViewModel.BuildEquipment(null, null, _ => string.Empty, _ => 0);

        FrostEquipSlotState? selectedSlotState = null;

        for (int i = 0; i < _equipSlotViews.Count && i < slots.Count; i++)
        {
            FrostEquipSlotState slotState = slots[i];
            EquipSlotView view = _equipSlotViews[i];
            if (slotState.HasEquipped)
            {
                view.Tile.SetItem(slotState.EquippedDisplayName, slotState.IconKey, 1, true, FrostItemCategory.Equipment);
                string label = slotState.Slot == ClientEquipmentSlot.Body && slotState.EquippedDefense > 0
                    ? $"{slotState.EquippedDisplayName}  防御 {slotState.EquippedDefense}"
                    : slotState.EquippedDisplayName;
                view.NameLabel.text = label;
            }
            else
            {
                view.Tile.SetEmpty();
                view.NameLabel.text = FrostText.EquipNone;
            }

            bool isSelected = _selectedEquipSlot.HasValue && _selectedEquipSlot.Value == slotState.Slot;
            view.Tile.SetSelected(isSelected);
            view.Row?.EnableInClassList("frost-char__equip-slot--selected", isSelected);
            if (isSelected)
                selectedSlotState = slotState;
        }

        _flatCandidates.Clear();
        _equipCandidateList?.Clear();
        for (int i = 0; i < slots.Count; i++)
        {
            if (_selectedEquipSlot.HasValue && slots[i].Slot != _selectedEquipSlot.Value)
                continue;

            IReadOnlyList<FrostEquipCandidateState> candidates = slots[i].Candidates;
            for (int j = 0; j < candidates.Count; j++)
                _flatCandidates.Add(candidates[j]);
        }

        if (_equipHeading != null)
        {
            _equipHeading.text = _selectedEquipSlot.HasValue
                ? $"装備候補（{FrostCharacterViewModel.SlotLabel(_selectedEquipSlot.Value)}）"
                : "装備候補";
        }

        bool showSection = _selectedEquipSlot.HasValue || _flatCandidates.Count > 0;
        _equipHeading?.EnableInClassList("frost-hidden", !showSection);
        _equipCandidateList?.EnableInClassList("frost-hidden", !showSection);

        if (_equipCandidateList == null || !showSection)
            return;

        if (selectedSlotState.HasValue && selectedSlotState.Value.HasEquipped)
        {
            FrostEquipSlotState equipped = selectedSlotState.Value;
            ClientEquipmentSlot equippedSlot = equipped.Slot;

            var equippedRow = new VisualElement { name = "equip-current-" + equippedSlot, focusable = true };
            equippedRow.AddToClassList("frost-row");
            equippedRow.RegisterCallback<ClickEvent>(_ => _inventorySystem?.RequestUnequip(equippedSlot));

            var left = new Label($"装備中: {equipped.EquippedDisplayName}") { pickingMode = PickingMode.Ignore };
            left.AddToClassList("frost-char__skill-name");

            var right = new Label("外す") { pickingMode = PickingMode.Ignore };
            right.AddToClassList("frost-char__skill-state");

            equippedRow.Add(left);
            equippedRow.Add(right);
            _equipCandidateList.Add(equippedRow);
        }

        if (_flatCandidates.Count == 0 && _selectedEquipSlot.HasValue)
        {
            var emptyNote = new Label("この部位の装備品は所持していません")
            {
                name = "equip-empty-note",
                pickingMode = PickingMode.Ignore,
            };
            emptyNote.AddToClassList("frost-note");
            _equipCandidateList.Add(emptyNote);
            return;
        }

        for (int i = 0; i < _flatCandidates.Count; i++)
        {
            FrostEquipCandidateState cand = _flatCandidates[i];
            int inventorySlotIndex = cand.InventorySlotIndex;

            var row = new VisualElement { name = "equip-candidate-" + i, focusable = true };
            row.AddToClassList("frost-row");
            row.RegisterCallback<ClickEvent>(_ => _inventorySystem?.RequestEquip(inventorySlotIndex));

            string leftText = cand.Count > 1
                ? $"{cand.SlotLabel}: {cand.DisplayName} x{cand.Count}"
                : $"{cand.SlotLabel}: {cand.DisplayName}";
            var left = new Label(leftText) { pickingMode = PickingMode.Ignore };
            left.AddToClassList("frost-char__skill-name");

            string rightText = string.IsNullOrEmpty(cand.DefenseDiffText)
                ? "装備"
                : $"{cand.DefenseDiffText}　装備";
            var right = new Label(rightText) { pickingMode = PickingMode.Ignore };
            right.AddToClassList("frost-char__skill-state");

            row.Add(left);
            row.Add(right);
            _equipCandidateList.Add(row);
        }
    }

    private void RefreshLoadout()
    {
        for (int slot = 0; slot < _loadoutOrbs.Count; slot++)
        {
            FrostSkillOrb orb = _loadoutOrbs[slot];
            string keyLabel = DescribeSlotKey(slot);
            ClientSkillView skill = _skillSystem != null ? _skillSystem.GetSlotSkill(slot) : null;
            if (skill == null)
            {
                orb.SetEmpty(keyLabel);
            }
            else
            {
                FrostSkillSlotState slotState = FrostSkillBarViewModel.BuildSlot(skill.SkillId, skill.Name, skill.CooldownSeconds, keyLabel);
                orb.SetSkill(slotState.Glyph, slotState.KeyLabel, slotState.Name);
                float remaining = _skillSystem.GetDisplayRemainingCooldown(skill);
                orb.SetCooldown(remaining, skill.CooldownSeconds);
            }

            orb.EnableInClassList("frost-char__orb--armed", slot == _armedLoadoutSlot);
        }
    }

    private void RefreshSkills()
    {
        _skillRows.Clear();
        _skillList?.Clear();
        if (_skillSystem == null || _skillList == null)
            return;

        IReadOnlyList<ClientSkillView> ordered = _skillSystem.GetOrderedSkills();
        List<FrostCharacterSkillRowState> rows = FrostCharacterViewModel.BuildSkills(
            ordered,
            _skillSystem.GetLoadout(),
            s => _skillSystem.GetDisplayRemainingCooldown(s),
            DescribeSlotKey);

        _skillRows.AddRange(rows);
        if (_skillRows.Count > 0)
            _selectedSkillIndex = Mathf.Clamp(_selectedSkillIndex, 0, _skillRows.Count - 1);
        else
            _selectedSkillIndex = 0;

        for (int i = 0; i < _skillRows.Count; i++)
        {
            int index = i;
            FrostCharacterSkillRowState rowState = _skillRows[i];
            var row = new VisualElement { name = "skill-row-" + i, focusable = true };
            row.AddToClassList("frost-row");
            row.EnableInClassList("frost-row--selected", i == _selectedSkillIndex);
            row.RegisterCallback<ClickEvent>(_ => OnSkillRowClicked(index));

            string nameText = string.IsNullOrEmpty(rowState.AssignedSlotLabel)
                ? rowState.Name
                : $"{rowState.AssignedSlotLabel} {rowState.Name}";
            var left = new Label(nameText) { pickingMode = PickingMode.Ignore };
            left.AddToClassList("frost-char__skill-name");

            var right = new Label(rowState.StateText) { pickingMode = PickingMode.Ignore };
            right.AddToClassList("frost-char__skill-state");
            if (rowState.Kind == FrostSkillRowKind.Ready)
                right.AddToClassList("frost-char__skill-state--ok");
            else if (rowState.Kind == FrostSkillRowKind.Unlockable)
                right.AddToClassList("frost-char__skill-state--warn");

            row.Add(left);
            row.Add(right);
            _skillList.Add(row);
        }
    }

    private void OnLoadoutOrbClicked(int slot)
    {
        if (_skillSystem == null)
            return;

        if (_armedLoadoutSlot == slot)
        {
            _skillSystem.RequestAssignSlot(slot, string.Empty);
            _armedLoadoutSlot = -1;
        }
        else
        {
            _armedLoadoutSlot = slot;
        }

        RefreshLoadout();
    }

    private void OnSkillRowClicked(int index)
    {
        if (_skillSystem == null || index < 0 || index >= _skillRows.Count)
            return;

        FrostCharacterSkillRowState row = _skillRows[index];
        if (_armedLoadoutSlot >= 0)
        {
            if (row.IsLearned)
            {
                _skillSystem.RequestAssignSlot(_armedLoadoutSlot, row.SkillId);
                _armedLoadoutSlot = -1;
            }
        }
        else if (_selectedSkillIndex == index && row.IsLearned)
        {
            _skillSystem.RequestUse(row.SkillId);
        }
        else
        {
            _selectedSkillIndex = index;
        }

        RefreshLoadout();
        RefreshSkills();
    }

    private void OnEquipSlotClicked(ClientEquipmentSlot slot)
    {
        _selectedEquipSlot = _selectedEquipSlot == slot ? null : slot;
        RefreshEquipment();
    }

    private static string DescribeSlotKey(int slot)
    {
        if (ClientSettingsService.Instance != null)
        {
            Key bound = ClientSettingsService.Instance.GetBoundKey(ClientSettingId.SkillSlot1Key + slot);
            if (bound != Key.None)
                return FrostSkillBarViewModel.FormatKeyLabel(bound.ToString());
        }

        return (slot + 1).ToString();
    }

    private void EnsureSystems()
    {
        ClientStatusSystem status = GetComponent<ClientStatusSystem>() ?? FindFirstObjectByType<ClientStatusSystem>();
        if (status != _statusSystem)
        {
            if (_statusSystem != null)
                _statusSystem.StatusChanged -= OnStateChanged;
            _statusSystem = status;
            if (_statusSystem != null)
                _statusSystem.StatusChanged += OnStateChanged;
        }

        ClientSkillSystem skill = GetComponent<ClientSkillSystem>() ?? FindFirstObjectByType<ClientSkillSystem>();
        if (skill != _skillSystem)
        {
            if (_skillSystem != null)
            {
                _skillSystem.SkillsChanged -= OnStateChanged;
                _skillSystem.LoadoutChanged -= OnStateChanged;
            }

            _skillSystem = skill;
            if (_skillSystem != null)
            {
                _skillSystem.SkillsChanged += OnStateChanged;
                _skillSystem.LoadoutChanged += OnStateChanged;
            }
        }

        ClientInventorySystem inv = GetComponent<ClientInventorySystem>() ?? FindFirstObjectByType<ClientInventorySystem>();
        if (inv != _inventorySystem)
        {
            if (_inventorySystem != null)
                _inventorySystem.InventoryChanged -= OnStateChanged;
            _inventorySystem = inv;
            if (_inventorySystem != null)
                _inventorySystem.InventoryChanged += OnStateChanged;
        }
    }

    private void UnsubscribeSystems()
    {
        if (_statusSystem != null)
            _statusSystem.StatusChanged -= OnStateChanged;
        if (_skillSystem != null)
        {
            _skillSystem.SkillsChanged -= OnStateChanged;
            _skillSystem.LoadoutChanged -= OnStateChanged;
        }

        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged -= OnStateChanged;
    }

    private void OnStateChanged()
    {
        if (_isOpen)
            Refresh();
    }

    private static VisualElement BuildFallbackTree()
    {
        var root = new VisualElement { name = "character-page" };
        root.AddToClassList("frost-char");
        root.Add(new Label { name = "class-title" });
        root.Add(new Label { name = "level" });
        root.Add(new Label { name = "exp-value" });
        root.Add(new VisualElement { name = "exp-bar-host" });
        root.Add(new Label { name = "stat-hp" });
        root.Add(new Label { name = "stat-mp" });
        root.Add(new Label { name = "stat-atk" });
        root.Add(new Label { name = "stat-def" });
        root.Add(new VisualElement { name = "class-selector" });
        root.Add(new VisualElement { name = "loadout-row" });
        root.Add(new Label { name = "equip-heading" });
        root.Add(new VisualElement { name = "equip-candidates" });
        root.Add(new VisualElement { name = "skill-list" });
        return root;
    }

    private readonly struct EquipSlotView
    {
        public readonly ClientEquipmentSlot Slot;
        public readonly VisualElement Row;
        public readonly FrostItemTile Tile;
        public readonly Label NameLabel;

        public EquipSlotView(ClientEquipmentSlot slot, VisualElement row, FrostItemTile tile, Label nameLabel)
        {
            Slot = slot;
            Row = row;
            Tile = tile;
            NameLabel = nameLabel;
        }
    }
}
