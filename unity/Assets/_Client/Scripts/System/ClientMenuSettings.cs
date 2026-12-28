using System.Collections.Generic;
using UnityEngine;

/// <summary>ローカルで保持するクライアント設定の値・選択肢・クランプ規則。</summary>
/// <remarks>
/// Unity API や PlayerPrefs には依存しない。実際の反映と永続化は
/// <see cref="ClientSettingsService"/> が担当するため、この型は EditMode テストでも安全に扱える。
/// </remarks>
public sealed class ClientMenuSettings
{
    private readonly Dictionary<ClientSettingId, float> _catalogValues = new();
    public enum DisplayMode
    {
        Windowed,
        FullScreenWindow,
        ExclusiveFullScreen,
    }

    public enum CameraRotateMode
    {
        AlwaysRotate,
        HoldRightMouse,
    }

    public const float MinVisibilityDistance = 10f;
    public const float MaxVisibilityDistance = 300f;
    public const int MinMaxOtherPlayers = 0;
    public const int MaxMaxOtherPlayers = 128;
    public const float MinCameraSensitivity = 0.1f;
    public const float MaxCameraSensitivity = 3f;
    public const float MinFieldOfView = 50f;
    public const float MaxFieldOfView = 100f;

    public const float VolumeStep = 0.1f;
    public const float CameraSensitivityStep = 0.1f;
    public const float FieldOfViewStep = 5f;
    public const float VisibilityDistanceStep = 10f;
    public const int MaxOtherPlayersStep = 4;

    /// <summary>UI と設定ファイルで共通に使う FPS 上限の選択肢。-1 は無制限。</summary>
    public static readonly int[] FrameRateLimits = { 30, 60, 120, 144, 240, -1 };

    public DisplayMode ScreenMode { get; private set; }
    public int ResolutionWidth { get; private set; }
    public int ResolutionHeight { get; private set; }
    public int QualityLevel { get; private set; }
    public bool VSyncEnabled { get; private set; }
    public int FrameRateLimit { get; private set; }
    public float MasterVolume { get; private set; }
    public float CameraSensitivity { get; private set; }
    public bool InvertCameraY { get; private set; }
    public CameraRotateMode RotateMode { get; private set; }
    public float FieldOfView { get; private set; }
    public float VisibilityDistance { get; private set; }
    public int MaxOtherPlayers { get; private set; }

    /// <summary>旧設定画面とのソース互換用のコンストラクタ。</summary>
    public ClientMenuSettings(float masterVolume, float visibilityDistance, int maxOtherPlayers)
        : this(DisplayMode.FullScreenWindow, 1920, 1080, 0, false, 60, masterVolume,
            1f, false, CameraRotateMode.AlwaysRotate, 70f, visibilityDistance, maxOtherPlayers)
    {
    }

    public ClientMenuSettings(
        DisplayMode screenMode,
        int resolutionWidth,
        int resolutionHeight,
        int qualityLevel,
        bool vSyncEnabled,
        int frameRateLimit,
        float masterVolume,
        float cameraSensitivity,
        bool invertCameraY,
        CameraRotateMode rotateMode,
        float fieldOfView,
        float visibilityDistance,
        int maxOtherPlayers)
    {
        foreach (ClientSettingDefinition definition in ClientSettingsCatalog.All)
        {
            if (definition.HasValue)
                _catalogValues[definition.Id] = definition.DefaultValue;
        }

        ScreenMode = IsDefined(screenMode) ? screenMode : DisplayMode.FullScreenWindow;
        SetResolution(resolutionWidth, resolutionHeight);
        QualityLevel = Mathf.Max(0, qualityLevel);
        VSyncEnabled = vSyncEnabled;
        FrameRateLimit = NormalizeFrameRateLimit(frameRateLimit);
        MasterVolume = Mathf.Clamp01(masterVolume);
        CameraSensitivity = Mathf.Clamp(cameraSensitivity, MinCameraSensitivity, MaxCameraSensitivity);
        InvertCameraY = invertCameraY;
        RotateMode = IsDefined(rotateMode) ? rotateMode : CameraRotateMode.AlwaysRotate;
        FieldOfView = Mathf.Clamp(fieldOfView, MinFieldOfView, MaxFieldOfView);
        VisibilityDistance = Mathf.Clamp(visibilityDistance, MinVisibilityDistance, MaxVisibilityDistance);
        MaxOtherPlayers = Mathf.Clamp(maxOtherPlayers, MinMaxOtherPlayers, MaxMaxOtherPlayers);
    }

