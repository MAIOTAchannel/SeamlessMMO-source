using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>時間帯ごとのワールドポストプロセス Volume 重みを保持する不変値。</summary>
public readonly struct WorldPostProcessWeights
{
    public WorldPostProcessWeights(float daylight, float goldenHour, float twilight, float night)
    {
        Daylight = Mathf.Clamp01(daylight);
        GoldenHour = Mathf.Clamp01(goldenHour);
        Twilight = Mathf.Clamp01(twilight);
        Night = Mathf.Clamp01(night);
    }

    public float Daylight { get; }
    public float GoldenHour { get; }
    public float Twilight { get; }
    public float Night { get; }

    public static WorldPostProcessWeights StaticDaylight => new WorldPostProcessWeights(1f, 0f, 0f, 0f);
}

/// <summary>
/// ワールド全体のポストプロセス（昼・ゴールデンアワー・トワイライト・夜）を
/// URP の複数 Global Volume の weight 補間で滑らかに制御するコントローラー。
/// VolumeProfile 自体は書き換えないため、ClientSettingsRuntimeApplicators のランタイム複製・明るさ補正・
/// 各トグル設定（Bloom / Vignette / DoF / ChromaticAberration / FilmGrain / MotionBlur）と競合しない。
/// </summary>
[ExecuteAlways]
[DisallowMultipleComponent]
public sealed class WorldPostProcessController : MonoBehaviour
{
    public const string DaylightResourcePath = "PostProcess/WorldPostProcess_Daylight";
    public const string GoldenHourResourcePath = "PostProcess/WorldPostProcess_GoldenHour";
    public const string TwilightResourcePath = "PostProcess/WorldPostProcess_Twilight";
    public const string NightResourcePath = "PostProcess/WorldPostProcess_Night";

    public const float DaylightPriority = 40f;
    public const float GoldenHourPriority = 42f;
    public const float TwilightPriority = 44f;
    public const float NightPriority = 46f;

    [Header("Profiles")]
    [SerializeField] private VolumeProfile _daylightProfile;
    [SerializeField] private VolumeProfile _goldenHourProfile;
    [SerializeField] private VolumeProfile _twilightProfile;
    [SerializeField] private VolumeProfile _nightProfile;

    [Header("Child Volumes")]
    [SerializeField] private Volume _daylightVolume;
    [SerializeField] private Volume _goldenHourVolume;
    [SerializeField] private Volume _twilightVolume;
    [SerializeField] private Volume _nightVolume;

    private DayNightController _cachedClock;
    private float _lastAppliedHour = float.NaN;

    public Volume DaylightVolume => _daylightVolume;
    public Volume GoldenHourVolume => _goldenHourVolume;
    public Volume TwilightVolume => _twilightVolume;
    public Volume NightVolume => _nightVolume;

