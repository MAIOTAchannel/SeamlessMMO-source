using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの「図鑑」ページ。発見済みの敵・アイテムを一覧表示する。</summary>
public sealed class FrostCompendiumPage : MonoBehaviour, IFrostMenuPage
{
    private ClientInventorySystem _inventorySystem;
    private FrostListPageView _view;
    private bool _isOpen;

    public string PageId => "compendium";
    public string TabTitle => FrostText.MenuTabTitles[8];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
    public string KeyHint => FrostText.CompendiumKeyHint;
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
        Bind(GetComponent<ClientInventorySystem>() ?? FindFirstObjectByType<ClientInventorySystem>());
        Refresh();
    }

    public void OnClosed() => _isOpen = false;

    public void DiscardUnsavedChanges() { }

    public bool HandleInput(Keyboard keyboard) => false;

    public void Refresh()
    {
        if (_view == null)
            return;

        Bind(GetComponent<ClientInventorySystem>() ?? FindFirstObjectByType<ClientInventorySystem>());
        _view.ListHost.Clear();

        if (_inventorySystem == null)
        {
            _view.SetSubtitle("図鑑（未接続）");
            _view.AddEmptyRow("接続情報を待っています。");
            return;
        }

        IReadOnlyList<ClientCompendiumEntryView> entries = _inventorySystem.GetCompendiumEntries();
        int discovered = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].IsDiscovered)
                discovered++;
        }

        _view.SetSubtitle($"発見済み: {discovered} / {entries.Count}");
        if (entries.Count == 0)
        {
            _view.AddEmptyRow("まだ記録がありません");
            return;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            ClientCompendiumEntryView e = entries[i];
            string left = e.IsDiscovered ? $"{(e.IsEnemy ? "敵" : "アイテム")}: {e.Name}" : "？？？";
            string right = e.IsDiscovered ? $"{e.KillCount}件" : string.Empty;
            _view.AddRow("compendium-row-" + i, left, right, selected: false, muted: !e.IsDiscovered, onClick: null);
        }
    }

    private void Bind(ClientInventorySystem system)
    {
        if (_inventorySystem == system)
            return;
        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged -= OnChanged;
        _inventorySystem = system;
        if (_inventorySystem != null)
            _inventorySystem.InventoryChanged += OnChanged;
    }

    private void OnChanged()
    {
        if (_isOpen)
            Refresh();
    }
}
