using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Serialization;
using Newtonsoft.Json.Linq;
using Seamless.Logging;

/// <summary>サーバー権威の投射物発射処理を提供します。</summary>
public interface IArrowEmitter
{
    /// <summary>
    /// 射手の位置と方向から Arrow のスポーンを開始します。
    /// </summary>
    /// <param name="shooterPosition">射手のワールド座標。</param>
    /// <param name="direction">要求された射出方向。</param>
    /// <param name="fallbackDirection">要求方向がゼロの場合に使用する方向。</param>
    void FireArrow(Vector3 shooterPosition, Vector3 direction, Vector3 fallbackDirection);
}

/// <summary>
/// サーバー権威の戦闘を担当するシステム。次の 3 つを引き受ける。
///
///   1. クライアントからの攻撃要求（<see cref="AttackRequestPacket"/>）を検証して近接攻撃を行う
///   2. 敵の遠距離攻撃用に投射物を生成・登録する（陣営とダメージの引き継ぎを含む）
///   3. HP の変化・撃破をクライアントへ配信する（<see cref="RegisterHealth"/> で購読）
///
/// ServerMovementSystem と同じ登録パターンで Server へパケットハンドラーとして登録し、
/// シーン編集を避けるため NpcDirector 同様 Server が存在するシーンへ自己ブートストラップする。
/// </summary>
public class ServerCombatSystem : MonoBehaviour, INetworkPacketHandler, IArrowEmitter
{
    private const string ArrowPrefabKey = "Entity/Arrow";
    private const float AttackCooldownSec = CombatAnimationTiming.AttackCooldownSeconds;
    private const float DodgeCooldownSec = 0.75f;
    private const float DodgeDistance = 4f;
    private const float DodgeInvulnerabilitySec = 0.25f;
    private const float SpawnForwardOffset = 1f;
    private const float SpawnHeightOffset = 1f;
    private const float PlayerMeleeRange = 2.5f;
    private const float PlayerMeleeHalfAngleDeg = 65f;

    [Tooltip("プレイヤーの近接攻撃ダメージ。")]
    [Min(0)]
    [FormerlySerializedAs("playerProjectileDamage")]
    [SerializeField] private int playerMeleeDamage = 8;

    private GatewayConnector _gatewayConnector;
    private NpcDirector _npcDirector;

    /// <summary>攻撃したエンティティID → 直近の攻撃受理時刻（サーバー側の連射制限用）。</summary>
    private readonly Dictionary<int, float> _lastAttackTime = new();
    private readonly Dictionary<int, float> _lastDodgeTime = new();

    /// <summary>エンティティID → 配信対象の HP。撃破・退場時に <see cref="UnregisterHealth"/> で外す。</summary>
    private readonly Dictionary<int, EntityHealth> _healthByEntityId = new();

    /// <summary>HP → エンティティID の逆引き。被弾イベントから配信先 ID を引くために保持する。</summary>
    private readonly Dictionary<EntityHealth, int> _entityIdByHealth = new();
    private readonly List<int> _meleeCandidateIds = new();
    private readonly PlayerMeleeWindup _meleeWindup = new();
    private readonly CombatAuditProjection.DeferredOrigins _combatAuditPending = new();

    private void Update()
    {
        _meleeWindup.Advance(Time.unscaledTime, IsPendingAttackerValid,
            (entityId, attacker, direction) => ApplyPlayerMeleeAttack(attacker.transform.position, direction, entityId));
    }

    private bool IsPendingAttackerValid(int entityId, GameObject attacker)
    {
        return NetworkEntityManager.GetEntity(entityId) == attacker && attacker.activeInHierarchy &&
            attacker.TryGetComponent(out EntityHealth health) && !health.IsDead &&
            _gatewayConnector != null && _gatewayConnector.TryGetSessionId(entityId, out string sessionId) &&
            !_gatewayConnector.IsSessionPrewarmed(sessionId);
    }

    private void OnDisable() => _meleeWindup.Clear();

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    private bool _vs00SelfDeathFlagRead;
    private bool _vs00SelfDeathEnabled;
#endif

