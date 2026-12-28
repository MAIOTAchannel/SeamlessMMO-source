extern alias gatewayapp;

using System.Net.Http;
using System.Security.Cryptography;
using GatewayServer;
using Grpc.Core;
using LiteNetLib;
using Production = gatewayapp::GatewayServer;
using Seamless.LifecycleRecovery;
using Seamless.Progression;
using Seamless.ZoneProgress;
using StackExchange.Redis;
using Xunit;
using ZonePeer = GatewayServer.Tests.GatewayZoneEventActualHostAcceptanceTests.ZonePeer;

namespace GatewayServer.Tests;

/// <summary>
/// Drives the executable Gateway host with a real Redis routing-owner store and a UDP Zone peer: the Gateway
/// connects to the ZoneManager-listed Zone on its own, and the Zone's exact Hello travels through the control
/// handler, the host authority source and the bootstrap coordinator into an owner-binding reply.
/// </summary>
[Collection(RedisCollection.Name)]
public sealed class GatewayLifecycleRecoveryActualHostAcceptanceTests(RedisContainerFixture fixture)
{
    private const string GatewayId = "gateway-lifecycle-host";

    public static IEnumerable<object[]> RedisCases()
    {
        if (DockerAvailability.IsAvailable)
            yield return [true];
    }

