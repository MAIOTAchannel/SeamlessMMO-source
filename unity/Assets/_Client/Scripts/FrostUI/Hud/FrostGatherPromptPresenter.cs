using UnityEngine;
using UnityEngine.UIElements;

/// <summary>
/// 採取や近接操作の白い面プロンプト（例: <c>[E] 薬草を採取</c>）。
/// 操作判定・通信は <see cref="WorldInteractionPresenter"/> が持ち、このクラスは差分表示だけを行う。
/// </summary>
public sealed class FrostGatherPromptPresenter : MonoBehaviour
{
    private WorldInteractionPresenter _worldInteraction;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private Label _keyLabel;
    private Label _textLabel;
    private FrostGatherPromptState _applied;
    private bool _hasApplied;

    private void Start()
    {
        _uiRoot = FrostUiRoot.EnsureInstance();
        _view = FrostHudView.Attach(_uiRoot, FrostUiRoot.Layer.Hud, "FrostUI/Hud/FrostGatherPrompt", "gather-prompt");
        if (_view == null)
        {
            enabled = false;
            return;
        }

        _keyLabel = _view.Q<Label>("gather-key");
        _textLabel = _view.Q<Label>("gather-text");
        _worldInteraction = GetComponent<WorldInteractionPresenter>() ?? FindFirstObjectByType<WorldInteractionPresenter>();
        Apply(FrostGatherPromptState.Hidden);
    }

    private void LateUpdate()
    {
        if (_view == null)
            return;

        if (_worldInteraction == null)
            _worldInteraction = GetComponent<WorldInteractionPresenter>() ?? FindFirstObjectByType<WorldInteractionPresenter>();

        FrostGatherPromptState state = _worldInteraction != null
            ? _worldInteraction.CurrentFrostPrompt
            : FrostGatherPromptState.Hidden;
        Apply(state);
    }

    private void OnDestroy()
    {
        if (_uiRoot != null && _view != null)
            _uiRoot.UnregisterView(_view);
    }

    private void Apply(FrostGatherPromptState state)
    {
        if (_hasApplied && state.Equals(_applied))
            return;

        _applied = state;
        _hasApplied = true;
        _view.EnableInClassList("frost-hidden", !state.Visible);
        if (!state.Visible)
            return;

        _keyLabel.EnableInClassList("frost-hidden", !state.ShowKey);
        if (state.ShowKey)
            _keyLabel.text = state.KeyLabel;

        _textLabel.text = state.Text;
    }
}
