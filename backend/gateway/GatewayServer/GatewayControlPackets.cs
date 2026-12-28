using System.Text;
using LiteNetLib.Utils;
using Seamless.LifecycleRecovery;

// NetPacketProcessor のハッシュは FullName ベースのため、Unity 側（名前空間なし）と合わせて global 名前空間に置く。

public sealed class ZoneLifecycleRecoveryBootstrapHello2Packet : LifecycleRecoveryPreparedEvidenceBody { }
public sealed class ZoneLifecycleRecoveryOwnerBindingReply2Packet : LifecycleRecoveryOwnerReplyBody { }
public sealed class ZoneLifecycleRecoveryOffer2Packet : LifecycleRecoveryBoundEvidenceBody { }
public sealed class ZoneLifecycleClaimRecoveryOffer2Packet : LifecycleRecoveryClaimBody { }
public sealed class ZoneLifecycleRecoveryCreateClaimAck2Packet : LifecycleRecoveryClaimAckBody { }
public sealed class ZoneLifecycleRecoveryTakeoverClaimAck2Packet : LifecycleRecoveryClaimAckBody { }
public sealed class ZoneLifecycleRecoveryCheckpointRequest2Packet : LifecycleRecoveryClaimBody { }
public sealed class ZoneLifecycleRecoveryCheckpointAck2Packet : LifecycleRecoveryClaimAckBody { }
public sealed class ZoneLifecycleRecoveryLocatedClaimAck2Packet : LifecycleRecoveryClaimAckBody { }
public sealed class ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet : LifecycleRecoveryClaimAckBody { }
public sealed class ZoneLifecycleRecoveryCloseBegin2Packet : LifecycleRecoveryLifecycleCommandBody { }
public sealed class ZoneLifecycleRecoveryLifecycleResultAck2Packet : LifecycleRecoveryLifecycleCommandBody { }
public sealed class ZoneLifecycleRecoveredEventOffer2Packet : LifecycleRecoveryRecoveredEventOfferBody { }
public sealed class ZoneLifecycleRecoveredEventAck2Packet : LifecycleRecoveryRecoveredEventAckBody { }
public sealed class ZoneLifecycleRecoveredGatherResult2Packet : LifecycleRecoveryRecoveredGatherResultBody { }

/// <summary>クライアントがセッション作成を要求するために Gateway へ送信します。</summary>
public sealed class SessionHelloPacket
{
    public string AuthToken  { get; set; } = string.Empty;
    public string UserId     { get; set; } = string.Empty;
    public int InitialZoneId { get; set; } = -1;
    public string InitialZoneName { get; set; } = string.Empty;
}

/// <summary>Progress protocol v2 のセッション開始要求。5E-C で handler を接続するまで送信しません。</summary>
public sealed class SessionHello2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string AuthToken { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public int InitialZoneId { get; set; } = -1;
    public string InitialZoneName { get; set; } = string.Empty;
}

