using System;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>クライアント BGM の論理キュー種別。</summary>
public enum GameplayBgmCue
{
    None = 0,
    Title = 1,
    TownDay = 2,
    TownNight = 3,
    Field = 4,
    Combat = 5,
    Haunted = 6,
}

/// <summary>
/// シーン・昼夜・戦闘状態に応じて 2 デッキの等パワークロスフェードで BGM を鳴らすクライアント専用ランタイム。
/// 進行やネットワーク状態は変更せず、ClientSettingsService の MusicVolume / MasterVolume に連動する。
/// </summary>
[DisallowMultipleComponent]
public sealed class GameplayBgmRuntime : MonoBehaviour
{
    private const float CombatRange = 22f;
    private const float CombatHoldSeconds = 8.0f;
    private const float CombatFadeInSeconds = 0.95f;
    private const float CombatFadeOutSeconds = 3.6f;
    private const float ZoneCrossfadeSeconds = 3.2f;
    private const float TitleCrossfadeSeconds = 1.6f;

    private const float MenuDipMultiplier = 0.74f;
    private const float IndoorsDipMultiplier = 0.85f;
    private const float StingerDuckMultiplier = 0.45f;
    private const float StingerAttackSeconds = 0.08f;
    private const float StingerReleaseSeconds = 0.90f;

    private static GameplayBgmRuntime _instance;

    private AudioSource _deckA;
    private AudioSource _deckB;
    private AudioSource _activeDeck;
    private AudioSource _fadingDeck;

    private GameplayBgmCue _currentCue = GameplayBgmCue.None;
    private float _crossfadeProgress = 1f;
    private float _crossfadeDuration = ZoneCrossfadeSeconds;
    private float _activeDeckBaseGain;
    private float _fadingDeckStartGain;

    private float _combatHoldUntil = float.NegativeInfinity;
    private float _stingerDuckHoldUntil = float.NegativeInfinity;
    private float _stingerDuckMultiplier = 1f;
    private float _contextMultiplier = 1f;

    private bool _isNightTheme;
    private bool _hasNightThemeState;
    private AudioListener _listener;
    private AudioListener _fallbackListener;
    private Transform _notifiedSteamAudioListener;
    private float _nextListenerRefreshAt;
    private DayNightController _dayNightController;
    private float _nextDayNightRefreshAt;

    /// <summary>現在アクティブに再生している BGM キュー。</summary>
    public static GameplayBgmCue CurrentCue => _instance != null ? _instance._currentCue : GameplayBgmCue.None;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (_instance != null)
            return;

        GameObject host = new("GameplayBgmRuntime");
        DontDestroyOnLoad(host);
        _instance = host.AddComponent<GameplayBgmRuntime>();
#endif
    }

    /// <summary>近距離の戦闘アクション・被弾を通知し、戦闘 BGM への移行または継続を行う。</summary>
    public static void NotifyCombatActivity(Vector3 worldPosition)
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        _instance?.RecordCombatActivity(worldPosition);
#endif
    }

    /// <summary>レベルアップやクエスト達成などのジングル再生中、BGM を一時的に下げる。</summary>
    public static void DuckForStinger(float holdSeconds)
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        _instance?.BeginStingerDuck(holdSeconds);
#endif
    }

    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneChanged;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneChanged;
        SceneManager.sceneUnloaded -= OnSceneUnloaded;
    }

    private void OnDestroy()
    {
        if (_instance == this)
            _instance = null;
    }

    private void OnSceneChanged(Scene _, LoadSceneMode __)
    {
        _nextDayNightRefreshAt = 0f;
        _nextListenerRefreshAt = 0f;
    }

    private void OnSceneUnloaded(Scene _)
    {
        _nextDayNightRefreshAt = 0f;
        _nextListenerRefreshAt = 0f;
    }

    private void Update()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        SyncFallbackListener();

        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        if (catalog == null)
            return;

        EnsureDecks(catalog);

        float now = Time.unscaledTime;
        float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0f, 0.25f);

        Scene activeScene = SceneManager.GetActiveScene();
        bool isDay = EvaluateIsDay(activeScene.name);
        bool titleBlocking = FrontendBlocking.IsBlocking;
        GameplayBgmCue zoneCue = ResolveZoneCue(activeScene.name, isDay, titleBlocking);
        bool combatActive = zoneCue != GameplayBgmCue.None &&
                            zoneCue != GameplayBgmCue.Title &&
                            ShouldHoldCombatBgm(now, _combatHoldUntil);
        GameplayBgmCue desiredCue = combatActive ? GameplayBgmCue.Combat : zoneCue;

        if (desiredCue != _currentCue)
        {
            float fadeSeconds = ResolveCrossfadeDuration(_currentCue, desiredCue);
            BeginCrossfade(catalog, desiredCue, fadeSeconds);
        }

        UpdateEnvelopes(dt, now);
        ApplyDeckGains(dt);
