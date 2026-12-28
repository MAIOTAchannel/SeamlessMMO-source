using LiteNetLib.Utils;
using NetworkPackets.Combat;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// サーバーが配信する HP・被弾・撃破の通知をクライアント側の表示状態へ反映するシステム。
///
/// クライアントは HP を自前で減算せず、受信した値をそのまま <see cref="EntityHealth"/> へ書き込む。
/// HP バーなどの見た目は本システムが保持する値を参照して別途実装する（ガント 41 番以降）。
/// </summary>
public class ClientCombatSystem : MonoBehaviour, INetworkPacketHandler
{
    private static readonly List<Collider> ImpactColliders = new();
    private readonly Dictionary<int, GuardianTelegraphTimeline> _guardianTelegraphs = new();
    private readonly Dictionary<int, EntityHealthSnapshot> _pendingHealth = new();
    private string _guardianBootLifecycleId = string.Empty;

    private readonly struct EntityHealthSnapshot
    {
        public EntityHealthSnapshot(int currentHealth, int maxHealth)
        {
            CurrentHealth = currentHealth;
            MaxHealth = maxHealth;
        }

        public int CurrentHealth { get; }
        public int MaxHealth { get; }
    }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    /// <summary>VS-10等のDevelopment受入で、timelineが実際に受理した予兆だけを読む通知。</summary>
    public readonly struct DevelopmentGuardianTelegraphObservation
    {
        public DevelopmentGuardianTelegraphObservation(int entityId, int spawnGeneration, long actionId,
            bool terminal, bool cancelled, bool accepted, float remainingSeconds)
        {
            EntityId = entityId;
            SpawnGeneration = spawnGeneration;
            ActionId = actionId;
            Terminal = terminal;
            Cancelled = cancelled;
            Accepted = accepted;
            RemainingSeconds = remainingSeconds;
        }

        public int EntityId { get; }
        public int SpawnGeneration { get; }
        public long ActionId { get; }
        public bool Terminal { get; }
        public bool Cancelled { get; }
        public bool Accepted { get; }
        public float RemainingSeconds { get; }
    }

    public event System.Action<DevelopmentGuardianTelegraphObservation> DevelopmentGuardianTelegraphObserved;

    /// <summary>通常の死亡通知処理が完了した後に受入ランナーへ確定entity/killerを公開する。</summary>
    public event System.Action<int, int> DevelopmentEntityDiedObserved;

    private void NotifyDevelopmentGuardianTelegraph(int entityId, int spawnGeneration, long actionId,
        bool terminal, bool cancelled, bool accepted, float remainingSeconds)
        => DevelopmentGuardianTelegraphObserved?.Invoke(new DevelopmentGuardianTelegraphObservation(
            entityId, spawnGeneration, actionId, terminal, cancelled, accepted, remainingSeconds));
#endif

    /// <summary>Gateway が確定した zone/transfer binding の切替時だけ timeline を破棄する。</summary>
    public void ResetGuardianTelegraphs(string bootLifecycleId)
    {
        if (string.IsNullOrWhiteSpace(bootLifecycleId))
            return;
        if (string.Equals(_guardianBootLifecycleId, bootLifecycleId, System.StringComparison.Ordinal))
            return;
        _guardianBootLifecycleId = bootLifecycleId;
        _guardianTelegraphs.Clear();
        _pendingHealth.Clear();
    }
    /// <summary>
    /// シーンロード後、Client が存在し ClientCombatSystem が未追加であれば Client の GameObject へ自己追加します。
    /// シーン編集を避けるための起動フック（ServerCombatSystem と同じ規約）。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || client.TradeProofEnabled || client.GetComponent<ClientCombatSystem>() != null)
            return;

