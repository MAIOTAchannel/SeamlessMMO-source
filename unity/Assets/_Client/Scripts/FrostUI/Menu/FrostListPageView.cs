using System;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// <c>FrostListPage.uxml</c> の共通要素（見出し・補足・切替チップ・行一覧・詳細欄・キー付き操作列）を扱う補助ビュー。
/// </summary>
public sealed class FrostListPageView
{
    private const string UxmlPath = "FrostUI/Menu/FrostListPage";

    public VisualElement Root { get; }
    public Label TitleLabel { get; }
    public Label SubLabel { get; }
    public VisualElement ChipsHost { get; }
    public VisualElement ExtraHost { get; }
    public VisualElement ListHost { get; }
    public VisualElement DetailBox { get; }
    public Label DetailLabel { get; }
    public VisualElement ActionsHost { get; }

    public FrostListPageView(string title, bool enableRichText = true)
    {
        VisualTreeAsset template = Resources.Load<VisualTreeAsset>(UxmlPath);
        if (template != null)
        {
            Root = template.Instantiate();
            Root.AddToClassList("frost-page");
        }
        else
        {
            Root = BuildFallbackTree();
        }

        TitleLabel = Root.Q<Label>("page-title");
        SubLabel = Root.Q<Label>("page-sub");
        ChipsHost = Root.Q<VisualElement>("page-chips");
        ExtraHost = Root.Q<VisualElement>("page-extra");
        ListHost = Root.Q<VisualElement>("page-list");
        DetailBox = Root.Q<VisualElement>("page-detail");
        DetailLabel = Root.Q<Label>("page-detail-text");
        ActionsHost = Root.Q<VisualElement>("page-actions");

        if (TitleLabel != null)
        {
            TitleLabel.enableRichText = enableRichText;
            TitleLabel.text = title ?? string.Empty;
        }

        if (SubLabel != null)
            SubLabel.enableRichText = enableRichText;
        if (DetailLabel != null)
            DetailLabel.enableRichText = enableRichText;
    }

    public void SetSubtitle(string text)
    {
        if (SubLabel != null)
            SubLabel.text = text ?? string.Empty;
    }

    public void SetDetail(string text)
    {
        bool has = !string.IsNullOrEmpty(text);
        DetailBox?.EnableInClassList("frost-hidden", !has);
        if (DetailLabel != null)
            DetailLabel.text = text ?? string.Empty;
    }

    public void ShowExtra(bool show)
    {
        ExtraHost?.EnableInClassList("frost-hidden", !show);
    }

    public Button AddChip(string name, string label, bool active, Action onClick)
    {
        var btn = new Button(() => onClick?.Invoke()) { name = name, text = label };
        btn.AddToClassList("frost-bag__chip");
        btn.EnableInClassList("frost-bag__chip--active", active);
        ChipsHost?.Add(btn);
        return btn;
    }

    public VisualElement AddRow(
        string name,
        string leftText,
        string rightText,
        bool selected,
        bool muted,
        Action onClick,
        bool enableRichText = true)
    {
        var row = new VisualElement { name = name, focusable = true, userData = onClick };
        row.AddToClassList("frost-row");
        row.EnableInClassList("frost-row--selected", selected);
        row.EnableInClassList("frost-row--muted", muted);
        if (onClick != null)
            row.RegisterCallback<ClickEvent>(_ => onClick());

        var left = new Label(leftText ?? string.Empty) { pickingMode = PickingMode.Ignore, enableRichText = enableRichText };
        left.AddToClassList("frost-char__skill-name");
        row.Add(left);

        if (!string.IsNullOrEmpty(rightText))
        {
            var right = new Label(rightText) { pickingMode = PickingMode.Ignore, enableRichText = enableRichText };
            right.AddToClassList("frost-char__skill-state");
            row.Add(right);
        }

        ListHost?.Add(row);
        return row;
    }

    public void AddEmptyRow(string message)
    {
        var note = new Label(message) { enableRichText = false };
        note.AddToClassList("frost-note");
        ListHost?.Add(note);
    }

    public VisualElement AddAction(string name, string keyLabel, string actionLabel, bool enabled, Action onClick)
    {
        var action = new VisualElement { name = name, focusable = enabled, userData = enabled ? onClick : null };
        action.AddToClassList("frost-page__action");
        action.EnableInClassList("frost-page__action--disabled", !enabled);

        if (!string.IsNullOrEmpty(keyLabel))
        {
            var key = new Label(keyLabel) { pickingMode = PickingMode.Ignore };
            key.AddToClassList("frost-key");
            key.AddToClassList("frost-key--small");
            action.Add(key);
        }

        var label = new Label(actionLabel ?? string.Empty) { pickingMode = PickingMode.Ignore, enableRichText = false };
        label.AddToClassList("frost-page__action-label");
        action.Add(label);

        if (enabled && onClick != null)
            action.RegisterCallback<ClickEvent>(_ => onClick());

        ActionsHost?.Add(action);
        return action;
    }

    private static VisualElement BuildFallbackTree()
    {
        var root = new VisualElement { name = "list-page" };
        root.AddToClassList("frost-page");
        root.Add(new Label { name = "page-title" });
        root.Add(new Label { name = "page-sub" });
        root.Add(new VisualElement { name = "page-chips" });
        root.Add(new VisualElement { name = "page-extra" });
        root.Add(new VisualElement { name = "page-list" });
        var detail = new VisualElement { name = "page-detail" };
        detail.Add(new Label { name = "page-detail-text" });
        root.Add(detail);
        root.Add(new VisualElement { name = "page-actions" });
        return root;
    }
}
