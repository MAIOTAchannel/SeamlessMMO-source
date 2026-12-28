using System;
using System.Text;
using LiteNetLib.Utils;
using Seamless.LifecycleRecovery;

/// <summary>
/// ゾーンサーバーが Gateway に自身を登録するために送信します。
/// </summary>
public sealed class ZoneRegisterPacket
{
    public string ServerSecret { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;

    /// <summary>LiteNetLib ルーティング用の整数ゾーン ID（Zone が自己割り当て）。</summary>
    public int ZoneId { get; set; }

    /// <summary>ZoneManager から払い出された GUID。</summary>
    public string ZoneManagerId { get; set; } = string.Empty;
    public string BootLifecycleId { get; set; } = string.Empty;
    /// <summary>専用 scene が AdventureWorldLayout と一致するときだけ Zone 自身が設定する権威フラグ。</summary>
    public bool IsAdventureMode { get; set; }
}

public sealed class ZoneRegister2Packet
{
    public int ProtocolVersion { get; set; } = 2;
    public string ServerSecret { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public int ZoneId { get; set; }
    public string ZoneManagerId { get; set; } = string.Empty;
    public long ZoneGeneration { get; set; }
}

/// <summary>V1/V2 の layout を変えず、process boot fence を含める V3 registration です。</summary>
public sealed class ZoneRegister3Packet
{
    public int ProtocolVersion { get; set; } = 3;
    public string ServerSecret { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public int ZoneId { get; set; }
    public string ZoneManagerId { get; set; } = string.Empty;
    public long ZoneGeneration { get; set; }
    public string BootLifecycleId { get; set; } = string.Empty;
    public bool IsAdventureMode { get; set; }
}

/// <summary>V1/V2/V3 の layout を変えず、座標 frame を追加する V4 registration です。</summary>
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
    public int CoordinateProtocolVersion { get; set; }
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double OriginZ { get; set; }
}

/// <summary>
/// ゾーン登録要求への応答として Gateway から受信します。
/// </summary>
public sealed class ZoneRegisterAckPacket
{
    public int ZoneId { get; set; }
    public bool Accepted { get; set; }
    public string Reason { get; set; } = string.Empty;
}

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

/// <summary>
/// クライアントがこのゾーンに参加するとき Gateway から受信します。
/// </summary>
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
    public static bool IsValid(ZoneNormalCloseBegin2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, null);
    public static bool IsValid(ZoneNormalCloseReady2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.FinalEventSequence);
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

/// <summary>Zone confirms that an ordinary Close confirm was applied to its exact source-retirement ledger.</summary>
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

/// <summary>Gateway exact echo that releases one ordinary source-retirement AppliedPending slot.</summary>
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
    public static bool IsValid(ZoneSourceRetire2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, null);
    public static bool IsValid(ZoneSourceRetireReceipt2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.ReceiptId);
    public static bool IsValid(ZoneSourceRetireConfirm2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.ReceiptId);
    public static bool IsValid(ZoneNormalRetirementApplied2Packet packet) => packet != null && packet.RetirementReason == "Close" && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.SourceRetireReceiptId) && CanonicalD(packet.AppliedId);
    public static bool IsValid(ZoneNormalRetirementAppliedReceipt2Packet packet) => packet != null && packet.RetirementReason == "Close" && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.RetirementId, packet.RetirementReason, packet.FinalEventSequence, packet.SourceRetireReceiptId) && CanonicalD(packet.AppliedId);
    private static bool Valid(int protocol, string sessionId, string userId, string authSessionId, long sessionEpoch, long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long routingOwnerFencingToken, string placementId, string zoneId, string zoneName, long zoneGeneration, string admissionAttemptId, string admissionPurpose, string transferId, string retirementId, string retirementReason, long finalEventSequence, string receiptId)
    {
        return ZoneEventTransportPacketValidation.HasValidAdmissionTuple(protocol, sessionId, userId, authSessionId, sessionEpoch, consumerEpoch, consumerClaimId, gatewayInstanceId, routingOwnerFencingToken, placementId, zoneId, zoneName, zoneGeneration, admissionAttemptId, admissionPurpose, transferId) && CanonicalD(retirementId) && (retirementReason == "Close" || retirementReason == "Switch") && finalEventSequence >= 0 && (receiptId == null || CanonicalD(receiptId));
    }
    private static bool CanonicalD(string value) { Guid id; return Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && id.ToString("D") == value; }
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
    public long ExpiresUnixMilliseconds { get; set; } public byte[] SavedBytes { get; set; } = new byte[0];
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

