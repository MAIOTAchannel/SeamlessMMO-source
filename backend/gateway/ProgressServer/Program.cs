using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Prometheus;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using GatewayServer;

if (args.Contains("--migrate-item-audit", StringComparer.Ordinal))
{
    if (args.Length != 3 || args[0] != "--migrate-item-audit" || args[1] != "--expected-database")
    { Console.Error.WriteLine("ItemAcquisitionAuditMigrationRejected"); return 78; }
    try
    {
        string migrationConnection = Environment.GetEnvironmentVariable("PROGRESS_POSTGRES_CONNECTION_STRING")
            ?? throw new InvalidOperationException("ItemAuditMigrationConfigurationRequired");
        await ItemAcquisitionAudit.MigrateAsync(migrationConnection, args[2], CancellationToken.None);
        Console.WriteLine("ItemAcquisitionAuditSchemaReady");
        return 0;
    }
    catch { Console.Error.WriteLine("ItemAcquisitionAuditMigrationRejected"); return 78; }
}

if (!ProgressRuntimeSettings.TryParse(Environment.GetEnvironmentVariable("PROGRESS_RUNTIME_MODE"),
        Environment.GetEnvironmentVariable("PROGRESS_ISOLATED_REWARD_PROOF_MODE"), out ProgressRuntimeMode runtimeMode, out bool isolatedRewardProofMode))
{
    Console.Error.WriteLine("ProgressRuntimeModeInvalid");
    return 78;
}
WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(static options => options.Limits.MaxRequestBodySize = ProgressOptions.MaxTransportRequestBytes);
using var progressTrafficMetrics = new ProgressTrafficMetrics();
string? connectionString = Environment.GetEnvironmentVariable("PROGRESS_POSTGRES_CONNECTION_STRING");
string? secret = Environment.GetEnvironmentVariable("PROGRESS_SERVICE_SECRET");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("PROGRESS_POSTGRES_CONNECTION_STRING is required.");
}
if (string.IsNullOrWhiteSpace(secret))
{
    throw new InvalidOperationException("PROGRESS_SERVICE_SECRET is required.");
}

builder.Services.ConfigureHttpJsonOptions(static options => options.SerializerOptions.PropertyNamingPolicy = null);
ItemAcquisitionAudit itemAudit = new();
builder.Services.AddSingleton(new ProgressDatabase(connectionString, runtimeMode));
builder.Services.AddSingleton<UserCommandDispatcher>(static _ =>
    new UserCommandDispatcher(TimeProvider.System, UserCommandDispatcher.UserCommandDispatcherOptions.FromEnvironment()));
builder.Services.AddSingleton<ProgressInvalidationService>();
builder.Services.AddSingleton<ZonePlacementService>(static services => new ZonePlacementService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>()));
builder.Services.AddSingleton<GuildProgressService>(static services => new GuildProgressService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>()));
builder.Services.AddSingleton<FriendProgressService>(static services => new FriendProgressService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>()));
RewardCatalog rewardCatalog = RewardCatalog.Load(
    Environment.GetEnvironmentVariable("PROGRESS_REWARD_CATALOG_PATH") ??
    Path.Combine(AppContext.BaseDirectory, RewardCatalog.DefaultFileName));
string catalogPath = Environment.GetEnvironmentVariable("PROGRESS_ITEM_CATALOG_PATH") ?? Path.Combine(AppContext.BaseDirectory, ItemCatalog.DefaultFileName);
ItemCatalog itemCatalog = ProgressItemCatalog.Load(catalogPath);
string questCatalogPath = Environment.GetEnvironmentVariable("PROGRESS_QUEST_CATALOG_PATH") ?? Path.Combine(AppContext.BaseDirectory, QuestCatalog.DefaultFileName);
if (!QuestCatalog.TryLoad(questCatalogPath, out QuestCatalog questCatalog, out string questCatalogError))
    throw new InvalidOperationException($"Quest catalog cannot be loaded: {questCatalogError}");
string skillCatalogPath = Environment.GetEnvironmentVariable("PROGRESS_SKILL_CATALOG_PATH") ?? Path.Combine(AppContext.BaseDirectory, SkillCatalog.DefaultFileName);
if (!SkillCatalog.TryLoad(skillCatalogPath, out SkillCatalog skillCatalog, out string skillCatalogError))
    throw new InvalidOperationException($"Skill catalog cannot be loaded: {skillCatalogError}");
