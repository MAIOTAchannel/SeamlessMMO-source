using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// Frost HUD 要素のドラッグ移動・ロック制御・端末ローカル配置保存を担当する。
/// 保存は専用編集画面の「適用」でのみ行い、ドラッグ中やキャンセル時には PlayerPrefs を書き換えない。
/// </summary>
public static class FrostHudLayoutManager
{
    private const string PreferencePrefix = "Client.HudLayout.Frost.";
    private const string PointerRequester = "FrostHudLayoutEditor";
    private const float MaxOffsetX = 960f;
    private const float MaxOffsetY = 540f;

    /// <summary>登録済み HUD 要素の情報。</summary>
    public sealed class Entry
    {
        public string LayoutId { get; }
        public string DisplayName { get; }
        public VisualElement Element { get; }
        public Vector2 Offset { get; internal set; }
        internal Vector2 SnapshotOffset { get; set; }
        internal bool Dragging { get; set; }
        internal int PointerId { get; set; } = -1;
        internal Vector2 PointerStart { get; set; }
        internal Vector2 DragStartOffset { get; set; }
        internal PickingMode BasePickingMode { get; }

        public Entry(string layoutId, string displayName, VisualElement element)
        {
            LayoutId = layoutId;
            DisplayName = displayName;
            Element = element;
            BasePickingMode = element.pickingMode;
        }
    }

    private static readonly Dictionary<string, (string LayoutId, string DisplayName)> KnownRootNames =
        new(StringComparer.Ordinal)
        {
            ["status"] = ("StatusOverlay", "HP・MP"),
            ["status-progress"] = ("StatusProgress", "レベル・EXP"),
            ["skill-bar"] = ("SkillBar", "スキルバー"),
            ["party"] = ("PartyHud", "パーティ"),
            ["chat"] = ("ChatHud", "チャット"),
            ["quest-hud"] = ("QuestHud", "クエスト追跡"),
            ["diagnostics"] = ("NetworkDiagnosticsHud", "通信診断"),
        };

    private static readonly List<Entry> LiveEntries = new();
    private static readonly Dictionary<VisualElement, Entry> ByElement = new();
    private static readonly Dictionary<string, Vector2> VirtualOffsets = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Vector2> VirtualSnapshot = new(StringComparer.Ordinal);
    private static bool _layoutLocked = true;

    /// <summary>専用の UI 配置編集画面が編集状態にある間だけ <see langword="true"/>。</summary>
    public static bool IsEditing { get; private set; }

    /// <summary>開始時または適用後から位置が変更されているか。</summary>
    public static bool IsDirty { get; private set; }

    /// <summary>現在のロック状態（通常時または LockHudLayout がオンのとき <see langword="true"/>）。</summary>
    public static bool IsLocked => _layoutLocked;

    /// <summary>配置変更時に通知するイベント。</summary>
    public static event Action LayoutChanged;

    /// <summary>画面上の HUD 要素がクリック/ドラッグ開始されたときに LayoutId を通知するイベント。</summary>
    public static event Action<string> EntryPicked;

    /// <summary>登録済み HUD 要素の一覧。</summary>
    public static IReadOnlyList<Entry> Entries => LiveEntries;

    /// <summary>既知の HUD ルート名なら配置対象として自動登録する。</summary>
    public static void RegisterKnown(VisualElement element, string rootName)
    {
        if (element == null || string.IsNullOrEmpty(rootName))
            return;

        if (KnownRootNames.TryGetValue(rootName, out var info))
            Register(element, info.LayoutId, info.DisplayName);
    }

    /// <summary>指定した HUD 要素を配置編集対象として登録する。</summary>
    public static void Register(VisualElement element, string layoutId, string displayName = null)
    {
        if (element == null || string.IsNullOrEmpty(layoutId) || ByElement.ContainsKey(element))
            return;

        var entry = new Entry(layoutId, string.IsNullOrEmpty(displayName) ? layoutId : displayName, element);
        LiveEntries.Add(entry);
        ByElement[element] = entry;

        entry.Offset = LoadOffset(layoutId);
        entry.SnapshotOffset = entry.Offset;
        ApplyElementTransform(entry);
        UpdateElementEditClasses(entry);

        element.RegisterCallback<PointerDownEvent>(evt => OnPointerDown(entry, evt), TrickleDown.TrickleDown);
        element.RegisterCallback<PointerMoveEvent>(evt => OnPointerMove(entry, evt), TrickleDown.TrickleDown);
        element.RegisterCallback<PointerUpEvent>(evt => OnPointerUp(entry, evt), TrickleDown.TrickleDown);
        element.RegisterCallback<PointerCaptureOutEvent>(_ => entry.Dragging = false);
        UpdatePointerRegistration();
    }

