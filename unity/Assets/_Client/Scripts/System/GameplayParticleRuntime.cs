using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// クライアント上で短時間のゲームプレイ演出を再利用するための粒子ランタイムです。
/// 表示負荷を制限するだけで、戦闘・採集・移動の成否を決めたりネットワークへ送信したりしません。
/// </summary>
public static class GameplayParticleRuntime
{
    private const int MaxPoolSystems = 48;
    private const int MaxLiveParticles = 1500;
    private const int MaxParticlesPerFrame = 180;
    private const float NearDistance = 20f;
    private const float FarDistance = 45f;
    private const float EnvironmentDistance = 35f;
    private const string ShaderResourcePath = "GameplayParticles/GameplayParticleSoftDisc";
    private const string ParticleQualityPreferenceKey = "Client.Settings.ParticleQuality";
    private const int CameraCacheRefreshFrames = 12;

    private static readonly List<ParticleSystem> _pool = new(MaxPoolSystems);
    private static GameObject _root;
    private static Material _material;
    private static int _budgetFrame = -1;
    private static int _particlesEmittedThisFrame;
    private static bool _sceneSubscribed;
    private static bool _missingMaterialWarningIssued;
    private static int _cameraCacheFrame = -1;
    private static Camera _cachedCamera;
    private static Client _cachedClient;
    private static ClientSettingsService _settingsService;
    private static readonly Dictionary<ParticleSystem, bool> _environmentSystems = new(MaxPoolSystems);
    private static readonly Dictionary<GameplayParticleKind, Gradient> _fadeGradients = new();
    private static readonly Dictionary<GameplayParticleCatalog.VisualForm, AnimationCurve> _sizeCurves = new();

    /// <summary>プレビューや検証で 1 回に発生させる、カタログ本来の粒子数を返します。</summary>
    public static int GetPreviewParticleCount(GameplayParticleKind kind)
        => GameplayParticleCatalog.TryGet(kind, out GameplayParticleCatalog.Style style) ? style.ParticleCount : 0;

    /// <summary>プレビューで粒子が読み取れる中間時点を返します。</summary>
    public static float GetPreviewSimulationTime(GameplayParticleKind kind)
        => GameplayParticleCatalog.TryGet(kind, out GameplayParticleCatalog.Style style)
            ? (style.MinLifetime + style.MaxLifetime) * .5f
            : 0f;

    /// <summary>
    /// 指定地点に表示専用の粒子を発生させます。カメラ、品質、距離、予算の条件を満たさない場合は false です。
    /// </summary>
    /// <param name="kind">表示する演出種別。</param>
    /// <param name="position">ワールド座標。</param>
    /// <param name="normal">演出を起こす面の法線。ゼロなら上方向を使用します。</param>
    /// <param name="scale">見た目の倍率。安全な範囲へ制限されます。</param>
    /// <returns>粒子を発生できたとき true。</returns>
    public static bool Emit(GameplayParticleKind kind, Vector3 position, Vector3 normal, float scale = 1f)
    {
#if UNITY_SERVER
        return false;
#else
        if (!GameplayParticleCatalog.TryGet(kind, out GameplayParticleCatalog.Style style)
            || !IsFinite(position) || !IsFinite(normal) || !IsFinite(scale)
            || scale <= 0f || Application.isBatchMode || !TryGetGameplayCamera(out Camera camera))
            return false;

        float qualityMultiplier = ResolveQualityMultiplier();
        if (qualityMultiplier <= 0f)
            return false;

        float distanceMultiplier = ResolveDistanceMultiplier(style, camera.transform.position, position);
        if (distanceMultiplier <= 0f)
            return false;

        if (EnsureMaterial() == null)
            return false;

        return EmitConfigured(kind, style, position, normal, scale, qualityMultiplier * distanceMultiplier);
#endif
    }