    /// <summary>
    /// VS-00 の危険な Development test command は、Release、通常起動、未認証のいずれでも拒否します。
    /// 実際の受信登録自体も DEVELOPMENT_BUILD / UNITY_EDITOR に限定します。
    /// </summary>
    internal static bool IsDevelopmentTestCommandAllowed(bool developmentOrEditor, bool explicitFlag, bool authenticatedSession,
        bool soleCurrentSessionEntity = true)
        => developmentOrEditor && explicitFlag && authenticatedSession && soleCurrentSessionEntity;

    /// <summary>
    /// シーンロード後、Server が存在し ServerCombatSystem が未追加であれば Server の GameObject へ自己追加します。
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        Server server = FindFirstObjectByType<Server>();
        if (server == null || server.GetComponent<ServerCombatSystem>() != null)
            return;

        server.gameObject.AddComponent<ServerCombatSystem>();
    }

    /// <summary>
    /// Server の初期化順にかかわらず攻撃要求を受信できるよう、可能な時点でハンドラー登録を試みます。
    /// </summary>
    private void Awake()
    {
        RegisterWithNetworkManager();
        _gatewayConnector = FindFirstObjectByType<GatewayConnector>();
    }

    /// <summary>
    /// Awake 時に Server が見つからなかった場合へ備え、シーン開始後に登録を再試行します。
    /// </summary>
    private void Start()
    {
        RegisterWithNetworkManager();
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _npcDirector ??= FindFirstObjectByType<NpcDirector>();
    }

    /// <summary>
    /// 現在の Server を検索し、攻撃要求パケットの受信先として自身を追加します。
    /// </summary>
    private void RegisterWithNetworkManager()
    {
        FindFirstObjectByType<Server>()?.AddPacketHandler(this);
    }

    /// <summary>
    /// クライアントから届く攻撃要求を、投射物の生成処理へ割り当てます。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<AttackRequestPacket>(OnAttackRequestReceived);
        processor.SubscribeReusable<DodgeRequestPacket>(OnDodgeRequestReceived);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        processor.SubscribeReusable<DevelopmentScenarioCommandPacket, NetPeer>(OnDevelopmentScenarioCommand);
#endif
    }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    private void OnDevelopmentScenarioCommand(DevelopmentScenarioCommandPacket packet, NetPeer peer)
    {
        if (!IsVs00SelfDeathEnabled() || !TryResolveAuthenticatedPlayer(peer, packet, out GameObject player, out string sessionId))
            return;

        if (packet.Command == 2)
        {
            SendDevelopmentScenarioProbe(packet.EntityId, player, sessionId);
            return;
        }
        if (packet.Command != 1)
            return;

        EntityHealth health = EntityHealth.Ensure(player);
        PlayerCombatState state = PlayerCombatState.Ensure(player);
        // ResetEffects の死亡契約を実際に通すため、Guard / Barrier / Counter を先に有効化し、
        // 既存の敵対ダメージ経路で Counter 消費→Barrier 吸収→致死の順に解決する。
        state.ApplyGuard(0.5f, 30f);
        state.ApplyBarrier(Mathf.Max(1, health.MaxHealth), 30f);
        state.ApplyCounterStance(30f);
        int lethal = Mathf.Max(health.CurrentHealth, health.MaxHealth) + 1;
        health.ApplyDamage(lethal, -1, CombatFaction.Enemy);
        health.ApplyDamage(lethal, -1, CombatFaction.Enemy);
        health.ApplyDamage(lethal, -1, CombatFaction.Enemy);
        health.ApplyDamage(lethal, -1, CombatFaction.Enemy);
    }

    private void SendDevelopmentScenarioProbe(int entityId, GameObject player, string sessionId)
    {
        EntityHealth health = EntityHealth.Ensure(player);
        PlayerCombatState state = player.GetComponent<PlayerCombatState>();
        Vector3 footPosition = player.TryGetComponent(out CapsuleCollider capsule)
            ? new Vector3(player.transform.position.x, capsule.bounds.min.y, player.transform.position.z)
            : player.transform.position;
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.SendTargetedPacket(sessionId, new DevelopmentScenarioProbePacket
        {
            EntityId = entityId,
            ZoneId = player.scene.IsValid() ? _gatewayConnector.ZoneIntId : -1,
            PositionX = player.transform.position.x,
            PositionY = player.transform.position.y,
            PositionZ = player.transform.position.z,
            FootX = footPosition.x,
            FootY = footPosition.y,
            FootZ = footPosition.z,
            CurrentHealth = health.CurrentHealth,
            MaxHealth = health.MaxHealth,
            HasGuard = state != null && state.HasGuard,
            BarrierAmount = state != null ? state.BarrierAmount : 0,
            HasCounterStance = state != null && state.HasCounterStance,
            IsPendingRespawn = _gatewayConnector != null && _gatewayConnector.IsPlayerRespawnPending(health),
        });
    }

    private bool TryResolveAuthenticatedPlayer(NetPeer peer, DevelopmentScenarioCommandPacket packet,
        out GameObject player, out string sessionId)
    {
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        sessionId = string.Empty;
        if (_gatewayConnector == null ||
            !_gatewayConnector.TryResolveDevelopmentScenarioCommand(peer, packet, out player, out sessionId))
        {
            player = null;
            return false;
        }

        return IsDevelopmentTestCommandAllowed(
            developmentOrEditor: true,
            explicitFlag: _vs00SelfDeathEnabled,
            authenticatedSession: !string.IsNullOrWhiteSpace(sessionId),
            soleCurrentSessionEntity: true);
    }

    private bool IsVs00SelfDeathEnabled()
    {
        if (_vs00SelfDeathFlagRead)
            return _vs00SelfDeathEnabled;

        _vs00SelfDeathFlagRead = true;
        foreach (string argument in System.Environment.GetCommandLineArgs())
        {
            if (string.Equals(argument, "-vs00EnableSelfDeathTest", System.StringComparison.OrdinalIgnoreCase))
            {
                _vs00SelfDeathEnabled = true;
                break;
            }
        }
        return IsDevelopmentTestCommandAllowed(
            developmentOrEditor: true,
            explicitFlag: _vs00SelfDeathEnabled,
            authenticatedSession: true);
    }
