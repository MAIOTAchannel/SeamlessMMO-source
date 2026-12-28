using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>Frost 統合メニューの「パーティ」ページ。</summary>
public sealed class FrostPartyPage : MonoBehaviour, IFrostMenuPage
{
    private enum ListMode { Members, Candidates }

    private ClientPartySystem _partySystem;
    private FrostListPageView _view;
    private ListMode _mode;
    private int _selectedIndex;
    private bool _isOpen;

    public string PageId => "party";
    public string TabTitle => FrostText.MenuTabTitles[3];
    public FrostAvatarCameraMode AvatarCameraMode => FrostAvatarCameraMode.PullBack;
    public string KeyHint => FrostText.PartyKeyHint;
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
        Bind(GetComponent<ClientPartySystem>() ?? FindFirstObjectByType<ClientPartySystem>());
        _partySystem?.RequestCandidates();
        Refresh();
    }

    public void OnClosed() => _isOpen = false;

    public void DiscardUnsavedChanges() { }

    public bool HandleInput(Keyboard keyboard)
    {
        if (keyboard == null || _partySystem == null)
            return false;

        if (keyboard.sKey.wasPressedThisFrame) { ToggleMode(); return true; }
        if (keyboard.upArrowKey.wasPressedThisFrame || keyboard.downArrowKey.wasPressedThisFrame)
        {
            int delta = keyboard.upArrowKey.wasPressedThisFrame ? -1 : 1;
            _selectedIndex = Mathf.Clamp(_selectedIndex + delta, 0, Mathf.Max(0, ActiveCount() - 1));
            return true;
        }

        if (keyboard.fKey.wasPressedThisFrame || keyboard.enterKey.wasPressedThisFrame) { OnPrimary(); return true; }
        if (keyboard.xKey.wasPressedThisFrame) { OnSecondary(); return true; }
        if (keyboard.rKey.wasPressedThisFrame) { OnKick(); return true; }
        return false;
    }

    public void Refresh()
    {
        if (_view == null)
            return;

        Bind(GetComponent<ClientPartySystem>() ?? FindFirstObjectByType<ClientPartySystem>());
        _view.ChipsHost.Clear();
        _view.ListHost.Clear();
        _view.ActionsHost.Clear();

        _view.AddChip("party-members", "メンバー", _mode == ListMode.Members, () =>
        {
            _mode = ListMode.Members;
            _selectedIndex = 0;
            Refresh();
        });
        _view.AddChip("party-candidates", "招待候補", _mode == ListMode.Candidates, () =>
        {
            _mode = ListMode.Candidates;
            _selectedIndex = 0;
            Refresh();
        });

        if (_partySystem == null)
        {
            _view.SetSubtitle("パーティ情報を受信していません。");
            _view.AddEmptyRow("接続情報を待っています。");
            return;
        }

        _selectedIndex = Mathf.Clamp(_selectedIndex, 0, Mathf.Max(0, ActiveCount() - 1));
        bool hasInvite = !string.IsNullOrEmpty(_partySystem.PendingInvitePartyId);
        _view.SetSubtitle(hasInvite
            ? $"{_partySystem.PendingInviteFromUserId} からパーティ招待が届いています。"
            : _partySystem.HasParty ? $"パーティ: {_partySystem.PartyId}" : "パーティ未所属");

        if (_mode == ListMode.Members)
        {
            if (_partySystem.Members.Count == 0)
            {
                _view.AddEmptyRow("メンバーはいません");
            }
            else
            {
                for (int i = 0; i < _partySystem.Members.Count; i++)
                {
                    int idx = i;
                    ClientPartyMember m = _partySystem.Members[i];
                    string name = (m.IsLeader ? "★ " : string.Empty) + m.UserId;
                    string right = $"{m.ZoneName}　HP {FrostPartyHudViewModel.Gauge(m.CurrentHealth, m.MaxHealth)}";
                    _view.AddRow("party-row-" + i, name, right, i == _selectedIndex, !m.IsOnline, () =>
                    {
                        _selectedIndex = idx;
                        Refresh();
                    });
                }
            }
        }
        else
        {
            if (_partySystem.Candidates.Count == 0)
            {
                _view.AddEmptyRow("招待候補がいません");
            }
            else
            {
                for (int i = 0; i < _partySystem.Candidates.Count; i++)
                {
                    int idx = i;
                    ClientPartyCandidate c = _partySystem.Candidates[i];
                    _view.AddRow("party-cand-" + i, c.UserId, c.ZoneName, i == _selectedIndex, false, () =>
                    {
                        _selectedIndex = idx;
                        Refresh();
                    });
                }
            }
        }

        bool canInvite = CanInviteSelected();
        bool canKick = CanKickSelected();
        if (hasInvite || _mode == ListMode.Candidates)
        {
            string primaryLabel = hasInvite ? "招待を承諾" : "選択した候補を招待";
            _view.AddAction("party-primary", "F", primaryLabel, hasInvite || canInvite, () =>
            {
                OnPrimary();
                Refresh();
            });
        }
        string secondaryLabel = hasInvite ? "招待を辞退" : _partySystem.HasParty ? "パーティから脱退" : "候補を更新";
        _view.AddAction("party-secondary", "X", secondaryLabel, true, () =>
        {
            OnSecondary();
            Refresh();
        });
        _view.AddAction("party-kick", "R", "選択メンバーを除名", canKick, () =>
        {
            OnKick();
            Refresh();
        });
    }

    private void OnPrimary()
    {
        if (_partySystem == null)
            return;
        if (!string.IsNullOrEmpty(_partySystem.PendingInvitePartyId))
            _partySystem.RespondToInvite(true);
        else if (CanInviteSelected())
            _partySystem.RequestInviteCandidate(_selectedIndex);
    }

    private void OnSecondary()
    {
        if (_partySystem == null)
            return;
        if (!string.IsNullOrEmpty(_partySystem.PendingInvitePartyId))
            _partySystem.RespondToInvite(false);
        else if (_partySystem.HasParty)
            _partySystem.RequestLeave();
        else
            _partySystem.RequestCandidates();
    }

    private void OnKick()
    {
        if (CanKickSelected())
            _partySystem.RequestKickMember(_selectedIndex);
    }

    private void ToggleMode()
    {
        _mode = _mode == ListMode.Members ? ListMode.Candidates : ListMode.Members;
        _selectedIndex = 0;
    }

    private int ActiveCount() => _partySystem == null ? 0 : _mode == ListMode.Members
        ? _partySystem.Members.Count : _partySystem.Candidates.Count;

    private bool CanKickSelected()
    {
        if (_partySystem == null || _mode != ListMode.Members || _selectedIndex < 0 ||
            _selectedIndex >= _partySystem.Members.Count)
            return false;

        if (!IsLocalLeader(out Client client))
            return false;

        return !string.Equals(_partySystem.Members[_selectedIndex].UserId, client.AuthenticatedUserId, StringComparison.Ordinal);
    }

    private bool CanInviteSelected()
    {
        if (_partySystem == null || _mode != ListMode.Candidates || _selectedIndex < 0 ||
            _selectedIndex >= _partySystem.Candidates.Count)
            return false;

        return !_partySystem.HasParty || IsLocalLeader(out _);
    }

    private bool IsLocalLeader(out Client client)
    {
        client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        return client != null && !string.IsNullOrEmpty(client.AuthenticatedUserId) &&
               string.Equals(_partySystem.LeaderUserId, client.AuthenticatedUserId, StringComparison.Ordinal);
    }

    private void Bind(ClientPartySystem system)
    {
        if (_partySystem == system)
            return;
        if (_partySystem != null)
            _partySystem.PartyChanged -= OnPartyChanged;
        _partySystem = system;
        if (_partySystem != null)
            _partySystem.PartyChanged += OnPartyChanged;
    }

    private void OnPartyChanged()
    {
        if (_isOpen)
            Refresh();
    }
}
