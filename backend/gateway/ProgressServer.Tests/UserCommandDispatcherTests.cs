using Seamless.Progress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class UserCommandDispatcherTests
{
    [Fact]
    public async Task SameUserCommandsRunSerially()
    {
        var dispatcher = new UserCommandDispatcher();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();

        Task<string?> first = dispatcher.RunAsync("alice", "query", async _ =>
        {
            order.Add(1);
            entered.SetResult();
            await release.Task;
            return "first";
        }, CancellationToken.None);
        await entered.Task;
        Task<string?> second = dispatcher.RunAsync("alice", "query", _ =>
        {
            order.Add(2);
            return Task.FromResult("second");
        }, CancellationToken.None);

        Assert.False(second.IsCompleted);
        release.SetResult();
        Assert.Equal("first", await first);
        Assert.Equal("second", await second);
        Assert.Equal([1, 2], order);
    }

    [Fact]
    public async Task PendingCapsAreEnforcedGloballyAndPerUser()
    {
        var perUser = new UserCommandDispatcher(TimeProvider.System, new UserCommandDispatcher.UserCommandDispatcherOptions
        {
            MaximumTrackedUsers = 8,
            MaximumPendingCommands = 4,
            MaximumRunningCommands = 1,
            PerUserPendingCapacity = 2
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> first = perUser.RunAsync("alice", "hold", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return "first";
        }, CancellationToken.None);
        await entered.Task;
        Task<string?> queued = perUser.RunAsync("alice", "queued", _ => Task.FromResult("queued"), CancellationToken.None);
        Assert.Null(await perUser.RunAsync("alice", "overflow", _ => Task.FromResult("overflow"), CancellationToken.None));
        release.SetResult();
        Assert.Equal("first", await first);
        Assert.Equal("queued", await queued);

        var global = new UserCommandDispatcher(TimeProvider.System, new UserCommandDispatcher.UserCommandDispatcherOptions
        {
            MaximumTrackedUsers = 8,
            MaximumPendingCommands = 2,
            MaximumRunningCommands = 1,
            PerUserPendingCapacity = 2
        });
        entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first = global.RunAsync("alice", "hold", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return "first";
        }, CancellationToken.None);
        await entered.Task;
        Task<string?> waitingForRunningSlot = global.RunAsync("bob", "query", _ => Task.FromResult("bob"), CancellationToken.None);
        Assert.Null(await global.RunAsync("carol", "overflow", _ => Task.FromResult("carol"), CancellationToken.None));
        release.SetResult();
        Assert.Equal("first", await first);
        Assert.Equal("bob", await waitingForRunningSlot);
    }

    [Fact]
    public async Task QueueTimeoutReturnsBusyButCallerCancellationPropagates()
    {
        var dispatcher = new UserCommandDispatcher(TimeProvider.System, new UserCommandDispatcher.UserCommandDispatcherOptions
        {
            QueueTimeout = TimeSpan.FromMilliseconds(50)
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> held = dispatcher.RunAsync("alice", "hold", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return "held";
        }, CancellationToken.None);
        await entered.Task;

        Assert.Null(await dispatcher.RunAsync("alice", "timeout", _ => Task.FromResult("late"), CancellationToken.None));

        using var cancellation = new CancellationTokenSource();
        Task<string?> canceled = dispatcher.RunAsync("alice", "cancel", _ => Task.FromResult("never"), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);

        release.SetResult();
        Assert.Equal("held", await held);

        var actionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var actionCancellation = new CancellationTokenSource();
        Task<string?> executing = dispatcher.RunAsync("bob", "action", async token =>
        {
            actionStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "never";
        }, actionCancellation.Token);
        await actionStarted.Task;
        actionCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await executing);
    }

    [Fact]
    public async Task RetiredCandidateCannotRemoveAnAcquiredGate()
    {
        var clock = new ManualTimeProvider();
        var dispatcher = new UserCommandDispatcher(clock, new UserCommandDispatcher.UserCommandDispatcherOptions
        {
            MaximumTrackedUsers = 1,
            MaximumPendingCommands = 2,
            MaximumRunningCommands = 1,
            PerUserPendingCapacity = 2
        });
        Assert.Equal("initial", await dispatcher.RunAsync("alice", "query", _ => Task.FromResult("initial"), CancellationToken.None));
        clock.AdvanceWallClock(TimeSpan.FromHours(1));
        Assert.Null(await dispatcher.RunAsync("bob", "query", _ => Task.FromResult("bob"), CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(await dispatcher.RunAsync("bob", "query", _ => Task.FromResult("bob"), CancellationToken.None));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> reacquired = dispatcher.RunAsync("alice", "mutation", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return dispatcher.TryAcceptMutation("alice", "UpdateOffer") ? "accepted" : "rejected";
        }, CancellationToken.None);
        await entered.Task;

        clock.Advance(TimeSpan.FromSeconds(10) + TimeSpan.FromTicks(1));

        // Alice's old idle candidate is eligible for retirement, but its reacquired lease keeps the sole tracked slot occupied.
        Assert.Null(await dispatcher.RunAsync("bob", "query", _ => Task.FromResult("bob"), CancellationToken.None));
        release.SetResult();
        Assert.Equal("accepted", await reacquired);
    }

    [Fact]
    public async Task GlobalRejectionsDoNotOccupyTrackedGateSlots()
    {
        var clock = new ManualTimeProvider();
        var dispatcher = new UserCommandDispatcher(clock, new UserCommandDispatcher.UserCommandDispatcherOptions
        {
            MaximumTrackedUsers = 4,
            MaximumPendingCommands = 1,
            MaximumRunningCommands = 1,
            PerUserPendingCapacity = 1
        });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> held = dispatcher.RunAsync("held", "hold", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return "held";
        }, CancellationToken.None);
        await entered.Task;

        foreach (string rejectedUser in new[] { "rejected-a", "rejected-b", "rejected-c" })
        {
            Assert.Null(await dispatcher.RunAsync(rejectedUser, "query", _ => Task.FromResult("never"), CancellationToken.None));
        }

        release.SetResult();
        Assert.Equal("held", await held);
        clock.Advance(TimeSpan.FromSeconds(10) + TimeSpan.FromTicks(1));
        Assert.Equal("after-idle", await dispatcher.RunAsync("after-idle", "query", _ => Task.FromResult("after-idle"), CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(10) + TimeSpan.FromTicks(1));
        Assert.Equal("next", await dispatcher.RunAsync("next", "query", _ => Task.FromResult("next"), CancellationToken.None));
        Assert.Equal("still-available", await dispatcher.RunAsync("still-available", "query", _ => Task.FromResult("still-available"), CancellationToken.None));
    }

    [Fact]
    public async Task GlobalPendingRejectionDoesNotScavengeIdleGates()
    {
        var clock = new ManualTimeProvider();
        var dispatcher = new UserCommandDispatcher(clock, new UserCommandDispatcher.UserCommandDispatcherOptions
        {
            MaximumTrackedUsers = 4,
            MaximumPendingCommands = 1,
            MaximumRunningCommands = 1,
            PerUserPendingCapacity = 1
        });
        Assert.Equal("idle", await dispatcher.RunAsync("idle", "query", _ => Task.FromResult("idle"), CancellationToken.None));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> held = dispatcher.RunAsync("held", "hold", async _ =>
        {
            entered.SetResult();
            await release.Task;
            return "held";
        }, CancellationToken.None);
        await entered.Task;
        Assert.Equal(2, dispatcher.TrackedGateCount);

        clock.Advance(TimeSpan.FromSeconds(10) + TimeSpan.FromTicks(1));
        Assert.Null(await dispatcher.RunAsync("rejected", "query", _ => Task.FromResult("never"), CancellationToken.None));
        Assert.Equal(2, dispatcher.TrackedGateCount);

        release.SetResult();
        Assert.Equal("held", await held);
    }

    [Fact]
    public async Task MutationRateLimitAndCreateTradeCooldownUseTheSharedClock()
    {
        var clock = new ManualTimeProvider();
        var dispatcher = new UserCommandDispatcher(clock);

        async Task<bool> Mutate(string operation)
        {
            string? result = await dispatcher.RunAsync("alice", operation,
                _ => Task.FromResult(dispatcher.TryAcceptMutation("alice", operation) ? "yes" : "no"), CancellationToken.None);
            return result == "yes";
        }

        Assert.True(await Mutate("UpdateOffer"));
        Assert.True(await Mutate("UpdateOffer"));
        Assert.True(await Mutate("UpdateOffer"));
        Assert.True(await Mutate("UpdateOffer"));
        Assert.False(await Mutate("UpdateOffer"));
        clock.AdvanceWallClock(TimeSpan.FromHours(1));
        Assert.False(await Mutate("UpdateOffer"));

        clock.Advance(TimeSpan.FromMilliseconds(500));
        Assert.True(await Mutate("UpdateOffer"));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.True(await Mutate("CreateTrade"));
        Assert.False(await Mutate("CreateTrade"));
        clock.AdvanceWallClock(TimeSpan.FromHours(1));
        Assert.False(await Mutate("CreateTrade"));
    }

    [Fact]
    public async Task ThirtyThousandSequentialUsersAreAdmittedAcrossIdleRetirementWaves()
    {
        var clock = new ManualTimeProvider();
        var dispatcher = new UserCommandDispatcher(clock, new UserCommandDispatcher.UserCommandDispatcherOptions
        {
            MaximumTrackedUsers = 256,
            MaximumPendingCommands = 1_024,
            MaximumRunningCommands = 128,
            PerUserPendingCapacity = 8
        });

        const int usersPerWave = 250;
        const int waves = 120;
        for (int wave = 0; wave < waves; ++wave)
        {
            for (int user = 0; user < usersPerWave; ++user)
            {
                string? result = await dispatcher.RunAsync($"user-{wave}-{user}", "query", _ => Task.FromResult("ok"), CancellationToken.None);
                Assert.Equal("ok", result);
            }
            if (wave != waves - 1) clock.Advance(TimeSpan.FromSeconds(10) + TimeSpan.FromTicks(1));
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = DateTimeOffset.UnixEpoch;
        private long _timestamp;

        public override DateTimeOffset GetUtcNow() => _utcNow;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan duration)
        {
            _utcNow += duration;
            _timestamp += duration.Ticks;
        }
        internal void AdvanceWallClock(TimeSpan duration) => _utcNow += duration;
    }
}