#endif
    }

    private void SyncFallbackListener()
    {
        if (Time.unscaledTime < _nextListenerRefreshAt && (_listener != null || (_fallbackListener != null && _fallbackListener.enabled)))
            return;

        _nextListenerRefreshAt = Time.unscaledTime + 0.5f;
        AudioListener external = null;
        AudioListener[] all = FindObjectsByType<AudioListener>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i] != null && all[i] != _fallbackListener && all[i].isActiveAndEnabled)
            {
                external = all[i];
                break;
            }
        }

        if (external != null)
        {
            _listener = external;
            if (_fallbackListener != null && _fallbackListener.enabled)
                _fallbackListener.enabled = false;
            NotifySteamAudioListener(_listener);
            return;
        }

        // StartScene / LoginScene などカメラ用 AudioListener が無い画面でのみフォールバックを有効化する。
        if (_fallbackListener == null)
            _fallbackListener = gameObject.AddComponent<AudioListener>();
        _fallbackListener.enabled = true;
        _listener = _fallbackListener;
        NotifySteamAudioListener(_listener);
    }

    private void NotifySteamAudioListener(AudioListener listener)
    {
#if STEAMAUDIO_ENABLED && (!UNITY_SERVER || UNITY_EDITOR)
        Transform target = listener != null ? listener.transform : null;
        if (target == null || target == _notifiedSteamAudioListener)
            return;
        if (!Application.isPlaying || SteamAudio.SteamAudioManager.Singleton == null)
            return;

        _notifiedSteamAudioListener = target;
        SteamAudio.SteamAudioManager.NotifyAudioListenerChangedTo(target);
#endif
    }

    private void RecordCombatActivity(Vector3 worldPosition)
    {
        if (AudioListener.pause || AudioListener.volume <= 0f)
            return;

        AudioListener listener = GetListener();
        if (listener == null || !listener.isActiveAndEnabled)
            return;

        float distance = Vector3.Distance(listener.transform.position, worldPosition);
        if (!float.IsFinite(distance) || distance > CombatRange)
            return;

        _combatHoldUntil = Mathf.Max(_combatHoldUntil, Time.unscaledTime + CombatHoldSeconds);
    }

    private void BeginStingerDuck(float holdSeconds)
    {
        float clamped = Mathf.Clamp(holdSeconds, 0.2f, 6.0f);
        _stingerDuckHoldUntil = Mathf.Max(_stingerDuckHoldUntil, Time.unscaledTime + clamped);
    }

    private bool EvaluateIsDay(string sceneName)
    {
        DayNightController controller = GetDayNightController();
        float hour;
        if (controller != null)
        {
            hour = controller.CurrentUtcHour;
        }
        else if (string.Equals(sceneName, "StarterTown", StringComparison.OrdinalIgnoreCase))
        {
            hour = DayNightCycle.GetUtcHour(60f);
        }
        else
        {
            _hasNightThemeState = false;
            _isNightTheme = false;
            return true;
        }

        DayNightCycle.Sample sample = DayNightCycle.SampleHour(hour);
        if (!_hasNightThemeState)
        {
            _isNightTheme = !sample.IsDay;
            _hasNightThemeState = true;
        }
        else
        {
            _isNightTheme = AdvanceDayNightHysteresis(_isNightTheme, sample.Daylight);
        }

        return !_isNightTheme;
    }

    private void EnsureDecks(GameplayAudioCatalog catalog)
    {
        if (_deckA != null && _deckB != null)
            return;

        _deckA = CreateDeck("GameplayBgmDeckA", catalog);
        _deckB = CreateDeck("GameplayBgmDeckB", catalog);
        _activeDeck = _deckA;
        _fadingDeck = _deckB;
    }

    private AudioSource CreateDeck(string childName, GameplayAudioCatalog catalog)
    {
        GameObject child = new(childName);
        child.transform.SetParent(transform, false);
        AudioSource source = child.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.loop = true;
        source.spatialBlend = 0f;
        source.spatialize = false;
        source.dopplerLevel = 0f;
        source.priority = 0;
        source.volume = 0f;
        source.outputAudioMixerGroup = catalog.MusicMixerGroup;
        ClientAudioCategory.Ensure(child, ClientAudioCategory.Kind.Music);
        ApplyMusicBaseVolume(source, 0f);
        return source;
    }

    private void BeginCrossfade(GameplayAudioCatalog catalog, GameplayBgmCue nextCue, float durationSeconds)
    {
        AudioClip nextClip = ResolveCueClip(catalog, nextCue);
        _currentCue = nextCue;

        // 同じクリップがすでにアクティブ側で再生中なら、不自然な頭出しをしない。
        if (_activeDeck != null && _activeDeck.clip == nextClip && nextClip != null)
        {
            if (!_activeDeck.isPlaying)
                _activeDeck.Play();
            _activeDeckBaseGain = ResolveCueBaseVolume(nextCue);
            return;
        }

        // デッキを入れ替えて新旧をクロスフェードする。
        (_activeDeck, _fadingDeck) = (_fadingDeck, _activeDeck);

        _fadingDeckStartGain = _activeDeckBaseGain;
        _activeDeckBaseGain = nextClip != null ? ResolveCueBaseVolume(nextCue) : 0f;
        _crossfadeDuration = Mathf.Max(0.1f, durationSeconds);
        _crossfadeProgress = 0f;

        if (_activeDeck != null)
        {
            _activeDeck.Stop();
            _activeDeck.clip = nextClip;
            if (nextClip != null)
            {
                _activeDeck.time = 0f;
                ApplyMusicBaseVolume(_activeDeck, 0f);
                _activeDeck.Play();
            }
        }
    }

    private void UpdateEnvelopes(float dt, float now)
    {
        float contextTarget = 1f;
        if (HudInputGate.IsModalOpen && _currentCue != GameplayBgmCue.Title)
            contextTarget *= MenuDipMultiplier;
        if (GameplayAudioWorldRuntime.IsListenerIndoors())
            contextTarget *= IndoorsDipMultiplier;

        _contextMultiplier = Mathf.Lerp(_contextMultiplier, contextTarget, 1f - Mathf.Exp(-5f * dt));

        float duckTarget = now < _stingerDuckHoldUntil ? StingerDuckMultiplier : 1f;
        float duckDuration = duckTarget < _stingerDuckMultiplier ? StingerAttackSeconds : StingerReleaseSeconds;
        float duckStep = (1f - StingerDuckMultiplier) * dt / Mathf.Max(0.01f, duckDuration);
        _stingerDuckMultiplier = Mathf.MoveTowards(_stingerDuckMultiplier, duckTarget, duckStep);
    }

    private void ApplyDeckGains(float dt)
    {
        if (_crossfadeProgress < 1f)
            _crossfadeProgress = Mathf.Min(1f, _crossfadeProgress + dt / Mathf.Max(0.05f, _crossfadeDuration));

        ComputeEqualPowerGains(_crossfadeProgress, out float fadeOutGain, out float fadeInGain);
        float masterEnvelope = _contextMultiplier * _stingerDuckMultiplier;

        if (_activeDeck != null)
        {
            float gain = _activeDeck.clip != null ? _activeDeckBaseGain * fadeInGain * masterEnvelope : 0f;
            ApplyMusicBaseVolume(_activeDeck, gain);
        }

        if (_fadingDeck != null)
        {
            float gain = _fadingDeck.isPlaying ? _fadingDeckStartGain * fadeOutGain * masterEnvelope : 0f;
            ApplyMusicBaseVolume(_fadingDeck, gain);
            if (_crossfadeProgress >= 1f && _fadingDeck.isPlaying)
            {
                _fadingDeck.Stop();
                _fadingDeck.clip = null;
            }
        }
    }

    private AudioListener GetListener()
    {
        if (_listener != null && Time.unscaledTime < _nextListenerRefreshAt)
            return _listener;
        _nextListenerRefreshAt = Time.unscaledTime + 0.5f;
        _listener = FindFirstObjectByType<AudioListener>();
        return _listener;
    }

    private DayNightController GetDayNightController()
    {
        if (_dayNightController != null && Time.unscaledTime < _nextDayNightRefreshAt)
            return _dayNightController;
        _nextDayNightRefreshAt = Time.unscaledTime + 1.0f;
        _dayNightController = FindFirstObjectByType<DayNightController>();
        return _dayNightController;
    }

    private static void ApplyMusicBaseVolume(AudioSource source, float baseGain)
    {
        if (source == null)
            return;
        float clamped = Mathf.Clamp01(baseGain);
        ClientSettingsService service = ClientSettingsService.Instance;
        if (service != null)
            service.RegisterDynamicAudioSource(source, clamped);
        else
            source.volume = clamped;
    }

    private static AudioClip ResolveCueClip(GameplayAudioCatalog catalog, GameplayBgmCue cue) => cue switch
    {
        GameplayBgmCue.Title => catalog.BgmTitle,
        GameplayBgmCue.TownDay => catalog.BgmTownDay,
        GameplayBgmCue.TownNight => catalog.BgmTownNight != null ? catalog.BgmTownNight : catalog.BgmTownDay,
        GameplayBgmCue.Field => catalog.BgmField,
        GameplayBgmCue.Combat => catalog.BgmCombat != null ? catalog.BgmCombat : catalog.BgmField,
        GameplayBgmCue.Haunted => catalog.BgmHaunted != null ? catalog.BgmHaunted : catalog.BgmTownNight,
        _ => null,
    };

    /// <summary>シーン名・昼夜・タイトル表示状態から基礎 BGM キューを決定する pure helper。</summary>
    public static GameplayBgmCue ResolveZoneCue(string sceneName, bool isDay, bool titleBlocking)
    {
        if (titleBlocking)
            return GameplayBgmCue.Title;
        if (string.IsNullOrWhiteSpace(sceneName))
            return GameplayBgmCue.None;

        if (string.Equals(sceneName, FrontendSceneFlow.StartSceneName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sceneName, FrontendSceneFlow.LoginSceneName, StringComparison.OrdinalIgnoreCase))
            return GameplayBgmCue.Title;

        if (string.Equals(sceneName, "StarterTown", StringComparison.OrdinalIgnoreCase))
            return isDay ? GameplayBgmCue.TownDay : GameplayBgmCue.TownNight;

        if (sceneName.IndexOf("Haunted", StringComparison.OrdinalIgnoreCase) >= 0)
            return GameplayBgmCue.Haunted;

        return GameplayBgmCue.Field;
    }

    /// <summary>等パワークロスフェードの旧・新ゲインを計算する pure helper（中間点で音量落ち込みを防ぐ）。</summary>
    public static void ComputeEqualPowerGains(float progress, out float fadeOutGain, out float fadeInGain)
    {
        float t = Mathf.Clamp01(progress);
        float angle = t * (Mathf.PI * 0.5f);
        fadeOutGain = Mathf.Cos(angle);
        fadeInGain = Mathf.Sin(angle);
    }

    /// <summary>戦闘 BGM を維持すべきかを判定する pure helper。</summary>
    public static bool ShouldHoldCombatBgm(float now, float combatHoldUntil) =>
        float.IsFinite(now) && float.IsFinite(combatHoldUntil) && now < combatHoldUntil;

    /// <summary>朝夕の境界付近で昼夜 BGM が頻繁に行き来しないようヒステリシスを適用する pure helper。</summary>
    public static bool AdvanceDayNightHysteresis(bool currentlyNight, float daylight)
    {
        float d = Mathf.Clamp01(daylight);
        if (currentlyNight)
            return d <= 0.65f;
        return d < 0.35f;
    }

    /// <summary>効果音・環境音を覆わない各 BGM キューの基準ゲインを返す pure helper。</summary>
    public static float ResolveCueBaseVolume(GameplayBgmCue cue) => cue switch
    {
        GameplayBgmCue.Title => 0.58f,
        GameplayBgmCue.TownDay => 0.50f,
        GameplayBgmCue.TownNight => 0.48f,
        GameplayBgmCue.Field => 0.52f,
        GameplayBgmCue.Combat => 0.56f,
        GameplayBgmCue.Haunted => 0.48f,
        _ => 0f,
    };

    /// <summary>切替前後のキューに応じたクロスフェード時間を返す pure helper。</summary>
    public static float ResolveCrossfadeDuration(GameplayBgmCue from, GameplayBgmCue to)
    {
        if (to == GameplayBgmCue.Combat)
            return CombatFadeInSeconds;
        if (from == GameplayBgmCue.Combat)
            return CombatFadeOutSeconds;
        if (to == GameplayBgmCue.Title)
            return TitleCrossfadeSeconds;
        return ZoneCrossfadeSeconds;
    }
}
