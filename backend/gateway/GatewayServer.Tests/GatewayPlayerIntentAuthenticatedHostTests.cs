extern alias gatewayapp;
using Grpc.Core;
using Xunit;
using P=gatewayapp::GatewayServer;
using Z=gatewayapp::GatewayServer.ZoneManager.V1;

namespace GatewayServer.Tests;

[Collection("GatewayPlayerIntentHook")]
public sealed class GatewayPlayerIntentAuthenticatedHostTests
{
    [Fact]
    public void RemoteHostRejectsMemoryOwnershipBeforeListening()
    {
        var security=P.GatewaySecurityOptions.FromEnvironment(name=>name switch {
            "GATEWAY_ENVIRONMENT"=>"Development","AUTH_TOKEN_SECRET"=>"actual-zone-event-auth-secret",
            "GATEWAY_SERVER_SECRET"=>"actual-zone-event-server-secret","GATEWAY_CONNECTION_KEY"=>"actual-zone-event-connection-key",
            "GATEWAY_PROGRESS_MODE"=>"Remote","PROGRESS_SERVICE_ADDRESS"=>"http://127.0.0.1:1/",
            "PROGRESS_SERVICE_SECRET"=>"synthetic-progress-secret","ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"=>"synthetic-validator-secret",
            "ZONE_TRANSFER_HANDOFF_SECRET"=>"AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            "GATEWAY_REALTIME_STORE"=>"redis","GATEWAY_REDIS_CONNECTION_STRING"=>"127.0.0.1:1","GATEWAY_REDIS_PREFIX"=>"fixture",_=>null });
        var identity=P.GatewayIdentity.FromEnvironment(n=>n==P.GatewayIdentity.GatewayIdVariable?"fixture-gateway":null,"fixture-host");
        var error=Assert.Throws<InvalidOperationException>(()=>P.GateWayServer.StartGatewayCore(new P.GatewayStartupOptions(
            security,identity,new P.RedisRealtimeOptions(P.RealtimeStoreKind.Memory,string.Empty,"fixture"),DateTime.UtcNow,
            new Uri("http://127.0.0.1:1/"),P.GatewayProgressStartupPath.Remote,0,0,2,
            CoordinatorOptions:new P.RemoteProgressCoordinatorOptions(MaximumTrackedUsers:2),BridgeMaximumTrackedUsers:2,
            ZoneManagerClient:new FakeZone(),ZoneOutboxMaximumActivePlacements:2,GatewayMaximumRegisteredZones:1)));
        Assert.Contains("validated Redis ownership",error.Message);
    }
    private sealed class FakeZone:P.IZoneManagerGatewayClient
    {
        public Task<Z.GetZoneReply> GetZoneAsync(Z.GetZoneRequest r,Metadata h,DateTime d)=>Task.FromResult(new Z.GetZoneReply());
        public Task<Z.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(Z.RuntimeZoneTopologyRequest r,DateTime d)=>Task.FromResult(new Z.RuntimeZoneTopologyReply());
        public Task<Z.ReleaseZoneReply> ReleaseZoneAsync(Z.ReleaseZoneRequest r,Metadata h)=>Task.FromResult(new Z.ReleaseZoneReply());
    }
}
