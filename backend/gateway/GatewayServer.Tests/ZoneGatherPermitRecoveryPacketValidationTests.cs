using Xunit;

namespace GatewayServer.Tests;

public sealed class ZoneGatherPermitRecoveryPacketValidationTests
{
    [Fact]
    public void RecoveryOfferRequiresTheExactActiveLeaseShape()
    {
        ZoneGatherPermitRecoveryOffer2 valid = Offer();
        Assert.True(ZoneGatherPermitRecoveryPacketValidation.IsValid(valid));
        foreach (Action<ZoneGatherPermitRecoveryOffer2> mutate in new Action<ZoneGatherPermitRecoveryOffer2>[]
        {
            p => p.LeaseHolderId = p.LeaseHolderId.ToUpperInvariant(), p => p.LeaseRequestId = "bad", p => p.LeaseMode = "Recovery",
            p => p.LeaseRuntimeGeneration = 0, p => p.LeaseRuntimeGeneration = p.ZoneGeneration + 1, p => p.LeaseFencingToken = 0,
            p => p.LeaseExpiresUnixMilliseconds = DateTimeOffset.UtcNow.AddMilliseconds(-1).ToUnixTimeMilliseconds(),
            p => p.LeaseExpiresUnixMilliseconds = long.MaxValue, p => p.ZoneName = new string('x', 129)
        })
        {
            ZoneGatherPermitRecoveryOffer2 invalid = Copy(valid); mutate(invalid); Assert.False(ZoneGatherPermitRecoveryPacketValidation.IsValid(invalid));
        }
    }

    [Fact]
    public void RecoveryClaimRequiresAStrictlyNewerCanonicalCurrentConsumer()
    {
        ZoneGatherPermitRecoveryClaim2 valid = Claim();
        valid.CurrentGatewayInstanceId = new string('\u754c', 128);
        Assert.True(ZoneGatherPermitRecoveryPacketValidation.IsValid(valid));
        foreach (Action<ZoneGatherPermitRecoveryClaim2> mutate in new Action<ZoneGatherPermitRecoveryClaim2>[]
        {
            p => p.CurrentConsumerEpoch = p.ConsumerEpoch,
            p => p.CurrentConsumerClaimId = "bad",
            p => p.CurrentGatewayInstanceId = new string('x', 129),
            p => p.CurrentGatewayInstanceId = "\ud800",
            p => p.CurrentRoutingOwnerFencingToken = 0,
        })
        {
            ZoneGatherPermitRecoveryClaim2 invalid = Copy(valid);
            mutate(invalid);
            Assert.False(ZoneGatherPermitRecoveryPacketValidation.IsValid(invalid));
        }
    }

