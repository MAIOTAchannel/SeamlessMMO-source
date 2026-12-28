using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの「フレンド」ページ。リッチテキストは無効にして安全に表示する。</summary>
public sealed class FrostFriendPage : MonoBehaviour, IFrostMenuPage
{
    private enum ListMode { Friends, Incoming, Outgoing, Candidates }

    private static readonly (ListMode Mode, string Label)[] Modes =
    {
        (ListMode.Friends, "フレンド"),
        (ListMode.Incoming, "受信申請"),
        (ListMode.Outgoing, "送信申請"),
        (ListMode.Candidates, "候補"),
    };

    private readonly StringBuilder _builder = new();
    private ClientFriendSystem _friendSystem;
    private FrostListPageView _view;
    private ListMode _mode;
    private int _selectedIndex;
    private bool _isOpen;

    public string PageId => "friend";
    public string TabTitle => FrostText.MenuTabTitles[4];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
    public string KeyHint => FrostText.FriendKeyHint;
    public bool HasUnsavedChanges => false;

    private void OnDestroy()
    {
        if (_isOpen)
            _friendSystem?.SetPageVisible(false);
        Bind(null);
    }

    public VisualElement BuildView()
    {
        _view ??= new FrostListPageView(TabTitle, enableRichText: false);
        return _view.Root;
    }

    public VisualElement BuildLeftOverlay() => null;

    public void OnOpened()
    {
        _isOpen = true;
        Bind(GetComponent<ClientFriendSystem>() ?? FindFirstObjectByType<ClientFriendSystem>());
        _friendSystem?.SetPageVisible(true);
        Refresh();
    }

    public void OnClosed()
    {
        _isOpen = false;
        _friendSystem?.SetPageVisible(false);
    }