    /// <summary>
    /// 任意の ParticleSystem にこのカタログの見た目を適用します。
    /// エディタープレビューはこのメソッドを呼べるため、通常のカメラ・クライアント発生制限には依存しません。
    /// </summary>
    /// <param name="system">設定する ParticleSystem。</param>
    /// <param name="kind">適用する演出種別。</param>
    /// <param name="normal">ローカル上方向へ合わせる法線。</param>
    /// <param name="scale">見た目の倍率。</param>
    public static void ConfigureSystem(ParticleSystem system, GameplayParticleKind kind, Vector3 normal, float scale = 1f)
    {
        if (system == null || !GameplayParticleCatalog.TryGet(kind, out GameplayParticleCatalog.Style style))
            return;

        float safeScale = IsFinite(scale) && scale > 0f ? Mathf.Clamp(scale, .1f, 4f) : 1f;
        system.Stop(withChildren: true, ParticleSystemStopBehavior.StopEmittingAndClear);
        system.transform.rotation = Quaternion.FromToRotation(Vector3.up, NormalizeNormal(normal));

        ParticleSystem.MainModule main = system.main;
        main.loop = false;
        main.playOnAwake = false;
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        main.scalingMode = ParticleSystemScalingMode.Hierarchy;
        main.duration = style.MaxLifetime;
        main.startDelay = 0f;
        main.startLifetime = new ParticleSystem.MinMaxCurve(style.MinLifetime, style.MaxLifetime);
        main.startSpeed = new ParticleSystem.MinMaxCurve(style.MinSpeed * safeScale, style.MaxSpeed * safeScale);
        main.startSize3D = style.Form == GameplayParticleCatalog.VisualForm.Chip;
        main.startSize = new ParticleSystem.MinMaxCurve(style.MinSize * safeScale, style.MaxSize * safeScale);
        if (main.startSize3D)
        {
            main.startSizeX = new ParticleSystem.MinMaxCurve(style.MinSize * 1.8f * safeScale, style.MaxSize * 1.8f * safeScale);
            main.startSizeY = new ParticleSystem.MinMaxCurve(style.MinSize * .55f * safeScale, style.MaxSize * .55f * safeScale);
            main.startSizeZ = new ParticleSystem.MinMaxCurve(style.MinSize * .15f * safeScale, style.MaxSize * .15f * safeScale);
        }
        main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
        main.startColor = Color.white;
        main.gravityModifier = 0f;
        main.maxParticles = Mathf.Clamp(style.ParticleCount, 1, MaxLiveParticles);

        ParticleSystem.EmissionModule emission = system.emission;
        emission.enabled = true;
        emission.rateOverTime = 0f;
        emission.rateOverDistance = 0f;
        emission.SetBursts(System.Array.Empty<ParticleSystem.Burst>());

        ParticleSystem.ShapeModule shape = system.shape;
        shape.enabled = true;
        shape.shapeType = style.Shape;
        shape.radius = style.Radius * safeScale;
        shape.radiusThickness = .24f;
        shape.angle = style.Angle;
        shape.arc = 360f;
        shape.rotation = new Vector3(-90f, 0f, 0f);
        shape.randomDirectionAmount = .18f;
        shape.sphericalDirectionAmount = 0f;
        shape.alignToDirection = false;

        ParticleSystem.VelocityOverLifetimeModule velocity = system.velocityOverLifetime;
        velocity.enabled = true;
        velocity.space = ParticleSystemSimulationSpace.Local;
        velocity.x = new ParticleSystem.MinMaxCurve(-style.Spread * safeScale, style.Spread * safeScale);
        velocity.y = new ParticleSystem.MinMaxCurve(style.VerticalMin * safeScale, style.VerticalMax * safeScale);
        velocity.z = new ParticleSystem.MinMaxCurve(-style.Spread * safeScale, style.Spread * safeScale);

        ParticleSystem.ColorOverLifetimeModule colorOverLifetime = system.colorOverLifetime;
        colorOverLifetime.enabled = true;
        colorOverLifetime.color = new ParticleSystem.MinMaxGradient(GetFadeGradient(kind, style));

        ParticleSystem.SizeOverLifetimeModule sizeOverLifetime = system.sizeOverLifetime;
        sizeOverLifetime.enabled = true;
        sizeOverLifetime.size = new ParticleSystem.MinMaxCurve(1f, GetSizeCurve(style.Form));

        ParticleSystem.NoiseModule noise = system.noise;
        noise.enabled = false;
        ParticleSystem.CollisionModule collision = system.collision;
        collision.enabled = false;
        ParticleSystem.TriggerModule trigger = system.trigger;
        trigger.enabled = false;
        ParticleSystem.TextureSheetAnimationModule textureSheetAnimation = system.textureSheetAnimation;
        textureSheetAnimation.enabled = false;
        ParticleSystem.LightsModule lights = system.lights;
        lights.enabled = false;
        ParticleSystem.TrailModule trails = system.trails;
        trails.enabled = false;
        ParticleSystem.RotationOverLifetimeModule rotationOverLifetime = system.rotationOverLifetime;
        rotationOverLifetime.enabled = style.Form == GameplayParticleCatalog.VisualForm.Chip;
        rotationOverLifetime.separateAxes = false;
        rotationOverLifetime.z = new ParticleSystem.MinMaxCurve(-2.4f, 2.4f);
        ParticleSystem.LimitVelocityOverLifetimeModule limitVelocity = system.limitVelocityOverLifetime;
        limitVelocity.enabled = false;
        ParticleSystem.ForceOverLifetimeModule force = system.forceOverLifetime;
        force.enabled = false;
        ParticleSystem.ExternalForcesModule externalForces = system.externalForces;
        externalForces.enabled = false;
        ParticleSystem.SubEmittersModule subEmitters = system.subEmitters;
        subEmitters.enabled = false;

        ParticleSystemRenderer renderer = system.GetComponent<ParticleSystemRenderer>();
        bool isStretched = style.Form == GameplayParticleCatalog.VisualForm.Streak
            || style.Form == GameplayParticleCatalog.VisualForm.Spark
            || style.Form == GameplayParticleCatalog.VisualForm.Flame;
        renderer.renderMode = isStretched ? ParticleSystemRenderMode.Stretch : ParticleSystemRenderMode.Billboard;
        renderer.alignment = ParticleSystemRenderSpace.View;
        renderer.lengthScale = style.Form == GameplayParticleCatalog.VisualForm.Streak ? 2.15f : style.Form == GameplayParticleCatalog.VisualForm.Flame ? 1.15f : .70f;
        renderer.velocityScale = style.Form == GameplayParticleCatalog.VisualForm.Streak ? .35f : .12f;
        renderer.cameraVelocityScale = 0f;
        renderer.sortMode = ParticleSystemSortMode.OldestInFront;
        renderer.minParticleSize = 0f;
        renderer.maxParticleSize = .5f;
        renderer.sharedMaterial = EnsureMaterial();
    }