    /// <summary>カタログ項目の現在値を返す。既存プロパティと同じ項目は常に最新値を返す。</summary>
    public float GetValue(ClientSettingId id)
    {
        return id switch
        {
            ClientSettingId.ScreenMode => (int)ScreenMode,
            ClientSettingId.FrameRateLimit => FrameRateIndex(FrameRateLimit),
            ClientSettingId.QualityLevel => QualityLevel,
            ClientSettingId.VSync => VSyncEnabled ? 1f : 0f,
            ClientSettingId.MasterVolume => MasterVolume,
            ClientSettingId.CameraSensitivity => CameraSensitivity,
            ClientSettingId.InvertCameraY => InvertCameraY ? 1f : 0f,
            ClientSettingId.CameraRotateMode => (int)RotateMode,
            ClientSettingId.FieldOfView => FieldOfView,
            ClientSettingId.VisibilityDistance => VisibilityDistance,
            ClientSettingId.MaxOtherPlayers => MaxOtherPlayers,
            _ => _catalogValues.TryGetValue(id, out float value) ? value : 0f,
        };
    }

    /// <summary>定義の範囲へ正規化して設定する。Action と Resolution はサービス側で処理する。</summary>
    public void SetValue(ClientSettingId id, float value)
    {
        ClientSettingDefinition definition = ClientSettingsCatalog.Get(id);
        if (!definition.HasValue || definition.Kind == ClientSettingKind.Resolution)
            return;

        float normalized = definition.Kind == ClientSettingKind.Slider
            ? Mathf.Clamp(value, definition.Minimum, definition.Maximum)
            : Mathf.Clamp(Mathf.Round(value), definition.Minimum, definition.Maximum);

        switch (id)
        {
            case ClientSettingId.ScreenMode: SetScreenMode((DisplayMode)(int)normalized); break;
            case ClientSettingId.FrameRateLimit: FrameRateLimit = FrameRateLimits[(int)normalized]; break;
            case ClientSettingId.QualityLevel: QualityLevel = Mathf.Max(0, (int)normalized); break;
            case ClientSettingId.VSync: VSyncEnabled = normalized > 0f; break;
            case ClientSettingId.MasterVolume: MasterVolume = normalized; break;
            case ClientSettingId.CameraSensitivity: CameraSensitivity = normalized; break;
            case ClientSettingId.InvertCameraY: InvertCameraY = normalized > 0f; break;
            case ClientSettingId.CameraRotateMode: RotateMode = (CameraRotateMode)(int)normalized; break;
            case ClientSettingId.FieldOfView: FieldOfView = normalized; break;
            case ClientSettingId.VisibilityDistance: VisibilityDistance = normalized; break;
            case ClientSettingId.MaxOtherPlayers: MaxOtherPlayers = (int)normalized; break;
            default: _catalogValues[id] = normalized; break;
        }
    }

    /// <summary>スライダーを一段動かすか、選択肢を巡回する。</summary>
    public void Adjust(ClientSettingId id, int direction)
    {
        ClientSettingDefinition definition = ClientSettingsCatalog.Get(id);
        if (!definition.HasValue || definition.Kind == ClientSettingKind.Resolution || direction == 0)
            return;

        if (definition.Kind == ClientSettingKind.Slider)
            SetValue(id, GetValue(id) + direction * definition.Step);
        else
            SetValue(id, CycleIndex(Mathf.RoundToInt(GetValue(id)), Mathf.RoundToInt(definition.Maximum) + 1, direction));
    }

    /// <summary>全ての値をカタログ既定値へ戻す。解像度は実行環境依存のため維持する。</summary>
    public void ResetCatalogValues()
    {
        foreach (ClientSettingDefinition definition in ClientSettingsCatalog.All)
        {
            if (definition.HasValue && definition.Kind != ClientSettingKind.Resolution)
                SetValue(definition.Id, definition.DefaultValue);
        }
    }

    /// <summary>編集中の設定を安全に別インスタンスへ退避するための完全コピー。</summary>
    public ClientMenuSettings DeepCopy()
    {
        var copy = new ClientMenuSettings(ScreenMode, ResolutionWidth, ResolutionHeight, QualityLevel,
            VSyncEnabled, FrameRateLimit, MasterVolume, CameraSensitivity, InvertCameraY,
            RotateMode, FieldOfView, VisibilityDistance, MaxOtherPlayers);
        copy._catalogValues.Clear();
        foreach (KeyValuePair<ClientSettingId, float> pair in _catalogValues)
            copy._catalogValues[pair.Key] = pair.Value;
        return copy;
    }