    /// <summary>登録済み HUD 要素を解除する。</summary>
    public static void Unregister(VisualElement element)
    {
        if (element == null || !ByElement.TryGetValue(element, out Entry entry))
            return;

        ByElement.Remove(element);
        LiveEntries.Remove(entry);
        UpdatePointerRegistration();
    }

    /// <summary>現在のオフセットを返す。</summary>
    public static Vector2 GetOffset(string layoutId)
    {
        if (string.IsNullOrEmpty(layoutId))
            return Vector2.zero;

        Entry entry = FindEntry(layoutId);
        if (entry != null)
            return entry.Offset;

        return VirtualOffsets.TryGetValue(layoutId, out Vector2 v) ? v : LoadOffset(layoutId);
    }

    /// <summary>編集中（ロックされていないとき）にオフセットを直接更新する（キーボード微調整・テスト用）。</summary>
    public static bool TrySetOffset(string layoutId, Vector2 offset)
    {
        if (!IsEditing || _layoutLocked || string.IsNullOrEmpty(layoutId))
            return false;

        Vector2 clamped = ClampOffset(offset);
        Entry entry = FindEntry(layoutId);
        if (entry != null)
        {
            if (Vector2.SqrMagnitude(entry.Offset - clamped) < 0.0001f)
                return false;

            entry.Offset = clamped;
            ApplyElementTransform(entry);
        }
        else
        {
            VirtualOffsets[layoutId] = clamped;
        }

        IsDirty = true;
        LayoutChanged?.Invoke();
        return true;
    }

    /// <summary>編集中にオフセットを相対移動する（キーボード / ゲームパッド微調整用）。</summary>
    public static bool TryNudge(string layoutId, Vector2 delta)
        => TrySetOffset(layoutId, GetOffset(layoutId) + delta);

    /// <summary>HUD 配置ロック状態を設定する。</summary>
    public static void SetLocked(bool locked)
    {
        _layoutLocked = locked;
        RefreshAllEditVisuals();
        UpdatePointerRegistration();
        LayoutChanged?.Invoke();
    }

    /// <summary>全 HUD の現在位置を退避し、非永続の配置編集を開始する。</summary>
    public static void BeginEdit(bool locked = false)
    {
        if (IsEditing)
            return;

        _layoutLocked = locked;
        VirtualSnapshot.Clear();
        foreach (KeyValuePair<string, Vector2> pair in VirtualOffsets)
            VirtualSnapshot[pair.Key] = pair.Value;

        for (int i = 0; i < LiveEntries.Count; i++)
            LiveEntries[i].SnapshotOffset = LiveEntries[i].Offset;

        IsDirty = false;
        IsEditing = true;
        RefreshAllEditVisuals();
        UpdatePointerRegistration();
        LayoutChanged?.Invoke();
    }

    /// <summary>編集した全配置を PlayerPrefs へ保存して編集を終える。</summary>
    public static void ApplyEdit()
    {
        if (!IsEditing)
            return;

        for (int i = 0; i < LiveEntries.Count; i++)
            SaveOffset(LiveEntries[i].LayoutId, LiveEntries[i].Offset);

        foreach (KeyValuePair<string, Vector2> pair in VirtualOffsets)
            SaveOffset(pair.Key, pair.Value);

        PlayerPrefs.Save();
        FinishEdit();
    }

    /// <summary>未適用の配置変更を開始時の位置へ戻して編集を終える。</summary>
    public static void CancelEdit()
    {
        if (!IsEditing)
            return;

        for (int i = 0; i < LiveEntries.Count; i++)
        {
            LiveEntries[i].Offset = LiveEntries[i].SnapshotOffset;
            ApplyElementTransform(LiveEntries[i]);
        }

        VirtualOffsets.Clear();
        foreach (KeyValuePair<string, Vector2> pair in VirtualSnapshot)
            VirtualOffsets[pair.Key] = pair.Value;

        FinishEdit();
    }

    /// <summary>全 HUD の配置を初期位置 (0, 0) へ戻す。編集中なら未適用変更として扱う。</summary>
    public static void ResetAll()
    {
        if (IsEditing && _layoutLocked)
            return;

        for (int i = 0; i < LiveEntries.Count; i++)
        {
            LiveEntries[i].Offset = Vector2.zero;
            ApplyElementTransform(LiveEntries[i]);
        }

        if (IsEditing)
        {
            VirtualOffsets.Clear();
            IsDirty = true;
            LayoutChanged?.Invoke();
            return;
        }

        foreach (var info in KnownRootNames.Values)
            DeleteOffsetPrefs(info.LayoutId);
        VirtualOffsets.Clear();
        PlayerPrefs.Save();
        LayoutChanged?.Invoke();
    }

