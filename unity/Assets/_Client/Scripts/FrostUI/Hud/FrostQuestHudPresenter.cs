using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>左上のクエスト追跡 HUD。枠を描かず白い文字と影で置き、J で表示を切り替える。</summary>
public sealed class FrostQuestHudPresenter : MonoBehaviour
{
    private ClientQuestSystem _questSystem;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private VisualElement _entries;
    private bool _visible = true;
    private bool _dirty = true;

    private void Start()
    {
        _questSystem = FindFirstObjectByType<ClientQuestSystem>();
        if (_questSystem == null)
        {
            Debug.LogWarning("[FrostQuestHud] ClientQuestSystem が見つからないため HUD を表示しません。");
            enabled = false;
            return;
        }

        _uiRoot = FrostUiRoot.EnsureInstance();
        _view = FrostHudView.Attach(_uiRoot, FrostUiRoot.Layer.Hud, "FrostUI/Hud/FrostQuestHud", "quest-hud");
        if (_view == null)
        {
            enabled = false;
            return;
        }

        _entries = _view.Q<VisualElement>("entries");
        _questSystem.QuestsChanged += MarkDirty;
        Redraw();
    }

    private void Update()
    {
        if (_view == null)
            return;

        HandleInput();
        if (!_dirty)
            return;

        _dirty = false;
        Redraw();
    }

    private void OnDestroy()
    {
        if (_questSystem != null)
            _questSystem.QuestsChanged -= MarkDirty;

        if (_uiRoot != null && _view != null)
            _uiRoot.UnregisterView(_view);
    }

    private void MarkDirty() => _dirty = true;

    private void HandleInput()
    {
        Keyboard keyboard = Keyboard.current;
        if (keyboard == null || HudInputGate.IsComposingText || HudInputGate.IsModalOpen)
            return;

        if (keyboard.jKey.wasPressedThisFrame)
        {
            _visible = !_visible;
            _dirty = true;
        }
    }

    private void Redraw()
    {
        if (_view == null || _questSystem == null)
            return;

        List<FrostQuestEntryState> tracked = FrostQuestHudViewModel.BuildTracked(_questSystem.GetOrderedQuests());
        bool show = FrostQuestHudViewModel.ShouldShow(_visible, tracked.Count);
        _view.EnableInClassList("frost-hidden", !show);
        if (!show)
            return;

        _entries.Clear();
        for (int i = 0; i < tracked.Count; i++)
            _entries.Add(BuildEntry(tracked[i]));
    }

    private static VisualElement BuildEntry(FrostQuestEntryState entry)
    {
        var root = new VisualElement { pickingMode = PickingMode.Ignore };
        root.AddToClassList("frost-quest__entry");

        var head = new VisualElement { pickingMode = PickingMode.Ignore };
        head.AddToClassList("frost-quest__head");
        var title = new Label(entry.Title) { pickingMode = PickingMode.Ignore };
        title.AddToClassList("frost-quest__title");
        var status = new Label(entry.StatusLabel) { pickingMode = PickingMode.Ignore };
        status.AddToClassList("frost-quest__status");
        if (entry.IsCompleted)
            status.AddToClassList("frost-quest__status--done");
        head.Add(title);
        head.Add(status);
        root.Add(head);

        for (int i = 0; i < entry.Objectives.Count; i++)
        {
            FrostQuestObjectiveState objective = entry.Objectives[i];
            var label = new Label(objective.Satisfied ? $"<s>{objective.Text}</s>" : objective.Text)
            {
                pickingMode = PickingMode.Ignore,
                enableRichText = objective.Satisfied,
            };
            label.AddToClassList("frost-quest__obj");
            if (objective.Satisfied)
                label.AddToClassList("frost-quest__obj--done");
            root.Add(label);
        }

        for (int i = 0; i < entry.MetaLines.Count; i++)
        {
            var meta = new Label(entry.MetaLines[i]) { pickingMode = PickingMode.Ignore };
            meta.AddToClassList("frost-quest__meta");
            root.Add(meta);
        }

        return root;
    }
}
