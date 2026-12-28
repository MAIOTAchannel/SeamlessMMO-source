using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>
/// 右上のパーティと招待。P で表示を切り替え、Y/N/L と F1〜F4（Shift で追放）を処理する。
/// イベント（<see cref="ClientPartySystem.PartyChanged"/>）で再描画する。
/// </summary>
public sealed class FrostPartyHudPresenter : MonoBehaviour
{
    private static readonly Key[] SlotKeys = { Key.F1, Key.F2, Key.F3, Key.F4 };

    private sealed class MemberRow
    {
        public VisualElement Root;
        public Label Name;
        public Label Detail;
        public FrostBar Bar;
        public Label Hp;
        public Label Mp;
    }

    private readonly List<MemberRow> _rows = new();
    private ClientPartySystem _party;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private VisualElement _members;
    private VisualElement _invite;
    private Label _inviteText;
    private bool _visible = true;
    private bool _dirty = true;

    private void Start()
    {
        _party = FindFirstObjectByType<ClientPartySystem>();
        if (_party == null)
        {
            Debug.LogWarning("[FrostPartyHud] ClientPartySystem が見つからないため HUD を表示しません。");
            enabled = false;
            return;
        }

        _uiRoot = FrostUiRoot.EnsureInstance();
        _view = FrostHudView.Attach(_uiRoot, FrostUiRoot.Layer.Hud, "FrostUI/Hud/FrostParty", "party");
        if (_view == null)
        {
            enabled = false;
            return;
        }

        _members = _view.Q<VisualElement>("members");
        _invite = _view.Q<VisualElement>("invite");
        _inviteText = _view.Q<Label>("invite-text");
        _view.Q<Label>("accept-key").text = FrostText.InviteAcceptKey;
        _view.Q<Label>("accept-label").text = FrostText.InviteAccept;
        _view.Q<Label>("decline-key").text = FrostText.InviteDeclineKey;
        _view.Q<Label>("decline-label").text = FrostText.InviteDecline;
        _view.Q<VisualElement>("accept-label").parent.AddManipulator(new Clickable(() => _party.RespondToInvite(accept: true)));
        _view.Q<VisualElement>("decline-label").parent.AddManipulator(new Clickable(() => _party.RespondToInvite(accept: false)));

        _party.PartyChanged += MarkDirty;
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
        if (_party != null)
            _party.PartyChanged -= MarkDirty;

        if (_uiRoot != null && _view != null)
            _uiRoot.UnregisterView(_view);
    }

    private void MarkDirty() => _dirty = true;

    private void HandleInput()
    {
        Keyboard keyboard = Keyboard.current;
        if (keyboard == null || HudInputGate.IsComposingText || HudInputGate.IsModalOpen)
            return;

        if (keyboard.pKey.wasPressedThisFrame)
        {
            _visible = !_visible;
            _dirty = true;
            if (_visible)
                _party.RequestCandidates();
        }

        if (!_visible)
            return;

        if (keyboard.yKey.wasPressedThisFrame)
            _party.RespondToInvite(accept: true);
        if (keyboard.nKey.wasPressedThisFrame)
            _party.RespondToInvite(accept: false);
        if (keyboard.lKey.wasPressedThisFrame)
            _party.RequestLeave();

        bool kick = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed;
        for (int slot = 0; slot < FrostPartyHudViewModel.HotkeySlots; slot++)
        {
            if (!keyboard[SlotKeys[slot]].wasPressedThisFrame)
                continue;

            if (kick)
                _party.RequestKickMember(slot);
            else
                _party.RequestInviteCandidate(slot);
        }
    }

    private void Redraw()
    {
        IReadOnlyList<ClientPartyMember> members = _party.Members;
        bool hasInvite = !string.IsNullOrEmpty(_party.PendingInvitePartyId);
        bool show = FrostPartyHudViewModel.ShouldShow(_visible, members.Count, hasInvite);
        _view.EnableInClassList("frost-hidden", !show);
        if (!show)
            return;

        _invite.EnableInClassList("frost-hidden", !hasInvite);
        if (hasInvite)
            _inviteText.text = FrostPartyHudViewModel.InviteText(_party.PendingInviteFromUserId);

        List<FrostPartyMemberState> states = FrostPartyHudViewModel.BuildMembers(members);
        while (_rows.Count < states.Count)
            _rows.Add(CreateRow());

        for (int i = 0; i < _rows.Count; i++)
        {
            MemberRow row = _rows[i];
            row.Root.EnableInClassList("frost-hidden", i >= states.Count);
            if (i >= states.Count)
                continue;

            FrostPartyMemberState state = states[i];
            row.Name.text = state.Name;
            row.Detail.text = state.Detail;
            row.Hp.text = state.HpText;
            row.Mp.text = state.MpText;
            row.Bar.SetValue(state.HpRatio, 1f);
            row.Root.EnableInClassList("frost-party__member--offline", !state.Online);
        }
    }

    private MemberRow CreateRow()
    {
        var row = new MemberRow { Root = new VisualElement() };
        row.Root.AddToClassList("frost-party__member");
        var head = new VisualElement();
        head.AddToClassList("frost-party__member-head");
        row.Name = new Label();
        row.Name.AddToClassList("frost-party__name");
        row.Detail = new Label();
        row.Detail.AddToClassList("frost-party__detail");
        head.Add(row.Name);
        head.Add(row.Detail);
        row.Bar = new FrostBar();
        row.Bar.AddToClassList("frost-hud-bar");
        var nums = new VisualElement();
        nums.AddToClassList("frost-party__nums");
        row.Hp = new Label();
        row.Hp.AddToClassList("frost-party__num");
        row.Mp = new Label();
        row.Mp.AddToClassList("frost-party__num");
        nums.Add(row.Hp);
        nums.Add(row.Mp);
        row.Root.Add(head);
        row.Root.Add(row.Bar);
        row.Root.Add(nums);
        _members.Add(row.Root);
        return row;
    }
}
