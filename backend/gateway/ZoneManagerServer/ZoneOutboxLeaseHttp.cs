using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal sealed class ZoneOutboxLeaseHttpOptions
{
    internal const int MaximumBodyBytes = 4096;
    internal ZoneOutboxLeaseHttpOptions(string activeSecret, string recoverySecret, string validatorSecret) { ActiveSecret = activeSecret; RecoverySecret = recoverySecret; ValidatorSecret = validatorSecret; }
    internal string ActiveSecret { get; } internal string RecoverySecret { get; } internal string ValidatorSecret { get; }
    internal static ZoneOutboxLeaseHttpOptions FromEnvironment()
    {
        string active = Environment.GetEnvironmentVariable("ZONE_OUTBOX_LEASE_ACTIVE_SECRET") ?? throw new InvalidOperationException("ZONE_OUTBOX_LEASE_ACTIVE_SECRET is required.");
        string recovery = Environment.GetEnvironmentVariable("ZONE_OUTBOX_LEASE_RECOVERY_SECRET") ?? throw new InvalidOperationException("ZONE_OUTBOX_LEASE_RECOVERY_SECRET is required.");
        string validator = Environment.GetEnvironmentVariable("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET") ?? throw new InvalidOperationException("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET is required.");
        if (active.Length is < 16 or > 512 || recovery.Length is < 16 or > 512 || validator.Length is < 16 or > 512 || FixedEquals(active, recovery) || FixedEquals(active, validator) || FixedEquals(recovery, validator)) throw new InvalidOperationException("Outbox lease credentials are invalid.");
        return new(active, recovery, validator);
    }
    internal bool Authorizes(HttpRequest request, ZoneOutboxLeaseMode mode)
    { return FixedEquals(request.Headers["X-Zone-Outbox-Lease-Credential"].ToString(), mode == ZoneOutboxLeaseMode.Active ? ActiveSecret : RecoverySecret); }
    internal bool AuthorizesValidator(HttpRequest request) => FixedEquals(request.Headers["X-Zone-Outbox-Lease-Validator-Credential"].ToString(), ValidatorSecret);
    private static bool FixedEquals(string left, string right) { byte[] a = Encoding.UTF8.GetBytes(left), b = Encoding.UTF8.GetBytes(right); return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b); }
}

internal sealed class ZoneOutboxLeaseRequest
{
    public string HolderId { get; set; } = ""; public string RequestId { get; set; } = ""; public string ZoneId { get; set; } = ""; public long RuntimeGeneration { get; set; }
    public string UserId { get; set; } = ""; public long SessionEpoch { get; set; } public string PlacementId { get; set; } = ""; public string Mode { get; set; } = ""; public long TtlMilliseconds { get; set; }
}
internal sealed class ZoneOutboxLeaseReply { public string Outcome { get; set; } = "Invalid"; public long FencingToken { get; set; } public long ExpiresUnixMilliseconds { get; set; } }
internal sealed class ZoneOutboxLeaseValidationRequest
{
    public string HolderId { get; set; } = ""; public string RequestId { get; set; } = ""; public string ZoneId { get; set; } = ""; public long RuntimeGeneration { get; set; }
    public string UserId { get; set; } = ""; public long SessionEpoch { get; set; } public string PlacementId { get; set; } = ""; public string Mode { get; set; } = ""; public string FencingToken { get; set; } = ""; public long ExpiresUnixMilliseconds { get; set; }
}
internal sealed class ZoneOutboxLeaseValidationReply { public string Outcome { get; set; } = "Invalid"; public string FencingToken { get; set; } = ""; public long ExpiresUnixMilliseconds { get; set; } }

