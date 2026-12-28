using GatewayServer;
using Seamless.Progression;
using ContractGuildMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer.Tests;

public sealed class RemoteGuildGatewayBridgeTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";
    private const string CreateId = "00000000-0000-0000-0000-000000000013";

    [Fact]
    public async Task FourDurableOperationsFreezeStableUuidReplayAndRejectPayloadConflict()
    {
        foreach (string operation in new[] { "Create", "Leave", "Kick" })
        {
            var transport = new Transport();
            var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
            GatewaySession session = Session();
            GuildCommandRequest command = Command(operation, CreateId);
            Assert.True(bridge.TryBegin(session, command, DateTime.UtcNow));
            command.TargetUserId = "tampered";
            Assert.False(bridge.TryBegin(session, command, DateTime.UtcNow));
            (await WaitAsync(bridge)).Dispose();
            Assert.True(bridge.TryBegin(session, Command(operation, CreateId), DateTime.UtcNow));
            (await WaitAsync(bridge)).Dispose();
            bridge.Dispose();
        }
    }

    [Fact]
    public async Task AcceptanceCleanupIsDeferredUntilTheFencedPostCommandRead()
    {
        DateTime now = DateTime.UtcNow;
        var store = new ToggleCompletionStore { Complete = false };
        Assert.True(store.TryIssue("alice", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord offer, out _));
        var first = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(new Transport()), store);
        GatewaySession session = Session();
        Assert.True(first.TryBeginAccept(session, new GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = CreateId, GuildId = "other", FromUserId = offer.FromUserId, InviteRevision = offer.Revision }, now));
        (await WaitAsync(first)).Dispose();
        Assert.True(first.TryBeginAccept(session, new GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = CreateId, GuildId = offer.GuildId, FromUserId = offer.FromUserId, InviteRevision = offer.Revision }, now));
        Assert.True(first.TryBeginAccept(session, new GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = CreateId, GuildId = offer.GuildId, FromUserId = offer.FromUserId, InviteRevision = offer.Revision }, now));
        RemoteGuildGatewayCompletion unknown = await WaitAsync(first);
        Assert.Equal("Changed", unknown.Response.Outcome);
        Assert.False(unknown.ClaimCompleted);
        Assert.True(store.TryGetPendingAcceptance("alice", Auth, CreateId, out _));
        unknown.Dispose(); first.Dispose();

        store.Complete = true;
        var retry = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(new Transport()), store);
        GatewaySession readmitted = Session(epoch: 2);
        // The store's pending claim, not packet data, is the authority on the retry.
        Assert.True(retry.TryBeginAccept(readmitted, new GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = CreateId, GuildId = "guild", FromUserId = "master", InviteRevision = offer.Revision }, now));
        RemoteGuildGatewayCompletion completed = await WaitAsync(retry);
        Assert.False(completed.ClaimCompleted);
        Assert.Equal("Changed", completed.Response.Outcome);
        completed.Dispose(); retry.Dispose();
    }

    [Fact]
    public async Task RecordedAcceptLookupLeavesAReplacementOfferByteExactAndContinuesItsTerminal()
    {
        DateTime now = DateTime.UtcNow;
        var transport = new Transport { ReplayResponse = new GuildResponse { Outcome = "InvalidState", Recorded = true, OperationId = CreateId } };
        var store = new InMemoryGuildInviteStore();
        using var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), store);
        var replay = new GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = CreateId, GuildId = "guild", FromUserId = "master", InviteRevision = 1 };

        Assert.True(store.TryIssue("alice", "new-guild", "new-master", now.AddMinutes(1), now, out GuildInviteRecord offered, out _));
        Assert.True(bridge.TryBeginAccept(Session(), replay, now));
        using RemoteGuildGatewayCompletion completion = await WaitAsync(bridge);
        Assert.Equal("InvalidState", completion.Response.Outcome);
        Assert.True(RemoteGuildWire.Terminal(completion.Command, completion.Response).Recorded);
        Assert.True(store.TryGet("alice", now, out GuildInviteRecord unchanged));
        Assert.Equal(offered, unchanged);
        Assert.Equal(1, transport.ReplayCalls);
        Assert.Equal(0, transport.AcceptCalls);
    }

    [Fact]
    public async Task MissingInviteReplaysARecordedBusinessTerminalWithoutRecreatingTheInvite()
    {
        DateTime now = DateTime.UtcNow;
        var transport = new Transport { ReplayResponse = new GuildResponse { Outcome = "InvalidState", Recorded = true, OperationId = CreateId } };
        var store = new InMemoryGuildInviteStore();
        using var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), store);
        var replay = new GuildAcceptInviteRequest2Packet { ProtocolVersion = 2, CanonicalOperationId = CreateId, GuildId = "guild", FromUserId = "master", InviteRevision = 1 };

        Assert.True(bridge.TryBeginAccept(Session(), replay, now));
        using RemoteGuildGatewayCompletion completion = await WaitAsync(bridge);
        Assert.Equal("InvalidState", completion.Response.Outcome);
        Assert.True(completion.Response.Recorded);
        Assert.Equal(1, transport.ReplayCalls);
        Assert.Equal(0, transport.AcceptCalls);
        Assert.False(store.TryGet("alice", now, out _));
    }

    [Fact]
    public void InviteDeliveryPreservesLargeRevisionAndReplacementDeclineIsExact()
    {
        var store = new InMemoryGuildInviteStore();
        DateTime now = DateTime.UtcNow;
        for (int i = 0; i < 60; i++) Assert.True(store.TryIssue("target", "g" + i, "from", now.AddMinutes(1), now, out _, out _));
        Assert.True(store.TryIssue("target", "current", "from", now.AddMinutes(1), now, out GuildInviteRecord issued, out GuildInviteRecord? replaced));
        Assert.NotNull(replaced);
        const long largeRevision = 9_007_199_254_740_993;
        var packet = new GuildInviteDelivery2Packet { ProtocolVersion = 2, GuildId = issued.GuildId, FromUserId = issued.FromUserId, InviteRevision = largeRevision };
        Assert.Equal(largeRevision, packet.InviteRevision);
        Assert.False(store.TryRemove("target", replaced!.Value.Revision));
        Assert.True(store.TryRemove("target", issued.Revision));
    }

    [Fact]
    public void StateFramesAreOrderedBoundedAndSequenceOverflowFailsClosed()
    {
        GatewaySession session = Session();
        GuildResponse snapshot = Snapshot(3);
        Assert.True(RemoteGuildWire.TryInstallSnapshot(session, snapshot));
        Assert.True(RemoteGuildWire.TryCreateStateFrames(session, session.RemoteGuildSnapshot!, user => ("zone-" + user, true), out IReadOnlyList<object> frames));
        Assert.Collection(frames,
            packet => Assert.IsType<GuildState2BeginPacket>(packet),
            packet => Assert.Equal(0, Assert.IsType<GuildState2MemberPacket>(packet).MemberIndex),
            packet => Assert.Equal(1, Assert.IsType<GuildState2MemberPacket>(packet).MemberIndex),
            packet => Assert.Equal(2, Assert.IsType<GuildState2MemberPacket>(packet).MemberIndex),
            packet => Assert.IsType<GuildState2EndPacket>(packet));
        session.RemoteGuildBatchSequence = long.MaxValue;
        Assert.False(RemoteGuildWire.TryCreateStateFrames(session, session.RemoteGuildSnapshot!, _ => (string.Empty, false), out _));
        GuildResponse tooMany = Snapshot(51);
        GatewaySession oversized = Session();
        Assert.False(RemoteGuildWire.TryInstallSnapshot(oversized, tooMany));
    }

    [Fact]
    public async Task LatePeerGenerationOwnerAndConsumerCannotApplyOrPublish()
    {
        var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(new Transport()), new InMemoryGuildInviteStore());
        GatewaySession session = Session();
        Assert.True(bridge.TryBegin(session, Command("Create", CreateId), DateTime.UtcNow));
        RemoteGuildGatewayCompletion completion = await WaitAsync(bridge);
        Assert.True(completion.CanApplyTo(session));
        session.RemoteAttemptGeneration++;
        Assert.False(completion.CanApplyTo(session));
        session.RemoteAttemptGeneration--;
        session.OwnershipFencingToken++;
        Assert.False(completion.CanApplyTo(session));
        session.OwnershipFencingToken--;
        session.RemoteGuildConsumer = null;
        Assert.False(completion.CanApplyTo(session));
        completion.Dispose(); bridge.Dispose();
    }

    [Fact]
    public void CanonicalCacheRejectsStaleRollbacksAndDoesNotStorePresenceOverlay()
    {
        GatewaySession session = Session();
        GuildResponse current = Snapshot(2);
        Assert.True(RemoteGuildWire.TryInstallSnapshot(session, current));
        Assert.False(RemoteGuildWire.TryInstallSnapshot(session, Snapshot(1)));
        GuildResponse ownSnapshot = Snapshot(2); ownSnapshot.Outcome = "Ok"; ownSnapshot.Recorded = false; ownSnapshot.OperationId = string.Empty;
        Assert.True(RemoteGuildWire.TryInstallSnapshot(session, ownSnapshot));
        GuildResponse sameRevisionDifferentCanonical = Snapshot(2); sameRevisionDifferentCanonical.GuildName = "Other";
        Assert.False(RemoteGuildWire.TryInstallSnapshot(session, sameRevisionDifferentCanonical));
        Assert.True(RemoteGuildWire.TryCreateStateFrames(session, session.RemoteGuildSnapshot!, _ => ("live-zone", true), out IReadOnlyList<object> frames));
        Assert.Equal("live-zone", Assert.IsType<GuildState2MemberPacket>(frames[1]).ZoneName);
        Assert.DoesNotContain("live-zone", System.Text.Json.JsonSerializer.Serialize(session.RemoteGuildSnapshot));
    }

    [Fact]
    public async Task FiniteQueueCallbackThrowAndShutdownReleaseEveryPermit()
    {
        var transport = new BlockingTransport();
        var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
        for (int i = 0; i < RemoteGuildGatewayBridge.MaximumMainLoopCompletions; i++)
            Assert.True(bridge.TryBegin(Session("u" + i), Command("Create", Guid.NewGuid().ToString("D"), "u" + i), DateTime.UtcNow));
        Assert.False(bridge.TryBegin(Session("overflow"), Command("Create", Guid.NewGuid().ToString("D"), "overflow"), DateTime.UtcNow));
        transport.Release.TrySetResult();
        await WaitForAsync(() => bridge.QueuedCompletionCount == RemoteGuildGatewayBridge.MaximumMainLoopCompletions);
        bridge.Drain(_ => throw new InvalidOperationException());
        bridge.Dispose();
        await WaitForAsync(() => bridge.OutstandingCompletionPermits == 0);
    }

    [Fact]
    public void DisposeBeforeAcceptClaimDoesNotClaimOrSend()
    {
        DateTime now = DateTime.UtcNow;
        var store = new ToggleCompletionStore();
        Assert.True(store.TryIssue("alice", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord offer, out _));
        var transport = new Transport();
        var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), store);
        bridge.BeforeAcceptClaim = bridge.Dispose;

        Assert.False(bridge.TryBeginAccept(Session(), Accept(offer), now));
        Assert.Equal(0, transport.AcceptCalls);
        Assert.True(store.TryGet("alice", now, out GuildInviteRecord unchanged));
        Assert.Equal(offer, unchanged);
    }

    [Fact]
    public void AcceptClaimExceptionReleasesReservationWithoutHttpCompletionOrOfferMutation()
    {
        DateTime now = DateTime.UtcNow;
        var store = new ToggleCompletionStore { ThrowOnClaim = true };
        Assert.True(store.TryIssue("alice", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord offer, out _));
        var transport = new Transport();
        using var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), store);

        Assert.False(bridge.TryBeginAccept(Session(), Accept(offer), now));
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.Equal(0, bridge.QueuedCompletionCount);
        Assert.Equal(0, transport.AcceptCalls);
        Assert.True(store.TryGet("alice", now, out GuildInviteRecord unchanged));
        Assert.Equal(offer, unchanged);
    }

    [Fact]
    public void DisposeBeforeWorkerAdmissionDoesNotSend()
    {
        var transport = new Transport();
        var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
        bridge.BeforeWorkerStart = bridge.Dispose;

        Assert.False(bridge.TryBegin(Session(), Command("Create", CreateId), DateTime.UtcNow));
        Assert.Equal(0, transport.CreateCalls);
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task LastPermitAcceptRaceClaimsOnlyTheAdmittedOffer()
    {
        DateTime now = DateTime.UtcNow;
        var store = new ToggleCompletionStore();
        var transport = new BlockingTransport();
        var bridge = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), store);
        for (int i = 0; i < RemoteGuildGatewayBridge.MaximumMainLoopCompletions - 1; i++)
            Assert.True(bridge.TryBegin(Session("busy" + i), Command("Create", Guid.NewGuid().ToString("D"), "busy" + i), now));
        Assert.True(store.TryIssue("a", "guild-a", "master", now.AddMinutes(1), now, out GuildInviteRecord a, out _));
        Assert.True(store.TryIssue("b", "guild-b", "master", now.AddMinutes(1), now, out GuildInviteRecord b, out _));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> aAttempt = Task.Run(async () => { await start.Task; return bridge.TryBeginAccept(Session("a"), Accept(a), now); });
        Task<bool> bAttempt = Task.Run(async () => { await start.Task; return bridge.TryBeginAccept(Session("b"), Accept(b), now); });
        start.TrySetResult();
        bool[] attempts = await Task.WhenAll(aAttempt, bAttempt);
        bool first = attempts[0];
        bool second = attempts[1];
        Assert.True(first ^ second);
        string admitted = first ? "a" : "b";
        string rejected = first ? "b" : "a";
        Assert.True(store.TryGetPendingAcceptance(admitted, Auth, CreateId, out _));
        Assert.True(store.TryGet(rejected, now, out _));
        transport.Release.TrySetResult();
        await WaitForAsync(() => bridge.QueuedCompletionCount > 0);
        bridge.Drain(_ => { });
        bridge.Dispose();
    }

    [Fact]
    public async Task CleanupExceptionIsNotAttemptedBeforeTheFencedPostCommandRead()
    {
        DateTime now = DateTime.UtcNow;
        var store = new ToggleCompletionStore { ThrowOnComplete = true };
        Assert.True(store.TryIssue("alice", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord offer, out _));
        var first = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(new Transport()), store);
        Assert.True(first.TryBeginAccept(Session(), Accept(offer), now));
        RemoteGuildGatewayCompletion unknown = await WaitAsync(first);
        Assert.Equal("Changed", unknown.Response.Outcome); Assert.False(unknown.ClaimCompleted);
        unknown.Dispose(); first.Dispose();

        store.ThrowOnComplete = false; store.Complete = true;
        var retry = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(new Transport()), store);
        Assert.True(retry.TryBeginAccept(Session(epoch: 2), Accept(offer), now));
        RemoteGuildGatewayCompletion completed = await WaitAsync(retry);
        Assert.False(completed.ClaimCompleted); Assert.Equal("Changed", completed.Response.Outcome);
        completed.Dispose(); retry.Dispose();
    }

    private static GatewaySession Session(string user = "alice", long epoch = 1) => new()
    {
        SessionId = user + "-session", UserId = user, ClientPeer = null!, CurrentZoneId = -1, OwnershipFencingToken = 7,
        RemoteAttemptGeneration = 2, RemoteGuildConsumer = new RemoteGuildConsumer(user, Auth, epoch, epoch, Claim, "gateway", 7)
    };

    private static GuildCommandRequest Command(string operation, string operationId, string user = "alice") => new()
    {
        ProtocolVersion = 2, UserId = user, SessionEpoch = 1, AuthSessionId = Auth, ConsumerEpoch = 1, ConsumerClaimId = Claim,
        GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 7, OperationId = operationId, Operation = operation,
        Name = operation == "Create" ? "Guild" : string.Empty, TargetUserId = operation == "Kick" ? "target" : string.Empty
    };

    private static GuildAcceptInviteRequest2Packet Accept(GuildInviteRecord offer, string user = "alice") => new()
    { ProtocolVersion = 2, CanonicalOperationId = CreateId, GuildId = offer.GuildId, FromUserId = offer.FromUserId, InviteRevision = offer.Revision };

    private static GuildResponse Snapshot(int revision) => new()
    {
        Outcome = "Changed", Recorded = true, OperationId = CreateId, GuildId = "guild", GuildName = "Guild", MasterUserId = "master",
        Revision = revision, Members = revision == 51
            ? [new ContractGuildMember { UserId = "master", JoinOrder = 1 }, .. Enumerable.Range(1, 50).Select(index => new ContractGuildMember { UserId = "u" + index, JoinOrder = index + 1 })]
            : [new ContractGuildMember { UserId = "master", JoinOrder = 1 }, new ContractGuildMember { UserId = "u1", JoinOrder = 2 }, new ContractGuildMember { UserId = "u0", JoinOrder = 3 }]
    };

    private static async Task<RemoteGuildGatewayCompletion> WaitAsync(RemoteGuildGatewayBridge bridge)
    {
        for (int i = 0; i < 200; i++) { if (bridge.TryDequeue(out RemoteGuildGatewayCompletion? completion)) return completion!; await Task.Delay(5); }
        throw new TimeoutException();
    }
    private static async Task WaitForAsync(Func<bool> predicate)
    {
        for (int i = 0; i < 200 && !predicate(); i++) await Task.Delay(5);
        Assert.True(predicate());
    }

    private class Transport : IRemoteGuildTransport
    {
        internal int CreateCalls { get; private set; }
        internal int AcceptCalls { get; private set; }
        internal int ReplayCalls { get; private set; }
        internal GuildResponse? ReplayResponse { get; init; }
        public virtual Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken _) { CreateCalls++; return Task.FromResult(Changed(request)); }
        public virtual Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken _) { AcceptCalls++; return Task.FromResult(Changed(request)); }
        public Task<GuildResponse> LeaveAsync(GuildCommandRequest request, CancellationToken _) => Task.FromResult(Changed(request));
        public Task<GuildResponse> KickAsync(GuildCommandRequest request, CancellationToken _) => Task.FromResult(Changed(request));
        public Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken _)
        {
            ReplayCalls++;
            return Task.FromResult(ReplayResponse is null ? new GuildResponse { Outcome = "NotRecorded", OperationId = request.OperationId } : GuildProgressClient.Clone(ReplayResponse));
        }
        public Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken _) => Task.FromResult(new GuildResponse { Outcome = "InvalidState" });
        public Task<GuildResponse> InviteEligibilityAsync(GuildReadRequest request, CancellationToken _) => Task.FromResult(new GuildResponse { Outcome = "InvalidState" });
        protected static GuildResponse Changed(GuildCommandRequest r) => new() { Outcome = "Changed", Recorded = true, OperationId = r.OperationId, GuildId = "guild", GuildName = "Guild", MasterUserId = r.Operation == "AcceptInvite" ? "master" : r.UserId, Revision = 1, Members = r.Operation == "AcceptInvite" ? [new() { UserId = "master", JoinOrder = 1 }, new() { UserId = r.UserId, JoinOrder = 2 }] : [new() { UserId = r.UserId, JoinOrder = 1 }] };
    }

    private sealed class BlockingTransport : Transport
    {
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken _) { await Release.Task; return await base.CreateAsync(request, default); }
        public override async Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken _) { await Release.Task; return await base.AcceptInviteAsync(request, default); }
    }

    private sealed class ToggleCompletionStore : IGuildInviteStore
    {
        private readonly InMemoryGuildInviteStore _inner = new();
        internal bool Complete { get; set; }
        internal bool ThrowOnComplete { get; set; }
        internal bool ThrowOnClaim { get; set; }
        public bool TryGet(string u, DateTime n, out GuildInviteRecord i) => _inner.TryGet(u, n, out i);
        public bool TryIssue(string u, string g, string f, DateTime e, DateTime n, out GuildInviteRecord i, out GuildInviteRecord? r) => _inner.TryIssue(u, g, f, e, n, out i, out r);
        public bool TryConsume(string u, string g, long r, DateTime n, out GuildInviteRecord i) => _inner.TryConsume(u, g, r, n, out i);
        public bool TryRemove(string u, long r) => _inner.TryRemove(u, r);
        public bool TryRemoveExact(string u, string g, string f, long r) => _inner.TryRemoveExact(u, g, f, r);
        public bool TryClaimAcceptance(string u, string g, string f, long r, string a, string o, DateTime n, out GuildInviteAcceptanceClaim c)
        {
            if (ThrowOnClaim) throw new InvalidOperationException("claim unavailable");
            return _inner.TryClaimAcceptance(u, g, f, r, a, o, n, out c);
        }
        public bool TryCompleteAcceptance(GuildInviteAcceptanceClaim c)
        {
            if (ThrowOnComplete) throw new InvalidOperationException("cleanup unavailable");
            return Complete && _inner.TryCompleteAcceptance(c);
        }
        public bool TryGetPendingAcceptance(string u, string a, string o, out GuildInviteAcceptanceClaim c) => _inner.TryGetPendingAcceptance(u, a, o, out c);
    }
}
