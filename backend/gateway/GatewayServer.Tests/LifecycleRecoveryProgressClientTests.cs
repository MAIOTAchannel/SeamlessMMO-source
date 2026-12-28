using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Seamless.Progression;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;
using Xunit;

namespace GatewayServer.Tests;

public sealed class LifecycleRecoveryProgressClientTests
{
    private const string Secret = "test-only-lifecycle-recovery-secret";

    [Theory]
    [InlineData(0, "/api/progress/lifecycle-recovery/claims/create")]
    [InlineData(1, "/api/progress/lifecycle-recovery/claims/checkpoint")]
    [InlineData(2, "/api/progress/lifecycle-recovery/claims/takeover")]
    [InlineData(3, "/api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover")]
    [InlineData(4, "/api/progress/lifecycle-recovery/claims/complete")]
    [InlineData(5, "/api/progress/lifecycle-recovery/completions/query")]
    [InlineData(6, "/api/progress/lifecycle-recovery/lifecycle/inspect")]
    [InlineData(7, "/api/progress/lifecycle-recovery/lifecycle/advance-close")]
    [InlineData(8, "/api/progress/lifecycle-recovery/lifecycle/advance-switch")]
    [InlineData(9, "/api/progress/lifecycle-recovery/lifecycle/prepared-cancel")]
    [InlineData(10, "/api/progress/lifecycle-recovery/recovered-events/lease")]
    [InlineData(11, "/api/progress/lifecycle-recovery/recovered-events/submit")]
    [InlineData(12, "/api/progress/lifecycle-recovery/recovered-gather/lease")]
    [InlineData(13, "/api/progress/lifecycle-recovery/recovered-gather/query")]
    [InlineData(14, "/api/progress/lifecycle-recovery/claims/current-consumer")]
    public async Task EveryRouteSendsOneBoundedAuthenticatedJsonRequest(int route, string expectedPath)
    {
        Context context = CreateContext(); string? body = null;
        using var client = Client(new Handler(async (request, ct) =>
        {
            Assert.Equal(expectedPath, request.RequestUri!.AbsolutePath);
            Assert.Equal(Secret, request.Headers.GetValues("X-Progress-Secret").Single());
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            body = await request.Content.ReadAsStringAsync(ct);
            return Reply(Failure(route, context));
        }));
        Assert.Equal("InvalidInput", await InvokeOutcome(route, client, context));
        Assert.NotNull(body); Assert.True(JsonDocument.Parse(body!).RootElement.TryGetProperty("ProtocolVersion", out _));
    }

