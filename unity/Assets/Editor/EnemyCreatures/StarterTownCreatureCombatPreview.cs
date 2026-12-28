using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;

/// <summary>
/// StarterTown を単体 Play したときだけ、作成済みの敵 prefab で近接戦闘を確認する Editor 専用 harness。
/// Client / Server の戦闘経路、敵スポナー、報酬、永続化には参加しない。
/// </summary>
[InitializeOnLoad]
public static class StarterTownCreatureCombatPreview
{
    private const string SceneName = "StarterTown";
    private const int BootstrapAttempts = 24;
    private static int _remainingAttempts;

    static StarterTownCreatureCombatPreview()
    {
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
    }

    private static void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        if (state == PlayModeStateChange.EnteredPlayMode)
        {
            _remainingAttempts = BootstrapAttempts;
            EditorApplication.delayCall += QueueBootstrap;
        }
        else if (state == PlayModeStateChange.EnteredEditMode)
        {
            _remainingAttempts = 0;
        }
    }

    /// <summary>Play 開始直後の preview player 作成順に依存しないよう、次の editor tick へ遅延する。</summary>
    private static void QueueBootstrap()
    {
        TryBootstrapAfterPlayer();
    }

    /// <summary>Play 開始直後の preview player 作成順に依存しないよう、次の editor tick へ遅延する。</summary>
    public static bool TryBootstrapAfterPlayer()
    {
        if (!EditorApplication.isPlaying || SceneManager.GetActiveScene().name != SceneName)
            return false;

        // 本物のネットワーク経路へローカル AI が混ざるのを防ぐ。
        if (UnityEngine.Object.FindFirstObjectByType<Client>() != null ||
            UnityEngine.Object.FindFirstObjectByType<Server>() != null)
            return false;

        if (UnityEngine.Object.FindFirstObjectByType<StarterTownCreatureCombatPreviewRuntime>() != null)
            return true;

        OfflineDebugPlayerController player = UnityEngine.Object.FindFirstObjectByType<OfflineDebugPlayerController>();
        if (player != null && StarterTownCreatureCombatPreviewRuntime.TryCreate(player.gameObject))
            return true;

        if (--_remainingAttempts > 0)
            EditorApplication.delayCall += QueueBootstrap;
        return false;
    }
}

/// <summary>Runtime instance only. Play 停止時に Unity が破棄するため、Scene を変更しない。</summary>
[DisallowMultipleComponent]
public sealed class StarterTownCreatureCombatPreviewRuntime : MonoBehaviour
{
    private const string RootName = "StarterTown Creature Combat Preview (EDITOR ONLY)";
    private const float PlayerMaxHealth = 100f;
    private const int PlayerAttackDamage = 20;
    private const float PlayerAttackRange = 3f;
    private const float PlayerAttackCooldownSeconds = .52f;
    private const float PlayerRespawnSeconds = 3f;
    private const float AiTickSeconds = .10f;
    private const float ActiveDistance = 38f;
    private const float GroundSnapDistance = 8f;
    private const int MaxPreviewParticleSystems = 12;
    private const int MaxPreviewParticlesPerFrame = 120;
    private const string ParticleQualityPreferenceKey = "Client.Settings.ParticleQuality";

    private readonly List<Creature> _creatures = new();
    private readonly List<PreviewParticle> _previewParticles = new();
    private OfflineDebugPlayerController _playerController;
    private PlayerMovement _playerMovement;
    private EntityHealth _playerHealth;
    private PlayerActionAnimationPresenter _playerAnimation;
    private Vector3 _playerSpawn;
    private string _hudSummary = string.Empty;
    private string _hudTarget = string.Empty;
    private float _nextPlayerAttackAt;
    private float _nextAiTickAt;
    private float _playerRespawnAt = float.PositiveInfinity;
    private float _validationNow;
    private int _acceptedPlayerAttacks;
    private int _acceptedEnemyAttacks;
    private int _previewParticleBudgetFrame = -1;
    private int _previewParticlesEmittedThisFrame;