    private static ZoneGatherPermitRecoveryOffer2 Offer() => new()
    {
        SessionId="session", UserId="alice", AuthSessionId="00000000-0000-0000-0000-000000000011", SessionEpoch=1, ConsumerEpoch=1,
        ConsumerClaimId="00000000-0000-0000-0000-000000000012", GatewayInstanceId="gateway", RoutingOwnerFencingToken=1,
        PlacementId="11111111-1111-1111-1111-111111111111", ZoneId="22222222-2222-2222-2222-222222222222", ZoneName="zone-a", ZoneGeneration=1,
        AdmissionAttemptId="33333333-3333-3333-3333-333333333333", AdmissionPurpose="Initial", PermitId="44444444-4444-4444-4444-444444444444",
        CommandEpoch=1, Sequence=1, Operation="Gather", CommandInputHash=new string('A',64), FrozenRequestByteCount=1,
        LeaseHolderId="aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", LeaseRequestId="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", LeaseMode="Active", LeaseRuntimeGeneration=1, LeaseFencingToken=1, LeaseExpiresUnixMilliseconds=DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds()
    };
    private static ZoneGatherPermitRecoveryOffer2 Copy(ZoneGatherPermitRecoveryOffer2 p) => new()
    {
        ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,TransferId=p.TransferId,PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,FrozenRequestByteCount=p.FrozenRequestByteCount,LeaseHolderId=p.LeaseHolderId,LeaseRequestId=p.LeaseRequestId,LeaseMode=p.LeaseMode,LeaseRuntimeGeneration=p.LeaseRuntimeGeneration,LeaseFencingToken=p.LeaseFencingToken,LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds
    };
    private static ZoneGatherPermitRecoveryClaim2 Claim()
    {
        ZoneGatherPermitRecoveryOffer2 offer=Offer();
        return new ZoneGatherPermitRecoveryClaim2
        {
            ProtocolVersion=offer.ProtocolVersion,SessionId=offer.SessionId,UserId=offer.UserId,AuthSessionId=offer.AuthSessionId,SessionEpoch=offer.SessionEpoch,
            ConsumerEpoch=offer.ConsumerEpoch,ConsumerClaimId=offer.ConsumerClaimId,GatewayInstanceId=offer.GatewayInstanceId,RoutingOwnerFencingToken=offer.RoutingOwnerFencingToken,
            PlacementId=offer.PlacementId,ZoneId=offer.ZoneId,ZoneName=offer.ZoneName,ZoneGeneration=offer.ZoneGeneration,AdmissionAttemptId=offer.AdmissionAttemptId,
            AdmissionPurpose=offer.AdmissionPurpose,TransferId=offer.TransferId,PermitId=offer.PermitId,CommandEpoch=offer.CommandEpoch,Sequence=offer.Sequence,
            Operation=offer.Operation,CommandInputHash=offer.CommandInputHash,FrozenRequestByteCount=offer.FrozenRequestByteCount,LeaseHolderId=offer.LeaseHolderId,
            LeaseRequestId=offer.LeaseRequestId,LeaseMode=offer.LeaseMode,LeaseRuntimeGeneration=offer.LeaseRuntimeGeneration,LeaseFencingToken=offer.LeaseFencingToken,
            LeaseExpiresUnixMilliseconds=offer.LeaseExpiresUnixMilliseconds,CurrentConsumerEpoch=offer.ConsumerEpoch+1,
            CurrentConsumerClaimId="55555555-5555-5555-5555-555555555555",CurrentGatewayInstanceId="gateway-current",CurrentRoutingOwnerFencingToken=2,
        };
    }
    private static ZoneGatherPermitRecoveryClaim2 Copy(ZoneGatherPermitRecoveryClaim2 p) => new()
    {
        ProtocolVersion=p.ProtocolVersion,SessionId=p.SessionId,UserId=p.UserId,AuthSessionId=p.AuthSessionId,SessionEpoch=p.SessionEpoch,ConsumerEpoch=p.ConsumerEpoch,
        ConsumerClaimId=p.ConsumerClaimId,GatewayInstanceId=p.GatewayInstanceId,RoutingOwnerFencingToken=p.RoutingOwnerFencingToken,PlacementId=p.PlacementId,
        ZoneId=p.ZoneId,ZoneName=p.ZoneName,ZoneGeneration=p.ZoneGeneration,AdmissionAttemptId=p.AdmissionAttemptId,AdmissionPurpose=p.AdmissionPurpose,
        TransferId=p.TransferId,PermitId=p.PermitId,CommandEpoch=p.CommandEpoch,Sequence=p.Sequence,Operation=p.Operation,CommandInputHash=p.CommandInputHash,
        FrozenRequestByteCount=p.FrozenRequestByteCount,LeaseHolderId=p.LeaseHolderId,LeaseRequestId=p.LeaseRequestId,LeaseMode=p.LeaseMode,
        LeaseRuntimeGeneration=p.LeaseRuntimeGeneration,LeaseFencingToken=p.LeaseFencingToken,LeaseExpiresUnixMilliseconds=p.LeaseExpiresUnixMilliseconds,
        CurrentConsumerEpoch=p.CurrentConsumerEpoch,CurrentConsumerClaimId=p.CurrentConsumerClaimId,CurrentGatewayInstanceId=p.CurrentGatewayInstanceId,
        CurrentRoutingOwnerFencingToken=p.CurrentRoutingOwnerFencingToken,
    };
}