    [Theory]
    [InlineData(0, "Ok")]
    [InlineData(1, "Ok")]
    [InlineData(2, "Ok")]
    [InlineData(3, "Ok")]
    [InlineData(4, "Completed")]
    [InlineData(5, "Completed")]
    [InlineData(6, "Ok")]
    [InlineData(7, "Ok")]
    [InlineData(8, "Ok")]
    [InlineData(9, "Ok")]
    [InlineData(10, "LeaseIssued")]
    [InlineData(11, "Ok")]
    [InlineData(12, "LeaseIssued")]
    [InlineData(13, "NotRecorded")]
    [InlineData(14, "Ok")]
    public async Task EveryRouteAcceptsItsExactSuccessShape(int route, string outcome)
    {
        Context context = CreateContext(); object response = Success(route, context);
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(response))));
        Assert.Equal(outcome, await InvokeOutcome(route, client, context));
    }

    [Fact]
    public async Task CallerMutationCannotChangeRetainedNestedRequest()
    {
        Context context = CreateContext(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); string? body = null;
        using var client = Client(new Handler(async (request, ct) =>
        {
            entered.TrySetResult(); await release.Task.WaitAsync(ct); body = await request.Content!.ReadAsStringAsync(ct);
            return Reply(new LifecycleRecoveryEventResponse { Outcome = "InvalidInput", EventId = context.EventId });
        }));
        LifecycleRecoveryEventSubmitRequest request = EventSubmit(context);
        Task<LifecycleRecoveryEventResponse> pending = client.SubmitRecoveredEventAsync(request, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        request.ExpectedClaim.UserId = "mutated"; request.CurrentRecoveryAuthority.GatewayInstanceId = "mutated";
        request.CurrentTransport.ZoneName = "mutated"; request.Lease.EventId = Id(99);
        request.Lease.CurrentTransport.ZoneId = "mutated"; request.SavedEventBytes[0] = 0;
        release.TrySetResult(); Assert.Equal("InvalidInput", (await pending).Outcome);
        LifecycleRecoveryEventSubmitRequest frozen = JsonSerializer.Deserialize<LifecycleRecoveryEventSubmitRequest>(body!)!;
        Assert.Equal(context.Active.OriginalC2.UserId, frozen.ExpectedClaim.UserId);
        Assert.Equal(context.Owner.GatewayInstanceId, frozen.CurrentRecoveryAuthority.GatewayInstanceId);
        Assert.Equal(context.Active.OriginalC2.ZoneName, frozen.CurrentTransport.ZoneName);
        Assert.Equal(context.EventId, frozen.Lease.EventId);
        Assert.Equal(context.Active.OriginalC2.ZoneId, frozen.Lease.CurrentTransport.ZoneId);
        Assert.NotEqual(0, frozen.SavedEventBytes[0]);
    }

    [Fact]
    public async Task GatherIdentityAndLeaseAreFrozenBeforeQueueing()
    {
        Context context = CreateContext(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); string? body = null;
        using var client = Client(new Handler(async (request, ct) =>
        {
            entered.TrySetResult(); await release.Task.WaitAsync(ct); body = await request.Content!.ReadAsStringAsync(ct);
            return Reply(new LifecycleRecoveryGatherResponse { Outcome = "InvalidInput" });
        }));
        NormalProgressLifecycleRecoveredGatherQuery request = GatherQuery(context);
        Task<LifecycleRecoveryGatherResponse> pending = client.QueryRecoveredGatherAsync(request, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        request.CurrentTransport.ZoneName = "mutated"; request.Lease.PermitId = Id(99);
        release.TrySetResult(); Assert.Equal("InvalidInput", (await pending).Outcome);
        NormalProgressLifecycleRecoveredGatherQuery frozen = JsonSerializer.Deserialize<NormalProgressLifecycleRecoveredGatherQuery>(body!)!;
        Assert.Equal(context.Active.OriginalC2.ZoneName, frozen.CurrentTransport.ZoneName);
        Assert.Equal(context.Active.LatestPermit!.PermitId, frozen.Lease.PermitId);
        Assert.False(JsonDocument.Parse(body!).RootElement.TryGetProperty("Command", out _));
    }

    [Fact]
    public async Task CurrentConsumerLookupFreezesWholeRequestAndRejectsMutatedOrExtraResponseFields()
    {
        Context context = CreateContext();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? body = null;
        using var client = Client(new Handler(async (http, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            body = await http.Content!.ReadAsStringAsync(ct);
            return Reply(CurrentConsumerSuccess(context));
        }));
        LifecycleRecoveryCurrentConsumerLookupRequest request = CurrentConsumerLookup(context);
        Task<LifecycleRecoveryCurrentConsumerLookupResponse> pending = client.LookupCurrentConsumerAsync(request, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        request.UserId = "mutated";
        request.RecoveryId = Id(97);
        request.OriginalAuthorityKey = "mutated";
        request.AuthorityRecord[0] ^= 0xff;
        request.CurrentRecoveryAuthority.GatewayInstanceId = "mutated";
        request.CurrentRecoveryAuthority.RoutingOwnerFencingToken++;
        request.CurrentRecoveryAuthority.ZoneRegistrationValidated = false;
        request.CurrentRecoveryAuthority.RecoveryLeaseValidated = false;
        request.CurrentRecoveryAuthority.RedisOwnershipValidated = false;
        release.TrySetResult();
        LifecycleRecoveryCurrentConsumerLookupResponse result = await pending;
        Assert.Equal("Ok", result.Outcome);
        LifecycleRecoveryCurrentConsumerLookupRequest frozen = JsonSerializer.Deserialize<LifecycleRecoveryCurrentConsumerLookupRequest>(body!)!;
        Assert.Equal(context.User, frozen.UserId);
        Assert.Equal(context.Active.Correlations.RecoveryId, frozen.RecoveryId);
        Assert.Equal(LifecycleRecoveryOriginalAuthorityKey.Compute(context.Active.OriginalC2), frozen.OriginalAuthorityKey);
        Assert.Equal(Encode(context.Active), frozen.AuthorityRecord);
        Assert.Equal(context.Owner.GatewayInstanceId, frozen.CurrentRecoveryAuthority.GatewayInstanceId);
        Assert.Equal(context.Owner.RoutingOwnerFencingToken, frozen.CurrentRecoveryAuthority.RoutingOwnerFencingToken);
        Assert.True(frozen.CurrentRecoveryAuthority.ZoneRegistrationValidated);
        Assert.True(frozen.CurrentRecoveryAuthority.RecoveryLeaseValidated);
        Assert.True(frozen.CurrentRecoveryAuthority.RedisOwnershipValidated);

        LifecycleRecoveryCurrentConsumerLookupResponse response = CurrentConsumerSuccess(context);
        foreach (Action<LifecycleRecoveryCurrentConsumerLookupResponse> mutate in new Action<LifecycleRecoveryCurrentConsumerLookupResponse>[]
        {
            r => r.UserId = "other", r => r.RecoveryId = Id(99), r => r.OriginalAuthorityKey = "other",
            r => r.SidecarGeneration++, r => r.SidecarSha256 = new string('0', 64),
            r => r.CurrentOrdinaryConsumer!.SessionEpoch++, r => r.CurrentOrdinaryConsumer!.AuthSessionId = Id(98),
            r => r.CurrentOrdinaryConsumer!.ConsumerEpoch = 0, r => r.CurrentOrdinaryConsumer!.ConsumerClaimId = Id(96),
            r => r.CurrentOrdinaryConsumer!.GatewayInstanceId = "other", r => r.CurrentOrdinaryConsumer!.RoutingOwnerFencingToken++,
        })
        {
            LifecycleRecoveryCurrentConsumerLookupResponse changed = Clone(response); mutate(changed);
            using var invalidClient = Client(new Handler((_, _) => Task.FromResult(Reply(changed))));
            Assert.Equal("Unavailable", (await invalidClient.LookupCurrentConsumerAsync(CurrentConsumerLookup(context), default)).Outcome);
        }

        LifecycleRecoveryCurrentConsumerLookupRequest higherRequest = CurrentConsumerLookup(context);
        higherRequest.CurrentRecoveryAuthority.GatewayInstanceId = "gateway-new-recovery";
        higherRequest.CurrentRecoveryAuthority.RoutingOwnerFencingToken = 4;
        LifecycleRecoveryCurrentConsumerLookupResponse higher = Clone(response);
        higher.CurrentOrdinaryConsumer!.ConsumerEpoch++;
        higher.CurrentOrdinaryConsumer.ConsumerClaimId = Id(95);
        higher.CurrentOrdinaryConsumer.GatewayInstanceId = "gateway-current";
        higher.CurrentOrdinaryConsumer.RoutingOwnerFencingToken = 3;
        using (var higherClient = Client(new Handler((_, _) => Task.FromResult(Reply(higher)))))
            Assert.Equal("Ok", (await higherClient.LookupCurrentConsumerAsync(higherRequest, default)).Outcome);
        higher.CurrentOrdinaryConsumer.RoutingOwnerFencingToken = 4;
        using (var equalForeignOwnerClient = Client(new Handler((_, _) => Task.FromResult(Reply(higher)))))
            Assert.Equal("Unavailable", (await equalForeignOwnerClient.LookupCurrentConsumerAsync(higherRequest, default)).Outcome);
        higher.CurrentOrdinaryConsumer.RoutingOwnerFencingToken = 5;
        using (var higherOwnerClient = Client(new Handler((_, _) => Task.FromResult(Reply(higher)))))
            Assert.Equal("Unavailable", (await higherOwnerClient.LookupCurrentConsumerAsync(higherRequest, default)).Outcome);
        string responseJson = JsonSerializer.Serialize(response);
        string extra = responseJson.TrimEnd('}') + ",\"Extra\":true}";
        using var extraClient = Client(new Handler((_, _) => Task.FromResult(Raw(extra))));
        Assert.Equal("Unavailable", (await extraClient.LookupCurrentConsumerAsync(CurrentConsumerLookup(context), default)).Outcome);
        string duplicate = responseJson.Replace("\"Outcome\":\"Ok\"", "\"Outcome\":\"Ok\",\"Outcome\":\"Ok\"");
        using var duplicateClient = Client(new Handler((_, _) => Task.FromResult(Raw(duplicate))));
        Assert.Equal("Unavailable", (await duplicateClient.LookupCurrentConsumerAsync(CurrentConsumerLookup(context), default)).Outcome);
        string nestedExtra = responseJson.Replace(
            "\"GatewayInstanceId\":\"gateway-original\"",
            "\"GatewayInstanceId\":\"gateway-original\",\"Extra\":true");
        Assert.NotEqual(responseJson, nestedExtra);
        using var nestedExtraClient = Client(new Handler((_, _) => Task.FromResult(Raw(nestedExtra))));
        Assert.Equal("Unavailable", (await nestedExtraClient.LookupCurrentConsumerAsync(CurrentConsumerLookup(context), default)).Outcome);
        string consumerClaimProperty = $"\"ConsumerClaimId\":\"{context.Active.OriginalC2.ConsumerClaimId}\"";
        string nestedDuplicate = responseJson.Replace(consumerClaimProperty,
            consumerClaimProperty + "," + consumerClaimProperty);
        Assert.NotEqual(responseJson, nestedDuplicate);
        using var nestedDuplicateClient = Client(new Handler((_, _) => Task.FromResult(Raw(nestedDuplicate))));
        Assert.Equal("Unavailable", (await nestedDuplicateClient.LookupCurrentConsumerAsync(CurrentConsumerLookup(context), default)).Outcome);
    }

    [Fact]
    public async Task GlobalCapacityIncludesRunningAndWaitingAndReleasesEverySlot()
    {
        Context context = CreateContext(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (_, ct) =>
        {
            entered.TrySetResult(); await release.Task.WaitAsync(ct); return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), concurrency: 1, queueCapacity: 2, queueTimeout: TimeSpan.FromSeconds(2));
        Task<LifecycleRecoveryResponse>[] retained = [client.CreateClaimAsync(CreateClaim(context), default), client.CreateClaimAsync(CreateClaim(context), default), client.CreateClaimAsync(CreateClaim(context), default)];
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("Busy", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        release.TrySetResult(); Assert.All(await Task.WhenAll(retained), r => Assert.Equal("InvalidInput", r.Outcome));
        Assert.Equal("InvalidInput", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
    }

    [Fact]
    public async Task DefaultCapacityRetainsSixteenRunningAndThirtyTwoWaitingCalls()
    {
        Context context = CreateContext(); int started = 0;
        var allRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref started) == 16) allRunning.TrySetResult();
            await release.Task.WaitAsync(ct); return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), queueTimeout: TimeSpan.FromSeconds(5), requestTimeout: TimeSpan.FromSeconds(30));
        Task<LifecycleRecoveryResponse>[] retained = Enumerable.Range(0, 48)
            .Select(_ => client.CreateClaimAsync(CreateClaim(context), default)).ToArray();
        await allRunning.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 49件目は、16 実行 + 32 待機のすべてが retained になった後で送る。
        // handler 到達だけを待つと、遅い runner では先行48件の enqueue より先に
        // 49件目が枠を取得してしまう。
        Assert.True(SpinWait.SpinUntil(() => ClientCapacityState(client) == (48, 32), TimeSpan.FromSeconds(2)),
            "16 実行 + 32 待機の容量が満たされません。");
        Assert.Equal("Busy", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        release.TrySetResult();
        Assert.All(await Task.WhenAll(retained), response => Assert.Equal("InvalidInput", response.Outcome));
        Assert.Equal(48, started);
    }

    [Fact]
    public async Task WaitingCallsEnterHttpInArrivalOrderWithoutStarvation()
    {
        Context first = CreateContext("first"), second = CreateContext("second"), third = CreateContext("third");
        List<string> order = []; object sync = new();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (request, ct) =>
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            string user = JsonSerializer.Deserialize<LifecycleRecoveryCreateClaimRequest>(body)!.UserId;
            lock (sync) order.Add(user);
            if (user == first.User) { firstEntered.TrySetResult(); await releaseFirst.Task.WaitAsync(ct); }
            if (user == second.User) { secondEntered.TrySetResult(); await releaseSecond.Task.WaitAsync(ct); }
            return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), concurrency: 1, queueCapacity: 2, queueTimeout: TimeSpan.FromSeconds(2));

        Task<LifecycleRecoveryResponse> firstCall = client.CreateClaimAsync(CreateClaim(first), default);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<LifecycleRecoveryResponse> secondCall = client.CreateClaimAsync(CreateClaim(second), default);
        Task<LifecycleRecoveryResponse> thirdCall = client.CreateClaimAsync(CreateClaim(third), default);
        releaseFirst.TrySetResult();
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lock (sync) Assert.Equal([first.User, second.User], order);
        releaseSecond.TrySetResult();
        Assert.All(await Task.WhenAll(firstCall, secondCall, thirdCall), response => Assert.Equal("InvalidInput", response.Outcome));
        lock (sync) Assert.Equal([first.User, second.User, third.User], order);
    }

    [Fact]
    public async Task CancelledWaitingCallReleasesCapacityAndDoesNotBlockTheNextWaiter()
    {
        Context context = CreateContext(); int entered = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (_, ct) =>
        {
            int current = Interlocked.Increment(ref entered);
            if (current == 1) { firstEntered.TrySetResult(); await release.Task.WaitAsync(ct); }
            else nextEntered.TrySetResult();
            return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), concurrency: 1, queueCapacity: 1, queueTimeout: TimeSpan.FromSeconds(2));

        Task<LifecycleRecoveryResponse> running = client.CreateClaimAsync(CreateClaim(context), default);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource();
        Task<LifecycleRecoveryResponse> cancelled = client.CreateClaimAsync(CreateClaim(context), cancellation.Token);
        Assert.Equal("Busy", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
        Task<LifecycleRecoveryResponse> next = client.CreateClaimAsync(CreateClaim(context), default);
        release.TrySetResult();
        await nextEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("InvalidInput", (await running).Outcome);
        Assert.Equal("InvalidInput", (await next).Outcome);
        Assert.Equal(2, entered);
    }

    [Fact]
    public async Task RepeatedWaitingCancellationAndTimeoutRemoveEveryQueuedNodeWithinCapacity()
    {
        Context context = CreateContext();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // queueTimeout は偶数回の Busy 断定に必須（キュー timeout 自体を検証している）。
        // ただし `next` は enqueue 直後に release されるため、遅い runner で running の
        // 継続がすぐにスケジュールされないと `next` 自身の queueTimeout に競り負けて
        // 「Busy」になり得た（CI 実測）。余裕のある値にして決定的にする。
        // requestTimeout も明示する: 既定 3 秒のままだと、この queueTimeout(2秒)×3 回の
        // 待ちで合計 6 秒以上かかる間に "running" 呼び出し自身の要求 timeout が先に発火して
        // release 前にスロットを解放してしまい、Busy を待っているはずの呼び出しが横取りして
        // しまう(ローカル実行で確認済み)。テストが明示的に release するまで自己 timeout しない
        // よう十分に長くする。
        using var client = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (_, ct) =>
        {
            firstEntered.TrySetResult(); await release.Task.WaitAsync(ct);
            return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), concurrency: 1, queueCapacity: 2, queueTimeout: TimeSpan.FromSeconds(2), requestTimeout: TimeSpan.FromSeconds(30));

        Task<LifecycleRecoveryResponse> running = client.CreateClaimAsync(CreateClaim(context), default);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        for (int i = 0; i < 6; i++)
        {
            if ((i & 1) == 0)
            {
                Assert.Equal("Busy", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
            }
            else
            {
                using var cancellation = new CancellationTokenSource();
                Task<LifecycleRecoveryResponse> cancelled = client.CreateClaimAsync(CreateClaim(context), cancellation.Token);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
            }
        }

        Assert.Equal((1, 0), ClientCapacityState(client));
        Task<LifecycleRecoveryResponse> next = client.CreateClaimAsync(CreateClaim(context), default);
        Assert.Equal((2, 1), ClientCapacityState(client));
        release.TrySetResult();
        Assert.Equal("InvalidInput", (await running).Outcome);
        Assert.Equal("InvalidInput", (await next).Outcome);
        Assert.Equal((0, 0), ClientCapacityState(client));
    }

    [Fact]
    public async Task FullCapacityPrecedesDeepFreezeAndQueueTimeoutReleasesItsRetainedSlot()
    {
        Context context = CreateContext(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int call = 0;
        using var client = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (_, ct) =>
        {
            Interlocked.Increment(ref call); entered.TrySetResult(); await release.Task.WaitAsync(ct);
            return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), concurrency: 1, queueCapacity: 1, queueTimeout: TimeSpan.FromMilliseconds(40));
        Task<LifecycleRecoveryResponse> running = client.CreateClaimAsync(CreateClaim(context), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<LifecycleRecoveryResponse> queued = client.CreateClaimAsync(CreateClaim(context), default);
        LifecycleRecoveryCreateClaimRequest invalidAfterPreflight = CreateClaim(context); invalidAfterPreflight.UserId = " ";
        Assert.Equal("Busy", (await client.CreateClaimAsync(invalidAfterPreflight, default)).Outcome);
        Assert.Equal("Busy", (await queued).Outcome); Assert.Equal(1, call);
        release.TrySetResult(); Assert.Equal("InvalidInput", (await running).Outcome);
        Assert.Equal("InvalidInput", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        Assert.Equal(2, call);
    }

    [Fact]
    public async Task RequestTimeoutAndDisposeReleaseRetainedSlotsAsUnavailable()
    {
        Context context = CreateContext(); int call = 0;
        using var timeoutClient = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref call) == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), concurrency: 1, queueCapacity: 0, requestTimeout: TimeSpan.FromMilliseconds(40));
        Assert.Equal("Unavailable", (await timeoutClient.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        Assert.Equal("InvalidInput", (await timeoutClient.CreateClaimAsync(CreateClaim(context), default)).Outcome);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new LifecycleRecoveryProgressClient(new Uri("http://localhost/"), Secret, new Handler(async (_, ct) =>
        {
            entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }), concurrency: 1, queueCapacity: 0);
        Task<LifecycleRecoveryResponse> pending = disposed.CreateClaimAsync(CreateClaim(context), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); disposed.Dispose();
        Assert.Equal("Unavailable", (await pending).Outcome);
        Assert.Equal("Unavailable", (await disposed.CreateClaimAsync(CreateClaim(context), default)).Outcome);
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("null")]
    [InlineData("truncated")]
    [InlineData("alien-success")]
    public async Task MalformedOrRouteAlienResponseIsUnavailable(string kind)
    {
        Context context = CreateContext(); string payload = kind switch
        {
            "extra" => "{\"Outcome\":\"InvalidInput\",\"Claim\":null,\"Completion\":null,\"Message\":\"\",\"Extra\":1}",
            "duplicate" => "{\"Outcome\":\"InvalidInput\",\"Outcome\":\"InvalidInput\",\"Claim\":null,\"Completion\":null,\"Message\":\"\"}",
            "null" => "null",
            "truncated" => "{\"Outcome\":\"InvalidInput\"",
            _ => JsonSerializer.Serialize(new LifecycleRecoveryResponse { Outcome = "Completed", Completion = Completion(context, context.Confirmed) }),
        };
        using var client = Client(new Handler((_, _) => Task.FromResult(Raw(payload))));
        Assert.Equal("Unavailable", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
    }

    [Fact]
    public async Task ClaimCompletionAndLifecycleSuccessMustEchoTheExactAuthority()
    {
        Context context = CreateContext(); int call = 0;
        using var client = Client(new Handler((_, _) => Task.FromResult(++call switch
        {
            1 => Reply(new LifecycleRecoveryResponse { Outcome = "Ok", Claim = Claim(context.Active, context.Owner, 1) }),
            2 => Reply(new LifecycleRecoveryResponse { Outcome = "Completed", Completion = Completion(context, context.Confirmed) }),
            3 => Reply(new LifecycleRecoveryLifecycleResponse { Outcome = "Ok", Classification = "RecordedClose", SourcePlacementId = context.Close.OriginalC2.PlacementId, SourceState = "Closed", SourceFinalSequence = context.Close.Outbox.FinalSequence, SourceCloseReason = "Sealed" }),
            _ => Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" }),
        })));
        Assert.Equal("Ok", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        Assert.Equal("Completed", (await client.CompleteAsync(Complete(context, context.Confirmed), default)).Outcome);
        Assert.Equal("Ok", (await client.AdvanceCloseAsync(Lifecycle<LifecycleRecoveryAdvanceCloseRequest>(context, context.Close), default)).Outcome);
    }

    [Fact]
    public async Task InspectRejectsUnknownClassificationAndImpossiblePlacementState()
    {
        Context context = CreateContext(); int call = 0;
        using var client = Client(new Handler((_, _) => Task.FromResult(++call == 1
            ? Reply(new LifecycleRecoveryLifecycleResponse
            {
                Outcome = "Ok",
                Classification = "Unknown",
                SourcePlacementId = context.Active.OriginalC2.PlacementId,
                SourceState = "Active",
            })
            : Reply(new LifecycleRecoveryLifecycleResponse
            {
                Outcome = "Ok",
                Classification = "Active",
                SourcePlacementId = context.Active.OriginalC2.PlacementId,
                SourceState = "Deleted",
            }))));
        Assert.Equal("Unavailable", (await client.InspectAsync(Lifecycle<LifecycleRecoveryInspectRequest>(context, context.Active), default)).Outcome);
        Assert.Equal("Unavailable", (await client.InspectAsync(Lifecycle<LifecycleRecoveryInspectRequest>(context, context.Active), default)).Outcome);
    }

    [Fact]
    public async Task LifecycleAndEventResponsesRejectMissingEchoesCrossRouteOutcomesAndUnknownRecordedResults()
    {
        Context context = CreateContext(); int call = 0; string savedHash = Sha(context.SavedEvent);
        using var client = Client(new Handler((_, _) => Task.FromResult(++call switch
        {
            1 => Reply(new LifecycleRecoveryLifecycleResponse { Outcome = "Ok", Classification = "Active" }),
            2 => Reply(new LifecycleRecoveryLifecycleResponse
            {
                Outcome = "Ok", Classification = "PendingClose",
                SourcePlacementId = context.Close.OriginalC2.PlacementId, SourceState = "Prepared",
            }),
            3 => Reply(new LifecycleRecoveryLifecycleResponse { Outcome = "FinalSequenceTooLow" }),
            4 => Reply(new LifecycleRecoveryLifecycleResponse { Outcome = "RecoveryRequired" }),
            5 => Reply(new LifecycleRecoveryLifecycleResponse { Outcome = "FinalSequenceTooLow" }),
            6 => Reply(new LifecycleRecoveryEventResponse { Outcome = "Unexpected", Recorded = true, EventId = context.EventId, SavedBytesSha256 = savedHash }),
            7 => Reply(new LifecycleRecoveryEventResponse { Outcome = "NoChange", Recorded = true, EventId = context.EventId, SavedBytesSha256 = savedHash }),
            8 => Reply(new LifecycleRecoveryEventResponse { Outcome = "UnknownEnemy", Recorded = true, EventId = context.EventId, SavedBytesSha256 = savedHash }),
            _ => throw new InvalidOperationException(),
        })));

        Assert.Equal("Unavailable", (await client.InspectAsync(Lifecycle<LifecycleRecoveryInspectRequest>(context, context.Active), default)).Outcome);
        Assert.Equal("Unavailable", (await client.InspectAsync(Lifecycle<LifecycleRecoveryInspectRequest>(context, context.Close), default)).Outcome);
        Assert.Equal("Unavailable", (await client.InspectAsync(Lifecycle<LifecycleRecoveryInspectRequest>(context, context.Active), default)).Outcome);
        Assert.Equal("Unavailable", (await client.AdvanceCloseAsync(Lifecycle<LifecycleRecoveryAdvanceCloseRequest>(context, context.Close), default)).Outcome);
        Assert.Equal("Unavailable", (await client.PreparedCancelAsync(Lifecycle<LifecycleRecoveryPreparedCancelRequest>(context, context.Cancel), default)).Outcome);
        Assert.Equal("Unavailable", (await client.SubmitRecoveredEventAsync(EventSubmit(context), default)).Outcome);
        Assert.Equal("Unavailable", (await client.SubmitRecoveredEventAsync(EventSubmit(context), default)).Outcome);
        Assert.Equal("UnknownEnemy", (await client.SubmitRecoveredEventAsync(EventSubmit(context), default)).Outcome);
    }

    [Fact]
    public async Task AdvanceSwitchAcceptsMissingPartnerWhenBothPlacementRowsAreAbsent()
    {
        Context context = CreateContext();
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(new LifecycleRecoveryLifecycleResponse
        {
            Outcome = "RecoveryRequired",
            Classification = "MissingSwitchPartner",
            SwitchInputSha256 = SwitchHash(context.Switch),
        }))));

        LifecycleRecoveryLifecycleResponse response = await client.AdvanceSwitchAsync(
            Lifecycle<LifecycleRecoveryAdvanceSwitchRequest>(context, context.Switch), default);
        Assert.Equal("RecoveryRequired", response.Outcome);
        Assert.Equal("MissingSwitchPartner", response.Classification);
    }

    [Theory]
    [InlineData("PlayerNotRegistered")]
    [InlineData("IdempotencyConflict")]
    [InlineData("OutboxBackpressure")]
    public async Task EventSubmitPreservesServiceFailuresThatLeaseIssueMustReject(string outcome)
    {
        Context context = CreateContext();
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(new LifecycleRecoveryEventResponse
        {
            Outcome = outcome,
            EventId = context.EventId,
        }))));

        Assert.Equal(outcome, (await client.SubmitRecoveredEventAsync(EventSubmit(context), default)).Outcome);
        Assert.Equal("Unavailable", (await client.IssueRecoveredEventLeaseAsync(EventIssue(context), default)).Outcome);
    }

    [Fact]
    public async Task CompleteRejectsCheckpointOnlyStaleClaimAndGatherRejectsUnknownRecordedOutcome()
    {
        Context context = CreateContext(); RecoveredGatherLifecycleLease lease = GatherLease(context); int call = 0;
        using var client = Client(new Handler((_, _) => Task.FromResult(++call switch
        {
            1 => Reply(new LifecycleRecoveryResponse { Outcome = "StaleClaim" }),
            2 => Reply(new LifecycleRecoveryGatherResponse
            {
                Outcome = "Recorded", PermitId = lease.PermitId, CommandEpoch = lease.CommandEpoch,
                Sequence = lease.Sequence, CommandInputHash = lease.CommandInputHash, RecordedOutcome = "Unexpected",
            }),
            3 => Reply(new LifecycleRecoveryGatherResponse
            {
                Outcome = "Recorded", PermitId = lease.PermitId, CommandEpoch = lease.CommandEpoch,
                Sequence = lease.Sequence, CommandInputHash = lease.CommandInputHash, RecordedOutcome = "SlotFull",
            }),
            _ => throw new InvalidOperationException(),
        })));

        Assert.Equal("Unavailable", (await client.CompleteAsync(Complete(context, context.Confirmed), default)).Outcome);
        Assert.Equal("Unavailable", (await client.QueryRecoveredGatherAsync(GatherQuery(context), default)).Outcome);
        Assert.Equal("Recorded", (await client.QueryRecoveredGatherAsync(GatherQuery(context), default)).Outcome);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("recovery")]
    [InlineData("key")]
    [InlineData("originalHash")]
    [InlineData("gateway")]
    [InlineData("token")]
    [InlineData("recoveryEpoch")]
    [InlineData("claimVersion")]
    [InlineData("generation")]
    [InlineData("sidecarHash")]
    [InlineData("phase")]
    [InlineData("permit")]
    [InlineData("role")]
    [InlineData("operation")]
    [InlineData("recoveryAction")]
    [InlineData("correlation")]
    public async Task CreateRejectsEveryMutatedSuccessEcho(string field)
    {
        Context context = CreateContext(); LifecycleRecoveryClaimLease claim = Claim(context.Active, context.Owner, 1);
        switch (field)
        {
            case "user": claim.UserId = "bob"; break;
            case "recovery": claim.RecoveryId = Id(98); break;
            case "key": claim.OriginalAuthorityKey = "wrong"; break;
            case "originalHash": claim.OriginalAuthoritySha256 = new string('0', 64); break;
            case "gateway": claim.GatewayInstanceId = "other"; break;
            case "token": claim.RoutingOwnerFencingToken++; break;
            case "recoveryEpoch": claim.RecoveryEpoch++; break;
            case "claimVersion": claim.ClaimVersion++; break;
            case "generation": claim.SidecarGeneration++; break;
            case "sidecarHash": claim.SidecarSha256 = new string('0', 64); break;
            case "phase": claim.MainPhase = ZoneLifecycleAuthorityPhase.DrainIntent.ToString(); break;
            case "permit": claim.PermitPhase = ZoneLifecyclePermitPhase.Released.ToString(); break;
            case "role": claim.RecoveryRole = ZoneLifecycleAuthorityRole.TransferPrepared.ToString(); break;
            case "operation": claim.OperationIntent = ZoneLifecycleOperationIntent.Close.ToString(); break;
            case "recoveryAction": claim.RecoveryAction = ZoneLifecycleRecoveryAction.RecoveryClose.ToString(); break;
            default: claim.CorrelationId = Id(99); break;
        }
        using var client = Client(new Handler((_, _) => Task.FromResult(Reply(new LifecycleRecoveryResponse { Outcome = "Ok", Claim = claim }))));
        Assert.Equal("Unavailable", (await client.CreateClaimAsync(CreateClaim(context), default)).Outcome);
    }

    [Fact]
    public async Task EventAndGatherLeasesAndRecordedResultsRequireAllRequestEchoes()
    {
        Context context = CreateContext(); RecoveredZoneEventIngressLease eventLease = EventLease(context);
        RecoveredGatherLifecycleLease gatherLease = GatherLease(context); int call = 0;
        using var client = Client(new Handler((_, _) => Task.FromResult(++call switch
        {
            1 => Reply(new LifecycleRecoveryEventResponse { Outcome = "LeaseIssued", EventId = context.EventId, SavedBytesSha256 = Sha(context.SavedEvent), Lease = eventLease }),
            2 => Reply(new LifecycleRecoveryEventResponse { Outcome = "Ok", Recorded = true, EventId = context.EventId, SavedBytesSha256 = Sha(context.SavedEvent) }),
            3 => Reply(new LifecycleRecoveryGatherResponse { Outcome = "LeaseIssued", PermitId = gatherLease.PermitId, CommandEpoch = gatherLease.CommandEpoch, Sequence = gatherLease.Sequence, CommandInputHash = gatherLease.CommandInputHash, Lease = gatherLease }),
            4 => Reply(new LifecycleRecoveryGatherResponse { Outcome = "Recorded", PermitId = gatherLease.PermitId, CommandEpoch = gatherLease.CommandEpoch, Sequence = gatherLease.Sequence, CommandInputHash = gatherLease.CommandInputHash, RecordedOutcome = "Ok" }),
            _ => Reply(new LifecycleRecoveryGatherResponse { Outcome = "InvalidInput" }),
        })));
        Assert.Equal("LeaseIssued", (await client.IssueRecoveredEventLeaseAsync(EventIssue(context), default)).Outcome);
        Assert.True((await client.SubmitRecoveredEventAsync(EventSubmit(context), default)).Recorded);
        Assert.Equal("LeaseIssued", (await client.IssueRecoveredGatherLeaseAsync(GatherIssue(context), default)).Outcome);
        Assert.Equal("Recorded", (await client.QueryRecoveredGatherAsync(GatherQuery(context), default)).Outcome);
    }

    [Fact]
    public async Task InvalidLeaseRemainsReissuableAndNeverBecomesRecoveryConflict()
    {
        Context context = CreateContext(); var handler = new Handler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("submit", StringComparison.Ordinal)
            ? Reply(new LifecycleRecoveryEventResponse { Outcome = "InvalidLease", EventId = context.EventId })
            : Reply(new LifecycleRecoveryEventResponse { Outcome = "LeaseIssued", EventId = context.EventId, SavedBytesSha256 = Sha(context.SavedEvent), Lease = EventLease(context) })));
        using var client = Client(handler);
        Assert.Equal("InvalidLease", (await client.SubmitRecoveredEventAsync(EventSubmit(context), default)).Outcome);
        Assert.Equal("LeaseIssued", (await client.IssueRecoveredEventLeaseAsync(EventIssue(context), default)).Outcome);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task OversizeAndInvalidUnicodeAreRejectedBeforeHttpWhileValidUnicodeUsesCanonicalBounds()
    {
        Context context = CreateContext(); var handler = new Handler((_, _) => Task.FromResult(Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" })));
        using var client = Client(handler);
        LifecycleRecoveryCompletionQueryRequest query = CompletionQuery(context, context.Confirmed); query.UserId = new string('界', 128);
        Assert.Equal("InvalidInput", (await client.QueryCompletionAsync(query, default)).Outcome); Assert.Equal(1, handler.Calls);
        LifecycleRecoveryCreateClaimRequest request = CreateClaim(CreateContext(new string('界', 42)));
        Assert.Equal("InvalidInput", (await client.CreateClaimAsync(request, default)).Outcome); Assert.Equal(2, handler.Calls);
        request = CreateClaim(context); request.AuthorityRecord = new byte[ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes + 1];
        Assert.Equal("InvalidInput", (await client.CreateClaimAsync(request, default)).Outcome); Assert.Equal(2, handler.Calls);
        request = CreateClaim(context); request.UserId = "x\ud800";
        Assert.Equal("InvalidInput", (await client.CreateClaimAsync(request, default)).Outcome); Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task OversizedStringsInEveryNestedRequestShapeAreRejectedBeforeRetentionAndHttp()
    {
        Context context = CreateContext(); string huge = new('x', Math.Max(LifecycleRecoveryRequestLimits.MaxRequestBytes + 1, 4 * 1024 * 1024));
        var handler = new Handler((_, _) => throw new InvalidOperationException("HTTP must not be reached."));
        using var client = Client(handler);

        LifecycleRecoveryCompletionQueryRequest warmup = CompletionQuery(context, context.Confirmed); warmup.UserId = " ";
        Assert.Equal("InvalidInput", (await client.QueryCompletionAsync(warmup, default)).Outcome);
        LifecycleRecoveryCompletionQueryRequest top = CompletionQuery(context, context.Confirmed); top.UserId = huge;
        long before = GC.GetAllocatedBytesForCurrentThread();
        Task<LifecycleRecoveryResponse> topTask = client.QueryCompletionAsync(top, default);
        long requestAllocations = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(topTask.IsCompletedSuccessfully);
        Assert.Equal("InvalidInput", (await topTask).Outcome);
        Assert.InRange(requestAllocations, 0, 128 * 1024);
        LifecycleRecoveryCheckpointRequest claim = Checkpoint(context); claim.ExpectedClaim.MainPhase = huge;
        Assert.Equal("InvalidInput", (await client.CheckpointAsync(claim, default)).Outcome);
        LifecycleRecoveryCreateClaimRequest current = CreateClaim(context); current.CurrentRecoveryAuthority.GatewayInstanceId = huge;
        Assert.Equal("InvalidInput", (await client.CreateClaimAsync(current, default)).Outcome);
        LifecycleRecoveryEventLeaseIssueRequest transport = EventIssue(context); transport.CurrentTransport.ZoneName = huge;
        Assert.Equal("InvalidInput", (await client.IssueRecoveredEventLeaseAsync(transport, default)).Outcome);
        LifecycleRecoveryEventSubmitRequest lease = EventSubmit(context); lease.Lease.EventKind = huge;
        Assert.Equal("InvalidInput", (await client.SubmitRecoveredEventAsync(lease, default)).Outcome);
        NormalProgressLifecycleRecoveredGatherQuery gather = GatherQuery(context); gather.Lease.CommandInputHash = huge;
        Assert.Equal("InvalidInput", (await client.QueryRecoveredGatherAsync(gather, default)).Outcome);

        Assert.Equal(0, handler.Calls);
        Assert.Equal((0, 0), ClientCapacityState(client));
    }

    [Theory]
    [InlineData("http://localhost:7080/api")]
    [InlineData("http://user@localhost:7080/")]
    [InlineData("http://localhost:7080/?q=1")]
    [InlineData("ftp://localhost/")]
    public void ConstructorRejectsNonOriginEndpoints(string endpoint) =>
        Assert.Throws<ArgumentException>(() => new LifecycleRecoveryProgressClient(new Uri(endpoint), Secret, new Handler((_, _) => throw new InvalidOperationException())));

    [Fact]
    public async Task RedirectAndBoundedBodyFailuresAreUnavailableWithoutFollowing()
    {
        Context context = CreateContext(); var redirectHandler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://localhost/elsewhere") } }));
        using var redirectClient = Client(redirectHandler);
        Assert.Equal("Unavailable", (await redirectClient.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        byte[] valid = JsonSerializer.SerializeToUtf8Bytes(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        byte[] exact = Enumerable.Repeat((byte)' ', LifecycleRecoveryRequestLimits.MaxResponseBytes).ToArray();
        valid.CopyTo(exact, 0);
        var exactHandler = new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(exact) };
            response.Content.Headers.ContentType = new("APPLICATION/JSON"); return Task.FromResult(response);
        });
        using var exactClient = Client(exactHandler);
        Assert.Equal("InvalidInput", (await exactClient.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        var bodyHandler = new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[LifecycleRecoveryRequestLimits.MaxResponseBytes + 1]) };
            response.Content.Headers.ContentType = new("application/json"); return Task.FromResult(response);
        });
        using var bodyClient = Client(bodyHandler);
        Assert.Equal("Unavailable", (await bodyClient.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        var chunkedHandler = new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new NonSeekableMemoryStream(new byte[LifecycleRecoveryRequestLimits.MaxResponseBytes + 1])),
            };
            response.Content.Headers.ContentType = new("application/json"); Assert.Null(response.Content.Headers.ContentLength);
            return Task.FromResult(response);
        });
        using var chunkedClient = Client(chunkedHandler);
        Assert.Equal("Unavailable", (await chunkedClient.CreateClaimAsync(CreateClaim(context), default)).Outcome);
        Assert.Equal(1, redirectHandler.Calls); Assert.Equal(1, exactHandler.Calls);
        Assert.Equal(1, bodyHandler.Calls); Assert.Equal(1, chunkedHandler.Calls);
    }

    [Fact]
    public async Task ChunkedResponseAndCallerCancellationHaveBoundedDistinctResults()
    {
        Context context = CreateContext(); byte[] json = JsonSerializer.SerializeToUtf8Bytes(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        using var chunked = Client(new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(json)) };
            response.Content.Headers.ContentType = new("application/json");
            return Task.FromResult(response);
        }));
        Assert.Equal("InvalidInput", (await chunked.CreateClaimAsync(CreateClaim(context), default)).Outcome);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var canceled = Client(new Handler(async (_, ct) =>
        {
            entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" });
        }));
        using var cancellation = new CancellationTokenSource();
        Task<LifecycleRecoveryResponse> pending = canceled.CreateClaimAsync(CreateClaim(context), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact]
    public async Task MaximumCanonicalSidecarPairReachesHttpAndOneByteOverMakesZeroCalls()
    {
        byte[] maximum = MaximumAuthorityRecordBytes();
        Assert.True(ZoneLifecycleAuthorityCodec.TryDecode(maximum, out ZoneLifecycleAuthorityRecord record));
        LifecycleRecoveryCurrentAuthority owner = Owner(); int call = 0;
        var handler = new Handler((_, _) => Task.FromResult(++call == 1
            ? Reply(new LifecycleRecoveryResponse { Outcome = "InvalidInput" })
            : Reply(new LifecycleRecoveryCurrentConsumerLookupResponse { Outcome = "InvalidInput" })));
        using var client = Client(handler);
        LifecycleRecoveryCheckpointRequest request = new() { ExpectedClaim = Claim(record, owner, 1), OldAuthorityRecord = maximum, NewAuthorityRecord = maximum.ToArray(), CurrentRecoveryAuthority = owner };
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(request).Length, ProgressOptionsNormalLimit + 1, LifecycleRecoveryRequestLimits.MaxRequestBytes);
        Assert.Equal("InvalidInput", (await client.CheckpointAsync(request, default)).Outcome); Assert.Equal(1, handler.Calls);
        request.NewAuthorityRecord = new byte[ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes + 1];
        Assert.Equal("InvalidInput", (await client.CheckpointAsync(request, default)).Outcome); Assert.Equal(1, handler.Calls);

        LifecycleRecoveryCurrentConsumerLookupRequest lookup = new()
        {
            UserId = record.OriginalC2.UserId, RecoveryId = record.Correlations.RecoveryId,
            OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2),
            AuthorityRecord = maximum.ToArray(), CurrentRecoveryAuthority = Clone(owner),
        };
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(lookup).Length, ProgressOptionsNormalLimit + 1,
            LifecycleRecoveryRequestLimits.MaxRequestBytes);
        Assert.Equal("InvalidInput", (await client.LookupCurrentConsumerAsync(lookup, default)).Outcome);
        Assert.Equal(2, handler.Calls);
        lookup.AuthorityRecord = new byte[ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes + 1];
        Assert.Equal("InvalidInput", (await client.LookupCurrentConsumerAsync(lookup, default)).Outcome);
        Assert.Equal(2, handler.Calls);
    }

    private static async Task<string> InvokeOutcome(int route, LifecycleRecoveryProgressClient client, Context c) => route switch
    {
        0 => (await client.CreateClaimAsync(CreateClaim(c), default)).Outcome,
        1 => (await client.CheckpointAsync(Checkpoint(c), default)).Outcome,
        2 => (await client.TakeoverAsync(Takeover(c), default)).Outcome,
        3 => (await client.TerminalCleanupTakeoverAsync(TerminalTakeover(c), default)).Outcome,
        4 => (await client.CompleteAsync(Complete(c, c.Confirmed), default)).Outcome,
        5 => (await client.QueryCompletionAsync(CompletionQuery(c, c.Confirmed), default)).Outcome,
        6 => (await client.InspectAsync(Lifecycle<LifecycleRecoveryInspectRequest>(c, c.Active), default)).Outcome,
        7 => (await client.AdvanceCloseAsync(Lifecycle<LifecycleRecoveryAdvanceCloseRequest>(c, c.Close), default)).Outcome,
        8 => (await client.AdvanceSwitchAsync(Lifecycle<LifecycleRecoveryAdvanceSwitchRequest>(c, c.Switch), default)).Outcome,
        9 => (await client.PreparedCancelAsync(Lifecycle<LifecycleRecoveryPreparedCancelRequest>(c, c.Cancel), default)).Outcome,
        10 => (await client.IssueRecoveredEventLeaseAsync(EventIssue(c), default)).Outcome,
        11 => (await client.SubmitRecoveredEventAsync(EventSubmit(c), default)).Outcome,
        12 => (await client.IssueRecoveredGatherLeaseAsync(GatherIssue(c), default)).Outcome,
        13 => (await client.QueryRecoveredGatherAsync(GatherQuery(c), default)).Outcome,
        14 => (await client.LookupCurrentConsumerAsync(CurrentConsumerLookup(c), default)).Outcome,
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    private static object Failure(int route, Context c) => route switch
    {
        <= 5 => new LifecycleRecoveryResponse { Outcome = "InvalidInput" },
        <= 9 => new LifecycleRecoveryLifecycleResponse { Outcome = "InvalidInput" },
        <= 11 => new LifecycleRecoveryEventResponse { Outcome = "InvalidInput", EventId = c.EventId },
        12 or 13 => new LifecycleRecoveryGatherResponse { Outcome = "InvalidInput" },
        14 => new LifecycleRecoveryCurrentConsumerLookupResponse { Outcome = "InvalidInput" },
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    private static object Success(int route, Context c) => route switch
    {
        0 => new LifecycleRecoveryResponse { Outcome = "Ok", Claim = Claim(c.Active, c.Owner, 1) },
        1 => new LifecycleRecoveryResponse { Outcome = "Ok", Claim = Claim(c.Active, c.Owner, 2) },
        2 => new LifecycleRecoveryResponse { Outcome = "Ok", Claim = Claim(c.Active, c.Owner, 1) },
        3 => new LifecycleRecoveryResponse { Outcome = "Ok", Claim = Claim(c.Confirmed, c.Owner, 1) },
        4 or 5 => new LifecycleRecoveryResponse { Outcome = "Completed", Completion = Completion(c, c.Confirmed) },
        6 => new LifecycleRecoveryLifecycleResponse { Outcome = "Ok", Classification = "Active", SourcePlacementId = c.Active.OriginalC2.PlacementId, SourceState = "Active" },
        7 => new LifecycleRecoveryLifecycleResponse { Outcome = "Ok", Classification = "RecordedClose", SourcePlacementId = c.Close.OriginalC2.PlacementId, SourceState = "Closed", SourceFinalSequence = c.Close.Outbox.FinalSequence, SourceCloseReason = "Sealed" },
        8 => new LifecycleRecoveryLifecycleResponse { Outcome = "Ok", Classification = "RecordedSwitchHistorical", SwitchInputSha256 = SwitchHash(c.Switch) },
        9 => new LifecycleRecoveryLifecycleResponse { Outcome = "Ok", Classification = "RecordedPreparedCancel", SourcePlacementId = c.Cancel.OriginalC2.PlacementId, SourceState = "Closed", SourceFinalSequence = 0, SourceCloseReason = "PreparedCanceled" },
        10 => new LifecycleRecoveryEventResponse { Outcome = "LeaseIssued", EventId = c.EventId, SavedBytesSha256 = Sha(c.SavedEvent), Lease = EventLease(c) },
        11 => new LifecycleRecoveryEventResponse { Outcome = "Ok", Recorded = true, EventId = c.EventId, SavedBytesSha256 = Sha(c.SavedEvent) },
        12 => new LifecycleRecoveryGatherResponse { Outcome = "LeaseIssued", PermitId = GatherLease(c).PermitId, CommandEpoch = GatherLease(c).CommandEpoch, Sequence = GatherLease(c).Sequence, CommandInputHash = GatherLease(c).CommandInputHash, Lease = GatherLease(c) },
        13 => new LifecycleRecoveryGatherResponse { Outcome = "NotRecorded", PermitId = GatherLease(c).PermitId, CommandEpoch = GatherLease(c).CommandEpoch, Sequence = GatherLease(c).Sequence, CommandInputHash = GatherLease(c).CommandInputHash },
        14 => CurrentConsumerSuccess(c),
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    private static Context CreateContext(string user = "alice")
    {
        string recovery = Id(1), retirement = Id(2), transfer = Id(3), handoffId = Id(4);
        ZoneLifecycleFullC2 source = C2(user, Id(10), Id(11), Id(12), Id(13), "Initial", string.Empty, "gateway-original", 1);
        ZoneLifecycleFullC2 destination = C2(user, source.AuthSessionId, source.ConsumerClaimId, Id(22), Id(23), "Transfer", transfer, source.GatewayInstanceId, source.RoutingOwnerFencingToken);
        ZoneTransferSkillHandoffPayload payload = new(handoffId, transfer, Admission(source), Admission(destination), []);
        ZoneLifecycleSignedHandoff handoff = new(payload.CanonicalBytes(), new string('b', 64));
        ZoneLifecyclePlacementIdentity identity = source.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new(identity, ZoneLifecycleLeaseMode.Recovery, 9);
        NormalProgressCommand gatherCommand = new() { Operation = "Gather", CommandEpoch = 5, Sequence = 6, GatherNodeId = "tree" };
        ZoneLifecycleGatherPermit permit = new(source, Id(5), 5, 6, "Gather", NormalProgressCommandHash.Compute(gatherCommand), 100);
        ZoneLifecycleAuthorityRecord active = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
            ZoneLifecyclePermitPhase.Granted, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain,
            source, lease, new(identity, ZoneLifecycleOutboxSealState.Open, 1, 0, -1), new(recovery), null!, permit);
        ZoneLifecycleAuthorityRecord close = new(3, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.LifecycleIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            source, lease, new(identity, ZoneLifecycleOutboxSealState.Sealed, 1, 1, 1), new(recovery, retirement));
        ZoneLifecycleAuthorityRecord confirmed = new(4, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Confirmed,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            source, lease, new(identity, ZoneLifecycleOutboxSealState.Sealed, 1, 1, 1), new(recovery, retirement),
            new(retirement, "Close", 1, Id(24)));
        ZoneLifecycleAuthorityRecord cancel = new(3, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.LifecycleIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared,
            source, lease, new(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1), new(recovery));
        ZoneLifecycleAuthorityRecord sw = new(3, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.LifecycleIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Switch, ZoneLifecycleRecoveryAction.None,
            source, lease, new(identity, ZoneLifecycleOutboxSealState.Sealed, 1, 1, 1),
            new(recovery, retirement, transfer, handoffId, handoff.PayloadHash), null!, null!, handoff);
        LifecycleRecoveryCurrentAuthority owner = Owner(); string eventId = Id(30); byte[] saved = EventBytes(active, eventId);
        return new(user, active, close, confirmed, cancel, sw, owner, eventId, saved);
    }

    private static LifecycleRecoveryCreateClaimRequest CreateClaim(Context c) => new()
    {
        UserId = c.User,
        OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c.Active.OriginalC2),
        AuthorityRecord = Encode(c.Active),
        CurrentOrdinaryConsumerExpected = new() { SessionEpoch = 1, AuthSessionId = c.Active.OriginalC2.AuthSessionId, ConsumerEpoch = 2, ConsumerClaimId = Id(40), GatewayInstanceId = c.Owner.GatewayInstanceId, RoutingOwnerFencingToken = c.Owner.RoutingOwnerFencingToken },
        CurrentRecoveryAuthority = Clone(c.Owner),
    };
    private static LifecycleRecoveryCurrentConsumerLookupRequest CurrentConsumerLookup(Context c) => new()
    {
        UserId = c.User,
        RecoveryId = c.Active.Correlations.RecoveryId,
        OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c.Active.OriginalC2),
        AuthorityRecord = Encode(c.Active),
        CurrentRecoveryAuthority = Clone(c.Owner),
    };
    private static LifecycleRecoveryCurrentConsumerLookupResponse CurrentConsumerSuccess(Context c) => new()
    {
        Outcome = "Ok",
        UserId = c.User,
        RecoveryId = c.Active.Correlations.RecoveryId,
        OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c.Active.OriginalC2),
        SidecarGeneration = c.Active.Generation,
        SidecarSha256 = Sha(Encode(c.Active)),
        CurrentOrdinaryConsumer = new()
        {
            SessionEpoch = c.Active.OriginalC2.SessionEpoch,
            AuthSessionId = c.Active.OriginalC2.AuthSessionId,
            ConsumerEpoch = c.Active.OriginalC2.ConsumerEpoch,
            ConsumerClaimId = c.Active.OriginalC2.ConsumerClaimId,
            GatewayInstanceId = c.Active.OriginalC2.GatewayInstanceId,
            RoutingOwnerFencingToken = c.Active.OriginalC2.RoutingOwnerFencingToken,
        },
    };
    private static LifecycleRecoveryCheckpointRequest Checkpoint(Context c) => new() { ExpectedClaim = Claim(c.Active, c.Owner, 1), OldAuthorityRecord = Encode(c.Active), NewAuthorityRecord = Encode(c.Active), CurrentRecoveryAuthority = Clone(c.Owner) };
    private static LifecycleRecoveryTakeoverRequest Takeover(Context c) => new() { UserId = c.User, RecoveryId = c.Active.Correlations.RecoveryId, OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c.Active.OriginalC2), OldAuthorityRecord = Encode(c.Active), NewAuthorityRecord = Encode(c.Active), NewRecoveryAuthority = Clone(c.Owner) };
    private static LifecycleRecoveryTerminalTakeoverRequest TerminalTakeover(Context c) => new() { UserId = c.User, RecoveryId = c.Confirmed.Correlations.RecoveryId, OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c.Confirmed.OriginalC2), ConfirmedAuthorityRecord = Encode(c.Confirmed), NewRecoveryAuthority = Clone(c.Owner) };
    private static LifecycleRecoveryCompleteRequest Complete(Context c, ZoneLifecycleAuthorityRecord record) => new() { ExpectedClaim = Claim(record, c.Owner, 1), ConfirmedAuthorityRecord = Encode(record), CurrentRecoveryAuthority = Clone(c.Owner), NoUnresolvedZoneObligationValidated = true };
    private static LifecycleRecoveryCompletionQueryRequest CompletionQuery(Context c, ZoneLifecycleAuthorityRecord record) => new() { UserId = c.User, RecoveryId = record.Correlations.RecoveryId, OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2), OriginalAuthoritySha256 = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2), ConfirmedGeneration = record.Generation, ConfirmedSha256 = Sha(Encode(record)) };
    private static T Lifecycle<T>(Context c, ZoneLifecycleAuthorityRecord record) where T : LifecycleRecoveryLifecycleRequest, new() => new() { ExpectedClaim = Claim(record, c.Owner, 1), CurrentAuthorityRecord = Encode(record), CurrentRecoveryAuthority = Clone(c.Owner) };
    private static LifecycleRecoveryEventLeaseIssueRequest EventIssue(Context c) => new() { ExpectedClaim = Claim(c.Active, c.Owner, 1), CurrentAuthorityRecord = Encode(c.Active), CurrentRecoveryAuthority = Clone(c.Owner), CurrentTransport = Transport(c), SavedEventBytes = c.SavedEvent.ToArray() };
    private static LifecycleRecoveryEventSubmitRequest EventSubmit(Context c) => new() { ExpectedClaim = Claim(c.Active, c.Owner, 1), CurrentAuthorityRecord = Encode(c.Active), CurrentRecoveryAuthority = Clone(c.Owner), CurrentTransport = Transport(c), Lease = EventLease(c), SavedEventBytes = c.SavedEvent.ToArray() };
    private static LifecycleRecoveryGatherLeaseIssueRequest GatherIssue(Context c) => new() { ExpectedClaim = Claim(c.Active, c.Owner, 1), CurrentAuthorityRecord = Encode(c.Active), CurrentRecoveryAuthority = Clone(c.Owner), CurrentTransport = Transport(c) };
    private static NormalProgressLifecycleRecoveredGatherQuery GatherQuery(Context c) => new() { ExpectedClaim = Claim(c.Active, c.Owner, 1), CurrentAuthorityRecord = Encode(c.Active), CurrentRecoveryAuthority = Clone(c.Owner), CurrentTransport = Transport(c), Lease = GatherLease(c) };

    private static LifecycleRecoveryClaimLease Claim(ZoneLifecycleAuthorityRecord record, LifecycleRecoveryCurrentAuthority owner, long version) => new()
    {
        UserId = record.OriginalC2.UserId,
        RecoveryId = record.Correlations.RecoveryId,
        OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2),
        OriginalAuthoritySha256 = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2),
        GatewayInstanceId = owner.GatewayInstanceId,
        RoutingOwnerFencingToken = owner.RoutingOwnerFencingToken,
        RecoveryEpoch = 1,
        ClaimVersion = version,
        SidecarGeneration = record.Generation,
        SidecarSha256 = Sha(Encode(record)),
        MainPhase = record.Phase.ToString(),
        PermitPhase = record.PermitPhase.ToString(),
        RecoveryRole = record.Role.ToString(),
        OperationIntent = record.OperationIntent.ToString(),
        RecoveryAction = record.RecoveryAction.ToString(),
        CorrelationId = record.Correlations.TransferId.Length != 0 ? record.Correlations.TransferId : record.Correlations.RetirementId,
        Authority = Authority(),
    };
    private static LifecycleRecoveryCompletionReceipt Completion(Context c, ZoneLifecycleAuthorityRecord record) => new() { UserId = c.User, RecoveryId = record.Correlations.RecoveryId, OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2), OriginalAuthoritySha256 = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2), ConfirmedGeneration = record.Generation, ConfirmedSha256 = Sha(Encode(record)), Outcome = "Completed" };
    private static string SwitchHash(ZoneLifecycleAuthorityRecord record) => ZonePlacementSwitchCanonical.ComputeSha256(new ZonePlacementSwitchRequest { Source = Placement(record.Handoff!.Source), Destination = Placement(record.Handoff.Destination), SourceFinalSequence = record.Outbox.FinalSequence, TransferId = record.Correlations.TransferId, HandoffId = record.Correlations.HandoffId, HandoffPayloadHash = record.Correlations.HandoffPayloadHash });
    private static ZonePlacementRequest Placement(ZoneLifecycleFullC2 value) => new() { ProtocolVersion = value.ProtocolVersion, UserId = value.UserId, SessionEpoch = value.SessionEpoch, AuthSessionId = value.AuthSessionId, ConsumerEpoch = value.ConsumerEpoch, ConsumerClaimId = value.ConsumerClaimId, GatewayInstanceId = value.GatewayInstanceId, RoutingOwnerFencingToken = value.RoutingOwnerFencingToken, PlacementId = value.PlacementId, ZoneId = value.ZoneId, ZoneName = value.ZoneName };
    private static RecoveredZoneEventIngressLease EventLease(Context c) => new() { UserId = c.User, RecoveryId = c.Active.Correlations.RecoveryId, OriginalAuthoritySha256 = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(c.Active.OriginalC2), ClaimVersion = 1, SidecarGeneration = c.Active.Generation, SidecarSha256 = Sha(Encode(c.Active)), OriginalPlacementId = c.Active.OriginalC2.PlacementId, OriginalZoneId = c.Active.OriginalC2.ZoneId, OriginalZoneName = c.Active.OriginalC2.ZoneName, OriginalZoneGeneration = c.Active.OriginalC2.ZoneGeneration, OriginalSessionEpoch = c.Active.OriginalC2.SessionEpoch, MinimumEventSequence = 1, MaximumEventSequence = 1, EventId = c.EventId, EventSequence = 1, EventKind = "EnemyKilled", TransferId = string.Empty, SavedBytesSha256 = Sha(c.SavedEvent), CurrentTransport = Transport(c), Authority = Authority() };
    private static RecoveredGatherLifecycleLease GatherLease(Context c) { ZoneLifecycleGatherPermit p = c.Active.LatestPermit!; return new() { UserId = c.User, RecoveryId = c.Active.Correlations.RecoveryId, OriginalAuthoritySha256 = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(c.Active.OriginalC2), ClaimVersion = 1, SidecarGeneration = c.Active.Generation, SidecarSha256 = Sha(Encode(c.Active)), PermitId = p.PermitId, CommandEpoch = p.CommandEpoch, Sequence = p.Sequence, CommandInputHash = p.CommandInputHash, FrozenRequestByteCount = p.FrozenRequestByteCount, CurrentTransport = Transport(c), Authority = Authority() }; }
    private static LifecycleRecoveryTransportEvidence Transport(Context c) => new() { GatewayInstanceId = c.Owner.GatewayInstanceId, RoutingOwnerFencingToken = c.Owner.RoutingOwnerFencingToken, ZoneRegistrationReference = Id(50), ZoneConnectionAttempt = 1, ZoneId = c.Active.OriginalC2.ZoneId, ZoneName = c.Active.OriginalC2.ZoneName, ZoneGeneration = 2, GatewayHostGeneration = 1, RecoveryLeaseHolderId = Guid.Parse(Id(51)).ToString("N"), RecoveryLeaseRequestId = Guid.Parse(Id(52)).ToString("N"), RecoveryLeaseZoneId = c.Active.OriginalC2.ZoneId, RecoveryLeaseRuntimeGeneration = 1, RecoveryLeaseUserId = c.User, RecoveryLeaseSessionEpoch = c.Active.OriginalC2.SessionEpoch, RecoveryLeasePlacementId = c.Active.OriginalC2.PlacementId, RecoveryLeaseMode = "Recovery", RecoveryLeaseFencingToken = 1, RecoveryLeaseExpiresUnixMilliseconds = long.MaxValue, CurrentPeerValidated = true, CurrentZoneRegistrationValidated = true, CurrentRecoveryLeaseValidated = true };
    private static LifecycleRecoveryCurrentAuthority Owner() => new() { GatewayInstanceId = "gateway-recovery", RoutingOwnerFencingToken = 2, ZoneRegistrationValidated = true, RecoveryLeaseValidated = true, RedisOwnershipValidated = true };

    private const int ProgressOptionsNormalLimit = 4 * 1024;
    private static byte[] MaximumAuthorityRecordBytes()
    {
        string text = new('x', 128), transfer = Id(80);
        ZoneTransferAdmissionTuple source = new(2, text, text, Id(81), long.MaxValue, long.MaxValue, Id(82), text, long.MaxValue, Id(83), Id(84), text, long.MaxValue, Id(85), "Transfer", transfer);
        ZoneTransferAdmissionTuple destination = new(2, text, text, Id(81), long.MaxValue, long.MaxValue, Id(82), text, long.MaxValue, Id(86), Id(87), text, long.MaxValue, Id(88), "Transfer", transfer);
        ZoneTransferSkillHandoffPayload empty = new(Id(89), transfer, source, destination, []);
        const int count = 256; int remaining = ZoneLifecycleHandoffCanonical.MaximumEncodedBytes - empty.CanonicalBytes().Length - count * 12 - count * 4;
        List<ZoneTransferSkillCooldown> cooldowns = [];
        for (int i = 0; i < count; i++) { int extra = Math.Min(124, remaining); remaining -= extra; cooldowns.Add(new(i.ToString("D3") + ":" + new string('x', extra), long.MaxValue % 3_600_001)); }
        Assert.Equal(0, remaining);
        ZoneTransferSkillHandoffPayload payload = new(Id(89), transfer, source, destination, cooldowns);
        ZoneLifecycleSignedHandoff handoff = new(payload.CanonicalBytes(), new string('b', 64));
        ZoneLifecycleFullC2 c2 = new(source.ProtocolVersion, source.SessionId, source.UserId, source.AuthSessionId, source.SessionEpoch, source.ConsumerEpoch, source.ConsumerClaimId, source.GatewayInstanceId, source.RoutingOwnerFencingToken, source.PlacementId, source.ZoneId, source.ZoneName, source.ZoneGeneration, source.AdmissionAttemptId, source.AdmissionPurpose, source.TransferId);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleGatherPermit permit = new(c2, Id(30), long.MaxValue, long.MaxValue - 1, "Gather", new string('A', 64), ZoneLifecycleGatherPermit.MaximumFrozenRequestByteCount);
        ZoneLifecycleCorrelations correlations = new(Id(31), Id(32), handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        ZoneLifecycleRetirementReceipt receipt = new(correlations.RetirementId, "Switch", long.MaxValue, Id(33));
        byte[] encoded = ZoneLifecycleAuthorityCodec.Encode(new(long.MaxValue, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.ReceiptReady,
            ZoneLifecyclePermitPhase.Released, ZoneLifecycleOperationIntent.Switch, ZoneLifecycleRecoveryAction.None, c2,
            new(identity, ZoneLifecycleLeaseMode.Recovery, long.MaxValue), new(identity, ZoneLifecycleOutboxSealState.Sealed, long.MaxValue, long.MaxValue, long.MaxValue),
            correlations, receipt, permit, handoff));
        Assert.Equal(ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, encoded.Length); return encoded;
    }

    private static ZoneLifecycleFullC2 C2(string user, string auth, string claim, string placement, string zone, string purpose, string transfer, string gateway, long token) => new(2, "auth-v3:" + auth, user, auth, 1, 1, claim, gateway, token, placement, zone, " Recovery Zone ", 1, Id(token == 1 ? 60 : 61), purpose, transfer);
    private static ZoneTransferAdmissionTuple Admission(ZoneLifecycleFullC2 c) => new(c.ProtocolVersion, c.SessionId, c.UserId, c.AuthSessionId, c.SessionEpoch, c.ConsumerEpoch, c.ConsumerClaimId, c.GatewayInstanceId, c.RoutingOwnerFencingToken, c.PlacementId, c.ZoneId, c.ZoneName, c.ZoneGeneration, c.AdmissionAttemptId, c.AdmissionPurpose, c.TransferId);
    private static byte[] EventBytes(ZoneLifecycleAuthorityRecord record, string eventId) { using var s = new MemoryStream(); Write32(s, 0x5A504556); s.WriteByte(1); Write32(s, 2); s.WriteByte(1); Write(s, eventId); Write(s, record.OriginalC2.UserId); Write64(s, record.OriginalC2.SessionEpoch); Write(s, record.OriginalC2.PlacementId); Write64(s, 1); Write(s, record.OriginalC2.ZoneId); Write(s, string.Empty); Write(s, "slime"); return s.ToArray(); }
    private static void Write(Stream s, string value) { byte[] b = Encoding.UTF8.GetBytes(value); Write32(s, b.Length); s.Write(b); }
    private static void Write32(Stream s, int value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); s.Write(b); }
    private static void Write64(Stream s, long value) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, value); s.Write(b); }
    private static byte[] Encode(ZoneLifecycleAuthorityRecord record) => ZoneLifecycleAuthorityCodec.Encode(record);
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Authority() => Convert.ToBase64String(new byte[32]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Id(long value) => new Guid((int)value, 0, 0, new byte[8]).ToString("D");
    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private static (int Retained, int Waiting) ClientCapacityState(LifecycleRecoveryProgressClient client)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        Type clientType = typeof(LifecycleRecoveryProgressClient);
        int retained = (int)clientType.GetField("_retained", flags)!.GetValue(client)!;
        object gate = clientType.GetField("_slots", flags)!.GetValue(client)!;
        object waiters = gate.GetType().GetField("_waiters", flags)!.GetValue(gate)!;
        int waiting = (int)waiters.GetType().GetProperty("Count")!.GetValue(waiters)!;
        return (retained, waiting);
    }
    private static LifecycleRecoveryProgressClient Client(HttpMessageHandler handler) => new(new Uri("http://localhost:7080/"), Secret, handler, concurrency: 2, queueCapacity: 2);
    private static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Raw(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Interlocked.Increment(ref Calls); return callback(request, cancellationToken); }
    }
    private sealed class NonSeekableMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
    private sealed record Context(string User, ZoneLifecycleAuthorityRecord Active, ZoneLifecycleAuthorityRecord Close,
        ZoneLifecycleAuthorityRecord Confirmed, ZoneLifecycleAuthorityRecord Cancel, ZoneLifecycleAuthorityRecord Switch, LifecycleRecoveryCurrentAuthority Owner,
        string EventId, byte[] SavedEvent);
}
