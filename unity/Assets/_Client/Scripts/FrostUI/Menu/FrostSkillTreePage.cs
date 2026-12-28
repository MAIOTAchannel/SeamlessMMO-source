using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの「スキルツリー」ページ。</summary>
public sealed class FrostSkillTreePage : MonoBehaviour, IFrostMenuPage
{
    private ClientSkillSystem _skillSystem;
    private ClientStatusSystem _statusSystem;
    private FrostListPageView _view;
    private int _selectedIndex;
    private bool _isOpen;

    public string PageId => "skill-tree";
    public string TabTitle => FrostText.MenuTabTitles[6];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
    public string KeyHint => FrostText.SkillTreeKeyHint;
    public bool HasUnsavedChanges => false;

    private void OnDestroy() => Bind(null, null);

    public VisualElement BuildView()
    {
        _view ??= new FrostListPageView(TabTitle);
        return _view.Root;
    }

    public VisualElement BuildLeftOverlay() => null;

    public void OnOpened()
    {
        _isOpen = true;
        EnsureSystems();
        Refresh();
    }

    public void OnClosed() => _isOpen = false;

    public void DiscardUnsavedChanges() { }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null)
            return false;

        EnsureSystems();
        if (_skillSystem == null)
            return false;

        IReadOnlyList<ClientSkillView> skills = _skillSystem.GetOrderedSkills();
        if (skills.Count == 0)
            return false;

        if (keyboard.upArrowKey.wasPressedThisFrame)
        {
            _selectedIndex = Mathf.Max(0, _selectedIndex - 1);
            return true;
        }

        if (keyboard.downArrowKey.wasPressedThisFrame)
        {
            _selectedIndex = Mathf.Min(skills.Count - 1, _selectedIndex + 1);
            return true;
        }

        if (keyboard.fKey.wasPressedThisFrame || keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
        {
            ClientSkillView selected = skills[Mathf.Clamp(_selectedIndex, 0, skills.Count - 1)];
            if (selected.CanUnlock)
                _skillSystem.RequestUnlock(selected.SkillId);
            return true;
        }

        return false;
    }

    public void Refresh()
    {
        if (_view == null)
            return;

        EnsureSystems();
        _view.ListHost.Clear();
        _view.ActionsHost.Clear();

        if (_skillSystem == null)
        {
            _view.SetSubtitle("スキルツリー（未接続）");
            _view.AddEmptyRow("接続情報を待っています。");
            _view.SetDetail(string.Empty);
            return;
        }

        IReadOnlyList<ClientSkillView> skills = _skillSystem.GetOrderedSkills();
        _selectedIndex = Mathf.Clamp(_selectedIndex, 0, Mathf.Max(0, skills.Count - 1));
        _view.SetSubtitle($"スキルポイント: {_skillSystem.SkillPoints}　前提スキルと必要ポイントはサーバーの判定で確定します。");

        if (skills.Count == 0)
        {
            _view.AddEmptyRow("スキル情報がありません");
            _view.SetDetail(string.Empty);
            return;
        }

        for (int i = 0; i < skills.Count; i++)
        {
            int idx = i;
            ClientSkillView skill = skills[i];
            string left = $"[{skill.TreeRow},{skill.TreeColumn}] {skill.Name}";
            string right = DescribeState(skill);
            _view.AddRow("tree-skill-" + i, left, right, i == _selectedIndex, !skill.IsLearned && !skill.CanUnlock, () =>
            {
                _selectedIndex = idx;
                if (skill.CanUnlock)
                    _skillSystem.RequestUnlock(skill.SkillId);
                Refresh();
            });
        }

        ClientSkillView current = skills[_selectedIndex];
        _view.SetDetail(string.IsNullOrEmpty(current.Description) ? current.Name : $"{current.Name}\n{current.Description}");
        _view.AddAction("tree-unlock", "F", current.CanUnlock ? $"開放（{current.PointCost}pt）" : DescribeState(current),
            current.CanUnlock, () => _skillSystem.RequestUnlock(current.SkillId));
    }

    public static string DescribeState(ClientSkillView s)
        => s.IsLearned ? "取得済み"
         : s.CanUnlock ? $"開放 ({s.PointCost}pt)"
         : string.IsNullOrEmpty(s.ParentSkillId) ? $"必要 {s.PointCost}pt"
         : $"前提: {s.ParentSkillId}";

    private void EnsureSystems()
    {
        Bind(
            GetComponent<ClientSkillSystem>() ?? FindFirstObjectByType<ClientSkillSystem>(),
            GetComponent<ClientStatusSystem>() ?? FindFirstObjectByType<ClientStatusSystem>());
    }

    private void Bind(ClientSkillSystem skill, ClientStatusSystem status)
    {
        if (_skillSystem != skill)
        {
            if (_skillSystem != null)
                _skillSystem.SkillsChanged -= OnChanged;
            _skillSystem = skill;
            if (_skillSystem != null)
                _skillSystem.SkillsChanged += OnChanged;
        }

        if (_statusSystem != status)
        {
            if (_statusSystem != null)
                _statusSystem.StatusChanged -= OnChanged;
            _statusSystem = status;
            if (_statusSystem != null)
                _statusSystem.StatusChanged += OnChanged;
        }
    }

    private void OnChanged()
    {
        if (_isOpen)
            Refresh();
    }
}
