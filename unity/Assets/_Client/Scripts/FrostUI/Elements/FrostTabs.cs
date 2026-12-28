using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>Q ◀ タブ ▶ E の形で、Q/E 循環と選択中の下線を持つタブ列。</summary>
[UxmlElement]
public partial class FrostTabs : VisualElement
{
    private readonly List<Label> _tabs = new();
    private readonly VisualElement _strip;
    private int _selectedIndex = -1;

    /// <summary>タブ列を作成する。</summary>
    public FrostTabs()
    {
        AddToClassList("frost-tabs");
        focusable = true;
        var prev = new Label(FrostText.TabPrevKey) { name = "prev-key", pickingMode = PickingMode.Ignore };
        prev.AddToClassList("frost-key");
        _strip = new VisualElement { name = "strip" };
        _strip.AddToClassList("frost-tabs__strip");
        var next = new Label(FrostText.TabNextKey) { name = "next-key", pickingMode = PickingMode.Ignore };
        next.AddToClassList("frost-key");
        Add(prev);
        Add(_strip);
        Add(next);
        RegisterCallback<KeyDownEvent>(OnKeyDown);
    }

    /// <summary>選択が変わったとき。引数は新しい番号。</summary>
    public event Action<int> SelectedChanged;

    /// <summary>タブの数。</summary>
    public int Count => _tabs.Count;

    /// <summary>選択中の番号。タブがなければ -1。</summary>
    public int SelectedIndex => _selectedIndex;

    /// <summary>タブを設定し、先頭を選択する。</summary>
    public void SetTabs(IReadOnlyList<string> labels)
    {
        _strip.Clear();
        _tabs.Clear();
        if (labels != null)
        {
            for (int i = 0; i < labels.Count; i++)
            {
                int index = i;
                var tab = new Label(labels[i]) { name = "tab-" + i };
                tab.AddToClassList("frost-tab");
                tab.RegisterCallback<ClickEvent>(_ => Select(index));
                _tabs.Add(tab);
                _strip.Add(tab);
            }
        }

        _selectedIndex = -1;
        Select(_tabs.Count > 0 ? 0 : -1);
    }

    /// <summary>指定した番号を選択する。範囲外は無視する。</summary>
    public void Select(int index)
    {
        if (index < -1 || index >= _tabs.Count || index == _selectedIndex)
            return;

        bool wasSelected = _selectedIndex >= 0;
        _selectedIndex = index;
        for (int i = 0; i < _tabs.Count; i++)
            _tabs[i].EnableInClassList("frost-tab--selected", i == index);

        if (wasSelected && index >= 0)
            GameplayUiAudio.PlayTabSwitch();

        SelectedChanged?.Invoke(index);
    }

    /// <summary>前後へ循環して選ぶ。</summary>
    /// <param name="delta">-1 で前（Q）、+1 で次（E）。</param>
    public void Cycle(int delta)
    {
        if (_tabs.Count == 0)
            return;

        Select(Wrap(_selectedIndex, delta, _tabs.Count));
    }

    /// <summary>番号を範囲内で循環させる。</summary>
    public static int Wrap(int index, int delta, int count)
    {
        if (count <= 0)
            return -1;

        return (((index + delta) % count) + count) % count;
    }

    private void OnKeyDown(KeyDownEvent evt)
    {
        if (evt.keyCode == KeyCode.Q)
        {
            Cycle(-1);
            evt.StopPropagation();
        }
        else if (evt.keyCode == KeyCode.E)
        {
            Cycle(1);
            evt.StopPropagation();
        }
    }
}
