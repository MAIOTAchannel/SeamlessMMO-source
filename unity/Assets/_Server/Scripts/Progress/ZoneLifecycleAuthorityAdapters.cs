using System;
using Seamless.ZoneTransfer;

namespace Seamless.ZoneProgress
{
    internal static class ZoneLifecycleAuthorityAdapters
    {
        internal static ZoneLifecycleFullC2 FromTuple(ZoneTransferAdmissionTuple value)
        {
            if (value == null || !ZoneTransferSkillHandoffPayload.ValidTuple(value)) throw new ArgumentException("Invalid full C2.", nameof(value));
            return new ZoneLifecycleFullC2(value.ProtocolVersion, value.SessionId, value.UserId, value.AuthSessionId,
                value.SessionEpoch, value.ConsumerEpoch, value.ConsumerClaimId, value.GatewayInstanceId,
                value.RoutingOwnerFencingToken, value.PlacementId, value.ZoneId, value.ZoneName,
                value.ZoneGeneration, value.AdmissionAttemptId, value.AdmissionPurpose, value.TransferId);
        }

        internal static ZoneLifecycleFullC2 FromJoin(ClientJoin2Packet value)
        {
            if (value == null || !ZoneEventTransportPacketValidation.HasValidAdmissionTuple(value.ProtocolVersion,
                value.SessionId, value.UserId, value.AuthSessionId, value.SessionEpoch, value.ConsumerEpoch,
                value.ConsumerClaimId, value.GatewayInstanceId, value.RoutingOwnerFencingToken, value.PlacementId,
                value.ZoneId, value.ZoneName, value.ZoneGeneration, value.AdmissionAttemptId, value.AdmissionPurpose,
                value.TransferId)) throw new ArgumentException("Invalid full C2.", nameof(value));
            return new ZoneLifecycleFullC2(value.ProtocolVersion, value.SessionId, value.UserId, value.AuthSessionId,
                value.SessionEpoch, value.ConsumerEpoch, value.ConsumerClaimId, value.GatewayInstanceId,
                value.RoutingOwnerFencingToken, value.PlacementId, value.ZoneId, value.ZoneName,
                value.ZoneGeneration, value.AdmissionAttemptId, value.AdmissionPurpose, value.TransferId);
        }

        internal static ZoneLifecycleGatherPermit FromPermit(ZoneGatherPermitRequest2Packet value)
        {
            if (!ZoneGatherPermitPacketValidation.IsValid(value)) throw new ArgumentException("Invalid Gather permit.", nameof(value));
            return new ZoneLifecycleGatherPermit(new ZoneLifecycleFullC2(value.ProtocolVersion, value.SessionId,
                value.UserId, value.AuthSessionId, value.SessionEpoch, value.ConsumerEpoch, value.ConsumerClaimId,
                value.GatewayInstanceId, value.RoutingOwnerFencingToken, value.PlacementId, value.ZoneId,
                value.ZoneName, value.ZoneGeneration, value.AdmissionAttemptId, value.AdmissionPurpose, value.TransferId),
                value.PermitId, value.CommandEpoch, value.Sequence, value.Operation, value.CommandInputHash,
                value.FrozenRequestByteCount);
        }

        internal static ZoneLifecycleSignedHandoff FromHandoff(ZoneTransferSkillHandoff2Packet value, byte[] handoffKey)
        {
            if (!ZoneTransferSkillHandoffPacketValidation.IsValid(value) ||
                !ZoneTransferSkillHandoffPayload.TryDecodeBase64(value.PayloadBase64, out ZoneTransferSkillHandoffPayload payload) ||
                payload == null || payload.PayloadHash() != value.PayloadHash || handoffKey == null || handoffKey.Length != 32 ||
                !ZoneTransferHandoffSecret.Verify(payload, value.Mac, handoffKey)) throw new ArgumentException("Invalid signed handoff.", nameof(value));
            ZoneLifecycleSignedHandoff result = new ZoneLifecycleSignedHandoff(payload.CanonicalBytes(), value.Mac);
            if (result.PayloadHash != value.PayloadHash || !FromTuple(payload.Source).Equals(result.Source) ||
                !FromTuple(payload.Destination).Equals(result.Destination)) throw new ArgumentException("Handoff codec disagreement.", nameof(value));
            return result;
        }
    }

    internal sealed class ZoneLifecycleOutboxLeaseAdapter : IZoneLifecycleAuthorityLease
    {
        private readonly IZoneOutboxOwnershipLease _lease;
        internal ZoneLifecycleOutboxLeaseAdapter(IZoneOutboxOwnershipLease lease)
        {
            _lease = lease ?? throw new ArgumentNullException(nameof(lease));
            Identity = new ZoneLifecyclePlacementIdentity(lease.Identity.ZoneId, lease.Identity.RuntimeGeneration,
                lease.Identity.UserId, lease.Identity.SessionEpoch, lease.Identity.PlacementId);
            Mode = lease.Mode == ZoneOutboxOwnershipMode.Active ? ZoneLifecycleLeaseMode.Active : ZoneLifecycleLeaseMode.Recovery;
        }
        public ZoneLifecyclePlacementIdentity Identity { get; }
        public ZoneLifecycleLeaseMode Mode { get; }
        public long FencingToken => _lease.FencingToken;
        public bool IsCurrent => _lease.IsCurrent;
    }
}