        client.gameObject.AddComponent<ClientCombatSystem>();
    }

    /// <summary>
    /// ネットワーク初期化順に依存しないよう、可能な時点でクライアントへパケットハンドラーを登録します。
    /// </summary>
    private void Awake()
    {
        RegisterWithNetworkManager();
    }

    /// <summary>
    /// Awake 時に Client が未生成だった場合へ備え、シーン開始後に登録を再試行します。
    /// </summary>
    private void Start()
    {
        RegisterWithNetworkManager();
    }

    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Client>()?.AddPacketHandler(this);
    }

    /// <summary>
    /// HP 同期・被弾・撃破の通知を、それぞれの反映処理へ割り当てます。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<EntityHealthPacket>(OnEntityHealthReceived);
        processor.SubscribeReusable<EntityDamagedPacket>(OnEntityDamagedReceived);
        processor.SubscribeReusable<EntityDiedPacket>(OnEntityDiedReceived);
        processor.SubscribeReusable<CombatActionAcceptedPacket>(OnCombatActionAccepted);
        processor.SubscribeReusable<GuardianTelegraphStartPacket>(OnGuardianTelegraphStart);
        processor.SubscribeReusable<GuardianTelegraphReleasePacket>(OnGuardianTelegraphRelease);
        processor.SubscribeReusable<GuardianTelegraphCancelPacket>(OnGuardianTelegraphCancel);
        processor.SubscribeReusable<GuardianTelegraphSnapshotPacket>(OnGuardianTelegraphSnapshot);
    }

    /// <summary>
    /// 新規可視化時などに届く HP の現在値を、対象エンティティへ反映します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    private void OnEntityHealthReceived(EntityHealthPacket packet)
    {
        if (packet == null || packet.MaxHealth <= 0)
            return;

        EntityHealth health = ResolveHealth(packet.EntityId);
        if (health == null)
        {
            // Addressables spawn is asynchronous. 初期スナップショットを捨てると、
            // 生成直後に EntityHealth の既定値を表示してしまうため、登録までだけ保持する。
            _pendingHealth[packet.EntityId] = new EntityHealthSnapshot(packet.CurrentHealth, packet.MaxHealth);
            return;
        }

        bool wasDead = health != null && health.IsDead;
        health?.SetFromServer(packet.CurrentHealth, packet.MaxHealth);
        NotifyNameplateHealth(packet.EntityId, health);
        SyncLocalStatusHealth(packet.EntityId, packet.CurrentHealth, packet.MaxHealth);
        if (health != null && health.IsDead)
            NetworkEntityManager.GetEntity(packet.EntityId)?.GetComponent<PlayerActionAnimationPresenter>()?.StopForDeath();
        if (wasDead && health != null && !health.IsDead)
            NetworkEntityManager.GetEntity(packet.EntityId)?.GetComponent<PlayerActionAnimationPresenter>()?.Revive();
    }

    /// <summary>
    /// 被弾の通知を反映します。HP はサーバーが確定した残量をそのまま採用します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    private void OnEntityDamagedReceived(EntityDamagedPacket packet)
    {
        if (packet == null)
            return;

        FrostWorldOverlayPresenter.ShowDamageNumber(packet.EntityId, ResolveDamageNumberAmount(packet));
        if (packet.Amount > 0)
        {
            GameObject target = NetworkEntityManager.GetEntity(packet.EntityId);
            EnemyCreaturePresentation presentation = target?.GetComponent<EnemyCreaturePresentation>();
            if (presentation != null)
                presentation.PlayConfirmedDamage();
            else
                GameplayAudioEmitter.Ensure(target)?.PlayConfirmedDamage();
            GameObject attacker = NetworkEntityManager.GetEntity(packet.AttackerEntityId);
            if (TryResolveImpactSurface(target, attacker, out Vector3 position, out Vector3 normal))
                GameplayParticleRuntime.Emit(GameplayParticleKind.Hit, position, normal);
        }
        EntityHealth health = ResolveHealth(packet.EntityId);
        if (health == null)
        {
            if (_pendingHealth.TryGetValue(packet.EntityId, out EntityHealthSnapshot snapshot))
                _pendingHealth[packet.EntityId] = new EntityHealthSnapshot(packet.RemainingHealth, snapshot.MaxHealth);
            return;
        }

        health.SetFromServer(packet.RemainingHealth, health.MaxHealth);
        NotifyNameplateHealth(packet.EntityId, health);
        SyncLocalStatusHealth(packet.EntityId, health.CurrentHealth, health.MaxHealth);
        ThrottledLog.Info(
            packet.EntityId,
            $"[ClientCombatSystem] Damaged: entityId={packet.EntityId}, attacker={packet.AttackerEntityId}, amount={packet.Amount}, remaining={packet.RemainingHealth}");
    }

    /// <summary>サーバー受理済みアクションを全クライアントで同じ外見演出へ接続します。</summary>
    private void OnCombatActionAccepted(CombatActionAcceptedPacket packet)
    {
        GameObject entity = NetworkEntityManager.GetEntity(packet.EntityId);
        if (entity == null || !System.Enum.IsDefined(typeof(CombatActionKind), packet.ActionKind))
            return;

        CombatActionKind action = (CombatActionKind)packet.ActionKind;
        Vector3 direction = new(packet.DirX, packet.DirY, packet.DirZ);
        EnemyCreaturePresentation presentation = entity.GetComponent<EnemyCreaturePresentation>();
        if (presentation != null)
        {
            if (action == CombatActionKind.Attack)
                presentation.PlayAcceptedAttack(direction);
        }
        else
        {
            PlayerActionAnimationPresenter presenter = PlayerActionAnimationPresenter.Ensure(entity);
            presenter.Play(action, direction);
            GameplayAudioEmitter emitter = GameplayAudioEmitter.Ensure(entity);
            if (action == CombatActionKind.Attack)
            {
                emitter?.BeginAcceptedAttack(presenter);
            }
            else
            {
                emitter?.CancelPendingAttackSwing();
                if (action == CombatActionKind.Dodge)
                    emitter?.PlayDodge();
                else if (action == CombatActionKind.Guard)
                    emitter?.PlayGuard();
                else if (action == CombatActionKind.Heal)
                    emitter?.PlayHeal();
            }
        }

        if (action == CombatActionKind.Attack)
        {
            GameplayParticleEntityEmitter.ScheduleAttack(entity.transform, direction);
        }
        else
        {
            GameplayParticleEntityEmitter.CancelPendingAttack(entity.transform);
            if (action == CombatActionKind.Dodge && GameplayParticleEntityEmitter.TryResolveGround(entity.transform,
                    out Vector3 groundPosition, out Vector3 groundNormal, out bool water))
                GameplayParticleRuntime.Emit(water ? GameplayParticleKind.FootSplash : GameplayParticleKind.FootDust, groundPosition, groundNormal);
            else if (action != CombatActionKind.Dodge && TryResolveAcceptedActionParticle(action, entity.transform, direction,
                         out GameplayParticleKind particleKind, out Vector3 position, out Vector3 normal))
                GameplayParticleRuntime.Emit(particleKind, position, normal);
        }
    }

    private void OnGuardianTelegraphStart(GuardianTelegraphStartPacket packet)
    {
        if (!IsCurrentGuardianBinding(packet?.BootLifecycleId))
            return;
        GuardianTelegraphTimeline timeline = GetGuardianTimeline(packet.EntityId);
        bool accepted = timeline.ApplyStart(packet);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        NotifyDevelopmentGuardianTelegraph(packet.EntityId, packet.SpawnGeneration, packet.ActionId,
            terminal: false, cancelled: false, accepted: accepted, remainingSeconds: packet.RemainingSeconds);
#endif
        if (accepted)
            PresentGuardianTelegraph(packet.EntityId, timeline.Active);
    }

    private void OnGuardianTelegraphRelease(GuardianTelegraphReleasePacket packet)
    {
        if (!IsCurrentGuardianBinding(packet?.BootLifecycleId))
            return;
        GuardianTelegraphTimeline timeline = GetGuardianTimeline(packet.EntityId);
        bool accepted = timeline.ApplyRelease(packet);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        NotifyDevelopmentGuardianTelegraph(packet.EntityId, packet.SpawnGeneration, packet.ActionId,
            terminal: true, cancelled: false, accepted: accepted, remainingSeconds: 0f);
#endif
        if (accepted)
            GuardianTelegraphPresenter.Ensure(NetworkEntityManager.GetEntity(packet.EntityId))?.Stop();
    }

    private void OnGuardianTelegraphCancel(GuardianTelegraphCancelPacket packet)
    {
        if (!IsCurrentGuardianBinding(packet?.BootLifecycleId))
            return;
        GuardianTelegraphTimeline timeline = GetGuardianTimeline(packet.EntityId);
        bool accepted = timeline.ApplyCancel(packet);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        NotifyDevelopmentGuardianTelegraph(packet.EntityId, packet.SpawnGeneration, packet.ActionId,
            terminal: true, cancelled: true, accepted: accepted, remainingSeconds: 0f);
#endif
        if (accepted)
            GuardianTelegraphPresenter.Ensure(NetworkEntityManager.GetEntity(packet.EntityId))?.Stop();
    }

    private void OnGuardianTelegraphSnapshot(GuardianTelegraphSnapshotPacket packet)
    {
        if (!IsCurrentGuardianBinding(packet?.BootLifecycleId))
            return;
        GuardianTelegraphTimeline timeline = GetGuardianTimeline(packet.EntityId);
        if (timeline.ApplySnapshot(packet))
            PresentGuardianTelegraph(packet.EntityId, timeline.Active);
    }

    private GuardianTelegraphTimeline GetGuardianTimeline(int entityId)
    {
        if (!_guardianTelegraphs.TryGetValue(entityId, out GuardianTelegraphTimeline timeline))
        {
            timeline = new GuardianTelegraphTimeline();
            timeline.BindToBootLifecycle(_guardianBootLifecycleId);
            _guardianTelegraphs[entityId] = timeline;
        }
        return timeline;
    }

    private bool IsCurrentGuardianBinding(string bootLifecycleId)
        => !string.IsNullOrWhiteSpace(_guardianBootLifecycleId) &&
           string.Equals(_guardianBootLifecycleId, bootLifecycleId, System.StringComparison.Ordinal);

    private static void PresentGuardianTelegraph(int entityId, GuardianTelegraphStartPacket packet)
    {
        // Zone の単調時刻を Client の unscaled clock と比較してはいけない。受信時の残時間を
        // local deadline へ写像するため、epoch 差や遅延で予兆を即時に消さない。
        if (packet != null && packet.RemainingSeconds > 0f)
            GuardianTelegraphPresenter.Ensure(NetworkEntityManager.GetEntity(entityId))?.Begin(packet);
    }

    /// <summary>被ダメージ通知から数値表示へ渡す値を正規化する pure helper。</summary>
    public static int ResolveDamageNumberAmount(EntityDamagedPacket packet) =>
        packet != null ? Mathf.Max(0, packet.Amount) : 0;

    /// <summary>被弾 packet には hit point がないため、target surface と attacker surface の最短近似を使う。</summary>
    internal static bool TryResolveImpactSurface(GameObject target, GameObject attacker, out Vector3 position, out Vector3 normal)
    {
        position = default;
        normal = Vector3.up;
        if (target == null)
            return false;

        if (attacker == null)
        {
            Vector3 fallbackDirection = target.transform.forward.sqrMagnitude > 0.0001f ? target.transform.forward.normalized : Vector3.forward;
            Collider surface = FindNearestCollider(target, target.transform.position - fallbackDirection);
            position = surface != null ? surface.ClosestPoint(target.transform.position - fallbackDirection) : ResolveEntityCenter(target);
            normal = -fallbackDirection;
            return true;
        }

        Vector3 attackerPoint = ResolveEntityCenter(attacker);
        Collider targetCollider = FindNearestCollider(target, attackerPoint);
        if (targetCollider == null)
        {
            position = ResolveEntityCenter(target);
            Vector3 fallback = attackerPoint - position;
            normal = fallback.sqrMagnitude > 0.0001f ? fallback.normalized : Vector3.up;
            return true;
        }

        position = targetCollider.ClosestPoint(attackerPoint);
        Collider attackerCollider = FindNearestCollider(attacker, position);
        if (attackerCollider != null)
            attackerPoint = attackerCollider.ClosestPoint(position);
        Vector3 direction = attackerPoint - position;
        normal = direction.sqrMagnitude > 0.0001f ? direction.normalized : Vector3.up;
        return true;
    }

    /// <summary>accepted combat action を request ではなく server-confirmed packet だけから演出へ対応付ける。</summary>
    internal static bool TryResolveAcceptedActionParticle(CombatActionKind action, Transform entity, Vector3 direction,
        out GameplayParticleKind kind, out Vector3 position, out Vector3 normal)
    {
        kind = default;
        position = default;
        normal = Vector3.up;
        if (entity == null)
            return false;

        Vector3 horizontalDirection = Vector3.ProjectOnPlane(direction, Vector3.up);
        if (horizontalDirection.sqrMagnitude < 0.0001f)
            horizontalDirection = entity.forward;
        horizontalDirection.Normalize();
        switch (action)
        {
            case CombatActionKind.Attack:
                kind = GameplayParticleKind.Slash;
                position = entity.position + Vector3.up * 1.05f + horizontalDirection * 0.65f;
                normal = horizontalDirection;
                return true;
            case CombatActionKind.Dodge:
                kind = GameplayParticleKind.FootDust;
                position = entity.position;
                return true;
            case CombatActionKind.Guard:
                kind = GameplayParticleKind.Guard;
                position = entity.position + Vector3.up * 1.05f;
                return true;
            case CombatActionKind.Heal:
                kind = GameplayParticleKind.Heal;
                position = entity.position + Vector3.up * 0.9f;
                return true;
            default:
                return false;
        }
    }

    private static Vector3 ResolveEntityCenter(GameObject entity)
    {
        if (entity == null)
            return Vector3.zero;
        Collider collider = FindNearestCollider(entity, entity.transform.position);
        return collider != null ? collider.bounds.center : entity.transform.position;
    }

    private static Collider FindNearestCollider(GameObject entity, Vector3 reference)
    {
        if (entity == null)
            return null;
        entity.GetComponentsInChildren(false, ImpactColliders);
        Collider nearest = null;
        float distanceSqr = float.PositiveInfinity;
        foreach (Collider collider in ImpactColliders)
        {
            if (collider == null || !collider.enabled || collider.isTrigger)
                continue;
            float candidate = (collider.ClosestPoint(reference) - reference).sqrMagnitude;
            if (candidate < distanceSqr)
            {
                distanceSqr = candidate;
                nearest = collider;
            }
        }
        return nearest;
    }

    /// <summary>
    /// 撃破の通知を反映します。実体の削除は DespawnEntityPacket が別途担います。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    private void OnEntityDiedReceived(EntityDiedPacket packet)
    {
        GameObject entity = NetworkEntityManager.GetEntity(packet.EntityId);
        EntityHealth health = ResolveHealth(packet.EntityId);
        if (health == null && _pendingHealth.TryGetValue(packet.EntityId, out EntityHealthSnapshot snapshot))
            _pendingHealth[packet.EntityId] = new EntityHealthSnapshot(0, snapshot.MaxHealth);
        health?.SetFromServer(0, health.MaxHealth);
        if (health != null)
        {
            NotifyNameplateHealth(packet.EntityId, health);
            SyncLocalStatusHealth(packet.EntityId, health.CurrentHealth, health.MaxHealth);
        }
        EnemyCreaturePresentation presentation = entity?.GetComponent<EnemyCreaturePresentation>();
        if (presentation != null)
        {
            presentation.PlayDeath();
        }
        else
        {
            entity?.GetComponent<PlayerActionAnimationPresenter>()?.StopForDeath();
            GameplayAudioEmitter.Ensure(entity)?.PlayDeath();
        }
        entity?.GetComponent<GameplayAudioEmitter>()?.CancelPendingAttackSwing();
        GameplayParticleEntityEmitter.CancelPendingAttack(entity?.transform);
        if (entity != null)
            GameplayParticleRuntime.Emit(GameplayParticleKind.Death, ResolveEntityCenter(entity), Vector3.up, 1.15f);
        Client client = FindFirstObjectByType<Client>();
        if (entity != null && client != null && packet.KillerEntityId == client.LocalEntityId)
        {
            string enemyId = FrostWorldOverlayPresenter.ResolveEnemyDefinition(entity)?.EnemyId;
            LootDropVisual.Show(entity.transform.position + Vector3.up * 0.65f, enemyId);
            GameplayUiAudio.PlayLoot();
        }
        Debug.Log($"[ClientCombatSystem] Died: entityId={packet.EntityId}, killer={packet.KillerEntityId}");
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        DevelopmentEntityDiedObserved?.Invoke(packet.EntityId, packet.KillerEntityId);
#endif
    }

    /// <summary>
    /// 対象エンティティの <see cref="EntityHealth"/> を取得します。まだ無ければ付与します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <returns>対象の <see cref="EntityHealth"/>。エンティティが未生成なら null。</returns>
    private static EntityHealth ResolveHealth(int entityId)
    {
        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        return entity != null ? EntityHealth.Ensure(entity) : null;
    }

    /// <summary>非同期スポーンが登録を完了した直後に、先着した初期 HP を反映します。</summary>
    internal void ApplyPendingHealth(int entityId)
    {
        if (!_pendingHealth.Remove(entityId, out EntityHealthSnapshot snapshot))
            return;

        EntityHealth health = ResolveHealth(entityId);
        if (health == null)
            return;

        health.SetFromServer(snapshot.CurrentHealth, snapshot.MaxHealth);
        NotifyNameplateHealth(entityId, health);
        SyncLocalStatusHealth(entityId, health.CurrentHealth, health.MaxHealth);
    }

    /// <summary>デスポーン済み ID へ届いていた初期 HP を捨て、ID 再利用へ持ち越さない。</summary>
    internal void DiscardPendingHealth(int entityId) => _pendingHealth.Remove(entityId);

    private static void SyncLocalStatusHealth(int entityId, int currentHealth, int maxHealth)
    {
        Client client = FindFirstObjectByType<Client>();
        if (client == null || !client.HasLocalEntity || client.LocalEntityId != entityId)
            return;

        FindFirstObjectByType<ClientStatusSystem>()?.ApplyCombatHealth(currentHealth, maxHealth);
    }

    private static void NotifyNameplateHealth(int entityId, EntityHealth health)
    {
        if (health == null)
            return;

        FrostWorldOverlayPresenter.UpdateEnemyHealth(entityId, health.CurrentHealth, health.MaxHealth);
    }
}