    [Serializable]
    private sealed class ValidationSnapshot
    {
        public string scene;
        public bool networkWasAbsent;
        public int creatureCount;
        public int livingCreatures;
        public int playerHealth;
        public int playerMaxHealth;
        public bool playerDead;
        public int acceptedPlayerAttacks;
        public int acceptedEnemyAttacks;
    }

    private sealed class Creature
    {
        public GameObject Object;
        public EnemyDefinition Definition;
        public EntityHealth Health;
        public PlayerMovement Movement;
        public EnemyCreaturePresentation Presentation;
        public Vector3 Spawn;
        public float NextAttackAt;
        public float WindupReleaseAt = float.PositiveInfinity;
        public float RespawnAt = float.PositiveInfinity;
        public bool Aggro;
        public bool WindingUp;
        public bool Returning;
        public Collider[] Colliders;
        public bool[] ColliderEnabled;
    }

    private sealed class PreviewParticle
    {
        public ParticleSystem System;
        public float DestroyAt;
    }

    /// <summary>現在の Play preview。Editor の検証 eval から取得できる。</summary>
    public static StarterTownCreatureCombatPreviewRuntime Active { get; private set; }

    /// <summary>生成済みの敵数。</summary>
    public int CreatureCount => _creatures.Count;

    /// <summary>既存の入力経路を通さず、同じ近接攻撃判定を直接検証する入口。</summary>
    public bool TryPerformPlayerAttack() => TryPerformPlayerAttack(Time.unscaledTime);

    /// <summary>AI / respawn を明示的に進める検証入口。負値は無視する。</summary>
    public void AdvanceForValidation(float unscaledDeltaSeconds)
    {
        if (!float.IsFinite(unscaledDeltaSeconds) || unscaledDeltaSeconds < 0f || !isActiveAndEnabled)
            return;
        _validationNow = Mathf.Max(_validationNow, Time.unscaledTime) + unscaledDeltaSeconds;
        Advance(_validationNow);
    }

    /// <summary>Play 中の確認結果を JSON 文字列として返す。ファイルへは書き込まない。</summary>
    public string CreateValidationJson()
    {
        int living = 0;
        foreach (Creature creature in _creatures)
        {
            if (creature?.Health != null && !creature.Health.IsDead)
                living++;
        }

        return JsonUtility.ToJson(new ValidationSnapshot
        {
            scene = SceneManager.GetActiveScene().name,
            networkWasAbsent = UnityEngine.Object.FindFirstObjectByType<Client>() == null &&
                               UnityEngine.Object.FindFirstObjectByType<Server>() == null,
            creatureCount = _creatures.Count,
            livingCreatures = living,
            playerHealth = _playerHealth != null ? _playerHealth.CurrentHealth : 0,
            playerMaxHealth = _playerHealth != null ? _playerHealth.MaxHealth : 0,
            playerDead = _playerHealth == null || _playerHealth.IsDead,
            acceptedPlayerAttacks = _acceptedPlayerAttacks,
            acceptedEnemyAttacks = _acceptedEnemyAttacks,
        }, true);
    }

    internal static bool TryCreate(GameObject player)
    {
        if (player == null || Active != null || UnityEngine.Object.FindFirstObjectByType<Client>() != null ||
            UnityEngine.Object.FindFirstObjectByType<Server>() != null)
            return false;

        var root = new GameObject(RootName);
        DontDestroyOnLoad(root);
        var runtime = root.AddComponent<StarterTownCreatureCombatPreviewRuntime>();
        if (!runtime.Initialize(player))
        {
            UnityEngine.Object.Destroy(root);
            return false;
        }

        Active = runtime;
        return true;
    }

    private bool Initialize(GameObject player)
    {
        _playerController = player.GetComponent<OfflineDebugPlayerController>();
        _playerMovement = player.GetComponent<PlayerMovement>();
        if (_playerController == null || _playerMovement == null)
            return false;

        _playerSpawn = player.transform.position;
        _playerHealth = EntityHealth.Ensure(player);
        _playerHealth.Initialize(Mathf.RoundToInt(PlayerMaxHealth));
        CombatIdentity.Ensure(player, CombatFaction.Player).SetFaction(CombatFaction.Player);
        _playerHealth.Died += OnPlayerDied;
        _playerAnimation = PlayerActionAnimationPresenter.Ensure(player);
        _validationNow = Time.unscaledTime;

        BuildHud();
        SpawnCreatures();
        if (_creatures.Count == 0)
        {
            Debug.LogWarning("[StarterTownCreatureCombatPreview] Enemy prefab assets were not found. Run the Enemy Creature builder, then enter Play again.");
            return false;
        }

        return true;
    }

