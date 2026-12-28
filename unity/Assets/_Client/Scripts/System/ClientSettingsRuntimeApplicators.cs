using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

/// <summary>共有アセットを変更せず、クライアント設定をランタイム複製へ反映する。</summary>
public sealed class ClientSettingsRuntimeApplicators : MonoBehaviour
{
    private static readonly FieldInfo MainLightShadowsField = typeof(UniversalRenderPipelineAsset).GetField("m_MainLightShadowsSupported", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo AdditionalLightShadowsField = typeof(UniversalRenderPipelineAsset).GetField("m_AdditionalLightShadowsSupported", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo SoftShadowsField = typeof(UniversalRenderPipelineAsset).GetField("m_SoftShadowsSupported", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo AnyShadowsField = typeof(UniversalRenderPipelineAsset).GetField("m_AnyShadowsSupported", BindingFlags.Instance | BindingFlags.NonPublic);

    public readonly struct ShadowRuntimeSettings
    {
        public bool Enabled { get; }
        public bool AdditionalLights { get; }
        public bool Soft { get; }
        public int Resolution { get; }
        public UnityEngine.ShadowResolution QualityResolution { get; }

        public ShadowRuntimeSettings(bool enabled, bool additionalLights, bool soft, int resolution, UnityEngine.ShadowResolution qualityResolution)
        {
            Enabled = enabled;
            AdditionalLights = additionalLights;
            Soft = soft;
            Resolution = resolution;
            QualityResolution = qualityResolution;
        }
    }

    private readonly struct CameraRuntimeSettings
    {
        public bool AllowHdr { get; }
        public bool PostProcessing { get; }
        public AntialiasingMode Antialiasing { get; }
        public bool Dithering { get; }
        public bool StopNaN { get; }

        public CameraRuntimeSettings(Camera camera, UniversalAdditionalCameraData data)
        {
            AllowHdr = camera.allowHDR;
            PostProcessing = data.renderPostProcessing;
            Antialiasing = data.antialiasing;
            Dithering = data.dithering;
            StopNaN = data.stopNaN;
        }
    }

    private UniversalRenderPipelineAsset _sourcePipeline;
    private RenderPipelineAsset _sourcePipelineOverride;
    private bool _hasSourcePipelineOverride;
    private UniversalRenderPipelineAsset _runtimePipeline;
    private readonly Dictionary<Volume, VolumeProfile> _runtimeProfiles = new();
    private readonly Dictionary<Volume, VolumeProfile> _originalProfiles = new();
    private readonly Dictionary<Volume, bool> _volumeHadInstantiatedProfile = new();
    private readonly Dictionary<Volume, float> _basePostExposure = new();
    private readonly Dictionary<AudioSource, float> _audioBaseVolumes = new();
    private readonly Dictionary<Canvas, Vector3> _canvasScales = new();
    private readonly Dictionary<CanvasScaler, Vector2> _canvasReferenceResolutions = new();
    private readonly Dictionary<CanvasGroup, float> _canvasGroupBaseAlpha = new();
    private readonly Dictionary<Text, int> _textSizes = new();
    private readonly HashSet<Text> _addedHighContrastOutlines = new();
    private readonly HashSet<CanvasGroup> _addedCanvasGroups = new();
    private readonly HashSet<UniversalAdditionalCameraData> _addedCameraData = new();
    private readonly Dictionary<Camera, CameraRuntimeSettings> _cameraBaseSettings = new();
    private bool _capturedQualitySettings;
    private UnityEngine.ShadowQuality _baseShadowQuality;
    private UnityEngine.ShadowResolution _baseShadowResolution;
    private AnisotropicFiltering _baseAnisotropicFiltering;
    private int _baseTextureMipmapLimit;
    private float _baseLodBias;
    private bool _baseRealtimeReflectionProbes;
    private bool _baseSoftParticles;
    private bool _baseStreamingMipmapsActive;
    private float _baseStreamingMipmapsMemoryBudget;

    public void ApplyGraphics(ClientMenuSettings settings)
    {
        CaptureQualitySettings();
        RenderPipelineAsset pipelineOverride = QualitySettings.renderPipeline;
        UniversalRenderPipelineAsset source = pipelineOverride as UniversalRenderPipelineAsset;
        if (source == _runtimePipeline)
        {
            source = _sourcePipeline;
            pipelineOverride = _sourcePipelineOverride;
        }
        if (source == null)
            source = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if (source == null)
            return;
        if (_sourcePipeline != source || _runtimePipeline == null)
        {
            RestoreGraphics();
            _sourcePipeline = source;
            _sourcePipelineOverride = pipelineOverride;
            _hasSourcePipelineOverride = true;
            _runtimePipeline = Instantiate(source);
            _runtimePipeline.name = source.name + " (Client Settings Runtime)";
        }
        _runtimePipeline.renderScale = settings.GetValue(ClientSettingId.RenderScale);
        _runtimePipeline.shadowDistance = settings.GetValue(ClientSettingId.ShadowDistance);
        _runtimePipeline.shadowCascadeCount = ResolveShadowCascadeCount(settings.GetValue(ClientSettingId.ShadowCascades));
        ShadowRuntimeSettings shadow = ResolveShadowSettings(settings.GetValue(ClientSettingId.ShadowQuality));
        ApplyShadowFlags(_runtimePipeline, shadow);
        _runtimePipeline.mainLightShadowmapResolution = shadow.Resolution;
        _runtimePipeline.additionalLightsShadowmapResolution = shadow.Resolution;
        QualitySettings.shadows = !shadow.Enabled
            ? UnityEngine.ShadowQuality.Disable
            : shadow.Soft ? UnityEngine.ShadowQuality.All : UnityEngine.ShadowQuality.HardOnly;
        QualitySettings.shadowResolution = shadow.QualityResolution;
        QualitySettings.anisotropicFiltering = (AnisotropicFiltering)Mathf.RoundToInt(settings.GetValue(ClientSettingId.AnisotropicFiltering));
        QualitySettings.globalTextureMipmapLimit = ResolveTextureMipmapLimit(settings.GetValue(ClientSettingId.TextureQuality));
        QualitySettings.streamingMipmapsActive = settings.GetValue(ClientSettingId.TextureStreaming) > 0f;
        QualitySettings.streamingMipmapsMemoryBudget = settings.GetValue(ClientSettingId.TextureStreamingBudget);
        QualitySettings.lodBias = settings.GetValue(ClientSettingId.LodBias);
        QualitySettings.realtimeReflectionProbes = settings.GetValue(ClientSettingId.RealtimeReflectionProbes) > 0f;
        QualitySettings.softParticles = settings.GetValue(ClientSettingId.SoftParticles) > 0f;
        QualitySettings.renderPipeline = _runtimePipeline;
        ApplyVolumeOverrides(settings);
        ApplyCameras(settings);
    }

    /// <summary>シーン遷移や非同期生成後に増えた軽量対象だけを再発見して反映する。</summary>
    public void RefreshDynamicTargets(ClientMenuSettings settings)
    {
        PruneDestroyedTargets();
        ApplyVolumeOverrides(settings);
        ApplyCameras(settings);
        ApplyNewAudioSources(settings);
        ApplyUi(settings);
    }

    private void PruneDestroyedTargets()
    {
        var staleVolumes = new List<Volume>();
        foreach (KeyValuePair<Volume, VolumeProfile> pair in _runtimeProfiles)
        {
            if (pair.Key != null)
                continue;
            if (pair.Value != null)
                Destroy(pair.Value);
            staleVolumes.Add(pair.Key);
        }
        foreach (Volume volume in staleVolumes)
        {
            _runtimeProfiles.Remove(volume);
            _originalProfiles.Remove(volume);
            _volumeHadInstantiatedProfile.Remove(volume);
            _basePostExposure.Remove(volume);
        }

        RemoveDestroyedKeys(_audioBaseVolumes);
        RemoveDestroyedKeys(_canvasScales);
        RemoveDestroyedKeys(_canvasReferenceResolutions);
        RemoveDestroyedKeys(_canvasGroupBaseAlpha);
        RemoveDestroyedKeys(_textSizes);
        RemoveDestroyedKeys(_cameraBaseSettings);
        _addedHighContrastOutlines.RemoveWhere(text => text == null);
        _addedCanvasGroups.RemoveWhere(group => group == null);
        _addedCameraData.RemoveWhere(data => data == null);
    }

    private static void RemoveDestroyedKeys<TObject, TValue>(Dictionary<TObject, TValue> values) where TObject : Object
    {
        var stale = new List<TObject>();
        foreach (TObject key in values.Keys)
        {
            if (key == null)
                stale.Add(key);
        }
        foreach (TObject key in stale)
            values.Remove(key);
    }

    private void ApplyCameras(ClientMenuSettings settings)
    {
        foreach (Camera camera in FindObjectsByType<Camera>(FindObjectsSortMode.None))
        {
            UniversalAdditionalCameraData data = camera.GetComponent<UniversalAdditionalCameraData>();
            if (data == null)
            {
                data = camera.gameObject.AddComponent<UniversalAdditionalCameraData>();
                _addedCameraData.Add(data);
            }
            if (!_cameraBaseSettings.ContainsKey(camera))
                _cameraBaseSettings[camera] = new CameraRuntimeSettings(camera, data);
            bool postProcessing = settings.GetValue(ClientSettingId.PostProcessing) > 0f;
            data.renderPostProcessing = postProcessing;
            data.dithering = postProcessing;
            data.stopNaN = postProcessing;
            camera.allowHDR = settings.GetValue(ClientSettingId.Hdr) > 0f;
            data.antialiasing = (AntialiasingMode)ResolveAntialiasingIndex(settings.GetValue(ClientSettingId.AntiAliasing));
        }
    }

    public void ApplyAudio(ClientMenuSettings settings)
    {
        foreach (AudioSource source in FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            ApplyAudioSource(settings, source);
    }

    private void ApplyNewAudioSources(ClientMenuSettings settings)
    {
        foreach (AudioSource source in FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!_audioBaseVolumes.ContainsKey(source))
                ApplyAudioSource(settings, source);
        }
    }

    private void ApplyAudioSource(ClientMenuSettings settings, AudioSource source)
    {
        if (!_audioBaseVolumes.TryGetValue(source, out float baseVolume))
            _audioBaseVolumes[source] = baseVolume = source.volume;
        float multiplier = source.TryGetComponent(out ClientAudioCategory marker)
            ? CategoryVolume(settings, marker.Category)
            : source.loop ? settings.GetValue(ClientSettingId.MusicVolume) : settings.GetValue(ClientSettingId.SoundEffectVolume);
        source.volume = baseVolume * multiplier;
    }

    /// <summary>
    /// 実行中に追加された効果音 source の基準音量を、設定適用前に明示して登録する。
    /// こうしないと初回再生時に既に SE 音量を掛けた値を基準値として再記録してしまう。
    /// </summary>
    public void RegisterAudioSource(ClientMenuSettings settings, AudioSource source, float baseVolume)
    {
        if (source == null)
            return;

        _audioBaseVolumes[source] = Mathf.Max(0f, baseVolume);
        ApplyAudioSource(settings, source);
    }

    public void ApplyUi(ClientMenuSettings settings)
    {
        // UI配置は専用編集モードでのみドラッグ可能にする。設定のプレビューで編集状態を壊さない。
        // 編集中は LockHudLayout の設定をそのまま反映し、ロック中は編集画面でも動かせないようにする。
        bool layoutLockedSetting = ResolveHudLayoutLocked(settings);
        FrostHudLayoutManager.SetLocked(!FrostHudLayoutManager.IsEditing || layoutLockedSetting);
        if (FrostUiRoot.Instance != null)
            FrostUiRoot.Instance.ApplyDisplaySettings(settings);
        float scale = settings.GetValue(ClientSettingId.HudScale);
        float opacity = settings.GetValue(ClientSettingId.HudOpacity);
        bool largeText = settings.GetValue(ClientSettingId.LargeText) > 0f;
        foreach (Canvas canvas in FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (canvas.name.Contains("CommandMenu")) continue;
            CanvasScaler scaler = canvas.GetComponent<CanvasScaler>();
            if (scaler != null && scaler.uiScaleMode == CanvasScaler.ScaleMode.ScaleWithScreenSize)
            {
                if (!_canvasReferenceResolutions.TryGetValue(scaler, out Vector2 baseResolution))
                    _canvasReferenceResolutions[scaler] = baseResolution = scaler.referenceResolution;
                scaler.referenceResolution = baseResolution / Mathf.Max(0.01f, scale);
            }
            else
            {
                if (!_canvasScales.TryGetValue(canvas, out Vector3 baseScale))
                    _canvasScales[canvas] = baseScale = canvas.transform.localScale;
                canvas.transform.localScale = baseScale * scale;
            }
            CanvasGroup group = canvas.GetComponent<CanvasGroup>();
            if (group == null)
            {
                group = canvas.gameObject.AddComponent<CanvasGroup>();
                _addedCanvasGroups.Add(group);
            }
            if (!_canvasGroupBaseAlpha.TryGetValue(group, out float baseAlpha))
                _canvasGroupBaseAlpha[group] = baseAlpha = group.alpha;
            group.alpha = baseAlpha * opacity;
        }
        foreach (Text text in FindObjectsByType<Text>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!_textSizes.TryGetValue(text, out int baseSize)) _textSizes[text] = baseSize = text.fontSize;
            Canvas ownerCanvas = text.GetComponentInParent<Canvas>();
            int requestedBaseSize = ownerCanvas != null && ownerCanvas.name.Contains("ChatHud")
                ? Mathf.RoundToInt(settings.GetValue(ClientSettingId.ChatFontSize))
                : baseSize;
            text.fontSize = Mathf.RoundToInt(requestedBaseSize * (largeText ? 1.2f : 1f));

            Outline outline = text.GetComponent<Outline>();
            if (settings.GetValue(ClientSettingId.HighContrast) > 0f)
            {
                if (outline == null)
                {
                    outline = text.gameObject.AddComponent<Outline>();
                    _addedHighContrastOutlines.Add(text);
                }
                if (_addedHighContrastOutlines.Contains(text))
                {
                    outline.effectColor = new Color(0f, 0f, 0f, 0.95f);
                    outline.effectDistance = new Vector2(1.5f, -1.5f);
                    outline.enabled = true;
                }
            }
            else if (outline != null && _addedHighContrastOutlines.Contains(text))
            {
                outline.enabled = false;
            }
        }
    }

    public void RestoreGraphics()
    {
        if (_hasSourcePipelineOverride)
            QualitySettings.renderPipeline = _sourcePipelineOverride;
        if (_capturedQualitySettings)
        {
            QualitySettings.shadows = _baseShadowQuality;
            QualitySettings.shadowResolution = _baseShadowResolution;
            QualitySettings.anisotropicFiltering = _baseAnisotropicFiltering;
            QualitySettings.globalTextureMipmapLimit = _baseTextureMipmapLimit;
            QualitySettings.streamingMipmapsActive = _baseStreamingMipmapsActive;
            QualitySettings.streamingMipmapsMemoryBudget = _baseStreamingMipmapsMemoryBudget;
            QualitySettings.lodBias = _baseLodBias;
            QualitySettings.realtimeReflectionProbes = _baseRealtimeReflectionProbes;
            QualitySettings.softParticles = _baseSoftParticles;
        }
        foreach (KeyValuePair<Camera, CameraRuntimeSettings> pair in _cameraBaseSettings)
        {
            if (pair.Key == null || !pair.Key.TryGetComponent(out UniversalAdditionalCameraData data))
                continue;
            pair.Key.allowHDR = pair.Value.AllowHdr;
            data.renderPostProcessing = pair.Value.PostProcessing;
            data.antialiasing = pair.Value.Antialiasing;
            data.dithering = pair.Value.Dithering;
            data.stopNaN = pair.Value.StopNaN;
        }
        foreach (KeyValuePair<Volume, VolumeProfile> pair in _runtimeProfiles)
        {
            if (pair.Key != null && _originalProfiles.TryGetValue(pair.Key, out VolumeProfile original))
            {
                bool hadInstantiatedProfile = _volumeHadInstantiatedProfile.TryGetValue(pair.Key, out bool hadProfile) && hadProfile;
                pair.Key.profile = hadInstantiatedProfile ? original : null;
            }
            if (pair.Value != null)
                Destroy(pair.Value);
        }
        _runtimeProfiles.Clear();
        _originalProfiles.Clear();
        _volumeHadInstantiatedProfile.Clear();
        _basePostExposure.Clear();
        if (_runtimePipeline != null) Destroy(_runtimePipeline);
        _runtimePipeline = null;
        _hasSourcePipelineOverride = false;
    }

    private void CaptureQualitySettings()
    {
        if (_capturedQualitySettings)
            return;
        _capturedQualitySettings = true;
        _baseShadowQuality = QualitySettings.shadows;
        _baseShadowResolution = QualitySettings.shadowResolution;
        _baseAnisotropicFiltering = QualitySettings.anisotropicFiltering;
        _baseTextureMipmapLimit = QualitySettings.globalTextureMipmapLimit;
        _baseStreamingMipmapsActive = QualitySettings.streamingMipmapsActive;
        _baseStreamingMipmapsMemoryBudget = QualitySettings.streamingMipmapsMemoryBudget;
        _baseLodBias = QualitySettings.lodBias;
        _baseRealtimeReflectionProbes = QualitySettings.realtimeReflectionProbes;
        _baseSoftParticles = QualitySettings.softParticles;
    }

    private void ApplyVolumeOverrides(ClientMenuSettings settings)
    {
        foreach (Volume volume in FindObjectsByType<Volume>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!_runtimeProfiles.TryGetValue(volume, out VolumeProfile profile))
            {
                bool hadInstantiatedProfile = volume.HasInstantiatedProfile();
                VolumeProfile source = hadInstantiatedProfile ? volume.profile : volume.sharedProfile;
                if (source == null) continue;
                _originalProfiles[volume] = source;
                _volumeHadInstantiatedProfile[volume] = hadInstantiatedProfile;
                _runtimeProfiles[volume] = profile = Instantiate(source);
                volume.profile = profile;
            }

            if (!profile.TryGet(out ColorAdjustments colorAdjustments))
                colorAdjustments = profile.Add<ColorAdjustments>(true);
            if (!_basePostExposure.TryGetValue(volume, out float baseExposure))
                _basePostExposure[volume] = baseExposure = colorAdjustments.postExposure.value;
            colorAdjustments.postExposure.overrideState = true;
            colorAdjustments.postExposure.value = baseExposure + Mathf.Log(Mathf.Max(.01f, settings.GetValue(ClientSettingId.Brightness)), 2f);

            bool bloomEnabled = settings.GetValue(ClientSettingId.Bloom) > 0f;
            ApplyExistingOverride<Bloom>(profile, component => component.active = bloomEnabled);
            ApplyExistingOverride<ScreenSpaceLensFlare>(profile, component => component.active = bloomEnabled);
            ApplyExistingOverride<MotionBlur>(profile, component => component.active = settings.GetValue(ClientSettingId.MotionBlur) > 0f && settings.GetValue(ClientSettingId.ReduceMotion) <= 0f);
            ApplyExistingOverride<DepthOfField>(profile, component => component.active = settings.GetValue(ClientSettingId.DepthOfField) > 0f);
            ApplyExistingOverride<FilmGrain>(profile, component => component.active = settings.GetValue(ClientSettingId.FilmGrain) > 0f);
            ApplyExistingOverride<ChromaticAberration>(profile, component => component.active = settings.GetValue(ClientSettingId.ChromaticAberration) > 0f);
            ApplyExistingOverride<Vignette>(profile, component => component.active = settings.GetValue(ClientSettingId.Vignette) > 0f);
        }
    }

    private static void ApplyExistingOverride<T>(VolumeProfile profile, System.Action<T> apply) where T : VolumeComponent
    {
        if (profile.TryGet(out T component))
            apply(component);
    }

    public static int ResolveAntialiasingIndex(float value) => Mathf.Clamp(Mathf.RoundToInt(value), 0, 3);
    public static int ResolveTextureMipmapLimit(float value) => 3 - Mathf.Clamp(Mathf.RoundToInt(value), 0, 3);
    public static int ResolveShadowCascadeCount(float value) => Mathf.Clamp(Mathf.RoundToInt(value) + 1, 1, 4);

    public static ShadowRuntimeSettings ResolveShadowSettings(float value)
    {
        return Mathf.Clamp(Mathf.RoundToInt(value), 0, 3) switch
        {
            0 => new ShadowRuntimeSettings(false, false, false, 256, UnityEngine.ShadowResolution.Low),
            1 => new ShadowRuntimeSettings(true, false, false, 1024, UnityEngine.ShadowResolution.Medium),
            2 => new ShadowRuntimeSettings(true, true, false, 2048, UnityEngine.ShadowResolution.High),
            _ => new ShadowRuntimeSettings(true, true, true, 4096, UnityEngine.ShadowResolution.VeryHigh),
        };
    }

    private static void ApplyShadowFlags(UniversalRenderPipelineAsset pipeline, ShadowRuntimeSettings shadow)
    {
        MainLightShadowsField?.SetValue(pipeline, shadow.Enabled);
        AdditionalLightShadowsField?.SetValue(pipeline, shadow.AdditionalLights);
        SoftShadowsField?.SetValue(pipeline, shadow.Soft);
        AnyShadowsField?.SetValue(pipeline, shadow.Enabled || shadow.AdditionalLights);
    }

    /// <summary>
    /// HUD配置をロックするかを設定から求めます。
    /// </summary>
    /// <param name="settings">現在の設定。</param>
    /// <returns>ロックするなら <c>true</c>。</returns>
    public static bool ResolveHudLayoutLocked(ClientMenuSettings settings)
        => settings != null && settings.GetValue(ClientSettingId.LockHudLayout) > 0f;

    public static float CategoryVolume(ClientMenuSettings settings, ClientAudioCategory.Kind kind) => kind switch
    {
        ClientAudioCategory.Kind.Music => settings.GetValue(ClientSettingId.MusicVolume),
        ClientAudioCategory.Kind.UserInterface => settings.GetValue(ClientSettingId.UserInterfaceVolume),
        ClientAudioCategory.Kind.Voice => settings.GetValue(ClientSettingId.VoiceVolume),
        _ => settings.GetValue(ClientSettingId.SoundEffectVolume),
    };
    private void RestoreNonGraphicsTargets()
    {
        FrostHudLayoutManager.SetLocked(true);
        foreach (KeyValuePair<AudioSource, float> pair in _audioBaseVolumes)
        {
            if (pair.Key != null)
                pair.Key.volume = pair.Value;
        }
        foreach (KeyValuePair<Canvas, Vector3> pair in _canvasScales)
        {
            if (pair.Key != null)
                pair.Key.transform.localScale = pair.Value;
        }
        foreach (KeyValuePair<CanvasScaler, Vector2> pair in _canvasReferenceResolutions)
        {
            if (pair.Key != null)
                pair.Key.referenceResolution = pair.Value;
        }
        foreach (KeyValuePair<CanvasGroup, float> pair in _canvasGroupBaseAlpha)
        {
            if (pair.Key != null)
                pair.Key.alpha = pair.Value;
        }
        foreach (KeyValuePair<Text, int> pair in _textSizes)
        {
            if (pair.Key != null)
                pair.Key.fontSize = pair.Value;
        }
        foreach (Text text in _addedHighContrastOutlines)
        {
            if (text != null && text.TryGetComponent(out Outline outline))
                Destroy(outline);
        }
        foreach (CanvasGroup group in _addedCanvasGroups)
        {
            if (group != null)
                Destroy(group);
        }
        foreach (UniversalAdditionalCameraData data in _addedCameraData)
        {
            if (data != null)
                Destroy(data);
        }
    }

    private void OnDestroy()
    {
        RestoreGraphics();
        RestoreNonGraphicsTargets();
    }
}