    /// <summary>テスト間で静的状態を初期化する。</summary>
    internal static void ResetForTests()
    {
        LiveEntries.Clear();
        ByElement.Clear();
        VirtualOffsets.Clear();
        VirtualSnapshot.Clear();
        IsEditing = false;
        IsDirty = false;
        _layoutLocked = true;
        HudInputGate.SetPointerRequired(PointerRequester, false);
    }

    private static void FinishEdit()
    {
        VirtualSnapshot.Clear();
        IsDirty = false;
        IsEditing = false;
        _layoutLocked = true;
        RefreshAllEditVisuals();
        UpdatePointerRegistration();
        LayoutChanged?.Invoke();
    }

    private static void OnPointerDown(Entry entry, PointerDownEvent evt)
    {
        if (!IsEditing || evt.button != 0)
            return;

        EntryPicked?.Invoke(entry.LayoutId);
        if (_layoutLocked)
            return;

        entry.Dragging = true;
        entry.PointerId = evt.pointerId;
        entry.PointerStart = evt.position;
        entry.DragStartOffset = entry.Offset;
        entry.Element.CapturePointer(evt.pointerId);
        evt.StopPropagation();
    }

    private static void OnPointerMove(Entry entry, PointerMoveEvent evt)
    {
        if (!entry.Dragging || !IsEditing || _layoutLocked || evt.pointerId != entry.PointerId)
            return;

        Vector2 delta = (Vector2)evt.position - entry.PointerStart;
        entry.Offset = ClampOffset(entry.DragStartOffset + delta);
        ApplyElementTransform(entry);
        IsDirty = true;
        LayoutChanged?.Invoke();
        evt.StopPropagation();
    }

    private static void OnPointerUp(Entry entry, PointerUpEvent evt)
    {
        if (!entry.Dragging || evt.pointerId != entry.PointerId)
            return;

        entry.Dragging = false;
        entry.PointerId = -1;
        if (entry.Element.HasPointerCapture(evt.pointerId))
            entry.Element.ReleasePointer(evt.pointerId);
        evt.StopPropagation();
    }

    private static void RefreshAllEditVisuals()
    {
        for (int i = 0; i < LiveEntries.Count; i++)
            UpdateElementEditClasses(LiveEntries[i]);
    }

    private static void UpdateElementEditClasses(Entry entry)
    {
        VisualElement el = entry.Element;
        if (el == null)
            return;

        bool canDrag = IsEditing && !_layoutLocked;
        el.EnableInClassList("frost-hud-draggable--editing", canDrag);
        el.EnableInClassList("frost-hud-draggable--locked", IsEditing && _layoutLocked);
        el.pickingMode = canDrag ? PickingMode.Position : entry.BasePickingMode;
    }

    private static void ApplyElementTransform(Entry entry)
    {
        if (entry.Element == null)
            return;

        // ドラッグ配置の平行移動はランタイム数値による位置オフセット（設計書 4 節の例外に準拠）。
        entry.Element.style.translate = new Translate(entry.Offset.x, entry.Offset.y, 0f);
    }

    private static Vector2 ClampOffset(Vector2 offset)
        => new Vector2(Mathf.Clamp(offset.x, -MaxOffsetX, MaxOffsetX), Mathf.Clamp(offset.y, -MaxOffsetY, MaxOffsetY));

    private static Entry FindEntry(string layoutId)
    {
        for (int i = 0; i < LiveEntries.Count; i++)
        {
            if (string.Equals(LiveEntries[i].LayoutId, layoutId, StringComparison.Ordinal))
                return LiveEntries[i];
        }

        return null;
    }

    private static Vector2 LoadOffset(string layoutId)
    {
        string keyX = PreferencePrefix + layoutId + ".x";
        string keyY = PreferencePrefix + layoutId + ".y";
        if (!PlayerPrefs.HasKey(keyX) || !PlayerPrefs.HasKey(keyY))
            return Vector2.zero;

        return ClampOffset(new Vector2(PlayerPrefs.GetFloat(keyX, 0f), PlayerPrefs.GetFloat(keyY, 0f)));
    }

    private static void SaveOffset(string layoutId, Vector2 offset)
    {
        if (Vector2.SqrMagnitude(offset) < 0.0001f)
        {
            DeleteOffsetPrefs(layoutId);
            return;
        }

        PlayerPrefs.SetFloat(PreferencePrefix + layoutId + ".x", offset.x);
        PlayerPrefs.SetFloat(PreferencePrefix + layoutId + ".y", offset.y);
    }

    private static void DeleteOffsetPrefs(string layoutId)
    {
        PlayerPrefs.DeleteKey(PreferencePrefix + layoutId + ".x");
        PlayerPrefs.DeleteKey(PreferencePrefix + layoutId + ".y");
    }

    private static void UpdatePointerRegistration()
    {
        HudInputGate.SetPointerRequired(PointerRequester, IsEditing && !_layoutLocked);
    }
}
