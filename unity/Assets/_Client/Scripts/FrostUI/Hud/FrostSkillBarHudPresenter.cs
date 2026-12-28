using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

/// <summary>
/// 下中央のスキル6枠。スキル使用キー（設定のスロット 1〜6）もここだけが処理する。
/// Frost では旧 <c>SkillBarHudPresenter</c> を取り付けないため、二重に発火しない。
/// </summary>
public sealed class FrostSkillBarHudPresenter : MonoBehaviour
{
    private const int Slots = FrostSkillBarViewModel.SlotCount;
    private const float CooldownIntervalSec = 0.1f;

    private static readonly Key[] DefaultKeys = { Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6 };

    private static readonly ClientSettingId[] SettingIds =
    {
        ClientSettingId.SkillSlot1Key,
        ClientSettingId.SkillSlot2Key,
        ClientSettingId.SkillSlot3Key,
        ClientSettingId.SkillSlot4Key,
        ClientSettingId.SkillSlot5Key,
        ClientSettingId.SkillSlot6Key,
    };

    private readonly FrostSkillOrb[] _orbs = new FrostSkillOrb[Slots];
    private readonly FrostSkillSlotState[] _applied = new FrostSkillSlotState[Slots];
    private readonly bool[] _hasApplied = new bool[Slots];
    private readonly ClientSkillView[] _skills = new ClientSkillView[Slots];
    private readonly float[] _lastRemaining = new float[Slots];
    private ClientSkillSystem _skillSystem;
    private ClientSettingsService _settings;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private bool _dirty = true;
    private float _nextCooldownTime;

    private void Start()
    {
        _uiRoot = FrostUiRoot.EnsureInstance();
        _view = FrostHudView.Attach(_uiRoot, FrostUiRoot.Layer.Hud, "FrostUI/Hud/FrostSkillBar", "skill-bar");
        if (_view == null)
        {
            enabled = false;
            return;
        }

        for (int i = 0; i < Slots; i++)
        {
            _orbs[i] = new FrostSkillOrb();
            _view.Add(_orbs[i]);
        }

        _settings = ClientSettingsService.Instance;
        if (_settings != null)
            _settings.SettingsChanged += MarkDirty;

        TryBindSkillSystem();
        Redraw();
    }

    private void Update()
    {
        if (_view == null)
            return;

        TryBindSkillSystem();
        HandleInput();
        if (_dirty)
        {
            _dirty = false;
            Redraw();
        }

        if (Time.unscaledTime < _nextCooldownTime)
            return;

        _nextCooldownTime = Time.unscaledTime + CooldownIntervalSec;
        UpdateCooldowns();
    }

    private void OnDestroy()
    {
        if (_skillSystem != null)
        {
            _skillSystem.SkillsChanged -= MarkDirty;
            _skillSystem.LoadoutChanged -= MarkDirty;
        }

        if (_settings != null)
            _settings.SettingsChanged -= MarkDirty;

        if (_uiRoot != null && _view != null)
            _uiRoot.UnregisterView(_view);
    }

    private void MarkDirty() => _dirty = true;

    private void TryBindSkillSystem()
    {
        if (_skillSystem != null)
            return;

        _skillSystem = FindFirstObjectByType<ClientSkillSystem>();
        if (_skillSystem == null)
            return;

        _skillSystem.SkillsChanged += MarkDirty;
        _skillSystem.LoadoutChanged += MarkDirty;
        _dirty = true;
    }

    private Key BoundKey(int slot)
        => ClientSettingsService.Instance != null ? ClientSettingsService.Instance.GetBoundKey(SettingIds[slot]) : DefaultKeys[slot];

    private void HandleInput()
    {
        if (_skillSystem == null || HudInputGate.IsComposingText || HudInputGate.IsModalOpen)
            return;

        Keyboard keyboard = Keyboard.current;
        if (keyboard == null)
            return;

        for (int i = 0; i < Slots; i++)
        {
            Key key = BoundKey(i);
            if (_skills[i] != null && key != Key.None && keyboard[key].wasPressedThisFrame)
                _skillSystem.RequestUse(_skills[i].SkillId);
        }
    }

    private void Redraw()
    {
        for (int i = 0; i < Slots; i++)
        {
            ClientSkillView skill = _skillSystem?.GetSlotSkill(i);
            _skills[i] = skill;
            FrostSkillSlotState state = FrostSkillBarViewModel.BuildSlot(
                skill?.SkillId, skill?.Name, skill?.CooldownSeconds ?? 0f, FrostSkillBarViewModel.FormatKeyLabel(BoundKey(i).ToString()));
            if (_hasApplied[i] && state.Equals(_applied[i]))
                continue;

            _applied[i] = state;
            _hasApplied[i] = true;
            if (state.IsEmpty)
                _orbs[i].SetEmpty(state.KeyLabel);
            else
                _orbs[i].SetSkill(state.Glyph, state.KeyLabel, state.Name);

            _lastRemaining[i] = 0f;
        }

        _nextCooldownTime = 0f;
    }

    private void UpdateCooldowns()
    {
        if (_skillSystem == null)
            return;

        for (int i = 0; i < Slots; i++)
        {
            if (_skills[i] == null)
                continue;

            float remaining = _skillSystem.GetDisplayRemainingCooldown(_skills[i]);
            // 0 のままなら触らない。残りがある間だけ毎回反映する。
            if (remaining <= 0f && _lastRemaining[i] <= 0f)
                continue;

            _lastRemaining[i] = remaining;
            _orbs[i].SetCooldown(remaining, _applied[i].CooldownTotal);
        }
    }
}
