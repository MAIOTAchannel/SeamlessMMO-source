using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 全ゲームプレイシーンの環境音（昼夜クロスフェード・屋内減衰・戦闘ダッキング・空間アクセント）と、
/// profile に定義された屋内領域をランタイム管理する。
/// </summary>
[DisallowMultipleComponent]
public sealed class GameplayAudioWorldRuntime : MonoBehaviour
{
    private sealed class AppliedScene
    {
        public Scene Scene;
        public GameplayAudioSceneProfile.SceneProfile Profile;
        public readonly List<UnityEngine.Object> AddedComponents = new();
    }

    private static GameplayAudioWorldRuntime _instance;
    private readonly List<AppliedScene> _appliedScenes = new();
    private AudioSource _bedSource;
    private AudioSource _nightBedSource;
    private AudioSource _birdSource;
    private AudioSource _waterStreamSource;
    private AudioSource _waterFountainSource;
    private GameplayAudioSceneProfile.SceneProfile _activeProfile;
    private bool _activeSceneIsHaunted;
    private float _nextBirdAt;
    private float _bedBaseGain;
    private float _nightBedBaseGain;
    private float _waterStreamBaseGain;
    private float _waterFountainBaseGain;
    private float _duckMultiplier = 1f;
    private float _duckHoldUntil;
    private bool _listenerIndoors;
    private const float DuckMultiplier = 0.5f;
    private const float DuckAttackSeconds = 0.06f;
    private const float DuckHoldSeconds = 0.45f;
    private const float DuckReleaseSeconds = 0.65f;
    private const float DuckRange = 18f;
    private const float WaterStreamLevel = 0.42f;
    private const float WaterStreamNearDistance = 5f;
    private const float WaterStreamFarDistance = 30f;
    private const float WaterFountainLevel = 0.48f;
    private const float WaterFountainNearDistance = 4f;
    private const float WaterFountainFarDistance = 20f;
    private AudioListener _listener;
    private float _nextListenerRefreshAt;
    private DayNightController _dayNightController;
    private float _nextDayNightRefreshAt;

    public static bool TryGetActiveAcousticScene(out Scene scene)
    {
        if (_instance?._activeProfile != null)
        {
            AppliedScene applied = _instance.FindAppliedProfile(_instance._activeProfile);
            if (applied != null) { scene = applied.Scene; return true; }
        }
        scene = default;
        return false;
    }

