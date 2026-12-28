using System.Text.Json.Serialization;

namespace Seamless.Progression;

public sealed class LifecycleRecoveryConsumerTuple
{
    public long SessionEpoch { get; set; }
    public string AuthSessionId { get; set; } = string.Empty;
    public long ConsumerEpoch { get; set; }
    public string ConsumerClaimId { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
}

/// <summary>The authenticated Gateway asserts these checks after validating its live Zone and Redis state.</summary>
public sealed class LifecycleRecoveryCurrentAuthority
{
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public bool ZoneRegistrationValidated { get; set; }
    public bool RecoveryLeaseValidated { get; set; }
    public bool RedisOwnershipValidated { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class LifecycleRecoveryCurrentConsumerLookupRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public byte[] AuthorityRecord { get; set; } = [];
    public LifecycleRecoveryCurrentAuthority CurrentRecoveryAuthority { get; set; } = new();
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class LifecycleRecoveryCurrentConsumerLookupResponse
{
    public string Outcome { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public long SidecarGeneration { get; set; }
    public string SidecarSha256 { get; set; } = string.Empty;
    public LifecycleRecoveryConsumerTuple? CurrentOrdinaryConsumer { get; set; }
}

public sealed class LifecycleRecoveryClaimLease
{
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public string OriginalAuthoritySha256 { get; set; } = string.Empty;
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public long RecoveryEpoch { get; set; }
    public long ClaimVersion { get; set; }
    public long SidecarGeneration { get; set; }
    public string SidecarSha256 { get; set; } = string.Empty;
    public string MainPhase { get; set; } = string.Empty;
    public string PermitPhase { get; set; } = string.Empty;
    public string RecoveryRole { get; set; } = string.Empty;
    public string OperationIntent { get; set; } = string.Empty;
    public string RecoveryAction { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string Authority { get; set; } = string.Empty;
}

public sealed class LifecycleRecoveryCreateClaimRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public byte[] AuthorityRecord { get; set; } = [];
    public LifecycleRecoveryConsumerTuple CurrentOrdinaryConsumerExpected { get; set; } = new();
    public LifecycleRecoveryCurrentAuthority CurrentRecoveryAuthority { get; set; } = new();
}

public class LifecycleRecoveryCheckpointRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public LifecycleRecoveryClaimLease ExpectedClaim { get; set; } = new();
    public byte[] OldAuthorityRecord { get; set; } = [];
    public byte[] NewAuthorityRecord { get; set; } = [];
    public LifecycleRecoveryCurrentAuthority CurrentRecoveryAuthority { get; set; } = new();
}

public sealed class LifecycleRecoveryTakeoverRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public byte[] OldAuthorityRecord { get; set; } = [];
    public byte[] NewAuthorityRecord { get; set; } = [];
    public LifecycleRecoveryCurrentAuthority NewRecoveryAuthority { get; set; } = new();
}

public sealed class LifecycleRecoveryTerminalTakeoverRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public byte[] ConfirmedAuthorityRecord { get; set; } = [];
    public LifecycleRecoveryCurrentAuthority NewRecoveryAuthority { get; set; } = new();
}

public sealed class LifecycleRecoveryCompleteRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public LifecycleRecoveryClaimLease ExpectedClaim { get; set; } = new();
    public byte[] ConfirmedAuthorityRecord { get; set; } = [];
    public LifecycleRecoveryCurrentAuthority CurrentRecoveryAuthority { get; set; } = new();
    public bool NoUnresolvedZoneObligationValidated { get; set; }
}

public sealed class LifecycleRecoveryCompletionQueryRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public string OriginalAuthoritySha256 { get; set; } = string.Empty;
    public long ConfirmedGeneration { get; set; }
    public string ConfirmedSha256 { get; set; } = string.Empty;
}

