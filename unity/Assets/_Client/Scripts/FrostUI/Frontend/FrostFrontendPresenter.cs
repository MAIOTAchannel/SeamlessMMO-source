using System;
using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using Seamless.WorldStreaming;

/// <summary>
/// Frost のタイトルとログイン。StartScene ではタイトル、LoginScene ではログイン面を開いた状態で表示し、
/// ゲームシーンへ直接入った場合（Overlay）は Client を見つけて同じ画面で認証する。
/// </summary>
[DisallowMultipleComponent]
public sealed class FrostFrontendPresenter : MonoBehaviour
{
    /// <summary>表示する画面。</summary>
    public enum PresentationMode
    {
        /// <summary>タイトル（StartScene）。</summary>
        StartScene = 0,

        /// <summary>ログイン（LoginScene）。</summary>
        LoginScene = 1,

        /// <summary>ゲームシーンの上に重ねる（タイトル → ログイン）。</summary>
        Overlay = 2,
    }

    /// <summary>前回ログインに成功したユーザー名の保存キー。</summary>
    public const string LastUsernamePreference = "frost.ui.lastUsername";

    private const string ScreenName = "frontend";
    private const long SpinnerStepMs = 120;
    private static int _blockingCount;

    private readonly FrostLoginViewModel _login = new();
    [SerializeField] private PresentationMode _mode;
    private FrostUiRoot _uiRoot;
    private VisualElement _view;
    private bool _blocking;
    private bool _leaving;
    private bool _panelOpen;
    private bool _ownsDedicatedLogin;
    private string _gameplaySceneName = string.Empty;
    private string _gameplayUnavailableReason;
    private Client _client;
    private int _spinnerStep;

    private VisualElement _menu;
    private VisualElement _panel;
    private Button _startButton;
    private Button _quitButton;
    private TextField _usernameField;
    private TextField _passwordField;
    private Button _submitButton;
    private Button _registerButton;
    private Button _backButton;
    private VisualElement _statusRow;
    private VisualElement _spinner;
    private Label _statusLabel;
    private Label _buildInfo;

    /// <summary>Frost のタイトル・ログインがゲーム操作を止めているか。</summary>
    public static bool IsBlocking => _blockingCount > 0;

    /// <summary>現在の表示モード。</summary>
    public PresentationMode Mode => _mode;

    /// <summary>表示する画面を設定する。Start より前に呼ぶ。</summary>
    public void Configure(PresentationMode mode) => _mode = mode;

    /// <summary>指定したモードのフロントエンドを GameObject ごと作る。既にあれば何もしない。</summary>
    public static FrostFrontendPresenter Create(PresentationMode mode)
    {
        FrostFrontendPresenter existing = FindFirstObjectByType<FrostFrontendPresenter>();
        if (existing != null)
            return existing;

        var host = new GameObject(nameof(FrostFrontendPresenter));
        FrostFrontendPresenter presenter = host.AddComponent<FrostFrontendPresenter>();
        presenter.Configure(mode);
        return presenter;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() => _blockingCount = 0;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Scene activeScene = SceneManager.GetActiveScene();
        if (activeScene.name == FrontendSceneFlow.StartSceneName)
        {
            if (IsAutoLoginRequested())
            {
                string gameplayScene = FrontendSceneFlow.ResolveGameplaySceneName();
                if (!string.IsNullOrEmpty(gameplayScene))
                    WorldStreamingCatalog.LoadScene(gameplayScene, LoadSceneMode.Single);
                else
                    Debug.LogError("[FrostFrontend] ビルド設定にゲームシーンがありません。");
                return;
            }

            Create(PresentationMode.StartScene);
            return;
        }

        if (activeScene.name == FrontendSceneFlow.LoginSceneName)
        {
            FrontendSceneFlow.DedicatedLoginActive = true;
            Create(PresentationMode.LoginScene);
            return;
        }

        if (FrontendSceneFlow.DedicatedLoginActive)
            return;

        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.SkipTitleScreen)
            return;

