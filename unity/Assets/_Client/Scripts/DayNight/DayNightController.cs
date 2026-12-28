using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

/// <summary>StarterTown に明示配置する、ローカル専用の日夜視覚コントローラー。</summary>
[ExecuteAlways]
[DisallowMultipleComponent]
public sealed class DayNightController : MonoBehaviour
{
    private const float DefaultRealMinutesPerGameDay = 60f;
    private const float PreviewDefaultHour = 10f;
    // 反射キューブマップは昼の空を写した固定画像なので、夜は強度だけで暗くする（Linear空間で0.05が知覚上約25%）。
    private const float NightReflectionScale = 0.05f;
    // Probe の強度変更は URP の Reflection Probe Atlas へ Cubemap 全体を再転送させるため、段階的にだけ変える。
    private const float ReflectionScaleStep = 0.05f;
    private static readonly int NightFactorShaderId = Shader.PropertyToID("_DayNightNightFactor");

    [Header("Scene References")]
    [SerializeField] private Light _sun;
    [SerializeField] private Light _moon;
    [SerializeField] private Light _bounceLight;
    [SerializeField] private Material _skyMaterial;

    [Header("Cycle")]
    [Min(1f)] [SerializeField] private float _realMinutesPerGameDay = DefaultRealMinutesPerGameDay;

    [Header("Sun Orbit")]
    [Tooltip("Maximum solar elevation at noon in degrees.")]
    [Range(1f, 89f)] [SerializeField] private float _noonSunElevation = 70f;
    [Tooltip("Noon sun azimuth in degrees clockwise from world +Z (180 is south).")]
    [Range(0f, 360f)] [SerializeField] private float _noonSunAzimuth = 180f;

    [Header("Editor Preview")]
    [HideInInspector] [SerializeField] private bool _previewEnabled;
    [Range(0f, 24f)] [SerializeField] private float _previewHour = PreviewDefaultHour;

    private Material _runtimeSkyMaterial;
    private RenderSettingsSnapshot _renderSettingsSnapshot;
    private LightSnapshot _sunSnapshot;
    private LightSnapshot _moonSnapshot;
    private LightSnapshot _bounceSnapshot;
    private readonly List<ReflectionProbeSnapshot> _reflectionProbeSnapshots = new();
    private float _appliedReflectionScale = float.NaN;
    private bool _hasSnapshot;
    private int _snapshotSceneHandle;

    public float RealMinutesPerGameDay => _realMinutesPerGameDay;
    public float PreviewHour => _previewHour;
    public bool IsPreviewEnabled => _previewEnabled;
    public float CurrentUtcHour => DayNightCycle.GetUtcHour(_realMinutesPerGameDay);

    private void OnEnable()
    {
        if (Application.isPlaying)
            ApplyHour(CurrentUtcHour);
    }

    private void OnDisable() => Restore();

    private void OnDestroy() => Restore();

    private void Update()
    {
        if (Application.isPlaying)
        {
            ApplyHour(CurrentUtcHour);
            return;
        }

        if (_previewEnabled)
        {
            ApplyHour(_previewHour);
        }
        else if (_hasSnapshot)
        {
            Restore();
        }
    }

    private void OnValidate()
    {
        _realMinutesPerGameDay = Mathf.Max(1f, _realMinutesPerGameDay);
        _noonSunElevation = Mathf.Clamp(_noonSunElevation, 1f, 89f);
        _noonSunAzimuth = Mathf.Repeat(_noonSunAzimuth, 360f);
        _previewHour = DayNightCycle.NormalizeHour(_previewHour);
    }

    /// <summary>プレビュー用の時刻を設定する。編集時は ApplyPreview まで環境を変更しない。</summary>
    public void SetPreviewHour(float hour)
    {
        _previewHour = DayNightCycle.NormalizeHour(hour);
    }

