using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

/// <summary>
/// 開いている画面のスタック。最上位の画面だけが入力を受ける。
/// パネルなしでも動くよう、フォーカスの取得と設定は差し替えられる。
/// </summary>
public sealed class ScreenStack
{
    private sealed class Entry
    {
        public string Name;
        public VisualElement Screen;
        public bool Modal;
        public Focusable SavedFocus;
        public PickingMode SavedPicking;
        public bool SavedFocusable;
        public bool SavedEnabled;
    }

    private readonly List<Entry> _entries = new();
    private readonly Func<Focusable> _getFocused;
    private readonly Action<Focusable> _setFocus;

    /// <summary>スタックを作成する。</summary>
    /// <param name="getFocused">現在フォーカスのある要素を返す。省略時は何も返さない。</param>
    /// <param name="setFocus">要素へフォーカスを移す。省略時は <see cref="Focusable.Focus"/>。</param>
    public ScreenStack(Func<Focusable> getFocused = null, Action<Focusable> setFocus = null)
    {
        _getFocused = getFocused ?? (() => null);
        _setFocus = setFocus ?? (element => element?.Focus());
    }

    /// <summary>積まれた画面の数。</summary>
    public int Count => _entries.Count;

    /// <summary>最上位の画面。空なら <see langword="null"/>。</summary>
    public VisualElement Top => _entries.Count == 0 ? null : _entries[_entries.Count - 1].Screen;

    /// <summary>最上位の画面の名前。空なら <see langword="null"/>。</summary>
    public string TopName => _entries.Count == 0 ? null : _entries[_entries.Count - 1].Name;

    /// <summary>モーダルな画面が1つでも積まれているか。</summary>
    public bool AnyModal
    {
        get
        {
            foreach (Entry entry in _entries)
            {
                if (entry.Modal)
                    return true;
            }

            return false;
        }
    }

    /// <summary>積まれている画面の名前（下から順）。</summary>
    public IReadOnlyList<string> Names
    {
        get
        {
            var names = new List<string>(_entries.Count);
            foreach (Entry entry in _entries)
                names.Add(entry.Name);

            return names;
        }
    }

    /// <summary>積まれた画面の構成が変わったとき。</summary>
    public event Action Changed;

    /// <summary>画面を積み、最上位にする。</summary>
    /// <param name="screen">画面のルート要素。</param>
    /// <param name="name">入力要求のキーに使う名前。</param>
    /// <param name="modal">モーダルとして扱うか。</param>
    /// <param name="initialFocus">最初にフォーカスする要素。省略時は画面のルート。</param>
    public void Push(VisualElement screen, string name, bool modal = true, Focusable initialFocus = null)
    {
        if (screen == null)
            throw new ArgumentNullException(nameof(screen));
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("画面名を指定してください。", nameof(name));

        if (_entries.Count > 0)
        {
            Entry below = _entries[_entries.Count - 1];
            below.SavedFocus = _getFocused();
            Suspend(below);
        }

        _entries.Add(new Entry { Name = name, Screen = screen, Modal = modal });
        if (initialFocus == null)
        {
            screen.focusable = true;
            initialFocus = screen;
        }

        _setFocus(initialFocus);
        Changed?.Invoke();
    }

    /// <summary>最上位の画面を取り除き、直前の画面のフォーカスを戻す。</summary>
    /// <returns>取り除いた画面。空なら <see langword="null"/>。</returns>
    public VisualElement Pop()
    {
        if (_entries.Count == 0)
            return null;

        Entry removed = _entries[_entries.Count - 1];
        _entries.RemoveAt(_entries.Count - 1);
        if (_entries.Count > 0)
        {
            Entry top = _entries[_entries.Count - 1];
            Resume(top);
            _setFocus(top.SavedFocus ?? top.Screen);
        }

        Changed?.Invoke();
        return removed.Screen;
    }

    /// <summary>すべての画面を取り除く。</summary>
    public void Clear()
    {
        while (_entries.Count > 0)
            Pop();
    }

    private static void Suspend(Entry entry)
    {
        VisualElement screen = entry.Screen;
        entry.SavedPicking = screen.pickingMode;
        entry.SavedFocusable = screen.focusable;
        entry.SavedEnabled = screen.enabledSelf;
        screen.pickingMode = PickingMode.Ignore;
        screen.focusable = false;
        // 子孫のポインタ・キー入力も止める。
        screen.SetEnabled(false);
    }

    private static void Resume(Entry entry)
    {
        VisualElement screen = entry.Screen;
        screen.pickingMode = entry.SavedPicking;
        screen.focusable = entry.SavedFocusable;
        screen.SetEnabled(entry.SavedEnabled);
    }
}