    /// <summary>
    /// 24 時間サイクルの時刻から各時間帯ポストプロセス Volume の重みを決定的に算出する。
    /// </summary>
    public static WorldPostProcessWeights EvaluateWeights(float hour)
    {
        DayNightCycle.Sample sample = DayNightCycle.SampleHour(hour);
        float elevation = sample.SunElevation;

        // 朝焼け・夕焼け（太陽高度 -0.04〜+0.42、ピーク +0.12〜+0.18）
        float goldenRise = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.04f, 0.12f, elevation));
        float goldenFall = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.18f, 0.42f, elevation));
        float goldenHour = goldenRise * goldenFall;

        // ブルーアワー / トワイライト（地平線付近 -0.22〜+0.18、ピーク -0.04〜+0.02）
        float twilightRise = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.22f, -0.04f, elevation));
        float twilightFall = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.02f, 0.18f, elevation));
        float twilight = twilightRise * twilightFall;

        float night = Mathf.Clamp01(sample.Moonlight);
        return new WorldPostProcessWeights(1f, goldenHour, twilight, night);
    }

    /// <summary>自動導入対象のワールドシーンかどうかを判定する。</summary>
    public static bool IsAutoInstallScene(string sceneName)
    {
        if (string.IsNullOrEmpty(sceneName))
            return false;

        return string.Equals(sceneName, "StarterTown", StringComparison.Ordinal)
            || string.Equals(sceneName, "Grassland", StringComparison.Ordinal)
            || string.Equals(sceneName, "AdventureTrailWorld", StringComparison.Ordinal)
            || string.Equals(sceneName, "HauntedVillage", StringComparison.Ordinal)
            || string.Equals(sceneName, "DebugScene", StringComparison.Ordinal);
    }

    public void ConfigureProfiles(
        VolumeProfile daylight,
        VolumeProfile goldenHour,
        VolumeProfile twilight,
        VolumeProfile night)
    {
        _daylightProfile = daylight;
        _goldenHourProfile = goldenHour;
        _twilightProfile = twilight;
        _nightProfile = night;
        EnsureVolumes();
    }

    public void EnsureVolumes()
    {
        LoadDefaultProfilesIfMissing();
        _daylightVolume = EnsureChildVolume(_daylightVolume, "Volume_Daylight", DaylightPriority, _daylightProfile, 1f);
        _goldenHourVolume = EnsureChildVolume(_goldenHourVolume, "Volume_GoldenHour", GoldenHourPriority, _goldenHourProfile, 0f);
        _twilightVolume = EnsureChildVolume(_twilightVolume, "Volume_Twilight", TwilightPriority, _twilightProfile, 0f);
        _nightVolume = EnsureChildVolume(_nightVolume, "Volume_Night", NightPriority, _nightProfile, 0f);
    }

    /// <summary>指定時刻に応じた Volume 重みを即時適用する。</summary>
    public void ApplyHour(float hour)
    {
        EnsureVolumes();
        float normalized = DayNightCycle.NormalizeHour(hour);
        if (Mathf.Approximately(_lastAppliedHour, normalized))
            return;

        _lastAppliedHour = normalized;
        ApplyWeights(EvaluateWeights(normalized));
    }

    /// <summary>編集プレビュー終了・シーン保存前に既定の昼ウェイトへ戻す。</summary>
    public void ResetEditorWeights()
    {
        if (Application.isPlaying)
            return;

        _lastAppliedHour = float.NaN;
        ApplyWeights(WorldPostProcessWeights.StaticDaylight);
    }

    private void OnEnable()
    {
#if !UNITY_SERVER
        if (Application.isMobilePlatform)
        {
            SetVolumesEnabled(false);
            return;
        }

        EnsureVolumes();
        _lastAppliedHour = float.NaN;
        SyncWithClock();
#endif
    }

    private void LateUpdate()
    {
#if !UNITY_SERVER
        if (Application.isMobilePlatform)
            return;

        SyncWithClock();
#endif
    }

    private void OnDisable()
    {
        if (!Application.isPlaying)
            ResetEditorWeights();
    }

    private void SyncWithClock()
    {
        DayNightController clock = ResolveClock();
        if (Application.isPlaying)
        {
            if (clock != null && clock.isActiveAndEnabled)
            {
                ApplyHour(clock.CurrentUtcHour);
            }
            else if (!float.IsNaN(_lastAppliedHour) || HasNonDaylightWeight())
            {
                _lastAppliedHour = float.NaN;
                ApplyWeights(WorldPostProcessWeights.StaticDaylight);
            }
            return;
        }

        if (clock != null && clock.IsPreviewEnabled)
        {
            ApplyHour(clock.PreviewHour);
        }
        else if (!float.IsNaN(_lastAppliedHour) || HasNonDaylightWeight())
        {
            ResetEditorWeights();
        }
    }

    private DayNightController ResolveClock()
    {
        if (_cachedClock != null && _cachedClock.gameObject.scene == gameObject.scene)
            return _cachedClock;

        _cachedClock = null;
        foreach (DayNightController candidate in FindObjectsByType<DayNightController>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (candidate.gameObject.scene == gameObject.scene)
            {
                _cachedClock = candidate;
                break;
            }
        }
        return _cachedClock;
    }

    private bool HasNonDaylightWeight()
    {
        return (_goldenHourVolume != null && _goldenHourVolume.weight > 0.0001f)
            || (_twilightVolume != null && _twilightVolume.weight > 0.0001f)
            || (_nightVolume != null && _nightVolume.weight > 0.0001f);
    }

    private void ApplyWeights(WorldPostProcessWeights weights)
    {
        if (_daylightVolume != null)
            _daylightVolume.weight = weights.Daylight;
        if (_goldenHourVolume != null)
            _goldenHourVolume.weight = weights.GoldenHour;
        if (_twilightVolume != null)
            _twilightVolume.weight = weights.Twilight;
        if (_nightVolume != null)
            _nightVolume.weight = weights.Night;
    }

    private void SetVolumesEnabled(bool enabled)
    {
        if (_daylightVolume != null) _daylightVolume.enabled = enabled;
        if (_goldenHourVolume != null) _goldenHourVolume.enabled = enabled;
        if (_twilightVolume != null) _twilightVolume.enabled = enabled;
        if (_nightVolume != null) _nightVolume.enabled = enabled;
    }

    private void LoadDefaultProfilesIfMissing()
    {
        if (_daylightProfile == null)
            _daylightProfile = Resources.Load<VolumeProfile>(DaylightResourcePath);
        if (_goldenHourProfile == null)
            _goldenHourProfile = Resources.Load<VolumeProfile>(GoldenHourResourcePath);
        if (_twilightProfile == null)
            _twilightProfile = Resources.Load<VolumeProfile>(TwilightResourcePath);
        if (_nightProfile == null)
            _nightProfile = Resources.Load<VolumeProfile>(NightResourcePath);
    }

    private Volume EnsureChildVolume(Volume current, string childName, float priority, VolumeProfile profile, float defaultWeight)
    {
        Volume volume = current;
        if (volume == null)
        {
            Transform existing = transform.Find(childName);
            GameObject child = existing != null ? existing.gameObject : new GameObject(childName);
            if (existing == null)
                child.transform.SetParent(transform, false);
            volume = child.GetComponent<Volume>() ?? child.AddComponent<Volume>();
        }

        volume.isGlobal = true;
        volume.priority = priority;
        if (profile != null && volume.sharedProfile == null)
            volume.sharedProfile = profile;
        if (volume.GetComponent<ToonMobileVolumeGuard>() == null)
            volume.gameObject.AddComponent<ToonMobileVolumeGuard>();
        if (float.IsNaN(_lastAppliedHour))
            volume.weight = defaultWeight;
        return volume;
    }

#if !UNITY_SERVER
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (Application.isMobilePlatform)
            return;

        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneLoaded += OnSceneLoaded;
        OnSceneLoaded(SceneManager.GetActiveScene(), LoadSceneMode.Single);
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (!scene.IsValid() || !scene.isLoaded)
            return;

        bool hasClock = false;
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            if (root.GetComponentInChildren<WorldPostProcessController>(true) != null)
                return;
            if (!hasClock && root.GetComponentInChildren<DayNightController>(true) != null)
                hasClock = true;
        }

        if (!IsAutoInstallScene(scene.name) && !hasClock)
            return;

        var rig = new GameObject("World Post Process");
        SceneManager.MoveGameObjectToScene(rig, scene);
        WorldPostProcessController controller = rig.AddComponent<WorldPostProcessController>();
        controller.EnsureVolumes();
        controller.SyncWithClock();

        ClientSettingsService settingsService = ClientSettingsService.Instance;
        if (settingsService != null)
            settingsService.RefreshDynamicTargetsNow();
    }
#endif
}