    /// <summary>現在の AudioListener が屋内領域内にいるかを返す。</summary>
    public static bool IsListenerIndoors() => _instance != null && _instance._listenerIndoors;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (_instance != null)
            return;
        GameObject host = new("GameplayAudioWorldRuntime");
        DontDestroyOnLoad(host);
        _instance = host.AddComponent<GameplayAudioWorldRuntime>();
#endif
    }

    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneLoaded;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
        for (int index = 0; index < SceneManager.sceneCount; index++)
            ApplyScene(SceneManager.GetSceneAt(index));
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
        ClearAllScenes();
    }

    private void Update()
    {
        RefreshActiveAmbience();
        UpdateDucking();
        UpdateAmbienceVolumes();
        UpdateWaterAmbience();
        UpdateAmbientAccent();
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode _)
    {
        _nextDayNightRefreshAt = 0f;
        ApplyScene(scene);
    }

    private void OnSceneUnloaded(Scene scene)
    {
        _nextDayNightRefreshAt = 0f;
        GameplayAudioWaterField.UnregisterScene(scene);
        for (int index = _appliedScenes.Count - 1; index >= 0; index--)
        {
            if (_appliedScenes[index].Scene != scene)
                continue;
            DestroyApplied(_appliedScenes[index]);
            _appliedScenes.RemoveAt(index);
        }
    }

    private void ApplyScene(Scene scene)
    {
        if (!scene.isLoaded || FindApplied(scene) != null)
            return;
        if (IsFrontendScene(scene.name))
            return;

        GameplayAudioSceneProfile.SceneProfile profile = GameplayAudioSceneProfile.Load()?.FindScene(scene.name);
        if (profile == null)
            profile = CreateFallbackProfile(scene.name);
        if (profile == null)
            return;

        AppliedScene applied = new() { Scene = scene, Profile = profile };
        _appliedScenes.Add(applied);
        GameplayAudioWaterField.RegisterScene(scene);
        if (profile.Houses == null)
            return;
        for (int index = 0; index < profile.Houses.Length; index++)
        {
            GameplayAudioSceneProfile.HouseAnchor house = profile.Houses[index];
            GameObject anchor = FindExactRootPath(scene, house?.RootPath);
            if (anchor == null || house == null)
                continue;
            GameObject regionHost = new($"GameplayAudioHouseRegion_{index}");
            regionHost.transform.SetParent(anchor.transform, false);
            GameplayAudioSurfaceRegion surface = regionHost.AddComponent<GameplayAudioSurfaceRegion>();
            surface.Configure(house.SurfaceBounds, house.Surface);
            GameplayAudioRoomRegion room = regionHost.AddComponent<GameplayAudioRoomRegion>();
            room.Configure(house.RoomBounds);
            applied.AddedComponents.Add(regionHost);
        }
    }

    private static GameplayAudioSceneProfile.SceneProfile CreateFallbackProfile(string sceneName)
    {
        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        if (catalog == null)
            return null;

        bool haunted = IsHauntedScene(sceneName);
        AudioClip bed = haunted
            ? (catalog.HauntedBed != null ? catalog.HauntedBed : catalog.NightBed)
            : catalog.DayBed;
        if (bed == null)
            return null;

        return new GameplayAudioSceneProfile.SceneProfile
        {
            SceneName = sceneName,
            Houses = Array.Empty<GameplayAudioSceneProfile.HouseAnchor>(),
            Ambience = new GameplayAudioSceneProfile.Ambience
            {
                AnchorRootPath = string.Empty,
                BedClip = bed,
                Level = haunted ? 0.42f : 0.36f,
                BackgroundFadeIndoors = 0.50f,
                BirdLevel = haunted ? 0.24f : 0.34f,
                BirdAccents = haunted ? catalog.NightAccents : catalog.DayBirdAccents,
            },
        };
    }

    private void RefreshActiveAmbience()
    {
        GameplayAudioSceneProfile.SceneProfile next = SelectAmbienceProfile();
        if (next == _activeProfile)
            return;
        _activeProfile = next;
        _activeSceneIsHaunted = _activeProfile != null && IsHauntedScene(_activeProfile.SceneName);
        EnsureAmbienceSources();
        _bedSource.Stop();
        _nightBedSource.Stop();
        _birdSource.Stop();
        _waterStreamSource.Stop();
        _waterFountainSource.Stop();
        _bedBaseGain = 0f;
        _nightBedBaseGain = 0f;
        _waterStreamBaseGain = 0f;
        _waterFountainBaseGain = 0f;
        _listenerIndoors = false;
        ResetDucking();
        ApplyAmbienceBaseVolume(_bedSource, 0f);
        ApplyAmbienceBaseVolume(_nightBedSource, 0f);
        ApplyAmbienceBaseVolume(_waterStreamSource, 0f);
        ApplyAmbienceBaseVolume(_waterFountainSource, 0f);

        if (_activeProfile?.Ambience?.BedClip != null)
        {
            _bedSource.clip = _activeProfile.Ambience.BedClip;
            _bedSource.Play();
        }

        AudioClip nightBed = !_activeSceneIsHaunted ? GameplayAudioCatalog.Load()?.NightBed : null;
        if (nightBed != null && _activeProfile?.Ambience != null)
        {
            _nightBedSource.clip = nightBed;
            _nightBedSource.Play();
        }

        _nextBirdAt = Time.unscaledTime + UnityEngine.Random.Range(7f, 14f);
    }

    private GameplayAudioSceneProfile.SceneProfile SelectAmbienceProfile()
    {
        if (_appliedScenes.Count == 0)
            return null;
        Scene activeScene = SceneManager.GetActiveScene();
        if (IsFrontendScene(activeScene.name))
            return null;

        AppliedScene active = FindApplied(activeScene);
        if (active?.Profile?.Ambience?.BedClip != null)
            return active.Profile;

        AudioListener listener = GetListener();
        AppliedScene nearest = null;
        float bestDistance = float.PositiveInfinity;
        for (int index = 0; index < _appliedScenes.Count; index++)
        {
            AppliedScene candidate = _appliedScenes[index];
            if (candidate.Profile?.Ambience?.BedClip == null)
                continue;
            float distance = listener != null ? Vector3.Distance(listener.transform.position, FindAmbiencePosition(candidate)) : index;
            if (distance < bestDistance) { bestDistance = distance; nearest = candidate; }
        }
        return nearest?.Profile;
    }

    private static Vector3 FindAmbiencePosition(AppliedScene applied)
    {
        GameObject anchor = FindExactRootPath(applied.Scene, applied.Profile.Ambience.AnchorRootPath);
        return anchor != null ? anchor.transform.position : Vector3.zero;
    }

    private void EnsureAmbienceSources()
    {
        if (_bedSource != null)
            return;
        _bedSource = CreateAmbienceSource("GameplayAmbientBed", spatial: false);
        _bedSource.loop = true;
        _nightBedSource = CreateAmbienceSource("GameplayAmbientNightBed", spatial: false);
        _nightBedSource.loop = true;
        _birdSource = CreateAmbienceSource("GameplayBirdAccent", spatial: true);
        _birdSource.minDistance = 8f;
        _birdSource.maxDistance = 32f;
        GameplayAudioSpatialSource.Configure(_birdSource);

        _waterStreamSource = CreateAmbienceSource("GameplayWaterStreamBed", spatial: true);
        _waterStreamSource.loop = true;
        _waterStreamSource.priority = 190;
        _waterStreamSource.minDistance = 6f;
        _waterStreamSource.maxDistance = 32f;
        GameplayAudioSpatialSource.Configure(_waterStreamSource);

        _waterFountainSource = CreateAmbienceSource("GameplayWaterFountainBed", spatial: true);
        _waterFountainSource.loop = true;
        _waterFountainSource.priority = 190;
        _waterFountainSource.minDistance = 4.5f;
        _waterFountainSource.maxDistance = 22f;
        GameplayAudioSpatialSource.Configure(_waterFountainSource);
    }

    private AudioSource CreateAmbienceSource(string childName, bool spatial)
    {
        GameObject child = new(childName);
        child.transform.SetParent(transform, false);
        AudioSource source = child.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.priority = 200;
        source.spatialBlend = spatial ? 1f : 0f;
        source.spatialize = spatial;
        source.dopplerLevel = 0f;
        source.rolloffMode = AudioRolloffMode.Logarithmic;
        source.outputAudioMixerGroup = GameplayAudioCatalog.Load()?.AmbienceMixerGroup;
        ClientAudioCategory.Ensure(child, ClientAudioCategory.Kind.SoundEffect);
        source.volume = 0f;
        ApplyAmbienceBaseVolume(source, 0f);
        return source;
    }

    private void UpdateAmbienceVolumes()
    {
        if (_bedSource == null || _activeProfile?.Ambience == null)
        {
            _listenerIndoors = false;
            return;
        }

        AudioListener listener = GetListener();
        AppliedScene active = FindAppliedProfile(_activeProfile);
        _listenerIndoors = listener != null && active != null &&
                           GameplayAudioRoomRegion.ContainsAny(active.Scene, listener.transform.position);

        float indoorScale = _listenerIndoors ? _activeProfile.Ambience.BackgroundFadeIndoors : 1f;
        float baseLevel = _activeProfile.Ambience.Level * indoorScale;
        bool hasNightBed = _nightBedSource != null && _nightBedSource.clip != null && !_activeSceneIsHaunted;
        float daylight = hasNightBed ? EvaluateDaylightWeight(_activeProfile.SceneName) : 1f;
        ComputeDayNightBedWeights(daylight, hasNightBed, out float dayWeight, out float nightWeight);

        float smooth = 1f - Mathf.Exp(-3.5f * Time.unscaledDeltaTime);
        float targetDay = baseLevel * dayWeight;
        float targetNight = baseLevel * nightWeight;
        _bedBaseGain = targetDay <= 0.0001f ? Mathf.MoveTowards(_bedBaseGain, 0f, Time.unscaledDeltaTime * 0.6f)
            : Mathf.Lerp(_bedBaseGain, targetDay, smooth);
        _nightBedBaseGain = targetNight <= 0.0001f ? Mathf.MoveTowards(_nightBedBaseGain, 0f, Time.unscaledDeltaTime * 0.6f)
            : Mathf.Lerp(_nightBedBaseGain, targetNight, smooth);

        ApplyAmbienceBaseVolume(_bedSource, _bedBaseGain * _duckMultiplier);
        if (_nightBedSource != null)
            ApplyAmbienceBaseVolume(_nightBedSource, _nightBedBaseGain * _duckMultiplier);
        if (_birdSource != null)
            ApplyAmbienceBaseVolume(_birdSource, _activeProfile.Ambience.BirdLevel * indoorScale * _duckMultiplier);
    }

    private void UpdateWaterAmbience()
    {
        if (_waterStreamSource == null && _waterFountainSource == null)
            return;

        AudioListener listener = GetListener();
        AppliedScene active = _activeProfile != null ? FindAppliedProfile(_activeProfile) : null;
        if (listener == null || active == null || _activeProfile?.Ambience == null)
        {
            UpdateWaterChannel(_waterStreamSource, null, default, Vector3.zero, GameplayAudioWaterKind.Stream,
                WaterStreamNearDistance, WaterStreamFarDistance, 0f, ref _waterStreamBaseGain);
            UpdateWaterChannel(_waterFountainSource, null, default, Vector3.zero, GameplayAudioWaterKind.Fountain,
                WaterFountainNearDistance, WaterFountainFarDistance, 0f, ref _waterFountainBaseGain);
            return;
        }

        float indoorScale = _listenerIndoors ? _activeProfile.Ambience.BackgroundFadeIndoors : 1f;
        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        Vector3 listenerPosition = listener.transform.position;

        UpdateWaterChannel(
            _waterStreamSource,
            catalog?.WaterStreamBed,
            active.Scene,
            listenerPosition,
            GameplayAudioWaterKind.Stream,
            WaterStreamNearDistance,
            WaterStreamFarDistance,
            WaterStreamLevel * indoorScale,
            ref _waterStreamBaseGain);

        UpdateWaterChannel(
            _waterFountainSource,
            catalog?.WaterFountainBed,
            active.Scene,
            listenerPosition,
            GameplayAudioWaterKind.Fountain,
            WaterFountainNearDistance,
            WaterFountainFarDistance,
            WaterFountainLevel * indoorScale,
            ref _waterFountainBaseGain);
    }

    private void UpdateWaterChannel(
        AudioSource source,
        AudioClip clip,
        Scene scene,
        Vector3 listenerPosition,
        GameplayAudioWaterKind kind,
        float nearDistance,
        float farDistance,
        float maxBaseGain,
        ref float currentGain)
    {
        if (source == null)
            return;

        float targetGain = 0f;
        if (clip != null && maxBaseGain > 0.0001f && scene.IsValid() &&
            GameplayAudioWaterField.TryFindClosestPoint(scene, listenerPosition, kind, farDistance,
                out Vector3 closestPoint, out float distance))
        {
            float proximity = GameplayAudioWaterField.ComputeWaterProximityGain(distance, nearDistance, farDistance);
            targetGain = maxBaseGain * proximity;
            if (currentGain <= 0.001f || !source.isPlaying)
                source.transform.position = closestPoint;
            else
                source.transform.position = Vector3.Lerp(
                    source.transform.position,
                    closestPoint,
                    1f - Mathf.Exp(-10f * Time.unscaledDeltaTime));
        }

        float smooth = 1f - Mathf.Exp(-4.5f * Time.unscaledDeltaTime);
        currentGain = targetGain <= 0.0001f
            ? Mathf.MoveTowards(currentGain, 0f, Time.unscaledDeltaTime * 0.7f)
            : Mathf.Lerp(currentGain, targetGain, smooth);

        if (currentGain > 0.0005f)
        {
            if (source.clip != clip)
                source.clip = clip;
            if (!source.isPlaying && source.clip != null)
                source.Play();
        }
        else if (source.isPlaying)
        {
            source.Stop();
        }

        ApplyAmbienceBaseVolume(source, currentGain * _duckMultiplier);
    }

    private void UpdateAmbientAccent()
    {
        if (_birdSource == null || _activeProfile?.Ambience == null ||
            _birdSource.isPlaying || Time.unscaledTime < _nextBirdAt)
            return;

        bool useNightAccents = _activeSceneIsHaunted || EvaluateDaylightWeight(_activeProfile.SceneName) < 0.45f;
        AudioClip[] clips = ResolveAccentClips(_activeProfile, GameplayAudioCatalog.Load(), useNightAccents);
        if (clips == null || clips.Length == 0)
            return;

        int usable = 0;
        for (int index = 0; index < clips.Length; index++)
            if (clips[index] != null) usable++;
        if (usable == 0)
            return;

        AudioClip clip = clips[UnityEngine.Random.Range(0, clips.Length)];
        while (clip == null) clip = clips[UnityEngine.Random.Range(0, clips.Length)];

        AudioListener listener = GetListener();
        if (listener != null)
        {
            Vector2 dir = UnityEngine.Random.insideUnitCircle;
            if (dir.sqrMagnitude < 0.001f) dir = Vector2.right;
            Vector2 ring = dir.normalized * UnityEngine.Random.Range(7f, 14f);
            _birdSource.transform.position = listener.transform.position +
                                             new Vector3(ring.x, UnityEngine.Random.Range(2.5f, 5.5f), ring.y);
        }

        _birdSource.pitch = UnityEngine.Random.Range(0.94f, 1.06f);
        _birdSource.PlayOneShot(clip);
        _nextBirdAt = Time.unscaledTime + (useNightAccents
            ? UnityEngine.Random.Range(12f, 22f)
            : UnityEngine.Random.Range(8f, 16f));
    }

    private float EvaluateDaylightWeight(string sceneName)
    {
        DayNightController controller = GetDayNightController();
        if (controller != null)
            return DayNightCycle.SampleHour(controller.CurrentUtcHour).Daylight;
        if (string.Equals(sceneName, "StarterTown", StringComparison.OrdinalIgnoreCase))
            return DayNightCycle.SampleHour(DayNightCycle.GetUtcHour(60f)).Daylight;
        return 1f;
    }

    private DayNightController GetDayNightController()
    {
        if (_dayNightController != null && Time.unscaledTime < _nextDayNightRefreshAt)
            return _dayNightController;
        _nextDayNightRefreshAt = Time.unscaledTime + 1.0f;
        _dayNightController = FindFirstObjectByType<DayNightController>();
        return _dayNightController;
    }

    private static AudioClip[] ResolveAccentClips(
        GameplayAudioSceneProfile.SceneProfile profile,
        GameplayAudioCatalog catalog,
        bool useNightAccents)
    {
        if (useNightAccents && catalog?.NightAccents != null && catalog.NightAccents.Length > 0)
            return catalog.NightAccents;
        if (profile?.Ambience?.BirdAccents != null && profile.Ambience.BirdAccents.Length > 0)
            return profile.Ambience.BirdAccents;
        return catalog?.DayBirdAccents;
    }

    private AppliedScene FindApplied(Scene scene)
    {
        for (int index = 0; index < _appliedScenes.Count; index++) if (_appliedScenes[index].Scene == scene) return _appliedScenes[index];
        return null;
    }

    private AppliedScene FindAppliedProfile(GameplayAudioSceneProfile.SceneProfile profile)
    {
        for (int index = 0; index < _appliedScenes.Count; index++) if (_appliedScenes[index].Profile == profile) return _appliedScenes[index];
        return null;
    }

    private static GameObject FindExactRootPath(Scene scene, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string[] parts = path.Split('/');
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            if (root.name != parts[0]) continue;
            Transform current = root.transform;
            for (int index = 1; index < parts.Length && current != null; index++) current = current.Find(parts[index]);
            if (current != null) return current.gameObject;
        }
        return null;
    }

    private AudioListener GetListener()
    {
        if (_listener != null && Time.unscaledTime < _nextListenerRefreshAt)
            return _listener;
        _nextListenerRefreshAt = Time.unscaledTime + 0.5f;
        _listener = FindFirstObjectByType<AudioListener>();
        return _listener;
    }

    private static void ApplyAmbienceBaseVolume(AudioSource source, float baseGain)
    {
        if (source == null) return;
        ClientSettingsService service = ClientSettingsService.Instance;
        if (service != null)
            service.RegisterDynamicAudioSource(source, baseGain);
        else
            source.volume = Mathf.Max(0f, baseGain);
    }

    private void ClearAllScenes()
    {
        for (int index = _appliedScenes.Count - 1; index >= 0; index--)
        {
            GameplayAudioWaterField.UnregisterScene(_appliedScenes[index].Scene);
            DestroyApplied(_appliedScenes[index]);
        }
        _appliedScenes.Clear();
        if (_bedSource != null) _bedSource.Stop();
        if (_nightBedSource != null) _nightBedSource.Stop();
        if (_birdSource != null) _birdSource.Stop();
        if (_waterStreamSource != null) _waterStreamSource.Stop();
        if (_waterFountainSource != null) _waterFountainSource.Stop();
        _waterStreamBaseGain = 0f;
        _waterFountainBaseGain = 0f;
        _activeProfile = null;
        _listenerIndoors = false;
        ResetDucking();
    }

    private static void DestroyApplied(AppliedScene applied)
    {
        for (int index = 0; index < applied.AddedComponents.Count; index++)
            if (applied.AddedComponents[index] != null)
                UnityEngine.Object.Destroy(applied.AddedComponents[index]);
    }

    private void OnDestroy()
    {
        ClearAllScenes();
        if (_instance == this) _instance = null;
    }

    /// <summary>実際に再生した近距離戦闘音だけが、環境音の base gain に一時的な係数を掛ける。</summary>
    public static void NotifyCombatPlayback(Vector3 position)
    {
        _instance?.BeginCombatDuck(position);
    }

    private void BeginCombatDuck(Vector3 position)
    {
        AudioListener listener = GetListener();
        if (listener == null || AudioListener.pause || AudioListener.volume <= 0f || !IsCombatDuckEligible(listener.isActiveAndEnabled,
                Vector3.Distance(listener.transform.position, position)))
            return;
        _duckHoldUntil = CalculateDuckHoldUntil(
            Time.unscaledTime,
            _duckMultiplier,
            _duckHoldUntil,
            DuckMultiplier,
            DuckAttackSeconds,
            DuckHoldSeconds);
    }

    private void UpdateDucking()
    {
        float target = Time.unscaledTime < _duckHoldUntil ? DuckMultiplier : 1f;
        _duckMultiplier = AdvanceDuckMultiplier(
            _duckMultiplier,
            target,
            Time.unscaledDeltaTime,
            DuckAttackSeconds,
            DuckReleaseSeconds);
    }

    private void ResetDucking()
    {
        _duckMultiplier = 1f;
        _duckHoldUntil = 0f;
    }

    /// <summary>タイトル・ログイン専用のフロントエンドシーンかどうかを判定する pure helper。</summary>
    public static bool IsFrontendScene(string sceneName) =>
        string.Equals(sceneName, FrontendSceneFlow.StartSceneName, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(sceneName, FrontendSceneFlow.LoginSceneName, StringComparison.OrdinalIgnoreCase);

    /// <summary>不気味・霊的エリア用シーンかどうかを判定する pure helper。</summary>
    public static bool IsHauntedScene(string sceneName) =>
        !string.IsNullOrWhiteSpace(sceneName) &&
        sceneName.IndexOf("Haunted", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>昼夜ブレンド係数から昼ベッドと夜ベッドの等パワー重みを計算する pure helper。</summary>
    public static void ComputeDayNightBedWeights(float daylight, bool hasNightBed, out float dayWeight, out float nightWeight)
    {
        if (!hasNightBed)
        {
            dayWeight = 1f;
            nightWeight = 0f;
            return;
        }
        float d = Mathf.Clamp01(daylight);
        float angle = d * (Mathf.PI * 0.5f);
        dayWeight = Mathf.Sin(angle);
        nightWeight = Mathf.Cos(angle);
    }

    /// <summary>ダッキング係数を base gain と独立に更新し、複数戦闘音で累積減衰しない pure helper。</summary>
    public static float AdvanceDuckMultiplier(float current, float target, float deltaSeconds, float attackSeconds, float releaseSeconds)
    {
        current = Mathf.Clamp(current, DuckMultiplier, 1f);
        target = Mathf.Clamp(target, DuckMultiplier, 1f);
        float duration = target < current ? Mathf.Max(0.001f, attackSeconds) : Mathf.Max(0.001f, releaseSeconds);
        return Mathf.MoveTowards(current, target,
            (1f - DuckMultiplier) * Mathf.Max(0f, deltaSeconds) / duration);
    }

    /// <summary>listener が有効で、戦闘音が 18m 以内の時だけダッキングを開始する。</summary>
    public static bool IsCombatDuckEligible(bool listenerActive, float distance) =>
        listenerActive && float.IsFinite(distance) && distance <= DuckRange;

    /// <summary>現在の attack 残時間を加え、目標 duck 到達後から hold 秒数を確保する。</summary>
    public static float CalculateDuckHoldUntil(
        float now,
        float currentMultiplier,
        float existingHoldUntil,
        float targetMultiplier,
        float attackSeconds,
        float holdSeconds)
    {
        float fullRange = Mathf.Max(0.0001f, 1f - targetMultiplier);
        float remainingRatio = Mathf.Clamp01((currentMultiplier - targetMultiplier) / fullRange);
        float requestedHoldUntil = now + remainingRatio * Mathf.Max(0f, attackSeconds) + Mathf.Max(0f, holdSeconds);
        return Mathf.Max(existingHoldUntil, requestedHoldUntil);
    }
}
