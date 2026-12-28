using System.Text.Json;
using Seamless.ZoneProgress;

namespace Seamless.Progression;

internal static class LifecycleRecoveryRequestLimits
{
    internal static readonly int MaxRequestBytes = CalculateMaxRequestBytes();
    internal static readonly int MaxResponseBytes = CalculateMaxResponseBytes();

    private static int CalculateMaxRequestBytes()
    {
        string WorstEscaped(int length) => "x" + new string('\u0001', length - 1);
        string LongestEnum<T>() where T : struct, Enum => Enum.GetNames<T>().MaxBy(static name => name.Length)!;
        const string id = "ffffffff-ffff-ffff-ffff-ffffffffffff";
        LifecycleRecoveryCheckpointRequest envelope = new()
        {
            ExpectedClaim = MaximumClaim(),
            CurrentRecoveryAuthority = MaximumCurrentAuthority(),
        };
        int checkpointMetadataBytes = JsonSerializer.SerializeToUtf8Bytes(envelope).Length;
        int encodedRecordBytes = checked(((ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes + 2) / 3) * 4);
        LifecycleRecoveryCurrentConsumerLookupRequest lookup = new()
        {
            UserId = WorstEscaped(128),
            RecoveryId = id,
            OriginalAuthorityKey = WorstEscaped(256),
            CurrentRecoveryAuthority = envelope.CurrentRecoveryAuthority,
        };
        int lookupMetadataBytes = JsonSerializer.SerializeToUtf8Bytes(lookup).Length;
        LifecycleRecoveryTransportEvidence transport = MaximumTransport();
        LifecycleRecoveryEventSubmitRequest eventSubmit = new()
        {
            ExpectedClaim = envelope.ExpectedClaim,
            CurrentRecoveryAuthority = envelope.CurrentRecoveryAuthority,
            CurrentTransport = transport,
            Lease = new()
            {
                UserId = WorstEscaped(128),
                RecoveryId = id,
                OriginalAuthoritySha256 = new string('f', 64),
                ClaimVersion = long.MaxValue,
                SidecarGeneration = long.MaxValue,
                SidecarSha256 = new string('f', 64),
                OriginalPlacementId = id,
                OriginalZoneId = WorstEscaped(128),
                OriginalZoneGeneration = long.MaxValue,
                OriginalZoneName = WorstEscaped(128),
                OriginalSessionEpoch = long.MaxValue,
                MinimumEventSequence = long.MaxValue - 1,
                MaximumEventSequence = long.MaxValue,
                EventId = id,
                EventSequence = long.MaxValue,
                EventKind = "ZoneVisited",
                TransferId = id,
                SavedBytesSha256 = new string('f', 64),
                CurrentTransport = transport,
                Authority = new string('A', 43),
            },
        };
        int eventMetadataBytes = JsonSerializer.SerializeToUtf8Bytes(eventSubmit).Length;
        int encodedEventBytes = checked(((ZoneProgressEventSavedBytesCodec.MaxSavedBytes + 2) / 3) * 4);
        return Math.Max(checked(lookupMetadataBytes + encodedRecordBytes),
            Math.Max(checked(checkpointMetadataBytes + 2 * encodedRecordBytes),
                checked(eventMetadataBytes + encodedRecordBytes + encodedEventBytes)));

        LifecycleRecoveryClaimLease MaximumClaim() => new()
        {
            UserId = WorstEscaped(128),
            RecoveryId = id,
            OriginalAuthorityKey = WorstEscaped(256),
            OriginalAuthoritySha256 = new string('f', 64),
            GatewayInstanceId = WorstEscaped(128),
            RoutingOwnerFencingToken = long.MaxValue,
            RecoveryEpoch = long.MaxValue,
            ClaimVersion = long.MaxValue,
            SidecarGeneration = long.MaxValue,
            SidecarSha256 = new string('f', 64),
            MainPhase = LongestEnum<ZoneLifecycleAuthorityPhase>(),
            PermitPhase = LongestEnum<ZoneLifecyclePermitPhase>(),
            RecoveryRole = LongestEnum<ZoneLifecycleAuthorityRole>(),
            OperationIntent = LongestEnum<ZoneLifecycleOperationIntent>(),
            RecoveryAction = LongestEnum<ZoneLifecycleRecoveryAction>(),
            CorrelationId = id,
            Authority = new string('A', 43),
        };
        LifecycleRecoveryCurrentAuthority MaximumCurrentAuthority() => new()
        {
            GatewayInstanceId = WorstEscaped(128),
            RoutingOwnerFencingToken = long.MaxValue,
            ZoneRegistrationValidated = true,
            RecoveryLeaseValidated = true,
            RedisOwnershipValidated = true,
        };
        LifecycleRecoveryTransportEvidence MaximumTransport() => new()
        {
            GatewayInstanceId = WorstEscaped(128),
            RoutingOwnerFencingToken = long.MaxValue,
            ZoneRegistrationReference = id,
            ZoneConnectionAttempt = long.MaxValue,
            ZoneId = WorstEscaped(128),
            ZoneName = WorstEscaped(128),
            ZoneGeneration = long.MaxValue,
            GatewayHostGeneration = long.MaxValue,
            RecoveryLeaseHolderId = new string('f', 32),
            RecoveryLeaseRequestId = new string('e', 32),
            RecoveryLeaseZoneId = WorstEscaped(128),
            RecoveryLeaseRuntimeGeneration = long.MaxValue - 1,
            RecoveryLeaseUserId = WorstEscaped(128),
            RecoveryLeaseSessionEpoch = long.MaxValue,
            RecoveryLeasePlacementId = id,
            RecoveryLeaseMode = "Recovery",
            RecoveryLeaseFencingToken = long.MaxValue,
            RecoveryLeaseExpiresUnixMilliseconds = long.MaxValue,
            CurrentPeerValidated = true,
            CurrentZoneRegistrationValidated = true,
            CurrentRecoveryLeaseValidated = true,
        };
    }

