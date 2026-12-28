using UnityEngine;
using UnityEngine.UIElements;

/// <summary>下中央の Lv・EXP・HP・MP。<see cref="ClientStatusSystem.StatusChanged"/> を購読し、値が変わったときだけ DOM を触る。</summary>
public sealed class FrostStatusHudPresenter : MonoBehaviour
{
    private ClientStatusSystem _status;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private VisualElement _progressView;
    private Label _level;
    private Label _expText;
    private Label _hpText;
    private Label _mpText;
    private FrostBar _expBar;
    private FrostBar _hpBar;
    private FrostBar _mpBar;
    private FrostStatusHudState _applied;
    private bool _hasApplied;

    private void Start()
    {
        _uiRoot = FrostUiRoot.EnsureInstance();
        VisualElement root = FrostHudView.Load("FrostUI/Hud/FrostStatusHud", "status-root");
        _view = root?.Q<VisualElement>("status") ?? FrostHudView.Load("FrostUI/Hud/FrostStatusHud", "status");
        _progressView = root?.Q<VisualElement>("status-progress");
        if (_view == null)
        {
            enabled = false;
            return;
        }

        _view.RemoveFromHierarchy();
        _uiRoot.RegisterView(FrostUiRoot.Layer.Hud, _view);
        FrostHudLayoutManager.RegisterKnown(_view, "status");

        if (_progressView != null)
        {
            _progressView.RemoveFromHierarchy();
            _uiRoot.RegisterView(FrostUiRoot.Layer.Hud, _progressView);
            FrostHudLayoutManager.RegisterKnown(_progressView, "status-progress");
        }

        VisualElement expScope = _progressView ?? _view;
        _level = expScope.Q<Label>("level");
        _expText = expScope.Q<Label>("exp-text");
        _hpText = _view.Q<Label>("hp-text");
        _mpText = _view.Q<Label>("mp-text");
        _view.Q<Label>("hp-label").text = FrostText.HpLabel;
        _view.Q<Label>("mp-label").text = FrostText.MpLabel;
        _expBar = FrostHudView.AddBar(expScope.Q<VisualElement>("exp-host"), "frost-hud-bar", "frost-bar--exp-hud", "frost-status__exp");
        _hpBar = FrostHudView.AddBar(_view.Q<VisualElement>("hp-host"), "frost-hud-bar", "frost-bar--thick");
        _mpBar = FrostHudView.AddBar(_view.Q<VisualElement>("mp-host"), "frost-hud-bar", "frost-bar--mp");
        TryBind();
    }

    private void Update()
    {
        if (_status == null)
            TryBind();
    }

    private void OnDestroy()
    {
        if (_status != null)
            _status.StatusChanged -= Apply;

        if (_uiRoot != null)
        {
            if (_view != null)
                _uiRoot.UnregisterView(_view);
            if (_progressView != null)
                _uiRoot.UnregisterView(_progressView);
        }
    }

    private void TryBind()
    {
        _status = FindFirstObjectByType<ClientStatusSystem>();
        if (_status == null)
            return;

        _status.StatusChanged += Apply;
        Apply();
    }

    private void Apply()
    {
        if (_status == null || _view == null)
            return;

        FrostStatusHudState state = FrostStatusHudViewModel.Build(
            _status.Level, _status.CurrentHealth, _status.MaxHealth, _status.CurrentMana, _status.MaxMana,
            _status.Experience, _status.ExperienceToNextLevel);
        if (_hasApplied && state.Equals(_applied))
            return;

        _applied = state;
        _hasApplied = true;
        _level.text = state.LevelText;
        _expText.text = state.ExpText;
        _hpText.text = state.HpText;
        _mpText.text = state.MpText;
        _expBar.SetValue(state.ExpRatio, 1f);
        _hpBar.SetValue(state.HpRatio, 1f);
        _mpBar.SetValue(state.MpRatio, 1f);
    }
}
