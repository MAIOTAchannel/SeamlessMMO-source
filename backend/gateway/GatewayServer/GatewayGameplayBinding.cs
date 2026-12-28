using LiteNetLib;

namespace GatewayServer;

internal partial class GateWayServer
{
    private sealed record RemoteGameplayBinding(
        int EntityId,
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot Admission,
        int PreviousEntityId = -1,
        string PreviousTransferId = "");
    private static readonly Dictionary<string, RemoteGameplayBinding> RemoteGameplayBindings = new(StringComparer.Ordinal);
    private static readonly Prometheus.Counter GameplaySenderRejections = Prometheus.Metrics.CreateCounter(
        "gateway_gameplay_sender_rejections_total", "Gameplay payloads rejected before relay for invalid sender binding or wire payload.");

    private static void OnPlayerEntityBinding2(PlayerEntityBinding2Packet packet, NetPeer peer)
    {
        if (!IsRemoteProgressMode || packet.ProtocolVersion != 2 || packet.EntityId < 0 ||
            !ZonesByPeer.TryGetValue(peer, out ZoneConnection? zone) ||
            !Sessions.TryGetSession(packet.SessionId, out GatewaySession? session) || session is null ||
            !ReferenceEquals(session.ZonePeer, peer) ||
            _zoneEventRuntime?.TryGetCurrentActiveAdmissionSnapshot(session, ZoneEventAuthority(zone), out var active) != true)
            return;
        if (packet.SessionId != active.SessionId || packet.UserId != active.UserId ||
            packet.AuthSessionId != active.AuthSessionId || packet.SessionEpoch != active.SessionEpoch ||
            packet.ConsumerEpoch != active.ConsumerEpoch || packet.ConsumerClaimId != active.ConsumerClaimId ||
            packet.GatewayInstanceId != active.GatewayInstanceId || packet.RoutingOwnerFencingToken != active.RoutingOwnerFencingToken ||
            packet.PlacementId != active.PlacementId || packet.ZoneId != active.ZoneId ||
            packet.ZoneName != active.ZoneName || packet.ZoneGeneration != active.ZoneGeneration ||
            packet.AdmissionAttemptId != active.AdmissionAttemptId || packet.AdmissionPurpose != active.AdmissionPurpose ||
            packet.TransferId != active.TransferId)
            return;
        int previousEntityId = -1;
        string previousTransferId = string.Empty;
        if (RemoteGameplayBindings.TryGetValue(session.SessionId, out RemoteGameplayBinding? existing))
        {
            if (existing.Admission == active && existing.EntityId == packet.EntityId)
            {
                previousEntityId = existing.PreviousEntityId;
                previousTransferId = existing.PreviousTransferId;
            }
            else if (existing.EntityId >= 0 && existing.EntityId != packet.EntityId &&
                     PendingRemoteTransfersBySession.TryGetValue(session.SessionId, out PendingRemoteTransfer? transfer) &&
                     transfer.Destination.TransferId == active.TransferId)
            {
                previousEntityId = existing.EntityId;
                previousTransferId = active.TransferId;
            }
        }
        RemoteGameplayBindings[session.SessionId] = new RemoteGameplayBinding(packet.EntityId, active, previousEntityId, previousTransferId);
    }

    private static bool IsCurrentGameplayEntity(GatewaySession session, int entityId) =>
        ResolveGameplayEntity(session, entityId, out _);

    private static bool ResolveGameplayEntity(GatewaySession session, int entityId, out int targetEntityId)
    {
        targetEntityId = entityId;
        if (session.ZonePeer is null) return false;
        if (!IsRemoteProgressMode)
            return PlayerSessionsByZoneEntity.TryGetValue((session.ZonePeer, entityId), out string? owner) && owner == session.SessionId;
        if (!RemoteGameplayBindings.TryGetValue(session.SessionId, out var binding) ||
            !ZonesByPeer.TryGetValue(session.ZonePeer, out var zone) ||
            _zoneEventRuntime?.TryGetCurrentActiveAdmissionSnapshot(session, ZoneEventAuthority(zone), out var active) != true ||
            binding.Admission != active)
            return false;
        if (binding.EntityId == entityId)
            return true;
        if (binding.PreviousEntityId >= 0 &&
            binding.PreviousEntityId == entityId &&
            !string.IsNullOrEmpty(binding.PreviousTransferId) &&
            binding.PreviousTransferId == active.TransferId &&
            (session.IsAwaitingZoneBindingAcknowledgement ||
             (PendingRemoteTransfersBySession.TryGetValue(session.SessionId, out PendingRemoteTransfer? transfer) &&
              transfer.Destination.TransferId == active.TransferId)))
        {
            targetEntityId = binding.EntityId;
            return true;
        }
        return false;
    }
}
