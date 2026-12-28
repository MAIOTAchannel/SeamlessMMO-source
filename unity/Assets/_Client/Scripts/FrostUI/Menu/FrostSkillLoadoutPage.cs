using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの「スキル入替」ページ。6 枠のスキルバーへ取得済みスキルを割り当てる。</summary>
public sealed class FrostSkillLoadoutPage : MonoBehaviour, IFrostMenuPage
{
    private static readonly Key[] SlotKeys =
    {
        Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6,
    };

    private readonly List<FrostSkillOrb> _orbs = new();
    private ClientSkillSystem _skillSystem;
    private FrostListPageView _view;
    private int _selectedSkill;
    private bool _isOpen;

    public string PageId => "skill-loadout";
    public string TabTitle => FrostText.MenuTabTitles[7];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
    public string KeyHint => FrostText.SkillLoadoutKeyHint;
    public bool HasUnsavedChanges => false;

    private void OnDestroy() => Bind(null);

    public VisualElement BuildView()
    {
        if (_view != null)
            return _view.Root;

        _view = new FrostListPageView(TabTitle);
        _view.ShowExtra(true);
        var orbRow = new VisualElement { name = "loadout-page-orbs" };
        orbRow.AddToClassList("frost-char__loadout");
        _orbs.Clear();
        for (int i = 0; i < FrostSkillBarViewModel.SlotCount; i++)
        {
            int slot = i;
            var orb = new FrostSkillOrb { name = "loadout-page-orb-" + i, focusable = true };
            orb.RegisterCallback<ClickEvent>(evt => OnOrbClicked(slot, evt.shiftKey));
            _orbs.Add(orb);
            orbRow.Add(orb);
        }

        _view.ExtraHost.Add(orbRow);
        return _view.Root;
    }

    public VisualElement BuildLeftOverlay() => null;

    public void OnOpened()
    {
        _isOpen = true;
        Bind(GetComponent<ClientSkillSystem>() ?? FindFirstObjectByType<ClientSkillSystem>());
        Refresh();
    }

    public void OnClosed() => _isOpen = false;

    public void DiscardUnsavedChanges() { }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null)
            return false;

        Bind(GetComponent<ClientSkillSystem>() ?? FindFirstObjectByType<ClientSkillSystem>());
        if (_skillSystem == null)
            return false;

        IReadOnlyList<ClientSkillView> skills = _skillSystem.GetOrderedSkills();
        if (keyboard.upArrowKey.wasPressedThisFrame)
        {
            _selectedSkill = Mathf.Max(0, _selectedSkill - 1);
            return true;
        }

        if (keyboard.downArrowKey.wasPressedThisFrame)
        {
            _selectedSkill = Mathf.Min(Mathf.Max(0, skills.Count - 1), _selectedSkill + 1);
            return true;
        }

        bool clear = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed;
        for (int slot = 0; slot < SlotKeys.Length; slot++)
        {
            if (!keyboard[SlotKeys[slot]].wasPressedThisFrame)
                continue;

            if (clear)
            {
                _skillSystem.RequestAssignSlot(slot, string.Empty);
                return true;
            }

            if (skills.Count > 0 && skills[_selectedSkill].IsLearned)
            {
                _skillSystem.RequestAssignSlot(slot, skills[_selectedSkill].SkillId);
                return true;
            }
        }

        return false;
    }

    public void Refresh()
    {
        if (_view == null)
            return;

        Bind(GetComponent<ClientSkillSystem>() ?? FindFirstObjectByType<ClientSkillSystem>());
        _view.ListHost.Clear();
        _view.ActionsHost.Clear();

        if (_skillSystem == null)
        {
            _view.SetSubtitle("スキル入替（未接続）");
            for (int i = 0; i < _orbs.Count; i++)
                _orbs[i].SetEmpty((i + 1).ToString());
            _view.AddEmptyRow("接続情報を待っています。");
            return;
        }

        _view.SetSubtitle("取得済みスキルを選び、上の枠をクリックするか数字キー [1-6] で割り当てます（Shift+クリックで解除）。");
        IReadOnlyList<ClientSkillView> skills = _skillSystem.GetOrderedSkills();
        IReadOnlyList<string> loadout = _skillSystem.GetLoadout();
        _selectedSkill = Mathf.Clamp(_selectedSkill, 0, Mathf.Max(0, skills.Count - 1));

        for (int slot = 0; slot < _orbs.Count; slot++)
        {
            string keyLabel = (slot + 1).ToString();
            ClientSkillView assigned = _skillSystem.GetSlotSkill(slot);
            if (assigned == null)
            {
                _orbs[slot].SetEmpty(keyLabel);
            }
            else
            {
                FrostSkillSlotState st = FrostSkillBarViewModel.BuildSlot(assigned.SkillId, assigned.Name, assigned.CooldownSeconds, keyLabel);
                _orbs[slot].SetSkill(st.Glyph, st.KeyLabel, st.Name);
                _orbs[slot].SetCooldown(0f, 0f);
            }
        }

        if (skills.Count == 0)
        {
            _view.AddEmptyRow("スキル情報がありません");
            return;
        }

        for (int i = 0; i < skills.Count; i++)
        {
            int idx = i;
            ClientSkillView s = skills[i];
            string assignedTag = FindAssignedTag(s.SkillId, loadout);
            string right = s.IsLearned
                ? (string.IsNullOrEmpty(assignedTag) ? "取得済み" : $"枠 {assignedTag}")
                : "未取得";
            _view.AddRow("loadout-skill-" + i, s.Name, right, i == _selectedSkill, !s.IsLearned, () =>
            {
                _selectedSkill = idx;
                Refresh();
            });
        }
    }

    private void OnOrbClicked(int slot, bool shiftKey)
    {
        if (_skillSystem == null)
            return;

        if (shiftKey)
        {
            _skillSystem.RequestAssignSlot(slot, string.Empty);
            return;
        }

        IReadOnlyList<ClientSkillView> skills = _skillSystem.GetOrderedSkills();
        if (skills.Count > 0 && _selectedSkill >= 0 && _selectedSkill < skills.Count && skills[_selectedSkill].IsLearned)
            _skillSystem.RequestAssignSlot(slot, skills[_selectedSkill].SkillId);
    }

    private static string FindAssignedTag(string skillId, IReadOnlyList<string> loadout)
    {
        if (loadout == null)
            return string.Empty;
        for (int i = 0; i < loadout.Count; i++)
        {
            if (string.Equals(loadout[i], skillId, StringComparison.Ordinal))
                return (i + 1).ToString();
        }

        return string.Empty;
    }

    private void Bind(ClientSkillSystem system)
    {
        if (_skillSystem == system)
            return;
        if (_skillSystem != null)
        {
            _skillSystem.SkillsChanged -= OnChanged;
            _skillSystem.LoadoutChanged -= OnChanged;
        }

        _skillSystem = system;
        if (_skillSystem != null)
        {
            _skillSystem.SkillsChanged += OnChanged;
            _skillSystem.LoadoutChanged += OnChanged;
        }
    }

    private void OnChanged()
    {
        if (_isOpen)
            Refresh();
    }
}
