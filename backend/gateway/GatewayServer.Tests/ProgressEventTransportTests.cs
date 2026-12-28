using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GatewayServer;
using Seamless.Progression;
using Xunit;

namespace GatewayServer.Tests;

public sealed class ProgressEventTransportTests
{
    private const string EnemyEventId = "11111111-1111-1111-1111-111111111111";
    private const string VisitEventId = "33333333-3333-3333-3333-333333333333";
    // Independently frozen Unity journal vectors; these tests never generate their expected bytes.
    private const string EnemyHex = "5A5045560100000002010000002431313131313131312D313131312D313131312D313131312D31313131313131313131313100000005616C69636500000000000000050000002432323232323232322D323232322D323232322D323232322D3232323232323232323232320000000000000007000000067A6F6E652D610000000000000004776F6C66";
    private const string VisitHex = "5A5045560100000002020000002433333333333333332D333333332D333333332D333333332D33333333333333333333333300000005616C69636500000000000000050000002432323232323232322D323232322D323232322D323232322D3232323232323232323232320000000000000008000000067A6F6E652D610000002433333333333333332D333333332D333333332D333333332D33333333333333333333333300000000";

    [Fact]
    public void Decoder_AcceptsFixedUnityEnemyAndVisitVectors()
    {
        Assert.True(ZoneProgressEventDecoder.TryDecode(EnemyVector(), out ProgressServerEventEnvelope enemy));
        Assert.Equal(EnemyEventId, enemy.EventId); Assert.Equal("EnemyKilled", enemy.EventKind); Assert.Equal("wolf", enemy.EnemyId); Assert.Empty(enemy.TransferId);
        Assert.True(ZoneProgressEventDecoder.TryDecode(VisitVector(), out ProgressServerEventEnvelope visit));
        Assert.Equal(VisitEventId, visit.EventId); Assert.Equal("ZoneVisited", visit.EventKind); Assert.Equal(VisitEventId, visit.TransferId); Assert.Empty(visit.EnemyId);
    }

    [Fact]
    public void Decoder_RejectsStrictUtf8InvalidSurrogateTruncationAndTrailingData()
    {
        Assert.False(ZoneProgressEventDecoder.TryDecode([.. EnemyVector(), 0], out _));
        Assert.False(ZoneProgressEventDecoder.TryDecode(EnemyVector()[..^1], out _));
        byte[] invalidUtf8 = EnemyVector(); int userOffset = 4 + 1 + 4 + 1 + 4 + 36 + 4;
        invalidUtf8[userOffset] = 0xff;
        Assert.False(ZoneProgressEventDecoder.TryDecode(invalidUtf8, out _));
        byte[] encodedSurrogate = EnemyVector();
        encodedSurrogate[userOffset] = 0xed; encodedSurrogate[userOffset + 1] = 0xa0; encodedSurrogate[userOffset + 2] = 0x80;
        Assert.False(ZoneProgressEventDecoder.TryDecode(encodedSurrogate, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32769)]
    public void Decoder_RejectsRawBoundsWithoutParsing(int length) => Assert.False(ZoneProgressEventDecoder.TryDecode(new byte[length], out _));

    [Fact]
    public async Task Client_ProductionSerializationBoundaryAccepts4096AndOversizeSavedBytesMakeZeroHttpCalls()
    {
        Assert.True(ZoneProgressEventDecoder.TryDecode(EnemyVector(), out ProgressServerEventEnvelope request));
        Assert.True(ProgressEventClient.TrySerializeForTransport(request, out byte[] initial));
        request.EnemyId = new string('e', request.EnemyId.Length + 4096 - initial.Length);
        Assert.True(ProgressEventClient.TrySerializeForTransport(request, out byte[] exact)); Assert.Equal(4096, exact.Length);
        request.EnemyId += "e";
        Assert.False(ProgressEventClient.TrySerializeForTransport(request, out byte[] oversized)); Assert.Equal(4097, oversized.Length);

        var handler = new Handler(_ => Task.FromResult(Reply(Terminal("EnemyKilled", "Ok", ["Compendium"]))));
        using var client = new ProgressEventClient(new Uri("http://localhost/"), "test", handler);
        Assert.Equal("InvalidInput", (await client.ExecuteAsync(new byte[4097], "zone-a", default)).Outcome);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Client_PostsOnlyCanonicalEventJsonAndAcceptsLegalMaximumInput()
    {
        string legalZone = new('z', 128);
        var handler = new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method); Assert.Equal("/api/progress/events", request.RequestUri!.AbsolutePath);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType); Assert.Equal(legalZone, request.Headers.GetValues("X-Progress-Zone-Id").Single());
            using JsonDocument document = JsonDocument.Parse(await request.Content.ReadAsStreamAsync());
            Assert.Equal(["ProtocolVersion", "EventId", "EventKind", "UserId", "SessionEpoch", "PlacementId", "EventSequence", "ZoneId", "TransferId", "EnemyId"], document.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal(EnemyEventId, document.RootElement.GetProperty("EventId").GetString());
            ProgressServerEventResponse terminal = Terminal("EnemyKilled", "Ok", ["Compendium"]); terminal.Player!.UserId = new string('u', 128);
            return Reply(terminal);
        });
        using var client = new ProgressEventClient(new Uri("http://localhost/"), "test", handler);
        ProgressServerEventResponse response = await client.ExecuteAsync(MaximumLegalEnemyEvent(), legalZone, default);
        Assert.True(response.Recorded); Assert.Equal("Ok", response.Outcome); Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Client_AcceptsZoneVisitedNoChangeWithCanonicalPlayer()
    {
        using var client = new ProgressEventClient(new Uri("http://localhost/"), "test", new Handler(_ => Task.FromResult(Reply(Terminal("ZoneVisited", "NoChange", [])))));
        ProgressServerEventResponse response = await client.ExecuteAsync(VisitVector(), "zone-a", default);
        Assert.True(response.Recorded); Assert.Equal("NoChange", response.Outcome);
    }

