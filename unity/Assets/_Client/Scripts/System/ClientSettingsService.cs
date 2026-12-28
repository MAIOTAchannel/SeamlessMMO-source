using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// ローカル設定を PlayerPrefs へ永続化し、各 Unity / クライアント API へ即時反映するサービス。
/// </summary>
/// <remarks>
/// 設定画面を一度も開かなくても起動時に反映されるよう、Client と同じ GameObject に自己追加する。
/// </remarks>
public sealed class ClientSettingsService : MonoBehaviour
{
    /// <summary>重い描画 API の再適用が必要かを判定するための、最後に適用した表示状態。</summary>
    public readonly struct RenderSettingsSnapshot
    {
        public ClientMenuSettings.DisplayMode ScreenMode { get; }
        public int Width { get; }
        public int Height { get; }
        public int QualityLevel { get; }

        public RenderSettingsSnapshot(ClientMenuSettings settings)
        {
            ScreenMode = settings.ScreenMode;
            Width = settings.ResolutionWidth;
            Height = settings.ResolutionHeight;
            QualityLevel = settings.QualityLevel;
        }
    }

    public readonly struct ResolutionOption : IEquatable<ResolutionOption>
    {
        public int Width { get; }
        public int Height { get; }

        public ResolutionOption(int width, int height)
        {
            Width = Mathf.Max(1, width);
            Height = Mathf.Max(1, height);
        }

        public bool Equals(ResolutionOption other) => Width == other.Width && Height == other.Height;
        public override bool Equals(object obj) => obj is ResolutionOption other && Equals(other);
        public override int GetHashCode() => (Width * 397) ^ Height;
        public override string ToString() => $"{Width} x {Height}";
    }

    private const string Prefix = "Client.Settings.";
    private const string LegacyMasterVolumePreference = "Menu.MasterVolume";
    private const string ScreenModePreference = Prefix + "ScreenMode";
    private const string ResolutionWidthPreference = Prefix + "ResolutionWidth";
    private const string ResolutionHeightPreference = Prefix + "ResolutionHeight";
    private const string QualityLevelPreference = Prefix + "QualityLevel";
    private const string VSyncPreference = Prefix + "VSync";
    private const string FrameRateLimitPreference = Prefix + "FrameRateLimit";
    private const string MasterVolumePreference = Prefix + "MasterVolume";
    private const string CameraSensitivityPreference = Prefix + "CameraSensitivity";
    private const string InvertCameraYPreference = Prefix + "InvertCameraY";
    private const string RotateModePreference = Prefix + "RotateMode";
    private const string FieldOfViewPreference = Prefix + "FieldOfView";
    private const string VisibilityDistancePreference = Prefix + "VisibilityDistance";
    private const string MaxOtherPlayersPreference = Prefix + "MaxOtherPlayers";

    private static readonly HashSet<ClientSettingId> LegacySettingIds = new()
    {
        ClientSettingId.ScreenMode, ClientSettingId.FrameRateLimit, ClientSettingId.QualityLevel, ClientSettingId.VSync,
        ClientSettingId.MasterVolume, ClientSettingId.CameraSensitivity, ClientSettingId.InvertCameraY,
        ClientSettingId.FieldOfView, ClientSettingId.VisibilityDistance, ClientSettingId.MaxOtherPlayers,
    };

    public static ClientSettingsService Instance { get; private set; }
    public ClientMenuSettings Settings { get; private set; }
    /// <summary>保存済み設定を退避し、設定画面が使う作業コピーへ切り替えているか。</summary>
    public bool IsEditing => _editSnapshot != null;
    public bool IsDirty => _editSnapshot != null && !Settings.ValueEquals(_editSnapshot);
    public event Action SettingsChanged;