/// <summary>セッションが受理されたときに Gateway からクライアントへ送信します。</summary>
public sealed class SessionAcceptedPacket
{
    public string SessionId { get; set; } = string.Empty;
    public int    ZoneId    { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long NextSequence { get; set; }
    public long ProgressRevision { get; set; }
    public bool IsAdventureMode { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long AdventurePermitEpoch { get; set; }
    public long AdventurePermitExpiresAtUnixMilliseconds { get; set; }
    public int TransferGeneration { get; set; }
    public string ZoneInstanceId { get; set; } = string.Empty;
}

/// <summary>Progress command の永続化済み終端結果。Gateway handler 接続は 5E-C で行います。</summary>
public sealed class ProgressTerminalPacket
{
    public int ProtocolVersion { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public long CommandEpoch { get; set; }
    public long RequestedSequence { get; set; }
    public long NextSequence { get; set; }
    public long ProgressRevision { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>Canonical progress-state batch header. Every following state packet is committed only by its matching end marker.</summary>
public sealed class ProgressStateBatchBeginPacket
{
    public int ProtocolVersion { get; set; }
    public long BatchSequence { get; set; }
    public int Kind { get; set; }
    public string Operation { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long RequestedSequence { get; set; }
    public long ProgressRevision { get; set; }
    public int ChangedDomainMask { get; set; }
    public int InventorySlotCount { get; set; }
    public int EquipmentSlotCount { get; set; }
    public int CurrencyCount { get; set; }
    public int StatusCount { get; set; }
    public int QuestCount { get; set; }
    public int QuestObjectiveCount { get; set; }
    public int SkillCount { get; set; }
    public int SkillLoadoutCount { get; set; }
    public int CompendiumCount { get; set; }
    public int ShopCatalogCount { get; set; }
    public int RecipeCount { get; set; }
    public int RecipeIngredientCount { get; set; }
}

/// <summary>Canonical progress-state batch commit marker. Its identity and counts must equal the corresponding begin marker.</summary>
public sealed class ProgressStateBatchEndPacket
{
    public int ProtocolVersion { get; set; }
    public long BatchSequence { get; set; }
    public int Kind { get; set; }
    public string Operation { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long RequestedSequence { get; set; }
    public long ProgressRevision { get; set; }
    public int ChangedDomainMask { get; set; }
    public int InventorySlotCount { get; set; }
    public int EquipmentSlotCount { get; set; }
    public int CurrencyCount { get; set; }
    public int StatusCount { get; set; }
    public int QuestCount { get; set; }
    public int QuestObjectiveCount { get; set; }
    public int SkillCount { get; set; }
    public int SkillLoadoutCount { get; set; }
    public int CompendiumCount { get; set; }
    public int ShopCatalogCount { get; set; }
    public int RecipeCount { get; set; }
    public int RecipeIngredientCount { get; set; }
}

/// <summary>Gateway が完全同期・転送確定後に発行する、現在の所有関係へ束縛した操作許可です。</summary>
public sealed class AdventureOperationPermitPacket
{
    /// <summary>この binding で冒険操作を有効にするか。false は client 側の permit/in-flight を明示的に破棄します。</summary>
    public bool IsAdventureMode { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long AdventurePermitEpoch { get; set; }
    public long ExpiresAtUnixMilliseconds { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public int ZoneId { get; set; }
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

/// <summary>長時間の同一ゾーン滞在中、現在の permit を同じ所有関係で更新する要求です。</summary>
public sealed class AdventureOperationPermitRefreshRequestPacket
{
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

/// <summary>Client から Gateway へ送る固定地点操作。NodeId は通常装備操作では空です。</summary>
public sealed class AdventureInteractionRequestPacket
{
    public string NodeId { get; set; } = string.Empty;
    public int InteractionKind { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
    /// <summary>remote progress では canonical command として実行する。Client が宣言する operation と v2 command metadata。Legacy では未使用（0 / 空）。</summary>
    public string Operation { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway から Client へ返す、保存済みまたは明示拒否の操作結果です。</summary>
public sealed class AdventureOperationResultPacket
{
    public string InteractionExecutionId { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public bool Succeeded { get; set; }
    public string ResultCode { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    /// <summary>永続終端結果として watermark を進めた場合だけ true。</summary>
    public bool SequenceConsumed { get; set; }
    /// <summary>同一 execution/sequence を再送してよい場合だけ true。</summary>
    public bool Retryable { get; set; }
}

/// <summary>Gateway から Zone へ送る、Gateway 検証済みの固定地点操作です。</summary>
public sealed class AdventureZoneInteractionRequestPacket
{
    public string NodeId { get; set; } = string.Empty;
    public int InteractionKind { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
    public string UserId { get; set; } = string.Empty;
}

/// <summary>Zone が位置・Node検証済みの結果を Gateway へ返すための骨格です。</summary>
public sealed class AdventureZoneInteractionResultPacket
{
    public string NodeId { get; set; } = string.Empty;
    public int InteractionKind { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
    /// <summary>Zone が session から再構成した対象 user。Gateway は client 申告値を使わない。</summary>
    public string UserId { get; set; } = string.Empty;
    public bool Verified { get; set; }
    public string ResultCode { get; set; } = string.Empty;
}

/// <summary>セッション要求が拒否されたときに Gateway からクライアントへ送信します。</summary>
public sealed class SessionRejectedPacket
{
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// VS-00 Development diagnostics の型付き要求です。client 側の SessionId は信用せず、
/// Gateway が認証済み peer から再構成して権威 Zone へ転送します。
/// </summary>
public sealed class DevelopmentScenarioCommandRequestPacket
{
    public int EntityId { get; set; }
    public int Command { get; set; }
}

/// <summary>Gateway が認証済み peer の session を再構成して Zone へ送る VS-00 診断要求です。</summary>
public sealed class DevelopmentScenarioCommandPacket
{
    public int EntityId { get; set; }
    public int Command { get; set; }
    public string SessionId { get; set; } = string.Empty;
}

/// <summary>VS-00 harness が Gateway 権威の進行 snapshot を要求します。</summary>
public sealed class DevelopmentProgressProbeRequestPacket { }

/// <summary>Gateway と Client が比較する canonical progress digest です。</summary>
public sealed class DevelopmentProgressProbePacket
{
    public string InventoryDigest { get; set; } = string.Empty;
    public string QuestDigest { get; set; } = string.Empty;
    public bool HasNonEmptyInventory { get; set; }
    public bool HasQuestProgress { get; set; }
}

/// <summary>ゾーンサーバーが Gateway に自身を利用可能な接続先として登録するために送信します。</summary>
public sealed class ZoneRegisterPacket
{
    public string ServerSecret { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;

    /// <summary>LiteNetLib ルーティング用の整数ゾーン ID（Zone が自己割り当て）。</summary>
    public int ZoneId { get; set; }

    /// <summary>ZoneManager から払い出された GUID。</summary>
    public string ZoneManagerId { get; set; } = string.Empty;
    /// <summary>Zone process が起動ごとに生成する不透明 boot identity。</summary>
    public string BootLifecycleId { get; set; } = string.Empty;
    /// <summary>認証済み専用 Zone registration 由来の Adventure 操作境界。</summary>
    public bool IsAdventureMode { get; set; }
}

/// <summary>V2 registration tuple. V1/V2 の既存 wire layout は変更しません。</summary>
public sealed class ZoneRegister2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string ServerSecret { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public int ZoneId { get; set; }
    public string ZoneManagerId { get; set; } = string.Empty;
    public long ZoneGeneration { get; set; }
}

/// <summary>
/// V3 registration tuple. V1/V2 の wire layout は変更せず、process boot identity を明示します。
/// Gateway はこの値を client binding と管理 command の物理 Zone fence に使います。
/// </summary>
public sealed class ZoneRegister3Packet
{
    public int ProtocolVersion { get; set; } = 3;
    public string ServerSecret { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public int ZoneId { get; set; }
    public string ZoneManagerId { get; set; } = string.Empty;
    public long ZoneGeneration { get; set; }
    /// <summary>Zone process が起動ごとに生成する不透明 boot identity。</summary>
    public string BootLifecycleId { get; set; } = string.Empty;
    public bool IsAdventureMode { get; set; }
}

/// <summary>V4 registration tuple。V3 に認証済み座標 frame を追加します。</summary>
public sealed class ZoneRegister4Packet
{
    public int ProtocolVersion { get; set; } = 4;
    public string ServerSecret { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public int ZoneId { get; set; }
    public string ZoneManagerId { get; set; } = string.Empty;
    public long ZoneGeneration { get; set; }
    public string BootLifecycleId { get; set; } = string.Empty;
    public bool IsAdventureMode { get; set; }
    /// <summary>Zone 固有 double 原点を解釈する wire 版です。</summary>
    public int CoordinateProtocolVersion { get; set; }
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double OriginZ { get; set; }
}

/// <summary>ゾーン登録要求への応答として Gateway から送信します。</summary>
public sealed class ZoneRegisterAckPacket
{
    public int    ZoneId   { get; set; }
    public bool   Accepted { get; set; }
    public string Reason   { get; set; } = string.Empty;
}

/// <summary>クライアントをゾーンへ参加させるときに Gateway からゾーンサーバーへ送信します。</summary>
public sealed class ClientJoinPacket
{
    public string SessionId      { get; set; } = string.Empty;
    public string UserId         { get; set; } = string.Empty;
    public int TransferSequence  { get; set; }
    /// <summary>true のとき、初回ログインではなくゾーン間移動による参加です。</summary>
    public bool   IsZoneTransfer { get; set; }
    public bool   IsPrewarm { get; set; }
    /// <summary>ゾーン間移動時の継続座標。IsZoneTransfer=true のときのみ有効。</summary>
    public float SpawnX { get; set; }
    public float SpawnY { get; set; }
    public float SpawnZ { get; set; }
    public float VelocityX { get; set; }
    public float VelocityY { get; set; }
    public float VelocityZ { get; set; }
    public int CurrentHealth { get; set; } = -1;
    public int MaxHealth { get; set; }
    public int Attack { get; set; }
    /// <summary>VS-04 handshake 導入までは旧ビルドとの混在を許可しない派生固定防御値です。</summary>
    public int FlatDefense { get; set; }
}

/// <summary>V2 remote initial-admission request; Result2 and Cancel2 echo this complete tuple.</summary>
public sealed class ClientJoin2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public float SpawnX { get; set; } public float SpawnY { get; set; } public float SpawnZ { get; set; }
    public float VelocityX { get; set; } public float VelocityY { get; set; } public float VelocityZ { get; set; }
    public int CurrentHealth { get; set; } = -1; public int MaxHealth { get; set; } public int Attack { get; set; } public int FlatDefense { get; set; }
}

public sealed class ZoneInitialAdmissionResult2Packet
{
    public int ProtocolVersion { get; set; } = 2; public string Outcome { get; set; } = string.Empty; public string Reason { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
}

public sealed class ZoneInitialAdmissionCancel2Packet
{
    public int ProtocolVersion { get; set; } = 2; public string Reason { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
}

/// <summary>Zone's bounded evidence that a canceled CreateNew admission never opened its event path.</summary>
public sealed class ZoneInitialAdmissionCleanupProof2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public bool CreateNewSucceeded { get; set; } public bool EventPathNeverOpened { get; set; }
    public bool LocalSealCloseSucceeded { get; set; } public bool StorageUnknown { get; set; }
    public bool ExistingJournal { get; set; } public bool CleanupUnknown { get; set; }
}

/// <summary>Gateway acknowledges a cleanup proof. ReceiptId is a stable correlation UUID, never authority.</summary>
public sealed class ZoneInitialAdmissionCleanupAck2Packet
{
    public int ProtocolVersion { get; set; } = 2; public string ReceiptId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
}

/// <summary>Zone confirms a matching cleanup acknowledgement. ReceiptId remains correlation only.</summary>
public sealed class ZoneInitialAdmissionCleanupAckReceipt2Packet
{
    public int ProtocolVersion { get; set; } = 2; public string ReceiptId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
}

/// <summary>C2 committed-admission handoff. It has no player-vitals fields.</summary>
public sealed class ZoneAdmissionCommitted2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
}

/// <summary>Receipt for the same committed-admission tuple. It has no player-vitals fields.</summary>
public sealed class ZoneAdmissionCommittedReceipt2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
}


public sealed class ZoneGatherPermitRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string PermitId { get; set; } = string.Empty; public long CommandEpoch { get; set; } public long Sequence { get; set; }
    public string Operation { get; set; } = string.Empty; public string CommandInputHash { get; set; } = string.Empty;
    public int FrozenRequestByteCount { get; set; }
    public string NodeId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

/// <summary>Remote player entity binding tied to one exact active C2 admission.</summary>
public sealed class PlayerEntityBinding2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public int EntityId { get; set; }
}
public sealed class ZoneGatherPermitGrant2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string PermitId { get; set; } = string.Empty; public long CommandEpoch { get; set; } public long Sequence { get; set; }
    public string Operation { get; set; } = string.Empty; public string CommandInputHash { get; set; } = string.Empty;
    public int FrozenRequestByteCount { get; set; }
}
public sealed class ZoneGatherPermitRelease2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string PermitId { get; set; } = string.Empty; public long CommandEpoch { get; set; } public long Sequence { get; set; }
    public string Operation { get; set; } = string.Empty; public string CommandInputHash { get; set; } = string.Empty;
    public int FrozenRequestByteCount { get; set; }
}
public sealed class ZoneGatherPermitReleaseReceipt2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string PermitId { get; set; } = string.Empty; public long CommandEpoch { get; set; } public long Sequence { get; set; }
    public string Operation { get; set; } = string.Empty; public string CommandInputHash { get; set; } = string.Empty;
    public int FrozenRequestByteCount { get; set; }
}

/// <summary>Zone-owned recovery evidence for one still-active Gather permit. This is not an admission packet.</summary>
public class ZoneGatherPermitRecoveryOffer2
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty;
    public string TransferId { get; set; } = string.Empty;
    public string PermitId { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public string Operation { get; set; } = string.Empty;
    public string CommandInputHash { get; set; } = string.Empty;
    public int FrozenRequestByteCount { get; set; }
    public string LeaseHolderId { get; set; } = string.Empty;
    public string LeaseRequestId { get; set; } = string.Empty;
    public string LeaseMode { get; set; } = string.Empty;
    public long LeaseRuntimeGeneration { get; set; }
    public long LeaseFencingToken { get; set; }
    public long LeaseExpiresUnixMilliseconds { get; set; }
}

/// <summary>Echoes an immutable offer and binds only a strictly newer same-session consumer as its recovery peer.</summary>
public sealed class ZoneGatherPermitRecoveryClaim2 : ZoneGatherPermitRecoveryOffer2
{
    public long CurrentConsumerEpoch { get; set; }
    public string CurrentConsumerClaimId { get; set; } = string.Empty;
    public string CurrentGatewayInstanceId { get; set; } = string.Empty;
    public long CurrentRoutingOwnerFencingToken { get; set; }
}
/// <summary>Gateway が記録済み close/switch の後に送る、source placement の退役要求です。</summary>
public sealed class ZoneSourceRetire2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string RetirementId { get; set; } = string.Empty; public string RetirementReason { get; set; } = string.Empty; public long FinalEventSequence { get; set; }
}

/// <summary>Gateway asks the exact active Zone C2 lifecycle to stop admitting new production work.</summary>
public sealed class ZoneNormalCloseBegin2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty; public string AuthSessionId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; } public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; } public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty; public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty; public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string RetirementId { get; set; } = string.Empty;
}

/// <summary>Zone's durable normal-close drain result. It remains a semantic obligation until 6A accepts Close.</summary>
public sealed class ZoneNormalCloseReady2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty; public string AuthSessionId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; } public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; } public string PlacementId { get; set; } = string.Empty;
    public string ZoneId { get; set; } = string.Empty; public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty; public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string RetirementId { get; set; } = string.Empty; public long FinalEventSequence { get; set; }
}

public static class ZoneNormalClosePacketValidation
{
    public static bool IsValid(ZoneNormalCloseBegin2Packet? packet) => packet is not null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, null);
    public static bool IsValid(ZoneNormalCloseReady2Packet? packet) => packet is not null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.FinalEventSequence);
    private static bool Valid(int protocol, string sessionId, string userId, string authSessionId, long sessionEpoch, long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long routingOwnerFencingToken, string placementId, string zoneId, string zoneName, long zoneGeneration, string admissionAttemptId, string admissionPurpose, string transferId, string retirementId, long? finalEventSequence)
        => ZoneEventTransportPacketValidation.HasValidAdmissionTuple(protocol, sessionId, userId, authSessionId, sessionEpoch, consumerEpoch, consumerClaimId, gatewayInstanceId, routingOwnerFencingToken, placementId, zoneId, zoneName, zoneGeneration, admissionAttemptId, admissionPurpose, transferId) && CanonicalD(retirementId) && (!finalEventSequence.HasValue || finalEventSequence.Value >= 0);
    private static bool CanonicalD(string value) { Guid id; return Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && id.ToString("D") == value; }
}
public sealed class ZoneSourceRetireReceipt2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string RetirementId { get; set; } = string.Empty; public string RetirementReason { get; set; } = string.Empty; public long FinalEventSequence { get; set; }
    public string ReceiptId { get; set; } = string.Empty;
}
public sealed class ZoneSourceRetireConfirm2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string RetirementId { get; set; } = string.Empty; public string RetirementReason { get; set; } = string.Empty; public long FinalEventSequence { get; set; }
    public string ReceiptId { get; set; } = string.Empty;
}
public sealed class ZoneNormalRetirementApplied2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string RetirementId { get; set; } = string.Empty; public string RetirementReason { get; set; } = string.Empty; public long FinalEventSequence { get; set; }
    public string SourceRetireReceiptId { get; set; } = string.Empty; public string AppliedId { get; set; } = string.Empty;
}
public sealed class ZoneNormalRetirementAppliedReceipt2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string SessionId { get; set; } = string.Empty; public string UserId { get; set; } = string.Empty;
    public string AuthSessionId { get; set; } = string.Empty; public long SessionEpoch { get; set; }
    public long ConsumerEpoch { get; set; } public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty; public long RoutingOwnerFencingToken { get; set; }
    public string PlacementId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty; public long ZoneGeneration { get; set; }
    public string AdmissionAttemptId { get; set; } = string.Empty;
    public string AdmissionPurpose { get; set; } = string.Empty; public string TransferId { get; set; } = string.Empty;
    public string RetirementId { get; set; } = string.Empty; public string RetirementReason { get; set; } = string.Empty; public long FinalEventSequence { get; set; }
    public string SourceRetireReceiptId { get; set; } = string.Empty; public string AppliedId { get; set; } = string.Empty;
}
public static class ZoneSourceRetirePacketValidation
{
    public static bool IsValid(ZoneSourceRetire2Packet? packet) => packet is not null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, null);
    public static bool IsValid(ZoneSourceRetireReceipt2Packet? packet) => packet is not null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.ReceiptId);
    public static bool IsValid(ZoneSourceRetireConfirm2Packet? packet) => packet is not null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.ReceiptId);
    public static bool IsValid(ZoneNormalRetirementApplied2Packet? packet) => packet is not null && packet.RetirementReason == "Close" && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.SourceRetireReceiptId) && CanonicalD(packet.AppliedId);
    public static bool IsValid(ZoneNormalRetirementAppliedReceipt2Packet? packet) => packet is not null && packet.RetirementReason == "Close" && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.SourceRetireReceiptId) && CanonicalD(packet.AppliedId);
    private static bool Valid(int protocol, string? sessionId, string? userId, string? authSessionId, long sessionEpoch, long consumerEpoch, string? consumerClaimId, string? gatewayInstanceId, long routingOwnerFencingToken, string? placementId, string? zoneId, string? zoneName, long zoneGeneration, string? admissionAttemptId, string? admissionPurpose, string? transferId, string? retirementId, string? retirementReason, long finalEventSequence, string? receiptId)
    {
        return ZoneEventTransportPacketValidation.HasValidAdmissionTuple(protocol, sessionId, userId, authSessionId, sessionEpoch, consumerEpoch, consumerClaimId, gatewayInstanceId, routingOwnerFencingToken, placementId, zoneId, zoneName, zoneGeneration, admissionAttemptId, admissionPurpose, transferId) && CanonicalD(retirementId) && (retirementReason == "Close" || retirementReason == "Switch") && finalEventSequence >= 0 && (receiptId is null || CanonicalD(receiptId));
    }
    private static bool CanonicalD(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
}
/// <summary>Frozen E1 journal bytes and lease proof. Handler attachment is deferred to E2a-2.</summary>
public sealed class ZoneProgressEventRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string AttemptId { get; set; } = string.Empty; public string HolderId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty; public string ZoneId { get; set; } = string.Empty;
    public long RuntimeGeneration { get; set; } public string UserId { get; set; } = string.Empty;
    public long SessionEpoch { get; set; } public string PlacementId { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty; public long FencingToken { get; set; }
    public long ExpiresUnixMilliseconds { get; set; } public byte[] SavedBytes { get; set; } = [];
}

