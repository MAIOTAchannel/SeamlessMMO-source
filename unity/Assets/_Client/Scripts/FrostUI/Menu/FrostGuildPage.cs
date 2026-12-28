using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの「ギルド」ページ。</summary>
public sealed class FrostGuildPage : MonoBehaviour, IFrostMenuPage
{
    private enum ListMode { Members, Candidates }

    private readonly StringBuilder _builder = new();
    private ClientGuildSystem _guildSystem;
    private FrostListPageView _view;
    private ListMode _mode;
    private int _selectedIndex;
    private bool _isOpen;

    public string PageId => "guild";
    public string TabTitle => FrostText.MenuTabTitles[5];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
    public string KeyHint => FrostText.GuildKeyHint;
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
        Bind(GetComponent<ClientGuildSystem>() ?? FindFirstObjectByType<ClientGuildSystem>());
        _guildSystem?.RequestCandidates();
        Refresh();
    }

    public void OnClosed() => _isOpen = false;

    public void DiscardUnsavedChanges() { }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null || _guildSystem == null)
            return false;

        bool changed = false;
        if (keyboard.sKey.wasPressedThisFrame) { ToggleMode(); changed = true; }
        int count = ActiveCount();
        if (keyboard.upArrowKey.wasPressedThisFrame) { _selectedIndex = Clamp(_selectedIndex - 1, count); changed = true; }
        if (keyboard.downArrowKey.wasPressedThisFrame) { _selectedIndex = Clamp(_selectedIndex + 1, count); changed = true; }
        if (keyboard.fKey.wasPressedThisFrame || keyboard.enterKey.wasPressedThisFrame) { HandlePrimary(); changed = true; }
        if (keyboard.xKey.wasPressedThisFrame) { HandleSecondary(); changed = true; }
        if (keyboard.rKey.wasPressedThisFrame) { HandleKick(); changed = true; }
        return changed;
    }

    public void Refresh()
    {
        if (_view == null)
            return;

        Bind(GetComponent<ClientGuildSystem>() ?? FindFirstObjectByType<ClientGuildSystem>());
        _view.ChipsHost.Clear();
        _view.ListHost.Clear();
        _view.ActionsHost.Clear();

        _view.AddChip("guild-members", "メンバー", _mode == ListMode.Members, () =>
        {
            if (_guildSystem != null && _guildSystem.HasPendingGuildCommand)
                return;
            _mode = ListMode.Members;
            _selectedIndex = 0;
            Refresh();
        });
        _view.AddChip("guild-candidates", "勧誘候補", _mode == ListMode.Candidates, () =>
        {
            if (_guildSystem != null && _guildSystem.HasPendingGuildCommand)
                return;
            _mode = ListMode.Candidates;
            _selectedIndex = 0;
            Refresh();
        });

        if (_guildSystem == null)
        {
            _view.SetSubtitle("ギルド情報を受信していません。");
            _view.AddEmptyRow("接続情報を待っています。");
            return;
        }

        _selectedIndex = Clamp(_selectedIndex, ActiveCount());
        ClientGuildPendingCommand pending = _guildSystem.PendingCommand;
        bool hasInvite = !string.IsNullOrEmpty(_guildSystem.PendingInviteGuildId);

        _builder.Clear();
        if (pending != null)
            _builder.Append("[処理中] ").Append(pending.Operation).Append("　完了通知を待っています");
        else if (_guildSystem.HasGuild)
            _builder.Append(_guildSystem.GuildName).Append("（").Append(_guildSystem.Members.Count).Append(" 人）");
        else
            _builder.Append("ギルド未所属");

        if (hasInvite)
        {
            _builder.Append('\n').Append("[勧誘] ").Append(_guildSystem.PendingInviteFromUserId)
                .Append(" から「").Append(_guildSystem.PendingInviteGuildName).Append("」へ");
        }

        _view.SetSubtitle(_builder.ToString());

        if (_mode == ListMode.Members)
        {
            if (!_guildSystem.HasGuild || _guildSystem.Members.Count == 0)
            {
                _view.AddEmptyRow(_guildSystem.HasGuild ? "メンバーはいません" : "未所属です。[F] でギルドを設立できます。");
            }
            else
            {
                for (int i = 0; i < _guildSystem.Members.Count; i++)
                {
                    int idx = i;
                    ClientGuildMember m = _guildSystem.Members[i];
                    string name = m.IsMaster ? $"{m.UserId}（マスター）" : m.UserId;
                    string status = m.IsOnline
                        ? (!string.IsNullOrEmpty(m.ZoneName) ? $"オンライン @{m.ZoneName}" : "オンライン")
                        : "オフライン";
                    _view.AddRow("guild-member-" + i, name, status, i == _selectedIndex, !m.IsOnline, () =>
                    {
                        _selectedIndex = idx;
                        Refresh();
                    });
                }
            }
        }
        else
        {
            if (_guildSystem.Candidates.Count == 0)
            {
                _view.AddEmptyRow("勧誘候補がいません");
            }
            else
            {
                for (int i = 0; i < _guildSystem.Candidates.Count; i++)
                {
                    int idx = i;
                    ClientGuildCandidate c = _guildSystem.Candidates[i];
                    _view.AddRow("guild-cand-" + i, c.UserId, string.Empty, i == _selectedIndex, false, () =>
                    {
                        _selectedIndex = idx;
                        Refresh();
                    });
                }
            }
        }

        bool busy = pending != null;
        if (hasInvite || !_guildSystem.HasGuild || _mode == ListMode.Candidates)
        {
            string primaryLabel = hasInvite ? "招待を承諾" : !_guildSystem.HasGuild ? "ギルドを設立" : "選択した候補を勧誘";
            bool primaryEnabled = !busy && (hasInvite || !_guildSystem.HasGuild || CanInviteSelected());
            _view.AddAction("guild-primary", "F", primaryLabel, primaryEnabled, () =>
            {
                HandlePrimary();
                Refresh();
            });
        }
        string secondaryLabel = hasInvite ? "招待を辞退" : _guildSystem.HasGuild ? "ギルドを脱退" : "候補を更新";
        _view.AddAction("guild-secondary", "X", secondaryLabel, !busy, () =>
        {
            HandleSecondary();
            Refresh();
        });
        _view.AddAction("guild-kick", "R", "選択メンバーを除名", !busy && CanKickSelected(), () =>
        {
            HandleKick();
            Refresh();
        });
    }

    private void HandlePrimary()
    {
        if (_guildSystem == null || _guildSystem.HasPendingGuildCommand)
            return;
        if (!string.IsNullOrEmpty(_guildSystem.PendingInviteGuildId))
        {
            _guildSystem.RespondToInvite(true);
            return;
        }

        if (!_guildSystem.HasGuild)
        {
            _guildSystem.RequestCreate();
            return;
        }

        if (_mode != ListMode.Candidates)
            return;

        IReadOnlyList<ClientGuildCandidate> candidates = _guildSystem.Candidates;
        if (CanInviteSelected() && _selectedIndex >= 0 && _selectedIndex < candidates.Count)
            _guildSystem.RequestInvite(candidates[_selectedIndex].UserId);
    }

    private void HandleSecondary()
    {
        if (_guildSystem == null || _guildSystem.HasPendingGuildCommand)
            return;
        if (!string.IsNullOrEmpty(_guildSystem.PendingInviteGuildId))
        {
            _guildSystem.RespondToInvite(false);
            return;
        }

        if (_guildSystem.HasGuild)
            _guildSystem.RequestLeave();
        else
            _guildSystem.RequestCandidates();
    }

    private void HandleKick()
    {
        if (!CanKickSelected())
            return;

        IReadOnlyList<ClientGuildMember> members = _guildSystem.Members;
        if (_selectedIndex >= 0 && _selectedIndex < members.Count)
            _guildSystem.RequestKick(members[_selectedIndex].UserId);
    }

    private void ToggleMode()
    {
        if (_guildSystem != null && _guildSystem.HasPendingGuildCommand)
            return;
        _mode = _mode == ListMode.Members ? ListMode.Candidates : ListMode.Members;
        _selectedIndex = 0;
    }

    private int ActiveCount() => _guildSystem == null ? 0 : _mode == ListMode.Members
        ? _guildSystem.Members.Count : _guildSystem.Candidates.Count;

    private bool CanInviteSelected()
        => IsLocalMaster() && _mode == ListMode.Candidates && _selectedIndex >= 0 &&
           _selectedIndex < _guildSystem.Candidates.Count;

    private bool CanKickSelected()
    {
        if (_guildSystem == null || !IsLocalMaster() || _mode != ListMode.Members ||
            _selectedIndex < 0 || _selectedIndex >= _guildSystem.Members.Count)
            return false;

        Client client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        return client != null && !string.Equals(_guildSystem.Members[_selectedIndex].UserId, client.AuthenticatedUserId, StringComparison.Ordinal);
    }

    private bool IsLocalMaster()
    {
        Client client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        return client != null && !string.IsNullOrEmpty(client.AuthenticatedUserId) &&
               string.Equals(_guildSystem.MasterUserId, client.AuthenticatedUserId, StringComparison.Ordinal);
    }

    private static int Clamp(int index, int count) => count <= 0 ? 0 : Mathf.Clamp(index, 0, count - 1);

    private void Bind(ClientGuildSystem system)
    {
        if (_guildSystem == system)
            return;
        if (_guildSystem != null)
            _guildSystem.GuildChanged -= OnGuildChanged;
        _guildSystem = system;
        if (_guildSystem != null)
            _guildSystem.GuildChanged += OnGuildChanged;
    }

    private void OnGuildChanged()
    {
        _selectedIndex = Clamp(_selectedIndex, ActiveCount());
        if (_isOpen)
            Refresh();
    }
}
