using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>HUD 要素をドラッグまたは矢印キーで配置し、適用するまで保存しない専用編集ページ。</summary>
public sealed class FrostHudLayoutEditorPage : MonoBehaviour, IFrostSaveableMenuPage
{
    private const float NudgeStep = 16f;

    private FrostListPageView _view;
    private int _selectedIndex;
    private bool _subscribed;

    public string PageId => "hud-layout";
    public string TabTitle => "UI配置編集";
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.Hidden;
    public string KeyHint => FrostText.HudLayoutKeyHint;
    public bool HasUnsavedChanges => FrostHudLayoutManager.IsEditing && FrostHudLayoutManager.IsDirty;

    public VisualElement BuildView()
    {
        _view = new FrostListPageView(TabTitle, enableRichText: false);
        _view.ShowExtra(false);
        return _view.Root;
    }

    public VisualElement BuildLeftOverlay() => null;

    public void OnOpened()
    {
        Subscribe();
        ClientSettingsService service = ResolveSettingsService();
        bool locked = ClientSettingsRuntimeApplicators.ResolveHudLayoutLocked(service != null ? service.Settings : null);
        if (!FrostHudLayoutManager.IsEditing)
            FrostHudLayoutManager.BeginEdit(locked);

        GetComponent<FrostMenuShellPresenter>()?.SetLayoutEditingPresentation(true);
        Refresh();
    }

    public void OnClosed()
    {
        Unsubscribe();
        if (FrostHudLayoutManager.IsEditing && !FrostHudLayoutManager.IsDirty)
            FrostHudLayoutManager.CancelEdit();

        GetComponent<FrostMenuShellPresenter>()?.SetLayoutEditingPresentation(false);
    }

    public void Refresh()
    {
        if (_view == null)
            return;

        if (FrostHudLayoutManager.IsLocked)
            _view.SetSubtitle("HUD 配置ロックがオンです（設定 → UI で解除するとドラッグ移動できます）");
        else if (FrostHudLayoutManager.IsDirty)
            _view.SetSubtitle("未適用の配置変更があります。適用を押すまで保存されません。");
        else
            _view.SetSubtitle("画面上の HUD をドラッグ、または下の項目を選んで矢印キーで移動できます。");

        _view.ChipsHost?.Clear();
        _view.ListHost?.Clear();

        var entries = FrostHudLayoutManager.Entries;
        if (entries.Count == 0)
        {
            _view.AddEmptyRow("現在表示中の移動可能な HUD はありません。");
        }
        else
        {
            _selectedIndex = Mathf.Clamp(_selectedIndex, 0, entries.Count - 1);
            for (int i = 0; i < entries.Count; i++)
            {
                FrostHudLayoutManager.Entry entry = entries[i];
                int captured = i;
                string offsetText = $"X {Mathf.RoundToInt(entry.Offset.x):+#;-#;0}  Y {Mathf.RoundToInt(entry.Offset.y):+#;-#;0}";
                _view.AddRow(
                    "layout-row-" + i,
                    entry.DisplayName,
                    offsetText,
                    selected: i == _selectedIndex,
                    muted: FrostHudLayoutManager.IsLocked,
                    onClick: () =>
                    {
                        _selectedIndex = captured;
                        Refresh();
                    },
                    enableRichText: false);
            }
        }

        _view.SetDetail(FrostHudLayoutManager.IsLocked
            ? "ロック中のため位置は変更できません。"
            : "ドラッグまたは選択中の要素を [←↑↓→] で微調整し、[F] で適用、[X] で取り消します。");

        _view.ActionsHost?.Clear();
        _view.AddAction("layout-apply", "F", "適用", FrostHudLayoutManager.IsEditing, SaveUnsavedChanges);
        _view.AddAction("layout-cancel", "X", "取消", FrostHudLayoutManager.IsEditing, DiscardUnsavedChanges);
        _view.AddAction("layout-reset", "R", "初期位置", !FrostHudLayoutManager.IsLocked, ResetAllPositions);
    }

