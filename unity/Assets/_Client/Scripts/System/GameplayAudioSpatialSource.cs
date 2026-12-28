using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>登録済みゲームプレイ source だけへ、HRTF 立体音響（Steam Audio）・近距離遮蔽・室内 reverb を付ける。</summary>
[DisallowMultipleComponent]
public sealed class GameplayAudioSpatialSource : MonoBehaviour
{
    private const float CheckInterval = 0.1f;
    private const float MaxDistance = 30f;
    private const int MaxRaysPerFrame = 8;
    private const float OpenCutoff = 22000f;
    private const float ObstructedCutoff = 2400f;
    private const float RayHeightOffset = 1.1f;
    private static int _budgetFrame = -1;
    private static int _raysThisFrame;
    private static AudioListener _listener;
    private static float _nextListenerRefreshAt;

    private readonly RaycastHit[] _hits = new RaycastHit[8];
    private AudioSource _source;
    private AudioLowPassFilter _lowPass;
    private AudioReverbFilter _reverb;
    private float _nextCheckAt;
    private float _reverbReleaseAt;
    private float _targetCutoff = OpenCutoff;
    private bool _bypassOcclusion;

    public static void Configure(AudioSource source, bool bypassOcclusion = false)
    {
        if (source == null)
            return;
        ConfigureSpatializer(source);
        GameplayAudioSpatialSource spatial = source.GetComponent<GameplayAudioSpatialSource>();
        if (spatial == null)
            spatial = source.gameObject.AddComponent<GameplayAudioSpatialSource>();
        spatial._source = source;
        spatial._bypassOcclusion = bypassOcclusion;
        spatial.EnsureFilters();
    }

    /// <summary>3D 音源（spatialBlend &gt; 0.5）のみ HRTF バイノーラル空間化を有効にする pure helper。</summary>
    public static bool ShouldUseHrtfSpatialization(float spatialBlend) =>
        float.IsFinite(spatialBlend) && spatialBlend > 0.5f;

    /// <summary>
    /// 3D 音源へ Steam Audio の HRTF バイノーラル立体音響と空気吸収を適用し、2D 音源は非空間化のまま保つ。
    /// 距離減衰はキャリブレーション済みの Unity Logarithmic カーブを維持する。
    /// </summary>
    public static void ConfigureSpatializer(AudioSource source)
    {
        if (source == null)
            return;

        bool is3D = ShouldUseHrtfSpatialization(source.spatialBlend);
        source.spatialize = is3D;
        // HRTF 後に LowPass 遮蔽とステレオ Room 残響を掛けることで、残響が点音源へ潰れるのを防ぐ。
        source.spatializePostEffects = false;

#if STEAMAUDIO_ENABLED && (!UNITY_SERVER || UNITY_EDITOR)
        if (!is3D)
            return;

        SteamAudio.SteamAudioSource steamSource = source.GetComponent<SteamAudio.SteamAudioSource>();
        if (steamSource == null && CanAttachSteamAudioSource())
            steamSource = source.gameObject.AddComponent<SteamAudio.SteamAudioSource>();

        if (steamSource != null)
            ApplySteamAudioSourceSettings(steamSource);
#endif
    }

#if STEAMAUDIO_ENABLED && (!UNITY_SERVER || UNITY_EDITOR)
    private static bool CanAttachSteamAudioSource() =>
        Application.isPlaying &&
        SteamAudio.SteamAudioManager.Singleton != null &&
        SteamAudio.SteamAudioManager.Simulator != null;

    /// <summary>SteamAudioSource へ HRTF バイノーラル・Bilinear 補間・空気吸収・Unity カーブ優先の基準設定を適用する。</summary>
    public static void ApplySteamAudioSourceSettings(SteamAudio.SteamAudioSource steamSource)
    {
        if (steamSource == null)
            return;

        steamSource.directBinaural = true;
        steamSource.interpolation = SteamAudio.HRTFInterpolation.Bilinear;
        steamSource.perspectiveCorrection = false;

        // 距離減衰は Unity AudioSource の Logarithmic カーブ（MinDistance=6.5m / MaxDistance=22m）をそのまま使う。
        steamSource.distanceAttenuation = false;
        steamSource.distanceAttenuationInput = SteamAudio.DistanceAttenuationInput.CurveDriven;

        // 遠距離の高域減衰（空気吸収）を物理モデルで有効化し、距離感の解像度を高める。
        steamSource.airAbsorption = true;
        steamSource.airAbsorptionInput = SteamAudio.AirAbsorptionInput.SimulationDefined;

        // 遮蔽と室内残響はシーン焼き込み不要の軽量レイキャスト + AudioReverbFilter に任せる。
        steamSource.directivity = false;
        steamSource.occlusion = false;
        steamSource.transmission = false;
        steamSource.reflections = false;
        steamSource.pathing = false;
        steamSource.directMixLevel = 1.0f;
    }
#endif

