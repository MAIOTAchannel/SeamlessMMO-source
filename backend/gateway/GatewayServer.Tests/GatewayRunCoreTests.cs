using GatewayServer;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class GatewayRunCoreTests
{
    [Fact]
    public void RemoteCoreInitializesThenListensAndTicksWithoutLegacyPersistence()
    {
        var order = new List<string>();
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-core" : null, "host"), DateTime.UtcNow);
        var lifecycle = new RemoteGatewayLifecycle(composition,
            new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new ImmediateTransport()), composition.Identity.Id));
        GatewaySession session = new()
        {
            SessionId = "00000000-0000-0000-0000-000000000101", UserId = "alice", DisplayName = "Alice",
            ClientPeer = null!, CurrentZoneId = -1,
        };
        bool joined = false;
        Assert.True(GatewayRunCore.Start(
            GatewayProgressStartupPath.Remote,
            initializeRemote: () => order.Add("remote"),
            initializeLegacy: () => throw new Xunit.Sdk.XunitException("legacy must not initialize"),
            initializeNetwork: () => order.Add("network"),
            listen: () =>
            {
                order.Add("listen");
                Assert.True(lifecycle.TryBeginHello(session, new RemoteProgressAuthMetadata("alice", session.SessionId, "Alice"), 1, "catalog"));
            },
            tick: () =>
            {
                order.Add("tick");
                for (int i = 0; i < 40 && !joined; i++)
                {
                    lifecycle.DrainAdmissions(_ => joined = true, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
                    if (!joined) Thread.Sleep(5);
                }
            }));
        Assert.True(joined);
        Assert.Equal(["remote", "network", "listen", "tick"], order);
        Assert.True(composition.Sessions.TryGetSession(session.SessionId, out GatewaySession? indexed));
        Assert.Same(session, indexed);
    }

    [Fact]
    public void DisconnectingOldRemoteSessionCannotUnregisterNewSameAuthSession()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-core" : null, "host"), DateTime.UtcNow);
        var lifecycle = new RemoteGatewayLifecycle(composition,
            new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new ImmediateTransport()), composition.Identity.Id));
        GatewaySession oldSession = Session();
        GatewaySession newSession = Session();
        composition.Sessions.Register(oldSession);
        composition.Sessions.Register(newSession);
        lifecycle.Disconnect(oldSession);
        Assert.True(composition.Sessions.TryGetSession(newSession.SessionId, out GatewaySession? current));
        Assert.Same(newSession, current);
    }

    private static GatewaySession Session() => new()
    {
        SessionId = "00000000-0000-0000-0000-000000000102", UserId = "alice", DisplayName = "Alice",
        ClientPeer = null!, CurrentZoneId = -1,
    };

    private sealed class ImmediateTransport : IRemoteProgressTransport
    {
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken) => Task.FromResult(new NormalSessionResponse
        {
            Outcome = "Ok", SessionEpoch = 1, ConsumerEpoch = 1, CommandEpoch = 1, NextSequence = 1, CatalogVersion = 1, CatalogFingerprint = "catalog",
            Player = new PlayerSnapshot { UserId = request.UserId, ProgressRevision = 0, CatalogVersion = 1, CatalogFingerprint = "catalog", Status = new(), Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] },
        });
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