    /// <summary>
    /// プール内の全粒子と一時マテリアルを破棄します。シーン切替やテスト後の明示的な片付けに使用します。
    /// </summary>
    public static void ClearAll()
    {
        for (int index = _pool.Count - 1; index >= 0; index--)
        {
            ParticleSystem system = _pool[index];
            if (system != null)
                DestroyObject(system.gameObject);
        }

        _pool.Clear();
        _environmentSystems.Clear();
        if (_root != null)
            DestroyObject(_root);
        _root = null;

        if (_material != null)
            DestroyObject(_material);
        _material = null;
        _budgetFrame = -1;
        _particlesEmittedThisFrame = 0;
        _cameraCacheFrame = -1;
        _cachedCamera = null;
        _cachedClient = null;
        _missingMaterialWarningIssued = false;
    }

    // テストは公開 API を増やさず、実際に使う生成経路の上限だけを検証する。
    internal static int PrewarmForTests(int desiredSystemCount)
    {
        EnsurePoolRoot();
        int targetCount = Mathf.Clamp(desiredSystemCount, 0, MaxPoolSystems);
        while (_pool.Count < targetCount && CreatePoolSystem() != null)
        {
        }

        return _pool.Count;
    }

    internal static IReadOnlyList<ParticleSystem> PoolForTests => _pool;
    internal static int MaxPoolSystemsForTests => MaxPoolSystems;
    internal static int MaxLiveParticlesForTests => MaxLiveParticles;
    internal static int MaxParticlesPerFrameForTests => MaxParticlesPerFrame;
    internal static int FadeGradientCacheCountForTests => _fadeGradients.Count;
    internal static int SizeCurveCacheCountForTests => _sizeCurves.Count;

