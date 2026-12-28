using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class FriendRuntimeHttpTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();

    public Task InitializeAsync() => _postgres.StartAsync();
    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    [Fact]
    public async Task AuthenticatedHttpOperationsPersistAcrossRestartAndConsumerReplacement()
    {
        await using (var setup = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof))
        {
            await setup.InitializeAsync(default);
            await CanonicalCutoverFixture.ReadyAsync(setup);
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken ct = deadline.Token;
        var alice = new Actor("friend-http-alice");
        var bob = new Actor("friend-http-bob");
        var outsider = new Actor("friend-http-outsider");
        long acceptedRevision;
        FriendReadRequest oldConsumer;

        await using (Runtime first = await StartAsync(ct))
        {
            using var unauthenticated = new HttpClient { BaseAddress = first.Client.BaseAddress };
            using HttpResponseMessage denied = await unauthenticated.PostAsJsonAsync("/api/friends/read", new FriendReadRequest(), ct);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

            await RegisterAsync(first.Client, alice, ct);
            await RegisterAsync(first.Client, bob, ct);
            await RegisterAsync(first.Client, outsider, ct);

            FriendCommandRequest request = Command(alice, "Request", bob.UserId);
            FriendResponse sent = await PostAsync<FriendResponse>(first.Client, "/api/friends/command", request, ct);
            Assert.Equal("Changed", sent.Outcome);
            Assert.True(sent.Recorded);
            Assert.NotNull(sent.Pair);

            FriendResponse replay = await PostAsync<FriendResponse>(first.Client, "/api/friends/command", request, ct);
            Assert.Equal("Changed", replay.Outcome);
            Assert.Equal(sent.Pair.Revision, replay.Pair!.Revision);

            FriendSnapshot incoming = (await ReadAsync(first.Client, bob, ct)).Snapshot!;
            FriendPairSnapshot pending = Assert.Single(incoming.Incoming);
            Assert.Equal(alice.UserId, pending.OtherUserId);
            Assert.Empty(incoming.Friends);

            FriendResponse thirdParty = await PostAsync<FriendResponse>(first.Client, "/api/friends/command",
                Command(outsider, "Accept", alice.UserId, pending.Revision), ct);
            Assert.NotEqual("Changed", thirdParty.Outcome);

            FriendResponse accepted = await PostAsync<FriendResponse>(first.Client, "/api/friends/command",
                Command(bob, "Accept", alice.UserId, pending.Revision), ct);
            Assert.Equal("Changed", accepted.Outcome);
            acceptedRevision = accepted.Pair!.Revision;
            Assert.True(acceptedRevision > pending.Revision);
            Assert.Equal(bob.UserId, Assert.Single((await ReadAsync(first.Client, alice, ct)).Snapshot!.Friends).OtherUserId);
            Assert.Equal(alice.UserId, Assert.Single((await ReadAsync(first.Client, bob, ct)).Snapshot!.Friends).OtherUserId);
            oldConsumer = Query(alice);
        }

        await using (Runtime restarted = await StartAsync(ct))
        {
            alice.ReplaceConsumer();
            bob.ReplaceConsumer();
            await RegisterAsync(restarted.Client, alice, ct);
            await RegisterAsync(restarted.Client, bob, ct);
            FriendResponse fenced = await PostAsync<FriendResponse>(restarted.Client, "/api/friends/read", oldConsumer, ct);
            Assert.Equal("ConsumerSuperseded", fenced.Outcome);

            FriendSnapshot restored = (await ReadAsync(restarted.Client, alice, ct)).Snapshot!;
            Assert.Equal(bob.UserId, Assert.Single(restored.Friends).OtherUserId);
            Assert.Equal(acceptedRevision, restored.Friends[0].Revision);
            Assert.Empty(restored.Incoming);
            Assert.Empty(restored.Outgoing);

            FriendResponse removed = await PostAsync<FriendResponse>(restarted.Client, "/api/friends/command",
                Command(alice, "Remove", bob.UserId, acceptedRevision), ct);
            Assert.Equal("Changed", removed.Outcome);
            Assert.Empty((await ReadAsync(restarted.Client, alice, ct)).Snapshot!.Friends);
            Assert.Empty((await ReadAsync(restarted.Client, bob, ct)).Snapshot!.Friends);
        }
    }

    private async Task<Runtime> StartAsync(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var metricsListener = new TcpListener(IPAddress.Loopback, 0);
        metricsListener.Start();
        int metricsPort = ((IPEndPoint)metricsListener.LocalEndpoint).Port;
        metricsListener.Stop();
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../ProgressServer/bin", configuration, "net10.0/ProgressServer.dll"));
        string secret = Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(dll);
        start.Environment["PROGRESS_RUNTIME_MODE"] = "Canonical";
        start.Environment.Remove("PROGRESS_ISOLATED_REWARD_PROOF_MODE");
        start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = _postgres.GetConnectionString();
        start.Environment["PROGRESS_SERVICE_SECRET"] = secret;
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        // The default metrics port 9185 can already be taken on a shared CI host.
        start.Environment["PROGRESS_METRICS_PORT"] = metricsPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (string catalog in new[] { "ITEM", "QUEST", "SKILL", "REWARD" })
            start.Environment.Remove($"PROGRESS_{catalog}_CATALOG_PATH");
        var runtime = new Runtime(Process.Start(start)!, new Uri($"http://127.0.0.1:{port}"), secret);
        try
        {
            while (true)
            {
                Assert.False(runtime.Process.HasExited, "Progress process exited before becoming ready.");
                try
                {
                    using HttpResponseMessage health = await runtime.Client.GetAsync("/health", ct);
                    Assert.Equal(HttpStatusCode.OK, health.StatusCode);
                    return runtime;
                }
                catch (HttpRequestException) { await Task.Delay(100, ct); }
            }
        }
        catch
        {
            await runtime.DisposeAsync();
            throw;
        }
    }

    private static async Task RegisterAsync(HttpClient client, Actor actor, CancellationToken ct)
    {
        NormalSessionResponse response = await PostAsync<NormalSessionResponse>(client, "/api/progress/normal/session", new NormalSessionRequest
        {
            ProtocolVersion = 2, UserId = actor.UserId, AuthSessionId = actor.AuthSessionId,
            ConsumerClaimId = actor.ClaimId, GatewayInstanceId = actor.GatewayId, RoutingOwnerFencingToken = actor.Token,
        }, ct);
        Assert.Equal("Ok", response.Outcome);
        actor.SessionEpoch = response.SessionEpoch;
        actor.ConsumerEpoch = response.ConsumerEpoch;
    }

    private static async Task<FriendResponse> ReadAsync(HttpClient client, Actor actor, CancellationToken ct)
    {
        FriendResponse response = await PostAsync<FriendResponse>(client, "/api/friends/read", Query(actor), ct);
        Assert.Equal("Ok", response.Outcome);
        Assert.NotNull(response.Snapshot);
        return response;
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object request, CancellationToken ct)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(path, request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        T? value = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
        Assert.NotNull(value);
        return value;
    }

    private static FriendReadRequest Query(Actor actor) => new()
    {
        UserId = actor.UserId, SessionEpoch = actor.SessionEpoch, AuthSessionId = actor.AuthSessionId,
        ConsumerEpoch = actor.ConsumerEpoch, ConsumerClaimId = actor.ClaimId,
        GatewayInstanceId = actor.GatewayId, RoutingOwnerFencingToken = actor.Token,
    };

    private static FriendCommandRequest Command(Actor actor, string operation, string target, long revision = 0) => new()
    {
        UserId = actor.UserId, SessionEpoch = actor.SessionEpoch, AuthSessionId = actor.AuthSessionId,
        ConsumerEpoch = actor.ConsumerEpoch, ConsumerClaimId = actor.ClaimId,
        GatewayInstanceId = actor.GatewayId, RoutingOwnerFencingToken = actor.Token,
        OperationId = Guid.NewGuid().ToString("D"), Operation = operation, TargetUserId = target, ExpectedPairRevision = revision,
    };

    private sealed class Actor(string userId)
    {
        internal string UserId { get; } = userId;
        internal string AuthSessionId { get; } = Guid.NewGuid().ToString("D");
        internal string ClaimId { get; private set; } = Guid.NewGuid().ToString("D");
        internal string GatewayId => "gateway-" + UserId;
        internal long Token { get; private set; } = 1;
        internal long SessionEpoch { get; set; }
        internal long ConsumerEpoch { get; set; }
        internal void ReplaceConsumer() { ClaimId = Guid.NewGuid().ToString("D"); Token++; }
    }

    private sealed class Runtime : IAsyncDisposable
    {
        internal Process Process { get; }
        internal HttpClient Client { get; }
        private readonly Task<string> _stdout;
        private readonly Task<string> _stderr;

        internal Runtime(Process process, Uri address, string secret)
        {
            Process = process;
            _stdout = process.StandardOutput.ReadToEndAsync();
            _stderr = process.StandardError.ReadToEndAsync();
            Client = new HttpClient { BaseAddress = address };
            Client.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            await Process.WaitForExitAsync();
            await Task.WhenAll(_stdout, _stderr);
            Process.Dispose();
        }
    }
}
