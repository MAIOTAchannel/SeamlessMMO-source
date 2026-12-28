using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using GatewayServer.ZoneManager.V1;
using LiteNetLib;
using Seamless.Gameplay;
using Seamless.LifecycleRecovery;
using Seamless.Networking;
using Seamless.Progression;
using Seamless.ZoneTransfer;
using LiteNetLib.Utils;
using Prometheus;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;

namespace GatewayServer
{
    /// <summary>
    /// クライアントとゾーンサーバー間のゲームプレイパケットを中継し、型付きの制御パケットを処理します。
    /// </summary>
    internal partial class GateWayServer
    {
        // コンテナ運用（Docker / Kubernetes）では環境変数で上書きできるようにする。
        private static readonly int Port =
            int.TryParse(Environment.GetEnvironmentVariable("GATEWAY_UDP_PORT"), out var p) ? p : 9050;

        // ゾーンサーバーとの通信は、クライアント用とは別の UDP ソケットで行う
        // （docs/system-gap-analysis.md 3.1: クライアント用接続口と Zone 用接続口を分離する）。
        // 公開するのはクライアント用ポートだけで、こちらはクラスタ内部だけに開ける。
        private static readonly int ZonePort =
            int.TryParse(Environment.GetEnvironmentVariable("GATEWAY_ZONE_UDP_PORT"), out var zp) ? zp : Port + 1;
        private const int MaxConnections = 9999;

        private static int RequiredPositiveEnvironment(string name)
        {
            string value = Environment.GetEnvironmentVariable(name) ?? string.Empty;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
                throw new InvalidOperationException($"{name} must be a positive integer.");
            return parsed;
        }

        /// <summary>
        /// <c>GATEWAY_PROGRESS_QUEUE_TIMEOUT_SECONDS</c>（1〜30、未設定で既定 1 秒）を解決します。
        /// remote 配備で Progress 応答が低速なストレージ上にある場合の、coordinator 待ち上限の調整用。
        /// 未設定・空は既定値のまま。不正値は起動失敗（exit 78）に倒す。
        /// この変数が効くのは、利用者ごとの待ちだけ。Progress への同時数の枠の待ちは、別の変数
        /// （<see cref="NormalProgressClientTimeouts.ClientQueueTimeoutVariable"/>）で設定する。読み方と範囲は同じ。
        /// </summary>
        private static RemoteProgressCoordinatorOptions ReadRemoteProgressCoordinatorOptions() =>
            new(QueueTimeout: NormalProgressClientTimeouts.ReadSeconds(
                Environment.GetEnvironmentVariable, NormalProgressClientTimeouts.CoordinatorQueueTimeoutVariable));

        // 認証・サーバー間シークレットの設定（docs/system-gap-analysis.md 3.1）。
        // 既定値は開発用で、Development 以外の環境では GatewaySecurityOptions が起動を拒否する。
        // 参照は Main で初期化するまで遅延させ、設定不備を Main の try/catch で扱えるようにする。
        private static GatewaySecurityOptions _security = null!;
        private static string ConnectionKey => _security.ConnectionKey;
        private static readonly string ZoneManagerAddress =
            Environment.GetEnvironmentVariable("ZONEMANAGER_ADDRESS") ?? "http://localhost:7060";
        private const int InitialZoneId = 1;
        private static string InitialZoneName = "Zone_Default";
        private static readonly TimeSpan TransferReadyTimeout = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan RetiringZoneGrace = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan RecoveryZoneQueryDeadline = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan ZoneBindingAcknowledgementTimeout = TimeSpan.FromSeconds(5);
        private const int MaxPendingZoneBindingPayloadCount = 128;
        private const int MaxPendingZoneBindingPayloadBytes = 1024 * 1024;
        private static readonly byte[] GatewayOnlyZoneBindingTypeHeader = CreatePacketTypeHeader<NetworkPackets.Zone.ZoneTransferredPacket>();
        private static readonly byte[] ZoneBindingAcknowledgementTypeHeader = CreatePacketTypeHeader<NetworkPackets.Zone.ZoneBindingAcknowledgedPacket>();

        /// <summary>復帰以外の GetZone に付ける期限。これを過ぎたら失敗として扱い、待たせ続けない。</summary>
        // ZoneManager can take several seconds to warm its serialized route after a restart.
        // Keep placement and topology queries within the same bounded 12-second budget.
        private static readonly TimeSpan ZoneQueryDeadline = TimeSpan.FromSeconds(12);
        // メインループの待ち方（docs/performance-todo_20260903.md §1.1 の 5）。
        // 以前は 1 周ごとに Thread.Sleep(15) で、実処理 0.12ms に対し周回間隔 21.7ms、
        // つまりループの 99.4% が待機だった。中継はポーリングでしか進まないので、
        // この待ち時間はそのまま relay RTT に乗る（往路・復路で 2 回）。
        // 受信の取り込みは短い周期で回し、掃除とゲージ更新は従来どおりの間隔で行う。
        private static readonly int LoopSleepMs =
            int.TryParse(Environment.GetEnvironmentVariable("GATEWAY_LOOP_SLEEP_MS"), out int sleepMs) && sleepMs >= 0
                ? sleepMs
                : 1;

        /// <summary>掃除とゲージ更新の間隔。毎周やると 1 セッションあたりの走査が周回数だけ増える。</summary>
        private static readonly TimeSpan HousekeepingInterval = TimeSpan.FromMilliseconds(15);
        private static readonly TimeSpan GhostTopologyInterval = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan GhostUpdateFlushBudget = TimeSpan.FromMilliseconds(10);
        private static readonly TimeSpan GhostTopologyRefreshInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan RemoteInvalidationPollInterval = TimeSpan.FromSeconds(2);
        // An idle targeted-forward drain performs several synchronous Redis stream reads. Keep the
        // 1ms transport loop responsive, but do not repeat those empty reads on every iteration.
        private static readonly TimeSpan TargetedForwardIdlePollInterval = TimeSpan.FromMilliseconds(20);
        private const int TargetedForwardDrainBatchSize = 128;
        private static DateTime _nextGhostTopologyUtc = DateTime.MinValue;
        private static DateTime _nextGhostTopologyRefreshUtc = DateTime.MinValue;
        private static DateTime _nextTargetedForwardPollUtc = DateTime.MinValue;
        private static Task<RuntimeZoneTopologyReply>? _ghostTopologyRefreshTask;

        // LiteNetLib の logic thread は UpdateTime（既定 15ms）ごとにしか送信を流さない。
        // 中継は「受け取ってすぐ送る」だけの処理なのに、往路・復路それぞれでこの周期を待つため
        // relay RTT の大半がここで積み上がる。実際に送った周だけ TriggerUpdate で即座に流す
        // （UpdateTime を下げると送信の無い間も logic thread が全 peer を回すので、そちらは採らない）。
        private static bool _clientFlushPending;
        private static bool _zoneFlushPending;

        /// <summary>
        /// 進行保存の完了待ち中に 1 セッションぶん溜めてよい制御パケットの上限。
        /// これを超えた分は捨てる（クライアント由来のメモリ増加を止めるため）。
        /// </summary>
        private const int MaxPendingControlPacketsPerSession = 64;

        private static readonly TimeSpan RecoveryAttemptTimeout = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan RecoveryFailedZoneExclusion = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan RecoveryMaxRetryDelay = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan RecoveryOverallTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan RecoveryDisconnectDelay = TimeSpan.FromMilliseconds(250);

        // クエストカタログ（docs/quest-system-spec.md 5.1）。読み込みに失敗した場合は
        // クエスト機能だけを無効化し、中継や転送には影響させない。
        private static readonly string QuestCatalogPath =
            Environment.GetEnvironmentVariable("QUEST_CATALOG_PATH") ?? QuestCatalog.DefaultFileName;
        private static QuestCatalog CurrentQuestCatalog = QuestCatalog.Empty;
        private static QuestService QuestProgress = new(QuestCatalog.Empty);

        // アイテムカタログ（docs/item-inventory-system-spec.md 4.1）。読み込みに失敗した場合は
        // インベントリ機能だけを無効化し、中継や転送には影響させない。
        private static readonly string ItemCatalogPath =
            Environment.GetEnvironmentVariable("ITEM_CATALOG_PATH") ?? ItemCatalog.DefaultFileName;
        private static ItemCatalog CurrentItemCatalog = ItemCatalog.Empty;
        private static InventoryService Inventories = new(ItemCatalog.Empty);
        private static readonly CompendiumService Compendium = new();
        private static readonly GatherService Gatherer = new();

        // ステータス（docs/status-system-spec.md）。経験値・レベルはアカウント単位で永続する。
        private static readonly StatusService Statuses = new();

        // スキルカタログ（docs/skill-system-spec.md 4 章）。解放判定とクールダウンはサーバー権威。
        private static readonly string SkillCatalogPath =
            Environment.GetEnvironmentVariable("SKILL_CATALOG_PATH") ?? SkillCatalog.DefaultFileName;
        private static SkillCatalog CurrentSkillCatalog = SkillCatalog.Empty;
        private static SkillService Skills = new(SkillCatalog.Empty);
        private static SkillExecutionCoordinator SkillExecutions = new(Skills);

        // パーティ編成（docs/party-system-spec.md）。ゾーンをまたぐ関係なので Gateway が持つ。
        // 実体は composition root（GatewayComposition）が作る。ここで new し直すと
        // 「注入口はあるのに本番は既定固定」という #29 の指摘に戻る。
        private static PartyService Parties => _composition.Parties;

        /// <summary>ゾーンから報告された現在 HP / MP。パーティ配信で読む。</summary>
        private static readonly PlayerVitalsService Vitals = new();

        // ギルド（docs/guild-system-spec.md）。ゾーンも接続もまたぐ恒久的な所属。
        private static GuildService Guilds => _composition.Guilds;

        // 進行データの永続化（docs/system-gap-analysis.md 4.5）。
        // 既定は実行ディレクトリ相対の progress.db。PROGRESS_PERSISTENCE=off で無効化できる
        // （その場合は従来どおりプロセス再起動で進行が消える）。
        // 保存先の選択（SQLite / 共有 PostgreSQL）は ProgressStoreOptions が一手に読む（#29-5）。
        // 静的初期化子で読まないのは、設定不備の例外が TypeInitializationException に包まれて
        // 「何が悪いのか読めない起動失敗」になるため。読むのは InitializeProgressPersistence。
        private static void QueuePendingGuildInvite(GuildRealtimeEnvelope envelope)
        {
            var key = (envelope.UserId, envelope.Revision);
            if (_pendingGuildInviteCount >= MaxPendingGuildInvites || !PendingGuildInviteKeys.Add(key)) return;
            if (!PendingGuildInvites.TryGetValue(envelope.GuildId, out Queue<GuildRealtimeEnvelope>? queue))
            {
                queue = new Queue<GuildRealtimeEnvelope>();
                PendingGuildInvites[envelope.GuildId] = queue;
            }
            queue.Enqueue(envelope);
            _pendingGuildInviteCount++;
        }


        // チャット（docs/chat-system-spec.md）。宛先はゾーンとパーティ編成から Gateway が決める。
        // 連投制限のストア（IChatRateLimitStore）も composition root で差し替える。
        private static ChatService Chat => _composition.Chat;
        private static readonly TimeSpan PartyInviteSweepInterval = TimeSpan.FromSeconds(5);
        private static DateTime _nextPartyInviteSweepUtc = DateTime.MinValue;

        private static readonly NetDataWriter Writer = new();
        private static readonly NetPacketProcessor ControlProcessor = new();
        private static readonly NetPacketProcessor ZoneEventProcessor = new();
        private static readonly PeerManager PeerManager = new();
        // NetPeer をキーにする表はすべて PeerReferenceComparer を使う。既定の比較子は
        // アドレス由来のハッシュを返すため、NAT リバインドで引けなくなる。
        private static readonly Dictionary<NetPeer, GatewaySession> SessionsByClient = new(PeerReferenceComparer.Instance);
        /// <summary>
        /// SessionId → セッション。将来 Redis 等へ移せるようインターフェース越しに触る。
        /// NetPeer 索引（<see cref="SessionsByClient"/>）はプロセス内の接続オブジェクトが
        /// キーなので、こちらには含まれない。
        /// </summary>
        private static ISessionDirectory Sessions => _composition.Sessions;

        /// <summary>
        /// SessionId → 所有 Gateway / ゾーン / リース（#29）。<see cref="Sessions"/> とは別にしてある。
        /// あちらは NetPeer を抱えた <see cref="GatewaySession"/> を配る索引でプロセス外へ出せないが、
        /// こちらは共有ストアへそのまま置ける値だけを扱う。単一 Gateway では所有者が常に自分なので、
        /// 従来どおり「ローカルに居れば処理、居なければ捨てる」に退化する。
        /// </summary>
        private static ISessionOwnershipStore SessionOwners => _composition.SessionOwners;
        private static GatewayGhostTopologyCoordinator? GhostTopology => _composition.GhostTopology;

        /// <summary>
        /// 差し替え可能な部品一式（#29-2）。**何をどう組み立てるかは
        /// <see cref="GatewayComposition"/> の 1 か所だけを見れば分かる。**
        /// Main の先頭で確定する。テストから触らない静的初期化に置くと環境変数の読み取りが
        /// 起動前に走るため、認証設定（<see cref="_security"/>）と同じく Main で組み立てる。
        /// </summary>
        private static GatewayComposition _composition = null!;
        private static RemoteProgressRuntime? _remoteProgressRuntime;
        private static RemoteGatewayLifecycle? _remoteLifecycle;
        private static RemoteProgressCommandBridge? _remoteCommands;
        private static GatewayGatherPermitCoordinator? _remoteGatherPermits;
        private static GatewayGatherPermitRecoveryCoordinator? _gatherPermitRecovery;
        private static GatewayLifecycleRecoveryBootstrapCoordinator? _lifecycleRecovery;
        private static DateTime _nextLifecycleRecoveryConnectUtc = DateTime.MinValue;
        private static readonly TimeSpan LifecycleRecoveryConnectInterval = TimeSpan.FromSeconds(2);
        private static GatewayNormalReplacementCoordinator? _normalReplacements;
        private static GatewayNormalReplacementLocalRuntime? _normalReplacementLocal;
        private static readonly TimeSpan NormalReplacementStallWarningDelay = TimeSpan.FromSeconds(10);
        private static GatewayFreshAuthPlacementDrainCoordinator? _freshAuthPlacementDrains;
        private static readonly Dictionary<GatewaySession, GatewayFreshAuthPlacementDrainCoordinator.IncomingLease> FreshAuthDrainSessions = new();
        private sealed class PendingNormalReplacement
        {
            internal required RemoteProgressAuthMetadata Auth;
            internal required int InitialZoneId;
            internal required string InitialZoneName;
            internal required string RetirementId;
            internal required NetPeer Peer;
            internal required bool SameAuthentication;
            internal required GatewaySession SourceSession;
            internal GatewaySession? StagedSession;
            internal bool AdmissionStarted;
            internal GatewayNormalReplacementCoordinator.SuccessorLease? Successor;
            internal bool SuccessorReadyToComplete;
            internal GatewayNormalReplacementPhase? DiagnosticPhase;
            internal DateTime DiagnosticPhaseSinceUtc;
            internal bool DiagnosticWarningEmitted;
        }
        private static readonly Dictionary<string, PendingNormalReplacement> PendingNormalReplacements = new(StringComparer.Ordinal);
        private static readonly Dictionary<GatewaySession, GatewayNormalReplacementCoordinator.SuccessorLease> NormalReplacementSuccessors = new();
        private static readonly Dictionary<string, GatewaySession> RetainedNormalReplacementSources = new(StringComparer.Ordinal);
        private sealed class PendingNormalDisconnect
        {
            internal required GatewaySession Session;
            internal required long HostGeneration;
            internal GatewayZoneEventRuntime.ActiveAdmissionSnapshot? Source;
            internal ZoneAdmissionCommitted2Packet? FrozenCommit;
            internal string? RetirementId;
            internal DateTime NextAttemptUtc;
            internal int RetryExponent;
            internal bool RecoveryRequired;
            internal bool OwnershipLost;
            internal DateTime StartedUtc = DateTime.UtcNow;
            // 診断ログだけが使う。退役の進め方には関わらない。
            internal GatewayNormalReplacementPhase? LoggedPhase;
            internal bool BeginRejectedLogged;
            internal DateTime NextStillRunningLogUtc;
        }

        /// <summary>
        /// 通常切断の退役（<see cref="PumpNormalDisconnects"/>）の診断ログの出力先。既定は標準出力。
        /// 出すのは、セッション ID、退役 ID、段階、経過時間、件数だけ（利用者 ID、認証の値、トークンは出さない）。
        /// </summary>
        internal static Action<string> NormalDisconnectDiagnosticLog { get; set; } = Console.WriteLine;
        private static int _loggedNormalDisconnectCapacityWaiting;

        private static void LogNormalDisconnect(string name, PendingNormalDisconnect intent, string? retirementId, string? detail = null)
            => LogNormalDisconnect(name, intent, retirementId, () => detail);

        /// <summary><paramref name="detail"/> は try の中で評価する。診断のための読み取りが失敗しても、退役の処理を止めない。</summary>
        private static void LogNormalDisconnect(string name, PendingNormalDisconnect intent, string? retirementId, Func<string?> detail)
        {
            try
            {
                string? extra = detail();
                NormalDisconnectDiagnosticLog(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"[DBG-DISCONNECT] {name} session={intent.Session.SessionId} retirement={retirementId ?? "none"} " +
                    $"elapsedMs={(DateTime.UtcNow - intent.StartedUtc).TotalMilliseconds:0} pending={PendingNormalDisconnects.Count} " +
                    $"retained={RetainedNormalReplacementSources.Count}{(extra is null ? string.Empty : " " + extra)}"));
            }
            catch { /* ログの失敗で退役を止めない。 */ }
        }

        /// <summary>
        /// 同時に進められる退役の数（<c>MaximumRetirements</c>）に達して、開始を待たされている切断の件数を出す。
        /// 毎周は出さず、件数が変わったときだけ出す。
        /// </summary>
        private static void LogNormalDisconnectCapacityWait(int waiting, int limit)
        {
            if (waiting == _loggedNormalDisconnectCapacityWaiting) return;
            _loggedNormalDisconnectCapacityWaiting = waiting;
            try
            {
                NormalDisconnectDiagnosticLog(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"[DBG-DISCONNECT] RetirementCapacityWait waiting={waiting} pending={PendingNormalDisconnects.Count} " +
                    $"retained={RetainedNormalReplacementSources.Count} limit={limit}"));
            }
            catch { }
        }
        // Upper bound for a disconnect that cannot make progress: one whose retirement has not begun, or whose
        // retirement the coordinator has already stopped (RecoveryRequired). Such a disconnect is handed to the
        // existing replacement/recovery path instead of rejecting the user's Hello as SessionRetiring.
        // A retirement that has begun and is still being driven is never cut off by this deadline: cutting it off
        // left the coordinator's state in RecoveryRequired with nothing to remove it, and every later Hello of that
        // user was rejected until the Gateway stopped. It runs to completion and Hello stays SessionRetiring meanwhile.
        internal static TimeSpan NormalDisconnectRetirementDeadline { get; set; } = TimeSpan.FromSeconds(30);
        private static bool IsNormalDisconnectHandedToRecovery(string userId) =>
            PendingNormalDisconnects.TryGetValue(userId, out PendingNormalDisconnect? intent) && intent.RecoveryRequired;
        private static readonly Dictionary<string, PendingNormalDisconnect> PendingNormalDisconnects = new(StringComparer.Ordinal);
        // Sources a server-side fail-closed termination retained only for an incoming replacement, as before
        // disconnect-first. Their client may still be connected and may re-admit through a replacement at once.
        private static readonly HashSet<GatewaySession> ReplacementOnlyRetainedSources = new(ReferenceEqualityComparer.Instance);
        private static bool IsNormalDisconnectPending(GatewaySession session) =>
            RetainedNormalReplacementSources.TryGetValue(session.UserId, out GatewaySession? retained) && ReferenceEquals(retained, session) &&
            !PendingNormalReplacements.ContainsKey(session.UserId) && !ReplacementOnlyRetainedSources.Contains(session);
        private static bool IsNormalDisconnectUserPending(string userId) => PendingNormalDisconnects.ContainsKey(userId) ||
            RetainedNormalReplacementSources.TryGetValue(userId, out GatewaySession? source) && IsNormalDisconnectPending(source);
        private static bool IsNormalDisconnectOwnershipLost(GatewaySession session) =>
            PendingNormalDisconnects.TryGetValue(session.UserId, out PendingNormalDisconnect? intent) && ReferenceEquals(intent.Session, session) && intent.OwnershipLost ||
            IsNormalDisconnectPending(session) && PendingRemoteTransfersBySession.TryGetValue(session.SessionId, out PendingRemoteTransfer? transfer) &&
            ReferenceEquals(transfer.Session, session) && !IsRemoteTransferSessionOwnerCurrent(transfer);
        private static RemoteGuildRuntime? _remoteGuildRuntime;
        private static RemoteFriendRuntime? _remoteFriendRuntime;
        // The production dispatcher is normally used.  Integration hosts can make a selected guild state send
        // fail to verify that the post-command path fails closed before any later effect is published.
        private static Func<object, bool>? _remoteGuildFrameShouldFailForTesting;
        // This is deliberately negative-only and typed: integration hosts can make the retry path observable
        // after normal peer, authority, and queue validation have already passed.
        private static Func<ZoneSourceRetireConfirm2Packet, bool>? _rejectSourceRetireConfirmEnqueueForTesting;
        private static RemoteZonePlacementAdmissionBridge? _remotePlacementAdmissions;
        private static Func<DateTime>? _remoteZoneReadyDeadlineUtcNowForTests;
        internal static void SetRemoteZoneReadyDeadlineUtcNowForTests(Func<DateTime>? utcNow)
            => Volatile.Write(ref _remoteZoneReadyDeadlineUtcNowForTests, utcNow);
        private static DateTime RemoteZoneReadyDeadlineUtcNow()
            => Volatile.Read(ref _remoteZoneReadyDeadlineUtcNowForTests)?.Invoke() ?? DateTime.UtcNow;
        private sealed class PendingRemoteZoneAdmission
        {
            internal PendingRemoteZoneAdmission(GatewaySession session, ZoneConnection zone, RemoteZonePlacementAttempt attempt, long sessionGeneration, long ownershipFence, RemoteProgressConsumer consumer)
            { Session = session; Zone = zone; Attempt = attempt; SessionGeneration = sessionGeneration; OwnershipFence = ownershipFence; Consumer = consumer; }
            internal GatewaySession Session { get; }
            internal ZoneConnection Zone { get; }
            internal RemoteZonePlacementAttempt Attempt { get; set; }
            internal long SessionGeneration { get; }
            internal long OwnershipFence { get; }
            internal RemoteProgressConsumer Consumer { get; }
            internal string AdmissionAttemptId { get; } = Guid.NewGuid().ToString("D");
            // The Ready budget starts only after this exact attempt's Join2 was accepted for transport.
            // Prepare/Activate queue time is outside the zone's spawn acknowledgement budget.
            internal DateTime? ReadyDeadlineUtc { get; set; }
            internal bool ClientJoinQueued { get; set; }
        }
        private static readonly Dictionary<string, PendingRemoteZoneAdmission> PendingRemoteZoneAdmissions = new(StringComparer.Ordinal);
        private const int MaximumRemoteInitialAdmissionCleanupSlots = 32;
        private const int MaximumRemoteInitialAdmissionCleanupReliableQueue = 64;
        // proof が届かない tombstone をゾーン死として orphan-close してよいまでの猶予。
        private static readonly TimeSpan RemoteOrphanProofTtl = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan RemoteOrphanCloseRetryDelay = TimeSpan.FromSeconds(30);
        // Progress 側の OrphanCloseMinHeartbeatExpiredSec と同値に保つこと。
        private const long OrphanCloseMinHeartbeatExpiredSec = 300;
        private static readonly TimeSpan RemoteInitialCleanupAckRetryBaseDelay = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan RemoteInitialCleanupAckRetryMaxDelay = TimeSpan.FromSeconds(2);
        private enum RemoteInitialCleanupPhase { AwaitProof, CloseRetry, CloseInFlight, AwaitReceipt, RecoveryRequired }
        private sealed class RemoteInitialCleanupTombstone
        {
            internal required PendingRemoteZoneAdmission Origin;
            internal RemoteInitialCleanupPhase Phase;
            internal RemoteZonePlacementCleanedZeroEventsProof? Proof;
            internal RemoteZonePlacementAttempt? CloseAttempt;
            internal GatewaySession? StagedSession;
            internal string ReceiptId = string.Empty;
            internal DateTime NextAttemptUtc = DateTime.MinValue;
            internal DateTime ProofCreatedUtc = DateTime.MinValue;
            internal DateTime ProofDeadlineUtc = DateTime.MaxValue;
            internal Task<ZonePlacementResponse>? OrphanCloseTask;
            internal DateTime NextOrphanCloseAttemptUtc = DateTime.MinValue;
            // The source clock may move backward in a test host or after wall-clock correction.  Keep the
            // retry schedule monotonic per tombstone so rollback cannot turn every Tick into a send attempt.
            internal DateTime LastAckClockUtc = DateTime.MinValue;
            internal DateTime NextAckSendUtc = DateTime.MinValue;
            internal int AckRetryExponent;
        }
        // This is deliberately bounded independently from live sessions. A canceled Join2 exchanges its
        // pending-admission reservation for exactly one immutable cleanup tombstone.
        private static readonly Dictionary<string, RemoteInitialCleanupTombstone> RemoteInitialCleanupTombstones = new(StringComparer.Ordinal);
        internal static int RemoteInitialCleanupTombstoneCount => RemoteInitialCleanupTombstones.Count;

        /// <summary>このプロセスの Gateway ID。所有権レコードと ID 採番が使う。</summary>
        private static GatewayIdentity Identity => _composition.Identity;
        private static RealtimeChatRouter RealtimeChat => _composition.RealtimeChat;
        private static IPlayerPresenceStore PlayerPresence => _composition.PlayerPresence;
        private static readonly GuildCandidatePresenceCache GuildCandidatePresence = new(() => PlayerPresence);
        private static PartyRealtimeRouter PartyRealtime => _composition.PartyRealtime;
        private static GuildRealtimeRouter GuildRealtime => _composition.GuildRealtime;
        private static RedisTargetedForwardPublisher? TargetedForwardPublisher =>
            _composition.TargetedForwardPublisher;
        private static RedisTargetedForwardConsumer? TargetedForwardConsumer =>
            _composition.TargetedForwardConsumer;

        /// <summary>
        /// セッション所有権のリース長。housekeeping 周期（<see cref="HousekeepingInterval"/>）より
        /// 十分長くしないと、正常稼働中の Gateway が延長前に自分のリースを失う。
        /// Main が <see cref="GatewaySessionLease"/> の設定で起動前に一度だけ上書きする。
        /// </summary>
        private static TimeSpan SessionLeaseDuration = GatewaySessionLease.DefaultDuration;

        /// <summary>リース延長の周期。期限の 1/3 で回し、1〜2 回取りこぼしても失効しないようにする。</summary>
        private static TimeSpan SessionLeaseRenewInterval = GatewaySessionLease.RenewInterval(GatewaySessionLease.DefaultDuration);

        private static DateTime _nextSessionLeaseRenewUtc = DateTime.MinValue;
        private static DateTime _nextPartyReconcileUtc = DateTime.MinValue;
        private static readonly TimeSpan PartyReconcileInterval = TimeSpan.FromSeconds(5);
        private static readonly PartyReconcileTracker PartyReconcile = new();

        /// <summary>
        /// 配送できずに捨てたセッションのうち、既にログへ出したもの。
        /// ゾーンからのパケットは毎フレーム来るので、記録が無いと 1 セッションでログが埋まる。
        /// 上限を超えたら丸ごと捨てる（同じ警告が再度出るだけで、無制限に太らせない）。
        /// </summary>
        private static readonly HashSet<string> _loggedUnroutableSessions = new(StringComparer.Ordinal);
        private const int MaxLoggedUnroutableSessions = 1024;
        private static readonly Dictionary<int, ZoneConnection> ZonesById = new();
        private static readonly Dictionary<string, ZoneConnection> ZonesByName = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, ZoneConnection> ZonesByManagerId = new(StringComparer.Ordinal);
        private static readonly Dictionary<NetPeer, ZoneConnection> ZonesByPeer = new(PeerReferenceComparer.Instance);
        private static readonly Dictionary<NetPeer, int> ZoneIdsByPeer = new(PeerReferenceComparer.Instance);

        // IP:Port → int ZoneId のマッピング（ZoneInfo の ip+port から ZoneConnection を解決）
        private static readonly Dictionary<(string Ip, int Port), ZoneConnection> ZonesByAddress = new();

        // アウトバウンド接続中のゾーン peer → 接続完了を待つセッション一覧
        private static readonly Dictionary<NetPeer, List<PendingJoin>> PendingHandoffs = new(PeerReferenceComparer.Instance);

        // アウトバウンド接続中のゾーン peer → 接続完了を待つ NPC 転送パケット一覧。
        // NPC 転送にはセッションが無いため PendingHandoffs とは別キューで持つ（§NpcTransfer 参照）。
        private static readonly Dictionary<NetPeer, List<PendingNpcRelay>> PendingNpcRelays = new(PeerReferenceComparer.Instance);

        // 接続中のアウトバウンド先アドレス → ゾーン peer（同一ゾーンへの重複接続を防ぐ）
        private static readonly Dictionary<(string Ip, int Port), NetPeer> PendingZonesByAddress = new();

        // アウトバウンド接続 peer のセット（PeerConnectedEvent で GatewayHello を送るために追跡）
        private static readonly HashSet<NetPeer> OutboundZonePeers = new(PeerReferenceComparer.Instance);
        // 接続開始と PeerConnectedEvent の順序は非決定的なため、GatewayHello の送信済み peer を別途追跡する。
        // 同じ peer への二重送信は Zone 側の単一権威切替を不要に起動させるので禁止する。
        private static readonly HashSet<NetPeer> OutboundZoneHelloSent = new(PeerReferenceComparer.Instance);
        private static readonly Dictionary<NetPeer, GhostRuntimeZoneTopologyEntry> PendingGatherRecoveryControlZones = new(PeerReferenceComparer.Instance);
        // LiteNetLib finishes MTU negotiation on a later PollEvents pass.  A ZoneRegister2 can arrive first,
        // so retain the valid registration and retry Channel 3 activation from the main loop.
        private static readonly Dictionary<NetPeer, DateTime> PendingZoneEventCapabilityActivations = new(PeerReferenceComparer.Instance);
        private static readonly TimeSpan ZoneEventCapabilityActivationTimeout = TimeSpan.FromSeconds(5);
        private static readonly ConcurrentQueue<ZoneQueryResult> CompletedZoneQueries = new();
        private static readonly Dictionary<string, ZoneQueryFence> PendingZoneQueryVersions = new();

        /// <summary>
        /// アウトバウンド Zone peer を追跡し、接続済みなら直ちに一度だけ GatewayHello を送る。
        /// Connect の完了通知が先行しても、後からこのメソッドが補完する。
        /// </summary>
        private static void TrackOutboundZonePeer(NetPeer peer)
        {
            OutboundZonePeers.Add(peer);
            if (peer.ConnectionState == ConnectionState.Connected)
                TrySendGatewayHello(peer);
        }

        /// <summary>同一 peer への GatewayHello は一度だけ許可する。</summary>
        private static void TrySendGatewayHello(NetPeer peer)
        {
            if (peer is null || !OutboundZonePeers.Contains(peer) || !OutboundZoneHelloSent.Add(peer))
                return;

            if (_security is null || !SendControl(peer, new GatewayHelloPacket { ServerSecret = _security.ServerSecret }))
                OutboundZoneHelloSent.Remove(peer);
        }

        // NPC 転送の GetZone は セッションに紐づかない（PendingJoin を作れない）ため、
        // 応答を受け取る待ち行列を分けてある。処理はどちらもメインスレッド。
        private static readonly ConcurrentQueue<NpcZoneQueryResult> CompletedNpcZoneQueries = new();

        /// <summary>クライアントからの着信を受ける公開ソケット。</summary>
        private static NetManager _clientNet = null!;

        /// <summary>ゾーンサーバーへ発信する内部ソケット。着信は受け付けない。</summary>
        private static NetManager _zoneNet = null!;

        /// <summary>
        /// ゾーン用ソケットで確立した peer。
        /// クライアント用ソケットの peer と取り違えないよう、常にここで判定する。
        /// </summary>
        private static readonly HashSet<NetPeer> ZonePeers = new(PeerReferenceComparer.Instance);
        private static IZoneManagerGatewayClient _zoneManagerClient = null!;

        // Prometheus メトリクス。値はすべてメインループ（単一スレッド）から Set するため、
        // 辞書へスクレイプスレッドから触れず安全。Gauge.Set 自体はスレッドセーフ。
        private static readonly int MetricsPort =
            int.TryParse(Environment.GetEnvironmentVariable("GATEWAY_METRICS_PORT"), out var mp) ? mp : 9184;
        private static readonly Gauge ClientSessionsGauge =
            Metrics.CreateGauge("gateway_client_sessions", "Active authenticated client sessions.");
        private static readonly Gauge ZoneConnectionsGauge =
            Metrics.CreateGauge("gateway_zone_connections", "Connected zone servers.");
        private static readonly Gauge ConnectedPeersGauge =
            Metrics.CreateGauge("gateway_connected_peers", "LiteNetLib connected peers (clients + zones).");

        // 制御パケット処理中の応答を溜めるバッファ。保存が確定してからまとめて送る。
        private static readonly List<DeferredControlSend> DeferredControlSends = new();
        // BatchSequence が Max に達した remote session や、admission/refresh 失敗で拒否した peer は
        // 索引から直ちに外す。ただし同じ制御周回で ReliableOrdered に投入済みの End/terminal や
        // SessionRejected を切断前に transport が一度送出できるよう、peer の物理切断だけは
        // 次の送信機会まで main loop に保留する。
        private sealed record DeferredRemoteExhaustedDisconnect(NetPeer Peer, long HostGeneration, int RemainingTicks);
        private static readonly List<DeferredRemoteExhaustedDisconnect> DeferredRemoteExhaustedDisconnects = new();
        internal static int DeferredRemoteExhaustedDisconnectCount => DeferredRemoteExhaustedDisconnects.Count;
        // 保存待ちの操作に含まれるチャットは、ローカル応答と cross-Gateway publish を同じ
        // commit 境界へ揃える。片方だけ先に見えると保存失敗時に状態が食い違う。
        private static readonly DeferredEffectBuffer<DeferredRealtimeEffect> DeferredRealtimeEffects = new();
        private static int _controlTransactionDepth;
        // Party store は Redis で操作ごとに同期 commit される。handler 内の応答・通知を
        // 無関係な player-progress 保存へ載せないため、この区間だけ即時副作用を使う。
        private static bool _executingPartyControlHandler;
        private static GatewayMetricSocket _currentControlDispatchSocket;
        private static readonly GuildProgressGate GuildProgress = new();
        private static readonly GuildRefreshDeferral GuildRefreshes = new();
        private static readonly Dictionary<string, int> GuildRefreshFailureCounts = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Queue<GuildRealtimeEnvelope>> PendingGuildChats = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, Queue<GuildRealtimeEnvelope>> PendingGuildInvites = new(StringComparer.Ordinal);
        private static readonly HashSet<(string UserId, long Revision)> PendingGuildInviteKeys = new();
        private static int _pendingGuildChatCount;
        private static int _pendingGuildInviteCount;
        private const int MaxPendingGuildChats = 4096;
        private const int MaxPendingGuildInvites = 4096;
        private const int MaxGuildRefreshFailures = 3;
        private static readonly Dictionary<string, long> LastGuildInviteRevisionBySessionId = new(StringComparer.Ordinal);
        private static DateTime _nextGuildReconcileUtc = DateTime.MinValue;
        private static readonly TimeSpan GuildReconcileInterval = TimeSpan.FromSeconds(5);

        private sealed record DeferredControlSend(
            NetPeer Peer,
            byte[] Data,
            GatewayPacketTypeRecorder PacketTypeRecorder,
            GatewayMetricSocket Socket,
            GatewayRouteCategory Category);
        private enum DeferredRealtimeEffectKind { ChatPublish, PartyPublish, PresenceUpsert }
        private sealed record DeferredRealtimeEffect(
            DeferredRealtimeEffectKind Kind,
            ChatChannel Channel = default,
            string SenderUserId = "",
            int ZoneId = 0,
            string ZoneName = "",
            string Text = "",
            string ZoneManagerId = "",
            PartyRealtimeKind PartyKind = default,
            string PartyId = "",
            string UserId = "",
            string FromUserId = "",
            long Revision = 0,
            string[]? AffectedUserIds = null,
            DeferredPresenceIdentity? PresenceIdentity = null,
            string SenderDisplayName = "");
        private sealed record PendingZoneProgressControl(NetPeer SourcePeer, byte[] Payload);

        // 経路未確立時の "No gameplay route" 警告を peer ごとに 1 秒に 1 回へ間引くための状態。
        // ログ自体は経路未確立ウィンドウの診断に有用なため削除せず、抑制件数を次回出力時に添える。
        private static readonly TimeSpan NoRouteLogInterval = TimeSpan.FromSeconds(1);
        private static readonly Dictionary<int, DateTime> LastNoRouteLogByPeer = new();
        private static readonly Dictionary<int, int> SuppressedNoRouteCountByPeer = new();
        private static readonly Dictionary<string, Queue<PendingZoneProgressControl>> PendingZoneProgressControls =
            new(StringComparer.Ordinal);

        /// <summary>
        /// ZoneManager への問い合わせ経路と UDP リスナーを初期化し、接続・制御・ゲームプレイ中継を単一ループで処理します。
        /// </summary>
        /// <param name="args">コマンドライン引数。</param>
        private static int Main(string[] args)
        {
            // Gateway の設定はすべて環境変数から読む（GATEWAY_UDP_PORT など）。コマンドライン
            // 引数を解釈する経路は無いので、渡されたら黙って無視せず言う。ポートを引数で
            // 指定したつもりで既定値のまま起動している、という取り違えを防ぐため。
            if (args.Length > 0)
            {
                Console.WriteLine(
                    $"[WARN] コマンドライン引数は使いません（{args.Length} 個を無視します: "
                    + $"{string.Join(" ", args)}）。設定は環境変数で渡してください。");
            }

            // 認証設定は他の初期化より先に確定させる。開発用の既定値が本番相当の環境へ
            // 漏れている場合は、待ち受けを始める前に非ゼロ終了で停止する。
            try
            {
                _security = GatewaySecurityOptions.FromEnvironment();
                InitialZoneName = InitialZoneSelection.ReadDefaultZoneName(Environment.GetEnvironmentVariable);
                InitializeAdminRuntime();
            }
            catch (GatewaySecurityConfigurationException ex)
            {
                Console.Error.WriteLine($"[FATAL] Gateway security configuration rejected: {ex.Message}");
                return 78;   // EX_CONFIG
            }
            catch (InitialZoneConfigurationException ex)
            {
                Console.Error.WriteLine($"[FATAL] Gateway initial zone configuration rejected: {ex.Message}");
                return 78;
            }
            catch (AdminWorldStoreConfigurationException ex)
            {
                Console.Error.WriteLine($"[FATAL] Gateway admin configuration rejected: {ex.Message}");
                return 78;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FATAL] Gateway admin configuration rejected: {ex.GetType().Name}");
                return 78;
            }

            Console.WriteLine($"Gateway security: {_security.DescribeForLog()}");

            if (!GatewayArtifactStartupPolicy.TryValidate(_security, out string artifactPolicyReason))
            {
                Console.Error.WriteLine($"[FATAL] Gateway startup rejected: {artifactPolicyReason}");
                return 78; // EX_CONFIG; do not start UDP or metrics listeners.
            }

            // 5D2 は remote admission の構成・所有権・main-loop bridge までを用意するが、既存
            // client packet は command epoch / sequence を運ばない。環境変数で解除できない compiled
            // gate を先に置き、legacy persistence や UDP listener を起動しない。
            GatewayProgressStartupPath progressStartup = RemoteProgressProtocolCapability.SelectStartupPath(
                _security.ProgressMode, RemoteProgressProtocolCapability.CurrentClientProgressProtocol);
            if (progressStartup == GatewayProgressStartupPath.Reject)
            {
                Console.Error.WriteLine(
                    $"[FATAL] Remote progression requires client protocol {RemoteProgressProtocolCapability.RequiredClientProgressProtocol}; current is {RemoteProgressProtocolCapability.CurrentClientProgressProtocol}.");
                return 78; // EX_CONFIG
            }

            if (!GatewaySessionLease.TryParse(Environment.GetEnvironmentVariable(GatewaySessionLease.EnvironmentVariable), out TimeSpan sessionLease))
            {
                Console.Error.WriteLine(
                    $"[FATAL] {GatewaySessionLease.EnvironmentVariable} must be an integer from {GatewaySessionLease.MinimumSeconds} through {GatewaySessionLease.MaximumSeconds}.");
                return 78; // EX_CONFIG
            }
            SessionLeaseDuration = sessionLease;
            SessionLeaseRenewInterval = GatewaySessionLease.RenewInterval(sessionLease);

            try
            {
                _gatewayRun = StartGatewayCore(new GatewayStartupOptions(
                    _security,
                    GatewayIdentity.FromEnvironment(),
                    RedisRealtimeOptions.FromEnvironment(),
                    DateTime.UtcNow,
                    new Uri(ZoneManagerAddress),
                    progressStartup,
                    Port,
                    ZonePort,
                    RemoteProgressProtocolCapability.CurrentClientProgressProtocol,
                    CoordinatorOptions: ReadRemoteProgressCoordinatorOptions(),
                    ProgressClientTimeouts: NormalProgressClientTimeouts.FromEnvironment(Environment.GetEnvironmentVariable),
                    ZoneOutboxMaximumActivePlacements: progressStartup == GatewayProgressStartupPath.Remote ? RequiredPositiveEnvironment("ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS") : 0,
                    GatewayMaximumRegisteredZones: progressStartup == GatewayProgressStartupPath.Remote ? RequiredPositiveEnvironment("GATEWAY_MAX_REGISTERED_ZONES") : 0));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FATAL] Gateway startup failed: {ex.GetType().Name}");
                return 78; // EX_CONFIG
            }

            KestrelMetricServer? metricServer = null;
            bool raisedTimerResolution = false;
            Seamless.RuntimeOperations.PrivateRuntimeControl? runtimeControl = null;
            int exitCode = 0;
            try
            {
                // Prometheus メトリクスを /metrics で公開（別スレッドの Kestrel が待ち受ける）。
                metricServer = new KestrelMetricServer(port: MetricsPort);
                metricServer.Start();
                Console.WriteLine($"Gateway metrics on TCP {MetricsPort} (/metrics)");

                // Windows の既定タイマー粒度は 15.6ms で、Thread.Sleep(1) が実際には 15ms 待つ。
                // 本番（Linux コンテナ）では 1ms 前後で戻るためこの調整は不要だが、開発機と
                // 負荷試験ハーネスが Windows なので、そこで待ち方の改善が消えないよう粒度を上げる。
                raisedTimerResolution = TryRaiseTimerResolution();

                Console.WriteLine(
                    $"Gateway listening on UDP {Port} (clients) / UDP {ZonePort} (zones), "
                    + $"loop sleep {LoopSleepMs}ms" + (raisedTimerResolution ? " (timer resolution 1ms)" : string.Empty));
                long previousLoopStartTimestamp = Stopwatch.GetTimestamp();
                long nextHousekeepingTimestamp = previousLoopStartTimestamp;
                runtimeControl = Seamless.RuntimeOperations.PrivateRuntimeControl.StartFromEnvironment(() => { });
                while (runtimeControl?.StopRequested != true && (Console.IsInputRedirected || !Console.KeyAvailable))
                {
                    long loopStartTimestamp = Stopwatch.GetTimestamp();
                    GatewayMetrics.LoopInterval.Observe(ElapsedSeconds(previousLoopStartTimestamp, loopStartTimestamp));
                    TickGatewayCore();
                    bool updateNetStatistics = false;

                    // 掃除とゲージ更新はセッション数に比例する走査を含むので、周回数を増やした分だけ
                    // 実行してよいものではない。判定は秒未満の期限比較だけで、毎周でも十分安い。
                    if (loopStartTimestamp >= nextHousekeepingTimestamp)
                    {
                        nextHousekeepingTimestamp = loopStartTimestamp
                            + (long)(HousekeepingInterval.TotalSeconds * Stopwatch.Frequency);

                        SweepTransferTimeouts();
                        SweepPartyInvites();
                        SweepRecoveryAttempts();
                        SweepRecoveryDisconnects();
                        RenewSessionLeases();

                        SweepAdminCommandTimeouts();

                        // メインスレッドから現在値を反映（辞書への他スレッドアクセスを避ける）。
                        ClientSessionsGauge.Set(SessionsByClient.Count);
                        ZoneConnectionsGauge.Set(ZonesById.Count);
                        ConnectedPeersGauge.Set(_clientNet.ConnectedPeersCount + _zoneNet.ConnectedPeersCount);
                        GatewayMetrics.DeferredControlSends.Set(DeferredControlSends.Count);
                        GatewayMetrics.PendingZoneQueries.Set(PendingZoneQueryVersions.Count);
                        UpdateZoneEventNetworkMetrics();
                        UpdateArtifactPendingProgressSaves();
                        updateNetStatistics = true;
                    }

                    FlushPendingNetworkUpdates();

                    if (updateNetStatistics)
                    {
                        UpdateNetStatistics(_clientNet, GatewayMetricSocket.Client);
                        UpdateNetStatistics(_zoneNet, GatewayMetricSocket.Zone);
                    }

                    long loopWorkEndTimestamp = Stopwatch.GetTimestamp();
                    GatewayMetrics.LoopWorkDuration.Observe(ElapsedSeconds(loopStartTimestamp, loopWorkEndTimestamp));
                    if (LoopSleepMs > 0)
                        Thread.Sleep(LoopSleepMs);
                    previousLoopStartTimestamp = loopStartTimestamp;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FATAL] Gateway main loop terminated with unhandled exception: {ex.GetType().Name}");
                exitCode = 1;
            }
            finally
            {
                if (raisedTimerResolution)
                    ReleaseTimerResolution();

                try { runtimeControl?.Dispose(); } catch { }
                try { metricServer?.Stop(); } catch { }
                try { _gatewayRun?.Dispose(); } catch { }
                _gatewayRun = null;
            }

            if (exitCode != 0)
                Environment.Exit(exitCode);

            return 0;
        }

        /// <summary>listen 後に本番とテストが共用する、受信取り込みと非同期完了の一周分です。</summary>
        private static void TickGatewayCore()
        {
            TickStarterTownServiceEntries();
            _clientNet.PollEvents();
            _zoneNet.PollEvents();
            PumpPendingZoneEventCapabilityActivations();
            DrainZoneEventTransportCompletions();
            _zoneEventRuntime?.Tick(DateTime.UtcNow);
            if (_remoteGatherPermits is not null && _zoneEventRuntime is not null)
                foreach (GatewaySession session in Sessions.AllSessions)
                    if (session.ZonePeer is NetPeer zonePeer && ZonesByPeer.TryGetValue(zonePeer, out ZoneConnection? zone) &&
                        _zoneEventRuntime.TryGetCurrentActiveAdmissionSnapshot(session, ZoneEventAuthority(zone), out GatewayZoneEventRuntime.ActiveAdmissionSnapshot snapshot))
                        _remoteGatherPermits.NotifyCurrentAuthority(snapshot);
            _remoteGatherPermits?.Tick();
            PumpGatherPermitRecovery();
            PumpLifecycleRecovery();
            _normalReplacements?.Tick();
            PumpNormalDisconnects();
            PumpNormalReplacementDiagnostics();
            _freshAuthPlacementDrains?.Tick();
            PumpRemoteTransfers();
            DrainDeferredRemoteExhaustedDisconnects();
            ProcessCompletedZoneQueries();
            ProcessCompletedNpcZoneQueries();
            if (_security.ProgressMode != GatewayProgressMode.Remote) ProcessCompletedProgressSaves();
            ProcessRemoteProgressCompletions();
            PumpNormalReplacementSuccessors();
            PumpFreshAuthPlacementDrains();
            DrainRealtimeMessages();
            DrainTargetedForwarding();
            RefreshGhostRuntimeTopology();
            RefreshAdminRuntimeTopology();
            DrainGhostTopology();
            // GatewayRunHandle drives this same core in executable-host tests. The renewal gate makes this
            // idempotent with Main's housekeeping call while keeping staged C2 ownership observable there.
            RenewSessionLeases();
        }

        /// <summary>
        /// Mirrors the executable's post-tick transport boundary for integration hosts.  Each flag is cleared
        /// before waking LiteNetLib so a later send records a distinct next flush instead of being overwritten.
        /// </summary>
        private static void FlushPendingNetworkUpdates()
        {
            if (_clientFlushPending)
            {
                _clientFlushPending = false;
                _clientNet.TriggerUpdate();
            }

            if (_zoneFlushPending)
            {
                _zoneFlushPending = false;
                _zoneNet.TriggerUpdate();
            }
        }

        private static void TickGatewayCoreAndFlushNetworkUpdates()
        {
            TickGatewayCore();
            FlushPendingNetworkUpdates();
        }

        /// <summary>
        /// Gateway 用の NetManager を生成します。統計（EnableStatistics）とチャンネル数（NetChannels.Count）を
        /// 確実に有効化し、UDP パケット損失メトリクスが正しく収集されることを保証します。
        /// </summary>
        internal static NetManager CreateNetManager(EventBasedNetListener listener)
            => GatewayNetManagerFactory.Create(listener);

        internal bool ClientNetStatisticsEnabled => _clientNet?.EnableStatistics ?? false;
        internal bool ZoneNetStatisticsEnabled => _zoneNet?.EnableStatistics ?? false;


        /// <summary>
        /// クエストカタログを読み込みます。失敗してもクエスト機能を無効化するだけで、Gateway の起動は続けます。
        /// </summary>
        private static void LoadQuestCatalog()
        {
            if (QuestCatalog.TryLoad(QuestCatalogPath, out QuestCatalog catalog, out string error))
            {
                CurrentQuestCatalog = catalog;
                QuestProgress = new QuestService(catalog);
                Console.WriteLine($"Quest catalog loaded: path={QuestCatalogPath}, quests={catalog.Quests.Count}, maxActive={catalog.MaxActiveQuests}");
                return;
            }

            CurrentQuestCatalog = QuestCatalog.Empty;
            QuestProgress = new QuestService(QuestCatalog.Empty);
            Console.WriteLine($"Quest system disabled: {error}");
        }

        /// <summary>
        /// アイテムカタログを読み込みます。失敗してもインベントリ機能を無効化するだけで、Gateway の起動は続けます。
        /// </summary>
        private static void LoadItemCatalog()
        {
            if (ItemCatalog.TryLoad(ItemCatalogPath, out ItemCatalog catalog, out string error))
            {
                CurrentItemCatalog = catalog;
                Inventories = new InventoryService(catalog);
                Console.WriteLine($"Item catalog loaded: path={ItemCatalogPath}, items={catalog.Items.Count}, startingGold={catalog.StartingGold}");
                return;
            }

            Inventories = new InventoryService(ItemCatalog.Empty);
            CurrentItemCatalog = ItemCatalog.Empty;
            Console.WriteLine($"Inventory system disabled: {error}");
        }

        /// <summary>
        /// スキルカタログを読み込みます。失敗してもスキル機能を無効化するだけで、Gateway の起動は続けます。
        /// </summary>
        private static void LoadSkillCatalog()
        {
            if (SkillCatalog.TryLoad(SkillCatalogPath, out SkillCatalog catalog, out string error))
            {
                CurrentSkillCatalog = catalog;
                Skills = new SkillService(catalog);
                SkillExecutions = new SkillExecutionCoordinator(Skills);
                Console.WriteLine($"Skill catalog loaded: path={SkillCatalogPath}, skills={catalog.Skills.Count}");
                return;
            }

            CurrentSkillCatalog = SkillCatalog.Empty;
            Skills = new SkillService(SkillCatalog.Empty);
            SkillExecutions = new SkillExecutionCoordinator(Skills);
            Console.WriteLine($"Skill system disabled: {error}");
        }

        /// <summary>
        /// Gateway が解釈する制御パケット型を、送信元 peer を伴う再利用可能ハンドラーへ結び付けます。
        /// </summary>
        private static void RegisterControlHandlers()
        {
            SubscribeControl<SessionHelloPacket>(OnSessionHello);
            SubscribeControl<SessionHello2Packet>(OnSessionHello2);
            SubscribeControl<SessionHelloTradePacket>((_, peer) => SendControl(peer,
                new SessionRejectedPacket { Reason = "ProtocolMismatch: trade proof mode is not enabled." }));
            SubscribeControl<ZoneRegister4Packet>(OnZoneRegister4);
            SubscribeControl<ZoneRegister3Packet>(OnZoneRegister3);
            SubscribeControl<ZoneRegister2Packet>(OnZoneRegister);
            SubscribeControl<ZoneRegisterPacket>(OnLegacyZoneRegister);
            SubscribeControl<ZoneInitialAdmissionResult2Packet>(OnZoneOutboxReady);
            SubscribeControl<ZoneInitialAdmissionCleanupProof2Packet>(OnZoneInitialAdmissionCleanupProof);
            SubscribeControl<ZoneInitialAdmissionCleanupAckReceipt2Packet>(OnZoneInitialAdmissionCleanupAckReceipt2);
            SubscribeControl<ZoneAdmissionCommittedReceipt2Packet>(OnZoneAdmissionCommittedReceipt2);
            ZoneEventProcessor.SubscribeReusable<ZoneProgressEventRequest2Packet, NetPeer>(OnZoneProgressEventRequest2);
            SubscribeControl<ZoneGatherPermitGrant2Packet>(OnZoneGatherPermitGrant2);
            SubscribeControl<ZoneGatherPermitReleaseReceipt2Packet>(OnZoneGatherPermitReleaseReceipt2);
            SubscribeControl<ZoneGatherPermitRecoveryOffer2>(OnZoneGatherPermitRecoveryOffer2);
            SubscribeControl<ZoneLifecycleRecoveryBootstrapHello2Packet>((packet, peer) => OnLifecycleRecoveryRequest(peer, packet, (c, p) => c.AcceptBootstrapHello(p, packet)));
            SubscribeControl<ZoneLifecycleRecoveryOffer2Packet>((packet, peer) => OnLifecycleRecoveryRequest(peer, packet, (c, p) => c.AcceptRecoveryOffer(p, packet)));
            SubscribeControl<ZoneLifecycleClaimRecoveryOffer2Packet>((packet, peer) => OnLifecycleRecoveryRequest(peer, packet, (c, p) => c.AcceptClaimRecoveryOffer(p, packet)));
            SubscribeControl<ZoneLifecycleRecoveryCheckpointRequest2Packet>((packet, peer) => OnLifecycleRecoveryRequest(peer, packet, (c, p) => c.AcceptCheckpointRequest(p, packet)));
            SubscribeControl<ZoneLifecycleRecoveredEventOffer2Packet>((packet, peer) => OnLifecycleRecoveryRequest(peer, packet, (c, p) => c.AcceptRecoveredEventOffer(p, packet)));
            SubscribeControl<ZoneNormalCloseReady2Packet>(OnZoneNormalCloseReady2);
            SubscribeControl<ZoneSourceRetireReceipt2Packet>(OnZoneSourceRetireReceipt2);
            SubscribeControl<ZoneNormalRetirementApplied2Packet>(OnZoneNormalRetirementApplied2);
            SubscribeControl<ZoneTransferSkillHandoffAck2Packet>(OnZoneTransferSkillHandoffAck2);
            SubscribeControl<ZoneTransferDrainReady2Packet>(OnZoneTransferDrainReady2);
            SubscribeControl<ZoneTransferActivated2Packet>(OnZoneTransferActivated2);
            SubscribeControl<ZoneTransferRetirementApplied2Packet>(OnZoneTransferRetirementApplied2);
            SubscribeControl<ZoneTransferRequestPacket>(OnZoneTransferRequest);
            SubscribeControl<NpcTransferPacket>(OnNpcTransfer);
            SubscribeControl<EntityGhostUpdatePacket>(OnEntityGhostUpdate);
            SubscribeControl<EntityGhostRemovePacket>(OnEntityGhostRemove);
            SubscribeControl<ZonePrewarmCancelPacket>(OnZonePrewarmCancel);
            SubscribeControl<TransferReadyPacket>(OnTransferReady);
            SubscribeControl<NetworkPackets.Zone.ZoneBindingAcknowledgedPacket>(OnZoneBindingAcknowledged);
            SubscribeControl<TargetedPacket>(OnTargetedPacket);
            SubscribeControl<TargetedMovementSnapshotPacket>(OnTargetedMovementSnapshotPacket);
            SubscribeControl<QuestKillEventPacket>(OnQuestKillEvent);
            SubscribeControl<PlayerVitalsReportPacket>(OnPlayerVitalsReport);
            SubscribeControl<CharacterClassChangeRequestPacket>(OnCharacterClassChangeRequest);
            SubscribeControl<QuestAcceptRequestPacket>(OnQuestAcceptRequest);
            SubscribeControl<QuestAbandonRequestPacket>(OnQuestAbandonRequest);
            SubscribeControl<QuestClaimRequestPacket>(OnQuestClaimRequest);
            SubscribeControl<PartyInviteRequestPacket>(OnPartyInviteRequest);
            SubscribeControl<PartyInviteResponsePacket>(OnPartyInviteResponse);
            SubscribeControl<PartyLeaveRequestPacket>(OnPartyLeaveRequest);
            SubscribeControl<PartyKickRequestPacket>(OnPartyKickRequest);
            SubscribeControl<PartyCandidateRequestPacket>(OnPartyCandidateRequest);
            SubscribeControl<ChatSendRequestPacket>(OnChatSendRequest);
            SubscribeControl<InventoryUseRequestPacket>(OnInventoryUseRequest);
            SubscribeControl<InventoryDiscardRequestPacket>(OnInventoryDiscardRequest);
            SubscribeControl<CraftRequestPacket>(OnCraftRequest);
            SubscribeControl<GatherRequestPacket>(OnGatherRequest);
            SubscribeControl<NetworkPackets.StarterTown.StarterTownServiceEnterRequestPacket>(OnStarterTownServiceEnterRequest);
            SubscribeControl<NetworkPackets.StarterTown.StarterTownServiceValidateResultPacket>(OnStarterTownServiceValidateResult);
            SubscribeControl<EquipmentEquipRequestPacket>(OnEquipmentEquipRequest);
            SubscribeControl<EquipmentUnequipRequestPacket>(OnEquipmentUnequipRequest);
            SubscribeControl<AdventureInteractionRequestPacket>(OnAdventureInteractionRequest);
            SubscribeControl<AdventureZoneInteractionResultPacket>(OnAdventureZoneInteractionResult);
            SubscribeControl<AdventureOperationPermitRefreshRequestPacket>(OnAdventureOperationPermitRefreshRequest);
            SubscribeControl<PlayerEntityBindingPacket>(OnPlayerEntityBinding);
            SubscribeControl<PlayerEntityBinding2Packet>(OnPlayerEntityBinding2);
            SubscribeControl<DevelopmentScenarioCommandRequestPacket>(OnDevelopmentScenarioCommand);
            SubscribeControl<DevelopmentProgressProbeRequestPacket>(OnDevelopmentProgressProbe);
            SubscribeControl<AdminRequestPacket>(OnAdminRequest);
            SubscribeControl<ZoneAdminResultPacket>(OnZoneAdminResult);
            SubscribeControl<AdminObjectStatePacket>(OnAdminObjectState);
            SubscribeControl<ShopBuyRequestPacket>(OnShopBuyRequest);
            SubscribeControl<ShopSellRequestPacket>(OnShopSellRequest);
            SubscribeControl<SkillUseRequestPacket>(OnSkillUseRequest);
            SubscribeControl<ExecuteSkillResultPacket>(OnExecuteSkillResult);
            SubscribeControl<SkillLoadoutAssignRequestPacket>(OnSkillLoadoutAssignRequest);
            SubscribeControl<SkillUnlockRequestPacket>(OnSkillUnlockRequest);
            SubscribeControl<GuildCreateRequestPacket>(OnGuildCreateRequest);
            SubscribeControl<GuildInviteRequestPacket>(OnGuildInviteRequest);
            SubscribeControl<GuildInviteResponsePacket>(OnGuildInviteResponse);
            SubscribeControl<GuildLeaveRequestPacket>(OnGuildLeaveRequest);
            SubscribeControl<GuildKickRequestPacket>(OnGuildKickRequest);
            SubscribeControl<GuildCandidateRequestPacket>(OnGuildCandidateRequest);
            SubscribeControl<GuildCreateRequest2Packet>(OnGuildCreateRequest2);
            SubscribeControl<GuildAcceptInviteRequest2Packet>(OnGuildAcceptInviteRequest2);
            SubscribeControl<GuildLeaveRequest2Packet>(OnGuildLeaveRequest2);
            SubscribeControl<GuildKickRequest2Packet>(OnGuildKickRequest2);
            SubscribeControl<GuildInviteRequest2Packet>(OnGuildInviteRequest2);
            SubscribeControl<GuildDeclineInviteRequest2Packet>(OnGuildDeclineInviteRequest2);
            SubscribeControl<FriendRequestPacket>(OnFriendRequest);
            SubscribeControl<FriendSnapshotRequestPacket>(OnFriendSnapshotRequest);
            SubscribeControl<FriendCandidateRequestPacket>(OnFriendCandidateRequest);
        }

        private static void SubscribeControl<T>(Action<T, NetPeer> handler) where T : class, new()
        {
            GatewayMetrics.CategoryForControlPacket<T>();
            GatewayPacketTypeRecorder packetTypeRecorder =
                GatewayMetrics.GetInboundPacketTypeRecorder<T>();
            ControlProcessor.SubscribeReusable<T, NetPeer>((packet, peer) =>
            {
                packetTypeRecorder.Record(_currentControlDispatchSocket);
                bool partyHandler = typeof(T) == typeof(PartyInviteRequestPacket) ||
                                    typeof(T) == typeof(PartyInviteResponsePacket) ||
                                    typeof(T) == typeof(PartyLeaveRequestPacket) ||
                                    typeof(T) == typeof(PartyKickRequestPacket) ||
                                     typeof(T) == typeof(PartyCandidateRequestPacket);
                bool guildHandler = typeof(T) == typeof(GuildCreateRequestPacket) ||
                                    typeof(T) == typeof(GuildInviteRequestPacket) ||
                                    typeof(T) == typeof(GuildInviteResponsePacket) ||
                                    typeof(T) == typeof(GuildLeaveRequestPacket) ||
                                    typeof(T) == typeof(GuildKickRequestPacket) ||
                                    typeof(T) == typeof(GuildCandidateRequestPacket) ||
                                    typeof(T) == typeof(GuildCreateRequest2Packet) ||
                                    typeof(T) == typeof(GuildAcceptInviteRequest2Packet) ||
                                    typeof(T) == typeof(GuildLeaveRequest2Packet) ||
                                    typeof(T) == typeof(GuildKickRequest2Packet) ||
                                    typeof(T) == typeof(GuildInviteRequest2Packet) ||
                                    typeof(T) == typeof(GuildDeclineInviteRequest2Packet);
                if (guildHandler && TryDeferGuildControl(packet, peer))
                {
                    MarkArtifactDeferredGuildHandler();
                    return;
                }
                bool previous = _executingPartyControlHandler;
                if (partyHandler)
                {
                    _executingPartyControlHandler = true;
                    MarkArtifactPartyControlHandler();
                }
                else if (typeof(T) != typeof(ChatSendRequestPacket))
                {
                    MarkArtifactProgressControlHandler();
                }
                try { handler(packet, peer); }
                catch (Exception ex) when (partyHandler)
                {
                    GatewayMetrics.RealtimeEffectFailures.WithLabels("party_handler", "exception").Inc();
                    Console.Error.WriteLine($"[ERROR] Party handler failed: {ex.GetType().Name}");
                }
                finally { _executingPartyControlHandler = previous; }
            });
        }

        /// <summary>
        /// 同じギルドの保存中に届いた操作を、既存の上限制御つきセッションキューへ退避します。
        /// 型付き dispatch 後に判定するのは、未所属ユーザーの invite response だけは packet の
        /// GuildId を見ないと保存中の対象を特定できないためである。
        /// </summary>
        private static bool TryDeferGuildControl<T>(T packet, NetPeer peer) where T : class, new()
        {
            // Remote v2 is owned by RemoteGuildRuntime; it never enters the legacy save/refresh queue.
            if (_security?.ProgressMode == GatewayProgressMode.Remote) return false;
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return false;

            string? guildId = packet is GuildInviteResponsePacket response
                ? response.GuildId
                : Guilds.GetGuildId(session.UserId);
            if (string.IsNullOrEmpty(guildId) || !GuildProgress.IsInFlight(guildId))
                return false;

            if (!TryQueuePendingControlPacket(session, SerializeControlPacket(packet)))
                return true;

            session.IsPendingProgressSave = true;
            GuildProgress.TryWait(guildId, session.SessionId);
            return true;
        }

        private static byte[] SerializeControlPacket<T>(T packet) where T : class, new()
        {
            var writer = new NetDataWriter();
            ControlProcessor.Write(writer, packet);
            return writer.CopyData();
        }

        private static bool TryQueuePendingControlPacket(GatewaySession session, byte[] packet)
        {
            if (session.PendingControlPackets.Count >= MaxPendingControlPacketsPerSession)
            {
                GatewayMetrics.DroppedPendingControlPackets.Inc();
                Console.WriteLine(
                    $"[WARN] Dropped control packet: session={session.SessionId} has "
                    + $"{session.PendingControlPackets.Count} packets queued behind a pending save.");
                return false;
            }

            session.PendingControlPackets.Enqueue(packet);
            return true;
        }

        // ---------------------------------------------------------------------
        // チャット（ガント 57〜58 番 / docs/chat-system-spec.md）
        //
        // 宛先の決定に必要な情報（現在ゾーン・パーティ編成）は Gateway が全部持っているため、
        // 周囲チャットでもゾーンサーバーを経由させる必要がない。
        // ---------------------------------------------------------------------

        /// <summary>
        /// チャット送信要求を検査し、チャンネルに応じた宛先へ配信します。
        /// 判定はすべてサーバー側で行い、クライアント側の制限は表示上の補助でしかありません。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnChatSendRequest(ChatSendRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out var session))
                return;

            var channel = (ChatChannel)packet.Channel;
            if (channel is not (ChatChannel.Say or ChatChannel.Party or ChatChannel.Global or ChatChannel.Guild))
                return;
            // Remote guild chat has no v2 audience contract in this slice. Reject it before any legacy guild lookup.
            if (channel == ChatChannel.Guild && _security.ProgressMode == GatewayProgressMode.Remote)
                return;

            bool previousPartyScope = _executingPartyControlHandler;
            if (channel is ChatChannel.Party or ChatChannel.Guild)
            {
                _executingPartyControlHandler = true;
                MarkArtifactPartyControlHandler();
            }
            else
            {
                MarkArtifactProgressControlHandler();
            }
            try
            {
                bool hasParty = Parties.GetPartyId(session.UserId) != null;
                bool hasGuild = Guilds.GetGuildId(session.UserId) != null;
                ChatSendResult result = Chat.TrySend(
                    session.UserId,
                    channel,
                    packet.Text,
                    hasParty,
                    hasGuild,
                    DateTime.UtcNow,
                    out string text);

                if (result != ChatSendResult.Accepted)
                {
                    SendChatFailure(session, channel, result);
                    return;
                }

                var message = new ChatMessagePacket
                {
                    Channel = (int)channel,
                    SenderUserId = session.UserId,
                    SenderDisplayName = session.DisplayName,
                    Text = text,
                    ZoneName = session.CurrentZoneName,
                    IsSystem = false,
                };

                foreach (GatewaySession recipient in ResolveChatRecipients(session, channel))
                    SendControl(recipient.ClientPeer, message);

                QueueRealtimeChatPublish(channel, session, message);
            }
            catch (Exception ex) when (channel is ChatChannel.Party or ChatChannel.Guild)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("party_chat", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Party chat handler failed: {ex.GetType().Name}");
            }
            finally
            {
                _executingPartyControlHandler = previousPartyScope;
            }
        }

        /// <summary>
        /// Global / Say は chat bus、Party は共有 party bus へ出します。
        /// Party は Redis store の同期 commit 後だけこの経路へ到達します。
        /// </summary>
        private static void QueueRealtimeChatPublish(ChatChannel channel, GatewaySession session, ChatMessagePacket message)
        {
            if (channel == ChatChannel.Party)
            {
                string? partyId = Parties.GetPartyId(session.UserId);
                if (!string.IsNullOrEmpty(partyId))
                    QueuePartyRealtime(PartyRealtimeKind.PartyChat, partyId, userId: session.UserId,
                        text: message.Text, senderDisplayName: session.DisplayName);
                return;
            }
            if (channel == ChatChannel.Guild)
            {
                string? guildId = Guilds.GetGuildId(session.UserId);
                if (!string.IsNullOrEmpty(guildId))
                    PublishGuildRealtime(() => GuildRealtime.PublishChat(guildId, session.UserId, message.Text,
                        senderDisplayName: session.DisplayName));
                return;
            }
            if (channel is not (ChatChannel.Global or ChatChannel.Say))
                return;

            if (_controlTransactionDepth > 0 && !_executingPartyControlHandler)
            {
                DeferredRealtimeEffects.Add(new DeferredRealtimeEffect(
                    DeferredRealtimeEffectKind.ChatPublish, channel, session.UserId, session.CurrentZoneId,
                    message.ZoneName, message.Text, session.CurrentZoneManagerId,
                    SenderDisplayName: session.DisplayName));
                return;
            }

            PublishRealtimeChat(channel, session.UserId, session.CurrentZoneId, message.ZoneName, message.Text,
                session.CurrentZoneManagerId, session.DisplayName);
        }

        private static void PublishRealtimeChat(ChatChannel channel, string senderUserId, int zoneId, string zoneName,
            string text, string zoneManagerId = "", string senderDisplayName = "")
        {
            try
            {
                RealtimeChat.Publish(channel, senderUserId, zoneId, zoneName, text, zoneManagerId, senderDisplayName);
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("chat", "exception").Inc();
                // Redis 障害で本文や接続文字列をログへ混ぜない。ローカル配送済みのメッセージを
                // ここで巻き戻すこともできないため、監視できる失敗として型だけ残す。
                Console.Error.WriteLine($"[ERROR] Cross-gateway chat publish failed: {ex.GetType().Name}");
            }
        }

        /// <summary>callback thread が積んだメッセージを main loop で上限付き配送します。</summary>
        private static void DrainRealtimeMessages()
        {
            const int maxMessagesPerLoop = 128;
            try
            {
                RealtimeChatDispatcher.Drain(
                    RealtimeChat,
                    maxMessagesPerLoop,
                    SessionsByClient.Values,
                    static recipient => recipient.CurrentZoneId,
                    static recipient => recipient.CurrentZoneManagerId,
                    static (recipient, message) => SendControl(recipient.ClientPeer, message));
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("chat_drain", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Realtime chat drain failed: {ex.GetType().Name}");
            }
            try { DrainPartyRealtimeMessages(); }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("party_drain", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Realtime party drain failed: {ex.GetType().Name}");
            }
            try { DrainGuildRealtimeMessages(); }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("guild_drain", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Realtime guild drain failed: {ex.GetType().Name}");
            }
        }

        private static void PublishGuildRealtime(Action publish)
        {
            try { publish(); }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("guild", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Cross-gateway guild publish failed: {ex.GetType().Name}");
            }
        }

        private static void DrainGuildRealtimeMessages()
        {
            DateTime now = DateTime.UtcNow;
            if (_security?.ProgressMode == GatewayProgressMode.Remote)
            {
                DrainRemoteGuildRealtimeMessages(now);
                return;
            }
            GuildRealtime.Drain(128, envelope =>
            {
                switch (envelope.Kind)
                {
                    case GuildRealtimeKind.GuildChanged:
                        QueueGuildRefresh(envelope.GuildId, envelope.Revision);
                        break;
                    case GuildRealtimeKind.GuildChat:
                        QueuePendingGuildChat(envelope);
                        QueueGuildRefresh(envelope.GuildId, envelope.Revision);
                        break;
                    case GuildRealtimeKind.Invite:
                        DeliverCurrentGuildInvite(
                            envelope.UserId, envelope.GuildId, envelope.FromUserId, envelope.Revision, now,
                            deferForGuildRefresh: true);
                        break;
                }
            });

            if (now < _nextGuildReconcileUtc)
                return;
            _nextGuildReconcileUtc = now + GuildReconcileInterval;
            GatewaySession[] localSessions = SessionsByClient.Values.ToArray();
            if (!IsArtifactGuildMembershipRefreshActive() && HasLegacyProgressPersistence() && localSessions.Length > 0)
            {
                QueueArtifactGuildMembershipRefresh(localSessions);
            }

            foreach (GatewaySession session in localSessions)
            {
                string? guildId = Guilds.GetGuildId(session.UserId);
                if (!string.IsNullOrEmpty(guildId))
                    QueueGuildRefresh(guildId, revisionHint: 0);

                if (Guilds.TryGetInvite(session.UserId, now, out GuildInviteRecord invite))
                    DeliverCurrentGuildInvite(
                        session.UserId, invite.GuildId, invite.FromUserId, invite.Revision, now,
                        deferForGuildRefresh: true);
                else
                    LastGuildInviteRevisionBySessionId.Remove(session.SessionId);
            }
        }

        private static void DeliverCurrentGuildInvite(
            string userId, string guildId, string fromUserId, long revision, DateTime now,
            bool deferForGuildRefresh = false)
        {
            if (!TryFindSessionByUserId(userId, out GatewaySession session) ||
                LastGuildInviteRevisionBySessionId.GetValueOrDefault(session.SessionId) == revision)
            {
                return;
            }

            GuildInviteDeliveryDecision decision = GuildInviteDeliveryValidator.Evaluate(
                _composition.GuildInviteStore, Guilds, userId, guildId, fromUserId, revision, now,
                out GuildInviteRecord invite);
            if (decision == GuildInviteDeliveryDecision.NeedsGuildRefresh &&
                deferForGuildRefresh && HasLegacyProgressPersistence())
            {
                QueuePendingGuildInvite(new GuildRealtimeEnvelope(
                    Guid.NewGuid().ToString("N"), Identity.Id, GuildRealtimeKind.Invite,
                    guildId, revision, userId, fromUserId));
                QueueGuildRefresh(guildId, revisionHint: 0);
                return;
            }
            if (decision != GuildInviteDeliveryDecision.Ready)
                return;

            if (SendControl(session.ClientPeer, new GuildInvitePacket
                {
                    GuildId = guildId,
                    GuildName = Guilds.GetSnapshot(guildId, ResolveZoneName, IsUserOnline)?.Name ?? string.Empty,
                    FromUserId = fromUserId,
                    ExpiresInSec = Math.Max(0, (int)Math.Ceiling((invite.ExpiresUtc - now).TotalSeconds)),
                }))
            {
                LastGuildInviteRevisionBySessionId[session.SessionId] = revision;
            }
        }

        private static void QueueGuildRefresh(string guildId, long revisionHint)
        {
            if (string.IsNullOrEmpty(guildId) || !HasLegacyProgressPersistence())
                return;
            if (!GuildRefreshes.TryStart(
                    guildId, revisionHint, GuildProgress.IsInFlight(guildId), out long effectiveRevisionHint))
                return;

            QueueLegacyGuildRefresh(guildId, effectiveRevisionHint);
        }

        private static void QueuePendingGuildChat(GuildRealtimeEnvelope envelope)
        {
            if (_pendingGuildChatCount >= MaxPendingGuildChats)
                return;
            if (!PendingGuildChats.TryGetValue(envelope.GuildId, out Queue<GuildRealtimeEnvelope>? queue))
            {
                queue = new Queue<GuildRealtimeEnvelope>();
                PendingGuildChats[envelope.GuildId] = queue;
            }
            queue.Enqueue(envelope);
            _pendingGuildChatCount++;
        }

        private static void PublishPartyRealtime(PartyRealtimeKind kind, string partyId = "", string userId = "",
            string fromUserId = "", long revision = 0, string text = "", IReadOnlyList<string>? affected = null,
            string senderDisplayName = "")
        {
            try { PartyRealtime.Publish(kind, partyId, userId, fromUserId, revision, text, affected, senderDisplayName); }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("party", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Cross-gateway party publish failed: {ex.GetType().Name}");
            }
        }

        private static void QueuePartyRealtime(PartyRealtimeKind kind, string partyId = "", string userId = "",
            string fromUserId = "", long revision = 0, string text = "", IReadOnlyList<string>? affected = null,
            string senderDisplayName = "")
        {
            if (_controlTransactionDepth > 0 && !_executingPartyControlHandler)
            {
                DeferredRealtimeEffects.Add(new DeferredRealtimeEffect(
                    DeferredRealtimeEffectKind.PartyPublish,
                    PartyKind: kind,
                    PartyId: partyId,
                    UserId: userId,
                    FromUserId: fromUserId,
                    Revision: revision,
                    Text: text,
                    AffectedUserIds: affected?.ToArray() ?? [],
                    SenderDisplayName: senderDisplayName));
                return;
            }

            PublishPartyRealtime(kind, partyId, userId, fromUserId, revision, text, affected, senderDisplayName);
        }

        private static void DrainPartyRealtimeMessages()
        {
            DateTime now = DateTime.UtcNow;
            PartyRealtimeDispatcher.Drain(
                PartyRealtime,
                128,
                Parties,
                now,
                SessionsByClient.Values,
                static session => session.UserId,
                CreatePartyRealtimeState,
                ResolveZoneName,
                (session, invite) =>
                {
                    int remaining = Math.Max(0, (int)Math.Ceiling((invite.ExpiresUtc - now).TotalSeconds));
                    bool delivered = SendControl(session.ClientPeer, new PartyInvitePacket
                    {
                        PartyId = invite.PartyId,
                        FromUserId = invite.FromUserId,
                        ExpiresInSec = remaining,
                    });
                    if (delivered)
                        MarkInviteReconciled(session.SessionId, invite.Revision);
                },
                static (session, state) =>
                {
                    if (SendPartyState(session, state.Snapshot))
                        MarkPartyReconciled(session.SessionId, state.Fingerprint);
                },
                static (session, message) => SendControl(session.ClientPeer, message));

            if (now < _nextPartyReconcileUtc) return;
            _nextPartyReconcileUtc = now + PartyReconcileInterval;
            foreach (GatewaySession session in SessionsByClient.Values.ToArray())
            {
                if (IsRemoteAdmissionStaged(session))
                    continue;
                if (!TryGetPresenceSafe(session.UserId, now, out PlayerPresence ownPresence) ||
                    ownPresence.SessionId != session.SessionId || ownPresence.FencingToken != session.OwnershipFencingToken)
                {
                    if (!TryUpsertPresenceImmediate(session, now)) { StopSessionAfterOwnershipLoss(session); continue; }
                }
                string reconciledPartyId = Parties.GetPartyId(session.UserId) ?? string.Empty;
                string fingerprint = string.Empty;
                if (!string.IsNullOrEmpty(reconciledPartyId) &&
                    TryBuildPartyState(reconciledPartyId, now, out _, out string currentFingerprint, out _))
                    fingerprint = currentFingerprint;
                if (PartyReconcile.NeedsPartyDelivery(session.SessionId, fingerprint))
                {
                    SendLatestPartyStateTo(session.UserId, reconciledPartyId);
                }
                if (Parties.TryGetInvite(session.UserId, out PartyInviteData invite) && invite.ExpiresUtc >= now)
                {
                    if (PartyReconcile.NeedsInviteDelivery(session.SessionId, invite.Revision))
                    {
                        bool delivered = SendControl(session.ClientPeer, new PartyInvitePacket { PartyId = invite.PartyId, FromUserId = invite.FromUserId, ExpiresInSec = Math.Max(0, (int)Math.Ceiling((invite.ExpiresUtc - now).TotalSeconds)) });
                        if (delivered)
                            MarkInviteReconciled(session.SessionId, invite.Revision);
                    }
                }
                else PartyReconcile.ClearInvite(session.SessionId);
            }
        }

        private static void SendLatestPartyStateTo(string userId, string changedPartyId)
        {
            if (!TryFindSessionByUserId(userId, out GatewaySession session)) return;
            string? currentPartyId = Parties.GetPartyId(userId);
            if (string.IsNullOrEmpty(currentPartyId))
            {
                if (SendPartyState(session, PartyService.CreateDisbandedSnapshot(changedPartyId)))
                    MarkPartyReconciled(session.SessionId, string.Empty);
                return;
            }
            if (TryBuildPartyState(currentPartyId, DateTime.UtcNow, out PartySnapshot? snapshot, out string fingerprint, out _))
            {
                if (SendPartyState(session, snapshot!))
                    MarkPartyReconciled(session.SessionId, fingerprint);
            }
        }

        /// <summary>
        /// チャンネルごとの宛先セッションを列挙します。送信者本人も必ず含みます。
        /// </summary>
        /// <param name="sender">送信者のセッション。</param>
        /// <param name="channel">送信先チャンネル。</param>
        /// <returns>配信先セッション。</returns>
        private static IEnumerable<GatewaySession> ResolveChatRecipients(GatewaySession sender, ChatChannel channel)
        {
            switch (channel)
            {
                case ChatChannel.Global:
                    foreach (var session in SessionsByClient.Values)
                        yield return session;
                    break;

                case ChatChannel.Say:
                    // 距離ではなくゾーンで絞る。Gateway は座標を持たないうえ、
                    // 「ゾーンが会話の届く単位」であることをそのまま見せたいため（仕様 3 章）。
                    foreach (var session in SessionsByClient.Values)
                    {
                        if (!string.IsNullOrEmpty(sender.CurrentZoneManagerId) &&
                            string.Equals(session.CurrentZoneManagerId, sender.CurrentZoneManagerId, StringComparison.Ordinal))
                            yield return session;
                    }
                    break;

                case ChatChannel.Party:
                    string? partyId = Parties.GetPartyId(sender.UserId);
                    if (partyId == null)
                        yield break;

                    foreach (string userId in Parties.GetMemberUserIds(partyId))
                    {
                        if (TryFindSessionByUserId(userId, out var member))
                            yield return member;
                    }
                    break;

                case ChatChannel.Guild:
                    string? guildId = Guilds.GetGuildId(sender.UserId);
                    if (guildId == null)
                        yield break;
                    foreach (string userId in Guilds.GetMemberUserIds(guildId))
                    {
                        if (TryFindSessionByUserId(userId, out GatewaySession member))
                            yield return member;
                    }
                    break;
            }
        }

        /// <summary>
        /// 送信できなかった理由を、本人にだけシステムメッセージとして返します。
        /// </summary>
        /// <param name="session">送信者のセッション。</param>
        /// <param name="channel">送信しようとしたチャンネル。</param>
        /// <param name="result">検査結果。</param>
        private static void SendChatFailure(GatewaySession session, ChatChannel channel, ChatSendResult result)
        {
            string reason = ChatService.DescribeFailure(result);
            if (reason.Length == 0)
                return;

            SendControl(session.ClientPeer, new ChatMessagePacket
            {
                Channel = (int)channel,
                SenderUserId = string.Empty,
                Text = reason,
                ZoneName = session.CurrentZoneName,
                IsSystem = true,
            });
        }

        // ---------------------------------------------------------------------
        // パーティ（ガント 50〜52 番 / docs/party-system-spec.md）
        //
        // 編成はゾーンをまたぐ関係なので Gateway が持つ。ゾーンサーバーは一切関与しない。
        // ---------------------------------------------------------------------

        /// <summary>
        /// 招待を受け付け、招待相手へ通知し、編成が変わったパーティへ状態を配信し直します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnPartyInviteRequest(PartyInviteRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out var session))
                return;

            PartyCommandResult result = Parties.Invite(
                session.UserId,
                packet.TargetUserId,
                DateTime.UtcNow,
                out string partyId,
                out bool createdParty);

            if (result != PartyCommandResult.Changed)
            {
                Console.WriteLine($"Party invite rejected: from={session.UserId}, to={packet.TargetUserId}, reason={result}");
                return;
            }

            bool inviteDelivered = false;
            if (TryFindSessionByUserId(packet.TargetUserId, out var target))
            {
                inviteDelivered = SendControl(target.ClientPeer, new PartyInvitePacket
                {
                    PartyId = partyId,
                    FromUserId = session.UserId,
                    ExpiresInSec = (int)PartyService.InviteLifetime.TotalSeconds,
                });
            }
            long inviteRevision = Parties.TryGetInvite(packet.TargetUserId, out PartyInviteData savedInvite) ? savedInvite.Revision : 0;
            if (target != null && inviteDelivered && inviteRevision > 0)
                MarkInviteReconciled(target.SessionId, inviteRevision);
            QueuePartyRealtime(PartyRealtimeKind.Invite, partyId, packet.TargetUserId, session.UserId, inviteRevision);

            // 未所属からの招待では暗黙にパーティが作られるので、招待した本人へも編成を伝える。
            if (createdParty)
                BroadcastPartyState(partyId);

            // 招待した側は候補から相手が消えるため、本人にだけ配り直す。
            SendInviteCandidates(session);
        }

        /// <summary>
        /// 招待への応答を処理します。承諾なら編成を、辞退なら候補一覧だけを配信し直します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnPartyInviteResponse(PartyInviteResponsePacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out var session))
                return;

            PartyCommandResult result = Parties.RespondToInvite(
                session.UserId,
                packet.PartyId,
                packet.Accept,
                DateTime.UtcNow,
                out string inviterUserId,
                out bool partyDisbanded);

            if (result != PartyCommandResult.Changed)
            {
                Console.WriteLine($"Party invite response rejected: user={session.UserId}, party={packet.PartyId}, accept={packet.Accept}, reason={result}");
                return;
            }

            if (packet.Accept)
            {
                BroadcastPartyState(packet.PartyId);
            }
            else
            {
                // 辞退で招待者の「1 人だけのパーティ」が畳まれた場合、招待者の手元にも解散を届ける。
                if (partyDisbanded && TryFindSessionByUserId(inviterUserId, out var inviter))
                    SendPartyState(inviter, PartyService.CreateDisbandedSnapshot(packet.PartyId));
                QueuePartyRealtime(partyDisbanded ? PartyRealtimeKind.PartyRemoved : PartyRealtimeKind.PartyChanged,
                    packet.PartyId, revision: Parties.GetRevision(packet.PartyId), affected: new[] { session.UserId, inviterUserId });
            }

            SendInviteCandidates(session);
            SendInviteCandidatesTo(inviterUserId);
        }

        /// <summary>
        /// 脱退を処理し、残ったメンバーと本人の双方へ結果を配信します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnPartyLeaveRequest(PartyLeaveRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out var session))
                return;

            PartyCommandResult result = Parties.Leave(
                session.UserId,
                IsUserOnline,
                out string partyId,
                out bool disbanded,
                out IReadOnlyList<string> affected);

            if (result != PartyCommandResult.Changed)
                return;

            // 抜けた本人には必ず「所属なし」を届ける（残存メンバーへの配信には含まれないため）。
            SendPartyState(session, PartyService.CreateDisbandedSnapshot(partyId));
            NotifyPartyChange(partyId, disbanded, affected, session.UserId);
            SendInviteCandidatesTo(affected);
        }

        /// <summary>
        /// 追放を処理します。追放された本人にも「所属なし」を届けます。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnPartyKickRequest(PartyKickRequestPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out var session))
                return;

            PartyCommandResult result = Parties.Kick(
                session.UserId,
                packet.TargetUserId,
                IsUserOnline,
                out string partyId,
                out bool disbanded,
                out IReadOnlyList<string> affected);

            if (result != PartyCommandResult.Changed)
            {
                Console.WriteLine($"Party kick rejected: leader={session.UserId}, target={packet.TargetUserId}, reason={result}");
                return;
            }

            if (TryFindSessionByUserId(packet.TargetUserId, out var kicked))
                SendPartyState(kicked, PartyService.CreateDisbandedSnapshot(partyId));

            NotifyPartyChange(partyId, disbanded, affected, packet.TargetUserId);
            SendInviteCandidatesTo(affected);
        }

        /// <summary>
        /// ゾーンが変わったセッションの所属パーティへ、編成（＝各メンバーのゾーン名）を配信し直します。
        /// </summary>
        /// <param name="session">ゾーンが変わったセッション。</param>
        private static void NotifyPartyOfZoneChange(GatewaySession session)
        {
            string? partyId = Parties.GetPartyId(session.UserId);
            if (partyId != null)
                BroadcastPartyState(partyId);
        }

        private static void OnPartyCandidateRequest(PartyCandidateRequestPacket packet, NetPeer peer)
        {
            if (SessionsByClient.TryGetValue(peer, out var session))
                SendInviteCandidates(session);
        }

        /// <summary>
        /// 解散したかどうかで、編成の再配信と解散通知を出し分けます。
        ///
        /// 解散時はサービス側の索引が既に空になっているため、宛先は
        /// 「操作前にそのパーティへ属していた全員」から引く必要があります。
        /// </summary>
        /// <param name="partyId">対象のパーティ ID。</param>
        /// <param name="disbanded">解散した場合は <c>true</c>。</param>
        /// <param name="affectedUserIds">操作前にそのパーティへ属していた全員。</param>
        /// <param name="alreadyNotifiedUserId">別途通知済みのユーザー（抜けた本人・追放された本人）。</param>
        private static void NotifyPartyChange(
            string partyId,
            bool disbanded,
            IReadOnlyList<string> affectedUserIds,
            string alreadyNotifiedUserId)
        {
            if (!disbanded)
            {
                BroadcastPartyState(partyId, publish: false);
                QueuePartyRealtime(PartyRealtimeKind.PartyChanged, partyId, revision: Parties.GetRevision(partyId), affected: affectedUserIds);
                return;
            }

            PartySnapshot disbandedSnapshot = PartyService.CreateDisbandedSnapshot(partyId);
            foreach (string userId in affectedUserIds)
            {
                if (string.Equals(userId, alreadyNotifiedUserId, StringComparison.Ordinal))
                    continue;

                if (TryFindSessionByUserId(userId, out var member))
                    SendPartyState(member, disbandedSnapshot);
            }
            QueuePartyRealtime(PartyRealtimeKind.PartyRemoved, partyId, affected: affectedUserIds);
        }

        /// <summary>
        /// パーティの現在の編成を、全メンバーへ配信します。
        /// </summary>
        /// <param name="partyId">対象のパーティ ID。</param>
        private static PartyRealtimeState? CreatePartyRealtimeState(string partyId)
            => TryBuildPartyState(partyId, DateTime.UtcNow, out PartySnapshot? snapshot, out string fingerprint, out _)
                ? new PartyRealtimeState(snapshot!, fingerprint)
                : null;

        private static bool TryBuildPartyState(
            string partyId,
            DateTime nowUtc,
            out PartySnapshot? snapshot,
            out string fingerprint,
            out long revision)
        {
            snapshot = null;
            fingerprint = string.Empty;
            revision = 0;
            if (!Parties.TryGetParty(partyId, out PartyData? party) || party is null)
                return false;

            revision = party.Revision;
            var members = new List<PartyMemberSnapshot>(party.Members.Count);
            var zoneManagerIds = new List<string>(party.Members.Count);
            for (int index = 0; index < party.Members.Count; index++)
            {
                string userId = party.Members[index];
                bool online;
                string zoneManagerId;
                string zoneName;
                VitalsSnapshot vitals;
                CharacterClass characterClass;
                if (TryFindSessionByUserId(userId, out GatewaySession local))
                {
                    online = true;
                    zoneManagerId = local.CurrentZoneManagerId;
                    zoneName = local.CurrentZoneName;
                    (vitals, characterClass) = ResolveVitals(userId);
                }
                else if (TryGetPresenceSafe(userId, nowUtc, out PlayerPresence presence))
                {
                    online = true;
                    zoneManagerId = presence.ZoneManagerId;
                    zoneName = presence.ZoneName;
                    vitals = new VitalsSnapshot(presence.CurrentHealth, presence.MaxHealth, presence.CurrentMana, presence.MaxMana);
                    characterClass = presence.Class;
                }
                else
                {
                    online = false;
                    zoneManagerId = string.Empty;
                    zoneName = string.Empty;
                    vitals = new VitalsSnapshot(0, 0, 0, 0);
                    characterClass = CharacterClass.Adventurer;
                }

                bool isLeader = string.Equals(userId, party.LeaderUserId, StringComparison.Ordinal);
                members.Add(new PartyMemberSnapshot(index, userId, zoneName, isLeader, online,
                    vitals.CurrentHealth, vitals.MaxHealth, vitals.CurrentMana, vitals.MaxMana, characterClass));
                zoneManagerIds.Add(zoneManagerId);
            }

            snapshot = new PartySnapshot(party.PartyId, party.LeaderUserId, members);
            fingerprint = PartyStateFingerprint.Create(party, snapshot, zoneManagerIds);
            return true;
        }

        private static void MarkPartyReconciled(string sessionId, string fingerprint)
        {
            if (_controlTransactionDepth == 0 || _executingPartyControlHandler)
                PartyReconcile.MarkPartyDelivered(sessionId, fingerprint);
        }

        private static void MarkInviteReconciled(string sessionId, long revision)
        {
            if (_controlTransactionDepth == 0 || _executingPartyControlHandler)
                PartyReconcile.MarkInviteDelivered(sessionId, revision);
        }

        private static void BroadcastPartyState(string partyId, bool publish = true)
        {
            if (!TryBuildPartyState(partyId, DateTime.UtcNow, out PartySnapshot? snapshot, out string fingerprint, out long revision))
                return;

            foreach (PartyMemberSnapshot member in snapshot!.Members)
            {
                if (TryFindSessionByUserId(member.UserId, out var session))
                {
                    if (SendPartyState(session, snapshot))
                        MarkPartyReconciled(session.SessionId, fingerprint);
                }
            }
            if (publish)
                QueuePartyRealtime(PartyRealtimeKind.PartyChanged, partyId, revision: revision, affected: snapshot.Members.Select(x => x.UserId).ToArray());
        }

        /// <summary>
        /// パーティ編成を 1 セッションへ配信します。要約に続けてメンバー明細を送ります。
        /// </summary>
        /// <param name="session">配信先セッション。</param>
        /// <param name="snapshot">配信する編成。</param>
        private static bool SendPartyState(GatewaySession session, PartySnapshot snapshot)
        {
            var packets = new List<object>(snapshot.Members.Count + 1)
            {
                new PartyStatePacket
                {
                    PartyId = snapshot.PartyId,
                    LeaderUserId = snapshot.LeaderUserId,
                    MemberCount = snapshot.Members.Count,
                },
            };

            foreach (PartyMemberSnapshot member in snapshot.Members)
            {
                packets.Add(new PartyMemberStatePacket
                {
                    PartyId = snapshot.PartyId,
                    MemberIndex = member.Index,
                    UserId = member.UserId,
                    ZoneName = member.ZoneName,
                    IsLeader = member.IsLeader,
                    IsOnline = member.IsOnline,
                    CurrentHealth = member.CurrentHealth,
                    MaxHealth = member.MaxHealth,
                    CurrentMana = member.CurrentMana,
                    MaxMana = member.MaxMana,
                    Class = (int)member.Class,
                });
            }

            return DeliveryBatchBoundary.TryDeliver(packets, packet =>
            {
                if (packet is PartyStatePacket state)
                    return SendControl(session.ClientPeer, state);
                return SendControl(session.ClientPeer, (PartyMemberStatePacket)packet);
            });
        }

        /// <summary>
        /// 指定ユーザーへ招待候補を配り直します。
        ///
        /// 全セッションへ一斉配信すると、Bot スウォーム検証（数百接続）で
        /// 参加・退出のたびに接続数の二乗に比例した配信が走るため、対象を関係者だけに絞ります。
        /// 関係のないクライアントは、パネルを開いたときの明示要求で最新化されます。
        /// </summary>
        /// <param name="userId">配信先ユーザー。</param>
        private static void SendInviteCandidatesTo(string userId)
        {
            if (!string.IsNullOrEmpty(userId) && TryFindSessionByUserId(userId, out var session))
                SendInviteCandidates(session);
        }

        /// <summary>指定ユーザー群へ招待候補を配り直します。</summary>
        /// <param name="userIds">配信先ユーザー。</param>
        private static void SendInviteCandidatesTo(IReadOnlyList<string> userIds)
        {
            for (int i = 0; i < userIds.Count; i++)
                SendInviteCandidatesTo(userIds[i]);
        }

        private static void SendInviteCandidates(GatewaySession session)
        {
            IReadOnlyList<string> candidates = Parties.GetInviteCandidates(session.UserId, EnumerateOnlineUserIds());

            for (int i = 0; i < candidates.Count; i++)
            {
                SendControl(session.ClientPeer, new PartyCandidatePacket
                {
                    CandidateIndex = i,
                    CandidateCount = candidates.Count,
                    UserId = candidates[i],
                    ZoneName = ResolveZoneName(candidates[i]),
                });
            }

            // 候補が 0 件になったことも伝えないと、クライアント側に古い一覧が残る。
            if (candidates.Count == 0)
            {
                SendControl(session.ClientPeer, new PartyCandidatePacket
                {
                    CandidateIndex = -1,
                    CandidateCount = 0,
                    UserId = string.Empty,
                    ZoneName = string.Empty,
                });
            }
        }

        // ---------------------------------------------------------------------
        // ギルド（docs/guild-system-spec.md）
        //
        // パーティと違い、1 人になっても解散せず、切断してもマスターを移譲しない。
        // ---------------------------------------------------------------------

        private static bool RejectRemoteUnsupported(NetPeer peer, string reason)
        {
            if (_security.ProgressMode != GatewayProgressMode.Remote) return false;
            if (SessionsByClient.ContainsKey(peer))
                SendControl(peer, new SessionRejectedPacket { Reason = reason });
            return true;
        }

        /// <summary>
        /// ギルドを設立します。テキスト入力 UI がまだ無いため、名前はサーバー側で自動命名します
        /// （docs/guild-system-spec.md 第 5 章）。
        /// </summary>
        private static void OnGuildCreateRequest(GuildCreateRequestPacket packet, NetPeer peer)
        {
            if (RejectRemoteUnsupported(peer, "RemoteGuildUnavailable")) return;
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            GuildCommandResult result = Guilds.Create(
                session.UserId, GuildDefaultName.Create(session.UserId), out string guildId);
            if (result != GuildCommandResult.Changed)
            {
                Console.WriteLine($"Guild create rejected: user={session.UserId}, reason={result}");
                return;
            }

            MarkLegacyGuildDirty(guildId);
            BroadcastGuildState(guildId);

            // 設立で「未所属」でなくなるため、他プレイヤーの勧誘候補から自分が外れる。
            SendGuildCandidatesToOnlineUsers();
        }

        private static void OnGuildInviteRequest(GuildInviteRequestPacket packet, NetPeer peer)
        {
            if (RejectRemoteUnsupported(peer, "RemoteGuildUnavailable")) return;
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            GuildCommandResult result = Guilds.Invite(
                session.UserId,
                packet.TargetUserId,
                DateTime.UtcNow,
                out string guildId,
                out _,
                out long inviteRevision);

            if (result != GuildCommandResult.Changed)
            {
                Console.WriteLine($"Guild invite rejected: from={session.UserId}, to={packet.TargetUserId}, reason={result}");
                return;
            }

            DeliverCurrentGuildInvite(
                packet.TargetUserId, guildId, session.UserId, inviteRevision, DateTime.UtcNow);
            PublishGuildRealtime(() => GuildRealtime.PublishInvite(
                guildId, packet.TargetUserId, session.UserId, inviteRevision));
        }

        private static void OnGuildInviteResponse(GuildInviteResponsePacket packet, NetPeer peer)
        {
            if (RejectRemoteUnsupported(peer, "RemoteGuildUnavailable")) return;
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            GuildCommandResult result = Guilds.RespondToInvite(
                session.UserId,
                packet.GuildId,
                packet.Accept,
                DateTime.UtcNow,
                out _);

            if (result != GuildCommandResult.Changed)
            {
                Console.WriteLine($"Guild invite response rejected: user={session.UserId}, guild={packet.GuildId}, accept={packet.Accept}, reason={result}");
                return;
            }

            if (!packet.Accept)
                return;

            MarkLegacyGuildDirty(packet.GuildId);
            BroadcastGuildState(packet.GuildId);
            SendGuildCandidatesToOnlineUsers();
        }

        private static void OnGuildLeaveRequest(GuildLeaveRequestPacket packet, NetPeer peer)
        {
            if (RejectRemoteUnsupported(peer, "RemoteGuildUnavailable")) return;
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            GuildCommandResult result = Guilds.Leave(
                session.UserId,
                out string guildId,
                out bool disbanded,
                out IReadOnlyList<string> affected);

            if (result != GuildCommandResult.Changed)
                return;

            MarkLegacyGuildDirty(guildId);

            // 抜けた本人へは「未所属」を表す空の状態を送る。
            SendGuildState(session, GuildService.CreateEmptySnapshot(guildId));
            NotifyGuildChange(guildId, disbanded, affected, session.UserId);
            SendGuildCandidatesToOnlineUsers();
        }

        private static void OnGuildKickRequest(GuildKickRequestPacket packet, NetPeer peer)
        {
            if (RejectRemoteUnsupported(peer, "RemoteGuildUnavailable")) return;
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            GuildCommandResult result = Guilds.Kick(
                session.UserId,
                packet.TargetUserId,
                out string guildId,
                out bool disbanded,
                out IReadOnlyList<string> affected);

            if (result != GuildCommandResult.Changed)
            {
                Console.WriteLine($"Guild kick rejected: master={session.UserId}, target={packet.TargetUserId}, reason={result}");
                return;
            }

            MarkLegacyGuildDirty(guildId);

            if (TryFindSessionByUserId(packet.TargetUserId, out GatewaySession kicked))
                SendGuildState(kicked, GuildService.CreateEmptySnapshot(guildId));

            NotifyGuildChange(guildId, disbanded, affected, packet.TargetUserId);
            SendGuildCandidatesToOnlineUsers();
        }

        private static void OnGuildCandidateRequest(GuildCandidateRequestPacket packet, NetPeer peer)
        {
            if (RejectRemoteUnsupported(peer, "RemoteGuildUnavailable")) return;
            if (SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                SendGuildCandidates(session);
        }

        private static bool TryGetRemoteGuildSession(NetPeer peer, out GatewaySession? session)
        {
            session = null;
            return _security?.ProgressMode == GatewayProgressMode.Remote && _remoteGuildRuntime is not null &&
                   SessionsByClient.TryGetValue(peer, out session) && IsCurrentAcceptedRemoteGuildSession(session);
        }

        private static bool IsCurrentAcceptedRemoteGuildSession(GatewaySession? session)
            => session is not null && session.RemoteGuildConsumer is not null && session.ZonePeer is not null &&
               SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? current) && ReferenceEquals(current, session) &&
               Sessions.TryGetSession(session.SessionId, out GatewaySession? indexed) && ReferenceEquals(indexed, session);

        private static GuildCommandRequest RemoteGuildCommand(GatewaySession session, string operation, string operationId,
            string name = "", string guildId = "", string fromUserId = "", long inviteRevision = 0, string targetUserId = "")
        {
            RemoteGuildConsumer consumer = session.RemoteGuildConsumer!.Value;
            return new GuildCommandRequest
            {
                ProtocolVersion = 2, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch,
                AuthSessionId = consumer.AuthSessionId, ConsumerEpoch = consumer.ConsumerEpoch,
                ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId,
                RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, OperationId = operationId,
                Operation = operation, Name = name, GuildId = guildId, FromUserId = fromUserId,
                InviteRevision = inviteRevision, TargetUserId = targetUserId,
            };
        }

        private static void QueueRemoteGuildCommand(GatewaySession session, GuildCommandRequest command)
        {
            if (session.RemoteGuildPostCommand is not null) return;
            if (!GuildProgressClient.ValidCommand(command))
            {
                SendControl(session.ClientPeer, RemoteGuildWire.Terminal(command,
                    new GuildResponse { Outcome = "InvalidInput", OperationId = command.OperationId }));
                return;
            }
            _remoteGuildRuntime!.Mutations.TryBegin(session, command, DateTime.UtcNow);
        }

        private static void OnGuildCreateRequest2(GuildCreateRequest2Packet packet, NetPeer peer)
        {
            if (!TryGetRemoteGuildSession(peer, out GatewaySession? session)) return;
            QueueRemoteGuildCommand(session!, RemoteGuildCommand(session!, "Create", packet.CanonicalOperationId, name: packet.Name));
        }

        private static void OnGuildAcceptInviteRequest2(GuildAcceptInviteRequest2Packet packet, NetPeer peer)
        {
            if (!TryGetRemoteGuildSession(peer, out GatewaySession? session)) return;
            if (session!.RemoteGuildPostCommand is not null) return;
            if (!_remoteGuildRuntime!.Mutations.TryBeginAccept(session!, packet, DateTime.UtcNow) &&
                packet.ProtocolVersion != 2)
                SendControl(peer, new GuildTerminal2Packet { ProtocolVersion = 2, OperationId = packet.CanonicalOperationId, Operation = "AcceptInvite", Outcome = "InvalidInput" });
        }

        private static void OnGuildLeaveRequest2(GuildLeaveRequest2Packet packet, NetPeer peer)
        {
            if (!TryGetRemoteGuildSession(peer, out GatewaySession? session)) return;
            QueueRemoteGuildCommand(session!, RemoteGuildCommand(session!, "Leave", packet.CanonicalOperationId));
        }

        private static void OnGuildKickRequest2(GuildKickRequest2Packet packet, NetPeer peer)
        {
            if (!TryGetRemoteGuildSession(peer, out GatewaySession? session)) return;
            QueueRemoteGuildCommand(session!, RemoteGuildCommand(session!, "Kick", packet.CanonicalOperationId, targetUserId: packet.TargetUserId));
        }

        private static void OnGuildInviteRequest2(GuildInviteRequest2Packet packet, NetPeer peer)
        {
            if (!TryGetRemoteGuildSession(peer, out GatewaySession? session) || packet.ProtocolVersion != 2) return;
            _remoteGuildRuntime!.Reads.TryBeginInviteEligibility(session!, packet);
        }

        private static void OnGuildDeclineInviteRequest2(GuildDeclineInviteRequest2Packet packet, NetPeer peer)
        {
            if (!TryGetRemoteGuildSession(peer, out GatewaySession? session)) return;
            _remoteGuildRuntime!.Reads.TryDecline(session!, packet);
        }

        private static bool TryGetRemoteFriendSession(NetPeer peer, out GatewaySession? session)
        {
            session = null;
            return _security?.ProgressMode == GatewayProgressMode.Remote && _remoteFriendRuntime is not null &&
                   SessionsByClient.TryGetValue(peer, out session) && IsCurrentAcceptedRemoteFriendSession(session);
        }

        private static bool IsCurrentAcceptedRemoteFriendSession(GatewaySession? session)
            => session is not null && session.RemoteFriendConsumer is not null && session.ZonePeer is not null &&
               SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? current) && ReferenceEquals(current, session) &&
               Sessions.TryGetSession(session.SessionId, out GatewaySession? indexed) && ReferenceEquals(indexed, session);

        private static void OnFriendRequest(FriendRequestPacket packet, NetPeer peer)
        {
            if (!TryGetRemoteFriendSession(peer, out GatewaySession? session)) return;
            if (packet.ProtocolVersion != 1)
            {
                SendControl(peer, new FriendOperationResultPacket { ProtocolVersion = 1, OperationId = packet.OperationId, Operation = packet.Operation, Outcome = "InvalidInput" });
                return;
            }
            RemoteFriendConsumer consumer = session!.RemoteFriendConsumer!.Value;
            var command = new FriendCommandRequest
            {
                ProtocolVersion = 1, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch, AuthSessionId = consumer.AuthSessionId,
                ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId,
                RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, OperationId = packet.OperationId, Operation = packet.Operation,
                TargetUserId = packet.TargetUserId, ExpectedPairRevision = packet.ExpectedPairRevision,
            };
            if (!FriendProgressClient.ValidCommand(command))
            {
                SendControl(peer, new FriendOperationResultPacket { ProtocolVersion = 1, OperationId = packet.OperationId, Operation = packet.Operation, Outcome = "InvalidInput" });
                return;
            }
            _remoteFriendRuntime!.TryBeginCommand(session, command);
        }

        private static void OnFriendSnapshotRequest(FriendSnapshotRequestPacket packet, NetPeer peer)
        {
            if (packet.ProtocolVersion == 1 && TryGetRemoteFriendSession(peer, out GatewaySession? session)) _remoteFriendRuntime!.TryBeginOwnSnapshot(session!);
        }

        private static void OnFriendCandidateRequest(FriendCandidateRequestPacket packet, NetPeer peer)
        {
            if (packet.ProtocolVersion == 1 && TryGetRemoteFriendSession(peer, out GatewaySession? session)) SendRemoteFriendCandidates(session!);
        }

        /// <summary>ゾーン移動時に、ギルド一覧のゾーン名表示を更新します。</summary>
        private static void NotifyGuildOfZoneChange(GatewaySession session)
        {
            string? guildId = Guilds.GetGuildId(session.UserId);
            if (guildId != null)
                BroadcastGuildState(guildId);
        }

        /// <summary>
        /// 解散したかどうかで、状態の再配信と解散通知を出し分けます。
        /// 解散時はサービス側の索引が空になっているため、宛先は操作前の顔ぶれから引きます。
        /// </summary>
        private static void NotifyGuildChange(
            string guildId,
            bool disbanded,
            IReadOnlyList<string> affectedUserIds,
            string alreadyNotifiedUserId)
        {
            if (!disbanded)
            {
                BroadcastGuildState(guildId);
                return;
            }

            GuildSnapshot emptySnapshot = GuildService.CreateEmptySnapshot(guildId);
            foreach (string userId in affectedUserIds)
            {
                if (string.Equals(userId, alreadyNotifiedUserId, StringComparison.Ordinal))
                    continue;

                if (TryFindSessionByUserId(userId, out GatewaySession member))
                    SendGuildState(member, emptySnapshot);
            }
        }

        /// <summary>ギルドの現在の状態を、接続中の全メンバーへ配信します。</summary>
        private static void BroadcastGuildState(string guildId)
        {
            GuildSnapshot? snapshot = Guilds.GetSnapshot(guildId, ResolveZoneName, IsUserOnline);
            if (snapshot == null)
                return;

            foreach (GuildMemberSnapshot member in snapshot.Members)
            {
                if (TryFindSessionByUserId(member.UserId, out GatewaySession session))
                    SendGuildState(session, snapshot);
            }
        }

        /// <summary>参加直後に、所属ギルドがあればその状態を配信します。</summary>
        private static void SendOwnGuildState(GatewaySession session)
        {
            string? guildId = Guilds.GetGuildId(session.UserId);
            if (guildId == null)
                return;

            GuildSnapshot? snapshot = Guilds.GetSnapshot(guildId, ResolveZoneName, IsUserOnline);
            if (snapshot != null)
                SendGuildState(session, snapshot);
        }

        /// <summary>ギルドの状態を 1 セッションへ配信します。要約に続けてメンバー明細を送ります。</summary>
        private static void SendGuildState(GatewaySession session, GuildSnapshot snapshot)
        {
            SendControl(session.ClientPeer, new GuildStatePacket
            {
                GuildId = snapshot.GuildId,
                Name = snapshot.Name,
                MasterUserId = snapshot.MasterUserId,
                MemberCount = snapshot.Members.Count,
            });

            foreach (GuildMemberSnapshot member in snapshot.Members)
            {
                SendControl(session.ClientPeer, new GuildMemberStatePacket
                {
                    GuildId = snapshot.GuildId,
                    MemberIndex = member.Index,
                    UserId = member.UserId,
                    ZoneName = member.ZoneName,
                    IsMaster = member.IsMaster,
                    IsOnline = member.IsOnline,
                });
            }
        }

        /// <summary>
        /// 勧誘候補を接続中の全員へ配り直します。所属状況が変わると、
        /// 他プレイヤーの候補一覧からも出入りするため。
        /// </summary>
        private static void SendGuildCandidatesToOnlineUsers()
        {
            foreach (GatewaySession session in SessionsByClient.Values.ToArray())
                SendGuildCandidates(session);
        }

        private static void SendGuildCandidates(GatewaySession session)
        {
            IReadOnlyList<string> candidates = Guilds.GetInviteCandidates(session.UserId, EnumerateOnlineUserIds());

            for (int i = 0; i < candidates.Count; i++)
            {
                SendControl(session.ClientPeer, new GuildCandidatePacket
                {
                    CandidateIndex = i,
                    CandidateCount = candidates.Count,
                    UserId = candidates[i],
                    ZoneName = ResolveZoneName(candidates[i]),
                });
            }

            // 候補が 0 件になったことも伝えないと、クライアント側に古い一覧が残る。
            if (candidates.Count == 0)
            {
                SendControl(session.ClientPeer, new GuildCandidatePacket
                {
                    CandidateIndex = -1,
                    CandidateCount = 0,
                    UserId = string.Empty,
                    ZoneName = string.Empty,
                });
            }
        }

        private static IEnumerable<string> EnumerateOnlineUserIds()
        {
            foreach (PlayerPresence presence in ListLivePresenceSafe(DateTime.UtcNow))
                if (!IsNormalDisconnectUserPending(presence.UserId)) yield return presence.UserId;
        }

        private static bool IsUserOnline(string userId)
            => !IsNormalDisconnectUserPending(userId) &&
                (TryFindSessionByUserId(userId, out _) || TryGetPresenceSafe(userId, DateTime.UtcNow, out _));

        private static string ResolveZoneName(string userId)
            => TryFindSessionByUserId(userId, out var session) ? session.CurrentZoneName :
               TryGetPresenceSafe(userId, DateTime.UtcNow, out PlayerPresence presence) ? presence.ZoneName : string.Empty;

        /// <summary>
        /// UserId から接続中セッションを探します。同一ユーザーの多重接続は想定していません。
        /// </summary>
        /// <param name="userId">探すユーザー。</param>
        /// <param name="found">見つかったセッション。</param>
        /// <returns>見つかった場合は <c>true</c>。</returns>
        private static bool TryFindSessionByUserId(string userId, out GatewaySession found)
        {
            foreach (var session in SessionsByClient.Values)
            {
                if (string.Equals(session.UserId, userId, StringComparison.Ordinal))
                {
                    found = session;
                    return true;
                }
            }

            found = null!;
            return false;
        }

        // ---------------------------------------------------------------------
        // クエスト（ガント 45〜49 番 / docs/quest-system-spec.md）
        //
        // 進行の判定はここ（Gateway）に集約する。セッションの生存期間＝接続の生存期間なので、
        // ゾーンを跨いでも進行が切れず、境界での二重計上も起きない。
        // ---------------------------------------------------------------------

        /// <summary>
        /// ゾーンから届いた撃破報告を、そのセッションのユーザーのクエスト進行へ反映します。
        /// 登録済みゾーン以外からの報告は、進行の偽装を防ぐため無視します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnQuestKillEvent(QuestKillEventPacket packet, NetPeer peer)
        {
            if (_security.ProgressMode == GatewayProgressMode.Remote)
                return; // 5F durable zone-event bridge owns rewards; never fall through to mutable Gateway progress.
            if (!ZonesByPeer.TryGetValue(peer, out ZoneConnection? sourceZone))
                return;

            if (!Sessions.TryGetSession(packet.SessionId, out var session))
                return;

            if (string.Equals(packet.EnemyId, "enemy_trail_guardian", StringComparison.Ordinal))
            {
                HandleGuardianKillEvent(packet, peer, sourceZone, session);
                return;
            }

            // 経験値・クエスト進行・ドロップ・図鑑がまとめて動く。応答より先に保存候補へ入れる。
            MarkLegacyPlayerDirty(session.UserId);

            if (QuestProgress.IsEnabled)
                SendQuestUpdates(session, QuestProgress.ApplyKill(session.UserId, packet.EnemyId));

            if (packet.ExperienceReward > 0)
            {
                int prevLevel = Statuses.GetSnapshot(session.UserId).Level;
                StatusSnapshot newStatus = Statuses.GrantExperience(session.UserId, packet.ExperienceReward);
                SendStatusState(session);
                SendAllSkillStates(session);
                if (newStatus.Level != prevLevel)
                    SyncPlayerCombatStatsToZone(session);
                SendExperienceActivityLog(session, packet.ExperienceReward);
            }

            Compendium.RecordKill(session.UserId, packet.EnemyId);
            string dropItemId = ResolveEnemyDrop(packet.EnemyId);
            if (Inventories.Grant(session.UserId, dropItemId, 1) == InventoryCommandResult.Changed &&
                Inventories.TryGetItem(dropItemId, out ItemDefinition item))
            {
                Compendium.DiscoverItem(session.UserId, item);
                SendAllInventorySlots(session);
                SendItemActivityLog(session, item, 1);
            }
            SendCompendiumState(session);
        }

        /// <summary>
        /// ゾーンから届いたプレイヤーの HP を取り込み、変化していればパーティへ配り直します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">通信相手の peer（ゾーンサーバー）。</param>
        private static void OnPlayerVitalsReport(PlayerVitalsReportPacket packet, NetPeer peer)
        {
            if (_security.ProgressMode == GatewayProgressMode.Remote)
            {
                if (Sessions.TryGetSession(packet.SessionId, out GatewaySession? remote) && remote.ZonePeer == peer && remote.RemoteProgressSnapshot?.Status is not null &&
                    TryProjectRemoteCombat(remote.RemoteProgressSnapshot.Status.Level, out int maxHealth, out _, out _))
                {
                    remote.RemoteMaximumHealth = maxHealth;
                    remote.RemoteCurrentHealth = Math.Clamp(packet.CurrentHealth, 0, maxHealth);
                }
                return;
            }
            if (!ZonesByPeer.ContainsKey(peer))
                return;

            if (!Sessions.TryGetSession(packet.SessionId, out var session))
                return;

            if (!Vitals.ReportHealth(session.UserId, packet.CurrentHealth, packet.MaxHealth))
                return;

            // 本人の HUD は常に更新する。パーティ未所属でも自分の HP は出るため。
            SendStatusState(session);
            QueuePresenceRefreshAfterCommit(session, DateTime.UtcNow);

            // パーティに居ないなら他に配る相手が居ないので、ここで終わる。
            string? partyId = Parties.GetPartyId(session.UserId);
            if (!string.IsNullOrEmpty(partyId))
                BroadcastPartyState(partyId);
        }

        /// <summary>
        /// 職の変更要求を処理し、本人へステータスを、パーティが有れば全員へ編成を配り直します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">通信相手の peer。</param>
        private static void OnCharacterClassChangeRequest(CharacterClassChangeRequestPacket packet, NetPeer peer)
        {
            Console.WriteLine($"[DBG-CLASSCHANGE] received class={packet.Class} progressMode={_security?.ProgressMode} peerEndPoint={peer.Address}");
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "SetCharacterClass", CharacterClass = packet.Class }))
            {
                Console.WriteLine("[DBG-CLASSCHANGE] handed off to remote command queue (see RemoteCommandQueueObserverForTests)");
                return;
            }
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session))
            {
                Console.WriteLine("[DBG-CLASSCHANGE] dropped: no GatewaySession registered for this peer");
                return;
            }

            Statuses.SetClass(session.UserId, (CharacterClass)packet.Class);
            SendStatusState(session);
            QueuePresenceRefreshAfterCommit(session, DateTime.UtcNow);
            Console.WriteLine($"[DBG-CLASSCHANGE] applied: user={session.UserId} class={packet.Class}");

            string? partyId = Parties.GetPartyId(session.UserId);
            if (!string.IsNullOrEmpty(partyId))
                BroadcastPartyState(partyId);
        }

        /// <summary>
        /// パーティ配信で使う生存値と職を解決します。
        /// 上限はレベル由来なので、読み出しのたびに最新のレベルから合わせ直します。
        /// </summary>
        /// <param name="userId">対象ユーザー。</param>
        /// <returns>生存値と職。</returns>
        private static (VitalsSnapshot Vitals, CharacterClass Class) ResolveVitals(string userId)
        {
            StatusSnapshot status = Statuses.GetSnapshot(userId);
            Vitals.ApplyDerivedMaximums(userId, status.MaxHealth, status.MaxMana);
            return (Vitals.GetSnapshot(userId), status.Class);
        }

        /// <summary>
        /// クライアントからの受注要求を処理し、状態が変わったクエストだけを配信し直します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnQuestAcceptRequest(QuestAcceptRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "AcceptQuest", QuestId = packet.QuestId })) return;
            if (!TryGetClientSession(peer, out var session))
                return;
            // 冒険 Zone では固定地点操作 (permit + Zone 検証) だけを受け付け、旧 packet は終端消費せず無視する。
            if (IsAdventureMode(session))
                return;

            QuestCommandResult result = QuestProgress.Accept(session.UserId, packet.QuestId);
            LogQuestCommand(session, "accept", packet.QuestId, result);
            if (result == QuestCommandResult.Changed)
                SendQuestState(session, packet.QuestId);
        }

        /// <summary>
        /// クライアントからの放棄要求を処理します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnQuestAbandonRequest(QuestAbandonRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "AbandonQuest", QuestId = packet.QuestId })) return;
            if (!TryGetClientSession(peer, out var session))
                return;

            QuestCommandResult result = QuestProgress.Abandon(session.UserId, packet.QuestId);
            LogQuestCommand(session, "abandon", packet.QuestId, result);
            if (result == QuestCommandResult.Changed)
                SendQuestState(session, packet.QuestId);
        }

        /// <summary>
        /// クライアントからの報酬受取要求を処理し、確定した報酬も通知します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">送信元 peer。</param>
        private static void OnQuestClaimRequest(QuestClaimRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "ClaimQuestReward", QuestId = packet.QuestId })) return;
            if (!TryGetClientSession(peer, out var session))
                return;
            // 冒険 Zone では固定地点操作 (permit + Zone 検証) だけを受け付け、旧 packet は終端消費せず無視する。
            if (IsAdventureMode(session))
                return;

            QuestCommandResult result = QuestProgress.Claim(
                session.UserId,
                packet.QuestId,
                out int grantedExperience,
                out int totalExperience);
            LogQuestCommand(session, "claim", packet.QuestId, result);

            if (result != QuestCommandResult.Changed)
                return;

            SendQuestState(session, packet.QuestId);
            SendControl(session.ClientPeer, new QuestRewardGrantedPacket
            {
                QuestId = packet.QuestId,
                Experience = grantedExperience,
                TotalExperience = totalExperience,
            });

            // Status は Quest の内部カウンタとは独立した経験値を持つ（docs/status-system-spec.md 第 2 章）。
            int prevLevel = Statuses.GetSnapshot(session.UserId).Level;
            StatusSnapshot newStatus = Statuses.GrantExperience(session.UserId, grantedExperience);
            SendStatusState(session);

            // レベルが上がっていれば解放されたスキルがあるため、配り直す（docs/skill-system-spec.md 4 章）。
            SendAllSkillStates(session);
            if (newStatus.Level != prevLevel)
                SyncPlayerCombatStatsToZone(session);
            if (grantedExperience > 0)
                SendExperienceActivityLog(session, grantedExperience);
        }

        /// <summary>
        /// クライアント peer からセッションを解決します。クエスト機能が無効なら常に失敗させます。
        /// </summary>
        /// <param name="peer">クライアント peer。</param>
        /// <param name="session">解決したセッション。</param>
        /// <returns>解決できた場合は <c>true</c>。</returns>
        private static bool TryGetClientSession(NetPeer peer, out GatewaySession session)
        {
            session = null!;
            return QuestProgress.IsEnabled && SessionsByClient.TryGetValue(peer, out session!);
        }

        /// <summary>
        /// 指定ユーザーの全クエスト状態を配信します。セッション確立直後の同期に使います。
        /// </summary>
        /// <param name="session">配信先セッション。</param>
        private static void SendAllQuestStates(GatewaySession session)
        {
            if (!QuestProgress.IsEnabled)
                return;

            foreach (QuestSnapshot snapshot in QuestProgress.GetAllSnapshots(session.UserId))
                SendQuestSnapshot(session, snapshot);
        }

        /// <summary>
        /// 状態が変化したクエストだけを配信し直します。
        /// </summary>
        /// <param name="session">配信先セッション。</param>
        /// <param name="questIds">変化したクエスト ID の一覧。</param>
        private static void SendQuestUpdates(GatewaySession session, IReadOnlyList<string> questIds)
        {
            for (int i = 0; i < questIds.Count; i++)
                SendQuestState(session, questIds[i]);
        }

        private static void SendQuestState(GatewaySession session, string questId)
        {
            QuestSnapshot? snapshot = QuestProgress.GetSnapshot(session.UserId, questId);
            if (snapshot != null)
                SendQuestSnapshot(session, snapshot);
        }

        /// <summary>
        /// クエスト 1 件の状態と、その目的の進行を順に配信します。
        /// </summary>
        /// <param name="session">配信先セッション。</param>
        /// <param name="snapshot">配信する状態。</param>
        private static void SendQuestSnapshot(GatewaySession session, QuestSnapshot snapshot)
        {
            SendControl(session.ClientPeer, new QuestStatePacket
            {
                QuestId = snapshot.QuestId,
                Status = (int)snapshot.Status,
                Title = snapshot.Title,
                Summary = snapshot.Summary,
                ObjectiveCount = snapshot.Objectives.Count,
                RewardExperience = snapshot.RewardExperience,
                CanAccept = snapshot.CanAccept,
                CanAbandon = snapshot.CanAbandon,
                UnavailableReason = snapshot.UnavailableReason,
                RequesterNodeId = snapshot.RequesterNodeId,
                NextObjective = snapshot.NextObjective,
            });

            foreach (QuestObjectiveSnapshot objective in snapshot.Objectives)
            {
                SendControl(session.ClientPeer, new QuestObjectiveStatePacket
                {
                    QuestId = snapshot.QuestId,
                    ObjectiveIndex = objective.Index,
                    Description = objective.Description,
                    Progress = objective.Progress,
                    Required = objective.Required,
                });
            }
        }

        private static void LogQuestCommand(GatewaySession session, string command, string questId, QuestCommandResult result)
        {
            if (result == QuestCommandResult.Changed)
                return;

            Console.WriteLine($"Quest {command} rejected: user={session.UserId}, quest={questId}, reason={result}");
        }

        // ---------------------------------------------------------------------
        // インベントリ / 装備 / ショップ（docs/item-inventory-system-spec.md）
        //
        // 状態はここ（Gateway）に集約する。ゾーンサーバーは一切関与しない。
        // ---------------------------------------------------------------------

        private static void OnInventoryUseRequest(InventoryUseRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "UseItem", SlotIndex = packet.SlotIndex })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;

            InventoryCommandResult result = Inventories.Use(session.UserId, packet.SlotIndex);
            LogInventoryCommand(session, "use", result);
            if (result == InventoryCommandResult.Changed)
                SendInventorySlot(session, packet.SlotIndex);
        }

        private static void OnInventoryDiscardRequest(InventoryDiscardRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "DiscardItem", SlotIndex = packet.SlotIndex, Count = packet.Count })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;

            if (!TryGetLegacyPositiveCount(packet.Count, out int count))
                return;

            InventoryCommandResult result = Inventories.Discard(session.UserId, packet.SlotIndex, count);
            LogInventoryCommand(session, "discard", result);
            if (result == InventoryCommandResult.Changed)
                SendInventorySlot(session, packet.SlotIndex);
        }

        private static void OnCraftRequest(CraftRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "Craft", RecipeId = packet.RecipeId })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;
            // 冒険 Zone では固定地点操作 (permit + Zone 検証) だけを受け付け、旧 packet は終端消費せず無視する。
            if (IsAdventureMode(session))
                return;

            Inventories.TryGetRecipe(packet.RecipeId, out RecipeDefinition recipe);
            InventoryCommandResult result = Inventories.Craft(session.UserId, packet.RecipeId);
            LogInventoryCommand(session, "craft", result);
            if (result != InventoryCommandResult.Changed)
                return;

            SendAllInventorySlots(session);
            if (recipe != null && Inventories.TryGetItem(recipe.ResultItemId, out ItemDefinition craftedItem))
            {
                Compendium.DiscoverItem(session.UserId, craftedItem);
                SendItemActivityLog(session, craftedItem, recipe.ResultCount);
            }
            SendCompendiumState(session);
        }

        private static void OnGatherRequest(GatherRequestPacket packet, NetPeer peer)
        {
            if (SessionsByClient.TryGetValue(peer, out GatewaySession? diagnosticSession))
                TraceStarterTownGatherFlow(diagnosticSession.SessionId, packet.CommandEpoch, packet.Sequence,
                    packet.GatherNodeId, "ingress", "parsed");
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "Gather", GatherNodeId = packet.GatherNodeId })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;
            // 冒険 Zone では固定地点操作 (permit + Zone 検証) だけを受け付け、旧 packet は終端消費せず無視する。
            if (IsAdventureMode(session))
                return;

            if (!GatherService.TryResolveNode(packet.GatherNodeId, out string materialId))
            {
                SendControl(session.ClientPeer, new GatherResultPacket
                {
                    MaterialId = string.Empty,
                    Result = (int)GatherResult.UnknownMaterial,
                    GrantedCount = 0,
                });
                return;
            }

            GatherResult gatherResult = Gatherer.TryGather(session.UserId, materialId, DateTime.UtcNow, out float cooldownSeconds);
            if (gatherResult == GatherResult.Granted)
            {
                InventoryCommandResult grantResult = Inventories.Grant(session.UserId, materialId, 1);
                if (grantResult == InventoryCommandResult.Changed && Inventories.TryGetItem(materialId, out ItemDefinition item))
                {
                    Compendium.DiscoverItem(session.UserId, item);
                    SendAllInventorySlots(session);
                    SendItemActivityLog(session, item, 1);
                }
                else
                {
                    gatherResult = GatherResult.InventoryFull;
                    cooldownSeconds = 0f;
                }
            }

            SendControl(session.ClientPeer, new GatherResultPacket
            {
                MaterialId = materialId,
                Result = (int)gatherResult,
                GrantedCount = gatherResult == GatherResult.Granted ? 1 : 0,
                RemainingCooldownSeconds = cooldownSeconds,
            });
            SendCompendiumState(session);
        }

        private static void OnEquipmentEquipRequest(EquipmentEquipRequestPacket packet, NetPeer peer)
        {
            // Adventure Zone の装備は remote でも permit / sequence 台帳で一度だけ確定するため、
            // 通常の remote command queue より先に adventure 経路へ振り分ける。
            if (TryGetRemoteAdventureSession(peer, out GatewaySession? adventureSession))
            {
                HandleAdventureEquip(adventureSession, packet);
                return;
            }
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "Equip", SlotIndex = packet.SlotIndex })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;

            if (IsAdventureMode(session))
            {
                HandleAdventureEquip(session, packet);
                return;
            }

            InventoryCommandResult result = Inventories.Equip(session.UserId, packet.SlotIndex);
            LogInventoryCommand(session, "equip", result);
            if (result != InventoryCommandResult.Changed)
                return;

            SendInventorySlot(session, packet.SlotIndex);
            SendAllEquipmentStates(session);
        }

        private static void OnEquipmentUnequipRequest(EquipmentUnequipRequestPacket packet, NetPeer peer)
        {
            if (TryGetRemoteAdventureSession(peer, out GatewaySession? adventureSession))
            {
                HandleAdventureUnequip(adventureSession, packet);
                return;
            }
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "Unequip", EquipmentSlot = packet.EquipSlot })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;

            if (IsAdventureMode(session))
            {
                HandleAdventureUnequip(session, packet);
                return;
            }

            var equipSlot = (EquipmentSlot)packet.EquipSlot;
            InventoryCommandResult result = Inventories.Unequip(session.UserId, equipSlot);
            LogInventoryCommand(session, "unequip", result);
            if (result != InventoryCommandResult.Changed)
                return;

            SendAllInventorySlots(session);
            SendAllEquipmentStates(session);
        }

        private static void OnShopBuyRequest(ShopBuyRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "Buy", ItemId = packet.ItemId, Count = packet.Count })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;

            if (!TryGetLegacyPositiveCount(packet.Count, out int count))
                return;

            InventoryCommandResult result = Inventories.Buy(session.UserId, packet.ItemId, count);
            LogInventoryCommand(session, "buy", result);
            if (result != InventoryCommandResult.Changed)
                return;

            SendAllInventorySlots(session);
            SendCurrencyState(session);
            if (Inventories.TryGetItem(packet.ItemId, out ItemDefinition purchasedItem))
                SendItemActivityLog(session, purchasedItem, count);
        }

        private static void OnShopSellRequest(ShopSellRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "Sell", SlotIndex = packet.SlotIndex, Count = packet.Count })) return;
            if (!TryGetInventorySession(peer, out var session))
                return;

            if (!TryGetLegacyPositiveCount(packet.Count, out int count))
                return;

            InventoryCommandResult result = Inventories.Sell(session.UserId, packet.SlotIndex, count);
            LogInventoryCommand(session, "sell", result);
            if (result != InventoryCommandResult.Changed)
                return;

            SendInventorySlot(session, packet.SlotIndex);
            SendCurrencyState(session);
        }

        /// <summary>
        /// クライアント peer からセッションを解決します。インベントリ機能が無効なら常に失敗させます。
        /// </summary>
        private static bool TryGetInventorySession(NetPeer peer, out GatewaySession session)
        {
            session = null!;
            return Inventories.IsEnabled && SessionsByClient.TryGetValue(peer, out session!);
        }

        /// <summary>
        /// 指定ユーザーのインベントリ・装備・所持金・ショップカタログを一括配信します。
        /// セッション確立直後の同期に使います。
        /// </summary>
        private static void SendAllInventoryState(GatewaySession session)
        {
            if (!Inventories.IsEnabled)
                return;

            SendAllInventorySlots(session);
            SendAllEquipmentStates(session);
            SendCurrencyState(session);
            SendShopCatalog(session);
            SendItemDisplayCatalog(session);
            SendRecipeState(session);
            SendCompendiumState(session);
        }

        /// <summary>
        /// 購入可否に関係なく、所持品・装備表示に必要な定義（表示名・分類・防御値）を配る。
        /// ショップ一覧は購入可能品だけなので、非売品の表示用にはこちらを使う。
        /// </summary>
        private static void SendItemDisplayCatalog(GatewaySession session)
        {
            foreach (ItemDefinition item in Inventories.CatalogItems)
            {
                SendControl(session.ClientPeer, new ItemDisplayEntryPacket
                {
                    ItemId = item.Id,
                    Name = item.Name,
                    Category = (int)item.Category,
                    EquipSlot = item.EquipSlot.HasValue ? (int)item.EquipSlot.Value : -1,
                    MaxStack = item.MaxStack,
                    FlatDefense = item.FlatDefense,
                });
            }
        }

        private static void SendAllInventorySlots(GatewaySession session)
        {
            foreach (InventorySlotSnapshot slot in Inventories.GetSlotSnapshots(session.UserId))
            {
                SendControl(session.ClientPeer, new InventorySlotStatePacket
                {
                    SlotIndex = slot.SlotIndex,
                    ItemId = slot.ItemId,
                    Count = slot.Count,
                });
            }
        }

        private static void SendInventorySlot(GatewaySession session, int slotIndex)
        {
            IReadOnlyList<InventorySlotSnapshot> slots = Inventories.GetSlotSnapshots(session.UserId);
            if (slotIndex < 0 || slotIndex >= slots.Count)
                return;

            InventorySlotSnapshot slot = slots[slotIndex];
            SendControl(session.ClientPeer, new InventorySlotStatePacket
            {
                SlotIndex = slot.SlotIndex,
                ItemId = slot.ItemId,
                Count = slot.Count,
            });
        }

        private static void SendAllEquipmentStates(GatewaySession session)
        {
            foreach (EquipmentSlotSnapshot equipment in Inventories.GetEquipmentSnapshots(session.UserId))
            {
                SendControl(session.ClientPeer, new EquipmentSlotStatePacket
                {
                    EquipSlot = (int)equipment.Slot,
                    ItemId = equipment.ItemId,
                });
            }
        }

        private static void SendCurrencyState(GatewaySession session)
        {
            SendControl(session.ClientPeer, new CurrencyStatePacket
            {
                Gold = Inventories.GetGold(session.UserId),
            });
        }

        private static void SendShopCatalog(GatewaySession session)
        {
            foreach (ItemDefinition item in Inventories.ShopCatalog)
            {
                SendControl(session.ClientPeer, new ShopCatalogEntryPacket
                {
                    ItemId = item.Id,
                    Name = item.Name,
                    Category = (int)item.Category,
                    EquipSlot = item.EquipSlot.HasValue ? (int)item.EquipSlot.Value : -1,
                    BuyPrice = item.BuyPrice,
                    SellPrice = item.SellPrice,
                    MaxStack = item.MaxStack,
                    FlatDefense = item.FlatDefense,
                    CanPurchase = item.CanPurchase,
                });
            }
        }

        private static void SendRecipeState(GatewaySession session)
        {
            foreach (RecipeSnapshot recipe in Inventories.GetRecipes())
            {
                SendControl(session.ClientPeer, new RecipeStatePacket
                {
                    RecipeId = recipe.RecipeId,
                    Name = recipe.Name,
                    ResultItemId = recipe.ResultItemId,
                    ResultCount = recipe.ResultCount,
                    IngredientCount = recipe.Ingredients.Count,
                });
                for (int index = 0; index < recipe.Ingredients.Count; index++)
                {
                    RecipeIngredient ingredient = recipe.Ingredients[index];
                    SendControl(session.ClientPeer, new RecipeIngredientStatePacket { RecipeId = recipe.RecipeId, IngredientIndex = index, ItemId = ingredient.ItemId, Count = ingredient.Count });
                }
            }
        }

        private static void SendCompendiumState(GatewaySession session)
        {
            foreach (CompendiumSnapshot entry in Compendium.GetSnapshots(session.UserId, Inventories.ShopCatalog))
            {
                SendControl(session.ClientPeer, new CompendiumEntryStatePacket { EntryId = entry.EntryId, IsEnemy = entry.IsEnemy, Name = entry.Name, IsDiscovered = entry.IsDiscovered, KillCount = entry.KillCount });
            }
        }


        private static void LogInventoryCommand(GatewaySession session, string command, InventoryCommandResult result)
        {
            if (result == InventoryCommandResult.Changed)
                return;

            Console.WriteLine($"Inventory {command} rejected: user={session.UserId}, reason={result}");
        }

        /// <summary>v2 wire の long count を legacy int service へ渡す前に厳密に検証します。</summary>
        private static bool TryGetLegacyPositiveCount(long count, out int legacyCount)
        {
            legacyCount = 0;
            if (count <= 0 || count > int.MaxValue)
                return false;

            legacyCount = (int)count;
            return true;
        }

        /// <summary>
        /// 取得が成功した業務経路だけが呼び出す本人向けログです。SendControl の既存保留境界に
        /// 載るため、保存が失敗した操作ではクライアントへ届きません。
        /// </summary>
        private static void SendItemActivityLog(GatewaySession session, ItemDefinition item, int amount)
        {
            if (amount <= 0)
                return;

            SendControl(session.ClientPeer, new ActivityLogPacket
            {
                Kind = (int)ActivityLogKind.Item,
                Label = item.Name,
                ItemName = item.Name,
                Amount = amount,
            });
        }

        private static void SendExperienceActivityLog(GatewaySession session, int amount)
        {
            if (amount <= 0)
                return;

            SendControl(session.ClientPeer, new ActivityLogPacket
            {
                Kind = (int)ActivityLogKind.Experience,
                Label = "経験値",
                ItemName = string.Empty,
                Amount = amount,
            });
        }

        private static string ResolveEnemyDrop(string enemyId)
        {
            string normalized = enemyId?.ToLowerInvariant() ?? string.Empty;
            if (normalized.Contains("archer")) return "archer_feather";
            if (normalized.Contains("guardian")) return "guardian_core";
            return "slime_jelly";
        }

        // ---------------------------------------------------------------------
        // ステータス（docs/status-system-spec.md）
        //
        // 表示専用。経験値の加算は Quest 報酬受取とエネミー撃破イベントから行われる。
        // ---------------------------------------------------------------------

        private static void SendStatusState(GatewaySession session)
        {
            StatusSnapshot snapshot = Statuses.GetSnapshot(session.UserId);
            (VitalsSnapshot vitals, _) = ResolveVitals(session.UserId);

            SendControl(session.ClientPeer, new StatusStatePacket
            {
                Level = snapshot.Level,
                Experience = snapshot.Experience,
                ExperienceToNextLevel = snapshot.ExperienceToNextLevel,
                UnspentSkillPoints = snapshot.UnspentSkillPoints,
                MaxHealth = snapshot.MaxHealth,
                CurrentHealth = vitals.CurrentHealth,
                MaxMana = snapshot.MaxMana,
                CurrentMana = vitals.CurrentMana,
                Attack = snapshot.Attack,
                Class = (int)snapshot.Class,
            });
        }

        /// <summary>
        /// レベルアップなどで派生ステータスが更新されたとき、セッションが所属する権威ゾーンへ更新パケットを送信します。
        /// </summary>
        private static void SyncPlayerCombatStatsToZone(GatewaySession session)
        {
            if (session.ZonePeer == null)
                return;

            StatusSnapshot status = Statuses.GetSnapshot(session.UserId);
            Vitals.ApplyDerivedMaximums(session.UserId, status.MaxHealth, status.MaxMana);

            SendControl(session.ZonePeer, new PlayerCombatStatsUpdatePacket
            {
                SessionId = session.SessionId,
                MaxHealth = status.MaxHealth,
                Attack = status.Attack,
                FlatDefense = Inventories.GetEquippedBodyFlatDefense(session.UserId),
            });
        }

        // ---------------------------------------------------------------------
        // スキル（docs/skill-system-spec.md）
        //
        // 解放はレベルから毎回判定し、クールダウンはサーバーが持つ。
        // 効果は権威ゾーンサーバーへ ExecuteSkillPacket として送信して実行を依頼する。
        // ---------------------------------------------------------------------

        private static void OnSkillUseRequest(SkillUseRequestPacket packet, NetPeer peer)
        {
            if (!Skills.IsEnabled || !SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            // ゾーン経路が無い、またはゾーン転送中であればスキル使用を拒否する（効果不成立時にクールダウンだけ始まるのを防ぐ）。
            if (session.ZonePeer == null || session.PendingTransferZoneId >= 0)
            {
                Console.WriteLine($"Skill use rejected (no valid zone route): user={session.UserId}, skill={packet.SkillId}");
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            // remote 成果物ではローカル StatusService に進行が載らない。remote snapshot から level と
            // 派生値を引き、Legacy と同じ解放判定・攻撃力で Zone へ渡す。
            if (!TryGetSessionCombatStatus(session, out int level, out int attack, out int maxHealth))
            {
                Console.WriteLine($"Skill use rejected (progress not ready): user={session.UserId}, skill={packet.SkillId}");
                return;
            }

            if (!SkillExecutions.TryStartExecution(session.SessionId, session.UserId, packet.SkillId, level, nowUtc, out long executionId, out SkillDefinition definition, out string rejectReason))
            {
                Console.WriteLine($"Skill use rejected: user={session.UserId}, skill={packet.SkillId}, reason={rejectReason}");
                return;
            }

            // カタログで確定した効果パラメータを一意な ExecutionId とともに権威ゾーンへ送信する
            SendControl(session.ZonePeer, new ExecuteSkillPacket
            {
                SessionId = session.SessionId,
                SkillId = definition.Id,
                ExecutionId = executionId,
                EffectKind = (int)definition.EffectKind,
                Attack = attack,
                MaxHealth = maxHealth,
                PowerMultiplier = (float)definition.PowerMultiplier,
                DurationSec = (float)definition.DurationSeconds,
                Range = (float)definition.Range,
                HalfAngleDeg = (float)definition.HalfAngleDeg,
                ValuePercent = (float)definition.ValuePercent,
                Distance = (float)definition.Distance,
            });
        }

        /// <summary>
        /// ゾーンサーバーから届いたスキル効果の実行結果を処理します。
        /// 保留中の要求と照合し、成功時のみクールダウンを確定します。
        /// </summary>
        private static void OnExecuteSkillResult(ExecuteSkillResultPacket packet, NetPeer peer)
        {
            if (!ZonesByPeer.ContainsKey(peer))
                return;

            if (!Sessions.TryGetSession(packet.SessionId, out GatewaySession? session) || session == null)
                return;

            if (session.ZonePeer != peer)
                return;

            DateTime nowUtc = DateTime.UtcNow;
            if (!TryGetSessionCombatStatus(session, out int level, out _, out _))
                return;

            if (!SkillExecutions.TryProcessResult(session.SessionId, session.UserId, level, packet, nowUtc, out SkillCommandResult? result))
            {
                Console.WriteLine($"ExecuteSkillResult dropped or mismatched: session={session.SessionId}, executionId={packet.ExecutionId}");
                return;
            }

            if (packet.Success)
            {
                if (result == SkillCommandResult.Changed)
                {
                    SendSkillState(session, packet.SkillId);
                }
                else
                {
                    Console.WriteLine($"Skill cooldown start failed after zone success: user={session.UserId}, skill={packet.SkillId}, reason={result}");
                    SendSkillState(session, packet.SkillId);
                }
            }
            else
            {
                Console.WriteLine($"Skill execution rejected by zone: user={session.UserId}, skill={packet.SkillId}, reason={packet.Reason}");
                SendSkillState(session, packet.SkillId);
            }
        }

        /// <summary>
        /// スキルバーのスロットへの割り当て要求を処理します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">通信相手の peer。</param>
        private static void OnSkillLoadoutAssignRequest(SkillLoadoutAssignRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "AssignSkillLoadout", LoadoutSlot = packet.Slot, SkillId = packet.SkillId })) return;
            if (!Skills.IsEnabled || !SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            int level = Statuses.GetSnapshot(session.UserId).Level;
            SkillLoadoutResult result = Skills.AssignSlot(session.UserId, packet.Slot, packet.SkillId, level);

            if (result != SkillLoadoutResult.Changed)
            {
                Console.WriteLine(
                    $"Skill loadout rejected: user={session.UserId}, slot={packet.Slot}, skill={packet.SkillId}, reason={result}");
                return;
            }

            SendSkillLoadoutSlot(session, packet.Slot);
        }

        private static void OnSkillUnlockRequest(SkillUnlockRequestPacket packet, NetPeer peer)
        {
            if (TryQueueRemoteCommand(peer, packet.ProtocolVersion, packet.CommandEpoch, packet.Sequence, packet.ExpectedProgressRevision,
                    new NormalProgressCommand { Operation = "UnlockSkill", SkillId = packet.SkillId })) return;
            if (!Skills.IsEnabled || !SessionsByClient.TryGetValue(peer, out GatewaySession? session))
                return;

            StatusSnapshot status = Statuses.GetSnapshot(session.UserId);
            SkillLearnResult result = Skills.Learn(session.UserId, packet.SkillId, status.Level, status.UnspentSkillPoints, out int spentPoints);
            if (result != SkillLearnResult.Changed || !Statuses.TrySpendSkillPoints(session.UserId, spentPoints))
            {
                Console.WriteLine($"Skill unlock rejected: user={session.UserId}, skill={packet.SkillId}, reason={result}");
                SendSkillState(session, packet.SkillId);
                return;
            }

            SendStatusState(session);
            SendAllSkillStates(session);
        }

        /// <summary>
        /// 指定ユーザーの全スキル状態を配信します。参加直後と、レベルが変わった直後に使います
        /// （新しく解放されたスキルをその場で使えるようにするため）。
        ///
        /// レベルが下がって未解放になったスキルはスロットから外し、外れた分だけ再配信します。
        /// </summary>
        /// <param name="session">配信先セッション。</param>
        private static bool SendAllSkillStates(GatewaySession session)
        {
            if (!Skills.IsEnabled)
                return false;

            StatusSnapshot status = Statuses.GetSnapshot(session.UserId);
            int level = status.Level;
            foreach (SkillSnapshot snapshot in Skills.GetSnapshots(session.UserId, level, DateTime.UtcNow, status.UnspentSkillPoints))
                SendSkillSnapshot(session, snapshot);

            IReadOnlyList<int> clearedSlots = Skills.PruneLockedSlots(session.UserId, level);
            foreach (int slot in clearedSlots)
                Console.WriteLine($"Skill loadout cleared: user={session.UserId}, slot={slot}, reason=Locked");

            SendAllSkillLoadoutSlots(session);
            return clearedSlots.Count > 0;
        }

        /// <summary>スキルバーの全スロットを配信します。参加直後の同期に使います。</summary>
        /// <param name="session">配信先セッション。</param>
        private static void SendAllSkillLoadoutSlots(GatewaySession session)
        {
            if (!Skills.IsEnabled)
                return;

            IReadOnlyList<string> loadout = Skills.GetLoadout(session.UserId);
            for (int slot = 0; slot < loadout.Count; slot++)
                SendSkillLoadoutSlot(session, slot, loadout[slot]);
        }

        private static void SendSkillLoadoutSlot(GatewaySession session, int slot)
        {
            IReadOnlyList<string> loadout = Skills.GetLoadout(session.UserId);
            if (slot < 0 || slot >= loadout.Count)
                return;

            SendSkillLoadoutSlot(session, slot, loadout[slot]);
        }

        private static void SendSkillLoadoutSlot(GatewaySession session, int slot, string skillId)
        {
            SendControl(session.ClientPeer, new SkillLoadoutStatePacket
            {
                Slot = slot,
                SkillId = skillId,
            });
        }

        private static void SendSkillState(GatewaySession session, string skillId)
        {
            StatusSnapshot status = Statuses.GetSnapshot(session.UserId);
            SkillSnapshot? snapshot = Skills.GetSnapshot(session.UserId, skillId, status.Level, DateTime.UtcNow, status.UnspentSkillPoints);
            if (snapshot != null)
                SendSkillSnapshot(session, snapshot.Value);
        }

        private static void SendSkillSnapshot(GatewaySession session, SkillSnapshot snapshot)
        {
            SendControl(session.ClientPeer, new SkillStatePacket
            {
                SkillId = snapshot.SkillId,
                Name = snapshot.Name,
                Description = snapshot.Description,
                RequiredLevel = snapshot.RequiredLevel,
                PointCost = snapshot.PointCost,
                ParentSkillId = snapshot.ParentSkillId,
                TreeRow = snapshot.TreeRow,
                TreeColumn = snapshot.TreeColumn,
                CooldownSeconds = (float)snapshot.CooldownSeconds,
                IsUnlocked = snapshot.IsUnlocked,
                IsLearned = snapshot.IsLearned,
                CanUnlock = snapshot.CanUnlock,
                RemainingCooldownSeconds = (float)snapshot.RemainingCooldownSeconds,
            });
        }

        /// <summary>
        /// 認証済みクライアントへセッション ID を発行し、指定または選択された初期ゾーンへの参加を確定・保留します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">通信相手の peer。</param>
        private static void OnSessionHello(SessionHelloPacket packet, NetPeer peer)
        {
            // クライアントセッションはクライアント用ソケットでしか受け付けない
            // （docs/system-gap-analysis.md 3.1）。
            if (ZonePeers.Contains(peer))
            {
                Console.WriteLine($"[WARN] Rejected client session on the zone port from {peer.Address}.");
                peer.Disconnect();
                return;
            }

            if (_security.ProgressMode == GatewayProgressMode.Remote)
            {
                SendControl(peer, new SessionRejectedPacket { Reason = "ProtocolMismatch" });
                return;
            }

            if (!_security.TryAuthenticate(packet.AuthToken, packet.UserId, DateTimeOffset.UtcNow,
                    out string authenticatedUserId, out string displayName))
            {
                SendControl(peer, new SessionRejectedPacket { Reason = "Invalid auth token." });
                return;
            }

            // 同じクライアントからの再 Hello は旧セッションを破棄する
            if (SessionsByClient.Remove(peer, out var oldSession))
            {
                Sessions.Unregister(oldSession.SessionId);
                PartyReconcile.RemoveSession(oldSession.SessionId);
                ReleaseSessionOwnership(oldSession);

                // 初回参加の GetZone も非同期になったため、応答を待っている最中に再 Hello が来ると
                // 旧 sessionId のエントリが残る。破棄しないと gateway_pending_zone_queries が
                // 戻らなくなる（応答は Sessions に無いセッションとして捨てられる）。
                PendingZoneQueryVersions.Remove(oldSession.SessionId);
                if (oldSession.ZonePeer != null)
                    PeerManager.Unlink(peer, oldSession.ZonePeer);
            }

            var session = new GatewaySession
            {
                SessionId     = Guid.NewGuid().ToString("N"),
                UserId        = authenticatedUserId,
                DisplayName   = displayName,
                ClientPeer    = peer,
                IsDevelopmentTokenSession = _security.AllowDevTokenFallback && packet.AuthToken == GatewaySecurityOptions.DevFallbackToken,
                CurrentZoneId = -1,
                CurrentZoneName = string.Empty,
                ZonePeer      = null
            };
            // 所有権を得る前にローカル索引へ入れると、別 Gateway が正当な所有者なのに
            // progress 復元・Zone Join・チャットがここから動き出す。失敗は明示拒否で止める。
            if (!AcquireSessionOwnership(session))
            {
                SendControl(peer, new SessionRejectedPacket { Reason = "Session is already owned by another gateway." });
                return;
            }
            if (!PresenceAdmissionBoundary.TryEstablish(
                    () => TryUpsertPresenceImmediate(new PlayerPresence(
                        session.UserId, session.SessionId, Identity.Id, session.OwnershipFencingToken,
                        string.Empty, string.Empty, 0, 0, 0, 0, CharacterClass.Adventurer,
                        DateTime.UtcNow + SessionLeaseDuration), DateTime.UtcNow),
                    () => ReleaseSessionOwnership(session),
                    () => SendControl(peer, new SessionRejectedPacket { Reason = "User is already connected." })))
                return;

            SessionsByClient[peer] = session;
            Sessions.Register(session);

            // 初期状態を配る前に保存済みの進行を復元する。
            // 復元前に配ると、クライアントが一瞬だけ初期値を表示してから上書きされる。
            if (LoadLegacyPlayer(session.UserId))
                Console.WriteLine($"Progress restored: user={session.UserId}");
            if (!TryUpsertPresenceImmediate(session, DateTime.UtcNow))
            {
                RejectSession(session, "Session presence could not be established.");
                return;
            }

            // 1) 明示指定された接続済みゾーンがあれば即確定
            if (InitialZoneSelection.ShouldUseConnectedZoneId(
                    packet.InitialZoneName,
                    packet.InitialZoneId,
                    InitialZoneId) &&
                ZonesById.TryGetValue(packet.InitialZoneId, out var requested))
            {
                FinalizeJoin(session, requested);
                return;
            }

            // 2) ZoneManager に最適ゾーンを問い合わせる
            string? preferredZoneName = InitialZoneSelection.ResolvePreferredZoneName(
                packet.InitialZoneName,
                packet.InitialZoneId,
                InitialZoneId,
                InitialZoneName);
            // GetZone は 1 回あたり平均 3.3ms（k8s 越しならさらに伸びる）メインループを止めていた。
            // 転送・復帰と同じ非同期経路へ寄せ、応答は ProcessCompletedZoneQueries が
            // メインスレッドで受け取る。以降の確定・拒否はそちらの経路で行う。
            StartZoneQuery(
                new PendingJoin(session, IsInitialJoin: true),
                sourceZonePeer: null,
                preferredZoneName: preferredZoneName,
                excludedZoneName: null);
        }

        private static void OnSessionHello2(SessionHello2Packet packet, NetPeer peer)
        {
            if (_security.ProgressMode != GatewayProgressMode.Remote || packet.ProtocolVersion != 2)
            {
                SendControl(peer, new SessionRejectedPacket { Reason = "ProtocolMismatch" });
                return;
            }
            OnRemoteSessionHello(new SessionHelloPacket { AuthToken = packet.AuthToken, UserId = packet.UserId, InitialZoneId = packet.InitialZoneId, InitialZoneName = packet.InitialZoneName }, peer);
        }

        private static void OnRemoteSessionHello(SessionHelloPacket packet, NetPeer peer)
        {
            if (_remoteLifecycle is null || !_security.TryAuthenticateRemote(packet.AuthToken, packet.UserId,
                    DateTimeOffset.UtcNow, out RemoteProgressAuthMetadata auth))
            {
                SendControl(peer, new SessionRejectedPacket { Reason = "Invalid remote authentication." });
                return;
            }
            if (IsDeferredRemoteExhaustedDisconnect(peer))
            {
                // This peer belongs to a terminal Max bundle. It cannot create a new admission before
                // the queued terminal is physically disconnected; a fresh peer may re-admit normally.
                SendControl(peer, new SessionRejectedPacket { Reason = "SessionRetiring" });
                return;
            }
            string desiredZone=InitialZoneSelection.ResolvePreferredZoneName(packet.InitialZoneName,packet.InitialZoneId,
                InitialZoneId,InitialZoneName) ?? InitialZoneName;

            // Disconnect-first must finish the old consumer's durable Close before a Register supersedes it.
            if (IsNormalDisconnectUserPending(auth.UserId) && !IsNormalDisconnectHandedToRecovery(auth.UserId))
            { SendControl(peer, new SessionRejectedPacket { Reason = "SessionRetiring" }); return; }

            var freshIncoming = new GatewayFreshAuthPlacementDrainCoordinator.Incoming(auth, packet.InitialZoneId, packet.InitialZoneName, peer);
            if (_freshAuthPlacementDrains?.TryReauthenticate(freshIncoming) == true)
                return;

            if (_normalReplacements is not null && PendingNormalReplacements.TryGetValue(auth.UserId, out PendingNormalReplacement? pendingReplacement) &&
                _normalReplacements.TryReauthenticateIncoming(auth.UserId, auth.AuthSessionId, desiredZone, peer, out string existingRetirementId) &&
                pendingReplacement.RetirementId == existingRetirementId)
            {
                if (pendingReplacement.StagedSession is GatewaySession staleStage)
                {
                    if(pendingReplacement.Successor is not null) TerminateSession(staleStage);
                    else { _remoteLifecycle.CancelSession(staleStage); pendingReplacement.StagedSession=null; pendingReplacement.AdmissionStarted=false; }
                }
                pendingReplacement.Auth=auth; pendingReplacement.Peer=peer;
                if (pendingReplacement.SameAuthentication ||
                    _normalReplacements.NeedsSuccessorRegister(auth.UserId,existingRetirementId))
                    TryStartNormalReplacementAdmission(pendingReplacement);
                return;
            }

            // A replacement freezes one incoming auth/session/zone tuple.  After local retirement has
            // removed the old active source, a conflicting Hello must still be stopped by that ledger;
            // otherwise it could bypass the replacement and start an unrelated normal admission.
            if (_normalReplacements?.HasActiveReplacement(auth.UserId) == true)
            {
                SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" });
                return;
            }

            if (_freshAuthPlacementDrains?.HasActive(auth.UserId) == true)
            {
                SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" });
                return;
            }

            GatewayZoneEventRuntime.ActiveAdmissionSnapshot source=default;
            bool hasUniqueActiveSource = _zoneEventRuntime?.TryGetUniqueActiveAdmissionByUser(auth.UserId, out source) == true;
            if (_normalReplacements is not null && hasUniqueActiveSource &&
                TryResolveNormalReplacementSourceSession(source,out GatewaySession? sourceSession) && sourceSession is not null &&
                source.ZonePeer is NetPeer currentSourcePeer &&
                ZonesByPeer.TryGetValue(currentSourcePeer,out ZoneConnection? sourceZone) && IsCurrentZoneRegistration(sourceZone))
            {
                if (SessionsByClient.TryGetValue(peer,out GatewaySession? unrelated) && !ReferenceEquals(unrelated,sourceSession))
                    TerminateSession(unrelated);
                else if(!SessionsByClient.ContainsKey(peer))
                    _remoteLifecycle.CancelPeer(peer);
                var incoming=new GatewayNormalReplacementIncoming(auth.AuthSessionId,auth.UserId,auth.AuthSessionId,desiredZone,peer);
                GatewayNormalReplacementBeginResult begin=_normalReplacements.TryBegin(source,NormalReplacementAuthority(sourceZone),incoming,sourceSession,out string retirementId);
                if (begin==GatewayNormalReplacementBeginResult.Rejected)
                { SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" }); return; }
                var replacement=new PendingNormalReplacement { Auth=auth,InitialZoneId=packet.InitialZoneId,
                    InitialZoneName=packet.InitialZoneName,RetirementId=retirementId,Peer=peer,SourceSession=sourceSession,
                    SameAuthentication=source.AuthSessionId==auth.AuthSessionId };
                PendingNormalReplacements[auth.UserId]=replacement;
                if (replacement.SameAuthentication && !TryStartNormalReplacementAdmission(replacement))
                { _normalReplacements.Fail(auth.UserId,retirementId); SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" }); }
                return;
            }
            // A different authenticated session may drain only an exact, unique old Initial C2 whose source
            // session is gone. Same-auth recovery remains on the durable-placement recovery path below.
            if (hasUniqueActiveSource && source.AuthSessionId != auth.AuthSessionId && _freshAuthPlacementDrains is not null &&
                source.ZonePeer is NetPeer sourcePeer && ZonesByPeer.TryGetValue(sourcePeer,out ZoneConnection? drainZone) &&
                IsCurrentZoneRegistration(drainZone) && !TryResolveNormalReplacementSourceSession(source,out _))
            {
                if (SessionsByClient.TryGetValue(peer,out GatewaySession? previousFresh)) TerminateSession(previousFresh);
                else _remoteLifecycle.CancelPeer(peer);
                if (_freshAuthPlacementDrains.TryBegin(source,NormalReplacementAuthority(drainZone),freshIncoming)) return;
                SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" });
                return;
            }

            // A durable active placement may be recoverable, but its proof is returned only by the
            // Progress admission below as RecoveryPlacementHint. Rejecting here made the recovery
            // target path in StartRemoteInitialZoneJoin unreachable when the old local source or its
            // Zone connection had already been lost. A still-indexed matching source without an
            // active-placement proof remains unsafe and is rejected as before.
            if (Sessions.TryGetSession(auth.AuthSessionId, out GatewaySession? sourceWithoutProof) &&
                sourceWithoutProof.RemoteProgressConsumer is not null && sourceWithoutProof.ZonePeer is not null)
            {
                SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" });
                return;
            }
            // An active placement for a different or ambiguous authentication cannot use the same-auth recovery hint.
            if (_zoneEventRuntime?.HasActiveAdmissionByUser(auth.UserId) == true &&
                (!hasUniqueActiveSource || source.AuthSessionId != auth.AuthSessionId))
            {
                SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" });
                return;
            }
            if (SessionsByClient.TryGetValue(peer, out GatewaySession? previous))
                TerminateSession(previous);
            else
                _remoteLifecycle.CancelPeer(peer);

            // AuthSessionId is the signed stable identity, not the UDP peer identity.  A re-Hello on a
            // different peer must supersede both a fully admitted session and an admission still waiting for
            // HTTP.  TryUnregister inside TerminateSession is reference-CAS, and CancelAuthSession removes only
            // the exact old Pending objects, so an old completion cannot erase the generation created below.
            if (Sessions.TryGetSession(auth.AuthSessionId, out GatewaySession? active) &&
                !ReferenceEquals(active.ClientPeer, peer))
                TerminateSession(active);
            _remoteLifecycle.CancelAuthSession(auth.AuthSessionId);

            var session = new GatewaySession
            {
                SessionId = auth.AuthSessionId,
                UserId = auth.UserId,
                DisplayName = auth.DisplayName,
                ClientPeer = peer,
                CurrentZoneId = -1,
                RemoteInitialZoneId = packet.InitialZoneId,
                RemoteInitialZoneName = packet.InitialZoneName,
            };
            if (!_remoteLifecycle.TryBeginHello(session, auth, CurrentItemCatalog.CatalogVersion,
                    ProgressCatalogBundleFingerprint.Create(CurrentItemCatalog, CurrentQuestCatalog, CurrentSkillCatalog)))
                SendControl(peer, new SessionRejectedPacket { Reason = "Remote admission is unavailable." });
        }

        private static bool TryStartNormalReplacementAdmission(PendingNormalReplacement replacement)
        {
            if (replacement.AdmissionStarted || _remoteLifecycle is null) return replacement.AdmissionStarted;
            var session=new GatewaySession { SessionId=replacement.Auth.AuthSessionId,UserId=replacement.Auth.UserId,
                DisplayName=replacement.Auth.DisplayName,ClientPeer=replacement.Peer,CurrentZoneId=-1,
                RemoteInitialZoneId=replacement.InitialZoneId,RemoteInitialZoneName=replacement.InitialZoneName };
            if (!_remoteLifecycle.TryBeginHello(session,replacement.Auth,CurrentItemCatalog.CatalogVersion,
                    ProgressCatalogBundleFingerprint.Create(CurrentItemCatalog,CurrentQuestCatalog,CurrentSkillCatalog))) return false;
            replacement.StagedSession=session; replacement.AdmissionStarted=true;
            return true;
        }

        private static void ProcessRemoteProgressCompletions()
        {
            if (_remoteLifecycle is null) return;
            _remoteLifecycle.DrainAdmissionsForOutbox(StartRemoteInitialZoneJoin, (session, reason) =>
            {
                Console.WriteLine($"[DBG-DISCONNECT] AdmissionFailed session={session.SessionId} user={session.UserId} reason={reason}");
                _lastRemoteAdmissionOutcome = reason;
                ReleaseFreshAuthDrainSession(session);
                TerminateSession(session);
                SendControl(session.ClientPeer, new SessionRejectedPacket { Reason = reason });
                QueueDeferredRemoteDisconnect(session.ClientPeer);
            });
            DrainRemoteZonePlacementAdmissions();
            DrainGatherProjectionCandidates();
            DrainGatherPermitRecoveryProjections();
            _remoteLifecycle.DrainRefreshes((session, snapshot) =>
            {
                if (snapshot is null) return null;
                if(RecoveryGatherProjectionContexts.TryGetValue(session,out RecoveryGatherRefreshContext? recovery))
                    return PrepareGatherProjection(session,snapshot,recovery.Command,recovery.Response);
                return session.RemoteProgressConsumer is not null && GatherProjectionContexts.TryGetValue(session, out GatherRefreshContext? gather)
                    ? PrepareGatherProjection(session, snapshot, gather.Command, gather.Response)
                    : PrepareRemoteInvalidationProjection(session, snapshot);
            });
            _remoteLifecycle.DrainRefreshCompletions((session, reason) =>
            {
                Console.WriteLine($"[DBG-DISCONNECT] RefreshFailed session={session.SessionId} reason={reason}");
                TerminateSession(session);
                SendControl(session.ClientPeer, new SessionRejectedPacket { Reason = reason });
                QueueDeferredRemoteDisconnect(session.ClientPeer);
            }, (session, _, artifact) => artifact is PreparedRemoteProjection projection && projection.Publish(session), RetireExhaustedRemoteSession);
            DateTime now = DateTime.UtcNow;
            foreach (GatewaySession session in Sessions.AllSessions)
            {
                if (IsNormalDisconnectPending(session) || session.ZonePeer is null || session.RemoteProgressConsumer is null || now < session.RemoteNextInvalidationPollUtc)
                    continue;
                if (_remoteProgressRuntime is not null && _remoteProgressRuntime.Admissions.HasGatherFence(session.RemoteProgressConsumer.Value))
                    continue;
                if (_remoteLifecycle.TryBeginRefresh(session))
                    session.RemoteNextInvalidationPollUtc = now + RemoteInvalidationPollInterval;
            }
            while (_remoteCommands?.TryDequeue(out RemoteProgressCommandCompletion? completion) == true)
            {
                try
                {
                    // A completion may only touch the exact peer, session object, consumer tuple, generation and
                    // owner fence which started it. Every stale completion is deliberately side-effect free.
                    GatewaySession session = completion!.Session;
                    if (!completion.Peer.Matches(session.ClientPeer) || session.RemoteAttemptGeneration != completion.AttemptGeneration ||
                        session.OwnershipFencingToken != completion.OwnershipFencingToken || session.RemoteProgressConsumer != completion.Consumer ||
                        !SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? current) || !ReferenceEquals(current, session) ||
                        !Sessions.TryGetSession(session.SessionId, out GatewaySession? indexed) || !ReferenceEquals(indexed, session))
                        continue;

                    ApplyRemoteCommandCompletion(session, completion);
                }
                finally { completion!.Dispose(); }
            }
            ProcessRemoteGuildCompletions();
            ProcessRemoteFriendCompletions();
        }

        private static readonly Dictionary<GatewaySession, GatherRefreshContext> GatherProjectionContexts = new();
        private static readonly Dictionary<GatewaySession,RecoveryGatherRefreshContext> RecoveryGatherProjectionContexts=new();

        private sealed class RecoveryGatherRefreshContext:IRemoteUnindexedRecoveryRefreshContext
        {
            private GatewayGatherPermitRecoveryCoordinator.ProjectionLease? _projection;
            internal RecoveryGatherRefreshContext(GatewayGatherPermitRecoveryCoordinator.ProjectionLease projection)
            {_projection=projection;Command=projection.Command;Response=projection.Response;}
            internal NormalProgressCommand Command{get;}
            internal NormalProgressResponse Response{get;}
            public bool IsCurrent=>_projection is { } projection&&projection.IsCurrent&&IsCurrentGatherRecoveryTarget(projection.Session,projection.Consumer);
            public bool FailTargetWhenCompletionFails=>false;
            public bool MatchesRecoveryTarget(GatewaySession session,RemoteProgressConsumer consumer)=>
                _projection is { } projection&&ReferenceEquals(projection.Session,session)&&projection.Consumer==consumer&&projection.IsCurrent&&IsCurrentGatherRecoveryTarget(session,consumer);
            public void OnTargetLost()=>Abort();
            public bool TryCompleteAfterProjection(GatewaySession session)
            {
                GatewayGatherPermitRecoveryCoordinator.ProjectionLease? projection=_projection;
                if(projection is null||!ReferenceEquals(projection.Session,session)||!projection.IsCurrent||!IsCurrentGatherRecoveryTarget(session,projection.Consumer)||
                    Response.CommandEpoch!=Command.CommandEpoch||Response.NextSequence<=Command.Sequence)return false;
                session.RemoteCommandEpoch=Response.CommandEpoch;session.RemoteNextSequence=Response.NextSequence;
                bool completed=projection.Complete();
                if(completed){_projection=null;RecoveryGatherProjectionContexts.Remove(session);}
                return completed;
            }
            private void Abort(){GatewayGatherPermitRecoveryCoordinator.ProjectionLease? projection=Interlocked.Exchange(ref _projection,null);projection?.Abort();foreach((GatewaySession session,RecoveryGatherRefreshContext current)in RecoveryGatherProjectionContexts.ToArray())if(ReferenceEquals(current,this))RecoveryGatherProjectionContexts.Remove(session);}
            public void Dispose()=>Abort();
        }

        private static void DrainGatherPermitRecoveryProjections()
        {
            if(_gatherPermitRecovery is null||_remoteLifecycle is null)return;
            while(_gatherPermitRecovery.TryClaimProjection(out GatewayGatherPermitRecoveryCoordinator.ProjectionLease? projection)&&projection is not null)
            {
                GatewaySession session=projection.Session;
                if(!IsCurrentGatherRecoveryTarget(session,projection.Consumer)||RecoveryGatherProjectionContexts.ContainsKey(session)){projection.Abort();continue;}
                if(!_remoteProgressRuntime!.Admissions.TryReserveRecoveredGatherProjectionRefresh(projection.Consumer,()=>projection.IsCurrent,
                       out RemoteProgressCoordinator.RecoveredGatherProjectionRefreshLease? reservation)||reservation is null)
                {projection.Abort();continue;}
                var context=new RecoveryGatherRefreshContext(projection);RecoveryGatherProjectionContexts.Add(session,context);
                if(!_remoteLifecycle.TryBeginRecoveredGatherRefresh(session,reservation,context,projection.Response.ProgressRevision))
                {RecoveryGatherProjectionContexts.Remove(session);reservation.Dispose();context.Dispose();}
            }
        }

        private sealed class GatherRefreshContext : IRemoteRefreshContext
        {
            private GatewayGatherPermitCoordinator.CandidateLease? _candidate;
            private GatewayNormalReplacementCoordinator.SuccessorLease? _successor;
            internal GatherRefreshContext(GatewayGatherPermitCoordinator.CandidateLease candidate,
                GatewayNormalReplacementCoordinator.SuccessorLease? successor = null)
            { _candidate = candidate; _successor=successor; Command = candidate.Command; Response = candidate.Response!; }
            internal NormalProgressCommand Command { get; }
            internal NormalProgressResponse Response { get; }
            public bool IsCurrent => _candidate is { } candidate && _remoteGatherPermits?.IsCurrent(candidate) == true &&
                (candidate.RetiredSource || _zoneEventRuntime?.HasActiveAdmission(candidate.Placement) == true);
            public bool FailTargetWhenCompletionFails => true;
            public void OnTargetLost() { }
            public bool TryCompleteAfterProjection(GatewaySession session)
            {
                GatewayGatherPermitCoordinator.CandidateLease? candidate = _candidate;
                if (candidate is null || !IsCurrent || Response.CommandEpoch != Command.CommandEpoch || Response.NextSequence <= Command.Sequence) return false;
                if (candidate.RetiredSource)
                {
                    (session.RemoteCommandEpoch,session.RemoteNextSequence)=GatewayNormalReplacementCursor.AfterRetiredGather(
                        session.RemoteCommandEpoch,session.RemoteNextSequence,Response.CommandEpoch,Response.NextSequence);
                }
                else
                {
                    session.RemoteCommandEpoch = Response.CommandEpoch;
                    session.RemoteNextSequence = Response.NextSequence;
                }
                bool completed = candidate.Complete();
                if (completed)
                {
                    GatherProjectionContexts.Remove(session);
                    if (_successor is { } successor) MarkNormalReplacementSuccessorReady(session,successor);
                    _successor=null;
                }
                return completed;
            }
            public void Dispose()
            {
                GatewayGatherPermitCoordinator.CandidateLease? candidate = Interlocked.Exchange(ref _candidate, null);
                if (candidate is not null) candidate.Dispose();
                _successor?.Dispose(); _successor=null;
                foreach ((GatewaySession session, GatherRefreshContext current) in GatherProjectionContexts.ToArray())
                    if (ReferenceEquals(current, this)) GatherProjectionContexts.Remove(session);
            }
        }

        private static void DrainGatherProjectionCandidates()
        {
            if (_remoteGatherPermits is null || _remoteLifecycle is null) return;
            foreach (GatewaySession session in Sessions.AllSessions.ToArray())
            {
                if (IsNormalDisconnectPending(session) || session.RemoteProgressConsumer is not RemoteProgressConsumer consumer || GatherProjectionContexts.ContainsKey(session) ||
                    !_remoteGatherPermits.TryClaimCandidate(consumer, out GatewayGatherPermitCoordinator.CandidateLease? candidate) || candidate is null)
                    continue;
                bool handedOff = false;
                try
                {
                    handedOff=TryBeginGatherProjection(session,candidate,null);
                }
                finally { if (!handedOff) candidate.Dispose(); }
            }
        }

        private static bool TryBeginGatherProjection(GatewaySession session,GatewayGatherPermitCoordinator.CandidateLease candidate,
            GatewayNormalReplacementCoordinator.SuccessorLease? successor)
        {
            NormalProgressCommand command=candidate.Command;
            NormalProgressResponse? response=candidate.Response;
            if(candidate.Outcome=="NotRecorded") response=new NormalProgressResponse { Outcome="ConsumerSuperseded",Recorded=false,
                CommandEpoch=command.CommandEpoch,NextSequence=command.Sequence,ProgressRevision=session.RemoteProgressSnapshot?.ProgressRevision??0 };
            if(response is null) return false;
            if(!response.Recorded)
            {
                if(!SendRemoteTerminal(session,command,response) || !candidate.Complete()) return false;
                if(successor is not null) MarkNormalReplacementSuccessorReady(session,successor);
                return true;
            }
            if(_remoteGatherPermits?.TryReserveCanonicalRefresh(candidate,out RemoteProgressCoordinator.GatherProjectionRefreshLease? reservation)!=true || reservation is null)
            { candidate.Abort(); return false; }
            var context=new GatherRefreshContext(candidate,successor); GatherProjectionContexts.Add(session,context);
            if(_remoteLifecycle?.TryBeginGatherRefresh(session,reservation,context,response.ProgressRevision)!=true)
            { GatherProjectionContexts.Remove(session); candidate.Abort(); context.Dispose(); return false; }
            return true;
        }

        private static bool IsCurrentRemoteGuildCompletion(GatewaySession session, RemoteGuildGatewayCompletion completion)
            => completion.CanApplyTo(session) &&
               SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? currentByPeer) && ReferenceEquals(currentByPeer, session) &&
               Sessions.TryGetSession(session.SessionId, out GatewaySession? currentById) && ReferenceEquals(currentById, session);

        private static bool IsCurrentRemoteGuildRead(GatewaySession session, RemoteGuildReadCompletion completion)
            => completion.CanApplyTo(session) &&
               SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? currentByPeer) && ReferenceEquals(currentByPeer, session) &&
               Sessions.TryGetSession(session.SessionId, out GatewaySession? currentById) && ReferenceEquals(currentById, session);

        private static void ProcessRemoteGuildCompletions()
        {
            RemoteGuildRuntime? runtime = _remoteGuildRuntime;
            if (runtime is null) return;
            runtime.Mutations.Drain(completion =>
            {
                GatewaySession session = completion.Session;
                if (!IsCurrentRemoteGuildCompletion(session, completion)) return;
                ApplyRemoteGuildMutation(session, completion);
            });

            int drained = 0;
            while (drained < RemoteGuildReadBridge.MaximumMainLoopCompletions && runtime.Reads.TryDequeue(out RemoteGuildReadCompletion? completion))
            {
                try
                {
                    GatewaySession session = completion!.Session;
                    if (!IsCurrentRemoteGuildRead(session, completion)) continue;
                    if (completion.IsOwnSnapshot)
                    {
                        if (completion.PostCommand is RemoteGuildPostCommand post)
                        {
                            // A recorded mutation is projected only from this immutable current-state candidate.
                            // Do not alter the cache, sequence, UI, notification, or terminal until every fence and
                            // exact acceptance cleanup has succeeded.
                            if (!RemoteGuildWire.TryCreateOwnSnapshotCandidate(session, completion.Response,
                                    out RemoteGuildSnapshot? candidate, out bool absence))
                            {
                                FailClosedRemoteGuild(session);
                                continue;
                            }
                            string sourceOperationId = post.Command.OperationId;
                            if (!(absence
                                    ? RemoteGuildWire.TryPrebuildEmptyStateFrames(session, out IReadOnlyList<object> frames, sourceOperationId)
                                    : RemoteGuildWire.TryPrebuildStateFrames(session, candidate!, CurrentGuildPresence, out frames, sourceOperationId)))
                            {
                                FailClosedRemoteGuild(session);
                                continue;
                            }
                            bool claimCompleted = true;
                            if (post.AcceptanceClaim is GuildInviteAcceptanceClaim claim)
                            {
                                try { claimCompleted = _composition.GuildInviteStore.TryCompleteAcceptance(claim); }
                                catch { claimCompleted = false; }
                            }
                            if (!claimCompleted || !IsCurrentRemoteGuildRead(session, completion))
                            {
                                FailClosedRemoteGuild(session);
                                continue;
                            }
                            RemoteGuildWire.CommitOwnSnapshotCandidate(session, candidate, absence);
                            session.RemoteGuildBatchSequence++;
                            if (!SendRemoteGuildFrames(session.ClientPeer, frames))
                            {
                                FailClosedRemoteGuild(session);
                                continue;
                            }
                            PublishGuildRealtime(() => GuildRealtime.PublishChanged(post.TerminalResponse.GuildId, post.TerminalResponse.Revision));
                            SendRemoteGuildCandidatesToOnlineUsers();
                            if (!SendControl(session.ClientPeer, RemoteGuildWire.Terminal(post.Command, post.TerminalResponse)))
                                FailClosedRemoteGuild(session);
                            continue;
                        }
                        if (!completion.TryApplyOwnSnapshot(session))
                        {
                            continue;
                        }
                        if (!(session.RemoteGuildSnapshot is null
                                ? SendRemoteGuildEmptyState(session)
                                : SendRemoteGuildState(session)))
                        {
                            FailClosedRemoteGuild(session);
                            continue;
                        }
                    }
                    else
                    {
                        completion.TryIssueAndPublishInvite(session, _composition.GuildInviteStore, DateTime.UtcNow,
                            TimeSpan.FromMinutes(1), delivery => PublishRemoteGuildInvite(completion.TargetUserId, delivery));
                    }
                }
                finally { completion!.Dispose(); }
                drained++;
            }
        }

        private static void DrainRemoteGuildRealtimeMessages(DateTime now)
        {
            GuildRealtime.Drain(128, envelope =>
            {
                switch (envelope.Kind)
                {
                    case GuildRealtimeKind.GuildChanged:
                        foreach (GatewaySession session in SessionsByClient.Values.ToArray())
                        {
                            if (IsCurrentAcceptedRemoteGuildSession(session) &&
                                session.RemoteGuildSnapshot is RemoteGuildSnapshot snapshot &&
                                snapshot.GuildId == envelope.GuildId)
                                _remoteGuildRuntime?.Reads.TryBeginGuildChangedHint(session);
                        }
                        break;
                    case GuildRealtimeKind.Invite:
                        // Remote invite events carry the eligibility name.  Revalidate the stored Offered tuple
                        // before UDP delivery; a replaced or pending invite is never reconstructed from pub/sub.
                        if (envelope.GuildName.Length == 0 || !TryFindSessionByUserId(envelope.UserId, out GatewaySession target) ||
                            !IsCurrentAcceptedRemoteGuildSession(target) ||
                            !_composition.GuildInviteStore.TryGet(target.UserId, now, out GuildInviteRecord invite) ||
                            invite.GuildId != envelope.GuildId || invite.FromUserId != envelope.FromUserId || invite.Revision != envelope.Revision)
                            break;
                        int remaining = Math.Max(0, (int)Math.Ceiling((invite.ExpiresUtc - now).TotalSeconds));
                        DeliverRemoteGuildInvite(target, new GuildInviteDelivery2Packet
                        {
                            ProtocolVersion = 2, GuildId = invite.GuildId, GuildName = envelope.GuildName,
                            FromUserId = invite.FromUserId, InviteRevision = invite.Revision, ExpiresInSec = remaining,
                        });
                        break;
                    // Guild chat deliberately has no remote v2 audience in B2; never consult legacy membership.
                    case GuildRealtimeKind.GuildChat:
                        break;
                }
            });
        }

        private static void ProcessRemoteFriendCompletions()
        {
            _remoteFriendRuntime?.Drain(completion =>
            {
                GatewaySession session = completion.Session;
                if (!completion.CanApplyTo(session) || !SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? currentByPeer) ||
                    !ReferenceEquals(currentByPeer, session) || !Sessions.TryGetSession(session.SessionId, out GatewaySession? currentById) || !ReferenceEquals(currentById, session)) return;
                if (completion.Command is null)
                {
                    if (FriendProgressClient.ValidOwnSnapshot(completion.Response, ReadFriendRequest(completion.Consumer)))
                    {
                        session.RemoteFriendSnapshot = completion.Response.Snapshot;
                        if (!SendRemoteFriendSnapshot(session, completion.Response.Snapshot!)) FailClosedRemoteFriend(session);
                    }
                    else SendControl(session.ClientPeer, new FriendOperationResultPacket { ProtocolVersion = 1, Operation = "OwnSnapshot", Outcome = completion.Response.Outcome });
                    return;
                }

                FriendCommandRequest command = completion.Command;
                FriendResponse response = completion.Response;
                if (response.Recorded)
                {
                    if (completion.SnapshotResponse is null || !FriendProgressClient.ValidOwnSnapshot(completion.SnapshotResponse, ReadFriendRequest(completion.Consumer)))
                    {
                        // The durable command may have committed even though its mandatory post-command read did not return.
                        // Leave this operation open so the client can safely replay the same ledger key.
                        return;
                    }
                    session.RemoteFriendSnapshot = completion.SnapshotResponse.Snapshot;
                    if (!SendRemoteFriendSnapshot(session, completion.SnapshotResponse.Snapshot!)) { FailClosedRemoteFriend(session); return; }
                }
                if (!response.Recorded && response.Outcome is "Busy" or "Unavailable" or "Canceled")
                    return;
                SendControl(session.ClientPeer, new FriendOperationResultPacket
                {
                    ProtocolVersion = 1, OperationId = command.OperationId, Operation = command.Operation, Outcome = response.Outcome,
                    Recorded = response.Recorded, PairRevision = response.Pair?.Revision ?? 0, Message = response.Message,
                });
            });
        }

        private static FriendReadRequest ReadFriendRequest(RemoteFriendConsumer consumer) => new()
        {
            ProtocolVersion = 1, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch, AuthSessionId = consumer.AuthSessionId,
            ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId,
            RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken,
        };

        private static bool SendRemoteFriendSnapshot(GatewaySession session, FriendSnapshot snapshot)
        {
            if (session.RemoteFriendBatchSequence == long.MaxValue || !FriendProgressClient.ValidSnapshot(snapshot, session.UserId)) return false;
            long sequence = checked(session.RemoteFriendBatchSequence + 1);
            FriendPairSnapshot[][] buckets = [snapshot.Friends, snapshot.Incoming, snapshot.Outgoing];
            if (!SendControl(session.ClientPeer, new FriendSnapshotBeginPacket { ProtocolVersion = 1, BatchSequence = sequence, Revision = snapshot.Revision,
                    FriendCount = buckets[0].Length, IncomingCount = buckets[1].Length, OutgoingCount = buckets[2].Length })) return false;
            for (int bucket = 0; bucket < buckets.Length; bucket++)
                for (int index = 0; index < buckets[bucket].Length; index++)
                {
                    FriendPairSnapshot entry = buckets[bucket][index];
                    (string zone, bool online) = CurrentFriendPresence(entry.OtherUserId);
                    if (!SendControl(session.ClientPeer, new FriendSnapshotEntryPacket { ProtocolVersion = 1, BatchSequence = sequence, Revision = snapshot.Revision,
                            Bucket = bucket, EntryIndex = index, UserId = entry.OtherUserId, State = entry.State, RequesterUserId = entry.RequesterUserId,
                            PairRevision = entry.Revision, ZoneName = zone, IsOnline = online })) return false;
                }
            if (!SendControl(session.ClientPeer, new FriendSnapshotEndPacket { ProtocolVersion = 1, BatchSequence = sequence, Revision = snapshot.Revision,
                    FriendCount = buckets[0].Length, IncomingCount = buckets[1].Length, OutgoingCount = buckets[2].Length })) return false;
            session.RemoteFriendBatchSequence = sequence;
            return true;
        }

        private static (string ZoneName, bool IsOnline) CurrentFriendPresence(string userId)
        {
            if (TryGetPresenceSafe(userId, DateTime.UtcNow, out PlayerPresence presence)) return (presence.ZoneName, true);
            return (string.Empty, false);
        }

        private static void SendRemoteFriendCandidates(GatewaySession session)
        {
            if (session.RemoteFriendBatchSequence == long.MaxValue) return;
            var excluded = new HashSet<string>(StringComparer.Ordinal) { session.UserId };
            if (session.RemoteFriendSnapshot is FriendSnapshot snapshot)
                foreach (FriendPairSnapshot pair in snapshot.Friends.Concat(snapshot.Incoming).Concat(snapshot.Outgoing)) excluded.Add(pair.OtherUserId);
            string[] online = EnumerateOnlineUserIds().ToArray();
            DateTime nowUtc = DateTime.UtcNow;
            var matchedCandidates = new List<PlayerPresence>();
            foreach (string userId in Parties.GetInviteCandidates(session.UserId, online)
                .Concat(Guilds.GetInviteCandidates(session.UserId, online))
                .Distinct(StringComparer.Ordinal))
            {
                if (!excluded.Contains(userId) && TryGetPresenceSafe(userId, nowUtc, out PlayerPresence presence))
                    matchedCandidates.Add(presence);
            }
            PlayerPresence[] candidates = matchedCandidates
                .OrderBy(item => item.UserId, StringComparer.Ordinal)
                .Take(8)
                .ToArray();
            long sequence = checked(session.RemoteFriendBatchSequence + 1);
            if (!SendControl(session.ClientPeer, new FriendCandidateBeginPacket { ProtocolVersion = 1, BatchSequence = sequence, CandidateCount = candidates.Length })) { FailClosedRemoteFriend(session); return; }
            for (int index = 0; index < candidates.Length; index++)
                if (!SendControl(session.ClientPeer, new FriendCandidatePacket { ProtocolVersion = 1, BatchSequence = sequence, CandidateIndex = index,
                    UserId = candidates[index].UserId, ZoneName = candidates[index].ZoneName, IsOnline = true })) { FailClosedRemoteFriend(session); return; }
            if (SendControl(session.ClientPeer, new FriendCandidateEndPacket { ProtocolVersion = 1, BatchSequence = sequence, CandidateCount = candidates.Length })) session.RemoteFriendBatchSequence = sequence;
            else FailClosedRemoteFriend(session);
        }

        private static void FailClosedRemoteFriend(GatewaySession session)
        {
            Console.WriteLine($"[DBG-DISCONNECT] FailClosedRemoteFriend session={session.SessionId} user={session.UserId}");
            TerminateSession(session);
            session.ClientPeer.Disconnect();
        }

        private static void ApplyRemoteGuildMutation(GatewaySession session, RemoteGuildGatewayCompletion completion)
        {
            GuildResponse response = completion.Response;
            if (response.Outcome == "Changed" && response.Recorded)
            {
                // The mutation result is only a durable notification.  A newer operation may have changed the
                // guild before this callback runs, so never project its embedded snapshot directly.
                Action? transferredRelease = completion.DetachRelease();
                if (transferredRelease is null || _remoteGuildRuntime is null || !_remoteGuildRuntime.Reads.TryBeginPostCommandOwnSnapshot(
                        session, completion.Command, response, completion.AcceptanceClaim, transferredRelease))
                {
                    transferredRelease?.Invoke();
                    FailClosedRemoteGuild(session);
                }
                return;
            }

            if (response.Recorded || response.Outcome is "InvalidInput" or "IdempotencyConflict" or "InvalidState" or "InviteExpired" or "GuildFull" or "LimitExceeded" or "InvalidTarget" or "NotMaster")
                SendControl(session.ClientPeer, RemoteGuildWire.Terminal(completion.Command, response));
        }

        private static (string ZoneName, bool IsOnline) CurrentGuildPresence(string userId)
        {
            DateTime now = DateTime.UtcNow;
            if (TryGetPresenceSafe(userId, now, out PlayerPresence presence)) return (presence.ZoneName, true);
            return (string.Empty, false);
        }

        // Remote candidates are advisory only. Eligibility remains the canonical Progress read behind v2 Invite.
        private static void SendRemoteGuildCandidatesToOnlineUsers()
        {
            // One presence list is shared by every recipient of this broadcast (was one full read per recipient).
            GuildCandidatePresenceCache.Snapshot? presence = null;
            foreach (GatewaySession candidate in SessionsByClient.Values.ToArray())
                if (IsCurrentAcceptedRemoteGuildSession(candidate))
                    SendRemoteGuildCandidates(candidate, presence ??= TryGetGuildCandidatePresenceSnapshot(GuildCandidatePresence));
        }

        private static void SendRemoteGuildCandidates(GatewaySession session) =>
            SendRemoteGuildCandidates(session, null);

        private static void SendRemoteGuildCandidates(GatewaySession session, GuildCandidatePresenceCache.Snapshot? presence)
        {
            if (!IsCurrentAcceptedRemoteGuildSession(session)) return;
            // The presence list is cached for GuildCandidatePresenceCache.DefaultTtl; main tick thread only.
            PlayerPresence[] candidates = (presence ?? TryGetGuildCandidatePresenceSnapshot(GuildCandidatePresence)).SelectFor(session.UserId);
            for (int i = 0; i < candidates.Length; i++)
                SendControl(session.ClientPeer, new GuildCandidatePacket { CandidateIndex = i, CandidateCount = candidates.Length,
                    UserId = candidates[i].UserId, ZoneName = candidates[i].ZoneName });
            if (candidates.Length == 0)
                SendControl(session.ClientPeer, new GuildCandidatePacket { CandidateIndex = -1, CandidateCount = 0 });
        }

        private static bool SendRemoteGuildState(GatewaySession session, string sourceOperationId = "")
        {
            if (session.RemoteGuildSnapshot is not RemoteGuildSnapshot snapshot ||
                !RemoteGuildWire.TryCreateStateFrames(session, snapshot, CurrentGuildPresence, out IReadOnlyList<object> frames, sourceOperationId))
                return false;
            foreach (object frame in frames)
                if (!SendRemoteGuildFrame(session.ClientPeer, frame)) return false;
            return true;
        }

        private static bool SendRemoteGuildFrames(NetPeer peer, IReadOnlyList<object> frames)
        {
            foreach (object frame in frames)
                if (!SendRemoteGuildFrame(peer, frame)) return false;
            return true;
        }

        private static bool SendRemoteGuildEmptyState(GatewaySession session, string sourceOperationId = "")
        {
            if (!RemoteGuildWire.TryCreateEmptyStateFrames(session, out IReadOnlyList<object> frames, sourceOperationId)) return false;
            foreach (object frame in frames)
                if (!SendRemoteGuildFrame(session.ClientPeer, frame)) return false;
            return true;
        }

        private static bool SendRemoteGuildFrame(NetPeer peer, object frame)
        {
            Func<object, bool>? shouldFail = _remoteGuildFrameShouldFailForTesting;
            if (shouldFail?.Invoke(frame) == true) return false;
            return frame switch
            {
                GuildState2BeginPacket begin => SendControl(peer, begin),
                GuildState2MemberPacket member => SendControl(peer, member),
                GuildState2EndPacket end => SendControl(peer, end),
                _ => false,
            };
        }

        private static void PublishRemoteGuildInvite(string targetUserId, GuildInviteDelivery2Packet delivery)
        {
            PublishGuildRealtime(() => GuildRealtime.PublishInvite(delivery.GuildId, targetUserId,
                delivery.FromUserId, delivery.InviteRevision, delivery.GuildName));
            if (TryFindSessionByUserId(targetUserId, out GatewaySession target) && IsCurrentAcceptedRemoteGuildSession(target))
                DeliverRemoteGuildInvite(target, delivery);
        }

        private static void DeliverRemoteGuildInvite(GatewaySession target, GuildInviteDelivery2Packet delivery)
        {
            if (!IsCurrentAcceptedRemoteGuildSession(target) || delivery.ProtocolVersion != 2 || delivery.GuildName.Length == 0 ||
                !_composition.GuildInviteStore.TryGet(target.UserId, DateTime.UtcNow, out GuildInviteRecord current) ||
                current.GuildId != delivery.GuildId || current.FromUserId != delivery.FromUserId || current.Revision != delivery.InviteRevision)
                return;
            SendControl(target.ClientPeer, delivery);
        }

        private static void FailClosedRemoteGuild(GatewaySession session)
        {
            Console.WriteLine($"[DBG-DISCONNECT] FailClosedRemoteGuild session={session.SessionId} user={session.UserId}");
            TerminateSession(session);
            session.ClientPeer.Disconnect();
        }

        // Remote normal commands never enter the mutable Gateway services.  A syntactically invalid v2 request
        // is terminal locally; capacity and transport ambiguity deliberately remain pending for the client retry.
        /// <summary>Test-only observer of how a remote command was queued or refused; production never subscribes.</summary>
        internal static Action<string>? RemoteCommandQueueObserverForTests;

        private static void TraceStarterTownGatherFlow(string? sessionId, long epoch, long sequence,
            string? nodeId, string stage, string outcome)
        {
            if (!StarterTownGameplayCatalog.IsEnabled() ||
                !string.Equals(Environment.GetEnvironmentVariable("STARTERTOWN_GAMEPLAY_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase))
                return;
            string safeNode = (nodeId ?? string.Empty).Replace('\r', '_').Replace('\n', '_');
            if (safeNode.Length > 96) safeNode = safeNode[..96];
            Console.WriteLine($"[ST-GATHER-FLOW] session={sessionId} epoch={epoch} seq={sequence} node={safeNode} stage={stage} outcome={outcome}");
        }

        private static bool TryQueueRemoteCommand(NetPeer peer, int protocolVersion, long epoch, long sequence, long expectedRevision, NormalProgressCommand command)
        {
            if (_security.ProgressMode != GatewayProgressMode.Remote) return false;
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session) || session.RemoteProgressConsumer is null)
            { RemoteCommandQueueObserverForTests?.Invoke(command.Operation + ":no-consumer");
                if (command.Operation == "Gather") TraceStarterTownGatherFlow(session?.SessionId, epoch, sequence, command.GatherNodeId, "queue", "no-consumer");
                return true; }
            if (session.RemoteBatchSequenceExhaustion != RemoteBatchSequenceExhaustionState.None || session.RemoteBatchSequence == long.MaxValue)
            {
                // An invalidation at Max retains its consumer through its final Ack; any command in this
                // window is fail-closed before HTTP dispatch and must not release that ownership early.
                RemoteCommandQueueObserverForTests?.Invoke(command.Operation + ":batch-exhausted");
                if (command.Operation == "Gather") TraceStarterTownGatherFlow(session.SessionId, epoch, sequence, command.GatherNodeId, "queue", "batch-exhausted");
                return true;
            }
            // Initial remote admission has no gameplay or refresh authority until the exact Zone Ready arrives.
            if (session.ZonePeer is null)
            { RemoteCommandQueueObserverForTests?.Invoke(command.Operation + ":no-zone-peer");
                if (command.Operation == "Gather") TraceStarterTownGatherFlow(session.SessionId, epoch, sequence, command.GatherNodeId, "queue", "no-zone-peer");
                return true; }
            command.CommandEpoch = epoch;
            command.Sequence = sequence;
            command.ExpectedProgressRevision = expectedRevision;
            if (!RemoteProgressCommandValidation.IsMetadataValid(protocolVersion, epoch, sequence, expectedRevision) || !RemoteProgressCommandValidation.IsValid(command))
            {
                RemoteCommandQueueObserverForTests?.Invoke(command.Operation + ":invalid-input");
                if (command.Operation == "Gather") TraceStarterTownGatherFlow(session.SessionId, epoch, sequence, command.GatherNodeId, "queue", "invalid-input");
                SendRemoteTerminal(session, command, new NormalProgressResponse { Outcome = "InvalidInput", CommandEpoch = epoch, NextSequence = sequence, ProgressRevision = expectedRevision });
                return true;
            }
            if (command.Operation == "Gather")
            {
                if (_remoteGatherPermits is not null && session.ZonePeer is NetPeer zonePeer && ZonesByPeer.TryGetValue(zonePeer, out ZoneConnection? zone) &&
                    _zoneEventRuntime?.TryGetCurrentActiveAdmissionSnapshot(session, ZoneEventAuthority(zone), out GatewayZoneEventRuntime.ActiveAdmissionSnapshot snapshot) == true)
                {
                    if (IsRecordedGatherReplayCandidate(session, command))
                    {
                        // The canonical cursor already passed this sequence. Execute checks the current consumer
                        // and the full command hash before returning a stored result; an unrecorded old sequence
                        // cannot mutate progress. A new sequence still requires a Zone permit.
                        bool queued = _remoteCommands?.TryBegin(session, command) == true;
                        RemoteCommandQueueObserverForTests?.Invoke(queued ? "Gather:recorded-replay-queued" : "Gather:recorded-replay-busy");
                        TraceStarterTownGatherFlow(session.SessionId, epoch, sequence, command.GatherNodeId, "queue",
                            queued ? "recorded-replay-queued" : "recorded-replay-busy");
                    }
                    else
                    {
                        GatewayGatherPermitBeginResult begun = _remoteGatherPermits.TryBegin(snapshot, command, session.CurrentTransferSequence);
                        RemoteCommandQueueObserverForTests?.Invoke("Gather:permit-" + begun);
                        TraceStarterTownGatherFlow(session.SessionId, epoch, sequence, command.GatherNodeId, "queue", "permit-" + begun);
                        if (begun == GatewayGatherPermitBeginResult.RefreshBusy)
                        {
                            // This is a nonterminal hint for this exact frozen command, not a permit
                            // or a cursor advance. All other refusals retain their existing behavior.
                            SendControl(session.ClientPeer, GatewayGatherPermitWireDispatch.RefreshBusyHint(command));
                        }
                    }
                }
                else
                {
                    RemoteCommandQueueObserverForTests?.Invoke("Gather:no-active-admission-snapshot");
                    TraceStarterTownGatherFlow(session.SessionId, epoch, sequence, command.GatherNodeId, "queue", "no-active-admission-snapshot");
                }
                // New Gather commands cannot run through the ordinary command bridge before Zone authorization.
                return true;
            }
            if (!_remoteCommands!.TryBegin(session, command))
            {
                // A matching in-flight duplicate is coalesced. A different request is intentionally not
                // re-numbered and receives no terminal because Busy/Unknown are retryable pending outcomes.
            }
            return true;
        }

        private static bool IsRecordedGatherReplayCandidate(GatewaySession session, NormalProgressCommand command) =>
            session.RemoteProgressSnapshot is not null && session.RemoteProgressConsumer is not null &&
            command.Operation == "Gather" && command.CommandEpoch > 0 && command.CommandEpoch == session.RemoteCommandEpoch &&
            command.Sequence > 0 && command.Sequence < session.RemoteNextSequence;

        private static void ApplyRemoteCommandCompletion(GatewaySession session, RemoteProgressCommandCompletion completion)
        {
            NormalProgressResponse response = completion.Response;
            if (response.Player is not null && response.Outcome == "Ok" && response.Recorded)
            {
                PlayerSnapshot prior = session.RemoteProgressSnapshot!;
                PlayerSnapshot next = response.Player;
                if (next.ProgressRevision > prior.ProgressRevision)
                {
                    if (!ProjectRemoteSnapshot(session, next, response.ChangedDomains, ProgressStateBatchKind.Command,
                            completion.Command.Operation, completion.Command.CommandEpoch, completion.Command.Sequence))
                    {
                        Console.WriteLine($"[DBG-DISCONNECT] ProjectRemoteSnapshot(command) failed session={session.SessionId}");
                        TerminateSession(session);
                        session.ClientPeer.Disconnect();
                        return;
                    }
                    if (_remoteLifecycle?.TryAdvanceCommandCache(session, next) != true)
                    {
                        Console.WriteLine($"[DBG-DISCONNECT] TryAdvanceCommandCache failed session={session.SessionId}");
                        TerminateSession(session);
                        session.ClientPeer.Disconnect();
                        return;
                    }
                    session.RemoteProgressSnapshot = next;
                }
                else if (next.ProgressRevision == prior.ProgressRevision && !System.Text.Json.JsonSerializer.Serialize(next).Equals(System.Text.Json.JsonSerializer.Serialize(prior), StringComparison.Ordinal))
                {
                    // Equal revisions must be byte-for-byte equivalent snapshots. Do not project ambiguity.
                    return;
                }
            }
            if (response.Recorded && response.CommandEpoch == completion.Command.CommandEpoch && response.NextSequence > completion.Command.Sequence)
            {
                // A saved old sequence may be replayed after newer commands. Never rewind the
                // current canonical cursor when its stored terminal is returned again.
                if (session.RemoteCommandEpoch == response.CommandEpoch)
                    session.RemoteNextSequence = Math.Max(session.RemoteNextSequence, response.NextSequence);
            }
            bool terminalRequired = response.Recorded || response.Outcome is "InvalidInput" or "IdempotencyConflict" or "SequenceOutOfOrder" or "CommandEpochExpired" or "SessionExpired" or "ConsumerSuperseded";
            if (terminalRequired && !SendRemoteTerminal(session, completion.Command, response))
            {
                Console.WriteLine($"[DBG-DISCONNECT] SendRemoteTerminal failed session={session.SessionId}");
                TerminateSession(session);
                session.ClientPeer.Disconnect();
                return;
            }
            // 冒険操作として投入した command は、state batch と terminal の後に操作結果も返す。
            CompleteRemoteAdventureOperation(session, completion);
            if (session.RemoteBatchSequenceExhaustion == RemoteBatchSequenceExhaustionState.AwaitingCommandTerminal)
                RetireExhaustedRemoteSession(session);
        }

        private static bool SendRemoteTerminal(GatewaySession session, NormalProgressCommand command, NormalProgressResponse response)
            => SendControl(session.ClientPeer, new ProgressTerminalPacket
            {
                ProtocolVersion = 2, Operation = command.Operation, Outcome = response.Outcome, Recorded = response.Recorded,
                CommandEpoch = response.CommandEpoch == 0 ? command.CommandEpoch : response.CommandEpoch,
                RequestedSequence = command.Sequence, NextSequence = response.NextSequence, ProgressRevision = response.ProgressRevision,
                Message = response.Message,
            });

        private enum ProgressStateBatchKind { Admission = 1, Command = 2, Invalidation = 3 }

        private sealed record ProgressStateBatch(long BatchSequence, ProgressStateBatchKind Kind, string Operation,
            long CommandEpoch, long RequestedSequence, long ProgressRevision, int ChangedDomainMask,
            int InventorySlotCount, int EquipmentSlotCount, int CurrencyCount, int StatusCount, int QuestCount,
            int QuestObjectiveCount, int SkillCount, int SkillLoadoutCount, int CompendiumCount,
            int ShopCatalogCount, int RecipeCount, int RecipeIngredientCount);
        /// <summary>Opaque immutable send plan built on the main loop. Publishing consumes its batch sequence before Begin.</summary>
        private sealed class PreparedRemoteProjection
        {
            private readonly List<Func<bool>> _sends = [];
            private int _publishStarted;
            internal long BatchSequence;
            internal long BaselineBatchSequence;
            internal int MaximumHealth;
            internal int CurrentHealth;
            internal bool ConsumesBatch = true;
            internal void AddSend(Func<bool> send) => _sends.Add(send);
            internal bool Publish(GatewaySession session)
            {
                if (Interlocked.CompareExchange(ref _publishStarted, 1, 0) != 0 || session.RemoteBatchSequence != BaselineBatchSequence)
                    return false;
                // The sequence is consumed before Begin. It is intentionally never rolled back after a partial send.
                if (ConsumesBatch) session.RemoteBatchSequence = BatchSequence;
                foreach (Func<bool> send in _sends)
                    if (!send()) return false;
                if (session.RemoteBatchSequence != (ConsumesBatch ? BatchSequence : BaselineBatchSequence))
                    return false;
                if (!ConsumesBatch) return true;
                // Health and exhaustion are observable projection state and advance only after the entire bundle.
                session.RemoteMaximumHealth = MaximumHealth;
                session.RemoteCurrentHealth = CurrentHealth;
                if (BatchSequence == long.MaxValue)
                    session.RemoteBatchSequenceExhaustion = RemoteBatchSequenceExhaustionState.AwaitingInvalidationAck;
                return true;
            }
        }

        private static PreparedRemoteProjection? PrepareRemoteInvalidationProjection(GatewaySession session, PlayerSnapshot snapshot,
            Func<object, Func<bool>, bool>? sendOverride = null)
        {
            var projection = new PreparedRemoteProjection { BaselineBatchSequence = session.RemoteBatchSequence };
            PlayerSnapshot? source = session.RemoteProgressSnapshot;
            if (source is not null && snapshot.ProgressRevision <= source.ProgressRevision)
            {
                if (snapshot.ProgressRevision != source.ProgressRevision ||
                    !System.Text.Json.JsonSerializer.Serialize(snapshot).Equals(
                        System.Text.Json.JsonSerializer.Serialize(source), StringComparison.Ordinal))
                    return null;
                projection.ConsumesBatch = false;
                projection.BatchSequence = session.RemoteBatchSequence;
                projection.MaximumHealth = session.RemoteMaximumHealth;
                projection.CurrentHealth = session.RemoteCurrentHealth;
                return projection;
            }
            if (!ProjectRemoteSnapshot(session, snapshot, [], ProgressStateBatchKind.Invalidation,
                sendOverride: (packet, send) =>
                {
                    projection.AddSend(() => sendOverride?.Invoke(packet, send) ?? send());
                    return true;
                }, preparation: projection))
                return null;
            return projection;
        }

        private static PreparedRemoteProjection? PrepareGatherProjection(GatewaySession session, PlayerSnapshot snapshot,
            NormalProgressCommand command, NormalProgressResponse response)
        {
            PlayerSnapshot source = session.RemoteProgressSnapshot!;
            var projection = new PreparedRemoteProjection { BaselineBatchSequence = session.RemoteBatchSequence };
            if (snapshot.ProgressRevision > source.ProgressRevision)
            {
                if (!ProjectRemoteSnapshot(session, snapshot, [], ProgressStateBatchKind.Invalidation,
                    sendOverride: (packet, send) => { projection.AddSend(send); return true; }, preparation: projection)) return null;
            }
            else if (snapshot.ProgressRevision == source.ProgressRevision &&
                     System.Text.Json.JsonSerializer.Serialize(snapshot).Equals(System.Text.Json.JsonSerializer.Serialize(source), StringComparison.Ordinal))
            {
                projection.ConsumesBatch = false;
                projection.BatchSequence = session.RemoteBatchSequence;
                projection.MaximumHealth = session.RemoteMaximumHealth;
                projection.CurrentHealth = session.RemoteCurrentHealth;
            }
            else return null;
            projection.AddSend(() => SendRemoteTerminal(session, command, response));
            return projection;
        }

        private static bool ProjectRemoteSnapshot(GatewaySession session, PlayerSnapshot snapshot, IReadOnlyList<string> domains,
            ProgressStateBatchKind kind = ProgressStateBatchKind.Admission, string operation = "", long commandEpoch = 0,
            long requestedSequence = 0, Func<object, Func<bool>, bool>? sendOverride = null, PreparedRemoteProjection? preparation = null)
        {
            // Build and validate every body packet before allocating the next sequence or emitting Begin.  A
            // malformed projection is therefore invisible to the client and cannot consume a sequence number.
            try
            {
                bool all = kind is ProgressStateBatchKind.Admission or ProgressStateBatchKind.Invalidation;
                bool inventory = all || domains.Contains("Inventory", StringComparer.Ordinal);
                bool equipment = all || domains.Contains("Equipment", StringComparer.Ordinal);
                bool wallet = all || domains.Contains("Wallet", StringComparer.Ordinal);
                bool statusDomain = all || domains.Contains("Status", StringComparer.Ordinal);
                bool questDomain = all || domains.Contains("Quest", StringComparer.Ordinal);
                bool skillDomain = all || domains.Contains("Skill", StringComparer.Ordinal);
                bool compendiumDomain = all || domains.Contains("Compendium", StringComparer.Ordinal);
                bool includeCatalog = kind == ProgressStateBatchKind.Admission;
                var sends = new List<Func<bool>>();
                NetPeer targetPeer = session.ClientPeer;
                bool Send<T>(T packet) where T : class, new() => sendOverride?.Invoke(packet, () => SendControl(targetPeer, packet)) ?? SendControl(targetPeer, packet);
                void Queue<T>(T packet) where T : class, new() => sends.Add(() => Send(packet));

                int nextMaximumHealth = session.RemoteMaximumHealth;
                int nextCurrentHealth = session.RemoteCurrentHealth;
                int questCount = 0;
                int objectiveCount = 0;

                if (inventory)
                    for (int slot = 0; slot < 24; slot++)
                    {
                        ProgressInventoryStack? stack = snapshot.Inventory.SingleOrDefault(x => x.Slot == slot);
                        Queue(new InventorySlotStatePacket { SlotIndex = slot, ItemId = stack?.ItemId ?? string.Empty, Count = stack?.Quantity ?? 0L });
                    }
                if (equipment)
                    for (int slot = 0; slot < 3; slot++)
                        Queue(new EquipmentSlotStatePacket { EquipSlot = slot, ItemId = snapshot.Equipment.SingleOrDefault(x => x.EquipmentSlot == slot)?.ItemId ?? string.Empty });
                if (wallet)
                    Queue(new CurrencyStatePacket { Gold = snapshot.Gold });
                if (statusDomain)
                {
                    ProgressStatusSnapshot status = snapshot.Status ?? throw new InvalidOperationException("Remote progress snapshot is missing status.");
                    if (!TryProjectRemoteCombat(status.Level, out int maxHealth, out int maxMana, out int attack))
                        throw new InvalidOperationException("Remote progress snapshot has invalid combat status.");
                    int currentHealth = session.RemoteCurrentHealth < 0 ? maxHealth : Math.Clamp(maxHealth - Math.Max(0, session.RemoteMaximumHealth - session.RemoteCurrentHealth), 0, maxHealth);
                    nextMaximumHealth = maxHealth;
                    nextCurrentHealth = currentHealth;
                    Queue(new StatusStatePacket { Level = status.Level, Experience = status.Experience,
                        ExperienceToNextLevel = checked(100L * status.Level), UnspentSkillPoints = status.UnspentSkillPoints, Class = status.CharacterClass,
                        MaxHealth = maxHealth, CurrentHealth = currentHealth, MaxMana = maxMana, CurrentMana = maxMana, Attack = attack });
                }
                if (questDomain)
                {
                    // snapshot の受注済みクエストに加え、未受注の catalog クエストも Available として配る。
                    // 依頼人 Node / クエスト看板は受注前のクエストと前提条件（CanAccept）を表示に使う。
                    Dictionary<string, ProgressQuestSnapshot> accepted = new(StringComparer.Ordinal);
                    foreach (ProgressQuestSnapshot quest in snapshot.Quests)
                    {
                        if (!CurrentQuestCatalog.TryGet(quest.QuestId, out QuestDefinition definition) || quest.ObjectiveCounts.Length > definition.Objectives.Count || !accepted.TryAdd(quest.QuestId, quest))
                            throw new InvalidOperationException("Remote progress snapshot has an invalid quest projection.");
                    }
                    foreach (QuestDefinition definition in CurrentQuestCatalog.Quests)
                    {
                        accepted.TryGetValue(definition.Id, out ProgressQuestSnapshot? quest);
                        long[] counts = quest?.ObjectiveCounts ?? new long[definition.Objectives.Count];
                        int status = quest?.Status ?? (int)QuestStatus.Available;
                        bool canAccept = status == (int)QuestStatus.Available && RemoteQuestProjection.CanAccept(definition, accepted);
                        questCount = checked(questCount + 1);
                        objectiveCount = checked(objectiveCount + counts.Length);
                        Queue(new QuestStatePacket
                        {
                            QuestId = definition.Id, Status = status, Title = definition.Title, Summary = definition.Summary, ObjectiveCount = counts.Length, RewardExperience = definition.RewardExperience,
                            CanAccept = canAccept, CanAbandon = definition.CanAbandon,
                            UnavailableReason = !canAccept && status == (int)QuestStatus.Available ? definition.UnavailableReason : string.Empty,
                            RequesterNodeId = definition.RequesterNodeId ?? string.Empty,
                            NextObjective = RemoteQuestProjection.NextObjective(definition, counts),
                        });
                        for (int index = 0; index < counts.Length; index++)
                            Queue(new QuestObjectiveStatePacket { QuestId = definition.Id, ObjectiveIndex = index, Description = definition.Objectives[index].Description, Progress = counts[index], Required = definition.Objectives[index].RequiredCount });
                    }
                }
                if (skillDomain)
                {
                    ProgressStatusSnapshot status = snapshot.Status ?? throw new InvalidOperationException("Remote progress snapshot is missing status.");
                    HashSet<string> learned = snapshot.LearnedSkillIds.ToHashSet(StringComparer.Ordinal);
                    foreach (SkillDefinition skill in CurrentSkillCatalog.Skills)
                        Queue(new SkillStatePacket { SkillId = skill.Id, Name = skill.Name, Description = skill.Description, RequiredLevel = skill.RequiredLevel, PointCost = skill.PointCost, ParentSkillId = skill.ParentSkillId, TreeRow = skill.TreeRow, TreeColumn = skill.TreeColumn, CooldownSeconds = (float)skill.CooldownSeconds, IsUnlocked = status.Level >= skill.RequiredLevel, IsLearned = learned.Contains(skill.Id), CanUnlock = status.Level >= skill.RequiredLevel && !learned.Contains(skill.Id) });
                    for (int slot = 0; slot < snapshot.SkillLoadout.Length; slot++)
                        Queue(new SkillLoadoutStatePacket { Slot = slot, SkillId = snapshot.SkillLoadout[slot] });
                }
                if (compendiumDomain)
                {
                    HashSet<string> discovered = snapshot.DiscoveredItems.Select(x => x.ItemId).ToHashSet(StringComparer.Ordinal);
                    foreach (ItemDefinition item in CurrentItemCatalog.Items)
                        Queue(new CompendiumEntryStatePacket { EntryId = item.Id, IsEnemy = false, Name = item.Name, IsDiscovered = discovered.Contains(item.Id) });
                    foreach (ProgressEnemyKillCount kill in snapshot.EnemyKills)
                        Queue(new CompendiumEntryStatePacket { EntryId = kill.EnemyId, IsEnemy = true, IsDiscovered = true, KillCount = kill.Count });
                }
                if (includeCatalog)
                {
                    foreach (ItemDefinition item in CurrentItemCatalog.Items)
                        Queue(new ShopCatalogEntryPacket { ItemId = item.Id, Name = item.Name, Category = (int)item.Category, EquipSlot = item.EquipSlot.HasValue ? (int)item.EquipSlot.Value : -1, BuyPrice = item.BuyPrice, SellPrice = item.SellPrice, MaxStack = item.MaxStack, FlatDefense = item.FlatDefense, CanPurchase = item.CanPurchase });
                    foreach (RecipeDefinition recipe in CurrentItemCatalog.Recipes)
                    {
                        Queue(new RecipeStatePacket { RecipeId = recipe.Id, Name = recipe.Name, ResultItemId = recipe.ResultItemId, ResultCount = recipe.ResultCount, IngredientCount = recipe.Ingredients.Count });
                        for (int index = 0; index < recipe.Ingredients.Count; index++)
                            Queue(new RecipeIngredientStatePacket { RecipeId = recipe.Id, IngredientIndex = index, ItemId = recipe.Ingredients[index].ItemId, Count = recipe.Ingredients[index].Count });
                    }
                }

                long batchSequence = checked(session.RemoteBatchSequence + 1);
                var batch = new ProgressStateBatch(batchSequence, kind, operation, commandEpoch, requestedSequence,
                    snapshot.ProgressRevision, kind == ProgressStateBatchKind.Admission ? 255 : kind == ProgressStateBatchKind.Invalidation ? 127 : DomainMask(domains),
                    inventory ? 24 : 0, equipment ? 3 : 0, wallet ? 1 : 0, statusDomain ? 1 : 0,
                    questCount, objectiveCount, skillDomain ? CurrentSkillCatalog.Skills.Count : 0, skillDomain ? snapshot.SkillLoadout.Length : 0,
                    compendiumDomain ? checked(CurrentItemCatalog.Items.Count + snapshot.EnemyKills.Length) : 0,
                    includeCatalog ? CurrentItemCatalog.Items.Count : 0, includeCatalog ? CurrentItemCatalog.Recipes.Count : 0,
                    includeCatalog ? CurrentItemCatalog.Recipes.Sum(x => x.Ingredients.Count) : 0);
                if (!SendProgressBatchBegin(session, batch, sendOverride, targetPeer)) return false;
                foreach (Func<bool> send in sends)
                    if (!send()) return false;
                if (!SendProgressBatchEnd(session, batch, sendOverride, targetPeer)) return false;
                if (preparation is null)
                {
                    session.RemoteBatchSequence = batchSequence;
                    if (batchSequence == long.MaxValue)
                        session.RemoteBatchSequenceExhaustion = kind switch
                        {
                            ProgressStateBatchKind.Command => RemoteBatchSequenceExhaustionState.AwaitingCommandTerminal,
                            ProgressStateBatchKind.Invalidation => RemoteBatchSequenceExhaustionState.AwaitingInvalidationAck,
                            _ => RemoteBatchSequenceExhaustionState.None,
                        };
                    session.RemoteMaximumHealth = nextMaximumHealth;
                    session.RemoteCurrentHealth = nextCurrentHealth;
                }
                else { preparation.BatchSequence = batchSequence; preparation.MaximumHealth = nextMaximumHealth; preparation.CurrentHealth = nextCurrentHealth; }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int DomainMask(IReadOnlyList<string> domains)
        {
            int mask = 0;
            foreach (string domain in domains) mask |= domain switch
            {
                "Inventory" => 1, "Equipment" => 2, "Wallet" => 4, "Status" => 8,
                "Quest" => 16, "Skill" => 32, "Compendium" => 64, _ => 0,
            };
            return mask;
        }

        private static bool SendProgressBatchBegin(GatewaySession session, ProgressStateBatch batch, Func<object, Func<bool>, bool>? sendOverride = null, NetPeer? targetPeer = null)
        {
            var packet = new ProgressStateBatchBeginPacket
            {
                ProtocolVersion = 2, BatchSequence = batch.BatchSequence, Kind = (int)batch.Kind, Operation = batch.Operation, CommandEpoch = batch.CommandEpoch, RequestedSequence = batch.RequestedSequence, ProgressRevision = batch.ProgressRevision, ChangedDomainMask = batch.ChangedDomainMask,
                InventorySlotCount = batch.InventorySlotCount, EquipmentSlotCount = batch.EquipmentSlotCount, CurrencyCount = batch.CurrencyCount, StatusCount = batch.StatusCount, QuestCount = batch.QuestCount, QuestObjectiveCount = batch.QuestObjectiveCount, SkillCount = batch.SkillCount, SkillLoadoutCount = batch.SkillLoadoutCount, CompendiumCount = batch.CompendiumCount, ShopCatalogCount = batch.ShopCatalogCount, RecipeCount = batch.RecipeCount, RecipeIngredientCount = batch.RecipeIngredientCount,
            };
            NetPeer peer = targetPeer ?? session.ClientPeer;
            return sendOverride?.Invoke(packet, () => SendControl(peer, packet)) ?? SendControl(peer, packet);
        }
        private static bool SendProgressBatchEnd(GatewaySession session, ProgressStateBatch batch, Func<object, Func<bool>, bool>? sendOverride = null, NetPeer? targetPeer = null)
        {
            var packet = new ProgressStateBatchEndPacket
            {
                ProtocolVersion = 2, BatchSequence = batch.BatchSequence, Kind = (int)batch.Kind, Operation = batch.Operation, CommandEpoch = batch.CommandEpoch, RequestedSequence = batch.RequestedSequence, ProgressRevision = batch.ProgressRevision, ChangedDomainMask = batch.ChangedDomainMask,
                InventorySlotCount = batch.InventorySlotCount, EquipmentSlotCount = batch.EquipmentSlotCount, CurrencyCount = batch.CurrencyCount, StatusCount = batch.StatusCount, QuestCount = batch.QuestCount, QuestObjectiveCount = batch.QuestObjectiveCount, SkillCount = batch.SkillCount, SkillLoadoutCount = batch.SkillLoadoutCount, CompendiumCount = batch.CompendiumCount, ShopCatalogCount = batch.ShopCatalogCount, RecipeCount = batch.RecipeCount, RecipeIngredientCount = batch.RecipeIngredientCount,
            };
            NetPeer peer = targetPeer ?? session.ClientPeer;
            return sendOverride?.Invoke(packet, () => SendControl(peer, packet)) ?? SendControl(peer, packet);
        }

        /// <summary>
        /// Remote 権威 snapshot の body 装備から静的防御値を導出する。Gateway は装備状態を持たないため、
        /// 最後に受け取った canonical snapshot と共有カタログだけを根拠にする。
        /// </summary>
        private static int ResolveRemoteFlatDefense(GatewaySession session)
        {
            if (session.RemoteProgressSnapshot?.Equipment is not ProgressEquipmentStack[] equipment)
                return 0;
            foreach (ProgressEquipmentStack stack in equipment)
            {
                if (stack.EquipmentSlot == (int)EquipmentSlot.Body &&
                    Inventories.TryGetItem(stack.ItemId, out ItemDefinition definition) &&
                    definition.Category == ItemCategory.Equipment && definition.EquipSlot == EquipmentSlot.Body)
                    return Math.Max(0, definition.FlatDefense);
            }
            return 0;
        }

        /// <summary>
        /// session の level / 攻撃力 / 最大 HP を成果物に応じて返す。remote は accepted 済み snapshot が
        /// 唯一の権威で、無ければ false（進行未確定のまま Zone へ効果を送らない）。Legacy はローカル StatusService。
        /// </summary>
        private static bool TryGetSessionCombatStatus(GatewaySession session, out int level, out int attack, out int maxHealth)
        {
            if (_security.ProgressMode == GatewayProgressMode.Remote)
            {
                level = session.RemoteProgressSnapshot?.Status?.Level ?? 0;
                return TryProjectRemoteCombat(level, out maxHealth, out _, out attack);
            }
            StatusSnapshot status = Statuses.GetSnapshot(session.UserId);
            level = status.Level; attack = status.Attack; maxHealth = status.MaxHealth;
            return true;
        }

        private static bool TryProjectRemoteCombat(int level, out int maxHealth, out int maxMana, out int attack)
        {
            try { maxHealth = checked(100 + checked((level - 1) * 20)); maxMana = checked(50 + checked((level - 1) * 10)); attack = checked(10 + checked((level - 1) * 2)); return level > 0; }
            catch (OverflowException) { maxHealth = maxMana = attack = 0; return false; }
        }

        private static void RetireExhaustedRemoteSession(GatewaySession session)
        {
            NetPeer peer = session.ClientPeer;
            session.RemoteBatchSequenceExhaustion = RemoteBatchSequenceExhaustionState.Retiring;
            TerminateSession(session);
            QueueDeferredRemoteDisconnect(peer);
        }

        /// <summary>
        /// 拒否応答を送出した peer の物理切断を main loop へ保留します。
        /// 投入済みの ReliableOrdered 応答が送出される前に切ると、クライアントは理由なく
        /// 切断されたようにしか見えないため（admission/refresh 失敗の SessionRejected が該当）。
        /// </summary>
        private static void QueueDeferredRemoteDisconnect(NetPeer peer)
        {
            if (!DeferredRemoteExhaustedDisconnects.Any(item => ReferenceEquals(item.Peer, peer) && item.HostGeneration == Volatile.Read(ref _activeHostGeneration)))
                DeferredRemoteExhaustedDisconnects.Add(new DeferredRemoteExhaustedDisconnect(peer, Volatile.Read(ref _activeHostGeneration), RemainingTicks: 2));
        }

        private static bool IsDeferredRemoteExhaustedDisconnect(NetPeer peer) =>
            DeferredRemoteExhaustedDisconnects.Any(item => ReferenceEquals(item.Peer, peer) && item.HostGeneration == Volatile.Read(ref _activeHostGeneration));

        private static void RemoveDeferredRemoteExhaustedDisconnect(NetPeer peer) =>
            DeferredRemoteExhaustedDisconnects.RemoveAll(item => ReferenceEquals(item.Peer, peer));

        private static void DrainDeferredRemoteExhaustedDisconnects()
        {
            for (int index = DeferredRemoteExhaustedDisconnects.Count - 1; index >= 0; index--)
            {
                DeferredRemoteExhaustedDisconnect pending = DeferredRemoteExhaustedDisconnects[index];
                if (pending.HostGeneration != Volatile.Read(ref _activeHostGeneration))
                {
                    DeferredRemoteExhaustedDisconnects.RemoveAt(index);
                    continue;
                }
                if (pending.RemainingTicks > 1)
                {
                    DeferredRemoteExhaustedDisconnects[index] = pending with { RemainingTicks = pending.RemainingTicks - 1 };
                    continue;
                }
                DeferredRemoteExhaustedDisconnects.RemoveAt(index);
                Console.WriteLine($"[DBG-DISCONNECT] DeferredRemoteExhausted peer={pending.Peer}");
                pending.Peer.Disconnect();
            }
        }

        private static void StartRemoteInitialZoneJoin(GatewaySession session)
        {
            if (session.RemoteProgressConsumer is not RemoteProgressConsumer progress ||
                progress.UserId != session.UserId || progress.RoutingOwnerFencingToken != session.OwnershipFencingToken)
            {
                ReleaseFreshAuthDrainSession(session);
                RejectSession(session, "ProgressUnavailable");
                return;
            }
            if (FreshAuthDrainSessions.TryGetValue(session,out GatewayFreshAuthPlacementDrainCoordinator.IncomingLease? freshLease))
            {
                FreshAuthDrainSessions.Remove(session);
                if(!freshLease.CompleteRegistered(session))
                {
                    freshLease.Dispose();
                    _remoteLifecycle?.CancelSession(session);
                    SendControl(session.ClientPeer,new SessionRejectedPacket { Reason="RecoveryRequired" });
                    session.ClientPeer.Disconnect();
                    return;
                }
            }
            if (PendingNormalReplacements.TryGetValue(session.UserId,out PendingNormalReplacement? replacement) &&
                ReferenceEquals(replacement.StagedSession,session))
            {
                replacement.AdmissionStarted=false;
                if (_normalReplacements?.NotifyStagedConsumer(session.UserId,replacement.RetirementId,progress)!=true)
                {
                    Console.WriteLine($"[DBG-DISCONNECT] NotifyStagedConsumer failed session={session.SessionId}");
                    _normalReplacements?.Fail(session.UserId,replacement.RetirementId);
                    TerminateSession(session);
                    SendControl(session.ClientPeer,new SessionRejectedPacket { Reason="RecoveryRequired" });
                    session.ClientPeer.Disconnect();
                }
                return;
            }
            if (session.RemoteRecoveryPlacementHint is RecoveryPlacementHint recoveryHint)
            {
                if (_gatherPermitRecovery?.TryRegisterTarget(session, progress, recoveryHint) != true) RejectSession(session, "RecoveryRequired");
                return;
            }
            // No durable recovery target was supplied.  Starting a second initial admission while a
            // local active placement remains would duplicate a player, so preserve the existing
            // fail-closed rejection after giving ProgressServer a chance to provide its exact hint.
            if (_zoneEventRuntime?.HasActiveAdmissionByUser(session.UserId) == true)
            {
                RejectSession(session, "RecoveryRequired");
                return;
            }
            session.RemoteGuildConsumer = new RemoteGuildConsumer(progress.UserId, progress.AuthSessionId,
                progress.SessionEpoch, progress.ConsumerEpoch, progress.ConsumerClaimId, progress.GatewayInstanceId,
                progress.RoutingOwnerFencingToken);
            session.RemoteFriendConsumer = new RemoteFriendConsumer(progress.UserId, progress.AuthSessionId,
                progress.SessionEpoch, progress.ConsumerEpoch, progress.ConsumerClaimId, progress.GatewayInstanceId,
                progress.RoutingOwnerFencingToken);
            SessionsByClient[session.ClientPeer] = session;
            Sessions.Register(session);
            if (session.RemoteProgressConsumer is RemoteProgressConsumer consumer &&
                RemoteInitialCleanupTombstones.TryGetValue(consumer.AuthSessionId, out RemoteInitialCleanupTombstone? tombstone) &&
                SameCleanupIdentity(tombstone.Origin, session, consumer))
            {
                // A same-authentication re-Hello has completed Register and ownership acquisition.  It remains
                // invisible while its fresh consumer drives the old immutable placement UUID to Close(0).
                tombstone.StagedSession = session;
                if (tombstone.Phase == RemoteInitialCleanupPhase.AwaitReceipt)
                    RequestRemoteInitialCleanupAckRetry(tombstone);
                PumpRemoteInitialCleanupTombstones();
                return;
            }
            string? preferred = InitialZoneSelection.ResolvePreferredZoneName(
                session.RemoteInitialZoneName, session.RemoteInitialZoneId, InitialZoneId, InitialZoneName);
            StartZoneQuery(new PendingJoin(session, IsInitialJoin: true), null, preferred, null);
        }

        private static void PumpNormalReplacementSuccessors()
        {
            if(_normalReplacements is null) return;
            foreach(PendingNormalReplacement replacement in PendingNormalReplacements.Values.ToArray())
            {
                if(replacement.SuccessorReadyToComplete && replacement.StagedSession is GatewaySession completedSession &&
                    replacement.Successor is GatewayNormalReplacementCoordinator.SuccessorLease completedSuccessor)
                {
                    if(completedSuccessor.Complete()) FinishNormalReplacement(completedSession);
                    continue;
                }
                if(_normalReplacements.NeedsSuccessorRegister(replacement.Auth.UserId,replacement.RetirementId))
                { TryStartNormalReplacementAdmission(replacement); continue; }
                GatewaySession? session=replacement.StagedSession;
                if(session?.RemoteProgressConsumer is null) continue;
                if(NormalReplacementSuccessors.TryGetValue(session,out GatewayNormalReplacementCoordinator.SuccessorLease? existingSuccessor))
                {
                    if(!GatherProjectionContexts.ContainsKey(session) &&
                        Sessions.TryGetSession(session.SessionId,out GatewaySession? active) && ReferenceEquals(active,session))
                        TryStartRetiredGatherProjection(session,existingSuccessor);
                    continue;
                }
                if(!_normalReplacements.TryClaimSuccessor(replacement.Auth.UserId,replacement.RetirementId,out GatewayNormalReplacementCoordinator.SuccessorLease? successor) || successor is null) continue;
                replacement.Successor=successor; replacement.SuccessorReadyToComplete=false; NormalReplacementSuccessors.Add(session,successor);
                session.RemoteGuildConsumer=new RemoteGuildConsumer(successor.Consumer.UserId,successor.Consumer.AuthSessionId,successor.Consumer.SessionEpoch,
                    successor.Consumer.ConsumerEpoch,successor.Consumer.ConsumerClaimId,successor.Consumer.GatewayInstanceId,successor.Consumer.RoutingOwnerFencingToken);
                string? preferred=InitialZoneSelection.ResolvePreferredZoneName(session.RemoteInitialZoneName,session.RemoteInitialZoneId,InitialZoneId,InitialZoneName);
                StartZoneQuery(new PendingJoin(session,IsInitialJoin:true),null,preferred,null);
            }
        }

        private static void PumpNormalReplacementDiagnostics()
        {
            if (_normalReplacements is null) return;
            DateTime now = DateTime.UtcNow;
            foreach (PendingNormalReplacement replacement in PendingNormalReplacements.Values)
            {
                GatewayNormalReplacementPhase? phase = _normalReplacements.GetPhase(
                    replacement.Auth.UserId, replacement.RetirementId);
                if (phase is null) continue;
                if (!ShouldEmitNormalReplacementStallWarning(phase.Value, now,
                    ref replacement.DiagnosticPhase, ref replacement.DiagnosticPhaseSinceUtc,
                    ref replacement.DiagnosticWarningEmitted)) continue;
                GatewayNormalReplacementDiagnostic? diagnostic = _normalReplacements.GetDiagnostic(
                    replacement.Auth.UserId, replacement.RetirementId);
                if (diagnostic is null || diagnostic.Phase != phase) continue;
                Console.WriteLine(
                    $"[WARN] Normal replacement stalled: sourceZone={replacement.SourceSession.CurrentZoneId}, " +
                    $"destinationZone={replacement.InitialZoneId}, phase={diagnostic.Phase}, " +
                    $"drainReady={diagnostic.DrainReady}, sameAuthentication={diagnostic.SameAuthentication}, " +
                    $"stagedConsumerReady={diagnostic.StagedConsumerReady}, sourceOwnerBound={diagnostic.SourceOwnerBound}.");
            }
        }

        internal static bool ShouldEmitNormalReplacementStallWarning(
            GatewayNormalReplacementPhase phase,
            DateTime nowUtc,
            ref GatewayNormalReplacementPhase? observedPhase,
            ref DateTime phaseSinceUtc,
            ref bool warningEmitted)
        {
            if (observedPhase != phase)
            {
                observedPhase = phase;
                phaseSinceUtc = nowUtc;
                warningEmitted = false;
                return false;
            }
            if (warningEmitted || nowUtc - phaseSinceUtc < NormalReplacementStallWarningDelay) return false;
            warningEmitted = true;
            return true;
        }

        /// <summary>Starts a fresh Progress registration only after its old C2 retirement is locally durable.</summary>
        private static void PumpFreshAuthPlacementDrains()
        {
            if (_freshAuthPlacementDrains is null || _remoteLifecycle is null) return;
            while (_freshAuthPlacementDrains.TryClaimAnyIncoming(out GatewayFreshAuthPlacementDrainCoordinator.IncomingLease? lease) && lease is not null)
            {
                bool queued=false;
                try
                {
                    if (lease.Value.Peer is not NetPeer peer || peer.ConnectionState == ConnectionState.Disconnected) continue;
                    GatewayFreshAuthPlacementDrainCoordinator.Incoming incoming=lease.Value;
                    var session=new GatewaySession { SessionId=incoming.Auth.AuthSessionId, UserId=incoming.Auth.UserId,
                        DisplayName=incoming.Auth.DisplayName, ClientPeer=peer, CurrentZoneId=-1,
                        RemoteInitialZoneId=incoming.InitialZoneId, RemoteInitialZoneName=incoming.InitialZoneName };
                    if(!_remoteLifecycle.TryBeginHello(session,incoming.Auth,CurrentItemCatalog.CatalogVersion,
                        ProgressCatalogBundleFingerprint.Create(CurrentItemCatalog,CurrentQuestCatalog,CurrentSkillCatalog)))
                    { SendControl(peer,new SessionRejectedPacket { Reason="RecoveryRequired" }); continue; }
                    if(!lease.MarkQueued(session)) { _remoteLifecycle.CancelSession(session); continue; }
                    FreshAuthDrainSessions.Add(session,lease);
                    queued=true;
                }
                finally { if(!queued) lease.Dispose(); }
            }
        }

        private static void ReleaseFreshAuthDrainSession(GatewaySession session)
        {
            if(FreshAuthDrainSessions.Remove(session,out GatewayFreshAuthPlacementDrainCoordinator.IncomingLease? lease))
                lease.Dispose();
        }

        private static bool TryStartRetiredGatherProjection(GatewaySession session,
            GatewayNormalReplacementCoordinator.SuccessorLease successor)
        {
            if(successor.RetiredGatherCandidateProof is not GatewayNormalReplacementLocalRuntime.RetiredSourceProof retired ||
                retired.GatherCandidate is not GatewayGatherPermitCoordinator.RetiredCandidateProof gatherProof)
            {
                MarkNormalReplacementSuccessorReady(session,successor);
                return true;
            }
            if(!gatherProof.TryClaim(successor.Consumer,out GatewayGatherPermitCoordinator.CandidateLease? candidate) || candidate is null)
                return false;
            bool started=false;
            try { return started=TryBeginGatherProjection(session,candidate,successor); }
            finally { if(!started) candidate.Dispose(); }
        }

        /// <summary>
        /// 指定アドレスのゾーンへアウトバウンド接続を確保し、接続完了後に処理する待機エントリを登録します。
        /// 既に接続中のアドレスがあれば相乗りして重複接続を避けます。
        /// </summary>
        private static bool EnsureZoneConnection(string ip, int port, PendingJoin pending)
        {
            var key = (ip, port);

            if (PendingZonesByAddress.TryGetValue(key, out var existingPeer))
            {
                // staleエントリ検出: 待機中の依頼（セッション・NPC どちらも）が無いなら古いエントリを破棄して再接続
                if (HasPendingZoneConnectionWork(existingPeer))
                {
                    GetOrAddPendingHandoffList(existingPeer).Add(pending);
                    return true;
                }
                PendingZonesByAddress.Remove(key);
            }

            var zonePeer = _zoneNet.Connect(ip, port, ConnectionKey);
            if (zonePeer == null)
            {
                Console.WriteLine($"ZoneConnect: failed to connect to {ip}:{port}");
                return false;
            }

            TrackOutboundZonePeer(zonePeer);
            PendingZonesByAddress[key]  = zonePeer;
            PendingHandoffs[zonePeer]   = new List<PendingJoin> { pending };
            Console.WriteLine($"ZoneConnect: outbound connecting to {ip}:{port}");
            return true;
        }

        /// <summary>
        /// NPC 転送先が未接続の場合に、そのアドレスへの接続確立を要求します（存在すれば既存の接続待ちに相乗り）。
        /// セッションを伴わないため <see cref="PendingHandoffs"/> ではなく <see cref="PendingNpcRelays"/> に積み、
        /// 接続確立（<see cref="OnZoneRegister"/>）時にまとめて中継します。
        /// </summary>
        /// <param name="ip">接続先ゾーンサーバーの IP。</param>
        /// <param name="port">接続先ゾーンサーバーのポート。</param>
        /// <param name="packet">接続確立後に中継する NPC 転送パケット。</param>
        /// <returns>接続要求（新規または相乗り）に成功した場合は <c>true</c>。</returns>
        private static bool EnsureZoneConnectionForNpc(string ip, int port, NpcTransferPacket packet, ZoneCoordinateFrame sourceFrame)
        {
            var key = (ip, port);

            if (PendingZonesByAddress.TryGetValue(key, out var existingPeer))
            {
                if (HasPendingZoneConnectionWork(existingPeer))
                {
                    GetOrAddPendingNpcRelayList(existingPeer).Add(new PendingNpcRelay(packet, sourceFrame));
                    return true;
                }
                PendingZonesByAddress.Remove(key);
            }

            var zonePeer = _zoneNet.Connect(ip, port, ConnectionKey);
            if (zonePeer == null)
            {
                Console.WriteLine($"ZoneConnect: failed to connect to {ip}:{port}");
                return false;
            }

            TrackOutboundZonePeer(zonePeer);
            PendingZonesByAddress[key] = zonePeer;
            PendingNpcRelays[zonePeer] = new List<PendingNpcRelay> { new(packet, sourceFrame) };
            Console.WriteLine($"ZoneConnect: outbound connecting to {ip}:{port} (NPC relay)");
            return true;
        }

        /// <summary>
        /// 指定のアウトバウンド先に、待機中のセッション参加または NPC 転送のいずれかが積まれているかを返します。
        /// アドレス単位の接続重複防止（<see cref="PendingZonesByAddress"/>）の stale 判定で、
        /// 片方のキューしか見ないと、もう片方が積んだ接続待ちを誤って古い扱いにしてしまうため両方確認します。
        /// </summary>
        /// <param name="peer">確認対象のアウトバウンド peer。</param>
        /// <returns>いずれかのキューに待機があれば <c>true</c>。</returns>
        private static bool HasPendingZoneConnectionWork(NetPeer peer)
            => PendingHandoffs.ContainsKey(peer) || PendingNpcRelays.ContainsKey(peer) || PendingGatherRecoveryControlZones.ContainsKey(peer);

        private static List<PendingJoin> GetOrAddPendingHandoffList(NetPeer peer)
        {
            if (!PendingHandoffs.TryGetValue(peer, out var list))
            {
                list = new List<PendingJoin>();
                PendingHandoffs[peer] = list;
            }
            return list;
        }

        private static List<PendingNpcRelay> GetOrAddPendingNpcRelayList(NetPeer peer)
        {
            if (!PendingNpcRelays.TryGetValue(peer, out var list))
            {
                list = new List<PendingNpcRelay>();
                PendingNpcRelays[peer] = list;
            }
            return list;
        }

        /// <summary>
        /// セッションを指定ゾーンに紐付け、クライアントへ受理通知、ゾーンへ参加通知を送ります（初回参加用）。
        /// </summary>
        private static void FinalizeJoin(GatewaySession session, ZoneConnection zone)
        {
            session.CurrentZoneId = zone.ZoneId;
            session.CurrentZoneName = zone.ZoneName;
            session.CurrentZoneManagerId = zone.ZoneManagerId;
            session.ZonePeer      = zone.Peer;
            if (!RenewSessionOwnershipNow(session))
                return;
            PeerManager.Link(session.ClientPeer, zone.Peer);

            SendControl(session.ClientPeer, new SessionAcceptedPacket
            {
                SessionId = session.SessionId,
                ZoneId    = zone.ZoneId,
                // permit は ClientJoin と全初期状態を送った後、Zone のスポーン完了通知を受けてから
                // AdventureOperationPermitPacket で別送する。ここで先行発行すると ready を追い越す。
                IsAdventureMode = false,
                AdventureOperationPermit = string.Empty,
                AdventurePermitEpoch = 0,
                AdventurePermitExpiresAtUnixMilliseconds = 0,
                TransferGeneration = session.CurrentTransferSequence,
                ZoneInstanceId = session.CurrentZoneManagerId,
            });

            (VitalsSnapshot vitals, _) = ResolveVitals(session.UserId);
            StatusSnapshot status = Statuses.GetSnapshot(session.UserId);
            SendControl(zone.Peer, new ClientJoinPacket
            {
                SessionId = session.SessionId,
                UserId = session.UserId,
                CurrentHealth = vitals.CurrentHealth,
                MaxHealth = vitals.MaxHealth,
                Attack = status.Attack,
                FlatDefense = Inventories.GetEquippedBodyFlatDefense(session.UserId),
            });

            // 到達目的は Gateway 側の観測だけで判定できるので、参加ゾーンをそのまま進行へ反映する。
            IReadOnlyList<string> updatedQuestIds = QuestProgress.ApplyZoneVisit(session.UserId, zone.ZoneName);
            bool trailRecoveryChanged = IsAdventureMode(session) && ApplyTrailRecoveryForSession(session);
            SendAllQuestStates(session);
            SendAllInventoryState(session);
            SendStatusState(session);
            bool skillLoadoutChanged = SendAllSkillStates(session);

            // 再接続で IsOnline / ゾーン名が変わるため、所属パーティへ配り直し、本人へ候補を渡す。
            NotifyPartyOfZoneChange(session);
            SendInviteCandidates(session);

            // ギルドも同様に、所属していれば在籍表示（オンライン・ゾーン名）を更新する。
            SendOwnGuildState(session);
            NotifyGuildOfZoneChange(session);
            SendGuildCandidates(session);
            session.IsInitialFullSyncSent = true;
            TrySendInitialAdventureOperationPermit(session);

            // 初期応答と初期状態は保存完了を待たせない。すべて送ったあとで変更分だけ保存候補にし、
            // 呼び出し元の制御トランザクション有無にかかわらず、ここで明示的にキューへ積む。
            if (updatedQuestIds.Count > 0 || trailRecoveryChanged || skillLoadoutChanged)
            {
                MarkLegacyPlayerDirty(session.UserId);
                EnqueueProgressSave(session.ClientPeer, session);
            }

            Console.WriteLine($"Session accepted: user={session.UserId}, session={session.SessionId}, zone={zone.ZoneId}");
        }

        private static void FinalizeRemoteJoin(GatewaySession session, ZoneConnection zone)
        {
            // A repeated zone query/registration for the same initial admission is a harmless no-op.  Rejecting
            // it would tear down a valid in-flight tuple.
            if (session.ZonePeer is not null || PendingRemoteZoneAdmissions.ContainsKey(session.SessionId)) return;
            if ((_zoneEventRuntime?.PendingCommitCount ?? 0) + PendingRemoteZoneAdmissions.Count + RemoteInitialCleanupTombstones.Count >= MaximumRemoteInitialAdmissionCleanupSlots)
            {
                RejectSession(session, "ProgressUnavailable");
                return;
            }
            DispatchRemoteInitialPlacement(session, zone);
        }

        private static void DispatchRemoteInitialPlacement(GatewaySession session, ZoneConnection zone)
        {
            if ((_zoneEventRuntime?.PendingCommitCount ?? 0) + PendingRemoteZoneAdmissions.Count + RemoteInitialCleanupTombstones.Count >= MaximumRemoteInitialAdmissionCleanupSlots)
            {
                RejectSession(session, "ProgressUnavailable");
                return;
            }
            if (_remotePlacementAdmissions is null || session.RemoteProgressConsumer is not RemoteProgressConsumer consumer ||
                session.RemoteProgressSnapshot is not PlayerSnapshot || zone.ZoneGeneration <= 0)
            {
                RejectSession(session, "ProgressUnavailable");
                return;
            }
            if (!_remotePlacementAdmissions.TryCreateAttempt(consumer, zone.ZoneManagerId, zone.ZoneGeneration, zone.ZoneName, false, out RemoteZonePlacementAttempt? attempt) ||
                !_remotePlacementAdmissions.TryBegin(attempt!, CancellationToken.None))
            {
                RejectSession(session, "ProgressUnavailable");
                return;
            }
            PendingRemoteZoneAdmissions.Add(session.SessionId, new PendingRemoteZoneAdmission(session, zone, attempt!, session.RemoteAttemptGeneration, session.OwnershipFencingToken, consumer));
        }

        private static void DrainRemoteZonePlacementAdmissions()
        {
            DateTime now = RemoteZoneReadyDeadlineUtcNow();
            foreach (PendingRemoteZoneAdmission expired in PendingRemoteZoneAdmissions.Values.Where(value => value.ClientJoinQueued && value.ReadyDeadlineUtc is DateTime deadline && now >= deadline).ToArray())
            {
                if (PendingRemoteZoneAdmissions.TryGetValue(expired.Session.SessionId, out PendingRemoteZoneAdmission? current) && ReferenceEquals(current, expired))
                {
                    FailRemoteZoneAdmission(expired, "ZoneReadyTimeout", "ReadyDeadline");
                }
            }
            while (_remotePlacementAdmissions?.TryDequeue(out RemoteZonePlacementCompletion? completion) == true)
            {
                PendingRemoteZoneAdmission? advancePending = null;
                try
                {
                    if (TryHandleRemoteInitialCleanupCompletion(completion!))
                        continue;
                    if (_normalReplacements?.TryHandlePlacementCompletion(completion!) == true)
                        continue;
                    if (_freshAuthPlacementDrains?.TryHandlePlacementCompletion(completion!) == true)
                        continue;
                    if (!PendingRemoteZoneAdmissions.TryGetValue(completion!.Attempt.Consumer.AuthSessionId, out PendingRemoteZoneAdmission? pending) ||
                        pending.Attempt != completion.Attempt || !IsRemoteZoneAdmissionCurrent(pending))
                    {
                        if (pending is not null && IsCurrentSessionReference(pending.Session)) { PendingRemoteZoneAdmissions.Remove(pending.Session.SessionId); RejectSession(pending.Session, "ProgressUnavailable"); }
                        continue;
                    }
                    // Prepare and Activate are deliberately separate immutable operations.  A successful Prepare
                    // advances only after its completion permit is released below; it must never reject the session.
                    if (completion.Attempt.Operation == RemoteZonePlacementOperation.Prepare && completion.Outcome == "Ok")
                    {
                        advancePending = pending;
                    }
                    else if (!completion.IsReady || !_remotePlacementAdmissions.TryAccept(completion) ||
                        !IsRemoteZoneAdmissionCurrent(pending))
                    {
                        if (pending is not null && IsCurrentSessionReference(pending.Session)) { PendingRemoteZoneAdmissions.Remove(pending.Session.SessionId); RejectSession(pending.Session, "ProgressUnavailable"); }
                        continue;
                    }
                    if (advancePending is null)
                    {
                        if (pending.Session.RemoteProgressSnapshot is not PlayerSnapshot snapshot || snapshot.Status is not ProgressStatusSnapshot status ||
                            !TryProjectRemoteCombat(status.Level, out int maxHealth, out _, out int attack))
                        {
                            PendingRemoteZoneAdmissions.Remove(pending.Session.SessionId); RejectSession(pending.Session, "ProgressUnavailable"); continue;
                        }
                        // Join2 is the zone's immutable initial-spawn input.  It must carry the projected HP,
                        // but cannot install it on the gateway session until the matching Ready2 fence passes.
                        int currentHealth = pending.Session.RemoteCurrentHealth < 0
                            ? maxHealth
                            : Math.Clamp(maxHealth - Math.Max(0, pending.Session.RemoteMaximumHealth - pending.Session.RemoteCurrentHealth), 0, maxHealth);
                        ClientJoin2Packet join = new()
                        {
                            SessionId = pending.Session.SessionId, UserId = pending.Session.UserId, CurrentHealth = currentHealth,
                            MaxHealth = maxHealth, Attack = attack, FlatDefense = ResolveRemoteFlatDefense(pending.Session), AuthSessionId = pending.Consumer.AuthSessionId, SessionEpoch = pending.Consumer.SessionEpoch,
                            ConsumerEpoch = pending.Consumer.ConsumerEpoch, ConsumerClaimId = pending.Consumer.ConsumerClaimId, GatewayInstanceId = pending.Consumer.GatewayInstanceId,
                            RoutingOwnerFencingToken = pending.Consumer.RoutingOwnerFencingToken, PlacementId = pending.Attempt.PlacementId,
                            ZoneId = pending.Zone.ZoneManagerId, ZoneName = pending.Zone.ZoneName, ZoneGeneration = pending.Zone.ZoneGeneration,
                            AdmissionAttemptId = pending.AdmissionAttemptId, AdmissionPurpose = "Initial", TransferId = string.Empty,
                        };
                        if (!SendControl(pending.Zone.Peer, join))
                        {
                            PendingRemoteZoneAdmissions.Remove(pending.Session.SessionId); RejectSession(pending.Session, "ProgressUnavailable");
                        }
                        else
                        {
                            pending.ClientJoinQueued = true;
                            // Do not extend this deadline for a duplicate/retried Join2 of the same attempt.
                            pending.ReadyDeadlineUtc ??= RemoteZoneReadyDeadlineUtcNow().AddSeconds(8);
                        }
                    }
                }
                finally
                {
                    _remotePlacementAdmissions.ReleaseCompletion(completion!);
                    _remotePlacementAdmissions.Forget(completion!.Attempt.Consumer);
                }
                if (advancePending is not null && IsRemoteZoneAdmissionCurrent(advancePending) &&
                    _remotePlacementAdmissions.TryCreateAttempt(advancePending.Consumer, advancePending.Zone.ZoneManagerId, advancePending.Zone.ZoneGeneration,
                        advancePending.Zone.ZoneName, false, out RemoteZonePlacementAttempt? activate) &&
                    _remotePlacementAdmissions.TryBegin(activate!, CancellationToken.None))
                    advancePending.Attempt = activate!;
                else if (advancePending is not null && IsCurrentSessionReference(advancePending.Session))
                {
                    PendingRemoteZoneAdmissions.Remove(advancePending.Session.SessionId);
                    RejectSession(advancePending.Session, "ProgressUnavailable");
                }
            }
            PumpRemoteInitialCleanupTombstones();
        }

        private static void OnZoneInitialAdmissionCleanupProof(ZoneInitialAdmissionCleanupProof2Packet packet, NetPeer peer)
        {
            if (packet.ProtocolVersion != 2 || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) ||
                !RemoteInitialCleanupTombstones.TryGetValue(packet.AuthSessionId, out RemoteInitialCleanupTombstone? tombstone) ||
                tombstone.Phase != RemoteInitialCleanupPhase.AwaitProof || !MatchesCleanupOrigin(tombstone.Origin, packet) ||
                zone.ZoneManagerId != tombstone.Origin.Zone.ZoneManagerId || zone.ZoneGeneration != tombstone.Origin.Zone.ZoneGeneration ||
                zone.ZoneName != tombstone.Origin.Zone.ZoneName)
                return;
            var proof = new RemoteZonePlacementCleanedZeroEventsProof(packet.CreateNewSucceeded, packet.EventPathNeverOpened,
                packet.LocalSealCloseSucceeded, packet.StorageUnknown, packet.ExistingJournal, packet.CleanupUnknown);
            if (!proof.IsClean)
            {
                tombstone.Phase = RemoteInitialCleanupPhase.RecoveryRequired;
                return;
            }
            tombstone.Proof = proof;
            tombstone.Phase = RemoteInitialCleanupPhase.CloseRetry;
            tombstone.NextAttemptUtc = DateTime.MinValue;
            PumpRemoteInitialCleanupTombstones();
        }

        private static void OnZoneInitialAdmissionCleanupAckReceipt2(ZoneInitialAdmissionCleanupAckReceipt2Packet packet, NetPeer peer)
        {
            if (packet.ProtocolVersion != 2 || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) ||
                !RemoteInitialCleanupTombstones.TryGetValue(packet.AuthSessionId, out RemoteInitialCleanupTombstone? tombstone) ||
                tombstone.Phase != RemoteInitialCleanupPhase.AwaitReceipt || tombstone.CloseAttempt is null ||
                packet.ReceiptId != tombstone.ReceiptId || !MatchesCleanupOrigin(tombstone.Origin, packet) ||
                zone.ZoneManagerId != tombstone.Origin.Zone.ZoneManagerId || zone.ZoneGeneration != tombstone.Origin.Zone.ZoneGeneration ||
                zone.ZoneName != tombstone.Origin.Zone.ZoneName || tombstone.StagedSession is null ||
                !IsCurrentSessionReference(tombstone.StagedSession) || tombstone.StagedSession.RemoteProgressConsumer is not RemoteProgressConsumer currentConsumer ||
                !SameCleanupIdentity(tombstone.Origin, tombstone.StagedSession, currentConsumer) || !TryRenewSessionOwnershipOnly(tombstone.StagedSession) || _remotePlacementAdmissions is null ||
                !_remotePlacementAdmissions.TryRetireCleanedZeroEventsClose(tombstone.CloseAttempt))
                return;
            GatewaySession? staged = tombstone.StagedSession;
            RemoteInitialCleanupTombstones.Remove(packet.AuthSessionId);
            if (staged is not null && IsCurrentSessionReference(staged) && staged.ZonePeer is null)
            {
                string? preferred = InitialZoneSelection.ResolvePreferredZoneName(staged.RemoteInitialZoneName, staged.RemoteInitialZoneId, InitialZoneId, InitialZoneName);
                StartZoneQuery(new PendingJoin(staged, IsInitialJoin: true), null, preferred, null);
            }
        }

        private static bool TryHandleRemoteInitialCleanupCompletion(RemoteZonePlacementCompletion completion)
        {
            if (!RemoteInitialCleanupTombstones.TryGetValue(completion.Attempt.Consumer.AuthSessionId, out RemoteInitialCleanupTombstone? tombstone) ||
                tombstone.Phase != RemoteInitialCleanupPhase.CloseInFlight || tombstone.CloseAttempt != completion.Attempt ||
                completion.Attempt.Operation != RemoteZonePlacementOperation.CloseZeroEvents)
                return false;
            if (completion.Outcome == "Ok")
            {
                tombstone.Phase = RemoteInitialCleanupPhase.AwaitReceipt;
                tombstone.ReceiptId = Guid.NewGuid().ToString("D");
                tombstone.NextAttemptUtc = DateTime.MinValue;
                RequestRemoteInitialCleanupAckRetry(tombstone);
            }
            else if (completion.Outcome is "Busy" or "Unavailable" or "Canceled")
            {
                tombstone.Phase = RemoteInitialCleanupPhase.CloseRetry;
                tombstone.CloseAttempt = null;
                tombstone.NextAttemptUtc = DateTime.UtcNow.AddMilliseconds(100);
            }
            else tombstone.Phase = RemoteInitialCleanupPhase.RecoveryRequired;
            return true;
        }

        private static void PumpRemoteInitialCleanupTombstones()
        {
            if (_remotePlacementAdmissions is null) return;
            DateTime observedNow = RemoteZoneReadyDeadlineUtcNow();
            foreach (RemoteInitialCleanupTombstone tombstone in RemoteInitialCleanupTombstones.Values.ToArray())
            {
                DateTime now = MonotonicRemoteInitialCleanupAckNow(tombstone, observedNow);
                if (tombstone.Phase == RemoteInitialCleanupPhase.AwaitReceipt)
                {
                    // Close may finish after the staged owner's lease was stolen.  The known HTTP outcome stays
                    // bounded, but it cannot produce a Zone Ack or retire the tombstone until a current
                    // same-authentication session has acquired a fresh fenced consumer.
                    if (now >= tombstone.NextAckSendUtc && tombstone.StagedSession is not null && IsCurrentSessionReference(tombstone.StagedSession) &&
                        tombstone.StagedSession.RemoteProgressConsumer is RemoteProgressConsumer currentConsumer &&
                        SameCleanupIdentity(tombstone.Origin, tombstone.StagedSession, currentConsumer) &&
                        TryRenewSessionOwnershipOnly(tombstone.StagedSession) &&
                        ZonesByManagerId.TryGetValue(tombstone.Origin.Zone.ZoneManagerId, out ZoneConnection? receiptZone) &&
                        receiptZone.ZoneGeneration == tombstone.Origin.Zone.ZoneGeneration && receiptZone.ZoneName == tombstone.Origin.Zone.ZoneName)
                    {
                        // Do not disconnect a valid Zone merely because its reliable queue is full: that would
                        // erase session state.  Keep the immutable tombstone and retry on bounded cadence.
                        TrySendRemoteInitialCleanupControl(receiptZone.Peer, CleanupAck(tombstone));
                        ScheduleRemoteInitialCleanupAckRetry(tombstone, now);
                    }
                    else if (!ZonesByManagerId.ContainsKey(tombstone.Origin.Zone.ZoneManagerId))
                        EnsureRemoteInitialCleanupZoneConnection(tombstone);
                    continue;
                }
                if (tombstone.Phase != RemoteInitialCleanupPhase.CloseRetry || tombstone.Proof is null || tombstone.StagedSession is null || now < tombstone.NextAttemptUtc ||
                    !IsCurrentSessionReference(tombstone.StagedSession) || tombstone.StagedSession.RemoteProgressConsumer is not RemoteProgressConsumer consumer ||
                    !SameCleanupIdentity(tombstone.Origin, tombstone.StagedSession, consumer) ||
                    !ZonesByManagerId.TryGetValue(tombstone.Origin.Zone.ZoneManagerId, out ZoneConnection? zone) ||
                    zone.ZoneGeneration != tombstone.Origin.Zone.ZoneGeneration || zone.ZoneName != tombstone.Origin.Zone.ZoneName)
                    continue;
                if (!_remotePlacementAdmissions.TryBeginCleanedZeroEventsClose(consumer, zone.ZoneManagerId, zone.ZoneGeneration, zone.ZoneName, tombstone.Proof, out RemoteZonePlacementAttempt? close))
                {
                    tombstone.NextAttemptUtc = now.AddMilliseconds(100);
                    continue;
                }
                if (!_remotePlacementAdmissions.TryBegin(close!, CancellationToken.None))
                {
                    tombstone.NextAttemptUtc = now.AddMilliseconds(100);
                    continue;
                }
                tombstone.CloseAttempt = close;
                tombstone.Phase = RemoteInitialCleanupPhase.CloseInFlight;
            }
            PumpOrphanCloseCandidates();
        }

        /// <summary>
        /// 期限切れの AwaitProof tombstone を、ゾーン死 attest 付きで orphan-close します。
        /// 生存の兆候があるゾーンには決して送らず、応答は冪等に処理します。
        /// </summary>
        private static void PumpOrphanCloseCandidates()
        {
            if (_remotePlacementAdmissions is null) return;
            DateTime now = RemoteZoneReadyDeadlineUtcNow();
            if (now.Kind != DateTimeKind.Utc) return;
            foreach (RemoteInitialCleanupTombstone tombstone in RemoteInitialCleanupTombstones.Values.ToArray())
            {
                try
                {
                    if (tombstone.Phase != RemoteInitialCleanupPhase.AwaitProof || tombstone.Proof is not null) continue;
                    if (tombstone.OrphanCloseTask is Task<ZonePlacementResponse> task)
                    {
                        if (!task.IsCompleted) continue;
                        DrainOrphanCloseCompletion(tombstone, task);
                        continue;
                    }
                    bool pastDeadline = now >= tombstone.ProofDeadlineUtc;
                    bool pastBackoff = now >= tombstone.NextOrphanCloseAttemptUtc;
                    if (!pastDeadline || !pastBackoff) continue;
                    if (!ZoneOriginIsDeadForOrphanClose(tombstone, now, out long evidenceSec) || evidenceSec < OrphanCloseMinHeartbeatExpiredSec) continue;
                    RemoteZonePlacementAdmissionBridge? bridge = _remotePlacementAdmissions;
                    if (bridge is null) continue;
                    tombstone.OrphanCloseTask = Task.Run(() => bridge.OrphanClosePlacementAsync(BuildOrphanCloseRequest(tombstone, evidenceSec), CancellationToken.None));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WARN] Orphan close pump failed closed: {ex.GetType().Name}");
                    tombstone.OrphanCloseTask = null;
                    tombstone.NextOrphanCloseAttemptUtc = now + RemoteOrphanCloseRetryDelay;
                }
            }
        }

        private static void DrainOrphanCloseCompletion(RemoteInitialCleanupTombstone tombstone, Task<ZonePlacementResponse> task)
        {
            tombstone.OrphanCloseTask = null;
            if (!RemoteInitialCleanupTombstones.TryGetValue(tombstone.Origin.Consumer.AuthSessionId, out RemoteInitialCleanupTombstone? current) || !ReferenceEquals(current, tombstone))
            {
                // Host reset と HTTP 応答が競合した場合は、faulted task の観測だけ行って捨てる。
                if (task.IsFaulted) { try { task.GetAwaiter().GetResult(); } catch { } }
                return;
            }
            ZonePlacementResponse? response = null;
            try { response = task.GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                Console.WriteLine($"[WARN] Orphan close transport failed closed: {ex.GetType().Name}");
                GatewayMetrics.OrphanPlacementTransient.Inc();
                tombstone.NextOrphanCloseAttemptUtc = RemoteZoneReadyDeadlineUtcNow() + RemoteOrphanCloseRetryDelay;
                return;
            }
            string outcome = response?.Outcome ?? string.Empty;
            string detail = $"user={tombstone.Origin.Consumer.UserId} placement={tombstone.Origin.Attempt.PlacementId} zone={tombstone.Origin.Zone.ZoneName} outcome={outcome}";
            if (string.Equals(outcome, "Ok", StringComparison.Ordinal))
            {
                RemoteInitialCleanupTombstones.Remove(tombstone.Origin.Consumer.AuthSessionId);
                GatewayMetrics.OrphanPlacementClosed.Inc();
                Console.WriteLine($"[OrphanClose] closed {detail}");
                return;
            }
            if (string.Equals(outcome, "ConsumerSuperseded", StringComparison.Ordinal))
            {
                RemoteInitialCleanupTombstones.Remove(tombstone.Origin.Consumer.AuthSessionId);
                GatewayMetrics.OrphanPlacementRefused.Inc();
                Console.WriteLine($"[OrphanClose] stale, retired {detail}");
                return;
            }
            if (string.Equals(outcome, "RecoveryRequired", StringComparison.Ordinal) || string.Equals(outcome, "InvalidPlacement", StringComparison.Ordinal))
            {
                tombstone.Phase = RemoteInitialCleanupPhase.RecoveryRequired;
                GatewayMetrics.OrphanPlacementRecovery.Inc();
                Console.WriteLine($"[OrphanClose] deferred to recovery {detail}");
                return;
            }
            GatewayMetrics.OrphanPlacementTransient.Inc();
            Console.WriteLine($"[OrphanClose] transient, retrying {detail}");
            tombstone.NextOrphanCloseAttemptUtc = RemoteZoneReadyDeadlineUtcNow() + RemoteOrphanCloseRetryDelay;
        }

        /// <summary>
        /// origin ゾーンが proof を返し得ない状態かを判定します。origin peer が現役、または
        /// ZoneManager 上で同世代が heartbeat 中なら生存扱いで待ち続けます。
        /// </summary>
        private static bool ZoneOriginIsDeadForOrphanClose(RemoteInitialCleanupTombstone tombstone, DateTime now, out long evidenceSec)
        {
            evidenceSec = 0;
            PendingRemoteZoneAdmission origin = tombstone.Origin;
            if (IsCurrentZoneRegistration(origin.Zone)) return false;
            if (GhostTopology is not null && GhostTopology.TryResolveGlobal(origin.Zone.ZoneManagerId, origin.Zone.ZoneName, now, out GhostRuntimeZoneTopologyEntry topology))
            {
                if (topology.Zone.Generation == origin.Zone.ZoneGeneration) return false;
            }
            evidenceSec = (long)(now - tombstone.ProofCreatedUtc).TotalSeconds;
            return evidenceSec >= OrphanCloseMinHeartbeatExpiredSec;
        }

        private static OrphanPlacementCloseRequest BuildOrphanCloseRequest(RemoteInitialCleanupTombstone tombstone, long evidenceSec)
        {
            RemoteProgressConsumer consumer = tombstone.Origin.Consumer;
            return new OrphanPlacementCloseRequest
            {
                ProtocolVersion = 2,
                UserId = consumer.UserId,
                SessionEpoch = consumer.SessionEpoch,
                AuthSessionId = consumer.AuthSessionId,
                ConsumerEpoch = consumer.ConsumerEpoch,
                ConsumerClaimId = consumer.ConsumerClaimId,
                GatewayInstanceId = consumer.GatewayInstanceId,
                RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken,
                PlacementId = tombstone.Origin.Attempt.PlacementId,
                ZoneId = tombstone.Origin.Zone.ZoneManagerId,
                ZoneName = tombstone.Origin.Zone.ZoneName,
                ZoneHeartbeatExpiredForSec = evidenceSec,
            };
        }

        /// <summary>
        /// A receipt is part of the same bounded cleanup transaction.  When its Zone peer drops after Close(0),
        /// restore the ordinary outbound Zone link so the authenticated same-generation registration can receive
        /// the stable Ack again.  This never starts another HTTP Close and has no session handoff side effect.
        /// </summary>
        private static void EnsureRemoteInitialCleanupZoneConnection(RemoteInitialCleanupTombstone tombstone)
        {
            NetPeer originPeer = tombstone.Origin.Zone.Peer;
            string ip = originPeer.Address.ToString();
            int port = originPeer.Port;
            if (string.IsNullOrWhiteSpace(ip) || port is <= 0 or > 65535) return;
            var key = (ip, port);
            if (!ShouldAttemptZoneEndpointConnection(ZonesByAddress, key, IsCurrentZoneRegistration)) return;
            if (PendingZonesByAddress.TryGetValue(key, out NetPeer? pending))
            {
                if (pending.ConnectionState != ConnectionState.Disconnected) return;
                PendingZonesByAddress.Remove(key);
            }
            NetPeer? reconnect = _zoneNet.Connect(ip, port, ConnectionKey);
            if (reconnect is null) return;
            TrackOutboundZonePeer(reconnect);
            PendingZonesByAddress[key] = reconnect;
        }

        private static ZoneInitialAdmissionCleanupAck2Packet CleanupAck(RemoteInitialCleanupTombstone tombstone)
        {
            PendingRemoteZoneAdmission origin = tombstone.Origin; RemoteProgressConsumer consumer = origin.Consumer;
            return new ZoneInitialAdmissionCleanupAck2Packet { ReceiptId = tombstone.ReceiptId, SessionId = origin.Session.SessionId, UserId = consumer.UserId,
                AuthSessionId = consumer.AuthSessionId, SessionEpoch = consumer.SessionEpoch, ConsumerEpoch = consumer.ConsumerEpoch,
                ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId, RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken,
                PlacementId = origin.Attempt.PlacementId, ZoneId = origin.Zone.ZoneManagerId, ZoneName = origin.Zone.ZoneName,
                ZoneGeneration = origin.Zone.ZoneGeneration, AdmissionAttemptId = origin.AdmissionAttemptId, AdmissionPurpose = "Initial", TransferId = string.Empty };
        }

        private static void RequestRemoteInitialCleanupAckRetry(RemoteInitialCleanupTombstone tombstone)
        {
            tombstone.NextAckSendUtc = DateTime.MinValue;
            tombstone.AckRetryExponent = 0;
        }

        private static DateTime MonotonicRemoteInitialCleanupAckNow(RemoteInitialCleanupTombstone tombstone, DateTime observedNow)
        {
            if (observedNow > tombstone.LastAckClockUtc)
                tombstone.LastAckClockUtc = observedNow;
            return tombstone.LastAckClockUtc;
        }

        private static void ScheduleRemoteInitialCleanupAckRetry(RemoteInitialCleanupTombstone tombstone, DateTime now)
        {
            int exponent = Math.Min(tombstone.AckRetryExponent, 5);
            long delayTicks = Math.Min(RemoteInitialCleanupAckRetryBaseDelay.Ticks << exponent, RemoteInitialCleanupAckRetryMaxDelay.Ticks);
            tombstone.NextAckSendUtc = now > DateTime.MaxValue.AddTicks(-delayTicks) ? DateTime.MaxValue : now.AddTicks(delayTicks);
            tombstone.AckRetryExponent = Math.Min(exponent + 1, 5);
        }

        private static bool TrySendRemoteInitialCleanupControl<T>(NetPeer peer, T packet) where T : class, new()
        {
            if (peer.ConnectionState != ConnectionState.Connected) return false;
            try
            {
                if (!CanQueueRemoteInitialCleanupControl(peer.ConnectionState,
                        peer.GetPacketsCountInReliableQueue(NetChannels.Control, true)))
                    return false;
            }
            catch { return false; }
            return SendControl(peer, packet);
        }

        private static bool CanQueueRemoteInitialCleanupControl(ConnectionState connectionState, int reliableControlQueueCount)
            => connectionState == ConnectionState.Connected && reliableControlQueueCount >= 0 &&
                reliableControlQueueCount < MaximumRemoteInitialAdmissionCleanupReliableQueue;

        private static void RequestRemoteInitialCleanupAckRetryForZone(ZoneConnection zone)
        {
            foreach (RemoteInitialCleanupTombstone tombstone in RemoteInitialCleanupTombstones.Values)
                if (tombstone.Phase == RemoteInitialCleanupPhase.AwaitReceipt &&
                    tombstone.Origin.Zone.ZoneManagerId == zone.ZoneManagerId &&
                    tombstone.Origin.Zone.ZoneGeneration == zone.ZoneGeneration && tombstone.Origin.Zone.ZoneName == zone.ZoneName)
                    RequestRemoteInitialCleanupAckRetry(tombstone);
        }

        private static bool SameCleanupIdentity(PendingRemoteZoneAdmission origin, GatewaySession session, RemoteProgressConsumer fresh) =>
            origin.Session.SessionId == session.SessionId && origin.Session.UserId == session.UserId && origin.Consumer.UserId == fresh.UserId &&
            origin.Consumer.AuthSessionId == fresh.AuthSessionId && origin.Consumer.SessionEpoch == fresh.SessionEpoch;
        private static bool MatchesCleanupOrigin(PendingRemoteZoneAdmission origin, ZoneInitialAdmissionCleanupProof2Packet packet) =>
            packet.SessionId == origin.Session.SessionId && packet.UserId == origin.Consumer.UserId && packet.AuthSessionId == origin.Consumer.AuthSessionId &&
            packet.SessionEpoch == origin.Consumer.SessionEpoch && packet.ConsumerEpoch == origin.Consumer.ConsumerEpoch && packet.ConsumerClaimId == origin.Consumer.ConsumerClaimId &&
            packet.GatewayInstanceId == origin.Consumer.GatewayInstanceId && packet.RoutingOwnerFencingToken == origin.Consumer.RoutingOwnerFencingToken &&
            packet.PlacementId == origin.Attempt.PlacementId && packet.ZoneId == origin.Zone.ZoneManagerId && packet.ZoneName == origin.Zone.ZoneName &&
            packet.ZoneGeneration == origin.Zone.ZoneGeneration && packet.AdmissionAttemptId == origin.AdmissionAttemptId && packet.AdmissionPurpose == "Initial" && packet.TransferId == string.Empty;
        private static bool MatchesCleanupOrigin(PendingRemoteZoneAdmission origin, ZoneInitialAdmissionCleanupAckReceipt2Packet packet) =>
            packet.SessionId == origin.Session.SessionId && packet.UserId == origin.Consumer.UserId && packet.AuthSessionId == origin.Consumer.AuthSessionId &&
            packet.SessionEpoch == origin.Consumer.SessionEpoch && packet.ConsumerEpoch == origin.Consumer.ConsumerEpoch && packet.ConsumerClaimId == origin.Consumer.ConsumerClaimId &&
            packet.GatewayInstanceId == origin.Consumer.GatewayInstanceId && packet.RoutingOwnerFencingToken == origin.Consumer.RoutingOwnerFencingToken &&
            packet.PlacementId == origin.Attempt.PlacementId && packet.ZoneId == origin.Zone.ZoneManagerId && packet.ZoneName == origin.Zone.ZoneName &&
            packet.ZoneGeneration == origin.Zone.ZoneGeneration && packet.AdmissionAttemptId == origin.AdmissionAttemptId && packet.AdmissionPurpose == "Initial" && packet.TransferId == string.Empty;

        private static void OnZoneOutboxReady(ZoneInitialAdmissionResult2Packet packet, NetPeer peer)
        {
            if (TryHandleTransferReady(packet, peer)) return;
            if (!PendingRemoteZoneAdmissions.TryGetValue(packet.SessionId, out PendingRemoteZoneAdmission? pending) || !pending.ClientJoinQueued ||
                !IsRemoteZoneAdmissionCurrent(pending) || pending.Zone.Peer != peer || packet.ProtocolVersion != 2 || packet.Outcome != "Ready" ||
                packet.SessionId != pending.Session.SessionId || packet.UserId != pending.Consumer.UserId || packet.AuthSessionId != pending.Consumer.AuthSessionId ||
                packet.SessionEpoch != pending.Consumer.SessionEpoch || packet.ConsumerEpoch != pending.Consumer.ConsumerEpoch || packet.ConsumerClaimId != pending.Consumer.ConsumerClaimId ||
                packet.GatewayInstanceId != pending.Consumer.GatewayInstanceId || packet.RoutingOwnerFencingToken != pending.Consumer.RoutingOwnerFencingToken ||
                packet.PlacementId != pending.Attempt.PlacementId || packet.ZoneId != pending.Zone.ZoneManagerId || packet.ZoneName != pending.Zone.ZoneName ||
                packet.ZoneGeneration != pending.Zone.ZoneGeneration || packet.AdmissionAttemptId != pending.AdmissionAttemptId ||
                packet.AdmissionPurpose != "Initial" || packet.TransferId != string.Empty)
                return;
            GatewayZoneEventRuntime? eventRuntime = _zoneEventRuntime;
            GatewayZoneEventRuntime.GatewayZoneEventAuthority commitAuthority = ZoneEventAuthority(pending.Zone);
            ZoneAdmissionCommitted2Packet commitPacket = new()
            {
                SessionId = pending.Session.SessionId, UserId = pending.Consumer.UserId, AuthSessionId = pending.Consumer.AuthSessionId,
                SessionEpoch = pending.Consumer.SessionEpoch, ConsumerEpoch = pending.Consumer.ConsumerEpoch, ConsumerClaimId = pending.Consumer.ConsumerClaimId,
                GatewayInstanceId = pending.Consumer.GatewayInstanceId, RoutingOwnerFencingToken = pending.Consumer.RoutingOwnerFencingToken,
                PlacementId = pending.Attempt.PlacementId, ZoneId = pending.Zone.ZoneManagerId, ZoneName = pending.Zone.ZoneName,
                ZoneGeneration = pending.Zone.ZoneGeneration, AdmissionAttemptId = pending.AdmissionAttemptId, AdmissionPurpose = "Initial", TransferId = string.Empty,
            };
            // The inactive reservation shares this pending admission's existing capacity. It cannot send C2
            // before SessionAccepted succeeds, and a failed send still takes the normal Cancel/proof cleanup.
            if (eventRuntime is null || !eventRuntime.TryReserveAccepted(commitPacket, commitAuthority))
            { FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            // Recheck the lease while the full tuple/peer/registry fence is still current.  This renew writes
            // no presence: visibility and client state remain closed until all projection data is prepared.
            if (!TryRenewSessionOwnershipOnly(pending.Session)) { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            if (pending.Session.RemoteProgressSnapshot is not PlayerSnapshot snapshot)
            { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            // Projection validates and materializes the whole batch first, but must not write any client packet
            // before the fenced presence upsert succeeds.  A send failure after this point is terminal; no batch
            // sequence is rolled back and no accepted packet is emitted.
            NetPeer frozenClientPeer = pending.Session.ClientPeer;
            var stagedState = new List<Func<bool>>();
            var preparedProjection = new PreparedRemoteProjection();
            if (!ProjectRemoteSnapshot(pending.Session, snapshot, [], ProgressStateBatchKind.Admission, sendOverride: (_, send) => { stagedState.Add(send); return true; }, preparation: preparedProjection))
            { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            if (snapshot.Status is not ProgressStatusSnapshot status || !TryProjectRemoteCombat(status.Level, out _, out int maxMana, out _))
            { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            PlayerPresence stagedPresence = new(pending.Session.UserId, pending.Session.SessionId, Identity.Id, pending.Session.OwnershipFencingToken,
                pending.Zone.ZoneManagerId, pending.Zone.ZoneName, preparedProjection.CurrentHealth, preparedProjection.MaximumHealth,
                maxMana, maxMana, (CharacterClass)status.CharacterClass, DateTime.UtcNow + SessionLeaseDuration);
            if (!TryUpsertPresenceImmediate(stagedPresence, DateTime.UtcNow))
            { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            if (!IsRemoteZoneAdmissionCurrent(pending) || pending.Session.ClientPeer != frozenClientPeer)
            { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            pending.Session.CurrentZoneId = pending.Zone.ZoneId; pending.Session.CurrentZoneName = pending.Zone.ZoneName;
            pending.Session.CurrentZoneManagerId = pending.Zone.ZoneManagerId; pending.Session.ZonePeer = pending.Zone.Peer;
            pending.Session.RemoteBatchSequence = preparedProjection.BatchSequence;
            pending.Session.RemoteMaximumHealth = preparedProjection.MaximumHealth;
            pending.Session.RemoteCurrentHealth = preparedProjection.CurrentHealth;
            // ownership lease に現在 Zone を反映する。冒険 permit は lease の ZoneId と session の一致を要求するため、
            // 周期 renew (RenewSessionLeases) を待たずにここで揃える。
            if (!TryRenewSessionOwnershipOnly(pending.Session))
            { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            foreach (Func<bool> send in stagedState)
                if (!send()) { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            if (!_remotePlacementAdmissions!.TryMarkZoneReady(pending.Attempt)) { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            if (!eventRuntime.IsReservedCurrent(commitPacket, commitAuthority))
            { eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return; }
            if (!SendControl(pending.Session.ClientPeer, new SessionAcceptedPacket { SessionId = pending.Session.SessionId, ZoneId = pending.Zone.ZoneId,
                ProtocolVersion = 2, CommandEpoch = pending.Session.RemoteCommandEpoch, NextSequence = pending.Session.RemoteNextSequence, ProgressRevision = snapshot.ProgressRevision }))
            {
                eventRuntime.CancelReserved(commitPacket); FailRemoteZoneAdmission(pending, "ProgressUnavailable"); return;
            }
            // This cannot fail after the reservation and successful Accepted send.  Activate only this frozen
            // tuple, then move the one existing main-tick admission slot out of the pending collection.
            if (!eventRuntime.ActivateReserved(commitPacket, DateTime.UtcNow))
            { Console.WriteLine($"[DBG-DISCONNECT] ActivateReserved failed session={pending.Session.SessionId}"); TerminateSession(pending.Session); pending.Session.ClientPeer.Disconnect(); return; }
            PendingRemoteZoneAdmissions.Remove(packet.SessionId);
            bool normalReplacement=NormalReplacementSuccessors.TryGetValue(pending.Session,out GatewayNormalReplacementCoordinator.SuccessorLease? replacementSuccessor);
            if(normalReplacement)
            {
                SessionsByClient[pending.Session.ClientPeer]=pending.Session;
                Sessions.Register(pending.Session);
            }
            PeerManager.Link(pending.Session.ClientPeer, pending.Zone.Peer);
            RecordZoneJoinEvent(pending.Session, pending.Zone);
            pending.Session.RemoteNextInvalidationPollUtc = DateTime.UtcNow + RemoteInvalidationPollInterval;
            // Guild reads are visible only after the exact Zone Ready fence and successful acceptance write.
            // Starting them while Prepare/Activate is pending could publish guild state to an invisible session.
            _remoteGuildRuntime?.Reads.TryBeginOwnSnapshot(pending.Session);
            SendRemoteGuildCandidates(pending.Session);
            // remote では Zone の Ready2 fence と canonical snapshot の配信がここで揃う。冒険 Zone なら permit を発行する。
            // 新規 admission に古い permit は無く、通常 Zone へ余分な packet を送ると既存の v2 client 契約（受信 packet 型の列挙）を崩すため、
            // 明示的な無効化は転送で冒険 Zone を離れるときにだけ送る。
            pending.Session.IsInitialZoneReady = true;
            pending.Session.IsInitialFullSyncSent = true;
            SendAuthenticatedZoneBinding(pending.Session, pending.Zone);
            if(normalReplacement && replacementSuccessor is not null)
            {
                TryStartRetiredGatherProjection(pending.Session,replacementSuccessor);
            }
        }

        private static void MarkNormalReplacementSuccessorReady(GatewaySession session,
            GatewayNormalReplacementCoordinator.SuccessorLease successor)
        {
            if(PendingNormalReplacements.TryGetValue(session.UserId,out PendingNormalReplacement? replacement) &&
                ReferenceEquals(replacement.StagedSession,session) && ReferenceEquals(replacement.Successor,successor))
                replacement.SuccessorReadyToComplete=true;
            if(successor.Complete()) FinishNormalReplacement(session);
        }

        private static void FinishNormalReplacement(GatewaySession session)
        {
            NormalReplacementSuccessors.Remove(session);
            if(PendingNormalReplacements.TryGetValue(session.UserId,out PendingNormalReplacement? replacement) && ReferenceEquals(replacement.StagedSession,session))
            { replacement.Successor=null; PendingNormalReplacements.Remove(session.UserId); }
        }

        private static void FailRemoteZoneAdmission(PendingRemoteZoneAdmission pending, string reason, string? cancelReason = null)
        {
            if (PendingRemoteZoneAdmissions.TryGetValue(pending.Session.SessionId, out PendingRemoteZoneAdmission? current) && ReferenceEquals(current, pending))
            {
                // Once Join2 crossed the Zone link, an exact Cancel may later yield a trusted empty-close
                // proof. Keep the immutable origin before terminating this session; it consumes the same slot.
                if (pending.ClientJoinQueued && RemoteInitialCleanupTombstones.Count < MaximumRemoteInitialAdmissionCleanupSlots &&
                    !RemoteInitialCleanupTombstones.ContainsKey(pending.Consumer.AuthSessionId))
                {
                    DateTime orphanNow = RemoteZoneReadyDeadlineUtcNow();
                    RemoteInitialCleanupTombstones.Add(pending.Consumer.AuthSessionId, new RemoteInitialCleanupTombstone { Origin = pending, Phase = RemoteInitialCleanupPhase.AwaitProof, ProofCreatedUtc = orphanNow, ProofDeadlineUtc = orphanNow + RemoteOrphanProofTtl });
                }
                SendControl(pending.Zone.Peer, new ZoneInitialAdmissionCancel2Packet
                {
                    Reason = cancelReason ?? reason, SessionId = pending.Session.SessionId, UserId = pending.Consumer.UserId, AuthSessionId = pending.Consumer.AuthSessionId,
                    SessionEpoch = pending.Consumer.SessionEpoch, ConsumerEpoch = pending.Consumer.ConsumerEpoch, ConsumerClaimId = pending.Consumer.ConsumerClaimId,
                    GatewayInstanceId = pending.Consumer.GatewayInstanceId, RoutingOwnerFencingToken = pending.Consumer.RoutingOwnerFencingToken,
                    PlacementId = pending.Attempt.PlacementId, ZoneId = pending.Zone.ZoneManagerId, ZoneName = pending.Zone.ZoneName,
                    ZoneGeneration = pending.Zone.ZoneGeneration, AdmissionAttemptId = pending.AdmissionAttemptId, AdmissionPurpose = "Initial", TransferId = string.Empty,
                });
                PendingRemoteZoneAdmissions.Remove(pending.Session.SessionId);
            }
            if (IsCurrentSessionReference(pending.Session)) RejectSession(pending.Session, reason);
        }

        private static bool IsCurrentSessionReference(GatewaySession session) => NormalReplacementSuccessors.ContainsKey(session) ||
            Sessions.TryGetSession(session.SessionId, out GatewaySession? indexed) && ReferenceEquals(indexed, session);
        private static bool IsRemoteZoneAdmissionCurrent(PendingRemoteZoneAdmission pending) =>
            IsCurrentSessionReference(pending.Session) && pending.Session.RemoteAttemptGeneration == pending.SessionGeneration &&
            pending.Session.OwnershipFencingToken == pending.OwnershipFence && pending.OwnershipFence > 0 && pending.Session.RemoteProgressConsumer == pending.Consumer &&
            pending.Session.ZonePeer is null && IsCurrentZoneRegistration(pending.Zone) &&
            pending.Zone.ZoneManagerId == pending.Attempt.ZoneManagerId && pending.Zone.ZoneGeneration == pending.Attempt.ZoneGeneration;

        private static bool IsCurrentZoneRegistration(ZoneConnection frozen)
            => Volatile.Read(ref _activeHostGeneration) != 0 && frozen.ConnectionAttempt > 0 && frozen.RegistrationReference != Guid.Empty &&
                frozen.Peer.ConnectionState == ConnectionState.Connected &&
                ZonesByPeer.TryGetValue(frozen.Peer, out ZoneConnection? byPeer) && ReferenceEquals(byPeer, frozen) &&
                ZonesById.TryGetValue(frozen.ZoneId, out ZoneConnection? byId) && ReferenceEquals(byId, frozen) &&
                ZonesByManagerId.TryGetValue(frozen.ZoneManagerId, out ZoneConnection? byManager) && ReferenceEquals(byManager, frozen) &&
                frozen.ZoneGeneration > 0 && !string.IsNullOrWhiteSpace(frozen.ZoneName);

        private static GatewayZoneEventRuntime.GatewayZoneEventAuthority ZoneEventAuthority(ZoneConnection zone) =>
            new(zone.Peer, zone, zone.RegistrationReference, zone.ConnectionAttempt, zone.ZoneManagerId, zone.ZoneGeneration, zone.ZoneName, zone.HostGeneration);

        private sealed class GatewayZoneEventAuthorityValidator : IZoneEventTransportAuthority
        {
            public bool IsCurrent(ZoneEventTransportAuthority authority)
            {
                // This runs on bridge workers.  Do not read mutable gateway dictionaries here.
                if (authority.RegisteredPeer is not NetPeer peer || authority.RegisteredZone is not ZoneConnection zone || authority.HostGeneration != Volatile.Read(ref _activeHostGeneration)) return false;
                return ReferenceEquals(zone.Peer, peer) && authority.ZoneReference == zone.RegistrationReference.ToString("D") &&
                    authority.ConnectionAttempt == zone.ConnectionAttempt && authority.RegistryGeneration == zone.ZoneGeneration &&
                    authority.CurrentZoneId == zone.ZoneManagerId && !authority.RecoveryCapability && zone.HostGeneration == authority.HostGeneration &&
                    Volatile.Read(ref zone.RegistrationIsCurrent) != 0;
            }
        }

        private static bool IsCurrentZoneEventAuthority(GatewayZoneEventRuntime.GatewayZoneEventAuthority authority)
        {
            if (authority.Peer is not NetPeer peer || authority.RegisteredZone is not ZoneConnection zone || authority.HostGeneration != Volatile.Read(ref _activeHostGeneration) || peer.ConnectionState != ConnectionState.Connected)
                return false;
            return ReferenceEquals(zone.Peer, peer) && zone.RegistrationReference == authority.RegistrationReference && zone.ConnectionAttempt == authority.ConnectionAttempt &&
                zone.ZoneManagerId == authority.ZoneManagerId && zone.ZoneGeneration == authority.ZoneGeneration && zone.ZoneName == authority.ZoneName &&
                zone.HostGeneration == authority.HostGeneration && Volatile.Read(ref zone.RegistrationIsCurrent) != 0;
        }

        private static GatewayZoneEventRuntime.GatewayZoneEventAuthority? ResolveCurrentZoneAdmissionCommitTransport(ZoneAdmissionCommitted2Packet packet)
        {
            if (!ZoneEventTransportPacketValidation.IsValid(packet) ||
                !ZonesByManagerId.TryGetValue(packet.ZoneId, out ZoneConnection? zone) ||
                zone.ZoneGeneration != packet.ZoneGeneration || zone.ZoneName != packet.ZoneName || !IsCurrentZoneRegistration(zone)) return null;
            return ZoneEventAuthority(zone);
        }

        private static bool TrySendZoneAdmissionCommit(GatewayZoneEventRuntime.GatewayZoneEventAuthority authority, ZoneAdmissionCommitted2Packet packet)
        {
            if (!IsCurrentZoneEventAuthority(authority) || authority.Peer is not NetPeer peer) return false;
            try
            {
                if (peer.GetPacketsCountInReliableQueue(NetChannels.Control, true) >= GatewayZoneEventRuntime.MaximumReliableControlQueue || !IsCurrentZoneEventAuthority(authority)) return false;
            }
            catch { return false; }
            return SendControl(peer, packet);
        }

        private static void OnZoneAdmissionCommittedReceipt2(ZoneAdmissionCommittedReceipt2Packet packet, NetPeer peer)
        {
            if (_zoneEventRuntime is null || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone)) return;
            if(!_zoneEventRuntime.TryRetire(packet, ZoneEventAuthority(zone))) return;
            BindFrozenRemoteSourceAfterCommitReceipt(packet,zone);
        }

        private static void BindFrozenRemoteSourceAfterCommitReceipt(ZoneAdmissionCommittedReceipt2Packet receipt,ZoneConnection zone)
        {
            if(!IsCurrentZoneRegistration(zone) || !ReferenceEquals(zone,ZonesByManagerId.GetValueOrDefault(zone.ZoneManagerId))) return;
            foreach(GatewaySession session in Sessions.AllSessions.Concat(RetainedNormalReplacementSources.Values).Distinct())
            {
                if(session.ZonePeer is not null || _zoneEventRuntime?.TryGetFrozenActiveAdmission(session,out ZoneAdmissionCommitted2Packet? source)!=true ||
                   !source.EqualsTuple(receipt)) continue;
                session.ZonePeer=zone.Peer;
                if(session.ClientPeer.ConnectionState==ConnectionState.Connected) PeerManager.Link(session.ClientPeer,zone.Peer);
            }
        }

        private static void RecoverFrozenRemoteSourcesOnGenerationChange(ZoneConnection zone)
        {
            if(_security?.ProgressMode!=GatewayProgressMode.Remote || _zoneEventRuntime is null) return;
            foreach(GatewaySession session in Sessions.AllSessions.ToArray())
            {
                if(session.ZonePeer is not null || session.IsRecovering ||
                   !_zoneEventRuntime.TryGetFrozenActiveAdmission(session,out ZoneAdmissionCommitted2Packet? source) ||
                   source.ZoneId!=zone.ZoneManagerId || source.ZoneName!=zone.ZoneName || source.ZoneGeneration==zone.ZoneGeneration)
                    continue;
                if (IsNormalDisconnectPending(session))
                {
                    if (PendingNormalDisconnects.TryGetValue(session.UserId, out PendingNormalDisconnect? intent))
                    {
                        if (!intent.RecoveryRequired) LogNormalDisconnect("RetirementRecoveryRequired", intent, intent.RetirementId, "cause=ZoneGenerationChanged");
                        intent.RecoveryRequired = true;
                        if (intent.RetirementId is string id) _normalReplacements?.Fail(session.UserId, id);
                    }
                    continue;
                }
                BeginRecovery(session,null);
            }
        }

        private sealed class GatewayGatherPermitHostControlSink : IGatewayGatherPermitControlSink
        {
            public bool TrySendRequest(ZoneGatherPermitRequest2Packet packet, GatewayZoneEventRuntime.ActiveAdmissionSnapshot current) => TrySendGatherPermitControl(packet, current);
            public bool TrySendRelease(ZoneGatherPermitRelease2Packet packet, GatewayZoneEventRuntime.ActiveAdmissionSnapshot current) => TrySendGatherPermitControl(packet, current);
        }

        private sealed class GatewayNormalReplacementHostControlSink : IGatewayNormalReplacementControlSink
        {
            public bool IsSourceOwnerBound(GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,
                GatewayNormalReplacementZoneAuthority authority) =>
                _zoneEventRuntime?.HasSettledCurrentOwnerBinding(source.CopyCommit(),authority.Peer,
                    authority.ZoneManagerId,authority.ZoneName,authority.ZoneGeneration)==true;
            public bool TrySendCloseBegin(GatewayNormalCloseBegin begin, GatewayNormalReplacementZoneAuthority authority) =>
                TrySendNormalReplacementControl(GatewayNormalReplacementWireAdapter.ToPacket(begin), authority);
            public bool TrySendSourceRetire(ZoneSourceRetire2Packet request, GatewayNormalReplacementZoneAuthority authority) =>
                TrySendNormalReplacementControl(request, authority);
            public bool TrySendSourceRetireConfirm(ZoneSourceRetireConfirm2Packet confirm, GatewayNormalReplacementZoneAuthority authority) =>
                TrySendNormalReplacementControl(confirm, authority);
        }

        private static bool TrySendNormalReplacementControl(object packet, GatewayNormalReplacementZoneAuthority authority)
        {
            if (authority.Peer is not NetPeer peer || !ZonesByManagerId.TryGetValue(authority.ZoneManagerId, out ZoneConnection? zone) ||
                !ReferenceEquals(zone.Peer, peer) || !IsCurrentZoneRegistration(zone) || zone.ZoneName != authority.ZoneName ||
                zone.ZoneGeneration != authority.ZoneGeneration) return false;
            try { if (peer.GetPacketsCountInReliableQueue(NetChannels.Control, true) >= GatewayGatherPermitCoordinator.MaximumReliableControlQueue) return false; }
            catch { return false; }
            return packet switch
            {
                ZoneNormalCloseBegin2Packet begin => SendControl(peer, begin),
                ZoneSourceRetire2Packet retire => SendControl(peer, retire),
                ZoneSourceRetireConfirm2Packet confirm => _rejectSourceRetireConfirmEnqueueForTesting?.Invoke(confirm) == true
                    ? false : SendControl(peer, confirm),
                ZoneNormalRetirementAppliedReceipt2Packet applied => SendControl(peer, applied),
                _ => false,
            };
        }

        private static GatewayNormalReplacementZoneAuthority NormalReplacementAuthority(ZoneConnection zone) =>
            new(zone.ZoneManagerId, zone.ZoneName, zone.ZoneGeneration, zone.Peer);

        private static void OnZoneNormalCloseReady2(ZoneNormalCloseReady2Packet packet, NetPeer peer)
        {
            if (!ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone) ||
                !GatewayNormalReplacementWireAdapter.TryReadReady(packet, peer, out GatewayNormalCloseReady? ready) || ready is null) return;
            GatewayNormalReplacementZoneAuthority authority=NormalReplacementAuthority(zone);
            if (_normalReplacements?.OnCloseReady(ready, authority)==true) return;
            _freshAuthPlacementDrains?.OnCloseReady(ready,authority);
        }

        private static void OnZoneSourceRetireReceipt2(ZoneSourceRetireReceipt2Packet packet, NetPeer peer)
        {
            if (TryHandleTransferSourceRetireReceipt(packet, peer)) return;
            if (!ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone)) return;
            GatewayNormalReplacementZoneAuthority authority=NormalReplacementAuthority(zone);
            if (_normalReplacements?.OnSourceRetireReceipt(packet, authority)==true) return;
            _freshAuthPlacementDrains?.OnSourceRetireReceipt(packet,authority);
        }

        private static void OnZoneNormalRetirementApplied2(ZoneNormalRetirementApplied2Packet packet, NetPeer peer)
        {
            if (!ZoneSourceRetirePacketValidation.IsValid(packet) ||
                !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone) ||
                zone.ZoneManagerId != packet.ZoneId || zone.ZoneName != packet.ZoneName || zone.ZoneGeneration != packet.ZoneGeneration)
                return;
            GatewayNormalReplacementZoneAuthority authority=NormalReplacementAuthority(zone);
            bool tracked = _normalReplacements?.HasRetirement(packet.RetirementId)==true;
            if (tracked && _normalReplacements?.OnNormalRetirementApplied(packet, authority)!=true) return;
            bool freshTracked = _freshAuthPlacementDrains?.HasRetirement(packet.RetirementId)==true;
            if (freshTracked && _freshAuthPlacementDrains?.OnNormalRetirementApplied(packet,authority)!=true) return;
            if (!tracked && !freshTracked) return;
            TrySendNormalReplacementControl(NormalRetirementAppliedReceipt(packet), NormalReplacementAuthority(zone));
        }

        private static ZoneNormalRetirementAppliedReceipt2Packet NormalRetirementAppliedReceipt(ZoneNormalRetirementApplied2Packet packet) => new()
        {
            ProtocolVersion=packet.ProtocolVersion,SessionId=packet.SessionId,UserId=packet.UserId,AuthSessionId=packet.AuthSessionId,
            SessionEpoch=packet.SessionEpoch,ConsumerEpoch=packet.ConsumerEpoch,ConsumerClaimId=packet.ConsumerClaimId,
            GatewayInstanceId=packet.GatewayInstanceId,RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,
            PlacementId=packet.PlacementId,ZoneId=packet.ZoneId,ZoneName=packet.ZoneName,ZoneGeneration=packet.ZoneGeneration,
            AdmissionAttemptId=packet.AdmissionAttemptId,AdmissionPurpose=packet.AdmissionPurpose,TransferId=packet.TransferId,
            RetirementId=packet.RetirementId,RetirementReason=packet.RetirementReason,FinalEventSequence=packet.FinalEventSequence,
            SourceRetireReceiptId=packet.SourceRetireReceiptId,AppliedId=packet.AppliedId,
        };

        private static void DetachNormalReplacementSourceSession(object sourceReference)
        {
            if (sourceReference is not GatewaySession session) throw new InvalidOperationException("Frozen source session is unavailable.");
            if (RetainedNormalReplacementSources.TryGetValue(session.UserId,out GatewaySession? retained) && ReferenceEquals(retained,session))
                RetainedNormalReplacementSources.Remove(session.UserId);
            ReplacementOnlyRetainedSources.Remove(session);
            _remoteLifecycle?.Disconnect(session);
            _remoteCommands?.Cancel(session);
            PendingRemoteZoneAdmissions.Remove(session.SessionId);
            InvalidatePendingZoneQuery(session.SessionId);
            PendingZoneQueryVersions.Remove(session.SessionId);
            GuildProgress.RemoveSession(session.SessionId);
            LastGuildInviteRevisionBySessionId.Remove(session.SessionId);
            PartyReconcile.RemoveSession(session.SessionId);
            SkillExecutions.RemoveSession(session.SessionId);
            RemoteGameplayBindings.Remove(session.SessionId);
            if (SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? byPeer) && ReferenceEquals(byPeer, session))
            {
                SessionsByClient.Remove(session.ClientPeer);
            }
            Sessions.TryUnregister(session.SessionId, session);
            PeerManager.UnlinkAll(session.ClientPeer);
            if (Parties.HandleDisconnect(session.UserId, IsUserOnline, out string partyId)) BroadcastPartyState(partyId);
            if (Guilds.HandleDisconnect(session.UserId, out string guildId)) BroadcastGuildState(guildId);
            Chat.Forget(session.UserId);
            ReleaseSessionOwnership(session);
        }

        private static bool TrySendGatherPermitControl(object packet, GatewayZoneEventRuntime.ActiveAdmissionSnapshot current)
        {
            void TraceRequest(string outcome)
            {
                if (packet is ZoneGatherPermitRequest2Packet request)
                    TraceStarterTownGatherFlow(request.SessionId, request.CommandEpoch, request.Sequence,
                        request.NodeId, "control", outcome);
            }
            if (!ZonesByManagerId.TryGetValue(current.ZoneId, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone) ||
                zone.ZoneName != current.ZoneName || zone.ZoneGeneration != current.ZoneGeneration)
            { RemoteCommandQueueObserverForTests?.Invoke("permit-control:no-current-zone"); TraceRequest("no-current-zone"); return false; }
            NetPeer peer = zone.Peer;
            if (packet is ZoneGatherPermitRequest2Packet)
            {
                if (!Sessions.TryGetSession(current.SessionId, out GatewaySession? session) || session is null || !ReferenceEquals(session.ZonePeer, peer) ||
                    _zoneEventRuntime?.TryGetCurrentActiveAdmissionSnapshot(session, ZoneEventAuthority(zone), out GatewayZoneEventRuntime.ActiveAdmissionSnapshot actual) != true ||
                    !actual.CopyCommit().EqualsTuple(current.CopyCommit()))
                { RemoteCommandQueueObserverForTests?.Invoke("permit-control:session-or-admission-mismatch"); TraceRequest("session-or-admission-mismatch"); return false; }
                RemoteCommandQueueObserverForTests?.Invoke("permit-control:request-sent");
            }
            // A Release intentionally resolves the current registration for the frozen original zone C2. A newer
            // consumer may have a different active C2, but it cannot rewrite or strand the old exact permit.
            try
            {
                if (peer.GetPacketsCountInReliableQueue(NetChannels.Control, true) >= GatewayGatherPermitCoordinator.MaximumReliableControlQueue)
                { TraceRequest("reliable-queue-full"); return false; }
            }
            catch { TraceRequest("reliable-queue-unavailable"); return false; }
            bool sent = GatewayGatherPermitWireDispatch.Send(packet, request => SendControl(peer, request), release => SendControl(peer, release));
            TraceRequest(sent ? "sent" : "send-failed");
            return sent;
        }

        private static void OnZoneGatherPermitGrant2(ZoneGatherPermitGrant2Packet packet, NetPeer peer)
        {
            if (ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) && IsCurrentZoneRegistration(zone) &&
                GatewayGatherPermitHostBinding.MatchesRegisteredZone(zone.ZoneManagerId, zone.ZoneName, zone.ZoneGeneration, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration))
                _remoteGatherPermits?.OnGrant(packet, peer);
        }

        private static void OnZoneGatherPermitReleaseReceipt2(ZoneGatherPermitReleaseReceipt2Packet packet, NetPeer peer)
        {
            if (ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) && IsCurrentZoneRegistration(zone) &&
                GatewayGatherPermitHostBinding.MatchesRegisteredZone(zone.ZoneManagerId, zone.ZoneName, zone.ZoneGeneration, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration))
            {
                _remoteGatherPermits?.OnReleaseReceipt(packet, peer);
                _gatherPermitRecovery?.TryAcceptReleaseReceipt(packet,zone);
            }
        }

        /// <summary>
        /// Lifecycle recovery requests are accepted only from a peer whose frozen Zone registration is current.
        /// The coordinator re-derives registration, lease and routing-owner authority itself; this gate only
        /// keeps unregistered peers out of the bounded entry table.
        /// </summary>
        private static void OnLifecycleRecoveryRequest(NetPeer peer, LifecycleRecoveryWireBody packet,
            Func<GatewayLifecycleRecoveryBootstrapCoordinator, NetPeer, GatewayLifecycleRecoveryIngressOutcome> accept)
        {
            GatewayLifecycleRecoveryBootstrapCoordinator? recovery = _lifecycleRecovery;
            if (recovery is null || packet is null || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone))
            { LifecycleRecoveryIngressObserverForTests?.Invoke(packet, null); return; }
            try { GatewayLifecycleRecoveryIngressOutcome outcome = accept(recovery, peer); LifecycleRecoveryIngressObserverForTests?.Invoke(packet, outcome); }
            catch (Exception ex) { Console.WriteLine($"[WARN] Lifecycle recovery request failed closed: {ex.GetType().Name}"); LifecycleRecoveryIngressObserverForTests?.Invoke(packet, null); }
        }

        /// <summary>Test-only observation of every Zone-originated lifecycle recovery packet and its ingress outcome (null when not dispatched).</summary>
        internal static Action<LifecycleRecoveryWireBody, GatewayLifecycleRecoveryIngressOutcome?>? LifecycleRecoveryIngressObserverForTests;

        private static void PumpLifecycleRecovery()
        {
            GatewayLifecycleRecoveryBootstrapCoordinator? recovery = _lifecycleRecovery;
            if (recovery is null) return;
            EnsureLifecycleRecoveryConnections();
            recovery.Tick();
            // One control per tick keeps the round-robin cursor fair across entries and bounds per-tick send work.
            if (!recovery.TryDequeueControl(out GatewayLifecycleRecoveryBootstrapCoordinator.OutboundControlLease? control) || control is null) return;
            bool queued = false;
            try { queued = TrySendLifecycleRecoveryControl(control); }
            catch { queued = false; }
            control.Complete(queued);
        }

        /// <summary>
        /// A cold Zone can only offer its retained obligations to a registered Gateway, and nothing else connects
        /// to a Zone without players. Keep one outbound connection to every Zone the ZoneManager currently lists.
        /// </summary>
        private static void EnsureLifecycleRecoveryConnections()
        {
            DateTime now = DateTime.UtcNow;
            if (GhostTopology is null || now < _nextLifecycleRecoveryConnectUtc) return;
            _nextLifecycleRecoveryConnectUtc = now + LifecycleRecoveryConnectInterval;
            foreach (GhostRuntimeZoneTopologyEntry topology in GhostTopology.SnapshotGlobal(now))
            {
                if (ZonesByManagerId.TryGetValue(topology.Zone.ZoneManagerId, out ZoneConnection? registered) &&
                    IsCurrentZoneRegistration(registered) && registered.ZoneName == topology.ZoneName) continue;
                var key = (topology.Ip, topology.Port);
                // A live registration is already bound to this exact endpoint.  Topology refresh and
                // registration can briefly observe different identity snapshots; opening a second UDP
                // connection in that window makes the Zone retire the otherwise healthy first authority.
                if (ZonesByAddress.TryGetValue(key, out ZoneConnection? registeredByAddress) &&
                    IsCurrentZoneRegistration(registeredByAddress)) continue;
                if (PendingZonesByAddress.TryGetValue(key, out NetPeer? pending))
                {
                    if (pending.ConnectionState != ConnectionState.Disconnected) continue;
                    PendingZonesByAddress.Remove(key);
                }
                NetPeer? peer = null;
                try { peer = _zoneNet.Connect(topology.Ip, topology.Port, ConnectionKey); }
                catch { peer = null; }
                if (peer is null) continue;
                TrackOutboundZonePeer(peer);
                PendingZonesByAddress[key] = peer;
            }
        }

        private static bool TrySendLifecycleRecoveryControl(GatewayLifecycleRecoveryBootstrapCoordinator.OutboundControlLease control)
        {
            if (control.Peer is not NetPeer peer || !control.IsCurrent || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) ||
                !IsCurrentZoneRegistration(zone)) return false;
            try { if (peer.GetPacketsCountInReliableQueue(NetChannels.Control, true) >= GatewayGatherPermitCoordinator.MaximumReliableControlQueue) return false; }
            catch { return false; }
            return control.Packet switch
            {
                ZoneLifecycleRecoveryOwnerBindingReply2Packet reply => SendControl(peer, reply),
                ZoneLifecycleRecoveryCreateClaimAck2Packet ack => SendControl(peer, ack),
                ZoneLifecycleRecoveryTakeoverClaimAck2Packet ack => SendControl(peer, ack),
                ZoneLifecycleRecoveryCheckpointAck2Packet ack => SendControl(peer, ack),
                ZoneLifecycleRecoveryLocatedClaimAck2Packet ack => SendControl(peer, ack),
                ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet ack => SendControl(peer, ack),
                ZoneLifecycleRecoveryCloseBegin2Packet command => SendControl(peer, command),
                ZoneLifecycleRecoveryLifecycleResultAck2Packet command => SendControl(peer, command),
                ZoneLifecycleRecoveredEventAck2Packet ack => SendControl(peer, ack),
                ZoneLifecycleRecoveredGatherResult2Packet command => SendControl(peer, command),
                _ => false,
            };
        }

        private static void OnZoneGatherPermitRecoveryOffer2(ZoneGatherPermitRecoveryOffer2 packet, NetPeer peer)
        {
            if (_gatherPermitRecovery is null || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone) ||
                !GatewayGatherPermitHostBinding.MatchesRegisteredZone(zone.ZoneManagerId, zone.ZoneName, zone.ZoneGeneration, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration)) return;
            _gatherPermitRecovery.TryAcceptOffer(packet, zone);
        }

        private static void PumpGatherPermitRecovery()
        {
            GatewayGatherPermitRecoveryCoordinator? recovery=_gatherPermitRecovery;
            if(recovery is null)return;
            EnsureGatherRecoveryControlConnections(recovery);
            recovery.Tick(IsCurrentGatherRecoveryTarget,IsCurrentGatherRecoverySource);
            if(recovery.TryClaimDueControl(DateTimeOffset.UtcNow,out GatewayGatherPermitRecoveryCoordinator.ControlLease? control)&&control is not null)
            {
                bool queued=false;
                try
                {
                    queued=TrySendGatherRecoveryControl(control);
                }
                catch{queued=false;}
                control.Complete(queued);
            }
        }

        private static bool TrySendGatherRecoveryControl(GatewayGatherPermitRecoveryCoordinator.ControlLease control)
        {
            if(control is null||!IsCurrentGatherRecoveryTarget(control.Session,control.Consumer)||
                !IsCurrentGatherRecoverySource(control.Authority,control.Offer))return false;
            NetPeer peer=control.Authority.Peer;
            try{if(peer.GetPacketsCountInReliableQueue(NetChannels.Control,true)>=GatewayGatherPermitCoordinator.MaximumReliableControlQueue)return false;}
            catch{return false;}
            return control.Packet switch
            {
                ZoneGatherPermitRecoveryClaim2 claim=>SendControl(peer,claim),
                ZoneGatherPermitRelease2Packet release=>SendControl(peer,release),
                _=>false,
            };
        }

        private static void EnsureGatherRecoveryControlConnections(GatewayGatherPermitRecoveryCoordinator recovery)
        {
            DateTime now=DateTime.UtcNow;
            foreach(GatewayGatherPermitRecoveryCoordinator.ConnectionHint hint in recovery.TargetConnectionHints)
            {
                if(ZonesByManagerId.TryGetValue(hint.ZoneManagerId,out ZoneConnection? registered)&&
                    IsCurrentZoneRegistration(registered)&&registered.ZoneName==hint.ZoneName)continue;
                if(GhostTopology?.TryResolveGlobal(hint.ZoneManagerId,hint.ZoneName,now,out GhostRuntimeZoneTopologyEntry topology)!=true)continue;
                var key=(topology.Ip,topology.Port);
                if(!ShouldAttemptZoneEndpointConnection(ZonesByAddress,key,IsCurrentZoneRegistration))continue;
                if(PendingZonesByAddress.TryGetValue(key,out NetPeer? pending)&&pending.ConnectionState!=ConnectionState.Disconnected)
                {
                    PendingGatherRecoveryControlZones[pending]=topology;
                    continue;
                }
                if(pending is not null)PendingZonesByAddress.Remove(key);
                NetPeer? peer=_zoneNet.Connect(topology.Ip,topology.Port,ConnectionKey);
                if(peer is null)continue;
                TrackOutboundZonePeer(peer);
                PendingZonesByAddress[key]=peer;
                PendingGatherRecoveryControlZones[peer]=topology;
            }
        }

        internal static bool ShouldAttemptZoneEndpointConnection(
            IReadOnlyDictionary<(string Ip, int Port), ZoneConnection> registeredZones,
            (string Ip, int Port) endpoint,
            Func<ZoneConnection, bool> isCurrentRegistration)
        {
            ArgumentNullException.ThrowIfNull(registeredZones);
            ArgumentNullException.ThrowIfNull(isCurrentRegistration);
            return !registeredZones.TryGetValue(endpoint, out ZoneConnection? registered) ||
                !isCurrentRegistration(registered);
        }

        private static bool IsCurrentGatherRecoveryTarget(GatewaySession session,RemoteProgressConsumer consumer)
        {
            if(session.RemoteProgressConsumer!=consumer||session.RemoteRecoveryPlacementHint is null||
               session.UserId!=consumer.UserId||session.SessionId!=consumer.AuthSessionId||session.OwnershipFencingToken!=consumer.RoutingOwnerFencingToken||
               SessionsByClient.ContainsKey(session.ClientPeer)||Sessions.TryGetSession(session.SessionId,out _))return false;
            try
            {
                DateTime now=DateTime.UtcNow;
                SessionOwnershipLookup lookup=SessionOwners.Lookup(session.SessionId,Identity.Id,now);
                return lookup.Status==SessionOwnershipStatus.OwnedBySelf&&lookup.Ownership.FencingToken==consumer.RoutingOwnerFencingToken&&
                    !lookup.Ownership.IsLeaseExpired(now);
            }
            catch{return false;}
        }

        private static bool IsCurrentGatherRecoverySource(ZoneConnection authority,ZoneGatherPermitRecoveryOffer2 offer)=>
            ZonesByPeer.TryGetValue(authority.Peer,out ZoneConnection? current)&&ReferenceEquals(current,authority)&&IsCurrentZoneRegistration(authority)&&
            GatewayGatherPermitHostBinding.MatchesRegisteredZone(authority.ZoneManagerId,authority.ZoneName,authority.ZoneGeneration,offer.ZoneId,offer.ZoneName,offer.ZoneGeneration);

        private static void OnZoneProgressEventRequest2(ZoneProgressEventRequest2Packet packet, NetPeer peer)
        {
            if (_zoneEventBridge is null || !ZoneEventTransportPacketValidation.IsValid(packet) || !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone)) return;
            // The packet's ZoneId is an untrusted claim until it is bound to this authenticated registration.
            // The Progress header receives only that trusted registered ID, never a raw unrelated value.
            string trustedZoneId = zone.ZoneManagerId;
            if (!string.Equals(packet.ZoneId, trustedZoneId, StringComparison.Ordinal)) return;
            ZoneEventTransportAuthority authority = new(peer, zone, zone.RegistrationReference.ToString("D"), zone.ConnectionAttempt, trustedZoneId, zone.ZoneGeneration, false, zone.HostGeneration);
            ZoneOutboxLeaseProof proof = new(packet.HolderId, packet.RequestId, packet.ZoneId, packet.RuntimeGeneration, packet.UserId, packet.SessionEpoch, packet.PlacementId, packet.Mode, packet.FencingToken, packet.ExpiresUnixMilliseconds);
            _zoneEventBridge.TryBegin(new ZoneEventTransportRequest(packet.AttemptId, authority, proof, packet.SavedBytes));
        }

        private static void DrainZoneEventTransportCompletions()
        {
            while (_zoneEventBridge?.TryDequeue(out ZoneEventTransportCompletion? completion) == true)
            {
                ZoneEventTransportCompletion current = completion!;
                if (current.Ack is null || current.Response is not ProgressServerEventResponse response ||
                    current.Authority.RegisteredPeer is not NetPeer peer || current.Authority.RegisteredZone is not ZoneConnection frozen ||
                    !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !ReferenceEquals(zone, frozen) ||
                    zone.ConnectionAttempt != current.Authority.ConnectionAttempt || zone.RegistrationReference.ToString("D") != current.Authority.ZoneReference ||
                    zone.HostGeneration != current.Authority.HostGeneration || !IsCurrentZoneRegistration(zone) || _zoneEventRuntime is null)
                {
                    current.Dispose();
                    continue;
                }
                bool transferVisitAccepted=TryAcceptTransferVisitDurable(current,zone);
                if(!_zoneEventRuntime.TryAcquireEventSource(current.Source,ZoneEventAuthority(zone),out _,out GatewayZoneEventRuntime.EventSourceLease? sourceLease)||sourceLease is null)
                {
                    if(transferVisitAccepted)current.TryInvoke(ack=>ack is not null&&SendZoneEvent(peer,Terminal(ack)));
                    current.Dispose();
                    continue;
                }
                var context = new ZoneEventRefreshContext(current, sourceLease, peer);
                if (response.Player is null || !TryFindCurrentRemoteProjectionTarget(response.Player.UserId, out GatewaySession? session))
                {
                    context.TrySendTerminal();
                    context.Dispose();
                    continue;
                }
                if (_remoteLifecycle is null || !_remoteLifecycle.TryBeginEventRefresh(session!, context, response.ProgressRevision))
                    context.Dispose(); // A usable but busy target must retry the same frozen Zone bytes.
            }
        }

        private static ZoneProgressEventTerminal2Packet Terminal(ZoneOutboxTerminalAck ack)=>new()
        {
            AttemptId=ack.AttemptId,RuntimeGeneration=ack.RuntimeGeneration,FencingToken=ack.FencingToken,
            PlacementId=ack.PlacementId,EventId=ack.EventId,EventSequence=ack.EventSequence,
            EventKind=ack.EventKind,SavedBytesSha256=ack.SavedBytesSha256,Recorded=ack.Recorded,Outcome=ack.Outcome,
        };

        private sealed class ZoneEventRefreshContext : IRemoteRefreshContext
        {
            private ZoneEventTransportCompletion? _completion;
            private GatewayZoneEventRuntime.EventSourceLease? _source;
            private readonly NetPeer _peer;
            internal ZoneEventRefreshContext(ZoneEventTransportCompletion completion, GatewayZoneEventRuntime.EventSourceLease source, NetPeer peer)
            { _completion = completion; _source = source; _peer = peer; }
            public bool IsCurrent => _completion?.IsCurrent == true && _source?.IsCurrent == true;
            public bool FailTargetWhenCompletionFails => false;
            public void OnTargetLost() => TrySendTerminal();
            public bool TryCompleteAfterProjection(GatewaySession session) => TrySendTerminal();
            internal bool TrySendTerminal()
            {
                ZoneEventTransportCompletion? completion = Interlocked.Exchange(ref _completion, null);
                if (completion is null || _source?.IsCurrent != true) { completion?.Dispose(); return false; }
                return completion.TryInvoke(ack => ack is not null && _source?.IsCurrent == true &&
                    SendZoneEvent(_peer, new ZoneProgressEventTerminal2Packet
                    {
                        AttemptId = ack.AttemptId, RuntimeGeneration = ack.RuntimeGeneration, FencingToken = ack.FencingToken,
                        PlacementId = ack.PlacementId, EventId = ack.EventId, EventSequence = ack.EventSequence,
                        EventKind = ack.EventKind, SavedBytesSha256 = ack.SavedBytesSha256, Recorded = ack.Recorded, Outcome = ack.Outcome,
                    }));
            }
            public void Dispose()
            {
                Interlocked.Exchange(ref _completion, null)?.Dispose();
                Interlocked.Exchange(ref _source, null)?.Dispose();
            }
        }

        private static bool TryFindCurrentRemoteProjectionTarget(string userId, out GatewaySession? found)
        {
            found = null;
            foreach (GatewaySession session in Sessions.AllSessions)
            {
                if (session.UserId != userId || session.RemoteProgressConsumer is not RemoteProgressConsumer consumer ||
                    session.RemoteProgressSnapshot is null || session.RemoteBatchSequenceExhaustion != RemoteBatchSequenceExhaustionState.None ||
                    session.RemoteBatchSequence == long.MaxValue || session.ZonePeer is not NetPeer zonePeer ||
                    !SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? byPeer) || !ReferenceEquals(byPeer, session) ||
                    !Sessions.TryGetSession(session.SessionId, out GatewaySession? byId) || !ReferenceEquals(byId, session) ||
                    !ZonesByPeer.TryGetValue(zonePeer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone) ||
                    _zoneEventRuntime?.TryGetCurrentActiveAdmissionSnapshot(session, ZoneEventAuthority(zone), out _) != true)
                    continue;
                if (consumer.UserId != userId || found is not null) return false;
                found = session;
            }
            return found is not null;
        }

        private static void HandleZoneEventPackets(NetPeer peer, NetDataReader reader)
        {
            if (_zoneEventNetworkPolicy is null || !_zoneEventNetworkPolicy.IsCurrent(peer))
                throw new InvalidOperationException("Channel-3 peer is not current.");
            ZoneEventProcessor.ReadAllPackets(reader, peer);
        }

        private static bool SendZoneEvent(NetPeer peer, ZoneProgressEventTerminal2Packet packet)
        {
            if (_zoneEventNetworkPolicy is null || !_zoneEventNetworkPolicy.IsCurrent(peer) || !ZoneEventTransportPacketValidation.IsValid(packet)) return false;
            try
            {
                if (peer.GetPacketsCountInReliableQueue(NetChannels.ZoneEvent, true) >= GatewayZoneEventRuntime.MaximumReliableControlQueue) return false;
                Writer.Reset();
                ZoneEventProcessor.Write(Writer, packet);
                if (Writer.Length > Seamless.Networking.BoundedEventChannelCapacity.MaximumSerializedBytes) return false;
                peer.Send(Writer, NetChannels.ZoneEvent, DeliveryMethod.ReliableOrdered);
                RecordPacket(GatewayMetricDirection.Out, GatewayMetricSocket.Zone, NetChannels.ZoneEvent, Writer.Length);
                _zoneFlushPending = true;
                return true;
            }
            catch
            {
                FailClosedZoneEventPeer(peer);
                return false;
            }
        }

        private static bool TryActivateZoneEventCapability(NetPeer peer)
        {
            if (_zoneEventNetworkPolicy is null || peer is null || peer.Mtu != Seamless.Networking.BoundedEventChannelCapacity.FixedMtu || !_zoneEventNetworkPolicy.Prepare(peer)) return false;
            try
            {
                if (_zoneNet.ActivateChannelThree(peer) && _zoneEventNetworkPolicy.PublishPreparedCurrent(peer)) return true;
            }
            catch { }
            _zoneEventNetworkPolicy.Invalidate(peer);
            try { _zoneNet.PurgeChannelThreeFragments(peer); } catch { }
            return false;
        }

        private static void PumpPendingZoneEventCapabilityActivations()
        {
            if (PendingZoneEventCapabilityActivations.Count == 0)
                return;

            DateTime now = DateTime.UtcNow;
            foreach ((NetPeer peer, DateTime deadlineUtc) in PendingZoneEventCapabilityActivations.ToArray())
            {
                if (!ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone) ||
                    peer.ConnectionState != ConnectionState.Connected)
                {
                    PendingZoneEventCapabilityActivations.Remove(peer);
                    continue;
                }

                if (TryActivateZoneEventCapability(peer))
                {
                    PendingZoneEventCapabilityActivations.Remove(peer);
                    Console.WriteLine($"Zone event capability activated after MTU negotiation: {peer.Address}:{peer.Port}.");
                    continue;
                }

                if (now < deadlineUtc)
                    continue;

                PendingZoneEventCapabilityActivations.Remove(peer);
                Console.WriteLine($"[WARN] Zone event capability activation timed out: {peer.Address}:{peer.Port}, mtu={peer.Mtu}.");
                Volatile.Write(ref zone.RegistrationIsCurrent, 0);
                RemovePeer(peer);
                peer.Disconnect();
            }
        }

        private static void InvalidateZoneEventCapability(NetPeer peer)
        {
            if (peer is null || _zoneEventNetworkPolicy is null) return;
            _zoneEventNetworkPolicy.Invalidate(peer);
            try { _zoneNet?.PurgeChannelThreeFragments(peer); } catch { }
        }

        private static void FailClosedZoneEventPeer(NetPeer peer)
        {
            InvalidateZoneEventCapability(peer);
            try { peer?.Disconnect(); } catch { }
        }

        /// <summary>
        /// 途中まで作成したセッション索引を取り除き、クライアントへ接続を継続できない理由を返します。
        /// </summary>
        /// <param name="session">セッション。</param>
        /// <param name="reason">処理理由を示すメッセージ。</param>
        private static void RejectSession(GatewaySession session, string reason)
        {
            Console.WriteLine($"[DBG-REJECT] session={session.SessionId} user={session.UserId} reason={reason}");
            TerminateSession(session);
            SendControl(session.ClientPeer, new SessionRejectedPacket { Reason = reason });
        }

        /// <summary>
        /// セッションを停止する唯一の経路です。現在の登録参照と一致する場合だけ索引を外すため、
        /// 同じ auth-session の再接続で作られた新しいセッションを、古い非同期処理が解除できません。
        /// </summary>
        private static void TerminateSession(GatewaySession session)
        {
            ReleaseFreshAuthDrainSession(session);
            if (TryDetachRetainedNormalReplacementSourceClient(session)) return;
            if (IsNormalDisconnectPending(session)) return;
            if (TryRetainNormalReplacementSource(session)) return;
            if(NormalReplacementSuccessors.Remove(session,out GatewayNormalReplacementCoordinator.SuccessorLease? successor))
                successor.Dispose();
            if(PendingNormalReplacements.TryGetValue(session.UserId,out PendingNormalReplacement? replacement) && ReferenceEquals(replacement.StagedSession,session))
            { replacement.StagedSession=null; replacement.AdmissionStarted=false; replacement.Successor=null; replacement.SuccessorReadyToComplete=false; }
            // 先に worker とゾーン問い合わせを無効化する。late completion は generation/fence と
            // directory の参照比較で弾かれ、ここから join を再開できない。
            _remoteLifecycle?.CancelSession(session);
            _remoteCommands?.Cancel(session);
            session.RemoteGuildConsumer = null;
            session.RemoteGuildSnapshot = null;
            session.RemoteGuildPostCommand = null;
            session.RemoteFriendConsumer = null;
            session.RemoteFriendSnapshot = null;
            PendingRemoteZoneAdmissions.Remove(session.SessionId);
            InvalidatePendingZoneQuery(session.SessionId);
            PendingZoneQueryVersions.Remove(session.SessionId);
            foreach (NetPeer pendingPeer in PendingHandoffs.Keys.ToArray())
            {
                List<PendingJoin> pending = PendingHandoffs[pendingPeer];
                pending.RemoveAll(item => ReferenceEquals(item.Session, session));
                if (pending.Count == 0) PendingHandoffs.Remove(pendingPeer);
            }

            if (SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? currentByPeer) &&
                ReferenceEquals(currentByPeer, session))
                SessionsByClient.Remove(session.ClientPeer);
            Sessions.TryUnregister(session.SessionId, session);
            RemoteGameplayBindings.Remove(session.SessionId);

            GuildProgress.RemoveSession(session.SessionId);
            // sessionId -> permit の索引で O(1) に失効する。disconnect 後に期限まで
            // 台帳を残さず、同一 session の再接続で旧 permit を使わせない。
            AdventurePermits.RevokeSession(session.SessionId);
            ForgetRemoteAdventureOperations(session);
            LastGuildInviteRevisionBySessionId.Remove(session.SessionId);
            PartyReconcile.RemoveSession(session.SessionId);
            PendingZoneProgressControls.Remove(session.SessionId);
            SkillExecutions.RemoveSession(session.SessionId);

            var notified = new HashSet<NetPeer>(PeerReferenceComparer.Instance);
            NotifyClientLeave(session.ZonePeer, session.SessionId, notified);
            NotifyClientLeave(session.PendingTransferZonePeer, session.SessionId, notified);
            NotifyClientLeave(session.PrewarmZonePeer, session.SessionId, notified);
            NotifyClientLeave(session.RetiringZonePeer, session.SessionId, notified);
            PeerManager.UnlinkAll(session.ClientPeer);

            if (Parties.HandleDisconnect(session.UserId, IsUserOnline, out string partyId))
                BroadcastPartyState(partyId);
            if (Guilds.HandleDisconnect(session.UserId, out string guildId))
                BroadcastGuildState(guildId);
            Chat.Forget(session.UserId);

            // RemoteGatewayLifecycle が known consumer を retire し、Unknown claim は bridge に残す。
            // legacy はここでだけ progress を unload する。
            if (_security?.ProgressMode != GatewayProgressMode.Remote && !SessionsByClient.Values.Any(other =>
                    string.Equals(other.UserId, session.UserId, StringComparison.Ordinal)))
                UnloadLegacyPlayer(session.UserId);

            _remoteLifecycle?.Disconnect(session);
            ReleaseSessionOwnership(session);
        }

        /// <summary>
        /// A client transport may disappear after normal replacement has frozen the source. Only the client
        /// routing reference is detached here: the source session, consumer, placement and Zone link remain the
        /// same-process drain authority until the exact retire receipt commits local retirement.
        /// </summary>
        private static bool TryDetachRetainedNormalReplacementSourceClient(GatewaySession session)
        {
            if (!PendingNormalReplacements.TryGetValue(session.UserId, out PendingNormalReplacement? replacement) ||
                !ReferenceEquals(replacement.SourceSession, session)) return false;
            if (SessionsByClient.TryGetValue(session.ClientPeer, out GatewaySession? byPeer) && ReferenceEquals(byPeer, session))
                SessionsByClient.Remove(session.ClientPeer);
            PeerManager.UnlinkAll(session.ClientPeer);
            return true;
        }

        private static bool TryRetainNormalReplacementSource(GatewaySession session)
        {
            if (_security?.ProgressMode != GatewayProgressMode.Remote || _zoneEventRuntime is null) return false;
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot source = default;
            ZoneAdmissionCommitted2Packet? frozenCommit = null;
            bool recoveryRequired = false;
            // A client lost mid-transfer must not let the transfer commit or route to the destination.
            // The ordinary termination path unregisters the session, so the transfer owner check fails closed.
            if (PendingRemoteTransfersBySession.TryGetValue(session.SessionId, out PendingRemoteTransfer? activeTransfer) &&
                ReferenceEquals(activeTransfer.Session, session)) return false;
            // A batch-sequence exhaustion is a server-side fail-closed end, not a transport loss. It keeps the
            // pre-disconnect-first behavior: the source waits only for an incoming replacement.
            bool replacementOnly = session.RemoteBatchSequenceExhaustion != RemoteBatchSequenceExhaustionState.None ||
                session.RemoteBatchSequence == long.MaxValue;
            if (!_zoneEventRuntime.TryGetUniqueActiveAdmissionByUser(session.UserId,out source) ||
                     !MatchesNormalReplacementSourceSession(source,session))
            {
                // A transport loss cannot authorize legacy leave/consumer release for a durable source.
                // Preserve only the immutable admission that still matches this exact directory owner;
                // without a current authenticated Zone, no Close or fresh recovery admission is started.
                if (!IsCurrentSessionReference(session) || !_zoneEventRuntime.TryGetFrozenActiveAdmission(session,out frozenCommit)) return false;
                recoveryRequired = true;
            }
            else frozenCommit = source.CopyCommit();
            if (RetainedNormalReplacementSources.TryGetValue(session.UserId,out GatewaySession? existing) && !ReferenceEquals(existing,session))
                return false;
            if (replacementOnly && recoveryRequired) return false;
            RetainedNormalReplacementSources[session.UserId]=session;
            if (replacementOnly) ReplacementOnlyRetainedSources.Add(session);
            else if (_normalReplacements is not null && !PendingNormalDisconnects.ContainsKey(session.UserId) &&
                     PendingNormalDisconnects.Count < _normalReplacements.MaximumRetirements)
            {
                var queued = new PendingNormalDisconnect
                { Session = session, HostGeneration = Volatile.Read(ref _activeHostGeneration),
                  Source = recoveryRequired ? null : source, FrozenCommit = frozenCommit, RecoveryRequired = recoveryRequired };
                PendingNormalDisconnects.Add(session.UserId, queued);
                if (recoveryRequired) LogNormalDisconnect("RetirementRecoveryRequired", queued, null, "cause=NoCurrentSourceAtDisconnect");
            }
            if (_normalReplacements is null) return true;
            _remoteCommands?.Cancel(session);
            session.RemoteGuildConsumer=null; session.RemoteGuildSnapshot=null; session.RemoteGuildPostCommand=null;
            PendingRemoteZoneAdmissions.Remove(session.SessionId);
            InvalidatePendingZoneQuery(session.SessionId); PendingZoneQueryVersions.Remove(session.SessionId);
            if (SessionsByClient.TryGetValue(session.ClientPeer,out GatewaySession? byPeer) && ReferenceEquals(byPeer,session))
                SessionsByClient.Remove(session.ClientPeer);
            if (replacementOnly) Sessions.TryUnregister(session.SessionId,session);
            else
            {
                try { PlayerPresence.TryRemove(session.UserId, session.SessionId, Identity.Id, session.OwnershipFencingToken); }
                catch { GatewayMetrics.RealtimeEffectFailures.WithLabels("presence_remove", "exception").Inc(); }
            }
            // Existing Gather permit requests and transfer ownership both require this exact directory
            // reference. Input is stopped through the client index and disconnect guards, not by deleting it.
            GuildProgress.RemoveSession(session.SessionId); LastGuildInviteRevisionBySessionId.Remove(session.SessionId);
            PartyReconcile.RemoveSession(session.SessionId); SkillExecutions.RemoveSession(session.SessionId);
            PeerManager.UnlinkAll(session.ClientPeer);
            if (Parties.HandleDisconnect(session.UserId,IsUserOnline,out string partyId)) BroadcastPartyState(partyId);
            if (Guilds.HandleDisconnect(session.UserId,out string guildId)) BroadcastGuildState(guildId);
            Chat.Forget(session.UserId);
            return true;
        }

        private static bool TryResolveNormalReplacementSourceSession(
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,out GatewaySession? session)
        {
            if (Sessions.TryGetSession(source.SessionId,out session) && session is not null && MatchesNormalReplacementSourceSession(source,session))
                return true;
            if (RetainedNormalReplacementSources.TryGetValue(source.UserId,out session) && MatchesNormalReplacementSourceSession(source,session))
                return true;
            session=null;
            return false;
        }

        private static void PumpNormalDisconnects()
        {
            if (_normalReplacements is null || _zoneEventRuntime is null) return;
            // Capacity backpressure preserves the source and rejects Hello until ledger admission succeeds.
            foreach (GatewaySession session in RetainedNormalReplacementSources.Values.ToArray())
                if (IsNormalDisconnectPending(session) && !PendingNormalDisconnects.ContainsKey(session.UserId) &&
                    PendingNormalDisconnects.Count < _normalReplacements.MaximumRetirements)
                    PendingNormalDisconnects.Add(session.UserId, new PendingNormalDisconnect
                    { Session = session, HostGeneration = Volatile.Read(ref _activeHostGeneration) });
            LogNormalDisconnectCapacityWait(
                RetainedNormalReplacementSources.Values.Count(s => IsNormalDisconnectPending(s) && !PendingNormalDisconnects.ContainsKey(s.UserId)),
                _normalReplacements.MaximumRetirements);
            foreach (PendingNormalDisconnect intent in PendingNormalDisconnects.Values.ToArray())
            {
                GatewaySession session = intent.Session;
                bool stillRetained = RetainedNormalReplacementSources.TryGetValue(session.UserId, out GatewaySession? exact) && ReferenceEquals(exact, session);
                if (intent.OwnershipLost && stillRetained)
                {
                    // Another Gateway owns the session now; this one keeps no Close obligation for it.
                    RetainedNormalReplacementSources.Remove(session.UserId);
                    ReplacementOnlyRetainedSources.Remove(session);
                    Sessions.TryUnregister(session.SessionId, session);
                    stillRetained = false;
                }
                if (!stillRetained && (intent.RetirementId is null || !_normalReplacements.HasActiveReplacement(session.UserId)))
                {
                    // The source was retired or released by the replacement/recovery path; nothing is left to close.
                    PendingNormalDisconnects.Remove(session.UserId);
                    LogNormalDisconnect(intent.RetirementId is null ? "RetirementReleased" : "RetirementCompleted", intent, intent.RetirementId,
                        $"recoveryRequired={intent.RecoveryRequired} ownershipLost={intent.OwnershipLost}");
                    continue;
                }
                // 期限を使うのは、退役を始めていない切断と、調整役がすでに止めた退役（RecoveryRequired）だけ。
                // 始まって進んでいる退役は打ち切らない。
                GatewayNormalReplacementPhase? livePhase = intent.RetirementId is string live ? _normalReplacements.GetPhase(session.UserId, live) : null;
                // 調整役にこの退役の状態がなく、同じ利用者の別の退役の状態がある場合は、進んでいる退役ではない（従来どおり打ち切る）。
                // 状態がどちらもない場合は、退役が終わっている。下の分岐が待ち行列から外す。
                bool retirementInProgress = intent.RetirementId is not null && livePhase != GatewayNormalReplacementPhase.RecoveryRequired &&
                    (livePhase is not null || !_normalReplacements.HasActiveReplacement(session.UserId));
                if (!intent.RecoveryRequired && retirementInProgress && livePhase is not null &&
                    DateTime.UtcNow - intent.StartedUtc >= NormalDisconnectRetirementDeadline && DateTime.UtcNow >= intent.NextStillRunningLogUtc)
                {
                    // 長引いていることを、期限と同じ間隔で 1 行ずつ出す（毎周は出さない）。
                    intent.NextStillRunningLogUtc = DateTime.UtcNow + NormalDisconnectRetirementDeadline;
                    LogNormalDisconnect("RetirementStillRunning", intent, intent.RetirementId, $"phase={livePhase}");
                }
                if (!intent.RecoveryRequired && !retirementInProgress && DateTime.UtcNow - intent.StartedUtc >= NormalDisconnectRetirementDeadline)
                {
                    intent.RecoveryRequired = true;
                    // 打ち切る前の段階を出す。どこで止まっていたか（ゾーンの応答待ちか、Progress の close か）が分かる。
                    LogNormalDisconnect("RetirementDeadlineExceeded", intent, intent.RetirementId, () =>
                        $"phase={(intent.RetirementId is string stuck ? _normalReplacements.GetPhase(session.UserId, stuck)?.ToString() ?? "none" : "NotStarted")} " +
                        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"deadlineMs={NormalDisconnectRetirementDeadline.TotalMilliseconds:0}"));
                    if (intent.RetirementId is string expired) _normalReplacements.Fail(session.UserId, expired);
                    intent.RetirementId = null;
                }
                if (intent.HostGeneration != Volatile.Read(ref _activeHostGeneration) || intent.RecoveryRequired) continue;
                if (intent.RetirementId is string id)
                {
                    if (!_normalReplacements.HasActiveReplacement(session.UserId))
                    {
                        PendingNormalDisconnects.Remove(session.UserId);
                        LogNormalDisconnect("RetirementCompleted", intent, id);
                    }
                    else if (_normalReplacements.GetPhase(session.UserId, id) is { } phase && phase != intent.LoggedPhase)
                    {
                        // 段階が進んだときだけ出す（1 件の退役で数行）。ゾーンの応答と Progress の close にかかった時間が並ぶ。
                        intent.LoggedPhase = phase;
                        LogNormalDisconnect("RetirementPhase", intent, id, $"phase={phase}");
                    }
                    continue;
                }
                if (HasDedicatedRemoteTransferObligation(session))
                {
                    PendingRemoteTransfer transfer = PendingRemoteTransfersBySession[session.SessionId];
                    transfer.DeferredNextIntent = null;
                    if (transfer.Phase == RemoteTransferHostPhase.RecoveryRequired)
                    { intent.RecoveryRequired = true; LogNormalDisconnect("RetirementRecoveryRequired", intent, null, "cause=TransferRecoveryRequired"); }
                    continue;
                }
                if (DateTime.UtcNow < intent.NextAttemptUtc) continue;
                int exponent = Math.Min(intent.RetryExponent, 5);
                intent.RetryExponent = Math.Min(exponent + 1, 5);
                intent.NextAttemptUtc = DateTime.UtcNow.AddMilliseconds(Math.Min(100 << exponent, 2000));
                if (!RetainedNormalReplacementSources.TryGetValue(session.UserId, out GatewaySession? retained) || !ReferenceEquals(retained, session) ||
                    !_zoneEventRuntime.TryGetUniqueActiveAdmissionByUser(session.UserId, out GatewayZoneEventRuntime.ActiveAdmissionSnapshot current) ||
                    !MatchesNormalReplacementSourceSession(current, session))
                { intent.RecoveryRequired = true; LogNormalDisconnect("RetirementRecoveryRequired", intent, null, "cause=SourceNotCurrent"); continue; }
                if (intent.Source is { } frozen && !frozen.CopyCommit().EqualsTuple(current.CopyCommit()))
                { intent.RecoveryRequired = true; LogNormalDisconnect("RetirementRecoveryRequired", intent, null, "cause=SourceChanged"); continue; }
                if (intent.FrozenCommit is { } commit && !commit.EqualsTuple(current.CopyCommit()))
                { intent.RecoveryRequired = true; LogNormalDisconnect("RetirementRecoveryRequired", intent, null, "cause=FrozenCommitChanged"); continue; }
                intent.Source = current; // Freeze the authenticated destination only after an existing transfer finishes.
                intent.FrozenCommit ??= current.CopyCommit();
                if (!ZonesByManagerId.TryGetValue(current.ZoneId, out ZoneConnection? zone) || !IsCurrentZoneRegistration(zone) ||
                    zone.ZoneName != current.ZoneName || zone.ZoneGeneration != current.ZoneGeneration)
                { intent.RecoveryRequired = true; LogNormalDisconnect("RetirementRecoveryRequired", intent, null, "cause=ZoneRegistrationNotCurrent"); continue; }
                GatewayNormalReplacementBeginResult begin = _normalReplacements.TryBeginDisconnect(current, NormalReplacementAuthority(zone), session, out string retirementId);
                if (begin != GatewayNormalReplacementBeginResult.Rejected)
                {
                    intent.RetirementId = retirementId;
                    LogNormalDisconnect("RetirementBegin", intent, retirementId, $"result={begin} retryExponent={intent.RetryExponent}");
                }
                else if (!intent.BeginRejectedLogged)
                {
                    // 始められない間は再試行が続く。1 件につき最初の 1 回だけ出す。
                    intent.BeginRejectedLogged = true;
                    // 拒否の理由は 5 つある: 全体の上限（active + confirmed >= limit）、ゾーンごとの上限（zoneActive >= zoneLimit）、
                    // 同じ利用者の別の退役が残っている（userActive=True）、採取の permit の drain を始められない、入力が不正。
                    // 前の 3 つは数字で決まる。どれにも当たらなければ、残りの 2 つのどちらかである。
                    LogNormalDisconnect("RetirementBeginRejected", intent, null, () =>
                        $"active={_normalReplacements.ActiveCount} confirmed={_normalReplacements.ConfirmedCount} limit={_normalReplacements.MaximumRetirements} " +
                        $"zoneActive={_normalReplacements.ActiveCountInZone(current.ZoneId)} zoneLimit={_normalReplacements.MaximumRetirementsPerZone} " +
                        $"userActive={_normalReplacements.HasActiveReplacement(session.UserId)}");
                }
            }
        }

        internal static (int Pending, int RecoveryRequired, int Retained) GetNormalDisconnectCountsForTests() =>
            (PendingNormalDisconnects.Count, PendingNormalDisconnects.Values.Count(x => x.RecoveryRequired), RetainedNormalReplacementSources.Count);

        private static bool MatchesNormalReplacementSourceSession(
            GatewayZoneEventRuntime.ActiveAdmissionSnapshot source,GatewaySession session) =>
            session.SessionId==source.SessionId && session.UserId==source.UserId &&
            session.RemoteProgressConsumer is RemoteProgressConsumer consumer && consumer.AuthSessionId==source.AuthSessionId &&
            consumer.SessionEpoch==source.SessionEpoch && consumer.ConsumerEpoch==source.ConsumerEpoch &&
            consumer.ConsumerClaimId==source.ConsumerClaimId && consumer.GatewayInstanceId==source.GatewayInstanceId &&
            consumer.RoutingOwnerFencingToken==source.RoutingOwnerFencingToken && session.OwnershipFencingToken==source.RoutingOwnerFencingToken &&
            session.CurrentZoneManagerId==source.ZoneId && session.CurrentZoneName==source.ZoneName;

        /// <summary>
        /// セッションの所有権をこの Gateway 名義で取得します（#29）。
        /// 単一 Gateway では常に成功します。生きたリースを他方が持っている場合だけ失敗し、
        /// その場合は fencing token を 0 のままにして、以降の延長・解放を自分から出させない
        /// （出すと引き取った側の記録を踏む）。
        /// </summary>
        /// <param name="session">対象セッション。</param>
        private static bool AcquireSessionOwnership(GatewaySession session)
        {
            SessionOwnership ownership;
            try
            {
                if (SessionOwners.TryAcquire(
                        session.SessionId,
                        Identity.Id,
                        session.CurrentZoneId,
                        DateTime.UtcNow,
                        SessionLeaseDuration,
                        out ownership))
                {
                    session.OwnershipFencingToken = ownership.FencingToken;
                    return true;
                }
            }
            catch (Exception ex)
            {
                session.OwnershipFencingToken = 0;
                GatewayMetrics.RealtimeEffectFailures.WithLabels("ownership_acquire", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Session ownership acquire failed: {ex.GetType().Name}");
                return false;
            }

            session.OwnershipFencingToken = 0;
            Console.WriteLine(
                $"[WARN] Session ownership is held elsewhere: session={session.SessionId}, "
                + $"owner={ownership.GatewayId}, zone={ownership.ZoneId}");
            return false;
        }

        /// <summary>
        /// 所有権を手放します。自分が最新の所有者でないときは何もしません（#29）。
        /// </summary>
        /// <param name="session">対象セッション。</param>
        private static void ReleaseSessionOwnership(GatewaySession session)
        {
            if (session.OwnershipFencingToken == 0)
                return;

            try
            {
                PlayerPresence.TryRemove(session.UserId, session.SessionId, Identity.Id, session.OwnershipFencingToken);
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("presence_remove", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Presence removal failed: {ex.GetType().Name}");
            }
            try
            {
                SessionOwners.TryRelease(session.SessionId, Identity.Id, session.OwnershipFencingToken);
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("ownership_release", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Session ownership release failed: {ex.GetType().Name}");
            }
            finally
            {
                session.OwnershipFencingToken = 0;
            }
        }

        /// <summary>
        /// 保持中セッションのリースを延長し、現在のゾーンを所有権へ反映します（#29）。
        /// これを止めると、生きている Gateway のセッションが期限切れとして他方に引き取られる。
        /// </summary>
        private static void RenewSessionLeases()
        {
            DateTime now = DateTime.UtcNow;
            if (now < _nextSessionLeaseRenewUtc)
                return;

            _nextSessionLeaseRenewUtc = now + SessionLeaseRenewInterval;

            var lostSessions = new List<GatewaySession>();
            var stagedOwnershipLosses = new List<PendingRemoteZoneAdmission>();
            foreach (GatewaySession session in Sessions.AllSessions)
            {
                if (IsNormalDisconnectOwnershipLost(session)) continue;
                bool retainedReplacementSource=PendingNormalReplacements.TryGetValue(session.UserId,out PendingNormalReplacement? replacement) &&
                    ReferenceEquals(replacement.SourceSession,session);
                // Same-auth Register deliberately advances ownership for this same session id. The
                // frozen source token is then stale by construction, while the staged token is kept
                // alive by the admission bridge. A different-auth source keeps its distinct lease
                // until the exact SourceRetire receipt commits local detachment.
                if(retainedReplacementSource && replacement!.SameAuthentication)
                    continue;
                if (session.OwnershipFencingToken == 0)
                    continue;

                if (TryRenewSessionOwnership(
                        session.SessionId,
                        session.OwnershipFencingToken,
                        session.CurrentZoneId,
                        now,
                        out SessionOwnership ownership))
                {
                    if (!IsRemoteAdmissionStaged(session) && !TryUpsertPresenceImmediate(session, now)) lostSessions.Add(session);
                    continue;
                }

                // A staged C2 admission has already sent Join2.  Its zone must receive the exact Cancel2
                // before the pending entry and session are removed; defer that cleanup until enumeration ends.
                if (IsRemoteAdmissionStaged(session) && PendingRemoteZoneAdmissions.TryGetValue(session.SessionId, out PendingRemoteZoneAdmission? pending))
                    stagedOwnershipLosses.Add(pending);
                else
                {
                    if(retainedReplacementSource) _normalReplacements?.Fail(session.UserId,replacement!.RetirementId);
                    lostSessions.Add(session);
                }
                Console.WriteLine(
                    $"[WARN] Session lease renewal was fenced off: session={session.SessionId}, "
                    + $"owner={(string.IsNullOrEmpty(ownership.GatewayId) ? "<none>" : ownership.GatewayId)}");
            }

            // A disconnect or fail-closed command can remove the client/session indexes before the next
            // authenticated replacement arrives. The source ledger still owns the immutable placement and
            // therefore keeps only that old lease alive until Close and the exact receipt retire it.
            foreach (GatewaySession session in RetainedNormalReplacementSources.Values.ToArray())
            {
                if (IsNormalDisconnectOwnershipLost(session)) continue;
                if (session.OwnershipFencingToken==0) continue;
                bool replacementPending=PendingNormalReplacements.TryGetValue(session.UserId,out PendingNormalReplacement? replacement) &&
                    ReferenceEquals(replacement.SourceSession,session);
                if (replacementPending && replacement!.SameAuthentication)
                    continue;
                if (TryRenewSessionOwnership(session.SessionId, session.OwnershipFencingToken, session.CurrentZoneId, now, out _))
                    continue;
                if (replacementPending) _normalReplacements?.Fail(session.UserId,replacement!.RetirementId);
                if (PendingNormalDisconnects.TryGetValue(session.UserId, out PendingNormalDisconnect? disconnect))
                {
                    bool alreadyLost = disconnect.OwnershipLost;
                    disconnect.RecoveryRequired = true;
                    disconnect.OwnershipLost = true;
                    // 所有権の更新は毎周試す。失ったことは最初の 1 回だけ出す。
                    if (!alreadyLost) LogNormalDisconnect("RetirementRecoveryRequired", disconnect, disconnect.RetirementId, "cause=OwnershipLost");
                    if (disconnect.RetirementId is string id) _normalReplacements?.Fail(session.UserId, id);
                    continue;
                }
                RetainedNormalReplacementSources.Remove(session.UserId);
                ReplacementOnlyRetainedSources.Remove(session);
                ReleaseSessionOwnership(session);
            }

            // C2 has deliberately not indexed a session until its Zone Ready2 fence completes.  It still owns
            // a live lease while Join2 is outstanding, so renew that pending set through the same interval.
            foreach (PendingRemoteZoneAdmission pending in PendingRemoteZoneAdmissions.Values.ToArray())
            {
                GatewaySession session = pending.Session;
                if (!TryRenewSessionOwnership(session.SessionId, session.OwnershipFencingToken, session.CurrentZoneId, now, out _))
                {
                    if(PendingNormalReplacements.TryGetValue(session.UserId,out PendingNormalReplacement? replacement) &&
                        ReferenceEquals(replacement.StagedSession,session))
                        _normalReplacements?.Fail(session.UserId,replacement.RetirementId);
                    stagedOwnershipLosses.Add(pending);
                }
            }

            // A replacement Register is intentionally kept outside Sessions until its fresh placement
            // crosses Ready/Accepted. Keep that staged ownership alive while Close/Confirm is still
            // converging; it is not covered by either enumeration above.
            foreach(PendingNormalReplacement replacement in PendingNormalReplacements.Values.ToArray())
            {
                GatewaySession? staged=replacement.StagedSession;
                if(staged is null || staged.OwnershipFencingToken==0 ||
                    PendingRemoteZoneAdmissions.TryGetValue(staged.SessionId,out PendingRemoteZoneAdmission? pending) && ReferenceEquals(pending.Session,staged) ||
                    Sessions.TryGetSession(staged.SessionId,out GatewaySession? active) && ReferenceEquals(active,staged))
                    continue;
                if(!TryRenewSessionOwnership(staged.SessionId, staged.OwnershipFencingToken, staged.CurrentZoneId, now, out _))
                {
                    _normalReplacements?.Fail(staged.UserId,replacement.RetirementId);
                    lostSessions.Add(staged);
                }
            }

            // Recovery targets intentionally have no ordinary session or presence index. Their owner lease still
            // fences the strictly-newer consumer while the retained Zone permit is resolved.
            foreach(GatewaySession session in _gatherPermitRecovery?.TargetSessions??[])
            {
                if(session.RemoteProgressConsumer is not RemoteProgressConsumer consumer||
                    Sessions.TryGetSession(session.SessionId,out GatewaySession? active)&&ReferenceEquals(active,session)||
                    PendingRemoteZoneAdmissions.TryGetValue(session.SessionId,out PendingRemoteZoneAdmission? pending)&&ReferenceEquals(pending.Session,session))
                    continue;
                if(session.OwnershipFencingToken!=0&&TryRenewSessionOwnership(session.SessionId, session.OwnershipFencingToken, -1, now, out _))continue;
                Console.WriteLine($"[DBG-DISCONNECT] GatherPermitRecovery ownership-renew failed session={session.SessionId}");
                _gatherPermitRecovery?.RemoveTarget(session);
                _remoteLifecycle?.Disconnect(session);
                SendControl(session.ClientPeer,new SessionRejectedPacket{Reason="RecoveryRequired"});
                session.ClientPeer.Disconnect();
            }

            foreach (PendingRemoteZoneAdmission pending in stagedOwnershipLosses)
                FailRemoteZoneAdmission(pending, "ProgressUnavailable");
            foreach (GatewaySession session in lostSessions)
                StopSessionAfterOwnershipLoss(session);
        }

        /// <summary>
        /// Zone join / transfer の直後に fenced record の zone も更新する。lease 更新が拒否されたら
        /// 旧 Gateway が接続と zone link を保持してはいけないため、通常の切断 cleanup へ渡す。
        /// </summary>
        private static bool RenewSessionOwnershipNow(GatewaySession session)
        {
            if (TryRenewSessionOwnershipOnly(session) && TryUpsertPresenceImmediate(session, DateTime.UtcNow))
                return true;
            StopSessionAfterOwnershipLoss(session);
            return false;
        }

        private static bool TryRenewSessionOwnershipOnly(GatewaySession session)
        {
            return session.OwnershipFencingToken != 0 && TryRenewSessionOwnership(
                    session.SessionId,
                    session.OwnershipFencingToken,
                    session.CurrentZoneId,
                    DateTime.UtcNow,
                    out _);
        }

        private static bool TryRenewSessionOwnership(
            string sessionId,
            long fencingToken,
            int zoneId,
            DateTime nowUtc,
            out SessionOwnership ownership) =>
            TryRenewSessionOwnership(
                SessionOwners,
                sessionId,
                Identity.Id,
                fencingToken,
                zoneId,
                nowUtc,
                SessionLeaseDuration,
                out ownership);

        internal static bool TryRenewSessionOwnership(
            ISessionOwnershipStore store,
            string sessionId,
            string gatewayId,
            long fencingToken,
            int zoneId,
            DateTime nowUtc,
            TimeSpan leaseDuration,
            out SessionOwnership ownership)
        {
            try
            {
                return store.TryRenew(
                    sessionId,
                    gatewayId,
                    fencingToken,
                    zoneId,
                    nowUtc,
                    leaseDuration,
                    out ownership);
            }
            catch (Exception ex)
            {
                ownership = default;
                GatewayMetrics.RealtimeEffectFailures.WithLabels("ownership_renew", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Session ownership renew failed: {ex.GetType().Name}");
                return false;
            }
        }

        private static SessionOwnershipLookup LookupSessionOwnershipSafe(string sessionId, DateTime nowUtc) =>
            LookupSessionOwnershipSafe(SessionOwners, sessionId, Identity.Id, nowUtc);

        internal static SessionOwnershipLookup LookupSessionOwnershipSafe(
            ISessionOwnershipStore store,
            string sessionId,
            string gatewayId,
            DateTime nowUtc)
        {
            try
            {
                return store.Lookup(sessionId, gatewayId, nowUtc);
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("ownership_lookup", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Session ownership lookup failed: {ex.GetType().Name}");
                return SessionOwnershipLookup.NotFound;
            }
        }

        private static bool TryGetPresenceSafe(string userId, DateTime nowUtc, out PlayerPresence presence) =>
            TryGetPresenceSafe(PlayerPresence, userId, nowUtc, out presence);

        internal static bool TryGetPresenceSafe(
            IPlayerPresenceStore store,
            string userId,
            DateTime nowUtc,
            out PlayerPresence presence)
        {
            try
            {
                return store.TryGet(userId, nowUtc, out presence);
            }
            catch (Exception ex)
            {
                presence = default;
                GatewayMetrics.RealtimeEffectFailures.WithLabels("presence_get", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Presence get failed: {ex.GetType().Name}");
                return false;
            }
        }

        private static IReadOnlyList<PlayerPresence> ListLivePresenceSafe(DateTime nowUtc) =>
            ListLivePresenceSafe(PlayerPresence, nowUtc);

        internal static IReadOnlyList<PlayerPresence> ListLivePresenceSafe(
            IPlayerPresenceStore store,
            DateTime nowUtc)
        {
            try
            {
                return store.ListLive(nowUtc);
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("presence_list", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Presence list failed: {ex.GetType().Name}");
                return Array.Empty<PlayerPresence>();
            }
        }

        internal static GuildCandidatePresenceCache.Snapshot TryGetGuildCandidatePresenceSnapshot(
            GuildCandidatePresenceCache cache)
        {
            try
            {
                return cache.GetSnapshot();
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("presence_list", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Guild candidate presence list failed: {ex.GetType().Name}");
                return new GuildCandidatePresenceCache.Snapshot(Array.Empty<PlayerPresence>(), DateTime.UtcNow);
            }
        }

        private static bool IsRemoteAdmissionStaged(GatewaySession session) =>
            _security.ProgressMode == GatewayProgressMode.Remote && session.RemoteProgressConsumer is not null && session.ZonePeer is null;

        private static void StopSessionAfterOwnershipLoss(GatewaySession session)
        {
            Console.WriteLine($"[DBG-DISCONNECT] StopSessionAfterOwnershipLoss session={session.SessionId} user={session.UserId}");
            // RemovePeer は zone leave・party/guild online 状態・progress unload を同じ順序で処理する。
            // token を事前に 0 にしないことで、まだ自分の record だった場合にも release を試みられる。
            RemovePeer(session.ClientPeer);
            session.ClientPeer.Disconnect();
        }

        private static PlayerPresence CreatePresence(GatewaySession session, DateTime nowUtc)
        {
            (VitalsSnapshot vitals, CharacterClass characterClass) = ResolveVitals(session.UserId);
            return new PlayerPresence(
                session.UserId, session.SessionId, Identity.Id, session.OwnershipFencingToken,
                session.CurrentZoneManagerId, session.CurrentZoneName,
                vitals.CurrentHealth, vitals.MaxHealth, vitals.CurrentMana, vitals.MaxMana,
                characterClass, nowUtc + SessionLeaseDuration);
        }

        private static bool TryUpsertPresenceImmediate(GatewaySession session, DateTime nowUtc)
            => IsNormalDisconnectPending(session) || TryUpsertPresenceImmediate(CreatePresence(session, nowUtc), nowUtc);

        private static bool TryUpsertPresenceImmediate(PlayerPresence presence, DateTime nowUtc)
        {
            try
            {
                bool updated = PlayerPresence.TryUpsert(presence, nowUtc, SessionLeaseDuration);
                if (!updated)
                {
                    GatewayMetrics.RealtimeEffectFailures.WithLabels("presence", "rejected").Inc();
                    Console.Error.WriteLine("[ERROR] Presence upsert was rejected by its fencing boundary.");
                }
                return updated;
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels("presence", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Presence upsert failed: {ex.GetType().Name}");
                return false;
            }
        }

        private static void QueuePresenceRefreshAfterCommit(GatewaySession session, DateTime nowUtc)
        {
            if (_controlTransactionDepth > 0)
            {
                DeferredRealtimeEffects.Add(new DeferredRealtimeEffect(
                    DeferredRealtimeEffectKind.PresenceUpsert,
                    PresenceIdentity: new DeferredPresenceIdentity(
                        session.SessionId, Identity.Id, session.OwnershipFencingToken)));
                DeferredRealtimeEffects.Add(new DeferredRealtimeEffect(
                    DeferredRealtimeEffectKind.PartyPublish,
                    PartyKind: PartyRealtimeKind.PresenceChanged,
                    UserId: session.UserId,
                    AffectedUserIds: []));
                return;
            }

            if (TryUpsertPresenceImmediate(session, nowUtc))
                PublishPartyRealtime(PartyRealtimeKind.PresenceChanged, userId: session.UserId);
            else
                StopSessionAfterOwnershipLoss(session);
        }

        /// <summary>
        /// ゾーンサーバーを中継先として登録します。
        /// アウトバウンド接続で発生した場合は待機中の転送を完了します。
        /// </summary>
        private readonly record struct NormalizedZoneRegistration(
            int WireVersion,
            int ProtocolVersion,
            string ServerSecret,
            string ZoneName,
            int ZoneId,
            string ZoneManagerId,
            long ZoneGeneration,
            string BootLifecycleId,
            bool IsAdventureMode,
            int CoordinateProtocolVersion,
            double OriginX,
            double OriginY,
            double OriginZ);

        // V1 remains only for legacy/proof peers. A Remote gateway must not silently manufacture its C2
        // generation fence from a V1 registration, because that admits a zone without the outbox protocol.
        private static void OnLegacyZoneRegister(ZoneRegisterPacket packet, NetPeer peer)
        {
            if (_security?.ProgressMode == GatewayProgressMode.Remote)
            {
                SendControl(peer, new ZoneRegisterAckPacket
                {
                    ZoneId = packet.ZoneId,
                    Accepted = false,
                    Reason = "ZoneRegister3 or newer is required for remote progress."
                });
                peer.Disconnect();
                return;
            }

            OnZoneRegister(new NormalizedZoneRegistration(1, 1, packet.ServerSecret, packet.ZoneName, packet.ZoneId,
                packet.ZoneManagerId, 1, packet.BootLifecycleId, packet.IsAdventureMode, 0, 0d, 0d, 0d), peer);
        }

        private static void OnZoneRegister(ZoneRegister2Packet packet, NetPeer peer)
            => OnZoneRegister(new NormalizedZoneRegistration(2, packet.ProtocolVersion, packet.ServerSecret,
                packet.ZoneName, packet.ZoneId, packet.ZoneManagerId, packet.ZoneGeneration, string.Empty, false,
                0, 0d, 0d, 0d), peer);

        private static void OnZoneRegister3(ZoneRegister3Packet packet, NetPeer peer)
            => OnZoneRegister(new NormalizedZoneRegistration(3, packet.ProtocolVersion, packet.ServerSecret,
                packet.ZoneName, packet.ZoneId, packet.ZoneManagerId, packet.ZoneGeneration, packet.BootLifecycleId,
                packet.IsAdventureMode, 0, 0d, 0d, 0d), peer);

        private static void OnZoneRegister4(ZoneRegister4Packet packet, NetPeer peer)
            => OnZoneRegister(new NormalizedZoneRegistration(4, packet.ProtocolVersion, packet.ServerSecret,
                packet.ZoneName, packet.ZoneId, packet.ZoneManagerId, packet.ZoneGeneration, packet.BootLifecycleId,
                packet.IsAdventureMode, packet.CoordinateProtocolVersion, packet.OriginX, packet.OriginY, packet.OriginZ), peer);

        private static bool IsCanonicalBootLifecycleId(string? value) =>
            Guid.TryParseExact(value, "N", out Guid parsed) && parsed != Guid.Empty && parsed.ToString("N") == value;

        private static void OnZoneRegister(NormalizedZoneRegistration packet, NetPeer peer)
        {
            // ゾーン登録はゾーン用ソケットでしか受け付けない（docs/system-gap-analysis.md 3.1）。
            // クライアント用ポートへ届いた登録要求は、シークレットを知っていても通さない。
            if (!ZonePeers.Contains(peer))
            {
                Console.WriteLine($"[WARN] Rejected zone registration on the client port from {peer.Address}.");
                peer.Disconnect();
                return;
            }

            if (!_security.MatchesServerSecret(packet.ServerSecret))
            {
                // 不正なゾーン登録は否認応答だけで済ませず接続を切る。
                // 同一 UDP ポートでクライアントとゾーンを受けているため、
                // 秘密を総当たりする接続を居座らせない（docs/system-gap-analysis.md 3.1）。
                Console.WriteLine($"[WARN] Rejected zone registration from {peer.Address}: invalid server secret.");
                SendControl(peer, new ZoneRegisterAckPacket
                {
                    ZoneId   = packet.ZoneId,
                    Accepted = false,
                    Reason   = "Invalid server secret."
                });
                peer.Disconnect();
                return;
            }

            if (packet.ProtocolVersion != packet.WireVersion)
            {
                SendControl(peer, new ZoneRegisterAckPacket
                {
                    ZoneId = packet.ZoneId,
                    Accepted = false,
                    Reason = $"ZoneRegister{packet.WireVersion} protocol version is invalid."
                });
                peer.Disconnect();
                return;
            }

            if (packet.WireVersion >= 3 && !IsCanonicalBootLifecycleId(packet.BootLifecycleId))
            {
                SendControl(peer, new ZoneRegisterAckPacket
                {
                    ZoneId = packet.ZoneId,
                    Accepted = false,
                    Reason = $"ZoneRegister{packet.WireVersion} requires a canonical boot lifecycle id."
                });
                peer.Disconnect();
                return;
            }

            ZoneCoordinateFrame coordinateFrame = default;
            if (packet.WireVersion == 4 &&
                !ZoneCoordinateFrame.TryCreate(packet.CoordinateProtocolVersion, packet.OriginX, packet.OriginY,
                    packet.OriginZ, out coordinateFrame))
            {
                Console.WriteLine($"[WARN] Rejected zone registration with an invalid coordinate frame: zone={packet.ZoneId}, name={packet.ZoneName}.");
                SendControl(peer, new ZoneRegisterAckPacket { ZoneId = packet.ZoneId, Accepted = false, Reason = "Invalid coordinate frame." });
                peer.Disconnect();
                return;
            }

            // 同じ論理 zone 名の同時登録で原点を替えると、既存 session の local 座標を別 world として
            // 解釈してしまう。登録済みの現行 tuple と一致する場合だけ受け付ける。
            if (!string.IsNullOrWhiteSpace(packet.ZoneName) && ZonesByName.TryGetValue(packet.ZoneName, out ZoneConnection? logicalZone) &&
                IsCurrentZoneRegistration(logicalZone) && logicalZone.CoordinateFrame != coordinateFrame)
            {
                Console.WriteLine($"[WARN] Rejected zone registration with a conflicting coordinate origin: zone={packet.ZoneId}, name={packet.ZoneName}.");
                SendControl(peer, new ZoneRegisterAckPacket { ZoneId = packet.ZoneId, Accepted = false, Reason = "Coordinate origin conflicts with logical zone." });
                peer.Disconnect();
                return;
            }

            bool remoteAdmission = _security.ProgressMode == GatewayProgressMode.Remote;
            if (remoteAdmission && packet.ZoneGeneration <= 0)
            {
                SendControl(peer, new ZoneRegisterAckPacket { ZoneId = packet.ZoneId, Accepted = false, Reason = "Zone generation is required." });
                peer.Disconnect();
                return;
            }
            if (remoteAdmission && !IsCanonicalBootLifecycleId(packet.BootLifecycleId))
            {
                SendControl(peer, new ZoneRegisterAckPacket { ZoneId = packet.ZoneId, Accepted = false, Reason = "Boot lifecycle identity is required." });
                peer.Disconnect();
                return;
            }

            if (GhostTopology is not null && !GhostTopology.RegisterZone(packet.ZoneId, packet.ZoneManagerId, packet.ZoneName, DateTime.UtcNow,
                    remoteAdmission ? packet.ZoneGeneration : null))
            {
                Console.WriteLine($"[WARN] Rejected zone registration with an unverified authority tuple: zone={packet.ZoneId}, zoneManagerId={packet.ZoneManagerId}");
                SendControl(peer, new ZoneRegisterAckPacket
                {
                    ZoneId = packet.ZoneId,
                    Accepted = false,
                    Reason = "Zone authority could not be verified."
                });
                peer.Disconnect();
                return;
            }

            var zone = new ZoneConnection
            {
                ZoneId        = packet.ZoneId,
                ZoneManagerId = packet.ZoneManagerId,
                ZoneGeneration = packet.ZoneGeneration,
                ZoneName      = packet.ZoneName,
                IsAdventureMode = packet.IsAdventureMode || AdventureZoneNaming.IsAdventureZone(packet.ZoneName),
                BootLifecycleId = packet.BootLifecycleId,
                CoordinateFrame = coordinateFrame,
                Peer          = peer,
                ConnectionAttempt = Interlocked.Increment(ref _nextZoneConnectionAttempt),
                RegistrationReference = Guid.NewGuid(),
                HostGeneration = Volatile.Read(ref _activeHostGeneration),
            };

            // Invalidate every registration this replacement can supersede before publishing its maps.
            if (ZonesById.TryGetValue(packet.ZoneId, out ZoneConnection? oldById))
            {
                InvalidateZoneEventCapability(oldById.Peer);
                Volatile.Write(ref oldById.RegistrationIsCurrent, 0);
            }
            if (ZonesByManagerId.TryGetValue(packet.ZoneManagerId, out ZoneConnection? oldByManager))
            {
                InvalidateZoneEventCapability(oldByManager.Peer);
                Volatile.Write(ref oldByManager.RegistrationIsCurrent, 0);
            }
            if (ZonesByPeer.TryGetValue(peer, out ZoneConnection? oldByPeer))
            {
                InvalidateZoneEventCapability(oldByPeer.Peer);
                Volatile.Write(ref oldByPeer.RegistrationIsCurrent, 0);
            }
            ZonesById[packet.ZoneId]                              = zone;
            if (!string.IsNullOrWhiteSpace(packet.ZoneName))
                ZonesByName[packet.ZoneName] = zone;
            if (!string.IsNullOrWhiteSpace(packet.ZoneManagerId))
                ZonesByManagerId[packet.ZoneManagerId] = zone;
            ZonesByPeer[peer]                                         = zone;
            ZoneIdsByPeer[peer]                                   = packet.ZoneId;
            ZonesByAddress[(peer.Address.ToString(), peer.Port)] = zone;
            OutboundZonePeers.Remove(peer);
            OutboundZoneHelloSent.Remove(peer);
            PendingZonesByAddress.Remove((peer.Address.ToString(), peer.Port));
            PendingGatherRecoveryControlZones.Remove(peer);
            Volatile.Write(ref zone.RegistrationIsCurrent, 1);

            if (_security.ProgressMode == GatewayProgressMode.Remote && !TryActivateZoneEventCapability(peer))
            {
                PendingZoneEventCapabilityActivations[peer] = DateTime.UtcNow + ZoneEventCapabilityActivationTimeout;
                Console.WriteLine($"Zone event capability awaiting MTU negotiation: {peer.Address}:{peer.Port}, mtu={peer.Mtu}.");
            }

            SendControl(peer, new ZoneRegisterAckPacket
            {
                ZoneId   = packet.ZoneId,
                Accepted = true
            });
            RequestRemoteInitialCleanupAckRetryForZone(zone);
            _zoneEventRuntime?.NotifyCurrentRegistration(zone.ZoneManagerId, zone.ZoneName, zone.ZoneGeneration, DateTime.UtcNow);
            RecoverFrozenRemoteSourcesOnGenerationChange(zone);
            _normalReplacements?.NotifyAuthority(NormalReplacementAuthority(zone));
            _freshAuthPlacementDrains?.NotifyAuthority(NormalReplacementAuthority(zone));
            NotifyRemoteTransferAuthority(zone);
            _gatherPermitRecovery?.NotifyAuthority(zone);
            PumpRemoteInitialCleanupTombstones();

            Console.WriteLine($"Zone registered: zone={zone.ZoneId}, name={zone.ZoneName}, zoneManagerId={zone.ZoneManagerId}, generation={zone.ZoneGeneration}, bootLifecycleId={zone.BootLifecycleId}, addr={peer.Address}:{peer.Port}");
            // このゾーンへの接続を待っていたセッションをすべて確定する
            if (PendingHandoffs.Remove(peer, out var pendingList))
            {
                foreach (var pending in pendingList)
                {
                    if (!TryAcceptPendingAdminTopologyTransfer(pending, zone))
                        continue;
                    if (!IsPendingJoinCurrent(pending))
                    {
                        // topology 経由はまだ pending map に残しているため、ここで必ず解放する。
                        CompletePendingAdminTopologyTransfer(pending, false, "StaleTarget", "The transfer source changed before the target registered.");
                        continue;
                    }
                    if (pending.IsInitialJoin)
                        CompleteResolvedZone(pending, zone);
                    else if (pending.IsPrewarm)
                        CompletePrewarm(pending, zone);
                    else
                        CompleteHandoff(pending, zone);
                    CompletePendingAdminTopologyTransfer(pending, true, message: "TransferStarted");
                }
            }

            // このゾーンへの接続を待っていた NPC 転送をすべて中継する
            if (PendingNpcRelays.Remove(peer, out var pendingNpcList))
            {
                foreach (var pendingNpc in pendingNpcList)
                {
                    if (!TryTranslateNpc(pendingNpc.Packet, pendingNpc.SourceFrame, zone, out NpcTransferPacket translated))
                        continue;
                    SendControl(zone.Peer, translated);
                    Console.WriteLine($"NpcTransfer: relayed (deferred) targetZone={zone.ZoneId}/{zone.ZoneName}, entityType={translated.EntityType}, pos=({translated.SpawnX:F2},{translated.SpawnY:F2},{translated.SpawnZ:F2})");
                }
            }
        }

        internal static bool HasFinitePlayerTransferState(ZoneTransferRequestPacket? packet) =>
            packet is not null && HasFinitePlayerTransferState(packet.SpawnX, packet.SpawnY, packet.SpawnZ,
                packet.VelocityX, packet.VelocityY, packet.VelocityZ);

        internal static bool HasFinitePlayerTransferState(float spawnX, float spawnY, float spawnZ,
            float velocityX, float velocityY, float velocityZ) =>
            float.IsFinite(spawnX) && float.IsFinite(spawnY) && float.IsFinite(spawnZ) &&
            float.IsFinite(velocityX) && float.IsFinite(velocityY) && float.IsFinite(velocityZ);

        internal static bool HasFiniteNpcTransferState(NpcTransferPacket? packet) =>
            packet is not null && HasFinitePlayerTransferState(packet.SpawnX, packet.SpawnY, packet.SpawnZ,
                packet.VelocityX, packet.VelocityY, packet.VelocityZ) && float.IsFinite(packet.RemainingLifetimeSec);

        internal static bool HasFiniteGhostState(EntityGhostUpdatePacket? packet) =>
            packet is not null && HasFinitePlayerTransferState(packet.X, packet.Y, packet.Z,
                packet.VelocityX, packet.VelocityY, packet.VelocityZ);

        /// <summary>
        /// ゾーンサーバーからのゾーン転送要求を処理します。
        /// 移動先の選択は ZoneManager に委譲します。
        /// </summary>
        private static void OnZoneTransferRequest(ZoneTransferRequestPacket packet, NetPeer peer)
        {
            if (!ZoneIdsByPeer.TryGetValue(peer, out var sourceZoneId) ||
                !ZonesByPeer.TryGetValue(peer, out ZoneConnection? sourceZone))
            {
                Console.WriteLine($"ZoneTransfer: ignored request from unregistered zone peer={peer}");
                return;
            }

            if (!Sessions.TryGetSession(packet.SessionId, out var session))
            {
                Console.WriteLine($"ZoneTransfer: unknown session={packet.SessionId}, sourceZone={sourceZoneId}, target={packet.TargetZoneName}");
                return;
            }

            if (IsNormalDisconnectPending(session)) return;
            Console.WriteLine($"ZoneTransfer: request session={packet.SessionId}, sourceZone={sourceZoneId}/{session.CurrentZoneName}, target={packet.TargetZoneName}, prewarm={packet.IsPrewarm}, pos=({packet.SpawnX:F2},{packet.SpawnY:F2},{packet.SpawnZ:F2})");

            // 現在の権威ゾーン以外（古いゾーン、プレウォーム先）からの要求は受け付けない。
            if (session.ZonePeer != peer)
            {
                Console.WriteLine($"ZoneTransfer: ignored request from non-authoritative zone session={packet.SessionId}, sourceZone={sourceZoneId}, currentZone={session.CurrentZoneId}");
                return;
            }

            if (!HasFinitePlayerTransferState(packet))
            {
                Console.WriteLine($"ZoneTransfer: ignored non-finite state session={packet.SessionId}, sourceZone={sourceZoneId}");
                return;
            }

            if (!packet.IsPrewarm && !string.IsNullOrWhiteSpace(packet.TargetZoneName) &&
                !ZoneAdjacency.IsNamedStarterTownTransferAllowed(sourceZone.ZoneName, packet.TargetZoneName))
            {
                Console.WriteLine($"ZoneTransfer: ignored non-adjacent StarterTown target session={packet.SessionId}, sourceZone={sourceZone.ZoneName}, target={packet.TargetZoneName}");
                return;
            }

            if (!packet.IsPrewarm && session.IsTransferPending)
            {
                if (TryDeferRemoteTransferIntent(session,peer,packet))
                    Console.WriteLine($"ZoneTransfer: deferred next request until source retirement completes; sourceZone={session.CurrentZoneId}");
                else
                    Console.WriteLine($"ZoneTransfer: ignored duplicate request for session={packet.SessionId}");
                return;
            }

            if (!packet.IsPrewarm)
            {
                session.IsTransferPending = true;
                session.TransferStartTimeTicks = Stopwatch.GetTimestamp();
            }

            if (!packet.IsPrewarm &&
                session.PrewarmZonePeer != null &&
                (string.IsNullOrWhiteSpace(packet.TargetZoneName) ||
                 string.Equals(packet.TargetZoneName, session.PrewarmZoneName, StringComparison.Ordinal)) &&
                ZonesByPeer.TryGetValue(session.PrewarmZonePeer, out var prewarmedZone))
            {
                CompleteHandoff(
                    CapturePendingJoinFence(new PendingJoin(
                        session,
                        IsInitialJoin: false,
                        packet.SpawnX,
                        packet.SpawnY,
                        packet.SpawnZ,
                        packet.VelocityX,
                        packet.VelocityY,
                        packet.VelocityZ,
                        SourceFrame: sourceZone.CoordinateFrame)),
                    prewarmedZone);
                // prewarm 再利用では GetZone を呼ばないため、ZoneManager の予約が残る。
                // fire-and-forget で取り消す。
                _ = ReleaseZoneReservationAsync(session);
                return;
            }

            string? preferredZoneName = string.IsNullOrWhiteSpace(packet.TargetZoneName) ? null : packet.TargetZoneName;
            string? excludedZoneName = preferredZoneName == null ? session.CurrentZoneName : null;

            var pending = new PendingJoin(
                session,
                IsInitialJoin: false,
                packet.SpawnX,
                packet.SpawnY,
                packet.SpawnZ,
                packet.VelocityX,
                packet.VelocityY,
                packet.VelocityZ,
                packet.IsPrewarm,
                SourceFrame: sourceZone.CoordinateFrame);

            StartZoneQuery(pending, peer, preferredZoneName, excludedZoneName);
        }

        /// <summary>
        /// 登録済みゾーンから受信した NPC 状態を、指定された接続済みゾーンへ転送します。
        /// </summary>
        /// <param name="packet">引き継ぐ NPC の状態。</param>
        /// <param name="peer">送信元ゾーンの peer。</param>
        private static void OnNpcTransfer(NpcTransferPacket packet, NetPeer peer)
        {
            if (!ZonesByPeer.TryGetValue(peer, out var sourceZone))
            {
                Console.WriteLine($"NpcTransfer: ignored request from unregistered zone peer={peer}");
                return;
            }

            if (!HasFiniteNpcTransferState(packet))
            {
                Console.WriteLine($"NpcTransfer: ignored non-finite state sourceZone={sourceZone.ZoneId}/{sourceZone.ZoneName}, entityType={packet.EntityType}");
                return;
            }

            if (string.IsNullOrWhiteSpace(packet.TargetZoneName))
            {
                Console.WriteLine($"NpcTransfer: empty target zone name; dropping entity sourceZone={sourceZone.ZoneId}/{sourceZone.ZoneName}, entityType={packet.EntityType}");
                return;
            }

            if (ZonesByName.TryGetValue(packet.TargetZoneName, out var targetZone))
            {
                if (!TryTranslateNpc(packet, sourceZone.CoordinateFrame, targetZone, out NpcTransferPacket translated))
                    return;
                SendControl(targetZone.Peer, translated);
                Console.WriteLine($"NpcTransfer: relayed sourceZone={sourceZone.ZoneId}/{sourceZone.ZoneName}, targetZone={targetZone.ZoneId}/{targetZone.ZoneName}, entityType={translated.EntityType}, pos=({translated.SpawnX:F2},{translated.SpawnY:F2},{translated.SpawnZ:F2})");
                return;
            }

            // このゾーン名への接続が一度も確立していない（=このゾーンへ最初に渡ろうとしたのがこの NPC だった）。
            // GetZone で ip:port を解決し、アウトバウンド接続を確立してから接続完了（OnZoneRegister）時に
            // まとめて中継する。ここは以前 同期 GetZone でメインループを止めていた経路で、
            // プレイヤーの初回参加と同じ非同期経路へ寄せてある。応答は ProcessCompletedNpcZoneQueries が
            // メインスレッドで受け取る。ZoneManager の予約は 15 秒 TTL で自然解消するため、
            // ダミー sessionId での問い合わせがゾーンの実効人数を歪め続けることはない。
            // SubscribeReusable の packet は次回受信で再利用されるため、非同期問い合わせへは必ず独立コピーを渡す。
            _ = QueryNpcZoneAsync(CopyNpcTransfer(packet), sourceZone.ZoneId, sourceZone.ZoneName, sourceZone.CoordinateFrame);
        }

        /// <summary>
        /// NPC の転送先ゾーンを ZoneManager へ問い合わせ、結果をメインスレッドの処理待ちへ積みます。
        /// </summary>
        /// <param name="packet">中継する NPC 転送パケット。</param>
        /// <param name="sourceZoneId">送信元ゾーンの ID（ログ用）。</param>
        /// <param name="sourceZoneName">送信元ゾーンの名前（ログ用）。</param>
        /// <returns>非同期処理を表すタスク。</returns>
        private static async Task QueryNpcZoneAsync(NpcTransferPacket packet, int sourceZoneId, string sourceZoneName, ZoneCoordinateFrame sourceFrame)
        {
            long startTimestamp = Stopwatch.GetTimestamp();
            try
            {
                var reply = await _zoneManagerClient.GetZoneAsync(
                    new GetZoneRequest
                    {
                        PreferredZoneName = packet.TargetZoneName,
                        ExcludedZoneName = string.Empty
                    },
                    new Grpc.Core.Metadata { { "session-id", string.Empty } },
                    DateTime.UtcNow + ZoneQueryDeadline).ConfigureAwait(false);
                CompletedNpcZoneQueries.Enqueue(new NpcZoneQueryResult(
                    packet, sourceZoneId, sourceZoneName, sourceFrame, reply.Found ? reply.Zone : null, null));
            }
            catch (Exception ex)
            {
                CompletedNpcZoneQueries.Enqueue(new NpcZoneQueryResult(
                    packet, sourceZoneId, sourceZoneName, sourceFrame, null, ex.Message));
            }
            finally
            {
                GatewayMetrics.AsyncZoneManagerGetZoneDuration.Observe(ElapsedSeconds(startTimestamp, Stopwatch.GetTimestamp()));
            }
        }

        /// <summary>
        /// 解決済みの NPC 転送先を処理します。メインスレッドからのみ呼ぶこと
        /// （<see cref="ZonesByName"/> 等の辞書を触るため）。
        /// </summary>
        private static void ProcessCompletedNpcZoneQueries()
        {
            while (CompletedNpcZoneQueries.TryDequeue(out var result))
            {
                NpcTransferPacket packet = result.Packet;

                // 問い合わせの間に別経路（プレイヤー転送等）で接続済みになっていることがある。
                if (ZonesByName.TryGetValue(packet.TargetZoneName, out var namedZone))
                {
                    if (TryTranslateNpc(packet, result.SourceFrame, namedZone, out NpcTransferPacket translated))
                    {
                        SendControl(namedZone.Peer, translated);
                        Console.WriteLine($"NpcTransfer: relayed sourceZone={result.SourceZoneId}/{result.SourceZoneName}, targetZone={namedZone.ZoneId}/{namedZone.ZoneName}, entityType={translated.EntityType}, pos=({translated.SpawnX:F2},{translated.SpawnY:F2},{translated.SpawnZ:F2})");
                    }
                    continue;
                }

                if (result.ZoneInfo == null)
                {
                    string reason = result.Error ?? "not found";
                    Console.WriteLine($"NpcTransfer: target zone was not found; dropping entity sourceZone={result.SourceZoneId}/{result.SourceZoneName}, target={packet.TargetZoneName}, entityType={packet.EntityType}: {reason}");
                    continue;
                }

                if (ZonesByAddress.TryGetValue((result.ZoneInfo.Ip, result.ZoneInfo.Port), out var resolvedZone))
                {
                    // 次回以降のために名前引きも埋めておく。
                    ZonesByName[packet.TargetZoneName] = resolvedZone;
                    if (TryTranslateNpc(packet, result.SourceFrame, resolvedZone, out NpcTransferPacket translated))
                    {
                        SendControl(resolvedZone.Peer, translated);
                        Console.WriteLine($"NpcTransfer: relayed sourceZone={result.SourceZoneId}/{result.SourceZoneName}, targetZone={resolvedZone.ZoneId}/{resolvedZone.ZoneName}, entityType={translated.EntityType}, pos=({translated.SpawnX:F2},{translated.SpawnY:F2},{translated.SpawnZ:F2})");
                    }
                    continue;
                }

                if (!EnsureZoneConnectionForNpc(result.ZoneInfo.Ip, result.ZoneInfo.Port, packet, result.SourceFrame))
                    Console.WriteLine($"NpcTransfer: failed to connect to target zone; dropping entity sourceZone={result.SourceZoneId}/{result.SourceZoneName}, target={packet.TargetZoneName}, entityType={packet.EntityType}");
            }
        }

        /// <summary>
        /// 登録済みゾーンから受信したゴースト状態更新を、送信元以外の全ゾーンへ中継します。
        /// <summary>
        /// 登録済みゾーンから受信したゴースト更新パケットを、隣接ゾーンへ中継します（#28 対応）。
        /// </summary>
        private static void OnEntityGhostUpdate(EntityGhostUpdatePacket packet, NetPeer peer)
        {
            if (!ZonesByPeer.TryGetValue(peer, out ZoneConnection? sourceZone) || !HasFiniteGhostState(packet))
                return;
            if (GhostTopology is null)
            {
                RelayGhostUpdateToAdjacentZones(packet, sourceZone);
                return;
            }
            // 受信バッチ処理中に Redis 往復を直列で待たない。発行は DrainGhostTopology の flush で行う。
            GhostTopology.QueueUpdate(packet, sourceZone.ZoneId, sourceZone.ZoneManagerId, sourceZone.CoordinateFrame);
        }

        /// <summary>
        /// 登録済みゾーンから受信したゴースト破棄通知を、隣接ゾーンへ中継します（#28 対応）。
        /// </summary>
        private static void OnEntityGhostRemove(EntityGhostRemovePacket packet, NetPeer peer)
        {
            if (GhostTopology is null)
            {
                RelayGhostToAdjacentZones(packet, peer);
                return;
            }
            if (!ZonesByPeer.TryGetValue(peer, out ZoneConnection? sourceZone))
                return;
            DateTime nowUtc = DateTime.UtcNow;
            GhostTopology.PublishRemove(packet, sourceZone.ZoneId, sourceZone.ZoneManagerId,
                GhostTopology.GetAdjacentZoneIds(sourceZone.ZoneId, nowUtc), nowUtc);
        }

        /// <summary>
        /// 送信元ゾーンのゴーストパケットを、ワールド境界が隣接している（または未指定の）ゾーンへ中継します。
        /// </summary>
        private static void RelayGhostToAdjacentZones<T>(T packet, NetPeer fromPeer) where T : class, new()
        {
            if (!ZonesByPeer.TryGetValue(fromPeer, out ZoneConnection? sourceZone))
                return;
            foreach (ZoneConnection zone in ZonesById.Values)
            {
                if (zone.Peer != fromPeer && ZoneAdjacency.IsAdjacentOrUnspecified(sourceZone.ZoneName, zone.ZoneName))
                    SendControl(zone.Peer, packet);
            }
        }

        /// <summary>direct topology でも source registration の原点だけを信頼して target local へ射影します。</summary>
        private static void RelayGhostUpdateToAdjacentZones(EntityGhostUpdatePacket packet, ZoneConnection sourceZone)
        {
            foreach (ZoneConnection targetZone in ZonesById.Values)
            {
                if (targetZone.Peer == sourceZone.Peer || !ZoneAdjacency.IsAdjacentOrUnspecified(sourceZone.ZoneName, targetZone.ZoneName) ||
                    !TryTranslateGhost(packet, sourceZone.CoordinateFrame, targetZone, out EntityGhostUpdatePacket translated))
                    continue;
                SendControl(targetZone.Peer, translated);
            }
        }

        private static void DrainGhostTopology()
        {
            if (GhostTopology is null)
                return;
            DateTime nowUtc = DateTime.UtcNow;
            GhostTopology.FlushPendingUpdates(nowUtc, GhostUpdateFlushBudget);
            if (nowUtc < _nextGhostTopologyUtc)
                return;
            _nextGhostTopologyUtc = nowUtc + GhostTopologyInterval;
            GhostTopology.Tick(nowUtc, DeliverGhostBatch, _ => true);
        }

        private static void RefreshGhostRuntimeTopology()
        {
            if (GhostTopology is null)
                return;
            DateTime nowUtc = DateTime.UtcNow;
            if (_ghostTopologyRefreshTask is not null)
            {
                if (!_ghostTopologyRefreshTask.IsCompleted)
                    return;
                try
                {
                    RuntimeZoneTopologyReply reply = _ghostTopologyRefreshTask.GetAwaiter().GetResult();
                    var entries = reply.Zones.Select(zone => new GhostRuntimeZoneTopologyEntry(
                        new GhostZoneEpoch(zone.RuntimeZoneId, zone.ManagerZoneId, zone.Generation),
                        zone.ZoneName, zone.Ip, zone.Port,
                        DateTimeOffset.FromUnixTimeMilliseconds(zone.ExpiresUnixTimeMs).UtcDateTime)).ToArray();
                    if (!GhostTopology.ReplaceGlobalTopology(entries, nowUtc))
                        throw new InvalidOperationException("ZoneManager returned an invalid runtime topology snapshot.");
                    _nextGhostTopologyRefreshUtc = nowUtc + GhostTopologyRefreshInterval;
                }
                catch (Exception ex)
                {
                    string status = ex is Grpc.Core.RpcException rpc ? $" ({rpc.StatusCode})" : string.Empty;
                    Console.WriteLine($"[WARN] Runtime zone topology refresh failed closed: {ex.GetType().Name}{status}");
                    _nextGhostTopologyRefreshUtc = nowUtc + TimeSpan.FromMilliseconds(500);
                }
                finally
                {
                    _ghostTopologyRefreshTask = null;
                }
            }
            if (_ghostTopologyRefreshTask is null && nowUtc >= _nextGhostTopologyRefreshUtc)
            {
                try
                {
                    // This RPC shares ZoneManager's serialized routing path with GetZone.  Its deadline
                    // must therefore match the placement query budget; a shorter periodic deadline turns
                    // normal warm-up latency into a retry storm that can evict an in-flight transfer.
                    _ghostTopologyRefreshTask = _zoneManagerClient.GetRuntimeZoneTopologyAsync(
                        new RuntimeZoneTopologyRequest(), nowUtc + ZoneQueryDeadline);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[WARN] Runtime zone topology query failed closed: {ex.GetType().Name}");
                    _nextGhostTopologyRefreshUtc = nowUtc + TimeSpan.FromMilliseconds(500);
                }
            }
        }

        private static bool DeliverGhostBatch(int targetZoneId, IReadOnlyList<GhostBusEnvelope> envelopes)
        {
            if (!ZonesById.TryGetValue(targetZoneId, out ZoneConnection? targetZone))
                return false;
            try
            {
                foreach (GhostBusEnvelope envelope in envelopes)
                {
                    if (envelope.TargetZoneId != targetZoneId || GhostTopology is null ||
                        !GhostTopology.IsCurrentLocalTarget(envelope, DateTime.UtcNow)) return false;
                    if (envelope.Kind == GhostEnvelopeKind.Update)
                    {
                        EntityGhostUpdatePacket? packet = JsonSerializer.Deserialize<EntityGhostUpdatePacket>(envelope.Payload);
                        if (packet is null || !MatchesEnvelope(packet, envelope) ||
                            !TryTranslateGhostFromPacket(packet, targetZone, out EntityGhostUpdatePacket translated) ||
                            !SendControl(targetZone.Peer, translated)) return false;
                    }
                    else if (envelope.Kind == GhostEnvelopeKind.Remove)
                    {
                        EntityGhostRemovePacket? packet = JsonSerializer.Deserialize<EntityGhostRemovePacket>(envelope.Payload);
                        if (packet is null || !MatchesEnvelope(packet, envelope) || !SendControl(targetZone.Peer, packet)) return false;
                    }
                    else return false;
                }
                return true;
            }
            catch (JsonException) { return false; }
        }

        private static bool MatchesEnvelope(EntityGhostUpdatePacket packet, GhostBusEnvelope envelope) =>
            packet.SourceZoneId == envelope.SourceZoneId && packet.SourceZoneManagerId == envelope.SourceZoneManagerId &&
            packet.SourceZoneGeneration == envelope.SourceZoneGeneration && packet.StreamGeneration == envelope.StreamGeneration &&
            packet.StreamSequence == envelope.StreamSequence;
        private static bool MatchesEnvelope(EntityGhostRemovePacket packet, GhostBusEnvelope envelope) =>
            packet.SourceZoneId == envelope.SourceZoneId && packet.SourceZoneManagerId == envelope.SourceZoneManagerId &&
            packet.SourceZoneGeneration == envelope.SourceZoneGeneration && packet.StreamGeneration == envelope.StreamGeneration &&
            packet.StreamSequence == envelope.StreamSequence;

        private static bool TryTranslateGhostFromPacket(EntityGhostUpdatePacket packet, ZoneConnection target,
            out EntityGhostUpdatePacket translated)
        {
            translated = null!;
            return ZoneCoordinateFrame.TryCreate(packet.CoordinateProtocolVersion, packet.OriginX, packet.OriginY, packet.OriginZ,
                       out ZoneCoordinateFrame source) &&
                   TryTranslateGhost(packet, source, target, out translated);
        }

        private static bool TryTranslateGhost(EntityGhostUpdatePacket source, ZoneCoordinateFrame sourceFrame,
            ZoneConnection target, out EntityGhostUpdatePacket translated)
        {
            if (!HasFiniteGhostState(source))
            {
                translated = null!;
                return false;
            }
            translated = new EntityGhostUpdatePacket
            {
                CoordinateProtocolVersion = ZoneCoordinateFrame.CurrentProtocolVersion,
                OriginX = target.CoordinateFrame.OriginX, OriginY = target.CoordinateFrame.OriginY, OriginZ = target.CoordinateFrame.OriginZ,
                SourceZoneId = source.SourceZoneId, SourceZoneManagerId = source.SourceZoneManagerId, SourceZoneGeneration = source.SourceZoneGeneration,
                StreamGeneration = source.StreamGeneration, StreamSequence = source.StreamSequence, EntityId = source.EntityId,
                SnapshotSequence = source.SnapshotSequence, SessionId = source.SessionId, EntityType = source.EntityType,
                VelocityX = source.VelocityX, VelocityY = source.VelocityY, VelocityZ = source.VelocityZ,
            };
            if (!sourceFrame.TryTranslateTo(target.CoordinateFrame, source.X, source.Y, source.Z,
                    out float x, out float y, out float z))
                return false;
            translated.X = x;
            translated.Y = y;
            translated.Z = z;
            return true;
        }

        private static void CompleteResolvedZone(PendingJoin pending, ZoneConnection zone)
        {
            if (!IsPendingJoinCurrent(pending))
                return;

            // 初回参加は転送ではなくセッションの確定なので CompleteHandoff では処理できない
            // （あちらは既に別ゾーンにいることを前提にしている）。接続待ち経路（OnZoneRegister）
            // と同じ分岐をここでも行う。
            if (pending.IsInitialJoin)
            {
                if (pending.Session.RemoteProgressConsumer is not null) FinalizeRemoteJoin(pending.Session, zone);
                else FinalizeJoin(pending.Session, zone);
            }
            else if (pending.IsPrewarm)
                CompletePrewarm(pending, zone);
            else
                CompleteHandoff(pending, zone);
        }

        private static void ContinueWithZoneInfo(PendingJoin pending, ZoneInfo zoneInfo)
        {
            if (pending.IsRecovery)
                pending.Session.RecoveryAttemptZoneManagerId = zoneInfo.ZoneId;

            var key = (zoneInfo.Ip, zoneInfo.Port);
            ZoneConnection? nextZone = null;
            if (ZonesByManagerId.TryGetValue(zoneInfo.ZoneId, out ZoneConnection? byManager) && IsCurrentZoneRegistration(byManager))
                nextZone = byManager;
            else if (ZonesByAddress.TryGetValue(key, out ZoneConnection? byAddress) && IsCurrentZoneRegistration(byAddress))
                nextZone = byAddress;
            if (nextZone is not null)
            {
                CompleteResolvedZone(pending, nextZone);
            }
            else
            {
                // 未接続ゾーン → アウトバウンド接続（Approach C）。接続完了後に CompleteHandoff される
                if (EnsureZoneConnection(zoneInfo.Ip, zoneInfo.Port, pending))
                    Console.WriteLine($"ZoneTransfer: session={pending.Session.SessionId} pending zone connect target={zoneInfo.ZoneName} {zoneInfo.Ip}:{zoneInfo.Port}");
                else
                {
                    // 初回参加はクライアントがまだ何の応答も受け取っていない。
                    // 黙って落とすとタイムアウトまで待たせることになるので理由を返す。
                    //
                    // ただしその前に 1 度だけ別のゾーンを試す。ZoneManager の registry は
                    // TTL（15 秒）が切れるまで停止したゾーンを候補に残すため、生きたゾーンが
                    // 他にあるのに死んだゾーンを渡されることがある。1 回目の失敗で客を切ると、
                    // ゾーンを入れ替えた直後の 15 秒間ログインできない。
                    if (pending.IsInitialJoin)
                    {
                        if (TryRetryInitialJoinOnAnotherZone(pending, zoneInfo))
                            return;

                        RejectSession(pending.Session, "Failed to connect to zone.");
                    }
                    else if (pending.IsRecovery)
                        ScheduleRecoveryRetry(pending.Session, pending.Session.RecoveryAttemptZoneManagerId);
                    else if (!pending.IsPrewarm)
                    {
                        // 進行中だった転送がここで終わる。success / timeout だけ数えて
                        // 失敗を数えないと、成功率が実態より高く見える。
                        pending.Session.IsTransferPending = false;
                        GatewayMetrics.ZoneTransfersError.Inc();
                    }

                    Console.WriteLine($"ZoneTransfer: failed to connect to {zoneInfo.Ip}:{zoneInfo.Port}");
                }
            }
        }

        /// <summary>
        /// 初回参加で接続できなかったゾーンを除外して、もう一度だけ問い合わせます。
        /// 何度も繰り返すと死んだゾーンを渡され続けて参加が終わらないので、除外リストが
        /// 空のとき（＝まだ 1 度も再試行していないとき）だけ実行します。
        /// </summary>
        /// <param name="pending">対象の参加待ち。</param>
        /// <param name="failedZone">接続できなかったゾーン。</param>
        /// <returns>再問い合わせを開始した場合は <c>true</c>。</returns>
        private static bool TryRetryInitialJoinOnAnotherZone(PendingJoin pending, ZoneInfo failedZone)
        {
            if (pending.FailedZoneManagerIds is { Count: > 0 })
                return false;

            if (string.IsNullOrWhiteSpace(failedZone.ZoneId))
                return false;

            string[] excluded = [failedZone.ZoneId];
            Console.WriteLine(
                $"ZoneJoin: retrying session={pending.Session.SessionId} without zone={failedZone.ZoneId} "
                + $"({failedZone.ZoneName})");

            StartZoneQuery(
                pending with { FailedZoneManagerIds = excluded },
                sourceZonePeer: null,
                preferredZoneName: null,
                excludedZoneName: null,
                excludedZoneManagerIds: excluded);
            return true;
        }

        private static void StartZoneQuery(
            PendingJoin pending,
            NetPeer? sourceZonePeer,
            string? preferredZoneName,
            string? excludedZoneName,
            IEnumerable<string>? excludedZoneManagerIds = null)
        {
            pending = CapturePendingJoinFence(pending);
            string sessionId = pending.Session.SessionId;
            int version = checked(pending.Session.LastZoneQueryVersion + 1);
            pending.Session.LastZoneQueryVersion = version;
            var fence = new ZoneQueryFence(pending.Session.OwnershipFencingToken, version);
            PendingZoneQueryVersions[sessionId] = fence;

            var request = new GetZoneRequest
            {
                PreferredZoneName = preferredZoneName ?? string.Empty,
                ExcludedZoneName = excludedZoneName ?? string.Empty
            };

            _ = QueryZoneAsync(pending, sourceZonePeer, fence, request, excludedZoneManagerIds);
        }

        private static async Task QueryZoneAsync(
            PendingJoin pending,
            NetPeer? sourceZonePeer,
            ZoneQueryFence fence,
            GetZoneRequest request,
            IEnumerable<string>? excludedZoneManagerIds)
        {
            long startTimestamp = Stopwatch.GetTimestamp();
            try
            {
                var headers = new Grpc.Core.Metadata
                {
                    { "session-id", pending.Session.SessionId },
                    { "ownership-fencing-token", fence.OwnerFencingToken.ToString(CultureInfo.InvariantCulture) },
                    { "zone-query-version", fence.QueryVersion.ToString(CultureInfo.InvariantCulture) }
                };
                if (excludedZoneManagerIds != null)
                {
                    foreach (string zoneManagerId in excludedZoneManagerIds)
                        headers.Add("excluded-zone-id", zoneManagerId);
                }

                // deadline 無しだと ZoneManager が返さないまま固まったとき、セッションは
                // 応答も拒否も受け取れず PendingZoneQueryVersions に残り続ける。全経路に付ける。
                DateTime deadline = DateTime.UtcNow + (pending.IsRecovery
                    ? RecoveryZoneQueryDeadline
                    : ZoneQueryDeadline);
                var reply = await _zoneManagerClient.GetZoneAsync(
                    request,
                    headers,
                    deadline).ConfigureAwait(false);
                CompletedZoneQueries.Enqueue(new ZoneQueryResult(
                    pending,
                    sourceZonePeer,
                    fence,
                    reply.Found ? reply.Zone : null,
                    null));
            }
            catch (Exception ex)
            {
                CompletedZoneQueries.Enqueue(new ZoneQueryResult(
                    pending,
                    sourceZonePeer,
                    fence,
                    null,
                    ex.Message));
            }
            finally
            {
                GatewayMetrics.AsyncZoneManagerGetZoneDuration.Observe(ElapsedSeconds(startTimestamp, Stopwatch.GetTimestamp()));
            }
        }

        private static void ProcessCompletedZoneQueries()
        {
            while (CompletedZoneQueries.TryDequeue(out var result))
            {
                string sessionId = result.Pending.Session.SessionId;
                if (!PendingZoneQueryVersions.TryGetValue(sessionId, out ZoneQueryFence currentFence) ||
                    currentFence != result.Fence)
                    continue;

                GatewaySession session=result.Pending.Session;
                if (!IsCurrentSessionReference(session) ||
                    !IsPendingJoinCurrent(result.Pending) ||
                    !currentFence.CanApplyResponse(result.Fence, session.OwnershipFencingToken) ||
                    (result.Pending.IsRecovery
                        ? !session.IsRecovering || session.ZonePeer != null ||
                          session.RecoveryGeneration != result.Pending.RecoveryGeneration
                        : session.ZonePeer != result.SourceZonePeer))
                    continue;

                PendingZoneQueryVersions.Remove(sessionId);

                if (result.ZoneInfo == null)
                {
                    string reason = result.Error ?? "no zone available";

                    if (result.Pending.IsInitialJoin)
                        RejectSession(session, "No available zone.");
                    else if (result.Pending.IsRecovery)
                        ScheduleRecoveryRetry(session, session.RecoveryAttemptZoneManagerId);
                    else if (!result.Pending.IsPrewarm)
                    {
                        session.IsTransferPending = false;
                        GatewayMetrics.ZoneTransfersError.Inc();
                    }

                    Console.WriteLine($"ZoneTransfer: query failed for session={sessionId}: {reason}");
                    continue;
                }

                DateTime ownershipCheckUtc = DateTime.UtcNow;
                bool applied = ZoneQueryOwnershipValidator.TryApply(
                    () => SessionOwners.Lookup(sessionId, Identity.Id, ownershipCheckUtc),
                    sessionId,
                    Identity.Id,
                    result.Fence.OwnerFencingToken,
                    ownershipCheckUtc,
                    () =>
                    {
                        session.ZoneReservationOwnerFencingToken = result.Fence.OwnerFencingToken;
                        session.ZoneReservationQueryVersion = result.Fence.QueryVersion;
                        ContinueWithZoneInfo(result.Pending, result.ZoneInfo);
                    });
                if (!applied)
                {
                    Console.WriteLine($"[WARN] Zone query response was fenced off: session={sessionId}");
                    StopSessionAfterOwnershipLoss(session);
                }
            }
        }

        private static void InvalidatePendingZoneQuery(string sessionId)
        {
            if (PendingZoneQueryVersions.TryGetValue(sessionId, out ZoneQueryFence fence))
            {
                int invalidatedVersion = checked(fence.QueryVersion + 1);
                PendingZoneQueryVersions[sessionId] = fence with { QueryVersion = invalidatedVersion };
                if (Sessions.TryGetSession(sessionId, out GatewaySession? session))
                    session.LastZoneQueryVersion = Math.Max(session.LastZoneQueryVersion, invalidatedVersion);
            }
        }

        /// <summary>
        /// ZoneManager 側の割り当て予約を取り消します。
        ///
        /// 以前はここで空の <c>GetZone</c> を呼んでいた。あれは旧予約を消したうえで**別ゾーンに
        /// 新しい予約を作る**ので、取り消しになっていなかった（15 秒間、そのゾーンの実効人数が
        /// 1 人分多く見え、割り当てが偏る）。専用の <c>ReleaseZone</c> を使う。
        /// </summary>
        /// <param name="session">対象のセッション。</param>
        /// <returns>完了を表す Task。失敗しても TTL で自然解消するため握り潰す。</returns>
        private static async Task ReleaseZoneReservationAsync(GatewaySession session)
        {
            long ownerFence = session.ZoneReservationOwnerFencingToken;
            long queryVersion = session.ZoneReservationQueryVersion;
            if (!ZoneQueryFence.IsValid(ownerFence, queryVersion))
                return;

            try
            {
                var headers = new Grpc.Core.Metadata
                {
                    { "ownership-fencing-token", ownerFence.ToString(CultureInfo.InvariantCulture) },
                    { "zone-query-version", queryVersion.ToString(CultureInfo.InvariantCulture) }
                };
                ReleaseZoneReply reply = await _zoneManagerClient.ReleaseZoneAsync(
                    new ReleaseZoneRequest { SessionId = session.SessionId }, headers).ConfigureAwait(false);
                if (reply.Released > 0 && session.ZoneReservationOwnerFencingToken == ownerFence &&
                    session.ZoneReservationQueryVersion == queryVersion)
                {
                    session.ZoneReservationOwnerFencingToken = 0;
                    session.ZoneReservationQueryVersion = 0;
                }
            }
            catch { /* 予約解除の失敗は TTL で自然解消されるため無視 */ }
        }

        /// <summary>
        /// 現在ゾーンからの正当な要求だけを受け付け、未使用のプレウォーム先へ退出通知を送って予約状態を破棄します。
        /// </summary>
        /// <param name="packet">処理対象のパケット。</param>
        /// <param name="peer">通信相手の peer。</param>
        private static void OnZonePrewarmCancel(ZonePrewarmCancelPacket packet, NetPeer peer)
        {
            if (!Sessions.TryGetSession(packet.SessionId, out var session) ||
                session.ZonePeer != peer ||
                session.IsTransferPending)
                return;

            InvalidatePendingZoneQuery(packet.SessionId);
            if (session.PrewarmZonePeer == null)
                return;

            SendControl(session.PrewarmZonePeer, new ClientLeavePacket
            {
                SessionId = session.SessionId,
                IsZoneTransfer = true
            });
            Console.WriteLine($"Session prewarm cancelled: session={session.SessionId}, zone={session.PrewarmZoneId}");
            session.PrewarmZonePeer = null;
            session.PrewarmZoneId = -1;
            session.PrewarmZoneName = string.Empty;
        }

        /// <summary>
        /// セッションを指定ゾーンへ切り替え開始。リレーリンクの切り替えは TransferReady 受信まで遅延し、
        /// 旧ゾーンが入力を処理し続けることで入力ギャップを防ぐ。
        /// </summary>
        private static void CompleteHandoff(PendingJoin pending, ZoneConnection nextZone)
        {
            var session = pending.Session;

            if (!pending.IsRecovery && !pending.IsPrewarm && _security?.ProgressMode == GatewayProgressMode.Remote)
            {
                if (!TryBeginRemoteTransfer(pending, nextZone))
                {
                    session.IsTransferPending = false;
                    ClearPendingTransfer(session);
                    GatewayMetrics.ZoneTransfersError.Inc();
                }
                return;
            }

            if (pending.IsRecovery)
            {
                if (!session.IsRecovering || session.ZonePeer != null ||
                    session.RecoveryGeneration != pending.RecoveryGeneration ||
                    session.RecoveryExcludedZoneManagerIds.ContainsKey(nextZone.ZoneManagerId))
                    return;
            }
            else if (session.ZonePeer == null || session.ZonePeer == nextZone.Peer)
            {
                session.IsTransferPending = false;
                return;
            }

            session.IsTransferPending = true;
            session.PendingTransferZonePeer = nextZone.Peer;
            session.PendingTransferZoneId = nextZone.ZoneId;
            session.PendingTransferZoneName = nextZone.ZoneName;
            session.PendingTransferStartedUtc = DateTime.UtcNow;
            session.PendingTransferSequence = ++session.NextTransferSequence;
            if (pending.IsRecovery)
                session.RecoveryAttemptZoneManagerId = nextZone.ZoneManagerId;
            session.PendingTransferPayloads.Clear();

            if (!TryResolveJoinCombatStats(session, out int currentHealth, out int maxHealth, out int attack))
                return;
            if (!TryTranslateJoin(pending, nextZone, out float spawnX, out float spawnY, out float spawnZ))
            {
                session.IsTransferPending = false;
                ClearPendingTransfer(session);
                return;
            }
            SendControl(nextZone.Peer, new ClientJoinPacket
            {
                SessionId      = session.SessionId,
                UserId         = session.UserId,
                TransferSequence = session.PendingTransferSequence,
                IsZoneTransfer = true,
                SpawnX         = spawnX,
                SpawnY         = spawnY,
                SpawnZ         = spawnZ,
                VelocityX      = pending.VelocityX,
                VelocityY      = pending.VelocityY,
                VelocityZ      = pending.VelocityZ,
                CurrentHealth  = currentHealth,
                MaxHealth      = maxHealth,
                Attack         = attack,
            });

            Console.WriteLine($"Session transfer initiated: session={session.SessionId} → zone={nextZone.ZoneId} ({nextZone.ZoneManagerId}), awaiting TransferReady");
        }

        /// <summary>
        /// ゾーンサーバーから転送準備完了の通知を受け、リレーリンクを旧→新に切り替える。
        /// </summary>
        private static void OnTransferReady(TransferReadyPacket packet, NetPeer fromPeer)
        {
            // remote では、初回入場の準備完了は ZoneInitialAdmissionResult2、転送の確定は署名付きの
            // ZoneTransferActivated2（ProgressServer の switch の後）で行う。署名の無い Legacy の TransferReady で
            // 経路を切り替えると、Gateway の経路と ProgressServer の placement が食い違うので受け付けない。
            if (_security?.ProgressMode == GatewayProgressMode.Remote)
            {
                Console.WriteLine($"TransferReady ignored in remote progress mode: session={packet.SessionId}");
                return;
            }
            if (!Sessions.TryGetSession(packet.SessionId, out var session))
                return;

            if (session.PendingTransferZonePeer == null)
            {
                if (!session.IsInitialZoneReady && fromPeer == session.ZonePeer &&
                    packet.TransferSequence == session.CurrentTransferSequence)
                {
                    if (!ZonesByPeer.TryGetValue(fromPeer, out ZoneConnection? initialZone) ||
                        string.IsNullOrWhiteSpace(initialZone.BootLifecycleId))
                    {
                        return;
                    }
                    session.IsInitialZoneReady = true;
                    SendAuthenticatedZoneBinding(session, initialZone);
                    return;
                }
                if (fromPeer == session.PrewarmZonePeer)
                    Console.WriteLine($"Prewarm ready: session={session.SessionId}");
                else
                    Console.WriteLine($"TransferReady ignored without pending transfer: session={session.SessionId}");
                return;
            }

            if (fromPeer != session.PendingTransferZonePeer)
            {
                Console.WriteLine($"TransferReady ignored from wrong zone: session={session.SessionId}, peer={fromPeer}");
                return;
            }

            if (packet.TransferSequence != session.PendingTransferSequence)
            {
                Console.WriteLine($"TransferReady ignored with stale sequence: session={session.SessionId}, received={packet.TransferSequence}, expected={session.PendingTransferSequence}");
                return;
            }

            NetPeer? previousZonePeer = session.ZonePeer;
            string previousZoneName = session.CurrentZoneName;
            NetPeer nextZonePeer = session.PendingTransferZonePeer;

            // コミット点: 先に入力経路を新ゾーンへ切り替え、その後Ownerスポーン等をクライアントへ流す。
            PeerManager.Link(session.ClientPeer, nextZonePeer);
            if (previousZonePeer != null && previousZonePeer != nextZonePeer)
            {
                session.RetiringZonePeer = previousZonePeer;
                session.RetiringZoneUntilUtc = DateTime.UtcNow + RetiringZoneGrace;
                SendControl(previousZonePeer, new ClientLeavePacket
                {
                    SessionId      = session.SessionId,
                    IsZoneTransfer = true
                });
                PeerManager.Unlink(session.ClientPeer, previousZonePeer);
            }

            session.ZonePeer = nextZonePeer;
            session.CurrentTransferSequence = session.PendingTransferSequence;
            session.CurrentZoneId = session.PendingTransferZoneId;
            session.CurrentZoneName = session.PendingTransferZoneName;
            session.CurrentZoneManagerId = ZonesByPeer.TryGetValue(nextZonePeer, out ZoneConnection? stableZone)
                ? stableZone.ZoneManagerId : string.Empty;
            session.LastTransferUtc = DateTime.UtcNow;
            if (!RenewSessionOwnershipNow(session))
                return;
            session.IsTransferPending = false;

            GatewayMetrics.ZoneTransfersSuccess.Inc();
            if (session.TransferStartTimeTicks > 0)
            {
                double durationSec = (Stopwatch.GetTimestamp() - session.TransferStartTimeTicks) / (double)Stopwatch.Frequency;
                GatewayMetrics.ZoneTransferDuration.Observe(durationSec);
                session.TransferStartTimeTicks = 0;
            }

            if (session.IsRecovering)
            {
                GatewayMetrics.SessionRecoverySuccess.Inc();
                if (session.RecoveryStartTimeTicks > 0)
                {
                    double durationSec = (Stopwatch.GetTimestamp() - session.RecoveryStartTimeTicks) / (double)Stopwatch.Frequency;
                    GatewayMetrics.SessionRecoveryDuration.Observe(durationSec);
                    session.RecoveryStartTimeTicks = 0;
                }
            }

            // transfer binding は Zone が作った payload ではなく、ここで current registered
            // connection を引き直して Gateway が echo する。Client からの ACK を待ってから
            // PendingTransferPayloads を release するので、新 Zone の prewarm telegraph/spawn が
            // 旧 binding のまま到着して捨てられることはない。
            if (ZonesByPeer.TryGetValue(nextZonePeer, out ZoneConnection? committedZone) &&
                !string.IsNullOrWhiteSpace(committedZone.BootLifecycleId))
            {
                SendAuthenticatedZoneBinding(session, committedZone);
            }
            ClearPendingTransfer(session);
            session.PrewarmZonePeer = null;
            session.PrewarmZoneId = -1;
            session.PrewarmZoneName = string.Empty;
            ClearRecovery(session);

            // 転送がコミットされた時点で到達とみなす（プレウォームの段階では数えない）。
            IReadOnlyList<string> updatedQuestIds = QuestProgress.ApplyZoneVisit(session.UserId, session.CurrentZoneName);
            if (updatedQuestIds.Count > 0)
                MarkLegacyPlayerDirty(session.UserId);
            SendQuestUpdates(session, updatedQuestIds);
            // パーティ一覧のゾーン名表示を更新する（別ゾーンでも関係が切れないことを示す要件）。
            NotifyPartyOfZoneChange(session);
            NotifyGuildOfZoneChange(session);

            Console.WriteLine($"Session transfer completed: session={session.SessionId} → zone={session.CurrentZoneId}");
        }

        /// <summary>
        /// 現在の経路を切り替えずに移動先へプレイヤーを先行参加させ、後続の本転送で再利用できる状態を保持します。
        /// </summary>
        /// <param name="pending">pending。</param>
        /// <param name="nextZone">nextゾーン。</param>
        private static void CompletePrewarm(PendingJoin pending, ZoneConnection nextZone)
        {
            var session = pending.Session;
            // Remote progress uses the fenced ClientJoin2 transfer path. Sending the legacy
            // ClientJoin prewarm here creates an entity before that path can establish its
            // admission, so the subsequent ClientJoin2 is rejected as a duplicate.
            // The remote transfer coordinator handles the destination preparation itself.
            if (_security?.ProgressMode == GatewayProgressMode.Remote)
                return;
            if (session.ZonePeer == nextZone.Peer)
                return;

            if (session.PrewarmZonePeer != null && session.PrewarmZonePeer != nextZone.Peer)
            {
                SendControl(session.PrewarmZonePeer, new ClientLeavePacket
                {
                    SessionId = session.SessionId,
                    IsZoneTransfer = true
                });
            }

            session.PrewarmZonePeer = nextZone.Peer;
            session.PrewarmZoneId = nextZone.ZoneId;
            session.PrewarmZoneName = nextZone.ZoneName;

            if (!TryResolveJoinCombatStats(session, out int currentHealth, out int maxHealth, out int attack))
                return;
            if (!TryTranslateJoin(pending, nextZone, out float spawnX, out float spawnY, out float spawnZ))
                return;
            SendControl(nextZone.Peer, new ClientJoinPacket
            {
                SessionId      = session.SessionId,
                UserId         = session.UserId,
                IsZoneTransfer = true,
                IsPrewarm      = true,
                SpawnX         = spawnX,
                SpawnY         = spawnY,
                SpawnZ         = spawnZ,
                VelocityX      = pending.VelocityX,
                VelocityY      = pending.VelocityY,
                VelocityZ      = pending.VelocityZ,
                CurrentHealth  = currentHealth,
                MaxHealth      = maxHealth,
                Attack         = attack,
            });

            Console.WriteLine($"Session prewarmed: session={session.SessionId} -> zone={nextZone.ZoneId} ({nextZone.ZoneManagerId}), awaiting prewarm ready");
        }

        /// <summary>
        /// Zone joins must use the same authority that supplied the session.  In remote mode the legacy
        /// per-user services are intentionally uninitialized, so preserving combat state through a handoff
        /// means projecting the accepted canonical snapshot and retaining the zone-reported current HP.
        /// </summary>
        private static bool TryResolveJoinCombatStats(GatewaySession session, out int currentHealth, out int maxHealth, out int attack)
        {
            if (_security.ProgressMode == GatewayProgressMode.Remote)
            {
                if (session.RemoteProgressSnapshot?.Status is not ProgressStatusSnapshot remoteStatus ||
                    !TryProjectRemoteCombat(remoteStatus.Level, out maxHealth, out _, out attack))
                {
                    currentHealth = 0;
                    maxHealth = 0;
                    attack = 0;
                    return false;
                }

                currentHealth = session.RemoteCurrentHealth < 0
                    ? maxHealth
                    : Math.Clamp(session.RemoteCurrentHealth, 0, maxHealth);
                session.RemoteMaximumHealth = maxHealth;
                session.RemoteCurrentHealth = currentHealth;
                return true;
            }

            (VitalsSnapshot vitals, _) = ResolveVitals(session.UserId);
            StatusSnapshot status = Statuses.GetSnapshot(session.UserId);
            currentHealth = vitals.CurrentHealth;
            maxHealth = vitals.MaxHealth;
            attack = status.Attack;
            return true;
        }

        /// <summary>
        /// ゾーンサーバーが特定クライアント宛てに送ったゲームプレイパケットを転送します。
        /// Zone → Gateway（制御チャンネル）で受け取り、Client へゲームプレイチャンネルで届けます。
        /// </summary>
        private static void OnTargetedPacket(TargetedPacket packet, NetPeer fromPeer)
        {
            if (!ZoneIdsByPeer.ContainsKey(fromPeer)) return;
            // Zone relay payload は gameplay 専用である。Gateway が発行する ZoneTransferred と
            // 同じ packet ID を包んだ場合、retiring/current Zone が current boot binding を偽装
            // できるため、session の状態に関係なく gateway boundary で捨てる。
            if (ContainsGatewayOnlyZoneBinding(packet.Payload))
            {
                Console.WriteLine($"[WARN] Rejected ZoneTransferred payload from zone peer={fromPeer}.");
                return;
            }
            if (!Sessions.TryGetSession(packet.SessionId, out var session))
            {
                if (!TryPublishTargetedForward(
                        packet.SessionId, packet.TransferSequence,
                        TargetedForwardKind.ReliableGameplay, packet.Payload, fromPeer))
                    NoteUnroutableSession(packet.SessionId);
                return;
            }

            // Remote transfer は退役完了まで PendingTransferZonePeer を保持するが、activation 後は
            // 同じ peer が current でもある。current を再バッファすると ACK 済み payload が消える。
            if (fromPeer == session.PendingTransferZonePeer && fromPeer != session.ZonePeer)
            {
                if (packet.TransferSequence != session.PendingTransferSequence)
                    return;

                // Ownerスポーン/ZoneTransferredをReady前に届けると、クライアントのEntityIdだけが
                // 新ゾーン用になり、まだリンク中の旧ゾーンが入力を処理できなくなる。
                TryBufferPendingZoneBindingPayload(session, packet.Payload);
                return;
            }

            if (fromPeer == session.RetiringZonePeer &&
                DateTime.UtcNow <= session.RetiringZoneUntilUtc)
            {
                // 退役 zone の payload に current nonce を付けると、遅延 snapshot を新 frame の状態として
                // client が受理してしまう。cleanup は Zone 側で完結させ、client 宛は fail-closed で捨てる。
                return;
            }

            if (fromPeer != session.ZonePeer)
                return;

            if ((session.IsAwaitingZoneBindingAcknowledgement || string.IsNullOrWhiteSpace(session.CurrentZoneBindingNonce)) &&
                packet.TransferSequence != session.CurrentTransferSequence)
                return;
            SendZoneFramePayload(session, packet.Payload);
        }

        /// <summary>
        /// ローカルに居ないセッション宛のパケットを捨てた理由を記録します（#29）。
        /// ログはセッション単位で 1 度だけにする。ゾーンは 1 セッションへ毎フレーム送るので、
        /// 毎回書くと本当の障害がログから流れて消える。継続的な観測はメトリクスの方で行う。
        /// </summary>
        /// <param name="sessionId">配送できなかったセッション。</param>
        private static void NoteUnroutableSession(string sessionId)
        {
            SessionOwnershipLookup lookup =
                LookupSessionOwnershipSafe(sessionId, DateTime.UtcNow);

            if (lookup.Status == SessionOwnershipStatus.OwnedByOther)
            {
                GatewayMetrics.UnroutableSessionOwnedElsewhere.Inc();
                if (_loggedUnroutableSessions.Count >= MaxLoggedUnroutableSessions)
                    _loggedUnroutableSessions.Clear();

                if (_loggedUnroutableSessions.Add(sessionId))
                {
                    Console.WriteLine(
                        $"[WARN] Dropped a targeted packet for a session owned by another Gateway: "
                        + $"session={sessionId}, owner={lookup.Ownership.GatewayId}. "
                        + "The forwarding route was unavailable or no longer matched ownership.");
                }

                return;
            }

            // OwnedBySelf でここへ来るのは、所有権だけ残ってローカル索引から消えた状態。
            // 未知と同じく届けようが無いので、まとめて unknown として数える。
            GatewayMetrics.UnroutableSessionUnknown.Inc();
        }

        /// <summary>
        /// movement snapshot を転送世代で選別し、クライアントの専用チャンネルへ Sequenced（非信頼・最新値優先）で転送します。
        /// LiteNetLib は Unreliable パケットでチャンネル番号を保持しないため、チャンネル分離と非信頼配送を両立するために Sequenced を使用します。
        /// Ready 前の移動先と retiring 中の旧ゾーンからの snapshot はバッファせず破棄します。
        /// Owner spawn や ZoneTransferred は従来の TargetedPacket に残るため、転送制御の順序保証は維持されます。
        /// </summary>
        private static void OnTargetedMovementSnapshotPacket(
            TargetedMovementSnapshotPacket packet,
            NetPeer fromPeer)
        {
            if (!ZoneIdsByPeer.ContainsKey(fromPeer)) return;
            if (!Sessions.TryGetSession(packet.SessionId, out GatewaySession? session))
            {
                if (!TryPublishTargetedForward(
                        packet.SessionId, packet.TransferSequence,
                        TargetedForwardKind.MovementLatest, packet.Payload, fromPeer))
                    NoteUnroutableSession(packet.SessionId);
                return;
            }
            if (fromPeer != session.ZonePeer) return;
            if (packet.TransferSequence != session.CurrentTransferSequence) return;
            if (session.IsAwaitingZoneBindingAcknowledgement || string.IsNullOrWhiteSpace(session.CurrentZoneBindingNonce)) return;

            byte[] framed = CreateZoneFramePayload(session, packet.Payload);
            session.ClientPeer.Send(
                framed,
                NetChannels.MovementSnapshot,
                DeliveryMethod.Sequenced);
            RecordPacket(
                GatewayMetricDirection.Out,
                GatewayMetricSocket.Client,
                NetChannels.MovementSnapshot,
                packet.Payload.Length,
                GatewayMetrics.CategoryForPacketPayload(packet.Payload));
        }

        private static bool TryPublishTargetedForward(
            string sessionId,
            long transferSequence,
            TargetedForwardKind kind,
            byte[] payload,
            NetPeer fromPeer)
        {
            if (TargetedForwardPublisher == null ||
                !ZoneIdsByPeer.TryGetValue(fromPeer, out int sourceZoneId))
                return false;

            SessionOwnershipLookup lookup = LookupSessionOwnershipSafe(sessionId, DateTime.UtcNow);
            if (lookup.Status != SessionOwnershipStatus.OwnedByOther ||
                lookup.Ownership.ZoneId != sourceZoneId ||
                lookup.Ownership.FencingToken <= 0)
                return false;

            try
            {
                TargetedForwardPublisher.Publish(new TargetedForwardEnvelope(
                    Guid.NewGuid().ToString("N"), Identity.Id, lookup.Ownership.GatewayId,
                    sessionId, lookup.Ownership.FencingToken, sourceZoneId, transferSequence,
                    kind, (byte[])payload.Clone(), DateTime.UtcNow), DateTime.UtcNow);
                GatewayMetrics.TargetedForwardPackets.WithLabels("publish", "accepted").Inc();
            }
            catch (Exception ex)
            {
                GatewayMetrics.TargetedForwardPackets.WithLabels("publish", "failed").Inc();
                Console.Error.WriteLine($"[ERROR] Targeted forward publish failed: {ex.GetType().Name}");
            }
            return true;
        }

        private static void DrainTargetedForwarding()
        {
            if (TargetedForwardConsumer == null)
                return;
            DateTime nowUtc = DateTime.UtcNow;
            if (!TryScheduleTargetedForwardPoll(nowUtc, ref _nextTargetedForwardPollUtc))
                return;
            try
            {
                int processed = TargetedForwardConsumer.Drain(
                    TargetedForwardDrainBatchSize, nowUtc, PreflightTargetedForward, DeliverTargetedForward);
                CompleteTargetedForwardPoll(processed, TargetedForwardDrainBatchSize, ref _nextTargetedForwardPollUtc);
            }
            catch (Exception ex)
            {
                GatewayMetrics.TargetedForwardPackets.WithLabels("drain", "failed").Inc();
                Console.Error.WriteLine($"[ERROR] Targeted forward drain failed: {ex.GetType().Name}");
            }
        }

        internal static bool TryScheduleTargetedForwardPoll(DateTime nowUtc, ref DateTime nextPollUtc)
        {
            if (nowUtc < nextPollUtc)
                return false;
            nextPollUtc = nowUtc > DateTime.MaxValue - TargetedForwardIdlePollInterval
                ? DateTime.MaxValue
                : nowUtc + TargetedForwardIdlePollInterval;
            return true;
        }

        internal static void CompleteTargetedForwardPoll(int processed, int batchSize, ref DateTime nextPollUtc)
        {
            if (processed >= batchSize)
                nextPollUtc = DateTime.MinValue;
        }

        private static TargetedForwardDisposition DeliverTargetedForward(TargetedForwardEnvelope envelope)
        {
            TargetedForwardDisposition disposition = PreflightTargetedForward(envelope);
            GatewaySession? session = Sessions.TryGetSession(envelope.SessionId, out GatewaySession? found)
                ? found
                : null;
            if (disposition != TargetedForwardDisposition.Accept || session == null)
                return disposition;

            try
            {
                byte channel = envelope.Kind == TargetedForwardKind.MovementLatest
                    ? NetChannels.MovementSnapshot
                    : NetChannels.Gameplay;
                DeliveryMethod delivery = envelope.Kind == TargetedForwardKind.MovementLatest
                    ? DeliveryMethod.Sequenced
                    : DeliveryMethod.ReliableOrdered;
                if (session.IsAwaitingZoneBindingAcknowledgement || string.IsNullOrWhiteSpace(session.CurrentZoneBindingNonce))
                    return TargetedForwardDisposition.Reject;
                byte[] framed = CreateZoneFramePayload(session, envelope.Payload);
                session.ClientPeer.Send(framed, channel, delivery);
                RecordPacket(
                    GatewayMetricDirection.Out, GatewayMetricSocket.Client,
                    channel, envelope.Payload.Length,
                    GatewayMetrics.CategoryForPacketPayload(envelope.Payload));
                GatewayMetrics.TargetedForwardPackets.WithLabels("receive", "accepted").Inc();
                return TargetedForwardDisposition.Accept;
            }
            catch
            {
                GatewayMetrics.TargetedForwardPackets.WithLabels("receive", "retry").Inc();
                return TargetedForwardDisposition.Retry;
            }
        }

        private static TargetedForwardDisposition PreflightTargetedForward(
            TargetedForwardEnvelope envelope)
        {
            SessionOwnershipLookup ownership = SessionOwners.Lookup(
                envelope.SessionId, Identity.Id, DateTime.UtcNow);
            GatewaySession? session = Sessions.TryGetSession(envelope.SessionId, out GatewaySession? found)
                ? found
                : null;
            var state = session == null
                ? (TargetedForwardLocalState?)null
                : new TargetedForwardLocalState(
                    session.OwnershipFencingToken,
                    session.CurrentZoneId,
                    session.CurrentTransferSequence,
                    session.ClientPeer.ConnectionState == ConnectionState.Connected);
            TargetedForwardDisposition disposition =
                TargetedForwardRouteValidator.Evaluate(envelope, ownership, state);
            if (disposition != TargetedForwardDisposition.Accept)
            {
                GatewayMetrics.TargetedForwardPackets
                    .WithLabels("receive", disposition.ToString().ToLowerInvariant()).Inc();
            }
            return disposition;
        }

        /// <summary>
        /// 準備完了を待ち過ぎた転送をロールバックし、旧ゾーンの短期受信経路も猶予切れ後に解放します。
        /// </summary>
        /// <summary>
        /// 期限切れの招待を定期的に掃除します。応答されないまま残った招待で
        /// 「1 人だけのパーティ」が居座り、他の人から招待できなくなるのを防ぎます。
        /// </summary>
        private static void SweepPartyInvites()
        {
            DateTime now = DateTime.UtcNow;
            if (now < _nextPartyInviteSweepUtc)
                return;

            _nextPartyInviteSweepUtc = now + PartyInviteSweepInterval;

            IReadOnlyList<string> expired = TrySweepExpiredInvites(Parties.SweepExpiredInvites, now, "party_sweep");
            if (expired.Count > 0)
            {
                Console.WriteLine($"Party invites expired: {string.Join(", ", expired)}");
                SendInviteCandidatesTo(expired);
            }

            // ギルドの勧誘も同じ周期で回収する（ギルドは 1 人でも解散しないため、
            // 期限切れで畳むべきギルドは無く、勧誘を捨てるだけでよい）。
            IReadOnlyList<string> expiredGuildInvites = TrySweepExpiredInvites(Guilds.SweepExpiredInvites, now, "guild_sweep");
            if (expiredGuildInvites.Count > 0)
                Console.WriteLine($"Guild invites expired: {string.Join(", ", expiredGuildInvites)}");
        }

        internal static IReadOnlyList<string> TrySweepExpiredInvites(
            Func<DateTime, IReadOnlyList<string>> sweep,
            DateTime nowUtc,
            string effectKind)
        {
            try
            {
                return sweep(nowUtc);
            }
            catch (Exception ex)
            {
                GatewayMetrics.RealtimeEffectFailures.WithLabels(effectKind, "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Invite sweep failed: kind={effectKind}, error={ex.GetType().Name}");
                return Array.Empty<string>();
            }
        }

        private static void SweepTransferTimeouts()
        {
            DateTime now = DateTime.UtcNow;
            foreach (var session in Sessions.AllSessions)
            {
                if (session.RetiringZonePeer != null && now > session.RetiringZoneUntilUtc)
                {
                    session.RetiringZonePeer = null;
                    session.RetiringZoneUntilUtc = DateTime.MinValue;
                }

                if (session.IsAwaitingZoneBindingAcknowledgement && now >= session.PendingZoneBindingDeadlineUtc)
                {
                    FailClosedZoneBinding(session, "acknowledgement timeout");
                    continue;
                }

                if (session.PendingTransferZonePeer == null ||
                    now - session.PendingTransferStartedUtc < TransferReadyTimeout)
                    continue;

                // Dedicated remote Transfer keeps its exact source/destination obligation until the
                // recovery path resolves it. The legacy timeout must not erase its ownership fence.
                if (HasDedicatedRemoteTransferObligation(session))
                    continue;

                NetPeer timedOutPeer = session.PendingTransferZonePeer;
                Console.WriteLine($"ZoneTransfer: ready timeout, rolling back session={session.SessionId}, targetZone={session.PendingTransferZoneId}");
                GatewayMetrics.ZoneTransfersTimeout.Inc();
                session.TransferStartTimeTicks = 0;
                SendControl(timedOutPeer, new ClientLeavePacket
                {
                    SessionId = session.SessionId,
                    IsZoneTransfer = true
                });

                if (session.PrewarmZonePeer == timedOutPeer)
                {
                    session.PrewarmZonePeer = null;
                    session.PrewarmZoneId = -1;
                    session.PrewarmZoneName = string.Empty;
                }

                if (session.IsRecovering && session.ZonePeer == null)
                    ScheduleRecoveryRetry(session, session.RecoveryAttemptZoneManagerId);
                else
                {
                    session.IsTransferPending = false;
                    session.PendingTransferPayloads.Clear();
                    ClearPendingTransfer(session);
                }
            }
        }

        /// <summary>
        /// 予告なしに稼働中ゾーンを失ったセッションを、同名の別インスタンスへ安全地点から再収容します。
        /// </summary>
        private static void SweepRecoveryAttempts()
        {
            DateTime now = DateTime.UtcNow;
            long currentTimestamp = Stopwatch.GetTimestamp();
            foreach (var session in Sessions.AllSessions)
            {
                if (!session.IsRecovering || session.ZonePeer != null)
                    continue;

                if (RecoveryPolicy.HasExceededDeadline(
                    session.RecoveryStartTimeTicks,
                    currentTimestamp,
                    RecoveryOverallTimeout))
                {
                    AbandonRecovery(session, "Zone recovery timed out. Please reconnect.");
                    continue;
                }

                foreach (string expiredId in session.RecoveryExcludedZoneManagerIds
                    .Where(pair => pair.Value <= now)
                    .Select(pair => pair.Key)
                    .ToArray())
                    session.RecoveryExcludedZoneManagerIds.Remove(expiredId);

                if (session.PendingTransferZonePeer != null)
                    continue;

                if (session.RecoveryAttemptStartedUtc != DateTime.MinValue)
                {
                    if (now - session.RecoveryAttemptStartedUtc >= RecoveryAttemptTimeout)
                    {
                        GatewayMetrics.SessionRecoveryTimeout.Inc();
                        ScheduleRecoveryRetry(session, session.RecoveryAttemptZoneManagerId);
                    }
                    continue;
                }

                if (now < session.RecoveryNextAttemptUtc ||
                    string.IsNullOrWhiteSpace(session.RecoveryZoneName))
                    continue;

                session.RecoveryAttemptStartedUtc = now;
                session.RecoveryAttemptZoneManagerId = string.Empty;
                var pending = new PendingJoin(
                    session,
                    IsInitialJoin: false,
                    SpawnX: 0f,
                    SpawnY: 1.5f,
                    SpawnZ: 0f,
                    VelocityX: 0f,
                    VelocityY: 0f,
                    VelocityZ: 0f,
                    IsRecovery: true,
                    RecoveryGeneration: session.RecoveryGeneration);
                string? preferredZoneName = RecoveryPolicy.SelectPreferredZoneName(
                    session.RecoveryZoneName,
                    session.RecoveryRetryCount);
                StartZoneQuery(
                    pending,
                    sourceZonePeer: null,
                    preferredZoneName: preferredZoneName,
                    excludedZoneName: null,
                    excludedZoneManagerIds: session.RecoveryExcludedZoneManagerIds.Keys.ToArray());
                Console.WriteLine(
                    $"ZoneRecovery: querying replacement session={session.SessionId}, "
                    + $"preferredZone={preferredZoneName ?? "<any>"}");
            }
        }

        private static void SweepRecoveryDisconnects()
        {
            DateTime now = DateTime.UtcNow;
            foreach (GatewaySession session in Sessions.AllSessions)
            {
                if (session.RecoveryDisconnectUtc == DateTime.MinValue || now < session.RecoveryDisconnectUtc)
                    continue;

                session.RecoveryDisconnectUtc = DateTime.MinValue;
                Console.WriteLine($"[DBG-DISCONNECT] SweepRecoveryDisconnects session={session.SessionId}");
                session.ClientPeer.Disconnect();
            }
        }

        /// <summary>
        /// 切断した稼働中ゾーンに属していたセッションの復旧状態を初期化し、安全地点からの再収容を開始します。
        /// </summary>
        /// <param name="session">復旧を開始するセッション。</param>
        /// <param name="failedZone">切断したゾーン接続。ゾーン名と ZoneManager ID の保持に使用します。</param>
        private static void BeginRecovery(GatewaySession session, ZoneConnection? failedZone)
        {
            DateTime now = DateTime.UtcNow;
            session.CurrentZoneManagerId = string.Empty;
            if (!string.IsNullOrWhiteSpace(failedZone?.ZoneName))
                session.CurrentZoneName = failedZone.ZoneName;

            if (!TryUpsertPresenceImmediate(session, now))
            {
                StopSessionAfterOwnershipLoss(session);
                return;
            }

            session.IsRecovering = true;
            session.RecoveryStartTimeTicks = Stopwatch.GetTimestamp();
            session.RecoveryZoneName = session.CurrentZoneName;
            session.RecoveryGeneration++;
            session.RecoveryRetryCount = 0;
            session.RecoveryNextAttemptUtc = now;
            session.RecoveryAttemptStartedUtc = DateTime.MinValue;
            session.RecoveryAttemptZoneManagerId = string.Empty;
            session.RecoveryDisconnectUtc = DateTime.MinValue;
            if (!string.IsNullOrWhiteSpace(failedZone?.ZoneManagerId))
                session.RecoveryExcludedZoneManagerIds[failedZone.ZoneManagerId] = now + RecoveryFailedZoneExclusion;

            if (string.IsNullOrWhiteSpace(session.CurrentZoneName))
            {
                Console.WriteLine($"ZoneRecovery: cannot determine zone name for session={session.SessionId}");
                AbandonRecovery(session, "Zone recovery cannot determine the previous zone. Please reconnect.");
                return;
            }

            InvalidatePendingZoneQuery(session.SessionId);
            RemoveRecoveryPendingHandoffs(session);

            if (session.PendingTransferZonePeer != null)
                SendControl(session.PendingTransferZonePeer, new ClientLeavePacket
                {
                    SessionId = session.SessionId,
                    IsZoneTransfer = true
                });

            if (session.PrewarmZonePeer != null)
                SendControl(session.PrewarmZonePeer, new ClientLeavePacket
                {
                    SessionId = session.SessionId,
                    IsZoneTransfer = true
                });

            session.IsTransferPending = false;
            // Zone disconnect before its Client ACK must not leave the old binding/nonce alive.
            // Replacement zone can only establish its own fresh binding after recovery joins it.
            InvalidatePendingZoneBinding(session);
            ClearPendingTransfer(session);
            session.PrewarmZonePeer = null;
            session.PrewarmZoneId = -1;
            session.PrewarmZoneName = string.Empty;

            Console.WriteLine($"ZoneRecovery: started session={session.SessionId}, zone={session.RecoveryZoneName}");
        }

        private static void AbandonRecovery(GatewaySession session, string reason)
        {
            if (!session.IsRecovering)
                return;

            GatewayMetrics.SessionRecoveryError.Inc();
            if (session.RecoveryStartTimeTicks > 0)
            {
                double durationSec = (Stopwatch.GetTimestamp() - session.RecoveryStartTimeTicks) / (double)Stopwatch.Frequency;
                GatewayMetrics.SessionRecoveryDuration.Observe(durationSec);
                session.RecoveryStartTimeTicks = 0;
            }

            InvalidatePendingZoneQuery(session.SessionId);
            RemoveRecoveryPendingHandoffs(session);
            if (session.PendingTransferZonePeer != null)
            {
                SendControl(session.PendingTransferZonePeer, new ClientLeavePacket
                {
                    SessionId = session.SessionId,
                    IsZoneTransfer = true
                });
            }

            if (session.PrewarmZonePeer != null)
            {
                SendControl(session.PrewarmZonePeer, new ClientLeavePacket
                {
                    SessionId = session.SessionId,
                    IsZoneTransfer = true
                });
            }

            session.IsTransferPending = false;
            session.PendingTransferPayloads.Clear();
            ClearPendingTransfer(session);
            session.PrewarmZonePeer = null;
            session.PrewarmZoneId = -1;
            session.PrewarmZoneName = string.Empty;
            ClearRecovery(session);

            SendControl(session.ClientPeer, new SessionRejectedPacket { Reason = reason });
            session.RecoveryDisconnectUtc = DateTime.UtcNow + RecoveryDisconnectDelay;
            Console.WriteLine($"ZoneRecovery: giving up session={session.SessionId}, reason={reason}");
        }

        /// <summary>
        /// 復旧中のセッションについて、失敗したゾーンを一時除外して次回の再収容試行を予約します。
        /// </summary>
        /// <param name="session">再試行を予約するセッション。</param>
        /// <param name="failedZoneManagerId">一時的に割当候補から除外する ZoneManager ID。</param>
        private static void ScheduleRecoveryRetry(GatewaySession session, string? failedZoneManagerId)
        {
            if (!session.IsRecovering || session.ZonePeer != null)
                return;

            DateTime now = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(failedZoneManagerId))
                session.RecoveryExcludedZoneManagerIds[failedZoneManagerId] = now + RecoveryFailedZoneExclusion;

            InvalidatePendingZoneQuery(session.SessionId);
            RemoveRecoveryPendingHandoffs(session);
            session.IsTransferPending = false;
            session.PendingTransferPayloads.Clear();
            ClearPendingTransfer(session);
            session.RecoveryAttemptStartedUtc = DateTime.MinValue;
            session.RecoveryAttemptZoneManagerId = string.Empty;
            double seconds = Math.Min(0.5 * Math.Pow(2, session.RecoveryRetryCount), RecoveryMaxRetryDelay.TotalSeconds);
            session.RecoveryRetryCount = Math.Min(session.RecoveryRetryCount + 1, 5);
            session.RecoveryNextAttemptUtc = now + TimeSpan.FromSeconds(seconds);
            Console.WriteLine($"ZoneRecovery: retry scheduled session={session.SessionId}, delay={seconds:F1}s");
        }

        /// <summary>
        /// セッションの復旧状態と一時的なゾーン除外情報を破棄します。
        /// </summary>
        /// <param name="session">復旧状態を破棄するセッション。</param>
        private static void ClearRecovery(GatewaySession session)
        {
            session.IsRecovering = false;
            session.RecoveryZoneName = string.Empty;
            session.RecoveryNextAttemptUtc = DateTime.MinValue;
            session.RecoveryAttemptStartedUtc = DateTime.MinValue;
            session.RecoveryRetryCount = 0;
            session.RecoveryAttemptZoneManagerId = string.Empty;
            session.RecoveryExcludedZoneManagerIds.Clear();
        }

        /// <summary>
        /// 接続完了待ちキューから、指定セッションの古い復旧用ハンドオフを削除します。
        /// </summary>
        /// <param name="session">保留ハンドオフを削除するセッション。</param>
        private static void RemoveRecoveryPendingHandoffs(GatewaySession session)
        {
            foreach (NetPeer peer in PendingHandoffs.Keys.ToArray())
            {
                List<PendingJoin> pendingList = PendingHandoffs[peer];
                pendingList.RemoveAll(pending => pending.Session == session && pending.IsRecovery);
                if (pendingList.Count == 0)
                    PendingHandoffs.Remove(peer);
            }
        }

        /// <summary>
        /// 転送先 peer、ゾーン情報、開始時刻、シーケンスを初期値へ戻し、次の転送要求を受けられる状態にします。
        /// </summary>
        /// <param name="session">セッション。</param>
        private static void ClearPendingTransfer(GatewaySession session)
        {
            session.PendingTransferZonePeer = null;
            session.PendingTransferZoneId = -1;
            session.PendingTransferZoneName = string.Empty;
            session.PendingTransferStartedUtc = DateTime.MinValue;
            session.PendingTransferSequence = 0;
        }

        /// <summary>
        /// 送信元に紐付く全経路へペイロードをそのまま転送し、経路未確立時は診断ログを残します。
        /// dataReader の内部バッファをコピーせずスライスのまま渡すため、呼び出し元は本メソッドの戻り後に
        /// dataReader.Recycle() を呼ぶこと（peer.Send は呼び出し時点でデータを内部バッファへコピーするため安全）。
        /// </summary>
        /// <param name="fromPeer">通信相手の peer。</param>
        /// <param name="dataReader">受信データを保持する reader。</param>
        /// <param name="channel">channel。</param>
        /// <param name="deliveryMethod">deliveryMethod。</param>
        private static void RelayGameplay(
            NetPeer fromPeer,
            NetDataReader dataReader,
            byte channel,
            DeliveryMethod deliveryMethod,
            GatewayRouteCategory category)
        {
            if (ZoneIdsByPeer.ContainsKey(fromPeer))
            {
                // Zone→Client の raw gameplay は session/frame identity を持たず、転送境界で nonce を
                // 付けられない。client 向けは TargetedPacket/TargetedMovementSnapshotPacket に限定する。
                Console.WriteLine($"[WARN] Dropped unframed gameplay from zone peer={fromPeer}.");
                return;
            }
            long startTimestamp = Stopwatch.GetTimestamp();
            byte[] rawData = dataReader.RawData;
            int start = dataReader.Position;
            int length = dataReader.AvailableBytes;

            if (!SessionsByClient.TryGetValue(fromPeer, out GatewaySession? sender) ||
                sender.ZonePeer is null || !sender.IsInitialZoneReady || sender.IsRecovering ||
                !GameplaySenderValidator.TryAuthorizeAndTranslate(
                    rawData,
                    start,
                    length,
                    (int entityId, out int targetEntityId) => ResolveGameplayEntity(sender, entityId, out targetEntityId),
                    out byte[]? translatedPayload))
            {
                GameplaySenderRejections.Inc();
                return;
            }

            byte[] sendData = translatedPayload ?? rawData;
            int sendOffset = translatedPayload is null ? start : 0;
            int sendLength = translatedPayload is null ? length : translatedPayload.Length;

            var relayed = false;
            foreach (var destination in PeerManager.GetPeers(fromPeer).Where(peer => ReferenceEquals(peer, sender.ZonePeer)))
            {
                destination.Send(sendData, sendOffset, sendLength, channel, deliveryMethod);
                RecordPacket(GatewayMetricDirection.Out, SocketTypeForPeer(destination), channel, sendLength, category);
                relayed = true;
            }

            if (!relayed)
                LogNoGameplayRouteThrottled(fromPeer);

            GatewayMetrics.GameplayRelayDuration.Observe(ElapsedSeconds(startTimestamp, Stopwatch.GetTimestamp()));
        }

        /// <summary>
        /// 経路未確立ウィンドウ中は毎パケット発火しうるため、peer ごとに 1 秒に 1 回まで警告ログを間引きます。
        /// </summary>
        /// <param name="fromPeer">経路が見つからなかった送信元 peer。</param>
        private static void LogNoGameplayRouteThrottled(NetPeer fromPeer)
        {
            var now = DateTime.UtcNow;
            int key = fromPeer.Id;

            if (LastNoRouteLogByPeer.TryGetValue(key, out var lastLogTime) &&
                now - lastLogTime < NoRouteLogInterval)
            {
                SuppressedNoRouteCountByPeer.TryGetValue(key, out int suppressedCount);
                SuppressedNoRouteCountByPeer[key] = suppressedCount + 1;
                return;
            }

            string suffix = SuppressedNoRouteCountByPeer.TryGetValue(key, out int suppressed) && suppressed > 0
                ? $" (suppressed {suppressed})"
                : string.Empty;

            SuppressedNoRouteCountByPeer[key] = 0;
            LastNoRouteLogByPeer[key] = now;
            Console.WriteLine($"No gameplay route for peer: {fromPeer}{suffix}");
        }

        private static byte[] CreatePacketTypeHeader<T>() where T : class, new()
        {
            var writer = new NetDataWriter();
            var processor = new NetPacketProcessor();
            processor.Write(writer, new T());
            return writer.CopyData().Take(sizeof(ulong)).ToArray();
        }

        /// <summary>progress transaction の deferred queue を通さない Gateway transport control 用送信。</summary>
        private static bool SendControlImmediately<T>(NetPeer peer, T packet) where T : class, new()
        {
            Writer.Reset();
            ControlProcessor.Write(Writer, packet);
            GatewayMetricSocket socket = SocketTypeForPeer(peer);
            GatewayPacketTypeRecorder packetTypeRecorder = GatewayMetrics.GetOutboundPacketTypeRecorder<T>();
            try
            {
                peer.Send(Writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                RecordPacket(GatewayMetricDirection.Out, socket, NetChannels.Control, Writer.Length,
                    packetTypeRecorder.Category);
                packetTypeRecorder.Record(socket);
                return true;
            }
            catch (Exception ex)
            {
                GatewayMetrics.RecordRoutePacket(GatewayMetricDirection.Out, socket,
                    packetTypeRecorder.Category, GatewayRouteOutcome.Error, Writer.Length);
                GatewayMetrics.RealtimeEffectFailures.WithLabels("control_send", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Immediate control send failed: {ex.GetType().Name}");
                return false;
            }
        }

        /// <summary>
        /// 共有 Writer を再利用して型付き制御パケットを ReliableOrdered で送信します。
        /// </summary>
        /// <typeparam name="T">使用する型。</typeparam>
        /// <param name="peer">通信相手の peer。</param>
        /// <param name="packet">処理対象のパケット。</param>
        private static bool SendControl<T>(NetPeer peer, T packet) where T : class, new()
        {
            Writer.Reset();
            ControlProcessor.Write(Writer, packet);
            GatewayMetricSocket socket = SocketTypeForPeer(peer);
            GatewayPacketTypeRecorder packetTypeRecorder =
                GatewayMetrics.GetOutboundPacketTypeRecorder<T>();

            // 進行データの保存が確定するまで応答を出さない（docs/system-gap-analysis.md 4.5）。
            // 保存待ちの変更があるときだけ溜め、コミット成功後にまとめて送る。
            // 進行に触れない高頻度パケット（ゴースト配信・パーティHP配信）はここを通らない。
            if (TryDeferArtifactControlSend(peer, Writer, packetTypeRecorder, socket))
            {
                return true;
            }

            try
            {
                peer.Send(Writer, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                RecordPacket(GatewayMetricDirection.Out, socket, NetChannels.Control, Writer.Length,
                    packetTypeRecorder.Category);
                packetTypeRecorder.Record(socket);
                return true;
            }
            catch (Exception ex)
            {
                GatewayMetrics.RecordRoutePacket(GatewayMetricDirection.Out, socket,
                    packetTypeRecorder.Category, GatewayRouteOutcome.Error, Writer.Length);
                GatewayMetrics.RealtimeEffectFailures.WithLabels("control_send", "exception").Inc();
                Console.Error.WriteLine($"[ERROR] Control send failed: {ex.GetType().Name}");
                return false;
            }
        }

        /// <summary>
        /// Gateway 自身が Client control channel へ送る認証済み Zone binding を直列化する。
        /// Zone が raw/targeted gameplay に同じ型を詰めても、この経路だけが Client の
        /// current boot binding を更新できる。
        /// </summary>
        private static void SendAuthenticatedZoneBinding(GatewaySession session, ZoneConnection zone)
        {
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (!SendControlImmediately(session.ClientPeer, new NetworkPackets.Zone.ZoneTransferredPacket
            {
                ZoneId = zone.ZoneId,
                BootLifecycleId = zone.BootLifecycleId,
                BindingNonce = nonce,
                CoordinateProtocolVersion = ZoneCoordinateFrame.CurrentProtocolVersion,
                OriginX = zone.CoordinateFrame.OriginX,
                OriginY = zone.CoordinateFrame.OriginY,
                OriginZ = zone.CoordinateFrame.OriginZ,
            }))
                return;

            session.IsAwaitingZoneBindingAcknowledgement = true;
            session.PendingZoneBindingZoneId = zone.ZoneId;
            session.PendingZoneBindingBootLifecycleId = zone.BootLifecycleId;
            session.PendingZoneBindingNonce = nonce;
            session.PendingZoneBindingDeadlineUtc = DateTime.UtcNow + ZoneBindingAcknowledgementTimeout;
        }

        /// <summary>
        /// Client が Gateway-only binding を適用したことを確認した後だけ、現在 Zone の gameplay と
        /// adventure permit を送る。control と gameplay は別 channel なので、受信順序だけには依存しない。
        /// </summary>
        private static void OnZoneBindingAcknowledged(NetworkPackets.Zone.ZoneBindingAcknowledgedPacket packet, NetPeer peer)
        {
            if (!SessionsByClient.TryGetValue(peer, out GatewaySession? session) ||
                !session.IsAwaitingZoneBindingAcknowledgement ||
                packet.ZoneId != session.PendingZoneBindingZoneId ||
                !string.Equals(packet.BootLifecycleId, session.PendingZoneBindingBootLifecycleId, StringComparison.Ordinal) ||
                !CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(packet.BindingNonce ?? string.Empty),
                    System.Text.Encoding.UTF8.GetBytes(session.PendingZoneBindingNonce)))
            {
                return;
            }

            session.IsAwaitingZoneBindingAcknowledgement = false;
            session.CurrentZoneBindingNonce = session.PendingZoneBindingNonce;

            if (session.IsInitialZoneReady && !session.IsInitialAdventurePermitIssued)
                TrySendInitialAdventureOperationPermit(session);
            else if (IsAdventureMode(session))
                SendAdventureOperationPermit(session);
            else
                SendAdventureOperationDisabled(session);

            if (session.ClientPeer is not null)
            {
                foreach (byte[] payload in session.PendingTransferPayloads)
                {
                    byte[] framed = CreateZoneFramePayload(session, payload);
                    session.ClientPeer.Send(framed, NetChannels.Gameplay, DeliveryMethod.ReliableOrdered);
                    RecordPacket(
                        GatewayMetricDirection.Out,
                        GatewayMetricSocket.Client,
                        NetChannels.Gameplay,
                        payload.Length,
                        GatewayMetrics.CategoryForPacketPayload(payload));
                }
            }
            session.PendingTransferPayloads.Clear();
            session.PendingZoneBindingZoneId = -1;
            session.PendingZoneBindingBootLifecycleId = string.Empty;
            session.PendingZoneBindingNonce = string.Empty;
            session.PendingZoneBindingDeadlineUtc = DateTime.MinValue;
        }

        private static bool TryBufferPendingZoneBindingPayload(GatewaySession session, byte[] payload)
        {
            if (payload == null)
                return false;

            int bufferedBytes = session.PendingTransferPayloads.Sum(item => item.Length);
            if (session.PendingTransferPayloads.Count >= MaxPendingZoneBindingPayloadCount ||
                payload.Length > MaxPendingZoneBindingPayloadBytes - bufferedBytes)
            {
                FailClosedZoneBinding(session, "payload buffer limit exceeded");
                return false;
            }
            session.PendingTransferPayloads.Add((byte[])payload.Clone());
            return true;
        }

        /// <summary>Current Zone 由来の gameplay payload を binding ACK の後だけ client へ送ります。</summary>
        private static void SendZoneFramePayload(GatewaySession session, byte[] payload)
        {
            if (session.IsAwaitingZoneBindingAcknowledgement || string.IsNullOrWhiteSpace(session.CurrentZoneBindingNonce))
            {
                TryBufferPendingZoneBindingPayload(session, payload);
                return;
            }

            byte[] framed = CreateZoneFramePayload(session, payload);
            session.ClientPeer.Send(framed, NetChannels.Gameplay, DeliveryMethod.ReliableOrdered);
            RecordPacket(
                GatewayMetricDirection.Out,
                GatewayMetricSocket.Client,
                NetChannels.Gameplay,
                payload.Length,
                GatewayMetrics.CategoryForPacketPayload(payload));
        }

        /// <summary>Zone 由来の client payload を、ACK 済み current frame nonce にだけ束縛します。</summary>
        private static byte[] CreateZoneFramePayload(GatewaySession session, byte[] payload)
        {
            if (string.IsNullOrWhiteSpace(session.CurrentZoneBindingNonce))
                throw new InvalidOperationException("Zone payload cannot be framed without a current binding nonce.");
            return SerializeControlPacket(new NetworkPackets.Zone.ZoneFramePayloadPacket
            {
                BindingNonce = session.CurrentZoneBindingNonce,
                Payload = (byte[])payload.Clone(),
            });
        }

        private static void FailClosedZoneBinding(GatewaySession session, string reason)
        {
            InvalidatePendingZoneBinding(session);
            Console.WriteLine($"[WARN] Zone binding failed closed: session={session.SessionId}, reason={reason}.");
            session.ClientPeer.Disconnect();
        }

        private static void InvalidatePendingZoneBinding(GatewaySession session)
        {
            session.PendingTransferPayloads.Clear();
            session.IsAwaitingZoneBindingAcknowledgement = false;
            session.PendingZoneBindingZoneId = -1;
            session.PendingZoneBindingBootLifecycleId = string.Empty;
            session.PendingZoneBindingNonce = string.Empty;
            session.CurrentZoneBindingNonce = string.Empty;
            session.PendingZoneBindingDeadlineUtc = DateTime.MinValue;
        }

        private static bool ContainsGatewayOnlyZoneBinding(byte[] payload)
        {
            if (payload == null || payload.Length < sizeof(ulong))
                return false;

            for (int start = 0; start <= payload.Length - GatewayOnlyZoneBindingTypeHeader.Length; start++)
            {
                if (payload.AsSpan(start, GatewayOnlyZoneBindingTypeHeader.Length).SequenceEqual(GatewayOnlyZoneBindingTypeHeader))
                    return true;
            }
            return false;
        }

        private static bool TryHandleZoneBindingAcknowledgementWithoutProgress(NetPeer peer, NetDataReader reader)
        {
            if (reader.AvailableBytes < ZoneBindingAcknowledgementTypeHeader.Length ||
                !reader.RawData.AsSpan(reader.Position, ZoneBindingAcknowledgementTypeHeader.Length)
                    .SequenceEqual(ZoneBindingAcknowledgementTypeHeader))
                return false;

            try
            {
                byte[] raw = reader.GetRemainingBytes();
                bool handled = false;
                var processor = new NetPacketProcessor();
                processor.SubscribeReusable<NetworkPackets.Zone.ZoneBindingAcknowledgedPacket, NetPeer>((packet, fromPeer) =>
                {
                    handled = true;
                    OnZoneBindingAcknowledged(packet, fromPeer);
                });
                processor.ReadAllPackets(new NetDataReader(raw), peer);
                return handled;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 制御パケット 1 まとまりを「進行データの保存とセットで」処理します
        /// （docs/system-gap-analysis.md 4.5）。
        ///
        /// 処理中の応答は保留し、保存が確定してから送る。保存に失敗した場合は
        /// 応答を破棄し、メモリ上の進行を保存済みの内容へ巻き戻したうえで、
        /// システムメッセージで失敗を伝える。成功したことになっている応答だけを
        /// 送らないのが目的なので、失敗時に応答を流す経路を足さないこと。
        /// </summary>
        /// <param name="fromPeer">送信元 peer。</param>
        /// <param name="dataReader">受信データ。</param>
        private static void HandleControlPackets(
            NetPeer fromPeer,
            NetDataReader dataReader,
            GatewayMetricSocket socket)
        {
            long startTimestamp = Stopwatch.GetTimestamp();
            if (TryHandleZoneBindingAcknowledgementWithoutProgress(fromPeer, dataReader))
            {
                GatewayMetrics.ControlHandlerDuration.Observe(ElapsedSeconds(startTimestamp, Stopwatch.GetTimestamp()));
                return;
            }
            if (TryBeginArtifactControlReceive(fromPeer, dataReader)) return;

            BeginControlTransaction();
            var handled = false;
            try
            {
                _currentControlDispatchSocket = socket;
                ControlProcessor.ReadAllPackets(dataReader, fromPeer);
                handled = true;
            }
            finally
            {
                // コミットと中断はどちらか一方だけを必ず 1 回通す。
                // catch で両方通ると、トランザクション深さが二重に減る。
                if (handled)
                    CommitControlTransaction(fromPeer);
                else
                    AbortControlTransaction();

                GatewayMetrics.ControlHandlerDuration.Observe(ElapsedSeconds(startTimestamp, Stopwatch.GetTimestamp()));
            }
        }

        /// <summary>
        /// Zone 由来の movement wrapper を制御パケットと同じ serializer で読みます。
        /// 進行データを変更しないため、制御トランザクションや ReliableOrdered 経路には入れません。
        /// </summary>
        private static void HandleMovementSnapshotPackets(
            NetPeer fromPeer,
            NetDataReader dataReader,
            GatewayMetricSocket socket)
        {
            _currentControlDispatchSocket = socket;
            ControlProcessor.ReadAllPackets(dataReader, fromPeer);
        }

        /// <summary>応答の保留を開始します。入れ子で呼ばれても最外側だけがコミットします。</summary>
        private static void BeginControlTransaction()
        {
            if (_controlTransactionDepth == 0)
                ResetArtifactControlTransactionState();
            _controlTransactionDepth++;
        }

        private static void CommitControlTransaction(NetPeer fromPeer)
        {
            _controlTransactionDepth--;
            if (_controlTransactionDepth > 0) return;
            CompleteArtifactControlTransaction(fromPeer);
        }

        private static void AbortControlTransaction()
        {
            _controlTransactionDepth = Math.Max(0, _controlTransactionDepth - 1);
            if (_controlTransactionDepth > 0) return;
            DeferredControlSends.Clear();
            DeferredRealtimeEffects.Discard();
            GatewayMetrics.DeferredControlSends.Set(0);
            AbortArtifactControlTransaction();
        }


        /// <summary>保留していた応答を、溜めた順にそのまま送ります。</summary>
        private static void FlushDeferredControlSends()
        {
            List<DeferredControlSend> deferredSends = DeferredControlSends.ToList();
            IReadOnlyList<DeferredRealtimeEffect> deferredEffects = DeferredRealtimeEffects.CaptureAndClear();
            DeferredControlSends.Clear();
            GatewayMetrics.DeferredControlSends.Set(0);

            _ = DeferredEffectBuffer<DeferredRealtimeEffect>.TryApplyCriticalThen(
                deferredEffects,
                IsCriticalRealtimeEffect,
                TryApplyDeferredRealtimeEffect,
                () => SendDeferredControlSends(deferredSends),
                OnDeferredRealtimeEffectException);
        }

        private static bool IsCriticalRealtimeEffect(DeferredRealtimeEffect effect)
            => effect.Kind == DeferredRealtimeEffectKind.PresenceUpsert;

        private static bool TryApplyDeferredRealtimeEffect(DeferredRealtimeEffect effect)
        {
            switch (effect.Kind)
            {
                case DeferredRealtimeEffectKind.ChatPublish:
                    PublishRealtimeChat(effect.Channel, effect.SenderUserId, effect.ZoneId,
                        effect.ZoneName, effect.Text, effect.ZoneManagerId, effect.SenderDisplayName);
                    return true;
                case DeferredRealtimeEffectKind.PartyPublish:
                    PublishPartyRealtime(effect.PartyKind, effect.PartyId, effect.UserId,
                        effect.FromUserId, effect.Revision, effect.Text, effect.AffectedUserIds, effect.SenderDisplayName);
                    return true;
                case DeferredRealtimeEffectKind.PresenceUpsert:
                    if (effect.PresenceIdentity is DeferredPresenceIdentity identity)
                    {
                        // セッションが消えた、または fencing 世代が変わった effect は古い。
                        // 現所有者を止めずに破棄する。identity が一致する場合だけ最新値を組み立てる。
                        if (!DeferredPresenceResolver.TryResolve(identity, BuildCurrentPresence, out PlayerPresence presence))
                            return true;
                        if (TryUpsertPresenceImmediate(presence, DateTime.UtcNow))
                            return true;
                        if (Sessions.TryGetSession(presence.SessionId, out GatewaySession? current) &&
                            current.OwnershipFencingToken == presence.FencingToken)
                        {
                            StopSessionAfterOwnershipLoss(current);
                        }
                        return false;
                    }
                    return false;
                default:
                    return true;
            }
        }

        private static PlayerPresence? BuildCurrentPresence(DeferredPresenceIdentity identity)
        {
            if (!string.Equals(identity.GatewayId, Identity.Id, StringComparison.Ordinal) ||
                !Sessions.TryGetSession(identity.SessionId, out GatewaySession? current) ||
                current.OwnershipFencingToken != identity.FencingToken)
                return null;

            return CreatePresence(current, DateTime.UtcNow);
        }

        private static void SendDeferredControlSends(IReadOnlyList<DeferredControlSend> sends)
        {
            foreach (DeferredControlSend deferredSend in sends)
            {
                try
                {
                    deferredSend.Peer.Send(deferredSend.Data, NetChannels.Control, DeliveryMethod.ReliableOrdered);
                    RecordPacket(GatewayMetricDirection.Out, deferredSend.Socket, NetChannels.Control, deferredSend.Data.Length,
                        deferredSend.Category);
                    deferredSend.PacketTypeRecorder.Record(deferredSend.Socket);
                }
                catch (Exception ex)
                {
                    GatewayMetrics.RecordRoutePacket(GatewayMetricDirection.Out, deferredSend.Socket,
                        deferredSend.Category, GatewayRouteOutcome.Error, deferredSend.Data.Length);
                    GatewayMetrics.RealtimeEffectFailures.WithLabels("control_send", "exception").Inc();
                    Console.Error.WriteLine($"[ERROR] Deferred control send failed: {ex.GetType().Name}");
                }
            }
        }

        private static void OnDeferredRealtimeEffectException(DeferredRealtimeEffect effect, Exception ex)
        {
            string kind = effect.Kind.ToString().ToLowerInvariant();
            GatewayMetrics.RealtimeEffectFailures.WithLabels(kind, "exception").Inc();
            Console.Error.WriteLine($"[ERROR] Deferred realtime effect failed: kind={kind}, error={ex.GetType().Name}");
        }

        /// <summary>LiteNetLib の累積通信統計を、各ソケットごとの Gauge として更新します。</summary>
        private static void UpdateNetStatistics(NetManager netManager, GatewayMetricSocket socket)
            => GatewayMetrics.UpdateNetStatistics(netManager.Statistics, socket);

        private static void UpdateZoneEventNetworkMetrics()
        {
            var policy = _zoneEventNetworkPolicy;
            GatewayMetrics.EventAssemblies.WithLabels("current").Set(policy?.CurrentAssemblies ?? 0);
            GatewayMetrics.EventAssemblies.WithLabels("peak").Set(policy?.PeakAssemblies ?? 0);
            GatewayMetrics.EventAssemblyBytes.WithLabels("current").Set(policy?.CurrentAssemblyBytes ?? 0);
            GatewayMetrics.EventAssemblyBytes.WithLabels("peak").Set(policy?.PeakAssemblyBytes ?? 0);
            GatewayMetrics.EventReorderBytes.WithLabels("current").Set(policy?.CurrentReorderBytes ?? 0);
            GatewayMetrics.EventReorderBytes.WithLabels("peak").Set(policy?.PeakReorderBytes ?? 0);
            GatewayMetrics.EventRejects.Set(policy?.RejectCount ?? 0);
            GatewayMetrics.EventExpiries.Set(policy?.ExpiryCount ?? 0);
        }

        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint milliseconds);

        /// <summary>
        /// Windows でスレッドのスリープ粒度を 1ms へ上げます。Windows 10 2004 以降は
        /// 呼び出したプロセスにだけ効く。失敗しても待ちが粗くなるだけなので続行する。
        /// </summary>
        /// <returns>粒度を上げられた場合は <c>true</c>。</returns>
        private static bool TryRaiseTimerResolution()
        {
            if (!OperatingSystem.IsWindows())
                return false;

            try
            {
                return TimeBeginPeriod(1) == 0;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        /// <summary>上げたタイマー粒度を戻します。</summary>
        private static void ReleaseTimerResolution()
        {
            try
            {
                TimeEndPeriod(1);
            }
            catch (DllNotFoundException)
            {
                // 上げられた以上は存在するが、戻せなくてもプロセス終了で解放される。
            }
        }

        /// <summary>パケット種別を追加せず、方向・ソケット・channel の低カーディナリティで通信量を記録します。</summary>
        /// <remarks>
        /// 送信は必ずここを通るため、どちらのソケットへ送ったかの記録も兼ねる。
        /// メインループがこの周の終わりに TriggerUpdate するかの判断に使う。
        /// </remarks>
        private static void RecordPacket(
            GatewayMetricDirection direction,
            GatewayMetricSocket socket,
            byte channel,
            int byteCount,
            GatewayRouteCategory? category = null)
        {
            if (direction == GatewayMetricDirection.Out)
            {
                if (socket == GatewayMetricSocket.Client)
                    _clientFlushPending = true;
                else
                    _zoneFlushPending = true;
            }

            GatewayMetrics.RecordPacket(direction, socket, channel, byteCount);
            GatewayMetrics.RecordRoutePacket(
                direction,
                socket,
                category ?? GatewayMetrics.CategoryForChannel(channel),
                GatewayRouteOutcome.Ok,
                byteCount);
        }

        /// <summary>peer が接続している Gateway 側 UDP ソケットを返します。</summary>
        private static GatewayMetricSocket SocketTypeForPeer(NetPeer peer)
            => ZonePeers.Contains(peer) ? GatewayMetricSocket.Zone : GatewayMetricSocket.Client;

        /// <summary>Stopwatch の tick 差分を秒へ変換します。</summary>
        private static double ElapsedSeconds(long startTimestamp, long endTimestamp)
            => (endTimestamp - startTimestamp) / (double)Stopwatch.Frequency;

        /// <summary>
        /// 切断 peer に属するセッション・ゾーン・保留転送・中継リンクを整合性を保って一括解除します。
        /// </summary>
        /// <param name="peer">通信相手の peer。</param>
        private static void RemovePeer(NetPeer peer)
        {
            OnRemoteTransferPeerLost(peer);
            PendingZoneEventCapabilityActivations.Remove(peer);
            InvalidateZoneEventCapability(peer);
            RemoveDeferredRemoteExhaustedDisconnect(peer);
            foreach(GatewaySession recoverySession in _gatherPermitRecovery?.TargetSessions.Where(session=>ReferenceEquals(session.ClientPeer,peer)).ToArray()??[])
            {
                _gatherPermitRecovery?.RemoveTarget(recoverySession);
                _remoteLifecycle?.Disconnect(recoverySession);
            }
            foreach(KeyValuePair<GatewaySession,GatewayFreshAuthPlacementDrainCoordinator.IncomingLease> pair in FreshAuthDrainSessions.Where(value=>ReferenceEquals(value.Key.ClientPeer,peer)).ToArray())
            {
                FreshAuthDrainSessions.Remove(pair.Key);
                _remoteLifecycle?.CancelSession(pair.Key);
                pair.Value.Dispose();
            }
            // ログ間引き状態は peer 単位のため、切断時に破棄して再接続の繰り返しで辞書が肥大しないようにする。
            LastNoRouteLogByPeer.Remove(peer.Id);
            SuppressedNoRouteCountByPeer.Remove(peer.Id);
            ZonePeers.Remove(peer);

            if (SessionsByClient.TryGetValue(peer, out GatewaySession? session))
            {
                if (!TryDetachRetainedNormalReplacementSourceClient(session))
                {
                    if (session.IsRecovering)
                    {
                        GatewayMetrics.SessionRecoveryError.Inc();
                        session.RecoveryStartTimeTicks = 0;
                        InvalidatePendingZoneQuery(session.SessionId);
                        RemoveRecoveryPendingHandoffs(session);
                        ClearRecovery(session);
                    }

                    TerminateSession(session);
                }
            }
            else
            {
                _remoteLifecycle?.CancelPeer(peer);
                foreach(PendingNormalReplacement replacement in PendingNormalReplacements.Values)
                    if(ReferenceEquals(replacement.Peer,peer))
                    {
                        if(replacement.StagedSession is GatewaySession staged)
                        {
                            if(replacement.Successor is not null) TerminateSession(staged);
                            else _remoteLifecycle?.CancelSession(staged);
                        }
                        replacement.StagedSession=null; replacement.AdmissionStarted=false; replacement.Successor?.Dispose(); replacement.Successor=null; replacement.SuccessorReadyToComplete=false;
                    }
            }

            if (ZoneIdsByPeer.Remove(peer, out var zoneId))
            {
                if (ZonesByPeer.TryGetValue(peer, out ZoneConnection? invalidatedZone)) Volatile.Write(ref invalidatedZone.RegistrationIsCurrent, 0);
                ZonesByPeer.Remove(peer);
                ForgetZoneEntityBindings(peer);
                ZoneConnection? removedZone = null;
                bool removedCurrentZoneId = false;
                if (ZonesById.TryGetValue(zoneId, out var indexedZone) &&
                    indexedZone.Peer == peer)
                {
                    ZonesById.Remove(zoneId);
                    removedZone = indexedZone;
                    removedCurrentZoneId = true;
                }

                if (removedZone == null)
                    removedZone = ZonesByAddress.Values.FirstOrDefault(zone => zone.Peer == peer);

                if (removedZone != null)
                {
                    // A replacement may already own this routing id.  An old peer's later disconnect must
                    // never remove that replacement from the topology cache.
                    if (removedCurrentZoneId)
                        GhostTopology?.RemoveZone(removedZone.ZoneId);
                    if (!string.IsNullOrWhiteSpace(removedZone.ZoneName) &&
                        ZonesByName.TryGetValue(removedZone.ZoneName, out var namedZone) &&
                        namedZone.Peer == peer)
                        ZonesByName.Remove(removedZone.ZoneName);

                    if (!string.IsNullOrWhiteSpace(removedZone.ZoneManagerId) &&
                        ZonesByManagerId.TryGetValue(removedZone.ZoneManagerId, out ZoneConnection? managerZone) &&
                        ReferenceEquals(managerZone, removedZone))
                        ZonesByManagerId.Remove(removedZone.ZoneManagerId);
                }

                (string Ip, int Port) addressKey = (peer.Address.ToString(), peer.Port);
                if (ZonesByAddress.TryGetValue(addressKey, out ZoneConnection? addressZone) &&
                    (removedZone is null ? ReferenceEquals(addressZone.Peer, peer) : ReferenceEquals(addressZone, removedZone)))
                    ZonesByAddress.Remove(addressKey);

                foreach (var activeSession in Sessions.AllSessions)
                {
                    if (activeSession.ZonePeer == peer)
                    {
                        activeSession.ZonePeer = null;
                        // A committed remote C2 is the source of truth while a same-generation Zone peer
                        // reauthenticates. Recovery would allocate a second placement and lose the immutable
                        // source that normal replacement must Close. The commit replay on the new current peer
                        // restores routing only after its exact receipt; a generation change remains Recovery.
                        bool frozenRemoteSource=_security?.ProgressMode==GatewayProgressMode.Remote &&
                            _zoneEventRuntime?.TryGetFrozenActiveAdmission(activeSession,out _) == true;
                        if(!frozenRemoteSource) BeginRecovery(activeSession, removedZone);
                    }

                    if (activeSession.PendingTransferZonePeer == peer)
                    {
                        if (!HasDedicatedRemoteTransferObligation(activeSession))
                        {
                            if (activeSession.IsRecovering && activeSession.ZonePeer == null)
                                ScheduleRecoveryRetry(activeSession, removedZone?.ZoneManagerId ?? activeSession.RecoveryAttemptZoneManagerId);
                            else
                            {
                                activeSession.IsTransferPending = false;
                                activeSession.PendingTransferPayloads.Clear();
                                ClearPendingTransfer(activeSession);
                            }
                        }
                    }

                    if (activeSession.PrewarmZonePeer == peer)
                    {
                        activeSession.PrewarmZonePeer = null;
                        activeSession.PrewarmZoneId = -1;
                        activeSession.PrewarmZoneName = string.Empty;
                    }

                    if (activeSession.RetiringZonePeer == peer)
                    {
                        activeSession.RetiringZonePeer = null;
                        activeSession.RetiringZoneUntilUtc = DateTime.MinValue;
                    }
                }
            }

            OutboundZonePeers.Remove(peer);
            OutboundZoneHelloSent.Remove(peer);
            PendingGatherRecoveryControlZones.Remove(peer);

            // 登録前にアウトバウンド接続が切れた場合、待機中セッションを拒否する
            if (PendingHandoffs.Remove(peer, out var pendingList))
            {
                PendingZonesByAddress.Remove((peer.Address.ToString(), peer.Port));
                foreach (var pending in pendingList)
                {
                    if (!IsPendingJoinCurrent(pending))
                        continue;
                    if (pending.IsInitialJoin)
                        RejectSession(pending.Session, "Zone connection failed.");
                    else if (pending.IsRecovery)
                        ScheduleRecoveryRetry(pending.Session, pending.Session.RecoveryAttemptZoneManagerId);
                    else
                    {
                        pending.Session.IsTransferPending = false;
                    }
                }
            }

            // 登録前にアウトバウンド接続が切れた場合、待機中の NPC 転送は届け先が無いため破棄する
            if (PendingNpcRelays.Remove(peer, out var pendingNpcList))
            {
                PendingZonesByAddress.Remove((peer.Address.ToString(), peer.Port));
                Console.WriteLine($"NpcTransfer: zone connection failed while {pendingNpcList.Count} entity(ies) were queued; dropping.");
            }

            PeerManager.UnlinkAll(peer);
        }

        /// <summary>
        /// 同じゾーンへ重複通知しないよう送信済み集合を確認してから、セッション退出を伝えます。
        /// </summary>
        /// <param name="zonePeer">通信相手の peer。</param>
        /// <param name="sessionId">対象セッションの ID。</param>
        /// <param name="notified">notified。</param>
        private static void NotifyClientLeave(NetPeer? zonePeer, string sessionId, HashSet<NetPeer> notified)
        {
            if (zonePeer == null || !notified.Add(zonePeer))
                return;

            SendControl(zonePeer, new ClientLeavePacket { SessionId = sessionId });
        }

        private static PendingJoin CapturePendingJoinFence(PendingJoin pending) => pending with
        {
            SessionGeneration = pending.Session.RemoteAttemptGeneration,
            OwnerFencingToken = pending.Session.OwnershipFencingToken
        };

        private static bool IsPendingJoinCurrent(PendingJoin pending) =>
            !IsNormalDisconnectPending(pending.Session) && IsCurrentSessionReference(pending.Session) &&
            pending.Session.RemoteAttemptGeneration == pending.SessionGeneration &&
            pending.Session.OwnershipFencingToken == pending.OwnerFencingToken &&
            pending.OwnerFencingToken > 0;

        /// <summary>source local を目的地 frame に一度だけ射影し、速度は局所ベクトルのまま保ちます。</summary>
        private static bool TryTranslateJoin(PendingJoin pending, ZoneConnection target,
            out float spawnX, out float spawnY, out float spawnZ)
        {
            if (!HasFinitePlayerTransferState(pending.SpawnX, pending.SpawnY, pending.SpawnZ,
                    pending.VelocityX, pending.VelocityY, pending.VelocityZ))
            {
                spawnX = spawnY = spawnZ = default;
                return false;
            }
            ZoneCoordinateFrame source = pending.SourceFrame ?? target.CoordinateFrame;
            return source.TryTranslateTo(target.CoordinateFrame, pending.SpawnX, pending.SpawnY, pending.SpawnZ,
                out spawnX, out spawnY, out spawnZ);
        }

        /// <summary>NPC の位置だけを目的地 local へ射影し、速度・寿命・戦闘状態を保持します。</summary>
        private static bool TryTranslateNpc(NpcTransferPacket source, ZoneCoordinateFrame sourceFrame,
            ZoneConnection target, out NpcTransferPacket translated)
        {
            if (!HasFiniteNpcTransferState(source))
            {
                translated = null!;
                return false;
            }
            translated = CopyNpcTransfer(source);
            if (!sourceFrame.TryTranslateTo(target.CoordinateFrame, source.SpawnX, source.SpawnY, source.SpawnZ,
                    out float x, out float y, out float z))
                return false;
            translated.SpawnX = x;
            translated.SpawnY = y;
            translated.SpawnZ = z;
            return true;
        }

        private static NpcTransferPacket CopyNpcTransfer(NpcTransferPacket source) => new()
        {
            TargetZoneName = source.TargetZoneName, EntityType = source.EntityType,
            SpawnX = source.SpawnX, SpawnY = source.SpawnY, SpawnZ = source.SpawnZ,
            VelocityX = source.VelocityX, VelocityY = source.VelocityY, VelocityZ = source.VelocityZ,
            RemainingLifetimeSec = source.RemainingLifetimeSec, CurrentHealth = source.CurrentHealth,
            ProjectileDamage = source.ProjectileDamage, ProjectileFaction = source.ProjectileFaction,
        };

        /// <summary>アウトバウンドゾーン接続の完了を待つセッション。初回参加か転送かを区別する。</summary>
        private readonly record struct PendingJoin(
            GatewaySession Session,
            bool IsInitialJoin,
            float SpawnX = 0f,
            float SpawnY = 0f,
            float SpawnZ = 0f,
            float VelocityX = 0f,
            float VelocityY = 0f,
            float VelocityZ = 0f,
            bool IsPrewarm = false,
            bool IsRecovery = false,
            int RecoveryGeneration = 0,
            /// <summary>初回参加で接続に失敗したゾーンの ZoneManager ID。再問い合わせで除外する。</summary>
            IReadOnlyList<string>? FailedZoneManagerIds = null,
            long SessionGeneration = 0,
            long OwnerFencingToken = 0,
            ZoneCoordinateFrame? SourceFrame = null);

        private readonly record struct PendingNpcRelay(NpcTransferPacket Packet, ZoneCoordinateFrame SourceFrame);

        private readonly record struct NpcZoneQueryResult(
            NpcTransferPacket Packet,
            int SourceZoneId,
            string SourceZoneName,
            ZoneCoordinateFrame SourceFrame,
            ZoneInfo? ZoneInfo,
            string? Error);

        private readonly record struct ZoneQueryResult(
            PendingJoin Pending,
            NetPeer? SourceZonePeer,
            ZoneQueryFence Fence,
            ZoneInfo? ZoneInfo,
            string? Error);
    }
}