    public void SaveUnsavedChanges()
    {
        if (FrostHudLayoutManager.IsEditing)
            FrostHudLayoutManager.ApplyEdit();

        // ページ上に留まる場合はすぐ再編集できるよう新しい編集セッションを張る。
        FrostMenuShellPresenter shell = GetComponent<FrostMenuShellPresenter>();
        if (shell != null && shell.IsOpen && shell.SelectedTabIndex >= 0 &&
            shell.SelectedTabIndex < shell.Pages.Count && ReferenceEquals(shell.Pages[shell.SelectedTabIndex], this))
        {
            ClientSettingsService service = ResolveSettingsService();
            bool locked = ClientSettingsRuntimeApplicators.ResolveHudLayoutLocked(service != null ? service.Settings : null);
            FrostHudLayoutManager.BeginEdit(locked);
        }

        Refresh();
    }

    private ClientSettingsService ResolveSettingsService()
    {
        if (ClientSettingsService.Instance != null)
            return ClientSettingsService.Instance;

        ClientSettingsService local = GetComponent<ClientSettingsService>();
        return local != null ? local : FindFirstObjectByType<ClientSettingsService>();
    }

    public void DiscardUnsavedChanges()
    {
        if (FrostHudLayoutManager.IsEditing)
            FrostHudLayoutManager.CancelEdit();

        Refresh();
    }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null)
            return false;

        if (keyboard.fKey.wasPressedThisFrame || keyboard.enterKey.wasPressedThisFrame)
        {
            SaveUnsavedChanges();
            return true;
        }

        if (keyboard.xKey.wasPressedThisFrame || keyboard.backspaceKey.wasPressedThisFrame)
        {
            DiscardUnsavedChanges();
            return true;
        }

        if (keyboard.rKey.wasPressedThisFrame)
        {
            ResetAllPositions();
            return true;
        }

        var entries = FrostHudLayoutManager.Entries;
        if (entries.Count == 0)
            return false;

        if (keyboard.pageUpKey.wasPressedThisFrame || keyboard.leftBracketKey.wasPressedThisFrame)
        {
            _selectedIndex = FrostTabs.Wrap(_selectedIndex, -1, entries.Count);
            return true;
        }

        if (keyboard.pageDownKey.wasPressedThisFrame || keyboard.rightBracketKey.wasPressedThisFrame)
        {
            _selectedIndex = FrostTabs.Wrap(_selectedIndex, 1, entries.Count);
            return true;
        }

        if (FrostHudLayoutManager.IsLocked)
            return false;

        string targetId = entries[Mathf.Clamp(_selectedIndex, 0, entries.Count - 1)].LayoutId;
        if (keyboard.leftArrowKey.wasPressedThisFrame)
            return FrostHudLayoutManager.TryNudge(targetId, new Vector2(-NudgeStep, 0f));
        if (keyboard.rightArrowKey.wasPressedThisFrame)
            return FrostHudLayoutManager.TryNudge(targetId, new Vector2(NudgeStep, 0f));
        if (keyboard.upArrowKey.wasPressedThisFrame)
            return FrostHudLayoutManager.TryNudge(targetId, new Vector2(0f, -NudgeStep));
        if (keyboard.downArrowKey.wasPressedThisFrame)
            return FrostHudLayoutManager.TryNudge(targetId, new Vector2(0f, NudgeStep));

        return false;
    }

    private void ResetAllPositions()
    {
        if (FrostHudLayoutManager.IsLocked)
            return;

        FrostHudLayoutManager.ResetAll();
        Refresh();
    }

    private void Subscribe()
    {
        if (_subscribed)
            return;

        FrostHudLayoutManager.LayoutChanged += OnLayoutChanged;
        FrostHudLayoutManager.EntryPicked += OnEntryPicked;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed)
            return;

        FrostHudLayoutManager.LayoutChanged -= OnLayoutChanged;
        FrostHudLayoutManager.EntryPicked -= OnEntryPicked;
        _subscribed = false;
    }

    private void OnDestroy() => Unsubscribe();

    private void OnLayoutChanged() => Refresh();

    private void OnEntryPicked(string layoutId)
    {
        var entries = FrostHudLayoutManager.Entries;
        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].LayoutId, layoutId, System.StringComparison.Ordinal))
            {
                if (_selectedIndex != i)
                {
                    _selectedIndex = i;
                    Refresh();
                }
                return;
            }
        }
    }
}
