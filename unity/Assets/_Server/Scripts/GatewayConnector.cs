using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Combat;
using NetworkPackets.Entity;
using NetworkPackets.Zone;
using NetworkPackets.StarterTown;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Seamless.ZoneTransfer;
using UnityEngine;
using Seamless.ZoneProgress;
using Seamless.Networking;
using Seamless.LifecycleRecovery;
using Seamless.Gameplay;
using UnityEngine.SceneManagement;

/// <summary>
/// ゾーンサーバーが Gateway との接続を管理するコンポーネント。
/// Server と同じ GameObject にアタッチして使う。
///
/// Zone は自分から Gateway へは接続しない。
/// Gateway が ZoneManager から取得した IP:Port を使ってアウトバウンド接続してくる（Approach C）。
/// 複数の Gateway が同一 Zone に接続することを想定した設計。
///
/// 担当する役割:
///   1. Gateway からの GatewayHelloPacket に応答して ZoneRegisterPacket を返す
///   2. ClientJoinPacket を受け取りプレイヤーをスポーンする
///   3. SendTargetedPacket で特定クライアントへゲームプレイパケットをターゲット送信する
///   4. ゲームロジックからの要求で ZoneTransferRequestPacket を Gateway へ送信する
/// </summary>
public class GatewayConnector : MonoBehaviour, INetworkPacketHandler
{
    /// <summary>プレイヤーエンティティの Addressables プレハブキー。GhostEntitySystem からも参照する。</summary>
    public const string PlayerPrefabKey = "Entity/Player";

    /// <summary>現在のゾーンの論理名。管理ワールドの対象照合にだけ公開します。</summary>
    public string LogicalZoneName => _logicalZoneName;

    /// <summary>
    /// Gateway の相互認証と登録を通過した peer かを返します。
    /// 管理コマンドはこの接続以外から受け付けません。
    /// </summary>
    public bool IsRegisteredGatewayPeer(NetPeer peer) => peer != null && _gatewayPeers.Contains(peer);

    [SerializeField] private int    zoneIntId    = 1;
    [Header("Adventure interactions")]
    [SerializeField] private AdventureWorldLayout adventureWorldLayout;
    [Tooltip("Gateway ⇔ Zone のサーバー間シークレット。" +
        "-serverSecret / GATEWAY_SERVER_SECRET で上書きでき、実運用では必ず上書きする")]
    [SerializeField] private string serverSecret = NetworkEndpointConfig.DevServerSecret;
    [Header("Remote Outbox Admission (C2)")]
    [SerializeField] private string zoneOutboxStorageRoot = string.Empty;
    [SerializeField] private string zoneOutboxLeaseAddress = string.Empty;
    [SerializeField] private int zoneOutboxMaximumActivePlacements;
    [SerializeField] private int zoneOutboxMaximumPendingEvents;
    [SerializeField] private long zoneOutboxMaximumPendingPayloadBytes;
    [SerializeField] private int zoneOutboxMaximumOldestAgeSeconds;
    [SerializeField] private long zoneOutboxMaximumJournalBytes;
    [Header("Player Combat")]
    [Min(1)]
    [Tooltip("プレイヤーの最大 HP。スポーン時に EntityHealth へ適用する。")]
    [SerializeField] private int playerMaxHealth = 100;
    [Min(0f)]
    [Tooltip("撃破されたプレイヤーが復帰するまでの秒数（暫定仕様。ガント41番以降で見直す）。")]
    [SerializeField] private float playerRespawnDelaySec = 3f;
    [Tooltip("撃破されたプレイヤーの復帰位置（暫定仕様）。")]
    [SerializeField] private Vector3 playerRespawnPosition = new(0f, 1.5f, 0f);

    /// <summary>
    /// scene root を局所座標へ平行移動した直後に、Transform ではない Inspector 値も同じ frame へ移す。
    /// </summary>
    public void ApplyCoordinateOrigin(Vector3 translation)
    {
        playerRespawnPosition += translation;
    }
    [Header("Player Interest Safety Limits")]
    [Min(0f)]
    [SerializeField] private float maximumPlayerVisibilityDistance = 50f;
    [Min(0)]
    [SerializeField] private int maximumVisibleOtherPlayers = 30;
    [Min(0f)]
    [SerializeField] private float visibilityHysteresis = 10f;
    [Tooltip("ゴースト（別ゾーン権威エンティティの表示専用ミラー）の可視上限。" +
        "各ゾーンは自分の全プレイヤー・NPCを無条件に他の全ゾーンへブロードキャストするため、" +
        "境界付近に同時接続者が密集すると、実プレイヤーの人数上限（maximumVisibleOtherPlayers）を" +
        "迂回して大量のゴーストがそのまま描画されてしまう。距離判定に加えてこの上限も適用する。")]
    [Min(0)]
    [SerializeField] private int maximumVisibleGhosts = 30;

    private Server               _server;
    private ZoneManagerRegistrar _registrar;
    private ServerCombatSystem   _combatSystem;
    private ServerSkillCombatSystem _skillCombatSystem;
    private string _lastGhostSourceManagerId = string.Empty;
    private long _ghostSourceGeneration = DateTime.UtcNow.Ticks;
    private ZoneOutboxAdmissionCoordinator _outboxAdmission;
    private ZoneTransferSkillHandoffImportCoordinator _transferSkillHandoffs;
    private byte[] _transferOrchestrationKey;
    private ZoneOutboxRuntimeHost _outboxRuntimeHost;
    private ZoneOutboxEventSender _outboxEventSender;
    private GatewayZoneEventTransportAdapter _outboxEventTransport;
    private readonly Dictionary<NetPeer, ZoneOutboxTrustedConnectionContext> _outboxTrustedPeers = new();
    private readonly Dictionary<NetPeer, ZoneOutboxTransportConnectionContext> _outboxTransportPeers = new();
    private ZoneLifecycleRecoveryTransportCoordinator _lifecycleRecovery;
    /// <summary>The exact Registrar tuple sent in the one ZoneRegister request each Gateway connection may carry.</summary>
    private sealed class FrozenZoneRegistration
    {
        internal string ZoneManagerId; internal string ZoneName; internal long ZoneGeneration; internal int ZoneIntId;
        internal string BootLifecycleId; internal bool IsAdventureMode;
        internal int CoordinateProtocolVersion; internal double OriginX; internal double OriginY; internal double OriginZ;
        internal bool Bound;
    }
    private readonly Dictionary<NetPeer, FrozenZoneRegistration> _frozenRegistrations = new();
    // 診断ログ専用: 同一 (sessionId, reason) の再送出を抑制するための既出集合。挙動には影響しない。
    private readonly HashSet<string> _loggedRemoteInitialJoinRejections = new();
    private float _ordinaryAdmissionWatchStartUnscaledTime = float.PositiveInfinity;
    private bool _ordinaryAdmissionStillClosedWarningLogged;
    private const float OrdinaryAdmissionStillClosedWarningDelaySeconds = 10f;
    private const int MaximumGatherPermitControlRetryExponent = 5;
    private static readonly TimeSpan GatherPermitControlRetryBaseDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan GatherPermitControlRetryMaxDelay = TimeSpan.FromSeconds(2);
    private sealed class GatherPermitControlRetry
    {
        internal string SessionId;
        internal string PermitId;
        internal object Packet;
        internal DateTime NextSendUtc = DateTime.MinValue;
        internal int RetryExponent;
        internal NetPeer CurrentPeer;
    }
    private sealed class GatherPermitRecoveryPeer { internal ZoneGatherPermitRecoveryClaim2 Claim; internal NetPeer Peer; }
    // A permit has at most one useful outstanding control frame: a completion receipt supersedes its grant.
    // This remains bounded by the configured simultaneous placement capacity.
    private readonly LinkedList<GatherPermitControlRetry> _gatherPermitControlRetries = new();
    private readonly Dictionary<string, LinkedListNode<GatherPermitControlRetry>> _gatherPermitControlRetryByPermit = new();
    private readonly Dictionary<string,GatherPermitRecoveryPeer> _gatherPermitRecoveryPeers=new(StringComparer.Ordinal);
    private sealed class NormalCloseControlRetry
    {
        internal string PlacementId;
        internal ZoneNormalCloseBegin2Packet Begin;
        internal ZoneNormalCloseReady2Packet Ready;
        internal NetPeer CurrentPeer;
        internal DateTime NextSendUtc = DateTime.MinValue;
        internal int RetryExponent;
    }
    // Ready is an application-level obligation.  Enqueue/ACK/empty transport queues never retire it.
    private readonly LinkedList<NormalCloseControlRetry> _normalCloseControlRetries = new();
    private readonly Dictionary<string, LinkedListNode<NormalCloseControlRetry>> _normalCloseControlRetryByPlacement = new();
    private sealed class SourceRetireControlRetry
    {
        internal string SessionId;
        internal string PlacementId;
        internal ZoneSourceRetire2Packet Request;
        internal ZoneSourceRetireReceipt2Packet Receipt;
        internal NetPeer CurrentPeer;
        internal DateTime NextSendUtc = DateTime.MinValue;
        internal int RetryExponent;
    }
    private sealed class SourceRetireLocalLeaveProgress
    {
        internal bool HasEntityId;
        internal int EntityId;
        internal bool HasJoinVersion;
        internal int JoinVersion;
        internal bool HasGatewayPeer;
        internal NetPeer GatewayPeer;
    }
    private readonly LinkedList<SourceRetireControlRetry> _sourceRetireControlRetries = new();
    private readonly Dictionary<string, LinkedListNode<SourceRetireControlRetry>> _sourceRetireControlRetryByPlacement = new();
    private readonly Dictionary<string, SourceRetireLocalLeaveProgress> _sourceRetireLocalLeaves = new();
    private sealed class NormalRetirementAppliedControlRetry
    {
        internal ZoneNormalRetirementApplied2Packet Packet;
        internal NetPeer CurrentPeer;
        internal DateTime NextSendUtc = DateTime.MinValue;
        internal int RetryExponent;
    }
    private readonly LinkedList<NormalRetirementAppliedControlRetry> _normalRetirementAppliedControlRetries = new();
    private readonly Dictionary<string, LinkedListNode<NormalRetirementAppliedControlRetry>> _normalRetirementAppliedControlRetryByPlacement = new();
    internal static Action SourceRetireAfterEntityRemovalForTests;
    internal static Action<NetPeer> BeforeControlQueueCapacityCheckForTests;
    private ZoneOutboxRuntimeHost _outboxInitializationCleanupHost;
    private bool _outboxShutdownStarted;
    private bool _outboxProtocolConfigured;
    private BoundedEventChannelPolicy _boundedEventNetworkPolicy;
    private NetPacketProcessor _boundedEventPacketProcessor;
    internal const string MaximumActivePlacementsEnvironmentVariable = "ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS";
    internal const string MaximumCurrentGatewayPeersEnvironmentVariable = "ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS";
    private sealed class PendingRemoteInitialJoin
    {
        internal NetPeer Peer;
        internal ClientJoin2Packet Packet;
        internal int JoinVersion;
        internal bool SpawnStarted;
        internal GameObject StagedObject;
        internal int StagedEntityId = -1;
        internal bool StagedEntityRegistered;
        internal ZoneInitialAdmissionResult2Packet Ready;
        internal bool ReadyQueueAccepted;
        internal bool DurableActive;
        internal ZoneAdmissionCommitted2Packet Committed;
        internal ZoneTransferSkillHandoff2Packet TransferHandoff;
        internal DateTime NextReadySendUtc = DateTime.MinValue;
        internal int ReadyRetryExponent;
    }
    private readonly Dictionary<string, PendingRemoteInitialJoin> _pendingRemoteInitialJoins = new();
    private readonly LinkedList<PendingRemoteInitialJoin> _initialReadyRetryOrder = new();
    // A non-Ready Transfer result is an acknowledgement obligation to the Gateway, not a
    // permission to silently abandon its source-side transfer.  It replaces (rather than adds
    // to) the same bounded remote admission slot until the Gateway returns its exact Cancel.
    private sealed class NegativeRemoteInitialAdmissionRetry
    {
        internal NetPeer Peer;
        internal ClientJoin2Packet Join;
        internal ZoneInitialAdmissionResult2Packet Result;
        internal DateTime NextSendUtc = DateTime.MinValue;
        internal int RetryExponent;
    }
    private readonly Dictionary<string, NegativeRemoteInitialAdmissionRetry> _negativeRemoteInitialAdmissionRetries = new(StringComparer.Ordinal);
    private sealed class EarlyTransferHandoff
    {
        internal NetPeer Peer;
        internal ZoneTransferAdmissionTuple Destination;
        internal ZoneTransferSkillHandoff2Packet Packet;
        internal ZoneLifecycleSignedHandoff SignedHandoff;
        internal DateTime StartedUtc;
    }
    // A handoff may arrive before its destination Join.  This cache is tentative: it opens no
    // journal and grants no gameplay capability.  It is bounded by the same admission A limit.
    private readonly Dictionary<string, EarlyTransferHandoff> _earlyTransferHandoffs = new(StringComparer.Ordinal);
    private sealed class PreparedRemoteTransferAdmission
    {
        internal NetPeer Peer;
        internal ClientJoin2Packet Join;
        internal ZoneInitialAdmissionResult2Packet Ready;
        internal ZoneOutboxTrustedConnectionContext TrustedConnection;
        internal bool ReadyQueueAccepted;
        internal bool ActivationStarted;
        internal bool ActivationAbandoned;
        internal bool GameplayActivated;
        internal bool VisitSubmitted;
        internal GameObject ActivatedObject;
        internal int ActivatedEntityId=-1;
        internal ZoneTransferActivated2Packet Activated;
        internal ZoneTransferSkillHandoff2Packet HandoffPacket;
        internal bool HandoffImported;
        internal bool DurableActive;
        internal ZoneTransferOrchestrationIdentity CommitIdentity;
        internal ZoneTransferCommit2Packet Commit;
        internal IReadOnlyList<ZoneTransferSkillCooldown> Cooldowns;
        internal long ImportedAt;
        internal float CommitReceivedUnscaledTime;
        internal DateTime NextReadySendUtc = DateTime.MinValue;
        internal int ReadyRetryExponent;
    }
    // Transfer Ready is a bounded network capability, not a gameplay session. The matching
    // admission remains in the coordinator's A-bounded pending ledger until 7B commit or abort.
    private readonly Dictionary<string, PreparedRemoteTransferAdmission> _preparedRemoteTransfers = new();
    private readonly LinkedList<PreparedRemoteTransferAdmission> _preparedTransferReadyRetryOrder = new();
    private sealed class TransferDrainControlRetry
    {
        internal object Packet;
        internal NetPeer CurrentPeer;
        internal DateTime NextSendUtc = DateTime.MinValue;
        internal int RetryExponent;
    }
    private readonly LinkedList<TransferDrainControlRetry> _transferDrainControlRetries = new();
    private readonly Dictionary<string, LinkedListNode<TransferDrainControlRetry>> _transferDrainControlRetryByTransfer = new();
    private readonly Dictionary<string, Dictionary<string,long>> _transferredSkillCooldownDeadlines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<byte[]>> _preReadyAdmissionPayloads = new();
    private const int MaximumAdmissionBufferedPackets = 32;
    private const int MaximumAdmissionBufferedBytes = 1024 * 1024;
#if UNITY_EDITOR
    public static Action<NetPeer, ZoneInitialAdmissionResult2Packet> EditorBeforeAdmissionOwnerFlush;
    internal static Action<ZoneOutboxRuntimeHost> EditorBeforeOutboxCompositionPublishForTests;
    internal static Action EditorAfterTransferInstantiationForTests;
    internal static Action EditorAfterTransferGameplayRegistrationForTests;
    internal static Action EditorBeforeTransferActivationCompletionForTests;
#endif

    /// <summary>復帰待ちのプレイヤーと、その復帰時刻（Time.unscaledTime 基準）。</summary>
    private readonly struct PendingPlayerRespawn
    {
        public PendingPlayerRespawn(EntityHealth health, float respawnTime)
        {
            Health = health;
            RespawnTime = respawnTime;
        }

        public EntityHealth Health { get; }
        public float RespawnTime { get; }
    }

    private readonly List<PendingPlayerRespawn> _pendingPlayerRespawns = new();

    /// <summary>接続中のすべての Gateway peer。</summary>
    private readonly HashSet<NetPeer> _gatewayPeers = new();
    private const int MaximumInitialAdmissionCleanupReliableQueue = 64;
    private const int MaximumInitialAdmissionCleanupRetryExponent = 5;
    private static readonly TimeSpan InitialAdmissionCleanupRetryBaseDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan InitialAdmissionCleanupRetryMaxDelay = TimeSpan.FromSeconds(2);
    private sealed class CleanupProofRetry
    {
        public DateTime LastClockUtc = DateTime.MinValue;
        public DateTime NextSendUtc = DateTime.MinValue;
        public int RetryExponent;
    }
    // Proofs are owned by the coordinator; this only bounds each transport retry cadence.
    private readonly Dictionary<string, CleanupProofRetry> _cleanupProofRetries = new();
    internal static Func<DateTime> InitialAdmissionCleanupRetryUtcNowForTests;
    internal static Func<DateTime> GatherPermitControlRetryUtcNowForTests;
    internal int CleanupProofRetryCountForTests => _cleanupProofRetries.Count;
    internal int NegativeAdmissionRetryCountForTests => _negativeRemoteInitialAdmissionRetries.Count;
    internal int GatherPermitControlRetryCountForTests => _gatherPermitControlRetryByPermit.Count;
    internal bool HasGatherPermitControlRetryForTests(string permitId)=>!string.IsNullOrEmpty(permitId)&&_gatherPermitControlRetryByPermit.ContainsKey(permitId);
    internal int GatherPermitRecoveryPeerCountForTests => _gatherPermitRecoveryPeers.Count;
    internal int SourceRetireControlRetryCountForTests => _sourceRetireControlRetryByPlacement.Count;
    internal DateTime SourceRetireNextSendUtcForTests(string placementId) => _sourceRetireControlRetryByPlacement.TryGetValue(placementId, out LinkedListNode<SourceRetireControlRetry> node) ? node.Value.NextSendUtc : DateTime.MinValue;
    internal int SourceRetireRetryExponentForTests(string placementId) => _sourceRetireControlRetryByPlacement.TryGetValue(placementId, out LinkedListNode<SourceRetireControlRetry> node) ? node.Value.RetryExponent : -1;
    internal int NormalRetirementAppliedRetryCountForTests => _normalRetirementAppliedControlRetryByPlacement.Count;
    internal DateTime NormalRetirementAppliedNextSendUtcForTests(string placementId) => _normalRetirementAppliedControlRetryByPlacement.TryGetValue(placementId, out LinkedListNode<NormalRetirementAppliedControlRetry> node) ? node.Value.NextSendUtc : DateTime.MinValue;
    internal int NormalRetirementAppliedRetryExponentForTests(string placementId) => _normalRetirementAppliedControlRetryByPlacement.TryGetValue(placementId, out LinkedListNode<NormalRetirementAppliedControlRetry> node) ? node.Value.RetryExponent : -1;

    /// <summary>ZoneRegisterAck を受け、guardian outbox を送ってよい Gateway peer。</summary>
    private readonly HashSet<NetPeer> _registeredGatewayPeers = new();

    /// <summary>Gateway の progress commit ack を待つ guardian 撃破通知。</summary>
    private GuardianKillOutbox _guardianKillOutbox;
    private string _logicalZoneName = string.Empty;
    private string _serverInstanceKey = string.Empty;
    /// <summary>この Zone process 起動固有の不透明 boot identity。Gateway 順序値ではない。</summary>
    public string BootLifecycleId { get; } = System.Guid.NewGuid().ToString("N");

    /// <summary>SessionId → その session が属する Gateway peer。</summary>
    private readonly Dictionary<string, NetPeer> _sessionGateways = new();
    /// <summary>再接続で変化する session と、outbox が保存する user identity の対応。</summary>
    private readonly Dictionary<string, string> _sessionUsers = new();
    private readonly Dictionary<string, string> _sessionsByUser = new();

    /// <summary>Gateway が ClientJoin で確定した SessionId → UserId。Zone はクライアント申告の userId を採用しない。</summary>
    private readonly Dictionary<string, string> _sessionUserIds = new();

    /// <summary>実際のプレイヤー数（プレウォーム中を除く）。ZoneManagerRegistrar が参照する。</summary>
    public int ActivePlayerCount
    {
        get
        {
            int n = 0;
            foreach (var sid in _sessionEntities.Keys)
                if (!_prewarmedSessions.Contains(sid)) n++;
            return n;
        }
    }

    /// <summary>SessionId → エンティティID。</summary>
    private readonly Dictionary<string, int> _sessionEntities = new();

    /// <summary>エンティティID から SessionIdの逆引き用。</summary>
    private readonly Dictionary<int, string> _entitySessions = new();

    /// <summary>HP 報告をまとめて送る間隔（秒）。</summary>
    private const float VitalsReportIntervalSec = 0.25f;

    /// <summary>
    /// Gateway へ最後に報告した HP。変化していないときに送らないための控え。
    /// キーは entityId。
    /// </summary>
    private readonly Dictionary<int, int> _reportedHealth = new();

    /// <summary>次に HP 報告をまとめて送る時刻。</summary>
    private float _nextVitalsReportTime;
    /// <summary>遷移直後に旧 entityId → 新 entityId へフォールバックするためのマップ。</summary>
    private readonly Dictionary<int, int> _previousEntityIds = new();
    private readonly HashSet<string> _prewarmedSessions = new();
    private readonly Dictionary<string, int> _sessionJoinVersions = new();
    private readonly Dictionary<string, int> _sessionTransferSequences = new();
    /// <summary>Gateway 転送 fence 用の、宛先セッションごとの snapshot wrapper 送信連番です。</summary>
    private readonly Dictionary<string, uint> _targetedMovementSnapshotSequences = new();
    /// <summary>権威 entity ごとの最新 movement snapshot シーケンス。uint の自然な wrap を許容する。</summary>
    private readonly Dictionary<int, uint> _movementSnapshotSequences = new();
    private readonly Dictionary<string, HashSet<int>> _visibleEntitiesBySession = new();

    /// <summary>
    /// entityId → そのエンティティを可視にしているセッション ID。<see cref="_visibleEntitiesBySession"/> の逆引き。
    ///
    /// 移動スナップショットの配信は「動いたエンティティ 1 体につき、それを見ている全員へ」という形で、
    /// 1 フレームに何度も走る。逆引きが無いと 1 体ごとに全セッションを舐めることになり、
    /// 280 人の実測でフレームの 49%（16.4ms）をここが占めていた。
    /// 送る相手だけを引けるよう、可視集合の出し入れと必ず対で更新する
    /// （<see cref="AddVisibleEntity"/> / <see cref="RemoveVisibleEntity"/> 以外で直接触らないこと）。
    /// </summary>
    private readonly Dictionary<int, HashSet<string>> _viewerSessionsByEntity = new();
    private readonly Dictionary<string, PlayerInterestSettings> _interestSettingsBySession = new();
    /// <summary>興味集合の全体再計算を最後に実行した時刻（Time.unscaledTime基準）。</summary>
    private float _lastMovementInterestRefreshTime = float.NegativeInfinity;
    [Header("Interest Refresh")]
    [Min(0.05f)]
    [Tooltip("興味集合の全体再計算（O(N^2)の距離計算）を実行する周期（秒）。" +
        "全員静止中でも新規参加者が既存プレイヤーの可視集合へ反映されるよう、FixedUpdate で周期駆動する。" +
        "セッション参加時など即時反映が必要な箇所は個別に RefreshAllInterests を直接呼ぶため、この周期の影響を受けない。")]
    [SerializeField] private float interestRefreshIntervalSec = 0.5f;

    // 距離ティア識別子。(viewerSessionId, entityId) ごとに保存し、PublishMovementUpdate の送信間引きに使う。
    private const byte TierNear = 0;
    private const byte TierMid  = 1;
    private const byte TierFar  = 2;

    [Header("Distance-Tiered Movement Update Rate")]
    [Tooltip("この距離(m)以下は近距離ティア（毎tick配信）。")]
    [Min(0f)]
    [SerializeField] private float nearTierMaxDistance = 15f;
    [Tooltip("この距離(m)以下（かつ近距離ティアを超える）は中距離ティア。")]
    [Min(0f)]
    [SerializeField] private float midTierMaxDistance = 30f;
    [Tooltip("近距離ティアの配信間隔（tick数）。1 なら間引きなし。")]
    [Min(1)]
    [SerializeField] private int nearTierDivisor = 1;
    [Tooltip("中距離ティアの配信間隔（tick数）。3 で 30Hz tick 時 約10Hz相当。")]
    [Min(1)]
    [SerializeField] private int midTierDivisor = 3;
    [Tooltip("遠距離ティアの配信間隔（tick数）。10 で 30Hz tick 時 約3Hz相当。")]
    [Min(1)]
    [SerializeField] private int farTierDivisor = 10;

    /// <summary>viewerSessionId → (entityId → 距離ティア)。可視集合から外れたエンティティは忘れず削除する。</summary>
    private readonly Dictionary<string, Dictionary<int, byte>> _visibilityTiersBySession = new();
    /// <summary>viewerSessionId → 次回 PublishMovementUpdate で間引きを無視して強制送信すべき entityId 集合。</summary>
    private readonly Dictionary<string, HashSet<int>> _pendingImmediateSendBySession = new();

    /// <summary>エンティティID → Addressables プレハブキー。徘徊敵や矢などセッションを持たない NPC を興味管理の対象として個別登録する。</summary>
    private readonly Dictionary<int, string> _npcEntities = new();
    private readonly Dictionary<int, AdminObjectStatePacket> _adminObjectStates = new();
    private readonly Dictionary<string, (Vector3 Center, float Radius, float ExpiresAt)> _adminObservationsBySession = new();

    /// <summary>
    /// エンティティID → Addressables プレハブキー。別ゾーンが権威を持つ表示専用ゴースト。
    /// NPC と同様に興味管理へ乗るが、ゾーン境界転送や戦闘の対象にはならない（_npcEntities とは分離して管理する）。
    /// </summary>
    private readonly Dictionary<int, string> _ghostEntities = new();

    // 空間グリッドおよび一時コレクションの再利用バッファ（#26 対応: GC アロケーションとペア計算の削減）
    private readonly SpatialGrid _playerGrid = new(50f);
    private readonly SpatialGrid _npcGrid = new(50f);
    private readonly SpatialGrid _ghostGrid = new(50f);
    private readonly List<string> _activeSessionsBuffer = new();
    private readonly List<int> _spatialQueryResultBuffer = new();
    private readonly List<(int EntityId, float SqrDistance, Vector3 Position)> _candidatesBuffer = new();
    private readonly List<(int EntityId, float SqrDistance, Vector3 Position)> _ghostCandidatesBuffer = new();
    private readonly HashSet<int> _desiredBuffer = new();
    private readonly Dictionary<int, float> _sqrDistanceBuffer = new();
    private readonly List<int> _noLongerVisibleBuffer = new();

    /// <summary>逆引きで引いた閲覧者を控える先。配信中に可視集合が変わっても回し続けられるようにする。</summary>
    private readonly List<string> _viewerScratchBuffer = new();

    /// <summary>
    /// 宛先ごとの包みを毎回作らないための使い回し。送信は <c>processor.Write</c> →
    /// <c>peer.Send</c> と同期に完結するので、呼び出しから戻れば中身は保持されていない。
    /// 送信の途中で同じインスタンスへ別の宛先を詰めることが無いよう、再入する経路を作らないこと。
    /// </summary>
    private readonly TargetedPacket _reusableTargetedPacket = new();

    /// <summary><see cref="SerializeGameplayPacket{T}"/> が返す共有ペイロード。長さが変わったときだけ取り直す。</summary>
    private byte[] _serializedPayloadBuffer = System.Array.Empty<byte>();
    private readonly TargetedMovementSnapshotPacket _reusableMovementSnapshotPacket = new();

    // 表示対象の分散選択。作業バッファをインスタンスで使い回すため、Player 用とゴースト用で共有する
    // （どちらの戻り値も次の呼び出しまでに読み切っている）。
    private readonly SpatiallyDistributedSelector _interestSelector = new();

    /// <summary>このゾーンサーバーの整数ゾーン ID。</summary>
    public int ZoneIntId => zoneIntId;

    /// <summary>ZoneManager 登録単位の現在の実体ID。</summary>
    public string ZoneIncarnationId => _registrar != null ? _registrar.ZoneId : string.Empty;

#if UNITY_EDITOR
    /// <summary>
    /// 専用 Adventure server scene の決定的生成時にだけ使う、強型の serialized 設定入口です。
    /// ClientToServerSceneConverter の直後は generic SerializedObject 経由の cross-assembly
    /// ScriptableObject PPtr が失われうるため、layout を private field へ直接代入します。
    /// </summary>
    public void ConfigureAdventureWorldForEditor(AdventureWorldLayout layout, int configuredZoneIntId,
        Vector3 respawnPosition, float respawnDelaySeconds)
    {
        adventureWorldLayout = layout ?? throw new ArgumentNullException(nameof(layout));
        zoneIntId = configuredZoneIntId;
        playerRespawnPosition = respawnPosition;
        playerRespawnDelaySec = respawnDelaySeconds;
    }
#endif

    /// <summary>少なくとも 1 つの Gateway と接続済みかどうか。</summary>
    public bool HasGatewayConnection => _gatewayPeers.Count > 0;

    /// <summary>
    /// ゴーストストリームへ付けるZoneManager登録IDとローカル観測世代を返します。
    /// 登録前は送信元をfenceできないため配信しません。
    /// </summary>
    public bool TryGetGhostSource(out string zoneManagerId, out long generation)
    {
        zoneManagerId = _registrar != null ? _registrar.ZoneId ?? string.Empty : string.Empty;
        if (string.IsNullOrEmpty(zoneManagerId))
        {
            generation = 0;
            return false;
        }

        if (!string.Equals(zoneManagerId, _lastGhostSourceManagerId, StringComparison.Ordinal))
        {
            _lastGhostSourceManagerId = zoneManagerId;
            long observedUtc = DateTime.UtcNow.Ticks;
            _ghostSourceGeneration = observedUtc > _ghostSourceGeneration
                ? observedUtc
                : _ghostSourceGeneration + 1;
        }

        generation = _ghostSourceGeneration;
        return true;
    }

    [Header("Drain (Planned Shutdown)")]
    [Tooltip("drain 中、残存プレイヤーへ再度ゾーン転送要求を出す間隔（秒）。" +
        "Gateway 側で転送中の重複要求は無視されるため、退避が完了するまで安全に繰り返せる。")]
    [Min(0.5f)]
    [SerializeField] private float drainWaveIntervalSec = 3f;

    [Tooltip("退避が1人も進まないときに間隔を伸ばす上限（秒）。退避先が居ない状況で、" +
        "全員分の転送要求を短周期で撃ち続けて ZoneManager を無駄に叩かないようにする。")]
    [Min(1f)]
    [SerializeField] private float drainWaveMaxIntervalSec = 15f;

    private bool _isDraining;
    private float _lastDrainWaveTime = float.NegativeInfinity;
    private float _drainWaveInterval;
    private int _lastDrainWaveRemaining = -1;
    private readonly List<string> _drainSessionSnapshot = new();

    /// <summary>計画的終了（drain）が進行中かどうか。ZoneDrainController が終了判定に参照する。</summary>
    public bool IsDraining => _isDraining;
    internal void BeginOutboxShutdown()
    {
        if (_outboxShutdownStarted) return;
        _outboxShutdownStarted = true;
        _outboxAdmission?.Dispose();
        _outboxAdmission = null;
        var pending = new List<PendingRemoteInitialJoin>(_pendingRemoteInitialJoins.Values);
        foreach (PendingRemoteInitialJoin join in pending) AbortRemoteInitialAdmission(join, "OutboxShutdown");
        _outboxRuntimeHost?.Dispose();
    }
    internal bool PumpOutboxShutdown()
    {
        return _outboxRuntimeHost == null || _outboxRuntimeHost.ShutdownCompleted;
    }

    /// <summary>
    /// 計画的終了（drain）を開始する。以後、在席プレイヤーを同じゾーン名の別インスタンスへ
    /// シームレス移送する。移送要求は FixedUpdate で周期的に再発行され（Gateway 側で転送中の
    /// 重複要求は無視される）、全員が退出するまで繰り返す。冪等。
    /// </summary>
    public void BeginDrain()
    {
        if (_isDraining) return;
        _isDraining = true;
        _lastDrainWaveTime = float.NegativeInfinity; // 次の FixedUpdate で即座に第一波を出す
        _drainWaveInterval = drainWaveIntervalSec;
        _lastDrainWaveRemaining = -1;
        Debug.Log($"[GatewayConnector] Drain started: zone={(_registrar != null ? _registrar.ZoneName : "?")}, activePlayers={ActivePlayerCount}");
    }

    /// <summary>
    /// 進行中の計画的終了（drain）を取り消し、通常運用へ戻す。以後の転送要求の再発行を止める。
    /// 運用者が undrain した場合にだけ呼ばれる（Pod 終了に伴う drain は取り消せない）。冪等。
    /// </summary>
    public void EndDrain()
    {
        if (!_isDraining) return;
        _isDraining = false;
        Debug.Log($"[GatewayConnector] Drain cancelled: zone={(_registrar != null ? _registrar.ZoneName : "?")}, activePlayers={ActivePlayerCount}");
    }

    /// <summary>
    /// drain 中に呼ばれ、まだ在席する（プレウォームでない）全プレイヤーへ、現在位置・速度で
    /// 自ゾーン名を宛先としたゾーン転送要求を再発行する。ZoneManager が drain 中の自分を候補から
    /// 除外するため、別インスタンスが選ばれてシームレスに退避する。
    /// </summary>
    private void TickDrain()
    {
        float now = Time.unscaledTime;
        if (now - _lastDrainWaveTime < _drainWaveInterval)
            return;
        _lastDrainWaveTime = now;

        string targetZoneName = _registrar != null ? _registrar.ZoneName : string.Empty;

        _drainSessionSnapshot.Clear();
        foreach (var pair in _sessionEntities)
        {
            if (!_prewarmedSessions.Contains(pair.Key))
                _drainSessionSnapshot.Add(pair.Key);
        }

        foreach (string sessionId in _drainSessionSnapshot)
        {
            if (!TryGetEntityPosition(sessionId, out Vector3 position))
                continue;
            // 宛先に自ゾーン名を指定。drain 中の自分は GetZone から除外されるため別インスタンスが選ばれる。
            RequestZoneTransfer(sessionId, position, GetSessionVelocity(sessionId), targetZoneName);
        }

        int remaining = _drainSessionSnapshot.Count;
        if (remaining == 0)
            return;

        // 退避が1人も進んでいないなら、退避先が居ない（GetZone が Found=false を返し続けている）公算が高い。
        // 短周期で全員分の転送要求を撃ち続けても ZoneManager を無駄に叩くだけなので間隔を伸ばす。
        // 1人でも減っていれば退避は機能しているため、初期間隔へ戻して一気に捌く。
        bool progressed = _lastDrainWaveRemaining < 0 || remaining < _lastDrainWaveRemaining;
        _drainWaveInterval = progressed
            ? drainWaveIntervalSec
            : Mathf.Min(_drainWaveInterval * 2f, Mathf.Max(drainWaveIntervalSec, drainWaveMaxIntervalSec));
        _lastDrainWaveRemaining = remaining;

        Debug.Log($"[GatewayConnector] Drain wave: reissued transfer for {remaining} player(s), " +
                  $"zone={targetZoneName}, nextWaveInSec={_drainWaveInterval:0.#}");
    }

    /// <summary>
    /// セッションのプレイヤーエンティティから現在速度を取得します。未解決時は静止扱い。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <returns>現在速度。取得できない場合は <see cref="Vector3.zero"/>。</returns>
    private Vector3 GetSessionVelocity(string sessionId)
    {
        if (!_sessionEntities.TryGetValue(sessionId, out int entityId))
            return Vector3.zero;
        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        if (entity != null && entity.TryGetComponent(out PlayerMovement movement))
            return movement.Velocity;
        return Vector3.zero;
    }

    private readonly struct PlayerInterestSettings
    {
        public PlayerInterestSettings(float visibilityDistance, int maxOtherPlayers)
        {
            VisibilityDistance = visibilityDistance;
            MaxOtherPlayers = maxOtherPlayers;
        }

        public float VisibilityDistance { get; }
        public int MaxOtherPlayers { get; }
    }

    /// <summary>内部パケットシリアライズ用（SendTargetedPacket 専用）。</summary>
    private readonly NetDataWriter _innerWriter = new();

    internal bool TryConfigureBoundedEventNetwork(NetManager manager, out NetPacketProcessor eventProcessor)
    {
        eventProcessor = null;
        if (!HasOutboxAdmissionIntent()) return false;
        if (manager == null) throw new ArgumentNullException(nameof(manager));

        string configured = Environment.GetEnvironmentVariable(MaximumActivePlacementsEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(configured) || !int.TryParse(configured, out int resolved) || resolved <= 0)
            throw new InvalidOperationException(MaximumActivePlacementsEnvironmentVariable + " is required for remote Zone outbox mode.");
        if (zoneOutboxMaximumActivePlacements != 0 && zoneOutboxMaximumActivePlacements != resolved)
            throw new InvalidOperationException(MaximumActivePlacementsEnvironmentVariable + " must match the Zone outbox capacity.");

        string configuredPeers = Environment.GetEnvironmentVariable(MaximumCurrentGatewayPeersEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(configuredPeers) || !int.TryParse(configuredPeers, out int maximumCurrentGatewayPeers) || maximumCurrentGatewayPeers <= 0)
            throw new InvalidOperationException(MaximumCurrentGatewayPeersEnvironmentVariable + " is required for remote Zone outbox mode.");

        zoneOutboxMaximumActivePlacements = resolved;
        try
        {
            _boundedEventNetworkPolicy = new BoundedEventChannelPolicy(
                new BoundedEventChannelCapacity(resolved, maximumCurrentGatewayPeers),
                BoundedEventChannelPolicy.PacketHash<ZoneProgressEventTerminal2Packet>());
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidOperationException("Remote Zone event-channel capacity is invalid.", exception);
        }
        _boundedEventPacketProcessor = new NetPacketProcessor();
        _boundedEventPacketProcessor.SubscribeReusable<ZoneProgressEventTerminal2Packet, NetPeer>(OnZoneProgressTerminal2);
        manager.ConfigureChannelThreeFragmentPolicy(_boundedEventNetworkPolicy);
        eventProcessor = _boundedEventPacketProcessor;
        return true;
    }

    private bool TryActivateBoundedEventPeer(NetPeer peer)
    {
        if (_boundedEventNetworkPolicy == null) return true;
        if (peer == null || peer.Mtu != BoundedEventChannelCapacity.FixedMtu || !_boundedEventNetworkPolicy.Prepare(peer)) return false;
        try
        {
            if (_server != null && _server.NetManager.ActivateChannelThree(peer)) return true;
        }
        catch { }
        _boundedEventNetworkPolicy.Invalidate(peer);
        try { _server?.NetManager.PurgeChannelThreeFragments(peer); } catch { }
        return false;
    }

    private void InvalidateBoundedEventPeer(NetPeer peer)
    {
        if (peer == null || _boundedEventNetworkPolicy == null) return;
        _boundedEventNetworkPolicy.Invalidate(peer);
        try { _server?.NetManager.PurgeChannelThreeFragments(peer); } catch { }
    }

    internal void InvalidateAllBoundedEventPeers()
    {
        if (_boundedEventNetworkPolicy == null) return;
        var peers = new List<NetPeer>(_gatewayPeers);
        foreach (NetPeer peer in peers) InvalidateBoundedEventPeer(peer);
    }

    /// <summary>
    /// 同一 GameObject 上のサーバー・登録情報を取得し、Gateway 制御パケットを受信できるよう自身を登録します。
    /// </summary>
    private void Awake()
    {
        _server    = GetComponent<Server>();
        _registrar = GetComponent<ZoneManagerRegistrar>();
        _server.AddPacketHandler(this);
        // 同名ゾーンを複数インスタンス動かす場合（drain による退避先を確保するため）、各インスタンスの
        // zoneIntId は一意でなければならない。合成エンティティ ID の上位8bit と Gateway の整数ゾーンIDキーが
        // 衝突すると、ルーティングとエンティティ管理が破綻する。
        // 解決順: 起動引数 -zoneIntId → 環境変数 ZONE_INT_ID → シリアライズ値。
        zoneIntId = ResolveZoneIntId(zoneIntId);
        _logicalZoneName = LaunchArgs.GetString("-zoneName", _registrar != null ? _registrar.ZoneName : "Zone_Default");
        _serverInstanceKey = zoneIntId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _guardianKillOutbox = GuardianKillOutbox.Load(BuildGuardianOutboxPath(
            Application.persistentDataPath, _logicalZoneName, _serverInstanceKey));
        if (!_guardianKillOutbox.IsOperational)
            Debug.LogError("[GatewayConnector] Guardian kill outbox is fail-closed; guardian progress reports are disabled.");

        // サーバー間シークレットも同様に外から注入する（docs/system-gap-analysis.md 3.1）。
        serverSecret = NetworkEndpointConfig.ResolveServerSecret(serverSecret);
        Server.WarnIfDevelopmentDefaultSecret(nameof(serverSecret), serverSecret);
        _outboxProtocolConfigured = HasOutboxAdmissionIntent();

        // 発行するエンティティ ID の上位 8bit にゾーン ID を埋め込み、ゾーン間の ID 衝突を防ぐ（設計 §7）。
        NetworkEntityManager.ConfigureServerZoneId(zoneIntId);
    }

    /// <summary>
    /// zoneIntId を 起動引数 -zoneIntId → 環境変数 ZONE_INT_ID → シリアライズ値 の順で解決します。
    /// 合成エンティティ ID の仕様に合わせて 0〜255 にクランプします。
    /// </summary>
    /// <param name="fallback">どちらの上書きも無い場合に用いるシリアライズ値。</param>
    /// <returns>解決した zoneIntId（0〜255）。</returns>
    private static int ResolveZoneIntId(int fallback)
    {
        int fromArgs = LaunchArgs.GetInt("-zoneIntId", int.MinValue);
        if (fromArgs != int.MinValue)
            return Mathf.Clamp(fromArgs, 0, 255);

        string env = System.Environment.GetEnvironmentVariable("ZONE_INT_ID");
        if (!string.IsNullOrEmpty(env) && int.TryParse(env, out int fromEnv))
            return Mathf.Clamp(fromEnv, 0, 255);

        return Mathf.Clamp(fallback, 0, 255);
    }

    /// <summary>論理 zone と server instance ごとの衝突しない durable outbox パスを返します。</summary>
    internal static string BuildGuardianOutboxPath(string persistentDataPath, string zoneName, string serverInstanceKey)
    {
        if (string.IsNullOrWhiteSpace(persistentDataPath) || string.IsNullOrWhiteSpace(zoneName) ||
            string.IsNullOrWhiteSpace(serverInstanceKey))
        {
            throw new ArgumentException("Guardian outbox identity is required.");
        }

        return Path.Combine(persistentDataPath, "guardian-kill-outbox",
            "zone-" + StablePathToken(zoneName), "instance-" + StablePathToken(serverInstanceKey),
            "guardian-kill-outbox.json");
    }

    private static string StablePathToken(string value)
    {
        using SHA256 hash = SHA256.Create();
        byte[] bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(value));
        return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
    }

    /// <summary>
    /// Gateway 切断時に、その接続が所有していたセッションをまとめて後始末できるようイベントを購読します。
    /// </summary>
    private void Start()
    {
        _server.PeerDisconnected += OnGatewayDisconnected;
        _ordinaryAdmissionWatchStartUnscaledTime = Time.unscaledTime;
        _outboxAdmission = TryCreateOutboxAdmission();
        if (_outboxAdmission == null && HasOutboxAdmissionIntent())
        {
            Debug.LogError("[GatewayConnector] outbox admission intent detected (env/scene values set) but " +
                "_outboxAdmission is null after TryCreateOutboxAdmission — remote ClientJoin2 will be rejected fail-closed.");
        }
        if (_outboxAdmission != null && !TryConfigureProductionTransfer() && !Application.isEditor)
            throw new InvalidOperationException("Remote transfer orchestration configuration is incomplete.");
    }

    /// <summary>
    /// 興味集合の全体再計算を interestRefreshIntervalSec 周期で実行します。
    /// 移動配信に依存しない周期駆動にすることで、全プレイヤーが静止中でも
    /// 新規参加者が既存プレイヤーの可視集合へ確実に反映されます。
    /// </summary>
    private void FixedUpdate()
    {
        UpdateBoundedEventNetworkMetrics();
        DrainRemoteOutboxAdmission();
        ProcessPendingPlayerRespawns();
        ReportPlayerVitals();
        RetryPendingGuardianKills();
        if (_isDraining)
            TickDrain();

        float now = Time.unscaledTime;
        if (now - _lastMovementInterestRefreshTime < interestRefreshIntervalSec)
            return;

        _lastMovementInterestRefreshTime = now;

        using var phase = ZoneServerMetrics.MeasureFramePhase(ZoneFramePhase.Interest);
        RefreshAllInterests();
    }

    private void UpdateBoundedEventNetworkMetrics()
    {
        BoundedEventChannelPolicy policy = _boundedEventNetworkPolicy;
        if (policy == null) return;
        ZoneServerMetrics.UpdateBoundedEventNetwork(
            policy.CurrentAssemblies,
            policy.PeakAssemblies,
            policy.CurrentAssemblyBytes,
            policy.PeakAssemblyBytes,
            policy.CurrentReorderBytes,
            policy.PeakReorderBytes,
            policy.RejectCount,
            policy.ExpiryCount);
    }

    /// <summary>
    /// 担当プレイヤーの HP を Gateway へ報告します。
    ///
    /// パーティ画面では別ゾーンのメンバーの HP も出す。そのメンバーのエンティティは
    /// 相手のクライアントには存在しないため、Gateway が集約するしかない。
    ///
    /// 毎フレームではなく一定間隔で、しかも**前回から変わったぶんだけ**送る。
    /// ボット 500 体の検証では、変化の有無を見ないと接続数ぶんの制御パケットが
    /// 毎フレーム流れてしまう。
    /// </summary>
    private void ReportPlayerVitals()
    {
        float now = Time.unscaledTime;
        if (now < _nextVitalsReportTime)
            return;

        _nextVitalsReportTime = now + VitalsReportIntervalSec;

        using var phase = ZoneServerMetrics.MeasureFramePhase(ZoneFramePhase.Vitals);

        foreach (KeyValuePair<int, string> pair in _entitySessions)
        {
            int entityId = pair.Key;
            string sessionId = pair.Value;

            if (_prewarmedSessions.Contains(sessionId))
                continue;

            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity == null || !entity.TryGetComponent(out EntityHealth health))
                continue;

            if (_reportedHealth.TryGetValue(entityId, out int last) && last == health.CurrentHealth)
                continue;

            if (!_sessionGateways.TryGetValue(sessionId, out NetPeer gatewayPeer))
                continue;

            _reportedHealth[entityId] = health.CurrentHealth;
            _server.SendControlPacket(gatewayPeer, new PlayerVitalsReportPacket
            {
                SessionId = sessionId,
                CurrentHealth = health.CurrentHealth,
                MaxHealth = health.MaxHealth,
                TransferSequence = _sessionTransferSequences.TryGetValue(sessionId, out int transferSequence) ? transferSequence : 0,
            });
        }
    }

    /// <summary>
    /// シーン破棄後に切断コールバックが残らないよう、Server からイベント購読を解除します。
    /// </summary>
    private void OnDestroy()
    {
        InvalidateAllBoundedEventPeers();
        if (_server != null)
            _server.PeerDisconnected -= OnGatewayDisconnected;
        var pending = new List<PendingRemoteInitialJoin>(_pendingRemoteInitialJoins.Values);
        foreach (PendingRemoteInitialJoin join in pending)
            AbortRemoteInitialAdmission(join, "ConnectorDestroyed");
        foreach (PreparedRemoteTransferAdmission prepared in new List<PreparedRemoteTransferAdmission>(_preparedRemoteTransfers.Values))
            RevokePreparedRemoteTransfer(prepared, "ConnectorDestroyed");
        _earlyTransferHandoffs.Clear();
        _negativeRemoteInitialAdmissionRetries.Clear();
        // Entries are created only for coordinator-retained proofs.  A proof is removed by its
        // exact Ack; shutdown clears the remaining bounded retry transport state with it.
        _cleanupProofRetries.Clear();
        _gatherPermitControlRetries.Clear();
        _gatherPermitControlRetryByPermit.Clear();
        _gatherPermitRecoveryPeers.Clear();
        _normalCloseControlRetries.Clear();
        _normalCloseControlRetryByPlacement.Clear();
        _sourceRetireControlRetries.Clear();
        _sourceRetireControlRetryByPlacement.Clear();
        _sourceRetireLocalLeaves.Clear();
        _normalRetirementAppliedControlRetries.Clear();
        _normalRetirementAppliedControlRetryByPlacement.Clear();
        _outboxAdmission?.Dispose();
        _outboxRuntimeHost?.Dispose();
        _outboxInitializationCleanupHost?.Dispose();
    }

    /// <summary>
    /// Gateway の識別、ゾーン登録応答、参加・退出通知を対応するセッション処理へ割り当てます。
    /// </summary>
    /// <param name="processor">パケットを処理するプロセッサ。</param>
    public void RegisterPacketHandlers(NetPacketProcessor processor)
    {
        processor.SubscribeReusable<GatewayHelloPacket, NetPeer>(OnGatewayHello);
        processor.SubscribeReusable<ZoneRegisterAckPacket, NetPeer>(OnZoneRegisterAck);
        processor.SubscribeReusable<GuardianKillAckPacket, NetPeer>(OnGuardianKillAck);
        processor.SubscribeReusable<ClientJoinPacket, NetPeer>(OnClientJoin);
        processor.SubscribeReusable<ClientJoin2Packet, NetPeer>(OnClientJoin2);
        processor.SubscribeReusable<ZoneInitialAdmissionCancel2Packet, NetPeer>(OnInitialAdmissionCancel2);
        processor.SubscribeReusable<ZoneInitialAdmissionCleanupAck2Packet, NetPeer>(OnInitialAdmissionCleanupAck2);
        processor.SubscribeReusable<ZoneAdmissionCommitted2Packet, NetPeer>(OnAdmissionCommitted2);
        processor.SubscribeReusable<ZoneTransferSkillHandoff2Packet, NetPeer>(OnTransferSkillHandoff2);
        processor.SubscribeReusable<ZoneTransferDrainBegin2Packet, NetPeer>(OnTransferDrainBegin2);
        processor.SubscribeReusable<ZoneTransferDrainAbort2Packet, NetPeer>(OnTransferDrainAbort2);
        processor.SubscribeReusable<ZoneTransferCommit2Packet, NetPeer>(OnTransferCommit2);
        processor.SubscribeReusable<ZoneTransferRetirementAppliedReceipt2Packet, NetPeer>(OnTransferRetirementAppliedReceipt2);
        processor.SubscribeReusable<ZoneGatherPermitRequest2Packet, NetPeer>(OnZoneGatherPermitRequest2);
        processor.SubscribeReusable<StarterTownServiceValidateRequestPacket, NetPeer>(OnStarterTownServiceValidateRequest);
        processor.SubscribeReusable<ZoneLifecycleRecoveryOwnerBindingReply2Packet, NetPeer>(OnLifecycleRecoveryOwnerBindingReply2);
        processor.SubscribeReusable<ZoneLifecycleRecoveryCreateClaimAck2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryClaimAck2(packet, peer, LifecycleRecoveryWirePacketKind.CreateClaimAck));
        processor.SubscribeReusable<ZoneLifecycleRecoveryTakeoverClaimAck2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryClaimAck2(packet, peer, LifecycleRecoveryWirePacketKind.TakeoverClaimAck));
        processor.SubscribeReusable<ZoneLifecycleRecoveryCheckpointAck2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryClaimAck2(packet, peer, LifecycleRecoveryWirePacketKind.CheckpointAck));
        processor.SubscribeReusable<ZoneLifecycleRecoveryLocatedClaimAck2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryClaimAck2(packet, peer, LifecycleRecoveryWirePacketKind.LocatedClaimAck));
        processor.SubscribeReusable<ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryClaimAck2(packet, peer, LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck));
        processor.SubscribeReusable<ZoneLifecycleRecoveryCloseBegin2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryCommand2(packet, peer, LifecycleRecoveryWirePacketKind.RecoveryCloseBegin));
        processor.SubscribeReusable<ZoneLifecycleRecoveryLifecycleResultAck2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryCommand2(packet, peer, LifecycleRecoveryWirePacketKind.LifecycleResultAck));
        processor.SubscribeReusable<ZoneLifecycleRecoveredGatherResult2Packet, NetPeer>((packet, peer) => OnLifecycleRecoveryCommand2(packet, peer, LifecycleRecoveryWirePacketKind.RecoveredGatherResult));
        processor.SubscribeReusable<ZoneLifecycleRecoveredEventAck2Packet, NetPeer>((packet, peer) =>
        {
            if (_lifecycleRecovery == null || !IsCurrentOutboxPeer(peer)) return;
            _lifecycleRecovery.OnRecoveredEventAck(peer, packet);
        });
        processor.SubscribeReusable<ZoneGatherPermitRecoveryClaim2, NetPeer>(OnZoneGatherPermitRecoveryClaim2);
        processor.SubscribeReusable<ZoneGatherPermitRelease2Packet, NetPeer>(OnZoneGatherPermitRelease2);
        processor.SubscribeReusable<ZoneNormalCloseBegin2Packet, NetPeer>(OnZoneNormalCloseBegin2);
        processor.SubscribeReusable<ZoneSourceRetire2Packet, NetPeer>(OnZoneSourceRetire2);
        processor.SubscribeReusable<ZoneSourceRetireConfirm2Packet, NetPeer>(OnZoneSourceRetireConfirm2);
        processor.SubscribeReusable<ZoneNormalRetirementAppliedReceipt2Packet, NetPeer>(OnNormalRetirementAppliedReceipt2);
        processor.SubscribeReusable<ClientLeavePacket, NetPeer>(OnClientLeavePacket);
        processor.SubscribeReusable<NpcTransferPacket, NetPeer>(OnNpcTransfer);
        processor.SubscribeReusable<PlayerInterestSettingsPacket>(OnPlayerInterestSettings);
        processor.SubscribeReusable<PlayerCombatStatsUpdatePacket, NetPeer>(OnPlayerCombatStatsUpdate);
        processor.SubscribeReusable<ExecuteSkillPacket, NetPeer>(OnExecuteSkill);
        processor.SubscribeReusable<AdventureZoneInteractionRequestPacket, NetPeer>(OnAdventureZoneInteractionRequest);
    }

    // -------------------------------------------------------------------------
    // Gateway 接続 / 切断
    // -------------------------------------------------------------------------

    /// <summary>
    /// Gateway がアウトバウンド接続してきたとき（Approach C）に受信する。
    /// 検証後 ZoneRegisterPacket を返送して Gateway に自身を登録させる。
    /// </summary>
    private void OnGatewayHello(GatewayHelloPacket packet, NetPeer peer)
    {
        if (packet.ServerSecret != serverSecret)
        {
            Debug.LogWarning("[GatewayConnector] GatewayHello: invalid server secret.");
            return;
        }

        if (!TryActivateBoundedEventPeer(peer))
        {
            Debug.LogWarning($"[GatewayConnector] TryActivateBoundedEventPeer failed for {peer.Address}:{peer.Port}: " +
                $"mtu={peer.Mtu}, expectedMtu={BoundedEventChannelCapacity.FixedMtu}");
            peer.Disconnect();
            return;
        }
        _gatewayPeers.Add(peer);
        if (_boundedEventNetworkPolicy != null && !_boundedEventNetworkPolicy.PublishPreparedCurrent(peer))
        {
            _gatewayPeers.Remove(peer);
            InvalidateBoundedEventPeer(peer);
            peer.Disconnect();
            return;
        }
        AttachOutboxPeer(peer);
        SendZoneRegisterPacket(peer);
        RequestInitialAdmissionCleanupProofRetry();
        RequestNegativeInitialAdmissionRetry();
        // Gateway 登録のたびに「ordinary admission がまだ閉じたまま」監視の起点をリセットする。
        _ordinaryAdmissionWatchStartUnscaledTime = Time.unscaledTime;
        _ordinaryAdmissionStillClosedWarningLogged = false;
        Debug.Log($"[GatewayConnector] Gateway connected: {peer.Address}:{peer.Port} (total={_gatewayPeers.Count})");
    }

    /// <summary>
    /// Gateway 側でゾーン登録が受理されたかを確認し、接続ごとの登録結果をログへ残します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    /// <param name="peer">通信相手の peer。</param>
    private void OnZoneRegisterAck(ZoneRegisterAckPacket packet, NetPeer peer)
    {
        if (packet.Accepted)
        {
            _registeredGatewayPeers.Add(peer);
            BindLifecycleRecoveryPeer(packet, peer);
            RebindTransferRetirementApplied(peer);
            RebindNormalRetirementApplied(peer);
            _outboxRuntimeHost?.RequestGatherPermitRecoveryOffers();
            Debug.Log($"[GatewayConnector] Registered with Gateway {peer.Address}: zoneId={packet.ZoneId}");
            RetryPendingGuardianKills();
        }
        else
        {
            _registeredGatewayPeers.Remove(peer);
            Debug.LogWarning($"[GatewayConnector] Gateway {peer.Address} rejected registration: {packet.Reason}");
        }
    }

    /// <summary>永続化済み guardian 撃破だけを取り除く。ack は撃破時点の durable Zone ID と照合する。</summary>
    private void OnGuardianKillAck(GuardianKillAckPacket packet, NetPeer peer)
    {
        if (_guardianKillOutbox == null || !_guardianKillOutbox.IsOperational ||
            !_registeredGatewayPeers.Contains(peer) || packet.GuardianKillSequence <= 0 ||
            string.IsNullOrWhiteSpace(packet.GuardianProducerId))
        {
            return;
        }

        try
        {
            _guardianKillOutbox.Ack(packet.GuardianProducerId, packet.GuardianKillSequence);
        }
        catch (Exception exception)
        {
            Debug.LogError($"[GatewayConnector] Guardian kill ack persistence failed: {exception.GetType().Name}");
        }
    }

    /// <summary>Gateway が guardian の killer entity を session/user に照合できるよう、spawn ごとに再通知します。</summary>
    private void SendPlayerEntityBinding(string sessionId, int entityId)
    {
        if (entityId < 0 || !_sessionGateways.TryGetValue(sessionId, out NetPeer peer) ||
            !_sessionUsers.TryGetValue(sessionId, out string userId) || string.IsNullOrWhiteSpace(userId))
        {
            return;
        }

        _server.SendControlPacket(peer, new PlayerEntityBindingPacket
        {
            SessionId = sessionId,
            UserId = userId,
            EntityId = entityId,
        });
    }

    /// <summary>
    /// Gateway が切断したとき、その Gateway に属していたセッションをすべて削除する。
    /// </summary>
    private void OnGatewayDisconnected(NetPeer peer)
    {
        _lifecycleRecovery?.UnbindPeer(peer);
        _frozenRegistrations.Remove(peer);
        InvalidateBoundedEventPeer(peer);
        foreach (SourceRetireControlRetry retry in _sourceRetireControlRetries) if (retry.CurrentPeer == peer) retry.CurrentPeer = null;
        foreach (NormalCloseControlRetry retry in _normalCloseControlRetries) if (retry.CurrentPeer == peer) retry.CurrentPeer = null;
        foreach (TransferDrainControlRetry retry in _transferDrainControlRetries) if (retry.CurrentPeer == peer) retry.CurrentPeer = null;
        foreach (NormalRetirementAppliedControlRetry retry in _normalRetirementAppliedControlRetries) if (retry.CurrentPeer == peer) retry.CurrentPeer = null;
        foreach (NegativeRemoteInitialAdmissionRetry retry in _negativeRemoteInitialAdmissionRetries.Values) if (retry.Peer == peer) retry.Peer = null;
        foreach(GatherPermitRecoveryPeer recovery in _gatherPermitRecoveryPeers.Values)
            if(recovery.Peer==peer)
            {
                _outboxRuntimeHost?.GatherPermits?.TryUnbindRecoveryClaim(recovery.Claim);
                recovery.Peer=null;
            }
        foreach(GatherPermitControlRetry retry in _gatherPermitControlRetries)if(retry.CurrentPeer==peer)retry.CurrentPeer=null;
        foreach (PreparedRemoteTransferAdmission prepared in new List<PreparedRemoteTransferAdmission>(_preparedRemoteTransfers.Values))
            if (prepared.Peer == peer) RevokePreparedRemoteTransfer(prepared, "GatewayDisconnected");
        foreach (EarlyTransferHandoff early in _earlyTransferHandoffs.Values)
            if (early.Peer == peer) early.Peer = null;
        _outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext disconnectedTrusted);
        if (_outboxTransportPeers.TryGetValue(peer, out ZoneOutboxTransportConnectionContext transportContext)) _outboxEventSender?.NotifyDisconnected(transportContext);
        _outboxEventTransport?.Detach(peer); _outboxTrustedPeers.Remove(peer); _outboxTransportPeers.Remove(peer);
        if (!_gatewayPeers.Remove(peer)) return;
        PromoteOutboxPeers();
        _registeredGatewayPeers.Remove(peer);

        // 切断した Gateway に属するセッションを収集してクリーンアップ
        var dead = new List<string>();
        foreach (var kv in _sessionGateways)
        {
            if (kv.Value == peer) dead.Add(kv.Key);
        }

        foreach (var sid in dead)
            OnClientLeave(sid);

        var pending = new List<string>();
        foreach (var pair in _pendingRemoteInitialJoins)
            if (pair.Value.Peer == peer) pending.Add(pair.Key);
        foreach (string sessionId in pending)
        {
            PendingRemoteInitialJoin join = _pendingRemoteInitialJoins[sessionId];
            if (join.Packet.AdmissionPurpose == "Transfer" && join.TransferHandoff == null && join.Ready == null && !join.DurableActive)
            {
                // A Join-first Transfer has opened no journal, but it is still the bounded
                // unresolved admission obligation. Transport loss only unbinds its peer; a later
                // exact current C2 replay may rebind it without creating a second A slot.
                join.Peer = null;
                continue;
            }
            if (join.Packet.AdmissionPurpose == "Initial" && !join.DurableActive && join.Committed != null && disconnectedTrusted != null &&
                _outboxAdmission?.TryDetachCommittedInitialForReconnect(join.Packet, disconnectedTrusted) == true)
            {
                // Initial C2 has already been accepted, but its gameplay activation has not been published. Keep its
                // one coordinator-owned slot detached until an exact C2 from a fresh current Gateway rebinds it.
                join.Peer = null;
                continue;
            }
            AbortRemoteInitialAdmission(join, "GatewayDisconnected");
        }

        Debug.Log($"[GatewayConnector] Gateway disconnected: {peer.Address}:{peer.Port}, removed {dead.Count} session(s)");
    }

    // -------------------------------------------------------------------------
    // クライアント参加 / 退室
    // -------------------------------------------------------------------------

    /// <summary>
    /// 通知元がセッションの担当 Gateway である場合だけ、参加世代を無効化してプレイヤーを削除します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    /// <param name="peer">通信相手の peer。</param>
    private void OnClientLeavePacket(ClientLeavePacket packet, NetPeer peer)
    {
        if (_pendingRemoteInitialJoins.TryGetValue(packet.SessionId, out PendingRemoteInitialJoin pending) && pending.Peer == peer)
        {
            if (pending.Packet.AdmissionPurpose == "Transfer" && pending.TransferHandoff == null && pending.Ready == null && !pending.DurableActive)
                return;
            AbortRemoteInitialAdmission(pending, "ClientLeave");
            return;
        }
        if (_preparedRemoteTransfers.TryGetValue(packet.SessionId, out PreparedRemoteTransferAdmission prepared) && prepared.Peer == peer)
        {
            bool gameplayActivated = prepared.GameplayActivated;
            RevokePreparedRemoteTransfer(prepared, "ClientLeave");
            if (!gameplayActivated) return;
        }
        if (!_sessionGateways.TryGetValue(packet.SessionId, out var sessionGateway) ||
            sessionGateway != peer)
            return;

        OnClientLeave(packet.SessionId, packet.IsZoneTransfer);
    }

    /// <summary>
    /// Gateway からクライアントがこのゾーンに参加したことを通知される。
    /// どの Gateway からの参加かを記録し、プレイヤーをスポーンする。
    /// </summary>
    private void OnClientJoin(ClientJoinPacket packet, NetPeer peer)
    {
        _sessionGateways[packet.SessionId] = peer;
        _sessionUserIds[packet.SessionId] = packet.UserId;
        if (_sessionUsers.TryGetValue(packet.SessionId, out string priorUserId) &&
            !string.Equals(priorUserId, packet.UserId, StringComparison.Ordinal) &&
            _sessionsByUser.TryGetValue(priorUserId, out string priorSessionId) &&
            string.Equals(priorSessionId, packet.SessionId, StringComparison.Ordinal))
        {
            _sessionsByUser.Remove(priorUserId);
        }
        _sessionUsers[packet.SessionId] = packet.UserId;
        if (!string.IsNullOrWhiteSpace(packet.UserId))
        {
            if (_sessionsByUser.TryGetValue(packet.UserId, out string previousSessionId) &&
                !string.Equals(previousSessionId, packet.SessionId, StringComparison.Ordinal))
            {
                _sessionUsers.Remove(previousSessionId);
            }
            _sessionUsers[packet.SessionId] = packet.UserId;
            _sessionsByUser[packet.UserId] = packet.SessionId;
        }
        _sessionTransferSequences[packet.SessionId] = packet.TransferSequence;
        int joinVersion = _sessionJoinVersions.TryGetValue(packet.SessionId, out int previousVersion)
            ? previousVersion + 1
            : 1;
        _sessionJoinVersions[packet.SessionId] = joinVersion;
        Debug.Log($"[GatewayConnector] Client joined: sessionId={packet.SessionId}, userId={packet.UserId}, isZoneTransfer={packet.IsZoneTransfer}, isPrewarm={packet.IsPrewarm}, gateway={peer.Address}");
        var transferSpawnPosition = new Vector3(packet.SpawnX, packet.SpawnY, packet.SpawnZ);
        Vector3 spawnPos = ResolveJoinSpawnPosition(
            packet.IsZoneTransfer,
            transferSpawnPosition,
            playerRespawnPosition);
        var velocity = new Vector3(packet.VelocityX, packet.VelocityY, packet.VelocityZ);
        _ = SpawnPlayerAsync(
            packet.SessionId,
            spawnPos,
            velocity,
            packet.CurrentHealth,
            packet.MaxHealth,
            packet.Attack,
            packet.FlatDefense,
            packet.IsZoneTransfer,
            packet.IsPrewarm,
            joinVersion,
            packet.TransferSequence);
    }

    private void OnClientJoin2(ClientJoin2Packet packet, NetPeer peer)
    {
        Debug.Log($"[GatewayConnector] ClientJoin2 received: session={packet?.SessionId}, purpose={packet?.AdmissionPurpose}, zoneGeneration={packet?.ZoneGeneration}");
        if (packet != null && packet.AdmissionPurpose == "Transfer" && _preparedRemoteTransfers.TryGetValue(packet.SessionId, out PreparedRemoteTransferAdmission prepared))
        {
            if (prepared.Peer != peer || !Matches(prepared.Join, packet) || !IsCurrentPreparedRemoteTransfer(prepared))
            {
                LogRemoteInitialJoinRejectionOnce(packet.SessionId, "PreparedTransferMismatch");
                return;
            }
            // The retained cadence owns retransmission. Duplicate joins never amplify or reset it.
            return;
        }
        if (packet != null && packet.AdmissionPurpose == "Transfer" && _pendingRemoteInitialJoins.TryGetValue(packet.SessionId, out PendingRemoteInitialJoin pending))
        {
            if (pending.Peer == peer) return;
            if (pending.Peer != null || pending.TransferHandoff != null || pending.Ready != null || pending.DurableActive ||
                !Matches(pending.Packet, packet) || !_gatewayPeers.Contains(peer) || !IsCurrentOutboxPeer(peer) ||
                !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) || !trusted.IsCurrentAuthenticated(packet))
            {
                LogRemoteInitialJoinRejectionOnce(packet.SessionId, "PendingRemoteInitialJoinMismatch");
                return;
            }
            pending.Peer = peer;
            return;
        }
        BeginRemoteInitialJoin(packet, peer);
    }

    private void OnInitialAdmissionCancel2(ZoneInitialAdmissionCancel2Packet packet, NetPeer peer)
    {
        if (packet == null || string.IsNullOrEmpty(packet.AdmissionAttemptId) || !_gatewayPeers.Contains(peer) || !IsCurrentOutboxPeer(peer) ||
            !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted)) return;
        // Gateway's exact pre-drain TransferAborted Cancel is the semantic acknowledgement for
        // a retained non-Ready result.  It may arrive through a replacement current peer, so do
        // not bind it to the disconnected original peer; authenticate the frozen tuple instead.
        if (_negativeRemoteInitialAdmissionRetries.TryGetValue(packet.AdmissionAttemptId, out NegativeRemoteInitialAdmissionRetry negative) &&
            Matches(negative.Join, packet) && trusted.IsCurrentAuthenticated(negative.Join))
        {
            _negativeRemoteInitialAdmissionRetries.Remove(packet.AdmissionAttemptId);
            return;
        }
        if (_earlyTransferHandoffs.TryGetValue(packet.AdmissionAttemptId, out EarlyTransferHandoff early))
        {
            if (early.Peer == peer && Matches(early.Destination, packet) && trusted.IsCurrentAuthenticated())
                _earlyTransferHandoffs.Remove(packet.AdmissionAttemptId);
            return;
        }
        if (_pendingRemoteInitialJoins.TryGetValue(packet.SessionId, out PendingRemoteInitialJoin pending) && pending.Peer == peer &&
            Matches(pending.Packet, packet) && trusted.IsCurrentAuthenticated(pending.Packet))
        {
            AbortRemoteInitialAdmission(pending, "GatewayCancelled");
            return;
        }
        if (packet != null && _preparedRemoteTransfers.TryGetValue(packet.SessionId, out PreparedRemoteTransferAdmission prepared) &&
            prepared.Peer == peer && Matches(prepared.Join, packet) && IsCurrentPreparedRemoteTransfer(prepared) && trusted.IsCurrentAuthenticated(prepared.Join))
        {
            RevokePreparedRemoteTransfer(prepared, "GatewayCancelled");
            return;
        }
        if (_outboxAdmission != null && IsCurrentGatherPermitPeer(peer, packet?.SessionId)) _outboxAdmission.Cancel(packet);
    }

    private void OnInitialAdmissionCleanupAck2(ZoneInitialAdmissionCleanupAck2Packet packet, NetPeer peer)
    {
        if (!_gatewayPeers.Contains(peer) || _outboxAdmission == null ||
            !_outboxAdmission.TryAcknowledgeCleanupProof(packet, out ZoneInitialAdmissionCleanupAckReceipt2Packet receipt)) return;
        _cleanupProofRetries.Remove(packet.AdmissionAttemptId);
        TrySendInitialAdmissionCleanupControl(peer, receipt);
    }

    private void OnAdmissionCommitted2(ZoneAdmissionCommitted2Packet packet, NetPeer peer)
    {
        if (packet == null || packet.AdmissionPurpose == "Transfer" || _outboxAdmission == null || !_outboxTransportPeers.TryGetValue(peer, out ZoneOutboxTransportConnectionContext transport) || _outboxEventSender == null || !_outboxEventSender.IsAttachedPeer(transport) ||
            !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) || !IsCurrentOutboxPeer(peer) ||
            _registrar == null || packet.ZoneId != _registrar.ZoneId || packet.ZoneGeneration != _registrar.ZoneGeneration || !trusted.IsCurrentAuthenticated()) return;
        if (_pendingRemoteInitialJoins.TryGetValue(packet.SessionId, out PendingRemoteInitialJoin reconnect) && reconnect.Peer == null &&
            reconnect.Committed != null && Matches(reconnect.Packet, packet))
        {
            if (!_outboxAdmission.TryRebindCommittedInitial(packet, trusted)) return;
            // Rebinding after Active was durably persisted publishes the retained activation immediately.  It has
            // already consumed this exact C2, so do not call TryCommitActive again and accidentally reject the
            // connector before it can bind the activation to this fresh peer.
            reconnect.Peer = peer;
            return;
        }
        if (!_outboxAdmission.TryCommitActive(packet, trusted, out ZoneAdmissionCommittedReceipt2Packet receipt)) return;
        if (receipt != null)
        {
            // A fully validated exact durable-Active replay is the reauthentication seam for an
            // already spawned session. Move only that existing session map to the current peer;
            // the replay never creates gameplay or a second lifecycle entry.
            bool hasCurrentEntity = _sessionEntities.TryGetValue(packet.SessionId, out int entityId) && _sessionJoinVersions.ContainsKey(packet.SessionId);
            if (hasCurrentEntity) _sessionGateways[packet.SessionId] = peer;
            if (TrySendZoneEventControl(peer, receipt) && hasCurrentEntity)
            {
                RegisterRemoteActiveSessionUser(new ClientJoin2Packet { SessionId = packet.SessionId, UserId = packet.UserId });
                SendRemotePlayerEntityBinding(packet, peer, entityId);
            }
        }
        else if (_pendingRemoteInitialJoins.TryGetValue(packet.SessionId, out PendingRemoteInitialJoin pending) && pending.Peer == peer && Matches(pending.Packet, packet))
            pending.Committed = CopyAdmissionCommitted(packet);
    }

    // Top-level remote-V2 configuration invokes this only after its dedicated secret validation.
    internal bool ConfigureTransferSkillHandoffForRemoteV2(string secret, IEnumerable<string> existingSecrets, ITransferSkillCatalog catalog)
    {
        if (_transferSkillHandoffs != null || existingSecrets == null || catalog == null || !ZoneTransferHandoffSecret.IsValidForRemoteV2(secret, existingSecrets) || !ZoneTransferHandoffSecret.TryDecode(secret, out byte[] key)) return false;
        try
        {
            _transferSkillHandoffs = new ZoneTransferSkillHandoffImportCoordinator(key, Math.Max(1, zoneOutboxMaximumActivePlacements), catalog);
            _transferOrchestrationKey=(byte[])key.Clone();
            if(_outboxRuntimeHost!=null&&_outboxRuntimeHost.TransferDrain==null)new ZoneTransferDrainCoordinator(_outboxRuntimeHost,key,Math.Max(1,zoneOutboxMaximumActivePlacements));
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private bool TryConfigureProductionTransfer()
    {
        string secret=Environment.GetEnvironmentVariable("ZONE_TRANSFER_HANDOFF_SECRET");
        if(string.IsNullOrWhiteSpace(secret))return false;
        string path=Environment.GetEnvironmentVariable("SKILL_CATALOG_PATH");if(string.IsNullOrWhiteSpace(path))path="skills.json";
        if(!ZoneTransferSkillCatalogFile.TryLoad(path,out ITransferSkillCatalog catalog))return false;
        return ConfigureTransferSkillHandoffForRemoteV2(secret,new[]{serverSecret,_server.ResolvedConnectionKey,Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.ActiveCredentialEnvironmentVariable),Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.RecoveryCredentialEnvironmentVariable)},catalog);
    }

    private void OnTransferSkillHandoff2(ZoneTransferSkillHandoff2Packet packet, NetPeer peer)
    {
        Debug.Log("[GatewayConnector] transfer handoff received.");
        if (_transferSkillHandoffs == null || _outboxAdmission == null || !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) || !IsCurrentOutboxPeer(peer) ||
            !ZoneTransferSkillHandoffPacketValidation.IsValid(packet) || !ZoneTransferSkillHandoffPayload.TryDecodeBase64(packet.PayloadBase64, out ZoneTransferSkillHandoffPayload payload)) return;
        if (_pendingRemoteInitialJoins.TryGetValue(payload.Destination.SessionId, out PendingRemoteInitialJoin pending) && pending.Peer == peer &&
            pending.Packet.AdmissionPurpose == "Transfer" && Matches(pending.Packet, payload.Destination) && trusted.IsCurrentAuthenticated(pending.Packet))
        {
            if (pending.TransferHandoff != null) return;
            if (!_transferSkillHandoffs.TryValidateForPreparedOpen(packet, payload.Destination, out ZoneLifecycleSignedHandoff handoff))
            {
                Debug.LogWarning("[GatewayConnector] transfer handoff rejected: validation failed.");
                return;
            }
            if (!_outboxAdmission.TryAuthorizePreparedTransfer(payload.Destination, handoff, trusted))
            {
                Debug.LogWarning("[GatewayConnector] transfer handoff rejected: destination admission authorization failed.");
                return;
            }
            pending.TransferHandoff = CopyTransferHandoff(packet);
            // The durable preparation can finish before its corresponding handoff packet arrives.
            // Keep that Ready result until both halves of the transfer tuple are present instead of
            // aborting a valid transfer solely because UDP control delivery was reordered.
            if (pending.Ready != null)
                PublishPreparedRemoteTransfer(pending, pending.Ready);
            return;
        }
        if (!_pendingRemoteInitialJoins.ContainsKey(payload.Destination.SessionId) && !_preparedRemoteTransfers.ContainsKey(payload.Destination.SessionId) &&
            !_sessionGateways.ContainsKey(payload.Destination.SessionId) && !_sessionEntities.ContainsKey(payload.Destination.SessionId) &&
            (_outboxRuntimeHost == null || _outboxRuntimeHost.OrdinaryAdmissionOpen) &&
            payload.Destination.AdmissionPurpose == "Transfer" && _registrar != null && payload.Destination.ZoneId == _registrar.ZoneId &&
            payload.Destination.ZoneGeneration == _registrar.ZoneGeneration && trusted.IsCurrentAuthenticated() &&
            _transferSkillHandoffs.TryValidateForPreparedOpen(packet, payload.Destination, out ZoneLifecycleSignedHandoff earlySigned))
        {
            if (_earlyTransferHandoffs.TryGetValue(payload.Destination.AdmissionAttemptId, out EarlyTransferHandoff existing))
            {
                // An exact duplicate is coalesced.  A conflicting tuple, packet, or live peer can
                // never replace the first bounded tentative owner.
                if (!existing.Destination.Equals(payload.Destination) || !SameTransferHandoff(existing.Packet, packet)) return;
                if (existing.Peer == peer) return;
                if (existing.Peer == null || !_gatewayPeers.Contains(existing.Peer) || !IsCurrentOutboxPeer(existing.Peer))
                    existing.Peer = peer;
                return;
            }
            int admissionCount = RemoteInitialAdmissionObligationCount();
            if (admissionCount >= Math.Max(1, zoneOutboxMaximumActivePlacements)) return;
            _earlyTransferHandoffs.Add(payload.Destination.AdmissionAttemptId, new EarlyTransferHandoff
            {
                Peer = peer, Destination = payload.Destination.Copy(), Packet = CopyTransferHandoff(packet),
                SignedHandoff = earlySigned, StartedUtc = DateTime.UtcNow,
            });
            return;
        }
        if (!TryGetCurrentPreparedRemoteTransfer(payload.Destination, peer, trusted, out _) ||
            !_outboxAdmission.TryGetPreparedTransferAdmissionSnapshot(payload.Destination, trusted, out PreparedTransferAdmissionSnapshot prepared) ||
            !_transferSkillHandoffs.TryImport(packet, prepared, out ZoneTransferSkillHandoffAck2Packet acknowledgement)) return;
        TrySendZoneEventControl(peer, acknowledgement);
    }

    private void OnTransferDrainBegin2(ZoneTransferDrainBegin2Packet packet,NetPeer peer)
    {
        if(_outboxRuntimeHost?.TransferDrain==null||!IsCurrentGatherPermitPeer(peer,packet?.SourceSessionId)||!_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted))return;
        _outboxRuntimeHost.TransferDrain.TryBegin(packet,trusted);
    }

    private void OnTransferDrainAbort2(ZoneTransferDrainAbort2Packet packet,NetPeer peer)
    {
        if(_outboxRuntimeHost?.TransferDrain==null||!IsCurrentGatherPermitPeer(peer,packet?.SourceSessionId)||!_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted))return;
        _outboxRuntimeHost.TransferDrain.TryAbort(packet,trusted,out _);
    }

    private void OnTransferCommit2(ZoneTransferCommit2Packet packet,NetPeer peer)
    {
        if(_transferOrchestrationKey==null||!ZoneTransferOrchestrationCanonical.Verify(packet,_transferOrchestrationKey)||!ZoneTransferOrchestrationCanonical.TryReadIdentity(packet,out ZoneTransferOrchestrationIdentity identity)||
            !_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted)||!TryGetCurrentPreparedRemoteTransfer(identity.Destination,peer,trusted,out PreparedRemoteTransferAdmission prepared))return;
        if(prepared.Activated!=null)
        {
            if(ZoneTransferOrchestrationCanonical.TryReadIdentity(prepared.Activated,out ZoneTransferOrchestrationIdentity activatedIdentity)&&activatedIdentity.Equals(identity)&&
                prepared.Activated.FinalEventSequence==packet.FinalEventSequence&&prepared.Activated.SwitchInputHash==packet.SwitchInputHash&&
                TrySendZoneEventControl(peer,prepared.Activated) && prepared.ActivatedEntityId >= 0)
                SendRemotePlayerEntityBinding(prepared.Join, peer, prepared.ActivatedEntityId);
            return;
        }
        if(prepared.Commit!=null)
        {
            if(!SameTransferCommit(prepared.Commit,packet))return;
            if(prepared.DurableActive&&!prepared.ActivationStarted&&!prepared.ActivationAbandoned&&prepared.Activated==null)
            {prepared.ActivationStarted=true;_ = ActivatePreparedRemoteTransferAsync(prepared,prepared.CommitIdentity,prepared.Commit,prepared.Cooldowns,prepared.ImportedAt);}
            return;
        }
        if(!_outboxAdmission.TryGetPreparedTransferAdmissionSnapshot(identity.Destination,trusted,out PreparedTransferAdmissionSnapshot snapshot)||
            !_transferSkillHandoffs.TryGetForActivation(identity.HandoffId,identity.HandoffPayloadHash,identity.Destination,out IReadOnlyList<ZoneTransferSkillCooldown> cooldowns,out long importedAt))return;
        if(!_outboxAdmission.TryCommitPreparedTransfer(identity.Destination,snapshot,trusted,out _))return;
        prepared.CommitIdentity=identity.Copy();prepared.Commit=CopyTransferCommit(packet);prepared.CommitReceivedUnscaledTime=Time.unscaledTime;prepared.Cooldowns=CopyCooldowns(cooldowns);prepared.ImportedAt=importedAt;
    }

    /// <summary>Test-only observer of remote initial admission activation and Gather permit request outcomes; production never subscribes.</summary>
    internal static Action<string> GatherPermitRequestDiagnosticForTests;

#if DEVELOPMENT_BUILD
    private void TraceStage4Interaction(string kind, string pointId, string sessionId, string outcome)
    {
        if (!string.Equals(LaunchArgs.GetString("-starterTownStage4InteractionTrace", "false"), "true", StringComparison.OrdinalIgnoreCase))
            return;
        string safePoint = (pointId ?? string.Empty).Replace('\r', '_').Replace('\n', '_');
        Debug.Log($"STAGE4_INTERACTION_TRACE kind={kind} zone={_registrar?.ZoneName} session={sessionId} point={safePoint} outcome={outcome}");
    }
#endif

    private static void TraceStage4GatherFlow(ZoneGatherPermitRequest2Packet packet, string outcome)
    {
        if (!StarterTownGameplayCatalog.IsEnabled() ||
            !string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase))
            return;
        string safeNode = (packet?.NodeId ?? string.Empty).Replace('\r', '_').Replace('\n', '_');
        if (safeNode.Length > 96) safeNode = safeNode.Substring(0, 96);
        Debug.Log($"STAGE4_GATHER_FLOW session={packet?.SessionId} epoch={packet?.CommandEpoch} seq={packet?.Sequence} node={safeNode} stage=zone outcome={outcome}");
    }

    private void OnZoneGatherPermitRequest2(ZoneGatherPermitRequest2Packet packet, NetPeer peer)
    {
        TraceStage4GatherFlow(packet, "received");
        ZoneOutboxRuntimeHost host = _outboxRuntimeHost;
        if (host == null) { GatherPermitRequestDiagnosticForTests?.Invoke("permit-request:no-host"); TraceStage4GatherFlow(packet, "no-host"); return; }
        if (!IsCurrentGatherPermitPeer(peer, packet.SessionId)) { GatherPermitRequestDiagnosticForTests?.Invoke("permit-request:not-current-peer:" + IsCurrentOutboxPeer(peer) + ":" + _sessionGateways.ContainsKey(packet.SessionId ?? string.Empty)); TraceStage4GatherFlow(packet, "not-current-peer"); return; }
        if (!_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted)) { GatherPermitRequestDiagnosticForTests?.Invoke("permit-request:no-trusted-peer"); TraceStage4GatherFlow(packet, "no-trusted-peer"); return; }
        if (host.GatherPermits == null) { GatherPermitRequestDiagnosticForTests?.Invoke("permit-request:no-registry"); TraceStage4GatherFlow(packet, "no-registry"); return; }
        if (StarterTownGameplayCatalog.IsEnabled() && StarterTownGameplayCatalog.IsStarterTownZone(_registrar?.ZoneName))
        {
            if (packet == null || !StarterTownGameplayCatalog.TryGetGather(packet.NodeId, out StarterTownGameplayCatalog.Point node) ||
                !TryGetCurrentStarterTownInteractionContext(peer, packet.SessionId, packet.TransferGeneration, out int currentZoneId, out Vector3 worldPosition) ||
                node.OwnerZoneId != currentZoneId || node.OwnerZoneName != packet.ZoneName ||
                !IsInStarterTownInteractionRange(node, worldPosition))
            {
                GatherPermitRequestDiagnosticForTests?.Invoke("permit-request:node-or-range");
                TraceStage4GatherFlow(packet, "node-owner-range-or-alive-refused");
#if DEVELOPMENT_BUILD
                TraceStage4Interaction("Gather", packet?.NodeId, packet?.SessionId, "NodeOwnerRangeOrAliveRefused");
#endif
                return;
            }
        }
        if (!host.GatherPermits.TryRequest(packet, trusted, true, out ZoneGatherPermitGrant2Packet grant, out string supersededRecoveryPermitId))
        {
            GatherPermitRequestDiagnosticForTests?.Invoke("permit-request:refused:" + ZoneGatherPermitPacketValidation.IsValid(packet) + ":" + trusted.IsCurrentAuthenticated() + ":" + host.TryGetActiveLifecycleBySession(packet.SessionId, out _));
            TraceStage4GatherFlow(packet, "permit-refused");
#if DEVELOPMENT_BUILD
            TraceStage4Interaction("Gather", packet?.NodeId, packet?.SessionId, "PermitRefused");
#endif
            return;
        }
        GatherPermitRequestDiagnosticForTests?.Invoke("permit-request:accepted:" + (grant != null));
        TraceStage4GatherFlow(packet, "permit-accepted");
#if DEVELOPMENT_BUILD
        TraceStage4Interaction("Gather", packet?.NodeId, packet?.SessionId, "PermitAccepted");
#endif
        if(!string.IsNullOrEmpty(supersededRecoveryPermitId))
        {
            _gatherPermitRecoveryPeers.Remove(supersededRecoveryPermitId);
            RetireGatherPermitControl(supersededRecoveryPermitId);
        }
        if(grant!=null)SendOrScheduleGatherPermitControl(peer, grant);
    }

    /// <summary>Returns the Zone-owned active player position for an exact Gateway session and transfer generation.</summary>
    public bool TryGetCurrentStarterTownInteractionContext(NetPeer gatewayPeer, string sessionId, int expectedTransferGeneration,
        out int currentZoneId, out Vector3 playerWorldPosition)
    {
        currentZoneId = 0;
        playerWorldPosition = default;
        if (gatewayPeer == null || !IsCurrentGatherPermitPeer(gatewayPeer, sessionId) ||
            !_outboxTrustedPeers.TryGetValue(gatewayPeer, out ZoneOutboxTrustedConnectionContext trusted) || !trusted.IsCurrentAuthenticated() ||
            _prewarmedSessions.Contains(sessionId) || !_sessionEntities.TryGetValue(sessionId, out int entityId) ||
            !_entitySessions.TryGetValue(entityId, out string mappedSession) || mappedSession != sessionId ||
            !_sessionTransferSequences.TryGetValue(sessionId, out int currentTransferGeneration) ||
            currentTransferGeneration != expectedTransferGeneration ||
            _outboxRuntimeHost == null || !_outboxRuntimeHost.TryGetActiveLifecycleBySession(sessionId, out ZoneOutboxLifecycleSnapshot lifecycle) ||
            lifecycle.ZoneName != _registrar?.ZoneName || lifecycle.ZoneId != _registrar?.ZoneId ||
            lifecycle.UserId != (_sessionUsers.TryGetValue(sessionId, out string userId) ? userId : string.Empty))
            return false;

        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        if (entity == null || !entity.TryGetComponent(out EntityHealth health) || health.IsDead) return false;
        ServerZoneCoordinateOrigin origin = FindCoordinateOriginForThisScene();
        Vector3 worldPosition = entity.transform.position + (origin != null ? origin.LocalOriginAsFloat : Vector3.zero);
        if (!StarterTownGameplayCatalog.TryResolveZone(worldPosition.x, worldPosition.z, out StarterTownGameplayCatalog.Zone owner) ||
            owner.Id != zoneIntId || owner.Name != _registrar?.ZoneName) return false;
        currentZoneId = zoneIntId;
        playerWorldPosition = worldPosition;
        return true;
    }

    public static bool IsInStarterTownInteractionRange(StarterTownGameplayCatalog.Point point, Vector3 playerWorldPosition)
    {
        double dx = playerWorldPosition.x - point.X;
        double dz = playerWorldPosition.z - point.Z;
        return dx * dx + dz * dz <= point.Radius * point.Radius;
    }

    private void OnStarterTownServiceValidateRequest(StarterTownServiceValidateRequestPacket packet, NetPeer peer)
    {
        if (packet == null || peer == null || !IsCurrentGatherPermitPeer(peer, packet.SessionId) ||
            !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) || !trusted.IsCurrentAuthenticated())
            return;
        bool currentLifecycle = _outboxRuntimeHost != null &&
            _outboxRuntimeHost.TryGetActiveLifecycleBySession(packet.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle) &&
            lifecycle.ZoneId == packet.ZoneManagerId && lifecycle.ZoneName == packet.ZoneName &&
            lifecycle.ZoneGeneration == packet.ZoneGeneration &&
            packet.ZoneManagerId == _registrar?.ZoneId && packet.ZoneName == _registrar?.ZoneName &&
            packet.ZoneGeneration == _registrar?.ZoneGeneration && packet.ZoneId == zoneIntId &&
            packet.BootLifecycleId == BootLifecycleId;
        bool accepted = StarterTownGameplayCatalog.IsEnabled() && currentLifecycle &&
            StarterTownGameplayCatalog.TryGetService(packet.PointId, out StarterTownGameplayCatalog.Point point) &&
            TryGetCurrentStarterTownInteractionContext(peer, packet.SessionId, packet.TransferGeneration,
                out int currentZoneId, out Vector3 playerWorldPosition) &&
            point.OwnerZoneId == currentZoneId && point.OwnerZoneName == packet.ZoneName &&
            IsInStarterTownInteractionRange(point, playerWorldPosition);
#if DEVELOPMENT_BUILD
        TraceStage4Interaction("Service", packet.PointId, packet.SessionId, accepted ? "Accepted" : "Refused");
#endif
        _server.SendControlPacket(peer, new StarterTownServiceValidateResultPacket
        {
            SessionId = packet.SessionId, RequestId = packet.RequestId, PointId = packet.PointId,
            TransferGeneration = packet.TransferGeneration, ZoneId = packet.ZoneId,
            ZoneName = packet.ZoneName, ZoneManagerId = packet.ZoneManagerId, ZoneGeneration = packet.ZoneGeneration,
            BootLifecycleId = packet.BootLifecycleId, BindingNonce = packet.BindingNonce,
            Accepted = accepted, Reason = accepted ? "Verified" : "Unavailable",
        });
    }

    private void RegisterRemoteActiveSessionUser(ClientJoin2Packet join)
    {
        if (_sessionUsers.TryGetValue(join.SessionId, out string previousUser) && previousUser != join.UserId &&
            _sessionsByUser.TryGetValue(previousUser, out string previousSession) && previousSession == join.SessionId)
            _sessionsByUser.Remove(previousUser);
        _sessionUserIds[join.SessionId] = join.UserId;
        _sessionUsers[join.SessionId] = join.UserId;
        _sessionsByUser[join.UserId] = join.SessionId;
    }

    private void SendRemotePlayerEntityBinding(ClientJoin2Packet join, NetPeer peer, int entityId)
    {
        if (join == null || peer == null || entityId < 0 || !IsCurrentGatherPermitPeer(peer, join.SessionId) ||
            !_sessionEntities.TryGetValue(join.SessionId, out int currentEntityId) || currentEntityId != entityId ||
            !_entitySessions.TryGetValue(entityId, out string ownerSession) || ownerSession != join.SessionId ||
            !_sessionUsers.TryGetValue(join.SessionId, out string ownerUser) || ownerUser != join.UserId ||
            _outboxRuntimeHost == null || !_outboxRuntimeHost.TryGetActiveLifecycleBySession(join.SessionId, out ZoneOutboxLifecycleSnapshot lifecycle))
            return;
        var committed = new ZoneAdmissionCommitted2Packet
        {
            ProtocolVersion = lifecycle.ProtocolVersion, SessionId = lifecycle.SessionId, UserId = lifecycle.UserId,
            AuthSessionId = lifecycle.AuthSessionId, SessionEpoch = lifecycle.SessionEpoch,
            ConsumerEpoch = lifecycle.ConsumerEpoch, ConsumerClaimId = lifecycle.ConsumerClaimId,
            GatewayInstanceId = lifecycle.GatewayInstanceId, RoutingOwnerFencingToken = lifecycle.RoutingOwnerFencingToken,
            PlacementId = lifecycle.PlacementId, ZoneId = lifecycle.ZoneId, ZoneName = lifecycle.ZoneName,
            ZoneGeneration = lifecycle.ZoneGeneration, AdmissionAttemptId = lifecycle.AdmissionAttemptId,
            AdmissionPurpose = lifecycle.AdmissionPurpose, TransferId = lifecycle.TransferId,
        };
        if (!Matches(join, committed)) return;
        _server.SendControlPacket(peer, new PlayerEntityBinding2Packet
        {
            ProtocolVersion = committed.ProtocolVersion, SessionId = committed.SessionId, UserId = committed.UserId,
            AuthSessionId = committed.AuthSessionId, SessionEpoch = committed.SessionEpoch,
            ConsumerEpoch = committed.ConsumerEpoch, ConsumerClaimId = committed.ConsumerClaimId,
            GatewayInstanceId = committed.GatewayInstanceId, RoutingOwnerFencingToken = committed.RoutingOwnerFencingToken,
            PlacementId = committed.PlacementId, ZoneId = committed.ZoneId, ZoneName = committed.ZoneName,
            ZoneGeneration = committed.ZoneGeneration, AdmissionAttemptId = committed.AdmissionAttemptId,
            AdmissionPurpose = committed.AdmissionPurpose, TransferId = committed.TransferId, EntityId = entityId,
        });
    }

    private void SendRemotePlayerEntityBinding(ZoneAdmissionCommitted2Packet committed, NetPeer peer, int entityId)
    {
        if (committed == null) return;
        SendRemotePlayerEntityBinding(new ClientJoin2Packet
        {
            ProtocolVersion = committed.ProtocolVersion, SessionId = committed.SessionId, UserId = committed.UserId,
            AuthSessionId = committed.AuthSessionId, SessionEpoch = committed.SessionEpoch,
            ConsumerEpoch = committed.ConsumerEpoch, ConsumerClaimId = committed.ConsumerClaimId,
            GatewayInstanceId = committed.GatewayInstanceId, RoutingOwnerFencingToken = committed.RoutingOwnerFencingToken,
            PlacementId = committed.PlacementId, ZoneId = committed.ZoneId, ZoneName = committed.ZoneName,
            ZoneGeneration = committed.ZoneGeneration, AdmissionAttemptId = committed.AdmissionAttemptId,
            AdmissionPurpose = committed.AdmissionPurpose, TransferId = committed.TransferId,
        }, peer, entityId);
    }

    private void OnZoneGatherPermitRelease2(ZoneGatherPermitRelease2Packet packet, NetPeer peer)
    {
        ZoneOutboxRuntimeHost host = _outboxRuntimeHost;
        if(host==null||!IsCurrentOutboxPeer(peer)||!_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted)||host.GatherPermits==null)return;
        bool recovery=_gatherPermitRecoveryPeers.TryGetValue(packet.PermitId,out GatherPermitRecoveryPeer recoveryPeer);
        if(recovery&&recoveryPeer.Peer!=peer)return;
        if(!(recovery?host.GatherPermits.TryReleaseRecovery(packet,trusted,out ZoneGatherPermitReleaseReceipt2Packet receipt):
             IsCurrentGatherPermitPeer(peer,packet.SessionId)&&host.GatherPermits.TryReleaseFromCurrentTransportOwner(packet,trusted,out receipt)))return;
        if(recovery)recoveryPeer.Peer=peer;
        if(receipt==null)RetireGatherPermitControl(packet.PermitId);
        if(receipt!=null)SendOrScheduleGatherPermitControl(peer,receipt);
    }

    private void OnZoneGatherPermitRecoveryClaim2(ZoneGatherPermitRecoveryClaim2 packet,NetPeer peer)
    {
        ZoneOutboxRuntimeHost host=_outboxRuntimeHost;
        if(host==null||!IsCurrentOutboxPeer(peer)||!_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted)||
           host.GatherPermits==null||packet==null||string.IsNullOrEmpty(packet.PermitId)||HasLiveForeignGatherRecoveryPeer(packet.PermitId,peer)||
           !host.GatherPermits.TryClaimRecovery(packet,trusted,out ZoneGatherPermitReleaseReceipt2Packet releasedReceipt))return;
        if(!_gatherPermitRecoveryPeers.TryGetValue(packet.PermitId,out GatherPermitRecoveryPeer recovery))
        {recovery=new GatherPermitRecoveryPeer();_gatherPermitRecoveryPeers.Add(packet.PermitId,recovery);}
        recovery.Claim=CopyGatherRecoveryClaim(packet);recovery.Peer=peer;
        if(releasedReceipt==null)RetireGatherPermitControl(packet.PermitId);
        else SendOrScheduleGatherPermitControl(peer,releasedReceipt);
    }

    private void OnZoneSourceRetire2(ZoneSourceRetire2Packet packet, NetPeer peer)
    {
        ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.RequestObserved);
        ZoneOutboxRuntimeHost host = _outboxRuntimeHost;
        // A Begin-owned placement must transition through its exact Ready/Close tuple.  Do this
        // before 6A reserves physical retirement so Switch or a conflicting correlation has zero effects.
        bool normalCloseEntry = host?.NormalClose?.HasPlacement(packet?.PlacementId) == true;
        bool exactReadyClose = host?.NormalClose?.AllowsSourceRetirement(packet) == true;
        bool exactOwnedClose = host?.SourceRetirement?.IsKnownExactRequest(packet) == true;
        string switchTransferId = null;
        // A standalone source retirement is reserved for the later Transfer/Switch path.
        // Close is the 6B semantic transition and therefore requires this placement's exact
        // Ready ledger entry.  A partially composed host cannot bypass that requirement.
        if (packet?.RetirementReason == "Close")
        {
            if (exactReadyClose)
            {
                // The first Close still belongs to the active session mapping.  A connected
                // former owner cannot consume Ready after the session was rebound elsewhere.
                if (!IsCurrentGatherPermitPeer(peer, packet.SessionId)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ActiveSessionPeerMismatch); return; }
            }
            else if (!exactOwnedClose) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.NormalCloseProofAbsent); return; }
        }
        else if (normalCloseEntry || packet?.RetirementReason != "Switch" ||
            (!exactOwnedClose && host?.TransferDrain?.TryResolveSwitchRetirement(packet, out switchTransferId) != true)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.SwitchGateRejected); return; }
        if (host == null) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ConnectorUnavailable); return; }
        if (!IsCurrentOutboxPeer(peer)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.OutboxPeerNotCurrent); return; }
        if (!_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.TrustedContextAbsent); return; }
        if (host.SourceRetirement == null) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ConnectorUnavailable); return; }
        if (!host.SourceRetirement.TryRequest(packet, trusted, out ZoneSourceRetireReceipt2Packet receipt, out bool confirmedReplay)) return;
        if (!string.IsNullOrEmpty(switchTransferId)) RetireTransferDrainControl(switchTransferId);
        foreach(string permitId in _gatherPermitRecoveryPeers.Where(pair=>pair.Value.Claim.PlacementId==packet.PlacementId).Select(pair=>pair.Key).ToArray())_gatherPermitRecoveryPeers.Remove(permitId);
        if (host.NormalClose != null && host.NormalClose.NotifySourceRetirementAccepted(packet)) RetireNormalCloseControl(packet.PlacementId);
        // This tuple is already semantically settled.  Replay its stable cached receipt once;
        // retaining a new retry would outlive an evictable confirmed-cache entry.
        if (confirmedReplay) { if (receipt != null) TrySendSourceRetireReceipt(peer, receipt); return; }
        if (!BindSourceRetirePeer(packet, peer, out bool peerChanged)) return;
        if (receipt != null) ScheduleSourceRetireControl(receipt, peer, GatherPermitRetryUtcNow(), peerChanged);
    }

    private void OnZoneNormalCloseBegin2(ZoneNormalCloseBegin2Packet packet, NetPeer peer)
    {
        ZoneOutboxRuntimeHost host = _outboxRuntimeHost;
        if (host == null || !IsCurrentGatherPermitPeer(peer, packet?.SessionId) || !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) ||
            host.NormalClose == null || !host.NormalClose.TryBegin(packet, trusted, out ZoneNormalCloseReady2Packet ready) || !BindNormalClosePeer(packet, peer, out bool peerChanged)) return;
        // An exact duplicate from the already-bound peer is a coalesced replay, not a transport
        // observation: preserve cadence.  A genuine reauthentication may promptly bind Ready.
        if (ready != null) ScheduleNormalCloseReady(ready, peer, GatherPermitRetryUtcNow(), peerChanged);
    }

    private void OnZoneSourceRetireConfirm2(ZoneSourceRetireConfirm2Packet packet, NetPeer peer)
    {
        ZoneOutboxRuntimeHost host = _outboxRuntimeHost;
        if (host == null || !IsCurrentOutboxPeer(peer) || !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) || host.SourceRetirement == null) return;
        if (packet?.RetirementReason == "Close")
        {
            bool appliedReplay = host.SourceRetirement.IsCurrentNormalRetirementAppliedConfirm(packet, trusted);
            if (!appliedReplay && !IsCurrentSourceRetirePeer(peer, packet.PlacementId)) return;
            if (!host.SourceRetirement.TryApplyNormalRetirement(packet, trusted, out ZoneNormalRetirementApplied2Packet applied) ||
                !ScheduleNormalRetirementApplied(applied, peer)) return;
            RetireSourceRetireControl(packet.PlacementId);
            return;
        }
        if ((!host.SourceRetirement.IsConfirmedReceipt(packet) && !IsCurrentSourceRetirePeer(peer, packet.PlacementId)) || !host.SourceRetirement.TryConfirm(packet, trusted)) return;
        RetireSourceRetireControl(packet.PlacementId);
        if(packet.RetirementReason=="Switch"&&host.TransferDrain?.TryApplyRetirement(packet,trusted,out ZoneTransferRetirementApplied2Packet transferApplied)==true)
            ScheduleTransferDrainControl(transferApplied,peer);
    }

    private void OnNormalRetirementAppliedReceipt2(ZoneNormalRetirementAppliedReceipt2Packet packet, NetPeer peer)
    {
        if (packet == null || !IsCurrentOutboxPeer(peer) || !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) ||
            _outboxRuntimeHost?.SourceRetirement?.CompleteNormalRetirementAppliedReceipt(packet, trusted) != true) return;
        RetireNormalRetirementAppliedControl(packet.PlacementId);
    }

    private void OnTransferRetirementAppliedReceipt2(ZoneTransferRetirementAppliedReceipt2Packet packet,NetPeer peer)
    {
        if(packet==null||!IsCurrentOutboxPeer(peer)||!_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted)||
            _outboxRuntimeHost?.TransferDrain?.CompleteAppliedReceipt(packet,trusted)!=true)return;
        RetireTransferDrainControl(packet.TransferId);
    }

    private void OnZoneProgressTerminal2(ZoneProgressEventTerminal2Packet packet, NetPeer peer)
    {
        if (_outboxEventSender == null || !_outboxTransportPeers.TryGetValue(peer, out ZoneOutboxTransportConnectionContext context) || !_outboxEventSender.IsAttachedPeer(context) || !IsCurrentOutboxPeer(peer)) return;
        _outboxEventSender.TryReceiveTerminal(context, packet);
    }

    private void AttachOutboxPeer(NetPeer peer)
    {
        if (peer == null || _outboxEventTransport == null || _outboxTrustedPeers.ContainsKey(peer)) return;
        object identity = new object();
        _outboxTrustedPeers.Add(peer, new ZoneOutboxTrustedConnectionContext(identity, (value, join) => ReferenceEquals(value, identity) && IsCurrentOutboxPeer(peer)));
        ZoneOutboxTransportConnectionContext transport = _outboxEventTransport.Attach(peer);
        if (transport != null) { _outboxTransportPeers.Add(peer, transport); PromoteOutboxPeers(); }
    }

    private void PromoteOutboxPeers()
    {
        if (_outboxEventSender == null) return;
        var peers = new List<NetPeer>(_gatewayPeers);
        peers.Sort((left, right) => left.Id.CompareTo(right.Id));
        foreach (NetPeer peer in peers)
        {
            if (!_outboxTransportPeers.TryGetValue(peer, out ZoneOutboxTransportConnectionContext transport) || _outboxEventSender.IsAttachedPeer(transport)) continue;
            if (!_outboxEventSender.TryAttachPeer(transport)) break;
        }
    }

    private bool IsCurrentOutboxPeer(NetPeer peer) => peer != null && _gatewayPeers.Contains(peer) && peer.ConnectionState == ConnectionState.Connected;
    private bool IsCurrentGatherPermitPeer(NetPeer peer, string sessionId) => IsCurrentOutboxPeer(peer) && !string.IsNullOrEmpty(sessionId) && _sessionGateways.TryGetValue(sessionId, out NetPeer current) && current == peer;
    private bool TrySendZoneEventControl<T>(NetPeer peer, T packet) where T : class, new()
    {
        if (!IsCurrentOutboxPeer(peer)) return false;
        BeforeControlQueueCapacityCheckForTests?.Invoke(peer);
        try
        {
            if (peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) >= 64) return false;
            _server.SendControlPacket(peer, packet); return true;
        }
        catch { return false; }
    }

    private static DateTime GatherPermitRetryUtcNow() => GatherPermitControlRetryUtcNowForTests?.Invoke() ?? DateTime.UtcNow;

    private static string GatherPermitId(object packet)
    {
        return packet is ZoneGatherPermitGrant2Packet grant ? grant.PermitId :
            packet is ZoneGatherPermitReleaseReceipt2Packet receipt ? receipt.PermitId : string.Empty;
    }

    private static string GatherPermitSessionId(object packet)
    {
        return packet is ZoneGatherPermitGrant2Packet grant ? grant.SessionId :
            packet is ZoneGatherPermitReleaseReceipt2Packet receipt ? receipt.SessionId : string.Empty;
    }

    private bool TrySendGatherPermitControl(NetPeer peer, object packet)
    {
        if (packet is ZoneGatherPermitGrant2Packet grant) return TrySendZoneEventControl(peer, grant);
        if (packet is ZoneGatherPermitReleaseReceipt2Packet receipt) return TrySendZoneEventControl(peer, receipt);
        return false;
    }

    private int MaximumGatherPermitControlRetries => Math.Max(1, zoneOutboxMaximumActivePlacements);

    private void SendOrScheduleGatherPermitControl(NetPeer peer, object packet)
    {
        string sessionId = GatherPermitSessionId(packet);
        string permitId = GatherPermitId(packet);
        bool recovery = _gatherPermitRecoveryPeers.TryGetValue(permitId, out GatherPermitRecoveryPeer recoveryPeer) && recoveryPeer.Peer == peer;
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(permitId) || !(recovery?IsCurrentGatherRecoveryPeer(peer,permitId):IsCurrentGatherPermitPeer(peer, sessionId)) ||
            !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) ||
            _outboxRuntimeHost?.GatherPermits?.IsCurrentOutboundControl(packet, trusted, true) != true) return;
        if (_gatherPermitControlRetryByPermit.TryGetValue(permitId, out LinkedListNode<GatherPermitControlRetry> pending) &&
            pending.Value.CurrentPeer == peer && pending.Value.Packet?.GetType() == packet.GetType())
            return;
        if (TrySendGatherPermitControl(peer, packet))
        {
            RetireGatherPermitControl(permitId);
            return;
        }
        ScheduleGatherPermitControl(sessionId, permitId, packet, GatherPermitRetryUtcNow());
    }

    private bool ScheduleGatherPermitControl(string sessionId, string permitId, object packet, DateTime now)
    {
        NetPeer peer = _gatherPermitRecoveryPeers.TryGetValue(permitId, out GatherPermitRecoveryPeer recovery)
            ? recovery.Peer
            : _sessionGateways.TryGetValue(sessionId, out NetPeer owner) ? owner : null;
        if (_gatherPermitControlRetryByPermit.TryGetValue(permitId, out LinkedListNode<GatherPermitControlRetry> existing))
        {
            // A durable release receipt is later and therefore supersedes a still-undelivered grant.
            existing.Value.SessionId = sessionId;
            existing.Value.Packet = packet;
            existing.Value.CurrentPeer=peer;
            existing.Value.NextSendUtc = now;
            existing.Value.RetryExponent = 0;
            return true;
        }
        if (_gatherPermitControlRetryByPermit.Count >= MaximumGatherPermitControlRetries) return false;
        var value = new GatherPermitControlRetry { SessionId = sessionId, PermitId = permitId, Packet = packet,CurrentPeer=peer, NextSendUtc = now };
        LinkedListNode<GatherPermitControlRetry> node = _gatherPermitControlRetries.AddLast(value);
        _gatherPermitControlRetryByPermit.Add(permitId, node);
        return true;
    }

    private bool TryScheduleCurrentGatherPermitControl(object packet, DateTime now)
    {
        string sessionId=GatherPermitSessionId(packet);
        string permitId=GatherPermitId(packet);
        if(string.IsNullOrEmpty(sessionId)||string.IsNullOrEmpty(permitId))return false;
        bool recovery=_gatherPermitRecoveryPeers.TryGetValue(permitId,out GatherPermitRecoveryPeer recoveryPeer);
        NetPeer peer= recovery?recoveryPeer.Peer:
            _sessionGateways.TryGetValue(sessionId,out NetPeer owner)?owner:null;
        if(peer==null||!(recovery?IsCurrentGatherRecoveryPeer(peer,permitId):IsCurrentGatherPermitPeer(peer,sessionId))||
           !_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted)||
           _outboxRuntimeHost?.GatherPermits?.IsCurrentOutboundControl(packet,trusted,true)!=true)return false;
        return ScheduleGatherPermitControl(sessionId,permitId,packet,now);
    }

    private void RetireGatherPermitControl(string permitId)
    {
        if (!_gatherPermitControlRetryByPermit.TryGetValue(permitId, out LinkedListNode<GatherPermitControlRetry> node)) return;
        _gatherPermitControlRetryByPermit.Remove(permitId);
        _gatherPermitControlRetries.Remove(node);
    }

    private void FlushGatherPermitControlRetries()
    {
        DateTime now = GatherPermitRetryUtcNow();
        int count = _gatherPermitControlRetries.Count;
        for (int i = 0; i < count && _gatherPermitControlRetries.First != null; i++)
        {
            LinkedListNode<GatherPermitControlRetry> node = _gatherPermitControlRetries.First;
            _gatherPermitControlRetries.RemoveFirst();
            _gatherPermitControlRetries.AddLast(node);
            GatherPermitControlRetry retry = node.Value;
            if (retry.NextSendUtc > now) continue;
            NetPeer current=retry.CurrentPeer;
            bool recovery=_gatherPermitRecoveryPeers.TryGetValue(retry.PermitId,out GatherPermitRecoveryPeer recoveryPeer)&&recoveryPeer.Peer==current;
            if(!recovery)
            {
                current=_sessionGateways.TryGetValue(retry.SessionId,out NetPeer rebound)?rebound:null;
                retry.CurrentPeer=current;
            }
            if (current==null || !(recovery?IsCurrentGatherRecoveryPeer(current,retry.PermitId):IsCurrentGatherPermitPeer(current,retry.SessionId)))
            {
                retry.NextSendUtc = now + GatherPermitControlRetryBaseDelay;
                continue;
            }
            if (!_outboxTrustedPeers.TryGetValue(current, out ZoneOutboxTrustedConnectionContext trusted) ||
                _outboxRuntimeHost?.GatherPermits?.IsCurrentOutboundControl(retry.Packet, trusted, true) != true)
            {
                if (_outboxRuntimeHost?.GatherPermits?.IsObsoleteOutboundControl(retry.Packet) == true)
                {
                    RetireGatherPermitControl(retry.PermitId);
                    continue;
                }
                retry.NextSendUtc = now + GatherPermitControlRetryBaseDelay;
                continue;
            }
            if (TrySendGatherPermitControl(current, retry.Packet))
            {
                RetireGatherPermitControl(retry.PermitId);
                continue;
            }
            long milliseconds = Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds << retry.RetryExponent, (long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            retry.RetryExponent = Math.Min(retry.RetryExponent + 1, MaximumGatherPermitControlRetryExponent);
            retry.NextSendUtc = now.AddMilliseconds(milliseconds);
        }
    }

    private bool IsCurrentGatherRecoveryPeer(NetPeer peer,string permitId)=>IsCurrentOutboxPeer(peer)&&_gatherPermitRecoveryPeers.TryGetValue(permitId,out GatherPermitRecoveryPeer recovery)&&recovery.Peer==peer;
    private bool HasLiveForeignGatherRecoveryPeer(string permitId,NetPeer peer)=>
        _gatherPermitRecoveryPeers.TryGetValue(permitId,out GatherPermitRecoveryPeer recovery)&&recovery.Peer!=null&&
        IsCurrentOutboxPeer(recovery.Peer)&&recovery.Peer!=peer;

    private static ZoneGatherPermitRecoveryClaim2 CopyGatherRecoveryClaim(ZoneGatherPermitRecoveryClaim2 p)=>new ZoneGatherPermitRecoveryClaim2{ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,FrozenRequestByteCount=p.FrozenRequestByteCount,LeaseHolderId=p.LeaseHolderId,LeaseRequestId=p.LeaseRequestId,LeaseMode=p.LeaseMode,LeaseRuntimeGeneration=p.LeaseRuntimeGeneration,LeaseFencingToken=p.LeaseFencingToken,LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds,CurrentConsumerEpoch=p.CurrentConsumerEpoch,CurrentConsumerClaimId=p.CurrentConsumerClaimId,CurrentGatewayInstanceId=p.CurrentGatewayInstanceId,CurrentRoutingOwnerFencingToken=p.CurrentRoutingOwnerFencingToken};

    private bool TrySendSourceRetireReceipt(NetPeer peer, ZoneSourceRetireReceipt2Packet receipt)
    {
        bool accepted = receipt != null && TrySendZoneEventControl(peer, receipt);
        ZoneSourceRetirementDiagnostics.Record(accepted ? ZoneSourceRetirementEvent.ReceiptSendAccepted : ZoneSourceRetirementEvent.ReceiptSendRejected);
        return accepted;
    }

    private bool BindNormalClosePeer(ZoneNormalCloseBegin2Packet begin, NetPeer peer, out bool peerChanged)
    {
        peerChanged = false;
        if (begin == null || peer == null) return false;
        if (!_normalCloseControlRetryByPlacement.TryGetValue(begin.PlacementId, out LinkedListNode<NormalCloseControlRetry> node))
        {
            if (_normalCloseControlRetryByPlacement.Count >= Math.Max(1, zoneOutboxMaximumActivePlacements)) return false;
            node = _normalCloseControlRetries.AddLast(new NormalCloseControlRetry { PlacementId = begin.PlacementId, Begin = CopyNormalCloseBegin(begin), CurrentPeer = peer });
            _normalCloseControlRetryByPlacement.Add(begin.PlacementId, node);
            peerChanged = true; return true;
        }
        if (!MatchesNormalClose(node.Value.Begin, begin)) return false;
        peerChanged = node.Value.CurrentPeer != peer; node.Value.CurrentPeer = peer;
        return true;
    }

    private void ScheduleNormalCloseReady(ZoneNormalCloseReady2Packet ready, NetPeer peer, DateTime now, bool resetRetry)
    {
        if (ready == null || !_normalCloseControlRetryByPlacement.TryGetValue(ready.PlacementId, out LinkedListNode<NormalCloseControlRetry> node) || !MatchesNormalClose(node.Value.Begin, ready)) return;
        NormalCloseControlRetry retry = node.Value; retry.Ready = CopyNormalCloseReady(ready); if (peer != null) retry.CurrentPeer = peer;
        if (resetRetry) { retry.NextSendUtc = now; retry.RetryExponent = 0; }
    }

    private void RetireNormalCloseControl(string placementId)
    {
        if (!_normalCloseControlRetryByPlacement.TryGetValue(placementId, out LinkedListNode<NormalCloseControlRetry> node)) return;
        _normalCloseControlRetryByPlacement.Remove(placementId); _normalCloseControlRetries.Remove(node);
    }

    private void FlushNormalCloseControlRetries()
    {
        DateTime now = GatherPermitRetryUtcNow(); int count = _normalCloseControlRetries.Count;
        for (int i = 0; i < count && _normalCloseControlRetries.First != null; i++)
        {
            LinkedListNode<NormalCloseControlRetry> node = _normalCloseControlRetries.First;
            _normalCloseControlRetries.RemoveFirst(); _normalCloseControlRetries.AddLast(node);
            NormalCloseControlRetry retry = node.Value;
            if (retry.NextSendUtc > now || retry.Ready == null) continue;
            if (retry.CurrentPeer == null || !IsCurrentGatherPermitPeer(retry.CurrentPeer, retry.Begin.SessionId))
            {
                retry.CurrentPeer = null;
                retry.NextSendUtc = now + GatherPermitControlRetryBaseDelay;
                continue;
            }
            // Moving the attempted node before stopping leaves the following placement at the
            // head for the next frame.  Do not rotate the whole list: a peer that can accept
            // only one control frame per frame would otherwise always select the same entry.
            TrySendZoneEventControl(retry.CurrentPeer, retry.Ready);
            long milliseconds = Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds << retry.RetryExponent, (long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            retry.RetryExponent = Math.Min(retry.RetryExponent + 1, MaximumGatherPermitControlRetryExponent); retry.NextSendUtc = now.AddMilliseconds(milliseconds);
            break;
        }
    }

    private void SendOrScheduleSourceRetireReceipt(NetPeer peer, ZoneSourceRetireReceipt2Packet receipt)
    {
        if (receipt == null || string.IsNullOrEmpty(receipt.SessionId) || string.IsNullOrEmpty(receipt.PlacementId)) return;
        ScheduleSourceRetireControl(receipt, peer, GatherPermitRetryUtcNow(), true);
    }

    private bool BindSourceRetirePeer(ZoneSourceRetire2Packet request, NetPeer peer, out bool peerChanged)
    {
        peerChanged = false;
        if (request == null || peer == null) return false;
        if (!_sourceRetireControlRetryByPlacement.TryGetValue(request.PlacementId, out LinkedListNode<SourceRetireControlRetry> node))
        {
            if (_sourceRetireControlRetryByPlacement.Count >= Math.Max(1, zoneOutboxMaximumActivePlacements)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ReceiptQueueBlocked);
            var pending = new SourceRetireControlRetry { SessionId = request.SessionId, PlacementId = request.PlacementId, Request = CopySourceRetireRequest(request), CurrentPeer = peer };
            node = _sourceRetireControlRetries.AddLast(pending); _sourceRetireControlRetryByPlacement.Add(request.PlacementId, node); peerChanged = true;
        }
        else if (!MatchesSourceRetire(node.Value.Request, request)) return ZoneSourceRetirementDiagnostics.Reject(ZoneSourceRetirementEvent.ReceiptQueueBlocked);
        else { peerChanged = node.Value.CurrentPeer != peer; node.Value.CurrentPeer = peer; }
        return true;
    }

    private void ScheduleSourceRetireControl(ZoneSourceRetireReceipt2Packet receipt, NetPeer peer, DateTime now, bool resetRetry)
    {
        bool created = false;
        if (!_sourceRetireControlRetryByPlacement.TryGetValue(receipt.PlacementId, out LinkedListNode<SourceRetireControlRetry> node))
        {
            if (_sourceRetireControlRetryByPlacement.Count >= Math.Max(1, zoneOutboxMaximumActivePlacements)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ReceiptQueueBlocked); return; }
            node = _sourceRetireControlRetries.AddLast(new SourceRetireControlRetry { SessionId = receipt.SessionId, PlacementId = receipt.PlacementId, Request = CopySourceRetireRequest(receipt) }); _sourceRetireControlRetryByPlacement.Add(receipt.PlacementId, node);
            created = true;
        }
        else if (!MatchesSourceRetire(node.Value.Request, receipt)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ReceiptQueueBlocked); return; }
        SourceRetireControlRetry value = node.Value; value.SessionId = receipt.SessionId; value.Receipt = receipt; if (peer != null) value.CurrentPeer = peer;
        if (created || resetRetry) { value.NextSendUtc = now; value.RetryExponent = 0; }
        ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ReceiptQueued);
    }

    private void RetireSourceRetireControl(string placementId)
    {
        if (!_sourceRetireControlRetryByPlacement.TryGetValue(placementId, out LinkedListNode<SourceRetireControlRetry> node)) return;
        _sourceRetireControlRetryByPlacement.Remove(placementId); _sourceRetireControlRetries.Remove(node);
    }

    private bool IsCurrentSourceRetirePeer(NetPeer peer, string placementId) => peer != null && !string.IsNullOrEmpty(placementId) &&
        IsCurrentOutboxPeer(peer) && _sourceRetireControlRetryByPlacement.TryGetValue(placementId, out LinkedListNode<SourceRetireControlRetry> node) && node.Value.CurrentPeer == peer;

    private void FlushSourceRetireControlRetries()
    {
        DateTime now = GatherPermitRetryUtcNow(); int count = _sourceRetireControlRetries.Count;
        for (int i = 0; i < count && _sourceRetireControlRetries.First != null; i++)
        {
            LinkedListNode<SourceRetireControlRetry> node = _sourceRetireControlRetries.First;
            _sourceRetireControlRetries.RemoveFirst(); _sourceRetireControlRetries.AddLast(node);
            SourceRetireControlRetry retry = node.Value;
            if (retry.NextSendUtc > now) continue;
            if (retry.Receipt == null || retry.CurrentPeer == null || !IsCurrentOutboxPeer(retry.CurrentPeer)) { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.ReceiptPeerUnavailable); retry.NextSendUtc = now + GatherPermitControlRetryBaseDelay; continue; }
            TrySendSourceRetireReceipt(retry.CurrentPeer, retry.Receipt);
            // A reliable enqueue is only a transport observation.  Keep the semantic obligation
            // and advance the bounded cadence until the exact application Confirm arrives.
            long milliseconds = Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds << retry.RetryExponent, (long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            retry.RetryExponent = Math.Min(retry.RetryExponent + 1, MaximumGatherPermitControlRetryExponent); retry.NextSendUtc = now.AddMilliseconds(milliseconds);
        }
    }

    /// <summary>
    /// BeginRemoteInitialJoin の入場条件を分解し、拒否理由を 1 つに特定して返す診断専用ヘルパー。
    /// 評価順と最終結果は元の巨大な `||` 条件と完全に同一（副作用のある式は含まれない）。
    /// 通す場合は null を返す。
    /// </summary>
    private string RejectRemoteInitialJoinReason(ClientJoin2Packet packet, NetPeer peer, out ZoneOutboxTrustedConnectionContext trusted)
    {
        trusted = null;
        // Cold lifecycle obligations reserve their capacity first; ordinary admission fails closed until then.
        if (_outboxRuntimeHost != null && !_outboxRuntimeHost.OrdinaryAdmissionOpen) return "OrdinaryAdmissionClosed";
        if (!_gatewayPeers.Contains(peer)) return "PeerNotGateway";
        if (!IsCurrentOutboxPeer(peer)) return "PeerNotCurrentOutboxPeer";
        if (!_outboxTrustedPeers.TryGetValue(peer, out trusted)) return "PeerNotTrusted";
        if (packet == null) return "PacketNull";
        if (!trusted.IsCurrentAuthenticated(packet)) return "NotAuthenticated";
        if (_outboxAdmission == null) return "OutboxAdmissionNull";
        if (_registrar == null || string.IsNullOrEmpty(_registrar.ZoneId)) return "RegistrarNotRegistered";
        if (_registrar.ZoneGeneration <= 0) return "ZoneGenerationInvalid";
        if (_outboxRuntimeHost?.SourceRetirement?.HasPendingLocalRetirementForSession(packet.SessionId) == true) return "PendingLocalRetirement";
        if (_pendingRemoteInitialJoins.ContainsKey(packet.SessionId) || HasNegativeInitialAdmissionForSession(packet.SessionId) || _sessionGateways.ContainsKey(packet.SessionId) || _sessionEntities.ContainsKey(packet.SessionId)) return "DuplicateSession";
        return null;
    }

    private int RemoteInitialAdmissionObligationCount()
    {
        // Pending/prepared/negative entries are all mirrors of coordinator reservations.  Only
        // handoff-first entries lack one, so add them to the exact capacity gate used by TryBegin.
        return (_outboxAdmission?.ReservedAdmissionCapacityCount ?? 0) + _earlyTransferHandoffs.Count;
    }

    private bool HasNegativeInitialAdmissionForSession(string sessionId)
    {
        foreach (NegativeRemoteInitialAdmissionRetry retry in _negativeRemoteInitialAdmissionRetries.Values)
            if (retry.Join.SessionId == sessionId) return true;
        return false;
    }

    private void BeginRemoteInitialJoin(ClientJoin2Packet packet, NetPeer peer)
    {
        string rejectReason = RejectRemoteInitialJoinReason(packet, peer, out ZoneOutboxTrustedConnectionContext trusted);
        if (rejectReason != null)
        {
            LogRemoteInitialJoinRejectionOnce(packet?.SessionId, rejectReason);
            return;
        }
        int joinVersion = _sessionJoinVersions.TryGetValue(packet.SessionId, out int previous) ? previous + 1 : 1;
        // NetPacketProcessor reuses packet instances.  Persist an immutable scalar copy before any async open.
        ClientJoin2Packet frozen = CopyRemoteInitialJoin(packet);
        EarlyTransferHandoff matchingEarly = null;
        foreach (KeyValuePair<string, EarlyTransferHandoff> pair in _earlyTransferHandoffs)
        {
            EarlyTransferHandoff early = pair.Value;
            bool sameAttempt = pair.Key == frozen.AdmissionAttemptId;
            bool sameSession = early.Destination.SessionId == frozen.SessionId;
            if (!sameAttempt && !sameSession) continue;
            if (matchingEarly != null || frozen.AdmissionPurpose != "Transfer" || !sameAttempt || !sameSession ||
                early.Peer != peer || !Matches(frozen, early.Destination))
            {
                LogRemoteInitialJoinRejectionOnce(frozen.SessionId, "EarlyTransferHandoffMismatch");
                return;
            }
            matchingEarly = early;
        }
        int admissionCount = RemoteInitialAdmissionObligationCount();
        if (matchingEarly == null && admissionCount >= Math.Max(1, zoneOutboxMaximumActivePlacements))
        {
            LogRemoteInitialJoinRejectionOnce(frozen.SessionId, "CapacityReached");
            return;
        }
        if (!_outboxAdmission.TryBeginInitialJoin(frozen, _registrar.ZoneId, _registrar.ZoneGeneration))
        {
            LogRemoteInitialJoinRejectionOnce(frozen.SessionId, "TryBeginInitialJoinRejected");
            return;
        }
        var pending = new PendingRemoteInitialJoin { Peer = peer, Packet = frozen, JoinVersion = joinVersion };
        _pendingRemoteInitialJoins.Add(frozen.SessionId, pending);
        if (matchingEarly != null)
        {
            if (_outboxAdmission.TryAuthorizePreparedTransfer(matchingEarly.Destination, matchingEarly.SignedHandoff, trusted))
            {
                _earlyTransferHandoffs.Remove(frozen.AdmissionAttemptId);
                pending.TransferHandoff = CopyTransferHandoff(matchingEarly.Packet);
            }
            else
            {
                // The bounded signed handoff remains the sole obligation.  Roll back the tentative
                // Join without deleting or replacing the handoff-first owner.
                AbortRemoteInitialAdmission(pending, "TransferHandoffAuthorizationRejected");
            }
        }
    }

    private static ClientJoin2Packet CopyRemoteInitialJoin(ClientJoin2Packet source)
    {
        return new ClientJoin2Packet
        {
            ProtocolVersion = source.ProtocolVersion, SessionId = source.SessionId, UserId = source.UserId, AuthSessionId = source.AuthSessionId,
            SessionEpoch = source.SessionEpoch, ConsumerEpoch = source.ConsumerEpoch, ConsumerClaimId = source.ConsumerClaimId, GatewayInstanceId = source.GatewayInstanceId,
            RoutingOwnerFencingToken = source.RoutingOwnerFencingToken, PlacementId = source.PlacementId, ZoneId = source.ZoneId, ZoneName = source.ZoneName,
            ZoneGeneration = source.ZoneGeneration, AdmissionAttemptId = source.AdmissionAttemptId, AdmissionPurpose = source.AdmissionPurpose, TransferId = source.TransferId, SpawnX = source.SpawnX, SpawnY = source.SpawnY, SpawnZ = source.SpawnZ,
            VelocityX = source.VelocityX, VelocityY = source.VelocityY, VelocityZ = source.VelocityZ, CurrentHealth = source.CurrentHealth,
            MaxHealth = source.MaxHealth, Attack = source.Attack,
        };
    }

    private static ZoneTransferSkillHandoff2Packet CopyTransferHandoff(ZoneTransferSkillHandoff2Packet source) => source == null ? null : new ZoneTransferSkillHandoff2Packet
    { ProtocolVersion = source.ProtocolVersion, PayloadBase64 = source.PayloadBase64, PayloadHash = source.PayloadHash, Mac = source.Mac };
    private static bool SameTransferHandoff(ZoneTransferSkillHandoff2Packet left, ZoneTransferSkillHandoff2Packet right) =>
        left != null && right != null && left.ProtocolVersion == right.ProtocolVersion && left.PayloadBase64 == right.PayloadBase64 &&
        left.PayloadHash == right.PayloadHash && left.Mac == right.Mac;

    private static ZoneAdmissionCommitted2Packet CopyAdmissionCommitted(ZoneAdmissionCommitted2Packet source) => source == null ? null : new ZoneAdmissionCommitted2Packet
    {
        ProtocolVersion=source.ProtocolVersion,SessionId=source.SessionId,UserId=source.UserId,AuthSessionId=source.AuthSessionId,SessionEpoch=source.SessionEpoch,
        ConsumerEpoch=source.ConsumerEpoch,ConsumerClaimId=source.ConsumerClaimId,GatewayInstanceId=source.GatewayInstanceId,RoutingOwnerFencingToken=source.RoutingOwnerFencingToken,
        PlacementId=source.PlacementId,ZoneId=source.ZoneId,ZoneName=source.ZoneName,ZoneGeneration=source.ZoneGeneration,AdmissionAttemptId=source.AdmissionAttemptId,
        AdmissionPurpose=source.AdmissionPurpose,TransferId=source.TransferId
    };

    private static ZoneTransferCommit2Packet CopyTransferCommit(ZoneTransferCommit2Packet source)
    {
        var copy = new ZoneTransferCommit2Packet
        {
            FinalEventSequence = source.FinalEventSequence,
            SwitchInputHash = source.SwitchInputHash,
            HasMotionState = source.HasMotionState,
            SpawnX = source.SpawnX,
            SpawnY = source.SpawnY,
            SpawnZ = source.SpawnZ,
            VelocityX = source.VelocityX,
            VelocityY = source.VelocityY,
            VelocityZ = source.VelocityZ,
            HasInputState = source.HasInputState,
            InputX = source.InputX,
            InputY = source.InputY,
            IsSprinting = source.IsSprinting,
            SourceEntityId = source.SourceEntityId,
            CatchUpSeconds = source.CatchUpSeconds,
        };
        ZoneTransferOrchestrationCanonical.CopyIdentity(source,copy); return copy;
    }
    private static bool SameTransferCommit(ZoneTransferCommit2Packet left, ZoneTransferCommit2Packet right) => left != null && right != null &&
        left.FinalEventSequence == right.FinalEventSequence && left.SwitchInputHash == right.SwitchInputHash && left.Mac == right.Mac &&
        ZoneTransferOrchestrationCanonical.TryReadIdentity(left, out ZoneTransferOrchestrationIdentity a) &&
        ZoneTransferOrchestrationCanonical.TryReadIdentity(right, out ZoneTransferOrchestrationIdentity b) && a.Equals(b);

    private static IReadOnlyList<ZoneTransferSkillCooldown> CopyCooldowns(IReadOnlyList<ZoneTransferSkillCooldown> source)
    {
        if (source == null || source.Count == 0) return Array.Empty<ZoneTransferSkillCooldown>();
        var copy = new ZoneTransferSkillCooldown[source.Count]; for (int i=0;i<copy.Length;i++) copy[i]=source[i]; return copy;
    }

    /// <summary>
    /// 診断専用。ordinary admission（ClientJoin2 の受理経路）が起動 or Gateway 登録から
    /// 一定時間経っても閉じたままのとき、1 回だけ Warning でその旨と lifecycle recovery の状態を出す。
    /// 挙動には一切影響しない。
    /// </summary>
    private void CheckOrdinaryAdmissionStillClosed()
    {
        if (_outboxRuntimeHost == null) return;
        if (_outboxRuntimeHost.OrdinaryAdmissionOpen)
        {
            _ordinaryAdmissionStillClosedWarningLogged = false;
            return;
        }
        if (_ordinaryAdmissionStillClosedWarningLogged) return;
        if (Time.unscaledTime - _ordinaryAdmissionWatchStartUnscaledTime < OrdinaryAdmissionStillClosedWarningDelaySeconds) return;
        _ordinaryAdmissionStillClosedWarningLogged = true;
        Debug.LogWarning($"[GatewayConnector] ordinary admission still closed: {_outboxRuntimeHost.OrdinaryAdmissionDiagnostics}");
    }

    private readonly int[] _sourceRetireDiagnosticStages = new int[ZoneSourceRetirementDiagnostics.StageCount];
    private void PublishSourceRetirementDiagnostics()
    {
        if (_outboxRuntimeHost?.SourceRetirement?.CopyDiagnosticStages(_sourceRetireDiagnosticStages) != true)
        { ZoneSourceRetirementDiagnostics.Publish(null, 0, 0); return; }
        int receipts = 0;
        foreach (SourceRetireControlRetry retry in _sourceRetireControlRetries) if (retry.Receipt != null) receipts++;
        ZoneSourceRetirementDiagnostics.Publish(_sourceRetireDiagnosticStages, _sourceRetireLocalLeaves.Count, receipts);
    }

    private void DrainRemoteOutboxAdmission()
    {
        if (_outboxInitializationCleanupHost != null)
        {
            _outboxInitializationCleanupHost.DrainCompletions();
            if (_outboxInitializationCleanupHost.ShutdownCompleted) _outboxInitializationCleanupHost = null;
        }
        if (_outboxRuntimeHost != null)
        {
            CheckOrdinaryAdmissionStillClosed();
            SyncLifecycleRecoveryRegistration();
            _outboxRuntimeHost.DrainCompletions();
            PumpLifecycleRecoveryOutbound();
            while (_outboxRuntimeHost.TryDequeueNormalCloseReady(out ZoneNormalCloseReady2Packet normalReady))
                ScheduleNormalCloseReady(normalReady, null, GatherPermitRetryUtcNow(), true);
            int gatherControlBudget=_outboxRuntimeHost.GatherPermits?.PendingOutboundCountForDrain??0;
            while (gatherControlBudget-->0&&
                   _outboxRuntimeHost.GatherPermits?.TryDequeueOutbound(out object gatherControl,out Action<bool> completeGatherControl)==true)
            {
                bool retained=true;
                if(gatherControl is ZoneGatherPermitGrant2Packet grant)
                    retained=TryScheduleCurrentGatherPermitControl(grant,GatherPermitRetryUtcNow());
                else if (gatherControl is ZoneGatherPermitReleaseReceipt2Packet receipt)
                    // The owner may reconnect between release completion and this drain.  Retain the
                    // receipt even without a current peer; it supersedes any unsent grant for this permit.
                    retained=TryScheduleCurrentGatherPermitControl(receipt,GatherPermitRetryUtcNow());
                else if (gatherControl is ZoneGatherPermitRecoveryOffer2 offer)
                    foreach (NetPeer gateway in _gatewayPeers) if (IsCurrentOutboxPeer(gateway)) TrySendZoneEventControl(gateway, offer);
                completeGatherControl?.Invoke(retained);
                if(!retained)break;
            }
            while(_outboxRuntimeHost.TransferDrain?.TryDequeue(out object transferControl)==true)
            {
                if(transferControl is ZoneTransferDrainReady2Packet||transferControl is ZoneTransferDrainAbortAck2Packet)ScheduleTransferDrainControl(transferControl);
            }
            // One claim per frame keeps an aborted item from being reclaimed in the same drain
            // forever, while the coordinator's queue still round-robins the bounded obligations.
            if (_outboxRuntimeHost.TryClaimSourceRetired(out ZoneSourceRetireLocalLeaveClaim leaveClaim))
            {
                try
                {
                    if (leaveClaim.RequiresLocalLeave) ExecuteSourceRetirementLocalLeave(leaveClaim.Request);
                    if (_outboxRuntimeHost.SourceRetirement.TryCompleteLocalRetirement(leaveClaim, out ZoneSourceRetireReceipt2Packet sourceReceipt)) { _sourceRetireLocalLeaves.Remove(leaveClaim.Request.PlacementId); SendOrScheduleSourceRetireReceipt(null, sourceReceipt); }
                }
                catch { ZoneSourceRetirementDiagnostics.Record(ZoneSourceRetirementEvent.LocalLeaveException); _outboxRuntimeHost.SourceRetirement.TryAbortLocalRetirement(leaveClaim); }
            }
            FlushGatherPermitControlRetries();
            FlushNormalCloseControlRetries();
            FlushSourceRetireControlRetries();
            FlushTransferDrainControlRetries();
            FlushNormalRetirementAppliedRetries();
        }
        PublishSourceRetirementDiagnostics();
        if (_outboxAdmission == null) return;
        if (_outboxRuntimeHost == null) _outboxAdmission.DrainCompletions();
        while (_outboxAdmission.TryDequeueResult(out ZoneInitialAdmissionResult2Packet ready))
        {
            if (ready.Outcome != "Ready")
            {
                HandleNegativeRemoteInitialAdmissionResult(ready);
                continue;
            }
            if (!_pendingRemoteInitialJoins.TryGetValue(ready.SessionId, out PendingRemoteInitialJoin pending) || _registrar == null ||
                ready.Outcome != "Ready" || string.IsNullOrEmpty(_registrar.ZoneId) || _registrar.ZoneId != ready.ZoneId || _registrar.ZoneGeneration != ready.ZoneGeneration ||
                !Matches(pending.Packet, ready) || pending.SpawnStarted || _sessionGateways.ContainsKey(ready.SessionId) || _sessionEntities.ContainsKey(ready.SessionId))
                continue;
            if (pending.Packet.AdmissionPurpose == "Transfer")
            {
                if (pending.TransferHandoff == null)
                {
                    // Handoff is sent after Gateway receives Prepare:Ok, while the durable open can
                    // complete first. Retain the exact Ready result and publish it when the handoff
                    // arrives; this preserves the immutable transfer tuple across packet reordering.
                    pending.Ready = CopyInitialAdmissionResult(ready);
                    continue;
                }
                PublishPreparedRemoteTransfer(pending, ready);
                continue;
            }
            pending.Ready = CopyInitialAdmissionResult(ready);
            pending.NextReadySendUtc = GatherPermitRetryUtcNow();
            _initialReadyRetryOrder.AddLast(pending);
        }
        FlushInitialReadyRetries();
        FlushPreparedTransferReadyRetries();
        FlushNegativeInitialAdmissionRetries();
        while (_outboxAdmission.TryDequeueActivation(out ZoneAdmissionActivationReady activation))
        {
            ClientJoin2Packet activeJoin = activation.Join;
            if (activeJoin.AdmissionPurpose == "Initial" && _pendingRemoteInitialJoins.TryGetValue(activeJoin.SessionId, out PendingRemoteInitialJoin initial) &&
                Matches(initial.Packet, activeJoin) && initial.ReadyQueueAccepted && initial.Committed != null && activation.Receipt != null && !initial.SpawnStarted)
            {
                initial.DurableActive = true; initial.SpawnStarted = true; _initialReadyRetryOrder.Remove(initial);
                GatherPermitRequestDiagnosticForTests?.Invoke("initial-admission-spawn-started");
                _ = SpawnRemoteInitialPlayerAsync(initial, activation.Receipt);
            }
            else if (activeJoin.AdmissionPurpose == "Initial")
            {
                bool known = _pendingRemoteInitialJoins.TryGetValue(activeJoin.SessionId, out PendingRemoteInitialJoin diag);
                GatherPermitRequestDiagnosticForTests?.Invoke("initial-admission-activation-skipped:known=" + known + (known ? ":matches=" + Matches(diag.Packet, activeJoin) + ":ready=" + diag.ReadyQueueAccepted + ":committed=" + (diag.Committed != null) + ":receipt=" + (activation.Receipt != null) + ":spawnStarted=" + diag.SpawnStarted : string.Empty));
            }
            else if (activeJoin.AdmissionPurpose == "Transfer" && _preparedRemoteTransfers.TryGetValue(activeJoin.SessionId, out PreparedRemoteTransferAdmission transfer) &&
                Matches(transfer.Join, activeJoin) && transfer.Commit != null && !transfer.ActivationStarted)
            {
                transfer.DurableActive = true; transfer.ActivationStarted = true;
                _ = ActivatePreparedRemoteTransferAsync(transfer, transfer.CommitIdentity, transfer.Commit, transfer.Cooldowns, transfer.ImportedAt);
            }
        }
        if (_outboxAdmission.TryDequeueCleanupProof(out ZoneInitialAdmissionCleanupProof proof))
        {
            string attemptId = proof.Join.AdmissionAttemptId;
            if (!_cleanupProofRetries.TryGetValue(attemptId, out CleanupProofRetry retry))
                _cleanupProofRetries.Add(attemptId, retry = new CleanupProofRetry());
            DateTime now = MonotonicInitialAdmissionCleanupRetryNow(retry, InitialAdmissionCleanupRetryUtcNow());
            if (now >= retry.NextSendUtc)
            {
                // A retry must reach a reconnected original Gateway even if another authenticated peer stayed connected.
                foreach (NetPeer cleanupGateway in new List<NetPeer>(_gatewayPeers))
                {
                    // Check before building the packet: when every peer is saturated, the retained
                    // proof stays fail-closed without repeated serialization on every FixedUpdate.
                    if (CanQueueInitialAdmissionCleanupControl(cleanupGateway))
                        TrySendInitialAdmissionCleanupControl(cleanupGateway, CleanupProof(proof));
                }
                ScheduleInitialAdmissionCleanupProofRetry(retry, now);
            }
        }
    }

    private void HandleNegativeRemoteInitialAdmissionResult(ZoneInitialAdmissionResult2Packet result)
    {
        if (result == null || result.Outcome == "Ready") return;
        if (_pendingRemoteInitialJoins.TryGetValue(result.SessionId, out PendingRemoteInitialJoin pending) && Matches(pending.Packet, result))
        {
            if (pending.Packet.AdmissionPurpose != "Transfer")
            {
                AbortRemoteInitialAdmission(pending, result.Outcome);
                return;
            }
            if (TryRetainNegativeInitialAdmissionResult(pending.Peer, pending.Packet, result))
                AbortRemoteInitialAdmission(pending, result.Outcome);
            return;
        }

        if (!_preparedRemoteTransfers.TryGetValue(result.SessionId, out PreparedRemoteTransferAdmission prepared) ||
            !Matches(prepared.Join, result)) return;

        // This is a local prepared-state failure notification.  Gateway alone decides whether
        // its matching source is pre-drain (exact Cancel) or post-drain (RecoveryRequired), so
        // retain the exact result without assuming source phase.  Once durable activation has
        // begun, retain the coordinator's RecoveryRequired and never roll it back locally.
        if (prepared.DurableActive || prepared.ActivationStarted || prepared.GameplayActivated || prepared.Commit != null) return;
        if (TryRetainNegativeInitialAdmissionResult(prepared.Peer, prepared.Join, result))
            RevokePreparedRemoteTransfer(prepared, result.Outcome);
    }

    private bool TryRetainNegativeInitialAdmissionResult(NetPeer peer, ClientJoin2Packet join, ZoneInitialAdmissionResult2Packet result)
    {
        if (join == null || result == null || result.Outcome == "Ready" || !Matches(join, result)) return false;
        if (_negativeRemoteInitialAdmissionRetries.TryGetValue(join.AdmissionAttemptId, out NegativeRemoteInitialAdmissionRetry existing))
            return Matches(existing.Join, result);

        // This entry replaces its still-present pending/prepared admission below, so it cannot
        // increase the aggregate A count.  Refuse an already-corrupt over-capacity state rather
        // than silently dropping a Gateway-visible failure notification.
        if (RemoteInitialAdmissionObligationCount() > Math.Max(1, zoneOutboxMaximumActivePlacements))
        {
            Debug.LogWarning("[GatewayConnector] negative remote admission retry was not retained because admission capacity is inconsistent.");
            return false;
        }
        _negativeRemoteInitialAdmissionRetries.Add(join.AdmissionAttemptId, new NegativeRemoteInitialAdmissionRetry
        {
            Peer = peer,
            Join = CopyRemoteInitialJoin(join),
            Result = CopyInitialAdmissionResult(result),
            NextSendUtc = GatherPermitRetryUtcNow(),
        });
        return true;
    }

    // Source retirement owns a one-shot claim.  The normal leave operation is idempotent for an
    // already removed session, so an Abort can safely retry only the still-pending local cleanup.
    private void ExecuteSourceRetirementLocalLeave(ZoneSourceRetire2Packet request)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (!_sourceRetireLocalLeaves.TryGetValue(request.PlacementId, out SourceRetireLocalLeaveProgress progress))
        {
            if (_sourceRetireLocalLeaves.Count >= Math.Max(1, zoneOutboxMaximumActivePlacements)) throw new InvalidOperationException("Source retirement local leave capacity is exhausted.");
            bool hasEntityId = _sessionEntities.TryGetValue(request.SessionId, out int entityId);
            bool hasJoinVersion = _sessionJoinVersions.TryGetValue(request.SessionId, out int joinVersion);
            bool hasGatewayPeer = _sessionGateways.TryGetValue(request.SessionId, out NetPeer gatewayPeer);
            progress = new SourceRetireLocalLeaveProgress { HasEntityId = hasEntityId, EntityId = entityId, HasJoinVersion = hasJoinVersion, JoinVersion = joinVersion, HasGatewayPeer = hasGatewayPeer, GatewayPeer = gatewayPeer };
            _sourceRetireLocalLeaves.Add(request.PlacementId, progress);
        }
        if (_sessionEntities.TryGetValue(request.SessionId, out int currentEntityId) && (!progress.HasEntityId || currentEntityId != progress.EntityId) ||
            _sessionJoinVersions.TryGetValue(request.SessionId, out int currentJoinVersion) && (!progress.HasJoinVersion || currentJoinVersion != progress.JoinVersion) ||
            _sessionGateways.TryGetValue(request.SessionId, out NetPeer currentGatewayPeer) && (!progress.HasGatewayPeer || currentGatewayPeer != progress.GatewayPeer))
            throw new InvalidOperationException("The current session maps do not match the frozen source retirement owner.");
        OnClientLeave(request.SessionId, request.RetirementReason == "Switch", progress.HasEntityId ? progress.EntityId : (int?)null);
        RevokeExactRetiredPreparedTransfer(request);
        // The claim is issued only after exact physical retirement. Keep the import through
        // activation and ACK replays, then free it after the retired actor has left locally.
        _transferSkillHandoffs?.TryReleaseRetiredDestination(new ZoneTransferAdmissionTuple(
            request.ProtocolVersion, request.SessionId, request.UserId, request.AuthSessionId, request.SessionEpoch,
            request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken,
            request.PlacementId, request.ZoneId, request.ZoneName, request.ZoneGeneration, request.AdmissionAttemptId,
            request.AdmissionPurpose, request.TransferId));
    }

    private void RevokeExactRetiredPreparedTransfer(ZoneSourceRetire2Packet request)
    {
        if (request != null &&
            _preparedRemoteTransfers.TryGetValue(request.SessionId, out PreparedRemoteTransferAdmission prepared) &&
            Matches(prepared.Join, request))
            RevokePreparedRemoteTransfer(prepared, "SourceRetired");
    }

    internal static bool CanQueueInitialAdmissionCleanupControl(ConnectionState connectionState, int reliableControlQueueCount)
        => connectionState == ConnectionState.Connected && reliableControlQueueCount >= 0 && reliableControlQueueCount < MaximumInitialAdmissionCleanupReliableQueue;

    private bool CanQueueInitialAdmissionCleanupControl(NetPeer peer)
    {
        if (_server == null || peer == null) return false;
        try
        {
            return CanQueueInitialAdmissionCleanupControl(peer.ConnectionState,
                peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true));
        }
        catch { return false; }
    }

    private bool TrySendInitialAdmissionCleanupControl<T>(NetPeer peer, T packet) where T : class, new()
    {
        if (!CanQueueInitialAdmissionCleanupControl(peer)) return false;
        _server.SendControlPacket(peer, packet);
        return true;
    }

    private static DateTime InitialAdmissionCleanupRetryUtcNow()
        => InitialAdmissionCleanupRetryUtcNowForTests != null ? InitialAdmissionCleanupRetryUtcNowForTests() : DateTime.UtcNow;

    private static DateTime MonotonicInitialAdmissionCleanupRetryNow(CleanupProofRetry retry, DateTime observedNow)
    {
        if (observedNow > retry.LastClockUtc) retry.LastClockUtc = observedNow;
        return retry.LastClockUtc;
    }

    private static void ScheduleInitialAdmissionCleanupProofRetry(CleanupProofRetry retry, DateTime now)
    {
        int exponent = Math.Min(retry.RetryExponent, MaximumInitialAdmissionCleanupRetryExponent);
        long delayTicks = Math.Min(InitialAdmissionCleanupRetryBaseDelay.Ticks << exponent, InitialAdmissionCleanupRetryMaxDelay.Ticks);
        retry.NextSendUtc = now > DateTime.MaxValue.AddTicks(-delayTicks) ? DateTime.MaxValue : now.AddTicks(delayTicks);
        retry.RetryExponent = Math.Min(exponent + 1, MaximumInitialAdmissionCleanupRetryExponent);
    }

    private void RequestInitialAdmissionCleanupProofRetry()
    {
        foreach (CleanupProofRetry retry in _cleanupProofRetries.Values)
        {
            retry.NextSendUtc = DateTime.MinValue;
            retry.RetryExponent = 0;
        }
    }

    private void RequestNegativeInitialAdmissionRetry()
    {
        foreach (NegativeRemoteInitialAdmissionRetry retry in _negativeRemoteInitialAdmissionRetries.Values)
        {
            retry.NextSendUtc = DateTime.MinValue;
            retry.RetryExponent = 0;
        }
    }

    private async Task SpawnRemoteInitialPlayerAsync(PendingRemoteInitialJoin pending, ZoneAdmissionCommittedReceipt2Packet receipt)
    {
        ClientJoin2Packet packet = pending.Packet;
        Vector3 spawn = ResolveJoinSpawnPosition(false, new Vector3(packet.SpawnX, packet.SpawnY, packet.SpawnZ), playerRespawnPosition);
        GameObject obj = null;
        try
        {
            obj = await NetworkEntitySpawner.InstantiateAsync(PlayerPrefabKey, spawn);
        }
        catch { AbortRemoteInitialAdmission(pending, "SpawnException"); return; }
        if (obj == null) { AbortRemoteInitialAdmission(pending, "SpawnNull"); return; }

        obj.SetActive(false);
        pending.StagedObject = obj;
        pending.StagedEntityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        pending.StagedEntityRegistered = true;
        if (!IsDurablyActiveRemoteInitialAdmission(pending))
        { AbortRemoteInitialAdmission(pending, "SpawnStaleOrFailed"); return; }

        try
        {
            if (obj.TryGetComponent(out PlayerMovement movement))
            {
                movement.Teleport(spawn);
                movement.SetVelocity(new Vector3(packet.VelocityX, packet.VelocityY, packet.VelocityZ));
                movement.SetSimulationPaused(false);
            }
            SetUpPlayerCombat(pending.StagedEntityId, obj, packet.CurrentHealth, packet.MaxHealth, packet.Attack, packet.FlatDefense);
            obj.SetActive(true);

            int id = pending.StagedEntityId;
            GatherPermitRequestDiagnosticForTests?.Invoke("initial-admission-spawned");
            _sessionGateways[packet.SessionId] = pending.Peer;
            _sessionTransferSequences[packet.SessionId] = 0;
            _sessionJoinVersions[packet.SessionId] = pending.JoinVersion;
            _sessionEntities[packet.SessionId] = id;
            _entitySessions[id] = packet.SessionId;
            _preReadyAdmissionPayloads[packet.SessionId] = new List<byte[]>();
            SendTargetedPacket(packet.SessionId, BuildSpawnPacket(id, obj, true, PlayerPrefabKey));
            SendHealthSnapshot(packet.SessionId, id, obj);
            SendAdminWorldSceneBinding(packet.SessionId);
        }
        catch { AbortRemoteInitialAdmission(pending, "SpawnCommitException"); return; }

        if (!IsCommittedRemoteInitialAdmission(pending)) { AbortRemoteInitialAdmission(pending, "ActiveOwnerExpired"); return; }
        try
        {
#if UNITY_EDITOR
            EditorBeforeAdmissionOwnerFlush?.Invoke(pending.Peer, pending.Ready);
#endif
            FlushAdmissionPayloads(packet.SessionId, pending.Peer);
            AddVisibleEntity(packet.SessionId, GetVisibleEntities(packet.SessionId), _sessionEntities[packet.SessionId]);
            RefreshAllInterests();
        }
        catch
        {
            AbortRemoteInitialAdmission(pending, "OwnerFlushFailed");
            pending.Peer.Disconnect();
            return;
        }
        if (!_outboxAdmission.TryCompleteGameplayActivation(packet, out ZoneAdmissionCommittedReceipt2Packet durableReceipt) || durableReceipt == null)
        {
            AbortRemoteInitialAdmission(pending, "ActivationCompletionRejected");
            return;
        }
        _pendingRemoteInitialJoins.Remove(packet.SessionId);
        pending.StagedObject = null;
        pending.StagedEntityId = -1;
        pending.StagedEntityRegistered = false;
        try
        {
            RegisterRemoteActiveSessionUser(packet);
            _server.SendControlPacket(pending.Peer, durableReceipt);
            SendRemotePlayerEntityBinding(packet, pending.Peer, _sessionEntities[packet.SessionId]);
        }
        catch { pending.Peer.Disconnect(); }
    }

    private void PublishPreparedRemoteTransfer(PendingRemoteInitialJoin pending, ZoneInitialAdmissionResult2Packet ready)
    {
        ClientJoin2Packet join = pending.Packet;
        if (!_pendingRemoteInitialJoins.TryGetValue(join.SessionId, out PendingRemoteInitialJoin current) || !ReferenceEquals(current, pending) ||
            join.AdmissionPurpose != "Transfer" || !_gatewayPeers.Contains(pending.Peer) || !IsCurrentOutboxPeer(pending.Peer) ||
            _registrar == null || _registrar.ZoneId != join.ZoneId || _registrar.ZoneGeneration != join.ZoneGeneration || !Matches(join, ready) ||
            _sessionGateways.ContainsKey(join.SessionId) || _sessionEntities.ContainsKey(join.SessionId) ||
            pending.TransferHandoff == null ||
            !_outboxTrustedPeers.TryGetValue(pending.Peer, out ZoneOutboxTrustedConnectionContext trusted) || !trusted.IsCurrentAuthenticated(join) ||
            _preparedRemoteTransfers.Count >= Math.Max(1, zoneOutboxMaximumActivePlacements) || _preparedRemoteTransfers.ContainsKey(join.SessionId) ||
            _outboxAdmission == null || !_outboxAdmission.CanPublishReady(ready) || !_outboxAdmission.TryRetainTransferReadyPending(ready))
        {
            AbortRemoteInitialAdmission(pending, "TransferReadyRejected");
            return;
        }

        var prepared = new PreparedRemoteTransferAdmission
        {
            Peer = pending.Peer,
            Join = CopyRemoteInitialJoin(join),
            Ready = CopyInitialAdmissionResult(ready),
            TrustedConnection = trusted,
            HandoffPacket = CopyTransferHandoff(pending.TransferHandoff),
            NextReadySendUtc = GatherPermitRetryUtcNow(),
        };
        _preparedRemoteTransfers.Add(join.SessionId, prepared);
        _preparedTransferReadyRetryOrder.AddLast(prepared);
        _pendingRemoteInitialJoins.Remove(join.SessionId);
    }

    private void FlushInitialReadyRetries()
    {
        DateTime now = GatherPermitRetryUtcNow(); int count = _initialReadyRetryOrder.Count;
        for (int i = 0; i < count && _initialReadyRetryOrder.First != null; i++)
        {
            LinkedListNode<PendingRemoteInitialJoin> node = _initialReadyRetryOrder.First;
            _initialReadyRetryOrder.RemoveFirst(); _initialReadyRetryOrder.AddLast(node);
            PendingRemoteInitialJoin pending = node.Value;
            if (pending.ReadyQueueAccepted || pending.NextReadySendUtc > now || !IsPendingRemoteInitialAdmission(pending, pending.Ready)) continue;
            if (TrySendZoneEventControl(pending.Peer, pending.Ready) && _outboxAdmission.TryMarkReadyPublished(pending.Ready))
            { pending.ReadyQueueAccepted = true; _initialReadyRetryOrder.Remove(node); }
            long milliseconds = Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds << pending.ReadyRetryExponent,
                (long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            pending.ReadyRetryExponent = Math.Min(pending.ReadyRetryExponent + 1, MaximumGatherPermitControlRetryExponent);
            pending.NextReadySendUtc = now.AddMilliseconds(milliseconds);
        }
    }

    private void FlushNegativeInitialAdmissionRetries()
    {
        DateTime now = GatherPermitRetryUtcNow();
        foreach (NegativeRemoteInitialAdmissionRetry retry in _negativeRemoteInitialAdmissionRetries.Values)
        {
            if (retry.NextSendUtc > now) continue;
            if (TryResolveNegativeInitialAdmissionPeer(retry, out NetPeer peer))
            {
                retry.Peer = peer;
                TrySendZoneEventControl(peer, retry.Result);
            }
            int exponent = Math.Min(retry.RetryExponent, MaximumGatherPermitControlRetryExponent);
            long milliseconds = Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds << exponent,
                (long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            retry.RetryExponent = Math.Min(exponent + 1, MaximumGatherPermitControlRetryExponent);
            retry.NextSendUtc = now.AddMilliseconds(milliseconds);
        }
    }

    private bool TryResolveNegativeInitialAdmissionPeer(NegativeRemoteInitialAdmissionRetry retry, out NetPeer peer)
    {
        peer = null;
        if (retry?.Peer != null && IsCurrentOutboxPeer(retry.Peer) &&
            _outboxTrustedPeers.TryGetValue(retry.Peer, out ZoneOutboxTrustedConnectionContext preferred) &&
            preferred.IsCurrentAuthenticated(retry.Join))
        {
            peer = retry.Peer;
            return true;
        }
        foreach (NetPeer candidate in _gatewayPeers)
        {
            if (IsCurrentOutboxPeer(candidate) && _outboxTrustedPeers.TryGetValue(candidate, out ZoneOutboxTrustedConnectionContext trusted) &&
                trusted.IsCurrentAuthenticated(retry.Join))
            {
                peer = candidate;
                return true;
            }
        }
        return false;
    }

    private async Task ActivatePreparedRemoteTransferAsync(PreparedRemoteTransferAdmission prepared,ZoneTransferOrchestrationIdentity identity,ZoneTransferCommit2Packet commit,IReadOnlyList<ZoneTransferSkillCooldown> cooldowns,long importedAt)
    {
        GameObject instantiated = null;
        bool activationCompleted = false;
        try
        {
            if(!prepared.GameplayActivated)
            {
                ClientJoin2Packet join=prepared.Join;
                bool hasCommitMotion=commit!=null&&commit.HasMotionState&&
                    float.IsFinite(commit.SpawnX)&&float.IsFinite(commit.SpawnY)&&float.IsFinite(commit.SpawnZ)&&
                    float.IsFinite(commit.VelocityX)&&float.IsFinite(commit.VelocityY)&&float.IsFinite(commit.VelocityZ);
                Vector3 spawn=hasCommitMotion?new Vector3(commit.SpawnX,commit.SpawnY,commit.SpawnZ):new Vector3(join.SpawnX,join.SpawnY,join.SpawnZ);
                Vector3 velocity=hasCommitMotion?new Vector3(commit.VelocityX,commit.VelocityY,commit.VelocityZ):new Vector3(join.VelocityX,join.VelocityY,join.VelocityZ);
                GameObject obj=await NetworkEntitySpawner.InstantiateAsync(PlayerPrefabKey,spawn);instantiated=obj;
#if UNITY_EDITOR
                EditorAfterTransferInstantiationForTests?.Invoke();
#endif
                if(obj==null||!prepared.DurableActive||!IsCurrentPreparedRemoteTransfer(prepared)){AbandonPreparedTransferActivation(prepared,obj);return;}
                if(!TryBuildTransferredCooldownDeadlines(cooldowns,importedAt,out Dictionary<string,long> deadlines)){AbandonPreparedTransferActivation(prepared,obj);return;}
                obj.SetActive(false);
                int id=NetworkEntityManager.SpawnEntityOnServer(obj);prepared.ActivatedObject=obj;prepared.ActivatedEntityId=id;
                bool hasCommitInput=commit!=null&&commit.HasInputState&&float.IsFinite(commit.InputX)&&float.IsFinite(commit.InputY);
                if(obj.TryGetComponent(out PlayerMovement movement))
                {
                    movement.Teleport(spawn);
                    movement.SetVelocity(velocity);
                    movement.SetSimulationPaused(false);
                    float instantiateElapsed=prepared.CommitReceivedUnscaledTime>0f?Mathf.Max(0f,Time.unscaledTime-prepared.CommitReceivedUnscaledTime):0f;
                    float commitCatchUp=commit!=null&&float.IsFinite(commit.CatchUpSeconds)?Mathf.Max(0f,commit.CatchUpSeconds):0f;
                    float totalCatchUp=Mathf.Clamp(commitCatchUp+instantiateElapsed,0f,0.5f);
                    if(totalCatchUp>0.001f&&(hasCommitInput||velocity.sqrMagnitude>0.0001f))
                    {
                        float inputX=hasCommitInput?commit.InputX:0f;
                        float inputY=hasCommitInput?commit.InputY:0f;
                        bool isSprinting=hasCommitInput&&commit.IsSprinting;
                        const float fixedStep=1f/60f;
                        float remaining=totalCatchUp;
                        while(remaining>0.0001f)
                        {
                            float dt=Mathf.Min(fixedStep,remaining);
                            movement.Move(inputX,inputY,false,isSprinting,dt);
                            remaining-=dt;
                        }
                    }
                }
                SetUpPlayerCombat(id,obj,join.CurrentHealth,join.MaxHealth,join.Attack,join.FlatDefense);_sessionGateways[join.SessionId]=prepared.Peer;_sessionTransferSequences[join.SessionId]=0;_sessionEntities[join.SessionId]=id;_entitySessions[id]=join.SessionId;_transferredSkillCooldownDeadlines[join.SessionId]=deadlines;
                obj.SetActive(true);prepared.GameplayActivated=true;
                if(hasCommitInput)
                {
                    ServerMovementSystem movementSystem=FindFirstObjectByType<ServerMovementSystem>();
                    movementSystem?.SeedTransferredInputState(id,new Vector2(commit.InputX,commit.InputY),commit.IsSprinting);
                }
#if UNITY_EDITOR
                EditorAfterTransferGameplayRegistrationForTests?.Invoke();
#endif
                SendTargetedPacket(join.SessionId,BuildSpawnPacket(id,obj,true,PlayerPrefabKey));SendHealthSnapshot(join.SessionId,id,obj);SendAdminWorldSceneBinding(join.SessionId);AddVisibleEntity(join.SessionId,GetVisibleEntities(join.SessionId),id);RefreshAllInterests();
            }
            if(!prepared.VisitSubmitted)
            {
                if(_outboxRuntimeHost==null||!_outboxRuntimeHost.Runtime.TrySubmitEvent(identity.Destination.PlacementId,ZoneEventDraft.ZoneVisited(identity.TransferId),DateTime.UtcNow))return;
                _outboxRuntimeHost.NotifyEventSubmitted(identity.Destination.PlacementId);
                prepared.VisitSubmitted=true;
            }
            if(!IsCurrentPreparedRemoteTransfer(prepared)){AbandonPreparedTransferActivation(prepared,instantiated);return;}
            var activated=new ZoneTransferActivated2Packet{FinalEventSequence=commit.FinalEventSequence,SwitchInputHash=commit.SwitchInputHash,ActivationReceiptId=Guid.NewGuid().ToString("D")};ZoneTransferOrchestrationCanonical.Populate(activated,identity);activated.Mac=ZoneTransferOrchestrationCanonical.Sign(activated,_transferOrchestrationKey);
#if UNITY_EDITOR
            EditorBeforeTransferActivationCompletionForTests?.Invoke();
#endif
            if(!_outboxAdmission.TryCompleteGameplayActivation(prepared.Join,out _)){AbandonPreparedTransferActivation(prepared,instantiated);return;}
            RegisterRemoteActiveSessionUser(prepared.Join);
            prepared.Activated=activated;activationCompleted=true;
            if (TrySendZoneEventControl(prepared.Peer,activated))
                SendRemotePlayerEntityBinding(prepared.Join, prepared.Peer, prepared.ActivatedEntityId);
        }
        catch
        {
            if(!activationCompleted)AbandonPreparedTransferActivation(prepared,instantiated);
        }
        finally{prepared.ActivationStarted=false;}
    }

    private void AbandonPreparedTransferActivation(PreparedRemoteTransferAdmission prepared,GameObject instantiated)
    {
        if(prepared==null)return;
        prepared.ActivationAbandoned=true;
        _outboxAdmission?.TryAbandonGameplayActivation(prepared.Join);
        string sessionId=prepared.Join.SessionId;
        bool ownsGateway=_sessionGateways.TryGetValue(sessionId,out NetPeer gateway)&&gateway==prepared.Peer;
        bool ownsSessionEntity=prepared.ActivatedEntityId>=0&&_sessionEntities.TryGetValue(sessionId,out int entityId)&&entityId==prepared.ActivatedEntityId;
        bool ownsReverse=prepared.ActivatedEntityId>=0&&_entitySessions.TryGetValue(prepared.ActivatedEntityId,out string owner)&&owner==sessionId;
        bool ownsEntity=prepared.ActivatedEntityId>=0&&prepared.ActivatedObject!=null&&NetworkEntityManager.GetEntity(prepared.ActivatedEntityId)==prepared.ActivatedObject;
        bool ownsSession=ownsGateway&&ownsSessionEntity&&ownsReverse&&ownsEntity;
        if(ownsSession)OnClientLeave(sessionId);
        else if(ownsEntity)
        {
            if(ownsSessionEntity)_sessionEntities.Remove(sessionId);
            if(ownsReverse)_entitySessions.Remove(prepared.ActivatedEntityId);
            if(ownsGateway&&(!_sessionEntities.TryGetValue(sessionId,out int currentEntity)||currentEntity==prepared.ActivatedEntityId))
            {
                _sessionGateways.Remove(sessionId);_sessionTransferSequences.Remove(sessionId);_transferredSkillCooldownDeadlines.Remove(sessionId);
            }
            _reportedHealth.Remove(prepared.ActivatedEntityId);
            _combatSystem?.UnregisterHealth(prepared.ActivatedEntityId);
            _skillCombatSystem?.UnregisterPlayer(prepared.ActivatedEntityId);
            NetworkEntityManager.RemoveEntity(prepared.ActivatedEntityId);
        }
        else if(instantiated!=null&&prepared.ActivatedObject==null)NetworkEntitySpawner.Release(instantiated);
        prepared.ActivatedObject=null;prepared.ActivatedEntityId=-1;prepared.GameplayActivated=false;
    }

    private void FlushPreparedTransferReadyRetries()
    {
        DateTime now = GatherPermitRetryUtcNow();
        var turn = new List<PreparedRemoteTransferAdmission>(_preparedTransferReadyRetryOrder);
        bool attempted = false;
        foreach (PreparedRemoteTransferAdmission prepared in turn)
        {
            if (!IsCurrentPreparedRemoteTransfer(prepared) || prepared.NextReadySendUtc > now) continue;
            attempted = true;
            bool queued = TrySendZoneEventControl(prepared.Peer, prepared.Ready);
            if (queued && !prepared.ReadyQueueAccepted)
            {
                if (_outboxAdmission == null || !_outboxAdmission.TryMarkReadyPublished(prepared.Ready))
                {
                    RevokePreparedRemoteTransfer(prepared, "ReadyStateInvalid");
                    continue;
                }
                prepared.ReadyQueueAccepted = true;
                if (prepared.HandoffPacket != null && ZoneTransferSkillHandoffPayload.TryDecodeBase64(prepared.HandoffPacket.PayloadBase64, out ZoneTransferSkillHandoffPayload frozenPayload) &&
                    _outboxAdmission.TryGetPreparedTransferAdmissionSnapshot(frozenPayload.Destination, prepared.TrustedConnection, out PreparedTransferAdmissionSnapshot snapshot) &&
                    _transferSkillHandoffs.TryImport(prepared.HandoffPacket, snapshot, out ZoneTransferSkillHandoffAck2Packet acknowledgement))
                {
                    prepared.HandoffImported = true;
                    TrySendZoneEventControl(prepared.Peer, acknowledgement);
                }
                // If import capacity is still occupied, this durable bounded Prepared entry is
                // retained. Fall through to the same Ready cadence; an exact handoff replay may
                // import it after the earlier obligation completes.
            }
            long milliseconds = Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds << prepared.ReadyRetryExponent,
                (long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            prepared.ReadyRetryExponent = Math.Min(prepared.ReadyRetryExponent + 1, MaximumGatherPermitControlRetryExponent);
            prepared.NextReadySendUtc = now.AddMilliseconds(milliseconds);
        }
        // Shift one retained obligation per drain so a peer with only one queue slot available
        // cannot let the same Ready win every retry round.
        if (attempted && _preparedTransferReadyRetryOrder.Count > 1)
        {
            LinkedListNode<PreparedRemoteTransferAdmission> first = _preparedTransferReadyRetryOrder.First;
            _preparedTransferReadyRetryOrder.RemoveFirst();
            _preparedTransferReadyRetryOrder.AddLast(first);
        }
    }

    private bool ScheduleNormalRetirementApplied(ZoneNormalRetirementApplied2Packet packet, NetPeer peer)
    {
        if (packet == null || peer == null || !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted) ||
            _outboxRuntimeHost?.SourceRetirement?.TryAuthorizeNormalRetirementApplied(packet, trusted) != true) return false;
        bool created = false;
        if (!_normalRetirementAppliedControlRetryByPlacement.TryGetValue(packet.PlacementId, out LinkedListNode<NormalRetirementAppliedControlRetry> node))
        {
            if (_normalRetirementAppliedControlRetryByPlacement.Count >= Math.Max(1, zoneOutboxMaximumActivePlacements)) return false;
            node = _normalRetirementAppliedControlRetries.AddLast(new NormalRetirementAppliedControlRetry { Packet = CopyNormalRetirementApplied(packet) });
            _normalRetirementAppliedControlRetryByPlacement.Add(packet.PlacementId, node);
            created = true;
        }
        else if (!SameNormalRetirementApplied(node.Value.Packet, packet)) return false;
        bool peerChanged = !ReferenceEquals(node.Value.CurrentPeer, peer);
        node.Value.CurrentPeer = peer;
        if (created || peerChanged) { node.Value.NextSendUtc = GatherPermitRetryUtcNow(); node.Value.RetryExponent = 0; }
        return true;
    }

    private void FlushNormalRetirementAppliedRetries()
    {
        DateTime now = GatherPermitRetryUtcNow(); bool attempted = false;
        foreach (NormalRetirementAppliedControlRetry retry in new List<NormalRetirementAppliedControlRetry>(_normalRetirementAppliedControlRetries))
        {
            if (retry.NextSendUtc > now) continue;
            attempted = true;
            if (retry.CurrentPeer != null && IsCurrentOutboxPeer(retry.CurrentPeer) &&
                _outboxTrustedPeers.TryGetValue(retry.CurrentPeer, out ZoneOutboxTrustedConnectionContext trusted) &&
                _outboxRuntimeHost?.SourceRetirement?.TryAuthorizeNormalRetirementApplied(retry.Packet, trusted) == true)
                TrySendZoneEventControl(retry.CurrentPeer, retry.Packet);
            int exponent = Math.Min(retry.RetryExponent, MaximumGatherPermitControlRetryExponent);
            long milliseconds = Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds << exponent, (long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            retry.RetryExponent = Math.Min(exponent + 1, MaximumGatherPermitControlRetryExponent);
            retry.NextSendUtc = now.AddMilliseconds(milliseconds);
        }
        if (attempted && _normalRetirementAppliedControlRetries.Count > 1)
        {
            LinkedListNode<NormalRetirementAppliedControlRetry> first = _normalRetirementAppliedControlRetries.First;
            _normalRetirementAppliedControlRetries.RemoveFirst(); _normalRetirementAppliedControlRetries.AddLast(first);
        }
    }

    private void RetireNormalRetirementAppliedControl(string placementId)
    {
        if (!_normalRetirementAppliedControlRetryByPlacement.Remove(placementId, out LinkedListNode<NormalRetirementAppliedControlRetry> node)) return;
        _normalRetirementAppliedControlRetries.Remove(node);
    }

    private void RebindNormalRetirementApplied(NetPeer peer)
    {
        if (peer == null || !IsCurrentOutboxPeer(peer) || !_outboxTrustedPeers.TryGetValue(peer, out ZoneOutboxTrustedConnectionContext trusted)) return;
        DateTime now = GatherPermitRetryUtcNow();
        foreach (NormalRetirementAppliedControlRetry retry in _normalRetirementAppliedControlRetries)
            if (_outboxRuntimeHost?.SourceRetirement?.TryRebindNormalRetirementApplied(retry.Packet.PlacementId, trusted, out bool bindingChanged) == true)
            {
                retry.CurrentPeer = peer;
                if (bindingChanged) { retry.NextSendUtc = now; retry.RetryExponent = 0; }
            }
    }

    private static ZoneNormalRetirementApplied2Packet CopyNormalRetirementApplied(ZoneNormalRetirementApplied2Packet p) => new ZoneNormalRetirementApplied2Packet
    {
        ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,
        ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,
        PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,
        AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,RetirementId=p.RetirementId,RetirementReason=p.RetirementReason,
        FinalEventSequence=p.FinalEventSequence,SourceRetireReceiptId=p.SourceRetireReceiptId,AppliedId=p.AppliedId,
    };

    private static bool SameNormalRetirementApplied(ZoneNormalRetirementApplied2Packet a, ZoneNormalRetirementApplied2Packet b) =>
        a != null && b != null && a.ProtocolVersion==b.ProtocolVersion && a.SessionId==b.SessionId && a.UserId==b.UserId &&
        a.AuthSessionId==b.AuthSessionId && a.SessionEpoch==b.SessionEpoch && a.ConsumerEpoch==b.ConsumerEpoch &&
        a.ConsumerClaimId==b.ConsumerClaimId && a.GatewayInstanceId==b.GatewayInstanceId &&
        a.RoutingOwnerFencingToken==b.RoutingOwnerFencingToken && a.PlacementId==b.PlacementId && a.ZoneId==b.ZoneId &&
        a.ZoneName==b.ZoneName && a.ZoneGeneration==b.ZoneGeneration && a.AdmissionAttemptId==b.AdmissionAttemptId &&
        a.AdmissionPurpose==b.AdmissionPurpose && a.TransferId==b.TransferId && a.RetirementId==b.RetirementId &&
        a.RetirementReason==b.RetirementReason && a.FinalEventSequence==b.FinalEventSequence &&
        a.SourceRetireReceiptId==b.SourceRetireReceiptId && a.AppliedId==b.AppliedId;

    private void ScheduleTransferDrainControl(object packet,NetPeer preferredPeer=null)
    {
        if(packet is not ZoneTransferOrchestrationPacket control||!ZoneTransferOrchestrationCanonical.TryReadIdentity(control,out ZoneTransferOrchestrationIdentity identity)||
            !TryResolveTransferControlPeer(packet,identity,preferredPeer,out NetPeer peer)||
            !_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted)||_outboxRuntimeHost?.TransferDrain?.TryAuthorizeControl(packet,trusted)!=true)return;
        if(_transferDrainControlRetryByTransfer.TryGetValue(identity.TransferId,out LinkedListNode<TransferDrainControlRetry> existing))
        {
            if(!SameTransferDrainControl(existing.Value.Packet,packet))return;
            existing.Value.CurrentPeer=peer;
            return;
        }
        if(_transferDrainControlRetryByTransfer.Count>=Math.Max(1,zoneOutboxMaximumActivePlacements))return;
        object copied=CopyTransferDrainControl(packet);
        if(copied is ZoneTransferDrainReady2Packet readyPacket&&!readyPacket.HasMotionState)
            PopulateSourceTransferMotionState(readyPacket,identity.Source.SessionId);
        var retry=new TransferDrainControlRetry{Packet=copied,CurrentPeer=peer,NextSendUtc=GatherPermitRetryUtcNow()};
        LinkedListNode<TransferDrainControlRetry> node=_transferDrainControlRetries.AddLast(retry);
        _transferDrainControlRetryByTransfer.Add(identity.TransferId,node);
    }

    private void PopulateSourceTransferMotionState(ZoneTransferDrainReady2Packet packet,string sessionId)
    {
        if(packet==null||string.IsNullOrEmpty(sessionId))return;
        if(!_sessionEntities.TryGetValue(sessionId,out int sourceEntityId)||sourceEntityId<0)return;
        packet.SourceEntityId=sourceEntityId;
        GameObject obj=NetworkEntityManager.GetEntity(sourceEntityId);
        if(obj==null)return;
        Vector3 pos=obj.transform.position;
        Vector3 vel=obj.TryGetComponent(out PlayerMovement movement)?movement.Velocity:Vector3.zero;
        if(!float.IsFinite(pos.x)||!float.IsFinite(pos.y)||!float.IsFinite(pos.z)||
           !float.IsFinite(vel.x)||!float.IsFinite(vel.y)||!float.IsFinite(vel.z))
            return;
        packet.HasMotionState=true;
        packet.SpawnX=pos.x;
        packet.SpawnY=pos.y;
        packet.SpawnZ=pos.z;
        packet.VelocityX=vel.x;
        packet.VelocityY=vel.y;
        packet.VelocityZ=vel.z;
        ServerMovementSystem movementSystem=FindFirstObjectByType<ServerMovementSystem>();
        if(movementSystem!=null&&movementSystem.TryGetTrackedInputState(sourceEntityId,out Vector2 input,out bool isSprinting)&&
           float.IsFinite(input.x)&&float.IsFinite(input.y))
        {
            packet.HasInputState=true;
            packet.InputX=input.x;
            packet.InputY=input.y;
            packet.IsSprinting=isSprinting;
        }
    }

    private void FlushTransferDrainControlRetries()
    {
        DateTime now=GatherPermitRetryUtcNow();bool attempted=false;
        foreach(TransferDrainControlRetry retry in new List<TransferDrainControlRetry>(_transferDrainControlRetries))
        {
            if(retry.NextSendUtc>now)continue;
            attempted=true;
            if(retry.Packet is not ZoneTransferOrchestrationPacket control||!ZoneTransferOrchestrationCanonical.TryReadIdentity(control,out ZoneTransferOrchestrationIdentity identity))continue;
            bool accepted=false;
            bool current=retry.Packet is ZoneTransferRetirementApplied2Packet?IsCurrentOutboxPeer(retry.CurrentPeer):IsCurrentGatherPermitPeer(retry.CurrentPeer,identity.Source.SessionId);
            if(retry.CurrentPeer!=null&&current&&
                _outboxTrustedPeers.TryGetValue(retry.CurrentPeer,out ZoneOutboxTrustedConnectionContext trusted)&&
                _outboxRuntimeHost?.TransferDrain?.TryAuthorizeControl(retry.Packet,trusted)==true)
                accepted=TrySendTransferDrainControl(retry.CurrentPeer,retry.Packet);
            if(accepted&&retry.Packet is ZoneTransferDrainAbortAck2Packet abort)
            {
                _outboxRuntimeHost.TransferDrain.CompleteAbortAck(abort);RetireTransferDrainControl(identity.TransferId);continue;
            }
            int exponent=Math.Min(retry.RetryExponent,MaximumGatherPermitControlRetryExponent);
            long milliseconds=Math.Min((long)GatherPermitControlRetryBaseDelay.TotalMilliseconds<<exponent,(long)GatherPermitControlRetryMaxDelay.TotalMilliseconds);
            retry.RetryExponent=Math.Min(exponent+1,MaximumGatherPermitControlRetryExponent);retry.NextSendUtc=now.AddMilliseconds(milliseconds);
        }
        if(attempted&&_transferDrainControlRetries.Count>1){LinkedListNode<TransferDrainControlRetry> first=_transferDrainControlRetries.First;_transferDrainControlRetries.RemoveFirst();_transferDrainControlRetries.AddLast(first);}
    }

    private void RetireTransferDrainControl(string transferId)
    {
        if(!_transferDrainControlRetryByTransfer.Remove(transferId,out LinkedListNode<TransferDrainControlRetry> node))return;
        _transferDrainControlRetries.Remove(node);
    }

    private bool TrySendTransferDrainControl(NetPeer peer,object packet)
    {
        if(packet is ZoneTransferDrainReady2Packet ready)return TrySendZoneEventControl(peer,ready);
        if(packet is ZoneTransferDrainAbortAck2Packet abort)return TrySendZoneEventControl(peer,abort);
        if(packet is ZoneTransferRetirementApplied2Packet applied)return TrySendZoneEventControl(peer,applied);
        return false;
    }

    private static object CopyTransferDrainControl(object packet)
    {if(packet is ZoneTransferDrainReady2Packet ready){var copy=new ZoneTransferDrainReady2Packet{FinalEventSequence=ready.FinalEventSequence,HasMotionState=ready.HasMotionState,SpawnX=ready.SpawnX,SpawnY=ready.SpawnY,SpawnZ=ready.SpawnZ,VelocityX=ready.VelocityX,VelocityY=ready.VelocityY,VelocityZ=ready.VelocityZ,HasInputState=ready.HasInputState,InputX=ready.InputX,InputY=ready.InputY,IsSprinting=ready.IsSprinting,SourceEntityId=ready.SourceEntityId};ZoneTransferOrchestrationCanonical.CopyIdentity(ready,copy);return copy;}if(packet is ZoneTransferDrainAbortAck2Packet abort){var copy=new ZoneTransferDrainAbortAck2Packet{Outcome=abort.Outcome,AbortReceiptId=abort.AbortReceiptId};ZoneTransferOrchestrationCanonical.CopyIdentity(abort,copy);return copy;}if(packet is ZoneTransferRetirementApplied2Packet applied){var copy=new ZoneTransferRetirementApplied2Packet{FinalEventSequence=applied.FinalEventSequence,RetirementId=applied.RetirementId,SourceRetireReceiptId=applied.SourceRetireReceiptId,AppliedId=applied.AppliedId};ZoneTransferOrchestrationCanonical.CopyIdentity(applied,copy);return copy;}throw new ArgumentException("Unsupported transfer drain control.",nameof(packet));}
    private static bool SameTransferDrainControl(object left,object right)
    {if(left is ZoneTransferDrainReady2Packet a&&right is ZoneTransferDrainReady2Packet b)return a.FinalEventSequence==b.FinalEventSequence&&a.Mac==b.Mac&&ZoneTransferOrchestrationCanonical.TryReadIdentity(a,out ZoneTransferOrchestrationIdentity ai)&&ZoneTransferOrchestrationCanonical.TryReadIdentity(b,out ZoneTransferOrchestrationIdentity bi)&&ai.Equals(bi);if(left is ZoneTransferDrainAbortAck2Packet x&&right is ZoneTransferDrainAbortAck2Packet y)return x.Outcome==y.Outcome&&x.AbortReceiptId==y.AbortReceiptId&&x.Mac==y.Mac&&ZoneTransferOrchestrationCanonical.TryReadIdentity(x,out ZoneTransferOrchestrationIdentity xi)&&ZoneTransferOrchestrationCanonical.TryReadIdentity(y,out ZoneTransferOrchestrationIdentity yi)&&xi.Equals(yi);if(left is ZoneTransferRetirementApplied2Packet p&&right is ZoneTransferRetirementApplied2Packet q)return p.FinalEventSequence==q.FinalEventSequence&&p.RetirementId==q.RetirementId&&p.SourceRetireReceiptId==q.SourceRetireReceiptId&&p.AppliedId==q.AppliedId&&p.Mac==q.Mac&&ZoneTransferOrchestrationCanonical.TryReadIdentity(p,out ZoneTransferOrchestrationIdentity pi)&&ZoneTransferOrchestrationCanonical.TryReadIdentity(q,out ZoneTransferOrchestrationIdentity qi)&&pi.Equals(qi);return false;}

    private bool TryResolveTransferControlPeer(object packet,ZoneTransferOrchestrationIdentity identity,NetPeer preferred,out NetPeer peer)
    {
        peer=null;
        if(packet is ZoneTransferRetirementApplied2Packet)
        {
            if(preferred!=null&&IsCurrentOutboxPeer(preferred)){peer=preferred;return true;}
            foreach(NetPeer candidate in _gatewayPeers)if(IsCurrentOutboxPeer(candidate)){peer=candidate;return true;}
            return false;
        }
        return _sessionGateways.TryGetValue(identity.Source.SessionId,out peer)&&IsCurrentGatherPermitPeer(peer,identity.Source.SessionId);
    }

    private void RebindTransferRetirementApplied(NetPeer peer)
    {
        if(peer==null||!IsCurrentOutboxPeer(peer)||!_outboxTrustedPeers.TryGetValue(peer,out ZoneOutboxTrustedConnectionContext trusted))return;
        DateTime now=GatherPermitRetryUtcNow();
        foreach(TransferDrainControlRetry retry in _transferDrainControlRetries)
            if(retry.Packet is ZoneTransferRetirementApplied2Packet applied&&ZoneTransferOrchestrationCanonical.TryReadIdentity(applied,out ZoneTransferOrchestrationIdentity identity)&&
                _outboxRuntimeHost?.TransferDrain?.TryRebindApplied(identity.TransferId,trusted)==true)
            {retry.CurrentPeer=peer;retry.NextSendUtc=now;retry.RetryExponent=0;}
    }

    internal static bool TryBuildTransferredCooldownDeadlines(IReadOnlyList<ZoneTransferSkillCooldown> cooldowns,long importedAt,out Dictionary<string,long> deadlines)
    {
        deadlines=new Dictionary<string,long>(StringComparer.Ordinal);if(cooldowns==null||importedAt<0)return false;
        foreach(ZoneTransferSkillCooldown cooldown in cooldowns)
        {
            if(string.IsNullOrEmpty(cooldown.SkillId)||cooldown.RemainingMilliseconds<0||!deadlines.TryAdd(cooldown.SkillId,cooldown.RemainingMilliseconds>long.MaxValue-importedAt?long.MaxValue:importedAt+cooldown.RemainingMilliseconds))return false;
        }
        return true;
    }

    internal static bool IsTransferredSkillCooldownElapsed(Dictionary<string,Dictionary<string,long>> bySession,string sessionId,string skillId,long now)
    {
        if(bySession==null||!bySession.TryGetValue(sessionId,out Dictionary<string,long> deadlines)||!deadlines.TryGetValue(skillId,out long deadline))return true;
        if(now<deadline)return false;deadlines.Remove(skillId);if(deadlines.Count==0)bySession.Remove(sessionId);return true;
    }

    private bool IsTransferredSkillCooldownElapsed(string sessionId,string skillId)=>IsTransferredSkillCooldownElapsed(_transferredSkillCooldownDeadlines,sessionId,skillId,System.Diagnostics.Stopwatch.GetTimestamp()*1000L/System.Diagnostics.Stopwatch.Frequency);

    private bool TryGetCurrentPreparedRemoteTransfer(ZoneTransferAdmissionTuple destination, NetPeer peer,
        ZoneOutboxTrustedConnectionContext trusted, out PreparedRemoteTransferAdmission prepared)
    {
        prepared = null;
        if (destination == null || peer == null || trusted == null ||
            !_preparedRemoteTransfers.TryGetValue(destination.SessionId, out PreparedRemoteTransferAdmission candidate) ||
            candidate.Peer != peer || candidate.TrustedConnection != trusted || !candidate.ReadyQueueAccepted || !Matches(candidate.Join, destination) ||
            !IsCurrentPreparedRemoteTransfer(candidate)) return false;
        prepared = candidate;
        return true;
    }

    private bool IsCurrentPreparedRemoteTransfer(PreparedRemoteTransferAdmission prepared)
    {
        return prepared != null && _preparedRemoteTransfers.TryGetValue(prepared.Join.SessionId, out PreparedRemoteTransferAdmission current) &&
            ReferenceEquals(current, prepared) && prepared.Join.AdmissionPurpose == "Transfer" && IsCurrentOutboxPeer(prepared.Peer) &&
            _outboxTrustedPeers.TryGetValue(prepared.Peer, out ZoneOutboxTrustedConnectionContext trusted) && ReferenceEquals(trusted, prepared.TrustedConnection) &&
            trusted.IsCurrentAuthenticated(prepared.Join) && _registrar != null && _registrar.ZoneId == prepared.Join.ZoneId &&
            _registrar.ZoneGeneration == prepared.Join.ZoneGeneration;
    }

    private void RevokePreparedRemoteTransfer(PreparedRemoteTransferAdmission prepared, string reason)
    {
        if (prepared == null || !_preparedRemoteTransfers.TryGetValue(prepared.Join.SessionId, out PreparedRemoteTransferAdmission current) ||
            !ReferenceEquals(current, prepared)) return;
        _preparedRemoteTransfers.Remove(prepared.Join.SessionId);
        _preparedTransferReadyRetryOrder.Remove(prepared);
        if (!prepared.DurableActive) _outboxAdmission?.Cancel(Cancel(prepared.Join, reason));
        else if (prepared.Activated == null) _outboxAdmission?.TryAbandonGameplayActivation(prepared.Join);
    }

    private bool IsPendingRemoteInitialAdmission(PendingRemoteInitialJoin pending, ZoneInitialAdmissionResult2Packet ready)
    {
        return _pendingRemoteInitialJoins.TryGetValue(pending.Packet.SessionId, out PendingRemoteInitialJoin current) && ReferenceEquals(current, pending) &&
            _gatewayPeers.Contains(pending.Peer) && IsCurrentOutboxPeer(pending.Peer) && _outboxTrustedPeers.TryGetValue(pending.Peer, out ZoneOutboxTrustedConnectionContext trusted) && trusted.IsCurrentAuthenticated(pending.Packet) &&
            _registrar != null && _registrar.ZoneId == ready.ZoneId && _registrar.ZoneGeneration == ready.ZoneGeneration &&
            Matches(pending.Packet, ready) && !_sessionGateways.ContainsKey(ready.SessionId) && !_sessionEntities.ContainsKey(ready.SessionId) &&
            _outboxAdmission != null && _outboxAdmission.CanPublishReady(ready);
    }

    private bool IsDurablyActiveRemoteInitialAdmission(PendingRemoteInitialJoin pending)
    {
        return pending != null && pending.DurableActive && pending.ReadyQueueAccepted && pending.Ready != null && pending.Committed != null &&
            _pendingRemoteInitialJoins.TryGetValue(pending.Packet.SessionId, out PendingRemoteInitialJoin current) && ReferenceEquals(current, pending) &&
            _gatewayPeers.Contains(pending.Peer) && IsCurrentOutboxPeer(pending.Peer) && _outboxTrustedPeers.TryGetValue(pending.Peer, out ZoneOutboxTrustedConnectionContext trusted) &&
            trusted.IsCurrentAuthenticated(pending.Packet) && _registrar != null && _registrar.ZoneId == pending.Packet.ZoneId && _registrar.ZoneGeneration == pending.Packet.ZoneGeneration &&
            !_sessionGateways.ContainsKey(pending.Packet.SessionId) && !_sessionEntities.ContainsKey(pending.Packet.SessionId);
    }

    private bool IsCommittedRemoteInitialAdmission(PendingRemoteInitialJoin pending)
    {
        return _pendingRemoteInitialJoins.TryGetValue(pending.Packet.SessionId, out PendingRemoteInitialJoin current) && ReferenceEquals(current, pending) &&
            pending.DurableActive && pending.ReadyQueueAccepted && _gatewayPeers.Contains(pending.Peer) && IsCurrentOutboxPeer(pending.Peer) &&
            _outboxTrustedPeers.TryGetValue(pending.Peer, out ZoneOutboxTrustedConnectionContext trusted) && trusted.IsCurrentAuthenticated(pending.Packet) &&
            _registrar != null && _registrar.ZoneId == pending.Packet.ZoneId && _registrar.ZoneGeneration == pending.Packet.ZoneGeneration &&
            _sessionGateways.TryGetValue(pending.Packet.SessionId, out NetPeer peer) && peer == pending.Peer &&
            _sessionJoinVersions.TryGetValue(pending.Packet.SessionId, out int joinVersion) && joinVersion == pending.JoinVersion &&
            _sessionEntities.TryGetValue(pending.Packet.SessionId, out int entityId) && entityId == pending.StagedEntityId;
    }

    private void AbortRemoteInitialAdmission(PendingRemoteInitialJoin pending, string reason)
    {
        GatherPermitRequestDiagnosticForTests?.Invoke("initial-admission-abort:" + reason);
        string sessionId = pending.Packet.SessionId;
        bool ownsPending = _pendingRemoteInitialJoins.TryGetValue(sessionId, out PendingRemoteInitialJoin current) &&
            ReferenceEquals(current, pending);
        bool ownsCommittedEntity = pending.StagedEntityRegistered &&
            _sessionGateways.TryGetValue(sessionId, out NetPeer gatewayPeer) && gatewayPeer == pending.Peer &&
            _sessionJoinVersions.TryGetValue(sessionId, out int joinVersion) && joinVersion == pending.JoinVersion &&
            _sessionEntities.TryGetValue(sessionId, out int entityId) && entityId == pending.StagedEntityId &&
            _entitySessions.TryGetValue(entityId, out string ownerSessionId) && ownerSessionId == sessionId;

        // A late continuation can arrive after its exact pending attempt was canceled and a
        // newer attempt for the same session began.  It may only touch the old attempt's own
        // reservation; never delete dictionaries or an entity selected by session ID alone.
        if (ownsPending)
        {
            Debug.LogWarning($"[GatewayConnector] Remote admission aborted: purpose={pending.Packet.AdmissionPurpose}, reason={reason}");
            _initialReadyRetryOrder.Remove(pending);
            if (!pending.DurableActive) _outboxAdmission?.Cancel(Cancel(pending.Packet, reason));
            else _outboxAdmission?.TryAbandonGameplayActivation(pending.Packet);
            _pendingRemoteInitialJoins.Remove(sessionId);
        }

        if (ownsCommittedEntity)
        {
            _preReadyAdmissionPayloads.Remove(sessionId);
            OnClientLeave(sessionId);
        }
        else if (pending.StagedEntityRegistered)
        {
            NetworkEntityManager.RemoveEntity(pending.StagedEntityId);
        }
        else if (pending.StagedObject != null)
        {
            NetworkEntitySpawner.Release(pending.StagedObject);
        }
        pending.StagedObject = null;
        pending.StagedEntityId = -1;
        pending.StagedEntityRegistered = false;
    }

    private static ZoneInitialAdmissionCleanupProof2Packet CleanupProof(ZoneInitialAdmissionCleanupProof proof)
    {
        ClientJoin2Packet p = proof.Join;
        return new ZoneInitialAdmissionCleanupProof2Packet { SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch,
            ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken,
            PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId,
            CreateNewSucceeded = proof.CreateNewSucceeded, EventPathNeverOpened = proof.EventPathNeverOpened, LocalSealCloseSucceeded = proof.LocalSealCloseSucceeded,
            StorageUnknown = proof.StorageUnknown, ExistingJournal = proof.ExistingJournal, CleanupUnknown = proof.CleanupUnknown };
    }

    // シーン固定だった outbox 上限値を、環境ごとに注入できるようにするための環境変数名。
    internal const string PendingEventsEnvironmentVariable = "ZONE_OUTBOX_MAX_PENDING_EVENTS";
    internal const string PendingPayloadBytesEnvironmentVariable = "ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES";
    internal const string OldestAgeSecondsEnvironmentVariable = "ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS";
    internal const string JournalBytesEnvironmentVariable = "ZONE_OUTBOX_MAX_JOURNAL_BYTES";

    // シリアライズ値が正ならそれを尊重し、0/未設定のときだけ環境変数を採用する。
    private static int ResolveOutboxLimitInt(string environmentVariable, int serialized)
    {
        if (serialized > 0) return serialized;
        string value = Environment.GetEnvironmentVariable(environmentVariable);
        return int.TryParse(value, out int parsed) && parsed > 0 ? parsed : serialized;
    }

    private static long ResolveOutboxLimitLong(string environmentVariable, long serialized)
    {
        if (serialized > 0) return serialized;
        string value = Environment.GetEnvironmentVariable(environmentVariable);
        return long.TryParse(value, out long parsed) && parsed > 0 ? parsed : serialized;
    }

    private bool HasOutboxAdmissionIntent()
    {
        string root = string.IsNullOrWhiteSpace(zoneOutboxStorageRoot) ? Environment.GetEnvironmentVariable(ZoneOutboxStorageLocator.StorageRootEnvironmentVariable) : zoneOutboxStorageRoot;
        string lease = string.IsNullOrWhiteSpace(zoneOutboxLeaseAddress) ? Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.LeaseAddressEnvironmentVariable) : zoneOutboxLeaseAddress;
        string active = Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.ActiveCredentialEnvironmentVariable);
        string recovery = Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.RecoveryCredentialEnvironmentVariable);
        string maximumActive = Environment.GetEnvironmentVariable(MaximumActivePlacementsEnvironmentVariable);
        return !string.IsNullOrWhiteSpace(root) || !string.IsNullOrWhiteSpace(lease) || !string.IsNullOrWhiteSpace(active) || !string.IsNullOrWhiteSpace(recovery) || !string.IsNullOrWhiteSpace(maximumActive) ||
            zoneOutboxMaximumActivePlacements > 0 || zoneOutboxMaximumPendingEvents > 0 || zoneOutboxMaximumPendingPayloadBytes > 0 ||
            zoneOutboxMaximumOldestAgeSeconds > 0 || zoneOutboxMaximumJournalBytes > 0;
    }

    /// <summary>
    /// 診断ログ専用。同一 (sessionId, reason) の組み合わせでは 1 回だけ Warning を出す。
    /// リモート入場が毎フレーム再送されるケースでログが溢れないようにするための抑制。
    /// </summary>
    private void LogRemoteInitialJoinRejectionOnce(string sessionId, string reason)
    {
        string key = (sessionId ?? "(null)") + "|" + reason;
        if (!_loggedRemoteInitialJoinRejections.Add(key)) return;
        Debug.LogWarning($"[GatewayConnector] remote initial join rejected: session={sessionId}, reason={reason}");
    }

    /// <summary>診断ログ用。lease アドレスからホスト（+ポート）だけを取り出し、credential 等は絶対に含めない。</summary>
    private static string SafeHostOnly(string leaseAddress)
    {
        if (string.IsNullOrWhiteSpace(leaseAddress)) return "(none)";
        if (Uri.TryCreate(leaseAddress, UriKind.Absolute, out Uri parsed))
            return parsed.Host + (parsed.IsDefaultPort ? string.Empty : ":" + parsed.Port);
        // URI として解釈できない場合でも、先頭のホストらしき部分だけを残す（資格情報を含む可能性のある
        // クエリ文字列やユーザー情報部分は出さない）。
        int schemeSplit = leaseAddress.IndexOf("://", StringComparison.Ordinal);
        string remainder = schemeSplit >= 0 ? leaseAddress.Substring(schemeSplit + 3) : leaseAddress;
        int cut = remainder.IndexOfAny(new[] { '/', '?', '@' });
        return cut >= 0 ? remainder.Substring(0, cut) : remainder;
    }

    private ZoneOutboxAdmissionCoordinator TryCreateOutboxAdmission()
    {
        ZoneOutboxRuntimeHost host = null;
        ZoneOutboxAdmissionCoordinator coordinator = null;
        try
        {
            string root = string.IsNullOrWhiteSpace(zoneOutboxStorageRoot) ? Environment.GetEnvironmentVariable(ZoneOutboxStorageLocator.StorageRootEnvironmentVariable) : zoneOutboxStorageRoot;
            string lease = string.IsNullOrWhiteSpace(zoneOutboxLeaseAddress) ? Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.LeaseAddressEnvironmentVariable) : zoneOutboxLeaseAddress;
            string active = Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.ActiveCredentialEnvironmentVariable);
            string recovery = Environment.GetEnvironmentVariable(ZoneOutboxAdmissionConfiguration.RecoveryCredentialEnvironmentVariable);
            // シリアライズ値が 0（シーン未設定）の場合は環境変数で上書きできるようにする。
            // ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS と同じく、成果物へ焼き込まず環境ごとに注入するための入口。
            zoneOutboxMaximumPendingEvents = ResolveOutboxLimitInt(PendingEventsEnvironmentVariable, zoneOutboxMaximumPendingEvents);
            zoneOutboxMaximumPendingPayloadBytes = ResolveOutboxLimitLong(PendingPayloadBytesEnvironmentVariable, zoneOutboxMaximumPendingPayloadBytes);
            zoneOutboxMaximumOldestAgeSeconds = ResolveOutboxLimitInt(OldestAgeSecondsEnvironmentVariable, zoneOutboxMaximumOldestAgeSeconds);
            zoneOutboxMaximumJournalBytes = ResolveOutboxLimitLong(JournalBytesEnvironmentVariable, zoneOutboxMaximumJournalBytes);
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(lease) || string.IsNullOrWhiteSpace(active) || string.IsNullOrWhiteSpace(recovery) ||
                zoneOutboxMaximumActivePlacements <= 0 || zoneOutboxMaximumPendingEvents <= 0 || zoneOutboxMaximumPendingPayloadBytes <= 0 ||
                zoneOutboxMaximumOldestAgeSeconds <= 0 || zoneOutboxMaximumJournalBytes <= 0) return null;
            var limits = new ZoneOutboxLimits(zoneOutboxMaximumPendingEvents, zoneOutboxMaximumPendingPayloadBytes, TimeSpan.FromSeconds(zoneOutboxMaximumOldestAgeSeconds), zoneOutboxMaximumJournalBytes);
            var storage = new ZoneOutboxStorageLocator(root); storage.Probe();
            var leases = new ZoneOutboxLeaseClient(lease, active, recovery, TimeSpan.FromSeconds(3));
            var lifecycle = new ZoneOutboxLifecycleRegistry(zoneOutboxMaximumActivePlacements);
            var runtime = new ZonePlacementOutboxRuntime(leases, zoneOutboxMaximumActivePlacements, zoneOutboxMaximumActivePlacements, limits.MaxPendingPayloadBytes);
            host = new ZoneOutboxRuntimeHost(runtime, lifecycle);
            host.AttachGatherPermits(new ZoneGatherPermitRegistry(host, zoneOutboxMaximumActivePlacements));
            var lifecycleRecovery = new ZoneLifecycleRecoveryTransportCoordinator(runtime, new ZoneLifecycleRecoveryTransportOptions(
                storage, limits, zoneOutboxMaximumActivePlacements, ZoneLifecycleAuthoritySidecar.FileBytes * (long)zoneOutboxMaximumActivePlacements));
            host.AttachLifecycleRecovery(lifecycleRecovery);
            host.AttachNormalClose(new ZoneNormalCloseCoordinator(host, zoneOutboxMaximumActivePlacements));
            host.AttachSourceRetirement(new ZoneSourceRetirementCoordinator(host, zoneOutboxMaximumActivePlacements));
            var transport = new GatewayZoneEventTransportAdapter(_server, IsCurrentOutboxPeer);
            if (_boundedEventNetworkPolicy == null) throw new InvalidOperationException("Remote Zone outbox requires bounded event network configuration.");
            // The sender's current-peer set includes reconnect overlap and is independently bounded by P; A remains
            // the lifecycle/placement capacity used by the runtime and coordinator above.
            var sender = new ZoneOutboxEventSender(host, transport, _boundedEventNetworkPolicy.Capacity.MaximumCurrentPeers);
            coordinator = new ZoneOutboxAdmissionCoordinator(host, storage, limits, zoneOutboxMaximumActivePlacements);
#if UNITY_EDITOR
            EditorBeforeOutboxCompositionPublishForTests?.Invoke(host);
#endif
            _outboxProtocolConfigured = true;
            _outboxRuntimeHost = host;
            _lifecycleRecovery = lifecycleRecovery;
            _outboxEventTransport = transport;
            _outboxEventSender = sender;
            foreach (NetPeer peer in _gatewayPeers) AttachOutboxPeer(peer);
            Debug.Log($"[GatewayConnector] remote outbox admission enabled: storageRoot={root}, lease={SafeHostOnly(lease)}, maxActive={zoneOutboxMaximumActivePlacements}");
            return coordinator;
        }
        catch (Exception exception)
        {
            Debug.LogError($"[GatewayConnector] TryCreateOutboxAdmission failed: {exception.GetType().Name}: {exception.Message}");
            coordinator?.Dispose();
            if (host != null)
            {
                host.Dispose();
                _outboxInitializationCleanupHost = host;
            }
            _outboxAdmission = null;
            _outboxRuntimeHost = null;
            _lifecycleRecovery = null;
            _outboxEventSender = null;
            _outboxEventTransport = null;
            _outboxTrustedPeers.Clear();
            _outboxTransportPeers.Clear();
            return null;
        }
    }

    /// <summary>
    /// 初回参加はシーンごとの設定済み復帰位置へ、ゾーン移動はGatewayから渡された位置へ配置する。
    /// 純粋関数として分離し、既存シーンの既定値（0, 1.5, 0）を保ったままシーン固有の初期参加位置を使えるようにする。
    /// </summary>
    public static Vector3 ResolveJoinSpawnPosition(
        bool isZoneTransfer,
        Vector3 transferSpawnPosition,
        Vector3 configuredRespawnPosition)
        => isZoneTransfer ? transferSpawnPosition : configuredRespawnPosition;

    /// <summary>
    /// Gateway から引き継がれた NPC の状態を退避し、非同期スポーンを開始します。
    /// </summary>
    /// <param name="packet">引き継ぐ NPC の状態。</param>
    /// <param name="peer">転送元 Gateway の peer。</param>
    private void OnNpcTransfer(NpcTransferPacket packet, NetPeer peer)
    {
        if (!_gatewayPeers.Contains(peer) || string.IsNullOrWhiteSpace(packet.EntityType))
            return;

        string entityType = packet.EntityType;
        var spawnPosition = new Vector3(packet.SpawnX, packet.SpawnY, packet.SpawnZ);
        var velocity = new Vector3(packet.VelocityX, packet.VelocityY, packet.VelocityZ);
        _ = SpawnTransferredNpcAsync(
            peer,
            entityType,
            spawnPosition,
            velocity,
            packet.RemainingLifetimeSec,
            packet.CurrentHealth,
            packet.ProjectileDamage,
            packet.ProjectileFaction);
    }

    /// <summary>
    /// Gateway が再構成した固定地点要求を、現在この Zone が保持する session/entity/座標だけで検証する。
    /// client の user、位置、素材・recipe・quest 指定値は一切受け取らない。
    /// </summary>
    private void OnAdventureZoneInteractionRequest(AdventureZoneInteractionRequestPacket packet, NetPeer peer)
    {
        if (packet == null || peer == null || !_gatewayPeers.Contains(peer))
            return;

        string userId = string.Empty;
        AdventureWorldLayout layout = adventureWorldLayout;
        if (layout == null)
        {
            AdventureTrailNodeMarker marker = FindFirstObjectByType<AdventureTrailNodeMarker>();
            layout = marker != null ? marker.Layout : null;
        }
        bool hasGatewayOwner = _sessionGateways.TryGetValue(packet.SessionId, out NetPeer owner);
        bool hasUser = _sessionUsers.TryGetValue(packet.SessionId, out userId);
        bool hasEntity = _sessionEntities.TryGetValue(packet.SessionId, out int entityId);
        bool ownsSession = hasGatewayOwner && owner == peer && hasUser && hasEntity;
        GameObject entity = ownsSession ? NetworkEntityManager.GetEntity(entityId) : null;
        bool alive = entity != null && entity.TryGetComponent(out EntityHealth health) && !health.IsDead;
        bool hasTransfer = _sessionTransferSequences.TryGetValue(packet.SessionId, out int transferSequence);
        ServerZoneCoordinateOrigin coordinateOrigin = FindCoordinateOriginForThisScene();
        string code = ValidateAdventureZoneInteraction(
            layout, packet, ownsSession, userId, _prewarmedSessions.Contains(packet.SessionId),
            hasTransfer, transferSequence, zoneIntId, _registrar?.ZoneId ?? string.Empty,
            alive, entity != null ? entity.transform.position : default,
            coordinateOrigin != null ? coordinateOrigin.LocalOriginAsFloat : Vector3.zero);
        SendAdventureZoneInteractionResult(peer, packet, code == "Verified", code, userId);
    }

    /// <summary>
    /// Zone が観測できる identity / transfer / entity state だけから固定地点要求を検証する。
    /// network callback から分離し、境界ケースを EditMode で同じ規則に固定する。
    /// </summary>
    public static string ValidateAdventureZoneInteraction(
        AdventureWorldLayout layout, AdventureZoneInteractionRequestPacket packet,
        bool ownsSession, string sessionUserId, bool isPrewarmed,
        bool hasTransferSequence, int currentTransferSequence,
        int currentZoneIntId, string currentZoneInstanceId,
        bool playerAlive, Vector3 playerPosition)
        => ValidateAdventureZoneInteraction(
            layout, packet, ownsSession, sessionUserId, isPrewarmed,
            hasTransferSequence, currentTransferSequence, currentZoneIntId, currentZoneInstanceId,
            playerAlive, playerPosition, Vector3.zero);

    /// <summary>
    /// AdventureWorldLayout は authoring world 座標を保持するため、server local frame で比較する前に
    /// 固定ゾーン原点を一度だけ引く。プレイヤー位置はすでに local なので変換しない。
    /// </summary>
    public static string ValidateAdventureZoneInteraction(
        AdventureWorldLayout layout, AdventureZoneInteractionRequestPacket packet,
        bool ownsSession, string sessionUserId, bool isPrewarmed,
        bool hasTransferSequence, int currentTransferSequence,
        int currentZoneIntId, string currentZoneInstanceId,
        bool playerAlive, Vector3 playerPosition, Vector3 zoneOrigin)
    {
        if (packet == null || !ownsSession || isPrewarmed ||
            !string.Equals(sessionUserId, packet.UserId, StringComparison.Ordinal))
            return "SessionMismatch";
        // join/transfer を記録できていない session は、初期接続中・切断済み・再利用された可能性を
        // 区別できない。世代一致だけでなく、現在 Zone が record を保持していることを必須にする。
        if (!hasTransferSequence || currentTransferSequence != packet.TransferGeneration)
            return "StaleTransfer";
        if (currentZoneIntId <= 0 || !string.Equals(packet.ZoneInstanceId, currentZoneInstanceId, StringComparison.Ordinal))
            return "ZoneMismatch";
        if (layout == null || !layout.TryGetNode(packet.NodeId, out AdventureWorldLayout.NodeDefinition node) ||
            (int)node.InteractionKind != packet.InteractionKind ||
            !layout.TryGetZone(node.ZoneName, out AdventureWorldLayout.ZoneDefinition zone) || zone.ZoneIntId != currentZoneIntId)
            return "InvalidNode";
        if (!playerAlive)
            return "PlayerUnavailable";

        float radius = node.Radius;
        // Node は接地アンカー、playerPosition は Capsule root なので、高低差を半径へ混ぜない。
        // Zone/identity/生存の trust gate は上で検証済みであり、ここでは地表上の到達距離だけを判定する。
        Vector3 localNodePosition = node.WorldPosition - zoneOrigin;
        Vector3 planarDelta = playerPosition - localNodePosition;
        planarDelta.y = 0f;
        return planarDelta.sqrMagnitude <= radius * radius
            ? "Verified"
            : "OutOfRange";
    }

    private void SendAdventureZoneInteractionResult(NetPeer peer, AdventureZoneInteractionRequestPacket request,
        bool verified, string resultCode, string userId)
    {
        _server.SendControlPacket(peer, new AdventureZoneInteractionResultPacket
        {
            NodeId = request.NodeId ?? string.Empty,
            InteractionKind = request.InteractionKind,
            InteractionExecutionId = request.InteractionExecutionId ?? string.Empty,
            AdventureOperationPermit = request.AdventureOperationPermit ?? string.Empty,
            OperationSequence = request.OperationSequence,
            SessionId = request.SessionId ?? string.Empty,
            ZoneInstanceId = request.ZoneInstanceId ?? string.Empty,
            TransferGeneration = request.TransferGeneration,
            UserId = userId ?? string.Empty,
            Verified = verified,
            ResultCode = resultCode ?? string.Empty,
        });
    }

    /// <summary>
    /// Addressables から転送 NPC を生成し、サーバーエンティティ・興味管理・移動配信・所有権へ登録します。
    /// </summary>
    /// <param name="gatewayPeer">転送を受信した Gateway の peer。</param>
    /// <param name="entityType">Addressables のプレハブキー。</param>
    /// <param name="spawnPosition">引き継ぐワールド座標。</param>
    /// <param name="velocity">引き継ぐ速度。</param>
    /// <param name="remainingLifetimeSec">投射物の残寿命。</param>
    /// <param name="currentHealth">引き継ぐ残 HP。負値なら最大値から開始します。</param>
    /// <param name="projectileDamage">投射物が命中時に与えるダメージ。</param>
    /// <param name="projectileFaction">投射物を発射した陣営の数値。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    private async Task SpawnTransferredNpcAsync(
        NetPeer gatewayPeer,
        string entityType,
        Vector3 spawnPosition,
        Vector3 velocity,
        float remainingLifetimeSec,
        int currentHealth,
        int projectileDamage,
        int projectileFaction)
    {
        GameObject obj = await NetworkEntitySpawner.InstantiateAsync(entityType, spawnPosition);
        if (obj == null)
            return;

        if (this == null || !_gatewayPeers.Contains(gatewayPeer))
        {
            NetworkEntitySpawner.Release(obj);
            return;
        }

        if (obj.TryGetComponent(out PlayerMovement movement))
        {
            movement.SetVelocity(velocity);
            // 転送元と転送先で床の高さがわずかに違うと、食い込んだカプセルが初期重なり未検出のまま
            // 床を抜けて落下するため、プレイヤー転送（ActivatePrewarmedPlayer）と同様に接地させる。
            if (velocity.y <= 0f)
                movement.SnapToGround(0.5f);
        }

        int entityId = NetworkEntityManager.SpawnEntityOnServer(obj);
        ZoneBoundaryTrigger.SuppressNpcUntilOutside(entityId, spawnPosition);
        RegisterNpcEntity(entityId, entityType);

        NpcDirector npcDirector = GetComponent<NpcDirector>();
        npcDirector ??= gameObject.AddComponent<NpcDirector>();
        npcDirector.RegisterOwnedNpc(entityId, obj);

        if (obj.TryGetComponent(out ProjectileMovement projectile))
        {
            projectile.InitializeTransferred(
                velocity,
                remainingLifetimeSec,
                entityId,
                this,
                npcDirector);
            // 発射者は転送元ゾーンの ID なので引き継がない（転送先では自己命中の判定に使えないため）。
            projectile.ConfigureDamage(projectileDamage, (CombatFaction)projectileFaction, -1);
        }

        // EnemyBase は Awake で生成位置を徘徊アンカーとして採用するため、ゾーン移動前のアンカーは引き継がない。
        // 転送された個体はどのスポナーにも属さないため、撃破されても補充されない（設計 7.6）。
        if (obj.TryGetComponent(out EnemyBase enemy))
            enemy.Configure(null, null, currentHealth);

        RefreshAllInterests();
        Debug.Log($"[GatewayConnector] Transferred NPC spawned: entityId={entityId}, entityType={entityType}, pos={spawnPosition}, velocity={velocity}, remainingLifetimeSec={remainingLifetimeSec:F3}, currentHealth={currentHealth}");
    }

    /// <summary>
    /// 非同期生成中の退出・再参加を世代番号で検出し、通常参加・転送・プレウォームの各状態を矛盾なく確定します。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="spawnPos">スポーン位置。</param>
    /// <param name="velocity">使用する速度。</param>
    /// <param name="currentHealth">Gateway が保持する現在 HP。負値なら最大値から開始します。</param>
    /// <param name="maxHealth">Gateway が保持する最大 HP。0 以下ならシーン設定値を使います。</param>
    /// <param name="attack">Gateway が保持する基本攻撃力。</param>
    /// <param name="flatDefense">Gateway が body 装備から導出した固定防御値。</param>
    /// <param name="isZoneTransfer">ゾーン移動による処理の場合は <c>true</c>。</param>
    /// <param name="isPrewarm">プレウォームとして処理する場合は <c>true</c>。</param>
    /// <param name="joinVersion">参加処理の世代番号。</param>
    /// <param name="transferSequence">ゾーン移動のシーケンス番号。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    private async Task SpawnPlayerAsync(
        string sessionId,
        Vector3 spawnPos,
        Vector3 velocity,
        int currentHealth,
        int maxHealth,
        int attack,
        int flatDefense,
        bool isZoneTransfer,
        bool isPrewarm,
        int joinVersion,
        int transferSequence)
    {
        if (isZoneTransfer)
            ZoneBoundaryTrigger.SuppressSessionUntilOutside(sessionId);

        if (!isPrewarm && _prewarmedSessions.Contains(sessionId) && _sessionEntities.TryGetValue(sessionId, out int prewarmedId))
        {
            ActivatePrewarmedPlayer(
                sessionId,
                prewarmedId,
                spawnPos,
                velocity,
                currentHealth,
                maxHealth,
                attack,
                flatDefense,
                transferSequence);
            return;
        }

        if (isPrewarm && _prewarmedSessions.Contains(sessionId) && _sessionEntities.TryGetValue(sessionId, out int existingPrewarmId))
        {
            GameObject existingPrewarm = NetworkEntityManager.GetEntity(existingPrewarmId);
            if (existingPrewarm != null && existingPrewarm.TryGetComponent(out PlayerMovement existingMovement))
            {
                existingMovement.Teleport(spawnPos);
                existingMovement.SetVelocity(velocity);
                existingMovement.SetSimulationPaused(true);
            }
            return;
        }

        GameObject obj = await NetworkEntitySpawner.InstantiateAsync(PlayerPrefabKey, spawnPos);
        if (obj == null) return;

        // await 中に Gateway が切断してセッションが消えていたら破棄
        if (!_sessionGateways.ContainsKey(sessionId) ||
            !_sessionJoinVersions.TryGetValue(sessionId, out int currentVersion) ||
            currentVersion != joinVersion)
        {
            NetworkEntitySpawner.Release(obj);
            return;
        }

        if (obj.TryGetComponent(out PlayerMovement movement))
        {
            movement.Teleport(spawnPos);
            movement.SetVelocity(velocity);
            movement.SetSimulationPaused(isPrewarm);
        }

        if (isPrewarm)
        {
            _prewarmedSessions.Add(sessionId);
        }

        // 入室してきたクライアント本人へ既存プレイヤー全員を送る
        int id = NetworkEntityManager.SpawnEntityOnServer(obj);
        if (_sessionEntities.TryGetValue(sessionId, out int oldId) && oldId != id)
            _previousEntityIds[oldId] = id;
        _sessionEntities[sessionId] = id;
        _entitySessions[id] = sessionId;
        SendPlayerEntityBinding(sessionId, id);

        SetUpPlayerCombat(id, obj, currentHealth, maxHealth, attack, flatDefense);

        if (isPrewarm)
        {
            SendTransferReady(sessionId, transferSequence);
            Debug.Log($"[GatewayConnector] Client prewarmed: sessionId={sessionId}, entityId={id}, pos={spawnPos}, velocity={velocity}");
            return;
        }

        // 本参加が確定したので、このセッションを表す残存ゴーストがあれば先に破棄する（自己複製の防止）。
        GetComponent<GhostEntitySystem>()?.RemoveGhostForSession(sessionId);

        // 入室者本人へ IsOwner=true でターゲット送信
        SendTargetedPacket(sessionId, BuildSpawnPacket(id, obj, true, PlayerPrefabKey));
        SendHealthSnapshot(sessionId, id, obj);
        AddVisibleEntity(sessionId, GetVisibleEntities(sessionId), id);
        RefreshAllInterests();
        SendAdminWorldSceneBinding(sessionId);

        if (isZoneTransfer)
        {
            // Zone 自身が送る transfer 通知を Client の認証根にしてはならない。Gateway が
            // 現在登録済み peer の boot ID を照合して echo するため、ここでは ready だけを送る。
            SendTransferReady(sessionId, transferSequence);
        }
        else
        {
            // 初回も spawn/owner snapshot 完了を Gateway へ明示する。permit はこれと Gateway 側
            // 完全同期送信の双方が済むまで発行されない。
            SendTransferReady(sessionId, transferSequence);
        }
    }

    /// <summary>
    /// 先行生成済みプレイヤーを新しい位置・速度・転送シーケンスへ切り替え、正式なゾーン所有者として参加させます。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="spawnPos">スポーン位置。</param>
    /// <param name="velocity">使用する速度。</param>
    /// <param name="currentHealth">転送元から引き継ぐ現在 HP。</param>
    /// <param name="maxHealth">転送元から引き継ぐ最大 HP。</param>
    /// <param name="attack">転送元から引き継ぐ基本攻撃力。</param>
    /// <param name="flatDefense">転送元が Gateway から受信した固定防御値。</param>
    /// <param name="transferSequence">ゾーン移動のシーケンス番号。</param>
    private void ActivatePrewarmedPlayer(
        string sessionId,
        int entityId,
        Vector3 spawnPos,
        Vector3 velocity,
        int currentHealth,
        int maxHealth,
        int attack,
        int flatDefense,
        int transferSequence)
    {
        GameObject obj = NetworkEntityManager.GetEntity(entityId);
        if (obj == null)
        {
            _prewarmedSessions.Remove(sessionId);
            _sessionEntities.Remove(sessionId);
            int retryVersion = _sessionJoinVersions.TryGetValue(sessionId, out int version) ? version : 0;
            _ = SpawnPlayerAsync(
                sessionId,
                spawnPos,
                velocity,
                currentHealth,
                maxHealth,
                attack,
                flatDefense,
                isZoneTransfer: true,
                isPrewarm: false,
                retryVersion,
                transferSequence);
            return;
        }

        SetUpPlayerCombat(entityId, obj, currentHealth, maxHealth, attack, flatDefense);
        SendPlayerEntityBinding(sessionId, entityId);

        if (obj.TryGetComponent(out PlayerMovement movement))
        {
            // プレウォーム中は停止しているため、旧 Zone が確定した退出位置から一度だけ開始する。
            // 二つの Zone で同時に物理計算しないことで境界付近の振動を防ぐ。
            movement.Teleport(spawnPos);
            movement.SetVelocity(velocity);
            if (velocity.y <= 0f)
                movement.SnapToGround(0.5f);
            movement.SetSimulationPaused(false);
        }

        _prewarmedSessions.Remove(sessionId);

        // 本参加が確定したので、このセッションを表す残存ゴーストがあれば先に破棄する（自己複製の防止）。
        GetComponent<GhostEntitySystem>()?.RemoveGhostForSession(sessionId);

        SendTargetedPacket(sessionId, BuildSpawnPacket(entityId, obj, true, PlayerPrefabKey));
        SendHealthSnapshot(sessionId, entityId, obj);
        AddVisibleEntity(sessionId, GetVisibleEntities(sessionId), entityId);
        RefreshAllInterests();
        SendAdminWorldSceneBinding(sessionId);

        SendTransferReady(sessionId, transferSequence);
        Debug.Log($"[GatewayConnector] Client prewarm activated: sessionId={sessionId}, entityId={entityId}, position={obj.transform.position}, handoffPos={spawnPos}, velocity={velocity}");
    }

    /// <summary>
    /// クライアントがゾーンを離れた際にエンティティを削除し、残り全クライアントへ通知する。
    /// Gateway 切断時または ClientLeavePacket 受信時（未実装）に呼ぶ。
    /// </summary>
    public void OnClientLeave(string sessionId, bool isZoneTransfer = false)
        => OnClientLeave(sessionId, isZoneTransfer, null);

    private void OnClientLeave(string sessionId, bool isZoneTransfer, int? retainedSourceEntityId)
    {
        _adminObservationsBySession.Remove(sessionId);
        if (retainedSourceEntityId.HasValue && _sessionEntities.TryGetValue(sessionId, out int currentEntityId) && currentEntityId != retainedSourceEntityId.Value)
            throw new InvalidOperationException("The current session entity does not match the frozen source retirement entity.");
        _transferredSkillCooldownDeadlines.Remove(sessionId);
        // ゾーン移動時は退出クライアントへ Despawn を送らない。移動先ゾーンが同じ合成 ID の
        // ゴースト（GhostEntitySystem）として表示を引き継いでおり、遅れて届く Despawn が
        // 引き継ぎ済みの表示を消してしまうため。通常切断ではクライアント側の後始末として送る。
        if (!isZoneTransfer &&
            _sessionGateways.ContainsKey(sessionId) &&
            _visibleEntitiesBySession.TryGetValue(sessionId, out HashSet<int> visibleEntities))
        {
            foreach (int existingId in visibleEntities)
            {
                SendTargetedPacket(sessionId, new DespawnEntityPacket { EntityId = existingId });
            }
        }

        _sessionGateways.Remove(sessionId);
        _sessionUserIds.Remove(sessionId);
        if (_sessionUsers.Remove(sessionId, out string userId) &&
            _sessionsByUser.TryGetValue(userId, out string mappedSessionId) &&
            string.Equals(mappedSessionId, sessionId, StringComparison.Ordinal))
        {
            _sessionsByUser.Remove(userId);
        }
        _sessionJoinVersions.Remove(sessionId);
        _sessionTransferSequences.Remove(sessionId);
        _targetedMovementSnapshotSequences.Remove(sessionId);
        _prewarmedSessions.Remove(sessionId);
        // 可視集合を捨てる前に、逆引きからこのセッションを抜く。先に捨てると索引に
        // 消えたセッションが残り、以後そのエンティティを動かすたび宛先不明の送信を試みることになる。
        if (_visibleEntitiesBySession.TryGetValue(sessionId, out HashSet<int> leavingVisible))
        {
            foreach (int visibleEntityId in leavingVisible)
            {
                if (_viewerSessionsByEntity.TryGetValue(visibleEntityId, out HashSet<string> viewers) &&
                    viewers.Remove(sessionId) &&
                    viewers.Count == 0)
                {
                    _viewerSessionsByEntity.Remove(visibleEntityId);
                }
            }
        }

        _visibleEntitiesBySession.Remove(sessionId);
        _interestSettingsBySession.Remove(sessionId);
        _visibilityTiersBySession.Remove(sessionId);
        _pendingImmediateSendBySession.Remove(sessionId);

        bool removedEntity = _sessionEntities.Remove(sessionId, out int entityId);
        if (!removedEntity)
        {
            if (!retainedSourceEntityId.HasValue) return;
            entityId = retainedSourceEntityId.Value;
        }
        if (retainedSourceEntityId.HasValue) SourceRetireAfterEntityRemovalForTests?.Invoke();

        _entitySessions.Remove(entityId);
        _reportedHealth.Remove(entityId);
        _previousEntityIds.Remove(entityId);
        List<int> stalePreviousKeys = null;
        foreach (KeyValuePair<int, int> pair in _previousEntityIds)
        {
            if (pair.Value == entityId)
                (stalePreviousKeys ??= new List<int>()).Add(pair.Key);
        }
        if (stalePreviousKeys != null)
        {
            foreach (int staleKey in stalePreviousKeys)
                _previousEntityIds.Remove(staleKey);
        }
        _combatSystem?.UnregisterHealth(entityId);
        _skillCombatSystem ??= GetComponent<ServerSkillCombatSystem>() ?? FindFirstObjectByType<ServerSkillCombatSystem>();
        _skillCombatSystem?.UnregisterPlayer(entityId);
        // ゾーン移動による退出では、クライアントが旧 ID を参照し続ける猶予があるため ID を回収しない。
        NetworkEntityManager.RemoveEntity(entityId, recycle: !isZoneTransfer);

        // 残り全セッションへ個別ターゲット送信（全 Gateway に正しく届く）
        DespawnEntityFromAllSessions(entityId);

        Debug.Log($"[GatewayConnector] Client left: sessionId={sessionId}, entityId={entityId}");
    }

    // -------------------------------------------------------------------------
    // NPC エンティティ（徘徊敵・矢など、セッションを持たない配信対象）
    // -------------------------------------------------------------------------

    /// <summary>
    /// NPC エンティティを興味管理の対象として登録します。以後 RefreshInterestForSession の距離判定に乗り、
    /// 可視になったセッションへ自動的に SpawnEntityPacket が送られます。
    /// GameObject 自体の生成・NetworkEntityManager への登録は呼び出し側（NpcDirector など）の責務です。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="entityType">Addressables のプレハブキー（例: "Entity/Enemy"）。</param>
    public void RegisterNpcEntity(int entityId, string entityType)
    {
        _npcEntities[entityId] = entityType;
    }

    /// <summary>管理配置の完全 transform を保持し、現在の閲覧者へ同期します。</summary>
    public void RegisterAdminObjectState(AdminObjectStatePacket state)
    {
        if (state == null || state.EntityId < 0 || !_npcEntities.ContainsKey(state.EntityId))
            return;
        _adminObjectStates[state.EntityId] = state;
        if (!CopyViewersOf(state.EntityId, _viewerScratchBuffer))
            return;
        byte[] payload = SerializeGameplayPacket(state);
        for (int i = 0; i < _viewerScratchBuffer.Count; i++)
            SendTargetedPacket(_viewerScratchBuffer[i], payload);
    }

    /// <summary>
    /// 登録済み NPC の Addressables プレハブキーを取得します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="entityType">登録されている Addressables プレハブキー。</param>
    /// <returns>登録済み NPC の場合は <c>true</c>。</returns>
    public bool TryGetNpcEntityType(int entityId, out string entityType)
        => _npcEntities.TryGetValue(entityId, out entityType);

    /// <summary>
    /// 登録済み NPC の ID を、呼び出し側が再利用するリストへコピーします。
    /// </summary>
    /// <param name="destination">コピー先。既存要素は消去されます。</param>
    public void CopyNpcEntityIdsTo(List<int> destination)
    {
        destination.Clear();
        foreach (int entityId in _npcEntities.Keys)
            destination.Add(entityId);
    }

    /// <summary>
    /// プレウォーム中ではないプレイヤーのエンティティ ID を、呼び出し側が再利用するリストへコピーします。
    /// </summary>
    /// <param name="destination">コピー先。既存要素は消去されます。</param>
    public void CopyActivePlayerEntityIdsTo(List<int> destination)
    {
        destination.Clear();
        foreach (var pair in _sessionEntities)
        {
            if (!_prewarmedSessions.Contains(pair.Key))
                destination.Add(pair.Value);
        }
    }

    /// <summary>
    /// プレウォーム中ではない自ゾーンのプレイヤーと、別ゾーン権威のプレイヤーゴーストの
    /// エンティティ ID を、呼び出し側が再利用するリストへコピーします。
    /// </summary>
    /// <param name="destination">コピー先。既存要素は消去されます。</param>
    public void CopyAttackablePlayerEntityIdsTo(List<int> destination)
    {
        CopyActivePlayerEntityIdsTo(destination);
        foreach (var pair in _ghostEntities)
        {
            if (pair.Value == PlayerPrefabKey)
                destination.Add(pair.Key);
        }
    }

    /// <summary>
    /// NPC エンティティの興味管理登録を解除し、可視だった全セッションへ DespawnEntityPacket をターゲット送信します。
    /// NetworkEntityManager からの削除（GameObject の破棄）は呼び出し側の責務です。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    public void UnregisterNpcEntity(int entityId)
    {
        if (!_npcEntities.Remove(entityId))
            return;

        _adminObjectStates.Remove(entityId);
        DespawnEntityFromAllSessions(entityId);
    }

    // -------------------------------------------------------------------------
    // ゴーストエンティティ（別ゾーンが権威を持つ表示専用ミラー）
    // -------------------------------------------------------------------------

    /// <summary>
    /// 別ゾーン権威の表示専用ゴーストを興味管理の対象として登録します。
    /// NPC と同様、可視になったセッションへ自動的に SpawnEntityPacket が送られますが、
    /// ゾーン境界の転送走査（CopyNpcEntityIdsTo）には含まれません。
    /// </summary>
    /// <param name="entityId">権威ゾーンが発行した合成エンティティ ID。</param>
    /// <param name="entityType">Addressables のプレハブキー。</param>
    public void RegisterGhostEntity(int entityId, string entityType)
    {
        _ghostEntities[entityId] = entityType;
    }

    /// <summary>
    /// ゴーストの興味管理登録を解除し、可視だった全セッションへ DespawnEntityPacket を送ります。
    /// GameObject の破棄（NetworkEntityManager.RemoveEntity）は呼び出し側の責務です。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    public void UnregisterGhostEntity(int entityId)
    {
        if (!_ghostEntities.Remove(entityId))
            return;

        DespawnEntityFromAllSessions(entityId);
    }

    /// <summary>
    /// 全セッションの可視集合・ティア・即時送信予約から対象を外し、可視だったセッションへ削除を通知します。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    private void DespawnEntityFromAllSessions(int entityId)
    {
        // ティアと即時送信予約は可視だったセッションにしか積まれないので、逆引きで引いた
        // 閲覧者だけを回れば足りる（全セッション走査と結果は同じ）。
        var despawn = new DespawnEntityPacket { EntityId = entityId };
        CopyViewersOf(entityId, _viewerScratchBuffer);

        for (int i = 0; i < _viewerScratchBuffer.Count; i++)
        {
            string sid = _viewerScratchBuffer[i];
            if (RemoveVisibleEntity(sid, GetVisibleEntities(sid), entityId))
                SendTargetedPacket(sid, despawn);

            if (_visibilityTiersBySession.TryGetValue(sid, out var tiers))
                tiers.Remove(entityId);
            if (_pendingImmediateSendBySession.TryGetValue(sid, out var pending))
                pending.Remove(entityId);
        }

        _movementSnapshotSequences.Remove(entityId);
    }

    /// <summary>
    /// 指定セッションがこのゾーンで実体（プレウォームでない本参加）として存在するかを返します。
    /// GhostEntitySystem が本人のゴースト生成を抑止する判定に使います。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <returns>本参加済みの場合は <c>true</c>。</returns>
    public bool HasActiveSession(string sessionId)
        => _sessionEntities.ContainsKey(sessionId) && !_prewarmedSessions.Contains(sessionId);

    /// <summary>
    /// プレウォームを除いた本参加セッション ID を、呼び出し側が再利用するリストへコピーします。
    /// ZoneManager の席吸収判定が人数差分ではなく各セッションの在席を証明するために使います。
    /// </summary>
    /// <param name="destination">コピー先。既存要素は消去されます。</param>
    public void CopyActiveSessionIdsTo(List<string> destination)
    {
        if (destination == null)
            throw new ArgumentNullException(nameof(destination));

        destination.Clear();
        foreach (string sessionId in _sessionEntities.Keys)
        {
            if (!_prewarmedSessions.Contains(sessionId))
                destination.Add(sessionId);
        }

        destination.Sort(StringComparer.Ordinal);
    }

    /// <summary>
    /// 指定 peer が識別済みの Gateway かどうかを返します。GhostEntitySystem の受信検証に使います。
    /// </summary>
    /// <param name="peer">確認する peer。</param>
    /// <returns>識別済み Gateway の場合は <c>true</c>。</returns>
    public bool IsGatewayPeer(NetPeer peer) => _gatewayPeers.Contains(peer);

    /// <summary>
    /// 接続中のすべての Gateway へ制御パケットを送信します（他ゾーンへの中継用）。
    /// </summary>
    /// <typeparam name="T">送信するパケット型。</typeparam>
    /// <param name="packet">送信するパケット。</param>
    public void SendControlToGateways<T>(T packet) where T : class, new()
    {
        foreach (NetPeer peer in _gatewayPeers)
            _server.SendControlPacket(peer, packet);
    }

    // -------------------------------------------------------------------------
    // 送信
    // -------------------------------------------------------------------------

    /// <summary>
    /// ゾーン境界を越えたプレイヤーの転送をゲームロジックから要求する。
    /// position は境界通過時のワールド座標で、新ゾーンでそのまま継続する。
    /// </summary>
    private void SendTransferReady(string sessionId, int transferSequence)
    {
        if (!_sessionGateways.TryGetValue(sessionId, out var gatewayPeer)) return;
        _server.SendControlPacket(gatewayPeer, new TransferReadyPacket
        {
            SessionId = sessionId,
            TransferSequence = transferSequence,
            MovementSnapshotFence = _targetedMovementSnapshotSequences.TryGetValue(sessionId, out uint fence) ? fence : 0u,
        });
    }

    /// <summary>
    /// 境界接近時に移動先を先行準備させるため、現在の位置と速度をプレウォーム要求として Gateway へ渡します。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="position">使用する位置。</param>
    /// <param name="velocity">使用する速度。</param>
    /// <param name="targetZoneName">移動先として指定するゾーン名。</param>
    public void RequestZonePrewarm(string sessionId, Vector3 position, Vector3 velocity, string targetZoneName = "")
    {
        SendZoneTransferRequest(sessionId, position, velocity, targetZoneName, isPrewarm: true);
    }

    /// <summary>
    /// 境界通過後に権限を別ゾーンへ移すため、継続座標と速度を本転送要求として Gateway へ渡します。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="position">使用する位置。</param>
    /// <param name="velocity">使用する速度。</param>
    /// <param name="targetZoneName">移動先として指定するゾーン名。</param>
    public void RequestZoneTransfer(string sessionId, Vector3 position, Vector3 velocity, string targetZoneName = "")
    {
        SendZoneTransferRequest(sessionId, position, velocity, targetZoneName, isPrewarm: false);
    }

    /// <summary>
    /// 管理操作で、現在このゾーンに実体を持つ認証済みユーザーを指定先へ移動します。
    /// userId からの照合は Gateway が登録した session 対応表だけを使い、クライアント入力を信用しません。
    /// </summary>
    public bool TryRequestAdminPlayerTransfer(string userId, string targetZoneName)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(targetZoneName))
            return false;
        foreach (var pair in _sessionUsers)
        {
            if (!string.Equals(pair.Value, userId, StringComparison.Ordinal))
                continue;
            if (!_sessionEntities.TryGetValue(pair.Key, out int entityId))
                return false;
            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity == null)
                return false;
            Vector3 velocity = entity.TryGetComponent(out PlayerMovement movement) ? movement.Velocity : Vector3.zero;
            RequestZoneTransfer(pair.Key, entity.transform.position, velocity, targetZoneName);
            return true;
        }
        return false;
    }

    /// <summary>認証済み管理者の一時観測中心を更新します。期限切れ値は interest 計算へ使いません。</summary>
    public bool TrySetAdminObservation(string userId, Vector3 center, float radius)
    {
        if (string.IsNullOrWhiteSpace(userId) || float.IsNaN(center.x) || float.IsInfinity(center.x) ||
            float.IsNaN(center.y) || float.IsInfinity(center.y) || float.IsNaN(center.z) || float.IsInfinity(center.z))
            return false;
        foreach (var pair in _sessionUsers)
        {
            if (!string.Equals(pair.Value, userId, StringComparison.Ordinal) || !_sessionEntities.ContainsKey(pair.Key))
                continue;
            _adminObservationsBySession[pair.Key] = (center, Mathf.Clamp(radius, 1f, 500f), Time.unscaledTime + 2f);
            RefreshInterestForSession(pair.Key);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 登録済み NPC の状態を、接続中の Gateway を経由して別ゾーンへ転送するよう要求します。
    /// </summary>
    /// <param name="entityId">転送する NPC の ID。</param>
    /// <param name="position">引き継ぐワールド座標。</param>
    /// <param name="velocity">引き継ぐ速度。</param>
    /// <param name="remainingLifetimeSec">投射物の残寿命。寿命を持たない NPC は負値。</param>
    /// <param name="targetZoneName">移動先ゾーン名。</param>
    /// <param name="currentHealth">引き継ぐ残 HP。HP を持たない NPC は負値。</param>
    /// <param name="projectileDamage">投射物が命中時に与えるダメージ。投射物以外は 0。</param>
    /// <param name="projectileFaction">投射物を発射した陣営の数値。投射物以外は 0。</param>
    /// <returns>転送要求を Gateway へ送信できた場合は <c>true</c>。</returns>
    public bool RequestNpcTransfer(
        int entityId,
        Vector3 position,
        Vector3 velocity,
        float remainingLifetimeSec,
        string targetZoneName,
        int currentHealth = -1,
        int projectileDamage = 0,
        int projectileFaction = 0)
    {
        if (string.IsNullOrWhiteSpace(targetZoneName))
        {
            Debug.LogWarning($"[GatewayConnector] RequestNpcTransfer: entityId={entityId} の転送先ゾーン名が空です。");
            return false;
        }

        if (!_npcEntities.TryGetValue(entityId, out string entityType))
        {
            Debug.LogWarning($"[GatewayConnector] RequestNpcTransfer: entityId={entityId} は NPC として登録されていません。");
            return false;
        }

        NetPeer gatewayPeer = null;
        foreach (NetPeer peer in _gatewayPeers)
        {
            gatewayPeer = peer;
            break;
        }

        if (gatewayPeer == null)
        {
            Debug.LogWarning($"[GatewayConnector] RequestNpcTransfer: entityId={entityId} の転送に使用できる Gateway がありません。");
            return false;
        }

        _server.SendControlPacket(gatewayPeer, new NpcTransferPacket
        {
            TargetZoneName = targetZoneName,
            EntityType = entityType,
            SpawnX = position.x,
            SpawnY = position.y,
            SpawnZ = position.z,
            VelocityX = velocity.x,
            VelocityY = velocity.y,
            VelocityZ = velocity.z,
            RemainingLifetimeSec = remainingLifetimeSec,
            CurrentHealth = currentHealth,
            ProjectileDamage = projectileDamage,
            ProjectileFaction = projectileFaction,
        });

        Debug.Log($"[GatewayConnector] NpcTransfer sent: entityId={entityId}, entityType={entityType}, targetZoneName={targetZoneName}, pos={position}, velocity={velocity}, remainingLifetimeSec={remainingLifetimeSec:F3}, currentHealth={currentHealth}");
        return true;
    }

    /// <summary>
    /// セッションの担当 Gateway が判明している場合だけ、不要になった先行参加の破棄を依頼します。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    public void CancelZonePrewarm(string sessionId)
    {
        if (!_sessionGateways.TryGetValue(sessionId, out var gatewayPeer))
            return;

        _server.SendControlPacket(gatewayPeer, new ZonePrewarmCancelPacket
        {
            SessionId = sessionId
        });
    }

    /// <summary>
    /// セッションから担当 Gateway を解決し、通常転送とプレウォームに共通する制御パケットを組み立てます。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="position">使用する位置。</param>
    /// <param name="velocity">使用する速度。</param>
    /// <param name="targetZoneName">移動先として指定するゾーン名。</param>
    /// <param name="isPrewarm">プレウォームとして処理する場合は <c>true</c>。</param>
    private void SendZoneTransferRequest(string sessionId, Vector3 position, Vector3 velocity, string targetZoneName, bool isPrewarm)
    {
        if (!_sessionGateways.TryGetValue(sessionId, out var gatewayPeer))
        {
            Debug.LogWarning($"[GatewayConnector] RequestZoneTransfer: sessionId={sessionId} の Gateway が見つかりません。");
            return;
        }

        if (_sessionEntities.TryGetValue(sessionId, out int entityId))
        {
            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity != null && entity.TryGetComponent(out EntityHealth health))
            {
                _reportedHealth[entityId] = health.CurrentHealth;
                _server.SendControlPacket(gatewayPeer, new PlayerVitalsReportPacket
                {
                    SessionId = sessionId,
                    CurrentHealth = health.CurrentHealth,
                    MaxHealth = health.MaxHealth,
                    TransferSequence = _sessionTransferSequences.TryGetValue(sessionId, out int transferSequence) ? transferSequence : 0,
                });
            }
        }

        _server.SendControlPacket(gatewayPeer, new ZoneTransferRequestPacket
        {
            SessionId      = sessionId,
            TargetZoneName = targetZoneName,
            IsPrewarm      = isPrewarm,
            SpawnX         = position.x,
            SpawnY         = position.y,
            SpawnZ         = position.z,
            VelocityX      = velocity.x,
            VelocityY      = velocity.y,
            VelocityZ      = velocity.z,
        });
        Debug.Log($"[GatewayConnector] ZoneTransferRequest sent: sessionId={sessionId}, targetZoneName={targetZoneName}, isPrewarm={isPrewarm}, pos={position}, velocity={velocity}");
    }

    /// <summary>
    /// エンティティ ID からセッション ID を逆引きする。ZoneBoundaryTrigger などから使用。
    /// </summary>
    public bool TryGetSessionId(int entityId, out string sessionId)
        => _entitySessions.TryGetValue(entityId, out sessionId);

    internal bool RequiresEnemyKilledAdmission => _outboxProtocolConfigured || HasOutboxAdmissionIntent();

    /// <summary>Reserves an EnemyKilled event before the combat damage filter executes.</summary>
    internal EntityHealthDamageAdmission TryReserveEnemyKilledAdmission(int killerEntityId, string enemyId)
    {
        ZoneOutboxRuntimeHost host = _outboxRuntimeHost;
        if (string.IsNullOrWhiteSpace(enemyId) || host == null ||
            !HasExactKillerMapping(killerEntityId, out string sessionId) || _prewarmedSessions.Contains(sessionId) ||
            !host.TryGetActiveLifecycleBySession(sessionId, out ZoneOutboxLifecycleSnapshot lifecycle))
            return null;

        ZonePlacementOutboxReservationTicket ticket;
        try
        {
            if (!host.Runtime.TryReserveEvent(lifecycle.PlacementId, ZoneEventDraft.EnemyKilled(enemyId), DateTime.UtcNow, out ticket))
                return null;
        }
        catch (Exception)
        {
            return null;
        }

        return new EntityHealthDamageAdmission(completed => host.Runtime.TryCommitReservation(ticket, completion =>
        {
            bool sameHost = ReferenceEquals(_outboxRuntimeHost, host);
            bool exactMapping = HasExactKillerMapping(killerEntityId, out string callbackSession) && callbackSession == lifecycle.SessionId;
            bool currentLifecycle = host.TryGetActiveLifecycleBySession(lifecycle.SessionId, out ZoneOutboxLifecycleSnapshot current) && SameLifecycle(lifecycle, current);
            bool retainedShutdownLifecycle = host.TryGetRetainedLifecycleDuringShutdown(lifecycle.SessionId, out ZoneOutboxLifecycleSnapshot retained) && SameLifecycle(lifecycle, retained);
            bool contextValid = sameHost && exactMapping && (currentLifecycle || retainedShutdownLifecycle);
            bool durable = contextValid && completion.Ticket == ticket.Ticket && completion.Kind == ZonePlacementOutboxCompletionKind.DurableEnqueued &&
                completion.Event != null && completion.Event.UserId == lifecycle.UserId && completion.Event.SessionEpoch == lifecycle.SessionEpoch &&
                completion.Event.PlacementId == lifecycle.PlacementId && completion.Event.ZoneId == lifecycle.ZoneId &&
                completion.Event.EventKind == ZoneProgressEventKind.EnemyKilled && completion.Event.EnemyId == enemyId && completion.Event.TransferId == string.Empty;
            completed(durable);
        }), settled =>
        {
            bool queued = host.Runtime.TryCancelReservation(ticket, completion =>
            {
                settled(completion.Ticket == ticket.Ticket && completion.Kind == ZonePlacementOutboxCompletionKind.ReservationCanceled);
            });
            if (!queued)
            {
                // Queue rejection/fault is deliberately not settled: EntityHealth retains its reuse fence.
            }
        });
    }

    private bool HasExactKillerMapping(int killerEntityId, out string sessionId)
    {
        return _entitySessions.TryGetValue(killerEntityId, out sessionId) && !string.IsNullOrEmpty(sessionId) &&
            _sessionEntities.TryGetValue(sessionId, out int mappedEntityId) && mappedEntityId == killerEntityId;
    }

    private static bool SameLifecycle(ZoneOutboxLifecycleSnapshot left, ZoneOutboxLifecycleSnapshot right)
    {
        return left != null && right != null && left.ProtocolVersion == right.ProtocolVersion && left.SessionId == right.SessionId && left.UserId == right.UserId &&
            left.AuthSessionId == right.AuthSessionId && left.SessionEpoch == right.SessionEpoch &&
            left.ConsumerEpoch == right.ConsumerEpoch && left.ConsumerClaimId == right.ConsumerClaimId &&
            left.GatewayInstanceId == right.GatewayInstanceId && left.RoutingOwnerFencingToken == right.RoutingOwnerFencingToken &&
            left.PlacementId == right.PlacementId && left.ZoneId == right.ZoneId && left.ZoneName == right.ZoneName &&
            left.ZoneGeneration == right.ZoneGeneration && left.AdmissionAttemptId == right.AdmissionAttemptId &&
            left.AdmissionPurpose == right.AdmissionPurpose && left.TransferId == right.TransferId;
    }
    /// <summary>Gateway が参加時に確定したユーザーIDを、現在有効なセッションから取得します。</summary>
    public bool TryGetUserId(string sessionId, out string userId)
        => _sessionUserIds.TryGetValue(sessionId, out userId);

    /// <summary>
    /// セッション ID からエンティティ ID を取得する。
    /// </summary>
    public bool TryGetEntityId(string sessionId, out int entityId)
        => _sessionEntities.TryGetValue(sessionId, out entityId);

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    /// <summary>
    /// Gateway が認証済み client peer から再構成した command のみを、現在の session/entity に束縛します。
    /// Gateway 接続でない direct Zone packet、未参加 session、別 user、転送前の旧 entity はすべて拒否します。
    /// </summary>
    public bool TryResolveDevelopmentScenarioCommand(NetPeer peer, DevelopmentScenarioCommandPacket packet,
        out GameObject entity, out string sessionId)
    {
        entity = null;
        sessionId = string.Empty;
        if (peer == null || packet == null || !_gatewayPeers.Contains(peer) ||
            string.IsNullOrWhiteSpace(packet.SessionId) ||
            !_sessionGateways.TryGetValue(packet.SessionId, out NetPeer sessionGateway) || sessionGateway != peer ||
            _prewarmedSessions.Contains(packet.SessionId) ||
            !_sessionEntities.TryGetValue(packet.SessionId, out int currentEntityId) ||
            !_entitySessions.TryGetValue(currentEntityId, out string reverseSessionId))
            return false;

        if (!IsDevelopmentCommandBoundToAuthenticatedCurrentEntity(
                gatewayAuthenticated: true, sessionAuthenticated: true,
                requestedEntityId: packet.EntityId, currentEntityId: currentEntityId,
                sessionIdMatches: string.Equals(packet.SessionId, reverseSessionId, System.StringComparison.Ordinal)))
            return false;

        entity = NetworkEntityManager.GetEntity(currentEntityId);
        if (entity == null)
            return false;

        sessionId = packet.SessionId;
        return true;
    }

    /// <summary>型付き Gateway command の ownership predicate。EditMode で 2 user の直接ケースも検証する。</summary>
    internal static bool IsDevelopmentCommandBoundToAuthenticatedCurrentEntity(bool gatewayAuthenticated,
        bool sessionAuthenticated, int requestedEntityId, int currentEntityId, bool sessionIdMatches)
        => gatewayAuthenticated && sessionAuthenticated && sessionIdMatches && requestedEntityId == currentEntityId;
#endif

    /// <summary>Development/Test の観測用に、対象プレイヤーが復帰待機中かを返します。</summary>
    public bool IsPlayerRespawnPending(EntityHealth health)
    {
        if (health == null)
            return false;

        for (int i = 0; i < _pendingPlayerRespawns.Count; i++)
        {
            if (_pendingPlayerRespawns[i].Health == health)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 指定されたセッションがプレウォーム待機中かを返します。
    /// </summary>
    public bool IsSessionPrewarmed(string sessionId)
        => _prewarmedSessions.Contains(sessionId);

    /// <summary>
    /// 遷移直後の旧 entityId を現在の entityId へ解決する。
    /// クライアントが owner spawn を受け取るまでの間、旧 ID で入力を送り続けるケースを救済する。
    /// </summary>
    public bool TryResolvePreviousEntityId(int oldEntityId, out int currentEntityId)
        => _previousEntityIds.TryGetValue(oldEntityId, out currentEntityId);

    /// <summary>
    /// セッションからエンティティ ID と GameObject を順に解決し、現在のワールド座標を安全に取得します。
    /// </summary>
    /// <param name="sessionId">対象セッションの ID。</param>
    /// <param name="position">使用する位置。</param>
    /// <returns>処理に成功した場合は <c>true</c>、それ以外は <c>false</c>。</returns>
    public bool TryGetEntityPosition(string sessionId, out Vector3 position)
    {
        position = default;

        if (!_sessionEntities.TryGetValue(sessionId, out int entityId))
            return false;

        GameObject entity = NetworkEntityManager.GetEntity(entityId);
        if (entity == null)
            return false;

        position = entity.transform.position;
        return true;
    }

    /// <summary>
    /// エネミー撃破を、とどめを刺したプレイヤーのクエスト進行と経験値付与として Gateway へ報告します。
    /// 目的との照合は Gateway が行うため、ゾーンはクエストの内容を知りません
    /// （docs/quest-system-spec.md 第 2 章）。
    /// </summary>
    /// <param name="killerEntityId">とどめを刺したエンティティの ID。プレイヤー以外なら無視されます。</param>
    /// <param name="enemyId">倒されたエネミーの種別 ID（EnemyDefinition.EnemyId）。</param>
    /// <param name="experienceReward">撃破したプレイヤーへ付与する経験値。</param>
    /// <param name="enemyEntityId">倒された個体の network entity ID。</param>
    /// <param name="spawnGeneration">同じ個体IDの再利用を区別するspawn世代。</param>
    public void ReportEnemyDefeated(
        int killerEntityId,
        string enemyId,
        int experienceReward,
        int enemyEntityId = -1,
        int spawnGeneration = 0)
    {
        if (string.IsNullOrWhiteSpace(enemyId) || killerEntityId < 0)
            return;

        // セッションを持たないエンティティ（他のエネミーや投射物）が倒した場合は進行に数えない。
        if (!_entitySessions.TryGetValue(killerEntityId, out string sessionId) ||
            _prewarmedSessions.Contains(sessionId))
        {
            return;
        }

        if (!_sessionGateways.TryGetValue(sessionId, out NetPeer gatewayPeer))
            return;

        string zoneInstanceId = string.Empty;
        if (enemyId == TrailGuardianEnemy.EnemyId &&
            (!TryGetGhostSource(out zoneInstanceId, out _) || enemyEntityId < 0 || spawnGeneration <= 0))
        {
            // Guardian はspawn単位の操作キーがない報告を受け付けない。通常enemyの旧packet互換性は維持する。
            return;
        }

        if (enemyId == TrailGuardianEnemy.EnemyId)
        {
            if (_guardianKillOutbox == null || !_guardianKillOutbox.IsOperational)
                return;
            if (!_sessionUsers.TryGetValue(sessionId, out string playerUserId) || string.IsNullOrWhiteSpace(playerUserId))
                return;

            try
            {
                GuardianKillOutbox.Entry entry = _guardianKillOutbox.Append(
                    _logicalZoneName,
                    _serverInstanceKey,
                    BuildGuardianProducerId(),
                    zoneInstanceId,
                    playerUserId,
                    enemyEntityId,
                    spawnGeneration,
                    killerEntityId,
                    DateTime.UtcNow);
                TrySendGuardianKill(entry, sessionId, gatewayPeer, DateTime.UtcNow);
            }
            catch (Exception exception)
            {
                Debug.LogError($"[GatewayConnector] Guardian kill outbox append failed: {exception.GetType().Name}");
            }
            return;
        }

        _server.SendControlPacket(gatewayPeer, new QuestKillEventPacket
        {
            SessionId = sessionId,
            EnemyId = enemyId,
            ExperienceReward = Mathf.Max(0, experienceReward),
            ZoneInstanceId = zoneInstanceId,
            EnemyEntityId = enemyEntityId,
            SpawnGeneration = spawnGeneration,
            KillerEntityId = killerEntityId,
        });
    }

    /// <summary>再起動・一時切断後の未 ack guardian 撃破を、保存済み retry state に従い再送する。</summary>
    private void RetryPendingGuardianKills()
    {
        if (_guardianKillOutbox == null || !_guardianKillOutbox.IsOperational || _registeredGatewayPeers.Count == 0)
            return;

        DateTime now = DateTime.UtcNow;
        foreach (GuardianKillOutbox.Entry entry in _guardianKillOutbox.GetDue(now))
        {
            if (_sessionsByUser.TryGetValue(entry.PlayerUserId, out string currentSessionId) &&
                _sessionEntities.ContainsKey(currentSessionId) &&
                _sessionGateways.TryGetValue(currentSessionId, out NetPeer gatewayPeer))
            {
                TrySendGuardianKill(entry, currentSessionId, gatewayPeer, now);
            }
        }
    }

    /// <summary>retry backoff を先に durable 化してから、現在この session を所有する Gateway へ送る。</summary>
    private void TrySendGuardianKill(GuardianKillOutbox.Entry entry, string currentSessionId, NetPeer gatewayPeer, DateTime utcNow)
    {
        if (!_registeredGatewayPeers.Contains(gatewayPeer) ||
            !TryGetGhostSource(out string currentZoneInstanceId, out _) ||
            !string.Equals(entry.ZoneName, _logicalZoneName, StringComparison.Ordinal) ||
            !string.Equals(entry.ServerInstanceKey, _serverInstanceKey, StringComparison.Ordinal) ||
            !string.Equals(entry.ProducerInstanceId, BuildGuardianProducerId(), StringComparison.Ordinal))
            return;

        if (!_sessionEntities.TryGetValue(currentSessionId, out int currentKillerEntityId))
            return;

        try
        {
            _guardianKillOutbox.MarkAttempt(entry.Sequence, utcNow);
            _server.SendControlPacket(gatewayPeer, new QuestKillEventPacket
            {
                SessionId = currentSessionId,
                EnemyId = TrailGuardianEnemy.EnemyId,
                ExperienceReward = 30,
                ZoneInstanceId = currentZoneInstanceId,
                GuardianProducerId = entry.ProducerInstanceId,
                GuardianPlayerStreamId = entry.PlayerStreamId,
                EnemyEntityId = entry.EnemyEntityId,
                SpawnGeneration = entry.SpawnGeneration,
                KillerEntityId = currentKillerEntityId,
                GuardianKillSequence = entry.Sequence,
                GuardianPlayerSequence = entry.PlayerSequence,
            });
        }
        catch (Exception exception)
        {
            Debug.LogWarning($"[GatewayConnector] Guardian kill outbox send deferred: {exception.GetType().Name}");
        }
    }

    /// <summary>再登録 ID と独立した、outbox stream の永続 identity。</summary>
    private string BuildGuardianProducerId()
        => _logicalZoneName + ":" + _serverInstanceKey;
    /// <summary>
    /// プレイヤーへ陣営と HP を用意し、被弾通知の配信対象として戦闘システムへ登録します。
    /// プレハブを手編集せずに済ませるため、実行時に付与する方式を採ります。
    /// </summary>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="obj">プレイヤーのゲームオブジェクト。</param>
    /// <param name="currentHealth">開始時の現在 HP。負値なら最大値から開始します。</param>
    /// <param name="maxHealth">開始時の最大 HP。0 以下ならシーン設定値を使います。</param>
    /// <param name="attack">開始時の基本攻撃力。</param>
    /// <param name="flatDefense">body 装備から Gateway が導出した固定防御値。</param>
    private void SetUpPlayerCombat(int entityId, GameObject obj, int currentHealth, int maxHealth, int attack, int flatDefense)
    {
        if (obj == null)
            return;

        CombatIdentity.Ensure(obj, CombatFaction.Player);

        EntityHealth health = EntityHealth.Ensure(obj);
        int resolvedMaxHealth = maxHealth > 0 ? maxHealth : playerMaxHealth;
        health.Initialize(resolvedMaxHealth, currentHealth);
        // 同じ GameObject が再利用されても購読が重複しないよう、必ず一度外してから購読する。
        health.Died -= OnPlayerDied;
        health.Died += OnPlayerDied;

        var combatState = PlayerCombatState.Ensure(obj);
        combatState.SetBaseStats(attack, resolvedMaxHealth);
        combatState.SetFlatDefense(flatDefense);
        combatState.SetupWithHealth(health);

        _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
        _combatSystem?.RegisterHealth(entityId, health);
    }

    /// <summary>
    /// プレイヤーが撃破されたときの暫定処理。撃破を通知し、一定時間後に初期位置で全快させます。
    ///
    /// 死亡演出・ペナルティ・リスポーン地点の選択はガント 41 番以降で設計するため、
    /// ここでは「HP 0 のまま操作不能で固まる」状態を避けることだけを目的とした最小実装にしています。
    /// </summary>
    /// <param name="health">撃破されたプレイヤーの HP。</param>
    /// <param name="killerEntityId">とどめを刺したエンティティの ID。</param>
    private void OnPlayerDied(EntityHealth health, int killerEntityId)
    {
        if (health == null)
            return;

        int entityId = NetworkEntityManager.GetEntityId(health.gameObject);
        _combatSystem ??= FindFirstObjectByType<ServerCombatSystem>();
        _combatSystem?.BroadcastDeath(entityId, killerEntityId);

        _skillCombatSystem ??= GetComponent<ServerSkillCombatSystem>() ?? FindFirstObjectByType<ServerSkillCombatSystem>();
        _skillCombatSystem?.UnregisterPlayer(entityId);

        _pendingPlayerRespawns.Add(new PendingPlayerRespawn(health, Time.unscaledTime + playerRespawnDelaySec));
        Debug.Log($"[GatewayConnector] Player died: entityId={entityId}, killer={killerEntityId}, respawnIn={playerRespawnDelaySec:F1}s");
    }

    /// <summary>
    /// 待ち時間を過ぎたプレイヤーを初期位置で全快させ、更新後の HP を可視セッションへ配信します。
    /// </summary>
    private void ProcessPendingPlayerRespawns()
    {
        if (_pendingPlayerRespawns.Count == 0)
            return;

        float now = Time.unscaledTime;
        for (int i = _pendingPlayerRespawns.Count - 1; i >= 0; i--)
        {
            PendingPlayerRespawn pending = _pendingPlayerRespawns[i];
            EntityHealth health = pending.Health;

            if (health == null)
            {
                _pendingPlayerRespawns.RemoveAt(i);
                continue;
            }

            if (now < pending.RespawnTime)
                continue;

            _pendingPlayerRespawns.RemoveAt(i);

            if (health.TryGetComponent(out PlayerMovement movement))
                movement.Teleport(playerRespawnPosition);
            else
                health.transform.position = playerRespawnPosition;

            health.Initialize(ResolveRespawnMaxHealth(health.MaxHealth, playerMaxHealth));

            if (health.TryGetComponent(out PlayerCombatState combatState))
                combatState.SetupWithHealth(health);

            int entityId = NetworkEntityManager.GetEntityId(health.gameObject);
            if (entityId >= 0)
            {
                SendToViewersOf(entityId, new NetworkPackets.Combat.EntityHealthPacket
                {
                    EntityId      = entityId,
                    CurrentHealth = health.CurrentHealth,
                    MaxHealth     = health.MaxHealth,
                });
                // 復帰 teleport は入力に由来しないため ServerMovementSystem の通常 publish を待てない。
                // Client 側の表示座標も同じ権威位置へ即時収束させる。
                PublishMovementUpdate(entityId, new NetworkPackets.Movement.MoveUpdatePacket
                {
                    EntityId = entityId,
                    PositionX = playerRespawnPosition.x,
                    PositionY = playerRespawnPosition.y,
                    PositionZ = playerRespawnPosition.z,
                }, forceSend: true);
            }

            Debug.Log($"[GatewayConnector] Player respawned: entityId={entityId}, pos={playerRespawnPosition}");
        }
    }

    /// <summary>
    /// 死亡前に Zone へ同期済みだった派生最大 HP を優先します。
    /// 未初期化時だけシーン設定値へフォールバックします。
    /// </summary>
    public static int ResolveRespawnMaxHealth(int currentMaxHealth, int configuredMaxHealth)
        => currentMaxHealth > 0 ? currentMaxHealth : Mathf.Max(1, configuredMaxHealth);

    /// <summary>
    /// 指定エンティティが可視なセッションだけへパケットをターゲット送信します。
    /// 被弾・撃破・HP 更新のように、対象を見ているクライアントにだけ届けば十分な通知に使います。
    /// </summary>
    /// <param name="entityId">配信の対象となるエンティティの ID。</param>
    /// <param name="packet">送信するパケット。</param>
    public void SendToViewersOf<T>(int entityId, T packet) where T : class, new()
    {
        byte[] payload = null;
        if (!CopyViewersOf(entityId, _viewerScratchBuffer))
            return;

        for (int i = 0; i < _viewerScratchBuffer.Count; i++)
        {
            string sessionId = _viewerScratchBuffer[i];
            if (_prewarmedSessions.Contains(sessionId))
                continue;

            payload ??= SerializeGameplayPacket(packet);
            SendTargetedPacket(sessionId, payload);
        }
    }

    /// <summary>
    /// 対象が HP を持つ場合に、その現在値を 1 セッションへ送ります。
    /// 新しく可視化された直後の同期に使い、以後の変化は被弾通知が担います。
    /// </summary>
    /// <param name="viewerSessionId">配信先セッションの ID。</param>
    /// <param name="entityId">対象を識別する ID。</param>
    /// <param name="source">対象のゲームオブジェクト。</param>
    public void SendHealthSnapshot(string viewerSessionId, int entityId, GameObject source)
    {
        if (source == null || !source.TryGetComponent(out EntityHealth health))
            return;

        SendTargetedPacket(viewerSessionId, new NetworkPackets.Combat.EntityHealthPacket
        {
            EntityId      = entityId,
            CurrentHealth = health.CurrentHealth,
            MaxHealth     = health.MaxHealth,
        });
    }

    /// <summary>
    /// 管理チューニングのように最大 HP が即時変わるとき、現在見えている全閲覧者へ完全な HP を送ります。
    /// 遅延参加者は通常の Spawn 直後 snapshot 経路を使うため、この呼び出しは既存閲覧者だけを対象にします。
    /// </summary>
    public void BroadcastHealthSnapshot(int entityId, GameObject source)
    {
        if (source == null || !source.TryGetComponent(out EntityHealth health) || !CopyViewersOf(entityId, _viewerScratchBuffer))
            return;
        var packet = new NetworkPackets.Combat.EntityHealthPacket
        {
            EntityId = entityId,
            CurrentHealth = health.CurrentHealth,
            MaxHealth = health.MaxHealth,
        };
        byte[] payload = SerializeGameplayPacket(packet);
        for (int i = 0; i < _viewerScratchBuffer.Count; i++)
            SendTargetedPacket(_viewerScratchBuffer[i], payload);
    }

    /// <summary>
    /// 現在の可視集合に基づき、可視対象のビューワーだけへ移動情報を送ります（可視集合の再計算は FixedUpdate の周期駆動）。
    /// 送信頻度は viewer からの距離ティア（近距離/中距離/遠距離）で間引かれますが、
    /// <paramref name="forceSend"/> が <c>true</c> の場合（静止直前の最終配信など）は全可視ビューワーへ必ず送ります。
    /// </summary>
    /// <param name="entityId">位置が更新されたエンティティの ID。</param>
    /// <param name="packet">配信する移動更新パケット。</param>
    /// <param name="forceSend">ティアによる間引きを無視して必ず送信する場合は <c>true</c>。</param>
    /// <param name="preserveSnapshotSequence">ゴースト由来の権威 Zone の採番を維持する場合は <c>true</c>。</param>
    public void PublishMovementUpdate(
        int entityId,
        NetworkPackets.Movement.MoveUpdatePacket packet,
        bool forceSend = false,
        bool preserveSnapshotSequence = false)
    {
        if (!_entitySessions.ContainsKey(entityId) &&
            !_npcEntities.ContainsKey(entityId) &&
            !_ghostEntities.ContainsKey(entityId))
            return;

        if (preserveSnapshotSequence)
        {
            _movementSnapshotSequences[entityId] = packet.SnapshotSequence;
        }
        else
        {
            uint sequence = _movementSnapshotSequences.TryGetValue(entityId, out uint previous)
                ? unchecked(previous + 1u)
                : 1u;
            _movementSnapshotSequences[entityId] = sequence;
            packet.SnapshotSequence = sequence;
        }

        // 興味集合の再計算は FixedUpdate の周期駆動（interestRefreshIntervalSec）に任せ、ここでは配信のみ行う。
        int frame = Time.frameCount;

        // 宛先ごとに再シリアライズせず、実際に送信が必要になった時点で 1 回だけシリアライズして使い回す。
        byte[] payload = null;
        if (!CopyViewersOf(entityId, _viewerScratchBuffer))
            return;

        for (int i = 0; i < _viewerScratchBuffer.Count; i++)
        {
            string sessionId = _viewerScratchBuffer[i];
            if (!forceSend && !ShouldSendThisTick(sessionId, entityId, frame))
                continue;

            payload ??= SerializeGameplayPacket(packet);
            SendTargetedMovementSnapshot(sessionId, payload);
        }
    }

    /// <summary>権威ゾーンで最後に採番した movement snapshot シーケンスを返します。</summary>
    public uint GetMovementSnapshotSequence(int entityId)
        => _movementSnapshotSequences.TryGetValue(entityId, out uint sequence) ? sequence : 0u;

    /// <summary>
    /// 可視集合に入った直後の初回配信は必ず通し、それ以外は距離ティアの配信間隔（tick数）に従って間引きます。
    /// entityId を位相としてサーバーフレームカウンタへ加算することで、同一ティアのエンティティが同フレームに
    /// 集中しないよう分散させます。
    /// </summary>
    private bool ShouldSendThisTick(string sessionId, int entityId, int frame)
    {
        if (_pendingImmediateSendBySession.TryGetValue(sessionId, out HashSet<int> pending) &&
            pending.Remove(entityId))
            return true;

        int divisor = GetTierDivisor(sessionId, entityId);
        // entityId は上位8bitに zoneId を含む合成ID（docs/seamless-gateway-design.md 第7章）のため、
        // int の frame + entityId はオーバーフローして負になり得る。C# の負数 % は負を返し
        // == 0 が成立しなくなるので、unsigned で計算してラップアラウンドさせる。
        return divisor <= 1 || ((uint)frame + (uint)entityId) % (uint)divisor == 0;
    }

    /// <summary>
    /// (viewerSessionId, entityId) に紐付く距離ティアから配信間隔（tick数）を求めます。
    /// ティア未登録（次回リフレッシュまでの間隙）は安全側に倒して間引きません。
    /// </summary>
    private int GetTierDivisor(string sessionId, int entityId)
    {
        if (_visibilityTiersBySession.TryGetValue(sessionId, out Dictionary<int, byte> tiers) &&
            tiers.TryGetValue(entityId, out byte tier))
        {
            return tier switch
            {
                TierNear => Mathf.Max(1, nearTierDivisor),
                TierMid  => Mathf.Max(1, midTierDivisor),
                _        => Mathf.Max(1, farTierDivisor),
            };
        }

        return 1;
    }

    /// <summary>
    /// viewer からの距離（2乗）を近距離/中距離/遠距離ティアへ分類します。
    /// </summary>
    private byte ComputeTier(float sqrDistance)
    {
        if (sqrDistance <= nearTierMaxDistance * nearTierMaxDistance)
            return TierNear;
        if (sqrDistance <= midTierMaxDistance * midTierMaxDistance)
            return TierMid;
        return TierFar;
    }

    private void OnPlayerInterestSettings(PlayerInterestSettingsPacket packet)
    {
        if (!_entitySessions.TryGetValue(packet.EntityId, out string sessionId) ||
            _prewarmedSessions.Contains(sessionId))
            return;

        float distance = Mathf.Clamp(
            packet.VisibilityDistance,
            0f,
            Mathf.Max(0f, maximumPlayerVisibilityDistance));
        int count = Mathf.Clamp(
            packet.MaxOtherPlayers,
            0,
            Mathf.Max(0, maximumVisibleOtherPlayers));

        _interestSettingsBySession[sessionId] = new PlayerInterestSettings(distance, count);
        RefreshInterestForSession(sessionId);
    }

    /// <summary>
    /// Gateway からプレイヤーの最大HP・攻撃力更新を受け取り、EntityHealth および PlayerCombatState へ反映します。
    /// </summary>
    private void OnPlayerCombatStatsUpdate(PlayerCombatStatsUpdatePacket packet, NetPeer peer)
    {
        if (!_gatewayPeers.Contains(peer))
            return;

        if (!_sessionGateways.TryGetValue(packet.SessionId, out var sessionGateway) || sessionGateway != peer)
            return;

        if (!_sessionEntities.TryGetValue(packet.SessionId, out int entityId))
            return;

        GameObject obj = NetworkEntityManager.GetEntity(entityId);
        if (obj == null)
            return;

        if (obj.TryGetComponent(out EntityHealth health))
        {
            health.UpdateMaxHealth(packet.MaxHealth);
            SendHealthSnapshot(packet.SessionId, entityId, obj);
            SendToViewersOf(entityId, new NetworkPackets.Combat.EntityHealthPacket
            {
                EntityId = entityId,
                CurrentHealth = health.CurrentHealth,
                MaxHealth = health.MaxHealth,
            });
        }

        if (obj.TryGetComponent(out PlayerCombatState combatState))
        {
            combatState.SetBaseStats(packet.Attack, packet.MaxHealth);
            combatState.SetFlatDefense(packet.FlatDefense);
            combatState.SetupWithHealth(obj.GetComponent<EntityHealth>());
        }
    }

    /// <summary>
    /// Gateway から検証・承認済みのスキル発動要求を受け取り、ServerSkillCombatSystem で判定・適用します。
    /// 判定結果（成功/失敗・理由）を Gateway へ返送し、Gateway 側でクールダウンを確定（または非開始）させます。
    /// </summary>
    private void OnExecuteSkill(ExecuteSkillPacket packet, NetPeer peer)
    {
        if (!_gatewayPeers.Contains(peer))
            return;

        if (!_sessionGateways.TryGetValue(packet.SessionId, out var sessionGateway) || sessionGateway != peer)
            return;

        // prewarm 拒否: prewarm 中のセッションはスキルを発動できない
        if (_prewarmedSessions.Contains(packet.SessionId))
        {
            SendExecuteSkillResult(sessionGateway, packet.SessionId, packet.SkillId, packet.ExecutionId, false, "Prewarmed");
            return;
        }

        if (!_sessionEntities.TryGetValue(packet.SessionId, out int entityId))
        {
            SendExecuteSkillResult(sessionGateway, packet.SessionId, packet.SkillId, packet.ExecutionId, false, "EntityNotFound");
            return;
        }

        if (!IsTransferredSkillCooldownElapsed(packet.SessionId, packet.SkillId))
        {
            SendExecuteSkillResult(sessionGateway, packet.SessionId, packet.SkillId, packet.ExecutionId, false, "TransferredCooldown");
            return;
        }

        EnsureSkillCombatSystem();
        if (_skillCombatSystem != null)
        {
            (bool success, string reason) = _skillCombatSystem.ExecuteSkill(entityId, packet);
            SendExecuteSkillResult(sessionGateway, packet.SessionId, packet.SkillId, packet.ExecutionId, success, reason);
        }
        else
        {
            Debug.LogWarning($"[GatewayConnector] ServerSkillCombatSystem not found for ExecuteSkill: entityId={entityId}, skillId={packet.SkillId}");
            SendExecuteSkillResult(sessionGateway, packet.SessionId, packet.SkillId, packet.ExecutionId, false, "SystemNotFound");
        }
    }

    private void EnsureSkillCombatSystem()
    {
        if (_skillCombatSystem != null)
            return;

        _skillCombatSystem = GetComponent<ServerSkillCombatSystem>()
            ?? FindFirstObjectByType<ServerSkillCombatSystem>();

        if (_skillCombatSystem == null)
        {
            Server server = FindFirstObjectByType<Server>();
            if (server != null)
            {
                _skillCombatSystem = server.GetComponent<ServerSkillCombatSystem>()
                    ?? server.gameObject.AddComponent<ServerSkillCombatSystem>();
            }
            else
            {
                _skillCombatSystem = gameObject.AddComponent<ServerSkillCombatSystem>();
            }
        }
    }

    private void SendExecuteSkillResult(NetPeer gatewayPeer, string sessionId, string skillId, long executionId, bool success, string reason)
    {
        _server?.SendControlPacket(gatewayPeer, new ExecuteSkillResultPacket
        {
            SessionId = sessionId,
            SkillId = skillId,
            ExecutionId = executionId,
            Success = success,
            Reason = reason ?? string.Empty,
        });
    }

    /// <summary>
    /// 可視集合へ追加し、逆引き索引も更新します。可視集合を直接 <c>Add</c> しないこと。
    /// </summary>
    /// <param name="sessionId">閲覧者のセッション ID。</param>
    /// <param name="visibleEntities">そのセッションの可視集合。</param>
    /// <param name="entityId">可視になったエンティティ。</param>
    /// <returns>この呼び出しで新たに可視になったなら <c>true</c>。</returns>
    private bool AddVisibleEntity(string sessionId, HashSet<int> visibleEntities, int entityId)
    {
        if (!visibleEntities.Add(entityId))
            return false;

        if (!_viewerSessionsByEntity.TryGetValue(entityId, out HashSet<string> viewers))
        {
            viewers = new HashSet<string>();
            _viewerSessionsByEntity.Add(entityId, viewers);
        }

        viewers.Add(sessionId);
        return true;
    }

    /// <summary>
    /// 可視集合から外し、逆引き索引も更新します。可視集合を直接 <c>Remove</c> しないこと。
    /// </summary>
    /// <param name="sessionId">閲覧者のセッション ID。</param>
    /// <param name="visibleEntities">そのセッションの可視集合。</param>
    /// <param name="entityId">見えなくなったエンティティ。</param>
    /// <returns>この呼び出しで実際に外れたなら <c>true</c>。</returns>
    private bool RemoveVisibleEntity(string sessionId, HashSet<int> visibleEntities, int entityId)
    {
        if (!visibleEntities.Remove(entityId))
            return false;

        if (_viewerSessionsByEntity.TryGetValue(entityId, out HashSet<string> viewers) &&
            viewers.Remove(sessionId) &&
            viewers.Count == 0)
        {
            _viewerSessionsByEntity.Remove(entityId);
        }

        return true;
    }

    /// <summary>
    /// 指定エンティティを見ているセッション ID を <paramref name="destination"/> へ集めます。
    /// 配信中に可視集合が変わっても壊れないよう、必ず控えてから回すためのもの。
    /// </summary>
    /// <param name="entityId">対象エンティティ。</param>
    /// <param name="destination">書き込み先。呼び出し時にクリアされます。</param>
    /// <returns>1 件以上あれば <c>true</c>。</returns>
    private bool CopyViewersOf(int entityId, List<string> destination)
    {
        destination.Clear();
        if (!_viewerSessionsByEntity.TryGetValue(entityId, out HashSet<string> viewers))
            return false;

        foreach (string sessionId in viewers)
            destination.Add(sessionId);

        return destination.Count > 0;
    }

    private HashSet<int> GetVisibleEntities(string sessionId)
    {
        if (!_visibleEntitiesBySession.TryGetValue(sessionId, out HashSet<int> visibleEntities))
        {
            visibleEntities = new HashSet<int>();
            _visibleEntitiesBySession.Add(sessionId, visibleEntities);
        }

        return visibleEntities;
    }

    private void RefreshAllInterests()
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        int totalVisiblePairs = 0;

        // 1. 空間グリッドを再構築（O(N)）
        _playerGrid.Clear();
        foreach (var (sessionId, entityId) in _sessionEntities)
        {
            if (_prewarmedSessions.Contains(sessionId)) continue;
            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity != null)
                _playerGrid.Insert(entityId, entity.transform.position);
        }

        _npcGrid.Clear();
        foreach (int entityId in _npcEntities.Keys)
        {
            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity != null)
                _npcGrid.Insert(entityId, entity.transform.position);
        }

        _ghostGrid.Clear();
        foreach (int entityId in _ghostEntities.Keys)
        {
            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity != null)
                _ghostGrid.Insert(entityId, entity.transform.position);
        }

        // 2. セッション一覧をバッファにコピーして走査（毎周の new 回避）
        _activeSessionsBuffer.Clear();
        foreach (string sessionId in _sessionEntities.Keys)
            _activeSessionsBuffer.Add(sessionId);

        for (int i = 0; i < _activeSessionsBuffer.Count; i++)
        {
            string viewerSessionId = _activeSessionsBuffer[i];
            if (!_prewarmedSessions.Contains(viewerSessionId))
            {
                RefreshInterestForSession(viewerSessionId);
                if (_visibleEntitiesBySession.TryGetValue(viewerSessionId, out HashSet<int> visible))
                    totalVisiblePairs += visible.Count;
            }
        }

        ZoneServerMetrics.RecordInterestRefresh(System.Diagnostics.Stopwatch.GetTimestamp() - start, totalVisiblePairs);
        ZoneServerMetrics.UpdateGauges(_gatewayPeers.Count, _sessionEntities.Count, _npcEntities.Count);
    }

    private void RefreshInterestForSession(string viewerSessionId)
    {
        if (!_sessionEntities.TryGetValue(viewerSessionId, out int viewerEntityId))
            return;

        GameObject viewer = NetworkEntityManager.GetEntity(viewerEntityId);
        if (viewer == null)
            return;

        HashSet<int> current = GetVisibleEntities(viewerSessionId);
        if (!_interestSettingsBySession.TryGetValue(viewerSessionId, out PlayerInterestSettings settings))
            return;

        Vector3 viewerPos = viewer.transform.position;
        float enterDistance = settings.VisibilityDistance;
        if (_adminObservationsBySession.TryGetValue(viewerSessionId, out var observation))
        {
            if (observation.ExpiresAt >= Time.unscaledTime)
            {
                viewerPos = observation.Center;
                enterDistance = Mathf.Min(500f, observation.Radius);
            }
            else
            {
                _adminObservationsBySession.Remove(viewerSessionId);
            }
        }
        float maxAllowedDistance = enterDistance + Mathf.Max(0f, visibilityHysteresis);

        // 1. 空間グリッドから近傍のプレイヤーを検索（全走査回避）
        _spatialQueryResultBuffer.Clear();
        _playerGrid.QueryRadius(viewerPos, maxAllowedDistance, _spatialQueryResultBuffer);

        float hysteresis = Mathf.Max(0f, visibilityHysteresis);

        _candidatesBuffer.Clear();
        for (int i = 0; i < _spatialQueryResultBuffer.Count; i++)
        {
            int sourceEntityId = _spatialQueryResultBuffer[i];
            if (sourceEntityId == viewerEntityId) continue;

            GameObject source = NetworkEntityManager.GetEntity(sourceEntityId);
            if (source == null) continue;

            // transform.position はネイティブ呼び出しなので候補ごとに一度だけ読む。
            Vector3 sourcePos = source.transform.position;
            float sqrDistance = (viewerPos - sourcePos).sqrMagnitude;
            float allowedDistance = enterDistance + (current.Contains(sourceEntityId) ? hysteresis : 0f);

            if (sqrDistance <= allowedDistance * allowedDistance)
                _candidatesBuffer.Add((sourceEntityId, sqrDistance, sourcePos));
        }

        int visibleOtherCount = Mathf.Min(settings.MaxOtherPlayers, _candidatesBuffer.Count);
        _desiredBuffer.Clear();
        _desiredBuffer.Add(viewerEntityId);

        foreach (int entityId in _interestSelector.Select(_candidatesBuffer, visibleOtherCount, current))
            _desiredBuffer.Add(entityId);

        // 距離は _desiredBuffer に入った分だけ tier 計算で読まれる。候補全件を入れると
        // 密集時に 1 ビューワーあたり数百件の無駄な辞書挿入になるため、選ばれた分だけ記録する。
        _sqrDistanceBuffer.Clear();
        for (int i = 0; i < _candidatesBuffer.Count; i++)
        {
            var candidate = _candidatesBuffer[i];
            if (_desiredBuffer.Contains(candidate.EntityId))
                _sqrDistanceBuffer[candidate.EntityId] = candidate.SqrDistance;
        }

        // 2. 近傍 NPC の追加（空間グリッド検索）
        AddDistanceOnlyCandidatesFromGrid(_npcGrid, viewerPos, current, enterDistance, _desiredBuffer, _sqrDistanceBuffer);

        // 3. 近傍ゴーストの追加（空間グリッド検索）
        AddCappedGhostCandidatesFromGrid(_ghostGrid, viewerPos, current, enterDistance, _desiredBuffer, _sqrDistanceBuffer);

        Dictionary<int, byte> tiers = GetVisibilityTiers(viewerSessionId);
        HashSet<int> pendingImmediateSend = GetPendingImmediateSend(viewerSessionId);

        _noLongerVisibleBuffer.Clear();
        foreach (int entityId in current)
        {
            if (!_desiredBuffer.Contains(entityId))
                _noLongerVisibleBuffer.Add(entityId);
        }

        for (int i = 0; i < _noLongerVisibleBuffer.Count; i++)
        {
            int entityId = _noLongerVisibleBuffer[i];
            RemoveVisibleEntity(viewerSessionId, current, entityId);
            tiers.Remove(entityId);
            pendingImmediateSend.Remove(entityId);
            SendTargetedPacket(viewerSessionId, new DespawnEntityPacket { EntityId = entityId });
        }

        foreach (int entityId in _desiredBuffer)
        {
            bool isNewlyVisible = !current.Contains(entityId);
            if (isNewlyVisible)
            {
                AddVisibleEntity(viewerSessionId, current, entityId);
                if (entityId != viewerEntityId)
                    pendingImmediateSend.Add(entityId);
            }

            tiers[entityId] = entityId == viewerEntityId
                ? TierNear
                : ComputeTier(_sqrDistanceBuffer.TryGetValue(entityId, out float sqrDistance) ? sqrDistance : 0f);

            if (!isNewlyVisible || entityId == viewerEntityId)
                continue;

            GameObject source = NetworkEntityManager.GetEntity(entityId);
            if (source != null)
            {
                string entityType = _npcEntities.TryGetValue(entityId, out string npcType)
                    ? npcType
                    : _ghostEntities.TryGetValue(entityId, out string ghostType)
                        ? ghostType
                        : PlayerPrefabKey;
                SendTargetedPacket(viewerSessionId, BuildSpawnPacket(entityId, source, false, entityType));
                if (_adminObjectStates.TryGetValue(entityId, out AdminObjectStatePacket state))
                    SendTargetedPacket(viewerSessionId, state);
                SendHealthSnapshot(viewerSessionId, entityId, source);
                if (source.TryGetComponent(out TrailGuardianEnemy guardian) &&
                    guardian.TryBuildTelegraphSnapshot(out GuardianTelegraphSnapshotPacket snapshot))
                {
                    SendTargetedPacket(viewerSessionId, snapshot);
                }
            }
        }
    }

    private void AddDistanceOnlyCandidatesFromGrid(
        SpatialGrid grid,
        Vector3 viewerPos,
        HashSet<int> current,
        float enterDistance,
        HashSet<int> desired,
        Dictionary<int, float> sqrDistanceByEntityId)
    {
        float maxAllowed = enterDistance + Mathf.Max(0f, visibilityHysteresis);
        _spatialQueryResultBuffer.Clear();
        grid.QueryRadius(viewerPos, maxAllowed, _spatialQueryResultBuffer);

        for (int i = 0; i < _spatialQueryResultBuffer.Count; i++)
        {
            int entityId = _spatialQueryResultBuffer[i];
            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity == null) continue;

            float sqrDistance = (viewerPos - entity.transform.position).sqrMagnitude;
            float allowedDistance = enterDistance +
                (current.Contains(entityId) ? Mathf.Max(0f, visibilityHysteresis) : 0f);

            if (sqrDistance > allowedDistance * allowedDistance)
                continue;

            desired.Add(entityId);
            sqrDistanceByEntityId[entityId] = sqrDistance;
        }
    }

    private void AddCappedGhostCandidatesFromGrid(
        SpatialGrid grid,
        Vector3 viewerPos,
        HashSet<int> current,
        float enterDistance,
        HashSet<int> desired,
        Dictionary<int, float> sqrDistanceByEntityId)
    {
        float maxAllowed = enterDistance + Mathf.Max(0f, visibilityHysteresis);
        _spatialQueryResultBuffer.Clear();
        grid.QueryRadius(viewerPos, maxAllowed, _spatialQueryResultBuffer);

        _ghostCandidatesBuffer.Clear();
        for (int i = 0; i < _spatialQueryResultBuffer.Count; i++)
        {
            int entityId = _spatialQueryResultBuffer[i];
            GameObject entity = NetworkEntityManager.GetEntity(entityId);
            if (entity == null) continue;

            float sqrDistance = (viewerPos - entity.transform.position).sqrMagnitude;
            float allowedDistance = enterDistance +
                (current.Contains(entityId) ? Mathf.Max(0f, visibilityHysteresis) : 0f);

            if (sqrDistance <= allowedDistance * allowedDistance)
                _ghostCandidatesBuffer.Add((entityId, sqrDistance, entity.transform.position));
        }

        int visibleGhostCount = Mathf.Min(maximumVisibleGhosts, _ghostCandidatesBuffer.Count);
        foreach (int entityId in _interestSelector.Select(_ghostCandidatesBuffer, visibleGhostCount, current))
        {
            desired.Add(entityId);
        }

        for (int i = 0; i < _ghostCandidatesBuffer.Count; i++)
        {
            var candidate = _ghostCandidatesBuffer[i];
            if (desired.Contains(candidate.EntityId))
                sqrDistanceByEntityId[candidate.EntityId] = candidate.SqrDistance;
        }
    }

    private Dictionary<int, byte> GetVisibilityTiers(string sessionId)
    {
        if (!_visibilityTiersBySession.TryGetValue(sessionId, out Dictionary<int, byte> tiers))
        {
            tiers = new Dictionary<int, byte>();
            _visibilityTiersBySession.Add(sessionId, tiers);
        }

        return tiers;
    }

    private HashSet<int> GetPendingImmediateSend(string sessionId)
    {
        if (!_pendingImmediateSendBySession.TryGetValue(sessionId, out HashSet<int> pending))
        {
            pending = new HashSet<int>();
            _pendingImmediateSendBySession.Add(sessionId, pending);
        }

        return pending;
    }

    /// <summary>
    /// 特定クライアントへゲームプレイパケットを届ける。
    /// Zone → Gateway（TargetedPacket / 制御チャンネル）→ Client（ゲームプレイチャンネル）の経路で届く。
    /// セッションが属する Gateway を _sessionGateways で解決するため、複数 Gateway に対応。
    /// </summary>
    private void SendAdminWorldSceneBinding(string sessionId)
    {
        Seamless.Admin.AdminWorldZoneSpecificationDto specification = null;
        AdminWorldRuntime runtime = GetComponent<AdminWorldRuntime>();
        if (runtime == null || !runtime.TryGetCurrentZoneSpecification(out specification))
        {
            AdminWorldSceneCatalog catalog = Resources.Load<AdminWorldSceneCatalog>(AdminWorldSceneCatalog.ResourcePath);
            if (catalog == null ||
                (!catalog.TryGet(gameObject.scene.name, _logicalZoneName, out specification) &&
                 !catalog.TryGetByLogicalZone(_logicalZoneName, out specification)))
                return;
        }
        if (string.IsNullOrWhiteSpace(specification.ClientScene))
            return;
        SendTargetedPacket(sessionId, new AdminWorldSceneBindingPacket
        {
            ZoneId = zoneIntId,
            ZoneName = _logicalZoneName,
            ClientScene = specification.ClientScene,
            BootLifecycleId = BootLifecycleId,
        });
    }

    public void SendTargetedPacket<T>(string sessionId, T packet) where T : class, new()
    {
        if (_prewarmedSessions.Contains(sessionId)) return;
        if (!_sessionGateways.TryGetValue(sessionId, out var gatewayPeer)) return;

        SendTargetedPayload(sessionId, gatewayPeer, SerializeGameplayPacket(packet));
    }

    /// <summary>
    /// 既に <see cref="SerializeGameplayPacket{T}"/> でシリアライズ済みのペイロードを、特定クライアントへそのまま届けます。
    /// PublishMovementUpdate のように同一パケットを多数のビューワーへ配る場合、宛先ごとの再シリアライズを避けるために使います。
    /// </summary>
    /// <param name="sessionId">配信先セッションの ID。</param>
    /// <param name="payload">事前にシリアライズ済みのペイロード。</param>
    public void SendTargetedPacket(string sessionId, byte[] payload)
    {
        if (_prewarmedSessions.Contains(sessionId)) return;
        if (!_sessionGateways.TryGetValue(sessionId, out var gatewayPeer)) return;

        SendTargetedPayload(sessionId, gatewayPeer, payload);
    }

    /// <summary>
    /// パケットを共有バッファへ 1 回だけシリアライズし、独立した byte[] としてコピーして返します。
    /// 同一パケットを複数セッションへ配信する際、宛先ごとの再シリアライズを避けるために使います。
    /// </summary>
    /// <param name="packet">シリアライズするパケット。</param>
    /// <remarks>
    /// **戻り値は次の呼び出しまでの間だけ有効な共有バッファです。** 送信へ渡し切るまでに
    /// 同じメソッドをもう一度呼ばないこと（呼ぶと先の宛先へ別のパケットが飛ぶ）。
    /// 呼び出し元はいずれも、受け取ったペイロードを配り終えてから次をシリアライズしています。
    /// </remarks>
    public byte[] SerializeGameplayPacket<T>(T packet) where T : class, new()
    {
        _innerWriter.Reset();
        _server.Processor.Write(_innerWriter, packet);

        // 動いたエンティティごとに毎フレーム呼ばれるので、ここで確保すると人数ぶんのゴミになる。
        // 長さが変わったときだけ取り直し、それ以外は同じ配列へ詰め替える。移動スナップショットは
        // 常に同じ長さなので、定常状態では 1 度も確保しない。
        if (_serializedPayloadBuffer.Length != _innerWriter.Length)
            _serializedPayloadBuffer = new byte[_innerWriter.Length];

        Buffer.BlockCopy(_innerWriter.Data, 0, _serializedPayloadBuffer, 0, _innerWriter.Length);
        return _serializedPayloadBuffer;
    }

    private void SendTargetedPayload(string sessionId, NetPeer gatewayPeer, byte[] payload)
    {
        if (_preReadyAdmissionPayloads.TryGetValue(sessionId, out List<byte[]> buffered))
        {
            int held = 0; foreach (byte[] value in buffered) held += value.Length;
            if (payload == null || buffered.Count >= MaximumAdmissionBufferedPackets || payload.Length > MaximumAdmissionBufferedBytes - held)
            {
                if (_pendingRemoteInitialJoins.TryGetValue(sessionId, out PendingRemoteInitialJoin pending))
                    _outboxAdmission?.Cancel(Cancel(pending.Packet, "AdmissionBufferOverflow"));
                return;
            }
            byte[] copy = new byte[payload.Length]; Buffer.BlockCopy(payload, 0, copy, 0, payload.Length); buffered.Add(copy);
            return;
        }
        ZoneServerMetrics.RecordGatewayEgress(payload.Length);

        // 宛先ごとに包みを作らず、1 個を詰め替えて使う。SendControlPacket は
        // その場で writer へ書き切ってから peer.Send へ渡すので、戻ってきた時点で中身は用済み。
        _reusableTargetedPacket.SessionId = sessionId;
        _reusableTargetedPacket.TransferSequence =
            _sessionTransferSequences.TryGetValue(sessionId, out int sequence) ? sequence : 0;
        _reusableTargetedPacket.Payload = payload;

        _server.SendControlPacket(gatewayPeer, _reusableTargetedPacket);
    }

    private void FlushAdmissionPayloads(string sessionId, NetPeer peer)
    {
        if (!_preReadyAdmissionPayloads.TryGetValue(sessionId, out List<byte[]> buffered)) return;
        _preReadyAdmissionPayloads.Remove(sessionId);
        foreach (byte[] payload in buffered) SendTargetedPayload(sessionId, peer, payload);
    }

    private static ZoneInitialAdmissionCancel2Packet Cancel(ClientJoin2Packet p, string reason) => new ZoneInitialAdmissionCancel2Packet
    {
        Reason = reason, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch,
        ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken,
        PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId,
    };
    private static bool Matches(ClientJoin2Packet p, ZoneInitialAdmissionResult2Packet r) => p != null && r != null && p.ProtocolVersion == r.ProtocolVersion && p.SessionId == r.SessionId && p.UserId == r.UserId && p.AuthSessionId == r.AuthSessionId &&
        p.SessionEpoch == r.SessionEpoch && p.ConsumerEpoch == r.ConsumerEpoch && p.ConsumerClaimId == r.ConsumerClaimId && p.GatewayInstanceId == r.GatewayInstanceId &&
        p.RoutingOwnerFencingToken == r.RoutingOwnerFencingToken && p.PlacementId == r.PlacementId && p.ZoneId == r.ZoneId && p.ZoneName == r.ZoneName && p.ZoneGeneration == r.ZoneGeneration && p.AdmissionAttemptId == r.AdmissionAttemptId && p.AdmissionPurpose == r.AdmissionPurpose && p.TransferId == r.TransferId;
    private static bool Matches(ClientJoin2Packet p, ZoneAdmissionCommitted2Packet r) => p != null && r != null && p.ProtocolVersion == r.ProtocolVersion && p.SessionId == r.SessionId && p.UserId == r.UserId && p.AuthSessionId == r.AuthSessionId &&
        p.SessionEpoch == r.SessionEpoch && p.ConsumerEpoch == r.ConsumerEpoch && p.ConsumerClaimId == r.ConsumerClaimId && p.GatewayInstanceId == r.GatewayInstanceId &&
        p.RoutingOwnerFencingToken == r.RoutingOwnerFencingToken && p.PlacementId == r.PlacementId && p.ZoneId == r.ZoneId && p.ZoneName == r.ZoneName && p.ZoneGeneration == r.ZoneGeneration && p.AdmissionAttemptId == r.AdmissionAttemptId && p.AdmissionPurpose == r.AdmissionPurpose && p.TransferId == r.TransferId;
    private static bool Matches(ClientJoin2Packet p, ZoneSourceRetire2Packet r) => p != null && r != null && p.ProtocolVersion == r.ProtocolVersion && p.SessionId == r.SessionId && p.UserId == r.UserId && p.AuthSessionId == r.AuthSessionId &&
        p.SessionEpoch == r.SessionEpoch && p.ConsumerEpoch == r.ConsumerEpoch && p.ConsumerClaimId == r.ConsumerClaimId && p.GatewayInstanceId == r.GatewayInstanceId &&
        p.RoutingOwnerFencingToken == r.RoutingOwnerFencingToken && p.PlacementId == r.PlacementId && p.ZoneId == r.ZoneId && p.ZoneName == r.ZoneName && p.ZoneGeneration == r.ZoneGeneration && p.AdmissionAttemptId == r.AdmissionAttemptId && p.AdmissionPurpose == r.AdmissionPurpose && p.TransferId == r.TransferId;
    private static bool Matches(ClientJoin2Packet p, ClientJoin2Packet q) => p != null && q != null && p.ProtocolVersion == q.ProtocolVersion && p.SessionId == q.SessionId && p.UserId == q.UserId && p.AuthSessionId == q.AuthSessionId &&
        p.SessionEpoch == q.SessionEpoch && p.ConsumerEpoch == q.ConsumerEpoch && p.ConsumerClaimId == q.ConsumerClaimId && p.GatewayInstanceId == q.GatewayInstanceId &&
        p.RoutingOwnerFencingToken == q.RoutingOwnerFencingToken && p.PlacementId == q.PlacementId && p.ZoneId == q.ZoneId && p.ZoneName == q.ZoneName && p.ZoneGeneration == q.ZoneGeneration &&
        p.AdmissionAttemptId == q.AdmissionAttemptId && p.AdmissionPurpose == q.AdmissionPurpose && p.TransferId == q.TransferId && p.SpawnX == q.SpawnX && p.SpawnY == q.SpawnY && p.SpawnZ == q.SpawnZ &&
        p.VelocityX == q.VelocityX && p.VelocityY == q.VelocityY && p.VelocityZ == q.VelocityZ && p.CurrentHealth == q.CurrentHealth && p.MaxHealth == q.MaxHealth && p.Attack == q.Attack;
    private static bool Matches(ClientJoin2Packet p, ZoneTransferAdmissionTuple q) => p != null && q != null && p.ProtocolVersion == q.ProtocolVersion && p.SessionId == q.SessionId && p.UserId == q.UserId && p.AuthSessionId == q.AuthSessionId &&
        p.SessionEpoch == q.SessionEpoch && p.ConsumerEpoch == q.ConsumerEpoch && p.ConsumerClaimId == q.ConsumerClaimId && p.GatewayInstanceId == q.GatewayInstanceId &&
        p.RoutingOwnerFencingToken == q.RoutingOwnerFencingToken && p.PlacementId == q.PlacementId && p.ZoneId == q.ZoneId && p.ZoneName == q.ZoneName && p.ZoneGeneration == q.ZoneGeneration &&
        p.AdmissionAttemptId == q.AdmissionAttemptId && p.AdmissionPurpose == q.AdmissionPurpose && p.TransferId == q.TransferId;
    private static bool Matches(ClientJoin2Packet p, ZoneInitialAdmissionCancel2Packet c) => p != null && c != null && p.ProtocolVersion == c.ProtocolVersion && p.SessionId == c.SessionId && p.UserId == c.UserId && p.AuthSessionId == c.AuthSessionId &&
        p.SessionEpoch == c.SessionEpoch && p.ConsumerEpoch == c.ConsumerEpoch && p.ConsumerClaimId == c.ConsumerClaimId && p.GatewayInstanceId == c.GatewayInstanceId &&
        p.RoutingOwnerFencingToken == c.RoutingOwnerFencingToken && p.PlacementId == c.PlacementId && p.ZoneId == c.ZoneId && p.ZoneName == c.ZoneName && p.ZoneGeneration == c.ZoneGeneration && p.AdmissionAttemptId == c.AdmissionAttemptId && p.AdmissionPurpose == c.AdmissionPurpose && p.TransferId == c.TransferId;
    private static bool Matches(ZoneTransferAdmissionTuple p, ZoneInitialAdmissionCancel2Packet c) => p != null && c != null && p.ProtocolVersion == c.ProtocolVersion && p.SessionId == c.SessionId && p.UserId == c.UserId && p.AuthSessionId == c.AuthSessionId &&
        p.SessionEpoch == c.SessionEpoch && p.ConsumerEpoch == c.ConsumerEpoch && p.ConsumerClaimId == c.ConsumerClaimId && p.GatewayInstanceId == c.GatewayInstanceId &&
        p.RoutingOwnerFencingToken == c.RoutingOwnerFencingToken && p.PlacementId == c.PlacementId && p.ZoneId == c.ZoneId && p.ZoneName == c.ZoneName && p.ZoneGeneration == c.ZoneGeneration && p.AdmissionAttemptId == c.AdmissionAttemptId && p.AdmissionPurpose == c.AdmissionPurpose && p.TransferId == c.TransferId;
    private static ZoneInitialAdmissionResult2Packet CopyInitialAdmissionResult(ZoneInitialAdmissionResult2Packet p) => new ZoneInitialAdmissionResult2Packet
    {
        ProtocolVersion = p.ProtocolVersion, Outcome = p.Outcome, Reason = p.Reason, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId,
        SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch, ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId,
        RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId, ZoneId = p.ZoneId, ZoneName = p.ZoneName,
        ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose, TransferId = p.TransferId,
    };
    private static bool MatchesSourceRetire(ZoneSourceRetire2Packet request, ZoneSourceRetire2Packet other) => request != null && other != null &&
        request.ProtocolVersion == other.ProtocolVersion && request.SessionId == other.SessionId && request.UserId == other.UserId && request.AuthSessionId == other.AuthSessionId && request.SessionEpoch == other.SessionEpoch &&
        request.ConsumerEpoch == other.ConsumerEpoch && request.ConsumerClaimId == other.ConsumerClaimId && request.GatewayInstanceId == other.GatewayInstanceId && request.RoutingOwnerFencingToken == other.RoutingOwnerFencingToken &&
        request.PlacementId == other.PlacementId && request.ZoneId == other.ZoneId && request.ZoneName == other.ZoneName && request.ZoneGeneration == other.ZoneGeneration && request.AdmissionAttemptId == other.AdmissionAttemptId &&
        request.AdmissionPurpose == other.AdmissionPurpose && request.TransferId == other.TransferId && request.RetirementId == other.RetirementId && request.RetirementReason == other.RetirementReason && request.FinalEventSequence == other.FinalEventSequence;
    private static bool MatchesSourceRetire(ZoneSourceRetire2Packet request, ZoneSourceRetireReceipt2Packet receipt) => request != null && receipt != null &&
        request.ProtocolVersion == receipt.ProtocolVersion && request.SessionId == receipt.SessionId && request.UserId == receipt.UserId && request.AuthSessionId == receipt.AuthSessionId && request.SessionEpoch == receipt.SessionEpoch &&
        request.ConsumerEpoch == receipt.ConsumerEpoch && request.ConsumerClaimId == receipt.ConsumerClaimId && request.GatewayInstanceId == receipt.GatewayInstanceId && request.RoutingOwnerFencingToken == receipt.RoutingOwnerFencingToken &&
        request.PlacementId == receipt.PlacementId && request.ZoneId == receipt.ZoneId && request.ZoneName == receipt.ZoneName && request.ZoneGeneration == receipt.ZoneGeneration && receipt.AdmissionAttemptId == request.AdmissionAttemptId &&
        request.AdmissionPurpose == receipt.AdmissionPurpose && request.TransferId == receipt.TransferId && request.RetirementId == receipt.RetirementId && request.RetirementReason == receipt.RetirementReason && request.FinalEventSequence == receipt.FinalEventSequence;
    private static bool MatchesNormalClose(ZoneNormalCloseBegin2Packet begin, ZoneNormalCloseBegin2Packet other) => begin != null && other != null &&
        begin.ProtocolVersion == other.ProtocolVersion && begin.SessionId == other.SessionId && begin.UserId == other.UserId && begin.AuthSessionId == other.AuthSessionId && begin.SessionEpoch == other.SessionEpoch && begin.ConsumerEpoch == other.ConsumerEpoch && begin.ConsumerClaimId == other.ConsumerClaimId && begin.GatewayInstanceId == other.GatewayInstanceId && begin.RoutingOwnerFencingToken == other.RoutingOwnerFencingToken && begin.PlacementId == other.PlacementId && begin.ZoneId == other.ZoneId && begin.ZoneName == other.ZoneName && begin.ZoneGeneration == other.ZoneGeneration && begin.AdmissionAttemptId == other.AdmissionAttemptId && begin.AdmissionPurpose == other.AdmissionPurpose && begin.TransferId == other.TransferId && begin.RetirementId == other.RetirementId;
    private static bool MatchesNormalClose(ZoneNormalCloseBegin2Packet begin, ZoneNormalCloseReady2Packet ready) => begin != null && ready != null &&
        begin.ProtocolVersion == ready.ProtocolVersion && begin.SessionId == ready.SessionId && begin.UserId == ready.UserId && begin.AuthSessionId == ready.AuthSessionId && begin.SessionEpoch == ready.SessionEpoch && begin.ConsumerEpoch == ready.ConsumerEpoch && begin.ConsumerClaimId == ready.ConsumerClaimId && begin.GatewayInstanceId == ready.GatewayInstanceId && begin.RoutingOwnerFencingToken == ready.RoutingOwnerFencingToken && begin.PlacementId == ready.PlacementId && begin.ZoneId == ready.ZoneId && begin.ZoneName == ready.ZoneName && begin.ZoneGeneration == ready.ZoneGeneration && begin.AdmissionAttemptId == ready.AdmissionAttemptId && begin.AdmissionPurpose == ready.AdmissionPurpose && begin.TransferId == ready.TransferId && begin.RetirementId == ready.RetirementId;
    private static ZoneNormalCloseBegin2Packet CopyNormalCloseBegin(ZoneNormalCloseBegin2Packet p) => new ZoneNormalCloseBegin2Packet
    {
        ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId
    };
    private static ZoneNormalCloseReady2Packet CopyNormalCloseReady(ZoneNormalCloseReady2Packet p) => new ZoneNormalCloseReady2Packet
    {
        ProtocolVersion=p.ProtocolVersion, SessionId=p.SessionId, UserId=p.UserId, AuthSessionId=p.AuthSessionId, SessionEpoch=p.SessionEpoch, ConsumerEpoch=p.ConsumerEpoch, ConsumerClaimId=p.ConsumerClaimId, GatewayInstanceId=p.GatewayInstanceId, RoutingOwnerFencingToken=p.RoutingOwnerFencingToken, PlacementId=p.PlacementId, ZoneId=p.ZoneId, ZoneName=p.ZoneName, ZoneGeneration=p.ZoneGeneration, AdmissionAttemptId=p.AdmissionAttemptId, AdmissionPurpose=p.AdmissionPurpose, TransferId=p.TransferId, RetirementId=p.RetirementId, FinalEventSequence=p.FinalEventSequence
    };
    private static ZoneSourceRetire2Packet CopySourceRetireRequest(ZoneSourceRetire2Packet p) => new ZoneSourceRetire2Packet
    {
        ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch,
        ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId,
        ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose,
        TransferId = p.TransferId, RetirementId = p.RetirementId, RetirementReason = p.RetirementReason, FinalEventSequence = p.FinalEventSequence,
    };
    private static ZoneSourceRetire2Packet CopySourceRetireRequest(ZoneSourceRetireReceipt2Packet p) => new ZoneSourceRetire2Packet
    {
        ProtocolVersion = p.ProtocolVersion, SessionId = p.SessionId, UserId = p.UserId, AuthSessionId = p.AuthSessionId, SessionEpoch = p.SessionEpoch, ConsumerEpoch = p.ConsumerEpoch,
        ConsumerClaimId = p.ConsumerClaimId, GatewayInstanceId = p.GatewayInstanceId, RoutingOwnerFencingToken = p.RoutingOwnerFencingToken, PlacementId = p.PlacementId,
        ZoneId = p.ZoneId, ZoneName = p.ZoneName, ZoneGeneration = p.ZoneGeneration, AdmissionAttemptId = p.AdmissionAttemptId, AdmissionPurpose = p.AdmissionPurpose,
        TransferId = p.TransferId, RetirementId = p.RetirementId, RetirementReason = p.RetirementReason, FinalEventSequence = p.FinalEventSequence,
    };

    private void SendTargetedMovementSnapshot(string sessionId, byte[] payload)
    {
        if (_prewarmedSessions.Contains(sessionId)) return;
        if (!_sessionGateways.TryGetValue(sessionId, out NetPeer gatewayPeer)) return;

        ZoneServerMetrics.RecordGatewayEgress(payload.Length);

        // ここは 1 フレームに「動いたエンティティ数 × それを見ている人数」回まわる。340 人の実測で
        // 毎フレーム 1 万回を超え、そのぶん包みを作るだけで GC が毎フレーム 1 回以上走っていた。
        // 送信は同期なので、1 個を詰め替えて使い回す。
        _reusableMovementSnapshotPacket.SessionId = sessionId;
        _reusableMovementSnapshotPacket.TransferSequence =
            _sessionTransferSequences.TryGetValue(sessionId, out int sequence) ? sequence : 0;
        uint snapshotSequence = _targetedMovementSnapshotSequences.TryGetValue(sessionId, out uint previous)
            ? unchecked(previous + 1u)
            : 1u;
        _targetedMovementSnapshotSequences[sessionId] = snapshotSequence;
        _reusableMovementSnapshotPacket.SnapshotSequence = snapshotSequence;
        _reusableMovementSnapshotPacket.Payload = payload;

        _server.SendMovementSnapshotPacket(gatewayPeer, _reusableMovementSnapshotPacket);
    }

    /// <summary>
    /// ZoneManager の払い出し ID、公開名、共有シークレットを現在の Gateway 接続へ通知します。
    /// </summary>
    /// <param name="peer">通信相手の peer。</param>
    private void SendZoneRegisterPacket(NetPeer peer)
    {
        // One connection carries at most one registration request. A different Registrar tuple never
        // reuses the connection; SyncLifecycleRecoveryRegistration disconnects it instead.
        if (_frozenRegistrations.ContainsKey(peer)) return;
        ServerZoneCoordinateOrigin coordinateOrigin = FindCoordinateOriginForThisScene();
        if (coordinateOrigin != null && !coordinateOrigin.IsReady)
        {
            Debug.LogError("[GatewayConnector] Zone coordinate frame initialization failed; registration is refused.");
            peer.Disconnect();
            return;
        }

        var frozen = new FrozenZoneRegistration
        {
            ZoneManagerId = _registrar != null ? _registrar.ZoneId ?? string.Empty : string.Empty,
            ZoneName = _registrar != null ? _registrar.ZoneName ?? string.Empty : string.Empty,
            ZoneGeneration = _registrar != null ? _registrar.ZoneGeneration : 0,
            ZoneIntId = zoneIntId,
            BootLifecycleId = BootLifecycleId,
            IsAdventureMode = IsAdventureRegistrationMode(),
            CoordinateProtocolVersion = ZoneCoordinateFrame.CurrentProtocolVersion,
            OriginX = coordinateOrigin?.OriginX ?? 0d,
            OriginY = coordinateOrigin?.OriginY ?? 0d,
            OriginZ = coordinateOrigin?.OriginZ ?? 0d,
        };
        _frozenRegistrations.Add(peer, frozen);
        _server.SendControlPacket(peer, new ZoneRegister4Packet
        {
            ProtocolVersion = 4,
            ServerSecret  = serverSecret,
            ZoneName      = frozen.ZoneName,
            ZoneId        = frozen.ZoneIntId,
            ZoneManagerId = frozen.ZoneManagerId,
            ZoneGeneration = frozen.ZoneGeneration,
            BootLifecycleId = frozen.BootLifecycleId,
            IsAdventureMode = frozen.IsAdventureMode,
            CoordinateProtocolVersion = frozen.CoordinateProtocolVersion,
            OriginX = frozen.OriginX,
            OriginY = frozen.OriginY,
            OriginZ = frozen.OriginZ,
        });
    }

    private bool RegistrarMatches(FrozenZoneRegistration frozen)
    {
        if (frozen == null ||
            frozen.ZoneManagerId != (_registrar != null ? _registrar.ZoneId ?? string.Empty : string.Empty) ||
            frozen.ZoneName != (_registrar != null ? _registrar.ZoneName ?? string.Empty : string.Empty) ||
            frozen.ZoneGeneration != (_registrar != null ? _registrar.ZoneGeneration : 0) ||
            frozen.ZoneIntId != zoneIntId || frozen.BootLifecycleId != BootLifecycleId ||
            frozen.IsAdventureMode != IsAdventureRegistrationMode()) return false;

        ServerZoneCoordinateOrigin coordinateOrigin = FindCoordinateOriginForThisScene();
        return (coordinateOrigin == null || coordinateOrigin.IsReady) &&
            frozen.CoordinateProtocolVersion == ZoneCoordinateFrame.CurrentProtocolVersion &&
            frozen.OriginX == (coordinateOrigin?.OriginX ?? 0d) &&
            frozen.OriginY == (coordinateOrigin?.OriginY ?? 0d) &&
            frozen.OriginZ == (coordinateOrigin?.OriginZ ?? 0d);
    }

    private ServerZoneCoordinateOrigin FindCoordinateOriginForThisScene()
    {
        Scene connectorScene = gameObject.scene;
        if (!connectorScene.IsValid() || !connectorScene.isLoaded)
            return null;
        foreach (GameObject root in connectorScene.GetRootGameObjects())
            foreach (ServerZoneCoordinateOrigin origin in root.GetComponentsInChildren<ServerZoneCoordinateOrigin>(true))
                if (origin != null)
                    return origin;
        return null;
    }

    private bool IsAdventureRegistrationMode()
    {
        AdventureWorldLayout layout = adventureWorldLayout;
        if (layout == null)
        {
            AdventureTrailNodeMarker marker = FindFirstObjectByType<AdventureTrailNodeMarker>();
            layout = marker != null ? marker.Layout : null;
        }
        return layout != null && layout.TryGetZone(zoneIntId, out AdventureWorldLayout.ZoneDefinition zone) &&
            string.Equals(zone.ZoneName, _logicalZoneName, StringComparison.Ordinal);
    }

    /// <summary>
    /// A registration Ack authorizes lifecycle recovery transport only for the exact frozen request on a still
    /// current peer with a valid stable lineage. Legacy registrations without a ZoneManager identity stay ordinary.
    /// </summary>
    private void BindLifecycleRecoveryPeer(ZoneRegisterAckPacket packet, NetPeer peer)
    {
        if (_lifecycleRecovery == null || !IsCurrentOutboxPeer(peer) ||
            !_frozenRegistrations.TryGetValue(peer, out FrozenZoneRegistration frozen) || frozen.Bound ||
            frozen.ZoneIntId != packet.ZoneId || !RegistrarMatches(frozen) ||
            string.IsNullOrEmpty(frozen.ZoneManagerId) || frozen.ZoneGeneration <= 0) return;
        frozen.Bound = true;
        _lifecycleRecovery.BindPeer(peer);
    }

    /// <summary>
    /// Publishes the Registrar lineage to the recovery coordinator and disconnects any connection whose frozen
    /// registration no longer equals the current Registrar tuple, revoking its recovery capability first.
    /// </summary>
    private void SyncLifecycleRecoveryRegistration()
    {
        if (_lifecycleRecovery == null) return;
        _lifecycleRecovery.UpdateRegistration(_registrar != null ? _registrar.ZoneId : null,
            _registrar != null ? _registrar.ZoneName : null, _registrar != null ? _registrar.ZoneGeneration : 0);
        List<NetPeer> stale = null;
        foreach (KeyValuePair<NetPeer, FrozenZoneRegistration> pair in _frozenRegistrations)
            if (!RegistrarMatches(pair.Value)) (stale ??= new List<NetPeer>()).Add(pair.Key);
        if (stale == null) return;
        foreach (NetPeer peer in stale)
        {
            _lifecycleRecovery.UnbindPeer(peer);
            _frozenRegistrations.Remove(peer);
            try { peer.Disconnect(); } catch { }
        }
    }

    private void PumpLifecycleRecoveryOutbound()
    {
        if (_lifecycleRecovery == null) return;
        while (_lifecycleRecovery.TryDequeueOutbound(out object target, out LifecycleRecoveryWireBody packet))
        {
            if (!(target is NetPeer peer) || !IsCurrentOutboxPeer(peer)) continue;
            try
            {
                if (peer.GetPacketsCountInReliableQueue(NetworkManagerBase.ControlChannel, true) >= 64) continue;
                switch (packet)
                {
                    case ZoneLifecycleRecoveryBootstrapHello2Packet hello: _server.SendControlPacket(peer, hello); break;
                    case ZoneLifecycleRecoveryOffer2Packet offer: _server.SendControlPacket(peer, offer); break;
                    case ZoneLifecycleClaimRecoveryOffer2Packet claimOffer: _server.SendControlPacket(peer, claimOffer); break;
                    case ZoneLifecycleRecoveryCheckpointRequest2Packet checkpoint: _server.SendControlPacket(peer, checkpoint); break;
                    case ZoneLifecycleRecoveredEventOffer2Packet eventOffer: _server.SendControlPacket(peer, eventOffer); break;
                }
            }
            catch { }
        }
    }

    private void OnLifecycleRecoveryOwnerBindingReply2(ZoneLifecycleRecoveryOwnerBindingReply2Packet packet, NetPeer peer)
    {
        if (_lifecycleRecovery == null || !IsCurrentOutboxPeer(peer)) return;
        _lifecycleRecovery.OnOwnerBindingReply(peer, packet);
    }

    private void OnLifecycleRecoveryClaimAck2(LifecycleRecoveryClaimAckBody packet, NetPeer peer, LifecycleRecoveryWirePacketKind kind)
    {
        if (_lifecycleRecovery == null || !IsCurrentOutboxPeer(peer)) return;
        _lifecycleRecovery.OnClaimAck(peer, packet, kind);
    }

    private void OnLifecycleRecoveryCommand2(LifecycleRecoveryLifecycleCommandBody packet, NetPeer peer, LifecycleRecoveryWirePacketKind kind)
    {
        if (_lifecycleRecovery == null || !IsCurrentOutboxPeer(peer)) return;
        _lifecycleRecovery.OnLifecycleCommand(peer, packet, kind);
    }

    /// <summary>
    /// 登録済み GameObject の現在座標と所有フラグから、クライアントへ配布する生成通知を組み立てます。
    /// </summary>
    /// <param name="id">対象を識別する ID。</param>
    /// <param name="obj">処理対象のゲームオブジェクト。</param>
    /// <param name="isOwner">所有エンティティとして扱う場合は <c>true</c>。</param>
    /// <param name="entityType">Addressables のプレハブキー。</param>
    /// <returns>処理結果。</returns>
    private static SpawnEntityPacket BuildSpawnPacket(int id, GameObject obj, bool isOwner, string entityType)
    {
        Vector3 pos = obj.transform.position;
        return new SpawnEntityPacket
        {
            EntityId   = id,
            EntityType = entityType,
            X          = pos.x,
            Y          = pos.y,
            Z          = pos.z,
            IsOwner    = isOwner,
        };
    }
}