/// <summary>Shared E2a-1 wire bounds and structural checks. Payload decoding remains the E1 codec boundary.</summary>
public static class ZoneEventTransportPacketValidation
{
    public const int ProtocolVersion = 2;
    public const int MinSavedBytes = 1;
    public const int MaxSavedBytes = 32 * 1024;
    public const int MaxSerializedRequestBytes = 34 * 1024;

    public static bool IsValid(ZoneAdmissionCommitted2Packet packet) => packet != null && HasValidAdmissionTuple(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId);
    public static bool IsValid(ZoneAdmissionCommittedReceipt2Packet packet) => packet != null && HasValidAdmissionTuple(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId);
    public static bool IsValid(ZoneProgressEventRequest2Packet packet)
    {
        return packet != null && packet.ProtocolVersion == ProtocolVersion && CanonicalD(packet.AttemptId) && CanonicalN(packet.HolderId) && CanonicalN(packet.RequestId) && Text(packet.ZoneId) && packet.RuntimeGeneration > 0 && Text(packet.UserId) && packet.SessionEpoch > 0 && CanonicalD(packet.PlacementId) && (packet.Mode == "Active" || packet.Mode == "Recovery") && packet.FencingToken > 0 && packet.ExpiresUnixMilliseconds > 0 && HasValidSavedBytesLength(packet.SavedBytes) && SerializedLength(packet) <= MaxSerializedRequestBytes;
    }
    public static bool IsValid(ZoneProgressEventTerminal2Packet packet)
    {
        return packet != null && packet.ProtocolVersion == ProtocolVersion && CanonicalD(packet.AttemptId) && packet.RuntimeGeneration > 0 && packet.FencingToken > 0 && CanonicalD(packet.PlacementId) && CanonicalD(packet.EventId) && packet.EventSequence > 0 && IsKnownTerminalOutcome(packet.EventKind, packet.Outcome) && LowerSha256(packet.SavedBytesSha256);
    }
    public static bool IsAcknowledgable(ZoneProgressEventTerminal2Packet packet) => IsValid(packet) && packet.Recorded;
    public static bool HasValidSavedBytesLength(byte[] savedBytes) { return savedBytes != null && savedBytes.Length >= MinSavedBytes && savedBytes.Length <= MaxSavedBytes; }
    public static bool IsKnownTerminalOutcome(string eventKind, string outcome) => eventKind == "EnemyKilled"
        ? outcome == "Ok" || outcome == "UnknownEnemy" || outcome == "LimitReached" || outcome == "PlacementNotRegistered" || outcome == "PlacementMismatch" || outcome == "PlacementInactive"
        : eventKind == "ZoneVisited" && (outcome == "Ok" || outcome == "NoChange" || outcome == "LimitReached" || outcome == "PlacementNotRegistered" || outcome == "PlacementMismatch" || outcome == "PlacementInactive");