    private void OnDestroy()
    {
        if (_playerHealth != null)
            _playerHealth.Died -= OnPlayerDied;
        // 生成物は preview だけが所有する。Client/Server 出現・scene 切替時にも残さない。
        foreach (Creature creature in _creatures)
            if (creature?.Object != null)
                Destroy(creature.Object);
        _creatures.Clear();
        ClearPreviewParticles();
        if (Active == this)
            Active = null;
    }

    private void Update()
    {
        if (SceneManager.GetActiveScene().name != "StarterTown" ||
            UnityEngine.Object.FindFirstObjectByType<Client>() != null ||
            UnityEngine.Object.FindFirstObjectByType<Server>() != null)
        {
            Destroy(gameObject);
            return;
        }

        PrunePreviewParticles();
        if (ResolvePreviewParticleQuality() <= 0f)
            ClearPreviewParticles();

        if (HudInputGate.IsModalOpen || HudInputGate.IsComposingText)
        {
            Advance(Time.unscaledTime);
            return;
        }

        if (Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame && _playerHealth != null && _playerHealth.IsDead)
            RespawnPlayer();

        // HUD がカーソルを要求しているときやロックされていないときは、UI クリックを攻撃にしない。
        if (!HudInputGate.WantsPointer && Cursor.lockState == CursorLockMode.Locked &&
            Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame)
            TryPerformPlayerAttack(Time.unscaledTime);

        Advance(Time.unscaledTime);
    }

    private void Advance(float now)
    {
        if (_playerHealth == null || UnityEngine.Object.FindFirstObjectByType<Client>() != null ||
            UnityEngine.Object.FindFirstObjectByType<Server>() != null)
            return;
        _validationNow = Mathf.Max(_validationNow, now);
        now = _validationNow;

        if (_playerHealth.IsDead && now >= _playerRespawnAt)
            RespawnPlayer();

        if (now >= _nextAiTickAt)
        {
            _nextAiTickAt = now + AiTickSeconds;
            foreach (Creature creature in _creatures)
                TickCreature(creature, now);
        }

        RefreshHud();
    }

    private void SpawnCreatures()
    {
        EnemyFieldLayout layout = AssetDatabase.LoadAssetAtPath<EnemyFieldLayout>(
            "Assets/_Shared/EnemyCreatures/StarterTownEnemyFieldLayout.asset");
        if (layout == null)
            return;

        foreach (EnemyFieldLayout.SpawnerPlacement placement in layout.Placements)
        {
            if (placement == null)
                continue;
            EnemyDefinition definition = placement.definition;
            string prefabName = definition != null && definition.PrefabKey.StartsWith("Entity/", StringComparison.Ordinal)
                ? definition.PrefabKey.Substring("Entity/".Length) : string.Empty;
            GameObject prefab = string.IsNullOrEmpty(prefabName) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(
                $"Assets/_Shared/EnemyCreatures/Prefabs/{prefabName}.prefab");
            if (prefab == null || definition == null)
                continue;

            int count = Mathf.Max(0, placement.maxAlive);
            for (int index = 0; index < count; index++)
            {
                Vector3 position = placement.position + SpawnOffset(index, count, placement.spawnRadius);
                GameObject spawned = Instantiate(prefab, position, Quaternion.identity);
                spawned.name = $"Preview {definition.DisplayName} {index + 1}";
                if (!spawned.TryGetComponent(out PlayerMovement movement) ||
                    !spawned.TryGetComponent(out EntityHealth health) ||
                    !spawned.TryGetComponent(out EnemyCreaturePresentation presentation))
                {
                    Destroy(spawned);
                    Debug.LogError($"[StarterTownCreatureCombatPreview] '{prefabName}' is missing a required preview component.");
                    continue;
                }

                CombatIdentity.Ensure(spawned, CombatFaction.Enemy).SetFaction(CombatFaction.Enemy);
                health.Initialize(definition.MaxHealth);
                movement.SetMoveSpeed(definition.MoveSpeed);
                movement.SnapToGround(GroundSnapDistance);

                var creature = new Creature
                {
                    Object = spawned,
                    Definition = definition,
                    Health = health,
                    Movement = movement,
                    Presentation = presentation,
                    Spawn = spawned.transform.position,
                    Colliders = spawned.GetComponentsInChildren<Collider>(includeInactive: true),
                };
                creature.ColliderEnabled = creature.Colliders.Select(c => c != null && c.enabled).ToArray();
                health.Died += (_, _) => OnCreatureDied(creature);
                _creatures.Add(creature);
            }
        }
    }

