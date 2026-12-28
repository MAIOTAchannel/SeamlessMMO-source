using Seamless.Progression;
using System.Text.Json;

var request = new NormalSessionRequest {
    ProtocolVersion = 2, UserId = "斑😀\u0022&'+<>\u0060\\\t", AuthSessionId = "00000000-0000-0000-0000-000000000011",
    ConsumerClaimId = "00000000-0000-0000-0000-000000000012", GatewayInstanceId = "gateway-a",
    RoutingOwnerFencingToken = long.MaxValue
};
Console.WriteLine(JsonSerializer.Serialize(request, new JsonSerializerOptions { PropertyNamingPolicy = null }));

var sample = new PlayerSnapshot { UserId = "alice", CatalogVersion = 1, CatalogFingerprint = "catalog",
    Status = new() { Level = 1 }, Quests = [new() { QuestId = "quest" }] };
Console.WriteLine(JsonSerializer.Serialize(sample));

const string auth = "00000000-0000-0000-0000-000000000011", claim = "00000000-0000-0000-0000-000000000012";
var cmd = new NormalProgressCommand { Operation = "Gather", CommandEpoch = 3, Sequence = 5, ExpectedProgressRevision = 2, GatherNodeId = "鉱石" };
var read = new ProgressInvalidationRequest { ProtocolVersion=2, UserId="alice", SessionEpoch=3, AuthSessionId=auth,
    ConsumerEpoch=5, ConsumerClaimId=claim, GatewayInstanceId="gw", RoutingOwnerFencingToken=7 };
Console.WriteLine(JsonSerializer.Serialize(read));
read.AckThroughRevision=15;
Console.WriteLine(JsonSerializer.Serialize(read));
Console.WriteLine(JsonSerializer.Serialize(new PlayerQueryRequest { ProtocolVersion=2, UserId="alice", SessionEpoch=3,
    AuthSessionId=auth, ConsumerEpoch=5, ConsumerClaimId=claim, GatewayInstanceId="gw", RoutingOwnerFencingToken=7 }));
Console.WriteLine(JsonSerializer.Serialize(new NormalProgressCommandEnvelope { ProtocolVersion=2, UserId="alice", SessionEpoch=3,
    AuthSessionId=auth, ConsumerEpoch=5, ConsumerClaimId=claim, GatewayInstanceId="gw", RoutingOwnerFencingToken=7, Command=cmd }));
Console.WriteLine(JsonSerializer.Serialize(new NormalProgressRecordedQueryRequest { UserId="alice", CurrentSessionEpoch=3,
    CurrentAuthSessionId=auth, CurrentConsumerEpoch=5, CurrentConsumerClaimId=claim, CurrentGatewayInstanceId="gw", CurrentRoutingOwnerFencingToken=7,
    OriginalSessionEpoch=3, OriginalAuthSessionId=auth, OriginalConsumerEpoch=4, OriginalConsumerClaimId=claim, OriginalGatewayInstanceId="gw",
    OriginalRoutingOwnerFencingToken=6, Command=cmd }));
Console.WriteLine(JsonSerializer.Serialize(new NormalProgressRecoveredGatherQueryRequest { UserId="alice", CurrentSessionEpoch=3,
    CurrentAuthSessionId=auth, CurrentConsumerEpoch=5, CurrentConsumerClaimId=claim, CurrentGatewayInstanceId="gw", CurrentRoutingOwnerFencingToken=7,
    OriginalSessionEpoch=3, OriginalAuthSessionId=auth, OriginalConsumerEpoch=4, OriginalConsumerClaimId=claim, OriginalGatewayInstanceId="gw",
    OriginalRoutingOwnerFencingToken=6, PlacementId=claim, ZoneId="zone-a", ZoneName="Town", PlacementSessionEpoch=3,
    CommandEpoch=3, Sequence=5, Operation="Gather", CommandInputHash=new string('A',64) }));