    [Theory]
    [MemberData(nameof(RedisCases))]
    public async Task ExecutableHost_ConnectsToTheListedZoneAndAnswersItsExactHelloWithAnOwnerBinding(bool dockerCase)
    {
        Assert.True(dockerCase);
        const int routingZoneId = 73;
        const long zoneGeneration = 1;
        string managerId = Guid.NewGuid().ToString("D");
        const string zoneName = "Zone_LifecycleHost";
        string prefix = "actual-lifecycle-host-" + Guid.NewGuid().ToString("N");

        await using var manager = await GatewayZoneEventActualHostAcceptanceTests.ZoneManagerHost.StartAsync(fixture.ConnectionString, prefix);
        using var zone = new ZonePeer(managerId, zoneName, routingZoneId, zoneGeneration);
        Assert.True(zone.Start());
        using var handler = new ForwardOnlyHandler(manager.Origin);
        var zones = new TopologyZoneManager(managerId, routingZoneId, zoneGeneration, zoneName, zone.Port);
        using var redis = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        // The registration verifies the Zone's authority tuple against the shared epoch store, like any live Zone.
        GatewayZoneEventActualHostAcceptanceTests.SeedGhostZoneAuthority(redis.GetDatabase(), prefix, managerId, zoneName, routingZoneId, zone.Port);
        Production.GatewayRunHandle? host = null;
        try
        {
            Production.GatewaySecurityOptions security = Production.GatewaySecurityOptions.FromEnvironment(name => name switch
            {
                "GATEWAY_ENVIRONMENT" => "Development",
                "AUTH_TOKEN_SECRET" => "actual-lifecycle-host-auth-secret",
                "GATEWAY_SERVER_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ServerSecret,
                "GATEWAY_CONNECTION_KEY" => GatewayZoneEventActualHostAcceptanceTests.ConnectionKey,
                "GATEWAY_PROGRESS_MODE" => "Remote",
                "PROGRESS_SERVICE_ADDRESS" => "http://127.0.0.1:1/",
                "PROGRESS_SERVICE_SECRET" => "actual-lifecycle-host-progress-secret",
                "ZONE_OUTBOX_LEASE_VALIDATOR_SECRET" => GatewayZoneEventActualHostAcceptanceTests.ValidatorSecret,
                "ZONE_TRANSFER_HANDOFF_SECRET" => "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
                "GATEWAY_REALTIME_STORE" => "redis",
                "GATEWAY_REDIS_CONNECTION_STRING" => fixture.ConnectionString,
                "GATEWAY_REDIS_PREFIX" => prefix,
                _ => null,
            });
            host = Production.GateWayServer.StartGatewayCore(new Production.GatewayStartupOptions(
                security,
                Production.GatewayIdentity.FromEnvironment(name => name == Production.GatewayIdentity.GatewayIdVariable ? GatewayId : null, "host"),
                new Production.RedisRealtimeOptions(Production.RealtimeStoreKind.Redis, fixture.ConnectionString, prefix),
                DateTime.UtcNow,
                manager.Origin,
                Production.GatewayProgressStartupPath.Remote,
                0,
                0,
                2,
                handler,
                new Production.RemoteProgressCoordinatorOptions(MaximumTrackedUsers: 2),
                2,
                zones,
                ZoneOutboxMaximumActivePlacements: 2, GatewayMaximumRegisteredZones: 2));

            // No player and no join: the Gateway still connects because the ZoneManager topology lists the Zone.
            await PumpUntil(() => zone.Registered && host.IsCurrentZoneManagerRegistered(managerId), host, zone,
                () => $"registered={zone.Registered}; topologyCalls={zones.TopologyCalls}");
            Assert.True(zones.TopologyCalls >= 1);

            // Original evidence of the same stable lineage (the seeded epoch store fixes generation 1), plus a Recovery lease shape.
            ZoneLifecycleFullC2 c2 = new(2, "auth-v3:" + Id(1), "alice", Id(1), 1, 1, Id(2), "gateway-original", 1,
                Id(3), managerId, zoneName, zoneGeneration, Id(5), "Initial", string.Empty);
            ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
            ZoneLifecycleAuthorityRecord prepared = new(1, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
                ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.None,
                c2, new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Active, 1),
                new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new ZoneLifecycleCorrelations());
            long expires = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds();
            ZoneLifecycleRecoveryBootstrapHello2Packet hello = Hello(prepared, c2, Id(11), IdN(9), IdN(10), 11, expires);
            Assert.True(LifecycleRecoveryWireRequestDigest.TryCompute(hello, LifecycleRecoveryWirePacketKind.BootstrapHello,
                ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, out string digest));

            zone.SendLifecycleRecovery(hello);
            await PumpUntil(() => zone.LifecycleOwnerReplies.Count >= 1, host, zone, () => $"replies={zone.LifecycleOwnerReplies.Count}");
            gatewayapp::ZoneLifecycleRecoveryOwnerBindingReply2Packet reply = zone.LifecycleOwnerReplies[0];
            Assert.Equal((int)LifecycleRecoveryOwnerBindingKind.InitialHello, reply.BindingKind);
            Assert.Equal(digest, reply.RequestSha256);
            Assert.Equal(hello.BootstrapAttemptId, reply.BootstrapAttemptId);
            Assert.Equal(1, reply.OwnerBindingRevision);
            Assert.Equal(GatewayId, reply.GatewayInstanceId);
            Assert.True(reply.RoutingOwnerFencingToken > 0);
            Assert.Equal(managerId, reply.ZoneId);
            Assert.Equal(zoneGeneration, reply.ZoneGeneration);
            Assert.Equal(hello.CurrentAuthoritySha256, reply.CurrentAuthoritySha256);
            Assert.True(reply.ZoneConnectionAttempt > 0, "the connection attempt counter is host-static, so only positivity is stable across hosts");
            Assert.NotEqual(Guid.Empty, Guid.Parse(reply.ZoneRegistrationReference));

            // The routing owner the reply carries is the Gateway's own fenced Redis ownership under the auth session.
            var owners = new Production.RedisSessionOwnershipStore(redis, prefix);
            Production.SessionOwnershipLookup owned = owners.Lookup(c2.AuthSessionId, GatewayId, DateTime.UtcNow);
            Assert.Equal(Production.SessionOwnershipStatus.OwnedBySelf, owned.Status);
            Assert.Equal(reply.RoutingOwnerFencingToken, owned.Ownership.FencingToken);
            Assert.Equal(routingZoneId, owned.Ownership.ZoneId);

            // The pending owner reply is retried on the coordinator cadence until the Zone answers with its offer, and an
            // exact duplicate Hello keeps the same entry; a foreign-lineage Hello is never answered and owns nothing.
            zone.SendLifecycleRecovery(hello);
            await PumpUntil(() => zone.LifecycleOwnerReplies.Count >= 2, host, zone, () => $"replies={zone.LifecycleOwnerReplies.Count}");
            ZoneLifecycleFullC2 foreign = new(2, "auth-v3:" + Id(21), "carol", Id(21), 1, 1, Id(22), "gateway-original", 1,
                Id(23), Guid.NewGuid().ToString("D"), zoneName, zoneGeneration, Id(25), "Initial", string.Empty);
            ZoneLifecyclePlacementIdentity foreignIdentity = foreign.PlacementIdentity();
            ZoneLifecycleAuthorityRecord foreignRecord = new(1, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
                ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.None,
                foreign, new ZoneLifecycleOriginalLease(foreignIdentity, ZoneLifecycleLeaseMode.Active, 1),
                new ZoneLifecycleOutboxSnapshot(foreignIdentity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new ZoneLifecycleCorrelations());
            zone.SendLifecycleRecovery(Hello(foreignRecord, foreign, Id(31), IdN(29), IdN(30), 12, expires));
            await PumpForAsync(host, zone, 150);
            Assert.All(zone.LifecycleOwnerReplies, value => Assert.Equal(digest, value.RequestSha256));
            Assert.All(zone.LifecycleOwnerReplies, value => Assert.Equal(reply.RoutingOwnerFencingToken, value.RoutingOwnerFencingToken));
            Assert.Equal(Production.SessionOwnershipStatus.Unknown, owners.Lookup(foreign.AuthSessionId, GatewayId, DateTime.UtcNow).Status);
        }
        finally
        {
            host?.Dispose();
            zone.Stop();
        }
    }

