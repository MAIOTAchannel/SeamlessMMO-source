using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの「クエスト」ページ。</summary>
public sealed class FrostQuestPage : MonoBehaviour, IFrostMenuPage
{
    private static readonly ClientQuestFilter[] Filters =
        (ClientQuestFilter[])Enum.GetValues(typeof(ClientQuestFilter));

    private readonly ClientQuestJournal _journal = new();
    private readonly StringBuilder _builder = new();

    private ClientQuestSystem _questSystem;
    private FrostListPageView _view;
    private bool _isOpen;

    public string PageId => "quest";
    public string TabTitle => FrostText.MenuTabTitles[2];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
    public string KeyHint => FrostText.QuestKeyHint;
    public bool HasUnsavedChanges => false;

    private void OnDestroy() => Bind(null);

    public VisualElement BuildView()
    {
        _view ??= new FrostListPageView(TabTitle);
        return _view.Root;
    }

    public VisualElement BuildLeftOverlay() => null;

    public void OnOpened()
    {
        _isOpen = true;
        Bind(GetComponent<ClientQuestSystem>() ?? FindFirstObjectByType<ClientQuestSystem>());
        Refresh();
    }

    public void OnClosed() => _isOpen = false;

    public void DiscardUnsavedChanges() { }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null || _questSystem == null)
            return false;

        List<ClientQuestView> visible = _journal.ApplyFilter(_questSystem.GetOrderedQuests());
        bool changed = false;

        if (keyboard.leftArrowKey.wasPressedThisFrame) { _journal.CycleFilter(-1); changed = true; }
        if (keyboard.rightArrowKey.wasPressedThisFrame) { _journal.CycleFilter(1); changed = true; }
        if (keyboard.upArrowKey.wasPressedThisFrame) { _journal.MoveSelection(-1, visible.Count); changed = true; }
        if (keyboard.downArrowKey.wasPressedThisFrame) { _journal.MoveSelection(1, visible.Count); changed = true; }

        ClientQuestView selected = _journal.GetSelected(visible);
        if ((keyboard.fKey.wasPressedThisFrame || keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame) && selected != null)
        {
            _questSystem.RequestPrimaryAction(selected);
            changed = true;
        }

        if (keyboard.xKey.wasPressedThisFrame && selected != null &&
            selected.Status == ClientQuestStatus.Active && selected.CanAbandon)
        {
            _questSystem.RequestAbandon(selected.QuestId);
            changed = true;
        }

        return changed;
    }

    public void Refresh()
    {
        if (_view == null)
            return;

        Bind(GetComponent<ClientQuestSystem>() ?? FindFirstObjectByType<ClientQuestSystem>());
        _view.ChipsHost.Clear();
        _view.ListHost.Clear();
        _view.ActionsHost.Clear();

        for (int i = 0; i < Filters.Length; i++)
        {
            ClientQuestFilter filter = Filters[i];
            _view.AddChip("quest-filter-" + filter, ClientQuestJournal.Describe(filter), _journal.Filter == filter, () =>
            {
                SelectFilter(filter);
                Refresh();
            });
        }

        if (_questSystem == null)
        {
            _view.SetSubtitle("クエスト情報を受信していません。");
            _view.AddEmptyRow("接続情報を待っています。");
            _view.SetDetail(string.Empty);
            return;
        }

        List<ClientQuestView> visible = _journal.ApplyFilter(_questSystem.GetOrderedQuests());
        int selectedIndex = _journal.ClampSelection(visible.Count);
        _view.SetSubtitle($"{ClientQuestJournal.Describe(_journal.Filter)}　{visible.Count} 件");

        if (visible.Count == 0)
        {
            _view.AddEmptyRow("該当するクエストがありません");
            _view.SetDetail(string.Empty);
            return;
        }

        for (int i = 0; i < visible.Count; i++)
        {
            int idx = i;
            int count = visible.Count;
            ClientQuestView quest = visible[i];
            _view.AddRow(
                "quest-row-" + i,
                quest.Title,
                DescribeStatus(quest.Status),
                selected: i == selectedIndex,
                muted: quest.Status == ClientQuestStatus.Claimed,
                onClick: () =>
                {
                    _journal.SetSelection(idx, count);
                    Refresh();
                });
        }

        ClientQuestView selected = visible[selectedIndex];
        _view.SetDetail(BuildDetail(selected));

        bool npcOnly = selected.RequiresRequesterInteraction &&
                       (selected.Status == ClientQuestStatus.Available || selected.Status == ClientQuestStatus.Completed);
        bool canPrimary = !npcOnly && ((selected.Status == ClientQuestStatus.Available && selected.CanAccept) ||
                                       selected.Status == ClientQuestStatus.Completed);
        string primaryLabel = selected.Status == ClientQuestStatus.Completed ? "報酬を受け取る" : "受注";
        _view.AddAction("quest-primary", "F", npcOnly ? "NPC で操作" : primaryLabel, canPrimary,
            () => _questSystem.RequestPrimaryAction(selected));

        bool canAbandon = selected.Status == ClientQuestStatus.Active && selected.CanAbandon;
        _view.AddAction("quest-abandon", "X", "放棄", canAbandon,
            () => _questSystem.RequestAbandon(selected.QuestId));
    }

    private void SelectFilter(ClientQuestFilter target)
    {
        for (int guard = 0; guard < Filters.Length && _journal.Filter != target; guard++)
            _journal.CycleFilter(1);
    }

    private string BuildDetail(ClientQuestView quest)
    {
        _builder.Clear();
        _builder.Append(quest.Title).Append('\n');
        if (!string.IsNullOrEmpty(quest.Summary))
            _builder.Append(quest.Summary).Append('\n');

        for (int i = 0; i < quest.Objectives.Count; i++)
        {
            ClientQuestView.Objective obj = quest.Objectives[i];
            _builder.Append(obj.IsSatisfied ? "✔ " : "・")
                .Append(obj.Description)
                .Append("  ").Append(obj.Progress).Append('/').Append(obj.Required).Append('\n');
        }

        _builder.Append("報酬EXP: ").Append(quest.RewardExperience);
        if (!string.IsNullOrEmpty(quest.NextObjective))
            _builder.Append("\n次の目的: ").Append(quest.NextObjective);
        if (quest.Status == ClientQuestStatus.Available && !quest.CanAccept && !string.IsNullOrEmpty(quest.UnavailableReason))
            _builder.Append('\n').Append(quest.UnavailableReason);
        if (quest.RequiresRequesterInteraction &&
            (quest.Status == ClientQuestStatus.Available || quest.Status == ClientQuestStatus.Completed))
            _builder.Append("\n依頼人 NPC へ移動して操作してください。");

        return _builder.ToString();
    }

    public static string DescribeStatus(ClientQuestStatus status) => status switch
    {
        ClientQuestStatus.Available => FrostText.QuestStatusAvailable,
        ClientQuestStatus.Active => FrostText.QuestStatusActive,
        ClientQuestStatus.Completed => FrostText.QuestStatusCompleted,
        ClientQuestStatus.Claimed => FrostText.QuestStatusClaimed,
        _ => status.ToString(),
    };

    private void Bind(ClientQuestSystem system)
    {
        if (_questSystem == system)
            return;
        if (_questSystem != null)
            _questSystem.QuestsChanged -= OnQuestsChanged;
        _questSystem = system;
        if (_questSystem != null)
            _questSystem.QuestsChanged += OnQuestsChanged;
    }

    private void OnQuestsChanged()
    {
        if (_isOpen)
            Refresh();
    }
}
