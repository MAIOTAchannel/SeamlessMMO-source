using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GatewayServer;
using Seamless.Progression;
using GuildContractMember = Seamless.Progression.GuildMemberSnapshot;

namespace GatewayServer.Tests;

public sealed class GuildProgressClientTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";
    private const string Operation = "00000000-0000-0000-0000-000000000013";

    [Fact]
    public async Task CreateSendsCanonicalFrozenBodyAndValidatesMemberOrder()
    {
        GuildCommandRequest request = Create();
        using var handler = new DelegateHandler(async message =>
        {
            Assert.Equal("/api/guild/create", message.RequestUri!.AbsolutePath);
            Assert.Equal("secret", message.Headers.GetValues("X-Progress-Secret").Single());
            string body = await message.Content!.ReadAsStringAsync();
            GuildCommandRequest sent = JsonSerializer.Deserialize<GuildCommandRequest>(body)!;
            Assert.Equal(request.OperationId, sent.OperationId);
            request.Name = "mutated-after-send";
            return Json(GuildResponse("Changed", true, Operation));
        });
        using var client = new GuildProgressClient(new Uri("https://progress.example/"), "secret", handler);
        GuildResponse response = await client.CreateAsync(request, default);
        Assert.Equal("Changed", response.Outcome);
        Assert.Equal("Guild", response.GuildName);
    }

    [Fact]
    public async Task StrictJsonAndBadMasterOrderingBecomeUnavailable()
    {
        using var unexpected = new DelegateHandler(_ => Task.FromResult(Json("{\"Outcome\":\"Changed\"}")));
        using var first = new GuildProgressClient(new Uri("https://progress.example/"), "secret", unexpected);
        Assert.Equal("Unavailable", (await first.CreateAsync(Create(), default)).Outcome);

        GuildResponse malformed = GuildResponse("Changed", true, Operation);
        malformed.Members = [
            new GuildContractMember { UserId = "member", JoinOrder = 1 },
            new GuildContractMember { UserId = "alice", JoinOrder = 2 },
        ];
        using var wrongOrder = new DelegateHandler(_ => Task.FromResult(Json(malformed)));
        using var second = new GuildProgressClient(new Uri("https://progress.example/"), "secret", wrongOrder);
        Assert.Equal("Unavailable", (await second.CreateAsync(Create(), default)).Outcome);
    }

    [Fact]
    public async Task QueueAndPreSendCancellationDoNotIssueRequest()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new DelegateHandler(async _ => { started.TrySetResult(); await unblock.Task; return Json(GuildResponse("Changed", true, Operation)); });
        using var client = new GuildProgressClient(new Uri("https://progress.example/"), "secret", handler, concurrency: 1, queueCapacity: 0);
        Task<GuildResponse> first = client.CreateAsync(Create(), default);
        await started.Task;
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        GuildResponse second = await client.CreateAsync(Create("00000000-0000-0000-0000-000000000014"), canceled.Token);
        Assert.Equal("Canceled", second.Outcome);
        unblock.TrySetResult();
        Assert.Equal("Changed", (await first).Outcome);
    }

    [Fact]
    public async Task AllSixCanonicalPathsUseTheirMatchingOperationAndReadKind()
    {
        var paths = new List<string>();
        using var handler = new DelegateHandler(async message =>
        {
            paths.Add(message.RequestUri!.AbsolutePath);
            string payload = await message.Content!.ReadAsStringAsync();
            if (message.RequestUri.AbsolutePath is "/api/guild/own-snapshot" or "/api/guild/invite-eligibility")
                return Json(new GuildResponse { Outcome = "InvalidState" });
            GuildCommandRequest command = JsonSerializer.Deserialize<GuildCommandRequest>(payload)!;
            return Json(command.Operation == "AcceptInvite" ? Accepted(command.OperationId) : command.Operation == "Create" ? GuildResponse("Changed", true, command.OperationId) : new GuildResponse { Outcome = "InvalidState", Recorded = true, OperationId = command.OperationId });
        });
        using var client = new GuildProgressClient(new Uri("https://progress.example/"), "secret", handler);
        Assert.Equal("Changed", (await client.CreateAsync(Create(), default)).Outcome);
        GuildCommandRequest accept = Create(); accept.Operation = "AcceptInvite"; accept.Name = string.Empty; accept.GuildId = "guild-a"; accept.FromUserId = "master"; accept.InviteRevision = 1;
        Assert.Equal("Changed", (await client.AcceptInviteAsync(accept, default)).Outcome);
        GuildCommandRequest leave = Create(); leave.Operation = "Leave"; leave.Name = string.Empty;
        Assert.Equal("InvalidState", (await client.LeaveAsync(leave, default)).Outcome);
        GuildCommandRequest kick = Create(); kick.Operation = "Kick"; kick.Name = string.Empty; kick.TargetUserId = "member";
        Assert.Equal("InvalidState", (await client.KickAsync(kick, default)).Outcome);
        GuildReadRequest own = Read("OwnSnapshot");
        Assert.Equal("InvalidState", (await client.OwnSnapshotAsync(own, default)).Outcome);
        GuildReadRequest eligibility = Read("InviteEligibility"); eligibility.TargetUserId = "member";
        Assert.Equal("InvalidState", (await client.InviteEligibilityAsync(eligibility, default)).Outcome);
        Assert.Equal(["/api/guild/create", "/api/guild/accept-invite", "/api/guild/leave", "/api/guild/kick", "/api/guild/own-snapshot", "/api/guild/invite-eligibility"], paths);
    }

    [Fact]
    public async Task RecordedCommandUsesReadOnlyPathAndAcceptsOnlyRecordedOrExplicitMiss()
    {
        GuildCommandRequest request = Create();
        request.Operation = "AcceptInvite"; request.Name = string.Empty; request.GuildId = "guild-a"; request.FromUserId = "master"; request.InviteRevision = 1;
        using var handler = new DelegateHandler(async message =>
        {
            Assert.Equal("/api/guild/recorded-command", message.RequestUri!.AbsolutePath);
            GuildCommandRequest sent = JsonSerializer.Deserialize<GuildCommandRequest>(await message.Content!.ReadAsStringAsync())!;
            Assert.Equal(request.OperationId, sent.OperationId);
            return Json(new GuildResponse { Outcome = "NotRecorded", OperationId = sent.OperationId });
        });
        using var client = new GuildProgressClient(new Uri("https://progress.example/"), "secret", handler);
        Assert.Equal("NotRecorded", (await client.ReplayRecordedAsync(request, default)).Outcome);

        using var malformed = new DelegateHandler(_ => Task.FromResult(Json(new GuildResponse { Outcome = "NotRecorded", Recorded = true, OperationId = Operation })));
        using var strict = new GuildProgressClient(new Uri("https://progress.example/"), "secret", malformed);
        Assert.Equal("Unavailable", (await strict.ReplayRecordedAsync(request, default)).Outcome);
    }

    [Fact]
    public async Task PostSendCancellationReturnsCanceledWithoutRetry()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var handler = new DelegateHandler(async _ => { calls++; sent.TrySetResult(); await release.Task; return Json(GuildResponse("Changed", true, Operation)); });
        using var client = new GuildProgressClient(new Uri("https://progress.example/"), "secret", handler);
        using var cancellation = new CancellationTokenSource();
        Task<GuildResponse> pending = client.CreateAsync(Create(), cancellation.Token);
        await sent.Task;
        cancellation.Cancel(); release.TrySetResult();
        Assert.Equal("Canceled", (await pending).Outcome);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DefaultTransportCapsAtSixteenRunningAndThirtyTwoQueued()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0;
        using var handler = new DelegateHandler(async message =>
        {
            int count = Interlocked.Increment(ref running);
            if (count == 16) started.TrySetResult();
            string body = await message.Content!.ReadAsStringAsync();
            GuildCommandRequest command = JsonSerializer.Deserialize<GuildCommandRequest>(body)!;
            await release.Task;
            return Json(GuildResponse("Changed", true, command.OperationId));
        });
        using var client = new GuildProgressClient(new Uri("https://progress.example/"), "secret", handler);
        Task<GuildResponse>[] accepted = Enumerable.Range(0, 48).Select(index => client.CreateAsync(Create(GuidFor(index)), default)).ToArray();
        await started.Task;
        Assert.Equal("Busy", (await client.CreateAsync(Create(GuidFor(48)), default)).Outcome);
        Assert.Equal(16, Volatile.Read(ref running));
        release.TrySetResult();
        GuildResponse[] completed = await Task.WhenAll(accepted);
        Assert.All(completed, response => Assert.Equal("Changed", response.Outcome));
        Assert.Equal(48, Volatile.Read(ref running));
    }

    [Fact]
    public async Task OversizedResponseAndRedirectAreUnavailableWithoutRetry()
    {
        int oversizedCalls = 0;
        using var oversized = new DelegateHandler(_ =>
        {
            oversizedCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1024 * 1024 + 1]) });
        });
        using var first = new GuildProgressClient(new Uri("https://progress.example/"), "secret", oversized);
        Assert.Equal("Unavailable", (await first.CreateAsync(Create(), default)).Outcome);
        Assert.Equal(1, oversizedCalls);
        int redirectCalls = 0;
        using var redirect = new DelegateHandler(_ =>
        {
            redirectCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://other.example/") } });
        });
        using var second = new GuildProgressClient(new Uri("https://progress.example/"), "secret", redirect);
        Assert.Equal("Unavailable", (await second.CreateAsync(Create(), default)).Outcome);
        Assert.Equal(1, redirectCalls);
    }

    [Fact]
    public async Task RequestAndResponseByteLimitsAcceptBoundaryAndRejectOneByteOver()
    {
        int requests = 0;
        using var handler = new DelegateHandler(_ => { requests++; return Task.FromResult(Json(GuildResponse("Changed", true, Operation))); });
        using var client = new GuildProgressClient(new Uri("https://progress.example/"), "secret", handler);
        Assert.Equal("Changed", (await SendRawAsync(client, new string('x', 4094))).Outcome); // JSON string quotes make 4096 bytes.
        Assert.Equal("InvalidInput", (await SendRawAsync(client, new string('x', 4095))).Outcome);
        Assert.Equal(1, requests);

        string serialized = JsonSerializer.Serialize(GuildResponse("Changed", true, Operation));
        byte[] exact = Encoding.UTF8.GetBytes(serialized.PadRight(1024 * 1024));
        using var exactHandler = new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(exact) }));
        using var exactClient = new GuildProgressClient(new Uri("https://progress.example/"), "secret", exactHandler);
        Assert.Equal("Changed", (await exactClient.CreateAsync(Create(), default)).Outcome);
    }

    [Fact]
    public async Task RealHttpRedirectDoesNotSendToLocation()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        Task serveFirst = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using NetworkStream stream = accepted.GetStream();
            byte[] buffer = new byte[4096];
            _ = await stream.ReadAsync(buffer);
            byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/redirect-target\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response);
        });
        using var client = new GuildProgressClient(new Uri($"http://127.0.0.1:{port}/"), "secret");
        Assert.Equal("Unavailable", (await client.CreateAsync(Create(), default)).Outcome);
        await serveFirst;
        using var timeout = new CancellationTokenSource();
        Task<TcpClient> unexpected = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        Assert.NotSame(unexpected, await Task.WhenAny(unexpected, Task.Delay(200)));
        timeout.Cancel();
    }

    private static GuildCommandRequest Create(string operation = Operation) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = 1, AuthSessionId = Auth, ConsumerEpoch = 1, ConsumerClaimId = Claim,
        GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 1, OperationId = operation, Operation = "Create", Name = "Guild",
    };
    private static string GuidFor(int index) => $"00000000-0000-0000-0000-{index + 1000:D12}";
    private static GuildReadRequest Read(string kind) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = 1, AuthSessionId = Auth, ConsumerEpoch = 1, ConsumerClaimId = Claim,
        GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 1, ReadKind = kind,
    };

    private static GuildResponse GuildResponse(string outcome, bool recorded, string operation) => new()
    {
        Outcome = outcome, Recorded = recorded, OperationId = operation, GuildId = "guild-a", GuildName = "Guild", MasterUserId = "alice", Revision = 1,
        Members = [new GuildContractMember { UserId = "alice", JoinOrder = 1 }],
    };
    private static GuildResponse Accepted(string operation) => new()
    {
        Outcome = "Changed", Recorded = true, OperationId = operation, GuildId = "guild-a", GuildName = "Guild", MasterUserId = "master", Revision = 2,
        Members = [new GuildContractMember { UserId = "master", JoinOrder = 1 }, new GuildContractMember { UserId = "alice", JoinOrder = 2 }],
    };
    private static async Task<GuildResponse> SendRawAsync(GuildProgressClient client, string payload)
    {
        MethodInfo method = typeof(GuildProgressClient).GetMethod("SendAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(string));
        return await (Task<GuildResponse>)method.Invoke(client, ["/test", payload, Operation, (Func<GuildResponse, bool>)(response => response.Outcome == "Changed"), CancellationToken.None])!;
    }
    private static HttpResponseMessage Json(object body) => body is string text
        ? new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") }
        : new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