    [Fact]
    public async Task Client_RejectsMissingUnknownAndDuplicateResponseFields()
    {
        string valid = JsonSerializer.Serialize(Terminal("EnemyKilled", "Ok", ["Compendium"]));
        string[] invalid =
        [
            WithoutRootProperty(valid, "ChangedDomains"),
            WithoutRootProperty(valid, "Player"),
            WithoutRootProperty(valid, "Message"),
            valid[..^1] + ",\"Unexpected\":0}",
            valid[..^1] + ",\"Outcome\":\"Ok\"}",
            valid.Replace("},\"Message\"", ",\"Unexpected\":0},\"Message\"", StringComparison.Ordinal),
            valid.Replace("},\"Message\"", ",\"CatalogVersion\":1},\"Message\"", StringComparison.Ordinal),
        ];
        foreach (string json in invalid)
        {
            using var client = new ProgressEventClient(new Uri("http://localhost/"), "test", new Handler(_ => Task.FromResult(ReplyJson(json))));
            Assert.False((await client.ExecuteAsync(EnemyVector(), "zone-a", default)).Recorded);
        }
    }

    [Fact]
    public async Task Client_RejectsNonterminalAndMalformedTerminalMatrix()
    {
        foreach (ProgressServerEventResponse response in InvalidTerminalResponses())
        {
            using var client = new ProgressEventClient(new Uri("http://localhost/"), "test", new Handler(_ => Task.FromResult(Reply(response))));
            ProgressServerEventResponse result = await client.ExecuteAsync(EnemyVector(), "zone-a", default);
            Assert.False(result.Recorded); Assert.Equal("Unavailable", result.Outcome);
        }
    }

    [Fact]
    public async Task Client_RejectsResponseAboveOneMiBWithAndWithoutContentLength()
    {
        foreach (bool includeLength in new[] { true, false })
        {
            using (var exact = new ProgressEventClient(new Uri("http://localhost/"), "test", new Handler(_ => Task.FromResult(Reply(Terminal("EnemyKilled", "Ok", ["Compendium"]), 1024 * 1024, includeLength)))))
                Assert.True((await exact.ExecuteAsync(EnemyVector(), "zone-a", default)).Recorded);
            using var tooLarge = new ProgressEventClient(new Uri("http://localhost/"), "test", new Handler(_ => Task.FromResult(Reply(Terminal("EnemyKilled", "Ok", ["Compendium"]), 1024 * 1024 + 1, includeLength))));
            Assert.False((await tooLarge.ExecuteAsync(EnemyVector(), "zone-a", default)).Recorded);
        }
    }