    private static int CalculateMaxResponseBytes()
    {
        string WorstEscaped(int length) => "x" + new string('\u0001', length - 1);
        const string id = "ffffffff-ffff-ffff-ffff-ffffffffffff";
        var transport = new LifecycleRecoveryTransportEvidence
        {
            GatewayInstanceId = WorstEscaped(128),
            RoutingOwnerFencingToken = long.MaxValue,
            ZoneRegistrationReference = id,
            ZoneConnectionAttempt = long.MaxValue,
            ZoneId = WorstEscaped(128),
            ZoneName = WorstEscaped(128),
            ZoneGeneration = long.MaxValue,
            GatewayHostGeneration = long.MaxValue,
            RecoveryLeaseHolderId = new string('f', 32),
            RecoveryLeaseRequestId = new string('e', 32),
            RecoveryLeaseZoneId = WorstEscaped(128),
            RecoveryLeaseRuntimeGeneration = long.MaxValue,
            RecoveryLeaseUserId = WorstEscaped(128),
            RecoveryLeaseSessionEpoch = long.MaxValue,
            RecoveryLeasePlacementId = id,
            RecoveryLeaseMode = "Recovery",
            RecoveryLeaseFencingToken = long.MaxValue,
            RecoveryLeaseExpiresUnixMilliseconds = long.MaxValue,
            CurrentPeerValidated = true,
            CurrentZoneRegistrationValidated = true,
            CurrentRecoveryLeaseValidated = true,
        };
        var claim = new LifecycleRecoveryClaimLease
        {
            UserId = WorstEscaped(128),
            RecoveryId = id,
            OriginalAuthorityKey = WorstEscaped(256),
            OriginalAuthoritySha256 = new string('f', 64),
            GatewayInstanceId = WorstEscaped(128),
            RoutingOwnerFencingToken = long.MaxValue,
            RecoveryEpoch = long.MaxValue,
            ClaimVersion = long.MaxValue,
            SidecarGeneration = long.MaxValue,
            SidecarSha256 = new string('f', 64),
            MainPhase = "RetirementAccepted",
            PermitPhase = "ReleaseIntent",
            RecoveryRole = "TransferPrepared",
            OperationIntent = "CancelPrepared",
            RecoveryAction = "RecoveredActiveForDrain",
            CorrelationId = id,
            Authority = new string('A', 43),
        };
        object[] maximumShapes =
        [
            new LifecycleRecoveryResponse { Outcome = "Ok", Claim = claim },
            new LifecycleRecoveryResponse { Outcome = "Completed", Completion = new()
            {
                UserId = WorstEscaped(128), RecoveryId = id, OriginalAuthorityKey = WorstEscaped(256),
                OriginalAuthoritySha256 = new string('f',64), ConfirmedGeneration = long.MaxValue,
                ConfirmedSha256 = new string('f',64), Outcome = "Completed",
            } },
            new LifecycleRecoveryCurrentConsumerLookupResponse
            {
                Outcome = "Ok", UserId = WorstEscaped(128), RecoveryId = id,
                OriginalAuthorityKey = WorstEscaped(256), SidecarGeneration = long.MaxValue,
                SidecarSha256 = new string('f', 64), CurrentOrdinaryConsumer = new()
                {
                    SessionEpoch = long.MaxValue, AuthSessionId = id, ConsumerEpoch = long.MaxValue,
                    ConsumerClaimId = id, GatewayInstanceId = WorstEscaped(128),
                    RoutingOwnerFencingToken = long.MaxValue,
                },
            },
            new LifecycleRecoveryLifecycleResponse
            {
                Outcome = "FinalSequenceTooLow", Classification = "RecordedSwitchHistorical",
                SourcePlacementId = id, SourceState = "Prepared", SourceFinalSequence = long.MaxValue,
                SourceCloseReason = "PreparedCanceled", DestinationPlacementId = id,
                DestinationState = "Prepared", SwitchInputSha256 = new string('f',64),
            },
            new LifecycleRecoveryEventResponse { Outcome = "LeaseIssued", Recorded = true, EventId = id,
                SavedBytesSha256 = new string('f',64), Lease = new()
                {
                    UserId = WorstEscaped(128), RecoveryId = id, OriginalAuthoritySha256 = new string('f',64),
                    ClaimVersion = long.MaxValue, SidecarGeneration = long.MaxValue, SidecarSha256 = new string('f',64),
                    OriginalPlacementId = id, OriginalZoneId = WorstEscaped(128), OriginalZoneName = WorstEscaped(128),
                    OriginalZoneGeneration = long.MaxValue, OriginalSessionEpoch = long.MaxValue,
                    MinimumEventSequence = long.MaxValue - 1, MaximumEventSequence = long.MaxValue,
                    EventId = id, EventSequence = long.MaxValue, EventKind = "ZoneVisited", TransferId = id,
                    SavedBytesSha256 = new string('f',64), CurrentTransport = transport, Authority = new string('A',43),
                } },
            new LifecycleRecoveryGatherResponse { Outcome = "LeaseIssued", PermitId = id,
                CommandEpoch = long.MaxValue, Sequence = long.MaxValue, CommandInputHash = new string('f',64),
                RecordedOutcome = "NotEnoughItems", Lease = new()
                {
                    UserId = WorstEscaped(128), RecoveryId = id, OriginalAuthoritySha256 = new string('f',64),
                    ClaimVersion = long.MaxValue, SidecarGeneration = long.MaxValue, SidecarSha256 = new string('f',64),
                    PermitId = id, CommandEpoch = long.MaxValue, Sequence = long.MaxValue,
                    CommandInputHash = new string('f',64), FrozenRequestByteCount = int.MaxValue,
                    CurrentTransport = transport, Authority = new string('A',43),
                } },
        ];
        return maximumShapes.Max(static value => JsonSerializer.SerializeToUtf8Bytes(value, value.GetType()).Length);
    }
}