/// <summary>自分が倒した敵の位置へ、バッグへ自動取得されたドロップを短時間可視化する。</summary>
internal sealed class LootDropVisual : MonoBehaviour
{
    private const float Lifetime = 1.8f;
    private Vector3 _origin;
    private float _startedAt;
    private static Material _lootMaterial;
    private static Mesh _slimeJellyMesh;
    private static Material _slimeJellyMaterial;

    public static void Show(Vector3 position, string enemyId)
    {
        GameObject visual = null;
        if (enemyId is "enemy01" or "startertown_slime")
        {
            if (_slimeJellyMesh == null)
            {
                GameObject model = Resources.Load<GameObject>("SlimeJelly");
                _slimeJellyMesh = model != null ? model.GetComponentInChildren<MeshFilter>()?.sharedMesh : null;
            }
            if (_slimeJellyMaterial == null)
                _slimeJellyMaterial = Resources.Load<Material>("SlimeJellyGel");
            if (_slimeJellyMesh != null && _slimeJellyMaterial != null)
            {
                visual = new GameObject("SlimeJellyDropVisual");
                visual.AddComponent<MeshFilter>().sharedMesh = _slimeJellyMesh;
                visual.AddComponent<MeshRenderer>().sharedMaterial = _slimeJellyMaterial;
            }
        }

        if (visual == null)
        {
            if (_lootMaterial == null)
                _lootMaterial = Resources.Load<Material>("LootDrop");
            if (_lootMaterial == null)
                return;
            visual = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            visual.name = "LootDropVisual";
            visual.transform.localScale = Vector3.one * 0.32f;
            Destroy(visual.GetComponent<Collider>());
            visual.GetComponent<Renderer>().sharedMaterial = _lootMaterial;
        }
        visual.transform.position = position;
        LootDropVisual behaviour = visual.AddComponent<LootDropVisual>();
        behaviour._origin = position;
        behaviour._startedAt = Time.unscaledTime;
    }

    private void Update()
    {
        float elapsed = Time.unscaledTime - _startedAt;
        transform.position = _origin + Vector3.up * (Mathf.Sin(elapsed * 6f) * 0.15f);
        transform.Rotate(Vector3.up, 150f * Time.unscaledDeltaTime, Space.World);
        if (elapsed >= Lifetime)
            Destroy(gameObject);
    }

    /// <summary>座標 frame 切替後に次の Update が古い開始位置へ戻さないよう、開始位置も移す。</summary>
    public void ApplyCoordinateTranslation(Vector3 translation)
    {
        _origin += translation;
    }

}
