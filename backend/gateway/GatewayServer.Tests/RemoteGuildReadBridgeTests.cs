using System.Runtime.CompilerServices;
using GatewayServer;
using LiteNetLib;
using Seamless.Progression;
using ContractGuildMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer.Tests;

public sealed class RemoteGuildReadBridgeTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";

    [Fact]
    public async Task OwnSnapshotSuccessUnknownAndStaleConsumerAreFenced()
    {
        var transport = new Transport();
        transport.OwnResponses.Enqueue(Own("alice", 2));
        transport.OwnResponses.Enqueue(Fail("Unavailable"));
        transport.OwnResponses.Enqueue(Own("alice", 3));
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
        GatewaySession session = Session("alice");

        Assert.True(bridge.TryBeginOwnSnapshot(session));
        RemoteGuildReadCompletion success = await WaitAsync(bridge);
        Assert.True(success.TryApplyOwnSnapshot(session)); success.Dispose();
        Assert.Equal(2, session.RemoteGuildSnapshot!.Revision);

        Assert.True(bridge.TryBeginOwnSnapshot(session));
        RemoteGuildReadCompletion unknown = await WaitAsync(bridge);
        Assert.False(unknown.TryApplyOwnSnapshot(session)); unknown.Dispose();
        Assert.Equal(2, session.RemoteGuildSnapshot!.Revision);

        Assert.True(bridge.TryBeginOwnSnapshot(session));
        RemoteGuildReadCompletion stale = await WaitAsync(bridge);
        session.RemoteGuildConsumer = null;
        Assert.False(stale.TryApplyOwnSnapshot(session)); stale.Dispose(); bridge.Dispose();
    }

    [Fact]
    public async Task GuildChangedHintRequeriesOwnSnapshotAndSameCanonicalStateIsExactNoop()
    {
        var transport = new Transport();
        transport.OwnResponses.Enqueue(Own("alice", 4));
        transport.OwnResponses.Enqueue(Own("alice", 4, "Ok", false, string.Empty));
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
        GatewaySession session = Session("alice");
        Assert.True(bridge.TryBeginOwnSnapshot(session));
        RemoteGuildReadCompletion first = await WaitAsync(bridge); Assert.True(first.TryApplyOwnSnapshot(session)); first.Dispose();
        RemoteGuildSnapshot canonical = session.RemoteGuildSnapshot!;
        Assert.True(bridge.TryBeginGuildChangedHint(session));
        RemoteGuildReadCompletion hint = await WaitAsync(bridge); Assert.True(hint.TryApplyOwnSnapshot(session)); hint.Dispose();
        Assert.Equal(2, transport.OwnCalls);
        Assert.Same(canonical, session.RemoteGuildSnapshot);
        bridge.Dispose();
    }

    [Fact]
    public async Task CurrentHintEmptyInvalidStateClearsCacheButBusyUnavailableAndStaleConsumerHoldIt()
    {
        var transport = new Transport();
        transport.OwnResponses.Enqueue(Own("alice", 8));
        transport.OwnResponses.Enqueue(Fail("Busy"));
        transport.OwnResponses.Enqueue(Fail("Unavailable"));
        transport.OwnResponses.Enqueue(Fail("InvalidState"));
        transport.OwnResponses.Enqueue(Fail("InvalidState"));
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
        GatewaySession session = Session("alice");

        Assert.True(bridge.TryBeginOwnSnapshot(session));
        RemoteGuildReadCompletion initial = await WaitAsync(bridge); Assert.True(initial.TryApplyOwnSnapshot(session)); initial.Dispose();
        RemoteGuildSnapshot cached = session.RemoteGuildSnapshot!;

        Assert.True(bridge.TryBeginOwnSnapshot(session));
        RemoteGuildReadCompletion busy = await WaitAsync(bridge); Assert.False(busy.TryApplyOwnSnapshot(session)); busy.Dispose();
        Assert.Same(cached, session.RemoteGuildSnapshot);

        Assert.True(bridge.TryBeginOwnSnapshot(session));
        RemoteGuildReadCompletion unavailable = await WaitAsync(bridge); Assert.False(unavailable.TryApplyOwnSnapshot(session)); unavailable.Dispose();
        Assert.Same(cached, session.RemoteGuildSnapshot);

        // A leave/kick GuildChanged hint is only a trigger to requery.  A current,
        // legal empty answer clears the old cache rather than treating the hint as state.
        Assert.True(bridge.TryBeginGuildChangedHint(session));
        RemoteGuildReadCompletion absent = await WaitAsync(bridge); Assert.True(absent.TryApplyOwnSnapshot(session)); absent.Dispose();
        Assert.Null(session.RemoteGuildSnapshot);

        Assert.True(RemoteGuildWire.TryInstallSnapshot(session, Own("alice", 9)));
        RemoteGuildSnapshot later = session.RemoteGuildSnapshot!;
        Assert.True(bridge.TryBeginGuildChangedHint(session));
        RemoteGuildReadCompletion stale = await WaitAsync(bridge);
        session.RemoteGuildConsumer = null;
        Assert.False(stale.TryApplyOwnSnapshot(session)); stale.Dispose();
        Assert.Same(later, session.RemoteGuildSnapshot);
        bridge.Dispose();
    }

    [Fact]
    public async Task EligibilityIssuesThenPublishesFullDeliveryAndConcurrentReplacementProtectsOldResponse()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryGuildInviteStore();
        var firstTransport = new Transport(); var secondTransport = new Transport();
        firstTransport.EligibilityResponses.Enqueue(Eligibility("alice", "guild-a", "A"));
        secondTransport.EligibilityResponses.Enqueue(Eligibility("bob", "guild-b", "B"));
        var firstBridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(firstTransport), store);
        var secondBridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(secondTransport), store);
        GatewaySession alice = Session("alice"); GatewaySession bob = Session("bob");
        var packet = new GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "target" };
        Assert.True(firstBridge.TryBeginInviteEligibility(alice, packet)); Assert.True(secondBridge.TryBeginInviteEligibility(bob, packet));
        RemoteGuildReadCompletion a = await WaitAsync(firstBridge); RemoteGuildReadCompletion b = await WaitAsync(secondBridge);
        var deliveries = new List<GuildInviteDelivery2Packet>();
        var deliveryGate = new object();
        await Task.WhenAll(
            Task.Run(() => Assert.True(a.TryIssueAndPublishInvite(alice, store, now, TimeSpan.FromMinutes(1), packet => { lock (deliveryGate) deliveries.Add(packet); }))),
            Task.Run(() => Assert.True(b.TryIssueAndPublishInvite(bob, store, now, TimeSpan.FromMinutes(1), packet => { lock (deliveryGate) deliveries.Add(packet); }))));
        a.Dispose(); b.Dispose();
        Assert.Equal(2, deliveries.Count);
        GuildInviteDelivery2Packet old = deliveries.OrderBy(item => item.InviteRevision).First();
        GuildInviteDelivery2Packet current = deliveries.OrderBy(item => item.InviteRevision).Last();
        var declineBridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(new Transport()), store);
        GatewaySession target = Session("target");
        Assert.False(declineBridge.TryDecline(target, new GuildDeclineInviteRequest2Packet { ProtocolVersion = 2, GuildId = old.GuildId, FromUserId = old.FromUserId, InviteRevision = old.InviteRevision }));
        Assert.True(store.TryGet("target", now, out GuildInviteRecord offered));
        Assert.Equal(current.InviteRevision, offered.Revision);
        Assert.Equal(current.GuildId, offered.GuildId);
        firstBridge.Dispose(); secondBridge.Dispose(); declineBridge.Dispose();
    }

    [Fact]
    public async Task ActualSeamDeliveryPreservesRevisionAboveJavaScriptSafeInteger()
    {
        DateTime now = DateTime.UtcNow;
        var store = new LargeRevisionStore(9_007_199_254_740_993);
        var transport = new Transport(); transport.EligibilityResponses.Enqueue(Eligibility("alice", "guild", "Guild"));
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), store);
        GatewaySession session = Session("alice");
        Assert.True(bridge.TryBeginInviteEligibility(session, new GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "target" }));
        RemoteGuildReadCompletion completion = await WaitAsync(bridge);
        GuildInviteDelivery2Packet? delivered = null;
        Assert.True(completion.TryIssueAndPublishInvite(session, store, now, TimeSpan.FromMinutes(1), packet => delivered = packet));
        Assert.NotNull(delivered); Assert.Equal(9_007_199_254_740_993, delivered!.InviteRevision);
        completion.Dispose(); bridge.Dispose();
    }

    [Fact]
    public async Task EligibilityRejectedOrUnknownHasNoIssuePublishOrDelivery()
    {
        DateTime now = DateTime.UtcNow;
        var store = new CountingStore(); var transport = new Transport();
        transport.EligibilityResponses.Enqueue(Fail("InvalidState")); transport.EligibilityResponses.Enqueue(Fail("Unavailable"));
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), store); GatewaySession session = Session("alice");
        for (int i = 0; i < 2; i++)
        {
            Assert.True(bridge.TryBeginInviteEligibility(session, new GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "target" }));
            RemoteGuildReadCompletion completion = await WaitAsync(bridge);
            Assert.False(completion.TryIssueAndPublishInvite(session, store, now, TimeSpan.FromMinutes(1), _ => throw new Xunit.Sdk.XunitException("publish")));
            completion.Dispose();
        }
        Assert.Equal(0, store.IssueCalls); bridge.Dispose();
    }

    [Fact]
    public void DeclineIsExactAndCannotDestroyPendingAcceptance()
    {
        DateTime now = DateTime.UtcNow;
        var store = new InMemoryGuildInviteStore();
        Assert.True(store.TryIssue("target", "guild", "master", now.AddMinutes(1), now, out GuildInviteRecord invite, out _));
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(new Transport()), store); GatewaySession target = Session("target");
        Assert.False(bridge.TryDecline(target, new GuildDeclineInviteRequest2Packet { ProtocolVersion = 2, GuildId = "other", FromUserId = invite.FromUserId, InviteRevision = invite.Revision }));
        Assert.True(bridge.TryDecline(target, new GuildDeclineInviteRequest2Packet { ProtocolVersion = 2, GuildId = invite.GuildId, FromUserId = invite.FromUserId, InviteRevision = invite.Revision }));
        Assert.True(store.TryIssue("target", "guild", "master", now.AddMinutes(1), now, out invite, out _));
        Assert.True(store.TryClaimAcceptance("target", invite.GuildId, invite.FromUserId, invite.Revision, Auth, "00000000-0000-0000-0000-000000000013", now, out _));
        Assert.False(bridge.TryDecline(target, new GuildDeclineInviteRequest2Packet { ProtocolVersion = 2, GuildId = invite.GuildId, FromUserId = invite.FromUserId, InviteRevision = invite.Revision }));
        Assert.True(store.TryGetPendingAcceptance("target", Auth, "00000000-0000-0000-0000-000000000013", out _));
        bridge.Dispose();
    }

    [Fact]
    public async Task LatePeerGenerationOwnerOrConsumerPublishesNothing()
    {
        DateTime now = DateTime.UtcNow;
        foreach (Action<GatewaySession> invalidate in new Action<GatewaySession>[]
                 { session => SetPeer(session, Peer()), session => session.RemoteAttemptGeneration++, session => session.OwnershipFencingToken++, session => session.RemoteGuildConsumer = null })
        {
            var store = new CountingStore(); var transport = new Transport(); transport.EligibilityResponses.Enqueue(Eligibility("alice", "guild", "Guild"));
            var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), store); GatewaySession session = Session("alice");
            Assert.True(bridge.TryBeginInviteEligibility(session, new GuildInviteRequest2Packet { ProtocolVersion = 2, TargetUserId = "target" }));
            RemoteGuildReadCompletion completion = await WaitAsync(bridge); invalidate(session);
            Assert.False(completion.TryIssueAndPublishInvite(session, store, now, TimeSpan.FromMinutes(1), _ => throw new Xunit.Sdk.XunitException("publish")));
            Assert.Equal(0, store.IssueCalls); completion.Dispose(); bridge.Dispose();
        }
    }

    [Fact]
    public async Task FiniteReadAdmissionAndDisposeReleasePermits()
    {
        var transport = new BlockingTransport();
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
        for (int i = 0; i < RemoteGuildReadBridge.MaximumMainLoopCompletions; i++) Assert.True(bridge.TryBeginOwnSnapshot(Session("u" + i)));
        Assert.False(bridge.TryBeginOwnSnapshot(Session("overflow")));
        bridge.Dispose(); transport.Release.TrySetResult();
        await WaitForAsync(() => bridge.OutstandingCompletionPermits == 0);
    }

    [Fact]
    public void DisposeBeforeReadWorkerStartsDoesNotQuery()
    {
        var transport = new Transport(); transport.OwnResponses.Enqueue(Own("alice", 1));
        var bridge = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore());
        bridge.BeforeWorkerStart = bridge.Dispose;
        Assert.False(bridge.TryBeginOwnSnapshot(Session("alice")));
        Assert.Equal(0, transport.OwnCalls); Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task CompletedMutationsTransferSharedPermitIntoPostCommandReadUntilCallbackReleases()
    {
        var transport = new PostCommandTransport();
        var budget = new RemoteGuildOperationBudget(32);
        var mutations = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore(), budget);
        var reads = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore(), budget);
        var postReadCompletions = new List<RemoteGuildReadCompletion>();
        for (int i = 0; i < 32; i++)
        {
            GatewaySession session = Session("u" + i);
            Assert.True(mutations.TryBegin(session, Create(session.UserId, i + 100), DateTime.UtcNow));
            RemoteGuildGatewayCompletion mutation = await WaitAsync(mutations);
            Assert.True(mutation.CanApplyTo(session));
            Action? transferredRelease = mutation.DetachRelease();
            Assert.NotNull(transferredRelease);
            Assert.True(reads.TryBeginPostCommandOwnSnapshot(session, mutation.Command, mutation.Response,
                mutation.AcceptanceClaim, transferredRelease!));
            mutation.Dispose();
            postReadCompletions.Add(await WaitAsync(reads));
            Assert.Equal(i + 1, budget.Count);
        }
        Assert.Equal(32, budget.Count);
        Assert.False(mutations.TryBegin(Session("overflow"), Create("overflow", 200), DateTime.UtcNow));
        postReadCompletions[0].Dispose();
        Assert.Equal(31, budget.Count);
        GatewaySession failedTransfer = Session("failed-transfer");
        Assert.True(mutations.TryBegin(failedTransfer, Create(failedTransfer.UserId, 201), DateTime.UtcNow));
        RemoteGuildGatewayCompletion failedMutation = await WaitAsync(mutations);
        Action failedRelease = Assert.IsType<Action>(failedMutation.DetachRelease());
        reads.BeforeWorkerStart = () => throw new InvalidOperationException("admission hook");
        Assert.False(reads.TryBeginPostCommandOwnSnapshot(failedTransfer, failedMutation.Command, failedMutation.Response,
            failedMutation.AcceptanceClaim, failedRelease));
        failedRelease();
        failedMutation.Dispose();
        reads.BeforeWorkerStart = null;
        Assert.Equal(31, budget.Count);
        Assert.True(mutations.TryBegin(Session("new"), Create("new", 202), DateTime.UtcNow));
        (await WaitAsync(mutations)).Dispose();
        foreach (RemoteGuildReadCompletion completion in postReadCompletions.Skip(1)) completion.Dispose();
        Assert.Equal(0, budget.Count);
        reads.Dispose(); mutations.Dispose();
    }

    [Fact]
    public void DetachedReleaseLeaseIsSingleUseEvenWhenItsCallbackThrows()
    {
        int releases = 0;
        RemoteGuildGatewayCompletion completion = Completion(() =>
        {
            releases++;
            throw new InvalidOperationException("release callback");
        });
        Action release = Assert.IsType<Action>(completion.DetachRelease());
        Assert.Throws<InvalidOperationException>(release);
        release();
        completion.Dispose();
        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task TransferredReleaseLeaseIsSingleUseWhenReadBridgeOrRuntimeDisposes()
    {
        foreach (bool disposeRuntime in new[] { false, true })
        {
            var transport = new PostCommandTransport();
            var budget = new RemoteGuildOperationBudget(1);
            var mutations = new RemoteGuildGatewayBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore(), budget);
            var reads = new RemoteGuildReadBridge(new RemoteGuildCoordinator(transport), new InMemoryGuildInviteStore(), budget);
            GatewaySession session = Session(disposeRuntime ? "runtime-dispose" : "read-dispose");
            Assert.True(mutations.TryBegin(session, Create(session.UserId, disposeRuntime ? 203 : 204), DateTime.UtcNow));
            RemoteGuildGatewayCompletion mutation = await WaitAsync(mutations);
            Action release = Assert.IsType<Action>(mutation.DetachRelease());
            Assert.True(reads.TryBeginPostCommandOwnSnapshot(session, mutation.Command, mutation.Response, mutation.AcceptanceClaim, release));
            mutation.Dispose();
            if (disposeRuntime) mutations.Dispose();
            reads.Dispose();
            release();
            Assert.Equal(0, budget.Count);
            mutations.Dispose();
        }
    }

    private static GatewaySession Session(string user, NetPeer? peer = null) => new()
    {
        SessionId = user + "-session", UserId = user, ClientPeer = peer ?? Peer(), CurrentZoneId = -1, OwnershipFencingToken = 7,
        RemoteAttemptGeneration = 2, RemoteGuildConsumer = new RemoteGuildConsumer(user, Auth, 1, 1, Claim, "gateway", 7)
    };
    private static NetPeer Peer() => (NetPeer)RuntimeHelpers.GetUninitializedObject(typeof(NetPeer));
    private static void SetPeer(GatewaySession session, NetPeer peer)
        => typeof(GatewaySession).GetField("<ClientPeer>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(session, peer);
    private static GuildResponse Own(string user, long revision, string outcome = "Ok", bool recorded = false, string operation = "") => new()
    { Outcome = outcome, Recorded = recorded, OperationId = operation, GuildId = "guild", GuildName = "Guild", MasterUserId = user, Revision = revision, Members = [new ContractGuildMember { UserId = user, JoinOrder = 1 }] };
    private static GuildResponse Eligibility(string user, string guild, string name) => new()
    { Outcome = "Changed", GuildId = guild, GuildName = name, MasterUserId = user, Revision = 1 };
    private static GuildResponse Fail(string outcome) => new() { Outcome = outcome };
    private static GuildCommandRequest Create(string user, int operation) => new()
    { ProtocolVersion = 2, UserId = user, SessionEpoch = 1, AuthSessionId = Auth, ConsumerEpoch = 1, ConsumerClaimId = Claim,
        GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 7, OperationId = $"00000000-0000-0000-0000-{operation:D12}", Operation = "Create", Name = "Guild" };
    private static async Task<RemoteGuildReadCompletion> WaitAsync(RemoteGuildReadBridge bridge)
    { for (int i = 0; i < 200; i++) { if (bridge.TryDequeue(out RemoteGuildReadCompletion? completion)) return completion!; await Task.Delay(5); } throw new TimeoutException(); }
    private static async Task<RemoteGuildGatewayCompletion> WaitAsync(RemoteGuildGatewayBridge bridge)
    { for (int i = 0; i < 200; i++) { if (bridge.TryDequeue(out RemoteGuildGatewayCompletion? completion)) return completion!; await Task.Delay(5); } throw new TimeoutException(); }
    private static RemoteGuildGatewayCompletion Completion(Action release)
    {
        GatewaySession session = Session("lease");
        return new RemoteGuildGatewayCompletion(session, new NetPeerIdentity(session.ClientPeer), session.RemoteAttemptGeneration,
            session.OwnershipFencingToken, session.RemoteGuildConsumer ?? throw new InvalidOperationException(), Create(session.UserId, 205), null, false, Fail("Unavailable"), release);
    }
    private static async Task WaitForAsync(Func<bool> predicate)
    { for (int i = 0; i < 200 && !predicate(); i++) await Task.Delay(5); Assert.True(predicate()); }

    private class Transport : IRemoteGuildTransport
    {
        internal Queue<GuildResponse> OwnResponses { get; } = new(); internal Queue<GuildResponse> EligibilityResponses { get; } = new(); internal int OwnCalls;
        public Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
        public Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
        public Task<GuildResponse> LeaveAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
        public Task<GuildResponse> KickAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
        public Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("NotRecorded"));
        public virtual Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken ct) { OwnCalls++; return Task.FromResult(OwnResponses.Dequeue()); }
        public virtual Task<GuildResponse> InviteEligibilityAsync(GuildReadRequest request, CancellationToken ct) => Task.FromResult(EligibilityResponses.Dequeue());
    }
    private sealed class BlockingTransport : Transport
    {
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken ct) { await Release.Task; return Own(request.UserId, 1); }
    }
    private sealed class PostCommandTransport : IRemoteGuildTransport
    {
        public Task<GuildResponse> CreateAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(new GuildResponse
        { Outcome = "Changed", Recorded = true, OperationId = request.OperationId, GuildId = "guild", GuildName = "Guild",
            MasterUserId = request.UserId, Revision = 1, Members = [new ContractGuildMember { UserId = request.UserId, JoinOrder = 1 }] });
        public Task<GuildResponse> AcceptInviteAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
        public Task<GuildResponse> LeaveAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
        public Task<GuildResponse> KickAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
        public Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken ct) => Task.FromResult(Fail("NotRecorded"));
        public Task<GuildResponse> OwnSnapshotAsync(GuildReadRequest request, CancellationToken ct) => Task.FromResult(Own(request.UserId, 1));
        public Task<GuildResponse> InviteEligibilityAsync(GuildReadRequest request, CancellationToken ct) => Task.FromResult(Fail("InvalidState"));
    }
    private class CountingStore : IGuildInviteStore
    {
        protected readonly InMemoryGuildInviteStore Inner = new(); internal int IssueCalls;
        public bool TryGet(string u, DateTime n, out GuildInviteRecord i) => Inner.TryGet(u, n, out i);
        public virtual bool TryIssue(string u, string g, string f, DateTime e, DateTime n, out GuildInviteRecord i, out GuildInviteRecord? r) { IssueCalls++; return Inner.TryIssue(u, g, f, e, n, out i, out r); }
        public bool TryConsume(string u, string g, long r, DateTime n, out GuildInviteRecord i) => Inner.TryConsume(u, g, r, n, out i);
        public bool TryRemove(string u, long r) => Inner.TryRemove(u, r);
        public bool TryRemoveExact(string u, string g, string f, long r) => Inner.TryRemoveExact(u, g, f, r);
        public bool TryClaimAcceptance(string u, string g, string f, long r, string a, string o, DateTime n, out GuildInviteAcceptanceClaim c) => Inner.TryClaimAcceptance(u, g, f, r, a, o, n, out c);
        public bool TryCompleteAcceptance(GuildInviteAcceptanceClaim c) => Inner.TryCompleteAcceptance(c);
        public bool TryGetPendingAcceptance(string u, string a, string o, out GuildInviteAcceptanceClaim c) => Inner.TryGetPendingAcceptance(u, a, o, out c);
    }
    private sealed class LargeRevisionStore(long revision) : CountingStore
    {
        public override bool TryIssue(string u, string g, string f, DateTime e, DateTime n, out GuildInviteRecord i, out GuildInviteRecord? r)
        { IssueCalls++; i = new GuildInviteRecord(g, f, e, revision); r = null; return true; }
    }
}