    [Fact]
    public async Task Client_Real302DoesNotReachRedirectTarget()
    {
        await using var server = RedirectServer.Start(); using var client = new ProgressEventClient(server.Origin, "test");
        ProgressServerEventResponse response = await client.ExecuteAsync(EnemyVector(), "zone-a", default);
        Assert.False(response.Recorded); Assert.Equal(1, await server.WaitForFirstRequestAsync()); await Task.Delay(100); Assert.Equal(0, server.TargetCalls);
    }

    [Fact]
    public async Task Client_UsesSixteenRunningThirtyTwoWaitingAndReleasesForAdmission()
    {
        var handler = new BlockingHandler(); using var client = new ProgressEventClient(new Uri("http://localhost/"), "test", handler, 16, 32, TimeSpan.FromSeconds(5));
        Task<ProgressServerEventResponse>[] accepted = Enumerable.Range(0, 48).Select(_ => client.ExecuteAsync(EnemyVector(), "zone-a", default)).ToArray();
        await handler.WaitForCallsAsync(16);
        ProgressServerEventResponse busy = await client.ExecuteAsync(EnemyVector(), "zone-a", default);
        Assert.Equal("Busy", busy.Outcome); Assert.Equal(16, handler.Calls);
        handler.Release(); ProgressServerEventResponse[] results = await Task.WhenAll(accepted);
        Assert.All(results, result => Assert.True(result.Recorded)); Assert.Equal(48, handler.Calls);
    }

    [Fact]
    public async Task Client_ExpiredQueuedReservationIsBusyAndReleaseAdmitsLaterRequest()
    {
        var handler = new BlockingHandler(); using var client = new ProgressEventClient(new Uri("http://localhost/"), "test", handler, 1, 1, TimeSpan.FromMilliseconds(50));
        Task<ProgressServerEventResponse> running = client.ExecuteAsync(EnemyVector(), "zone-a", default); await handler.WaitForCallsAsync(1);
        Assert.Equal("Busy", (await client.ExecuteAsync(EnemyVector(), "zone-a", default)).Outcome); Assert.Equal(1, handler.Calls);
        handler.Release(); Assert.True((await running).Recorded); Assert.True((await client.ExecuteAsync(EnemyVector(), "zone-a", default)).Recorded); Assert.Equal(2, handler.Calls);
    }

    private static IEnumerable<ProgressServerEventResponse> InvalidTerminalResponses()
    {
        yield return Terminal("EnemyKilled", "Ok", ["Compendium"], eventId: VisitEventId);
        yield return Terminal("EnemyKilled", "Ok", ["Compendium"], player: Player(revision: 3), revision: 4);
        yield return Terminal("EnemyKilled", "Ok", ["Inventory"]);
        yield return Terminal("EnemyKilled", "Ok", ["Compendium", "Compendium"]);
        yield return Terminal("EnemyKilled", "Ok", ["Quest", "Compendium"]);
        yield return Terminal("EnemyKilled", "Ok", ["Compendium"], player: Player(level: 0));
        yield return Terminal("EnemyKilled", "Ok", ["Compendium"], player: Player(stackId: "not-a-guid"));
        yield return Terminal("EnemyKilled", "Ok", ["Compendium"], player: Player(quantity: 0));
        yield return Terminal("EnemyKilled", "Ok", ["Compendium"], player: Player(catalogVersion: 0));
        yield return Terminal("EnemyKilled", "Ok", ["Compendium"], player: Player(nullInventoryElement: true));
        yield return new ProgressServerEventResponse { Recorded = true, EventId = EnemyEventId, Outcome = "PlayerNotRegistered", ProgressRevision = 3, ChangedDomains = [] };
    }