public sealed class LifecycleRecoveryCompletionReceipt
{
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthorityKey { get; set; } = string.Empty;
    public string OriginalAuthoritySha256 { get; set; } = string.Empty;
    public long ConfirmedGeneration { get; set; }
    public string ConfirmedSha256 { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
}

public class LifecycleRecoveryLifecycleRequest
{
    public int ProtocolVersion { get; set; } = 2;
    public LifecycleRecoveryClaimLease ExpectedClaim { get; set; } = new();
    public byte[] CurrentAuthorityRecord { get; set; } = [];
    public LifecycleRecoveryCurrentAuthority CurrentRecoveryAuthority { get; set; } = new();
}

public sealed class LifecycleRecoveryInspectRequest : LifecycleRecoveryLifecycleRequest { }

public sealed class LifecycleRecoveryAdvanceCloseRequest : LifecycleRecoveryLifecycleRequest { }

public sealed class LifecycleRecoveryAdvanceSwitchRequest : LifecycleRecoveryLifecycleRequest { }

public sealed class LifecycleRecoveryPreparedCancelRequest : LifecycleRecoveryLifecycleRequest { }

/// <summary>
/// Gateway-authenticated evidence for the live Zone registration and its Recovery outbox lease.
/// Progress binds these values into a lifecycle-only lease; it does not independently observe the peer or Redis.
/// </summary>
public sealed class LifecycleRecoveryTransportEvidence
{
    public string GatewayInstanceId { get; set; } = string.Empty;
    public long RoutingOwnerFencingToken { get; set; }
    public string ZoneRegistrationReference { get; set; } = string.Empty;
    public long ZoneConnectionAttempt { get; set; }
    public string ZoneId { get; set; } = string.Empty;
    public string ZoneName { get; set; } = string.Empty;
    public long ZoneGeneration { get; set; }
    public long GatewayHostGeneration { get; set; }
    public string RecoveryLeaseHolderId { get; set; } = string.Empty;
    public string RecoveryLeaseRequestId { get; set; } = string.Empty;
    public string RecoveryLeaseZoneId { get; set; } = string.Empty;
    public long RecoveryLeaseRuntimeGeneration { get; set; }
    public string RecoveryLeaseUserId { get; set; } = string.Empty;
    public long RecoveryLeaseSessionEpoch { get; set; }
    public string RecoveryLeasePlacementId { get; set; } = string.Empty;
    public string RecoveryLeaseMode { get; set; } = string.Empty;
    public long RecoveryLeaseFencingToken { get; set; }
    public long RecoveryLeaseExpiresUnixMilliseconds { get; set; }
    public bool CurrentPeerValidated { get; set; }
    public bool CurrentZoneRegistrationValidated { get; set; }
    public bool CurrentRecoveryLeaseValidated { get; set; }
}

public sealed class RecoveredZoneEventIngressLease
{
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthoritySha256 { get; set; } = string.Empty;
    public long ClaimVersion { get; set; }
    public long SidecarGeneration { get; set; }
    public string SidecarSha256 { get; set; } = string.Empty;
    public string OriginalPlacementId { get; set; } = string.Empty;
    public string OriginalZoneId { get; set; } = string.Empty;
    public string OriginalZoneName { get; set; } = string.Empty;
    public long OriginalZoneGeneration { get; set; }
    public long OriginalSessionEpoch { get; set; }
    public long MinimumEventSequence { get; set; }
    public long MaximumEventSequence { get; set; }
    public string EventId { get; set; } = string.Empty;
    public long EventSequence { get; set; }
    public string EventKind { get; set; } = string.Empty;
    public string TransferId { get; set; } = string.Empty;
    public string SavedBytesSha256 { get; set; } = string.Empty;
    public LifecycleRecoveryTransportEvidence CurrentTransport { get; set; } = new();
    public string Authority { get; set; } = string.Empty;
}

public sealed class RecoveredGatherLifecycleLease
{
    public string UserId { get; set; } = string.Empty;
    public string RecoveryId { get; set; } = string.Empty;
    public string OriginalAuthoritySha256 { get; set; } = string.Empty;
    public long ClaimVersion { get; set; }
    public long SidecarGeneration { get; set; }
    public string SidecarSha256 { get; set; } = string.Empty;
    public string PermitId { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public string CommandInputHash { get; set; } = string.Empty;
    public int FrozenRequestByteCount { get; set; }
    public LifecycleRecoveryTransportEvidence CurrentTransport { get; set; } = new();
    public string Authority { get; set; } = string.Empty;
}

public sealed class LifecycleRecoveryEventLeaseIssueRequest : LifecycleRecoveryLifecycleRequest
{
    public LifecycleRecoveryTransportEvidence CurrentTransport { get; set; } = new();
    public byte[] SavedEventBytes { get; set; } = [];
}

public sealed class LifecycleRecoveryEventSubmitRequest : LifecycleRecoveryLifecycleRequest
{
    public LifecycleRecoveryTransportEvidence CurrentTransport { get; set; } = new();
    public RecoveredZoneEventIngressLease Lease { get; set; } = new();
    public byte[] SavedEventBytes { get; set; } = [];
}

public sealed class LifecycleRecoveryGatherLeaseIssueRequest : LifecycleRecoveryLifecycleRequest
{
    public LifecycleRecoveryTransportEvidence CurrentTransport { get; set; } = new();
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class NormalProgressLifecycleRecoveredGatherQuery : LifecycleRecoveryLifecycleRequest
{
    public LifecycleRecoveryTransportEvidence CurrentTransport { get; set; } = new();
    public RecoveredGatherLifecycleLease Lease { get; set; } = new();
}

/// <summary>
/// Result of recovered event lease issuance or submission. InvalidLease does not prove a database conflict:
/// after a Progress restart, retry lease issuance with the exact claim, record, transport and saved bytes.
/// </summary>
public sealed class LifecycleRecoveryEventResponse
{
    public string Outcome { get; set; } = string.Empty;
    public bool Recorded { get; set; }
    public string EventId { get; set; } = string.Empty;
    public string SavedBytesSha256 { get; set; } = string.Empty;
    public RecoveredZoneEventIngressLease? Lease { get; set; }
}

/// <summary>
/// Result of recovered Gather lease issuance or query. InvalidLease permits exact lease re-issuance after a
/// Progress restart; Recorded/NotRecorded are established only by an authorized query.
/// </summary>
public sealed class LifecycleRecoveryGatherResponse
{
    public string Outcome { get; set; } = string.Empty;
    public string PermitId { get; set; } = string.Empty;
    public long CommandEpoch { get; set; }
    public long Sequence { get; set; }
    public string CommandInputHash { get; set; } = string.Empty;
    public string RecordedOutcome { get; set; } = string.Empty;
    public RecoveredGatherLifecycleLease? Lease { get; set; }
}

public class LifecycleRecoveryLifecycleResponse
{
    public string Outcome { get; set; } = string.Empty;
    public string Classification { get; set; } = string.Empty;
    public string SourcePlacementId { get; set; } = string.Empty;
    public string SourceState { get; set; } = string.Empty;
    public long? SourceFinalSequence { get; set; }
    public string SourceCloseReason { get; set; } = string.Empty;
    public string DestinationPlacementId { get; set; } = string.Empty;
    public string DestinationState { get; set; } = string.Empty;
    public string SwitchInputSha256 { get; set; } = string.Empty;
}

public sealed class LifecycleRecoveryResponse
{
    public string Outcome { get; set; } = string.Empty;
    public LifecycleRecoveryClaimLease? Claim { get; set; }
    public LifecycleRecoveryCompletionReceipt? Completion { get; set; }
    public string Message { get; set; } = string.Empty;
}
