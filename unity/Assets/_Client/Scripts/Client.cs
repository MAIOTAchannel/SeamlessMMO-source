// Client.cs
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using NetworkPackets.Movement;
using NetworkPackets.Entity;
using NetworkPackets.Combat;
using NetworkPackets.Zone;
using UnityEngine;

public class Client : NetworkManagerBase
{
    /// <summary>
    /// Gateway 接続先の既定値。実際の接続先は <see cref="NetworkEndpointConfig"/> が
    /// 起動引数・環境変数から解決するため、成果物にはこの開発用既定値しか残らない
    /// （docs/system-gap-analysis.md 4.1）。
    /// </summary>
    private const string DefaultGatewayHost = "192.168.0.71"; // k3s Node IP (default for LAN testing)
    private const int DefaultGatewayPort = 9050;
    private const string DefaultGatewayConnectionKey = NetworkEndpointConfig.DevConnectionKey;

    [Header("Gateway")]
    [Tooltip("Gateway の既定ホスト。起動引数または環境変数が指定されている場合はそちらを優先する")]
    [SerializeField] private string gatewayHost = DefaultGatewayHost;
    [Tooltip("Gateway の既定ポート。起動引数または環境変数が指定されている場合はそちらを優先する")]
    [SerializeField] private int gatewayPort = DefaultGatewayPort;
    [Tooltip(
        "LiteNetLib の接続キー（秘密ではなくプロトコル定数）。"
        + "-connectionKey / GATEWAY_CONNECTION_KEY で上書きできる")]
    [SerializeField] private string gatewayConnectionKey = DefaultGatewayConnectionKey;

    /// <summary>認証成功後、SessionAccepted を待つ上限秒数。</summary>
    private const float SessionHandshakeTimeoutSec = 10f;

    private const string VisibilityDistancePreference = "Network.OtherPlayerVisibilityDistance";
    private const string MaxOtherPlayersPreference = "Network.MaxVisibleOtherPlayers";

    // 入力送信の間引き設定。
    // サーバーtick(30Hz)に合わせて、入力が変化していない間は 1/30 秒に 1 回まで（移動・ジャンプ中）、
    // 完全アイドル時は 1 秒に 1 回のキープアライブまで間引く。入力が変化した瞬間は間引かず即送信する。
    // MoveInputPacket は Unreliable のため、変化エッジ（特にキー解放→ゼロ入力）が単発ロスすると
    // サーバーが古い非ゼロ入力を適用し続けてしまう。これを補償するため、変化から
    // InputChangeRedundancySec の間はアイドル状態でも 30Hz の冗長送信を続け、ロスしても約 33ms で回復させる。
    private const float MoveInputSendIntervalSec = 1f / 30f;
    private const float IdleKeepAliveIntervalSec = 1f;
    private const float InputChangeRedundancySec = 0.3f;
    private const float MoveInputChangeEpsilonSqr = 0.0001f;

    // 左クリック連打防止のクライアント側クールダウン。サーバー側にも同値のクールダウンがあるため、
    // ここでの目的は主に無駄な送信の抑制（サーバー側は最終防衛ラインとして別途判定する）。
    private const float AttackCooldownSec = 0.3f;
    private const float DodgeCooldownSec = 0.75f;

    [Header("Login")]
    [Tooltip("AuthServer の既定接続先。-authServer / SEAMLESS_AUTH_SERVER で上書きできる")]
    [SerializeField] private string authServerAddress = "https://auth.mmo.lan"; // LAN FQDN for k3s ingress
    [Tooltip(
        "AuthServer の自己署名証明書をピン留めする SHA-256 指紋（コロン区切り可）。"
        + "-authCertSha256 / SEAMLESS_AUTH_CERT_SHA256 で上書きできる。パブリック CA 証明書運用では空のままにする")]
    [SerializeField] private string authServerPinnedCertSha256 = string.Empty;
    [Tooltip("ログイン画面の初期値。skipTitleScreen 時はこの値でそのままログインする")]
    [SerializeField] private string username = "Player1";
    // skipTitleScreen 時に使うパスワード。シーンやビルドに焼き込まないため直列化せず、
    // -password / SEAMLESS_PASSWORD で渡す。エディタ上だけは開発用の既定値で自動ログインできる。
    private string password = string.Empty;
#if UNITY_EDITOR
    private const string EditorDevelopmentPassword = "password123";
#endif
    [Tooltip("未登録ユーザーの場合にアカウントを自動作成する（skipTitleScreen 時のみ有効）")]
    [SerializeField] private bool autoRegister = true;
    [Tooltip("AuthServer を使わず固定の dev-token で接続する（Gateway 側のフォールバックが有効な場合のみ）")]
    [SerializeField] private bool useDevToken = false;
    [Tooltip("スタート画面・ログイン画面を出さず、上の username と -password / SEAMLESS_PASSWORD で自動ログインする（自動化・多重起動用）")]
    [SerializeField] private bool skipTitleScreen = false;
    [Tooltip("接続時に要求するゾーン名。空欄なら従来の初期ゾーンIDを使用する")]
    [SerializeField] private string initialZoneName = string.Empty;

    private string _userId = string.Empty;
    private string _authToken = string.Empty;
    private TaskCompletionSource<string> _sessionHandshake;
    private readonly ClientProgressCommandState _progressCommands = new();
    private readonly ClientGuildCommandState _guildCommands = new();
    private ClientGuildIdentity _guildAcceptedIdentity;
    private int _guildAcceptedGeneration;
    private int _guildReplayGeneration;
    // v1 guild packets are only accepted after an explicit non-v2 SessionAccepted on this attempt.
    // Keeping this binding separate from the v2 command identity prevents a legacy callback from
    // acquiring authority during a v2 reconnect or before admission completes.
    private NetPeer _legacyGuildAcceptedPeer;
    private int _legacyGuildAcceptedGeneration;
    private int _progressConnectionGeneration;
    private int _progressAcceptedGeneration;
    private bool _progressRecoveryRequired;
    private ProgressStateBatchBeginPacket _openProgressBatch;
    private ProgressStateBatchBeginPacket _completedProgressBatch;
    private long _progressExpectedBatchSequence = 1;
    private enum ProgressBatchSequenceExhaustionCause { None, Command, Invalidation, Admission }

    // BatchSequence is inclusive through Int64.MaxValue. Its final successful End exhausts this connection generation.
    private bool _progressBatchSequenceExhausted;
    private ProgressBatchSequenceExhaustionCause _progressBatchSequenceExhaustionCause;
    private readonly Dictionary<string, int> _progressPacketBudget = new(StringComparer.Ordinal);
    private ProgressReconnectAttempt _progressReconnect;

    private const int SessionRetiringMaxRetries = 12;
    private const float SessionRetiringMaxDelaySeconds = 4f;
    private int _sessionRetiringRetries;
    private float _sessionRetiringRetryAt = -1f;

    private void SendProgressSessionHello(NetPeer peer, ProgressReconnectAttempt reconnect)
    {
        SendControlPacket(peer, new SessionHello2Packet
        {
            ProtocolVersion = ClientProgressCommandState.ProtocolVersion,
            UserId = reconnect.UserId,
            AuthToken = reconnect.AuthToken,
            InitialZoneId = 1,
            InitialZoneName = initialZoneName,
        });
    }

    private sealed class ProgressReconnectAttempt
    {
        public int Generation;
        public string UserId;
        // memory-only: never copied to pending, diagnostics or documentation.
        public string AuthToken;
        public TaskCompletionSource<string> Completion;
        public NetPeer Peer;
    }

    /// <summary>セッション開始処理の進行状況。</summary>
    public enum SessionState
    {
        /// <summary>まだ何も要求していない（スタート画面表示中）。</summary>
        Idle,

        /// <summary>AuthServer へ問い合わせ中。</summary>
        SigningIn,

        /// <summary>Gateway へ接続し、SessionAccepted を待っている。</summary>
        Connecting,

        /// <summary>セッション確立済み。</summary>
        Connected,

        /// <summary>直前の試行が失敗した。ログイン画面から再試行できる。</summary>
        Failed,

        /// <summary>通常 progress 接続が切れ、pending を保持した明示再接続待ち。</summary>
        Disconnected,
    }

    /// <summary>セッション開始の結果。</summary>
    public sealed class SessionStartResult
    {
        /// <summary>セッションを確立できたか。</summary>
        public bool Success { get; set; }

        /// <summary>失敗理由（画面へそのまま出す）。</summary>
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>現在のセッション開始状況。</summary>
    public SessionState CurrentSessionState { get; private set; } = SessionState.Idle;

    /// <summary>Progress Service を使う取引実証接続か。起動時にだけ決定します。</summary>
    public bool TradeProofEnabled { get; private set; }

    /// <summary>認証済みユーザー ID。取引実証 UI の接続証跡表示だけに使います。</summary>
    public string AuthenticatedUserId => _userId;

    /// <summary>
    /// Client 自身が SessionAccepted を反映した後に発火します。追加機能は processor へ同型 packet を
    /// 重複登録せず、この event を購読することでハンドシェイク処理を上書きしません。
    /// </summary>
    public event Action<SessionAcceptedPacket> TradeSessionAccepted;

    /// <summary>通常・legacy・取引実証を問わず、Gateway がセッションを受理した後に発火します。</summary>
    public event Action<SessionAcceptedPacket> SessionAccepted;

    /// <summary>
    /// Gateway が canonical state packet 群を reliable ordered で適用した直後に、対応する通常 command の
    /// terminal を通知します。UI は要求時ではなくこの通知でだけ成否を確定します。
    /// </summary>
    public event Action<ClientProgressPendingCommand, ProgressTerminalPacket> ProgressCommandCompleted;
#if DEVELOPMENT_BUILD
    public bool DevelopmentDropNextGatherTerminal { get; set; }
    public event Action<ClientProgressPendingCommand, ProgressTerminalPacket> DevelopmentGatherTerminalDropped;
#endif
    public event Action<ClientGuildPendingCommand, GuildTerminal2Packet> GuildCommandCompleted;

    /// <summary>現在保持している通常 progress command。戻り値は defensive copy です。</summary>
    public ClientProgressPendingCommand PendingProgressCommand => _progressCommands.PendingCommand;
    public ClientGuildPendingCommand PendingGuildCommand => _guildCommands.PendingCommand;
    public bool RecoveryRequired => _progressRecoveryRequired;

    /// <summary>ログイン画面を出さずに自動ログインする設定か。</summary>
    public bool SkipTitleScreen => skipTitleScreen;

    /// <summary>ログイン画面の初期値として使うユーザー名。</summary>
    public string ConfiguredUsername => username;

    /// <summary>解決済みの AuthServer 接続先（ログイン画面の接続先表示用）。</summary>
    public string AuthServerAddress => authServerAddress;

    private NetPeer serverPeer;
    private bool _dispatchingZoneFrame;
    internal bool IsDispatchingZoneFrame => _dispatchingZoneFrame;
    /// <summary>診断HUD用の接続状態。</summary>
    public bool IsConnected => serverPeer != null && serverPeer.ConnectionState == LiteNetLib.ConnectionState.Connected;
    /// <summary>診断HUD用の往復遅延。未接続時は -1。</summary>
    public int PingMilliseconds => serverPeer != null ? serverPeer.Ping : -1;

    /// <summary>
    /// 管理コンソールの要求を、通常ログインで確立した Gateway セッションへ送ります。
    /// 管理者かどうかはこのクライアントでは決めず、Gateway が認証済みの本人性で判定します。
    /// </summary>
    public bool TrySendAdminRequest(AdminRequestPacket packet)
    {
        if (packet == null || TradeProofEnabled || CurrentSessionState != SessionState.Connected ||
            serverPeer == null || serverPeer.ConnectionState != ConnectionState.Connected)
            return false;

        SendControlPacket(serverPeer, packet);
        return true;
    }

    /// <summary>proof 接続で許可する送信は trade hello と trade envelope だけです。</summary>
    public bool IsOutboundPacketAllowed(object packet)
        => !TradeProofEnabled || packet is SessionHelloTradePacket || packet is TradeEnvelopeRequestPacket;

    /// <summary>proof 中の旧 progress control packet を送信境界で fail-close します。</summary>
    public new void SendControlPacket<T>(NetPeer peer, T packet) where T : class, new()
    {
        if (!IsOutboundPacketAllowed(packet))
            return;

        base.SendControlPacket(peer, packet);
    }

    /// <summary>proof 中の旧 gameplay packet を送信境界で fail-close します。</summary>
    public new void SendObject(NetPeer peer, object packet, DeliveryMethod method)
    {
        if (!IsOutboundPacketAllowed(packet))
            return;

        base.SendObject(peer, packet, method);
    }

    /// <summary>型付き gameplay 送信にも proof の fail-close を適用します。</summary>
    public new void SendObject<T>(NetPeer peer, T packet, DeliveryMethod method) where T : class, new()
    {
        if (!IsOutboundPacketAllowed(packet))
            return;

        base.SendObject(peer, packet, method);
    }