    private static Vector3 SpawnOffset(int index, int count, float spawnRadius)
    {
        if (count <= 1)
            return Vector3.zero;

        float angle = index * Mathf.PI * 2f / count + .35f;
        float radius = Mathf.Clamp(spawnRadius, 0f, 20f) * .55f;
        return new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * radius;
    }

    private bool TryPerformPlayerAttack(float now)
    {
        _validationNow = Mathf.Max(_validationNow, now);
        if (_playerHealth == null || _playerHealth.IsDead || now < _nextPlayerAttackAt)
            return false;

        Creature target = FindClosestAttackableCreature();
        if (target == null)
            return false;

        _nextPlayerAttackAt = now + PlayerAttackCooldownSeconds;
        _acceptedPlayerAttacks++;
        Vector3 direction = target.Object.transform.position - _playerHealth.transform.position;
        _playerAnimation?.Play(NetworkPackets.Combat.CombatActionKind.Attack, direction);
        GameplayAudioEmitter.Ensure(_playerHealth.gameObject)?.BeginAcceptedAttack(_playerAnimation);
        EmitPreviewParticle(GameplayParticleKind.Slash,
            _playerHealth.transform.position + Vector3.up * 1.05f + direction.normalized * .7f, direction);

        target.Aggro = true;
        if (target.Health.ApplyDamage(PlayerAttackDamage, attackerEntityId: -100, CombatFaction.Player))
        {
            target.Presentation.PlayConfirmedDamage();
            EmitPreviewParticle(GameplayParticleKind.Hit,
                target.Object.transform.position + Vector3.up * .9f, -direction);
        }
        return true;
    }

    private Creature FindClosestAttackableCreature()
    {
        Creature closest = null;
        float closestSqr = PlayerAttackRange * PlayerAttackRange;
        Vector3 playerPosition = _playerHealth.transform.position;
        foreach (Creature creature in _creatures)
        {
            if (creature?.Object == null || creature.Health == null || creature.Health.IsDead)
                continue;
            float distanceSqr = PlanarDistanceSqr(playerPosition, creature.Object.transform.position);
            if (distanceSqr > closestSqr || !HasClearPath(_playerHealth.transform, creature.Object.transform))
                continue;
            closest = creature;
            closestSqr = distanceSqr;
        }
        return closest;
    }

    private void TickCreature(Creature creature, float now)
    {
        if (creature?.Object == null || creature.Health == null || creature.Definition == null)
            return;

        if (creature.Health.IsDead)
        {
            if (now >= creature.RespawnAt)
                RespawnCreature(creature);
            return;
        }

        if (_playerHealth.IsDead || PlanarDistanceSqr(_playerHealth.transform.position, creature.Object.transform.position) >
            ActiveDistance * ActiveDistance)
        {
            BeginReturn(creature);
            ContinueReturn(creature);
            return;
        }

        float distance = Mathf.Sqrt(PlanarDistanceSqr(_playerHealth.transform.position, creature.Object.transform.position));
        if (distance <= creature.Definition.DetectionRadius && HasClearPath(creature.Object.transform, _playerHealth.transform))
        {
            creature.Aggro = true;
            creature.Returning = false;
        }
        if (!creature.Aggro)
        {
            ContinueReturn(creature);
            return;
        }

        if (distance > creature.Definition.DeaggroRadius ||
            Mathf.Sqrt(PlanarDistanceSqr(creature.Spawn, creature.Object.transform.position)) > creature.Definition.LeashRadius)
        {
            BeginReturn(creature);
            ContinueReturn(creature);
            return;
        }

        if (creature.WindingUp)
        {
            if (now < creature.WindupReleaseAt)
                return;
            creature.WindingUp = false;
            creature.WindupReleaseAt = float.PositiveInfinity;
            if (CanEnemyHitPlayer(creature))
                ApplyEnemyAttack(creature, now);
            return;
        }

        if (distance > creature.Definition.AttackRange)
        {
            MoveCreature(creature, _playerHealth.transform.position, creature.Definition.ChaseSpeedMultiplier);
            return;
        }

        FaceCreature(creature, _playerHealth.transform.position);
        if (now >= creature.NextAttackAt)
        {
            creature.NextAttackAt = now + Mathf.Max(.1f, creature.Definition.AttackCooldownSec);
            creature.WindupReleaseAt = now + creature.Definition.AttackWindupSec;
            creature.WindingUp = true;
            creature.Presentation.PlayAcceptedAttack();
        }
    }

