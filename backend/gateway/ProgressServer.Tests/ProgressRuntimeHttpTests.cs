using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.ZoneProgress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressRuntimeHttpTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    public Task InitializeAsync() => _postgres.StartAsync();
    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitRuntimeModeControlsStartupAdmissionAndEventRoute(bool canonical)
    {
        if (canonical)
        {
            await using var setup = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.IsolatedProof);
            await setup.InitializeAsync(default);
            await CanonicalCutoverFixture.ReadyAsync(setup);
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var metricsListener = new TcpListener(IPAddress.Loopback, 0);
        metricsListener.Start();
        int metricsPort = ((IPEndPoint)metricsListener.LocalEndpoint).Port;
        metricsListener.Stop();
        listener.Stop();
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../ProgressServer/bin", configuration, "net10.0/ProgressServer.dll"));
        string secret = Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(dll);
        start.Environment["PROGRESS_RUNTIME_MODE"] = canonical ? "Canonical" : "IsolatedProof";
        start.Environment.Remove("PROGRESS_ISOLATED_REWARD_PROOF_MODE");
        start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"] = _postgres.GetConnectionString();
        start.Environment["PROGRESS_SERVICE_SECRET"] = secret;
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        start.Environment["PROGRESS_METRICS_PORT"] = metricsPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["PROGRESS_METRICS_HOST"] = "127.0.0.1";
        foreach (string catalog in new[] { "ITEM", "QUEST", "SKILL", "REWARD" })
            start.Environment.Remove($"PROGRESS_{catalog}_CATALOG_PATH");
        using Process process = Process.Start(start)!;
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        client.DefaultRequestHeaders.Add("X-Progress-Secret", secret);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            while (true)
            {
                Assert.False(process.HasExited, "Progress server exited before becoming ready.");
                try
                {
                    using var health = await client.GetAsync("/health", deadline.Token);
                    Assert.Equal(HttpStatusCode.OK, health.StatusCode);
                    break;
                }
                catch (HttpRequestException) { await Task.Delay(100, deadline.Token); }
            }
            if (!canonical)
            {
                using var tradeAdmission = await client.PostAsJsonAsync("/api/progress/session", new { userId = "http-user", sessionId = "http-session" }, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, tradeAdmission.StatusCode);
                using var tradePayload = JsonDocument.Parse(await tradeAdmission.Content.ReadAsStringAsync(deadline.Token));
                Assert.Equal("Ok", tradePayload.RootElement.GetProperty("Response").GetProperty("Outcome").GetString());
                using var guildHealth = await client.GetAsync("/health/guild", deadline.Token);
                Assert.Equal(HttpStatusCode.NotFound, guildHealth.StatusCode);
                foreach (string route in new[] { "/api/guild/create", "/api/guild/accept-invite", "/api/guild/leave", "/api/guild/kick", "/api/guild/own-snapshot", "/api/guild/invite-eligibility" })
                {
                    object body = route switch
                    {
                        "/api/guild/create" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103", Name="Guild" },
                        "/api/guild/accept-invite" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103", GuildId="guild", FromUserId="other", InviteRevision=1L },
                        "/api/guild/kick" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103", TargetUserId="other" },
                        "/api/guild/leave" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103" },
                        _ => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, TargetUserId=route.EndsWith("eligibility",StringComparison.Ordinal)?"other":"" }
                    };
                    using HttpResponseMessage response = await client.PostAsJsonAsync(route, body, deadline.Token);
                    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                }
                foreach (string route in new[] { "/api/progress/placements/prepare", "/api/progress/placements/activate", "/api/progress/placements/close", "/api/progress/placements/switch", "/api/progress/placements/prepared/cancel", "/api/progress/placements/orphan/close" })
                {
                    using HttpResponseMessage response = await client.PostAsJsonAsync(route, new { }, deadline.Token);
                    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                }
            }
            if (canonical)
            {
                using var legacyAdmission = await client.PostAsJsonAsync("/api/progress/normal/session", new { ProtocolVersion = 1, UserId = "http-user", SessionId = "http-session" }, deadline.Token);
                using var legacyPayload = JsonDocument.Parse(await legacyAdmission.Content.ReadAsStringAsync(deadline.Token));
                Assert.Equal("InvalidInput", legacyPayload.RootElement.GetProperty("Outcome").GetString());
            }
            object normalAdmission = canonical
                ? new { ProtocolVersion = 2, UserId = "http-user", SessionId = string.Empty, AuthSessionId = "00000000-0000-0000-0000-000000000101", ConsumerClaimId = "00000000-0000-0000-0000-000000000102", GatewayInstanceId = "http-gateway", RoutingOwnerFencingToken = 1L }
                : new { ProtocolVersion = 1, UserId = "http-user", SessionId = "http-session", AuthSessionId = string.Empty, ConsumerClaimId = string.Empty, GatewayInstanceId = string.Empty, RoutingOwnerFencingToken = 0L };
            using var admission = await client.PostAsJsonAsync("/api/progress/normal/session", normalAdmission, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, admission.StatusCode);
            using var payload = JsonDocument.Parse(await admission.Content.ReadAsStringAsync(deadline.Token));
            Assert.Equal("Ok", payload.RootElement.GetProperty("Outcome").GetString());
            using var afterAdmission = await client.GetAsync("/health", deadline.Token);
            Assert.Equal(HttpStatusCode.OK, afterAdmission.StatusCode);
            if (canonical)
            {
                long placementSessionEpoch = payload.RootElement.GetProperty("SessionEpoch").GetInt64();
                long placementConsumerEpoch = payload.RootElement.GetProperty("ConsumerEpoch").GetInt64();
                var sameOwnerRecordedQuery = new
                {
                    ProtocolVersion = 2, UserId = "http-user",
                    CurrentSessionEpoch = placementSessionEpoch, CurrentAuthSessionId = "00000000-0000-0000-0000-000000000101",
                    CurrentConsumerEpoch = placementConsumerEpoch, CurrentConsumerClaimId = "00000000-0000-0000-0000-000000000102",
                    CurrentGatewayInstanceId = "http-gateway", CurrentRoutingOwnerFencingToken = 1L,
                    OriginalSessionEpoch = placementSessionEpoch, OriginalAuthSessionId = "00000000-0000-0000-0000-000000000101",
                    OriginalConsumerEpoch = placementConsumerEpoch, OriginalConsumerClaimId = "00000000-0000-0000-0000-000000000102",
                    OriginalGatewayInstanceId = "http-gateway", OriginalRoutingOwnerFencingToken = 1L,
                    Command = new { CommandEpoch = payload.RootElement.GetProperty("CommandEpoch").GetInt64(), Sequence = 1L, ExpectedProgressRevision = 0L, Operation = "Gather", GatherNodeId = "forest-tree" },
                };
                using (HttpResponseMessage sameOwnerResponse = await client.PostAsJsonAsync("/api/progress/normal/recorded-command", sameOwnerRecordedQuery, deadline.Token))
                {
                    Assert.Equal(HttpStatusCode.OK, sameOwnerResponse.StatusCode);
                    using JsonDocument sameOwnerPayload = JsonDocument.Parse(await sameOwnerResponse.Content.ReadAsStringAsync(deadline.Token));
                    Assert.Equal("ConsumerSuperseded", sameOwnerPayload.RootElement.GetProperty("Outcome").GetString());
                    Assert.Equal(JsonValueKind.Null, sameOwnerPayload.RootElement.GetProperty("RecordedResponse").ValueKind);
                }
                var nullRecoveredHash = new
                {
                    ProtocolVersion=2, UserId="http-user", CurrentSessionEpoch=placementSessionEpoch,
                    CurrentAuthSessionId="00000000-0000-0000-0000-000000000101", CurrentConsumerEpoch=placementConsumerEpoch + 1,
                    CurrentConsumerClaimId="00000000-0000-0000-0000-000000000103", CurrentGatewayInstanceId="http-gateway",
                    CurrentRoutingOwnerFencingToken=2L, OriginalSessionEpoch=placementSessionEpoch,
                    OriginalAuthSessionId="00000000-0000-0000-0000-000000000101", OriginalConsumerEpoch=placementConsumerEpoch,
                    OriginalConsumerClaimId="00000000-0000-0000-0000-000000000102", OriginalGatewayInstanceId="http-gateway",
                    OriginalRoutingOwnerFencingToken=1L, PlacementId="00000000-0000-0000-0000-000000000199",
                    ZoneId="http-zone", ZoneName="http-zone", PlacementSessionEpoch=placementSessionEpoch,
                    CommandEpoch=payload.RootElement.GetProperty("CommandEpoch").GetInt64(), Sequence=1L, Operation="Gather",
                    CommandInputHash=(string?)null,
                };
                using (HttpResponseMessage nullHashResponse = await client.PostAsJsonAsync("/api/progress/normal/recovered-gather", nullRecoveredHash, deadline.Token))
                {
                    Assert.Equal(HttpStatusCode.OK, nullHashResponse.StatusCode);
                    NormalProgressRecordedQueryResponse invalid = (await nullHashResponse.Content.ReadFromJsonAsync<NormalProgressRecordedQueryResponse>(cancellationToken: deadline.Token))!;
                    Assert.Equal("InvalidInput", invalid.Outcome);
                    Assert.Null(invalid.RecordedResponse);
                }
                ZonePlacementRequest Placement(string id, string zone) => new()
                {
                    ProtocolVersion = 2, UserId = "http-user", SessionEpoch = placementSessionEpoch,
                    AuthSessionId = "00000000-0000-0000-0000-000000000101", ConsumerEpoch = placementConsumerEpoch,
                    ConsumerClaimId = "00000000-0000-0000-0000-000000000102", GatewayInstanceId = "http-gateway", RoutingOwnerFencingToken = 1,
                    PlacementId = id, ZoneId = zone, ZoneName = zone,
                };
                async Task<ZonePlacementResponse> PlacementPost(string path, object body, string source, string? destination = null)
                {
                    using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
                    message.Headers.Add("X-Progress-Zone-Id", source);
                    if (destination is not null) message.Headers.Add("X-Progress-Destination-Zone-Id", destination);
                    using HttpResponseMessage response = await client.SendAsync(message, deadline.Token);
                    string responseBody = await response.Content.ReadAsStringAsync(deadline.Token);
                    Assert.True(response.StatusCode == HttpStatusCode.OK, "placement HTTP status=" + (int)response.StatusCode + " body=" + responseBody);
                    return JsonSerializer.Deserialize<ZonePlacementResponse>(responseBody)!;
                }
                ZonePlacementRequest source = Placement("00000000-0000-0000-0000-000000000120", "http-zone-a");
                ZonePlacementRequest destination = Placement("00000000-0000-0000-0000-000000000121", "http-zone-b");
                Assert.Equal("Ok", (await PlacementPost("/api/progress/placements/prepare", source, source.ZoneId)).Outcome);
                Assert.Equal("Ok", (await PlacementPost("/api/progress/placements/activate", source, source.ZoneId)).Outcome);
                Assert.Equal("Ok", (await PlacementPost("/api/progress/placements/prepare", destination, destination.ZoneId)).Outcome);
                ZonePlacementSwitchRequest switchRequest = new()
                {
                    Source = source,
                    Destination = destination,
                    SourceFinalSequence = 0,
                    TransferId = "00000000-0000-0000-0000-000000000130",
                    HandoffId = "00000000-0000-0000-0000-000000000131",
                    HandoffPayloadHash = new string('a', 64),
                };
                Assert.Equal("ZoneIdentityMismatch", (await PlacementPost("/api/progress/placements/switch", switchRequest, source.ZoneId)).Outcome);
                Assert.Equal("ZoneIdentityMismatch", (await PlacementPost("/api/progress/placements/switch", switchRequest, source.ZoneId, "wrong-zone")).Outcome);
                await using (var switchVerify = new Npgsql.NpgsqlConnection(_postgres.GetConnectionString()))
                {
                    await switchVerify.OpenAsync(deadline.Token);
                    await using var states = new Npgsql.NpgsqlCommand("SELECT string_agg(state,',' ORDER BY placement_id) FROM trade_proof.player_zone_placement WHERE user_id='http-user';", switchVerify);
                    Assert.Equal("Active,Prepared", (string)(await states.ExecuteScalarAsync(deadline.Token))!);
                }
                Assert.Equal("Ok", (await PlacementPost("/api/progress/placements/switch", switchRequest, source.ZoneId, destination.ZoneId)).Outcome);
                ZonePlacementRequest close = destination;
                Assert.Equal("Ok", (await PlacementPost("/api/progress/placements/close", new ZonePlacementCloseRequest { Placement = close, FinalSequence = 0 }, close.ZoneId)).Outcome);
                ZonePlacementRequest cancel = Placement("00000000-0000-0000-0000-000000000122", "http-zone-c");
                Assert.Equal("Ok", (await PlacementPost("/api/progress/placements/prepare", cancel, cancel.ZoneId)).Outcome);
                Assert.Equal("Ok", (await PlacementPost("/api/progress/placements/prepared/cancel", new PreparedPlacementCancelRequest { ProtocolVersion = cancel.ProtocolVersion, UserId = cancel.UserId, SessionEpoch = cancel.SessionEpoch, AuthSessionId = cancel.AuthSessionId, ConsumerEpoch = cancel.ConsumerEpoch, ConsumerClaimId = cancel.ConsumerClaimId, GatewayInstanceId = cancel.GatewayInstanceId, RoutingOwnerFencingToken = cancel.RoutingOwnerFencingToken, PlacementId = cancel.PlacementId, ZoneId = cancel.ZoneId }, cancel.ZoneId)).Outcome);
                ZonePlacementRequest boundary = Placement("00000000-0000-0000-0000-000000000124", "http-zone-e");
                string serializedBoundary = JsonSerializer.Serialize(boundary);
                string prefix = serializedBoundary[..^1] + ",\"Pad\":\"";
                string suffix = "\"}";
                string exact4096 = prefix + new string('x', 4096 - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix)) + suffix;
                Assert.Equal(4096, Encoding.UTF8.GetByteCount(exact4096));
                using (var boundaryMessage = new HttpRequestMessage(HttpMethod.Post, "/api/progress/placements/prepare") { Content = new StringContent(exact4096, Encoding.UTF8, "application/json") })
                {
                    boundaryMessage.Headers.Add("X-Progress-Zone-Id", boundary.ZoneId);
                    using HttpResponseMessage boundaryResponse = await client.SendAsync(boundaryMessage, deadline.Token);
                    Assert.Equal(HttpStatusCode.OK, boundaryResponse.StatusCode);
                    ZonePlacementResponse boundaryResult = (await boundaryResponse.Content.ReadFromJsonAsync<ZonePlacementResponse>(deadline.Token))!;
                    Assert.Equal("Ok", boundaryResult.Outcome);
                }
                using HttpResponseMessage mismatch = await client.PostAsJsonAsync("/api/progress/placements/prepare", Placement("00000000-0000-0000-0000-000000000123", "http-zone-d"), deadline.Token);
                using JsonDocument mismatchBody = JsonDocument.Parse(await mismatch.Content.ReadAsStringAsync(deadline.Token));
                Assert.Equal("ZoneIdentityMismatch", mismatchBody.RootElement.GetProperty("Outcome").GetString());
                foreach (object invalidNested in new object[]
                {
                    new ZonePlacementCloseRequest { Placement = null!, FinalSequence = 0 },
                    new ZonePlacementSwitchRequest { Source = null!, Destination = boundary, SourceFinalSequence = 0 },
                    new ZonePlacementSwitchRequest { Source = boundary, Destination = null!, SourceFinalSequence = 0 },
                })
                {
                    string route = invalidNested is ZonePlacementCloseRequest ? "/api/progress/placements/close" : "/api/progress/placements/switch";
                    using HttpResponseMessage invalid = await client.PostAsJsonAsync(route, invalidNested, deadline.Token);
                    Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
                    ZonePlacementResponse result = (await invalid.Content.ReadFromJsonAsync<ZonePlacementResponse>(deadline.Token))!;
                    Assert.Equal("InvalidInput", result.Outcome);
                }
                await using (var verify = new Npgsql.NpgsqlConnection(_postgres.GetConnectionString()))
                {
                    await verify.OpenAsync(deadline.Token);
                    await using var count = new Npgsql.NpgsqlCommand("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id='http-user';", verify);
                    Assert.Equal(4L, Convert.ToInt64(await count.ExecuteScalarAsync(deadline.Token)));
                }
                using var noSecret = new HttpClient { BaseAddress = client.BaseAddress };
                using HttpResponseMessage unauthorized = await noSecret.PostAsJsonAsync("/api/progress/placements/prepare", source, deadline.Token);
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
                using var guildHealth = await client.GetAsync("/health/guild", deadline.Token);
                Assert.True(guildHealth.StatusCode == HttpStatusCode.ServiceUnavailable, "guild health status=" + (int)guildHealth.StatusCode + " body=" + (await guildHealth.Content.ReadAsStringAsync(deadline.Token)));
                foreach (string route in new[] { "/api/guild/create", "/api/guild/accept-invite", "/api/guild/leave", "/api/guild/kick", "/api/guild/own-snapshot", "/api/guild/invite-eligibility" })
                {
                    object body = route switch
                    {
                        "/api/guild/create" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103", Name="Guild" },
                        "/api/guild/accept-invite" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103", GuildId="guild", FromUserId="other", InviteRevision=1L },
                        "/api/guild/kick" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103", TargetUserId="other" },
                        "/api/guild/leave" => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, OperationId="00000000-0000-0000-0000-000000000103" },
                        _ => new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L, TargetUserId=route.EndsWith("eligibility",StringComparison.Ordinal)?"other":"" }
                    };
                    using HttpResponseMessage response = await client.PostAsJsonAsync(route, body, deadline.Token);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                }
                await using (var db = new Npgsql.NpgsqlConnection(_postgres.GetConnectionString()))
                {
                    await db.OpenAsync(deadline.Token);
                    await using var ready = new Npgsql.NpgsqlCommand("UPDATE trade_proof.guild_cutover_state SET state='Ready',operation_id='00000000-0000-0000-0000-000000000111',source_manifest_sha256=repeat('a',64),batch_manifest_sha256=repeat('a',64),started_at=clock_timestamp(),ready_at=clock_timestamp() WHERE id=1;", db);
                    await ready.ExecuteNonQueryAsync(deadline.Token);
                }
                using var readyHealth = await client.GetAsync("/health/guild", deadline.Token); Assert.Equal(HttpStatusCode.OK, readyHealth.StatusCode);
                var alice = new { ProtocolVersion=2, UserId="http-user", SessionEpoch=1L, AuthSessionId="00000000-0000-0000-0000-000000000101", ConsumerEpoch=1L, ConsumerClaimId="00000000-0000-0000-0000-000000000102", GatewayInstanceId="http-gateway", RoutingOwnerFencingToken=1L };
                using var create = await client.PostAsJsonAsync("/api/guild/create", new { alice.ProtocolVersion,alice.UserId,alice.SessionEpoch,alice.AuthSessionId,alice.ConsumerEpoch,alice.ConsumerClaimId,alice.GatewayInstanceId,alice.RoutingOwnerFencingToken,OperationId="00000000-0000-0000-0000-000000000112",Name="Guild" }, deadline.Token); Assert.Equal(HttpStatusCode.OK,create.StatusCode); using JsonDocument created=JsonDocument.Parse(await create.Content.ReadAsStringAsync(deadline.Token));string guildId=created.RootElement.GetProperty("GuildId").GetString()!;
                using var own=await client.PostAsJsonAsync("/api/guild/own-snapshot",alice,deadline.Token);Assert.Equal(HttpStatusCode.OK,own.StatusCode);
                using var bobSession=await client.PostAsJsonAsync("/api/progress/normal/session",new {ProtocolVersion=2,UserId="bob",SessionId="",AuthSessionId="00000000-0000-0000-0000-000000000113",ConsumerClaimId="00000000-0000-0000-0000-000000000114",GatewayInstanceId="http-gateway-b",RoutingOwnerFencingToken=2L},deadline.Token);using JsonDocument bobDoc=JsonDocument.Parse(await bobSession.Content.ReadAsStringAsync(deadline.Token));long bobEpoch=bobDoc.RootElement.GetProperty("SessionEpoch").GetInt64();long bobConsumer=bobDoc.RootElement.GetProperty("ConsumerEpoch").GetInt64();var bob=new {ProtocolVersion=2,UserId="bob",SessionEpoch=bobEpoch,AuthSessionId="00000000-0000-0000-0000-000000000113",ConsumerEpoch=bobConsumer,ConsumerClaimId="00000000-0000-0000-0000-000000000114",GatewayInstanceId="http-gateway-b",RoutingOwnerFencingToken=2L};
                using var eligibility=await client.PostAsJsonAsync("/api/guild/invite-eligibility",new {alice.ProtocolVersion,alice.UserId,alice.SessionEpoch,alice.AuthSessionId,alice.ConsumerEpoch,alice.ConsumerClaimId,alice.GatewayInstanceId,alice.RoutingOwnerFencingToken,TargetUserId="bob"},deadline.Token);Assert.Equal(HttpStatusCode.OK,eligibility.StatusCode);
                using var accept=await client.PostAsJsonAsync("/api/guild/accept-invite",new {bob.ProtocolVersion,bob.UserId,bob.SessionEpoch,bob.AuthSessionId,bob.ConsumerEpoch,bob.ConsumerClaimId,bob.GatewayInstanceId,bob.RoutingOwnerFencingToken,OperationId="00000000-0000-0000-0000-000000000115",GuildId=guildId,FromUserId="http-user",InviteRevision=1L},deadline.Token);Assert.Equal(HttpStatusCode.OK,accept.StatusCode);
                using var kick=await client.PostAsJsonAsync("/api/guild/kick",new {alice.ProtocolVersion,alice.UserId,alice.SessionEpoch,alice.AuthSessionId,alice.ConsumerEpoch,alice.ConsumerClaimId,alice.GatewayInstanceId,alice.RoutingOwnerFencingToken,OperationId="00000000-0000-0000-0000-000000000116",TargetUserId="bob"},deadline.Token);Assert.Equal(HttpStatusCode.OK,kick.StatusCode);
                using var leave=await client.PostAsJsonAsync("/api/guild/leave",new {alice.ProtocolVersion,alice.UserId,alice.SessionEpoch,alice.AuthSessionId,alice.ConsumerEpoch,alice.ConsumerClaimId,alice.GatewayInstanceId,alice.RoutingOwnerFencingToken,OperationId="00000000-0000-0000-0000-000000000117"},deadline.Token);Assert.Equal(HttpStatusCode.OK,leave.StatusCode);
                using var superseded=await client.PostAsJsonAsync("/api/guild/create",new {alice.ProtocolVersion,alice.UserId,alice.SessionEpoch,alice.AuthSessionId,alice.ConsumerEpoch,ConsumerClaimId="00000000-0000-0000-0000-000000000118",alice.GatewayInstanceId,alice.RoutingOwnerFencingToken,OperationId="00000000-0000-0000-0000-000000000119",Name="Guild"},deadline.Token);using JsonDocument supersededJson=JsonDocument.Parse(await superseded.Content.ReadAsStringAsync(deadline.Token));Assert.Equal("ConsumerSuperseded",supersededJson.RootElement.GetProperty("Outcome").GetString());
                using var oversized=new HttpRequestMessage(HttpMethod.Post,"/api/guild/create"){Content=new StringContent("{"+new string('x',5000)+"}",System.Text.Encoding.UTF8,"application/json")};using HttpResponseMessage tooLarge=await client.SendAsync(oversized,deadline.Token);Assert.Equal(HttpStatusCode.RequestEntityTooLarge,tooLarge.StatusCode);
            }
            string[] recoveryRoutes =
            [
                "/api/progress/lifecycle-recovery/claims/create",
                "/api/progress/lifecycle-recovery/claims/checkpoint",
                "/api/progress/lifecycle-recovery/claims/takeover",
                "/api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover",
                "/api/progress/lifecycle-recovery/claims/complete",
                "/api/progress/lifecycle-recovery/completions/query",
                "/api/progress/lifecycle-recovery/lifecycle/inspect",
                "/api/progress/lifecycle-recovery/lifecycle/advance-close",
                "/api/progress/lifecycle-recovery/lifecycle/advance-switch",
                "/api/progress/lifecycle-recovery/lifecycle/prepared-cancel",
                "/api/progress/lifecycle-recovery/recovered-events/lease",
                "/api/progress/lifecycle-recovery/recovered-events/submit",
                "/api/progress/lifecycle-recovery/recovered-gather/lease",
                "/api/progress/lifecycle-recovery/recovered-gather/query",
            ];
            foreach (string route in recoveryRoutes)
            {
                using HttpResponseMessage response = await client.PostAsJsonAsync(route, new { }, deadline.Token);
                Assert.Equal(canonical ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
                if (canonical)
                {
                    using JsonDocument recoveryPayload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                    Assert.Equal("InvalidInput", recoveryPayload.RootElement.GetProperty("Outcome").GetString());
                }
            }
            const string currentConsumerRoute = "/api/progress/lifecycle-recovery/claims/current-consumer";
            using (HttpResponseMessage emptyCurrentConsumer = await client.PostAsJsonAsync(currentConsumerRoute, new { }, deadline.Token))
                Assert.Equal(canonical ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound, emptyCurrentConsumer.StatusCode);
            if (canonical)
            {
                using var obsoleteGatherBody = new HttpRequestMessage(HttpMethod.Post,
                    "/api/progress/lifecycle-recovery/recovered-gather/query")
                {
                    Content = new StringContent("{\"Command\":{}}", Encoding.UTF8, "application/json"),
                };
                using HttpResponseMessage obsoleteGatherResponse = await client.SendAsync(obsoleteGatherBody, deadline.Token);
                Assert.Equal(HttpStatusCode.BadRequest, obsoleteGatherResponse.StatusCode);
                using var noSecret = new HttpClient { BaseAddress = client.BaseAddress };
                using HttpResponseMessage unauthorizedRecovery = await noSecret.PostAsJsonAsync(recoveryRoutes[0], new { }, deadline.Token);
                Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedRecovery.StatusCode);
                byte[] maximumRecord = LifecycleRecoveryClaimPostgresTests.MaximumAuthorityRecordBytes();
                Assert.True(ZoneLifecycleAuthorityCodec.TryDecode(maximumRecord, out ZoneLifecycleAuthorityRecord maximumAuthority));
                LifecycleRecoveryCurrentConsumerLookupRequest currentConsumerLookup = new()
                {
                    UserId = maximumAuthority.OriginalC2.UserId,
                    RecoveryId = maximumAuthority.Correlations.RecoveryId,
                    OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(maximumAuthority.OriginalC2),
                    AuthorityRecord = maximumRecord,
                    CurrentRecoveryAuthority = new()
                    {
                        GatewayInstanceId = "recovery-http-gateway", RoutingOwnerFencingToken = long.MaxValue,
                        ZoneRegistrationValidated = true, RecoveryLeaseValidated = true, RedisOwnershipValidated = true,
                    },
                };
                string exactCurrentConsumerJson = JsonSerializer.Serialize(currentConsumerLookup);
                using var currentConsumerMessage = new HttpRequestMessage(HttpMethod.Post, currentConsumerRoute)
                { Content = new StringContent(exactCurrentConsumerJson, Encoding.UTF8, "application/json") };
                using (HttpResponseMessage currentConsumerResponse = await client.SendAsync(currentConsumerMessage, deadline.Token))
                {
                    Assert.Equal(HttpStatusCode.OK, currentConsumerResponse.StatusCode);
                    LifecycleRecoveryCurrentConsumerLookupResponse currentPayload =
                        (await currentConsumerResponse.Content.ReadFromJsonAsync<LifecycleRecoveryCurrentConsumerLookupResponse>(deadline.Token))!;
                    Assert.Equal("LineageMismatch", currentPayload.Outcome);
                }
                foreach (string invalidCurrentConsumerJson in new[]
                {
                    exactCurrentConsumerJson.TrimEnd('}') + ",\"Extra\":true}",
                    exactCurrentConsumerJson.Replace("\"ProtocolVersion\":2", "\"ProtocolVersion\":2,\"ProtocolVersion\":2"),
                    exactCurrentConsumerJson.Replace("\"GatewayInstanceId\":\"recovery-http-gateway\"",
                        "\"GatewayInstanceId\":\"recovery-http-gateway\",\"GatewayInstanceId\":\"recovery-http-gateway\""),
                })
                {
                    using var invalidMessage = new HttpRequestMessage(HttpMethod.Post, currentConsumerRoute)
                    { Content = new StringContent(invalidCurrentConsumerJson, Encoding.UTF8, "application/json") };
                    using HttpResponseMessage invalidResponse = await client.SendAsync(invalidMessage, deadline.Token);
                    Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
                }
                LifecycleRecoveryCheckpointRequest maximumCheckpoint = new()
                {
                    ExpectedClaim = new()
                    {
                        UserId = "x" + new string('\u0001', 127), RecoveryId = new Guid(31, 0, 0, new byte[8]).ToString("D"),
                        OriginalAuthorityKey = new string('\u0001', 256), OriginalAuthoritySha256 = new string('a', 64),
                        GatewayInstanceId = "x" + new string('\u0001', 127), RoutingOwnerFencingToken = long.MaxValue,
                        RecoveryEpoch = long.MaxValue, ClaimVersion = long.MaxValue, SidecarGeneration = long.MaxValue,
                        SidecarSha256 = new string('b', 64), MainPhase = "ReceiptReady", PermitPhase = "Released",
                        RecoveryRole = "Main", OperationIntent = "Switch", RecoveryAction = "None",
                        CorrelationId = new Guid(80, 0, 0, new byte[8]).ToString("D"), Authority = new string('A', 43),
                    },
                    OldAuthorityRecord = maximumRecord,
                    NewAuthorityRecord = maximumRecord,
                    CurrentRecoveryAuthority = new()
                    {
                        GatewayInstanceId = "x" + new string('\u0001', 127), RoutingOwnerFencingToken = long.MaxValue,
                        ZoneRegistrationValidated = true, RecoveryLeaseValidated = true, RedisOwnershipValidated = true,
                    },
                };
                byte[] maximumEnvelope = JsonSerializer.SerializeToUtf8Bytes(maximumCheckpoint);
                Assert.True(maximumEnvelope.Length > ProgressOptions.MaxRequestBytes);
                Assert.True(maximumEnvelope.Length <= ProgressOptions.MaxLifecycleRecoveryRequestBytes,
                    $"maximum lifecycle envelope {maximumEnvelope.Length} exceeds {ProgressOptions.MaxLifecycleRecoveryRequestBytes}");
                using var boundedRecovery = new HttpRequestMessage(HttpMethod.Post, recoveryRoutes[1])
                { Content = new ByteArrayContent(maximumEnvelope) };
                boundedRecovery.Content.Headers.ContentType = new("application/json");
                using HttpResponseMessage boundedRecoveryResponse = await client.SendAsync(boundedRecovery, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, boundedRecoveryResponse.StatusCode);
                LifecycleRecoveryEventLeaseIssueRequest maximumEvent = new()
                {
                    ExpectedClaim = maximumCheckpoint.ExpectedClaim,
                    CurrentAuthorityRecord = maximumRecord,
                    CurrentRecoveryAuthority = maximumCheckpoint.CurrentRecoveryAuthority,
                    SavedEventBytes = new byte[ZoneProgressEventSavedBytesCodec.MaxSavedBytes],
                };
                byte[] maximumEventEnvelope = JsonSerializer.SerializeToUtf8Bytes(maximumEvent);
                Assert.True(maximumEventEnvelope.Length > ProgressOptions.MaxRequestBytes);
                Assert.True(maximumEventEnvelope.Length <= ProgressOptions.MaxLifecycleRecoveryRequestBytes,
                    $"maximum recovered event envelope {maximumEventEnvelope.Length} exceeds {ProgressOptions.MaxLifecycleRecoveryRequestBytes}");
                using var boundedEvent = new HttpRequestMessage(HttpMethod.Post, "/api/progress/lifecycle-recovery/recovered-events/lease")
                { Content = new ByteArrayContent(maximumEventEnvelope) };
                boundedEvent.Content.Headers.ContentType = new("application/json");
                using HttpResponseMessage boundedEventResponse = await client.SendAsync(boundedEvent, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, boundedEventResponse.StatusCode);
                string worst = "x" + new string('\u0001', 127);
                const string maximumId = "ffffffff-ffff-ffff-ffff-ffffffffffff";
                LifecycleRecoveryTransportEvidence maximumTransport = new()
                {
                    GatewayInstanceId=worst,RoutingOwnerFencingToken=long.MaxValue,ZoneRegistrationReference=maximumId,
                    ZoneConnectionAttempt=long.MaxValue,ZoneId=worst,ZoneName=worst,ZoneGeneration=long.MaxValue,
                    GatewayHostGeneration=long.MaxValue,RecoveryLeaseHolderId=new string('f',32),
                    RecoveryLeaseRequestId=new string('e',32),RecoveryLeaseZoneId=worst,
                    RecoveryLeaseRuntimeGeneration=long.MaxValue-1,RecoveryLeaseUserId=worst,
                    RecoveryLeaseSessionEpoch=long.MaxValue,RecoveryLeasePlacementId=maximumId,
                    RecoveryLeaseMode="Recovery",RecoveryLeaseFencingToken=long.MaxValue,
                    RecoveryLeaseExpiresUnixMilliseconds=long.MaxValue,CurrentPeerValidated=true,
                    CurrentZoneRegistrationValidated=true,CurrentRecoveryLeaseValidated=true,
                };
                LifecycleRecoveryEventSubmitRequest maximumEventSubmit = new()
                {
                    ExpectedClaim=maximumCheckpoint.ExpectedClaim,CurrentAuthorityRecord=maximumRecord,
                    CurrentRecoveryAuthority=maximumCheckpoint.CurrentRecoveryAuthority,CurrentTransport=maximumTransport,
                    SavedEventBytes=new byte[ZoneProgressEventSavedBytesCodec.MaxSavedBytes],
                    Lease=new()
                    {
                        UserId=worst,RecoveryId=maximumId,OriginalAuthoritySha256=new string('f',64),
                        ClaimVersion=long.MaxValue,SidecarGeneration=long.MaxValue,SidecarSha256=new string('f',64),
                        OriginalPlacementId=maximumId,OriginalZoneId=worst,OriginalZoneName=worst,
                        OriginalZoneGeneration=long.MaxValue,OriginalSessionEpoch=long.MaxValue,
                        MinimumEventSequence=long.MaxValue-1,MaximumEventSequence=long.MaxValue,EventId=maximumId,
                        EventSequence=long.MaxValue,EventKind="ZoneVisited",TransferId=maximumId,
                        SavedBytesSha256=new string('f',64),CurrentTransport=maximumTransport,Authority=new string('A',43),
                    },
                };
                byte[] maximumSubmitEnvelope = JsonSerializer.SerializeToUtf8Bytes(maximumEventSubmit);
                Assert.True(maximumSubmitEnvelope.Length <= ProgressOptions.MaxLifecycleRecoveryRequestBytes,
                    $"maximum recovered event submit envelope {maximumSubmitEnvelope.Length} exceeds {ProgressOptions.MaxLifecycleRecoveryRequestBytes}");
                using var boundedSubmit = new HttpRequestMessage(HttpMethod.Post, "/api/progress/lifecycle-recovery/recovered-events/submit")
                { Content = new ByteArrayContent(maximumSubmitEnvelope) };
                boundedSubmit.Content.Headers.ContentType = new("application/json");
                using HttpResponseMessage boundedSubmitResponse = await client.SendAsync(boundedSubmit, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, boundedSubmitResponse.StatusCode);
                string oversizedRecoveryBody = "{\"Pad\":\"" + new string('r', ProgressOptions.MaxLifecycleRecoveryRequestBytes) + "\"}";
                using var oversizedRecovery = new HttpRequestMessage(HttpMethod.Post, recoveryRoutes[0])
                { Content = new StringContent(oversizedRecoveryBody, Encoding.UTF8, "application/json") };
                using HttpResponseMessage oversizedRecoveryResponse = await client.SendAsync(oversizedRecovery, deadline.Token);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedRecoveryResponse.StatusCode);
            }
            using var serverEvent = await client.PostAsJsonAsync("/api/progress/events", new { }, deadline.Token);
            if (canonical) Assert.NotEqual(HttpStatusCode.NotFound, serverEvent.StatusCode);
            else Assert.Equal(HttpStatusCode.NotFound, serverEvent.StatusCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
}