    private static ZoneLifecycleRecoveryBootstrapHello2Packet Hello(ZoneLifecycleAuthorityRecord current,
        ZoneLifecycleFullC2 c2, string attemptId, string holderId, string requestId, long fencingToken, long expiresUnixMilliseconds)
    {
        byte[] bytes = ZoneLifecycleAuthorityCodec.Encode(current);
        return new ZoneLifecycleRecoveryBootstrapHello2Packet
        {
            ProtocolVersion = LifecycleRecoveryWireShape.ProtocolVersion, BootstrapAttemptId = attemptId, ProofRevision = 1, OwnerBindingRevision = 0,
            OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c2),
            OriginalAuthoritySha256 = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(c2),
            ZoneId = c2.ZoneId, ZoneName = c2.ZoneName, ZoneGeneration = c2.ZoneGeneration,
            RecoveryLeaseHolderId = holderId, RecoveryLeaseRequestId = requestId, RecoveryLeaseZoneId = c2.ZoneId,
            RecoveryLeaseRuntimeGeneration = c2.ZoneGeneration, RecoveryLeaseUserId = c2.UserId, RecoveryLeaseSessionEpoch = c2.SessionEpoch,
            RecoveryLeasePlacementId = c2.PlacementId, RecoveryLeaseMode = "Recovery", RecoveryLeaseFencingToken = fencingToken,
            RecoveryLeaseExpiresUnixMilliseconds = expiresUnixMilliseconds,
            CurrentAuthorityGeneration = current.Generation, CurrentAuthoritySha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            CurrentAuthorityBase64 = Convert.ToBase64String(bytes), HasPreviousAuthority = false,
            OutboxZoneId = current.Outbox.Identity.ZoneId, OutboxRuntimeGeneration = current.Outbox.Identity.ZoneGeneration,
            OutboxUserId = current.Outbox.Identity.UserId, OutboxSessionEpoch = current.Outbox.Identity.SessionEpoch,
            OutboxPlacementId = current.Outbox.Identity.PlacementId, OutboxSealState = (int)current.Outbox.SealState,
            OutboxLastIssuedSequence = current.Outbox.LastIssuedSequence, OutboxLastAcknowledgedSequence = current.Outbox.LastAcknowledgedSequence,
            OutboxFinalSequence = current.Outbox.FinalSequence,
        };
    }

    private static async Task PumpUntil(Func<bool> condition, Production.GatewayRunHandle host, ZonePeer zone, Func<string> detail)
    {
        for (int i = 0; i < 4_000 && !condition(); i++)
        {
            zone.Poll();
            host.Tick();
            await Task.Delay(2);
        }
        Assert.True(condition(), detail());
    }

    private static async Task PumpForAsync(Production.GatewayRunHandle host, ZonePeer zone, int cycles)
    {
        for (int i = 0; i < cycles; i++) { zone.Poll(); host.Tick(); await Task.Delay(2); }
    }

    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");
    private static string IdN(int value) => new Guid(value, 0, 0, new byte[8]).ToString("N");

    /// <summary>ZoneManager double whose runtime topology lists exactly one Zone peer.</summary>
    private sealed class TopologyZoneManager(string managerId, int routingZoneId, long generation, string zoneName, int port)
        : Production.IZoneManagerGatewayClient
    {
        internal int TopologyCalls;
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply> GetZoneAsync(gatewayapp::GatewayServer.ZoneManager.V1.GetZoneRequest request,
            Metadata headers, DateTime deadline) => Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.GetZoneReply { Found = false });
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply> GetRuntimeZoneTopologyAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyRequest request, DateTime deadline)
        {
            Interlocked.Increment(ref TopologyCalls);
            var reply = new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyReply();
            reply.Zones.Add(new gatewayapp::GatewayServer.ZoneManager.V1.RuntimeZoneTopologyEntry
            {
                ManagerZoneId = managerId, RuntimeZoneId = routingZoneId, Generation = generation, ZoneName = zoneName,
                Ip = "127.0.0.1", Port = port, ExpiresUnixTimeMs = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
            });
            return Task.FromResult(reply);
        }
        public Task<gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply> ReleaseZoneAsync(
            gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneRequest request, Metadata headers) =>
            Task.FromResult(new gatewayapp::GatewayServer.ZoneManager.V1.ReleaseZoneReply());
    }

    /// <summary>Forwards ZoneManager traffic to the real host and fails every other HTTP call closed.</summary>
    private sealed class ForwardOnlyHandler(Uri managerOrigin) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _forward = new(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri is not null && managerOrigin.IsBaseOf(request.RequestUri)
                ? _forward.SendAsync(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        protected override void Dispose(bool disposing) { if (disposing) _forward.Dispose(); base.Dispose(disposing); }
    }
}
