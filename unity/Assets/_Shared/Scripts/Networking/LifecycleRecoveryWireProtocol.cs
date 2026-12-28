using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.LifecycleRecovery
{
    public enum LifecycleRecoveryOwnerBindingKind
    {
        InitialHello = 1,
        PreClaimRebind = 2,
        ClaimedSameOwnerRebind = 3,
        /// <summary>
        /// Reply to a recovery offer whose claim the Progress database already completed: the offered Confirmed
        /// record is the completed one, so the Zone releases the placement without a claim.
        /// </summary>
        RecoveryCompleted = 4,
    }

    public enum LifecycleRecoveryWirePacketKind
    {
        BootstrapHello = 1,
        OwnerBindingReply = 2,
        RecoveryOffer = 3,
        ClaimRecoveryOffer = 4,
        CreateClaimAck = 5,
        TakeoverClaimAck = 6,
        CheckpointRequest = 7,
        CheckpointAck = 8,
        LocatedClaimAck = 9,
        LocatedKnownClaimAck = 10,
        /// <summary>Gateway to Zone: begin the recovery Close of an exact claimed Active placement with one stable RetirementId.</summary>
        RecoveryCloseBegin = 11,
        /// <summary>Gateway to Zone: a lifecycle result the Progress database has recorded for the exact claimed LifecycleIntent.</summary>
        LifecycleResultAck = 12,
        /// <summary>Zone to Gateway: one unacknowledged saved event of an exact claimed Draining placement, offered for recovered replay.</summary>
        RecoveredEventOffer = 13,
        /// <summary>Gateway to Zone: the Progress database's terminal outcome for one offered recovered event.</summary>
        RecoveredEventAck = 14,
        /// <summary>Gateway to Zone: the authorized Progress verdict (Recorded or NotRecorded) for the unresolved Gather permit of an exact claimed drain.</summary>
        RecoveredGatherResult = 15,
    }

    public abstract class LifecycleRecoveryWireBody
    {
        public int ProtocolVersion { get; set; } = LifecycleRecoveryWireShape.ProtocolVersion;
        public string BootstrapAttemptId { get; set; } = string.Empty;
        public long ProofRevision { get; set; }
        public long OwnerBindingRevision { get; set; }
    }

    public abstract class LifecycleRecoveryEvidenceEchoBody : LifecycleRecoveryWireBody
    {
        public string OriginalAuthorityKey { get; set; } = string.Empty;
        public string OriginalAuthoritySha256 { get; set; } = string.Empty;
        public string ZoneId { get; set; } = string.Empty;
        public string ZoneName { get; set; } = string.Empty;
        public long ZoneGeneration { get; set; }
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
        public long CurrentAuthorityGeneration { get; set; }
        public string CurrentAuthoritySha256 { get; set; } = string.Empty;
        public bool HasPreviousAuthority { get; set; }
        public long PreviousAuthorityGeneration { get; set; }
        public string PreviousAuthoritySha256 { get; set; } = string.Empty;
        public string OutboxZoneId { get; set; } = string.Empty;
        public long OutboxRuntimeGeneration { get; set; }
        public string OutboxUserId { get; set; } = string.Empty;
        public long OutboxSessionEpoch { get; set; }
        public string OutboxPlacementId { get; set; } = string.Empty;
        public int OutboxSealState { get; set; }
        public long OutboxLastIssuedSequence { get; set; }
        public long OutboxLastAcknowledgedSequence { get; set; }
        public long OutboxFinalSequence { get; set; }
    }

    public abstract class LifecycleRecoveryPreparedEvidenceBody : LifecycleRecoveryEvidenceEchoBody
    {
        public string CurrentAuthorityBase64 { get; set; } = string.Empty;
        public string PreviousAuthorityBase64 { get; set; } = string.Empty;
    }

    public abstract class LifecycleRecoveryBoundEvidenceBody : LifecycleRecoveryPreparedEvidenceBody
    {
        public string RecoveryId { get; set; } = string.Empty;
        public string GatewayInstanceId { get; set; } = string.Empty;
        public long RoutingOwnerFencingToken { get; set; }
        public string ZoneRegistrationReference { get; set; } = string.Empty;
        public long ZoneConnectionAttempt { get; set; }
        public long GatewayHostGeneration { get; set; }
    }

    public abstract class LifecycleRecoveryClaimBody : LifecycleRecoveryBoundEvidenceBody
    {
        public string ClaimUserId { get; set; } = string.Empty;
        public string ClaimRecoveryId { get; set; } = string.Empty;
        public string ClaimOriginalAuthorityKey { get; set; } = string.Empty;
        public string ClaimOriginalAuthoritySha256 { get; set; } = string.Empty;
        public string ClaimGatewayInstanceId { get; set; } = string.Empty;
        public long ClaimRoutingOwnerFencingToken { get; set; }
        public long ClaimRecoveryEpoch { get; set; }
        public long ClaimVersion { get; set; }
        public long ClaimSidecarGeneration { get; set; }
        public string ClaimSidecarSha256 { get; set; } = string.Empty;
        public string ClaimMainPhase { get; set; } = string.Empty;
        public string ClaimPermitPhase { get; set; } = string.Empty;
        public string ClaimRecoveryRole { get; set; } = string.Empty;
        public string ClaimOperationIntent { get; set; } = string.Empty;
        public string ClaimRecoveryAction { get; set; } = string.Empty;
        public string ClaimCorrelationId { get; set; } = string.Empty;
        public string ClaimAuthority { get; set; } = string.Empty;
    }

    public abstract class LifecycleRecoveryOwnerReplyBody : LifecycleRecoveryEvidenceEchoBody
    {
        public int BindingKind { get; set; }
        public string RequestSha256 { get; set; } = string.Empty;
        public string RecoveryId { get; set; } = string.Empty;
        public bool HasCurrentOrdinaryConsumer { get; set; }
        public long CurrentConsumerSessionEpoch { get; set; }
        public string CurrentConsumerAuthSessionId { get; set; } = string.Empty;
        public long CurrentConsumerEpoch { get; set; }
        public string CurrentConsumerClaimId { get; set; } = string.Empty;
        public string CurrentConsumerGatewayInstanceId { get; set; } = string.Empty;
        public long CurrentConsumerRoutingOwnerFencingToken { get; set; }
        public string GatewayInstanceId { get; set; } = string.Empty;
        public long RoutingOwnerFencingToken { get; set; }
        public string ZoneRegistrationReference { get; set; } = string.Empty;
        public long ZoneConnectionAttempt { get; set; }
        public long GatewayHostGeneration { get; set; }
    }

    public abstract class LifecycleRecoveryClaimAckBody : LifecycleRecoveryWireBody
    {
        public string RequestSha256 { get; set; } = string.Empty;
        public long RequestOwnerBindingRevision { get; set; }
        public long PreviousRecoveryEpoch { get; set; }
        public long PreviousClaimVersion { get; set; }
        public long PreviousSidecarGeneration { get; set; }
        public string PreviousSidecarSha256 { get; set; } = string.Empty;
        public string GatewayInstanceId { get; set; } = string.Empty;
        public long RoutingOwnerFencingToken { get; set; }
        public string ZoneRegistrationReference { get; set; } = string.Empty;
        public long ZoneConnectionAttempt { get; set; }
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
        public long CurrentAuthorityGeneration { get; set; }
        public string CurrentAuthoritySha256 { get; set; } = string.Empty;
        public string ClaimUserId { get; set; } = string.Empty;
        public string ClaimRecoveryId { get; set; } = string.Empty;
        public string ClaimOriginalAuthorityKey { get; set; } = string.Empty;
        public string ClaimOriginalAuthoritySha256 { get; set; } = string.Empty;
        public string ClaimGatewayInstanceId { get; set; } = string.Empty;
        public long ClaimRoutingOwnerFencingToken { get; set; }
        public long ClaimRecoveryEpoch { get; set; }
        public long ClaimVersion { get; set; }
        public long ClaimSidecarGeneration { get; set; }
        public string ClaimSidecarSha256 { get; set; } = string.Empty;
        public string ClaimMainPhase { get; set; } = string.Empty;
        public string ClaimPermitPhase { get; set; } = string.Empty;
        public string ClaimRecoveryRole { get; set; } = string.Empty;
        public string ClaimOperationIntent { get; set; } = string.Empty;
        public string ClaimRecoveryAction { get; set; } = string.Empty;
        public string ClaimCorrelationId { get; set; } = string.Empty;
        public string ClaimAuthority { get; set; } = string.Empty;
    }

    /// <summary>
    /// Gateway-initiated command for a claimed placement. It carries the same current claim, registration, lease
    /// and current authority echo as a claim acknowledgement, plus the recorded lifecycle result or the stable
    /// RetirementId the Zone must resume; it never carries a new claim version.
    /// </summary>
    public abstract class LifecycleRecoveryLifecycleCommandBody : LifecycleRecoveryClaimAckBody
    {
        public string Classification { get; set; } = string.Empty;
        public string RetirementId { get; set; } = string.Empty;
        public string SourceState { get; set; } = string.Empty;
        public long SourceFinalSequence { get; set; } = -1;
    }

    /// <summary>
    /// Zone-initiated replay of one saved event that the placement issued before it was recovered and that no
    /// Gateway acknowledged. It carries the current claim like a claim recovery offer plus the frozen saved bytes;
    /// the outbox echo is the record's window and the sequence must lie inside it.
    /// </summary>
    public abstract class LifecycleRecoveryRecoveredEventOfferBody : LifecycleRecoveryClaimBody
    {
        public string EventId { get; set; } = string.Empty;
        public long EventSequence { get; set; }
        public byte[] SavedEventBytes { get; set; } = Array.Empty<byte>();
    }

    /// <summary>
    /// Gateway reply to a recovered event offer: the same current claim echo as a command plus the Progress
    /// terminal outcome for the exact event and saved bytes. It never carries a new claim version.
    /// </summary>
    public abstract class LifecycleRecoveryRecoveredEventAckBody : LifecycleRecoveryClaimAckBody
    {
        public string EventId { get; set; } = string.Empty;
        public long EventSequence { get; set; }
        public string EventKind { get; set; } = string.Empty;
        public string SavedBytesSha256 { get; set; } = string.Empty;
        public bool Recorded { get; set; }
        public string Outcome { get; set; } = string.Empty;
    }

    /// <summary>
    /// Gateway command carrying the authorized recovered Gather verdict for the permit the current record holds.
    /// The classification is the fixed RecoveredGather token, SourceState is the verdict and the permit fields
    /// name the exact permit the Zone must release.
    /// </summary>
    public abstract class LifecycleRecoveryRecoveredGatherResultBody : LifecycleRecoveryLifecycleCommandBody
    {
        public string PermitId { get; set; } = string.Empty;
        public long CommandEpoch { get; set; }
        public long Sequence { get; set; }
        public string CommandInputHash { get; set; } = string.Empty;
        public string RecordedOutcome { get; set; } = string.Empty;
    }

    public static class LifecycleRecoveryWireShape
    {
        public const int ProtocolVersion = 2;
        public const int MaximumSavedEventBytes = 32 * 1024;
        public const int MaximumTextUtf8Bytes = 128;
        public const int MaximumGatewayInstanceUtf8Bytes = 512;
        public const int MaximumGatewayInstanceCharacters = 128;
        public const int OriginalAuthorityKeyCharacters = 95;
        public const int ControlQueueLimit = 64;

        public static bool TryValidate(LifecycleRecoveryWireBody packet, LifecycleRecoveryWirePacketKind kind,
            int maximumAuthorityRecordBytes)
        {
            if (packet == null || !PacketTypeMatches(packet, kind)) return false;
            bool shape;
            switch (kind)
            {
                case LifecycleRecoveryWirePacketKind.BootstrapHello:
                    shape = packet is LifecycleRecoveryPreparedEvidenceBody hello && IsBootstrapHello(hello, maximumAuthorityRecordBytes); break;
                case LifecycleRecoveryWirePacketKind.OwnerBindingReply:
                    shape = packet is LifecycleRecoveryOwnerReplyBody reply && IsOwnerBindingReply(reply, maximumAuthorityRecordBytes); break;
                case LifecycleRecoveryWirePacketKind.RecoveryOffer:
                    shape = packet is LifecycleRecoveryBoundEvidenceBody offer && IsRecoveryOffer(offer, maximumAuthorityRecordBytes); break;
                case LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer:
                    shape = packet is LifecycleRecoveryClaimBody claimOffer && IsClaimRecoveryOffer(claimOffer, maximumAuthorityRecordBytes); break;
                case LifecycleRecoveryWirePacketKind.CheckpointRequest:
                    shape = packet is LifecycleRecoveryClaimBody checkpoint && IsCheckpointRequest(checkpoint, maximumAuthorityRecordBytes); break;
                case LifecycleRecoveryWirePacketKind.CreateClaimAck:
                case LifecycleRecoveryWirePacketKind.TakeoverClaimAck:
                case LifecycleRecoveryWirePacketKind.CheckpointAck:
                case LifecycleRecoveryWirePacketKind.LocatedClaimAck:
                case LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck:
                    shape = packet is LifecycleRecoveryClaimAckBody ack && IsClaimAck(ack, kind); break;
                case LifecycleRecoveryWirePacketKind.RecoveryCloseBegin:
                case LifecycleRecoveryWirePacketKind.LifecycleResultAck:
                    shape = packet is LifecycleRecoveryLifecycleCommandBody command && IsLifecycleCommand(command, kind); break;
                case LifecycleRecoveryWirePacketKind.RecoveredGatherResult:
                    shape = packet is LifecycleRecoveryRecoveredGatherResultBody gather && IsLifecycleCommand(gather, kind) && IsRecoveredGatherResult(gather); break;
                case LifecycleRecoveryWirePacketKind.RecoveredEventOffer:
                    shape = packet is LifecycleRecoveryRecoveredEventOfferBody eventOffer && IsRecoveredEventOffer(eventOffer, maximumAuthorityRecordBytes); break;
                case LifecycleRecoveryWirePacketKind.RecoveredEventAck:
                    shape = packet is LifecycleRecoveryRecoveredEventAckBody eventAck && IsRecoveredEventAck(eventAck); break;
                default:
                    return false;
            }
            return shape && TryCalculateSerializedBytes(packet, kind, out int bytes) &&
                IsWithinSerializedLimit(kind, maximumAuthorityRecordBytes, bytes);
        }

        public static bool TryValidateSerialized(LifecycleRecoveryWireBody packet, LifecycleRecoveryWirePacketKind kind,
            int maximumAuthorityRecordBytes, int serializedBytes) => TryValidate(packet, kind, maximumAuthorityRecordBytes) &&
            TryCalculateSerializedBytes(packet, kind, out int calculated) && serializedBytes == calculated;

        private static bool IsBootstrapHello(LifecycleRecoveryPreparedEvidenceBody packet, int maximumAuthorityRecordBytes) =>
            packet != null && packet.OwnerBindingRevision == 0 && IsPrepared(packet, maximumAuthorityRecordBytes);

        private static bool IsOwnerBindingReply(LifecycleRecoveryOwnerReplyBody packet, int maximumAuthorityRecordBytes)
        {
            if (packet == null || packet.ProtocolVersion != ProtocolVersion || !Common(packet) ||
                !EvidenceEcho(packet) || !Owner(packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                    packet.ZoneRegistrationReference, packet.ZoneConnectionAttempt, packet.GatewayHostGeneration) ||
                !LowerSha256(packet.RequestSha256)) return false;
            if (packet.BindingKind == (int)LifecycleRecoveryOwnerBindingKind.InitialHello)
                return packet.OwnerBindingRevision == 1 && EmptyConsumer(packet) && string.IsNullOrEmpty(packet.RecoveryId);
            if (packet.BindingKind == (int)LifecycleRecoveryOwnerBindingKind.PreClaimRebind)
                return packet.OwnerBindingRevision > 1 && CanonicalGuid(packet.RecoveryId) && ValidConsumer(packet);
            if (packet.BindingKind == (int)LifecycleRecoveryOwnerBindingKind.RecoveryCompleted)
                return packet.OwnerBindingRevision > 0 && CanonicalGuid(packet.RecoveryId) && EmptyConsumer(packet);
            return packet.BindingKind == (int)LifecycleRecoveryOwnerBindingKind.ClaimedSameOwnerRebind &&
                packet.OwnerBindingRevision > 0 && CanonicalGuid(packet.RecoveryId) && EmptyConsumer(packet);
        }

        private static bool IsRecoveryOffer(LifecycleRecoveryBoundEvidenceBody packet, int maximumAuthorityRecordBytes) =>
            IsBound(packet, maximumAuthorityRecordBytes);

        private static bool IsClaimRecoveryOffer(LifecycleRecoveryClaimBody packet, int maximumAuthorityRecordBytes) =>
            IsBound(packet, maximumAuthorityRecordBytes) && Claim(packet) && SameOwner(packet) &&
            packet.ClaimSidecarGeneration == packet.CurrentAuthorityGeneration &&
            packet.ClaimSidecarSha256 == packet.CurrentAuthoritySha256;

        private static bool IsCheckpointRequest(LifecycleRecoveryClaimBody packet,
            int maximumAuthorityRecordBytes) =>
            IsBound(packet, maximumAuthorityRecordBytes) && Claim(packet) && packet.HasPreviousAuthority &&
            SameOwner(packet) &&
            packet.ClaimSidecarGeneration == packet.PreviousAuthorityGeneration &&
            packet.ClaimSidecarSha256 == packet.PreviousAuthoritySha256;

        private static bool IsClaimAck(LifecycleRecoveryClaimAckBody packet, LifecycleRecoveryWirePacketKind kind)
        {
            if (packet == null || !Common(packet) || packet.OwnerBindingRevision <= 0 ||
                !LowerSha256(packet.RequestSha256) || !Owner(packet.GatewayInstanceId,
                    packet.RoutingOwnerFencingToken, packet.ZoneRegistrationReference,
                    packet.ZoneConnectionAttempt, packet.GatewayHostGeneration) || !Lease(packet) ||
                packet.CurrentAuthorityGeneration <= 0 || !LowerSha256(packet.CurrentAuthoritySha256) ||
                !Claim(packet)) return false;
            if (packet.ClaimSidecarGeneration != packet.CurrentAuthorityGeneration ||
                packet.ClaimSidecarSha256 != packet.CurrentAuthoritySha256 ||
                packet.ClaimUserId != packet.RecoveryLeaseUserId ||
                packet.ClaimGatewayInstanceId != packet.GatewayInstanceId ||
                packet.ClaimRoutingOwnerFencingToken != packet.RoutingOwnerFencingToken) return false;
            if (kind == LifecycleRecoveryWirePacketKind.CreateClaimAck)
                return packet.RequestOwnerBindingRevision == packet.OwnerBindingRevision && EmptyPreviousClaim(packet) &&
                    packet.ClaimRecoveryEpoch == 1 && packet.ClaimVersion == 1;
            if (kind == LifecycleRecoveryWirePacketKind.LocatedClaimAck)
                return packet.RequestOwnerBindingRevision > 0 && EmptyPreviousClaim(packet) &&
                    (packet.OwnerBindingRevision == packet.RequestOwnerBindingRevision ||
                     packet.RequestOwnerBindingRevision != long.MaxValue &&
                     packet.OwnerBindingRevision == packet.RequestOwnerBindingRevision + 1);
            if (packet.RequestOwnerBindingRevision <= 0 || packet.PreviousRecoveryEpoch <= 0 ||
                packet.PreviousClaimVersion <= 0 || packet.PreviousSidecarGeneration <= 0 ||
                !LowerSha256(packet.PreviousSidecarSha256)) return false;
            if (kind == LifecycleRecoveryWirePacketKind.TakeoverClaimAck)
                return packet.RequestOwnerBindingRevision != long.MaxValue &&
                    packet.OwnerBindingRevision == packet.RequestOwnerBindingRevision + 1 &&
                    packet.PreviousRecoveryEpoch != long.MaxValue &&
                    packet.ClaimRecoveryEpoch == packet.PreviousRecoveryEpoch + 1 &&
                    packet.PreviousClaimVersion != long.MaxValue && packet.ClaimVersion == packet.PreviousClaimVersion + 1 &&
                    packet.CurrentAuthorityGeneration >= packet.PreviousSidecarGeneration &&
                    (packet.CurrentAuthorityGeneration != packet.PreviousSidecarGeneration ||
                     packet.CurrentAuthoritySha256 == packet.PreviousSidecarSha256);
            if (kind == LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck)
                return packet.RequestOwnerBindingRevision != long.MaxValue &&
                    packet.OwnerBindingRevision == packet.RequestOwnerBindingRevision + 1 &&
                    packet.ClaimRecoveryEpoch > packet.PreviousRecoveryEpoch &&
                    packet.ClaimVersion > packet.PreviousClaimVersion &&
                    (packet.ClaimRecoveryEpoch != packet.PreviousRecoveryEpoch + 1 ||
                     packet.ClaimVersion != packet.PreviousClaimVersion + 1) &&
                    packet.CurrentAuthorityGeneration >= packet.PreviousSidecarGeneration &&
                    (packet.CurrentAuthorityGeneration != packet.PreviousSidecarGeneration ||
                     packet.CurrentAuthoritySha256 == packet.PreviousSidecarSha256);
            return kind == LifecycleRecoveryWirePacketKind.CheckpointAck &&
                packet.OwnerBindingRevision == packet.RequestOwnerBindingRevision &&
                packet.ClaimRecoveryEpoch == packet.PreviousRecoveryEpoch &&
                packet.PreviousClaimVersion != long.MaxValue && packet.ClaimVersion == packet.PreviousClaimVersion + 1 &&
                packet.CurrentAuthorityGeneration > packet.PreviousSidecarGeneration;
        }

        public const string ActiveClassification = "Active";
        public const string RecordedCloseClassification = "RecordedClose";
        public const string RecordedSwitchClassification = "RecordedSwitchHistorical";
        public const string RecordedPreparedCancelClassification = "RecordedPreparedCancel";
        public const string CompletedClassification = "Completed";
        public const string RecoveredGatherClassification = "RecoveredGather";
        public const string RecordedGatherVerdict = "Recorded";
        public const string NotRecordedGatherVerdict = "NotRecorded";

        private static bool IsRecoveredGatherResult(LifecycleRecoveryRecoveredGatherResultBody packet) =>
            CanonicalGuid(packet.PermitId) && packet.CommandEpoch > 0 && packet.Sequence > 0 && packet.Sequence != long.MaxValue &&
            UpperSha256(packet.CommandInputHash) &&
            (packet.SourceState == RecordedGatherVerdict ? Text(packet.RecordedOutcome, MaximumTextUtf8Bytes)
                : packet.SourceState == NotRecordedGatherVerdict && string.IsNullOrEmpty(packet.RecordedOutcome));

        /// <summary>A Gateway packet that echoes the Zone's current claim, registration, lease and record without a new claim version.</summary>
        private static bool IsCurrentClaimEcho(LifecycleRecoveryClaimAckBody packet) =>
            packet != null && Common(packet) && packet.OwnerBindingRevision > 0 &&
            packet.RequestOwnerBindingRevision == packet.OwnerBindingRevision &&
            LowerSha256(packet.RequestSha256) && Owner(packet.GatewayInstanceId,
                packet.RoutingOwnerFencingToken, packet.ZoneRegistrationReference,
                packet.ZoneConnectionAttempt, packet.GatewayHostGeneration) && Lease(packet) &&
            packet.CurrentAuthorityGeneration > 0 && LowerSha256(packet.CurrentAuthoritySha256) &&
            Claim(packet) && EmptyPreviousClaim(packet) &&
            packet.ClaimSidecarGeneration == packet.CurrentAuthorityGeneration &&
            packet.ClaimSidecarSha256 == packet.CurrentAuthoritySha256 &&
            packet.ClaimUserId == packet.RecoveryLeaseUserId &&
            packet.ClaimGatewayInstanceId == packet.GatewayInstanceId &&
            packet.ClaimRoutingOwnerFencingToken == packet.RoutingOwnerFencingToken;

        private static bool IsRecoveredEventOffer(LifecycleRecoveryRecoveredEventOfferBody packet, int maximumAuthorityRecordBytes) =>
            IsClaimRecoveryOffer(packet, maximumAuthorityRecordBytes) && CanonicalGuid(packet.EventId) &&
            packet.OutboxLastAcknowledgedSequence >= 0 &&
            packet.EventSequence > packet.OutboxLastAcknowledgedSequence &&
            packet.EventSequence <= packet.OutboxLastIssuedSequence &&
            packet.SavedEventBytes != null && packet.SavedEventBytes.Length >= 1 && packet.SavedEventBytes.Length <= MaximumSavedEventBytes;

        private static bool IsRecoveredEventAck(LifecycleRecoveryRecoveredEventAckBody packet) =>
            IsCurrentClaimEcho(packet) && CanonicalGuid(packet.EventId) && packet.EventSequence > 0 &&
            Text(packet.EventKind, MaximumTextUtf8Bytes) && LowerSha256(packet.SavedBytesSha256) &&
            Text(packet.Outcome, MaximumTextUtf8Bytes);

        private static bool IsLifecycleCommand(LifecycleRecoveryLifecycleCommandBody packet, LifecycleRecoveryWirePacketKind kind)
        {
            if (!IsCurrentClaimEcho(packet) ||
                !Text(packet.Classification, MaximumTextUtf8Bytes) ||
                !(packet.SourceState == null || packet.SourceState.Length == 0 || Text(packet.SourceState, MaximumTextUtf8Bytes)) ||
                packet.SourceFinalSequence < -1) return false;
            if (kind == LifecycleRecoveryWirePacketKind.RecoveryCloseBegin)
                return packet.Classification == ActiveClassification && CanonicalGuid(packet.RetirementId);
            if (kind == LifecycleRecoveryWirePacketKind.RecoveredGatherResult)
                return packet.Classification == RecoveredGatherClassification && string.IsNullOrEmpty(packet.RetirementId) &&
                    packet.SourceFinalSequence == -1;
            return packet.Classification is RecordedCloseClassification or RecordedSwitchClassification or
                    RecordedPreparedCancelClassification or CompletedClassification &&
                (string.IsNullOrEmpty(packet.RetirementId) || CanonicalGuid(packet.RetirementId));
        }

        public static bool CanonicalBase64(string value, int maximumDecodedBytes)
        {
            if (maximumDecodedBytes <= 0 || string.IsNullOrEmpty(value) || (value.Length & 3) != 0) return false;
            int padding = value.EndsWith("==", StringComparison.Ordinal) ? 2 :
                value.EndsWith("=", StringComparison.Ordinal) ? 1 : 0;
            int decoded;
            try { decoded = checked(value.Length / 4 * 3 - padding); }
            catch (OverflowException) { return false; }
            if (decoded < 1 || decoded > maximumDecodedBytes) return false;
            for (int i = 0; i < value.Length - padding; i++)
            {
                char c = value[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || c == '+' || c == '/')) return false;
            }
            for (int i = value.Length - padding; i < value.Length; i++) if (value[i] != '=') return false;
            if (padding == 2 && (Base64Value(value[value.Length - 3]) & 15) != 0) return false;
            if (padding == 1 && (Base64Value(value[value.Length - 2]) & 3) != 0) return false;
            return true;
        }

        public static int MaximumAuthorityBase64Characters(int maximumAuthorityRecordBytes)
        {
            if (maximumAuthorityRecordBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumAuthorityRecordBytes));
            return checked(((maximumAuthorityRecordBytes + 2) / 3) * 4);
        }

        public static int MaximumSerializedBytes(LifecycleRecoveryWirePacketKind kind,
            int maximumAuthorityRecordBytes)
        {
            int record = MaximumAuthorityBase64Characters(maximumAuthorityRecordBytes);
            checked
            {
                int wire = 8;
                int common = 4 + StringBytes(36) + 8 + 8;
                int lease = StringBytes(32) + StringBytes(32) + StringBytes(36) + 8 +
                    StringBytes(MaximumTextUtf8Bytes) + 8 + StringBytes(36) + StringBytes(8) + 8 + 8;
                int outbox = StringBytes(36) + 8 + StringBytes(MaximumTextUtf8Bytes) + 8 +
                    StringBytes(36) + 4 + 8 + 8 + 8;
                int echo = StringBytes(OriginalAuthorityKeyCharacters) + StringBytes(64) + StringBytes(36) +
                    StringBytes(MaximumTextUtf8Bytes) + 8 + lease + 8 + StringBytes(64) + 1 + 8 +
                    StringBytes(64) + outbox;
                int prepared = echo + StringBytes(record) + StringBytes(record);
                int owner = StringBytes(MaximumGatewaySerializedUtf8Bytes) + 8 + StringBytes(36) + 8 + 8;
                int consumer = 8 + StringBytes(36) + 8 + StringBytes(36) +
                    StringBytes(MaximumGatewaySerializedUtf8Bytes) + 8;
                int claim = StringBytes(MaximumTextUtf8Bytes) + StringBytes(36) +
                    StringBytes(OriginalAuthorityKeyCharacters) + StringBytes(64) +
                    StringBytes(MaximumGatewaySerializedUtf8Bytes) + 4 * 8 + StringBytes(64) +
                    5 * StringBytes(MaximumTextUtf8Bytes) + StringBytes(36) + StringBytes(43);
                int ack = StringBytes(64) + 4 * 8 + owner + lease + 8 + StringBytes(64) + claim;
                switch (kind)
                {
                    case LifecycleRecoveryWirePacketKind.BootstrapHello:
                        return wire + common + prepared;
                    case LifecycleRecoveryWirePacketKind.OwnerBindingReply:
                        return wire + common + echo + 4 + StringBytes(64) + StringBytes(36) + 1 + consumer + owner;
                    case LifecycleRecoveryWirePacketKind.RecoveryOffer:
                        return wire + common + prepared + StringBytes(36) + owner;
                    case LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer:
                    case LifecycleRecoveryWirePacketKind.CheckpointRequest:
                        return wire + common + prepared + StringBytes(36) + owner + claim;
                    case LifecycleRecoveryWirePacketKind.CreateClaimAck:
                    case LifecycleRecoveryWirePacketKind.LocatedClaimAck:
                        return wire + common + ack + StringBytes(0);
                    case LifecycleRecoveryWirePacketKind.TakeoverClaimAck:
                    case LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck:
                    case LifecycleRecoveryWirePacketKind.CheckpointAck:
                        return wire + common + ack + StringBytes(64);
                    case LifecycleRecoveryWirePacketKind.RecoveryCloseBegin:
                        // The classification of a Close begin is the fixed Active token.
                        return wire + common + ack + StringBytes(0) + StringBytes(ActiveClassification.Length) + StringBytes(36) +
                            StringBytes(MaximumTextUtf8Bytes) + 8;
                    case LifecycleRecoveryWirePacketKind.LifecycleResultAck:
                        // Classifications are an enumerated set; the longest recorded result bounds the field.
                        return wire + common + ack + StringBytes(0) + StringBytes(RecordedSwitchClassification.Length) + StringBytes(36) +
                            StringBytes(MaximumTextUtf8Bytes) + 8;
                    case LifecycleRecoveryWirePacketKind.RecoveredEventOffer:
                        return wire + common + prepared + StringBytes(36) + owner + claim + StringBytes(36) + 8 +
                            2 + MaximumSavedEventBytes;
                    case LifecycleRecoveryWirePacketKind.RecoveredGatherResult:
                        // A Recorded verdict carries the outcome text; NotRecorded carries none, so Recorded bounds the shape.
                        return wire + common + ack + StringBytes(0) + StringBytes(RecoveredGatherClassification.Length) + StringBytes(0) +
                            StringBytes(RecordedGatherVerdict.Length) + 8 + StringBytes(36) + 8 + 8 + StringBytes(64) + StringBytes(MaximumTextUtf8Bytes);
                    case LifecycleRecoveryWirePacketKind.RecoveredEventAck:
                        return wire + common + ack + StringBytes(0) + StringBytes(36) + 8 + StringBytes(MaximumTextUtf8Bytes) +
                            StringBytes(64) + 1 + StringBytes(MaximumTextUtf8Bytes);
                    default:
                        throw new ArgumentOutOfRangeException(nameof(kind));
                }
            }
        }

        public static bool IsWithinSerializedLimit(LifecycleRecoveryWirePacketKind kind,
            int maximumAuthorityRecordBytes, int serializedBytes) => serializedBytes > 0 &&
            serializedBytes <= MaximumSerializedBytes(kind, maximumAuthorityRecordBytes);

        private static bool TryCalculateSerializedBytes(LifecycleRecoveryWireBody packet,
            LifecycleRecoveryWirePacketKind kind, out int bytes)
        {
            bytes = 0;
            try
            {
                int common = 8 + 4 + StringBytes(packet.BootstrapAttemptId) + 8 + 8;
                if (packet is LifecycleRecoveryEvidenceEchoBody echo)
                {
                    int evidence = EvidenceEchoBytes(echo);
                    if (kind == LifecycleRecoveryWirePacketKind.BootstrapHello)
                        bytes = common + evidence + StringBytes(((LifecycleRecoveryPreparedEvidenceBody)packet).CurrentAuthorityBase64) +
                            StringBytes(((LifecycleRecoveryPreparedEvidenceBody)packet).PreviousAuthorityBase64);
                    else if (kind == LifecycleRecoveryWirePacketKind.OwnerBindingReply)
                    {
                        LifecycleRecoveryOwnerReplyBody reply = (LifecycleRecoveryOwnerReplyBody)packet;
                        bytes = common + evidence + 4 + StringBytes(reply.RequestSha256) + StringBytes(reply.RecoveryId) + 1 +
                            8 + StringBytes(reply.CurrentConsumerAuthSessionId) + 8 + StringBytes(reply.CurrentConsumerClaimId) +
                            StringBytes(reply.CurrentConsumerGatewayInstanceId) + 8 + OwnerBytes(reply.GatewayInstanceId,
                                reply.ZoneRegistrationReference);
                    }
                    else
                    {
                        LifecycleRecoveryBoundEvidenceBody bound = (LifecycleRecoveryBoundEvidenceBody)packet;
                        bytes = common + evidence + StringBytes(bound.CurrentAuthorityBase64) +
                            StringBytes(bound.PreviousAuthorityBase64) + StringBytes(bound.RecoveryId) +
                            OwnerBytes(bound.GatewayInstanceId, bound.ZoneRegistrationReference);
                        if (packet is LifecycleRecoveryClaimBody claim) bytes += ClaimBytes(claim);
                        if (packet is LifecycleRecoveryRecoveredEventOfferBody eventOffer)
                            bytes += StringBytes(eventOffer.EventId) + 8 + 2 + (eventOffer.SavedEventBytes ?? throw new EncoderFallbackException()).Length;
                    }
                }
                else
                {
                    LifecycleRecoveryClaimAckBody ack = (LifecycleRecoveryClaimAckBody)packet;
                    bytes = common + StringBytes(ack.RequestSha256) + 4 * 8 + StringBytes(ack.PreviousSidecarSha256) + OwnerBytes(ack.GatewayInstanceId,
                        ack.ZoneRegistrationReference) + LeaseBytes(ack.RecoveryLeaseHolderId,
                        ack.RecoveryLeaseRequestId, ack.RecoveryLeaseZoneId, ack.RecoveryLeaseUserId,
                        ack.RecoveryLeasePlacementId, ack.RecoveryLeaseMode) + 8 + StringBytes(ack.CurrentAuthoritySha256) +
                        ClaimBytes(ack);
                    if (packet is LifecycleRecoveryLifecycleCommandBody command)
                        bytes += StringBytes(command.Classification) + StringBytes(command.RetirementId) +
                            StringBytes(command.SourceState) + 8;
                    if (packet is LifecycleRecoveryRecoveredGatherResultBody gather)
                        bytes += StringBytes(gather.PermitId) + 8 + 8 + StringBytes(gather.CommandInputHash) + StringBytes(gather.RecordedOutcome);
                    if (packet is LifecycleRecoveryRecoveredEventAckBody eventAck)
                        bytes += StringBytes(eventAck.EventId) + 8 + StringBytes(eventAck.EventKind) +
                            StringBytes(eventAck.SavedBytesSha256) + 1 + StringBytes(eventAck.Outcome);
                }
                return bytes > 0;
            }
            catch (Exception e) when (e is OverflowException || e is EncoderFallbackException)
            {
                bytes = 0; return false;
            }
        }

        private static int EvidenceEchoBytes(LifecycleRecoveryEvidenceEchoBody p) => checked(
            StringBytes(p.OriginalAuthorityKey) + StringBytes(p.OriginalAuthoritySha256) + StringBytes(p.ZoneId) +
            StringBytes(p.ZoneName) + 8 + LeaseBytes(p.RecoveryLeaseHolderId, p.RecoveryLeaseRequestId,
                p.RecoveryLeaseZoneId, p.RecoveryLeaseUserId, p.RecoveryLeasePlacementId, p.RecoveryLeaseMode) +
            8 + StringBytes(p.CurrentAuthoritySha256) + 1 + 8 + StringBytes(p.PreviousAuthoritySha256) +
            StringBytes(p.OutboxZoneId) + 8 + StringBytes(p.OutboxUserId) + 8 + StringBytes(p.OutboxPlacementId) +
            4 + 8 + 8 + 8);

        private static int LeaseBytes(string holder, string request, string zone, string user,
            string placement, string mode) => checked(StringBytes(holder) + StringBytes(request) + StringBytes(zone) +
            8 + StringBytes(user) + 8 + StringBytes(placement) + StringBytes(mode) + 8 + 8);

        private static int OwnerBytes(string gateway, string registration) => checked(
            StringBytes(gateway) + 8 + StringBytes(registration) + 8 + 8);

        private static int ClaimBytes(LifecycleRecoveryClaimBody p) => ClaimBytes(p.ClaimUserId, p.ClaimRecoveryId,
            p.ClaimOriginalAuthorityKey, p.ClaimOriginalAuthoritySha256, p.ClaimGatewayInstanceId,
            p.ClaimSidecarSha256, p.ClaimMainPhase, p.ClaimPermitPhase, p.ClaimRecoveryRole,
            p.ClaimOperationIntent, p.ClaimRecoveryAction, p.ClaimCorrelationId, p.ClaimAuthority);

        private static int ClaimBytes(LifecycleRecoveryClaimAckBody p) => ClaimBytes(p.ClaimUserId, p.ClaimRecoveryId,
            p.ClaimOriginalAuthorityKey, p.ClaimOriginalAuthoritySha256, p.ClaimGatewayInstanceId,
            p.ClaimSidecarSha256, p.ClaimMainPhase, p.ClaimPermitPhase, p.ClaimRecoveryRole,
            p.ClaimOperationIntent, p.ClaimRecoveryAction, p.ClaimCorrelationId, p.ClaimAuthority);

        private static int ClaimBytes(string user, string recoveryId, string key, string originalHash,
            string gateway, string sidecarHash, string main, string permit, string role, string intent,
            string action, string correlation, string authority) => checked(StringBytes(user) +
            StringBytes(recoveryId) + StringBytes(key) + StringBytes(originalHash) + StringBytes(gateway) +
            4 * 8 + StringBytes(sidecarHash) + StringBytes(main) + StringBytes(permit) + StringBytes(role) +
            StringBytes(intent) + StringBytes(action) + StringBytes(correlation) + StringBytes(authority));

        private static bool IsPrepared(LifecycleRecoveryPreparedEvidenceBody packet, int maximumAuthorityRecordBytes) =>
            Common(packet) && EvidenceEcho(packet) && CanonicalBase64(packet.CurrentAuthorityBase64, maximumAuthorityRecordBytes) &&
            (!packet.HasPreviousAuthority && string.IsNullOrEmpty(packet.PreviousAuthorityBase64) ||
             packet.HasPreviousAuthority && CanonicalBase64(packet.PreviousAuthorityBase64, maximumAuthorityRecordBytes));

        private static bool IsBound(LifecycleRecoveryBoundEvidenceBody packet, int maximumAuthorityRecordBytes) =>
            packet != null && packet.OwnerBindingRevision > 0 && IsPrepared(packet, maximumAuthorityRecordBytes) &&
            CanonicalGuid(packet.RecoveryId) && Owner(packet.GatewayInstanceId, packet.RoutingOwnerFencingToken,
                packet.ZoneRegistrationReference, packet.ZoneConnectionAttempt, packet.GatewayHostGeneration);

        private static bool Common(LifecycleRecoveryWireBody packet) => packet != null &&
            packet.ProtocolVersion == ProtocolVersion && CanonicalGuid(packet.BootstrapAttemptId) &&
            packet.ProofRevision > 0 && packet.OwnerBindingRevision >= 0;

        private static bool EvidenceEcho(LifecycleRecoveryEvidenceEchoBody packet)
        {
            if (!OriginalKey(packet.OriginalAuthorityKey) || !LowerSha256(packet.OriginalAuthoritySha256) ||
                !CanonicalZoneManagerId(packet.ZoneId) || !Text(packet.ZoneName, MaximumTextUtf8Bytes) || packet.ZoneGeneration <= 0 ||
                !Lease(packet) || packet.RecoveryLeaseZoneId != packet.ZoneId ||
                packet.RecoveryLeaseRuntimeGeneration != packet.ZoneGeneration ||
                packet.CurrentAuthorityGeneration <= 0 || !LowerSha256(packet.CurrentAuthoritySha256) ||
                !Outbox(packet)) return false;
            if (packet.OutboxZoneId != packet.RecoveryLeaseZoneId ||
                packet.OutboxRuntimeGeneration != packet.RecoveryLeaseRuntimeGeneration ||
                packet.OutboxUserId != packet.RecoveryLeaseUserId ||
                packet.OutboxSessionEpoch != packet.RecoveryLeaseSessionEpoch ||
                packet.OutboxPlacementId != packet.RecoveryLeasePlacementId) return false;
            if (!packet.HasPreviousAuthority)
                return packet.PreviousAuthorityGeneration == 0 && string.IsNullOrEmpty(packet.PreviousAuthoritySha256);
            return packet.PreviousAuthorityGeneration > 0 &&
                packet.PreviousAuthorityGeneration < packet.CurrentAuthorityGeneration &&
                LowerSha256(packet.PreviousAuthoritySha256);
        }

        private static bool Lease(LifecycleRecoveryEvidenceEchoBody packet) => Lease(packet.RecoveryLeaseHolderId,
            packet.RecoveryLeaseRequestId, packet.RecoveryLeaseZoneId, packet.RecoveryLeaseRuntimeGeneration,
            packet.RecoveryLeaseUserId, packet.RecoveryLeaseSessionEpoch, packet.RecoveryLeasePlacementId,
            packet.RecoveryLeaseMode, packet.RecoveryLeaseFencingToken, packet.RecoveryLeaseExpiresUnixMilliseconds);

        private static bool Lease(LifecycleRecoveryClaimAckBody packet) => Lease(packet.RecoveryLeaseHolderId,
            packet.RecoveryLeaseRequestId, packet.RecoveryLeaseZoneId, packet.RecoveryLeaseRuntimeGeneration,
            packet.RecoveryLeaseUserId, packet.RecoveryLeaseSessionEpoch, packet.RecoveryLeasePlacementId,
            packet.RecoveryLeaseMode, packet.RecoveryLeaseFencingToken, packet.RecoveryLeaseExpiresUnixMilliseconds);

        private static bool Lease(string holder, string request, string zone, long generation, string user,
            long sessionEpoch, string placement, string mode, long fence, long expiry) =>
            CanonicalN(holder) && CanonicalN(request) && CanonicalZoneManagerId(zone) && generation > 0 &&
            Text(user, MaximumTextUtf8Bytes) && sessionEpoch > 0 && CanonicalGuid(placement) &&
            mode == "Recovery" && fence > 0 && expiry > 0;

        private static bool Outbox(LifecycleRecoveryEvidenceEchoBody packet)
        {
            if (!CanonicalZoneManagerId(packet.OutboxZoneId) || packet.OutboxRuntimeGeneration <= 0 ||
                !Text(packet.OutboxUserId, MaximumTextUtf8Bytes) || packet.OutboxSessionEpoch <= 0 ||
                !CanonicalGuid(packet.OutboxPlacementId) || packet.OutboxLastIssuedSequence < 0 ||
                packet.OutboxLastAcknowledgedSequence < 0 ||
                packet.OutboxLastAcknowledgedSequence > packet.OutboxLastIssuedSequence) return false;
            if (packet.OutboxSealState == 1)
                return packet.OutboxLastIssuedSequence == 0 && packet.OutboxLastAcknowledgedSequence == 0 && packet.OutboxFinalSequence == -1;
            if (packet.OutboxSealState == 2) return packet.OutboxFinalSequence == -1;
            return packet.OutboxSealState == 3 && packet.OutboxFinalSequence == packet.OutboxLastIssuedSequence;
        }

        private static bool Claim(LifecycleRecoveryClaimBody packet) => Claim(packet.ClaimUserId,
            packet.ClaimRecoveryId, packet.ClaimOriginalAuthorityKey, packet.ClaimOriginalAuthoritySha256,
            packet.ClaimGatewayInstanceId, packet.ClaimRoutingOwnerFencingToken, packet.ClaimRecoveryEpoch,
            packet.ClaimVersion, packet.ClaimSidecarGeneration, packet.ClaimSidecarSha256, packet.ClaimMainPhase,
            packet.ClaimPermitPhase, packet.ClaimRecoveryRole, packet.ClaimOperationIntent,
            packet.ClaimRecoveryAction, packet.ClaimCorrelationId, packet.ClaimAuthority) &&
            packet.ClaimRecoveryId == packet.RecoveryId && packet.ClaimUserId == packet.RecoveryLeaseUserId &&
            packet.ClaimOriginalAuthorityKey == packet.OriginalAuthorityKey &&
            packet.ClaimOriginalAuthoritySha256 == packet.OriginalAuthoritySha256;

        private static bool SameOwner(LifecycleRecoveryClaimBody packet) =>
            packet.ClaimGatewayInstanceId == packet.GatewayInstanceId &&
            packet.ClaimRoutingOwnerFencingToken == packet.RoutingOwnerFencingToken;

        private static bool Claim(LifecycleRecoveryClaimAckBody packet) => Claim(packet.ClaimUserId,
            packet.ClaimRecoveryId, packet.ClaimOriginalAuthorityKey, packet.ClaimOriginalAuthoritySha256,
            packet.ClaimGatewayInstanceId, packet.ClaimRoutingOwnerFencingToken, packet.ClaimRecoveryEpoch,
            packet.ClaimVersion, packet.ClaimSidecarGeneration, packet.ClaimSidecarSha256, packet.ClaimMainPhase,
            packet.ClaimPermitPhase, packet.ClaimRecoveryRole, packet.ClaimOperationIntent,
            packet.ClaimRecoveryAction, packet.ClaimCorrelationId, packet.ClaimAuthority);

        private static bool Claim(string user, string recoveryId, string key, string originalHash,
            string gateway, long ownerFence, long recoveryEpoch, long claimVersion, long sidecarGeneration,
            string sidecarHash, string mainPhase, string permitPhase, string role, string intent,
            string action, string correlationId, string authority) =>
            Text(user, MaximumTextUtf8Bytes) && CanonicalGuid(recoveryId) && OriginalKey(key) &&
            LowerSha256(originalHash) && Gateway(gateway) && ownerFence > 0 && recoveryEpoch > 0 &&
            claimVersion > 0 && sidecarGeneration > 0 && LowerSha256(sidecarHash) &&
            Text(mainPhase, MaximumTextUtf8Bytes) && Text(permitPhase, MaximumTextUtf8Bytes) &&
            Text(role, MaximumTextUtf8Bytes) && Text(intent, MaximumTextUtf8Bytes) &&
            Text(action, MaximumTextUtf8Bytes) && correlationId != null &&
            (correlationId.Length == 0 || CanonicalGuid(correlationId)) && Base64Url43(authority);

        private static bool Owner(string gateway, long fence, string registration, long attempt, long hostGeneration) =>
            Gateway(gateway) && fence > 0 && CanonicalGuid(registration) && attempt > 0 && hostGeneration > 0;

        private static bool ValidConsumer(LifecycleRecoveryOwnerReplyBody packet) => packet.HasCurrentOrdinaryConsumer &&
            packet.CurrentConsumerSessionEpoch > 0 && CanonicalGuid(packet.CurrentConsumerAuthSessionId) &&
            packet.CurrentConsumerEpoch > 0 && CanonicalGuid(packet.CurrentConsumerClaimId) &&
            Gateway(packet.CurrentConsumerGatewayInstanceId) && packet.CurrentConsumerRoutingOwnerFencingToken > 0;

        private static bool EmptyConsumer(LifecycleRecoveryOwnerReplyBody packet) => !packet.HasCurrentOrdinaryConsumer &&
            packet.CurrentConsumerSessionEpoch == 0 && string.IsNullOrEmpty(packet.CurrentConsumerAuthSessionId) &&
            packet.CurrentConsumerEpoch == 0 && string.IsNullOrEmpty(packet.CurrentConsumerClaimId) &&
            string.IsNullOrEmpty(packet.CurrentConsumerGatewayInstanceId) && packet.CurrentConsumerRoutingOwnerFencingToken == 0;

        private static bool EmptyPreviousClaim(LifecycleRecoveryClaimAckBody packet) =>
            packet.PreviousRecoveryEpoch == 0 && packet.PreviousClaimVersion == 0 &&
            packet.PreviousSidecarGeneration == 0 && string.IsNullOrEmpty(packet.PreviousSidecarSha256);

        private static bool Gateway(string value) => value != null && value.Length <= MaximumGatewayInstanceCharacters &&
            Text(value, MaximumGatewayInstanceUtf8Bytes);

        private static bool OriginalKey(string value) => value != null && value.Length == OriginalAuthorityKeyCharacters &&
            value.StartsWith("lifecycle-recovery-original-v1:", StringComparison.Ordinal) &&
            LowerSha256(value.Substring(value.Length - 64));

        private static bool Text(string value, int maximumUtf8Bytes)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > maximumUtf8Bytes) return false;
            try { return new UTF8Encoding(false, true).GetByteCount(value) <= maximumUtf8Bytes; }
            catch (EncoderFallbackException) { return false; }
        }

        private static bool CanonicalGuid(string value)
        {
            Guid parsed;
            return value != null && Guid.TryParseExact(value, "D", out parsed) && parsed != Guid.Empty &&
                parsed.ToString("D") == value;
        }

        // ZoneManager が発番する zone id は "N" 形式。ZoneId/RecoveryLeaseZoneId/OutboxZoneId はいずれも
        // ZoneManager 由来の同じ zone id を運ぶフィールドなので D/N 両方を正準として受ける。他の GUID
        // （BootstrapAttemptId, RecoveryId, PlacementId 等）は D 固定のまま CanonicalGuid を使う。
        private static bool CanonicalZoneManagerId(string value) => CanonicalGuid(value) ||
            (value != null && Guid.TryParseExact(value, "N", out Guid parsed) && parsed != Guid.Empty && parsed.ToString("N") == value);

        private static bool CanonicalN(string value)
        {
            Guid parsed;
            return value != null && Guid.TryParseExact(value, "N", out parsed) && parsed != Guid.Empty &&
                parsed.ToString("N") == value;
        }

        private static bool UpperSha256(string value)
        {
            if (value == null || value.Length != 64) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'))) return false;
            }
            return true;
        }

        private static bool LowerSha256(string value)
        {
            if (value == null || value.Length != 64) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        private static bool Base64Url43(string value)
        {
            if (value == null || value.Length != 43) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || c == '-' || c == '_')) return false;
            }
            return true;
        }

        private static bool PacketTypeMatches(LifecycleRecoveryWireBody packet, LifecycleRecoveryWirePacketKind kind)
        {
            string expected;
            switch (kind)
            {
                case LifecycleRecoveryWirePacketKind.BootstrapHello: expected = "ZoneLifecycleRecoveryBootstrapHello2Packet"; break;
                case LifecycleRecoveryWirePacketKind.OwnerBindingReply: expected = "ZoneLifecycleRecoveryOwnerBindingReply2Packet"; break;
                case LifecycleRecoveryWirePacketKind.RecoveryOffer: expected = "ZoneLifecycleRecoveryOffer2Packet"; break;
                case LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer: expected = "ZoneLifecycleClaimRecoveryOffer2Packet"; break;
                case LifecycleRecoveryWirePacketKind.CreateClaimAck: expected = "ZoneLifecycleRecoveryCreateClaimAck2Packet"; break;
                case LifecycleRecoveryWirePacketKind.TakeoverClaimAck: expected = "ZoneLifecycleRecoveryTakeoverClaimAck2Packet"; break;
                case LifecycleRecoveryWirePacketKind.CheckpointRequest: expected = "ZoneLifecycleRecoveryCheckpointRequest2Packet"; break;
                case LifecycleRecoveryWirePacketKind.CheckpointAck: expected = "ZoneLifecycleRecoveryCheckpointAck2Packet"; break;
                case LifecycleRecoveryWirePacketKind.LocatedClaimAck: expected = "ZoneLifecycleRecoveryLocatedClaimAck2Packet"; break;
                case LifecycleRecoveryWirePacketKind.LocatedKnownClaimAck: expected = "ZoneLifecycleRecoveryLocatedKnownClaimAck2Packet"; break;
                case LifecycleRecoveryWirePacketKind.RecoveryCloseBegin: expected = "ZoneLifecycleRecoveryCloseBegin2Packet"; break;
                case LifecycleRecoveryWirePacketKind.LifecycleResultAck: expected = "ZoneLifecycleRecoveryLifecycleResultAck2Packet"; break;
                case LifecycleRecoveryWirePacketKind.RecoveredEventOffer: expected = "ZoneLifecycleRecoveredEventOffer2Packet"; break;
                case LifecycleRecoveryWirePacketKind.RecoveredEventAck: expected = "ZoneLifecycleRecoveredEventAck2Packet"; break;
                case LifecycleRecoveryWirePacketKind.RecoveredGatherResult: expected = "ZoneLifecycleRecoveredGatherResult2Packet"; break;
                default: return false;
            }
            return packet.GetType().Namespace == null && packet.GetType().Name == expected;
        }

        private static int Base64Value(char c)
        {
            if (c >= 'A' && c <= 'Z') return c - 'A';
            if (c >= 'a' && c <= 'z') return c - 'a' + 26;
            if (c >= '0' && c <= '9') return c - '0' + 52;
            return c == '+' ? 62 : 63;
        }

        private const int MaximumGatewaySerializedUtf8Bytes = MaximumGatewayInstanceCharacters * 3;
        private static int StringBytes(int maximumUtf8Bytes) => checked(2 + maximumUtf8Bytes);
        private static int StringBytes(string value) => checked(2 + new UTF8Encoding(false, true).GetByteCount(value));
    }

    /// <summary>Canonical digest for the four Zone-to-Gateway recovery requests.</summary>
    public static class LifecycleRecoveryWireRequestDigest
    {
        private const string Domain = "seamless-lifecycle-recovery-request-v1";
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public static bool TryCompute(LifecycleRecoveryWireBody packet, LifecycleRecoveryWirePacketKind kind,
            int maximumAuthorityRecordBytes, out string sha256)
        {
            sha256 = string.Empty;
            if (kind is not (LifecycleRecoveryWirePacketKind.BootstrapHello or
                    LifecycleRecoveryWirePacketKind.RecoveryOffer or
                    LifecycleRecoveryWirePacketKind.ClaimRecoveryOffer or
                    LifecycleRecoveryWirePacketKind.CheckpointRequest or
                    LifecycleRecoveryWirePacketKind.RecoveredEventOffer) ||
                !LifecycleRecoveryWireShape.TryValidate(packet, kind, maximumAuthorityRecordBytes)) return false;
            try
            {
                using MemoryStream stream = new MemoryStream();
                Text(stream, Domain); I32(stream, (int)kind); Common(stream, packet);
                LifecycleRecoveryEvidenceEchoBody evidence = (LifecycleRecoveryEvidenceEchoBody)packet;
                Evidence(stream, evidence);
                LifecycleRecoveryPreparedEvidenceBody prepared = (LifecycleRecoveryPreparedEvidenceBody)packet;
                Text(stream, prepared.CurrentAuthorityBase64); Text(stream, prepared.PreviousAuthorityBase64);
                if (packet is LifecycleRecoveryBoundEvidenceBody bound)
                {
                    Text(stream, bound.RecoveryId); Text(stream, bound.GatewayInstanceId);
                    I64(stream, bound.RoutingOwnerFencingToken); Text(stream, bound.ZoneRegistrationReference);
                    I64(stream, bound.ZoneConnectionAttempt); I64(stream, bound.GatewayHostGeneration);
                }
                if (packet is LifecycleRecoveryClaimBody claim) Claim(stream, claim);
                if (packet is LifecycleRecoveryRecoveredEventOfferBody eventOffer)
                {
                    Text(stream, eventOffer.EventId); I64(stream, eventOffer.EventSequence);
                    I32(stream, eventOffer.SavedEventBytes.Length); stream.Write(eventOffer.SavedEventBytes, 0, eventOffer.SavedEventBytes.Length);
                }
                using (SHA256 hash = SHA256.Create()) sha256 = LowerHex(hash.ComputeHash(stream.ToArray()));
                return true;
            }
            catch (Exception exception) when (exception is OverflowException or EncoderFallbackException)
            {
                sha256 = string.Empty; return false;
            }
        }

        private static void Common(Stream stream, LifecycleRecoveryWireBody value)
        { I32(stream, value.ProtocolVersion); Text(stream, value.BootstrapAttemptId); I64(stream, value.ProofRevision); I64(stream, value.OwnerBindingRevision); }

        private static void Evidence(Stream stream, LifecycleRecoveryEvidenceEchoBody value)
        {
            Text(stream, value.OriginalAuthorityKey); Text(stream, value.OriginalAuthoritySha256);
            Text(stream, value.ZoneId); Text(stream, value.ZoneName); I64(stream, value.ZoneGeneration);
            Text(stream, value.RecoveryLeaseHolderId); Text(stream, value.RecoveryLeaseRequestId);
            Text(stream, value.RecoveryLeaseZoneId); I64(stream, value.RecoveryLeaseRuntimeGeneration);
            Text(stream, value.RecoveryLeaseUserId); I64(stream, value.RecoveryLeaseSessionEpoch);
            Text(stream, value.RecoveryLeasePlacementId); Text(stream, value.RecoveryLeaseMode);
            I64(stream, value.RecoveryLeaseFencingToken); I64(stream, value.RecoveryLeaseExpiresUnixMilliseconds);
            I64(stream, value.CurrentAuthorityGeneration); Text(stream, value.CurrentAuthoritySha256);
            Bool(stream, value.HasPreviousAuthority); I64(stream, value.PreviousAuthorityGeneration);
            Text(stream, value.PreviousAuthoritySha256); Text(stream, value.OutboxZoneId);
            I64(stream, value.OutboxRuntimeGeneration); Text(stream, value.OutboxUserId);
            I64(stream, value.OutboxSessionEpoch); Text(stream, value.OutboxPlacementId);
            I32(stream, value.OutboxSealState); I64(stream, value.OutboxLastIssuedSequence);
            I64(stream, value.OutboxLastAcknowledgedSequence); I64(stream, value.OutboxFinalSequence);
        }

        private static void Claim(Stream stream, LifecycleRecoveryClaimBody value)
        {
            Text(stream, value.ClaimUserId); Text(stream, value.ClaimRecoveryId);
            Text(stream, value.ClaimOriginalAuthorityKey); Text(stream, value.ClaimOriginalAuthoritySha256);
            Text(stream, value.ClaimGatewayInstanceId); I64(stream, value.ClaimRoutingOwnerFencingToken);
            I64(stream, value.ClaimRecoveryEpoch); I64(stream, value.ClaimVersion);
            I64(stream, value.ClaimSidecarGeneration); Text(stream, value.ClaimSidecarSha256);
            Text(stream, value.ClaimMainPhase); Text(stream, value.ClaimPermitPhase);
            Text(stream, value.ClaimRecoveryRole); Text(stream, value.ClaimOperationIntent);
            Text(stream, value.ClaimRecoveryAction); Text(stream, value.ClaimCorrelationId);
            Text(stream, value.ClaimAuthority);
        }

        private static void Text(Stream stream, string value)
        {
            byte[] bytes = StrictUtf8.GetBytes(value ?? throw new EncoderFallbackException());
            I32(stream, bytes.Length); stream.Write(bytes, 0, bytes.Length);
        }
        private static void Bool(Stream stream, bool value) => stream.WriteByte(value ? (byte)1 : (byte)0);
        private static void I32(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
        private static void I64(Stream stream, long value) { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(bytes, value); stream.Write(bytes); }
        private static string LowerHex(byte[] value)
        {
            char[] chars = new char[value.Length * 2]; const string hex = "0123456789abcdef";
            for (int i = 0; i < value.Length; i++) { chars[i * 2] = hex[value[i] >> 4]; chars[i * 2 + 1] = hex[value[i] & 15]; }
            return new string(chars);
        }
    }
}
