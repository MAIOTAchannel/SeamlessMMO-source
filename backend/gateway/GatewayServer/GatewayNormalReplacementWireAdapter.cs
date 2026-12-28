namespace GatewayServer;

internal static class GatewayNormalReplacementWireAdapter
{
    internal static ZoneNormalCloseBegin2Packet ToPacket(GatewayNormalCloseBegin begin)
    {
        GatewayZoneEventRuntime.ActiveAdmissionSnapshot s=begin.Source;
        return new ZoneNormalCloseBegin2Packet { SessionId=s.SessionId,UserId=s.UserId,AuthSessionId=s.AuthSessionId,
            SessionEpoch=s.SessionEpoch,ConsumerEpoch=s.ConsumerEpoch,ConsumerClaimId=s.ConsumerClaimId,GatewayInstanceId=s.GatewayInstanceId,
            RoutingOwnerFencingToken=s.RoutingOwnerFencingToken,PlacementId=s.PlacementId,ZoneId=s.ZoneId,ZoneName=s.ZoneName,
            ZoneGeneration=s.ZoneGeneration,AdmissionAttemptId=s.AdmissionAttemptId,AdmissionPurpose=s.AdmissionPurpose,
            TransferId=s.TransferId,RetirementId=begin.RetirementId };
    }

    internal static bool TryReadReady(ZoneNormalCloseReady2Packet packet,object peer,out GatewayNormalCloseReady? ready)
    {
        ready=null;
        if(!ZoneNormalClosePacketValidation.IsValid(packet) || peer is null) return false;
        var source=new GatewayZoneEventRuntime.ActiveAdmissionSnapshot(packet.SessionId,packet.UserId,packet.AuthSessionId,
            packet.SessionEpoch,packet.ConsumerEpoch,packet.ConsumerClaimId,packet.GatewayInstanceId,packet.RoutingOwnerFencingToken,
            packet.PlacementId,packet.ZoneId,packet.ZoneName,packet.ZoneGeneration,packet.AdmissionAttemptId,packet.AdmissionPurpose,
            packet.TransferId,peer);
        ready=new GatewayNormalCloseReady(source,packet.RetirementId,packet.FinalEventSequence);
        return true;
    }
}