    private static ProgressServerEventResponse Terminal(string kind, string outcome, string[] domains, PlayerSnapshot? player = null, string? eventId = null, long revision = 3) => new()
    {
        Outcome = outcome, Recorded = true, EventId = eventId ?? (kind == "ZoneVisited" ? VisitEventId : EnemyEventId), ProgressRevision = revision,
        ChangedDomains = domains, Player = player ?? Player(revision: revision),
    };
    private static PlayerSnapshot Player(int level = 1, string stackId = "44444444-4444-4444-4444-444444444444", long quantity = 1, int catalogVersion = 1, bool nullInventoryElement = false, long revision = 3) => new()
    {
        UserId = "alice", ProgressRevision = revision, CatalogVersion = catalogVersion, CatalogFingerprint = "catalog", Status = new ProgressStatusSnapshot { Level = level },
        Inventory = nullInventoryElement ? [null!] : [new ProgressInventoryStack { StackId = stackId, Slot = 0, ItemId = "potion", DefinitionVersion = 1, Quantity = quantity }],
    };
    private static byte[] EnemyVector() => Convert.FromHexString(EnemyHex);
    private static byte[] VisitVector() => Convert.FromHexString(VisitHex);
    private static byte[] MaximumLegalEnemyEvent()
    {
        using MemoryStream stream = new();
        WriteInt32(stream, unchecked((int)0x5A504556)); stream.WriteByte(1); WriteInt32(stream, 2); stream.WriteByte(1);
        WriteString(stream, EnemyEventId); WriteString(stream, new string('u', 128)); WriteInt64(stream, 1); WriteString(stream, "22222222-2222-2222-2222-222222222222");
        WriteInt64(stream, 1); WriteString(stream, new string('z', 128)); WriteString(stream, string.Empty); WriteString(stream, new string('e', 128));
        return stream.ToArray();
    }
    private static void WriteInt32(Stream stream, int value) { for (int i = 3; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i))); }
    private static void WriteInt64(Stream stream, long value) { unchecked { for (int i = 7; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i))); } }
    private static void WriteString(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt32(stream, bytes.Length); stream.Write(bytes); }
    private static HttpResponseMessage Reply(ProgressServerEventResponse response, int? totalLength = null, bool includeLength = true)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(response); byte[] bytes = totalLength is null ? json : [.. json, .. Enumerable.Repeat((byte)' ', totalLength.Value - json.Length)];
        HttpContent content = includeLength ? new ByteArrayContent(bytes) : new UnknownLengthContent(bytes); content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }
    private static HttpResponseMessage ReplyJson(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static string WithoutRootProperty(string json, string name)
    {
        using JsonDocument document = JsonDocument.Parse(json); using MemoryStream stream = new(); using Utf8JsonWriter writer = new(stream);
        writer.WriteStartObject();
        foreach (JsonProperty property in document.RootElement.EnumerateObject()) if (property.Name != name) property.WriteTo(writer);
        writer.WriteEndObject(); writer.Flush(); return Encoding.UTF8.GetString(stream.ToArray());
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Calls); return action(request); }
    }
    private sealed class BlockingHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously); private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Interlocked.Increment(ref Calls); _entered.TrySetResult(); await _release.Task.WaitAsync(ct); return Reply(Terminal("EnemyKilled", "Ok", ["Compendium"])); }
        internal async Task WaitForCallsAsync(int expected) { while (Volatile.Read(ref Calls) < expected) await _entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        internal void Release() => _release.TrySetResult();
    }
    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
    private sealed class RedirectServer : IAsyncDisposable
    {
        private readonly TcpListener _listener; private readonly Task _loop; private int _requests; internal int TargetCalls;
        private RedirectServer(TcpListener listener) { _listener = listener; Origin = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"); _loop = Task.Run(LoopAsync); }
        internal Uri Origin { get; }
        internal static RedirectServer Start() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return new RedirectServer(listener); }
        internal async Task<int> WaitForFirstRequestAsync() { while (Volatile.Read(ref _requests) == 0) await Task.Delay(5); return Volatile.Read(ref _requests); }
        private async Task LoopAsync()
        {
            try { while (true) { using TcpClient client = await _listener.AcceptTcpClientAsync(); using NetworkStream stream = client.GetStream(); byte[] request = new byte[8192]; int read = await stream.ReadAsync(request); string first = Encoding.ASCII.GetString(request, 0, read).Split("\r\n")[0]; bool target = first.Contains(" /target ", StringComparison.Ordinal); if (target) Interlocked.Increment(ref TargetCalls); else Interlocked.Increment(ref _requests); byte[] reply = Encoding.ASCII.GetBytes(target ? "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" : "HTTP/1.1 302 Found\r\nLocation: /target\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); await stream.WriteAsync(reply); } }
            catch (ObjectDisposedException) { } catch (SocketException) { }
        }
        public async ValueTask DisposeAsync() { _listener.Stop(); await _loop; }
    }
}