    private static void BeginReturn(Creature creature)
    {
        creature.Aggro = false;
        creature.WindingUp = false;
        creature.WindupReleaseAt = float.PositiveInfinity;
        creature.Returning = true;
    }

    private void ContinueReturn(Creature creature)
    {
        if (!creature.Returning)
            return;
        if (PlanarDistanceSqr(creature.Object.transform.position, creature.Spawn) <=
            creature.Definition.ArrivalDistance * creature.Definition.ArrivalDistance)
        {
            creature.Returning = false;
            return;
        }
        MoveCreature(creature, creature.Spawn, speedMultiplier: 1f);
    }

    private void MoveCreature(Creature creature, Vector3 destination, float speedMultiplier)
    {
        if (creature.Movement == null)
            return;
        Vector3 direction = destination - creature.Object.transform.position;
        direction.y = 0f;
        if (direction.sqrMagnitude <= creature.Definition.ArrivalDistance * creature.Definition.ArrivalDistance)
            return;

        FaceCreature(creature, destination);
        // PlayerMovement の CapsuleCast/斜面処理を通すため、transform 追跡は使用しない。
        float movementScale = Mathf.Clamp(speedMultiplier, 0f, 3f);
        creature.Movement.SetMoveSpeed(creature.Definition.MoveSpeed * movementScale);
        creature.Movement.Move(direction.normalized.x, direction.normalized.z,
            jump: false, sprint: false, deltaTime: AiTickSeconds);
    }

    private void ApplyEnemyAttack(Creature creature, float now)
    {
        if (_playerHealth == null || _playerHealth.IsDead)
            return;
        if (!_playerHealth.ApplyDamage(creature.Definition.AttackDamage, attackerEntityId: -200, CombatFaction.Enemy))
            return;

        _acceptedEnemyAttacks++;
        GameplayAudioEmitter.Ensure(_playerHealth.gameObject)?.PlayConfirmedDamage();
        EmitPreviewParticle(GameplayParticleKind.Hit,
            _playerHealth.transform.position + Vector3.up * .9f,
            _playerHealth.transform.position - creature.Object.transform.position);
    }

    private void OnCreatureDied(Creature creature)
    {
        if (creature == null || creature.Object == null)
            return;
        creature.Aggro = false;
        creature.Returning = false;
        creature.WindingUp = false;
        creature.WindupReleaseAt = float.PositiveInfinity;
        creature.RespawnAt = _validationNow + Mathf.Max(1f, creature.Definition.RespawnDelaySec);
        SetCreatureCollidersEnabled(creature, false);
        creature.Presentation.PlayDeath();
        EmitPreviewParticle(GameplayParticleKind.Death,
            creature.Object.transform.position + Vector3.up * .8f, Vector3.up, 1.15f);
    }

    private void RespawnCreature(Creature creature)
    {
        SetCreatureCollidersEnabled(creature, true);
        creature.Object.transform.position = creature.Spawn;
        creature.Movement.Teleport(creature.Spawn);
        creature.Movement.SnapToGround(GroundSnapDistance);
        creature.Health.Initialize(creature.Definition.MaxHealth);
        creature.Presentation.Revive();
        creature.RespawnAt = float.PositiveInfinity;
        creature.NextAttackAt = _validationNow + .5f;
        creature.WindupReleaseAt = float.PositiveInfinity;
        creature.Aggro = false;
        creature.Returning = false;
        creature.WindingUp = false;
    }

