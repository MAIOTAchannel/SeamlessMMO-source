using UnityEngine;
using UnityEngine.UIElements;

/// <summary>右下の通信診断 HUD。設定で表示有効のときだけ 0.5 秒ごとに文字を更新する。</summary>
public sealed class FrostDiagnosticsHudPresenter : MonoBehaviour
{
    private const float RefreshIntervalSec = 0.5f;

    private Client _client;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private Label _text;
    private float _nextRefreshTime;
    private bool _lastVisible;
    private string _lastText = string.Empty;

    private void Start()
    {
        _uiRoot = FrostUiRoot.EnsureInstance();
        _view = FrostHudView.Attach(_uiRoot, FrostUiRoot.Layer.Hud, "FrostUI/Hud/FrostDiagnostics", "diagnostics");
        if (_view == null)
        {
            enabled = false;
            return;
        }

        _text = _view.Q<Label>("diagnostics-text");
        _client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
    }

    private void Update()
    {
        if (_view == null || Time.unscaledTime < _nextRefreshTime)
            return;

        _nextRefreshTime = Time.unscaledTime + RefreshIntervalSec;
        ClientSettingsService settings = ClientSettingsService.Instance;
        bool visible = settings != null && settings.GetSettingValue(ClientSettingId.NetworkDiagnostics) > 0f;
        if (visible != _lastVisible)
        {
            _lastVisible = visible;
            _view.EnableInClassList("frost-hidden", !visible);
        }

        if (!visible)
            return;

        _client ??= GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        string nextText = BuildDiagnosticsText(_client);
        if (nextText != _lastText)
        {
            _lastText = nextText;
            _text.text = nextText;
        }
    }

    /// <summary>Client の接続・ゾーン・受信範囲から通信診断テキストを生成する。</summary>
    public static string BuildDiagnosticsText(Client client)
    {
        if (client == null)
            return FrostDiagnosticsViewModel.Build(false, false, -1, 0, 0, 0f, 0);

        return FrostDiagnosticsViewModel.Build(
            true,
            client.IsConnected,
            client.PingMilliseconds,
            client.CurrentZoneId,
            client.LocalEntityId,
            client.OtherPlayerVisibilityDistance,
            client.MaxVisibleOtherPlayers);
    }

    private void OnDestroy()
    {
        if (_uiRoot != null && _view != null)
            _uiRoot.UnregisterView(_view);
    }
}