/// <summary>E1 terminal echo. Recorded outcomes are acknowledged only by the existing bridge/client rules.</summary>
public sealed class ZoneProgressEventTerminal2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string AttemptId { get; set; } = string.Empty; public long RuntimeGeneration { get; set; }
    public long FencingToken { get; set; } public string PlacementId { get; set; } = string.Empty;
    public string EventId { get; set; } = string.Empty; public long EventSequence { get; set; }
    public string EventKind { get; set; } = string.Empty; public string SavedBytesSha256 { get; set; } = string.Empty;
    public bool Recorded { get; set; } public string Outcome { get; set; } = string.Empty;
}

/// <summary>Shared E2a-1 wire bounds and structural checks. Payload decoding remains the E1 decoder boundary.</summary>
public static class ZoneEventTransportPacketValidation
{
    public const int ProtocolVersion = 2;
    public const int MinSavedBytes = 1;
    public const int MaxSavedBytes = 32 * 1024;
    public const int MaxSerializedRequestBytes = 34 * 1024;

    public static bool IsValid(ZoneAdmissionCommitted2Packet? packet) => packet is not null && HasValidAdmissionTuple(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId);
    public static bool IsValid(ZoneAdmissionCommittedReceipt2Packet? packet) => packet is not null && HasValidAdmissionTuple(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId);
    public static bool IsValid(ZoneProgressEventRequest2Packet? packet)
    {
        return packet is not null && packet.ProtocolVersion == ProtocolVersion && CanonicalD(packet.AttemptId) && CanonicalN(packet.HolderId) && CanonicalN(packet.RequestId) && Text(packet.ZoneId) && packet.RuntimeGeneration > 0 && Text(packet.UserId) && packet.SessionEpoch > 0 && CanonicalD(packet.PlacementId) && packet.Mode is "Active" or "Recovery" && packet.FencingToken > 0 && packet.ExpiresUnixMilliseconds > 0 && HasValidSavedBytesLength(packet.SavedBytes) && SerializedLength(packet) <= MaxSerializedRequestBytes;
    }
    public static bool IsValid(ZoneProgressEventTerminal2Packet? packet)
    {
        return packet is not null && packet.ProtocolVersion == ProtocolVersion && CanonicalD(packet.AttemptId) && packet.RuntimeGeneration > 0 && packet.FencingToken > 0 && CanonicalD(packet.PlacementId) && CanonicalD(packet.EventId) && packet.EventSequence > 0 && IsKnownTerminalOutcome(packet.EventKind, packet.Outcome) && LowerSha256(packet.SavedBytesSha256);
    }
    public static bool IsAcknowledgable(ZoneProgressEventTerminal2Packet? packet) => IsValid(packet) && packet!.Recorded;
    public static bool HasValidSavedBytesLength(byte[]? savedBytes) => savedBytes is { Length: >= MinSavedBytes and <= MaxSavedBytes };
    public static bool IsKnownTerminalOutcome(string? eventKind, string? outcome) => eventKind == "EnemyKilled"
        ? outcome is "Ok" or "UnknownEnemy" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive"
        : eventKind == "ZoneVisited" && outcome is "Ok" or "NoChange" or "LimitReached" or "PlacementNotRegistered" or "PlacementMismatch" or "PlacementInactive";