    public void SetBypassOcclusion(bool bypass) => _bypassOcclusion = bypass;

    private void Awake()
    {
        _source = GetComponent<AudioSource>();
        ConfigureSpatializer(_source);
        EnsureFilters();
    }

    private void EnsureFilters()
    {
        if (_source == null)
            return;
        if (_lowPass == null)
            _lowPass = GetComponent<AudioLowPassFilter>();
        if (_lowPass == null)
            _lowPass = gameObject.AddComponent<AudioLowPassFilter>();
        _lowPass.cutoffFrequency = OpenCutoff;
        if (_reverb == null)
            _reverb = GetComponent<AudioReverbFilter>();
        if (_reverb == null)
            _reverb = gameObject.AddComponent<AudioReverbFilter>();
        _reverb.reverbPreset = AudioReverbPreset.Room;
        _reverb.enabled = false;
    }

    private void Update()
    {
        if (_source == null || !_source.isPlaying)
        {
            _targetCutoff = OpenCutoff;
            if (_reverb != null && Time.unscaledTime >= _reverbReleaseAt) _reverb.enabled = false;
            SmoothCutoff();
            return;
        }
        AudioListener listener = GetListener();
        if (listener == null || Vector3.Distance(transform.position, listener.transform.position) > MaxDistance)
        {
            _targetCutoff = OpenCutoff;
            if (_reverb != null) _reverb.enabled = false;
            SmoothCutoff();
            return;
        }

        if (Time.unscaledTime >= _nextCheckAt && TryConsumeRayBudget())
        {
            _nextCheckAt = Time.unscaledTime + CheckInterval;
            _targetCutoff = !_bypassOcclusion && IsObstructed(listener) ? ObstructedCutoff : OpenCutoff;
            Scene acousticScene = gameObject.scene;
            if (!GameplayAudioRoomRegion.HasRegions(acousticScene) && GameplayAudioWorldRuntime.TryGetActiveAcousticScene(out Scene activeScene))
                acousticScene = activeScene;
            _reverb.enabled = GameplayAudioRoomRegion.ContainsBoth(acousticScene, transform.position, listener.transform.position);
            if (_reverb.enabled) _reverbReleaseAt = Time.unscaledTime + 0.15f;
        }
        SmoothCutoff();
    }

    private bool IsObstructed(AudioListener listener)
    {
        // 足元（y=0）から飛ばすと段差や床端で誤遮蔽するため、胸の高さから判定する。
        Vector3 origin = transform.position + Vector3.up * RayHeightOffset;
        Vector3 destination = listener.transform.position;
        Vector3 delta = destination - origin;
        float distance = delta.magnitude;
        if (distance <= 0.01f)
            return false;
        int hitCount = Physics.RaycastNonAlloc(origin, delta / distance, _hits, distance,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        for (int index = 0; index < hitCount; index++)
        {
            Collider collider = _hits[index].collider;
            if (collider == null || collider.transform.root == transform.root || collider.transform.root == listener.transform.root)
                continue;
            return true;
        }
        return false;
    }

    private void SmoothCutoff()
    {
        if (_lowPass == null)
            return;
        float blend = 1f - Mathf.Exp(-12f * Time.unscaledDeltaTime);
        _lowPass.cutoffFrequency = Mathf.Lerp(_lowPass.cutoffFrequency, _targetCutoff, blend);
    }

    private static bool TryConsumeRayBudget()
    {
        if (_budgetFrame != Time.frameCount) { _budgetFrame = Time.frameCount; _raysThisFrame = 0; }
        if (_raysThisFrame >= MaxRaysPerFrame) return false;
        _raysThisFrame++;
        return true;
    }

    private static AudioListener GetListener()
    {
        if (_listener != null && Time.unscaledTime < _nextListenerRefreshAt)
            return _listener;
        _nextListenerRefreshAt = Time.unscaledTime + 0.5f;
        _listener = FindFirstObjectByType<AudioListener>();
        return _listener;
    }
}