    /// <summary>編集時のプレビューを有効化して現在の Preview Hour を適用する。</summary>
    public void ApplyPreview()
    {
        if (Application.isPlaying)
            return;

        _previewEnabled = true;
        ApplyHour(_previewHour);
    }

    /// <summary>編集プレビューを停止して、開始前の RenderSettings と Light 状態へ戻す。</summary>
    public void StopPreview()
    {
        if (Application.isPlaying)
            return;

        _previewEnabled = false;
        Restore();
    }

    /// <summary>指定時刻を即時適用する。実行中はローカルの視覚確認にだけ利用する。</summary>
    public void ApplyHour(float hour)
    {
        if (!HasReferences() || !IsOwnerActiveScene())
            return;

        CaptureSnapshot();
        EnsureRuntimeSkyMaterial();

        DayNightCycle.Sample sample = DayNightCycle.SampleHour(hour);
        Vector3 sunDirection = GetCelestialDirection(sample.Hour);
        Vector3 moonDirection = -sunDirection;
        ApplyLights(sample, sunDirection, moonDirection);
        ApplyEnvironment(sample, sunDirection, moonDirection);
    }

    /// <summary>インストーラーだけがシーンの参照を接続する。</summary>
    public void SetInstallerReferences(Light sun, Light moon, Light bounceLight, Material skyMaterial)
    {
        _sun = sun;
        _moon = moon;
        _bounceLight = bounceLight;
        _skyMaterial = skyMaterial;
    }

    private bool HasReferences()
    {
        return _sun != null && _moon != null && _bounceLight != null && _skyMaterial != null;
    }

    private void CaptureSnapshot()
    {
        if (_hasSnapshot)
            return;

        _renderSettingsSnapshot = RenderSettingsSnapshot.Capture();
        _sunSnapshot = LightSnapshot.Capture(_sun);
        _moonSnapshot = LightSnapshot.Capture(_moon);
        _bounceSnapshot = LightSnapshot.Capture(_bounceLight);
        _snapshotSceneHandle = gameObject.scene.handle;
        _reflectionProbeSnapshots.Clear();
        foreach (ReflectionProbe probe in FindObjectsByType<ReflectionProbe>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (probe.gameObject.scene.handle == _snapshotSceneHandle)
                _reflectionProbeSnapshots.Add(new ReflectionProbeSnapshot(probe, probe.intensity));
        }
        _hasSnapshot = true;
    }

    private void EnsureRuntimeSkyMaterial()
    {
        if (_runtimeSkyMaterial != null)
            return;

        _runtimeSkyMaterial = new Material(_skyMaterial)
        {
            name = _skyMaterial.name + " (Runtime)",
            hideFlags = HideFlags.DontSave,
        };
    }

