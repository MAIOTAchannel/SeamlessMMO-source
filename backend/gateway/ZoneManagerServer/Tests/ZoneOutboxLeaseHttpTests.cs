using System.Net;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Testcontainers.Redis;
using Xunit;

public sealed class ZoneOutboxLeaseHttpTests : IAsyncLifetime
{
    private const string ActiveCredential = "active-credential-1234";
    private const string RecoveryCredential = "recovery-credential-1234";
    private const string ValidatorCredential = "validator-credential-1234";
    private RedisContainer? _container;

    public async Task InitializeAsync()
    {
        _container = new RedisBuilder("redis:7-alpine").Build();
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }

    [Fact]
    public async Task ActualHostAndRedis_AuthenticateTupleCanonicalizationAndActiveRecoveryFlow()
    {
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_container!.GetConnectionString());
        string prefix = "http-lease-" + Guid.NewGuid().ToString("N");
        RedisZoneRegistryStore registry = new(redis, prefix);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            registry.Register("zone-a", 77, "field", "127.0.0.1", 9001, TimeSpan.FromMilliseconds(160), out _));

        await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(redis, prefix));
        LeasePayload active = Payload("Active", placementId: "AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA");

        using HttpResponseMessage acquiredResponse = await host.Send("acquire", active, ActiveCredential);
        Assert.Equal(HttpStatusCode.OK, acquiredResponse.StatusCode);
        LeaseReply acquired = await Read(acquiredResponse);
        Assert.Equal("Acquired", acquired.Outcome);
        Assert.True(acquired.FencingToken > 0);

        using HttpResponseMessage canonicalReplayResponse = await host.Send("acquire", active with { PlacementId = active.PlacementId.ToLowerInvariant() }, ActiveCredential);
        LeaseReply canonicalReplay = await Read(canonicalReplayResponse);
        Assert.Equal("Replay", canonicalReplay.Outcome);
        Assert.Equal(acquired.FencingToken, canonicalReplay.FencingToken);

        using HttpResponseMessage differentTupleResponse = await host.Send("acquire", active with { UserId = "user-b", RequestId = Guid.NewGuid().ToString("N") }, ActiveCredential);
        Assert.Equal("Acquired", (await Read(differentTupleResponse)).Outcome);

        using HttpResponseMessage activeWithRecoveryCredential = await host.Send("acquire", active with { RequestId = Guid.NewGuid().ToString("N") }, RecoveryCredential);
        Assert.Equal(HttpStatusCode.Forbidden, activeWithRecoveryCredential.StatusCode);
        using HttpResponseMessage recoveryWithActiveCredential = await host.Send("acquire", active with { Mode = "Recovery", RequestId = Guid.NewGuid().ToString("N") }, ActiveCredential);
        Assert.Equal(HttpStatusCode.Forbidden, recoveryWithActiveCredential.StatusCode);

        using HttpResponseMessage recoveryWhileLive = await host.Send("acquire", active with { Mode = "Recovery", RequestId = Guid.NewGuid().ToString("N") }, RecoveryCredential);
        Assert.Equal("Conflict", (await Read(recoveryWhileLive)).Outcome);

        await Task.Delay(230);
        using HttpResponseMessage recoveredResponse = await host.Send("acquire", active with { Mode = "Recovery", RequestId = Guid.NewGuid().ToString("N") }, RecoveryCredential);
        LeaseReply recovered = await Read(recoveredResponse);
        Assert.Equal("Acquired", recovered.Outcome);
        Assert.True(recovered.FencingToken > acquired.FencingToken);

        using HttpResponseMessage fencedRenewResponse = await host.Send("renew", active, ActiveCredential, acquired.FencingToken);
        Assert.Equal("Fenced", (await Read(fencedRenewResponse)).Outcome);
    }

    [Fact]
    public async Task ActualHost_RejectsInvalidTupleAndEnforcesThe4096ByteBodyLimit()
    {
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_container!.GetConnectionString());
        string prefix = "http-boundary-" + Guid.NewGuid().ToString("N");
        RedisZoneRegistryStore registry = new(redis, prefix);
        Assert.Equal(ZoneRegistryWriteResult.Committed,
            registry.Register("zone-a", 77, "field", "127.0.0.1", 9001, TimeSpan.FromMinutes(1), out _));
        await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(redis, prefix));

        LeasePayload valid = Payload("Active");
        using HttpResponseMessage invalidTuple = await host.Send("acquire", valid with { SessionEpoch = 0 }, ActiveCredential);
        Assert.Equal(HttpStatusCode.Forbidden, invalidTuple.StatusCode);

        string exactly4096 = PaddedJson(valid, ZoneOutboxLeaseHttpOptions.MaximumBodyBytes);
        using HttpResponseMessage allowed = await host.SendRaw("acquire", exactly4096, ActiveCredential);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("Acquired", (await Read(allowed)).Outcome);

        string tooLarge = PaddedJson(valid with { RequestId = Guid.NewGuid().ToString("N") }, ZoneOutboxLeaseHttpOptions.MaximumBodyBytes + 1);
        using HttpResponseMessage rejected = await host.SendRaw("acquire", tooLarge, ActiveCredential);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
    }

    [Fact]
    public async Task ActualHost_ReportsUnavailableWhenRedisCannotBeReached()
    {
        int unusedPort;
        using (TcpListener listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        ConfigurationOptions options = new ConfigurationOptions { AbortOnConnectFail = false, ConnectTimeout = 100, SyncTimeout = 100 };
        options.EndPoints.Add(IPAddress.Loopback.ToString(), unusedPort);
        using ConnectionMultiplexer unavailableRedis = await ConnectionMultiplexer.ConnectAsync(options);
        await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(unavailableRedis, "unavailable-" + Guid.NewGuid().ToString("N")));

        using HttpResponseMessage response = await host.Send("acquire", Payload("Active"), ActiveCredential);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Unavailable", (await Read(response)).Outcome);
    }

    [Fact]
    public async Task ValidatorCredentialCanOnlyReadAnExactLiveLease()
    {
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_container!.GetConnectionString()); string prefix = "lease-http-validator-" + Guid.NewGuid().ToString("N"); RedisZoneRegistryStore registry = new(redis, prefix);
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register("zone-a", 77, "field", "127.0.0.1", 9001, TimeSpan.FromMinutes(1), out _));
        await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(redis, prefix)); LeasePayload payload = Payload("Active");
        using HttpResponseMessage acquire = await host.Send("acquire", payload, ActiveCredential); LeaseReply lease = await Read(acquire); Assert.Equal("Acquired", lease.Outcome);
        ValidationPayload proof = new(payload.HolderId, payload.RequestId, payload.ZoneId, payload.RuntimeGeneration, payload.UserId, payload.SessionEpoch, payload.PlacementId, payload.Mode, lease.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture), lease.ExpiresUnixMilliseconds);
        using HttpResponseMessage valid = await host.SendValidator(proof, ValidatorCredential); Assert.Equal("Valid", (await ReadValidation(valid)).Outcome);
        using HttpResponseMessage wrongToken = await host.SendValidator(proof with { FencingToken = (lease.FencingToken + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) }, ValidatorCredential); Assert.Equal("Invalid", (await ReadValidation(wrongToken)).Outcome);
        using HttpResponseMessage wrongExpiry = await host.SendValidator(proof with { ExpiresUnixMilliseconds = proof.ExpiresUnixMilliseconds + 1 }, ValidatorCredential); Assert.Equal("Invalid", (await ReadValidation(wrongExpiry)).Outcome);
        using HttpResponseMessage activeCannotValidate = await host.SendValidator(proof, ActiveCredential); Assert.Equal(HttpStatusCode.Forbidden, activeCannotValidate.StatusCode);
        using HttpResponseMessage recoveryCannotValidate = await host.SendValidator(proof, RecoveryCredential); Assert.Equal(HttpStatusCode.Forbidden, recoveryCannotValidate.StatusCode);
        using HttpResponseMessage validatorCannotAcquire = await host.Send("acquire", payload with { RequestId = Guid.NewGuid().ToString("N") }, ValidatorCredential); Assert.Equal(HttpStatusCode.Forbidden, validatorCannotAcquire.StatusCode);
        using HttpResponseMessage validatorCannotRenew = await host.Send("renew", payload, ValidatorCredential, lease.FencingToken); Assert.Equal(HttpStatusCode.Forbidden, validatorCannotRenew.StatusCode);
        using HttpResponseMessage validatorCannotRelease = await host.Send("release", payload, ValidatorCredential, lease.FencingToken); Assert.Equal(HttpStatusCode.Forbidden, validatorCannotRelease.StatusCode);
        using HttpResponseMessage invalidGeneration = await host.SendValidator(proof with { RuntimeGeneration = ZoneOutboxLeaseValidation.MaximumRuntimeGeneration + 1 }, ValidatorCredential); Assert.Equal(HttpStatusCode.Forbidden, invalidGeneration.StatusCode);
        using HttpResponseMessage invalidSurrogate = await host.SendValidator(proof with { ZoneId = "\ud800" }, ValidatorCredential); Assert.Equal(HttpStatusCode.Forbidden, invalidSurrogate.StatusCode);
    }

    [Fact]
    public async Task ZoneCredentialCheck_UsesExactTupleWithoutRenewingAndRejectsValidatorCredential()
    {
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_container!.GetConnectionString()); string prefix = "lease-http-check-" + Guid.NewGuid().ToString("N"); RedisZoneRegistryStore registry = new(redis, prefix);
        Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register("zone-a", 77, "field", "127.0.0.1", 9001, TimeSpan.FromMinutes(1), out _));
        await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(redis, prefix)); LeasePayload payload = Payload("Active");
        using HttpResponseMessage acquire = await host.Send("acquire", payload, ActiveCredential); LeaseReply lease = await Read(acquire); Assert.Equal("Acquired", lease.Outcome);
        ValidationPayload proof = new(payload.HolderId, payload.RequestId, payload.ZoneId, payload.RuntimeGeneration, payload.UserId, payload.SessionEpoch, payload.PlacementId, payload.Mode, lease.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture), lease.ExpiresUnixMilliseconds);
        using HttpResponseMessage valid = await host.SendCheck(proof, ActiveCredential); ValidationReply checkedReply = await ReadValidation(valid); Assert.Equal("Valid", checkedReply.Outcome); Assert.Equal(proof.FencingToken, checkedReply.FencingToken); Assert.Equal(proof.ExpiresUnixMilliseconds, checkedReply.ExpiresUnixMilliseconds);
        using HttpResponseMessage validator = await host.SendCheck(proof, ValidatorCredential); Assert.Equal(HttpStatusCode.Forbidden, validator.StatusCode);
        using HttpResponseMessage wrongModeCredential = await host.SendCheck(proof with { Mode = "Recovery" }, RecoveryCredential); Assert.Equal("Invalid", (await ReadValidation(wrongModeCredential)).Outcome);
        using HttpResponseMessage changedGeneration = await host.SendCheck(proof with { RuntimeGeneration = 78 }, ActiveCredential); Assert.Equal("Invalid", (await ReadValidation(changedGeneration)).Outcome);
    }

    [Fact]
    public async Task ZoneCredentialCheck_IsStrictAcrossEveryExactTupleFieldAndPreservesExpiry()
    {
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_container!.GetConnectionString()); string prefix = "lease-http-check-strict-" + Guid.NewGuid().ToString("N");
        await redis.GetDatabase().StringSetAsync(prefix + ":{zone-registry}:outbox-fencing-counter", "9007199254740992");
        RedisZoneRegistryStore registry = new(redis, prefix); Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register("zone-a", 77, "field", "127.0.0.1", 9001, TimeSpan.FromMinutes(1), out _));
        await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(redis, prefix)); LeasePayload active = Payload("Active"); using HttpResponseMessage acquire = await host.Send("acquire", active, ActiveCredential); LeaseReply lease = await Read(acquire); Assert.Equal(9007199254740993, lease.FencingToken);
        ValidationPayload proof = new(active.HolderId, active.RequestId, active.ZoneId, active.RuntimeGeneration, active.UserId, active.SessionEpoch, active.PlacementId, active.Mode, lease.FencingToken.ToString(CultureInfo.InvariantCulture), lease.ExpiresUnixMilliseconds);
        using HttpResponseMessage valid = await host.SendCheck(proof, ActiveCredential); ValidationReply accepted = await ReadValidation(valid); Assert.Equal("Valid", accepted.Outcome); Assert.Equal(proof.ExpiresUnixMilliseconds, accepted.ExpiresUnixMilliseconds);
        ValidationPayload[] changed = [proof with { HolderId = Guid.NewGuid().ToString("N") }, proof with { RequestId = Guid.NewGuid().ToString("N") }, proof with { ZoneId = "zone-b" }, proof with { RuntimeGeneration = 78 }, proof with { UserId = "user-b" }, proof with { SessionEpoch = 4 }, proof with { PlacementId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb" }, proof with { Mode = "Recovery" }, proof with { FencingToken = "9007199254740994" }, proof with { ExpiresUnixMilliseconds = proof.ExpiresUnixMilliseconds + 1 }];
        foreach (ValidationPayload changedProof in changed) { using HttpResponseMessage response = await host.SendCheck(changedProof, changedProof.Mode == "Recovery" ? RecoveryCredential : ActiveCredential); Assert.Equal("Invalid", (await ReadValidation(response)).Outcome); }
        string json = JsonSerializer.Serialize(proof);
        foreach (string bad in new[] { "{}", json[..^1] + ",\"Unknown\":1}", json[..^1] + ",\"HolderId\":\"duplicate-duplicate-duplicate-duplicate\"}", json.Replace("\"HolderId\":\"" + proof.HolderId + "\"", "\"HolderId\":1") }) { using HttpResponseMessage response = await host.SendCheckRaw(bad, ActiveCredential); Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); }
        using HttpResponseMessage validator = await host.SendCheck(proof, ValidatorCredential); Assert.Equal(HttpStatusCode.Forbidden, validator.StatusCode);
    }

    [Fact]
    public async Task Renew_WithTheSameFullTuple_UpdatesOnlyExpiryAndInvalidatesTheOldProof()
    {
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_container!.GetConnectionString()); string prefix = "lease-http-renew-proof-" + Guid.NewGuid().ToString("N");
        RedisZoneRegistryStore registry = new(redis, prefix); Assert.Equal(ZoneRegistryWriteResult.Committed, registry.Register("zone-a", 77, "field", "127.0.0.1", 9001, TimeSpan.FromMinutes(1), out _));
        await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(redis, prefix)); LeasePayload tuple = Payload("Active"); using HttpResponseMessage acquireResponse = await host.Send("acquire", tuple, ActiveCredential); LeaseReply acquired = await Read(acquireResponse); Assert.Equal("Acquired", acquired.Outcome);
        ValidationPayload oldProof = new(tuple.HolderId, tuple.RequestId, tuple.ZoneId, tuple.RuntimeGeneration, tuple.UserId, tuple.SessionEpoch, tuple.PlacementId, tuple.Mode, acquired.FencingToken.ToString(CultureInfo.InvariantCulture), acquired.ExpiresUnixMilliseconds);
        await Task.Delay(20);
        using HttpResponseMessage renewResponse = await host.Send("renew", tuple, ActiveCredential, acquired.FencingToken); LeaseReply renewed = await Read(renewResponse); Assert.Equal("Renewed", renewed.Outcome); Assert.Equal(acquired.FencingToken, renewed.FencingToken); Assert.NotEqual(acquired.ExpiresUnixMilliseconds, renewed.ExpiresUnixMilliseconds);
        ValidationPayload newProof = oldProof with { ExpiresUnixMilliseconds = renewed.ExpiresUnixMilliseconds };
        Assert.Equal(oldProof with { ExpiresUnixMilliseconds = newProof.ExpiresUnixMilliseconds }, newProof);
        using HttpResponseMessage invalidOldProof = await host.SendCheck(oldProof, ActiveCredential); Assert.Equal("Invalid", (await ReadValidation(invalidOldProof)).Outcome);
        using HttpResponseMessage validNewProof = await host.SendCheck(newProof, ActiveCredential); ValidationReply valid = await ReadValidation(validNewProof); Assert.Equal("Valid", valid.Outcome); Assert.Equal(newProof.FencingToken, valid.FencingToken); Assert.Equal(newProof.ExpiresUnixMilliseconds, valid.ExpiresUnixMilliseconds);
    }

    [Fact]
    public async Task ZoneCredentialCheck_AllowsRecoveryOnlyWithRecoveryCredential()
    {
        using ConnectionMultiplexer redis = ConnectionMultiplexer.Connect(_container!.GetConnectionString()); string prefix = "lease-http-check-recovery-" + Guid.NewGuid().ToString("N"); await using LeaseHost host = await LeaseHost.Start(new RedisZoneOutboxLeaseStore(redis, prefix));
        LeasePayload recovery = Payload("Recovery"); using HttpResponseMessage acquire = await host.Send("acquire", recovery, RecoveryCredential); LeaseReply lease = await Read(acquire); Assert.Equal("Acquired", lease.Outcome);
        ValidationPayload proof = new(recovery.HolderId, recovery.RequestId, recovery.ZoneId, recovery.RuntimeGeneration, recovery.UserId, recovery.SessionEpoch, recovery.PlacementId, recovery.Mode, lease.FencingToken.ToString(CultureInfo.InvariantCulture), lease.ExpiresUnixMilliseconds);
        using HttpResponseMessage allowed = await host.SendCheck(proof, RecoveryCredential); Assert.Equal("Valid", (await ReadValidation(allowed)).Outcome);
        using HttpResponseMessage denied = await host.SendCheck(proof, ActiveCredential); Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    private static LeasePayload Payload(string mode, string? placementId = null) => new(
        Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "zone-a", 77, "user-a", 3,
        placementId ?? "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", mode, 30000);

    private static async Task<LeaseReply> Read(HttpResponseMessage response)
        => JsonSerializer.Deserialize<LeaseReply>(await response.Content.ReadAsStringAsync(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    private static async Task<ValidationReply> ReadValidation(HttpResponseMessage response)
        => JsonSerializer.Deserialize<ValidationReply>(await response.Content.ReadAsStringAsync(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static string PaddedJson(LeasePayload payload, int byteCount)
    {
        string initial = JsonSerializer.Serialize(payload);
        int paddingLength = byteCount - Encoding.UTF8.GetByteCount(initial);
        Assert.True(paddingLength >= 0);
        string json = initial + new string(' ', paddingLength);
        Assert.Equal(byteCount, Encoding.UTF8.GetByteCount(json));
        return json;
    }

    private sealed record LeasePayload(string HolderId, string RequestId, string ZoneId, long RuntimeGeneration, string UserId,
        long SessionEpoch, string PlacementId, string Mode, long TtlMilliseconds);
    private sealed record LeaseReply(string Outcome, long FencingToken, long ExpiresUnixMilliseconds);
    private sealed record ValidationPayload(string HolderId, string RequestId, string ZoneId, long RuntimeGeneration, string UserId, long SessionEpoch, string PlacementId, string Mode, string FencingToken, long ExpiresUnixMilliseconds);
    private sealed record ValidationReply(string Outcome, string FencingToken, long ExpiresUnixMilliseconds);

    private sealed class LeaseHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private LeaseHost(WebApplication app, HttpClient client) { _app = app; _client = client; }

        internal static async Task<LeaseHost> Start(IZoneOutboxLeaseStore store)
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Services.AddSingleton(store);
            builder.Services.AddSingleton(new ZoneOutboxLeaseHttpOptions(ActiveCredential, RecoveryCredential, ValidatorCredential));
            WebApplication app = builder.Build();
            ZoneOutboxLeaseHttp.Map(app);
            await app.StartAsync();
            Uri address = new Uri(app.Urls.Single());
            return new LeaseHost(app, new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(3) });
        }

        internal Task<HttpResponseMessage> Send(string operation, LeasePayload payload, string credential, long token = 0)
            => SendRaw(operation, JsonSerializer.Serialize(payload), credential, token);

        internal Task<HttpResponseMessage> SendRaw(string operation, string json, string credential, long token = 0)
        {
            HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, "internal/zone-outbox-leases/" + operation);
            request.Headers.Add("X-Zone-Outbox-Lease-Credential", credential);
            if (token > 0) request.Headers.Add("X-Zone-Outbox-Fencing-Token", token.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return _client.SendAsync(request);
        }
        internal Task<HttpResponseMessage> SendValidator(ValidationPayload payload, string credential)
        {
            HttpRequestMessage request = new(HttpMethod.Post, "internal/zone-outbox-leases/validate"); request.Headers.Add("X-Zone-Outbox-Lease-Validator-Credential", credential); request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"); return _client.SendAsync(request);
        }
        internal Task<HttpResponseMessage> SendCheck(ValidationPayload payload, string credential)
        {
            HttpRequestMessage request = new(HttpMethod.Post, "internal/zone-outbox-leases/check"); request.Headers.Add("X-Zone-Outbox-Lease-Credential", credential); request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"); return _client.SendAsync(request);
        }
        internal Task<HttpResponseMessage> SendCheckRaw(string json, string credential) => SendRaw("check", json, credential);

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