    /// <summary>
    /// 14 種の通常 progress command を、accepted metadata と一緒に exact bytes へ凍結して送信します。
    /// pending がある、接続中、または本人性が未確定の場合は新たな要求を送信しません。
    /// </summary>
    public bool TrySendProgressCommand<T>(string operation, T packet)
        where T : class, IClientProgressCommandPacket, new()
    {
        if (TradeProofEnabled || _progressRecoveryRequired || _progressBatchSequenceExhausted || CurrentSessionState != SessionState.Connected ||
            _progressAcceptedGeneration != _progressConnectionGeneration || packet == null || serverPeer == null ||
            serverPeer.ConnectionState != LiteNetLib.ConnectionState.Connected ||
            !IsValidProgressRequest(operation, packet))
            return false;

        ClientProgressIdentity identity = CurrentProgressIdentity();
        if (!_progressCommands.TryGetNextMetadata(identity, out ClientProgressCommandMetadata metadata))
            return false;

        packet.ProtocolVersion = metadata.ProtocolVersion;
        packet.CommandEpoch = metadata.CommandEpoch;
        packet.Sequence = metadata.Sequence;
        packet.ExpectedProgressRevision = metadata.ExpectedProgressRevision;

        byte[] frozenBytes;
        try
        {
            frozenBytes = SerializeControlPacket(packet);
        }
        catch
        {
            return false;
        }
        if (frozenBytes == null || frozenBytes.Length is 0 or > 4096)
            return false;
        if (!_progressCommands.TryFreezePending(identity, operation, metadata, frozenBytes, out _,
                packet is GatherRequestPacket gather ? gather.GatherNodeId : null))
            return false;

        SendFrozenProgressCommand(serverPeer, frozenBytes);
        return true;
    }

#if DEVELOPMENT_BUILD
    /// <summary>Negative acceptance only: resend the exact pending Gather bytes after a transient Gateway lane refusal.</summary>
    public bool TryDevelopmentResendPendingGather(string gatherNodeId, long commandEpoch, long sequence)
    {
        if (!IsRemoteProgressSessionActive || serverPeer == null ||
            serverPeer.ConnectionState != LiteNetLib.ConnectionState.Connected ||
            !IsCurrentProgressAttemptPeer(serverPeer) || string.IsNullOrWhiteSpace(gatherNodeId))
            return false;

        ClientProgressIdentity identity = CurrentProgressIdentity();
        ClientProgressPendingCommand pending = _progressCommands.PendingCommand;
        if (pending == null || pending.Operation != "Gather" || !pending.Identity.Equals(identity) ||
            pending.Metadata.CommandEpoch != commandEpoch || pending.Metadata.Sequence != sequence ||
            !_progressCommands.TryGetPendingForResume(identity, out byte[] frozenBytes))
            return false;

        byte[] expectedBytes;
        try
        {
            expectedBytes = SerializeControlPacket(new GatherRequestPacket
            {
                GatherNodeId = gatherNodeId,
                ProtocolVersion = pending.Metadata.ProtocolVersion,
                CommandEpoch = pending.Metadata.CommandEpoch,
                Sequence = pending.Metadata.Sequence,
                ExpectedProgressRevision = pending.Metadata.ExpectedProgressRevision,
            });
        }
        catch { return false; }
        if (frozenBytes.Length != expectedBytes.Length) return false;
        for (int i = 0; i < frozenBytes.Length; i++)
            if (frozenBytes[i] != expectedBytes[i]) return false;

        SendFrozenProgressCommand(serverPeer, frozenBytes);
        return true;
    }
#endif

    private byte[] SerializeControlPacket<T>(T packet) where T : class, new()
    {
        writer.Reset();
        processor.Write(writer, packet);
        var result = new byte[writer.Length];
        Buffer.BlockCopy(writer.Data, 0, result, 0, writer.Length);
        return result;
    }

    private static void SendFrozenProgressCommand(NetPeer peer, byte[] serializedBytes)
    {
        if (peer != null && serializedBytes != null && serializedBytes.Length > 0 &&
            peer.ConnectionState == LiteNetLib.ConnectionState.Connected)
            peer.Send(serializedBytes, ControlChannel, DeliveryMethod.ReliableOrdered);
    }

    private ClientProgressIdentity CurrentProgressIdentity() => new(_userId, SessionId);

    internal bool IsCurrentGuildBinding(NetPeer peer, ClientGuildIdentity identity, int generation)
        => !TradeProofEnabled && CurrentSessionState == SessionState.Connected && serverPeer == peer &&
           _guildAcceptedGeneration == _progressConnectionGeneration && generation == _guildAcceptedGeneration &&
           _guildAcceptedIdentity.Equals(identity) && IsCurrentProgressAttemptPeer(peer);

    internal bool IsCurrentLegacyGuildBinding(NetPeer peer)
        => !TradeProofEnabled && CurrentSessionState == SessionState.Connected && serverPeer == peer &&
           _legacyGuildAcceptedPeer == peer && _legacyGuildAcceptedGeneration == _progressConnectionGeneration &&
           IsCurrentProgressAttemptPeer(peer);

    internal bool TryFreezeAndSendGuildCommand<T>(ClientGuildIdentity identity, int generation, string operation,
        string operationId, T packet) where T : class, new()
    {
        if (!IsCurrentGuildBinding(serverPeer, identity, generation) || packet == null)
            return false;
        byte[] bytes;
        try { bytes = SerializeControlPacket(packet); }
        catch { return false; }
        if (!_guildCommands.TryFreeze(identity, generation, operation, operationId, bytes, out _))
            return false;
        SendFrozenProgressCommand(serverPeer, bytes);
        return true;
    }

    internal bool TryReplayGuildCommand(ClientGuildIdentity identity, int generation)
    {
        if (_guildReplayGeneration == generation || !IsCurrentGuildBinding(serverPeer, identity, generation) ||
            !_guildCommands.TryGetReplay(identity, generation, out byte[] bytes))
            return false;
        SendFrozenProgressCommand(serverPeer, bytes);
        _guildReplayGeneration = generation;
        return true;
    }

    internal bool TryCompleteGuildCommand(NetPeer peer, ClientGuildIdentity identity, int generation,
        GuildTerminal2Packet terminal, bool stateKnown, string stateSourceOperationId, out ClientGuildPendingCommand completed)
    {
        completed = null;
        if (!IsCurrentGuildBinding(peer, identity, generation) ||
            !_guildCommands.TryComplete(identity, generation, terminal, stateKnown, stateSourceOperationId, out completed))
            return false;
        GuildCommandCompleted?.Invoke(completed, terminal);
        return true;
    }

    // Test-only failure injection is evaluated during preparation, before the closed swap begins.
    // The final swap itself contains no extension point.
    internal static int ProgressPrepareFailureOrdinalForTests;
    internal static bool ProgressPrepareFailureThrowsForTests;

    private bool TryGetRuntimeProgressSystems(
        out ClientInventorySystem inventory,
        out ClientStatusSystem status,
        out ClientQuestSystem quest,
        out ClientSkillSystem skill)
    {
        inventory = GetComponent<ClientInventorySystem>();
        status = GetComponent<ClientStatusSystem>();
        quest = GetComponent<ClientQuestSystem>();
        skill = GetComponent<ClientSkillSystem>();
        return inventory != null && status != null && quest != null && skill != null;
    }

    private bool TryGetProgressStages(out List<IClientProgressStateStage> stages)
    {
        stages = null;
        if (!TryGetRuntimeProgressSystems(out ClientInventorySystem inventory, out ClientStatusSystem status, out ClientQuestSystem quest, out ClientSkillSystem skill))
            return false;
        stages = new List<IClientProgressStateStage>(4) { inventory, status, quest, skill };
        return true;
    }

    private bool BeginProgressStages(NetPeer peer, bool fullSnapshot)
    {
        if (!TryGetProgressStages(out List<IClientProgressStateStage> stages))
            return false;
        foreach (IClientProgressStateStage stage in stages) stage.BeginProgressStage(peer, _progressConnectionGeneration, fullSnapshot);
        return true;
    }
    private void DiscardProgressStages()
    {
        if (!TryGetProgressStages(out List<IClientProgressStateStage> stages))
            return;
        foreach (IClientProgressStateStage stage in stages) stage.DiscardProgressStage();
    }
    private bool ValidateProgressStages(ProgressStateBatchBeginPacket batch, out string error)
    {
        bool fullSnapshot = batch.Kind == 1;
        if (!TryGetProgressStages(out List<IClientProgressStateStage> stages))
        {
            error = "runtime progress system が不完全です。";
            return false;
        }
        foreach (IClientProgressStateStage stage in stages) if (!stage.ValidateProgressStage(fullSnapshot, out error)) return false;
        if (!ValidateBatchCounts(stages, batch, out error)) return false;
        if (fullSnapshot || batch.Kind == 3) { error = string.Empty; return true; }
        foreach (string domain in ExpectedDomains(batch.Operation, batch.ChangedDomainMask))
            if (!stages.Exists(stage => stage.HasStagedDomain(domain))) { error = $"{domain} state が command result にありません。"; return false; }
        error = string.Empty; return true;
    }
    private bool CommitProgressStages()
    {
        try
        {
            if (!TryGetRuntimeProgressSystems(out ClientInventorySystem inventory, out ClientStatusSystem status, out ClientQuestSystem quest, out ClientSkillSystem skill))
                return false;
            if (!inventory.TryPrepareProgressReplacement(out var inventoryReplacement, out _))
                return false;
            if (ShouldFailProgressPreparationForTests(1))
                return false;
            if (!status.TryPrepareProgressReplacement(out var statusReplacement, out _))
                return false;
            if (ShouldFailProgressPreparationForTests(2))
                return false;
            if (!quest.TryPrepareProgressReplacement(out var questReplacement, out _))
                return false;
            if (ShouldFailProgressPreparationForTests(3))
                return false;
            if (!skill.TryPrepareProgressReplacement(out var skillReplacement, out _))
                return false;
            if (ShouldFailProgressPreparationForTests(4))
                return false;

            // Closed dispatch: only these four concrete systems enter the live swap.  Their
            // bodies contain field/reference assignments only and cannot call arbitrary stages.
            inventory.CommitPreparedProgressReplacement(inventoryReplacement);
            status.CommitPreparedProgressReplacement(statusReplacement);
            quest.CommitPreparedProgressReplacement(questReplacement);
            skill.CommitPreparedProgressReplacement(skillReplacement);

            try
            {
                inventory.PublishPreparedProgressReplacement(inventoryReplacement);
                status.PublishPreparedProgressReplacement(statusReplacement);
                quest.PublishPreparedProgressReplacement(questReplacement);
                skill.PublishPreparedProgressReplacement(skillReplacement);
            }
            catch
            {
                return false;
            }

            DiscardProgressStages();
            return true;
        }
        catch
        {
            // Validation and replacement construction are allowed to fail, but neither may
            // mutate live state.  The caller latches recovery and discards every stage.
            return false;
        }
    }

    private static bool ShouldFailProgressPreparationForTests(int ordinal)
    {
        if (ProgressPrepareFailureOrdinalForTests != ordinal)
            return false;
        if (ProgressPrepareFailureThrowsForTests)
            throw new InvalidOperationException("Progress prepare failure injected by test.");
        return true;
    }
    private static string[] ExpectedDomains(string operation, int changedDomainMask)
    {
        if (string.IsNullOrEmpty(operation)) return DomainsFromMask(changedDomainMask);
        return operation switch
        {
        "UseItem" or "DiscardItem" => new[] { "Inventory" },
        // The exact mask is admitted separately. Include every admitted Quest/Compendium
        // domain in the stage-presence check before the atomic replacement is published.
        "Craft" or "Gather" or "Equip" => DomainsFromMask(changedDomainMask),
        "Unequip" => new[] { "Equipment", "Inventory" },
        "Buy" or "Sell" => new[] { "Inventory", "Wallet" },
        "SetCharacterClass" => new[] { "Status" },
        "AcceptQuest" or "AbandonQuest" => new[] { "Quest" },
        "ClaimQuestReward" => new[] { "Quest", "Status" },
        "UnlockSkill" => new[] { "Skill", "Status" },
        "AssignSkillLoadout" => new[] { "Skill" },
        _ => Array.Empty<string>(),
        };
    }
    private static string[] DomainsFromMask(int mask)
    {
        var domains = new List<string>(7);
        if ((mask & 1) != 0) domains.Add("Inventory");
        if ((mask & 2) != 0) domains.Add("Equipment");
        if ((mask & 4) != 0) domains.Add("Wallet");
        if ((mask & 8) != 0) domains.Add("Status");
        if ((mask & 16) != 0) domains.Add("Quest");
        if ((mask & 32) != 0) domains.Add("Skill");
        if ((mask & 64) != 0) domains.Add("Compendium");
        return domains.ToArray();
    }
    private static bool IsExpectedCommandMask(string operation, int mask) => operation switch
    {
        "UseItem" or "DiscardItem" => mask == 1,
        // 採取・合成・装備は冒険クエストの目的も進めるため、Quest(16) を含む mask も正当。
        "Craft" or "Gather" => mask is 1 or 65 or 17 or 81,
        "Equip" => mask is 3 or 19,
        "Unequip" => mask == 3,
        "Buy" or "Sell" => mask == 5,
        "SetCharacterClass" => mask == 8,
        "AcceptQuest" or "AbandonQuest" => mask == 16,
        "ClaimQuestReward" => mask == 24,
        "UnlockSkill" => mask == 40,
        "AssignSkillLoadout" => mask == 32,
        _ => false,
    };