foreach (KillRewardDefinition reward in rewardCatalog.Definitions)
    if (reward.HasDrop && (!itemCatalog.TryGet(reward.DropItemId, out ItemDefinition item) || item.DefinitionVersion != reward.DropDefinitionVersion || item.MaxStack != reward.DropMaxStack))
        throw new InvalidOperationException($"Reward catalog definition does not match items.json: {reward.EnemyId}");
builder.Services.AddSingleton(rewardCatalog);
builder.Services.AddSingleton(itemCatalog);
builder.Services.AddSingleton<QuestCatalog>(questCatalog);
builder.Services.AddSingleton(skillCatalog);
builder.Services.AddSingleton<TradeService>(static services => new TradeService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>(), services.GetRequiredService<ItemCatalog>(), services.GetRequiredService<SkillCatalog>()));
builder.Services.AddSingleton<KillRewardService>(services => new KillRewardService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>(),
    services.GetRequiredService<RewardCatalog>(), services.GetRequiredService<ItemCatalog>(), isolatedRewardProofMode));
builder.Services.AddSingleton<ServerEventService>(services => new ServerEventService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>(),
    services.GetRequiredService<RewardCatalog>(), services.GetRequiredService<ItemCatalog>(),
    services.GetRequiredService<QuestCatalog>(), services.GetRequiredService<SkillCatalog>(), itemAudit));
builder.Services.AddSingleton<NormalProgressService>(services => new NormalProgressService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>(),
    services.GetRequiredService<ItemCatalog>(), services.GetRequiredService<QuestCatalog>(), services.GetRequiredService<SkillCatalog>(),
    itemAudit));
builder.Services.AddSingleton<LifecycleRecoveryClaimService>(services => new LifecycleRecoveryClaimService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>(), secret));
builder.Services.AddSingleton<LifecycleRecoveryAdvanceService>(static services => new LifecycleRecoveryAdvanceService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>(),
    services.GetRequiredService<LifecycleRecoveryClaimService>()));
builder.Services.AddSingleton<LifecycleRecoveryRecoveredService>(services => new LifecycleRecoveryRecoveredService(
    services.GetRequiredService<ProgressDatabase>(), services.GetRequiredService<UserCommandDispatcher>(),
    services.GetRequiredService<LifecycleRecoveryClaimService>(), services.GetRequiredService<ServerEventService>(),
    services.GetRequiredService<NormalProgressService>()));
WebApplication app = builder.Build();
ProgressDatabase database = app.Services.GetRequiredService<ProgressDatabase>();
string metricsHost = Environment.GetEnvironmentVariable("PROGRESS_METRICS_HOST") ?? "127.0.0.1";
int metricsPort = ReadMetricsPort();
using var metricsServer = new KestrelMetricServer(hostname: metricsHost, port: metricsPort);
metricsServer.Start();
Console.WriteLine($"Progress metrics on TCP {metricsHost}:{metricsPort} (/metrics)");
try
{
    if (runtimeMode == ProgressRuntimeMode.Canonical)
        await database.InitializeCanonicalAsync(itemCatalog, app.Lifetime.ApplicationStopping);
    else
    {
        await database.InitializeAsync(app.Lifetime.ApplicationStopping);
        if (!await CatalogStateValidation.CheckAsync(database, itemCatalog, app.Lifetime.ApplicationStopping))
            throw new InvalidOperationException("Proof catalog validation failed.");
    }
}
catch (Exception exception) when (exception is Npgsql.NpgsqlException or InvalidOperationException or InvalidCastException)
{
    Console.Error.WriteLine("ProgressStartupUnavailable");
    return 78;
}

app.Use(async (context, next) =>
{
    bool isRecovery = context.Request.Path.StartsWithSegments("/api/progress/lifecycle-recovery", StringComparison.Ordinal);
    long requestLimit = isRecovery ? ProgressOptions.MaxLifecycleRecoveryRequestBytes : ProgressOptions.MaxRequestBytes;
    IHttpMaxRequestBodySizeFeature? size = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (size is { IsReadOnly: false }) size.MaxRequestBodySize = requestLimit;
    if (context.Request.ContentLength is long contentLength && contentLength > requestLimit)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.Headers.Connection = "close";
        return;
    }
    await next();
});
app.Use(async (context, next) =>
{
    if (!context.Request.Headers.TryGetValue("X-Progress-Secret", out var supplied) ||
        !string.Equals(supplied.ToString(), secret, StringComparison.Ordinal))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }
    await next();
});