    public void DiscardUnsavedChanges() { }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null || _friendSystem == null)
            return false;

        bool changed = false;
        if (keyboard.sKey.wasPressedThisFrame) { NextMode(); changed = true; }
        int count = GetActiveCount();
        if (keyboard.upArrowKey.wasPressedThisFrame) { _selectedIndex = ClampIndex(_selectedIndex - 1, count); changed = true; }
        if (keyboard.downArrowKey.wasPressedThisFrame) { _selectedIndex = ClampIndex(_selectedIndex + 1, count); changed = true; }
        if (keyboard.fKey.wasPressedThisFrame || keyboard.enterKey.wasPressedThisFrame) { HandlePrimary(); changed = true; }
        if (keyboard.xKey.wasPressedThisFrame) { HandleSecondary(); changed = true; }
        if (keyboard.rKey.wasPressedThisFrame)
        {
            _friendSystem.RequestSnapshot();
            _friendSystem.RequestCandidates();
            changed = true;
        }

        return changed;
    }

    public void Refresh()
    {
        if (_view == null)
            return;

        Bind(GetComponent<ClientFriendSystem>() ?? FindFirstObjectByType<ClientFriendSystem>());
        _view.ChipsHost.Clear();
        _view.ListHost.Clear();
        _view.ActionsHost.Clear();

        for (int i = 0; i < Modes.Length; i++)
        {
            ListMode m = Modes[i].Mode;
            _view.AddChip("friend-mode-" + m, Modes[i].Label, _mode == m, () =>
            {
                _mode = m;
                _selectedIndex = 0;
                if (_mode == ListMode.Candidates)
                    _friendSystem?.RequestCandidates();
                Refresh();
            });
        }

        if (_friendSystem == null || !_friendSystem.State.IsAvailable)
        {
            _view.SetSubtitle("フレンド（接続していません）");
            _view.AddEmptyRow("Gateway へ接続すると利用できます。");
            _view.SetDetail(string.Empty);
            return;
        }

        int count = GetActiveCount();
        _selectedIndex = ClampIndex(_selectedIndex, count);

        _builder.Clear();
        if (!_friendSystem.State.HasCompleteSnapshot)
            _builder.Append("フレンド状態を取得中です。");
        else
            _builder.Append("フレンド ").Append(_friendSystem.State.Friends.Count).Append(" / ").Append(ClientFriendState.MaximumFriends)
                .Append("　受信 ").Append(_friendSystem.State.Incoming.Count)
                .Append("　送信 ").Append(_friendSystem.State.Outgoing.Count);
        if (_friendSystem.HasPendingOperation)
            _builder.Append("\n[処理中] ").Append(_friendSystem.PendingOperation).Append("　完了通知を待っています。");
        _view.SetSubtitle(_builder.ToString());

        if (count == 0)
        {
            _view.AddEmptyRow("項目がありません");
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                int idx = i;
                (string name, string status, bool online) = DescribeAt(i);
                _view.AddRow("friend-row-" + i, name, status, i == _selectedIndex, !online, () =>
                {
                    _selectedIndex = idx;
                    Refresh();
                }, enableRichText: false);
            }
        }

        _view.SetDetail(_friendSystem.LastMessage);

        bool enabled = !_friendSystem.HasPendingOperation;
        bool canPrimary = enabled && _mode != ListMode.Outgoing && count > 0;
        bool canSecondary = enabled && (_mode == ListMode.Incoming || _mode == ListMode.Outgoing) && count > 0;

        _view.AddAction("friend-primary", "F", PrimaryLabel(), canPrimary, () =>
        {
            HandlePrimary();
            Refresh();
        });
        _view.AddAction("friend-secondary", "X", SecondaryLabel(), canSecondary, () =>
        {
            HandleSecondary();
            Refresh();
        });
        _view.AddAction("friend-refresh", "R", "更新", enabled, () =>
        {
            _friendSystem.RequestSnapshot();
            _friendSystem.RequestCandidates();
            Refresh();
        });
    }

    private void HandlePrimary()
    {
        if (_friendSystem == null || _friendSystem.HasPendingOperation)
            return;

        ClientFriendEntry entry = SelectedEntry();
        if (_mode == ListMode.Candidates)
        {
            ClientFriendCandidate c = _selectedIndex >= 0 && _selectedIndex < _friendSystem.State.Candidates.Count
                ? _friendSystem.State.Candidates[_selectedIndex]
                : null;
            if (c != null)
                _friendSystem.RequestOperation("Request", c.UserId, 0);
        }
        else if (_mode == ListMode.Incoming && entry != null)
        {
            _friendSystem.RequestOperation("Accept", entry.UserId, entry.PairRevision);
        }
        else if (_mode == ListMode.Friends && entry != null)
        {
            _friendSystem.RequestOperation("Remove", entry.UserId, entry.PairRevision);
        }
    }

    private void HandleSecondary()
    {
        if (_friendSystem == null || _friendSystem.HasPendingOperation)
            return;

        ClientFriendEntry entry = SelectedEntry();
        if (_mode == ListMode.Incoming && entry != null)
            _friendSystem.RequestOperation("Reject", entry.UserId, entry.PairRevision);
        else if (_mode == ListMode.Outgoing && entry != null)
            _friendSystem.RequestOperation("Cancel", entry.UserId, entry.PairRevision);
    }

    private void NextMode()
    {
        _mode = _mode == ListMode.Candidates ? ListMode.Friends : _mode + 1;
        _selectedIndex = 0;
        if (_mode == ListMode.Candidates)
            _friendSystem?.RequestCandidates();
    }

    private int GetActiveCount() => _friendSystem == null ? 0 : _mode switch
    {
        ListMode.Friends => _friendSystem.State.Friends.Count,
        ListMode.Incoming => _friendSystem.State.Incoming.Count,
        ListMode.Outgoing => _friendSystem.State.Outgoing.Count,
        _ => _friendSystem.State.Candidates.Count,
    };

    private ClientFriendEntry SelectedEntry()
    {
        IReadOnlyList<ClientFriendEntry> list = _mode switch
        {
            ListMode.Friends => _friendSystem.State.Friends,
            ListMode.Incoming => _friendSystem.State.Incoming,
            ListMode.Outgoing => _friendSystem.State.Outgoing,
            _ => null,
        };
        return list != null && _selectedIndex >= 0 && _selectedIndex < list.Count ? list[_selectedIndex] : null;
    }

    private (string Name, string Status, bool Online) DescribeAt(int index)
    {
        IReadOnlyList<ClientFriendEntry> list = _mode switch
        {
            ListMode.Friends => _friendSystem.State.Friends,
            ListMode.Incoming => _friendSystem.State.Incoming,
            ListMode.Outgoing => _friendSystem.State.Outgoing,
            _ => null,
        };

        if (list != null)
        {
            ClientFriendEntry e = list[index];
            string status = e.IsOnline
                ? (!string.IsNullOrEmpty(e.ZoneName) ? $"オンライン @{e.ZoneName}" : "オンライン")
                : "オフライン";
            return (e.UserId, status, e.IsOnline);
        }

        ClientFriendCandidate c = _friendSystem.State.Candidates[index];
        string candStatus = c.IsOnline
            ? (!string.IsNullOrEmpty(c.ZoneName) ? $"オンライン @{c.ZoneName}" : "オンライン")
            : "オフライン";
        return (c.UserId, candStatus, c.IsOnline);
    }

    private string PrimaryLabel() => _mode switch
    {
        ListMode.Candidates => "申請",
        ListMode.Incoming => "承認",
        ListMode.Friends => "解除",
        _ => "操作なし",
    };

    private string SecondaryLabel() => _mode switch
    {
        ListMode.Incoming => "拒否",
        ListMode.Outgoing => "取消",
        _ => "操作なし",
    };

    private static int ClampIndex(int index, int count) => count <= 0 ? 0 : Mathf.Clamp(index, 0, count - 1);

    private void Bind(ClientFriendSystem system)
    {
        if (_friendSystem == system)
            return;
        if (_friendSystem != null)
            _friendSystem.FriendChanged -= OnFriendChanged;
        _friendSystem = system;
        if (_friendSystem != null)
            _friendSystem.FriendChanged += OnFriendChanged;
    }

    private void OnFriendChanged()
    {
        _selectedIndex = ClampIndex(_selectedIndex, GetActiveCount());
        if (_isOpen)
            Refresh();
    }
}