    private Client _client;
    private ClientSettingsRuntimeApplicators _runtimeApplicators;
    private ThirdPersonCamera _lastAppliedCamera;
    private bool _hasAppliedDisplay;
    private RenderSettingsSnapshot _lastAppliedDisplay;
    private bool _hasAppliedQuality;
    private RenderSettingsSnapshot _lastAppliedQuality;
    private float _nextDynamicRefreshTime;
    private float _baseAudioListenerVolume;
    private bool _baseAudioListenerPause;
    private ClientMenuSettings _editSnapshot;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client != null && !client.TradeProofEnabled && client.GetComponent<ClientSettingsService>() == null)
            client.gameObject.AddComponent<ClientSettingsService>();
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }

        Instance = this;
        _baseAudioListenerVolume = AudioListener.volume;
        _baseAudioListenerPause = AudioListener.pause;
        EnsureLoaded();
    }

    /// <summary>
    /// EditMode テストや同一フレーム内の動的追加でも利用できるよう、設定値を必要時に同期初期化する。
    /// </summary>
    public void EnsureLoaded()
    {
        Settings ??= LoadSettings();
    }

    private void Start()
    {
        _client = GetComponent<Client>() ?? FindFirstObjectByType<Client>();
        ApplyAll(save: true, forceHeavyApply: true);
    }

    private void Update()
    {
        // ゾーン読み込み後にカメラが生成されるケースでも、保存済みのカメラ設定を適用する。
        ThirdPersonCamera camera = ThirdPersonCamera.Instance;
        if (camera != null && camera != _lastAppliedCamera)
        {
            ApplyCamera(camera);
            _lastAppliedCamera = camera;
        }

        if (Settings != null && Time.unscaledTime >= _nextDynamicRefreshTime)
        {
            _nextDynamicRefreshTime = Time.unscaledTime + 1f;
            RefreshDynamicTargetsNow();
        }
    }

    /// <summary>シーン遷移や動的生成直後にカメラ・Volume・UI・Audio へ現在の設定を即時反映する。</summary>
    public void RefreshDynamicTargetsNow()
    {
        if (Settings == null)
            return;

        EnsureApplicators();
        _runtimeApplicators.RefreshDynamicTargets(Settings);
        ApplyMovementSettings();
        ApplyControlSettings();
        ApplyInputBindings();
    }

    private void OnDestroy()
    {
        if (Instance == this)
        {
            Instance = null;
            AudioListener.volume = _baseAudioListenerVolume;
            AudioListener.pause = _baseAudioListenerPause;
        }
    }

    /// <summary>非アクティブ時ミュート設定を、フォーカスが変わった瞬間に反映する。</summary>
    private void OnApplicationFocus(bool hasFocus)
    {
        ApplyFocusMute(hasFocus);
    }

    /// <summary>設定変更後の反映・保存を一括で行う。</summary>
    public void ApplyAll(bool save = true, bool forceHeavyApply = false)
    {
        ApplyDisplay(forceHeavyApply);
        ApplyQuality(forceHeavyApply);
        AudioListener.volume = Settings.MasterVolume;
        ApplyFocusMute(Application.isFocused);
        EnsureApplicators();
        _runtimeApplicators.ApplyGraphics(Settings);
        _runtimeApplicators.ApplyAudio(Settings);
        _runtimeApplicators.ApplyUi(Settings);
        ApplyCamera(ThirdPersonCamera.Instance);
        ApplyInterest();
        ApplyMovementSettings();
        ApplyControlSettings();
        ApplyInputBindings();

        if (save)
            SaveSettings();

        SettingsChanged?.Invoke();
    }

    /// <summary>設定編集を開始する。以後の Preview は PlayerPrefs へ保存しない。</summary>
    public void BeginEdit()
    {
        EnsureLoaded();
        if (_editSnapshot != null)
            return;
        _editSnapshot = Settings.DeepCopy();
        Settings = Settings.DeepCopy();
    }

    /// <summary>作業コピーを実行中へ反映するが、PlayerPrefs は一切更新しない。</summary>
    public void Preview(bool forceHeavyApply = false) => ApplyAll(save: false, forceHeavyApply: forceHeavyApply);

    /// <summary>作業コピーを確定し、初めて PlayerPrefs へ保存する。</summary>
    public void Commit()
    {
        EnsureLoaded();
        _editSnapshot = null;
        ApplyAll(save: true, forceHeavyApply: true);
    }

    /// <summary>未保存の作業コピーを破棄し、保存済み設定へ実行時表示も含めて戻す。</summary>
    public void Rollback()
    {
        if (_editSnapshot == null)
            return;
        Settings = _editSnapshot;
        _editSnapshot = null;
        ApplyAll(save: false, forceHeavyApply: true);
    }

    public void Change(Action<ClientMenuSettings> change)
    {
        if (change == null)
            return;

        change(Settings);
        ApplyAll(save: !IsEditing);
    }

    /// <summary>カタログで指定した値を変更し、保存と安全なランタイム反映を行う。</summary>
    public void ChangeSetting(ClientSettingId id, int direction)
    {
        ClientSettingDefinition definition = ClientSettingsCatalog.Get(id);
        if (definition.Kind == ClientSettingKind.Resolution)
            CycleResolution(direction);
        else if (definition.Kind != ClientSettingKind.Action)
        {
            Settings.Adjust(id, direction);
            ApplyAll(save: !IsEditing, forceHeavyApply: id == ClientSettingId.QualityLevel);
        }
    }

    /// <summary>カタログで指定した値を直接設定し、対応するランタイム機能へ反映する。</summary>
    public void SetSettingValue(ClientSettingId id, float value)
    {
        if (ClientSettingsCatalog.Get(id).Kind == ClientSettingKind.Resolution)
            return;
        Settings.SetValue(id, value);
        ApplyAll(save: !IsEditing, forceHeavyApply: id == ClientSettingId.QualityLevel);
    }

    /// <summary>保存済みまたは現在値をカタログIDで取得する。</summary>
    public float GetSettingValue(ClientSettingId id) => Settings != null ? Settings.GetValue(id) : ClientSettingsCatalog.Get(id).DefaultValue;

    /// <summary>キー割当設定を Input System のキーへ解決する。カタログ候補外の値は既定値へ戻す。</summary>
    public Key GetBoundKey(ClientSettingId id)
    {
        ClientSettingDefinition definition = ClientSettingsCatalog.Get(id);
        if (definition.Kind != ClientSettingKind.KeyBinding || definition.Choices.Count == 0)
            return Key.None;
        int index = Mathf.Clamp(Mathf.RoundToInt(GetSettingValue(id)), 0, definition.Choices.Count - 1);
        return Enum.TryParse(definition.Choices[index], out Key key) ? key : Key.None;
    }

    public void ResetToDefaults()
    {
        ResolutionOption current = GetCurrentResolutionFallback();
        Settings = ClientMenuSettings.CreateDefaults(current.Width, current.Height, GetDefaultQualityLevel());
        ApplyAll(save: !IsEditing, forceHeavyApply: true);
    }

    public IReadOnlyList<ResolutionOption> GetAvailableResolutions()
    {
        return GetAvailableResolutions(Screen.resolutions, GetCurrentResolutionFallback());
    }

    public void CycleResolution(int delta)
    {
        IReadOnlyList<ResolutionOption> options = GetAvailableResolutions();
        if (options.Count == 0)
            return;

        int selected = FindNearestResolutionIndex(options, Settings.ResolutionWidth, Settings.ResolutionHeight);
        selected = CycleIndex(selected, options.Count, delta);
        ResolutionOption next = options[selected];
        Change(settings => settings.SetResolution(next.Width, next.Height));
    }

    /// <summary>表示可能な解像度から重複を除去して昇順に並べる。テスト可能な pure helper。</summary>
    public static IReadOnlyList<ResolutionOption> GetAvailableResolutions(Resolution[] resolutions, ResolutionOption fallback)
    {
        var options = new List<ResolutionOption>();
        if (resolutions != null)
        {
            for (int i = 0; i < resolutions.Length; i++)
            {
                var option = new ResolutionOption(resolutions[i].width, resolutions[i].height);
                if (!options.Contains(option))
                    options.Add(option);
            }
        }

        if (!options.Contains(fallback))
            options.Add(fallback);

        options.Sort((left, right) =>
        {
            int pixels = (left.Width * left.Height).CompareTo(right.Width * right.Height);
            return pixels != 0 ? pixels : left.Width.CompareTo(right.Width);
        });
        return options;
    }

    /// <summary>保存解像度に最も近い選択肢の添字を返す。候補外の古い保存値を安全に補正する。</summary>
    public static int FindNearestResolutionIndex(IReadOnlyList<ResolutionOption> options, int width, int height)
    {
        if (options == null || options.Count == 0)
            return 0;

        long desiredPixels = (long)Mathf.Max(1, width) * Mathf.Max(1, height);
        int bestIndex = 0;
        long bestDistance = long.MaxValue;
        for (int i = 0; i < options.Count; i++)
        {
            long distance = Math.Abs((long)options[i].Width * options[i].Height - desiredPixels);
            if (distance < bestDistance)
            {
                bestIndex = i;
                bestDistance = distance;
            }
        }

        return bestIndex;
    }

    /// <summary>画面モード・解像度が前回適用時から変化した場合だけ、再設定が必要になる。</summary>
    public static bool RequiresDisplayApply(bool hasApplied, RenderSettingsSnapshot previous, RenderSettingsSnapshot current, bool force)
    {
        return force || !hasApplied
            || previous.ScreenMode != current.ScreenMode
            || previous.Width != current.Width
            || previous.Height != current.Height;
    }

    /// <summary>品質 preset が前回適用時から変化した場合だけ、高コストな品質反映が必要になる。</summary>
    public static bool RequiresQualityApply(bool hasApplied, RenderSettingsSnapshot previous, RenderSettingsSnapshot current, bool force)
    {
        return force || !hasApplied || previous.QualityLevel != current.QualityLevel;
    }

    /// <summary>カメラ生成時にも呼べる、カメラ設定だけの反映口。</summary>
    public void ApplyCamera(ThirdPersonCamera camera)
    {
        if (camera == null || Settings == null)
            return;

        camera.ApplySettings(
            Settings.CameraSensitivity,
            Settings.InvertCameraY,
            Settings.RotateMode == ClientMenuSettings.CameraRotateMode.HoldRightMouse
                ? ThirdPersonCamera.RotateMode.HoldRightMouse
                : ThirdPersonCamera.RotateMode.AlwaysRotate,
            Settings.FieldOfView);
        camera.ApplyPresentationSettings(
            GetSettingValue(ClientSettingId.CameraDistance),
            GetSettingValue(ClientSettingId.CameraShoulderOffset),
            GetSettingValue(ClientSettingId.CameraFollowDamping),
            GetSettingValue(ClientSettingId.CameraCollision) > 0f,
            GetSettingValue(ClientSettingId.ReduceMotion) > 0f,
            GetSettingValue(ClientSettingId.ScreenShake) > 0f);
    }

    private ClientMenuSettings LoadSettings()
    {
        ResolutionOption fallback = GetCurrentResolutionFallback();
        int qualityCount = QualitySettings.names != null ? QualitySettings.names.Length : 0;
        int defaultQuality = GetDefaultQualityLevel();
        bool lite = MobileLiteSettings.ShouldApply(
            Application.isMobilePlatform, PlayerPrefs.GetInt(MobileLiteSettings.AppliedKey, 0));
        float masterVolume = PlayerPrefs.HasKey(MasterVolumePreference)
            ? PlayerPrefs.GetFloat(MasterVolumePreference)
            : PlayerPrefs.GetFloat(LegacyMasterVolumePreference, 1f);

        var settings = new ClientMenuSettings(
            (ClientMenuSettings.DisplayMode)PlayerPrefs.GetInt(ScreenModePreference, (int)ClientMenuSettings.DisplayMode.FullScreenWindow),
            PlayerPrefs.GetInt(ResolutionWidthPreference, fallback.Width),
            PlayerPrefs.GetInt(ResolutionHeightPreference, fallback.Height),
            lite ? defaultQuality : PlayerPrefs.GetInt(QualityLevelPreference, defaultQuality),
            PlayerPrefs.GetInt(VSyncPreference, 0) != 0,
            lite ? MobileLiteSettings.FrameRateLimit : PlayerPrefs.GetInt(FrameRateLimitPreference, 60),
            masterVolume,
            PlayerPrefs.GetFloat(CameraSensitivityPreference, 1f),
            PlayerPrefs.GetInt(InvertCameraYPreference, 0) != 0,
            (ClientMenuSettings.CameraRotateMode)PlayerPrefs.GetInt(RotateModePreference, (int)ClientMenuSettings.CameraRotateMode.AlwaysRotate),
            PlayerPrefs.GetFloat(FieldOfViewPreference, 70f),
            lite ? MobileLiteSettings.VisibilityDistance : PlayerPrefs.GetFloat(VisibilityDistancePreference, 100f),
            lite ? MobileLiteSettings.MaxOtherPlayers : PlayerPrefs.GetInt(MaxOtherPlayersPreference, 32));

        settings.SetQualityLevel(settings.QualityLevel, qualityCount);
        IReadOnlyList<ResolutionOption> options = GetAvailableResolutions(Screen.resolutions, fallback);
        ResolutionOption resolution = options[FindNearestResolutionIndex(options, settings.ResolutionWidth, settings.ResolutionHeight)];
        settings.SetResolution(resolution.Width, resolution.Height);
        LoadAdditionalCatalogValues(settings);
        if (lite)
        {
            // モバイル初回: PC 向けの既定値（または以前保存された PC 向け値）を軽量値へ置き換える。
            // 保存は Start の ApplyAll(save: true) で行われ、適用済みフラグも一緒に残る。
            foreach (ClientSettingDefinition definition in ClientSettingsCatalog.All)
            {
                if (MobileLiteSettings.TryGetCatalogValue(definition.Id, out float liteValue))
                    settings.SetValue(definition.Id, liteValue);
            }

            PlayerPrefs.SetInt(MobileLiteSettings.AppliedKey, 1);
        }

        return settings;
    }

    private static void LoadAdditionalCatalogValues(ClientMenuSettings settings)
    {
        foreach (ClientSettingDefinition definition in ClientSettingsCatalog.All)
        {
            if (!definition.HasValue || definition.Kind == ClientSettingKind.Resolution || LegacySettingIds.Contains(definition.Id))
                continue;
            if (!string.IsNullOrEmpty(definition.PreferenceKey) && PlayerPrefs.HasKey(definition.PreferenceKey))
            {
                float value = definition.IsIntegerPreference
                    ? PlayerPrefs.GetInt(definition.PreferenceKey)
                    : PlayerPrefs.GetFloat(definition.PreferenceKey);
                settings.SetValue(definition.Id, value);
            }
        }
    }

    private void ApplyDisplay(bool force)
    {
        var current = new RenderSettingsSnapshot(Settings);
        if (!RequiresDisplayApply(_hasAppliedDisplay, _lastAppliedDisplay, current, force))
            return;

        // 実機のモバイルでは解像度・ウィンドウ設定を OS に任せ、Screen.SetResolution を呼ばない。
        // 起動直後の Screen.currentResolution は縦持ち（例 1096x2560）を返すことがあり、
        // それを描画バッファへ設定すると横持ち画面へ引き伸ばされて UI が歪むため。
        // 解像度の調整は描画スケール（URP renderScale）設定で行う。
        if (Application.isMobilePlatform)
        {
            _lastAppliedDisplay = current;
            _hasAppliedDisplay = true;
            return;
        }

        FullScreenMode mode = Settings.ScreenMode switch
        {
            ClientMenuSettings.DisplayMode.Windowed => FullScreenMode.Windowed,
            ClientMenuSettings.DisplayMode.ExclusiveFullScreen => FullScreenMode.ExclusiveFullScreen,
            _ => FullScreenMode.FullScreenWindow,
        };
        Screen.SetResolution(Settings.ResolutionWidth, Settings.ResolutionHeight, mode);
        _lastAppliedDisplay = current;
        _hasAppliedDisplay = true;
    }

    private void ApplyQuality(bool force)
    {
        int qualityCount = QualitySettings.names != null ? QualitySettings.names.Length : 0;
        Settings.SetQualityLevel(Settings.QualityLevel, qualityCount);
        var current = new RenderSettingsSnapshot(Settings);
        if (qualityCount > 0 && RequiresQualityApply(_hasAppliedQuality, _lastAppliedQuality, current, force))
        {
            QualitySettings.SetQualityLevel(Settings.QualityLevel, applyExpensiveChanges: true);
            _lastAppliedQuality = current;
            _hasAppliedQuality = true;
        }

        QualitySettings.vSyncCount = Settings.VSyncEnabled ? 1 : 0;
        Application.targetFrameRate = Settings.FrameRateLimit;
    }

    private void ApplyInterest()
    {
        if (_client != null)
            _client.SetPlayerInterestSettings(Settings.VisibilityDistance, Settings.MaxOtherPlayers);
    }

    private void ApplyMovementSettings()
    {
        foreach (ClientMovementSystem movement in FindObjectsByType<ClientMovementSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            movement.SetInterpolationDelayMilliseconds(GetSettingValue(ClientSettingId.InterpolationDelay));
    }

    private void ApplyControlSettings()
    {
        bool toggleSprint = GetSettingValue(ClientSettingId.ToggleSprint) > 0f;
        bool autoRun = GetSettingValue(ClientSettingId.AutoRun) > 0f;
        PlayerController controller = null;
        if (_client != null && _client.HasLocalEntity)
            controller = NetworkEntityManager.GetEntity(_client.LocalEntityId)?.GetComponent<PlayerController>();
        controller?.ApplyControlSettings(toggleSprint, autoRun);
    }

    private void EnsureApplicators()
    {
        if (_runtimeApplicators == null)
            _runtimeApplicators = GetComponent<ClientSettingsRuntimeApplicators>() ?? gameObject.AddComponent<ClientSettingsRuntimeApplicators>();
    }

    /// <summary>
    /// ランタイム生成した AudioSource を、初回再生前から現在の音声設定へ接続する。
    /// AudioListener は master volume を保持するため、ここではカテゴリ音量のみを source へ反映する。
    /// </summary>
    public void RegisterDynamicAudioSource(AudioSource source, float baseVolume)
    {
        if (source == null)
            return;

        EnsureLoaded();
        EnsureApplicators();
        _runtimeApplicators.RegisterAudioSource(Settings, source, baseVolume);
    }

    /// <summary>現在と後から生成される PlayerInput のキーボードバインドへ設定値を上書きする。</summary>
    public void ApplyInputBindings()
    {
        foreach (PlayerInput playerInput in FindObjectsByType<PlayerInput>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (playerInput.actions == null) continue;
            ApplyActionKey(playerInput.actions, "Interact", null, ClientSettingId.InteractKey);
            ApplyActionKey(playerInput.actions, "Jump", null, ClientSettingId.JumpKey);
            ApplyActionKey(playerInput.actions, "Sprint", null, ClientSettingId.SprintKey);
            ApplyActionKey(playerInput.actions, "Move", "up", ClientSettingId.MoveForwardKey);
            ApplyActionKey(playerInput.actions, "Move", "down", ClientSettingId.MoveBackKey);
            ApplyActionKey(playerInput.actions, "Move", "left", ClientSettingId.MoveLeftKey);
            ApplyActionKey(playerInput.actions, "Move", "right", ClientSettingId.MoveRightKey);
        }
    }

    private void ApplyActionKey(InputActionAsset asset, string actionName, string partName, ClientSettingId keySetting)
    {
        InputAction action = asset.FindAction(actionName, throwIfNotFound: false);
        if (action == null) return;
        string path = KeyToControlPath(GetBoundKey(keySetting));
        if (string.IsNullOrEmpty(path))
            return;
        for (int i = 0; i < action.bindings.Count; i++)
        {
            InputBinding binding = action.bindings[i];
            if (!string.IsNullOrEmpty(partName) && binding.name != partName) continue;
            if (string.IsNullOrEmpty(partName) && binding.isPartOfComposite) continue;
            if (actionName == "Move" && !KeyboardMovementBindingPolicy.IsPrimaryBinding(partName, binding.path))
                continue;
            if (binding.path != null && binding.path.StartsWith("<Keyboard>/", StringComparison.OrdinalIgnoreCase) &&
                NeedsKeyboardBindingOverride(binding.path, binding.overridePath, path))
                action.ApplyBindingOverride(i, path);
        }
    }

    /// <summary>
    /// 実効パスがすでに目的のキーなら上書きを省く、EditModeでも検証可能な純粋処理。
    /// ApplyBindingOverride はマップ全体のバインドを完全再解決し、押下中のボタン状態（Sprint の IsPressed など）を
    /// 押したまま失わせる。本処理は毎秒呼ばれるため、変化がないときに再解決させてはならない。
    /// </summary>
    public static bool NeedsKeyboardBindingOverride(string bindingPath, string overridePath, string desiredPath)
    {
        string effectivePath = string.IsNullOrEmpty(overridePath) ? bindingPath : overridePath;
        return !string.Equals(effectivePath, desiredPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Input Systemが受理するKeyboard control pathへ変換する。</summary>
    public static string KeyToControlPath(Key key) => key == Key.None ? string.Empty : $"<Keyboard>/{key}";

    private void ApplyFocusMute(bool hasFocus)
    {
        AudioListener.pause = !hasFocus && GetSettingValue(ClientSettingId.MuteWhenUnfocused) > 0f;
    }

    private void SaveSettings()
    {
        PlayerPrefs.SetInt(ScreenModePreference, (int)Settings.ScreenMode);
        PlayerPrefs.SetInt(ResolutionWidthPreference, Settings.ResolutionWidth);
        PlayerPrefs.SetInt(ResolutionHeightPreference, Settings.ResolutionHeight);
        PlayerPrefs.SetInt(QualityLevelPreference, Settings.QualityLevel);
        PlayerPrefs.SetInt(VSyncPreference, Settings.VSyncEnabled ? 1 : 0);
        PlayerPrefs.SetInt(FrameRateLimitPreference, Settings.FrameRateLimit);
        PlayerPrefs.SetFloat(MasterVolumePreference, Settings.MasterVolume);
        PlayerPrefs.SetFloat(CameraSensitivityPreference, Settings.CameraSensitivity);
        PlayerPrefs.SetInt(InvertCameraYPreference, Settings.InvertCameraY ? 1 : 0);
        PlayerPrefs.SetInt(RotateModePreference, (int)Settings.RotateMode);
        PlayerPrefs.SetFloat(FieldOfViewPreference, Settings.FieldOfView);
        PlayerPrefs.SetFloat(VisibilityDistancePreference, Settings.VisibilityDistance);
        PlayerPrefs.SetInt(MaxOtherPlayersPreference, Settings.MaxOtherPlayers);
        foreach (ClientSettingDefinition definition in ClientSettingsCatalog.All)
        {
            if (!definition.HasValue || definition.Kind == ClientSettingKind.Resolution || LegacySettingIds.Contains(definition.Id) || string.IsNullOrEmpty(definition.PreferenceKey))
                continue;
            if (definition.IsIntegerPreference)
                PlayerPrefs.SetInt(definition.PreferenceKey, Mathf.RoundToInt(Settings.GetValue(definition.Id)));
            else
                PlayerPrefs.SetFloat(definition.PreferenceKey, Settings.GetValue(definition.Id));
        }
        PlayerPrefs.Save();
    }

    private static ResolutionOption GetCurrentResolutionFallback()
    {
        Resolution current = Screen.currentResolution;
        return new ResolutionOption(current.width > 0 ? current.width : 1920, current.height > 0 ? current.height : 1080);
    }

    private static int GetDefaultQualityLevel()
    {
        int count = QualitySettings.names != null ? QualitySettings.names.Length : 0;
        return count <= 0 ? 0 : Mathf.Clamp(QualitySettings.GetQualityLevel(), 0, count - 1);
    }

    private static int CycleIndex(int current, int count, int delta)
    {
        int result = (current + delta) % count;
        return result < 0 ? result + count : result;
    }
}