    public static bool HasValidAdmissionTuple(int protocol, string? sessionId, string? userId, string? authSessionId, long sessionEpoch, long consumerEpoch, string? consumerClaimId, string? gatewayInstanceId, long routingOwnerFencingToken, string? placementId, string? zoneId, string? zoneName, long zoneGeneration, string? admissionAttemptId, string? admissionPurpose, string? transferId)
        => protocol == ProtocolVersion && Text(sessionId) && Text(userId) && CanonicalD(authSessionId) && sessionEpoch > 0 && consumerEpoch > 0 && CanonicalD(consumerClaimId) && Text(gatewayInstanceId) && routingOwnerFencingToken > 0 && CanonicalD(placementId) && CanonicalZoneManagerId(zoneId) && Text(zoneName) && zoneGeneration > 0 && CanonicalD(admissionAttemptId) && HasValidAdmissionPurpose(admissionPurpose, transferId);
    public static bool HasValidAdmissionPurpose(string? admissionPurpose, string? transferId) => admissionPurpose == "Initial" ? transferId == string.Empty : admissionPurpose == "Transfer" && CanonicalD(transferId);
    private static int SerializedLength(ZoneProgressEventRequest2Packet packet) { var processor = new NetPacketProcessor(); var writer = new NetDataWriter(); processor.Write(writer, packet); return writer.Length; }
    private static bool Text(string? value) { try { return !string.IsNullOrWhiteSpace(value) && new UTF8Encoding(false, true).GetByteCount(value) <= 128; } catch (EncoderFallbackException) { return false; } }
    private static bool CanonicalD(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool CanonicalN(string? value) => Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == value;
    // ZoneManager が発番する zone id は "N" 形式 (ZoneManagerServer.cs の proposedZoneId)。テストの固定値は "D" なので両方を正準として受ける。
    private static bool CanonicalZoneManagerId(string? value) => CanonicalD(value) || CanonicalN(value);
    private static bool LowerSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char character in value) if (!(character is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}

/// <summary>Signed Step 7A artifact. PayloadBase64 is the canonical binary payload, never JSON.</summary>
public sealed class ZoneTransferSkillHandoff2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string PayloadBase64 { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public string Mac { get; set; } = string.Empty;
}

/// <summary>Stable exact acknowledgement; its echoed payload contains both complete C2 tuples.</summary>
public sealed class ZoneTransferSkillHandoffAck2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string HandoffId { get; set; } = string.Empty;
    public string TransferId { get; set; } = string.Empty;
    public string PayloadBase64 { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public string Acknowledgement { get; set; } = string.Empty;
}

public static class ZoneTransferSkillHandoffPacketValidation
{
    public static bool IsValid(ZoneTransferSkillHandoff2Packet? packet) => packet is not null && packet.ProtocolVersion == 2 && CanonicalHash(packet.PayloadHash) && CanonicalMac(packet.Mac) && !string.IsNullOrEmpty(packet.PayloadBase64) && packet.PayloadBase64.Length <= 16 * 1024;
    public static bool IsValid(ZoneTransferSkillHandoffAck2Packet? packet) => packet is not null && packet.ProtocolVersion == 2 && CanonicalD(packet.HandoffId) && CanonicalD(packet.TransferId) && CanonicalHash(packet.PayloadHash) && !string.IsNullOrEmpty(packet.PayloadBase64) && packet.PayloadBase64.Length <= 16 * 1024 && !string.IsNullOrEmpty(packet.Acknowledgement) && packet.Acknowledgement.Length <= 20 * 1024;
    private static bool CanonicalD(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool CanonicalHash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool CanonicalMac(string? value) => CanonicalHash(value);
}


public static class ZoneGatherPermitPacketValidation
{
    public const int MinFrozenRequestByteCount = 1;
    public const int MaxFrozenRequestByteCount = 32 * 1024;
    public static bool IsValid(ZoneGatherPermitRequest2Packet? packet) => packet != null && packet.NodeId != null && System.Text.Encoding.UTF8.GetByteCount(packet.NodeId) <= 128 && packet.TransferGeneration >= 0 && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    public static bool IsValid(ZoneGatherPermitGrant2Packet? packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    public static bool IsValid(ZoneGatherPermitRelease2Packet? packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    public static bool IsValid(ZoneGatherPermitReleaseReceipt2Packet? packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    private static bool Valid(int protocol, string? sessionId, string? userId, string? authSessionId, long sessionEpoch, long consumerEpoch, string? consumerClaimId, string? gatewayInstanceId, long routingOwnerFencingToken, string? placementId, string? zoneId, string? zoneName, long zoneGeneration, string? admissionAttemptId, string? admissionPurpose, string? transferId, string? permitId, long commandEpoch, long sequence, string? operation, string? commandInputHash, int frozenRequestByteCount)
        => ZoneEventTransportPacketValidation.HasValidAdmissionTuple(protocol, sessionId, userId, authSessionId, sessionEpoch, consumerEpoch, consumerClaimId, gatewayInstanceId, routingOwnerFencingToken, placementId, zoneId, zoneName, zoneGeneration, admissionAttemptId, admissionPurpose, transferId) && CanonicalD(permitId) && commandEpoch > 0 && sequence > 0 && sequence < long.MaxValue && operation == "Gather" && UpperSha256(commandInputHash) && frozenRequestByteCount >= MinFrozenRequestByteCount && frozenRequestByteCount <= MaxFrozenRequestByteCount;
    private static bool CanonicalD(string? value) { Guid id; return Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && id.ToString("D") == value; }
    private static bool UpperSha256(string? value) { if (value is null || value.Length != 64) return false; foreach (char c in value) if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'))) return false; return true; }
}

public static class ZoneGatherPermitRecoveryPacketValidation
{
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);
    public static bool IsValid(ZoneGatherPermitRecoveryOffer2? packet) => packet is not null && ZoneGatherPermitPacketValidation.IsValid(new ZoneGatherPermitRequest2Packet
    {
        ProtocolVersion=packet.ProtocolVersion, SessionId=packet.SessionId, UserId=packet.UserId, AuthSessionId=packet.AuthSessionId, SessionEpoch=packet.SessionEpoch,
        ConsumerEpoch=packet.ConsumerEpoch, ConsumerClaimId=packet.ConsumerClaimId, GatewayInstanceId=packet.GatewayInstanceId, RoutingOwnerFencingToken=packet.RoutingOwnerFencingToken,
        PlacementId=packet.PlacementId, ZoneId=packet.ZoneId, ZoneName=packet.ZoneName, ZoneGeneration=packet.ZoneGeneration, AdmissionAttemptId=packet.AdmissionAttemptId,
        AdmissionPurpose=packet.AdmissionPurpose, TransferId=packet.TransferId, PermitId=packet.PermitId, CommandEpoch=packet.CommandEpoch, Sequence=packet.Sequence,
        Operation=packet.Operation, CommandInputHash=packet.CommandInputHash, FrozenRequestByteCount=packet.FrozenRequestByteCount,
    }) && CanonicalN(packet.LeaseHolderId) && CanonicalN(packet.LeaseRequestId) && packet.LeaseMode == "Active" &&
        packet.LeaseRuntimeGeneration == packet.ZoneGeneration && packet.LeaseFencingToken > 0 &&
        packet.LeaseExpiresUnixMilliseconds > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&
        packet.LeaseExpiresUnixMilliseconds <= 253_402_300_799_999L;
    public static bool IsValid(ZoneGatherPermitRecoveryClaim2? packet) => IsValid((ZoneGatherPermitRecoveryOffer2?)packet) && packet!.CurrentConsumerEpoch > packet.ConsumerEpoch &&
        CanonicalD(packet.CurrentConsumerClaimId) && GatewayText(packet.CurrentGatewayInstanceId) && packet.CurrentRoutingOwnerFencingToken > 0;
    private static bool CanonicalN(string? value) => Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == value;
    private static bool CanonicalD(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool GatewayText(string? value) { try { return !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && StrictUtf8.GetByteCount(value) <= 512; } catch (System.Text.EncoderFallbackException) { return false; } }
}
/// <summary>クライアントが切断したことをゾーンサーバーへ通知するために Gateway から送信します。</summary>
public sealed class ClientLeavePacket
{
    public string SessionId      { get; set; } = string.Empty;
    public bool   IsZoneTransfer { get; set; }
}

/// <summary>Zone が現在所有するプレイヤー entity と Gateway session/user を結びます。</summary>
public sealed class PlayerEntityBindingPacket
{
    public string SessionId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public int EntityId { get; set; } = -1;
}

/// <summary>
/// クライアントを別ゾーンへ移動するよう、ゾーンサーバーから Gateway へ要求します。
/// 移動先の選択は Gateway が ZoneManager に委譲します。
/// </summary>
public sealed class ZoneTransferRequestPacket
{
    public string SessionId { get; set; } = string.Empty;
    public string TargetZoneName { get; set; } = string.Empty;
    public bool IsPrewarm { get; set; }
    /// <summary>境界通過時のワールド座標。新ゾーンでそのまま使用する。</summary>
    public float SpawnX { get; set; }
    public float SpawnY { get; set; }
    public float SpawnZ { get; set; }
    public float VelocityX { get; set; }
    public float VelocityY { get; set; }
    public float VelocityZ { get; set; }
}

/// <summary>NPC エンティティを別のゾーンサーバーへ引き継ぐための状態を表します。</summary>
public sealed class NpcTransferPacket
{
    public string TargetZoneName { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public float SpawnX { get; set; }
    public float SpawnY { get; set; }
    public float SpawnZ { get; set; }
    public float VelocityX { get; set; }
    public float VelocityY { get; set; }
    public float VelocityZ { get; set; }
    public float RemainingLifetimeSec { get; set; } = -1f;
    /// <summary>転送時点の残 HP。-1 は「未指定 = 転送先で最大値から開始」を表します。</summary>
    public int CurrentHealth { get; set; } = -1;
    /// <summary>投射物が命中時に与えるダメージ。エネミーでは未使用（0）。</summary>
    public int ProjectileDamage { get; set; }
    /// <summary>投射物を発射した陣営（CombatFaction の数値）。エネミーでは未使用（0 = Neutral）。</summary>
    public int ProjectileFaction { get; set; }
}

/// <summary>転送元ゾーンが、不要になったプレウォーム先の破棄を要求します。</summary>
public sealed class ZonePrewarmCancelPacket
{
    public string SessionId { get; set; } = string.Empty;
}

/// <summary>
/// 自ゾーンが権威を持つエンティティの状態を、他ゾーンでの表示専用ゴースト生成・更新のために
/// Gateway へ送ります。Gateway は送信元以外の全ゾーンへそのまま中継します。
/// </summary>
public sealed class EntityGhostUpdatePacket
{
    /// <summary>この更新の X/Y/Z を解釈する source frame。Gateway が認証済み registration から上書きします。</summary>
    public int CoordinateProtocolVersion { get; set; }
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double OriginZ { get; set; }
    /// <summary>権威を持つゾーンの整数 ID。受信側は自ゾーン ID と一致する場合は無視します。</summary>
    public int SourceZoneId { get; set; }
    /// <summary>送信元をZoneManager登録単位で識別するID。</summary>
    public string SourceZoneManagerId { get; set; } = string.Empty;
    /// <summary>同じZoneManager IDを再利用する場合も旧送信元と区別する世代。</summary>
    public long SourceZoneGeneration { get; set; }
    /// <summary>movement snapshotとは独立したゴーストストリームの世代。</summary>
    public ulong StreamGeneration { get; set; }
    /// <summary>ゴースト更新・破棄を同じ順序空間で並べるシーケンス。</summary>
    public ulong StreamSequence { get; set; }
    /// <summary>権威ゾーンが発行した合成エンティティ ID（設計 §7。全ゾーンで一意）。</summary>
    public int EntityId { get; set; }
    /// <summary>権威ゾーンで採番した entity 単位の movement snapshot シーケンス。</summary>
    public uint SnapshotSequence { get; set; }
    /// <summary>プレイヤーエンティティの場合のみ、そのセッション ID。NPC は空文字列。
    /// 受信側は自ゾーンで実体として参加済みのセッションのゴーストを生成しない（自己複製の防止）。</summary>
    public string SessionId { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float VelocityX { get; set; }
    public float VelocityY { get; set; }
    public float VelocityZ { get; set; }
}

/// <summary>
/// 権威ゾーンでエンティティが消滅（削除・別ゾーンへの転送）したことを他ゾーンへ通知し、
/// 表示専用ゴーストを破棄させます。Gateway は送信元以外の全ゾーンへそのまま中継します。
/// </summary>
public sealed class EntityGhostRemovePacket
{
    public int SourceZoneId { get; set; }
    public string SourceZoneManagerId { get; set; } = string.Empty;
    public long SourceZoneGeneration { get; set; }
    public ulong StreamGeneration { get; set; }
    public ulong StreamSequence { get; set; }
    public int EntityId { get; set; }
}

/// <summary>Gateway がアウトバウンド接続でゾーンサーバーに自身を識別させるために送信します。</summary>
public sealed class GatewayHelloPacket
{
    public string ServerSecret { get; set; } = string.Empty;
}

/// <summary>
/// ゾーン転送の準備完了をゾーンサーバーから Gateway へ通知します。
/// Gateway はこれを受信してリレーリンクを切り替えます。
/// </summary>
public sealed class TransferReadyPacket
{
    public string SessionId { get; set; } = string.Empty;
    public int TransferSequence { get; set; }
    /// <summary>VS-04 handshake 導入までは旧ビルドとの混在を許可しない、Ready 前 snapshot の fence です。</summary>
    public uint MovementSnapshotFence { get; set; }
}

/// <summary>
/// ゾーンが特定クライアントへゲームプレイパケットを届けるために Gateway へ送ります。
/// Gateway は SessionId でクライアントを特定し、Payload をそのまま転送します。
/// </summary>
public sealed class TargetedPacket
{
    public string SessionId { get; set; } = string.Empty;
    public int TransferSequence { get; set; }
    public byte[] Payload   { get; set; } = System.Array.Empty<byte>();
}

// -----------------------------------------------------------------------------
// クエストシステム（ガント 45〜49 番 / docs/quest-system-spec.md 第 9 章）
//
// 進行の判定は Gateway が行い、ゾーンは「何が起きたか」だけを報告する。
// LiteNetLib の自動シリアライズは基本型と文字列に限定して使い、配列型は使わない
// （目的は 1 件ずつ別パケットで送る）。Unity 側の定義と必ず同時に変更すること。
// -----------------------------------------------------------------------------

/// <summary>ゾーンサーバーが、エネミー撃破をクエスト進行として Gateway へ報告します。</summary>
public sealed class QuestKillEventPacket
{
    /// <summary>とどめを刺したプレイヤーのセッション ID。</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>倒されたエネミーの種別 ID（EnemyDefinition.EnemyId）。</summary>
    public string EnemyId { get; set; } = string.Empty;

    /// <summary>撃破したプレイヤーへ付与する経験値。</summary>
    public int ExperienceReward { get; set; }

    /// <summary>送信元Zoneの登録単位。guardian spawn operation key の一部です。</summary>
    public string ZoneInstanceId { get; set; } = string.Empty;

    /// <summary>Zone 再登録をまたいで不変な、outbox producer の durable identity。</summary>
    public string GuardianProducerId { get; set; } = string.Empty;

    /// <summary>player watermark の durable stream identity。ledger key に含める。</summary>
    public string GuardianPlayerStreamId { get; set; } = string.Empty;

    /// <summary>倒された個体の network entity ID。</summary>
    public int EnemyEntityId { get; set; } = -1;

    /// <summary>同一entity IDの再利用を区別するspawn世代。</summary>
    public int SpawnGeneration { get; set; }

    /// <summary>Zone が現在の session に割り当てた、とどめを刺したプレイヤー entity ID。</summary>
    public int KillerEntityId { get; set; } = -1;

    /// <summary>Zone outbox の単調連番。guardian では 1 以上が必須で、Gateway の確定 ack と対になります。</summary>
    public long GuardianKillSequence { get; set; }

    /// <summary>producer と player の組ごとに単調な、progress watermark 用連番。</summary>
    public long GuardianPlayerSequence { get; set; }
}

namespace NetworkPackets.Zone
{
    /// <summary>
    /// Gateway が current registered Zone connection を照合して Client へ echo する転送 binding。
    /// Zone からの任意 gameplay payload を認証根にしないため、Gateway 側にも同じ wire 型を持つ。
    /// </summary>
    public sealed class ZoneTransferredPacket
    {
        public int ZoneId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        /// <summary>Gateway が binding ごとに払い出す一回限りの不透明 nonce。</summary>
        public string BindingNonce { get; set; } = string.Empty;
    public int CoordinateProtocolVersion { get; set; }
        public double OriginX { get; set; }
        public double OriginY { get; set; }
        public double OriginZ { get; set; }
    }

    /// <summary>
    /// Client が Gateway 専用 control 経路で受け取った binding を適用済みだと確認する応答です。
    /// Gateway はこの確認まで、移動先 Zone が送った gameplay payload を release しません。
    /// </summary>
    public sealed class ZoneBindingAcknowledgedPacket
    {
        public int ZoneId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
    }

    /// <summary>Gateway が認証済み binding にだけ Zone gameplay を関連付ける envelope です。</summary>
    public sealed class ZoneFramePayloadPacket
    {
        public string BindingNonce { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = System.Array.Empty<byte>();
    }
}

/// <summary>Gateway が guardian 撃破を progress store へ確定した後だけ Zone へ返す outbox ack。</summary>
public sealed class GuardianKillAckPacket
{
    public string ZoneInstanceId { get; set; } = string.Empty;
    public string GuardianProducerId { get; set; } = string.Empty;
    public long GuardianKillSequence { get; set; }
}

/// <summary>
/// ゾーンサーバーから特定クライアントへ最新値優先で送る movement snapshot。
/// TargetedPacket と分離し、専用チャンネルを Unreliable で配送する。
/// </summary>
public sealed class TargetedMovementSnapshotPacket
{
    public string SessionId { get; set; } = string.Empty;
    public int TransferSequence { get; set; }
    /// <summary>VS-04 handshake 導入までは旧ビルドとの混在を許可しない、セッション別送信連番です。</summary>
    public uint SnapshotSequence { get; set; }
    public byte[] Payload { get; set; } = System.Array.Empty<byte>();
}

/// <summary>クライアントがクエストの受注を要求します。</summary>
public sealed class QuestAcceptRequestPacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントが受注中クエストの放棄を要求します。</summary>
public sealed class QuestAbandonRequestPacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントが達成済みクエストの報酬受取を要求します。</summary>
public sealed class QuestClaimRequestPacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>
/// Gateway がクエスト 1 件の状態をクライアントへ配信します。
/// 直後に ObjectiveCount 件の QuestObjectiveStatePacket が続きます。
/// </summary>
public sealed class QuestStatePacket
{
    public string QuestId { get; set; } = string.Empty;

    /// <summary>QuestStatus の数値（0=Available, 1=Active, 2=Completed, 3=Claimed）。</summary>
    public int Status { get; set; }

    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public int ObjectiveCount { get; set; }
    public long RewardExperience { get; set; }

    public bool CanAccept { get; set; }
    public bool CanAbandon { get; set; } = true;
    public string UnavailableReason { get; set; } = string.Empty;
    public string RequesterNodeId { get; set; } = string.Empty;
    public string NextObjective { get; set; } = string.Empty;
}

/// <summary>Gateway がクエストの目的 1 件分の進行をクライアントへ配信します。</summary>
public sealed class QuestObjectiveStatePacket
{
    public string QuestId { get; set; } = string.Empty;
    public int ObjectiveIndex { get; set; }
    public string Description { get; set; } = string.Empty;
    public long Progress { get; set; }
    public long Required { get; set; }
}

/// <summary>Gateway が報酬の確定をクライアントへ通知します。</summary>
public sealed class QuestRewardGrantedPacket
{
    public string QuestId { get; set; } = string.Empty;
    public long Experience { get; set; }
    public long TotalExperience { get; set; }
}

// -----------------------------------------------------------------------------
// パーティシステム（ガント 50〜52 番 / docs/party-system-spec.md 第 5 章）
//
// パーティはゾーンをまたぐ関係なので Gateway が編成を持つ。ゾーンサーバーは関与しない。
// 一覧は「件数つきの要約」＋「1 件ずつの明細」で表し、配列型は使わない。
// Unity 側（_Client/Scripts/PartyClientPackets.cs）と必ず同時に変更すること。
// -----------------------------------------------------------------------------

/// <summary>クライアントが他プレイヤーの招待を要求します。</summary>
public sealed class PartyInviteRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが届いている招待へ応答します。</summary>
public sealed class PartyInviteResponsePacket
{
    public string PartyId { get; set; } = string.Empty;
    public bool Accept { get; set; }
}

/// <summary>クライアントがパーティからの脱退を要求します。</summary>
public sealed class PartyLeaveRequestPacket
{
}

/// <summary>リーダーがメンバーの追放を要求します。</summary>
public sealed class PartyKickRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが招待候補の再取得を要求します。</summary>
public sealed class PartyCandidateRequestPacket
{
}

/// <summary>Gateway が招待の到着をクライアントへ通知します。</summary>
public sealed class PartyInvitePacket
{
    public string PartyId { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public int ExpiresInSec { get; set; }
}

/// <summary>
/// Gateway がパーティ編成の要約をクライアントへ配信します。
/// 直後に MemberCount 件の PartyMemberStatePacket が続きます。MemberCount = 0 は解散を表します。
/// </summary>
public sealed class PartyStatePacket
{
    public string PartyId { get; set; } = string.Empty;
    public string LeaderUserId { get; set; } = string.Empty;
    public int MemberCount { get; set; }
}

/// <summary>
/// ゾーンサーバーが、担当プレイヤーの HP を Gateway へ報告します。
///
/// 戦闘判定はゾーン側にあるため、Gateway は HP を計算できない。別ゾーンに居る
/// パーティメンバーの HP を出すには、この報告を集約するしかない。
/// 値が変わったときだけ送る（毎フレーム送らない）。
/// </summary>
public sealed class PlayerVitalsReportPacket
{
    public string SessionId { get; set; } = string.Empty;
    public int CurrentHealth { get; set; }
    public int MaxHealth { get; set; }
    /// <summary>
    /// Zone がこのセッションを担当している転送世代。VS-04 の handshake 導入までは旧バイナリ混在を許可しない。
    /// </summary>
    public int TransferSequence { get; set; }
}

/// <summary>Gateway がパーティメンバー 1 名分の状態をクライアントへ配信します。</summary>
public sealed class PartyMemberStatePacket
{
    public string PartyId { get; set; } = string.Empty;
    public int MemberIndex { get; set; }
    public string UserId { get; set; } = string.Empty;

    /// <summary>そのメンバーが今いるゾーン名。別ゾーンでも関係が切れないことを示すために配信する。</summary>
    public string ZoneName { get; set; } = string.Empty;

    public bool IsLeader { get; set; }
    public bool IsOnline { get; set; }

    /// <summary>現在 HP。ゾーンサーバーからの報告が未着なら 0。</summary>
    public int CurrentHealth { get; set; }

    /// <summary>最大 HP。レベルから決まる。</summary>
    public int MaxHealth { get; set; }

    /// <summary>現在 MP。消費する仕組みがまだ無いので最大値と同じ。</summary>
    public int CurrentMana { get; set; }

    /// <summary>最大 MP。レベルから決まる。</summary>
    public int MaxMana { get; set; }

    /// <summary>職（CharacterClass の数値）。</summary>
    public int Class { get; set; }
}

/// <summary>Gateway が招待候補 1 名分をクライアントへ配信します。</summary>
public sealed class PartyCandidatePacket
{
    public int CandidateIndex { get; set; }
    public int CandidateCount { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
}

// -----------------------------------------------------------------------------
// インベントリ / 装備 / ショップシステム（docs/item-inventory-system-spec.md 第 6 章）
//
// 状態はアカウント単位でゾーンを跨ぐため Gateway が持つ。ゾーンサーバーは関与しない。
// Unity 側（_Client/Scripts/InventoryClientPackets.cs）と必ず同時に変更すること。
// -----------------------------------------------------------------------------

/// <summary>クライアントが消費アイテムの使用を要求します。</summary>
public sealed class InventoryUseRequestPacket
{
    public int SlotIndex { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントがアイテムの破棄を要求します。</summary>
public sealed class InventoryDiscardRequestPacket
{
    public int SlotIndex { get; set; }
    public long Count { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントが装備を要求します。</summary>
public sealed class EquipmentEquipRequestPacket
{
    public int SlotIndex { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

/// <summary>クライアントが装備解除を要求します。</summary>
public sealed class EquipmentUnequipRequestPacket
{
    /// <summary>EquipmentSlot の数値（0=Weapon, 1=Head, 2=Body）。</summary>
    public int EquipSlot { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
    public string AdventureOperationPermit { get; set; } = string.Empty;
    public long OperationSequence { get; set; }
    public string InteractionExecutionId { get; set; } = string.Empty;
    public string SessionId { get; set; } = string.Empty;
    public string ZoneInstanceId { get; set; } = string.Empty;
    public int TransferGeneration { get; set; }
}

/// <summary>クライアントがショップでの購入を要求します。</summary>
public sealed class ShopBuyRequestPacket
{
    public string ItemId { get; set; } = string.Empty;
    public long Count { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>クライアントがショップへの売却を要求します。</summary>
public sealed class ShopSellRequestPacket
{
    public int SlotIndex { get; set; }
    public long Count { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がインベントリ 1 スロット分の状態をクライアントへ配信します。</summary>
public sealed class InventorySlotStatePacket
{
    public int SlotIndex { get; set; }

    /// <summary>空スロットは空文字。</summary>
    public string ItemId { get; set; } = string.Empty;

    public long Count { get; set; }
}

/// <summary>Gateway が装備 1 スロット分の状態をクライアントへ配信します。</summary>
public sealed class EquipmentSlotStatePacket
{
    /// <summary>EquipmentSlot の数値（0=Weapon, 1=Head, 2=Body）。</summary>
    public int EquipSlot { get; set; }

    /// <summary>未装備は空文字。</summary>
    public string ItemId { get; set; } = string.Empty;
}

/// <summary>Gateway が所持金をクライアントへ配信します。</summary>
public sealed class CurrencyStatePacket
{
    public long Gold { get; set; }
}

/// <summary>
/// Gateway がショップカタログ 1 件をクライアントへ配信します。
/// セッション確立直後に全件配信します（カタログは全ユーザー共通の静的データ）。
/// </summary>
public sealed class ShopCatalogEntryPacket
{
    public string ItemId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>ItemCategory の数値（0=Consumable, 1=Equipment, 2=Material）。</summary>
    public int Category { get; set; }

    /// <summary>装備の場合のみ EquipmentSlot の数値。装備以外は -1。</summary>
    public int EquipSlot { get; set; } = -1;

    public int BuyPrice { get; set; }
    public int SellPrice { get; set; }

    /// <summary>このアイテムを 1 スロットへ積める上限数。</summary>
    public int MaxStack { get; set; }

    /// <summary>body 装備の静的防御値。remote では表示カタログをこの一覧から作るため、shop 以外の用途にも載せる。</summary>
    public int FlatDefense { get; set; }

    /// <summary>ショップで購入できるか。非売品（合成報酬など）は表示のためだけに配られる。</summary>
    public bool CanPurchase { get; set; } = true;
}

/// <summary>購入可否と分離した、所持品・装備・合成 UI 用の静的アイテム表示定義。</summary>
public sealed class ItemDisplayEntryPacket
{
    public string ItemId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Category { get; set; }
    public int EquipSlot { get; set; } = -1;
    public int MaxStack { get; set; }
    public int FlatDefense { get; set; }
}

// -----------------------------------------------------------------------------
// ステータスシステム（docs/status-system-spec.md 第 6 章）
//
// 経験値・レベルは Quest 報酬受取とエネミー撃破に連動して加算される。
// クライアントからの要求パケットは無い（表示専用）。Unity 側と必ず同時に変更すること。
// -----------------------------------------------------------------------------

/// <summary>クライアントが職の変更を要求します。</summary>
public sealed class CharacterClassChangeRequestPacket
{
    /// <summary>設定する職（CharacterClass の数値）。</summary>
    public int Class { get; set; }
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がプレイヤーのステータスをクライアントへ配信します。</summary>
public sealed class StatusStatePacket
{
    public int Level { get; set; }
    public long Experience { get; set; }
    public long ExperienceToNextLevel { get; set; }
    public int UnspentSkillPoints { get; set; }
    public int MaxHealth { get; set; }

    /// <summary>
    /// 現在 HP。ゾーンサーバーが Gateway へ報告した値。
    ///
    /// クライアント側のエンティティから読むと、被弾するまで EntityHealth が付かず、
    /// ゾーン移動直後も自分のエンティティが居ないため取れない。サーバーから配る。
    /// </summary>
    public int CurrentHealth { get; set; }

    /// <summary>最大 MP。レベルから決まります。</summary>
    public int MaxMana { get; set; }

    /// <summary>現在 MP。消費する仕組みがまだ無いので最大値と同じ。</summary>
    public int CurrentMana { get; set; }

    public int Attack { get; set; }

    /// <summary>職（CharacterClass の数値）。</summary>
    public int Class { get; set; }
}

// -----------------------------------------------------------------------------
// スキルシステム（docs/skill-system-spec.md 第 7 章）
//
// 解放判定とクールダウンはサーバー権威。クライアントは受け取った残り秒を表示のために
// 減算するだけで、可否の判定はしない。Unity 側と必ず同時に変更すること。
// -----------------------------------------------------------------------------

/// <summary>クライアントがスキルの使用を要求します。</summary>
public sealed class SkillUseRequestPacket
{
    public string SkillId { get; set; } = string.Empty;
}

/// <summary>クライアントがスキルツリーの解除を要求します。</summary>
public sealed class SkillUnlockRequestPacket
{
    public string SkillId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がスキル 1 件の状態をクライアントへ配信します。</summary>
public sealed class SkillStatePacket
{
    public string SkillId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int RequiredLevel { get; set; }
    public int PointCost { get; set; }
    public string ParentSkillId { get; set; } = string.Empty;
    public int TreeRow { get; set; }
    public int TreeColumn { get; set; }
    public float CooldownSeconds { get; set; }

    /// <summary>レベル条件を満たしているか。</summary>
    public bool IsUnlocked { get; set; }
    public bool IsLearned { get; set; }
    public bool CanUnlock { get; set; }

    /// <summary>配信時点でのクールダウン残り秒。0 なら使用できる。</summary>
    public float RemainingCooldownSeconds { get; set; }
}

/// <summary>クライアントがスキルバーのスロットへの割り当てを要求します。</summary>
public sealed class SkillLoadoutAssignRequestPacket
{
    /// <summary>スロット番号（0 起点）。</summary>
    public int Slot { get; set; }

    /// <summary>割り当てるスキル ID。空文字なら解除を意味します。</summary>
    public string SkillId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}

/// <summary>Gateway がスキルバーのスロット 1 件分をクライアントへ配信します。</summary>
public sealed class SkillLoadoutStatePacket
{
    /// <summary>スロット番号（0 起点）。</summary>
    public int Slot { get; set; }

    /// <summary>そのスロットのスキル ID。空文字は未割り当て。</summary>
    public string SkillId { get; set; } = string.Empty;
}

/// <summary>クライアントがレシピによる合成を要求します。</summary>
public sealed class CraftRequestPacket
{
    public string RecipeId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}
/// <summary>クライアントがワールド上の採取 node を 1 件取得するよう要求します。</summary>
public sealed class GatherRequestPacket
{
    public string GatherNodeId { get; set; } = string.Empty;
    public int ProtocolVersion { get; set; }
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public long ExpectedProgressRevision { get; set; }
}
/// <summary>Gateway が採取要求の結果を通知します。</summary>
public sealed class GatherResultPacket
{
    public string MaterialId { get; set; } = string.Empty;
    /// <summary>GatherResult の数値（0=Granted, 1=UnknownMaterial, 2=OnCooldown, 3=InventoryFull）。</summary>
    public int Result { get; set; }
    public long GrantedCount { get; set; }
    public float RemainingCooldownSeconds { get; set; }
}
public sealed class RecipeStatePacket
{
    public string RecipeId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ResultItemId { get; set; } = string.Empty;
    public int ResultCount { get; set; }
    public int IngredientCount { get; set; }
}
public sealed class RecipeIngredientStatePacket
{
    public string RecipeId { get; set; } = string.Empty;
    public int IngredientIndex { get; set; }
    public string ItemId { get; set; } = string.Empty;
    public int Count { get; set; }
}
public sealed class CompendiumEntryStatePacket
{
    public string EntryId { get; set; } = string.Empty;
    public bool IsEnemy { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsDiscovered { get; set; }
    public long KillCount { get; set; }
}

// -----------------------------------------------------------------------------
// ギルドシステム（docs/guild-system-spec.md 第 6 章）
//
// ギルドはゾーンも接続もまたぐ恒久的な所属なので Gateway が持つ。
// 一覧は「件数つきの要約」＋「1 件ずつの明細」で表し、配列型は使わない（パーティと同じ）。
// Unity 側（_Client/Scripts/GuildClientPackets.cs）と必ず同時に変更すること。
// -----------------------------------------------------------------------------

/// <summary>クライアントがギルドの設立を要求します。</summary>
public sealed class GuildCreateRequestPacket
{
}

/// <summary>クライアントが他プレイヤーの勧誘を要求します。</summary>
public sealed class GuildInviteRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが届いている勧誘へ応答します。</summary>
public sealed class GuildInviteResponsePacket
{
    public string GuildId { get; set; } = string.Empty;
    public bool Accept { get; set; }
}

/// <summary>クライアントがギルドからの脱退を要求します。</summary>
public sealed class GuildLeaveRequestPacket
{
}

/// <summary>マスターがメンバーの除名を要求します。</summary>
public sealed class GuildKickRequestPacket
{
    public string TargetUserId { get; set; } = string.Empty;
}

/// <summary>クライアントが勧誘候補の再取得を要求します。</summary>
public sealed class GuildCandidateRequestPacket
{
}

/// <summary>Gateway が勧誘の到着をクライアントへ通知します。</summary>
public sealed class GuildInvitePacket
{
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public int ExpiresInSec { get; set; }
}

/// <summary>
/// Gateway がギルドの要約をクライアントへ配信します。
/// 直後に MemberCount 件の GuildMemberStatePacket が続きます。MemberCount = 0 は未所属／解散を表します。
/// </summary>
public sealed class GuildStatePacket
{
    public string GuildId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string MasterUserId { get; set; } = string.Empty;
    public int MemberCount { get; set; }
}

/// <summary>Gateway がギルドメンバー 1 名分の状態をクライアントへ配信します。</summary>
public sealed class GuildMemberStatePacket
{
    public string GuildId { get; set; } = string.Empty;
    public int MemberIndex { get; set; }
    public string UserId { get; set; } = string.Empty;

    /// <summary>そのメンバーが今いるゾーン名。</summary>
    public string ZoneName { get; set; } = string.Empty;

    public bool IsMaster { get; set; }
    public bool IsOnline { get; set; }
}

/// <summary>Gateway が勧誘候補 1 名分をクライアントへ配信します。</summary>
public sealed class GuildCandidatePacket
{
    public int CandidateIndex { get; set; }
    public int CandidateCount { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
}

// -----------------------------------------------------------------------------
// Remote guild protocol v2.  These types deliberately coexist with the legacy Guild* wire types above;
// the client capability gate selects v2 and no legacy layout is repurposed.
// -----------------------------------------------------------------------------

public sealed class GuildCreateRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class GuildAcceptInviteRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
    public string GuildId { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public long InviteRevision { get; set; }
}

public sealed class GuildLeaveRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
}

public sealed class GuildKickRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string CanonicalOperationId { get; set; } = string.Empty;
    public string TargetUserId { get; set; } = string.Empty;
}

public sealed class GuildInviteRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string TargetUserId { get; set; } = string.Empty;
}

public sealed class GuildDeclineInviteRequest2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string GuildId { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public long InviteRevision { get; set; }
}

/// <summary>Stored delivery identity. InviteRevision is a 64-bit integer and must never pass through a floating-point client value.</summary>
public sealed class GuildInviteDelivery2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string GuildId { get; set; } = string.Empty;
    public string GuildName { get; set; } = string.Empty;
    public string FromUserId { get; set; } = string.Empty;
    public long InviteRevision { get; set; }
    public int ExpiresInSec { get; set; }
}

public sealed class GuildState2BeginPacket
{
    public int ProtocolVersion { get; set; } = 2;
    public long BatchSequence { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string Name { get; set; } = string.Empty;
    public string MasterUserId { get; set; } = string.Empty;
    public int MemberCount { get; set; }
    public string SourceOperationId { get; set; } = string.Empty;
}

public sealed class GuildState2MemberPacket
{
    public int ProtocolVersion { get; set; } = 2;
    public long BatchSequence { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public int MemberIndex { get; set; }
    public long JoinOrder { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
}

public sealed class GuildState2EndPacket
{
    public int ProtocolVersion { get; set; } = 2;
    public long BatchSequence { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public int MemberCount { get; set; }
    public string SourceOperationId { get; set; } = string.Empty;
}

public sealed class GuildTerminal2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public string GuildId { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string Message { get; set; } = string.Empty;
}

// Remote friend protocol v1. Unity mirrors this declaration order in FriendClientPackets.cs.
public sealed class FriendRequestPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string TargetUserId { get; set; } = string.Empty;
    public long ExpectedPairRevision { get; set; }
}

public sealed class FriendSnapshotRequestPacket { public int ProtocolVersion { get; set; } = 1; }
public sealed class FriendCandidateRequestPacket { public int ProtocolVersion { get; set; } = 1; }
public sealed class FriendSnapshotBeginPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public long Revision { get; set; }
    public int FriendCount { get; set; }
    public int IncomingCount { get; set; }
    public int OutgoingCount { get; set; }
}
public sealed class FriendSnapshotEntryPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public long Revision { get; set; }
    public int Bucket { get; set; }
    public int EntryIndex { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string RequesterUserId { get; set; } = string.Empty;
    public long PairRevision { get; set; }
    public string ZoneName { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
}
public sealed class FriendSnapshotEndPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public long BatchSequence { get; set; }
    public long Revision { get; set; }
    public int FriendCount { get; set; }
    public int IncomingCount { get; set; }
    public int OutgoingCount { get; set; }
}
public sealed class FriendOperationResultPacket
{
    public int ProtocolVersion { get; set; } = 1;
    public string OperationId { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public long PairRevision { get; set; }
    public string Message { get; set; } = string.Empty;
}
public sealed class FriendCandidateBeginPacket { public int ProtocolVersion { get; set; } = 1; public long BatchSequence { get; set; } public int CandidateCount { get; set; } }
public sealed class FriendCandidatePacket { public int ProtocolVersion { get; set; } = 1; public long BatchSequence { get; set; } public int CandidateIndex { get; set; } public string UserId { get; set; } = string.Empty; public string ZoneName { get; set; } = string.Empty; public bool IsOnline { get; set; } }
public sealed class FriendCandidateEndPacket { public int ProtocolVersion { get; set; } = 1; public long BatchSequence { get; set; } public int CandidateCount { get; set; } }

// -----------------------------------------------------------------------------
// チャットシステム（ガント 57〜58 番 / docs/chat-system-spec.md 第 5 章）
//
// 宛先の決定に必要な情報（現在ゾーン・パーティ編成）は Gateway が全部持っているため、
// ゾーンサーバーは関与しない。Unity 側（_Client/Scripts/ChatClientPackets.cs）と必ず同時に変更すること。
// -----------------------------------------------------------------------------

/// <summary>クライアントがチャットの送信を要求します。</summary>
public sealed class ChatSendRequestPacket
{
    /// <summary>ChatChannel の数値（0=Say, 1=Party, 2=Global）。</summary>
    public int Channel { get; set; }

    public string Text { get; set; } = string.Empty;
}

/// <summary>Gateway がチャットを配信します。送信者本人にも同じものが届きます。</summary>
public sealed class ChatMessagePacket
{
    /// <summary>ChatChannel の数値（0=Say, 1=Party, 2=Global）。</summary>
    public int Channel { get; set; }

    /// <summary>発言者。システムメッセージの場合は空。</summary>
    public string SenderUserId { get; set; } = string.Empty;

    /// <summary>Auth トークンに署名済みの発言者表示名。旧トークンでは空。</summary>
    public string SenderDisplayName { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    /// <summary>発言者がいたゾーン名。Say がどの範囲に届いたのかを画面で確認できるようにする。</summary>
    public string ZoneName { get; set; } = string.Empty;

    /// <summary>サーバー発の通知（連投制限など）の場合は true。</summary>
    public bool IsSystem { get; set; }
}

/// <summary>本人へだけ配信する、保存確定済みの獲得ログの種類です。</summary>
public enum ActivityLogKind { Item = 0, Experience = 1 }

/// <summary>アイテムまたは経験値の取得を 1 回だけ通知します。</summary>
public sealed class ActivityLogPacket
{
    public int Kind { get; set; }
    /// <summary>カタログ由来の表示名など、UI がそのまま使える優先ラベル。</summary>
    public string Label { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public long Amount { get; set; }
}

/// <summary>
/// プレイヤーのレベルアップや進行復元などで派生ステータスが更新されたとき、
/// Gateway から権威ゾーンサーバーへ通知するために送信します。
/// </summary>
public sealed class PlayerCombatStatsUpdatePacket
{
    public string SessionId { get; set; } = string.Empty;
    public int MaxHealth { get; set; }
    public int Attack { get; set; }
    /// <summary>VS-04 handshake 導入までは旧ビルドとの混在を許可しない派生固定防御値です。</summary>
    public int FlatDefense { get; set; }
}

/// <summary>
/// クライアントからのスキル使用要求を Gateway が検証した後、
/// 権威ゾーンサーバーへ効果の判定・適用を指示するために送信します。
/// クライアント申告ではなく、Gateway 側カタログで確定した効果パラメータを運びます。
/// </summary>
public sealed class ExecuteSkillPacket
{
    public string SessionId { get; set; } = string.Empty;
    public string SkillId { get; set; } = string.Empty;
    public long ExecutionId { get; set; }
    public int EffectKind { get; set; }
    public int Attack { get; set; }
    public int MaxHealth { get; set; }
    public float PowerMultiplier { get; set; }
    public float DurationSec { get; set; }
    public float Range { get; set; }
    public float HalfAngleDeg { get; set; }
    public float ValuePercent { get; set; }
    public float Distance { get; set; }
}

/// <summary>
/// ゾーンサーバーがスキル効果の判定・適用を行った結果を Gateway へ返送します。
/// Gateway は Success=true を確認した後にクールダウンを開始し、失敗時はクールダウンを開始しません。
/// </summary>
public sealed class ExecuteSkillResultPacket
{
    public string SessionId { get; set; } = string.Empty;
    public string SkillId { get; set; } = string.Empty;
    public long ExecutionId { get; set; }
    public bool Success { get; set; }
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