    private void ApplyLights(DayNightCycle.Sample sample, Vector3 sunDirection, Vector3 moonDirection)
    {
        float twilight = GetTwilight(sample.SunElevation);
        float directSun = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, 0.18f, sample.SunElevation));
        float directMoon = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, 0.18f, -sample.SunElevation));
        _sun.transform.rotation = GetLightRotation(sunDirection);
        _moon.transform.rotation = GetLightRotation(moonDirection);

        _sun.enabled = _sunSnapshot.Enabled && directSun > 0.002f;
        _sun.intensity = _sunSnapshot.Intensity * directSun;
        _sun.color = Color.Lerp(_sunSnapshot.Color, new Color(1f, 0.42f, 0.20f), twilight * 0.72f);

        _moon.enabled = directMoon > 0.002f;
        _moon.intensity = 0.28f * directMoon;
        _moon.color = new Color(0.58f, 0.70f, 1f);
        _moon.bounceIntensity = Mathf.Lerp(0.05f, 0.18f, sample.Moonlight);

        _bounceLight.enabled = _bounceSnapshot.Enabled;
        _bounceLight.intensity = _bounceSnapshot.Intensity * Mathf.Lerp(0.24f, 1f, sample.Daylight);
        _bounceLight.color = Color.Lerp(new Color(0.30f, 0.40f, 0.68f), _bounceSnapshot.Color, sample.Daylight);
    }

    private void ApplyEnvironment(DayNightCycle.Sample sample, Vector3 sunDirection, Vector3 moonDirection)
    {
        float twilight = GetTwilight(sample.SunElevation);
        Color twilightFog = new(0.76f, 0.30f, 0.22f);
        Color twilightSky = new(0.72f, 0.30f, 0.24f);
        RenderSettings.skybox = _runtimeSkyMaterial;
        RenderSettings.sun = sample.IsDay ? _sun : _moon;
        RenderSettings.ambientMode = AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = Color.Lerp(new Color(0.035f, 0.055f, 0.13f), Color.Lerp(_renderSettingsSnapshot.AmbientSkyColor, twilightSky, twilight * 0.35f), sample.Daylight);
        RenderSettings.ambientEquatorColor = Color.Lerp(new Color(0.055f, 0.07f, 0.14f), Color.Lerp(_renderSettingsSnapshot.AmbientEquatorColor, twilightSky, twilight * 0.24f), sample.Daylight);
        RenderSettings.ambientGroundColor = Color.Lerp(new Color(0.025f, 0.03f, 0.06f), _renderSettingsSnapshot.AmbientGroundColor, sample.Daylight);
        RenderSettings.ambientIntensity = Mathf.Lerp(_renderSettingsSnapshot.AmbientIntensity * 0.38f, _renderSettingsSnapshot.AmbientIntensity, sample.Daylight);
        RenderSettings.fog = _renderSettingsSnapshot.Fog;
        RenderSettings.fogColor = Color.Lerp(new Color(0.035f, 0.055f, 0.12f), Color.Lerp(_renderSettingsSnapshot.FogColor, twilightFog, twilight * 0.56f), sample.Daylight);
        RenderSettings.fogDensity = _renderSettingsSnapshot.FogDensity * Mathf.Lerp(0.72f, 1f, sample.Daylight);
        ApplyReflectionScale(Mathf.Lerp(NightReflectionScale, 1f, sample.Daylight));
        Shader.SetGlobalFloat(NightFactorShaderId, 1f - sample.Daylight);

        _runtimeSkyMaterial.SetColor("_ZenithNight", new Color(0.005f, 0.012f, 0.045f));
        _runtimeSkyMaterial.SetColor("_HorizonNight", new Color(0.045f, 0.065f, 0.16f));
        _runtimeSkyMaterial.SetColor("_ZenithDay", new Color(0.12f, 0.39f, 0.78f));
        _runtimeSkyMaterial.SetColor("_HorizonDay", new Color(0.55f, 0.78f, 0.98f));
        _runtimeSkyMaterial.SetColor("_DawnColor", new Color(1f, 0.27f, 0.11f));
        _runtimeSkyMaterial.SetVector("_SunDirection", sunDirection);
        _runtimeSkyMaterial.SetVector("_MoonDirection", moonDirection);
        _runtimeSkyMaterial.SetFloat("_Daylight", sample.Daylight);
        _runtimeSkyMaterial.SetFloat("_Moonlight", sample.Moonlight);
        _runtimeSkyMaterial.SetFloat("_SunElevation", sample.SunElevation);
    }

    private void ApplyReflectionScale(float scale)
    {
        float quantized = Mathf.Round(scale / ReflectionScaleStep) * ReflectionScaleStep;
        if (quantized == _appliedReflectionScale)
            return;

        _appliedReflectionScale = quantized;
        RenderSettings.reflectionIntensity = _renderSettingsSnapshot.ReflectionIntensity * quantized;
        foreach (ReflectionProbeSnapshot snapshot in _reflectionProbeSnapshots)
        {
            if (snapshot.Probe != null)
                snapshot.Probe.intensity = snapshot.Intensity * quantized;
        }
    }

    private void Restore()
    {
        if (!_hasSnapshot)
            return;

        RestoreOwnerRenderSettings();
        RestoreLightIfInSnapshotScene(_sunSnapshot, _sun);
        RestoreLightIfInSnapshotScene(_moonSnapshot, _moon);
        RestoreLightIfInSnapshotScene(_bounceSnapshot, _bounceLight);
        foreach (ReflectionProbeSnapshot snapshot in _reflectionProbeSnapshots)
        {
            if (snapshot.Probe != null)
                snapshot.Probe.intensity = snapshot.Intensity;
        }
        _reflectionProbeSnapshots.Clear();
        _appliedReflectionScale = float.NaN;
        Shader.SetGlobalFloat(NightFactorShaderId, 0f);
        if (_runtimeSkyMaterial != null)
        {
            if (Application.isPlaying)
                Destroy(_runtimeSkyMaterial);
            else
                DestroyImmediate(_runtimeSkyMaterial);
        }

        _runtimeSkyMaterial = null;
        _hasSnapshot = false;
        _snapshotSceneHandle = 0;
    }

    private Vector3 GetCelestialDirection(float hour)
    {
        float orbit = (hour - 6f) / 24f * Mathf.PI * 2f;
        float elevation = _noonSunElevation * Mathf.Deg2Rad;
        float azimuth = _noonSunAzimuth * Mathf.Deg2Rad;
        Vector3 noonHorizontal = new(Mathf.Sin(azimuth), 0f, Mathf.Cos(azimuth));
        Vector3 sunrise = new(-Mathf.Cos(azimuth), 0f, Mathf.Sin(azimuth));
        Vector3 noon = noonHorizontal * Mathf.Cos(elevation) + Vector3.up * Mathf.Sin(elevation);
        return sunrise * Mathf.Cos(orbit) + noon * Mathf.Sin(orbit);
    }

    private static Quaternion GetLightRotation(Vector3 celestialDirection)
    {
        Vector3 up = Mathf.Abs(celestialDirection.y) > 0.98f ? Vector3.forward : Vector3.up;
        return Quaternion.LookRotation(-celestialDirection, up);
    }

    private static float GetTwilight(float sunElevation)
    {
        return 1f - Mathf.Clamp01(Mathf.Abs(sunElevation) / 0.38f);
    }

    private bool IsOwnerActiveScene()
    {
        return gameObject.scene.IsValid() && SceneManager.GetActiveScene().handle == gameObject.scene.handle;
    }

    private void RestoreLightIfInSnapshotScene(LightSnapshot snapshot, Light light)
    {
        if (light != null && light.gameObject.scene.handle == _snapshotSceneHandle)
            snapshot.Restore(light);
    }

    private void RestoreOwnerRenderSettings()
    {
        Scene ownerScene = default;
        for (int index = 0; index < SceneManager.sceneCount; index++)
        {
            Scene candidate = SceneManager.GetSceneAt(index);
            if (candidate.handle == _snapshotSceneHandle)
            {
                ownerScene = candidate;
                break;
            }
        }

        if (!ownerScene.IsValid() || !ownerScene.isLoaded)
            return;

        Scene previousScene = SceneManager.GetActiveScene();
        bool changedActiveScene = previousScene.handle != ownerScene.handle;
        if (changedActiveScene && !SceneManager.SetActiveScene(ownerScene))
            return;

        try
        {
            _renderSettingsSnapshot.Restore();
        }
        finally
        {
            if (changedActiveScene && previousScene.IsValid() && previousScene.isLoaded)
                SceneManager.SetActiveScene(previousScene);
        }
    }

    private readonly struct LightSnapshot
    {
        private LightSnapshot(bool enabled, float intensity, float bounceIntensity, Color color, Quaternion rotation)
        {
            Enabled = enabled;
            Intensity = intensity;
            BounceIntensity = bounceIntensity;
            Color = color;
            Rotation = rotation;
        }

        public bool Enabled { get; }
        public float Intensity { get; }
        public float BounceIntensity { get; }
        public Color Color { get; }
        public Quaternion Rotation { get; }

        public static LightSnapshot Capture(Light light)
        {
            return new LightSnapshot(light.enabled, light.intensity, light.bounceIntensity, light.color, light.transform.rotation);
        }

        public void Restore(Light light)
        {
            if (light == null)
                return;

            light.enabled = Enabled;
            light.intensity = Intensity;
            light.bounceIntensity = BounceIntensity;
            light.color = Color;
            light.transform.rotation = Rotation;
        }
    }

    private readonly struct RenderSettingsSnapshot
    {
        private RenderSettingsSnapshot(Material skybox, Light sun, AmbientMode ambientMode, Color ambientSkyColor,
            Color ambientEquatorColor, Color ambientGroundColor, float ambientIntensity, bool fog, FogMode fogMode,
            Color fogColor, float fogDensity, float fogStartDistance, float fogEndDistance, float reflectionIntensity)
        {
            Skybox = skybox;
            Sun = sun;
            AmbientMode = ambientMode;
            AmbientSkyColor = ambientSkyColor;
            AmbientEquatorColor = ambientEquatorColor;
            AmbientGroundColor = ambientGroundColor;
            AmbientIntensity = ambientIntensity;
            Fog = fog;
            FogMode = fogMode;
            FogColor = fogColor;
            FogDensity = fogDensity;
            FogStartDistance = fogStartDistance;
            FogEndDistance = fogEndDistance;
            ReflectionIntensity = reflectionIntensity;
        }

        private Material Skybox { get; }
        private Light Sun { get; }
        private AmbientMode AmbientMode { get; }
        public Color AmbientSkyColor { get; }
        public Color AmbientEquatorColor { get; }
        public Color AmbientGroundColor { get; }
        public float AmbientIntensity { get; }
        public bool Fog { get; }
        public FogMode FogMode { get; }
        public Color FogColor { get; }
        public float FogDensity { get; }
        public float FogStartDistance { get; }
        public float FogEndDistance { get; }
        public float ReflectionIntensity { get; }

        public static RenderSettingsSnapshot Capture()
        {
            return new RenderSettingsSnapshot(RenderSettings.skybox, RenderSettings.sun, RenderSettings.ambientMode,
                RenderSettings.ambientSkyColor, RenderSettings.ambientEquatorColor, RenderSettings.ambientGroundColor,
                RenderSettings.ambientIntensity, RenderSettings.fog, RenderSettings.fogMode, RenderSettings.fogColor,
                RenderSettings.fogDensity, RenderSettings.fogStartDistance, RenderSettings.fogEndDistance,
                RenderSettings.reflectionIntensity);
        }

        public void Restore()
        {
            RenderSettings.skybox = Skybox;
            RenderSettings.sun = Sun;
            RenderSettings.ambientMode = AmbientMode;
            RenderSettings.ambientSkyColor = AmbientSkyColor;
            RenderSettings.ambientEquatorColor = AmbientEquatorColor;
            RenderSettings.ambientGroundColor = AmbientGroundColor;
            RenderSettings.ambientIntensity = AmbientIntensity;
            RenderSettings.fog = Fog;
            RenderSettings.fogMode = FogMode;
            RenderSettings.fogColor = FogColor;
            RenderSettings.fogDensity = FogDensity;
            RenderSettings.fogStartDistance = FogStartDistance;
            RenderSettings.fogEndDistance = FogEndDistance;
            RenderSettings.reflectionIntensity = ReflectionIntensity;
        }
    }

    private readonly struct ReflectionProbeSnapshot
    {
        public ReflectionProbeSnapshot(ReflectionProbe probe, float intensity)
        {
            Probe = probe;
            Intensity = intensity;
        }

        public ReflectionProbe Probe { get; }
        public float Intensity { get; }
    }
}
