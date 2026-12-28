using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// UI 操作音（UserInterfaceVolume 連動）と、採取・戦利品・装備・クエスト・レベルアップ等の
/// 2D 進行フィードバック音（SoundEffectVolume 連動）を一元管理するクライアント専用ランタイム。
/// スパム防止の最小間隔制御と、ファンファーレ時の BGM ダッキング連携を備える。
/// </summary>
[DisallowMultipleComponent]
public sealed class GameplayUiAudio : MonoBehaviour
{
    public enum Cue
    {
        Hover,
        Click,
        Confirm,
        Cancel,
        MenuOpen,
        MenuClose,
        TabSwitch,
        Error,
        ChatNotify,
        Gather,
        Loot,
        Equip,
        QuestAccept,
        QuestComplete,
        LevelUp,
    }

    private static GameplayUiAudio _instance;

    private AudioSource _uiSource;
    private AudioSource _feedbackSource;
    private readonly Dictionary<Cue, float> _lastPlayedAt = new();

    // Progression observer state (strictly client presentation; never modifies gameplay state)
    private ClientStatusSystem _statusSystem;
    private ClientQuestSystem _questSystem;
    private ClientInventorySystem _inventorySystem;
    private ClientChatSystem _chatSystem;
    private float _nextObserverBindAt;

    private bool _hasStatusBaseline;
    private int _lastLevel;
    private bool _hasQuestBaseline;
    private readonly Dictionary<string, ClientQuestStatus> _questStatuses = new();
    private bool _hasEquipmentBaseline;
    private readonly Dictionary<ClientEquipmentSlot, string> _lastEquipment = new();
    private int _lastChatLineCount;
    private float _chatObserverBoundAt;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        EnsureInstance();
#endif
    }

    private static GameplayUiAudio EnsureInstance()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return null;
#else
        if (_instance != null)
            return _instance;

        GameObject host = new("GameplayUiAudio");
        DontDestroyOnLoad(host);
        _instance = host.AddComponent<GameplayUiAudio>();
        return _instance;
#endif
    }

    // ---- Public UI Cue API ----
    public static void PlayHover() => PlayCue(Cue.Hover);
    public static void PlayClick() => PlayCue(Cue.Click);
    public static void PlayConfirm() => PlayCue(Cue.Confirm);
    public static void PlayCancel() => PlayCue(Cue.Cancel);
    public static void PlayMenuOpen() => PlayCue(Cue.MenuOpen);
    public static void PlayMenuClose() => PlayCue(Cue.MenuClose);
    public static void PlayTabSwitch() => PlayCue(Cue.TabSwitch);
    public static void PlayError() => PlayCue(Cue.Error);
    public static void PlayChatNotify() => PlayCue(Cue.ChatNotify);

    // ---- Public World & Progression Feedback API ----
    public static void PlayGather() => PlayCue(Cue.Gather);
    public static void PlayLoot() => PlayCue(Cue.Loot);
    public static void PlayEquip() => PlayCue(Cue.Equip);
    public static void PlayQuestAccept() => PlayCue(Cue.QuestAccept);
    public static void PlayQuestComplete() => PlayCue(Cue.QuestComplete);
    public static void PlayLevelUp() => PlayCue(Cue.LevelUp);

    public static void PlayCue(Cue cue)
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (!Application.isPlaying)
            return;

        EnsureInstance()?.PlayCueInternal(cue);
