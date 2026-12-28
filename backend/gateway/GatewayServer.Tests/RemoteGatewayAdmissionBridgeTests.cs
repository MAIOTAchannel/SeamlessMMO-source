extern alias gatewayapp;

using Seamless.Progression;

using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace GatewayServer.Tests;

public sealed class RemoteGatewayAdmissionBridgeTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";

    [Fact]
    public void RemoteProtocolIsACompiledFailClosedStartupGate()
    {
        // gate 2 昇格済み（2026-09-16）。gate は残し、必要 protocol を下回る値では今も Reject する。
        Assert.Equal(2, RemoteProgressProtocolCapability.CurrentClientProgressProtocol);
        Assert.Equal(2, RemoteProgressProtocolCapability.RequiredClientProgressProtocol);
        Assert.False(RemoteProgressProtocolCapability.MustRejectStartup(GatewayProgressMode.Remote));
        Assert.True(RemoteProgressProtocolCapability.MustRejectStartup(GatewayProgressMode.Remote, 1));
    }

    [Fact]
    public async Task SameStableAuthSessionReusesClaimAndInstallsOnlyTheFullConsumerTuple()
    {
        var transport = new FakeTransport();
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), "gateway-a");
        var auth = new RemoteProgressAuthMetadata("alice", Auth, "Alice");
        Assert.True(bridge.TryCreateAdmissionAttempt(auth, 7, 1, "catalog", out RemoteAdmissionAttempt? first));
        Assert.True(bridge.TryCreateAdmissionAttempt(auth, 7, 1, "catalog", out RemoteAdmissionAttempt? retry));
        Assert.NotNull(first);
        Assert.NotNull(retry);
        Assert.Equal(Auth, first!.SessionId);
        Assert.Equal(first.ConsumerClaimId, retry!.ConsumerClaimId);
        Assert.DoesNotContain("RawAuthToken", System.Text.Json.JsonSerializer.Serialize(first));

        Assert.True(bridge.TryBeginAdmission(first, default));
        RemoteAdmissionCompletion completion = await WaitAdmissionAsync(bridge);
        Assert.True(bridge.TryInstallAdmission(completion, out RemoteProgressConsumer consumer));
        Assert.Equal(Auth, consumer.AuthSessionId);
        Assert.Equal(first.ConsumerClaimId, consumer.ConsumerClaimId);
        Assert.Equal(7, consumer.RoutingOwnerFencingToken);

        var forged = completion with
        {
            Result = completion.Result with
            {
                Consumer = consumer with { RoutingOwnerFencingToken = 8 },
                Snapshot = Snapshot(4)
            }
        };
        Assert.False(bridge.TryInstallAdmission(forged, out _));
        completion.Dispose();
    }

    [Fact]
    public async Task RefreshStagesBeforeAckThenInstallsTheImmutableSnapshotOnlyAfterFinalPublish()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryResponse = QueryResponse(5)
        };
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(bridge);
        Assert.True(bridge.TryBeginRefresh(consumer, 5, default));
        RemoteRefreshApply apply = await WaitRefreshApplyAsync(bridge);
        Assert.Equal(0, transport.AckCalls);
        Assert.True(bridge.TryInstallRefresh(apply));
        Assert.True(bridge.TryGetSnapshot(consumer, out PlayerSnapshot? beforePublish));
        Assert.Equal(4, beforePublish!.ProgressRevision);
        RemoteRefreshCompletion refresh = await WaitRefreshCompletionAsync(bridge);
        Assert.Equal("Ok", refresh.Outcome);
        Assert.Equal(1, transport.AckCalls);
        Assert.True(bridge.TryFinalizeRefresh(apply, (_, _) => true));
        Assert.False(bridge.TryFinalizeRefresh(apply, (_, _) => true));
        Assert.True(bridge.TryGetSnapshot(consumer, out PlayerSnapshot? cached));
        Assert.Equal(5, cached!.ProgressRevision);
        Assert.Equal(long.MaxValue - 1, cached.Gold);
        Assert.Equal(long.MaxValue - 2, cached.ClaimedExperience);
        Assert.Equal(long.MaxValue - 3, cached.Status!.Experience);
        cached.ProgressRevision = 999;
        Assert.True(bridge.TryGetSnapshot(consumer, out PlayerSnapshot? reread));
        Assert.Equal(5, reread!.ProgressRevision);
        refresh.Dispose();
    }

    [Fact]
    public async Task RefreshCommitAuthorityAttachesOnlyToTheExactStagedApply()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryResponse = QueryResponse(5)
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(bridge);
        RemoteRefreshApply? exact = null;

        string outcome = await coordinator.RefreshStagedAsync(consumer, 5, (snapshot, _) =>
        {
            exact = new RemoteRefreshApply(consumer, snapshot, 5);
            Assert.True(exact.TryStage(new object(), new object(), 4, 0));
            return Task.FromResult<object?>(exact);
        }, default);

        Assert.Equal("Ok", outcome);
        Assert.NotNull(exact);
        var equivalent = new RemoteRefreshApply(consumer, exact!.Snapshot, exact.RequiredRevision);
        Assert.True(equivalent.TryStage(new object(), exact.SourceIdentity!, exact.SourceRevision, exact.BaselineBatchSequence));
        Assert.False(coordinator.TryAttachRefreshCommit(equivalent));
        Assert.True(coordinator.TryAttachRefreshCommit(exact));
        exact.Dispose();
        Assert.True(coordinator.TryReserveRefresh(consumer, out RemoteProgressCoordinator.RefreshReservationLease? reservation));
        reservation!.Dispose();
    }

    [Fact]
    public async Task ExactApplyAttachmentFailureReleasesThePendingCommit()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryResponse = QueryResponse(5)
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(bridge);
        RemoteRefreshApply? exact = null;

        string outcome = await coordinator.RefreshStagedAsync(consumer, 5, (snapshot, _) =>
        {
            exact = new RemoteRefreshApply(consumer, snapshot, 5);
            Assert.True(exact.TryStage(new object(), new object(), 4, 0));
            return Task.FromResult<object?>(exact);
        }, default);

        Assert.Equal("Ok", outcome);
        Assert.NotNull(exact);
        Assert.True(exact!.TryAttachCommit(new RemoteProgressCoordinator.RefreshCommitLease(coordinator, consumer.UserId, Guid.NewGuid())));
        Assert.False(coordinator.TryAttachRefreshCommit(exact));
        Assert.True(coordinator.TryReserveRefresh(consumer, out RemoteProgressCoordinator.RefreshReservationLease? reservation));
        reservation!.Dispose();
        exact.Dispose();
    }

    [Fact]
    public async Task PendingFinalPublishBlocksNormalCommandAndAdmissionWithoutTransport()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryResponse = QueryResponse(5)
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(bridge);
        RemoteRefreshApply? exact = null;
        Assert.Equal("Ok", await coordinator.RefreshStagedAsync(consumer, 5, (snapshot, _) =>
        {
            exact = new RemoteRefreshApply(consumer, snapshot, 5);
            Assert.True(exact.TryStage(new object(), new object(), 4, 0));
            return Task.FromResult<object?>(exact);
        }, default));
        Assert.True(coordinator.TryAttachRefreshCommit(exact!));

        NormalProgressResponse command = await coordinator.ExecuteAsync(new(consumer, new NormalProgressCommand
        {
            Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 4
        }), default);
        RemoteProgressAdmissionResult admission = await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
            consumer.UserId, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), "gateway-a", 2, 1, "catalog"), default);

        Assert.Equal("Busy", command.Outcome);
        Assert.Equal("Busy", admission.Outcome);
        Assert.Equal(0, transport.CommandCalls);
        Assert.Equal(1, transport.RegisterCalls);
        exact!.Dispose();
        Assert.True(coordinator.TryReserveRefresh(consumer, out RemoteProgressCoordinator.RefreshReservationLease? reservation));
        reservation!.Dispose();
    }

    [Fact]
    public async Task FailedExactCommitRetiresItsPendingToken()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryResponse = QueryResponse(5)
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(bridge);
        RemoteRefreshApply? exact = null;
        Assert.Equal("Ok", await coordinator.RefreshStagedAsync(consumer, 5, (snapshot, _) =>
        {
            exact = new RemoteRefreshApply(consumer, snapshot, 5);
            Assert.True(exact.TryStage(new object(), new object(), 4, 0));
            return Task.FromResult<object?>(exact);
        }, default));
        Assert.True(coordinator.TryAttachRefreshCommit(exact!));
        ReplaceCoordinatorSnapshot(coordinator, consumer.UserId, Snapshot(6));

        Assert.False(exact!.TryCommit());
        Assert.True(coordinator.TryReserveRefresh(consumer, out RemoteProgressCoordinator.RefreshReservationLease? reservation));
        reservation!.Dispose();
        exact.Dispose();
    }

    [Fact]
    public async Task RetiringAConsumerInvalidatesItsPendingFinalCommit()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryResponse = QueryResponse(5)
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(bridge);
        RemoteRefreshApply? exact = null;
        Assert.Equal("Ok", await coordinator.RefreshStagedAsync(consumer, 5, (snapshot, _) =>
        {
            exact = new RemoteRefreshApply(consumer, snapshot, 5);
            Assert.True(exact.TryStage(new object(), new object(), 4, 0));
            return Task.FromResult<object?>(exact);
        }, default));
        Assert.True(coordinator.TryAttachRefreshCommit(exact!));

        Assert.True(coordinator.RetireConsumer(consumer));
        Assert.False(exact!.TryCommit());
        exact.Dispose();
        RemoteProgressAdmissionResult replacement = await coordinator.AdmitAsync(new RemoteProgressAdmissionRequest(
            consumer.UserId, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), "gateway-a", 2, 1, "catalog"), default);
        Assert.Equal("Ok", replacement.Outcome);
        Assert.Equal(2, transport.RegisterCalls);
    }

    [Fact]
    public async Task DisconnectInvalidatesAQueuedFinalCommitAndAllowsReadmission()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryResponse = QueryResponse(5)
        };
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession first = Session();
        Assert.True(lifecycle.TryBeginHello(first, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        Assert.True(lifecycle.TryBeginRefresh(first));
        await WaitForAsync(() => bridge.QueuedRefreshApplies == 1);
        lifecycle.DrainRefreshes((_, _) => new object());
        RemoteRefreshCompletion completion = await WaitRefreshCompletionAsync(bridge);
        Assert.Equal("Ok", completion.Outcome);
        Assert.NotNull(completion.Apply);

        lifecycle.Disconnect(first);
        Assert.False(completion.Apply!.TryCommit());
        completion.Dispose();
        GatewaySession second = Session();
        Assert.True(lifecycle.TryBeginHello(second, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        Assert.NotNull(second.RemoteProgressConsumer);
    }

    [Fact]
    public async Task EmptyOrdinaryPollCompletesAsACleanNoOp()
    {
        var transport = new FakeTransport { ReadResponse = new() { Outcome = "Ok", Events = [] } };
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        PlayerSnapshot source = session.RemoteProgressSnapshot!;

        Assert.True(lifecycle.TryBeginRefresh(session));
        int failures = 0;
        int publishes = 0;
        for (int i = 0; i < 100 && bridge.OutstandingCompletionPermits != 0; i++)
        {
            lifecycle.DrainRefreshCompletions((_, _) => failures++, (_, _, _) => { publishes++; return true; });
            await Task.Delay(5);
        }

        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.Equal(0, failures);
        Assert.Equal(0, publishes);
        Assert.Equal(1, transport.InvalidationReadCalls);
        Assert.Equal(0, transport.QueryCalls);
        Assert.Equal(0, transport.AckCalls);
        Assert.Same(source, session.RemoteProgressSnapshot);
        Assert.Equal(0, session.RemoteBatchSequence);
    }

    [Fact]
    public async Task ImmediateHttpRefreshHoldsGatherFenceUntilMainLoopCompletionIsDisposed()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] },
            QueryRevision = 5
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        using var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        var consumers = new List<RemoteProgressConsumer>();
        for (int i = 0; i < 3; i++) consumers.Add(await AdmitAsync(bridge, AuthFor(i)));
        var gatherFence = new RemoteProgressGatherFence(consumers[0], 1, 1, "frozen");

        foreach (RemoteProgressConsumer consumer in consumers)
            Assert.True(bridge.TryBeginRefresh(consumer, 0, default));
        await WaitForAsync(() => bridge.QueuedRefreshApplies == consumers.Count);
        Assert.Equal(consumers.Count, transport.InvalidationReadCalls);
        Assert.Equal(consumers.Count, transport.QueryCalls);
        Assert.False(coordinator.TryAcquireGatherFence(gatherFence, out _));

        for (int i = 0; i < consumers.Count; i++)
        {
            Assert.True(bridge.TryInstallRefresh(await WaitRefreshApplyAsync(bridge)));
            int expectedAcks = i + 1;
            await WaitForAsync(() => transport.AckCalls == expectedAcks);
        }
        Assert.False(coordinator.TryAcquireGatherFence(gatherFence, out _));

        var completions = new List<RemoteRefreshCompletion>();
        for (int i = 0; i < consumers.Count; i++) completions.Add(await WaitRefreshCompletionAsync(bridge));
        Assert.False(coordinator.TryAcquireGatherFence(gatherFence, out _));
        foreach (RemoteRefreshCompletion completion in completions) completion.Dispose();
        Assert.True(coordinator.TryAcquireGatherFence(gatherFence, out RemoteProgressCoordinator.GatherFenceLease? lease));
        lease!.Dispose();
        Assert.Equal(consumers.Count, transport.AckCalls);
    }

    [Fact]
    public async Task ThrowingRefreshProjectionRestoresCacheAndCompletesWithoutAck()
    {
        var transport = new FakeTransport
        {
            QueryResponse = QueryResponse(5),
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] }
        };
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(bridge);
        Assert.True(bridge.TryBeginRefresh(consumer, 0, default));
        RemoteRefreshApply apply = await WaitRefreshApplyAsync(bridge);
        Assert.False(bridge.TryInstallRefresh(apply, _ => throw new InvalidOperationException()));
        RemoteRefreshCompletion completion = await WaitRefreshCompletionAsync(bridge);
        Assert.Equal("ApplyFailed", completion.Outcome);
        Assert.Equal(0, transport.AckCalls);
        Assert.True(bridge.TryGetSnapshot(consumer, out PlayerSnapshot? snapshot));
        Assert.Equal(4, snapshot!.ProgressRevision);
        completion.Dispose();
    }

    [Fact]
    public async Task RefreshPermitStaysBoundedThroughApplyAckAndFinalCallback()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Buy" }] },
            QueryRevision = 5
        };
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), "gateway-a");
        var consumers = new List<RemoteProgressConsumer>();
        for (int i = 0; i < RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions; i++)
            consumers.Add(await AdmitAsync(bridge, AuthFor(i)));
        foreach (RemoteProgressConsumer current in consumers)
            Assert.True(bridge.TryBeginRefresh(current, 0, default));
        RemoteRefreshApply apply = await WaitRefreshApplyAsync(bridge);
        Assert.Equal(RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions, bridge.OutstandingCompletionPermits);
        Assert.False(bridge.TryBeginRefresh(consumers[0], 0, default));

        Assert.True(bridge.TryInstallRefresh(apply));
        RemoteRefreshCompletion completion = await WaitRefreshCompletionAsync(bridge);
        Assert.Equal("Ok", completion.Outcome);
        Assert.Equal(1, transport.AckCalls);
        Assert.Equal(RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions, bridge.OutstandingCompletionPermits);
        Assert.False(bridge.TryBeginRefresh(consumers[0], 0, default));
        completion.Dispose();
        Assert.Equal(RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions - 1, bridge.OutstandingCompletionPermits);

        // The thirty-third operation is accepted only after the final callback releases the shared permit.
        Assert.True(bridge.TryBeginRefresh(consumers[0], 0, default));
        for (int i = 0; i < RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions; i++)
        {
            RemoteRefreshApply next = await WaitRefreshApplyAsync(bridge);
            Assert.True(bridge.TryInstallRefresh(next));
            (await WaitRefreshCompletionAsync(bridge)).Dispose();
        }
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task LifecycleUsesCompositionOwnershipThenCachePresenceIndexAndZoneInThatOrder()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"),
            DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        var session = new GatewaySession
        {
            SessionId = Auth, UserId = "alice", DisplayName = "Alice", ClientPeer = null!, CurrentZoneId = -1
        };
        var order = new List<string>();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        Assert.False(composition.Sessions.TryGetSession(Auth, out _));
        Assert.False(composition.PlayerPresence.TryGet("alice", DateTime.UtcNow, out _));

        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(Auth, out _); i++)
        {
            lifecycle.DrainAdmissions(accepted =>
            {
                Assert.NotNull(accepted.RemoteProgressSnapshot);
                Assert.True(composition.PlayerPresence.TryGet("alice", DateTime.UtcNow, out _));
                order.Add("zone");
            }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }

        Assert.True(composition.Sessions.TryGetSession(Auth, out GatewaySession? indexed));
        Assert.Same(session, indexed);
        Assert.Equal(["zone"], order);
        Assert.NotNull(session.RemoteProgressConsumer);
        Assert.True(composition.PlayerPresence.TryGet("alice", DateTime.UtcNow, out _));

        lifecycle.Disconnect(session);
        Assert.False(composition.Sessions.TryGetSession(Auth, out _));
        Assert.False(composition.PlayerPresence.TryGet("alice", DateTime.UtcNow, out _));
    }

    [Fact]
    public async Task FailedAdmissionProjectionDoesNotInstallPresenceOrStartZoneJoin()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"),
            DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);

        bool rejected = false;
        lifecycle.DrainAdmissions((_, _) => false, _ => throw new Xunit.Sdk.XunitException("failed projection must not join"),
            (_, reason) => { rejected = reason == "ProgressUnavailable"; });

        Assert.True(rejected);
        Assert.Null(session.RemoteProgressConsumer);
        Assert.Null(session.RemoteProgressSnapshot);
        Assert.False(composition.Sessions.TryGetSession(Auth, out _));
        Assert.False(composition.PlayerPresence.TryGet("alice", DateTime.UtcNow, out _));
    }

    [Fact]
    public async Task FailedRefreshProjectionRollsBackCacheAndFailsClosedWithoutAck()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"),
            DateTime.UtcNow);
        var transport = new FakeTransport
        {
            QueryResponse = QueryResponse(5),
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] }
        };
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(Auth, out _); i++)
        {
            lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }
        Assert.True(lifecycle.TryBeginRefresh(session));
        await WaitForAsync(() => bridge.QueuedRefreshApplies == 1);
        lifecycle.DrainRefreshes((_, _) => false);
        Assert.Equal(4, session.RemoteProgressSnapshot!.ProgressRevision);
        bool failedClosed = false;
        for (int i = 0; i < 100 && !failedClosed; i++)
        {
            lifecycle.DrainRefreshCompletions((current, _) => failedClosed = ReferenceEquals(current, session));
            await Task.Delay(5);
        }
        Assert.True(failedClosed);
        Assert.Equal(0, transport.AckCalls);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("session")]
    [InlineData("peer")]
    [InlineData("owner")]
    [InlineData("consumer")]
    public async Task RefreshStaleTargetBeforeApplyDoesNotProjectOrAcknowledge(string mutation)
    {
        var transport = new FakeTransport
        {
            QueryResponse = QueryResponse(5),
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] }
        };
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        Assert.True(lifecycle.TryBeginRefresh(session));
        await WaitForAsync(() => bridge.QueuedRefreshApplies == 1);

        MutateRefreshTarget(composition, session, mutation);
        int projections = 0;
        lifecycle.DrainRefreshes((_, _) => { projections++; return true; });

        Assert.Equal(0, projections);
        Assert.Equal(4, session.RemoteProgressSnapshot!.ProgressRevision);
        RemoteRefreshCompletion completion = await WaitRefreshCompletionAsync(bridge);
        try { Assert.Equal("ApplyFailed", completion.Outcome); }
        finally { completion.Dispose(); }
        Assert.Equal(0, transport.AckCalls);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("session")]
    [InlineData("peer")]
    [InlineData("owner")]
    [InlineData("consumer")]
    [InlineData("source")]
    [InlineData("batch")]
    public async Task StagedRefreshRejectsEachIdentityChangeBeforeFinalPublish(string mutation)
    {
        var ackGate = new TaskCompletionSource<ProgressInvalidationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            AckGate = ackGate, QueryResponse = QueryResponse(5),
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] }
        };
        using GatewayComposition composition = GatewayComposition.Create(GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        Assert.True(lifecycle.TryBeginRefresh(session));
        await WaitForAsync(() => bridge.QueuedRefreshApplies == 1);
        lifecycle.DrainRefreshes((_, _) => new object());
        Assert.Equal(4, session.RemoteProgressSnapshot!.ProgressRevision);
        await WaitForAsync(() => transport.AckCalls == 1);
        RemoteProgressConsumer originalConsumer = session.RemoteProgressConsumer!.Value;
        MutateRefreshTarget(composition, session, mutation);
        ackGate.SetResult(new ProgressInvalidationResponse { Outcome = "Ok" });
        int publishes = 0;
        bool failedClosed = false;
        for (int i = 0; i < 100 && bridge.OutstandingCompletionPermits != 0; i++)
        {
            lifecycle.DrainRefreshCompletions((_, _) => failedClosed = true,
                (_, _, _) => { publishes++; return true; });
            await Task.Delay(5);
        }
        Assert.Equal(0, publishes);
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.True(bridge.TryGetSnapshot(originalConsumer, out PlayerSnapshot? cached));
        Assert.Equal(4, cached!.ProgressRevision);
        Assert.Equal(mutation is "source" or "batch", failedClosed);
    }

    [Fact]
    public async Task ExhaustedSessionDoesNotStartInvalidationReadOrQuery()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"),
            DateTime.UtcNow);
        var transport = new FakeTransport();
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(Auth, out _); i++)
        {
            lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }

        session.RemoteBatchSequence = long.MaxValue;
        Assert.False(lifecycle.TryBeginRefresh(session));
        Assert.Equal(0, transport.InvalidationReadCalls);
        Assert.Equal(0, transport.QueryCalls);
    }

    [Fact]
    public async Task MaxInvalidationKeepsOwnerUntilItsAckSucceedsThenRetires()
    {
        var ackGate = new TaskCompletionSource<ProgressInvalidationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            AckGate = ackGate,
            QueryResponse = QueryResponse(5),
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] }
        };
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        session.RemoteBatchSequence = long.MaxValue - 1;
        Assert.True(lifecycle.TryBeginRefresh(session));
        await WaitForAsync(() => bridge.QueuedRefreshApplies == 1);
        lifecycle.DrainRefreshes((_, _) => true);
        Assert.Equal(RemoteBatchSequenceExhaustionState.None, session.RemoteBatchSequenceExhaustion);
        Assert.NotNull(session.RemoteProgressConsumer);
        Assert.False(lifecycle.TryBeginRefresh(session));
        Assert.Equal(1, transport.InvalidationReadCalls);
        Assert.Equal(1, transport.QueryCalls);
        await WaitForAsync(() => transport.AckCalls == 1);
        Assert.NotNull(session.RemoteProgressConsumer);

        ackGate.SetResult(new ProgressInvalidationResponse { Outcome = "Ok" });
        bool retired = false;
        await WaitForAsync(() => bridge.OutstandingCompletionPermits == 1 || bridge.QueuedAdmissionCompletions == 0);
        for (int i = 0; i < 100 && !retired; i++)
        {
            lifecycle.DrainRefreshCompletions((_, reason) => throw new Xunit.Sdk.XunitException(reason),
                (current, _, _) => { current.RemoteBatchSequence = long.MaxValue; current.RemoteBatchSequenceExhaustion = RemoteBatchSequenceExhaustionState.AwaitingInvalidationAck; return true; },
                current => retired = ReferenceEquals(current, session));
            await Task.Delay(5);
        }
        Assert.True(retired);
    }

    [Fact]
    public async Task MaxInvalidationAckFailureUsesExistingCleanupAndReadmits()
    {
        var transport = new FakeTransport
        {
            AckGate = new TaskCompletionSource<ProgressInvalidationResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
            QueryResponse = QueryResponse(5),
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] }
        };
        using GatewayComposition composition = GatewayComposition.Create(GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession first = Session();
        Assert.True(lifecycle.TryBeginHello(first, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        first.RemoteBatchSequence = long.MaxValue - 1;
        Assert.True(lifecycle.TryBeginRefresh(first)); await WaitForAsync(() => bridge.QueuedRefreshApplies == 1);
        lifecycle.DrainRefreshes((_, _) => true);
        await WaitForAsync(() => transport.AckCalls == 1);
        transport.AckGate!.SetResult(new ProgressInvalidationResponse { Outcome = "Unavailable" });
        bool cleaned = false;
        for (int i = 0; i < 100 && !cleaned; i++) { lifecycle.DrainRefreshCompletions((current, _) => { lifecycle.Disconnect(current); cleaned = true; }); await Task.Delay(5); }
        Assert.True(cleaned); Assert.Equal(0, first.OwnershipFencingToken); Assert.Null(first.RemoteProgressConsumer); Assert.Equal(0, bridge.OutstandingCompletionPermits);
        GatewaySession second = Session();
        Assert.True(lifecycle.TryBeginHello(second, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        Assert.NotNull(second.RemoteProgressConsumer);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("session")]
    [InlineData("peer")]
    [InlineData("owner")]
    [InlineData("consumer")]
    public async Task MaxInvalidationStaleTargetDuringAckDoesNotRetire(string mutation)
    {
        var ackGate = new TaskCompletionSource<ProgressInvalidationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new FakeTransport
        {
            AckGate = ackGate,
            QueryResponse = QueryResponse(5),
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] }
        };
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession session = Session();
        Assert.True(lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
        session.RemoteBatchSequence = long.MaxValue - 1;
        Assert.True(lifecycle.TryBeginRefresh(session));
        await WaitForAsync(() => bridge.QueuedRefreshApplies == 1);
        lifecycle.DrainRefreshes((_, _) => true);
        await WaitForAsync(() => transport.AckCalls == 1);

        MutateRefreshTarget(composition, session, mutation);
        ackGate.SetResult(new ProgressInvalidationResponse { Outcome = "Ok" });
        bool retired = false;
        bool failedClosed = false;
        for (int i = 0; i < 100 && bridge.OutstandingCompletionPermits != 0; i++)
        {
            lifecycle.DrainRefreshCompletions((_, _) => failedClosed = true, _ => retired = true);
            await Task.Delay(5);
        }

        Assert.False(retired);
        Assert.False(failedClosed);
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public void UnchangedInvalidationDoesNotSendOrConsumeBatchSequence()
    {
        object session = CreateProducerSession(7);
        session.GetType().GetProperty("RemoteProgressSnapshot")!.SetValue(session, CreateProducerSnapshot());
        int sends = 0;
        object prepared = PrepareInvalidationProjection(session, CreateProducerSnapshot(), _ => { sends++; return true; });
        Assert.NotNull(prepared);
        Assert.True(PublishPreparedProjection(prepared, session));
        Assert.Equal(0, sends);
        Assert.Equal(7, ReadProducerLong(session, "RemoteBatchSequence"));
        Assert.Equal(-1, ReadProducerInt(session, "RemoteCurrentHealth"));
    }

    [Fact]
    public void EqualRevisionWithDifferentInvalidationStateIsRejected()
    {
        object session = CreateProducerSession(7);
        session.GetType().GetProperty("RemoteProgressSnapshot")!.SetValue(session, CreateProducerSnapshot());
        object prepared = PrepareInvalidationProjection(session, CreateProducerSnapshot(level: 2), _ => throw new InvalidOperationException());
        Assert.Null(prepared);
        Assert.Equal(7, ReadProducerLong(session, "RemoteBatchSequence"));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1000, true)]
    public void StagedInvalidationConsumesSequenceBeforeSendButCommitsHealthOnlyAfterEveryPacket(int failAt, bool expectedSuccess)
    {
        object session = CreateProducerSession();
        int initialHealth = ReadProducerInt(session, "RemoteCurrentHealth");
        int initialMaximum = ReadProducerInt(session, "RemoteMaximumHealth");
        int sends = 0;
        object prepared = PrepareInvalidationProjection(session, CreateProducerSnapshot(), _ => ++sends < failAt);

        Assert.Equal(0, ReadProducerLong(session, "RemoteBatchSequence"));
        Assert.Equal(initialHealth, ReadProducerInt(session, "RemoteCurrentHealth"));
        Assert.Equal(initialMaximum, ReadProducerInt(session, "RemoteMaximumHealth"));
        Assert.Equal(expectedSuccess, PublishPreparedProjection(prepared, session));
        Assert.Equal(1, ReadProducerLong(session, "RemoteBatchSequence"));
        Assert.Equal(expectedSuccess ? 100 : initialHealth, ReadProducerInt(session, "RemoteCurrentHealth"));
        Assert.Equal(expectedSuccess ? 100 : initialMaximum, ReadProducerInt(session, "RemoteMaximumHealth"));
        int sentAfterFirstAttempt = sends;
        Assert.False(PublishPreparedProjection(prepared, session));
        Assert.Equal(sentAfterFirstAttempt, sends);
    }

    [Fact]
    public void StagedInvalidationRejectsAChangedConsumedSequenceAfterTheFinalSend()
    {
        object session = CreateProducerSession();
        int initialHealth = ReadProducerInt(session, "RemoteCurrentHealth");
        int initialMaximum = ReadProducerInt(session, "RemoteMaximumHealth");
        object prepared = PrepareInvalidationProjection(session, CreateProducerSnapshot(), packet =>
        {
            if (packet is gatewayapp::ProgressStateBatchEndPacket)
                session.GetType().GetProperty("RemoteBatchSequence")!.SetValue(session, 2L);
            return true;
        });

        Assert.False(PublishPreparedProjection(prepared, session));
        Assert.Equal(2, ReadProducerLong(session, "RemoteBatchSequence"));
        Assert.Equal(initialHealth, ReadProducerInt(session, "RemoteCurrentHealth"));
        Assert.Equal(initialMaximum, ReadProducerInt(session, "RemoteMaximumHealth"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ProducerCounterOverflowIsFailClosedBeforeAnyBatchCanBeSent(int kind)
    {
        object session = CreateProducerSession(long.MaxValue);
        var sent = new List<object>();

        Assert.False(InvokeProjection(session, CreateProducerSnapshot(), kind, packet => { sent.Add(packet); return true; }));
        Assert.Empty(sent);
        Assert.Equal(long.MaxValue, ReadProducerLong(session, "RemoteBatchSequence"));
        Assert.Equal(-1, ReadProducerInt(session, "RemoteCurrentHealth"));
    }

    [Fact]
    public void ProducerRejectsInvalidProjectionBeforeItCanAdvanceTheCounter()
    {
        object session = CreateProducerSession();
        object invalid = CreateProducerSnapshot(level: 0);
        var sent = new List<object>();

        Assert.False(InvokeProjection(session, invalid, kind: 1, packet => { sent.Add(packet); return true; }));
        Assert.Empty(sent);
        Assert.Equal(0, ReadProducerLong(session, "RemoteBatchSequence"));
        Assert.Equal(-1, ReadProducerInt(session, "RemoteCurrentHealth"));
    }

    [Fact]
    public void ProducerStopsAtTheFirstSenderFailureWithoutEndOrCounterCommit()
    {
        object session = CreateProducerSession();
        var sent = new List<object>();

        Assert.False(InvokeProjection(session, CreateProducerSnapshot(), kind: 1, packet =>
        {
            sent.Add(packet);
            return sent.Count < 3;
        }));

        Assert.IsType<gatewayapp::ProgressStateBatchBeginPacket>(sent[0]);
        Assert.DoesNotContain(sent, packet => packet is gatewayapp::ProgressStateBatchEndPacket);
        Assert.Equal(0, ReadProducerLong(session, "RemoteBatchSequence"));
        Assert.Equal(-1, ReadProducerInt(session, "RemoteCurrentHealth"));
    }

    [Fact]
    public void ProducerCommitsMaxSequenceAndMarksTheSessionExhaustedOnlyAfterEnd()
    {
        object session = CreateProducerSession(long.MaxValue - 1);
        var sent = new List<object>();

        Assert.True(InvokeProjection(session, CreateProducerSnapshot(), kind: 2, packet => { sent.Add(packet); return true; }));

        Assert.Equal(long.MaxValue, Assert.IsType<gatewayapp::ProgressStateBatchBeginPacket>(sent[0]).BatchSequence);
        Assert.Equal(long.MaxValue, Assert.IsType<gatewayapp::ProgressStateBatchEndPacket>(sent[^1]).BatchSequence);
        Assert.True(ReadProducerBool(session, "RemoteBatchSequenceExhausted"));
    }

    [Fact]
    public void FreshProducerSessionStartsAtOneAfterAnotherSessionReachesMax()
    {
        object exhausted = CreateProducerSession(long.MaxValue - 1);
        Assert.True(InvokeProjection(exhausted, CreateProducerSnapshot(), kind: 2, _ => true));

        object fresh = CreateProducerSession();
        var sent = new List<object>();
        Assert.True(InvokeProjection(fresh, CreateProducerSnapshot(), kind: 1, packet => { sent.Add(packet); return true; }));

        Assert.Equal(1, Assert.IsType<gatewayapp::ProgressStateBatchBeginPacket>(sent[0]).BatchSequence);
        Assert.Equal(1, Assert.IsType<gatewayapp::ProgressStateBatchEndPacket>(sent[^1]).BatchSequence);
        Assert.False(ReadProducerBool(fresh, "RemoteBatchSequenceExhausted"));
    }

    [Fact]
    public async Task DisconnectRehelloIgnoresLateOldCompletionAndReusesTheUnknownClaim()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"),
            DateTime.UtcNow);
        var transport = new DelayedFirstRegisterTransport();
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport), composition.Identity.Id);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession first = Session();
        Assert.True(lifecycle.TryBeginHello(first, new("alice", Auth, "Alice"), 1, "catalog"));
        await transport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lifecycle.Disconnect(first);

        GatewaySession second = Session();
        Assert.True(lifecycle.TryBeginHello(second, new("alice", Auth, "Alice"), 1, "catalog"));
        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(Auth, out _); i++)
        {
            lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }

        Assert.True(composition.Sessions.TryGetSession(Auth, out GatewaySession? current));
        Assert.Same(second, current);
        Assert.NotNull(second.RemoteProgressConsumer);
        NormalSessionRequest[] requests = transport.RegisterRequests.ToArray();
        // CI で 2 件になる事例があったため、実際に送られた claim / fence を失敗時に残す。
        Assert.True(requests.Length == 3, "register requests: " + string.Join(", ",
            requests.Select(request => $"claim={request.ConsumerClaimId} fence={request.RoutingOwnerFencingToken}")));
        Assert.All(requests, request => Assert.Equal(requests[0].ConsumerClaimId, request.ConsumerClaimId));
        Assert.Equal(1, requests[0].RoutingOwnerFencingToken);
        Assert.Equal(1, requests[1].RoutingOwnerFencingToken);
        Assert.Equal(2, requests[2].RoutingOwnerFencingToken);
    }


    [Fact]
    public void MainBranchSelectorSelectsRemoteAtCurrentProtocolAndRejectsBelowIt()
    {
        Assert.Equal(GatewayProgressStartupPath.Remote,
            RemoteProgressProtocolCapability.SelectStartupPath(GatewayProgressMode.Remote, RemoteProgressProtocolCapability.CurrentClientProgressProtocol));
        Assert.Equal(GatewayProgressStartupPath.Reject,
            RemoteProgressProtocolCapability.SelectStartupPath(GatewayProgressMode.Remote, 1));
        Assert.Equal(GatewayProgressStartupPath.Remote,
            RemoteProgressProtocolCapability.SelectStartupPath(GatewayProgressMode.Remote, 2));
    }

    [Fact]
    public async Task InternalProtocolTwoUsesTheSameMainStartupFactoryThenReachesHelloAndMainLoopWithoutLegacyPersistence()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        int remoteFactoryCalls = 0;
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), "gateway-a");
        Assert.True(RemoteGatewayStartup.TryCreateLifecycle(GatewayProgressMode.Remote, 2, () =>
        {
            remoteFactoryCalls++;
            return new RemoteGatewayLifecycle(composition, bridge);
        }, out RemoteGatewayLifecycle? lifecycle));
        Assert.NotNull(lifecycle);
        Assert.Equal(1, remoteFactoryCalls);
        GatewaySession session = Session();
        Assert.True(lifecycle!.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog"));
        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(Auth, out _); i++)
        {
            lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }
        Assert.True(composition.Sessions.TryGetSession(Auth, out _));
        Assert.NotNull(session.RemoteProgressConsumer);
        Assert.False(RemoteGatewayStartup.TryCreateLifecycle(GatewayProgressMode.Remote, 1, () => throw new Xunit.Sdk.XunitException("unexpected remote factory"), out _));
    }

    [Fact]
    public async Task TerminalDisconnectReclaimsClaimAndSnapshotButUnknownKeepsExactClaimAndFailsClosedAtCapacity()
    {
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), "gateway-a", maximumTrackedUsers: 1);
        var auth = new RemoteProgressAuthMetadata("alice", Auth, "Alice");
        Assert.True(bridge.TryCreateAdmissionAttempt(auth, 7, 1, "catalog", out RemoteAdmissionAttempt? first));
        Assert.True(bridge.TryBeginAdmission(first!, default));
        RemoteAdmissionCompletion complete = await WaitAdmissionAsync(bridge);
        Assert.True(bridge.TryInstallAdmission(complete, out RemoteProgressConsumer consumer));
        Assert.True(bridge.TryGetSnapshot(consumer, out _));

        // A resolved/disconnected consumer releases both maps, so a different stable auth can enter.
        bridge.ForgetTerminal(Auth, consumer);
        Assert.False(bridge.TryGetSnapshot(consumer, out _));
        Assert.True(bridge.TryCreateAdmissionAttempt(new("bob", "00000000-0000-0000-0000-000000000021", "Bob"), 8, 1, "catalog", out _));

        // An uncertain Register is retained under its exact original claim and consumes the bounded fail-closed slot.
        var delayed = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new DelayedFirstRegisterTransport()), "gateway-a", maximumTrackedUsers: 1);
        Assert.True(delayed.TryCreateAdmissionAttempt(auth, 7, 1, "catalog", out RemoteAdmissionAttempt? unknown));
        Assert.True(delayed.TryCreateAdmissionAttempt(auth, 7, 1, "catalog", out RemoteAdmissionAttempt? retry));
        Assert.Equal(unknown!.ConsumerClaimId, retry!.ConsumerClaimId);
        Assert.False(delayed.TryCreateAdmissionAttempt(new("bob", "00000000-0000-0000-0000-000000000021", "Bob"), 8, 1, "catalog", out _));
    }

    [Theory]
    [InlineData("Acquire")]
    [InlineData("Lookup")]
    [InlineData("Release")]
    [InlineData("Upsert")]
    public async Task OwnershipAndPresenceExceptionsAreContainedAndAdmissionIsRejected(string point)
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var owners = new ThrowingOwners(composition.SessionOwners, point);
        var presence = new ThrowingPresence(composition.PlayerPresence, point);
        var sessions = new InMemorySessionDirectory();
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), "gateway-a");
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge, owners, presence, sessions);
        GatewaySession session = Session();
        bool rejected = false;
        bool entered = lifecycle.TryBeginHello(session, new("alice", Auth, "Alice"), 1, "catalog");
        if (point == "Acquire") Assert.False(entered);
        else if (point == "Release")
        {
            Assert.True(entered);
            bool joined = false;
            for (int i = 0; i < 100 && !joined; i++)
            {
                lifecycle.DrainAdmissions(_ => joined = true, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
                await Task.Delay(5);
            }
            Assert.True(joined);
            lifecycle.Disconnect(session);
        }
        else
        {
            Assert.True(entered);
            for (int i = 0; i < 100 && !rejected; i++)
            {
                lifecycle.DrainAdmissions(_ => throw new Xunit.Sdk.XunitException("must not join"), (_, _) => rejected = true);
                await Task.Delay(5);
            }
            Assert.True(rejected);
        }
        // Release may throw in its backend, but the lifecycle still clears its local token and never leaks it.
        Assert.Equal(0, session.OwnershipFencingToken);
        Assert.False(sessions.TryGetSession(Auth, out _));
    }

    [Fact]
    public async Task PreSendPendingDisconnectReclaimsClaimAndLetsAnotherAuthUseTheOnlyTrackedSlot()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var transport = new FakeTransport();
        var coordinator = new RemoteProgressCoordinator(transport, new RemoteProgressCoordinatorOptions { MaximumTrackedUsers = 1 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.BeforeEnterAsync = async _ => { entered.TrySetResult(); await release.Task; };
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a", maximumTrackedUsers: 1);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession first = Session();
        Assert.True(lifecycle.TryBeginHello(first, new("alice", Auth, "Alice"), 1, "catalog"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lifecycle.Disconnect(first);
        release.TrySetResult();
        RemoteAdmissionCompletion canceled = await WaitAdmissionAsync(bridge);
        canceled.Dispose();
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.Equal(0, transport.RegisterCalls);
        Assert.True(bridge.TryCreateAdmissionAttempt(new("bob", "00000000-0000-0000-0000-000000000021", "Bob"), 8, 1, "catalog", out _));
    }

    [Fact]
    public async Task FailedAdmissionStartAbandonsOnlyItsExactUnstartedAuthEntry()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var coordinator = new RemoteProgressCoordinator(new FakeTransport(),
            new RemoteProgressCoordinatorOptions { MaximumTrackedUsers = RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions + 2 });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.BeforeEnterAsync = async _ => { entered.TrySetResult(); await release.Task; };
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a",
            maximumTrackedUsers: RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions + 2);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);

        for (int i = 0; i < RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions; i++)
        {
            RemoteProgressAuthMetadata auth = AuthFor(i);
            Assert.True(bridge.TryCreateAdmissionAttempt(auth, i + 1, 1, "catalog", out RemoteAdmissionAttempt? pending));
            Assert.True(bridge.TryBeginAdmission(pending!, default));
        }
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        GatewaySession rejected = new()
        {
            SessionId = "00000000-0000-0000-0000-000000000099", UserId = "rejected", DisplayName = "Rejected", ClientPeer = null!, CurrentZoneId = -1,
        };
        RemoteProgressAuthMetadata rejectedAuth = new("rejected", rejected.SessionId, "Rejected");
        Assert.False(lifecycle.TryBeginHello(rejected, rejectedAuth, 1, "catalog"));
        Assert.Equal(0, rejected.OwnershipFencingToken);

        // The failed attempt did not consume the auth-entry bound. Existing in-flight attempts remain untouched.
        Assert.True(bridge.TryCreateAdmissionAttempt(new("next", "00000000-0000-0000-0000-000000000098", "Next"), 9, 1, "catalog", out _));
        Assert.Equal(RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions, bridge.OutstandingCompletionPermits);
        release.TrySetResult();
        bridge.Dispose();
        await WaitForAsync(() => bridge.OutstandingCompletionPermits == 0);
    }

    [Fact]
    public async Task PreSendCancellationCannotRemoveTheNewSameAuthGeneration()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var transport = new FakeTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.BeforeEnterAsync = async _ => { entered.TrySetResult(); await release.Task; };
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession first = Session();
        Assert.True(lifecycle.TryBeginHello(first, new("alice", Auth, "Alice"), 1, "catalog"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lifecycle.Disconnect(first);

        GatewaySession second = Session();
        Assert.True(lifecycle.TryBeginHello(second, new("alice", Auth, "Alice"), 1, "catalog"));
        release.TrySetResult();
        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(Auth, out _); i++)
        {
            lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }

        Assert.True(composition.Sessions.TryGetSession(Auth, out GatewaySession? current));
        Assert.Same(second, current);
        Assert.NotNull(second.RemoteProgressConsumer);
        Assert.Equal(1, transport.RegisterCalls);
    }

    [Fact]
    public async Task CancelAuthSessionSupersedesAnotherPeerPendingGenerationWithoutLettingItsCompletionRemoveTheNewOne()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var transport = new FakeTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.BeforeEnterAsync = async _ => { entered.TrySetResult(); await release.Task; };
        var bridge = new RemoteGatewayAdmissionBridge(coordinator, "gateway-a");
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession oldSession = Session();
        Assert.True(lifecycle.TryBeginHello(oldSession, new("alice", Auth, "Alice"), 1, "catalog"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        lifecycle.CancelAuthSession(Auth);
        GatewaySession current = Session();
        Assert.True(lifecycle.TryBeginHello(current, new("alice", Auth, "Alice"), 1, "catalog"));
        release.TrySetResult();
        for (int i = 0; i < 100 && !composition.Sessions.TryGetSession(Auth, out _); i++)
        {
            lifecycle.DrainAdmissions(_ => { }, (_, reason) => throw new Xunit.Sdk.XunitException(reason));
            await Task.Delay(5);
        }

        Assert.True(composition.Sessions.TryGetSession(Auth, out GatewaySession? indexed));
        Assert.Same(current, indexed);
        Assert.NotNull(current.RemoteProgressConsumer);
        Assert.Equal(0, oldSession.OwnershipFencingToken);
    }

    [Fact]
    public void ProgressBundleFingerprintIncludesItemsQuestsAndSkillsInsteadOfTheItemFingerprint()
    {
        string bundle = ProgressCatalogBundleFingerprint.Create(ItemCatalog.Empty, QuestCatalog.Empty, SkillCatalog.Empty);
        Assert.NotEqual(ItemCatalog.Empty.Fingerprint, bundle);
        Assert.NotEmpty(bundle);
    }

    [Fact]
    public async Task PostSendDisconnectKeepsUnknownClaimAndBlocksDifferentAuthWhileSameAuthRetries()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var transport = new DelayedFirstRegisterTransport();
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport,
            new RemoteProgressCoordinatorOptions { MaximumTrackedUsers = 1 }), "gateway-a", maximumTrackedUsers: 1);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        Assert.True(bridge.TryCreateAdmissionAttempt(new("alice", Auth, "Alice"), 7, 1, "catalog", out RemoteAdmissionAttempt? initial));
        GatewaySession first = Session();
        Assert.True(lifecycle.TryBeginHello(first, new("alice", Auth, "Alice"), 1, "catalog"));
        await transport.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lifecycle.Disconnect(first);
        RemoteAdmissionCompletion canceled = await WaitAdmissionAsync(bridge);
        canceled.Dispose();
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.True(bridge.TryCreateAdmissionAttempt(new("alice", Auth, "Alice"), 9, 1, "catalog", out RemoteAdmissionAttempt? retry));
        Assert.Equal(initial!.ConsumerClaimId, retry!.ConsumerClaimId);
        Assert.False(bridge.TryCreateAdmissionAttempt(new("bob", "00000000-0000-0000-0000-000000000021", "Bob"), 8, 1, "catalog", out _));
    }

    [Fact]
    public async Task ResponseUnavailableIsTerminalUnknownAndRetainsTheExactClaim()
    {
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new UnavailableRegisterTransport()), "gateway-a", maximumTrackedUsers: 1);
        Assert.True(bridge.TryCreateAdmissionAttempt(new("alice", Auth, "Alice"), 7, 1, "catalog", out RemoteAdmissionAttempt? initial));
        Assert.True(bridge.TryBeginAdmission(initial!, default));
        RemoteAdmissionCompletion completion = await WaitAdmissionAsync(bridge);
        Assert.Equal(RemoteAdmissionAttemptState.TerminalUnknown, completion.Result.AttemptState);
        completion.Dispose();
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.True(bridge.TryCreateAdmissionAttempt(new("alice", Auth, "Alice"), 8, 1, "catalog", out RemoteAdmissionAttempt? retry));
        Assert.Equal(initial!.ConsumerClaimId, retry!.ConsumerClaimId);
        Assert.False(bridge.TryCreateAdmissionAttempt(new("bob", "00000000-0000-0000-0000-000000000021", "Bob"), 8, 1, "catalog", out _));
    }

    [Fact]
    public async Task KnownReplayFailureRetiresTheActualFrozenTransmissionBeforeAnotherUserUsesTheOnlySlot()
    {
        var transport = new UnavailableThenCatalogMismatchTransport();
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport,
            new RemoteProgressCoordinatorOptions { MaximumTrackedUsers = 1 }), "gateway-a", maximumTrackedUsers: 1);
        var auth = new RemoteProgressAuthMetadata("alice", Auth, "Alice");

        Assert.True(bridge.TryCreateAdmissionAttempt(auth, 7, 1, "catalog", out RemoteAdmissionAttempt? first));
        Assert.True(bridge.TryBeginAdmission(first!, default));
        using (RemoteAdmissionCompletion unknown = await WaitAdmissionAsync(bridge))
            Assert.Equal(RemoteAdmissionAttemptState.TerminalUnknown, unknown.Result.AttemptState);

        Assert.True(bridge.TryCreateAdmissionAttempt(auth, 8, 1, "catalog", out RemoteAdmissionAttempt? reconnect));
        Assert.NotEqual(first!.AttemptId, reconnect!.AttemptId);
        Assert.True(bridge.TryBeginAdmission(reconnect, default));
        using (RemoteAdmissionCompletion knownReplay = await WaitAdmissionAsync(bridge))
        {
            Assert.Equal("CatalogMismatch", knownReplay.Result.Outcome);
            Assert.Equal(reconnect.AttemptId, knownReplay.Attempt.AttemptId);
            Assert.Equal(first.AttemptId, knownReplay.TransmittedAttempt.AttemptId);
            Assert.Equal(first.OwnershipFencingToken, knownReplay.RetirementKey.RoutingOwnerFencingToken);
        }

        Assert.Equal(0, bridge.OutstandingCompletionPermits);
        Assert.True(bridge.TryCreateAdmissionAttempt(AuthFor(97), 9, 1, "catalog", out RemoteAdmissionAttempt? next));
        Assert.True(bridge.TryBeginAdmission(next!, default));
        using RemoteAdmissionCompletion recovered = await WaitAdmissionAsync(bridge);
        Assert.True(recovered.Result.IsAdmitted, recovered.Result.Outcome);
    }

    [Fact]
    public async Task CompletionPermitRemainsHeldAfterDequeueUntilTheCallbackReleasesIt()
    {
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), "gateway-a");
        var attempts = new List<RemoteAdmissionAttempt>();
        for (int i = 0; i < RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions; i++)
        {
            Assert.True(bridge.TryCreateAdmissionAttempt(AuthFor(i), i + 1, 1, "catalog", out RemoteAdmissionAttempt? attempt));
            attempts.Add(attempt!);
            Assert.True(bridge.TryBeginAdmission(attempt!, default));
        }

        var completions = new List<RemoteAdmissionCompletion>();
        for (int i = 0; i < attempts.Count; i++) completions.Add(await WaitAdmissionAsync(bridge));
        Assert.Equal(RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions, bridge.OutstandingCompletionPermits);

        Assert.True(bridge.TryCreateAdmissionAttempt(AuthFor(99), 100, 1, "catalog", out RemoteAdmissionAttempt? overflow));
        Assert.False(bridge.TryBeginAdmission(overflow!, default));
        Assert.Equal(RemoteGatewayAdmissionBridge.MaximumMainLoopCompletions, bridge.OutstandingCompletionPermits);

        completions[0].Dispose();
        Assert.True(bridge.TryBeginAdmission(overflow!, default));
        RemoteAdmissionCompletion replacement = await WaitAdmissionAsync(bridge);
        replacement.Dispose();
        foreach (RemoteAdmissionCompletion completion in completions.Skip(1)) completion.Dispose();
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task LifecycleReleasesCompletionPermitForStaleAndThrowingAdmissionCallbacks()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), "gateway-a");
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);

        GatewaySession stale = Session();
        Assert.True(lifecycle.TryBeginHello(stale, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.Disconnect(stale);
        lifecycle.DrainAdmissions(_ => throw new Xunit.Sdk.XunitException("stale completion must not join"), (_, _) => throw new Xunit.Sdk.XunitException("stale completion must not reject"));
        Assert.Equal(0, bridge.OutstandingCompletionPermits);

        GatewaySession throwing = Session();
        Assert.True(lifecycle.TryBeginHello(throwing, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        bool rejected = false;
        lifecycle.DrainAdmissions(_ => throw new InvalidOperationException("zone join failed"), (_, _) => rejected = true);
        Assert.True(rejected);
        Assert.Equal(0, bridge.OutstandingCompletionPermits);
    }

    [Fact]
    public async Task StaleKnownSuccessRetiresCoordinatorStateBeforeAnotherUserClaimsTheOnlySlot()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport(),
            new RemoteProgressCoordinatorOptions { MaximumTrackedUsers = 1 }), "gateway-a", maximumTrackedUsers: 1);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        GatewaySession stale = Session();
        Assert.True(lifecycle.TryBeginHello(stale, new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.Disconnect(stale);
        lifecycle.DrainAdmissions(_ => throw new Xunit.Sdk.XunitException("stale completion must not install"), (_, _) => { });

        Assert.True(bridge.TryCreateAdmissionAttempt(AuthFor(91), 8, 1, "catalog", out RemoteAdmissionAttempt? next));
        Assert.True(bridge.TryBeginAdmission(next!, default));
        using RemoteAdmissionCompletion recovered = await WaitAdmissionAsync(bridge);
        Assert.True(recovered.Result.IsAdmitted);
    }

    [Fact]
    public async Task CatalogMismatchKnownFailureRetiresCoordinatorStateBeforeAnotherUserClaimsTheOnlySlot()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var transport = new FakeTransport { RegisterResponse = new NormalSessionResponse
        {
            Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9,
            CatalogVersion = 2, CatalogFingerprint = "wrong", Player = Snapshot(4)
        }};
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(transport,
            new RemoteProgressCoordinatorOptions { MaximumTrackedUsers = 1 }), "gateway-a", maximumTrackedUsers: 1);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge);
        Assert.True(lifecycle.TryBeginHello(Session(), new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => throw new Xunit.Sdk.XunitException("mismatch must not install"), (_, _) => { });

        transport.RegisterResponse = null;
        Assert.True(bridge.TryCreateAdmissionAttempt(AuthFor(92), 8, 1, "catalog", out RemoteAdmissionAttempt? next));
        Assert.True(bridge.TryBeginAdmission(next!, default));
        using RemoteAdmissionCompletion recovered = await WaitAdmissionAsync(bridge);
        Assert.True(recovered.Result.IsAdmitted);
    }

    [Fact]
    public async Task OwnerLookupFailureAfterKnownSuccessRetiresCoordinatorStateBeforeAnotherUserClaimsTheOnlySlot()
    {
        using GatewayComposition composition = GatewayComposition.Create(
            GatewayIdentity.FromEnvironment(name => name == GatewayIdentity.GatewayIdVariable ? "gateway-a" : null, "host"), DateTime.UtcNow);
        var bridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport(),
            new RemoteProgressCoordinatorOptions { MaximumTrackedUsers = 1 }), "gateway-a", maximumTrackedUsers: 1);
        var lifecycle = new RemoteGatewayLifecycle(composition, bridge,
            new ThrowingOwners(composition.SessionOwners, "Lookup"));
        Assert.True(lifecycle.TryBeginHello(Session(), new("alice", Auth, "Alice"), 1, "catalog"));
        await WaitForAsync(() => bridge.QueuedAdmissionCompletions == 1);
        lifecycle.DrainAdmissions(_ => throw new Xunit.Sdk.XunitException("lookup failure must not install"), (_, _) => { });

        Assert.True(bridge.TryCreateAdmissionAttempt(AuthFor(93), 8, 1, "catalog", out RemoteAdmissionAttempt? next));
        Assert.True(bridge.TryBeginAdmission(next!, default));
        using RemoteAdmissionCompletion recovered = await WaitAdmissionAsync(bridge);
        Assert.True(recovered.Result.IsAdmitted);
    }

    [Fact]
    public async Task ShutdownDrainsQueuedAdmissionAndRefreshWorkWithoutLeakingPermits()
    {
        var admissionBridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport()), "gateway-a");
        Assert.True(admissionBridge.TryCreateAdmissionAttempt(new("alice", Auth, "Alice"), 7, 1, "catalog", out RemoteAdmissionAttempt? attempt));
        Assert.True(admissionBridge.TryBeginAdmission(attempt!, default));
        await WaitForAsync(() => admissionBridge.QueuedAdmissionCompletions == 1);
        admissionBridge.Dispose();
        Assert.Equal(0, admissionBridge.OutstandingCompletionPermits);

        var refreshBridge = new RemoteGatewayAdmissionBridge(new RemoteProgressCoordinator(new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 4, EventKind = "Refresh" }] }
        }), "gateway-a");
        RemoteProgressConsumer consumer = await AdmitAsync(refreshBridge);
        Assert.True(refreshBridge.TryBeginRefresh(consumer, 0, default));
        await WaitForAsync(() => refreshBridge.QueuedRefreshApplies == 1);
        // Disposing the bridge completes queued apply work as failed and disposes the worker's final completion
        // when it arrives.
        refreshBridge.Dispose();
        await WaitForAsync(() => refreshBridge.OutstandingCompletionPermits == 0);
    }

    private static async Task<RemoteProgressConsumer> AdmitAsync(RemoteGatewayAdmissionBridge bridge, RemoteProgressAuthMetadata? auth = null)
    {
        RemoteProgressAuthMetadata effectiveAuth = auth ?? new("alice", Auth, "Alice");
        Assert.True(bridge.TryCreateAdmissionAttempt(effectiveAuth, 7, 1, "catalog", out RemoteAdmissionAttempt? attempt));
        Assert.True(bridge.TryBeginAdmission(attempt!, default));
        RemoteAdmissionCompletion completion = await WaitAdmissionAsync(bridge);
        try
        {
            Assert.True(bridge.TryInstallAdmission(completion, out RemoteProgressConsumer consumer));
            return consumer;
        }
        finally { completion.Dispose(); }
    }

    private static async Task<RemoteAdmissionCompletion> WaitAdmissionAsync(RemoteGatewayAdmissionBridge bridge)
    {
        for (int i = 0; i < 100; i++)
        {
            if (bridge.TryDequeueAdmission(out RemoteAdmissionCompletion? completion)) return completion!;
            await Task.Delay(5);
        }
        throw new TimeoutException("Admission completion was not queued.");
    }

    private static async Task<RemoteRefreshApply> WaitRefreshApplyAsync(RemoteGatewayAdmissionBridge bridge)
    {
        for (int i = 0; i < 100; i++)
        {
            if (bridge.TryDequeueRefreshApply(out RemoteRefreshApply? apply)) return apply!;
            await Task.Delay(5);
        }
        throw new TimeoutException("Refresh apply was not queued.");
    }

    private static async Task<RemoteRefreshCompletion> WaitRefreshCompletionAsync(RemoteGatewayAdmissionBridge bridge)
    {
        for (int i = 0; i < 100; i++)
        {
            if (bridge.TryDequeueRefreshCompletion(out RemoteRefreshCompletion? completion)) return completion!;
            await Task.Delay(5);
        }
        throw new TimeoutException("Refresh completion was not queued.");
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100; i++)
        {
            if (condition()) return;
            await Task.Delay(5);
        }
        throw new TimeoutException("Condition did not become true.");
    }

    private static RemoteProgressAuthMetadata AuthFor(int index)
        => new($"user-{index}", Guid.NewGuid().ToString("D"), $"User {index}");

    private static PlayerSnapshot Snapshot(long revision) => new()
    {
        UserId = "alice", ProgressRevision = revision, CatalogVersion = 1, CatalogFingerprint = "catalog",
        Gold = long.MaxValue - 1, ClaimedExperience = long.MaxValue - 2,
        Status = new() { Level = 1, Experience = long.MaxValue - 3 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [],
        LearnedSkillIds = [], SkillLoadout = [], EnemyKills = []
    };

    private static GatewaySession Session() => new()
    {
        SessionId = Auth, UserId = "alice", DisplayName = "Alice", ClientPeer = null!, CurrentZoneId = -1
    };

    private static void MutateRefreshTarget(GatewayComposition composition, GatewaySession session, string mutation)
    {
        switch (mutation)
        {
            case "generation":
                session.RemoteAttemptGeneration++;
                return;
            case "session":
                var replacement = Session();
                replacement.RemoteAttemptGeneration = session.RemoteAttemptGeneration;
                replacement.OwnershipFencingToken = session.OwnershipFencingToken;
                replacement.RemoteProgressConsumer = session.RemoteProgressConsumer;
                replacement.RemoteProgressSnapshot = session.RemoteProgressSnapshot;
                replacement.RemoteBatchSequence = session.RemoteBatchSequence;
                replacement.RemoteBatchSequenceExhaustion = session.RemoteBatchSequenceExhaustion;
                composition.Sessions.Register(replacement);
                return;
            case "peer":
                typeof(GatewaySession).GetProperty(nameof(GatewaySession.ClientPeer))!.SetValue(session,
                    (LiteNetLib.NetPeer)RuntimeHelpers.GetUninitializedObject(typeof(LiteNetLib.NetPeer)));
                return;
            case "owner":
                session.OwnershipFencingToken++;
                return;
            case "consumer":
                session.RemoteProgressConsumer = session.RemoteProgressConsumer!.Value with { ConsumerEpoch = session.RemoteProgressConsumer.Value.ConsumerEpoch + 1 };
                return;
            case "source":
                session.RemoteProgressSnapshot = Snapshot(session.RemoteProgressSnapshot!.ProgressRevision);
                return;
            case "batch":
                session.RemoteBatchSequence++;
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    private static PlayerQueryResponse QueryResponse(long revision) => new()
    {
        Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot(revision)
    };

    private static object PrepareInvalidationProjection(object session, object snapshot, Func<object, bool> sender)
    {
        Type server = typeof(gatewayapp::GatewayServer.GatewaySecurityOptions).Assembly.GetType("GatewayServer.GateWayServer", throwOnError: true)!;
        MethodInfo prepare = server.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == "PrepareRemoteInvalidationProjection" && method.GetParameters().Length == 3);
        Func<object, Func<bool>, bool> sendOverride = (packet, _) => sender(packet);
        return prepare.Invoke(null, [session, snapshot, sendOverride])!;
    }

    private static bool PublishPreparedProjection(object prepared, object session)
    {
        MethodInfo publish = prepared.GetType().GetMethod("Publish", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (bool)publish.Invoke(prepared, [session])!;
    }

    private static bool InvokeProjection(object session, object snapshot, int kind, Func<object, bool>? sender = null)
    {
        Type server = typeof(gatewayapp::GatewayServer.GatewaySecurityOptions).Assembly.GetType("GatewayServer.GateWayServer", throwOnError: true)!;
        Type batchKind = server.GetNestedType("ProgressStateBatchKind", BindingFlags.NonPublic)!;
        MethodInfo project = server.GetMethod("ProjectRemoteSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!;
        Func<object, Func<bool>, bool>? sendOverride = sender is null ? null : (packet, _) => sender(packet);
        try
        {
            return (bool)project.Invoke(null, [session, snapshot, Array.Empty<string>(), Enum.ToObject(batchKind, kind), "", 0L, 0L, sendOverride, null])!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }

    private static object CreateProducerSession(long batchSequence = 0)
    {
        Type sessionType = typeof(gatewayapp::GatewayServer.GatewaySecurityOptions).Assembly.GetType("GatewayServer.GatewaySession", throwOnError: true)!;
        object session = Activator.CreateInstance(sessionType)!;
        sessionType.GetProperty("SessionId")!.SetValue(session, Auth);
        sessionType.GetProperty("UserId")!.SetValue(session, "alice");
        sessionType.GetProperty("ClientPeer")!.SetValue(session, null);
        sessionType.GetProperty("CurrentZoneId")!.SetValue(session, -1);
        sessionType.GetProperty("RemoteBatchSequence")!.SetValue(session, batchSequence);
        return session;
    }

    private static object CreateProducerSnapshot(int level = 1)
    {
        Assembly assembly = typeof(gatewayapp::GatewayServer.GatewaySecurityOptions).Assembly;
        Type snapshotType = assembly.GetType("Seamless.Progression.PlayerSnapshot", throwOnError: true)!;
        object snapshot = Activator.CreateInstance(snapshotType)!;
        snapshotType.GetProperty("UserId")!.SetValue(snapshot, "alice");
        snapshotType.GetProperty("ProgressRevision")!.SetValue(snapshot, 4L);
        snapshotType.GetProperty("CatalogVersion")!.SetValue(snapshot, 1);
        snapshotType.GetProperty("CatalogFingerprint")!.SetValue(snapshot, "catalog");
        Type statusType = snapshotType.GetProperty("Status")!.PropertyType;
        object status = Activator.CreateInstance(statusType)!;
        statusType.GetProperty("Level")!.SetValue(status, level);
        snapshotType.GetProperty("Status")!.SetValue(snapshot, status);
        foreach (string name in new[] { "Inventory", "Equipment", "DiscoveredItems", "Quests", "LearnedSkillIds", "SkillLoadout", "EnemyKills" })
        {
            Type arrayType = snapshotType.GetProperty(name)!.PropertyType;
            snapshotType.GetProperty(name)!.SetValue(snapshot, Array.CreateInstance(arrayType.GetElementType()!, 0));
        }
        return snapshot;
    }

    private static long ReadProducerLong(object session, string property) => (long)session.GetType().GetProperty(property)!.GetValue(session)!;
    private static int ReadProducerInt(object session, string property) => (int)session.GetType().GetProperty(property)!.GetValue(session)!;
    private static bool ReadProducerBool(object session, string property) => (bool)session.GetType().GetProperty(property)!.GetValue(session)!;

    private static void ReplaceCoordinatorSnapshot(RemoteProgressCoordinator coordinator, string userId, PlayerSnapshot snapshot)
    {
        object users = typeof(RemoteProgressCoordinator).GetField("_users", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(coordinator)!;
        object state = ((System.Collections.IDictionary)users)[userId]!;
        state.GetType().GetField("Snapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(state, snapshot);
    }

    private sealed class FakeTransport : IRemoteProgressTransport
    {
        internal int AckCalls;
        internal int CommandCalls;
        internal int RegisterCalls;
        internal int InvalidationReadCalls;
        internal int QueryCalls;
        internal TaskCompletionSource<ProgressInvalidationResponse>? AckGate;
        internal long QueryRevision = 4;
        internal NormalSessionResponse? RegisterResponse;
        internal ProgressInvalidationResponse ReadResponse = new() { Outcome = "Ok" };
        internal PlayerQueryResponse? QueryResponse;

        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken)
        {
            RegisterCalls++;
            if (RegisterResponse is not null) return Task.FromResult(RegisterResponse);
            PlayerSnapshot snapshot = Snapshot(4);
            snapshot.UserId = request.UserId;
            return Task.FromResult(new NormalSessionResponse
        {
            Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9,
            CatalogVersion = 1, CatalogFingerprint = "catalog", Player = snapshot
            });
        }
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken)
        {
            QueryCalls++;
            if (QueryResponse is not null) return Task.FromResult(QueryResponse);
            PlayerSnapshot snapshot = Snapshot(QueryRevision);
            snapshot.UserId = request.UserId;
            return Task.FromResult(new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = snapshot });
        }
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken)
        {
            CommandCalls++;
            return Task.FromResult(new NormalProgressResponse { Outcome = "Ok" });
        }
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken)
        {
            InvalidationReadCalls++;
            return Task.FromResult(ReadResponse);
        }
        public async Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken)
        {
            AckCalls++;
            if (AckGate is not null) return await AckGate.Task.WaitAsync(cancellationToken);
            return new ProgressInvalidationResponse { Outcome = "Ok" };
        }
    }

    private sealed class DelayedFirstRegisterTransport : IRemoteProgressTransport
    {
        internal int RegisterCalls;
        internal ConcurrentQueue<NormalSessionRequest> RegisterRequests { get; } = new();
        internal TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken)
        {
            RegisterRequests.Enqueue(request);
            if (Interlocked.Increment(ref RegisterCalls) == 1)
            {
                FirstStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9,
                CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot(4)
            };
        }
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => Task.FromResult(new PlayerQueryResponse { Outcome = "Unavailable" });
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken) => Task.FromResult(new NormalProgressResponse { Outcome = "Unavailable" });
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Unavailable" });
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Unavailable" });
    }

    private sealed class UnavailableRegisterTransport : IRemoteProgressTransport
    {
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken) => Task.FromResult(new NormalSessionResponse { Outcome = "Unavailable" });
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => Task.FromResult(new PlayerQueryResponse { Outcome = "Unavailable" });
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken) => Task.FromResult(new NormalProgressResponse { Outcome = "Unavailable" });
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Unavailable" });
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => Task.FromResult(new ProgressInvalidationResponse { Outcome = "Unavailable" });
    }

    private sealed class UnavailableThenCatalogMismatchTransport : IRemoteProgressTransport
    {
        private int _calls;
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref _calls);
            if (call == 1) return Task.FromResult(new NormalSessionResponse { Outcome = "Unavailable" });
            if (call == 2) return Task.FromResult(new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9,
                CatalogVersion = 99, CatalogFingerprint = "obsolete", Player = Snapshot(4)
            });
            PlayerSnapshot snapshot = Snapshot(4); snapshot.UserId = request.UserId;
            return Task.FromResult(new NormalSessionResponse
            {
                Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9,
                CatalogVersion = 1, CatalogFingerprint = "catalog", Player = snapshot
            });
        }
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ThrowingOwners(ISessionOwnershipStore inner, string point) : ISessionOwnershipStore
    {
        public bool TryAcquire(string s, string g, int z, DateTime n, TimeSpan t, out SessionOwnership o)
        { if (point == "Acquire") throw new IOException(); return inner.TryAcquire(s, g, z, n, t, out o); }
        public bool TryRenew(string s, string g, long f, int z, DateTime n, TimeSpan t, out SessionOwnership o) => inner.TryRenew(s, g, f, z, n, t, out o);
        public bool TryRenewPreservingZone(string s, string g, long f, DateTime n, TimeSpan t, out SessionOwnership o) => inner.TryRenewPreservingZone(s, g, f, n, t, out o);
        public SessionOwnershipLookup Lookup(string s, string g, DateTime n)
        { if (point == "Lookup") throw new IOException(); return inner.Lookup(s, g, n); }
        public bool TryRelease(string s, string g, long f)
        { if (point == "Release") throw new IOException(); return inner.TryRelease(s, g, f); }
        public IReadOnlyList<SessionOwnership> ListOwnedBy(string g, DateTime n) => inner.ListOwnedBy(g, n);
    }

    private sealed class ThrowingPresence(IPlayerPresenceStore inner, string point) : IPlayerPresenceStore
    {
        public bool TryUpsert(PlayerPresence p, DateTime n, TimeSpan t)
        { if (point == "Upsert") throw new IOException(); return inner.TryUpsert(p, n, t); }
        public bool TryRemove(string u, string s, string g, long f) => inner.TryRemove(u, s, g, f);
        public bool TryGet(string u, DateTime n, out PlayerPresence p) => inner.TryGet(u, n, out p);
        public IReadOnlyList<PlayerPresence> ListLive(DateTime n) => inner.ListLive(n);
    }
}