    private static bool IsBoundedId(string value, bool allowEmpty = false)
    {
        if (value == null || (!allowEmpty && value.Length == 0) || value.Length > 128 || !IsWellFormedUtf16(value))
            return false;
        return Encoding.UTF8.GetByteCount(value) <= 128;
    }

    private static bool IsWellFormedUtf16(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            char current = value[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[++index]))
                    return false;
            }
            else if (char.IsLowSurrogate(current))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Gateway の RemoteProgressCommandValidation と同じ送信境界。型の取り違えも fail-close する。</summary>
    private static bool IsValidProgressRequest(string operation, IClientProgressCommandPacket packet)
        => operation switch
        {
            "UseItem" => packet is InventoryUseRequestPacket value && value.SlotIndex is >= 0 and < ClientInventorySystem.SlotCount,
            "DiscardItem" => packet is InventoryDiscardRequestPacket value && value.SlotIndex is >= 0 and < ClientInventorySystem.SlotCount && value.Count > 0,
            "Equip" => packet is EquipmentEquipRequestPacket value && value.SlotIndex is >= 0 and < ClientInventorySystem.SlotCount,
            "Unequip" => packet is EquipmentUnequipRequestPacket value && value.EquipSlot is >= 0 and < 3,
            "Buy" => packet is ShopBuyRequestPacket value && IsBoundedId(value.ItemId) && value.Count > 0,
            "Sell" => packet is ShopSellRequestPacket value && value.SlotIndex is >= 0 and < ClientInventorySystem.SlotCount && value.Count > 0,
            "Craft" => packet is CraftRequestPacket value && IsBoundedId(value.RecipeId) ||
                       packet is AdventureInteractionRequestPacket adventureCraft && adventureCraft.Operation == "Craft" && IsBoundedId(adventureCraft.NodeId),
            "Gather" => packet is GatherRequestPacket value && IsBoundedId(value.GatherNodeId) ||
                        packet is AdventureInteractionRequestPacket adventureGather && adventureGather.Operation == "Gather" && IsBoundedId(adventureGather.NodeId),
            "SetCharacterClass" => packet is CharacterClassChangeRequestPacket value && value.Class is >= 0 and <= 3,
            "AcceptQuest" => packet is QuestAcceptRequestPacket value && IsBoundedId(value.QuestId) ||
                             packet is AdventureInteractionRequestPacket adventureAccept && adventureAccept.Operation == "AcceptQuest" && IsBoundedId(adventureAccept.NodeId),
            "AbandonQuest" => packet is QuestAbandonRequestPacket value && IsBoundedId(value.QuestId),
            "ClaimQuestReward" => packet is QuestClaimRequestPacket value && IsBoundedId(value.QuestId) ||
                                  packet is AdventureInteractionRequestPacket adventureClaim && adventureClaim.Operation == "ClaimQuestReward" && IsBoundedId(adventureClaim.NodeId),
            "UnlockSkill" => packet is SkillUnlockRequestPacket value && IsBoundedId(value.SkillId),
            "AssignSkillLoadout" => packet is SkillLoadoutAssignRequestPacket value && value.Slot is >= 0 and < ClientSkillSystem.LoadoutSlotCount && IsBoundedId(value.SkillId, allowEmpty: true),
            _ => false,
        };

    // canonical state batch の固定件数。Gateway が全 catalog を配るため、catalog（quests.json / items.json / skills.json）と
    // 一緒に更新する: クエスト 6 件 / 目的 13 件、アイテム 18 件（shop 全件。図鑑は撃破済み enemy 分だけ増える）、レシピ 6 件 / 材料 12 件、スキル 10 件。
    // backend の CatalogClientCountConsistencyTests が catalog JSON とこの定数の一致を CI で検証し、
    // EditMode fixture はこの定数を参照する。名前と `internal const int Catalog*Count = N;` の形は変えないこと。
    internal const int CatalogQuestCount = 6;
    internal const int CatalogQuestObjectiveCount = 13;
    internal const int MaxQuestObjectivesPerQuest = 5;
    internal const int CatalogItemCount = 18;
    internal const int CatalogRecipeCount = 6;
    internal const int CatalogRecipeIngredientCount = 12;
    internal const int CatalogSkillCount = 10;

    private static bool HasExactCommandCounts(ProgressStateBatchBeginPacket batch)
        => ((batch.ChangedDomainMask & 1) == 0 || batch.InventorySlotCount == 24) &&
           ((batch.ChangedDomainMask & 2) == 0 || batch.EquipmentSlotCount == 3) &&
           ((batch.ChangedDomainMask & 4) == 0 || batch.CurrencyCount == 1) &&
           ((batch.ChangedDomainMask & 8) == 0 || batch.StatusCount == 1) &&
           ((batch.ChangedDomainMask & 16) == 0 || (batch.QuestCount == CatalogQuestCount && batch.QuestObjectiveCount == CatalogQuestObjectiveCount)) &&
           ((batch.ChangedDomainMask & 32) == 0 || (batch.SkillCount == CatalogSkillCount && batch.SkillLoadoutCount == 6)) &&
           ((batch.ChangedDomainMask & 64) == 0 || batch.CompendiumCount >= CatalogItemCount) &&
           ((batch.ChangedDomainMask & 1) != 0 || batch.InventorySlotCount == 0) &&
           ((batch.ChangedDomainMask & 2) != 0 || batch.EquipmentSlotCount == 0) &&
           ((batch.ChangedDomainMask & 4) != 0 || batch.CurrencyCount == 0) &&
           ((batch.ChangedDomainMask & 8) != 0 || batch.StatusCount == 0) &&
           ((batch.ChangedDomainMask & 16) != 0 || (batch.QuestCount == 0 && batch.QuestObjectiveCount == 0)) &&
           ((batch.ChangedDomainMask & 32) != 0 || (batch.SkillCount == 0 && batch.SkillLoadoutCount == 0)) &&
           ((batch.ChangedDomainMask & 64) != 0 || batch.CompendiumCount == 0) &&
           batch.ShopCatalogCount == 0 && batch.RecipeCount == 0 && batch.RecipeIngredientCount == 0;
    private static bool ValidateBatchCounts(List<IClientProgressStateStage> stages, ProgressStateBatchBeginPacket batch, out string error)
    {
        int Count(string kind)
        {
            int total = 0;
            foreach (IClientProgressStateStage stage in stages) total += stage.GetStagedCount(kind);
            return total;
        }
        bool Match(string kind, int expected) => Count(kind) == expected;
        if (!Match("Inventory", batch.InventorySlotCount) || !Match("Equipment", batch.EquipmentSlotCount) ||
            !Match("Wallet", batch.CurrencyCount) || !Match("Status", batch.StatusCount) ||
            !Match("Quest", batch.QuestCount) || !Match("QuestObjective", batch.QuestObjectiveCount) ||
            !Match("Skill", batch.SkillCount) || !Match("SkillLoadout", batch.SkillLoadoutCount) ||
            !Match("Compendium", batch.CompendiumCount) || !Match("Catalog", batch.ShopCatalogCount) ||
            !Match("Recipe", batch.RecipeCount) || !Match("RecipeIngredient", batch.RecipeIngredientCount))
        { error = "canonical state batch の packet count が Begin と一致しません。"; return false; }
        if (batch.Kind == 1 && !(batch.ChangedDomainMask == 255 && batch.InventorySlotCount == 24 && batch.EquipmentSlotCount == 3 && batch.CurrencyCount == 1 &&
            batch.StatusCount == 1 && batch.QuestCount == CatalogQuestCount && batch.QuestObjectiveCount == CatalogQuestObjectiveCount && batch.SkillCount == CatalogSkillCount &&
            batch.SkillLoadoutCount == 6 && batch.CompendiumCount >= CatalogItemCount && batch.ShopCatalogCount == CatalogItemCount &&
            batch.RecipeCount == CatalogRecipeCount && batch.RecipeIngredientCount == CatalogRecipeIngredientCount))
        { error = "full snapshot の固定 count/mask が不正です。"; return false; }
        if (batch.Kind == 2 && !IsExpectedCommandMask(batch.Operation, batch.ChangedDomainMask))
        { error = "command batch の domain mask が operation と一致しません。"; return false; }
        if (batch.Kind == 2 && !HasExactCommandCounts(batch))
        { error = "command batch に対象外 domain の state が含まれます。"; return false; }
        if (batch.Kind == 3 && !(batch.ChangedDomainMask == 127 && batch.InventorySlotCount == 24 && batch.EquipmentSlotCount == 3 &&
            batch.CurrencyCount == 1 && batch.StatusCount == 1 && batch.QuestCount == CatalogQuestCount && batch.QuestObjectiveCount == CatalogQuestObjectiveCount &&
            batch.SkillCount == 10 && batch.SkillLoadoutCount == 6 && batch.CompendiumCount >= CatalogItemCount && batch.ShopCatalogCount == 0 &&
            batch.RecipeCount == 0 && batch.RecipeIngredientCount == 0))
        { error = "invalidation batch の count/mask が不正です。"; return false; }
        error = string.Empty;
        return true;
    }
    private Vector2 _lastSentMoveInput;
    private bool _lastSentJumpInput;
    private bool _lastSentSprintInput;
    private float _lastInputSendTime = float.NegativeInfinity;
    private float _lastInputChangeTime = float.NegativeInfinity;
    private float _lastAttackSendTime = float.NegativeInfinity;
    private float _lastDodgeSendTime = float.NegativeInfinity;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    // VS-00 の Development/Test シナリオが通常の Update 送信経路へ差し込む入力です。
    // Release にはフィールドも API も含めません。
    private bool _developmentAutomationInputEnabled;
    private Vector2 _developmentAutomationInput;
    private bool _developmentAutomationSprint;
#endif
    [Header("Other Player Reception")]
    [Min(0f)]
    [SerializeField] private float otherPlayerVisibilityDistance = 100f;
    [Min(0)]
    [SerializeField] private int maxVisibleOtherPlayers = 32;
    public float OtherPlayerVisibilityDistance => otherPlayerVisibilityDistance;
    public int MaxVisibleOtherPlayers => maxVisibleOtherPlayers;

    /// <summary>自分が操作するエンティティのID。サーバーから IsOwner=true のスポーンを受けて確定する。</summary>
    public int    LocalEntityId { get; private set; } = -1;
    public bool   HasLocalEntity => LocalEntityId >= 0;
    public Vector2 CurrentMoveInput { get; private set; }
    public bool CurrentJumpInput { get; private set; }
    public bool CurrentSprintInput { get; private set; }

    /// <summary>Gateway から払い出されたセッション ID。</summary>
    public string SessionId { get; private set; } = string.Empty;

    /// <summary>現在いるゾーンの ID。</summary>
    public int CurrentZoneId { get; private set; } = -1;
    /// <summary>Gateway が現在 binding として認証したゾーン実行体の boot ID。</summary>
    public string CurrentZoneBootLifecycleId { get; private set; } = string.Empty;
    public event Action<ZoneTransferredPacket> ZoneBindingApplied;

    /// <summary>
    /// ゾーン移動完了通知で受け取った ID を、以後のクライアント状態として保持します。
    /// </summary>
    /// <param name="zoneId">対象を識別する ID。</param>
    public void SetCurrentZone(int zoneId)
    {
        CurrentZoneId = zoneId;
        CurrentZoneBootLifecycleId = string.Empty;
    }

    /// <summary>Gateway が照合したゾーン binding を現在接続へ反映します。</summary>
    public void ApplyZoneBinding(ZoneTransferredPacket binding)
    {
        if (binding == null || binding.ZoneId < 0 || string.IsNullOrWhiteSpace(binding.BootLifecycleId))
            return;
        CurrentZoneId = binding.ZoneId;
        CurrentZoneBootLifecycleId = binding.BootLifecycleId;
        AcknowledgeZoneBinding(binding);
        ZoneBindingApplied?.Invoke(binding);
    }

    /// <summary>
    /// 入力送信先となる所有エンティティを切り替え、負数指定時は入力送信を無効化します。
    /// </summary>
    /// <param name="id">対象を識別する ID。</param>
    public void SetLocalEntity(int id)
    {
        LocalEntityId = id;
        // 所有エンティティが切り替わったら（初期スポーン・ゾーン遷移）、次の Update で
        // 入力送信の間引きに関係なく即座に送信させる。
        _lastInputSendTime = float.NegativeInfinity;
        if (HasLocalEntity)
            SendPlayerInterestSettings();
    }

