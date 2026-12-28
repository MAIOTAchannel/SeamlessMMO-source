using GatewayServer;
using Seamless.Progression;
using GuildContractMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer.Tests;

public sealed class RemoteGuildCoordinatorTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";
    private const string Operation = "00000000-0000-0000-0000-000000000013";

    [Fact]
    public async Task UnknownDurableOperationBlocksDifferentKeyAndSameOperationReplaysAfterNewConsumer()
    {
        var transport = new FakeTransport { CreateResponses = new Queue<GuildResponse>([Fail("Unavailable", Operation), Changed(Operation)]) };
        var coordinator = new RemoteGuildCoordinator(transport);
        RemoteGuildConsumer first = Consumer();
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(first, Create(), default)).Outcome);
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(first, Create("00000000-0000-0000-0000-000000000014"), default)).Outcome);
        RemoteGuildConsumer readmitted = first with { SessionEpoch = 2, ConsumerEpoch = 2, ConsumerClaimId = "00000000-0000-0000-0000-000000000015" };
        GuildCommandRequest replay = Create(); replay.SessionEpoch = readmitted.SessionEpoch; replay.ConsumerEpoch = readmitted.ConsumerEpoch; replay.ConsumerClaimId = readmitted.ConsumerClaimId;
        Assert.Equal("Changed", (await coordinator.ExecuteAsync(readmitted, replay, default)).Outcome);
        Assert.Equal(2, transport.CreateCalls);
    }

    [Fact]
    public async Task PendingAcceptanceUsesStoredTupleAndOnlyRecordedResultCompletesClaim()
    {
        IGuildInviteStore invites = new InMemoryGuildInviteStore();
        DateTime now = DateTime.UtcNow;
        Assert.True(invites.TryIssue("alice", "guild", "master", now.AddMinutes(1), now, out _, out _));
        var transport = new FakeTransport { AcceptResponses = new Queue<GuildResponse>([Fail("Unavailable", Operation), Accepted(Operation)]) };
        var coordinator = new RemoteGuildCoordinator(transport);
        Assert.Equal("Unavailable", (await coordinator.AcceptInviteAsync(Consumer(), Operation, invites, now, default)).Response.Outcome);
        Assert.True(invites.TryGetPendingAcceptance("alice", Auth, Operation, out GuildInviteAcceptanceClaim claim));
        Assert.Equal("master", claim.FromUserId);
        RemoteGuildConsumer readmitted = Consumer() with { SessionEpoch = 2, ConsumerEpoch = 2, ConsumerClaimId = "00000000-0000-0000-0000-000000000015" };
        Assert.Equal("Changed", (await coordinator.AcceptInviteAsync(readmitted, Operation, invites, now, default)).Response.Outcome);
        Assert.False(invites.TryGetPendingAcceptance("alice", Auth, Operation, out _));
    }

    [Fact]
    public async Task DifferentAuthenticationCannotSendPastAnUnknownOperation()
    {
        var transport = new FakeTransport { CreateResponses = new Queue<GuildResponse>([Fail("Unavailable", Operation)]) };
        var coordinator = new RemoteGuildCoordinator(transport);
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(Consumer(), Create(), default)).Outcome);
        RemoteGuildConsumer otherAuth = Consumer() with { AuthSessionId = "00000000-0000-0000-0000-000000000016" };
        GuildCommandRequest blocked = Create("00000000-0000-0000-0000-000000000014"); blocked.AuthSessionId = otherAuth.AuthSessionId;
        Assert.Equal("ConsumerSuperseded", (await coordinator.ExecuteAsync(otherAuth, blocked, default)).Outcome);
        Assert.Equal(1, transport.CreateCalls);
    }

    [Fact]
    public async Task QueuedMutationUsesItsOriginalFrozenCommandAndReplayKey()
    {
        var transport = new FakeTransport();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        transport.CreateAsyncImpl = async request =>
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 1) { started.TrySetResult(); await release.Task; }
            return call == 2 ? Fail("Unavailable", request.OperationId) : Changed(request.OperationId);
        };
        var coordinator = new RemoteGuildCoordinator(transport);
        GuildCommandRequest first = Create("00000000-0000-0000-0000-000000000021");
        GuildCommandRequest original = Create("00000000-0000-0000-0000-000000000022");
        Task<GuildResponse> firstResult = coordinator.ExecuteAsync(Consumer(), first, default);
        await started.Task;
        Task<GuildResponse> queued = coordinator.ExecuteAsync(Consumer(), original, default);
        original.Name = "mutated"; original.GuildId = "mutated-guild"; original.FromUserId = "mutated-from"; original.TargetUserId = "mutated-target"; original.OperationId = "00000000-0000-0000-0000-000000000023";
        release.TrySetResult();
        Assert.Equal("Changed", (await firstResult).Outcome);
        Assert.Equal("Unavailable", (await queued).Outcome);
        GuildCommandRequest sent = transport.Creates[1];
        Assert.Equal("00000000-0000-0000-0000-000000000022", sent.OperationId);
        Assert.Equal("Guild", sent.Name); Assert.Equal(string.Empty, sent.GuildId); Assert.Equal(string.Empty, sent.FromUserId); Assert.Equal(string.Empty, sent.TargetUserId);
        Assert.Equal("Changed", (await coordinator.ExecuteAsync(Consumer(), Create("00000000-0000-0000-0000-000000000022"), default)).Outcome);
        Assert.Equal("00000000-0000-0000-0000-000000000022", transport.Creates[2].OperationId);
    }

    [Fact]
    public async Task TerminalStatesRetireButUnknownAndQueuedLeasesKeepTheirState()
    {
        var terminalTransport = new FakeTransport { CreateAsyncImpl = request => Task.FromResult(ChangedFor(request.UserId, request.OperationId)) };
        var terminal = new RemoteGuildCoordinator(terminalTransport, new RemoteGuildCoordinatorOptions(MaximumTrackedUsers: 1));
        Assert.Equal("Changed", (await terminal.ExecuteAsync(Consumer(), Create(), default)).Outcome);
        RemoteGuildConsumer bob = Consumer("bob");
        Assert.Equal("Changed", (await terminal.ExecuteAsync(bob, CreateFor(bob, "00000000-0000-0000-0000-000000000024"), default)).Outcome);

        var unknownTransport = new FakeTransport { CreateAsyncImpl = request => Task.FromResult(Fail("Unavailable", request.OperationId)) };
        var unknown = new RemoteGuildCoordinator(unknownTransport, new RemoteGuildCoordinatorOptions(MaximumTrackedUsers: 1));
        Assert.Equal("Unavailable", (await unknown.ExecuteAsync(Consumer(), Create(), default)).Outcome);
        Assert.Equal("Busy", (await unknown.ExecuteAsync(bob, CreateFor(bob, "00000000-0000-0000-0000-000000000024"), default)).Outcome);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var queuedTransport = new FakeTransport { CreateAsyncImpl = async request => { if (Interlocked.Increment(ref calls) == 1) { started.TrySetResult(); await release.Task; } return ChangedFor(request.UserId, request.OperationId); } };
        var queuedCoordinator = new RemoteGuildCoordinator(queuedTransport, new RemoteGuildCoordinatorOptions(MaximumTrackedUsers: 1));
        Task<GuildResponse> running = queuedCoordinator.ExecuteAsync(Consumer(), Create(), default);
        await started.Task;
        Task<GuildResponse> waiting = queuedCoordinator.ExecuteAsync(Consumer(), Create("00000000-0000-0000-0000-000000000025"), default);
        release.TrySetResult();
        Assert.Equal("Changed", (await running).Outcome); Assert.Equal("Changed", (await waiting).Outcome);
        Assert.Equal(2, calls);
        Assert.Equal("Changed", (await queuedCoordinator.ExecuteAsync(bob, CreateFor(bob, "00000000-0000-0000-0000-000000000024"), default)).Outcome);
    }

    private static RemoteGuildConsumer Consumer() => new("alice", Auth, 1, 1, Claim, "gateway", 1);
    private static RemoteGuildConsumer Consumer(string userId) => Consumer() with { UserId = userId };
    private static GuildCommandRequest Create(string operation = Operation) => new() { ProtocolVersion = 2, UserId = "alice", SessionEpoch = 1, AuthSessionId = Auth, ConsumerEpoch = 1, ConsumerClaimId = Claim, GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 1, OperationId = operation, Operation = "Create", Name = "Guild" };
    private static GuildCommandRequest CreateFor(RemoteGuildConsumer consumer, string operation) => new() { ProtocolVersion = 2, UserId = consumer.UserId, SessionEpoch = consumer.SessionEpoch, AuthSessionId = consumer.AuthSessionId, ConsumerEpoch = consumer.ConsumerEpoch, ConsumerClaimId = consumer.ConsumerClaimId, GatewayInstanceId = consumer.GatewayInstanceId, RoutingOwnerFencingToken = consumer.RoutingOwnerFencingToken, OperationId = operation, Operation = "Create", Name = "Guild" };
    private static GuildResponse Changed(string operation) => new() { Outcome = "Changed", Recorded = true, OperationId = operation, GuildId = "guild", GuildName = "Guild", MasterUserId = "alice", Revision = 1, Members = [new GuildContractMember { UserId = "alice", JoinOrder = 1 }] };
    private static GuildResponse ChangedFor(string userId, string operation) => new() { Outcome = "Changed", Recorded = true, OperationId = operation, GuildId = "guild", GuildName = "Guild", MasterUserId = userId, Revision = 1, Members = [new GuildContractMember { UserId = userId, JoinOrder = 1 }] };
    private static GuildResponse Accepted(string operation) => new() { Outcome = "Changed", Recorded = true, OperationId = operation, GuildId = "guild", GuildName = "Guild", MasterUserId = "master", Revision = 2, Members = [new GuildContractMember { UserId = "master", JoinOrder = 1 }, new GuildContractMember { UserId = "alice", JoinOrder = 2 }] };
    private static GuildResponse Fail(string outcome, string operation) => new() { Outcome = outcome, OperationId = operation };

    private sealed class FakeTransport : IRemoteGuildTransport
    {
        internal Queue<GuildResponse> CreateResponses = new();
        internal Queue<GuildResponse> AcceptResponses = new();
        internal int CreateCalls;
        internal Func<GuildCommandRequest, Task<GuildResponse>>? CreateAsyncImpl;
        internal List<GuildCommandRequest> Creates = [];
        public Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken cancellationToken) { CreateCalls++; Creates.Add(Clone(request)); return CreateAsyncImpl?.Invoke(request) ?? Task.FromResult(CreateResponses.Dequeue()); }
        public Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(AcceptResponses.Dequeue());
        public Task<GuildResponse> LeaveAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(Fail("InvalidState", request.OperationId));
        public Task<GuildResponse> KickAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(Fail("InvalidState", request.OperationId));
        public Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken cancellationToken) => Task.FromResult(Fail("NotRecorded", request.OperationId));
        public Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken cancellationToken) => Task.FromResult(Fail("InvalidState", string.Empty));
        public Task<GuildResponse> InviteEligibilityAsync(GuildReadRequest request, CancellationToken cancellationToken) => Task.FromResult(Fail("InvalidState", string.Empty));
        private static GuildCommandRequest Clone(GuildCommandRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, OperationId = r.OperationId, Operation = r.Operation, Name = r.Name, GuildId = r.GuildId, FromUserId = r.FromUserId, InviteRevision = r.InviteRevision, TargetUserId = r.TargetUserId };
    }
}