#endif
    }

    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneChanged;
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneChanged;
        UnbindObservers();
    }

    private void OnDestroy()
    {
        UnbindObservers();
        if (_instance == this)
            _instance = null;
    }

    private void OnSceneChanged(Scene _, LoadSceneMode __)
    {
        _nextObserverBindAt = 0f;
    }

    private void Update()
    {
#if UNITY_SERVER && !UNITY_EDITOR
        return;
#else
        if (Time.unscaledTime >= _nextObserverBindAt)
        {
            _nextObserverBindAt = Time.unscaledTime + 1.0f;
            BindObserversIfNeeded();
        }
#endif
    }

    private void PlayCueInternal(Cue cue)
    {
        if (AudioListener.pause || AudioListener.volume <= 0f)
            return;

        GameplayAudioCatalog catalog = GameplayAudioCatalog.Load();
        if (catalog == null)
            return;

        AudioClip clip = ResolveClip(catalog, cue);
        if (clip == null)
            return;

        float now = Time.unscaledTime;
        float minInterval = ResolveMinInterval(cue);
        float last = _lastPlayedAt.TryGetValue(cue, out float prev) ? prev : float.NegativeInfinity;
        if (!CanPlayThrottled(now, last, minInterval))
            return;

        bool isUi = IsUiCategory(cue);
        AudioSource source = isUi ? EnsureUiSource(catalog) : EnsureFeedbackSource(catalog);
        if (source == null || !source.isActiveAndEnabled || source.mute)
            return;

        float categoryVolume = ResolveCategoryVolume(isUi, ClientSettingsService.Instance?.Settings);
        if (categoryVolume <= 0f)
            return;

        _lastPlayedAt[cue] = now;
        source.volume = categoryVolume;
        source.pitch = ResolvePitch(cue);
        source.PlayOneShot(clip, ResolveCueGain(cue));

        float duckSeconds = ResolveBgmDuckSeconds(cue);
        if (duckSeconds > 0f)
            GameplayBgmRuntime.DuckForStinger(duckSeconds);
    }

    private AudioSource EnsureUiSource(GameplayAudioCatalog catalog)
    {
        if (_uiSource != null)
            return _uiSource;

        GameObject child = new("GameplayUiAudioSource");
        child.transform.SetParent(transform, false);
        _uiSource = child.AddComponent<AudioSource>();
        _uiSource.playOnAwake = false;
        _uiSource.loop = false;
        _uiSource.spatialBlend = 0f;
        _uiSource.spatialize = false;
        _uiSource.dopplerLevel = 0f;
        _uiSource.priority = 32;
        _uiSource.volume = 1f;
        _uiSource.outputAudioMixerGroup = catalog.UiMixerGroup != null ? catalog.UiMixerGroup : catalog.FoleyMixerGroup;
        ClientAudioCategory.Ensure(child, ClientAudioCategory.Kind.UserInterface);
        ClientSettingsService.Instance?.RegisterDynamicAudioSource(_uiSource, 1f);
        return _uiSource;
    }

    private AudioSource EnsureFeedbackSource(GameplayAudioCatalog catalog)
    {
        if (_feedbackSource != null)
            return _feedbackSource;

        GameObject child = new("GameplayFeedbackAudioSource");
        child.transform.SetParent(transform, false);
        _feedbackSource = child.AddComponent<AudioSource>();
        _feedbackSource.playOnAwake = false;
        _feedbackSource.loop = false;
        _feedbackSource.spatialBlend = 0f;
        _feedbackSource.spatialize = false;
        _feedbackSource.dopplerLevel = 0f;
        _feedbackSource.priority = 48;
        _feedbackSource.volume = 1f;
        _feedbackSource.outputAudioMixerGroup = catalog.FoleyMixerGroup;
        ClientAudioCategory.Ensure(child, ClientAudioCategory.Kind.SoundEffect);
        ClientSettingsService.Instance?.RegisterDynamicAudioSource(_feedbackSource, 1f);
        return _feedbackSource;
    }

    // ---- Automatic Progression & Chat Observer ----

    private void BindObserversIfNeeded()
    {
        if (_statusSystem == null)
        {
            _statusSystem = FindFirstObjectByType<ClientStatusSystem>();
            if (_statusSystem != null)
            {
                _hasStatusBaseline = false;
                _lastLevel = _statusSystem.Level;
                _statusSystem.StatusChanged += OnStatusChanged;
            }
        }

        if (_questSystem == null)
        {
            _questSystem = FindFirstObjectByType<ClientQuestSystem>();
            if (_questSystem != null)
            {
                _hasQuestBaseline = false;
                _questStatuses.Clear();
                _questSystem.QuestsChanged += OnQuestsChanged;
                _questSystem.RewardGranted += OnQuestRewardGranted;
            }
        }

        if (_inventorySystem == null)
        {
            _inventorySystem = FindFirstObjectByType<ClientInventorySystem>();
            if (_inventorySystem != null)
            {
                _hasEquipmentBaseline = false;
                _lastEquipment.Clear();
                _inventorySystem.InventoryChanged += OnInventoryChanged;
                _inventorySystem.GatherCompleted += OnGatherCompleted;
            }
        }

        if (_chatSystem == null)
        {
            _chatSystem = FindFirstObjectByType<ClientChatSystem>();
            if (_chatSystem != null)
            {
                _lastChatLineCount = _chatSystem.Lines.Count;
                _chatObserverBoundAt = Time.unscaledTime;
                _chatSystem.ChatReceived += OnChatReceived;
            }
        }
    }

    private void UnbindObservers()
    {
        if (_statusSystem != null)
        {
            _statusSystem.StatusChanged -= OnStatusChanged;
            _statusSystem = null;
        }
        if (_questSystem != null)
        {
            _questSystem.QuestsChanged -= OnQuestsChanged;
            _questSystem.RewardGranted -= OnQuestRewardGranted;
            _questSystem = null;
        }
        if (_inventorySystem != null)
        {
            _inventorySystem.InventoryChanged -= OnInventoryChanged;
            _inventorySystem.GatherCompleted -= OnGatherCompleted;
            _inventorySystem = null;
        }
        if (_chatSystem != null)
        {
            _chatSystem.ChatReceived -= OnChatReceived;
            _chatSystem = null;
        }
        _hasStatusBaseline = false;
        _hasQuestBaseline = false;
        _hasEquipmentBaseline = false;
    }

    private void OnStatusChanged()
    {
        if (_statusSystem == null)
            return;

        if (!_hasStatusBaseline)
        {
            _hasStatusBaseline = true;
            _lastLevel = _statusSystem.Level;
            return;
        }

        if (_statusSystem.Level > _lastLevel)
            PlayCueInternal(Cue.LevelUp);

        _lastLevel = _statusSystem.Level;
    }

    private void OnQuestsChanged()
    {
        if (_questSystem == null)
            return;

        IReadOnlyList<ClientQuestView> quests = _questSystem.GetOrderedQuests();
        if (!_hasQuestBaseline)
        {
            _hasQuestBaseline = true;
            _questStatuses.Clear();
            for (int i = 0; i < quests.Count; i++)
                _questStatuses[quests[i].QuestId] = quests[i].Status;
            return;
        }

        bool accepted = false;
        bool completed = false;
        for (int i = 0; i < quests.Count; i++)
        {
            ClientQuestView q = quests[i];
            bool hadPrev = _questStatuses.TryGetValue(q.QuestId, out ClientQuestStatus prev);
            if (hadPrev && prev != q.Status)
            {
                if (prev == ClientQuestStatus.Available && q.Status == ClientQuestStatus.Active)
                    accepted = true;
                else if (prev != ClientQuestStatus.Completed && q.Status == ClientQuestStatus.Completed)
                    completed = true;
            }
            _questStatuses[q.QuestId] = q.Status;
        }

        if (completed)
            PlayCueInternal(Cue.QuestComplete);
        else if (accepted)
            PlayCueInternal(Cue.QuestAccept);
    }

    private void OnQuestRewardGranted(string _, long __)
    {
        PlayCueInternal(Cue.QuestComplete);
    }

    private void OnInventoryChanged()
    {
        if (_inventorySystem == null)
            return;

        bool anyAuth = false;
        foreach (ClientEquipmentSlot slot in Enum.GetValues(typeof(ClientEquipmentSlot)))
        {
            if (_inventorySystem.HasAuthoritativeEquipmentState(slot))
            {
                anyAuth = true;
                break;
            }
        }
        if (!anyAuth)
            return;

        if (!_hasEquipmentBaseline)
        {
            _hasEquipmentBaseline = true;
            _lastEquipment.Clear();
            foreach (ClientEquipmentSlot slot in Enum.GetValues(typeof(ClientEquipmentSlot)))
                _lastEquipment[slot] = _inventorySystem.GetEquipped(slot);
            return;
        }

        bool equipChanged = false;
        foreach (ClientEquipmentSlot slot in Enum.GetValues(typeof(ClientEquipmentSlot)))
        {
            string current = _inventorySystem.GetEquipped(slot);
            if (_lastEquipment.TryGetValue(slot, out string prev) && !string.Equals(prev, current, StringComparison.Ordinal))
                equipChanged = true;
            _lastEquipment[slot] = current;
        }

        if (equipChanged)
            PlayCueInternal(Cue.Equip);
    }

    private void OnGatherCompleted(ClientGatherResultView result)
    {
        if (result == null)
            return;

        if (result.IsGranted)
            PlayCueInternal(Cue.Gather);
        else
            PlayCueInternal(Cue.Error);
    }

    private void OnChatReceived()
    {
        if (_chatSystem == null || _chatSystem.Lines.Count == 0)
            return;

        // 接続直後 1 秒以内の履歴まとめ配信では通知音を鳴らさない。
        if (Time.unscaledTime - _chatObserverBoundAt < 1.0f)
        {
            _lastChatLineCount = _chatSystem.Lines.Count;
            return;
        }

        ClientChatLine latest = _chatSystem.Lines[_chatSystem.Lines.Count - 1];
        _lastChatLineCount = _chatSystem.Lines.Count;
        if (latest != null && latest.Kind != ClientChatLineKind.Activity)
            PlayCueInternal(Cue.ChatNotify);
    }

    // ---- Pure Testable Helpers ----

    /// <summary>連続操作による音割れ・スパムを防ぐスロットル判定 pure helper。</summary>
    public static bool CanPlayThrottled(float now, float lastPlayedAt, float minIntervalSeconds) =>
        float.IsFinite(now) &&
        (!float.IsFinite(lastPlayedAt) || now - lastPlayedAt >= Mathf.Max(0f, minIntervalSeconds));

    /// <summary>UI カテゴリかゲーム内フィードバックかを分類する pure helper。</summary>
    public static bool IsUiCategory(Cue cue) => cue switch
    {
        Cue.Hover => true,
        Cue.Click => true,
        Cue.Confirm => true,
        Cue.Cancel => true,
        Cue.MenuOpen => true,
        Cue.MenuClose => true,
        Cue.TabSwitch => true,
        Cue.Error => true,
        Cue.ChatNotify => true,
        _ => false,
    };

    /// <summary>設定画面の UI 音量 / 効果音音量からカテゴリ係数を算出する pure helper。</summary>
    public static float ResolveCategoryVolume(bool isUiCategory, ClientMenuSettings settings)
    {
        if (settings == null)
            return 1f;
        ClientSettingId id = isUiCategory ? ClientSettingId.UserInterfaceVolume : ClientSettingId.SoundEffectVolume;
        return Mathf.Clamp01(settings.GetValue(id));
    }

    public static float ResolveMinInterval(Cue cue) => cue switch
    {
        Cue.Hover => 0.045f,
        Cue.Click => 0.05f,
        Cue.Confirm => 0.08f,
        Cue.Cancel => 0.08f,
        Cue.MenuOpen => 0.12f,
        Cue.MenuClose => 0.12f,
        Cue.TabSwitch => 0.06f,
        Cue.Error => 0.18f,
        Cue.ChatNotify => 0.40f,
        Cue.Gather => 0.25f,
        Cue.Loot => 0.15f,
        Cue.Equip => 0.12f,
        Cue.QuestAccept => 0.35f,
        Cue.QuestComplete => 0.50f,
        Cue.LevelUp => 0.80f,
        _ => 0.05f,
    };

    public static float ResolveCueGain(Cue cue) => cue switch
    {
        Cue.Hover => 0.42f,
        Cue.Click => 0.58f,
        Cue.Confirm => 0.66f,
        Cue.Cancel => 0.56f,
        Cue.MenuOpen => 0.60f,
        Cue.MenuClose => 0.54f,
        Cue.TabSwitch => 0.56f,
        Cue.Error => 0.64f,
        Cue.ChatNotify => 0.48f,
        Cue.Gather => 0.68f,
        Cue.Loot => 0.66f,
        Cue.Equip => 0.66f,
        Cue.QuestAccept => 0.74f,
        Cue.QuestComplete => 0.82f,
        Cue.LevelUp => 0.86f,
        _ => 0.60f,
    };

    public static float ResolveBgmDuckSeconds(Cue cue) => cue switch
    {
        Cue.QuestAccept => 0.85f,
        Cue.QuestComplete => 1.80f,
        Cue.LevelUp => 2.40f,
        _ => 0f,
    };

    private static float ResolvePitch(Cue cue) => cue switch
    {
        Cue.Hover => UnityEngine.Random.Range(0.97f, 1.03f),
        Cue.Click => UnityEngine.Random.Range(0.98f, 1.02f),
        Cue.Gather => UnityEngine.Random.Range(0.96f, 1.04f),
        Cue.Loot => UnityEngine.Random.Range(0.97f, 1.04f),
        Cue.Equip => UnityEngine.Random.Range(0.97f, 1.03f),
        _ => 1f,
    };

    private static AudioClip ResolveClip(GameplayAudioCatalog catalog, Cue cue) => cue switch
    {
        Cue.Hover => catalog.UiHover,
        Cue.Click => catalog.UiClick,
        Cue.Confirm => catalog.UiConfirm,
        Cue.Cancel => catalog.UiCancel,
        Cue.MenuOpen => catalog.UiMenuOpen,
        Cue.MenuClose => catalog.UiMenuClose,
        Cue.TabSwitch => catalog.UiTabSwitch,
        Cue.Error => catalog.UiError,
        Cue.ChatNotify => catalog.ChatNotify,
        Cue.Gather => catalog.Gather,
        Cue.Loot => catalog.Loot,
        Cue.Equip => catalog.Equip,
        Cue.QuestAccept => catalog.QuestAccept,
        Cue.QuestComplete => catalog.QuestComplete,
        Cue.LevelUp => catalog.LevelUp,
        _ => null,
    };
}