    /// <summary>
    /// オプション UI などから、この Player が受信する他 Player の範囲と人数を変更します。
    /// </summary>
    public void SetPlayerInterestSettings(float visibilityDistance, int maxOtherPlayers)
    {
        otherPlayerVisibilityDistance = Mathf.Max(0f, visibilityDistance);
        maxVisibleOtherPlayers = Mathf.Max(0, maxOtherPlayers);
        PlayerPrefs.SetFloat(VisibilityDistancePreference, otherPlayerVisibilityDistance);
        PlayerPrefs.SetInt(MaxOtherPlayersPreference, maxVisibleOtherPlayers);
        PlayerPrefs.Save();
        SendPlayerInterestSettings();
    }

    /// <summary>
    /// 左クリック攻撃入力を受けて、クライアント側クールダウン（連打防止）を適用したうえで
    /// AttackRequestPacket を MoveInputPacket と同じ送信経路（SendObject）でサーバーへ送ります。
    /// </summary>
    /// <param name="direction">攻撃方向（水平化済み想定のワールド空間ベクトル）。</param>
    public void SendAttackRequest(Vector3 direction)
    {
        if (HudInputGate.IsModalOpen || serverPeer == null || !HasLocalEntity)
            return;

        float now = Time.unscaledTime;
        if (now - _lastAttackSendTime < AttackCooldownSec)
            return;

        _lastAttackSendTime = now;

        SendObject(serverPeer, new AttackRequestPacket
        {
            EntityId = LocalEntityId,
            DirX = direction.x,
            DirY = direction.y,
            DirZ = direction.z,
        }, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>回避要求を既存のゲームプレイ送信経路でサーバーへ送信します。</summary>
    public void SendDodgeRequest(Vector3 direction)
    {
        if (HudInputGate.IsModalOpen || serverPeer == null || !HasLocalEntity)
            return;

        float now = Time.unscaledTime;
        if (now - _lastDodgeSendTime < DodgeCooldownSec)
            return;

        _lastDodgeSendTime = now;
        SendObject(serverPeer, new DodgeRequestPacket
        {
            EntityId = LocalEntityId,
            DirX = direction.x,
            DirY = direction.y,
            DirZ = direction.z,
        }, DeliveryMethod.ReliableOrdered);
    }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    /// <summary>Development/Test のみ: 通常と同じ MoveInputPacket 経路へ自動入力を渡します。</summary>
    public void SetDevelopmentAutomationMoveInput(Vector2 input)
        => SetDevelopmentAutomationMoveInput(input, sprint: false);

    /// <summary>Development/Test のみ: 移動とダッシュを通常の入力送信経路へ渡します。</summary>
    public void SetDevelopmentAutomationMoveInput(Vector2 input, bool sprint)
    {
        _developmentAutomationInputEnabled = true;
        _developmentAutomationInput = Vector2.ClampMagnitude(input, 1f);
        _developmentAutomationSprint = sprint;
    }

    /// <summary>Development/Test のみ: VS-00 自己死亡コマンドを要求します。</summary>
    public void SendDevelopmentSelfDeathRequest()
    {
        if (serverPeer == null || !HasLocalEntity)
            return;

        // raw gameplay relay は Zone に送信 client を伝えない。Gateway が認証済み peer から
        // session を再構成する Development control channel を使う。
        SendControlPacket(serverPeer, new DevelopmentScenarioCommandRequestPacket
        {
            EntityId = LocalEntityId,
            Command = 1,
        });
    }
#endif

    /// <summary>
    /// Gateway が認証済み session を付与して Zone へ中継する control 要求を送ります。
    /// この戻り値は送信開始できたことだけを表します。
    /// </summary>
    public bool TrySendGatewayControlPacket<T>(T packet) where T : class, new()
    {
        if (packet == null || serverPeer == null || !HasLocalEntity)
            return false;

        SendObject(serverPeer, packet, DeliveryMethod.ReliableOrdered);
        return true;
    }

    /// <summary>
    /// メニューを開いたフレームに、保持中だった移動・ジャンプ・スプリントを直ちに停止する。
    /// MoveInputPacket は Unreliable のため、その後の Update でも短時間の冗長送信を継続する。
    /// </summary>
    public void StopGameplayInputImmediately()
    {
        CurrentMoveInput = Vector2.zero;
        CurrentJumpInput = false;
        CurrentSprintInput = false;
        PlayerController.isJumping = 0f;

        float now = Time.unscaledTime;
        _lastInputChangeTime = now;
        if (serverPeer == null || !HasLocalEntity)
            return;

        SendCurrentMoveInput(now);
    }

    /// <summary>モーダル表示中はプレイ用の入力をすべてゼロへ正規化する。EditMode からも検証できる pure helper。</summary>
    public static void ResolveGameplayInput(
        bool isModalOpen,
        Vector2 moveInput,
        bool jumpInput,
        bool sprintInput,
        out Vector2 resolvedMoveInput,
        out bool resolvedJumpInput,
        out bool resolvedSprintInput)
    {
        if (isModalOpen)
        {
            resolvedMoveInput = Vector2.zero;
            resolvedJumpInput = false;
            resolvedSprintInput = false;
            return;
        }

        resolvedMoveInput = Vector2.ClampMagnitude(moveInput, 1f);
        resolvedJumpInput = jumpInput;
        resolvedSprintInput = sprintInput;
    }

    private void SendPlayerInterestSettings()
    {
        if (!HasLocalEntity || serverPeer == null)
            return;

        SendObject(serverPeer, new PlayerInterestSettingsPacket
        {
            EntityId = LocalEntityId,
            VisibilityDistance = otherPlayerVisibilityDistance,
            MaxOtherPlayers = maxVisibleOtherPlayers,
        }, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>
    /// Gateway 用の 2 チャンネル UDP スタックを初期化します。
    ///
    /// 接続は自動では始めません。スタート画面でプレイヤーが入力した資格情報を受けて
    /// <see cref="StartSessionAsync"/> が呼ばれたときだけ開始します（docs/title-login-screen-spec.md）。
    /// 自動化・多重起動のために <see cref="skipTitleScreen"/>（またはコマンドライン引数）が
    /// 指定されている場合だけ、従来どおり Awake でログインまで進めます。
    /// </summary>
    protected override void Awake()
    {
        otherPlayerVisibilityDistance = Mathf.Max(
            0f,
            PlayerPrefs.GetFloat(VisibilityDistancePreference, otherPlayerVisibilityDistance));
        maxVisibleOtherPlayers = Mathf.Max(
            0,
            PlayerPrefs.GetInt(MaxOtherPlayersPreference, maxVisibleOtherPlayers));
        base.Awake();
        netManager.ChannelsCount = ChannelCount;
        netManager.Start();
        ClientEntityStripPolicy.Install();
        TradeProofEnabled = TradeProofMode.IsEnabled();
        ClientRuntimeFeatureInstaller.Install(this);
        ApplyCommandLineOverrides();

        if (skipTitleScreen && !FrontendSceneFlow.DedicatedLoginActive)
        {
#if UNITY_EDITOR
            if (string.IsNullOrEmpty(password)) password = EditorDevelopmentPassword;
#endif
            if (string.IsNullOrEmpty(password))
                Debug.LogError("自動ログインにはパスワードが必要です。-password または SEAMLESS_PASSWORD で指定してください。");
            else
                _ = StartSessionAsync(username, password, autoRegister ? SessionStartMode.SignInOrRegister : SessionStartMode.SignIn);
        }
    }

    /// <summary>セッション開始時のアカウントの扱い。</summary>
    public enum SessionStartMode
    {
        /// <summary>既存アカウントでログインする。</summary>
        SignIn,

        /// <summary>アカウントを作成してからログインする。</summary>
        Register,

        /// <summary>ログインを試し、失敗したら作成して再試行する（自動ログイン用）。</summary>
        SignInOrRegister,
    }

    /// <summary>
    /// AuthServer で認証してから Gateway へ接続し、SessionAccepted を受け取るまで待ちます。
    ///
    /// スタート画面（<see cref="TitleScreenPresenter"/>）から呼ばれ、戻り値の失敗理由が
    /// そのままログイン画面へ表示されます。useDevToken 時は認証を省略し、Gateway の
    /// 開発用フォールバックに乗ります。
    /// </summary>
    /// <param name="loginName">ユーザー名。</param>
    /// <param name="loginPassword">パスワード。</param>
    /// <param name="mode">既存アカウントか新規登録か。</param>
    /// <returns>セッション確立の成否と失敗理由。</returns>
    public async Task<SessionStartResult> StartSessionAsync(string loginName, string loginPassword, SessionStartMode mode)
    {
        if (CurrentSessionState is SessionState.SigningIn or SessionState.Connecting)
            return Failure("ログイン処理中です。");

        if (CurrentSessionState == SessionState.Connected)
            return Failure("すでに接続済みです。");

        username = loginName;
        CurrentSessionState = SessionState.SigningIn;

        if (useDevToken)
        {
            _userId = loginName;
            _authToken = "dev-token";
        }
        else
        {
            // Register モードの登録 RPC とログイン RPC も、1 回の認証操作として同じ予算で終える。
            DateTime authenticationDeadline = DateTime.UtcNow.AddSeconds(AuthClient.AuthenticationTimeoutSeconds);
            string authError = await AuthenticateAsync(loginName, loginPassword, mode, authenticationDeadline);
            if (this == null)
                return Failure("クライアントが破棄されました。"); // ログイン中に再生停止など

            if (authError != null)
            {
                CurrentSessionState = SessionState.Failed;
                Debug.LogWarning($"[Client] Login failed: {authError}");
                return Failure(authError);
            }

            Debug.Log($"[Client] Login succeeded: username={loginName}, userId={_userId}");
        }

        // 停止済みマネージャーへの Connect による未観測例外を避ける（再生停止と重なった場合など）。
        if (!netManager.IsRunning)
        {
            CurrentSessionState = SessionState.Failed;
            return Failure("ネットワークが停止しています。");
        }

        CurrentSessionState = SessionState.Connecting;
        _sessionHandshake = new TaskCompletionSource<string>();
        ProgressReconnectAttempt attempt = BeginProgressAttempt(_userId, _authToken, _sessionHandshake);
        NetworkEndpointConfig.GatewayEndpoint gateway = ResolveGatewayEndpoint();
        netManager.Connect(
            gateway.Host,
            gateway.Port,
            NetworkEndpointConfig.ResolveConnectionKey(gatewayConnectionKey));

        Task<string> handshake = attempt.Completion.Task;
        Task finished = await Task.WhenAny(handshake, Task.Delay(TimeSpan.FromSeconds(SessionHandshakeTimeoutSec)));
        if (this == null)
            return Failure("クライアントが破棄されました。");

        if (finished != handshake)
        {
            if (_progressReconnect == attempt)
            {
                if (_sessionHandshake == attempt.Completion)
                    _sessionHandshake = null;
                CurrentSessionState = SessionState.Failed;
                RetireProgressAttempt(attempt);
            }
            return Failure("Gateway が応答しません。サーバーの起動状態を確認してください。");
        }

        string sessionError = await handshake;
        _sessionHandshake = null;

        if (sessionError != null)
        {
            CurrentSessionState = SessionState.Failed;
            return Failure(sessionError);
        }

        CurrentSessionState = SessionState.Connected;
        return new SessionStartResult { Success = true };
    }

    /// <summary>
    /// 取引実証で SessionExpired を受けたとき、現在の本人 token のまま Gateway 接続を作り直します。
    /// AuthServer の資格情報を再入力させず、token が失効済みなら失敗状態へ遷移して通常のログイン導線を
    /// 使えるようにします。呼出側は旧 mutation を保持し、SessionAccepted 後に結果照会だけを行います。
    /// </summary>
    public bool TryReconnectTradeProofSession(out string error)
    {
        error = string.Empty;
        if (!TradeProofEnabled)
        {
            error = "取引実証モードではありません。";
            return false;
        }

        if (CurrentSessionState is SessionState.SigningIn or SessionState.Connecting)
        {
            error = "再接続処理中です。";
            return false;
        }

        if (string.IsNullOrEmpty(_userId) || string.IsNullOrEmpty(_authToken))
        {
            error = "認証 token がありません。通常のログイン画面で本人として再認証してください。";
            CurrentSessionState = SessionState.Failed;
            return false;
        }

        if (netManager == null || !netManager.IsRunning)
        {
            error = "ネットワークが停止しています。";
            CurrentSessionState = SessionState.Failed;
            return false;
        }

        // 古い peer の切断通知が新しい handshake を完了させないよう、先に待機を外してイベントを処理する。
        _sessionHandshake = null;
        serverPeer = null;
        netManager.DisconnectAll();
        netManager.PollEvents();

        CurrentSessionState = SessionState.Connecting;
        var handshake = new TaskCompletionSource<string>();
        _sessionHandshake = handshake;
        NetworkEndpointConfig.GatewayEndpoint gateway = ResolveGatewayEndpoint();
        netManager.Connect(gateway.Host, gateway.Port, NetworkEndpointConfig.ResolveConnectionKey(gatewayConnectionKey));
        _ = CompleteTradeProofReconnectAsync(handshake);
        return true;
    }

    /// <summary>
    /// 失効した token を F8 の取引実証画面から再認証する入口です。パスワードは呼出側だけが保持し、
    /// このメソッドは保存しません。新 session の本人照合は TradeClientState 側で行います。
    /// </summary>
    public Task<SessionStartResult> RestartTradeProofSessionWithCredentialsAsync(string loginName, string loginPassword)
    {
        if (!TradeProofEnabled)
            return Task.FromResult(Failure("取引実証モードではありません。"));
        if (CurrentSessionState is SessionState.SigningIn or SessionState.Connecting)
            return Task.FromResult(Failure("再認証処理中です。"));
        if (string.IsNullOrWhiteSpace(loginName) || string.IsNullOrEmpty(loginPassword))
            return Task.FromResult(Failure("User ID とパスワードを入力してください。"));
        if (netManager == null || !netManager.IsRunning)
            return Task.FromResult(Failure("ネットワークが停止しています。"));

        // 古い reject/disconnect は新しい認証の handshake 開始前に排出する。
        _sessionHandshake = null;
        serverPeer = null;
        netManager.DisconnectAll();
        netManager.PollEvents();
        CurrentSessionState = SessionState.Idle;
        return StartSessionAsync(loginName, loginPassword, SessionStartMode.SignIn);
    }

    private async Task CompleteTradeProofReconnectAsync(TaskCompletionSource<string> handshake)
    {
        Task finished = await Task.WhenAny(handshake.Task, Task.Delay(TimeSpan.FromSeconds(SessionHandshakeTimeoutSec)));
        if (this == null || _sessionHandshake != handshake)
            return;

        if (finished != handshake.Task)
        {
            _sessionHandshake = null;
            CurrentSessionState = SessionState.Failed;
            netManager?.DisconnectAll();
            Debug.LogWarning("[Client] Trade proof reconnection timed out.");
            return;
        }

        string error = await handshake.Task;
        _sessionHandshake = null;
        CurrentSessionState = error == null ? SessionState.Connected : SessionState.Failed;
        if (error != null)
            Debug.LogWarning($"[Client] Trade proof reconnection failed: {error}");
    }

    /// <summary>
    /// AuthServer で資格情報を検証し、成功時は userId と authToken を保持します。
    /// </summary>
    /// <param name="loginName">ユーザー名。</param>
    /// <param name="loginPassword">パスワード。</param>
    /// <param name="mode">既存アカウントか新規登録か。</param>
    /// <returns>失敗理由。成功時は <c>null</c>。</returns>
    private async Task<string> AuthenticateAsync(string loginName, string loginPassword, SessionStartMode mode,
        DateTime authenticationDeadline)
    {
        if (mode == SessionStartMode.Register)
        {
            var registered = await AuthClient.RegisterAsync(
                authServerAddress, loginName, loginPassword, authServerPinnedCertSha256,
                deadlineUtc: authenticationDeadline);
            if (this == null)
                return "クライアントが破棄されました。";

            if (!registered.Success)
                return registered.Error;
        }

        var result = await AuthClient.LoginAsync(
            authServerAddress, loginName, loginPassword,
            autoRegister: mode == SessionStartMode.SignInOrRegister,
            pinnedCertSha256: authServerPinnedCertSha256,
            deadlineUtc: authenticationDeadline);
        if (this == null)
            return "クライアントが破棄されました。";

        if (!result.Success)
            return result.Error;

        _userId = result.UserId;
        _authToken = result.AuthToken;
        return null;
    }

    /// <summary>
    /// コマンドライン引数・環境変数で接続先とログイン設定を上書きします。
    ///
    /// 接続先は <see cref="NetworkEndpointConfig"/> が解決し、ログイン設定はここで
    /// <c>-username X -password Y -autologin</c> と <c>SEAMLESS_USERNAME</c> / <c>SEAMLESS_PASSWORD</c>
    /// / <c>SEAMLESS_AUTOLOGIN</c> を受け付けます。環境変数は CI の秘密値を process arguments
    /// やログに残さないための入口で、明示した起動引数があればそちらを優先します。ビルド済みクライアントを
    /// 別環境・別アカウントで起動するとき、シーンを編集せずに済ませるための入口です。
    /// </summary>
    private void ApplyCommandLineOverrides()
    {
        // 接続先は環境ごとに変わるため、成果物へ焼き込まず毎回解決し直す。
        string resolvedAuthAddress = NetworkEndpointConfig.ResolveAuthServerAddress(authServerAddress);
        if (!NetworkEndpointConfig.TryNormalizeHttpUrl(resolvedAuthAddress, out string normalizedAuthAddress))
        {
            Debug.LogError(
                $"AuthServer の接続先が http/https の URL ではありません: '{resolvedAuthAddress}'。"
                + $" 既定値 '{authServerAddress}' を使用します。");
        }
        else
        {
            authServerAddress = normalizedAuthAddress;
        }

        authServerPinnedCertSha256 = NetworkEndpointConfig.ResolveAuthCertSha256(authServerPinnedCertSha256);

        string environmentUsername = Environment.GetEnvironmentVariable("SEAMLESS_USERNAME");
        string environmentPassword = Environment.GetEnvironmentVariable("SEAMLESS_PASSWORD");
        string environmentAutoLogin = Environment.GetEnvironmentVariable("SEAMLESS_AUTOLOGIN");
        if (!string.IsNullOrWhiteSpace(environmentUsername)) username = environmentUsername;
        if (!string.IsNullOrWhiteSpace(environmentPassword)) password = environmentPassword;
        if (string.Equals(environmentAutoLogin, "true", StringComparison.OrdinalIgnoreCase)) skipTitleScreen = true;

        string[] args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "-username", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                username = args[++i];
            }
            else if (string.Equals(args[i], "-password", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                password = args[++i];
            }
            else if (string.Equals(args[i], "-autologin", StringComparison.OrdinalIgnoreCase))
            {
                skipTitleScreen = true;
            }
            else if (string.Equals(args[i], "-initialZoneName", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                initialZoneName = args[++i];
            }
        }
    }

    private static SessionStartResult Failure(string error)
        => new() { Success = false, Error = error };

    /// <summary>
    /// 破棄時に、セッション確立を待っている <see cref="StartSessionAsync"/> を必ず終わらせます。
    /// </summary>
    protected override void OnDestroy()
    {
        CompleteSessionHandshake("クライアントが破棄されました。");
        base.OnDestroy();
    }

    /// <summary>
    /// Gateway の接続確立時にログインで得た認証情報でセッションを要求し、応答と切断をクライアント状態へ反映します。
    /// </summary>
    protected override void RegisterEvents()
    {
        processor.SubscribeReusable<ZoneFramePayloadPacket, NetPeer>(OnZoneFramePayload);
        processor.SubscribeReusable<ProgressStateBatchBeginPacket, NetPeer>(OnProgressBatchBegin);
        processor.SubscribeReusable<ProgressStateBatchEndPacket, NetPeer>(OnProgressBatchEnd);
        processor.SubscribeReusable<SessionAcceptedPacket, NetPeer>(OnSessionAccepted);
        processor.SubscribeReusable<SessionRejectedPacket, NetPeer>(OnSessionRejected);
        processor.SubscribeReusable<ProgressTerminalPacket, NetPeer>(OnProgressTerminal);
        processor.SubscribeReusable<AdventureOperationPermitPacket>(OnAdventureOperationPermit);
        processor.SubscribeReusable<AdventureOperationResultPacket>(OnAdventureOperationResult);

        listener.PeerConnectedEvent += peer =>
        {
            // 取引実証は明示 opt-in 時だけ別の hello を送る。通常接続の互換性は維持する。
            if (TradeProofEnabled)
            {
                serverPeer = peer;
                SendControlPacket(serverPeer, new SessionHelloTradePacket
                {
                    UserId = _userId,
                    AuthToken = _authToken,
                    InitialZoneId = -1,
                    InitialZoneName = initialZoneName,
                    ProtocolVersion = TradeProofMode.ProtocolVersion,
                });
            }
            else
            {
                ProgressReconnectAttempt reconnect = _progressReconnect;
                if (reconnect == null || reconnect.Generation != _progressConnectionGeneration)
                {
                    peer.Disconnect();
                    return;
                }
                // LiteNetLib can surface the same successful peer again while queued events are
                // drained.  A second hello would be unsafe, but disconnecting that same peer
                // tears down an otherwise valid session before Gateway can accept it.
                if (reconnect.Peer != null)
                {
                    if (reconnect.Peer != peer)
                        peer.Disconnect();
                    return;
                }
                reconnect.Peer = peer;
                serverPeer = peer;
                _progressExpectedBatchSequence = 1;
                _progressBatchSequenceExhausted = false;
                _progressBatchSequenceExhaustionCause = ProgressBatchSequenceExhaustionCause.None;
                _progressPacketBudget.Clear();
                _sessionRetiringRetries = 0;
                _sessionRetiringRetryAt = -1f;
                SendProgressSessionHello(serverPeer, reconnect);
            }
        };

        listener.PeerDisconnectedEvent += (peer, disconnectInfo) =>
        {
            // DisconnectAll 後に届く旧 peer のイベントで、新しい接続の handshake を失敗させない。
            // 初回の接続失敗も PeerConnected 後には serverPeer に登録済みなので、現 peer だけで完了する。
            if (serverPeer != peer)
                return;

            ProgressReconnectAttempt disconnectedAttempt = _progressReconnect;
            serverPeer = null;
            if (!TradeProofEnabled)
            {
                DiscardProgressStages();
                _openProgressBatch = null; _completedProgressBatch = null; _progressPacketBudget.Clear();
                _progressAcceptedGeneration = 0;
                _guildAcceptedGeneration = 0;
                _legacyGuildAcceptedPeer = null;
                _legacyGuildAcceptedGeneration = 0;
                CurrentSessionState = SessionState.Disconnected;
                if (_progressBatchSequenceExhausted)
                    RetireProgressAttempt(disconnectedAttempt);
                else
                    disconnectedAttempt?.Completion.TrySetResult($"Gateway から切断されました（{disconnectInfo.Reason}）。");
            }
            // ハンドシェイク待ちのまま現接続が切断された場合、待ち続けるとログイン画面が固まる。
            CompleteSessionHandshake($"Gateway から切断されました（{disconnectInfo.Reason}）。");
        };
    }

    /// <summary>
    /// Gateway 専用 control 経路で受けた Zone binding を、Client 側の current state に適用済みだと返す。
    /// Gateway はこの ACK を受けるまで新 Zone の gameplay payload を release しない。
    /// </summary>
    public void AcknowledgeZoneBinding(ZoneTransferredPacket binding)
    {
        if (binding == null || serverPeer == null || string.IsNullOrWhiteSpace(binding.BootLifecycleId) ||
            string.IsNullOrWhiteSpace(binding.BindingNonce))
            return;

        SendControlPacket(serverPeer, new ZoneBindingAcknowledgedPacket
        {
            ZoneId = binding.ZoneId,
            BootLifecycleId = binding.BootLifecycleId,
            BindingNonce = binding.BindingNonce,
        });
    }

    /// <summary>
    /// Gateway が払い出したセッション ID と初期ゾーン ID を保存し、後続通信で利用できる状態にします。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    private void OnSessionAccepted(SessionAcceptedPacket packet, NetPeer peer)
    {
        // Trade proof は v1 の既存 response を明示的に別扱いにする。通常 progress で v1/不正な
        // accepted を成功として扱うと、別 session の metadata で frozen command を送る危険がある。
        if (TradeProofEnabled)
        {
            if (serverPeer != peer)
                return;
            SessionId = packet.SessionId;
            CurrentZoneId = packet.ZoneId;
            CompleteSessionHandshake(null);
            SessionAccepted?.Invoke(packet);
            TradeSessionAccepted?.Invoke(packet);
            return;
        }

        // The current attempt owns every normal-progress callback.  Late packets from a retired
        // peer are observationally inert: they cannot latch recovery or complete a handshake.
        if (!IsCurrentProgressAttemptPeer(peer))
            return;

        ClientProgressIdentity acceptedIdentity = new(_userId, packet.SessionId);
        if (packet != null && packet.ProtocolVersion is 0 or 1)
        {
            if (!IsValidLegacyGuildAccepted(packet, acceptedIdentity))
            {
                FailNormalProgressHandshake(peer, "Gateway の旧ギルドセッション応答が不正です。");
                return;
            }

            // A legacy admission grants only the v1 guild display callbacks.  Progress commands
            // keep their v2 accepted-generation gate and any pending v2 identity stays untouched.
            SessionId = packet.SessionId;
            CurrentZoneId = packet.ZoneId;
            _legacyGuildAcceptedPeer = peer;
            _legacyGuildAcceptedGeneration = _progressConnectionGeneration;
            CurrentSessionState = SessionState.Connected;
            GetComponent<ClientFriendSystem>()?.ActivateConnection(this, peer, _progressConnectionGeneration);
            CompleteSessionHandshake(null);
            _progressReconnect?.Completion.TrySetResult(null);
            SessionAccepted?.Invoke(packet);
            return;
        }
        if (!IsValidNormalAccepted(packet, acceptedIdentity))
        {
            FailNormalProgressHandshake(peer, "Gateway の通常 progress セッション応答が不正です。");
            return;
        }

        if (_completedProgressBatch == null || _completedProgressBatch.Kind != 1 || _completedProgressBatch.ProgressRevision != packet.ProgressRevision)
        {
            LatchProgressRecovery(peer);
            return;
        }

        // 同一 identity の admission は既に反映した revision より古くできない。先に
        // applied revision を固定し、publish 失敗後の rollback も拒否する。
        if (!_progressCommands.ApplyAccepted(
                acceptedIdentity, packet.ProtocolVersion, packet.CommandEpoch, packet.NextSequence, packet.ProgressRevision))
        {
            LatchProgressRecovery(peer);
            return;
        }

        // live state event は full bundle が完全であることを確認してから一回だけ出す。
        if (!CommitProgressStages())
        {
            LatchProgressRecovery(peer);
            return;
        }
        _completedProgressBatch = null;
        _progressRecoveryRequired = false;
        SessionId = packet.SessionId;
        CurrentZoneId = packet.ZoneId;
        _adventureOperations.ApplyPermit(new AdventureOperationPermitPacket
        {
            IsAdventureMode = packet.IsAdventureMode,
            AdventureOperationPermit = packet.AdventureOperationPermit,
            AdventurePermitEpoch = packet.AdventurePermitEpoch,
            ExpiresAtUnixMilliseconds = packet.AdventurePermitExpiresAtUnixMilliseconds,
            SessionId = packet.SessionId,
            ZoneId = packet.ZoneId,
            ZoneInstanceId = packet.ZoneInstanceId,
            TransferGeneration = packet.TransferGeneration,
        });

        _legacyGuildAcceptedPeer = null;
        _legacyGuildAcceptedGeneration = 0;

        _guildAcceptedIdentity = new ClientGuildIdentity(_userId, packet.SessionId);
        if (!_guildCommands.ApplyAccepted(_guildAcceptedIdentity, _progressConnectionGeneration))
        {
            LatchProgressRecovery(peer);
            return;
        }
        GetComponent<ClientGuildSystem>()?.ActivateProtocol2(this, peer, _guildAcceptedIdentity, _progressConnectionGeneration);

        // v2 accepted が更新しても、既存 pending の key/payload は書き換えない。
        if (_progressCommands.TryGetPendingForResume(CurrentProgressIdentity(), out byte[] frozenBytes))
        {
            SendFrozenProgressCommand(serverPeer, frozenBytes);
        }

        _progressAcceptedGeneration = _progressConnectionGeneration;
        _guildAcceptedGeneration = _progressConnectionGeneration;
        CurrentSessionState = SessionState.Connected;
        GetComponent<ClientFriendSystem>()?.ActivateConnection(this, peer, _progressConnectionGeneration);
        TryReplayGuildCommand(_guildAcceptedIdentity, _guildAcceptedGeneration);
        Debug.Log($"[Client] Session accepted: sessionId={packet.SessionId}, zoneId={packet.ZoneId}");
        CompleteSessionHandshake(null);
        _progressReconnect?.Completion.TrySetResult(null);
        SessionAccepted?.Invoke(packet);
        TradeSessionAccepted?.Invoke(packet);
    }

    private void OnProgressBatchBegin(ProgressStateBatchBeginPacket packet, NetPeer peer)
    {
        if (!IsCurrentProgressAttemptPeer(peer))
            return;
        // The final invalidation waits for the Gateway ACK/close on this peer.  Late state is ignored without closing it.
        if (_progressBatchSequenceExhausted)
            return;
        if (TradeProofEnabled || _openProgressBatch != null || _progressRecoveryRequired)
        { LatchProgressRecovery(peer); return; }
        if (!TryValidateProgressBatchHeader(packet, out _)) { LatchProgressRecovery(peer); return; }
        InitializeProgressPacketBudget(packet);
        _openProgressBatch = packet;
        if (!BeginProgressStages(peer, packet.Kind == 1))
            LatchProgressRecovery(peer);
    }

    private void OnProgressBatchEnd(ProgressStateBatchEndPacket packet, NetPeer peer)
    {
        if (!IsCurrentProgressAttemptPeer(peer) || _progressBatchSequenceExhausted)
            return;
        // A completed reliable batch can still be observed after the admission has become live
        // during a Zone handoff. It has no open staging target and therefore cannot mutate state;
        // discard it rather than tearing down the healthy gameplay connection.
        if (_openProgressBatch == null && CurrentSessionState == SessionState.Connected &&
            _progressAcceptedGeneration == _progressConnectionGeneration)
            return;
        if (_openProgressBatch == null || !SameBatch(_openProgressBatch, packet) || !HasConsumedProgressPacketBudget()) { LatchProgressRecovery(peer); return; }
        ProgressStateBatchBeginPacket begin = _openProgressBatch; _openProgressBatch = null;
        if (!ValidateProgressStages(begin, out _)) { LatchProgressRecovery(peer); return; }
        if (begin.Kind == 3)
        {
            _progressCommands.ObserveCommittedRevision(begin.ProgressRevision);
            if (!CommitProgressStages()) { LatchProgressRecovery(peer); return; }
            _completedProgressBatch = null;
            CompleteProgressBatchSequence(begin);
            return;
        }
        _completedProgressBatch = begin;
        CompleteProgressBatchSequence(begin);
    }

    private void CompleteProgressBatchSequence(ProgressStateBatchBeginPacket batch)
    {
        if (batch.BatchSequence == long.MaxValue)
        {
            _progressBatchSequenceExhausted = true;
            _progressBatchSequenceExhaustionCause = batch.Kind switch
            {
                2 => ProgressBatchSequenceExhaustionCause.Command,
                3 => ProgressBatchSequenceExhaustionCause.Invalidation,
                _ => ProgressBatchSequenceExhaustionCause.Admission,
            };
            return;
        }
        _progressExpectedBatchSequence++;
    }

    private void RetireExhaustedProgressAttempt()
    {
        CurrentSessionState = SessionState.Disconnected;
        RetireProgressAttempt(_progressReconnect);
    }

    /// <summary>
    /// Untrusted Begin headers are fully bounded before a packet budget, collection, or stage is
    /// created.  End rechecks the observed counts; it is never the first validation boundary.
    /// </summary>
    private bool TryValidateProgressBatchHeader(ProgressStateBatchBeginPacket packet, out string error)
    {
        error = string.Empty;
        if (packet == null || packet.Operation == null || packet.ProtocolVersion != ClientProgressCommandState.ProtocolVersion ||
            packet.BatchSequence <= 0 || packet.ProgressRevision < 0)
        { error = "canonical state batch header が不正です。"; return false; }

        bool exactAdmission = packet.Kind == 1 && packet.Operation.Length == 0 && packet.CommandEpoch == 0 && packet.RequestedSequence == 0 &&
            packet.ChangedDomainMask == 255 && HasExactCounts(packet, 24, 3, 1, 1, CatalogQuestCount, CatalogQuestObjectiveCount, 10, 6, CatalogItemCount, CatalogItemCount, CatalogRecipeCount, CatalogRecipeIngredientCount);
        if (exactAdmission)
            return packet.BatchSequence == _progressExpectedBatchSequence;

        bool exactInvalidation = packet.Kind == 3 && packet.Operation.Length == 0 && packet.CommandEpoch == 0 && packet.RequestedSequence == 0 &&
            packet.ChangedDomainMask == 127 && packet.ProgressRevision > _progressCommands.ProgressRevision &&
            HasExactCounts(packet, 24, 3, 1, 1, CatalogQuestCount, CatalogQuestObjectiveCount, 10, 6, CatalogItemCount, 0, 0, 0);
        if (exactInvalidation)
            return packet.BatchSequence == _progressExpectedBatchSequence;

        if (packet.Kind != 2 || packet.BatchSequence != _progressExpectedBatchSequence || packet.ProgressRevision <= _progressCommands.ProgressRevision ||
            !ClientProgressCommandState.IsOperation(packet.Operation) || !IsExpectedCommandMask(packet.Operation, packet.ChangedDomainMask) ||
            !HasExactCommandCounts(packet))
        { error = "canonical command batch header が不正です。"; return false; }

        ClientProgressPendingCommand pending = _progressCommands.PendingCommand;
        if (pending == null || pending.Metadata.CommandEpoch != packet.CommandEpoch || pending.Metadata.Sequence != packet.RequestedSequence ||
            !string.Equals(pending.Operation, packet.Operation, StringComparison.Ordinal))
        { error = "canonical command batch が pending command と一致しません。"; return false; }
        return true;
    }

    private static bool HasExactCounts(ProgressStateBatchBeginPacket packet, int inventory, int equipment, int wallet, int status,
        int quest, int objectives, int skill, int loadout, int compendium, int shop, int recipe, int ingredients)
        => packet.InventorySlotCount == inventory && packet.EquipmentSlotCount == equipment && packet.CurrencyCount == wallet &&
           packet.StatusCount == status && packet.QuestCount == quest && packet.QuestObjectiveCount == objectives &&
           // 図鑑は catalog アイテム全件に撃破済み enemy 分が加わるため、下限だけを固定する。
           packet.SkillCount == skill && packet.SkillLoadoutCount == loadout && packet.CompendiumCount >= compendium &&
           packet.ShopCatalogCount == shop && packet.RecipeCount == recipe && packet.RecipeIngredientCount == ingredients;
    private static bool SameBatch(ProgressStateBatchBeginPacket b, ProgressStateBatchEndPacket e)
        => e != null && b.ProtocolVersion == e.ProtocolVersion && b.BatchSequence == e.BatchSequence && b.Kind == e.Kind && b.Operation == e.Operation && b.CommandEpoch == e.CommandEpoch && b.RequestedSequence == e.RequestedSequence && b.ProgressRevision == e.ProgressRevision && b.ChangedDomainMask == e.ChangedDomainMask && b.InventorySlotCount == e.InventorySlotCount && b.EquipmentSlotCount == e.EquipmentSlotCount && b.CurrencyCount == e.CurrencyCount && b.StatusCount == e.StatusCount && b.QuestCount == e.QuestCount && b.QuestObjectiveCount == e.QuestObjectiveCount && b.SkillCount == e.SkillCount && b.SkillLoadoutCount == e.SkillLoadoutCount && b.CompendiumCount == e.CompendiumCount && b.ShopCatalogCount == e.ShopCatalogCount && b.RecipeCount == e.RecipeCount && b.RecipeIngredientCount == e.RecipeIngredientCount;

    private void InitializeProgressPacketBudget(ProgressStateBatchBeginPacket batch)
    {
        _progressPacketBudget.Clear();
        _progressPacketBudget.Add("Inventory", batch.InventorySlotCount);
        _progressPacketBudget.Add("Equipment", batch.EquipmentSlotCount);
        _progressPacketBudget.Add("Wallet", batch.CurrencyCount);
        _progressPacketBudget.Add("Status", batch.StatusCount);
        _progressPacketBudget.Add("Quest", batch.QuestCount);
        _progressPacketBudget.Add("QuestObjective", batch.QuestObjectiveCount);
        _progressPacketBudget.Add("Skill", batch.SkillCount);
        _progressPacketBudget.Add("SkillLoadout", batch.SkillLoadoutCount);
        _progressPacketBudget.Add("Compendium", batch.CompendiumCount);
        _progressPacketBudget.Add("Catalog", batch.ShopCatalogCount);
        _progressPacketBudget.Add("Recipe", batch.RecipeCount);
        _progressPacketBudget.Add("RecipeIngredient", batch.RecipeIngredientCount);
    }

    private bool HasConsumedProgressPacketBudget()
    {
        foreach (int remaining in _progressPacketBudget.Values)
            if (remaining != 0)
                return false;
        return true;
    }

    /// <summary>canonical marker packet を stage の割当・可変 collection 生成より先に検査する。</summary>
    public bool TryAcceptProgressStatePacket(NetPeer peer, IClientProgressStatePacket packet)
    {
        if (!IsCurrentProgressAttemptPeer(peer) || _progressBatchSequenceExhausted)
            return false;
        // Delayed duplicate state from a completed admission/command batch is observationally
        // inert once this generation is live. Do not let it disconnect an otherwise valid Zone
        // transfer; stages receive false and leave live state unchanged.
        if (_openProgressBatch == null && CurrentSessionState == SessionState.Connected &&
            _progressAcceptedGeneration == _progressConnectionGeneration)
            return false;
        if (_openProgressBatch == null || packet == null || _progressRecoveryRequired ||
            !TryGetProgressPacketKind(packet, out string kind) || !IsValidProgressStatePacket(packet) ||
            !_progressPacketBudget.TryGetValue(kind, out int remaining) || remaining <= 0)
        {
            LatchProgressRecovery(peer);
            return false;
        }

        _progressPacketBudget[kind] = remaining - 1;
        return true;
    }

    public void RejectUnexpectedProgressStatePacket(NetPeer peer)
    {
        if (IsCurrentProgressAttemptPeer(peer) && CurrentSessionState == SessionState.Connected &&
            _openProgressBatch == null && _progressAcceptedGeneration == _progressConnectionGeneration)
            return;
        if (IsCurrentProgressAttemptPeer(peer) && !_progressBatchSequenceExhausted)
            LatchProgressRecovery(peer);
    }

    private static bool TryGetProgressPacketKind(IClientProgressStatePacket packet, out string kind)
    {
        kind = packet switch
        {
            InventorySlotStatePacket => "Inventory",
            EquipmentSlotStatePacket => "Equipment",
            CurrencyStatePacket => "Wallet",
            StatusStatePacket => "Status",
            QuestStatePacket => "Quest",
            QuestObjectiveStatePacket => "QuestObjective",
            SkillStatePacket => "Skill",
            SkillLoadoutStatePacket => "SkillLoadout",
            CompendiumEntryStatePacket => "Compendium",
            ShopCatalogEntryPacket => "Catalog",
            RecipeStatePacket => "Recipe",
            RecipeIngredientStatePacket => "RecipeIngredient",
            _ => null,
        };
        return kind != null;
    }

    private static bool IsValidProgressStatePacket(IClientProgressStatePacket packet)
        => packet switch
        {
            InventorySlotStatePacket value => value.SlotIndex is >= 0 and < 24 && IsBoundedId(value.ItemId, allowEmpty: true) && value.Count >= 0,
            EquipmentSlotStatePacket value => value.EquipSlot is >= 0 and < 3 && IsBoundedId(value.ItemId, allowEmpty: true),
            CurrencyStatePacket value => value.Gold >= 0,
            StatusStatePacket value => value.Level >= 0 && value.Experience >= 0 && value.ExperienceToNextLevel >= 0 && value.UnspentSkillPoints >= 0 && value.Class is >= 0 and <= 3,
            QuestStatePacket value => IsBoundedId(value.QuestId) && value.ObjectiveCount is >= 0 and <= MaxQuestObjectivesPerQuest && value.Status is >= 0 and <= 3,
            QuestObjectiveStatePacket value => IsBoundedId(value.QuestId) && value.ObjectiveIndex is >= 0 and < MaxQuestObjectivesPerQuest && IsBoundedId(value.Description, allowEmpty: true) && value.Progress >= 0 && value.Required >= 0,
            SkillStatePacket value => IsBoundedId(value.SkillId) && IsBoundedId(value.Name, allowEmpty: true) && IsBoundedId(value.Description, allowEmpty: true) && IsBoundedId(value.ParentSkillId, allowEmpty: true) && value.RequiredLevel >= 0 && value.PointCost >= 0,
            SkillLoadoutStatePacket value => value.Slot is >= 0 and < 6 && IsBoundedId(value.SkillId, allowEmpty: true),
            CompendiumEntryStatePacket value => IsBoundedId(value.EntryId) && IsBoundedId(value.Name, allowEmpty: true) && value.KillCount >= 0,
            ShopCatalogEntryPacket value => IsBoundedId(value.ItemId) && IsBoundedId(value.Name, allowEmpty: true) && value.Category is >= 0 and <= 2 && value.EquipSlot is >= -1 and < 3 && value.BuyPrice >= 0 && value.SellPrice >= 0 && value.MaxStack > 0,
            RecipeStatePacket value => IsBoundedId(value.RecipeId) && IsBoundedId(value.Name, allowEmpty: true) && IsBoundedId(value.ResultItemId) && value.ResultCount > 0 && value.IngredientCount is >= 0 and <= 10,
            RecipeIngredientStatePacket value => IsBoundedId(value.RecipeId) && value.IngredientIndex is >= 0 and < 10 && IsBoundedId(value.ItemId) && value.Count > 0,
            _ => false,
        };
    private bool IsCurrentProgressAttemptPeer(NetPeer peer) => serverPeer == peer && _progressReconnect != null && _progressReconnect.Peer == peer && _progressReconnect.Generation == _progressConnectionGeneration;
    private void LatchProgressRecovery(NetPeer peer)
    {
        _progressRecoveryRequired = true;
        _openProgressBatch = null;
        _completedProgressBatch = null;
        _progressPacketBudget.Clear();
        DiscardProgressStages();
        if (serverPeer == peer)
            peer?.Disconnect();
    }
    /// <summary>
    /// Gateway が認証済み binding に対応付けた zone payload だけを既存 dispatcher へ戻す。
    /// binding と異なる nonce、ACK 前、入れ子 envelope は古い zone frame とみなし処理しない。
    /// </summary>
    private void OnZoneFramePayload(ZoneFramePayloadPacket packet, NetPeer peer)
    {
        if (_dispatchingZoneFrame || peer != serverPeer || packet == null || packet.Payload == null ||
            packet.Payload.Length is 0 or > 1024 * 1024)
            return;

        ClientZoneCoordinateFrame frame = GetComponent<ClientZoneCoordinateFrame>();
        if (frame == null || !string.Equals(frame.BindingNonce, packet.BindingNonce, StringComparison.Ordinal))
            return;

        _dispatchingZoneFrame = true;
        try
        {
            processor.ReadAllPackets(new NetDataReader(packet.Payload), peer);
        }
        finally
        {
            _dispatchingZoneFrame = false;
        }
    }

    /// <summary>
    /// 通常 progress 用の明示的一回再接続。pending は保持し、同じ signed AuthSessionId の完全 snapshot
    /// と accepted を受けた場合だけ frozen bytes を再送する。失敗しても自動再試行はしない。
    /// </summary>
    public bool BeginProgressReconnect(out string error)
    {
        error = string.Empty;
        if (TradeProofEnabled) { error = "通常 progress 接続ではありません。"; return false; }
        if (CurrentSessionState == SessionState.Connecting) { error = "再接続処理中です。"; return false; }
        if (string.IsNullOrWhiteSpace(_userId) || string.IsNullOrEmpty(_authToken) || netManager == null || !netManager.IsRunning)
        { error = "再接続に必要な認証状態またはネットワークがありません。"; return false; }
        if (serverPeer != null) { error = "現在の接続がまだ残っています。"; return false; }

        ProgressReconnectAttempt attempt = BeginProgressAttempt(_userId, _authToken, new TaskCompletionSource<string>());
        CurrentSessionState = SessionState.Connecting;
        NetworkEndpointConfig.GatewayEndpoint gateway = ResolveGatewayEndpoint();
        netManager.Connect(gateway.Host, gateway.Port, NetworkEndpointConfig.ResolveConnectionKey(gatewayConnectionKey));
        _ = CompleteProgressReconnectAsync(attempt);
        return true;
    }

    private async Task CompleteProgressReconnectAsync(ProgressReconnectAttempt attempt)
    {
        Task completed = await Task.WhenAny(attempt.Completion.Task, Task.Delay(TimeSpan.FromSeconds(SessionHandshakeTimeoutSec)));
        if (this == null || _progressReconnect != attempt) return;
        if (completed != attempt.Completion.Task || attempt.Completion.Task.Result != null)
        {
            CurrentSessionState = SessionState.Disconnected;
            RetireProgressAttempt(attempt);
        }
    }

    private static bool IsValidNormalAccepted(SessionAcceptedPacket packet, ClientProgressIdentity identity)
        => packet != null && identity.IsValid && packet.ProtocolVersion == ClientProgressCommandState.ProtocolVersion &&
           packet.CommandEpoch > 0 && packet.NextSequence is > 0 and < long.MaxValue && packet.ProgressRevision >= 0;

    private static bool IsValidLegacyGuildAccepted(SessionAcceptedPacket packet, ClientProgressIdentity identity)
        => packet != null && packet.ProtocolVersion is 0 or 1 && identity.IsValid;

    private ProgressReconnectAttempt BeginProgressAttempt(string userId, string authToken, TaskCompletionSource<string> completion)
    {
        _progressConnectionGeneration++;
        _progressAcceptedGeneration = 0;
        _guildAcceptedGeneration = 0;
        _guildReplayGeneration = 0;
        _legacyGuildAcceptedPeer = null;
        _legacyGuildAcceptedGeneration = 0;
        _progressRecoveryRequired = false;
        _progressExpectedBatchSequence = 1;
        _progressBatchSequenceExhausted = false;
        _progressBatchSequenceExhaustionCause = ProgressBatchSequenceExhaustionCause.None;
        _progressPacketBudget.Clear();
        _openProgressBatch = null;
        _completedProgressBatch = null;
        DiscardProgressStages();
        _progressReconnect = new ProgressReconnectAttempt
        {
            Generation = _progressConnectionGeneration,
            UserId = userId,
            AuthToken = authToken,
            Completion = completion,
        };
        return _progressReconnect;
    }

    private void RetireProgressAttempt(ProgressReconnectAttempt attempt)
    {
        if (attempt == null || _progressReconnect != attempt)
            return;
        if (attempt.Peer != null)
            attempt.Peer.Disconnect();
        if (serverPeer == attempt.Peer)
            serverPeer = null;
        _progressAcceptedGeneration = 0;
        _openProgressBatch = null;
        _completedProgressBatch = null;
        _progressPacketBudget.Clear();
        DiscardProgressStages();
        _progressBatchSequenceExhausted = false;
        _progressBatchSequenceExhaustionCause = ProgressBatchSequenceExhaustionCause.None;
        _progressReconnect = null;
    }

    private NetworkEndpointConfig.GatewayEndpoint ResolveGatewayEndpoint()
        => NetworkEndpointConfig.ResolveGatewayEndpoint(
            string.IsNullOrWhiteSpace(gatewayHost) ? DefaultGatewayHost : gatewayHost,
            gatewayPort is > 0 and <= 65535 ? gatewayPort : DefaultGatewayPort);

    private void FailNormalProgressHandshake(NetPeer peer, string error)
    {
        // pending を消さず、次の明示 reconnect の完全 snapshot/accepted だけに復旧を委ねる。
        if (!IsCurrentProgressAttemptPeer(peer))
            return;
        ProgressReconnectAttempt attempt = _progressReconnect;
        CurrentSessionState = SessionState.Failed;
        if (_sessionHandshake == attempt.Completion)
            CompleteSessionHandshake(error);
        attempt.Completion.TrySetResult(error);
        RetireProgressAttempt(attempt);
    }

    /// <summary>
    /// reliable ordered の state 配信後に届く exact terminal だけで pending を確定します。
    /// 不一致、遅着、または通信結果が未確定の terminal は pending を残します。
    /// </summary>
    private void OnProgressTerminal(ProgressTerminalPacket packet, NetPeer peer)
    {
        if (!IsCurrentProgressAttemptPeer(peer) || _progressAcceptedGeneration != _progressConnectionGeneration ||
            CurrentSessionState != SessionState.Connected || _progressRecoveryRequired)
            return;

        ClientProgressIdentity identity = CurrentProgressIdentity();
        if (TradeProofEnabled || _progressBatchSequenceExhausted)
        {
            _progressCommands.CancelGatherRefreshRetry();
        }
        else if (_progressCommands.TryScheduleGatherRefreshRetry(identity, packet, _progressConnectionGeneration,
                (long)(Time.realtimeSinceStartupAsDouble * 1000d)))
            return; // Busy is a retry hint only; it never commits state or advances the frozen command.
        if (!_progressCommands.TryMatchTerminal(identity, packet, out ClientProgressPendingCommand completed))
            return;

#if DEVELOPMENT_BUILD
        if (DevelopmentDropNextGatherTerminal && string.Equals(completed.Operation, "Gather", StringComparison.Ordinal))
        {
            DevelopmentDropNextGatherTerminal = false;
            DevelopmentGatherTerminalDropped?.Invoke(completed, packet);
            peer.Disconnect();
            return;
        }
#endif

        bool recordedOk = packet.Recorded && string.Equals(packet.Outcome, "Ok", StringComparison.Ordinal);
        bool replay = recordedOk && packet.ProgressRevision <= _progressCommands.ProgressRevision;
        bool hasMatchingBatch = _completedProgressBatch != null && _completedProgressBatch.Kind == 2 &&
            _completedProgressBatch.CommandEpoch == packet.CommandEpoch && _completedProgressBatch.RequestedSequence == packet.RequestedSequence &&
            _completedProgressBatch.Operation == packet.Operation && _completedProgressBatch.ProgressRevision == packet.ProgressRevision;
        if (recordedOk && !replay && !hasMatchingBatch)
        {
            LatchProgressRecovery(peer);
            return;
        }
        if ((replay || !recordedOk) && (_completedProgressBatch != null || _openProgressBatch != null))
        {
            LatchProgressRecovery(peer);
            return;
        }
        if (recordedOk && hasMatchingBatch)
        {
            _progressCommands.ObserveCommittedRevision(packet.ProgressRevision);
            if (!CommitProgressStages()) { LatchProgressRecovery(peer); return; }
            _completedProgressBatch = null;
        }

        // Gateway は canonical state packet 群を terminal より前に同じ ReliableOrdered stream で送る。
        // event listener の例外でも pending を失わないため、通知が成功してから terminal を確定する。
        try
        {
            ProgressCommandCompleted?.Invoke(completed, packet);
        }
        catch
        {
            LatchProgressRecovery(peer);
            return;
        }
        _progressCommands.CompleteMatchedTerminal(completed, packet);
        if (_progressBatchSequenceExhaustionCause == ProgressBatchSequenceExhaustionCause.Command)
            RetireExhaustedProgressAttempt();
    }

    private readonly AdventureOperationClientState _adventureOperations = new();
    public bool IsAdventureOperationMode => _adventureOperations.IsAdventureMode;
    public string AdventureZoneInstanceId => _adventureOperations.ZoneInstanceId;
    public int AdventureTransferGeneration => _adventureOperations.TransferGeneration;
    public long AdventureOperationNextSequence => _adventureOperations.NextOperationSequence;
    public long AdventureOperationPermitEpoch => _adventureOperations.PermitEpoch;
    public long AdventureOperationInFlightSequence => _adventureOperations.InFlightOperationSequence;
    public string AdventureOperationInFlightKind => _adventureOperations.InFlightOperationKind;
    /// <summary>UI が安全に開始または同一 sequence を再送できる装備要求かを確認する。</summary>
    public bool CanRequestAdventureEquip(int slotIndex)
        => serverPeer != null && _adventureOperations.IsAdventureMode &&
           (_adventureOperations.CanBeginEquip(SessionId, AdventureZoneInstanceId, AdventureTransferGeneration) ||
            _adventureOperations.CanRetryEquip(slotIndex));
    /// <summary>固定 Node 操作の確定/拒否を HUD へ渡す。状態の権威は引き続き Gateway packet にある。</summary>
    public event Action<AdventureOperationResultPacket> AdventureOperationCompleted;

    /// <summary>
    /// remote progress (v2) セッションが確立していれば true。冒険操作は canonical command として
    /// v2 metadata と pending 凍結を伴って送り、Legacy では従来の permit 付き packet をそのまま送る。
    /// </summary>
    private bool IsRemoteProgressSessionActive
        => !TradeProofEnabled && CurrentSessionState == SessionState.Connected &&
           _progressAcceptedGeneration == _progressConnectionGeneration && _progressCommands.HasAcceptedSession;

    /// <summary>UI はこの入口だけで冒険操作を開始し、応答待ちには同一 request だけを再送できます。</summary>
    public bool TrySendAdventureInteraction(string nodeId, int interactionKind, string zoneInstanceId, int transferGeneration)
    {
        if (serverPeer == null)
            return false;
        string operation = string.Empty;
        if (IsRemoteProgressSessionActive &&
            !AdventureClientCommandMapper.TryResolveOperation(nodeId, interactionKind, GetComponent<ClientQuestSystem>(), out operation))
            return false;
        if (!_adventureOperations.TryBegin(nodeId, interactionKind, SessionId, zoneInstanceId, transferGeneration,
                out AdventureInteractionRequestPacket request))
            return false;

        request.Operation = operation;
        return SendAdventureCommand(operation, request);
    }

    public bool TryRetryAdventureInteraction()
    {
        if (serverPeer == null || !_adventureOperations.TryGetRetry(out AdventureInteractionRequestPacket request))
            return false;

        return RetryAdventureCommand(request.Operation, request);
    }

    /// <summary>装備操作を permit/sequence/execution 付きで送る。通常 Zone は Gateway 側が従来処理する。</summary>
    public bool TrySendAdventureEquip(int slotIndex)
    {
        if (!_adventureOperations.IsAdventureMode || serverPeer == null || !_adventureOperations.TryBeginEquip(slotIndex, out EquipmentEquipRequestPacket request))
            return false;

        return SendAdventureCommand("Equip", request);
    }

    /// <summary>装備解除を permit/sequence/execution 付きで送る。通常 Zone は Gateway 側が従来処理する。</summary>
    public bool TrySendAdventureUnequip(int equipSlot)
    {
        if (!_adventureOperations.IsAdventureMode || serverPeer == null || !_adventureOperations.TryBeginUnequip(equipSlot, out EquipmentUnequipRequestPacket request))
            return false;

        return SendAdventureCommand("Unequip", request);
    }

    public bool TryRetryAdventureEquip()
    {
        if (serverPeer == null || !_adventureOperations.TryGetEquipRetry(out EquipmentEquipRequestPacket request))
            return false;

        return RetryAdventureCommand("Equip", request);
    }

    /// <summary>指定枠の未完了装備要求だけを同一 sequence で再送する。</summary>
    public bool TryRetryAdventureEquip(int slotIndex)
    {
        if (serverPeer == null || !_adventureOperations.CanRetryEquip(slotIndex) ||
            !_adventureOperations.TryGetEquipRetry(out EquipmentEquipRequestPacket request))
            return false;

        return RetryAdventureCommand("Equip", request);
    }

    public bool TryRetryAdventureUnequip()
    {
        if (serverPeer == null || !_adventureOperations.TryGetUnequipRetry(out EquipmentUnequipRequestPacket request))
            return false;

        return RetryAdventureCommand("Unequip", request);
    }

    private bool SendAdventureCommand<T>(string operation, T packet) where T : class, IClientProgressCommandPacket, new()
    {
        if (!IsRemoteProgressSessionActive)
        {
            SendControlPacket(serverPeer, packet);
            return true;
        }
        // remote では v2 の pending が 1 件しか持てない。先行 command の終端待ちなら開始しない。
        if (!TrySendProgressCommand(operation, packet))
        {
            _adventureOperations.AbandonInFlightWithoutSend();
            return false;
        }
        return true;
    }

    private bool RetryAdventureCommand<T>(string operation, T packet) where T : class, IClientProgressCommandPacket, new()
    {
        if (!IsRemoteProgressSessionActive)
        {
            SendControlPacket(serverPeer, packet);
            return true;
        }
        // 終端が届いていない v2 pending は exact bytes をそのまま再送する（Gateway/Progress は冪等）。
        // 終端が届いて pending が消えた後の再試行は、同じ冒険 sequence のまま新しい v2 metadata で送る。
        if (_progressCommands.TryGetPendingForResume(CurrentProgressIdentity(), out byte[] frozen))
        {
            SendFrozenProgressCommand(serverPeer, frozen);
            return true;
        }
        return TrySendProgressCommand(operation, packet);
    }

    private void OnAdventureOperationPermit(AdventureOperationPermitPacket packet)
        => _adventureOperations.ApplyPermit(packet);

    private void OnAdventureOperationResult(AdventureOperationResultPacket packet)
    {
        _adventureOperations.Complete(packet);
        AdventureOperationCompleted?.Invoke(packet);
    }

    /// <summary>
    /// 接続処理を継続できなかった理由を警告として記録します。
    /// </summary>
    /// <param name="packet">処理対象のパケット。</param>
    private void OnSessionRejected(SessionRejectedPacket packet, NetPeer peer)
    {
        if (!TradeProofEnabled)
        {
            if (!IsCurrentProgressAttemptPeer(peer))
                return;
            // Gateway が直前の切断の正式な終了処理を完了するまで再 Hello を拒否する一時的な理由。
            // 同じ peer で間隔を空けて再送し、上限を超えた場合だけ失敗として扱う。
            if (packet.Reason == "SessionRetiring" && _sessionRetiringRetries < SessionRetiringMaxRetries)
            {
                float delay = Mathf.Min(SessionRetiringMaxDelaySeconds, Mathf.Pow(2f, _sessionRetiringRetries));
                _sessionRetiringRetries++;
                _sessionRetiringRetryAt = Time.realtimeSinceStartup + delay;
                Debug.Log($"[Client] Gateway is retiring the previous session; retrying hello in {delay:0.#}s ({_sessionRetiringRetries}/{SessionRetiringMaxRetries}).");
                return;
            }
            FailNormalProgressHandshake(peer, $"Gateway に拒否されました: {packet.Reason}");
            return;
        }

        if (serverPeer != peer)
            return;
        Debug.LogWarning($"[Client] Session rejected: {packet.Reason}");
        CompleteSessionHandshake($"Gateway に拒否されました: {packet.Reason}");
    }

    /// <summary>
    /// セッション確立待ちを終了させます。待っていない場合と、すでに結果が確定している場合は何もしません。
    /// </summary>
    /// <param name="error">失敗理由。成功時は <c>null</c>。</param>
    private void CompleteSessionHandshake(string error)
    {
        TaskCompletionSource<string> handshake = _sessionHandshake;
        if (handshake == null || handshake.Task.IsCompleted)
            return;

        handshake.TrySetResult(error);
    }

    /// <summary>
    /// ローカル所有者が確定している間だけ、入力をカメラ基準のワールド方向へ変換して Gateway へ送信します。
    /// </summary>
    protected override void Update()
    {
        base.Update();

        if (_sessionRetiringRetryAt >= 0f && Time.realtimeSinceStartup >= _sessionRetiringRetryAt)
        {
            _sessionRetiringRetryAt = -1f;
            ProgressReconnectAttempt retiringAttempt = _progressReconnect;
            if (!TradeProofEnabled && serverPeer != null && serverPeer.ConnectionState == ConnectionState.Connected &&
                retiringAttempt != null && retiringAttempt.Peer == serverPeer && IsCurrentProgressAttemptPeer(serverPeer))
                SendProgressSessionHello(serverPeer, retiringAttempt);
        }

        bool canRetryGather = IsRemoteProgressSessionActive && !_progressRecoveryRequired && !_progressBatchSequenceExhausted &&
            serverPeer != null && serverPeer.ConnectionState == ConnectionState.Connected &&
            IsCurrentProgressAttemptPeer(serverPeer) && HasLocalEntity;
        if (_progressCommands.TryGetGatherRefreshRetry(CurrentProgressIdentity(), _progressConnectionGeneration,
                canRetryGather, (long)(Time.realtimeSinceStartupAsDouble * 1000d), out byte[] gatherRetryBytes))
            SendFrozenProgressCommand(serverPeer, gatherRetryBytes);

        long nowUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (serverPeer != null && _adventureOperations.ShouldRefresh(nowUnixMilliseconds) &&
            _adventureOperations.TryCreateRefreshRequest(nowUnixMilliseconds, out AdventureOperationPermitRefreshRequestPacket refresh))
            SendControlPacket(serverPeer, refresh);

        if (serverPeer == null || !HasLocalEntity)
            return;

        Vector2 input = PlayerController.inputVector;
        ThirdPersonCamera camera = ThirdPersonCamera.Instance;
        if (!HudInputGate.IsModalOpen && camera != null && input.sqrMagnitude > 0.0001f)
        {
            Vector3 worldDir = camera.PlanarRight * input.x + camera.PlanarForward * input.y;
            input = new Vector2(worldDir.x, worldDir.z);
        }

        ResolveGameplayInput(
            HudInputGate.IsModalOpen,
            input,
            PlayerController.isJumping == 1,
            PlayerController.isSprinting,
            out Vector2 resolvedMoveInput,
            out bool resolvedJumpInput,
            out bool resolvedSprintInput);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (_developmentAutomationInputEnabled)
        {
            resolvedMoveInput = _developmentAutomationInput;
            resolvedJumpInput = false;
            resolvedSprintInput = _developmentAutomationSprint;
        }
#endif
        CurrentMoveInput = resolvedMoveInput;
        CurrentJumpInput = resolvedJumpInput;
        CurrentSprintInput = resolvedSprintInput;

        bool inputChanged = CurrentJumpInput != _lastSentJumpInput ||
            CurrentSprintInput != _lastSentSprintInput ||
            (CurrentMoveInput - _lastSentMoveInput).sqrMagnitude > MoveInputChangeEpsilonSqr;
        bool isMovingOrJumping = CurrentMoveInput.sqrMagnitude > 0.0001f || CurrentJumpInput;

        float now = Time.unscaledTime;
        if (inputChanged)
            _lastInputChangeTime = now;

        float elapsedSinceSend = now - _lastInputSendTime;
        // 変化直後の冗長送信ウィンドウ中は、アイドルでも 30Hz 送信を続けて Unreliable のロスを補償する。
        bool inChangeRedundancyWindow = now - _lastInputChangeTime < InputChangeRedundancySec;
        bool shouldSend = inputChanged
            || ((isMovingOrJumping || inChangeRedundancyWindow) && elapsedSinceSend >= MoveInputSendIntervalSec)
            || (!isMovingOrJumping && elapsedSinceSend >= IdleKeepAliveIntervalSec);

        if (shouldSend)
            SendCurrentMoveInput(now);

        PlayerController.isJumping = 0;
    }

    // 移動入力は最大 30Hz で送るため、送信ごとの new を避けて 1 個を使い回す。
    // SendObject は呼び出し中に writer へ書き切り、peer.Send も呼び出し時点で内部バッファへ
    // コピーするので、送信後にこのインスタンスを書き換えても送信済みの内容は変わらない。
    private readonly MoveInputPacket _moveInputPacket = new MoveInputPacket();

    private void SendCurrentMoveInput(float now)
    {
        _moveInputPacket.EntityId = LocalEntityId;
        _moveInputPacket.InputX = CurrentMoveInput.x;
        _moveInputPacket.InputY = CurrentMoveInput.y;
        _moveInputPacket.IsJumping = CurrentJumpInput;
        _moveInputPacket.IsSprinting = CurrentSprintInput;

        SendObject(serverPeer, _moveInputPacket, DeliveryMethod.Unreliable);

        _lastSentMoveInput = CurrentMoveInput;
        _lastSentJumpInput = CurrentJumpInput;
        _lastSentSprintInput = CurrentSprintInput;
        _lastInputSendTime = now;
    }
}