app.MapGet("/health", (ProgressDatabase progressDatabase, CancellationToken cancellationToken) =>
    ProgressReadiness.CheckAsync(progressDatabase, cancellationToken));
app.MapPost("/api/progress/session", async (SessionRegistrationRequest request, TradeService service, CancellationToken cancellationToken) =>
{
    if (!InputRules.IsUserId(request.UserId) || !InputRules.IsSessionId(request.SessionId))
        return Results.BadRequest(new TradeResponse { Outcome = "InvalidInput", Message = "Invalid session registration." });
    return Results.Ok(await service.RegisterSessionAsync(request, cancellationToken));
});
app.MapPost("/api/progress/command", async (HttpRequest httpRequest, ProgressCommandRequest request, TradeService service, CancellationToken cancellationToken) =>
{
    if (httpRequest.ContentLength is > ProgressOptions.MaxRequestBytes || !InputRules.IsUserId(request.UserId) || request.Command is null)
        return Results.BadRequest(new TradeResponse { Outcome = "InvalidInput", Message = "Invalid command envelope." });
    TradeResponse response = await service.ExecuteAsync(request, cancellationToken);
    return Results.Ok(response);
});
app.MapPost("/api/progress/rewards/kill", async (HttpRequest httpRequest, KillRewardRequest request, KillRewardService service, CancellationToken cancellationToken) =>
{
    if (httpRequest.ContentLength is > ProgressOptions.MaxRequestBytes || !InputRules.IsKillReward(request))
        return Results.BadRequest(new KillRewardResponse { Outcome = "InvalidInput", EventId = request?.EventId ?? string.Empty, Message = "Invalid kill reward request." });
    return Results.Ok(await service.ExecuteAsync(request, cancellationToken));
});
app.MapPost("/api/progress/normal/session", async (NormalSessionRequest request, NormalProgressService service, CancellationToken cancellationToken) =>
    Results.Ok(await service.RegisterSessionAsync(request, cancellationToken)));
if (runtimeMode == ProgressRuntimeMode.Canonical)
app.MapPost("/api/progress/events", async (HttpRequest httpRequest, ProgressServerEventEnvelope request, ServerEventService service, CancellationToken cancellationToken) =>
{
    // X-Progress-Secret above authenticates the Gateway. This assertion must come from its Zone registry.
    string assertedZoneId = httpRequest.Headers["X-Progress-Zone-Id"].ToString();
    return Results.Ok(await service.ExecuteAsync(request, assertedZoneId, cancellationToken));
});
app.MapPost("/api/progress/normal/query", async (PlayerQueryRequest request, NormalProgressService service, CancellationToken cancellationToken) =>
    Results.Ok(await service.QueryAsync(request, cancellationToken)));
app.MapPost("/api/progress/normal/command", async (HttpRequest request, NormalProgressCommandEnvelope envelope, NormalProgressService service, CancellationToken cancellationToken) =>
    request.ContentLength is > ProgressOptions.MaxRequestBytes
        ? Results.BadRequest(new NormalProgressResponse { Outcome = "InvalidInput", Message = "Command body exceeds the limit." })
        : Results.Ok(await service.ExecuteAsync(envelope, cancellationToken)));
app.MapPost("/api/progress/normal/recorded-command", async (HttpRequest request, NormalProgressRecordedQueryRequest query, NormalProgressService service, CancellationToken cancellationToken) =>
    request.ContentLength is > ProgressOptions.MaxRequestBytes
        ? Results.BadRequest(new NormalProgressRecordedQueryResponse { Outcome = "InvalidInput", Message = "Command body exceeds the limit." })
        : Results.Ok(await service.ReplayRecordedAsync(query, cancellationToken)));
app.MapPost("/api/progress/normal/recovered-gather", async (HttpRequest request, NormalProgressRecoveredGatherQueryRequest query, NormalProgressService service, CancellationToken cancellationToken) =>
    request.ContentLength is > ProgressOptions.MaxRequestBytes
        ? Results.BadRequest(new NormalProgressRecordedQueryResponse { Outcome = "InvalidInput", Message = "Recovered Gather query exceeds the limit." })
        : Results.Ok(await service.ReplayRecoveredGatherAsync(query, cancellationToken)));