    /// <summary>保存前後の差分判定に使う値比較。参照ではなく全設定値を比較する。</summary>
    public bool ValueEquals(ClientMenuSettings other)
    {
        if (other == null || ScreenMode != other.ScreenMode || ResolutionWidth != other.ResolutionWidth ||
            ResolutionHeight != other.ResolutionHeight || QualityLevel != other.QualityLevel ||
            VSyncEnabled != other.VSyncEnabled || FrameRateLimit != other.FrameRateLimit ||
            !Mathf.Approximately(MasterVolume, other.MasterVolume) ||
            !Mathf.Approximately(CameraSensitivity, other.CameraSensitivity) || InvertCameraY != other.InvertCameraY ||
            RotateMode != other.RotateMode || !Mathf.Approximately(FieldOfView, other.FieldOfView) ||
            !Mathf.Approximately(VisibilityDistance, other.VisibilityDistance) || MaxOtherPlayers != other.MaxOtherPlayers)
            return false;

        foreach (ClientSettingDefinition definition in ClientSettingsCatalog.All)
        {
            if (definition.HasValue && !Mathf.Approximately(GetValue(definition.Id), other.GetValue(definition.Id)))
                return false;
        }
        return true;
    }

    public static ClientMenuSettings CreateDefaults(int resolutionWidth, int resolutionHeight, int qualityLevel)
    {
        return new ClientMenuSettings(
            DisplayMode.FullScreenWindow, resolutionWidth, resolutionHeight, qualityLevel,
            false, 60, 1f, 1f, false, CameraRotateMode.AlwaysRotate, 70f, 100f, 32);
    }

    public void SetScreenMode(DisplayMode value) => ScreenMode = IsDefined(value) ? value : DisplayMode.FullScreenWindow;

    public void CycleScreenMode(int delta) => ScreenMode = (DisplayMode)CycleIndex((int)ScreenMode, 3, delta);

    public void SetResolution(int width, int height)
    {
        ResolutionWidth = Mathf.Max(1, width);
        ResolutionHeight = Mathf.Max(1, height);
    }

    public void SetQualityLevel(int value, int qualityLevelCount) => QualityLevel = qualityLevelCount <= 0 ? 0 : Mathf.Clamp(value, 0, qualityLevelCount - 1);

    public void CycleQualityLevel(int delta, int qualityLevelCount)
    {
        if (qualityLevelCount <= 0)
        {
            QualityLevel = 0;
            return;
        }

        QualityLevel = CycleIndex(QualityLevel, qualityLevelCount, delta);
    }

    public void ToggleVSync() => VSyncEnabled = !VSyncEnabled;

    public void CycleFrameRateLimit(int delta)
    {
        int index = 0;
        for (int i = 0; i < FrameRateLimits.Length; i++)
        {
            if (FrameRateLimits[i] == FrameRateLimit)
            {
                index = i;
                break;
            }
        }

        FrameRateLimit = FrameRateLimits[CycleIndex(index, FrameRateLimits.Length, delta)];
    }

    public float AdjustVolume(float delta)
    {
        MasterVolume = Mathf.Clamp01(MasterVolume + delta);
        return MasterVolume;
    }

    public float AdjustCameraSensitivity(float delta)
    {
        CameraSensitivity = Mathf.Clamp(CameraSensitivity + delta, MinCameraSensitivity, MaxCameraSensitivity);
        return CameraSensitivity;
    }

    public void ToggleInvertCameraY() => InvertCameraY = !InvertCameraY;

    public void CycleRotateMode(int delta) => RotateMode = (CameraRotateMode)CycleIndex((int)RotateMode, 2, delta);

    public float AdjustFieldOfView(float delta)
    {
        FieldOfView = Mathf.Clamp(FieldOfView + delta, MinFieldOfView, MaxFieldOfView);
        return FieldOfView;
    }

    public float AdjustVisibilityDistance(float delta)
    {
        VisibilityDistance = Mathf.Clamp(VisibilityDistance + delta, MinVisibilityDistance, MaxVisibilityDistance);
        return VisibilityDistance;
    }

    public int AdjustMaxOtherPlayers(int delta)
    {
        MaxOtherPlayers = Mathf.Clamp(MaxOtherPlayers + delta, MinMaxOtherPlayers, MaxMaxOtherPlayers);
        return MaxOtherPlayers;
    }

    private static int NormalizeFrameRateLimit(int value)
    {
        for (int i = 0; i < FrameRateLimits.Length; i++)
        {
            if (FrameRateLimits[i] == value)
                return value;
        }

        return 60;
    }

    private static int FrameRateIndex(int value)
    {
        for (int i = 0; i < FrameRateLimits.Length; i++)
        {
            if (FrameRateLimits[i] == value)
                return i;
        }
        return 1;
    }

    private static int CycleIndex(int current, int count, int delta)
    {
        if (count <= 0)
            return 0;

        int result = (current + delta) % count;
        return result < 0 ? result + count : result;
    }

    private static bool IsDefined(DisplayMode value) => value >= DisplayMode.Windowed && value <= DisplayMode.ExclusiveFullScreen;
    private static bool IsDefined(CameraRotateMode value) => value >= CameraRotateMode.AlwaysRotate && value <= CameraRotateMode.HoldRightMouse;
}