#endif

    // -------------------------------------------------------------------------
    // HP の配信
    // -------------------------------------------------------------------------

    /// <summary>
    /// エンティティの HP を配信対象として登録し、被弾の通知を購読します。
    /// 同じ ID で二重登録された場合は後勝ちで差し替えます。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="health">対象の HP コンポーネント。</param>
    public void RegisterHealth(int entityId, EntityHealth health)
    {
        if (entityId < 0 || health == null)
            return;

        if (_healthByEntityId.TryGetValue(entityId, out EntityHealth existing))
        {
            if (existing == health)
                return;

            UnregisterHealth(entityId);
        }

        _healthByEntityId[entityId] = health;
        _entityIdByHealth[health] = entityId;
        health.Damaged += OnHealthDamaged;
        health.PendingDeathStarted += OnAuditPendingDeathStarted;
    }

    /// <summary>
    /// エンティティの HP を配信対象から外し、購読を解除します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    public void UnregisterHealth(int entityId)
    {
        _meleeWindup.Cancel(entityId);
        if (!_healthByEntityId.Remove(entityId, out EntityHealth health))
            return;

        _entityIdByHealth.Remove(health);
        _combatAuditPending.Remove(health);
        if (health != null)
        {
            health.Damaged -= OnHealthDamaged;
            health.PendingDeathStarted -= OnAuditPendingDeathStarted;
        }
    }

    /// <summary>
    /// 現在戦闘システムに登録されているエンティティIDの一覧を指定先リストへ複製します。
    /// </summary>
    public void CopyRegisteredEntityIdsTo(List<int> destination)
    {
        if (destination == null)
            return;

        destination.Clear();
        foreach (int id in _healthByEntityId.Keys)
            destination.Add(id);
    }

    /// <summary>
    /// 被弾を、その対象が可視なセッションへ通知します。HP の確定値も同じパケットで届きます。
    /// </summary>
    /// <param name="health">被弾した HP コンポーネント。</param>
    /// <param name="amount">適用されたダメージ量。</param>
    /// <param name="attackerEntityId">攻撃者の ID。</param>
    private void OnHealthDamaged(EntityHealth health, int amount, int attackerEntityId)
    {
        if (!_entityIdByHealth.TryGetValue(health, out int entityId))
            return;

        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.SendToViewersOf(entityId, new EntityDamagedPacket
        {
            EntityId         = entityId,
            AttackerEntityId = attackerEntityId,
            Amount           = amount,
            RemainingHealth  = health.CurrentHealth,
        });
        using (CombatAuditProjection.BeginVerifiedAttack(_combatAuditPending.Get(health, health.Generation, attackerEntityId)
            ?? CombatAuditProjection.CaptureVerifiedAttack(attackerEntityId)))
            CombatAuditProjection.Damage(attackerEntityId, entityId, amount, health.CurrentHealth,
                health.MaxHealth, ResolveAuditPlayer, AppendCombatAudit);
    }

    /// <summary>
    /// 撃破を、その対象が可視なセッションへ通知します。
    /// 実体の削除通知（DespawnEntityPacket）より先に呼ぶ必要があります。
    /// </summary>
    /// <param name="entityId">撃破されたエンティティの ID。</param>
    /// <param name="killerEntityId">とどめを刺したエンティティの ID。不明な場合は -1。</param>
    public void BroadcastDeath(int entityId, int killerEntityId)
    {
        _meleeWindup.Cancel(entityId);
        if (entityId < 0)
            return;

        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.SendToViewersOf(entityId, new EntityDiedPacket
        {
            EntityId       = entityId,
            KillerEntityId = killerEntityId,
        });
        _healthByEntityId.TryGetValue(entityId, out var health);
        using (CombatAuditProjection.BeginVerifiedAttack((health == null ? null : _combatAuditPending.Get(health, health.Generation, killerEntityId))
            ?? CombatAuditProjection.CaptureVerifiedAttack(killerEntityId)))
            CombatAuditProjection.Death(killerEntityId, entityId, ResolveAuditPlayer, AppendCombatAudit);
        _combatAuditPending.Remove(health);
    }

    private void OnAuditPendingDeathStarted(EntityHealth health, int attacker, long generation)
        => _combatAuditPending.Capture(health, generation, attacker);

    private string ResolveAuditPlayer(int entityId)
    {
        if (_gatewayConnector == null ||
            !_gatewayConnector.TryGetSessionId(entityId, out string session) ||
            _gatewayConnector.IsSessionPrewarmed(session) ||
            !_gatewayConnector.TryGetEntityId(session, out int currentEntity) || currentEntity != entityId ||
            !_gatewayConnector.TryGetUserId(session, out string player)) return null;
        return player;
    }

    private static readonly string CombatLogServerId = SeamlessEventLog.ResolveServerId("zoneserver");

    private void AppendCombatAudit(CombatAuditProjection.Entry entry) => EmitCombatAudit(entry);

    internal static void EmitCombatAudit(CombatAuditProjection.Entry entry, System.Action<string> sink = null)
    {
        try
        {
            SeamlessEventLog.WriteNormal(
                source: "zoneserver",
                serverId: CombatLogServerId,
                eventName: entry.Operation,
                outcome: entry.Outcome,
                playerId: entry.PlayerId,
                subjectPlayerId: entry.SubjectPlayerId,
                operationId: entry.OperationId,
                populateExtraFields: extra =>
                {
                    extra["protocol"] = "zone_simulation";
                    extra["entityId"] = entry.EntityId;
                    if (entry.Operation == "Combat.Damage")
                    {
                        extra["amount"] = entry.Amount;
                        extra["remainingHealth"] = entry.RemainingHealth;
                        extra["maximumHealth"] = entry.MaximumHealth;
                    }
                },
                sink: sink);
        }
        catch
        {
            // Logging failures must never interrupt zone simulation.
        }
    }

    // -------------------------------------------------------------------------
    // 攻撃要求と投射物
    // -------------------------------------------------------------------------

    /// <summary>
    /// 実在プレイヤー（セッションを持つエンティティ）からの要求かを検証し、
    /// サーバー側クールダウンを満たしていれば攻撃を通知し、剣の打点で近接ダメージを判定します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    private void OnAttackRequestReceived(AttackRequestPacket packet)
    {
        int entityId = packet.EntityId;
        GameObject obj = NetworkEntityManager.GetEntity(entityId);

        if (obj == null && _gatewayConnector != null &&
            _gatewayConnector.TryResolvePreviousEntityId(entityId, out int currentId))
        {
            entityId = currentId;
            obj = NetworkEntityManager.GetEntity(entityId);
        }

        if (obj == null)
        {
            ThrottledLog.Warn(packet.EntityId, $"[ServerCombatSystem] Dropped AttackRequest: entityId={packet.EntityId} not found");
            return;
        }

        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        if (_gatewayConnector == null || !_gatewayConnector.TryGetSessionId(entityId, out string sessionId) ||
            _gatewayConnector.IsSessionPrewarmed(sessionId) ||
            !obj.TryGetComponent(out EntityHealth attackerHealth) || attackerHealth.IsDead)
        {
            // NPC の ID やセッションを持たないエンティティからの攻撃要求は無視する。
            ThrottledLog.Warn(entityId, $"[ServerCombatSystem] Dropped AttackRequest: entityId={entityId} has no session");
            return;
        }

        float now = Time.unscaledTime;
        if (_lastAttackTime.TryGetValue(entityId, out float lastTime) && now - lastTime < AttackCooldownSec)
            return;

        _lastAttackTime[entityId] = now;

        Vector3 direction = ResolveAttackDirection(
            new Vector3(packet.DirX, packet.DirY, packet.DirZ), obj.transform.forward);
        BroadcastAcceptedAction(entityId, CombatActionKind.Attack, direction);
        _meleeWindup.Schedule(entityId, obj, direction, now);
    }

    private void ApplyPlayerMeleeAttack(Vector3 origin, Vector3 direction, int attackerEntityId)
    {
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        if (_gatewayConnector == null)
            return;

        GameObject attackerObj = NetworkEntityManager.GetEntity(attackerEntityId);
        PlayerCombatState combatState = attackerObj != null ? attackerObj.GetComponent<PlayerCombatState>() : null;

        float now = Time.unscaledTime;
        // プレイヤーの現在 Attack を正本とし、未設定時のみ playerMeleeDamage を安全な後方互換既定値とする
        int baseAttack = combatState != null && combatState.BaseAttack > 0 ? combatState.BaseAttack : playerMeleeDamage;
        bool isBerserk = combatState != null && combatState.IsBerserkActive(now);
        float berserkMult = combatState != null ? combatState.BerserkMultiplier : 1.5f;

        int damage = PlayerCombatState.CalculateOutgoingDamage(baseAttack, 1.0f, isBerserk, berserkMult);

        _gatewayConnector.CopyNpcEntityIdsTo(_meleeCandidateIds);
        foreach (int targetEntityId in _meleeCandidateIds)
        {
            if (targetEntityId == attackerEntityId)
                continue;

            GameObject target = NetworkEntityManager.GetEntity(targetEntityId);
            if (target == null || !target.TryGetComponent(out EntityHealth health) || health.IsDead)
                continue;

            if (!IsWithinMeleeArc(
                    origin,
                    direction,
                    target.transform.position,
                    PlayerMeleeRange,
                    PlayerMeleeHalfAngleDeg))
            {
                continue;
            }

            using (CombatAuditProjection.BeginVerifiedAttack(attackerEntityId, ResolveAuditPlayer(attackerEntityId)))
                health.ApplyDamage(damage, attackerEntityId, CombatFaction.Player);
        }
    }

    /// <summary>
    /// サーバー権威でダメージを適用します。
    /// </summary>
    public bool ApplyAuthoritativeDamage(EntityHealth targetHealth, int amount, int attackerEntityId, CombatFaction attackerFaction)
    {
        if (targetHealth == null)
            return false;

        using (CombatAuditProjection.BeginVerifiedAttack(attackerEntityId, ResolveAuditPlayer(attackerEntityId)))
            return targetHealth.ApplyDamage(amount, attackerEntityId, attackerFaction);
    }

    /// <summary>対象座標が水平面上の近接攻撃範囲と正面角度内にあるかを返します。</summary>
    public static bool IsWithinMeleeArc(
        Vector3 origin,
        Vector3 forward,
        Vector3 targetPosition,
        float range,
        float halfAngleDeg)
    {
        Vector3 offset = targetPosition - origin;
        offset.y = 0f;
        if (offset.sqrMagnitude > range * range)
            return false;
        if (offset.sqrMagnitude <= 0.0001f)
            return true;

        Vector3 planarForward = new(forward.x, 0f, forward.z);
        if (planarForward.sqrMagnitude <= 0.0001f)
            return false;

        return Vector3.Angle(planarForward.normalized, offset.normalized) <= halfAngleDeg;
    }

    /// <summary>実プレイヤーからの回避要求を検証し、衝突安全な固定距離移動と無敵期限を適用します。</summary>
    private void OnDodgeRequestReceived(DodgeRequestPacket packet)
    {
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        int entityId = packet.EntityId;
        GameObject obj = NetworkEntityManager.GetEntity(entityId);
        if (obj == null && _gatewayConnector != null &&
            _gatewayConnector.TryResolvePreviousEntityId(entityId, out int currentId))
        {
            entityId = currentId;
            obj = NetworkEntityManager.GetEntity(entityId);
        }

        if (obj == null || _gatewayConnector == null || !_gatewayConnector.TryGetSessionId(entityId, out _))
        {
            ThrottledLog.Warn(packet.EntityId, $"[ServerCombatSystem] Dropped DodgeRequest: entityId={packet.EntityId} is not a session player");
            return;
        }

        if (!TryResolveDodgeDirection(new Vector3(packet.DirX, packet.DirY, packet.DirZ), obj.transform.forward, out Vector3 direction))
        {
            ThrottledLog.Warn(entityId, "[ServerCombatSystem] Dropped DodgeRequest: invalid direction");
            return;
        }

        float now = Time.unscaledTime;
        if (!IsCooldownReady(_lastDodgeTime, entityId, now, DodgeCooldownSec))
            return;

        if (!obj.TryGetComponent(out PlayerMovement movement))
            return;

        _lastDodgeTime[entityId] = now;
        _meleeWindup.Cancel(entityId);
        movement.Dodge(direction, DodgeDistance);
        CombatIdentity.Ensure(obj, CombatFaction.Player).SetDodgeInvulnerableUntil(now + DodgeInvulnerabilitySec);
        BroadcastAcceptedAction(entityId, CombatActionKind.Dodge, direction);
    }

    /// <summary>回避無敵を敵・投射物のダメージ経路から参照するためのサーバー API。</summary>
    public bool IsDodgeInvulnerable(int entityId, float now)
    {
        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        return entity != null && entity.TryGetComponent(out CombatIdentity identity) &&
            identity.IsDodgeInvulnerable(now);
    }

    /// <summary>EditMode で検証可能な回避クールダウン判定。</summary>
    public static bool IsCooldownReady(Dictionary<int, float> cooldowns, int entityId, float now, float cooldown)
    {
        return cooldowns == null || !cooldowns.TryGetValue(entityId, out float lastTime) || now - lastTime >= cooldown;
    }

    /// <summary>無効な数値・大きすぎる Y 成分を拒否し、有効な水平回避方向を返します。</summary>
    public static bool TryResolveDodgeDirection(Vector3 requested, Vector3 fallback, out Vector3 direction)
    {
        direction = Vector3.zero;
        if (float.IsNaN(requested.x) || float.IsNaN(requested.y) || float.IsNaN(requested.z) ||
            float.IsInfinity(requested.x) || float.IsInfinity(requested.y) || float.IsInfinity(requested.z) ||
            Mathf.Abs(requested.y) > 0.1f || requested.sqrMagnitude > 1.21f)
            return false;

        Vector3 planar = new Vector3(requested.x, 0f, requested.z);
        if (planar.sqrMagnitude <= 0.0001f)
            planar = new Vector3(fallback.x, 0f, fallback.z);
        if (planar.sqrMagnitude <= 0.0001f)
            return false;

        direction = planar.normalized;
        return true;
    }

    public void BroadcastAcceptedAction(int entityId, CombatActionKind kind, Vector3 direction)
    {
        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.SendToViewersOf(entityId, new CombatActionAcceptedPacket
        {
            EntityId = entityId,
            ActionKind = (int)kind,
            DirX = direction.x,
            DirY = direction.y,
            DirZ = direction.z,
        });
    }

    /// <summary>
    /// サーバー権威で射出方向を確定し、既存の Arrow エンティティ生成処理を開始します。
    /// 陣営を伴わない <see cref="IArrowEmitter"/> 経由の呼び出し向けで、ダメージは発生しません。
    /// </summary>
    /// <param name="shooterPosition">射手のワールド座標。</param>
    /// <param name="direction">要求された射出方向。</param>
    /// <param name="fallbackDirection">要求方向がゼロの場合に使用する方向。</param>
    public void FireArrow(Vector3 shooterPosition, Vector3 direction, Vector3 fallbackDirection)
    {
        FireProjectile(
            ArrowPrefabKey,
            shooterPosition,
            direction,
            fallbackDirection,
            0,
            CombatFaction.Neutral,
            -1);
    }

    /// <summary>
    /// 射出方向を確定し、指定キーの投射物を陣営・ダメージ付きで生成します。
    /// </summary>
    /// <param name="prefabKey">投射物の Addressables キー。</param>
    /// <param name="shooterPosition">射手のワールド座標。</param>
    /// <param name="direction">要求された射出方向。</param>
    /// <param name="fallbackDirection">要求方向がゼロの場合に使用する方向。</param>
    /// <param name="damage">命中時に与えるダメージ。</param>
    /// <param name="faction">発射元の陣営。</param>
    /// <param name="ownerEntityId">発射したエンティティの ID。不明な場合は -1。</param>
    public void FireProjectile(
        string prefabKey,
        Vector3 shooterPosition,
        Vector3 direction,
        Vector3 fallbackDirection,
        int damage,
        CombatFaction faction,
        int ownerEntityId)
    {
        if (string.IsNullOrWhiteSpace(prefabKey))
            return;

        Vector3 resolvedDirection = ResolveAttackDirection(direction, fallbackDirection);
        Vector3 spawnPosition = shooterPosition +
                                resolvedDirection * SpawnForwardOffset +
                                Vector3.up * SpawnHeightOffset;
        var auditOrigin = new CombatAuditProjection.AttackOrigin(ownerEntityId, ResolveAuditPlayer(ownerEntityId));
        _ = SpawnProjectileAsync(prefabKey, spawnPosition, resolvedDirection, damage, faction, ownerEntityId, auditOrigin);
    }

    private static Vector3 ResolveAttackDirection(Vector3 direction, Vector3 fallbackDirection)
    {
        if (direction.sqrMagnitude > 0.0001f)
            return direction.normalized;
        return fallbackDirection.sqrMagnitude > 0.0001f
            ? fallbackDirection.normalized
            : Vector3.forward;
    }

    /// <summary>
    /// Addressables から投射物を生成し、サーバーエンティティ登録・興味管理登録・移動配信管理登録・
    /// ProjectileMovement の初期化までを行います。
    /// </summary>
    /// <param name="prefabKey">投射物の Addressables キー。</param>
    /// <param name="spawnPos">生成位置。</param>
    /// <param name="direction">進行方向。</param>
    /// <param name="damage">命中時に与えるダメージ。</param>
    /// <param name="faction">発射元の陣営。</param>
    /// <param name="ownerEntityId">発射したエンティティの ID。</param>
    private async Task SpawnProjectileAsync(
        string prefabKey,
        Vector3 spawnPos,
        Vector3 direction,
        int damage,
        CombatFaction faction,
        int ownerEntityId,
        CombatAuditProjection.AttackOrigin auditOrigin)
    {
        GameObject obj = await NetworkEntitySpawner.InstantiateAsync(prefabKey, spawnPos);
        if (obj == null)
            return;

        int id = NetworkEntityManager.SpawnEntityOnServer(obj);

        _gatewayConnector ??= FindFirstObjectByType<GatewayConnector>();
        _gatewayConnector?.RegisterNpcEntity(id, prefabKey);

        _npcDirector ??= FindFirstObjectByType<NpcDirector>();
        _npcDirector?.RegisterManagedMovement(id, obj);

        if (obj.TryGetComponent(out ProjectileMovement projectile))
        {
            projectile.Initialize(direction, id, _gatewayConnector, _npcDirector);
            projectile.ConfigureDamage(damage, faction, ownerEntityId, auditOrigin);
        }
    }
}