    public static bool HasValidAdmissionTuple(int protocol, string sessionId, string userId, string authSessionId, long sessionEpoch, long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long routingOwnerFencingToken, string placementId, string zoneId, string zoneName, long zoneGeneration, string admissionAttemptId, string admissionPurpose, string transferId)
        => protocol == ProtocolVersion && Text(sessionId) && Text(userId) && CanonicalD(authSessionId) && sessionEpoch > 0 && consumerEpoch > 0 && CanonicalD(consumerClaimId) && Text(gatewayInstanceId) && routingOwnerFencingToken > 0 && CanonicalD(placementId) && CanonicalZoneManagerId(zoneId) && Text(zoneName) && zoneGeneration > 0 && CanonicalD(admissionAttemptId) && HasValidAdmissionPurpose(admissionPurpose, transferId);
    public static bool HasValidAdmissionPurpose(string admissionPurpose, string transferId) => admissionPurpose == "Initial" ? transferId == string.Empty : admissionPurpose == "Transfer" && CanonicalD(transferId);
    private static int SerializedLength(ZoneProgressEventRequest2Packet packet) { var processor = new NetPacketProcessor(); var writer = new NetDataWriter(); processor.Write(writer, packet); return writer.Length; }
    private static bool Text(string value) { try { return !string.IsNullOrWhiteSpace(value) && new UTF8Encoding(false, true).GetByteCount(value) <= 128; } catch (EncoderFallbackException) { return false; } }
    private static bool CanonicalD(string value) { Guid id; return Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && id.ToString("D") == value; }
    private static bool CanonicalN(string value) { Guid id; return Guid.TryParseExact(value, "N", out id) && id != Guid.Empty && id.ToString("N") == value; }
    // ZoneManager が発番する zone id は "N" 形式。backend/gateway/GatewayServer 側の CanonicalZoneManagerId と同じ契約で、D/N どちらも正準として受ける。
    private static bool CanonicalZoneManagerId(string value) => CanonicalD(value) || CanonicalN(value);
    private static bool LowerSha256(string value)
    {
        if (value == null || value.Length != 64) return false;
        foreach (char character in value) if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'))) return false;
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
    public static bool IsValid(ZoneTransferSkillHandoff2Packet packet) => packet != null && packet.ProtocolVersion == 2 && CanonicalHash(packet.PayloadHash) && CanonicalMac(packet.Mac) && !string.IsNullOrEmpty(packet.PayloadBase64) && packet.PayloadBase64.Length <= 16 * 1024;
    public static bool IsValid(ZoneTransferSkillHandoffAck2Packet packet) => packet != null && packet.ProtocolVersion == 2 && CanonicalD(packet.HandoffId) && CanonicalD(packet.TransferId) && CanonicalHash(packet.PayloadHash) && !string.IsNullOrEmpty(packet.PayloadBase64) && packet.PayloadBase64.Length <= 16 * 1024 && !string.IsNullOrEmpty(packet.Acknowledgement) && packet.Acknowledgement.Length <= 20 * 1024;
    private static bool CanonicalD(string value) { Guid id; return Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && id.ToString("D") == value; }
    private static bool CanonicalHash(string value) { if (value == null || value.Length != 64) return false; foreach (char c in value) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false; return true; }
    private static bool CanonicalMac(string value) => CanonicalHash(value);
}


public static class ZoneGatherPermitPacketValidation
{
    public const int MinFrozenRequestByteCount = 1;
    public const int MaxFrozenRequestByteCount = 32 * 1024;
    public static bool IsValid(ZoneGatherPermitRequest2Packet packet) => packet != null && packet.NodeId != null && System.Text.Encoding.UTF8.GetByteCount(packet.NodeId) <= 128 && packet.TransferGeneration >= 0 && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    public static bool IsValid(ZoneGatherPermitGrant2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    public static bool IsValid(ZoneGatherPermitRelease2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    public static bool IsValid(ZoneGatherPermitReleaseReceipt2Packet packet) => packet != null && Valid(packet.ProtocolVersion, packet.SessionId, packet.UserId, packet.AuthSessionId, packet.SessionEpoch, packet.ConsumerEpoch, packet.ConsumerClaimId, packet.GatewayInstanceId, packet.RoutingOwnerFencingToken, packet.PlacementId, packet.ZoneId, packet.ZoneName, packet.ZoneGeneration, packet.AdmissionAttemptId, packet.AdmissionPurpose, packet.TransferId, packet.PermitId, packet.CommandEpoch, packet.Sequence, packet.Operation, packet.CommandInputHash, packet.FrozenRequestByteCount);
    private static bool Valid(int protocol, string sessionId, string userId, string authSessionId, long sessionEpoch, long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long routingOwnerFencingToken, string placementId, string zoneId, string zoneName, long zoneGeneration, string admissionAttemptId, string admissionPurpose, string transferId, string permitId, long commandEpoch, long sequence, string operation, string commandInputHash, int frozenRequestByteCount)
        => ZoneEventTransportPacketValidation.HasValidAdmissionTuple(protocol, sessionId, userId, authSessionId, sessionEpoch, consumerEpoch, consumerClaimId, gatewayInstanceId, routingOwnerFencingToken, placementId, zoneId, zoneName, zoneGeneration, admissionAttemptId, admissionPurpose, transferId) && CanonicalD(permitId) && commandEpoch > 0 && sequence > 0 && sequence < long.MaxValue && operation == "Gather" && UpperSha256(commandInputHash) && frozenRequestByteCount >= MinFrozenRequestByteCount && frozenRequestByteCount <= MaxFrozenRequestByteCount;
    private static bool CanonicalD(string value) { Guid id; return Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && id.ToString("D") == value; }
    private static bool UpperSha256(string value) { if (value == null || value.Length != 64) return false; foreach (char c in value) if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'))) return false; return true; }
}

/// <summary>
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


/// クライアントが切断したことを Gateway から通知されます。
/// </summary>
public sealed class ClientLeavePacket
{
    public string SessionId      { get; set; } = string.Empty;
    public bool   IsZoneTransfer { get; set; }
}

namespace NetworkPackets.Zone
{
    /// <summary>
    /// Gateway が current registered Zone connection を照合して Client へ echo する転送 binding。
    /// Gateway 側の同名 wire 型と常に同じフィールドを保つ。
    /// </summary>
    public sealed class ZoneTransferredPacket
    {
        public int ZoneId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
        public int CoordinateProtocolVersion { get; set; }
        public double OriginX { get; set; }
        public double OriginY { get; set; }
        public double OriginZ { get; set; }
    }

    /// <summary>Gateway 専用 control binding を Client が適用済みだと返す確認です。</summary>
    public sealed class ZoneBindingAcknowledgedPacket
    {
        public int ZoneId { get; set; }
        public string BootLifecycleId { get; set; } = string.Empty;
        public string BindingNonce { get; set; } = string.Empty;
    }

    public sealed class ZoneFramePayloadPacket
    {
        public string BindingNonce { get; set; } = string.Empty;
        public byte[] Payload { get; set; } = System.Array.Empty<byte>();
    }
}

/// <summary>Zone が現在所有するプレイヤー entity と Gateway session/user を結びます。</summary>
public sealed class PlayerEntityBindingPacket
{
    public string SessionId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public int EntityId { get; set; } = -1;
}

/// <summary>
/// Gateway がアウトバウンド接続で自身を識別させるために送信します（受信側として処理）。
/// </summary>
public sealed class GatewayHelloPacket
{
    public string ServerSecret { get; set; } = string.Empty;
}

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
    public string UserId { get; set; } = string.Empty;
    public bool Verified { get; set; }
    public string ResultCode { get; set; } = string.Empty;
}

/// <summary>Gateway が認証済み peer の session を再構成して Zone へ送る VS-00 診断要求です。</summary>
public sealed class DevelopmentScenarioCommandPacket
{
    public int EntityId { get; set; }
    public int Command { get; set; }
    public string SessionId { get; set; } = string.Empty;
}

/// <summary>
/// このゾーンからクライアントを別ゾーンへ移動するよう Gateway へ要求します。
/// 移動先の選択は ZoneManager に委譲されます。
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
    /// <summary>投射物を発射した陣営（<see cref="CombatFaction"/> の数値）。エネミーでは未使用（0 = Neutral）。</summary>
    public int ProjectileFaction { get; set; }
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

/// <summary>
/// ゾーンサーバーが、エネミー撃破をクエスト進行として Gateway へ報告します（ガント 45〜49 番）。
/// 目的との照合は Gateway が行うため、ゾーンはクエストの内容を一切知りません。
/// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更してください。
/// </summary>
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

    /// <summary>4096 stream retirement 後の old retry を区別する、player ごとの不透明 stream ID。</summary>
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

/// <summary>
/// Gateway が guardian 撃破を progress store へ確定した後だけ Zone へ返す outbox ack。
/// backend/gateway/GatewayServer/GatewayControlPackets.cs の同名クラスと必ず同時に変更してください。
/// </summary>
public sealed class GuardianKillAckPacket
{
    public string ZoneInstanceId { get; set; } = string.Empty;
    public string GuardianProducerId { get; set; } = string.Empty;
    public long GuardianKillSequence { get; set; }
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