    /// <summary>Server の MeleeEnemy と同じ、距離・正面角・遮蔽を release 時点で再確認する。</summary>
    private bool CanEnemyHitPlayer(Creature creature)
    {
        if (_playerHealth == null || _playerHealth.IsDead)
            return false;

        Vector3 offset = _playerHealth.transform.position - creature.Object.transform.position;
        offset.y = 0f;
        float reach = creature.Definition.AttackRange + .5f; // MeleeEnemy.RangeToleranceMeters
        if (offset.sqrMagnitude > reach * reach || !HasClearPath(creature.Object.transform, _playerHealth.transform))
            return false;
        if (offset.sqrMagnitude <= .0001f)
            return true;

        return Vector3.Angle(creature.Object.transform.forward, offset.normalized) <=
            Mathf.Clamp(creature.Definition.MeleeHalfAngleDeg, 0f, 180f);
    }

    private static void SetCreatureCollidersEnabled(Creature creature, bool restored)
    {
        if (creature?.Colliders == null)
            return;
        for (int index = 0; index < creature.Colliders.Length; index++)
        {
            Collider collider = creature.Colliders[index];
            if (collider != null)
                collider.enabled = restored && index < creature.ColliderEnabled.Length && creature.ColliderEnabled[index];
        }
    }

    /// <summary>
    /// offline preview 用の短命な particle instance。通常 runtime は Client を必要とするため、
    /// 同じ catalog 設定だけを再利用し、表示の成否を戦闘ロジックへ返さない。
    /// </summary>
    private bool EmitPreviewParticle(GameplayParticleKind kind, Vector3 position, Vector3 normal, float scale = 1f)
    {
        float quality = ResolvePreviewParticleQuality();
        if (quality <= 0f || !float.IsFinite(position.x) || !float.IsFinite(position.y) ||
            !float.IsFinite(position.z) || !float.IsFinite(normal.x) || !float.IsFinite(normal.y) ||
            !float.IsFinite(normal.z) || !float.IsFinite(scale) || scale <= 0f)
            return false;

        PrunePreviewParticles();
        if (_previewParticles.Count >= MaxPreviewParticleSystems)
            return false;

        if (_previewParticleBudgetFrame != Time.frameCount)
        {
            _previewParticleBudgetFrame = Time.frameCount;
            _previewParticlesEmittedThisFrame = 0;
        }

        int requested = Mathf.CeilToInt(GameplayParticleRuntime.GetPreviewParticleCount(kind) * quality);
        int particleCount = Mathf.Clamp(requested, 0, MaxPreviewParticlesPerFrame - _previewParticlesEmittedThisFrame);
        if (particleCount <= 0)
            return false;

        var particleObject = new GameObject($"Preview Particle {kind}");
        particleObject.transform.SetParent(transform, worldPositionStays: false);
        particleObject.transform.position = position;
        ParticleSystem system = particleObject.AddComponent<ParticleSystem>();
        GameplayParticleRuntime.ConfigureSystem(system, kind, normal, scale);
        system.Emit(particleCount);
        system.Play(withChildren: false);

        _previewParticlesEmittedThisFrame += particleCount;
        float lifetime = Mathf.Max(.35f, GameplayParticleRuntime.GetPreviewSimulationTime(kind) * 2f + .2f);
        _previewParticles.Add(new PreviewParticle { System = system, DestroyAt = Time.unscaledTime + lifetime });
        return true;
    }

    private float ResolvePreviewParticleQuality()
    {
        ClientSettingsService service = ClientSettingsService.Instance;
        if (service != null)
        {
            service.EnsureLoaded();
            int setting = Mathf.RoundToInt(service.Settings.GetValue(ClientSettingId.ParticleQuality));
            return setting <= 0 ? 0f : setting == 1 ? .55f : 1f;
        }

        if (!PlayerPrefs.HasKey(ParticleQualityPreferenceKey))
            return 1f;
        int preference = PlayerPrefs.GetInt(ParticleQualityPreferenceKey);
        return preference <= 0 ? 0f : preference == 1 ? .55f : 1f;
    }

