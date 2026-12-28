using GatewayServer;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class RemoteProgressCommandBridgeTests
{
    [Fact]
    public async Task OneSessionHasOneFrozenPendingCommandAndPermitLastsThroughCallback()
    {
        var transport = new Transport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var session = new GatewaySession { SessionId = Auth, UserId = "alice", ClientPeer = null!, CurrentZoneId = -1, OwnershipFencingToken = 7, RemoteAttemptGeneration = 2, RemoteProgressConsumer = consumer };
        using var bridge = new RemoteProgressCommandBridge(coordinator);
        NormalProgressCommand command = new() { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 1 };

        Assert.True(bridge.TryBegin(session, command));
        command.Sequence = 10;
        Assert.False(bridge.TryBegin(session, command));
        RemoteProgressCommandCompletion completion = await WaitAsync(bridge);
        Assert.Equal(1, bridge.OutstandingCompletionPermits);
        Assert.Equal(9, completion.Command.Sequence);
        Assert.False(bridge.TryBegin(session, new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 10, ExpectedProgressRevision = 1 }));
        completion.Dispose();
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.True(bridge.TryBegin(session, new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 10, ExpectedProgressRevision = 1 }));
        (await WaitAsync(bridge)).Dispose();
    }

    [Fact]
    public async Task CancelledAStillFencesBUntilLateACompletionIsDisposed()
    {
        var transport = new Transport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var session = Session(consumer);
        using var bridge = new RemoteProgressCommandBridge(coordinator);
        var a = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 1 };
        var b = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 10, ExpectedProgressRevision = 1 };

        Assert.True(bridge.TryBegin(session, a));
        bridge.Cancel(session);
        Assert.False(bridge.TryBegin(session, b));
        RemoteProgressCommandCompletion lateA = await WaitAsync(bridge);
        Assert.False(bridge.TryBegin(session, b));
        lateA.Dispose();
        Assert.True(bridge.TryBegin(session, b));
        (await WaitAsync(bridge)).Dispose();
    }

    [Fact]
    public async Task CancelledOldGenerationCannotReleaseTheNewGenerationPendingCommand()
    {
        var transport = new GenerationTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var oldSession = Session(consumer);
        var newSession = Session(consumer);
        using var bridge = new RemoteProgressCommandBridge(coordinator);
        var a = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 1 };
        var b = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 10, ExpectedProgressRevision = 1 };

        Assert.True(bridge.TryBegin(oldSession, a));
        await transport.OldStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bridge.Cancel(oldSession);
        Assert.True(bridge.TryBegin(newSession, b));
        transport.ReleaseOld.SetResult();
        RemoteProgressCommandCompletion lateA = await WaitForSessionAsync(bridge, oldSession);
        lateA.Dispose();
        Assert.False(bridge.TryBegin(newSession, new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 11, ExpectedProgressRevision = 1 }));
        await transport.NewStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        transport.ReleaseNew.SetResult();
        (await WaitForSessionAsync(bridge, newSession)).Dispose();
    }

    [Fact]
    public async Task DisposeDrainsQueuedAndLateWorkerCompletionsWithoutLeakingPermits()
    {
        var transport = new BlockingTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var session = Session(consumer);
        var bridge = new RemoteProgressCommandBridge(coordinator);
        var command = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 1 };

        Assert.True(bridge.TryBegin(session, command));
        await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bridge.Dispose();
        transport.Release.SetResult();
        await WaitForAsync(() => bridge.OutstandingCompletionPermits == 0);
        Assert.False(bridge.TryDequeue(out _));
        Assert.False(bridge.TryBegin(session, command));
    }

    private static async Task<RemoteProgressCommandCompletion> WaitAsync(RemoteProgressCommandBridge bridge)
    {
        for (int i = 0; i < 100; i++)
        {
            if (bridge.TryDequeue(out RemoteProgressCommandCompletion? completion)) return completion!;
            await Task.Delay(5);
        }
        throw new TimeoutException();
    }

    private static async Task<RemoteProgressCommandCompletion> WaitForSessionAsync(RemoteProgressCommandBridge bridge, GatewaySession expected)
    {
        for (int i = 0; i < 100; i++)
        {
            if (bridge.TryDequeue(out RemoteProgressCommandCompletion? completion))
            {
                if (ReferenceEquals(completion!.Session, expected)) return completion;
                completion.Dispose();
            }
            await Task.Delay(5);
        }
        throw new TimeoutException();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(5);
        Assert.True(condition());
    }

    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";
    private static RemoteProgressAdmissionRequest Admission() => new("alice", Auth, Claim, "gateway-a", 7, 1, "catalog");
    private static GatewaySession Session(RemoteProgressConsumer consumer) => new() { SessionId = Auth, UserId = "alice", ClientPeer = null!, CurrentZoneId = -1, OwnershipFencingToken = 7, RemoteAttemptGeneration = 2, RemoteProgressConsumer = consumer };
    private static PlayerSnapshot Snapshot() => new() { UserId = "alice", ProgressRevision = 4, CatalogVersion = 1, CatalogFingerprint = "catalog", Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] };

    private sealed class Transport : IRemoteProgressTransport
    {
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken) => Task.FromResult(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() });
        public async Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken)
        {
            await Task.Delay(100, cancellationToken);
            return new NormalProgressResponse { Outcome = "Ok", Recorded = true, CommandEpoch = request.Command.CommandEpoch, NextSequence = request.Command.Sequence + 1, ProgressRevision = 4, ChangedDomains = ["Inventory"], Player = Snapshot() };
        }
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => Task.FromResult(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() });
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Ok" });
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Ok" });
    }

    private sealed class BlockingTransport : IRemoteProgressTransport
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken) => Task.FromResult(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() });
        public async Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new NormalProgressResponse { Outcome = "Ok", Recorded = true, CommandEpoch = request.Command.CommandEpoch, NextSequence = request.Command.Sequence + 1, ProgressRevision = 4, ChangedDomains = ["Inventory"], Player = Snapshot() };
        }
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => Task.FromResult(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() });
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Ok" });
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Ok" });
    }

    private sealed class GenerationTransport : IRemoteProgressTransport
    {
        internal TaskCompletionSource OldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource NewStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseOld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseNew { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken) => Task.FromResult(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() });
        public async Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken)
        {
            if (request.Command.Sequence == 9) { OldStarted.TrySetResult(); await ReleaseOld.Task.WaitAsync(cancellationToken); }
            else { NewStarted.TrySetResult(); await ReleaseNew.Task.WaitAsync(cancellationToken); }
            return new NormalProgressResponse { Outcome = "Ok", Recorded = true, CommandEpoch = request.Command.CommandEpoch, NextSequence = request.Command.Sequence + 1, ProgressRevision = 4, ChangedDomains = ["Inventory"], Player = Snapshot() };
        }
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => Task.FromResult(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() });
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Ok" });
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Ok" });
    }
}
