using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GatewayServer;
using Xunit;

namespace GatewayServer.Tests;

public sealed class ZoneOutboxLeaseValidationClientTests
{
    [Fact]
    public async Task PostsOnlyValidatorEndpointWithStringTokenAndRequiresExactReply()
    {
        ZoneOutboxLeaseProof proof = Proof(9_007_199_254_740_993L); var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method); Assert.Equal("/internal/zone-outbox-leases/validate", request.RequestUri!.AbsolutePath); Assert.Equal("validator-test-credential", request.Headers.GetValues("X-Zone-Outbox-Lease-Validator-Credential").Single());
            using JsonDocument json = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync()); Assert.Equal("9007199254740993", json.RootElement.GetProperty("FencingToken").GetString()); Assert.Equal(proof.ExpiresUnixMilliseconds, json.RootElement.GetProperty("ExpiresUnixMilliseconds").GetInt64());
            return Reply("Valid", "9007199254740993", proof.ExpiresUnixMilliseconds);
        });
        using var client = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", handler);
        Assert.True(await client.ValidateAsync(proof, default)); Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task LocallyRejectsExpiredGenerationOutOfRangeAndInvalidUtf8ProofsWithoutHttp()
    {
        var handler = new Handler(async request => { using JsonDocument document = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync()); return Reply("Valid", document.RootElement.GetProperty("FencingToken").GetString()!, document.RootElement.GetProperty("ExpiresUnixMilliseconds").GetInt64()); });
        using var client = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", handler);
        Assert.False(await client.ValidateAsync(Proof(1) with { ExpiresUnixMilliseconds = 123 }, default));
        Assert.False(await client.ValidateAsync(Proof(1) with { RuntimeGeneration = 9_000_000_000_001L }, default));
        Assert.False(await client.ValidateAsync(Proof(1) with { ZoneId = "\ud800" }, default));
        Assert.Equal(0, handler.Calls);
        Assert.True(await client.ValidateAsync(Proof(1), default)); Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RejectsRedirectStrictJsonAndWrongReplyFields()
    {
        ZoneOutboxLeaseProof proof = Proof(7);
        string valid = JsonSerializer.Serialize(new { Outcome = "Valid", FencingToken = "7", ExpiresUnixMilliseconds = proof.ExpiresUnixMilliseconds });
        string[] invalid = ["{}", valid[..^1] + ",\"Outcome\":\"Valid\"}", "{\"Outcome\":7,\"FencingToken\":\"7\",\"ExpiresUnixMilliseconds\":" + proof.ExpiresUnixMilliseconds + "}", valid[..^1] + ",\"Unexpected\":true}"];
        foreach (HttpResponseMessage response in new[] { new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://localhost/target") } }, new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}", Encoding.UTF8, "application/json") }, new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") }, Reply("Valid", "8", proof.ExpiresUnixMilliseconds), Reply("Valid", "7", proof.ExpiresUnixMilliseconds + 1) })
        {
            using var client = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", new Handler(_ => Task.FromResult(response)));
            Assert.False(await client.ValidateAsync(proof, default));
        }
        foreach (string json in invalid)
        {
            using var client = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", new Handler(_ => Task.FromResult(ReplyJson(json))));
            Assert.False(await client.ValidateAsync(proof, default));
        }
    }

    [Fact]
    public async Task ProductionSerializationHasLegalMaximumAndRejects4096And4097OversizeProofsWithoutHttp()
    {
        ZoneOutboxLeaseProof legal = Proof(1) with { ZoneId = new string('z', 128), UserId = new string('u', 128) };
        Assert.True(ZoneOutboxLeaseValidationClient.TrySerializeForTransport(legal, out byte[] legalBytes)); Assert.InRange(legalBytes.Length, 1, ZoneOutboxLeaseValidationClient.MaxJsonBytes);
        Assert.False(ZoneOutboxLeaseValidationClient.TrySerializeForTransport(Proof(1) with { ZoneId = "" }, out byte[] emptyZoneBytes));
        ZoneOutboxLeaseProof exact = Proof(1) with { ZoneId = new string('z', ZoneOutboxLeaseValidationClient.MaxJsonBytes - emptyZoneBytes.Length) };
        Assert.False(ZoneOutboxLeaseValidationClient.TrySerializeForTransport(exact, out byte[] exactBytes)); Assert.Equal(4096, exactBytes.Length);
        ZoneOutboxLeaseProof tooLarge = exact with { ZoneId = exact.ZoneId + "z" };
        Assert.False(ZoneOutboxLeaseValidationClient.TrySerializeForTransport(tooLarge, out byte[] largeBytes)); Assert.Equal(4097, largeBytes.Length);
        var handler = new Handler(_ => Task.FromResult(Reply("Valid", "1", Proof(1).ExpiresUnixMilliseconds)));
        using var client = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", handler);
        Assert.False(await client.ValidateAsync(tooLarge, default)); Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task RejectsResponsesAboveOneMiBWithAndWithoutContentLength()
    {
        ZoneOutboxLeaseProof proof = Proof(1);
        foreach (bool includeLength in new[] { true, false })
        {
            using (var exact = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", new Handler(_ => Task.FromResult(Reply("Valid", "1", proof.ExpiresUnixMilliseconds, ZoneOutboxLeaseValidationClient.MaxResponseBytes, includeLength))))) Assert.True(await exact.ValidateAsync(proof, default));
            using var oversized = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", new Handler(_ => Task.FromResult(Reply("Valid", "1", proof.ExpiresUnixMilliseconds, ZoneOutboxLeaseValidationClient.MaxResponseBytes + 1, includeLength))));
            Assert.False(await oversized.ValidateAsync(proof, default));
        }
    }

    [Fact]
    public async Task Real302DoesNotReachRedirectTarget()
    {
        await using var server = RedirectServer.Start(); using var client = new ZoneOutboxLeaseValidationClient(server.Origin, "validator-test-credential");
        Assert.False(await client.ValidateAsync(Proof(1), default)); Assert.Equal(1, await server.WaitForFirstRequestAsync()); await Task.Delay(100); Assert.Equal(0, server.TargetCalls);
    }

    [Fact]
    public async Task UsesSixteenRunningThirtyTwoWaitingAndRejectsTheFortyNinthWithoutHttp()
    {
        var handler = new BlockingHandler(); using var client = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", handler, 16, 32);
        Task<bool>[] accepted = Enumerable.Range(0, 48).Select(_ => client.ValidateAsync(Proof(1), default)).ToArray();
        await handler.WaitForCallsAsync(16);
        Assert.False(await client.ValidateAsync(Proof(1), default)); Assert.Equal(16, handler.Calls);
        handler.Release(); Assert.All(await Task.WhenAll(accepted), Assert.True); Assert.Equal(48, handler.Calls);
    }

    [Fact]
    public async Task ExpiredQueuedReservationReturnsFalseAndReleaseAdmitsLaterRequest()
    {
        var handler = new BlockingHandler(); using var client = new ZoneOutboxLeaseValidationClient(new Uri("http://localhost/"), "validator-test-credential", handler, 1, 1);
        Task<bool> running = client.ValidateAsync(Proof(1), default); await handler.WaitForCallsAsync(1);
        Assert.False(await client.ValidateAsync(Proof(1), default)); Assert.Equal(1, handler.Calls);
        handler.Release(); Assert.True(await running);
        Assert.True(await client.ValidateAsync(Proof(1), default)); Assert.Equal(2, handler.Calls);
    }

    private static ZoneOutboxLeaseProof Proof(long token) => new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "zone-a", 77, "user-a", 1, "11111111-1111-1111-1111-111111111111", "Active", token, DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
    private static HttpResponseMessage Reply(string outcome, string token, long expiry, int? totalLength = null, bool includeLength = true)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { Outcome = outcome, FencingToken = token, ExpiresUnixMilliseconds = expiry }); byte[] bytes = totalLength is null ? json : [.. json, .. Enumerable.Repeat((byte)' ', totalLength.Value - json.Length)];
        HttpContent content = includeLength ? new ByteArrayContent(bytes) : new UnknownLengthContent(bytes); content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json"); return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
    private static HttpResponseMessage ReplyJson(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> action) : HttpMessageHandler { internal int Calls; protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Calls); return action(request); } }
    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously); private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously); internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Calls); _entered.TrySetResult(); await _release.Task.WaitAsync(ct); using JsonDocument document = JsonDocument.Parse(await request.Content!.ReadAsStreamAsync(ct)); return Reply("Valid", document.RootElement.GetProperty("FencingToken").GetString()!, document.RootElement.GetProperty("ExpiresUnixMilliseconds").GetInt64()); }
        internal async Task WaitForCallsAsync(int expected) { while (Volatile.Read(ref Calls) < expected) await _entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        internal void Release() => _release.TrySetResult();
    }
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent { protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask(); protected override bool TryComputeLength(out long length) { length = 0; return false; } }
    private sealed class RedirectServer : IAsyncDisposable
    {
        private readonly TcpListener _listener; private readonly Task _loop; private int _requests; internal int TargetCalls;
        private RedirectServer(TcpListener listener) { _listener = listener; Origin = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"); _loop = Task.Run(LoopAsync); }
        internal Uri Origin { get; } internal static RedirectServer Start() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return new RedirectServer(listener); }
        internal async Task<int> WaitForFirstRequestAsync() { while (Volatile.Read(ref _requests) == 0) await Task.Delay(5); return Volatile.Read(ref _requests); }
        private async Task LoopAsync() { try { while (true) { using TcpClient client = await _listener.AcceptTcpClientAsync(); using NetworkStream stream = client.GetStream(); byte[] request = new byte[8192]; int read = await stream.ReadAsync(request); bool target = Encoding.ASCII.GetString(request, 0, read).Split("\r\n")[0].Contains(" /target ", StringComparison.Ordinal); if (target) Interlocked.Increment(ref TargetCalls); else Interlocked.Increment(ref _requests); byte[] reply = Encoding.ASCII.GetBytes(target ? "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" : "HTTP/1.1 302 Found\r\nLocation: /target\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); await stream.WriteAsync(reply); } } catch (ObjectDisposedException) { } catch (SocketException) { } }
        public async ValueTask DisposeAsync() { _listener.Stop(); await _loop; }
    }
}