    private void PrunePreviewParticles()
    {
        float now = Time.unscaledTime;
        for (int index = _previewParticles.Count - 1; index >= 0; index--)
        {
            PreviewParticle particle = _previewParticles[index];
            if (particle?.System != null && now < particle.DestroyAt)
                continue;
            if (particle?.System != null)
                Destroy(particle.System.gameObject);
            _previewParticles.RemoveAt(index);
        }
    }

    private void ClearPreviewParticles()
    {
        foreach (PreviewParticle particle in _previewParticles)
            if (particle?.System != null)
                Destroy(particle.System.gameObject);
        _previewParticles.Clear();
        _previewParticleBudgetFrame = -1;
        _previewParticlesEmittedThisFrame = 0;
    }

    private void OnPlayerDied(EntityHealth _, int __)
    {
        _playerController.enabled = false;
        _playerAnimation?.StopForDeath();
        _playerRespawnAt = _validationNow + PlayerRespawnSeconds;
    }

    private void RespawnPlayer()
    {
        if (_playerHealth == null)
            return;
        _playerMovement.Teleport(_playerSpawn);
        _playerMovement.SnapToGround(GroundSnapDistance);
        _playerHealth.Initialize(Mathf.RoundToInt(PlayerMaxHealth));
        _playerAnimation?.Revive();
        _playerController.enabled = true;
        _playerRespawnAt = float.PositiveInfinity;
    }

    private void BuildHud()
    {
        RefreshHud();
    }

    private void RefreshHud()
    {
        if (_playerHealth == null)
            return;

        int alive = _creatures.Count(c => c.Health != null && !c.Health.IsDead);
        _hudSummary = $"Player HP: {_playerHealth.CurrentHealth}/{_playerHealth.MaxHealth}  |  生存 {alive}/{_creatures.Count} 体";
        Creature target = FindClosestAttackableCreature();
        _hudTarget = target == null
            ? "敵: 範囲外"
            : $"{target.Definition.DisplayName} HP: {target.Health.CurrentHealth}/{target.Health.MaxHealth}";
    }

    private void OnGUI()
    {
        if (_playerHealth == null)
            return;

        var rect = new Rect(Screen.width - 376f, Screen.height - 116f, 360f, 100f);
        GUI.Box(rect, "StarterTown Combat Preview (Editor 専用)");
        GUI.Label(new Rect(rect.x + 12f, rect.y + 26f, rect.width - 24f, 20f), _hudSummary);
        GUI.Label(new Rect(rect.x + 12f, rect.y + 48f, rect.width - 24f, 20f), _hudTarget);
        GUI.Label(new Rect(rect.x + 12f, rect.y + 72f, rect.width - 24f, 20f), "LMB: 近接攻撃 / R: 復活");
    }

    private static bool HasClearPath(Transform source, Transform target)
    {
        if (source == null || target == null)
            return false;
        Vector3 start = source.position + Vector3.up * .8f;
        Vector3 end = target.position + Vector3.up * .8f;
        if (!Physics.Linecast(start, end, out RaycastHit hit, ~0, QueryTriggerInteraction.Ignore))
            return true;
        Transform hitTransform = hit.collider != null ? hit.collider.transform : null;
        return hitTransform != null && (hitTransform.IsChildOf(source) || hitTransform.IsChildOf(target));
    }

    private static float PlanarDistanceSqr(Vector3 from, Vector3 to)
    {
        float x = from.x - to.x;
        float z = from.z - to.z;
        return x * x + z * z;
    }

    private static void FaceCreature(Creature creature, Vector3 destination)
    {
        Vector3 direction = destination - creature.Object.transform.position;
        direction.y = 0f;
        if (direction.sqrMagnitude > .0001f)
            creature.Object.transform.rotation = Quaternion.RotateTowards(creature.Object.transform.rotation,
                Quaternion.LookRotation(direction.normalized, Vector3.up), 720f * AiTickSeconds);
    }
}