        Create(PresentationMode.Overlay);
    }

    private void Start()
    {
        if (_mode != PresentationMode.Overlay && IsAutoLoginRequested())
        {
            // 自動ログインではタイトルもログインも出さず、ゲームシーン側の Client に任せる。
            LoadGameplaySingle();
            return;
        }

        _uiRoot = FrostUiRoot.EnsureInstance();
        BuildView();
        SetBlocking(true);
        if (_mode == PresentationMode.StartScene)
            EnsureTitleCamera();

        _uiRoot.PushScreen(ScreenName, _view, FrostUiRoot.Layer.Overlay, true, _startButton);
        if (_mode == PresentationMode.LoginScene)
        {
            OpenPanel();
            StartCoroutine(LoadGameplayBehindLogin());
        }
        else if (_mode == PresentationMode.Overlay)
        {
            _client = FindFirstObjectByType<Client>();
            _buildInfo.text = FrostLoginViewModel.FormatBuildInfo(Application.version, FrostLoginViewModel.FormatServerLabel(_client != null ? _client.AuthServerAddress : string.Empty));
        }
    }

    private void OnDestroy()
    {
        SetBlocking(false);
        if (_ownsDedicatedLogin)
        {
            FrontendSceneFlow.DedicatedLoginActive = false;
            _ownsDedicatedLogin = false;
        }

        if (_view != null && _view.parent != null && _uiRoot != null && _uiRoot.Stack.Top == _view)
            _uiRoot.PopScreen();
    }

    /// <summary>F8 のオフラインデバッグ用に画面を閉じる。</summary>
    public void DismissForOfflineDebug() => DismissImmediately();

    /// <summary>取引実証のデモが認証を済ませた後に画面を閉じる。</summary>
    public void DismissForAuthenticatedTradeProof()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && client.TradeProofEnabled && client.CurrentSessionState == Client.SessionState.Connected)
            DismissImmediately();
    }

    private void DismissImmediately()
    {
        if (!_blocking)
            return;

        if (_mode == PresentationMode.StartScene)
        {
            Close();
            LoadGameplaySingle();
            return;
        }

        FinishLogin();
    }

    // ---- 構築 -----------------------------------------------------------------

    private void BuildView()
    {
        VisualTreeAsset tree = Resources.Load<VisualTreeAsset>("FrostUI/Frontend/FrostFrontend");
        VisualElement instance = tree.Instantiate();
        _view = instance.Q<VisualElement>("frontend");
        _view.RemoveFromHierarchy();
        _view.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);

        _view.Q<VisualElement>("sky-host").Add(new FrostSkyBackground());
        _view.Q<Label>("title").text = FrostText.GameTitle;
        _view.Q<Label>("subtitle").text = FrostText.GameSubtitle;
        _menu = _view.Q<VisualElement>("menu");
        _startButton = _view.Q<Button>("start");
        _startButton.text = FrostText.TitleStart;
        _startButton.clicked += OnStartClicked;
        _quitButton = _view.Q<Button>("quit");
        _quitButton.text = FrostText.TitleQuit;
        _quitButton.clicked += QuitGame;
        _buildInfo = _view.Q<Label>("build-info");
        _buildInfo.text = FrostLoginViewModel.FormatBuildInfo(Application.version, FrostLoginViewModel.FormatServerLabel(NetworkEndpointConfig.ResolveAuthServerAddress(string.Empty)));

        _panel = _view.Q<VisualElement>("panel");
        _view.Q<Label>("panel-title").text = FrostText.LoginHeading;
        _view.Q<Label>("username-label").text = FrostText.LoginUsername;
        _view.Q<Label>("password-label").text = FrostText.LoginPassword;
        _usernameField = _view.Q<TextField>("username");
        _usernameField.maxLength = ClientLoginFlow.MaxUsernameLength;
        _passwordField = _view.Q<TextField>("password");
        _passwordField.maxLength = ClientLoginFlow.MaxPasswordLength;
        _passwordField.maskChar = '•';
        _statusRow = _view.Q<VisualElement>("status-row");
        _spinner = _view.Q<VisualElement>("spinner");
        _statusLabel = _view.Q<Label>("status");
        _submitButton = _view.Q<Button>("submit");
        _submitButton.text = $"[{FrostText.LoginSubmitKey}] {FrostText.LoginSubmit}";
        _submitButton.clicked += () => Submit(ClientLoginFlow.Submit.SignIn);
        _registerButton = _view.Q<Button>("register");
        _registerButton.text = $"[{FrostText.LoginRegisterKey}] {FrostText.LoginRegister}";
        _registerButton.clicked += () => Submit(ClientLoginFlow.Submit.Register);
        _backButton = _view.Q<Button>("back");
        _backButton.text = $"[{FrostText.LoginBackKey}] {FrostText.LoginBack}";
        _backButton.clicked += GoBack;

        string saved = PlayerPrefs.GetString(LastUsernamePreference, string.Empty);
        _usernameField.SetValueWithoutNotify(_login.Prefill(saved, string.Empty));
        _login.Changed += RefreshLogin;
        _view.schedule.Execute(StepSpinner).Every(SpinnerStepMs);
        RefreshLogin();
    }

    private void OnStartClicked()
    {
        if (_leaving)
            return;

        if (_mode == PresentationMode.StartScene)
        {
            _leaving = true;
            SceneManager.LoadScene(FrontendSceneFlow.LoginSceneName);
            return;
        }

        OpenPanel();
        if (_client != null && string.IsNullOrEmpty(_usernameField.value))
            _usernameField.SetValueWithoutNotify(_login.Prefill(string.Empty, _client.ConfiguredUsername));
    }

    private void OpenPanel()
    {
        _panelOpen = true;
        _menu.AddToClassList("frost-hidden");
        _panel.RemoveFromClassList("frost-hidden");
        // 表示してから次の更新でクラスを足し、右から溶け込む遷移を走らせる。
        _panel.schedule.Execute(() => _panel.AddToClassList("frost-frontend__panel--open")).StartingIn(30);
        FocusRequestedField();
    }

    private void ClosePanel()
    {
        _panelOpen = false;
        _panel.RemoveFromClassList("frost-frontend__panel--open");
        _panel.AddToClassList("frost-hidden");
        _menu.RemoveFromClassList("frost-hidden");
        _startButton.schedule.Execute(() => _startButton.Focus());
    }

    private void GoBack()
    {
        if (_leaving || !_login.CanEdit)
            return;

        if (_mode == PresentationMode.LoginScene)
        {
            _leaving = true;
            FrontendSceneFlow.DedicatedLoginActive = false;
            SceneManager.LoadScene(FrontendSceneFlow.StartSceneName, LoadSceneMode.Single);
            return;
        }

        ClosePanel();
    }

    // ---- 入力 -----------------------------------------------------------------

    private void OnKeyDown(KeyDownEvent evt)
    {
        if (_leaving || !_panelOpen)
            return;

        bool inTextField = evt.target is VisualElement source && source.GetFirstAncestorOfType<TextField>() != null || evt.target is TextField;
        switch (evt.keyCode)
        {
            case KeyCode.Escape:
                evt.StopPropagation();
                GoBack();
                break;
            case KeyCode.Return:
            case KeyCode.KeypadEnter:
                if (!inTextField)
                    break;

                evt.StopPropagation();
                if (IsUsernameTarget(evt))
                    _passwordField.Focus();
                else
                    Submit(ClientLoginFlow.Submit.SignIn);
                break;
            case KeyCode.N:
                // 文字入力中は N も文字。ボタンにフォーカスがあるときだけ新規登録の操作キーにする。
                if (inTextField)
                    break;

                evt.StopPropagation();
                Submit(ClientLoginFlow.Submit.Register);
                break;
        }
    }

    private bool IsUsernameTarget(KeyDownEvent evt)
        => evt.target == _usernameField || (evt.target is VisualElement element && element.GetFirstAncestorOfType<TextField>() == _usernameField);

    private void Submit(ClientLoginFlow.Submit submit)
    {
        if (_leaving || !_login.CanEdit)
            return;

        if (_client == null)
        {
            _login.ReportBlocked(_gameplayUnavailableReason ?? FrostText.LoginWorldLoading);
            return;
        }

        string username = _usernameField.value ?? string.Empty;
        string password = _passwordField.value ?? string.Empty;
        if (!_login.TryBeginSubmit(username, password, submit))
        {
            FocusRequestedField();
            return;
        }

        _ = RunSessionAsync(username, password, submit);
    }

    private async System.Threading.Tasks.Task RunSessionAsync(string username, string password, ClientLoginFlow.Submit submit)
    {
        Client.SessionStartResult result;
        try
        {
            result = await _client.StartSessionAsync(
                username,
                password,
                submit == ClientLoginFlow.Submit.Register ? Client.SessionStartMode.Register : Client.SessionStartMode.SignIn);
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            result = new Client.SessionStartResult { Success = false, Error = FrostText.LoginSessionError };
        }

        if (this == null || _leaving)
            return;

        _login.ReportResult(result.Success, result.Error);
        if (!result.Success)
        {
            _passwordField.SetValueWithoutNotify(string.Empty);
            FocusRequestedField();
            return;
        }

        PlayerPrefs.SetString(LastUsernamePreference, username);
        PlayerPrefs.Save();
        FinishLogin();
    }

    // ---- 表示の反映 -----------------------------------------------------------

    private void RefreshLogin()
    {
        if (_statusLabel == null)
            return;

        _statusLabel.text = _login.StatusText;
        _statusRow.EnableInClassList("frost-frontend__status--error", _login.Tone == FrostLoginViewModel.StatusTone.Error);
        _statusRow.EnableInClassList("frost-frontend__status--success", _login.Tone == FrostLoginViewModel.StatusTone.Success);
        _spinner.EnableInClassList("frost-hidden", _login.Tone != FrostLoginViewModel.StatusTone.Busy);

        bool editable = _login.CanEdit && !_leaving;
        _usernameField.SetEnabled(editable);
        _passwordField.SetEnabled(editable);
        _submitButton.SetEnabled(editable);
        _registerButton.SetEnabled(editable);
        _backButton.SetEnabled(editable);
    }

    private void StepSpinner()
    {
        if (_login.Tone != FrostLoginViewModel.StatusTone.Busy)
            return;

        _spinnerStep = (_spinnerStep + 1) % 4;
        for (int i = 1; i < 4; i++)
            _spinner.EnableInClassList("frost-frontend__spinner--step" + i, i == _spinnerStep);
    }

    private void FocusRequestedField()
    {
        TextField target = _login.FocusField == ClientLoginFlow.Field.Password ? _passwordField : _usernameField;
        // 無効化の解除と同じフレームではフォーカスできないため、次の更新で渡す。
        target.schedule.Execute(() => target.Focus());
    }

    // ---- シーン遷移 -----------------------------------------------------------

    private IEnumerator LoadGameplayBehindLogin()
    {
        _gameplaySceneName = FrontendSceneFlow.ResolveGameplaySceneName();
        if (string.IsNullOrEmpty(_gameplaySceneName))
        {
            ReportGameplayUnavailable(FrostText.LoginNoGameplayScene);
            yield break;
        }

        Scene loaded = SceneManager.GetSceneByName(_gameplaySceneName);
        if (!loaded.isLoaded)
        {
            // ゲームシーンの Client が自動ログインしないよう、読み込みの間だけ専用ログインを宣言する。
            FrontendSceneFlow.DedicatedLoginActive = true;
            _ownsDedicatedLogin = true;
            AsyncOperation operation = WorldStreamingCatalog.LoadSceneAsync(_gameplaySceneName, LoadSceneMode.Additive);
            if (operation != null)
            {
                while (!operation.isDone)
                    yield return null;
            }

            loaded = SceneManager.GetSceneByName(_gameplaySceneName);
        }

        if (!loaded.isLoaded)
        {
            ReportGameplayUnavailable(FrostText.LoginGameplayLoadFailed);
            yield break;
        }

        SceneManager.SetActiveScene(loaded);
        if (!_blocking)
        {
            // 読み込み中にデバッグ操作で閉じられた場合は、ここでゲームシーンへ切り替える。
            SwitchToGameplay();
            yield break;
        }

        _client = FindFirstObjectByType<Client>();
        if (_client == null)
        {
            ReportGameplayUnavailable(FrostText.LoginNoClient);
            yield break;
        }

        _buildInfo.text = FrostLoginViewModel.FormatBuildInfo(Application.version, FrostLoginViewModel.FormatServerLabel(_client.AuthServerAddress));
        if (string.IsNullOrEmpty(_usernameField.value))
        {
            _usernameField.SetValueWithoutNotify(_login.Prefill(string.Empty, _client.ConfiguredUsername));
            FocusRequestedField();
        }

        if (_client.CurrentSessionState == Client.SessionState.Connected)
            FinishLogin();
    }

    private void ReportGameplayUnavailable(string reason)
    {
        _gameplayUnavailableReason = reason;
        _login.ReportBlocked(reason);
    }

    private void FinishLogin()
    {
        if (!_blocking)
            return;

        Close();
        if (_mode == PresentationMode.Overlay)
        {
            Destroy(gameObject);
            return;
        }

        SwitchToGameplay();
    }

    private void SwitchToGameplay()
    {
        Scene gameplay = string.IsNullOrEmpty(_gameplaySceneName) ? default : SceneManager.GetSceneByName(_gameplaySceneName);
        if (!gameplay.IsValid() || !gameplay.isLoaded)
            return;

        if (_ownsDedicatedLogin)
        {
            FrontendSceneFlow.DedicatedLoginActive = false;
            _ownsDedicatedLogin = false;
        }

        SceneManager.SetActiveScene(gameplay);
        Scene own = gameObject.scene;
        if (own.IsValid() && own != gameplay)
            SceneManager.UnloadSceneAsync(own);
    }

    private void Close()
    {
        SetBlocking(false);
        if (_view != null && _uiRoot != null && _uiRoot.Stack.Top == _view)
            _uiRoot.PopScreen();
        else if (_view != null)
            _view.RemoveFromHierarchy();
    }

    private void SetBlocking(bool blocking)
    {
        if (_blocking == blocking)
            return;

        _blocking = blocking;
        _blockingCount = Math.Max(0, _blockingCount + (blocking ? 1 : -1));
        // 文字入力中と同じ扱いにして、他 HUD のショートカットを止める。
        _uiRoot?.InputGate?.SetComposingText(blocking);
    }

    private void LoadGameplaySingle()
    {
        string gameplay = FrontendSceneFlow.ResolveGameplaySceneName();
        if (string.IsNullOrEmpty(gameplay))
        {
            Debug.LogError("[FrostFrontend] ゲームシーンがビルド設定にありません。");
            return;
        }

        WorldStreamingCatalog.LoadScene(gameplay, LoadSceneMode.Single);
    }

    private static void EnsureTitleCamera()
    {
        if (Camera.allCamerasCount > 0)
            return;

        // StartScene はカメラを持たないため、空の下地だけを描く。
        var host = new GameObject("FrostTitleCamera");
        Camera titleCamera = host.AddComponent<Camera>();
        titleCamera.clearFlags = CameraClearFlags.SolidColor;
        titleCamera.backgroundColor = new Color32(0xB7, 0xC5, 0xD4, 0xFF);
        titleCamera.cullingMask = 0;
    }

    private static void QuitGame()
    {
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    private static bool IsAutoLoginRequested()
        => FrontendSceneFlow.HasAutoLoginArgument(Environment.GetCommandLineArgs()) ||
           string.Equals(Environment.GetEnvironmentVariable("SEAMLESS_AUTOLOGIN"), "true", StringComparison.OrdinalIgnoreCase);
}