app.MapPost("/api/progress/invalidations/read", async (ProgressInvalidationRequest request, ProgressInvalidationService service, CancellationToken ct) =>
    Results.Ok(await service.ReadAsync(request, ct)));
app.MapPost("/api/progress/invalidations/ack", async (ProgressInvalidationRequest request, ProgressInvalidationService service, CancellationToken ct) =>
    Results.Ok(await service.AckAsync(request, ct)));
if (runtimeMode == ProgressRuntimeMode.Canonical)
{
app.MapPost("/api/progress/lifecycle-recovery/claims/create", async (LifecycleRecoveryCreateClaimRequest request, LifecycleRecoveryClaimService service, CancellationToken ct) =>
    Results.Ok(await service.CreateAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/claims/current-consumer", async (HttpRequest http, LifecycleRecoveryClaimService service, CancellationToken ct) =>
{
    LifecycleRecoveryCurrentConsumerLookupRequest? request = await ReadCurrentConsumerLookupAsync(http, ct);
    return request is null
        ? Results.BadRequest(new LifecycleRecoveryCurrentConsumerLookupResponse { Outcome = "InvalidInput" })
        : Results.Ok(await service.LookupCurrentConsumerAsync(request, ct));
});
app.MapPost("/api/progress/lifecycle-recovery/claims/checkpoint", async (LifecycleRecoveryCheckpointRequest request, LifecycleRecoveryClaimService service, CancellationToken ct) =>
    Results.Ok(await service.CheckpointAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/claims/takeover", async (LifecycleRecoveryTakeoverRequest request, LifecycleRecoveryClaimService service, CancellationToken ct) =>
    Results.Ok(await service.TakeoverAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/claims/terminal-cleanup-takeover", async (LifecycleRecoveryTerminalTakeoverRequest request, LifecycleRecoveryClaimService service, CancellationToken ct) =>
    Results.Ok(await service.TerminalCleanupTakeoverAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/claims/complete", async (LifecycleRecoveryCompleteRequest request, LifecycleRecoveryClaimService service, CancellationToken ct) =>
    Results.Ok(await service.CompleteAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/completions/query", async (LifecycleRecoveryCompletionQueryRequest request, LifecycleRecoveryClaimService service, CancellationToken ct) =>
    Results.Ok(await service.ReadCompletionAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/lifecycle/inspect", async (LifecycleRecoveryInspectRequest request, LifecycleRecoveryAdvanceService service, CancellationToken ct) =>
    Results.Ok(await service.InspectAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/lifecycle/advance-close", async (LifecycleRecoveryAdvanceCloseRequest request, LifecycleRecoveryAdvanceService service, CancellationToken ct) =>
    Results.Ok(await service.AdvanceCloseAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/lifecycle/advance-switch", async (LifecycleRecoveryAdvanceSwitchRequest request, LifecycleRecoveryAdvanceService service, CancellationToken ct) =>
    Results.Ok(await service.AdvanceSwitchAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/lifecycle/prepared-cancel", async (LifecycleRecoveryPreparedCancelRequest request, LifecycleRecoveryAdvanceService service, CancellationToken ct) =>
    Results.Ok(await service.PreparedCancelAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/recovered-events/lease", async (LifecycleRecoveryEventLeaseIssueRequest request, LifecycleRecoveryRecoveredService service, CancellationToken ct) =>
    Results.Ok(await service.IssueEventLeaseAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/recovered-events/submit", async (LifecycleRecoveryEventSubmitRequest request, LifecycleRecoveryRecoveredService service, CancellationToken ct) =>
    Results.Ok(await service.SubmitEventAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/recovered-gather/lease", async (LifecycleRecoveryGatherLeaseIssueRequest request, LifecycleRecoveryRecoveredService service, CancellationToken ct) =>
    Results.Ok(await service.IssueGatherLeaseAsync(request, ct)));
app.MapPost("/api/progress/lifecycle-recovery/recovered-gather/query", async (NormalProgressLifecycleRecoveredGatherQuery request, LifecycleRecoveryRecoveredService service, CancellationToken ct) =>
    Results.Ok(await service.QueryGatherAsync(request, ct)));
app.MapPost("/api/progress/placements/prepare", async (HttpRequest http, ZonePlacementRequest request, ZonePlacementService service, CancellationToken ct) =>
    await PlacementResult(http, request.ZoneId, request.PlacementId, null, () => service.PrepareAsync(request, ct)));
app.MapPost("/api/progress/placements/activate", async (HttpRequest http, ZonePlacementRequest request, ZonePlacementService service, CancellationToken ct) =>
    await PlacementResult(http, request.ZoneId, request.PlacementId, null, () => service.ActivateAsync(request, ct)));
app.MapPost("/api/progress/placements/close", async (HttpRequest http, ZonePlacementCloseRequest request, ZonePlacementService service, CancellationToken ct) =>
    request?.Placement is null
        ? Results.Ok(new ZonePlacementResponse { Outcome = "InvalidInput" })
        : await PlacementResult(http, request.Placement.ZoneId, request.Placement.PlacementId, null, () => service.CloseAsync(request.Placement, request.FinalSequence, ct)));
app.MapPost("/api/progress/placements/switch", async (HttpRequest http, ZonePlacementSwitchRequest request, ZonePlacementService service, CancellationToken ct) =>
    request?.Source is null || request.Destination is null
        ? Results.Ok(new ZonePlacementResponse { Outcome = "InvalidInput" })
        : await PlacementResult(http, request.Source.ZoneId, request.Destination.PlacementId, request.Destination.ZoneId, () => service.SwitchAsync(request, ct)));
app.MapPost("/api/progress/placements/prepared/cancel", async (HttpRequest http, PreparedPlacementCancelRequest request, ZonePlacementService service, CancellationToken ct) =>
    await PlacementResult(http, request.ZoneId, request.PlacementId, null, () => service.CancelPreparedAsync(request, ct)));
app.MapPost("/api/progress/placements/orphan/close", async (HttpRequest http, OrphanPlacementCloseRequest request, ZonePlacementService service, CancellationToken ct) =>
    await PlacementResult(http, request.ZoneId, request.PlacementId, null, () => service.OrphanCloseAsync(request, ct)));
app.MapGet("/health/guild", (GuildProgressService service, CancellationToken ct) => GuildHealthAsync(service, ct));
app.MapPost("/api/guild/create", async (HttpRequest http, GuildCommandRequest request, GuildProgressService service, CancellationToken ct) =>
    await GuildCommandResultAsync(http, request, "Create", service, ct));
app.MapPost("/api/guild/accept-invite", async (HttpRequest http, GuildCommandRequest request, GuildProgressService service, CancellationToken ct) =>
    await GuildCommandResultAsync(http, request, "AcceptInvite", service, ct));
app.MapPost("/api/guild/leave", async (HttpRequest http, GuildCommandRequest request, GuildProgressService service, CancellationToken ct) =>
    await GuildCommandResultAsync(http, request, "Leave", service, ct));
app.MapPost("/api/guild/kick", async (HttpRequest http, GuildCommandRequest request, GuildProgressService service, CancellationToken ct) =>
    await GuildCommandResultAsync(http, request, "Kick", service, ct));
app.MapPost("/api/guild/recorded-command", async (HttpRequest http, GuildCommandRequest request, GuildProgressService service, CancellationToken ct) =>
{
    if (http.ContentLength is > 4096) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    return GuildResult(await service.ReplayRecordedAsync(request, ct));
});
app.MapPost("/api/guild/own-snapshot", async (HttpRequest http, GuildReadRequest request, GuildProgressService service, CancellationToken ct) =>
    await GuildReadResultAsync(http, request, "OwnSnapshot", service, ct));
app.MapPost("/api/friends/command", async (FriendCommandRequest request, FriendProgressService service, CancellationToken ct) => FriendResult(await service.ExecuteAsync(request, ct)));
app.MapPost("/api/friends/read", async (FriendReadRequest request, FriendProgressService service, CancellationToken ct) => FriendResult(await service.ReadAsync(request, ct)));
app.MapPost("/api/guild/invite-eligibility", async (HttpRequest http, GuildReadRequest request, GuildProgressService service, CancellationToken ct) =>
    await GuildReadResultAsync(http, request, "InviteEligibility", service, ct));
}
using var runtimeControl = Seamless.RuntimeOperations.PrivateRuntimeControl.StartFromEnvironment(app.Lifetime.StopApplication);
await app.RunAsync();
return 0;

static async Task<IResult> PlacementResult(HttpRequest http, string zoneId, string placementId, string? destinationZoneId, Func<Task<ZonePlacementResponse>> operation)
{
    if (http.ContentLength is > ProgressOptions.MaxRequestBytes)
        return Results.Ok(new ZonePlacementResponse { Outcome = "InvalidInput", PlacementId = placementId ?? string.Empty });
    string source = http.Headers["X-Progress-Zone-Id"].ToString();
    string destination = http.Headers["X-Progress-Destination-Zone-Id"].ToString();
    if (!string.Equals(source, zoneId, StringComparison.Ordinal) ||
        destinationZoneId is null && destination.Length != 0 ||
        destinationZoneId is not null && !string.Equals(destination, destinationZoneId, StringComparison.Ordinal))
        return Results.Ok(new ZonePlacementResponse { Outcome = "ZoneIdentityMismatch", PlacementId = placementId ?? string.Empty });
    return Results.Ok(await operation());
}

static async Task<LifecycleRecoveryCurrentConsumerLookupRequest?> ReadCurrentConsumerLookupAsync(HttpRequest http, CancellationToken ct)
{
    try
    {
        using JsonDocument document = await JsonDocument.ParseAsync(http.Body, cancellationToken: ct);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !HasExactProperties(root, "ProtocolVersion", "UserId", "RecoveryId", "OriginalAuthorityKey", "AuthorityRecord", "CurrentRecoveryAuthority") ||
            !root.TryGetProperty("CurrentRecoveryAuthority", out JsonElement current) || current.ValueKind != JsonValueKind.Object ||
            !HasExactProperties(current, "GatewayInstanceId", "RoutingOwnerFencingToken", "ZoneRegistrationValidated", "RecoveryLeaseValidated", "RedisOwnershipValidated"))
            return null;
        return JsonSerializer.Deserialize<LifecycleRecoveryCurrentConsumerLookupRequest>(root.GetRawText(),
            new JsonSerializerOptions { PropertyNamingPolicy = null, PropertyNameCaseInsensitive = false });
    }
    catch (JsonException) { return null; }
}

static bool HasExactProperties(JsonElement value, params string[] expected)
{
    var found = new HashSet<string>(StringComparer.Ordinal);
    int count = 0;
    foreach (JsonProperty property in value.EnumerateObject())
    {
        count++;
        if (!found.Add(property.Name) || !expected.Contains(property.Name, StringComparer.Ordinal)) return false;
    }
    return count == expected.Length;
}

static async Task<IResult> GuildCommandResultAsync(HttpRequest http, GuildCommandRequest request, string operation, GuildProgressService service, CancellationToken ct)
{
    if (http.ContentLength is > 4096) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    request.Operation = operation;
    GuildResponse response = await service.ExecuteAsync(request, ct);
    return GuildResult(response);
}
static async Task<IResult> GuildReadResultAsync(HttpRequest http, GuildReadRequest request, string readKind, GuildProgressService service, CancellationToken ct)
{
    if (http.ContentLength is > 4096) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    request.ReadKind = readKind;
    GuildResponse response = await service.ReadAsync(request, ct);
    return GuildResult(response);
}
static IResult GuildResult(GuildResponse response)
{
    if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(response).Length > 1024 * 1024) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    return response.Outcome == "Unavailable" ? Results.Json(response, statusCode:StatusCodes.Status503ServiceUnavailable) : Results.Ok(response);
}

static IResult FriendResult(FriendResponse response) => response.Outcome is "InvalidInput" or "Busy" ? Results.BadRequest(response) : Results.Ok(response);
static async Task<IResult> GuildHealthAsync(GuildProgressService service, CancellationToken ct)
    => await service.IsReadyAsync(ct)
        ? Results.Ok(new { Outcome = "Ready" })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

static int ReadMetricsPort()
{
    string? configured = Environment.GetEnvironmentVariable("PROGRESS_METRICS_PORT");
    if (string.IsNullOrWhiteSpace(configured)) return 9185;
    if (!int.TryParse(configured, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        throw new InvalidOperationException("PROGRESS_METRICS_PORT must be an integer from 1 through 65535.");
    return port;
}

public partial class Program;