internal static class ZoneOutboxLeaseHttp
{
    private static readonly JsonSerializerOptions ResponseJson = new() { PropertyNamingPolicy = null };
    internal static void Map(WebApplication app)
    {
        app.MapPost("/internal/zone-outbox-leases/acquire", async (HttpRequest request, IZoneOutboxLeaseStore store, ZoneOutboxLeaseHttpOptions options) =>
        {
            if (!TryRequest(request, out ZoneOutboxLeaseRequest? body, out ZoneOutboxLeaseIdentity? identity, out ZoneOutboxLeaseMode mode) || !options.Authorizes(request, mode)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            ZoneOutboxLeaseResult result = store.Acquire(body!.HolderId, body.RequestId, identity!, mode, TimeSpan.FromMilliseconds(body.TtlMilliseconds), out ZoneOutboxLease? lease);
            return Results.Json(new ZoneOutboxLeaseReply { Outcome = result.ToString(), FencingToken = lease?.FencingToken ?? 0, ExpiresUnixMilliseconds = lease is null ? 0 : new DateTimeOffset(lease.ExpiresUtc).ToUnixTimeMilliseconds() }, ResponseJson);
        });
        app.MapPost("/internal/zone-outbox-leases/renew", async (HttpRequest request, IZoneOutboxLeaseStore store, ZoneOutboxLeaseHttpOptions options) =>
        {
            if (!TryRequest(request, out ZoneOutboxLeaseRequest? body, out ZoneOutboxLeaseIdentity? identity, out ZoneOutboxLeaseMode mode) || !options.Authorizes(request, mode) || body!.TtlMilliseconds <= 0) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!TryToken(request, out long token)) return Results.BadRequest();
            bool ok = store.Renew(new(body.HolderId, body.RequestId, identity!, mode, token, DateTime.UnixEpoch), TimeSpan.FromMilliseconds(body.TtlMilliseconds), out ZoneOutboxLease? lease);
            return Results.Json(new ZoneOutboxLeaseReply { Outcome = ok ? "Renewed" : "Fenced", FencingToken = lease?.FencingToken ?? 0, ExpiresUnixMilliseconds = lease is null ? 0 : new DateTimeOffset(lease.ExpiresUtc).ToUnixTimeMilliseconds() }, ResponseJson);
        });
        app.MapPost("/internal/zone-outbox-leases/release", async (HttpRequest request, IZoneOutboxLeaseStore store, ZoneOutboxLeaseHttpOptions options) =>
        {
            if (!TryRequest(request, out ZoneOutboxLeaseRequest? body, out ZoneOutboxLeaseIdentity? identity, out ZoneOutboxLeaseMode mode) || !options.Authorizes(request, mode) || !TryToken(request, out long token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(new ZoneOutboxLeaseReply { Outcome = store.Release(new(body!.HolderId, body.RequestId, identity!, mode, token, DateTime.UnixEpoch)) ? "Released" : "Fenced" }, ResponseJson);
        });
        app.MapPost("/internal/zone-outbox-leases/validate", async (HttpRequest request, IZoneOutboxLeaseStore store, ZoneOutboxLeaseHttpOptions options) =>
        {
            if (!options.AuthorizesValidator(request) || !TryValidationRequest(request, out ZoneOutboxLease? lease)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            ZoneOutboxLeaseValidationResult result = store.Validate(lease!, out DateTime expiresUtc);
            return Results.Json(new ZoneOutboxLeaseValidationReply { Outcome = result.ToString(), FencingToken = result == ZoneOutboxLeaseValidationResult.Valid ? ZoneOutboxLeaseValidation.Number(lease!.FencingToken) : "", ExpiresUnixMilliseconds = result == ZoneOutboxLeaseValidationResult.Valid ? new DateTimeOffset(expiresUtc).ToUnixTimeMilliseconds() : 0 }, ResponseJson);
        });
        app.MapPost("/internal/zone-outbox-leases/check", async (HttpRequest request, IZoneOutboxLeaseStore store, ZoneOutboxLeaseHttpOptions options) =>
        {
            if (!TryValidationRequest(request, out ZoneOutboxLease? lease) || !options.Authorizes(request, lease!.Mode)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            ZoneOutboxLeaseValidationResult result = store.Validate(lease, out DateTime expiresUtc);
            return Results.Json(new ZoneOutboxLeaseValidationReply { Outcome = result.ToString(), FencingToken = result == ZoneOutboxLeaseValidationResult.Valid ? ZoneOutboxLeaseValidation.Number(lease.FencingToken) : "", ExpiresUnixMilliseconds = result == ZoneOutboxLeaseValidationResult.Valid ? new DateTimeOffset(expiresUtc).ToUnixTimeMilliseconds() : 0 }, ResponseJson);
        });
    }
    private static bool TryRequest(HttpRequest request, out ZoneOutboxLeaseRequest? body, out ZoneOutboxLeaseIdentity? identity, out ZoneOutboxLeaseMode mode)
    {
        body = null; identity = null; mode = default;
        if (request.ContentLength is null or <= 0 or > ZoneOutboxLeaseHttpOptions.MaximumBodyBytes) return false;
        try { JsonDocument document = JsonDocument.ParseAsync(request.Body).GetAwaiter().GetResult(); using (document) { if (!StrictObject(document.RootElement, ["HolderId", "RequestId", "ZoneId", "UserId", "PlacementId", "Mode"], ["RuntimeGeneration", "SessionEpoch", "TtlMilliseconds"])) return false; body = JsonSerializer.Deserialize<ZoneOutboxLeaseRequest>(document.RootElement.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = false }); } if (body is null || body.HolderId.Length != 32 || body.RequestId.Length != 32 || body.ZoneId.Length is 0 or > 128 || body.UserId.Length is 0 or > 128 || body.PlacementId.Length != 36 || body.TtlMilliseconds is <= 0 or > 3_600_000 || !Enum.TryParse(body.Mode, false, out mode) || !Enum.IsDefined(mode)) return false; identity = new(body.ZoneId, body.RuntimeGeneration, body.UserId, body.SessionEpoch, body.PlacementId); identity.Validate(); return true; } catch { return false; }
    }
    private static bool TryToken(HttpRequest request, out long token) => long.TryParse(request.Headers["X-Zone-Outbox-Fencing-Token"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out token) && token > 0;
    private static bool TryValidationRequest(HttpRequest request, out ZoneOutboxLease? lease)
    {
        lease = null;
        if (request.ContentLength is null or <= 0 or > ZoneOutboxLeaseHttpOptions.MaximumBodyBytes) return false;
        try
        {
            JsonDocument document = JsonDocument.ParseAsync(request.Body).GetAwaiter().GetResult(); ZoneOutboxLeaseValidationRequest? body;
            using (document) { if (!StrictObject(document.RootElement, ["HolderId", "RequestId", "ZoneId", "UserId", "PlacementId", "Mode", "FencingToken"], ["RuntimeGeneration", "SessionEpoch", "ExpiresUnixMilliseconds"])) return false; body = JsonSerializer.Deserialize<ZoneOutboxLeaseValidationRequest>(document.RootElement.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = false }); }
            if (body is null || body.HolderId.Length != 32 || body.RequestId.Length != 32 || body.ZoneId.Length is 0 or > 128 || body.UserId.Length is 0 or > 128 || body.PlacementId.Length != 36 || !Enum.TryParse(body.Mode, false, out ZoneOutboxLeaseMode mode) || !Enum.IsDefined(mode) || !long.TryParse(body.FencingToken, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long token) || token <= 0 || body.FencingToken != ZoneOutboxLeaseValidation.Number(token) || body.ExpiresUnixMilliseconds <= 0) return false;
            ZoneOutboxLeaseIdentity identity = new(body.ZoneId, body.RuntimeGeneration, body.UserId, body.SessionEpoch, body.PlacementId); identity.Validate(); lease = new(body.HolderId, body.RequestId, identity, mode, token, DateTimeOffset.FromUnixTimeMilliseconds(body.ExpiresUnixMilliseconds).UtcDateTime); return true;
        }
        catch { return false; }
    }
    private static bool StrictObject(JsonElement root, string[] strings, string[] numbers)
    {
        if (root.ValueKind != JsonValueKind.Object) return false; HashSet<string> names = new(StringComparer.Ordinal);
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!names.Add(property.Name)) return false; bool stringField = Array.IndexOf(strings, property.Name) >= 0; bool numberField = Array.IndexOf(numbers, property.Name) >= 0;
            if ((!stringField && !numberField) || property.Value.ValueKind != (stringField ? JsonValueKind.String : JsonValueKind.Number)) return false;
        }
        return names.Count == strings.Length + numbers.Length;
    }
}
