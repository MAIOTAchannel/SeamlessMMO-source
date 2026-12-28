using Seamless.Progression;
using Xunit;

namespace GatewayServer.Tests;

public sealed class RemoteProgressCoordinatorTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";

    [Fact]
    public async Task EventReservationForcesEmptyReadQueryAckAndRechecksSource()
    {
        var transport = new FakeTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        bool current = true;
        Assert.True(coordinator.TryReserveEventProjectionRefresh(consumer, () => current, out RemoteProgressCoordinator.EventProjectionRefreshLease? reservation));
        using (reservation)
            Assert.Equal("Ok", await coordinator.RefreshAsync(consumer, 4, (_, _) => Task.FromResult(true), reservation!, default));
        Assert.Equal((1, 1, 1), (transport.ReadCalls, transport.QueryCalls, transport.AckCalls));

        Assert.True(coordinator.TryReserveEventProjectionRefresh(consumer, () => current, out reservation));
        transport.OnQuery = () => current = false;
        using (reservation)
            Assert.Equal("Busy", await coordinator.RefreshAsync(consumer, 4, (_, _) => Task.FromResult(true), reservation!, default));
        Assert.Equal((2, 2, 1), (transport.ReadCalls, transport.QueryCalls, transport.AckCalls));
    }

    [Fact]
    public async Task RetiredGatherRefreshRejectsWhenItsDrainExpiresBeforeTheNextDrainCanBegin()
    {
        var transport = new FakeTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.True(coordinator.TryAcquireGatherFence(new RemoteProgressGatherFence(consumer, 3, 9, "frozen"), out RemoteProgressCoordinator.GatherFenceLease? gather));
        using (gather!)
        {
            Assert.True(coordinator.TryAcquireReplacementDrainFence(consumer, out RemoteProgressCoordinator.ReplacementDrainFenceLease? firstDrain));
            using (firstDrain!)
            {
                Assert.True(coordinator.TryReserveRetiredGatherProjectionRefresh(gather, firstDrain, consumer, out RemoteProgressCoordinator.GatherProjectionRefreshLease? refresh));
                transport.OnRead = () =>
                {
                    firstDrain.Dispose();
                    // The in-flight opaque refresh keeps its reservation, so a second drain cannot
                    // overlap it and borrow the old capability before the next authority starts.
                    Assert.False(coordinator.TryAcquireReplacementDrainFence(consumer, out _));
                };
                using (refresh!) Assert.Equal("Busy", await coordinator.RefreshAsync(consumer, 1, (_, _) => Task.FromResult(true), refresh, default));
                Assert.True(coordinator.TryAcquireReplacementDrainFence(consumer, out RemoteProgressCoordinator.ReplacementDrainFenceLease? secondDrain));
                secondDrain!.Dispose();
            }
        }
        Assert.Equal((1, 0, 0), (transport.ReadCalls, transport.QueryCalls, transport.AckCalls));
    }

    [Fact]
    public async Task AdmissionSendsOnlyFrozenCanonicalMetadataAndStoresCompleteSnapshot()
    {
        var transport = new FakeTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressAdmissionRequest request = Admission();
        RemoteProgressAdmissionResult result = await coordinator.AdmitAsync(request, default);
        Assert.True(result.IsAdmitted);
        Assert.NotNull(transport.Register);
        Assert.Equal(2, transport.Register!.ProtocolVersion);
        Assert.Equal(Auth, transport.Register.AuthSessionId);
        Assert.Equal(Claim, transport.Register.ConsumerClaimId);
        Assert.Equal(string.Empty, transport.Register.SessionId);
        Assert.DoesNotContain("RawAuthToken", System.Text.Json.JsonSerializer.Serialize(transport.Register));
        Assert.NotSame(transport.RegisterResponse.Player, result.Snapshot);
    }

    [Fact]
    public async Task AdmissionPreservesOnlyTheValidatedRecoveryDiscoveryHint()
    {
        var transport = new FakeTransport();
        transport.RegisterResponse.RecoveryPlacementHint = new RecoveryPlacementHint
        {
            State = "Active", PlacementId = "11111111-1111-1111-1111-111111111111",
            ZoneId = "22222222-2222-2222-2222-222222222222", ZoneName = "zone-a", SessionEpoch = 2
        };
        RemoteProgressAdmissionResult result = await new RemoteProgressCoordinator(transport).AdmitAsync(Admission(), default);
        Assert.True(result.IsAdmitted);
        Assert.NotNull(result.RecoveryPlacementHint);
        transport.RegisterResponse.RecoveryPlacementHint!.ZoneName = "mutated";
        Assert.Equal("zone-a", result.RecoveryPlacementHint!.ZoneName);
    }

    [Fact]
    public async Task UnknownCommandBlocksDifferentKeyUntilTheSameKeyIsReplayed()
    {
        var transport = new FakeTransport { CommandOutcomes = new Queue<string>(["Unavailable", "Ok"]) };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        NormalProgressCommand command = Command();
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, command), default)).Outcome);
        NormalProgressCommand different = Command(); different.Sequence = 10;
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, different), default)).Outcome);
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, command), default)).Outcome);
        Assert.Equal(2, transport.CommandCalls);
    }

    [Fact]
    public async Task SharedCommandValidatorAllowsSmallerSequenceOutOfOrderAndRejectsUnrecordedState()
    {
        var transport = new FakeTransport();
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        transport.ExecuteAsyncImpl = (request, _) => Task.FromResult(request.Command.Sequence == 9
            ? new NormalProgressResponse { Outcome = "SequenceOutOfOrder", CommandEpoch = 3, NextSequence = 8, ProgressRevision = 0, ChangedDomains = [] }
            : FakeTransport.Ok(request));

        Assert.Equal("SequenceOutOfOrder", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        NormalProgressCommand expectedKey = Command(); expectedKey.Sequence = 8;
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, expectedKey), default)).Outcome);

        var malformedTransport = new FakeTransport
        {
            ExecuteAsyncImpl = (request, _) => Task.FromResult(new NormalProgressResponse
            {
                Outcome = "SequenceOutOfOrder", CommandEpoch = request.Command.CommandEpoch, NextSequence = 8,
                ProgressRevision = 0, ChangedDomains = ["Inventory"], Player = Snapshot(),
            })
        };
        var malformedCoordinator = new RemoteProgressCoordinator(malformedTransport);
        RemoteProgressConsumer malformedConsumer = (await malformedCoordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.Equal("Unavailable", (await malformedCoordinator.ExecuteAsync(new(malformedConsumer, Command()), default)).Outcome);
    }

    [Fact]
    public async Task CoordinatorRejectsDeepSnapshotViolationsWithoutUpdatingOrUnfencingAnotherKey()
    {
        Action<PlayerSnapshot>[] invalid =
        [
            player => player.CatalogVersion = 2,
            player => player.CatalogFingerprint = "other",
            player => player.Inventory = [Stack(0), Stack(0)],
            player => player.Inventory = [Stack(24)],
            player => player.Equipment = [Equipment(3)],
            player => player.Quests = [new ProgressQuestSnapshot { QuestId = "quest", ObjectiveCounts = [-1] }],
            player => player.SkillLoadout = ["skill"],
        ];

        foreach (Action<PlayerSnapshot> mutate in invalid)
        {
            var transport = new FakeTransport();
            var coordinator = new RemoteProgressCoordinator(transport);
            RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
            int calls = 0;
            transport.ExecuteAsyncImpl = (request, _) =>
            {
                calls++;
                NormalProgressResponse response = FakeTransport.Ok(request);
                if (calls == 1) mutate(response.Player!);
                return Task.FromResult(response);
            };

            NormalProgressCommand first = Command();
            NormalProgressCommand different = Command(); different.Sequence = 10;
            Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, first), default)).Outcome);
            Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, different), default)).Outcome);
            Assert.Equal(1, transport.CommandCalls);
            Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, first), default)).Outcome);
            Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, different), default)).Outcome);
            Assert.Equal(3, transport.CommandCalls);
        }
    }

    [Fact]
    public async Task RefreshQueriesButDoesNotApplyOrCacheAnInvalidDeepSnapshot()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] },
            QueryResponse = QueryResponse(5),
        };
        transport.QueryResponse!.Player!.Inventory = [Stack(24)];
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        bool applied = false;

        Assert.Equal("Unavailable", await coordinator.RefreshAsync(consumer, 5, (_, _) => { applied = true; return Task.FromResult(true); }, default));
        Assert.False(applied);
        Assert.Equal(0, transport.AckCalls);
    }

    [Fact]
    public async Task UnknownAdmissionAllowsOnlyTheSameClaimToRetry()
    {
        var transport = new FakeTransport();
        int calls = 0;
        transport.RegisterAsyncImpl = (_, _) => Task.FromResult(++calls == 1
            ? new NormalSessionResponse { Outcome = "Unavailable" }
            : transport.RegisterResponse);
        var coordinator = new RemoteProgressCoordinator(transport);
        Assert.Equal("Unavailable", (await coordinator.AdmitAsync(Admission(), default)).Outcome);
        Assert.Equal("Unknown", (await coordinator.AdmitAsync(Admission() with { ConsumerClaimId = "00000000-0000-0000-0000-000000000013" }, default)).Outcome);
        Assert.True((await coordinator.AdmitAsync(Admission(), default)).IsAdmitted);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RefreshQueriesAppliesThenAcknowledgesAndApplyFailureDoesNotAck()
    {
        var transport = new FakeTransport { ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 4, EventKind = "Buy" }] } };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        var order = new List<string>();
        transport.OnQuery = () => order.Add("query");
        transport.OnAck = () => order.Add("ack");
        Assert.Equal("Ok", await coordinator.RefreshAsync(consumer, 4, (snapshot, _) => { order.Add("apply"); return Task.FromResult(true); }, default));
        Assert.Equal(["query", "apply", "ack"], order);
        Assert.Equal("ApplyFailed", await coordinator.RefreshAsync(consumer, 4, (_, _) => Task.FromResult(false), default));
        Assert.Equal(1, transport.AckCalls);
    }

    [Fact]
    public async Task RefreshNeverAppliesARevisionOlderThanTheCachedSnapshotAndDoesNotCacheCallbackMutation()
    {
        var transport = new FakeTransport { ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 4, EventKind = "Refresh" }] } };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        transport.QueryResponse = QueryResponse(4);
        Assert.Equal("Ok", await coordinator.RefreshAsync(consumer, 0, (snapshot, _) => { snapshot.ProgressRevision = 999; snapshot.UserId = "mutated"; return Task.FromResult(true); }, default));
        Assert.Equal(1, transport.AckCalls);
        transport.QueryResponse = QueryResponse(3);
        bool applied = false;
        Assert.Equal("Unavailable", await coordinator.RefreshAsync(consumer, 0, (_, _) => { applied = true; return Task.FromResult(true); }, default));
        Assert.False(applied);
        Assert.Equal(1, transport.AckCalls);
    }

    [Fact]
    public async Task CancellationAfterAdmissionTransportStartsFencesDifferentClaimButAllowsSameClaim()
    {
        var transport = new FakeTransport();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.RegisterAsyncImpl = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); return transport.RegisterResponse; };
        var coordinator = new RemoteProgressCoordinator(transport);
        using var cancellation = new CancellationTokenSource();
        Task<RemoteProgressAdmissionResult> pending = coordinator.AdmitAsync(Admission(), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); cancellation.Cancel();
        Assert.Equal("Canceled", (await pending).Outcome);
        Assert.Equal("Unknown", (await coordinator.AdmitAsync(Admission() with { ConsumerClaimId = "00000000-0000-0000-0000-000000000013" }, default)).Outcome);
        transport.RegisterAsyncImpl = null;
        Assert.True((await coordinator.AdmitAsync(Admission(), default)).IsAdmitted);
    }

    [Fact]
    public async Task CancellationAfterCommandTransportStartsFencesDifferentKeyButAllowsTheSameKey()
    {
        var transport = new FakeTransport();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ExecuteAsyncImpl = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); return new NormalProgressResponse(); };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        using var cancellation = new CancellationTokenSource();
        Task<NormalProgressResponse> pending = coordinator.ExecuteAsync(new(consumer, Command()), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); cancellation.Cancel();
        Assert.Equal("Canceled", (await pending).Outcome);
        NormalProgressCommand different = Command(); different.Sequence = 10;
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, different), default)).Outcome);
        transport.ExecuteAsyncImpl = null;
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
    }

    [Fact]
    public async Task QueuedCommandFreezesItsKeyAndPayloadBeforeAwaitingTheUserLane()
    {
        var transport = new FakeTransport();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        transport.ExecuteAsyncImpl = async (request, ct) =>
        {
            transport.Commands.Add(request);
            if (++calls == 1) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            return FakeTransport.Ok(request);
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Task<NormalProgressResponse> first = coordinator.ExecuteAsync(new(consumer, Command()), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        NormalProgressCommand queued = Command(); queued.Sequence = 10;
        Task<NormalProgressResponse> second = coordinator.ExecuteAsync(new(consumer, queued), default);
        queued.Sequence = 99; queued.Operation = "Buy";
        release.TrySetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(10, transport.Commands[1].Command.Sequence);
        Assert.Equal("UseItem", transport.Commands[1].Command.Operation);
    }

    [Fact]
    public async Task SuccessfulCommandRefreshesIdleTimeBeforeTrim()
    {
        DateTimeOffset now = new(2026, 9, 11, 0, 0, 0, TimeSpan.Zero);
        var coordinator = new RemoteProgressCoordinator(new FakeTransport(), new RemoteProgressCoordinatorOptions(1), () => now);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        now = now.AddMinutes(1);
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        coordinator.TrimIdle(now);
        Assert.Equal("Busy", (await coordinator.AdmitAsync(Admission() with { UserId = "bob" }, default)).Outcome);
    }

    [Fact]
    public async Task PerUserPendingBoundRejectsNinthQueuedWorkAndCancellationReleasesIt()
    {
        var transport = new FakeTransport();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.RegisterAsyncImpl = async (_, ct) => { await gate.Task.WaitAsync(ct); return transport.RegisterResponse; };
        var coordinator = new RemoteProgressCoordinator(transport, new RemoteProgressCoordinatorOptions(1, 8, 32 * 1024, TimeSpan.FromMilliseconds(30)));
        Task<RemoteProgressAdmissionResult> first = coordinator.AdmitAsync(Admission(), default);
        await Task.Delay(10);
        Task<RemoteProgressAdmissionResult>[] pending = Enumerable.Range(0, 8).Select(i => coordinator.AdmitAsync(Admission() with { ConsumerClaimId = $"00000000-0000-0000-0000-{i + 20:000000000000}" }, default)).ToArray();
        Assert.Equal("Busy", (await coordinator.AdmitAsync(Admission() with { ConsumerClaimId = "00000000-0000-0000-0000-000000000099" }, default)).Outcome);
        gate.TrySetResult();
        await first;
        await Task.WhenAll(pending);
    }

    [Fact]
    public async Task TrackedUserLimitFailsClosedUntilIdleStateIsTrimmed()
    {
        DateTimeOffset now = new(2026, 9, 11, 0, 0, 0, TimeSpan.Zero);
        var transport = new FakeTransport();
        transport.RegisterAsyncImpl = (request, _) =>
        {
            PlayerSnapshot snapshot = Snapshot(); snapshot.UserId = request.UserId;
            return Task.FromResult(new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "catalog", Player = snapshot });
        };
        var coordinator = new RemoteProgressCoordinator(transport, new RemoteProgressCoordinatorOptions(1), () => now);
        Assert.True((await coordinator.AdmitAsync(Admission(), default)).IsAdmitted);
        Assert.Equal("Busy", (await coordinator.AdmitAsync(Admission() with { UserId = "bob" }, default)).Outcome);
        now = now.AddMinutes(1);
        coordinator.TrimIdle(now);
        Assert.True((await coordinator.AdmitAsync(Admission() with { UserId = "bob" }, default)).IsAdmitted);
    }

    [Fact]
    public async Task PreCanceledNewAdmissionDoesNotConsumeTheTrackedUserSlot()
    {
        var transport = UserAwareTransport();
        var coordinator = new RemoteProgressCoordinator(transport, new RemoteProgressCoordinatorOptions(1));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Equal("Canceled", (await coordinator.AdmitAsync(Admission(), cancellation.Token)).Outcome);
        Assert.True((await coordinator.AdmitAsync(Admission() with { UserId = "bob" }, default)).IsAdmitted);
        Assert.Equal(1, transport.RegisterCalls);
    }

    [Fact]
    public async Task QueuedAdmissionCancellationDoesNotTransmitOrFenceAndTheLaneContinues()
    {
        var transport = UserAwareTransport();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.RegisterAsyncImpl = async (request, ct) =>
        {
            if (transport.RegisterCalls == 1) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            return transport.ResponseFor(request.UserId);
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        Task<RemoteProgressAdmissionResult> first = coordinator.AdmitAsync(Admission(), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource();
        Task<RemoteProgressAdmissionResult> queued = coordinator.AdmitAsync(Admission() with { ConsumerClaimId = "00000000-0000-0000-0000-000000000013" }, cancellation.Token);
        cancellation.Cancel();
        Assert.Equal("Canceled", (await queued).Outcome);
        release.TrySetResult();
        Assert.True((await first).IsAdmitted);
        Assert.True((await coordinator.AdmitAsync(Admission() with { ConsumerClaimId = "00000000-0000-0000-0000-000000000013" }, default)).IsAdmitted);
        Assert.Equal(2, transport.RegisterCalls);
    }

    [Fact]
    public async Task QueuedExecuteAndRefreshCancellationDoNotTransmitOrFence()
    {
        var transport = new FakeTransport();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.ExecuteAsyncImpl = async (request, ct) =>
        {
            if (transport.CommandCalls == 1) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            return FakeTransport.Ok(request);
        };
        var coordinator = new RemoteProgressCoordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Task<NormalProgressResponse> first = coordinator.ExecuteAsync(new(consumer, Command()), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var executeCancellation = new CancellationTokenSource();
        NormalProgressCommand queuedCommand = Command(); queuedCommand.Sequence = 10;
        Task<NormalProgressResponse> queuedExecute = coordinator.ExecuteAsync(new(consumer, queuedCommand), executeCancellation.Token);
        using var refreshCancellation = new CancellationTokenSource();
        Task<string> queuedRefresh = coordinator.RefreshAsync(consumer, 0, (_, _) => Task.FromResult(true), refreshCancellation.Token);
        executeCancellation.Cancel(); refreshCancellation.Cancel();
        Assert.Equal("Canceled", (await queuedExecute).Outcome);
        Assert.Equal("Canceled", await queuedRefresh);
        release.TrySetResult();
        Assert.Equal("Ok", (await first).Outcome);
        Assert.Equal(1, transport.CommandCalls);
        Assert.Equal(0, transport.ReadCalls);
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, queuedCommand), default)).Outcome);
    }

    [Fact]
    public async Task ActiveLeasesKeepAStateReferencedUntilTheOtherAdmissionAndCommandComplete()
    {
        var transport = UserAwareTransport();
        var firstLease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hooks = 0;
        var coordinator = new RemoteProgressCoordinator(transport, new RemoteProgressCoordinatorOptions(1));
        coordinator.BeforeEnterAsync = _ =>
        {
            if (Interlocked.Increment(ref hooks) == 1)
            {
                firstLease.TrySetResult();
                return releaseFirst.Task;
            }
            secondLease.TrySetResult();
            return releaseSecond.Task;
        };

        using var firstCancellation = new CancellationTokenSource();
        Task<RemoteProgressAdmissionResult> first = coordinator.AdmitAsync(Admission(), firstCancellation.Token);
        await firstLease.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<RemoteProgressAdmissionResult> second = coordinator.AdmitAsync(Admission(), default);
        await secondLease.Task.WaitAsync(TimeSpan.FromSeconds(2));

        coordinator.TrimIdle(DateTimeOffset.MaxValue);
        Assert.Equal("Busy", (await coordinator.AdmitAsync(Admission() with { UserId = "bob" }, default)).Outcome);

        firstCancellation.Cancel();
        releaseFirst.TrySetResult();
        Assert.Equal("Canceled", (await first).Outcome);
        releaseSecond.TrySetResult();
        RemoteProgressConsumer consumer = (await second).Consumer!.Value;

        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        Assert.Equal("Busy", (await coordinator.AdmitAsync(Admission() with { UserId = "bob" }, default)).Outcome);
    }

    [Fact]
    public async Task FinalPreSendCancellationLeaseReleaseRemovesThePristineState()
    {
        var transport = UserAwareTransport();
        var firstLease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int hooks = 0;
        var coordinator = new RemoteProgressCoordinator(transport, new RemoteProgressCoordinatorOptions(1));
        coordinator.BeforeEnterAsync = _ =>
        {
            if (Interlocked.Increment(ref hooks) == 1)
            {
                firstLease.TrySetResult();
                return releaseFirst.Task;
            }
            secondLease.TrySetResult();
            return releaseSecond.Task;
        };

        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        Task<RemoteProgressAdmissionResult> first = coordinator.AdmitAsync(Admission(), firstCancellation.Token);
        await firstLease.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<RemoteProgressAdmissionResult> second = coordinator.AdmitAsync(Admission(), secondCancellation.Token);
        await secondLease.Task.WaitAsync(TimeSpan.FromSeconds(2));

        firstCancellation.Cancel();
        secondCancellation.Cancel();
        releaseFirst.TrySetResult();
        Assert.Equal("Canceled", (await first).Outcome);
        releaseSecond.TrySetResult();
        Assert.Equal("Canceled", (await second).Outcome);

        Assert.True((await coordinator.AdmitAsync(Admission() with { UserId = "bob" }, default)).IsAdmitted);
        Assert.Equal(1, transport.RegisterCalls);
    }

    private static RemoteProgressAdmissionRequest Admission() => new("alice", Auth, Claim, "gateway-a", 7, 1, "catalog");
    private static NormalProgressCommand Command() => new() { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 1 };
    private static ProgressInventoryStack Stack(int slot) => new() { StackId = Guid.NewGuid().ToString("D"), Slot = slot, ItemId = "item", DefinitionVersion = 1, Quantity = 1 };
    private static ProgressEquipmentStack Equipment(int slot) => new() { StackId = Guid.NewGuid().ToString("D"), EquipmentSlot = slot, ItemId = "item", DefinitionVersion = 1 };
    private static PlayerSnapshot Snapshot() => new() { UserId = "alice", ProgressRevision = 4, CatalogVersion = 1, CatalogFingerprint = "catalog", Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] };
    private static PlayerQueryResponse QueryResponse(long revision) { PlayerSnapshot snapshot = Snapshot(); snapshot.ProgressRevision = revision; return new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = snapshot }; }
    private static FakeTransport UserAwareTransport()
    {
        var transport = new FakeTransport();
        transport.RegisterAsyncImpl = (request, _) => Task.FromResult(transport.ResponseFor(request.UserId));
        return transport;
    }

    private sealed class FakeTransport : IRemoteProgressTransport
    {
        internal NormalSessionRequest? Register;
        internal NormalSessionResponse RegisterResponse = new() { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() };
        internal Func<NormalSessionRequest, CancellationToken, Task<NormalSessionResponse>>? RegisterAsyncImpl;
        internal Func<NormalProgressCommandEnvelope, CancellationToken, Task<NormalProgressResponse>>? ExecuteAsyncImpl;
        internal Queue<string> CommandOutcomes = new();
        internal int RegisterCalls, CommandCalls, AckCalls, ReadCalls, QueryCalls;
        internal List<NormalProgressCommandEnvelope> Commands = [];
        internal Action? OnRead, OnQuery, OnAck;
        internal ProgressInvalidationResponse ReadResponse = new() { Outcome = "Ok" };
        internal PlayerQueryResponse? QueryResponse;
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken ct) { RegisterCalls++; Register = request; return RegisterAsyncImpl?.Invoke(request, ct) ?? Task.FromResult(RegisterResponse); }
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken ct) { QueryCalls++; OnQuery?.Invoke(); return Task.FromResult(QueryResponse ?? new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() }); }
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken ct)
        {
            CommandCalls++;
            if (ExecuteAsyncImpl is not null) return ExecuteAsyncImpl(request, ct);
            if (CommandOutcomes.Count == 0) return Task.FromResult(Ok(request));
            string outcome = CommandOutcomes.Dequeue();
            return Task.FromResult(outcome == "Ok" ? Ok(request) : new NormalProgressResponse { Outcome = outcome, CommandEpoch = request.Command.CommandEpoch, NextSequence = request.Command.Sequence, ProgressRevision = 4 });
        }
        internal static NormalProgressResponse Ok(NormalProgressCommandEnvelope request) { return new NormalProgressResponse { Outcome = "Ok", Recorded = true, CommandEpoch = request.Command.CommandEpoch, NextSequence = request.Command.Sequence + 1, ProgressRevision = 4, ChangedDomains = ["Inventory"], Player = Snapshot() }; }
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken ct) { ReadCalls++; OnRead?.Invoke(); return Task.FromResult(ReadResponse); }
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken ct) { AckCalls++; OnAck?.Invoke(); return Task.FromResult(new ProgressInvalidationResponse { Outcome = "Ok" }); }
        internal NormalSessionResponse ResponseFor(string user)
        {
            PlayerSnapshot snapshot = Snapshot(); snapshot.UserId = user;
            return new NormalSessionResponse { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "catalog", Player = snapshot };
        }
    }
}