    internal static void ClearStyleCachesForTests()
    {
        _fadeGradients.Clear();
        _sizeCurves.Clear();
    }

    // カメラや接続初期化に依存しない EditMode でも、実際の Emit・予算・プール経路を確認するための内部入口。
    internal static bool EmitForTests(GameplayParticleKind kind, Vector3 position, Vector3 normal, float scale = 1f)
    {
        if (!GameplayParticleCatalog.TryGet(kind, out GameplayParticleCatalog.Style style)
            || !IsFinite(position) || !IsFinite(normal) || !IsFinite(scale) || scale <= 0f || EnsureMaterial() == null)
            return false;

        EnsureSettingsSubscription();
        return EmitConfigured(kind, style, position, normal, scale, 1f);
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        if (_sceneSubscribed)
        {
            SceneManager.activeSceneChanged -= OnActiveSceneChanged;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
        }
        if (_settingsService != null)
            _settingsService.SettingsChanged -= OnSettingsChanged;
        _settingsService = null;
        _sceneSubscribed = false;
        ClearAll();
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Bootstrap()
    {
#if !UNITY_SERVER
        if (!Application.isBatchMode)
            EnsureSceneSubscription();
#endif
    }

    private static void EnsureSceneSubscription()
    {
        if (_sceneSubscribed)
            return;

        SceneManager.activeSceneChanged += OnActiveSceneChanged;
        SceneManager.sceneUnloaded += OnSceneUnloaded;
        _sceneSubscribed = true;
    }

    private static void OnActiveSceneChanged(Scene previous, Scene next)
    {
        // 旧座標系や旧カメラの近傍に残る演出を、ゾーン・画面切替へ持ち込まない。
        ClearAll();
    }

    private static void OnSceneUnloaded(Scene unloadedScene)
    {
        // additive scene だけを閉じた場合にも、その座標に残った演出を回収する。
        ClearAll();
    }

    private static bool TryGetGameplayCamera(out Camera camera)
    {
        int frame = Time.frameCount;
        bool refreshRequired = _cameraCacheFrame < 0 || frame - _cameraCacheFrame >= CameraCacheRefreshFrames
            || (_cachedCamera != null && !_cachedCamera.isActiveAndEnabled)
            || (_cachedClient != null && !_cachedClient.isActiveAndEnabled);
        if (refreshRequired)
        {
            _cachedCamera = Camera.main;
            if (_cachedCamera == null)
                _cachedCamera = Object.FindFirstObjectByType<Camera>();
            _cachedClient = Object.FindFirstObjectByType<Client>();
            _cameraCacheFrame = frame;
        }

        camera = _cachedCamera;
        if (camera == null || !camera.isActiveAndEnabled || !camera.gameObject.activeInHierarchy)
            return false;
        return _cachedClient != null && _cachedClient.isActiveAndEnabled && _cachedClient.gameObject.activeInHierarchy;
    }

    private static float ResolveQualityMultiplier()
    {
        EnsureSettingsSubscription();
        ClientSettingsService service = _settingsService;
        if (service != null)
        {
            service.EnsureLoaded();
            int setting = Mathf.RoundToInt(service.Settings.GetValue(ClientSettingId.ParticleQuality));
            return setting <= 0 ? 0f : setting == 1 ? .55f : 1f;
        }

        if (PlayerPrefs.HasKey(ParticleQualityPreferenceKey))
        {
            int preference = PlayerPrefs.GetInt(ParticleQualityPreferenceKey);
            if (preference <= 0)
                return 0f;
            return preference == 1 ? .55f : 1f;
        }

        int qualityLevel = QualitySettings.GetQualityLevel();
        return qualityLevel <= 0 ? .55f : 1f;
    }

    private static void EnsureSettingsSubscription()
    {
        ClientSettingsService currentService = ClientSettingsService.Instance;
        if (_settingsService == currentService)
            return;

        if (_settingsService != null)
            _settingsService.SettingsChanged -= OnSettingsChanged;
        _settingsService = currentService;
        if (_settingsService != null)
            _settingsService.SettingsChanged += OnSettingsChanged;
    }

    private static void OnSettingsChanged()
    {
        if (_settingsService == null)
            return;

        _settingsService.EnsureLoaded();
        if (Mathf.RoundToInt(_settingsService.Settings.GetValue(ClientSettingId.ParticleQuality)) <= 0)
        {
            // 設定画面でオフを選んだ直後から、すでに生きている粒子も表示し続けない。
            ClearAll();
        }
    }

    private static float ResolveDistanceMultiplier(GameplayParticleCatalog.Style style, Vector3 cameraPosition, Vector3 position)
    {
        float maximumDistance = style.IsEnvironment ? EnvironmentDistance : FarDistance;
        float distance = Vector3.Distance(cameraPosition, position);
        if (distance > maximumDistance)
            return 0f;

        return distance <= NearDistance ? 1f : .60f;
    }

    private static void ResetFrameBudgetIfNeeded()
    {
        if (_budgetFrame == Time.frameCount)
            return;

        _budgetFrame = Time.frameCount;
        _particlesEmittedThisFrame = 0;
    }

    private static int CountLiveParticles()
    {
        int total = 0;
        for (int index = 0; index < _pool.Count; index++)
        {
            ParticleSystem system = _pool[index];
            if (system != null)
                total += system.particleCount;
        }

        return total;
    }

    private static bool EmitConfigured(GameplayParticleKind kind, GameplayParticleCatalog.Style style, Vector3 position, Vector3 normal, float scale, float densityMultiplier)
    {
        int particleCount = Mathf.Max(1, Mathf.FloorToInt(style.ParticleCount * densityMultiplier));
        ResetFrameBudgetIfNeeded();
        if (_particlesEmittedThisFrame + particleCount > MaxParticlesPerFrame)
            return false;

        int liveParticleCount = CountLiveParticles();
        ParticleSystem system = AcquireSystem(style.IsEnvironment);
        if (system == null)
            return false;

        // 再利用する 1 系統の残粒子は先に除外するため、全体上限を越えて画面を埋めない。
        liveParticleCount -= system.particleCount;
        if (liveParticleCount + particleCount > MaxLiveParticles)
            return false;

        ConfigureSystem(system, kind, normal, scale);
        system.transform.SetPositionAndRotation(position, Quaternion.FromToRotation(Vector3.up, NormalizeNormal(normal)));
        system.gameObject.SetActive(true);
        system.Emit(particleCount);
        system.Play(withChildren: false);
        _environmentSystems[system] = style.IsEnvironment;
        _particlesEmittedThisFrame += particleCount;
        return true;
    }

    private static ParticleSystem AcquireSystem(bool isEnvironment)
    {
        EnsureSceneSubscription();
        EnsurePoolRoot();

        ParticleSystem selected = null;
        ParticleSystem selectedEnvironment = null;
        int fewestParticles = int.MaxValue;
        for (int index = 0; index < _pool.Count; index++)
        {
            ParticleSystem candidate = _pool[index];
            if (candidate == null)
                continue;

            int particleCount = candidate.particleCount;
            if (particleCount == 0)
                return candidate;
            if (particleCount < fewestParticles)
            {
                selected = candidate;
                fewestParticles = particleCount;
            }
            if (_environmentSystems.TryGetValue(candidate, out bool candidateIsEnvironment) && candidateIsEnvironment
                && (selectedEnvironment == null || particleCount < selectedEnvironment.particleCount))
                selectedEnvironment = candidate;
        }

        if (_pool.Count < MaxPoolSystems)
            return CreatePoolSystem();
        return isEnvironment ? null : selectedEnvironment ?? selected;
    }

    private static void EnsurePoolRoot()
    {
        if (_root != null)
            return;

        _root = new GameObject("GameplayParticleRuntime")
        {
            hideFlags = HideFlags.DontSave,
        };
        if (Application.isPlaying)
            Object.DontDestroyOnLoad(_root);
    }

    private static ParticleSystem CreatePoolSystem()
    {
        if (_pool.Count >= MaxPoolSystems)
            return null;

        EnsurePoolRoot();
        GameObject particleObject = new($"GameplayParticle_{_pool.Count + 1:D2}");
        particleObject.transform.SetParent(_root.transform, worldPositionStays: false);
        particleObject.hideFlags = HideFlags.DontSave;
        ParticleSystem system = particleObject.AddComponent<ParticleSystem>();
        particleObject.SetActive(false);
        _pool.Add(system);
        return system;
    }

    private static Material EnsureMaterial()
    {
        if (_material != null)
            return _material;

        Shader shader = Resources.Load<Shader>(ShaderResourcePath);
        if (shader == null || !shader.isSupported)
        {
            if (!_missingMaterialWarningIssued)
            {
                Debug.LogWarning("[GameplayParticleRuntime] GameplayParticles/GameplayParticleSoftDisc をロードできないため、粒子演出を表示しません。");
                _missingMaterialWarningIssued = true;
            }
            return null;
        }

        _material = new Material(shader)
        {
            name = "GameplayParticleRuntimeMaterial",
            hideFlags = HideFlags.DontSave,
        };
        return _material;
    }

    private static Gradient GetFadeGradient(GameplayParticleKind kind, GameplayParticleCatalog.Style style)
    {
        if (_fadeGradients.TryGetValue(kind, out Gradient gradient))
            return gradient;

        gradient = CreateFadeGradient(style.StartColor, style.EndColor);
        _fadeGradients.Add(kind, gradient);
        return gradient;
    }

    private static Gradient CreateFadeGradient(Color startColor, Color endColor)
    {
        var gradient = new Gradient();
        gradient.SetKeys(
            new[] { new GradientColorKey(startColor, 0f), new GradientColorKey(endColor, 1f) },
            new[] { new GradientAlphaKey(startColor.a, 0f), new GradientAlphaKey(0f, 1f) });
        return gradient;
    }

    private static AnimationCurve GetSizeCurve(GameplayParticleCatalog.VisualForm form)
    {
        if (_sizeCurves.TryGetValue(form, out AnimationCurve curve))
            return curve;

        curve = CreateSizeCurve(form);
        _sizeCurves.Add(form, curve);
        return curve;
    }

    private static AnimationCurve CreateSizeCurve(GameplayParticleCatalog.VisualForm form)
    {
        if (form == GameplayParticleCatalog.VisualForm.Puff)
        {
            return new AnimationCurve(new Keyframe(0f, .42f), new Keyframe(.36f, 1.08f), new Keyframe(.76f, .92f), new Keyframe(1f, .42f));
        }

        if (form == GameplayParticleCatalog.VisualForm.Spark || form == GameplayParticleCatalog.VisualForm.Streak)
        {
            return new AnimationCurve(new Keyframe(0f, .22f), new Keyframe(.12f, 1f), new Keyframe(.54f, .62f), new Keyframe(1f, .02f));
        }

        // 発生直後だけ少し伸ばし、寿命末尾で縮小することで大量表示でも輪郭を控えめにする。
        return new AnimationCurve(
            new Keyframe(0f, .55f),
            new Keyframe(.18f, 1f),
            new Keyframe(.72f, .72f),
            new Keyframe(1f, .08f));
    }

    private static Vector3 NormalizeNormal(Vector3 normal)
    {
        if (!IsFinite(normal) || normal.sqrMagnitude < .0001f)
            return Vector3.up;
        return normal.normalized;
    }

    private static bool IsFinite(Vector3 value)
        => IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);

    private static bool IsFinite(float value)
        => !float.IsNaN(value) && !float.IsInfinity(value);

    private static void DestroyObject(Object target)
    {
        if (target == null)
            return;

        if (Application.isPlaying)
            Object.Destroy(target);
        else
            Object.DestroyImmediate(target);
    }
}
