using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Seamless.Progression;
using Xunit;

namespace GatewayServer.Tests;

/// <summary>
/// Unavailable を返す経路ごとに、原因を区別できる診断ログが 1 行だけ出ることを固定する。
/// 返す値と状態の遷移は変えていないので、Outcome も併せて確かめる。
/// </summary>
public sealed class ProgressUnavailableDiagnosticsTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000011";
    private const string Claim = "00000000-0000-0000-0000-000000000012";
    private const string Secret = "test-only-service-secret";
    private const string BodyMarker = "RESPONSE-BODY-MARKER-MUST-NOT-BE-LOGGED";
    private static readonly Regex Line = new(
        @"^\[DBG-PROGRESS-SEND-FAILED\] source=(client|coordinator) cause=[A-Za-z]+ operation=[A-Za-z/\-]+ elapsedMs=\d+( detail=[A-Za-z0-9]+)?$");

    // ---- NormalProgressClient: Unavailable を返す 6 か所 ----

    [Fact]
    public async Task ClientLogsHttpStatusFailure()
    {
        List<string> log = await RunClientAsync(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent(BodyMarker),
        })));
        AssertSingle(log, "client", "HttpStatus", "/api/progress/normal/command", "503");
    }

    [Fact]
    public async Task ClientLogsContentLengthOverLimit()
    {
        List<string> log = await RunClientAsync(new Handler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(BodyMarker)) };
            response.Content.Headers.ContentLength = 1024 * 1024 + 1;
            return Task.FromResult(response);
        }));
        AssertSingle(log, "client", "ContentLengthTooLarge", "/api/progress/normal/command", null);
    }

    [Fact]
    public async Task ClientLogsBodyOverLimitWhenLengthIsUnknown()
    {
        List<string> log = await RunClientAsync(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(new byte[1024 * 1024 + 1])),
        })));
        AssertSingle(log, "client", "BodyTooLarge", "/api/progress/normal/command", null);
    }

    [Fact]
    public async Task ClientLogsResponseValidationFailure()
    {
        // 形は正しい JSON だが、command の応答として成り立たない（Outcome が未知）。
        List<string> log = await RunClientAsync(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new NormalProgressResponse { Outcome = BodyMarker }), Encoding.UTF8, "application/json"),
        })));
        AssertSingle(log, "client", "InvalidResponse", "/api/progress/normal/command", null);
    }

    [Fact]
    public async Task ClientLogsRequestTimeout()
    {
        List<string> log = await RunClientAsync(new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }), TimeSpan.FromMilliseconds(100));
        AssertSingle(log, "client", "Timeout", "/api/progress/normal/command", null);
    }

    [Fact]
    public async Task ClientLogsTransportExceptionTypeWithoutItsMessage()
    {
        List<string> log = await RunClientAsync(new Handler((_, _) => throw new HttpRequestException(BodyMarker)));
        AssertSingle(log, "client", "TransportException", "/api/progress/normal/command", "HttpRequestException");
    }

    [Fact]
    public async Task ClientDoesNotLogOnSuccessOrOnNonUnavailableFailures()
    {
        var log = new List<string>();
        using var ok = Client(new Handler((_, _) => Task.FromResult(Reply(Committed()))), log);
        Assert.Equal("Ok", (await ok.ExecuteAsync(Envelope(), CancellationToken.None)).Outcome);
        Assert.Empty(log);
    }

    [Fact]
    public async Task ClientKeepsItsOutcomeWhenTheDiagnosticSinkThrows()
    {
        using var client = Client(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))), []);
        client.DiagnosticLog = _ => throw new InvalidOperationException("sink failed");
        Assert.Equal("Unavailable", (await client.ExecuteAsync(Envelope(), CancellationToken.None)).Outcome);
    }

    // ---- RemoteProgressCoordinator: 自分で Unavailable に変える経路 ----

    [Fact]
    public async Task CoordinatorLogsAdmissionResponseUnavailable()
    {
        var transport = new FakeTransport { RegisterAsyncImpl = (_, _) => Task.FromResult(new NormalSessionResponse { Outcome = "Unavailable" }) };
        var (coordinator, log) = Coordinator(transport);
        Assert.Equal("Unavailable", (await coordinator.AdmitAsync(Admission(), default)).Outcome);
        AssertSingle(log, "coordinator", "AdmissionResponseUnavailable", "Register", null);
    }

    [Fact]
    public async Task CoordinatorLogsAdmissionTransportException()
    {
        var transport = new FakeTransport { RegisterAsyncImpl = (_, _) => throw new HttpRequestException(BodyMarker) };
        var (coordinator, log) = Coordinator(transport);
        Assert.Equal("Unavailable", (await coordinator.AdmitAsync(Admission(), default)).Outcome);
        AssertSingle(log, "coordinator", "AdmissionTransportException", "Register", "HttpRequestException");
    }

    [Fact]
    public async Task CoordinatorLogsCommandResponseValidationFailure()
    {
        var transport = new FakeTransport();
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        transport.ExecuteAsyncImpl = (request, _) =>
        {
            NormalProgressResponse response = FakeTransport.Ok(request);
            response.Player!.CatalogFingerprint = "other";
            return Task.FromResult(response);
        };
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        AssertSingle(log, "coordinator", "CommandResponseInvalid", "UseItem", null);
    }

    [Fact]
    public async Task CoordinatorLogsCommandSnapshotMismatchAtTheSameRevision()
    {
        var transport = new FakeTransport();
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        transport.ExecuteAsyncImpl = (request, _) =>
        {
            // admission と同じ revision（4）で、中身だけが違う snapshot。
            NormalProgressResponse response = FakeTransport.Ok(request);
            response.Player!.Status = new ProgressStatusSnapshot { Level = 2 };
            return Task.FromResult(response);
        };
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        AssertSingle(log, "coordinator", "CommandSnapshotMismatch", "UseItem", null);
    }

    [Fact]
    public async Task CoordinatorLogsRefreshQueryWithInvalidSnapshot()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] },
            QueryResponse = QueryResponse(5),
        };
        transport.QueryResponse!.Player!.Inventory = [new ProgressInventoryStack { StackId = Guid.NewGuid().ToString("D"), Slot = 24, ItemId = "item", DefinitionVersion = 1, Quantity = 1 }];
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.Equal("Unavailable", await coordinator.RefreshAsync(consumer, 5, (_, _) => Task.FromResult(true), default));
        AssertSingle(log, "coordinator", "RefreshQuerySnapshotInvalid", "RefreshQuery", null);
    }

    [Fact]
    public async Task CoordinatorLogsRefreshQueryUnavailableFromTheTransport()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] },
            QueryResponse = new PlayerQueryResponse { Outcome = "Unavailable" },
        };
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.Equal("Unavailable", await coordinator.RefreshAsync(consumer, 5, (_, _) => Task.FromResult(true), default));
        AssertSingle(log, "coordinator", "RefreshQueryUnavailable", "RefreshQuery", null);
    }

    [Fact]
    public async Task CoordinatorLogsRefreshTransportException()
    {
        var transport = new FakeTransport();
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        transport.OnRead = () => throw new IOException(BodyMarker);
        Assert.Equal("Unavailable", await coordinator.RefreshAsync(consumer, 5, (_, _) => Task.FromResult(true), default));
        AssertSingle(log, "coordinator", "RefreshTransportException", "Refresh", "IOException");
    }

    [Fact]
    public async Task CoordinatorLogsWhenTheTransportReturnsUnavailableForACommand()
    {
        // Progress は HTTP 200 で Unavailable を返すことがある（DB の障害、cutover 中）。その応答は client の検証を通り、
        // client 側にはログが出ないので、coordinator が出す。
        var transport = new FakeTransport { CommandOutcomes = new Queue<string>(["Unavailable"]) };
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        AssertSingle(log, "coordinator", "CommandResponseUnavailable", "UseItem", null);
    }

    [Fact]
    public async Task CoordinatorLogsRefreshReadUnavailable()
    {
        var transport = new FakeTransport();
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        transport.ReadResponse = new() { Outcome = "Unavailable" };
        Assert.Equal("Unavailable", await coordinator.RefreshAsync(consumer, 5, (_, _) => Task.FromResult(true), default));
        AssertSingle(log, "coordinator", "RefreshReadUnavailable", "RefreshRead", null);
    }

    [Fact]
    public async Task CoordinatorLogsRefreshAckUnavailable()
    {
        var transport = new FakeTransport
        {
            ReadResponse = new() { Outcome = "Ok", Events = [new() { OutboxId = "00000000-0000-0000-0000-000000000099", ProgressRevision = 5, EventKind = "Refresh" }] },
            QueryResponse = QueryResponse(5),
            AckResponse = new() { Outcome = "Unavailable" },
        };
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.Equal("Unavailable", await coordinator.RefreshAsync(consumer, 5, (_, _) => Task.FromResult(true), default));
        AssertSingle(log, "coordinator", "RefreshAckUnavailable", "RefreshAck", null);
    }

    [Fact]
    public async Task CoordinatorDoesNotLogForNonUnavailableCommandOutcomes()
    {
        var transport = new FakeTransport { CommandOutcomes = new Queue<string>(["Busy", "Ok"]) };
        var (coordinator, log) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.Equal("Busy", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        Assert.Empty(log);
    }

    [Fact]
    public void FormatKeepsTheLineShapeForHostileOperationText()
    {
        string line = NormalProgressClient.FormatUnavailable("coordinator", "CommandResponseInvalid", "UseItem\n[DBG-FAKE] cause=x", TimeSpan.FromMilliseconds(12));
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain(' ' + "cause=x", line, StringComparison.Ordinal);
        Assert.Equal(1, line.Split("cause=").Length - 1);
        Assert.EndsWith(" elapsedMs=12", line, StringComparison.Ordinal);
    }

    // ---- 現在の挙動の固定: Unavailable の後、同じ key と payload の再送だけが通る ----

    [Fact]
    public async Task AfterUnavailableOnlyTheSameKeyAndPayloadPassesAndEveryOtherCommandIsUnknown()
    {
        var transport = new FakeTransport { CommandOutcomes = new Queue<string>(["Unavailable"]) };
        var (coordinator, _) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        NormalProgressCommand first = Command();
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, first), default)).Outcome);
        Assert.Equal(1, transport.CommandCalls);

        // 別の sequence。
        NormalProgressCommand otherSequence = Command(); otherSequence.Sequence = 10;
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, otherSequence), default)).Outcome);
        // 別の操作（別の sequence）。
        NormalProgressCommand otherOperation = Command(); otherOperation.Operation = "Equip"; otherOperation.Sequence = 11;
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, otherOperation), default)).Outcome);
        // 同じ key（epoch と sequence）で payload だけが違う。
        NormalProgressCommand sameKeyOtherPayload = Command(); sameKeyOtherPayload.SlotIndex = 5;
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, sameKeyOtherPayload), default)).Outcome);
        // ここまで、どれも transport に届いていない。何度繰り返しても固まったままである。
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, otherSequence), default)).Outcome);
        Assert.Equal(1, transport.CommandCalls);

        // 同じ key と payload の再送だけが transport に届き、成功すると解ける。
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        Assert.Equal(2, transport.CommandCalls);
        Assert.Equal("Ok", (await coordinator.ExecuteAsync(new(consumer, otherSequence), default)).Outcome);
        Assert.Equal(3, transport.CommandCalls);
    }

    [Fact]
    public async Task ReplayingTheSameKeyThatFailsAgainKeepsTheSessionFenced()
    {
        var transport = new FakeTransport { CommandOutcomes = new Queue<string>(["Unavailable", "Unavailable"]) };
        var (coordinator, _) = Coordinator(transport);
        RemoteProgressConsumer consumer = (await coordinator.AdmitAsync(Admission(), default)).Consumer!.Value;
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        Assert.Equal("Unavailable", (await coordinator.ExecuteAsync(new(consumer, Command()), default)).Outcome);
        NormalProgressCommand different = Command(); different.Sequence = 10;
        Assert.Equal("Unknown", (await coordinator.ExecuteAsync(new(consumer, different), default)).Outcome);
        Assert.Equal(2, transport.CommandCalls);
    }

    // ---- helpers ----

    private static void AssertSingle(List<string> log, string source, string cause, string operation, string? detail)
    {
        string line = Assert.Single(log);
        Assert.Matches(Line, line);
        Assert.Contains($" source={source} ", line, StringComparison.Ordinal);
        Assert.Contains($" cause={cause} ", line, StringComparison.Ordinal);
        Assert.Contains($" operation={operation} ", line, StringComparison.Ordinal);
        if (detail is null) Assert.DoesNotContain(" detail=", line, StringComparison.Ordinal);
        else Assert.EndsWith($" detail={detail}", line, StringComparison.Ordinal);
        // 応答の本文、例外のメッセージ、秘密、利用者と認証の識別子は出さない。
        foreach (string forbidden in new[] { BodyMarker, Secret, "alice", Auth, Claim })
            Assert.DoesNotContain(forbidden, line, StringComparison.Ordinal);
    }

    private static async Task<List<string>> RunClientAsync(HttpMessageHandler handler, TimeSpan? timeout = null)
    {
        var log = new List<string>();
        using NormalProgressClient client = Client(handler, log, timeout);
        Assert.Equal("Unavailable", (await client.ExecuteAsync(Envelope(), CancellationToken.None)).Outcome);
        return log;
    }

    private static NormalProgressClient Client(HttpMessageHandler handler, List<string> log, TimeSpan? timeout = null)
    {
        var client = new NormalProgressClient(new Uri("http://localhost:7080"), Secret, handler, concurrency: 1, queueCapacity: 1, requestTimeout: timeout);
        client.DiagnosticLog = line => { lock (log) log.Add(line); };
        return client;
    }

    private static (RemoteProgressCoordinator Coordinator, List<string> Log) Coordinator(FakeTransport transport)
    {
        var log = new List<string>();
        var coordinator = new RemoteProgressCoordinator(transport);
        coordinator.DiagnosticLog = line => { lock (log) log.Add(line); };
        return (coordinator, log);
    }

    private static NormalProgressCommandEnvelope Envelope() => new()
    {
        UserId = "alice", SessionEpoch = 1,
        Command = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = 4, Sequence = 9, SlotIndex = 0 },
    };
    private static NormalProgressResponse Committed() => new()
    {
        Outcome = "Ok", Recorded = true, CommandEpoch = 4, NextSequence = 10, ProgressRevision = 1,
        ChangedDomains = ["Inventory"],
        Player = new PlayerSnapshot
        {
            UserId = "alice", ProgressRevision = 1, CatalogVersion = 1, CatalogFingerprint = "fingerprint",
            Status = new ProgressStatusSnapshot { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [],
            Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [],
        },
    };
    private static HttpResponseMessage Reply(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json"),
    };
    private static RemoteProgressAdmissionRequest Admission() => new("alice", Auth, Claim, "gateway-a", 7, 1, "catalog");
    private static NormalProgressCommand Command() => new() { Operation = "UseItem", CommandEpoch = 3, Sequence = 9, ExpectedProgressRevision = 1 };
    private static PlayerSnapshot Snapshot() => new() { UserId = "alice", ProgressRevision = 4, CatalogVersion = 1, CatalogFingerprint = "catalog", Status = new() { Level = 1 }, Inventory = [], Equipment = [], DiscoveredItems = [], Quests = [], LearnedSkillIds = [], SkillLoadout = [], EnemyKills = [] };
    private static PlayerQueryResponse QueryResponse(long revision) { PlayerSnapshot snapshot = Snapshot(); snapshot.ProgressRevision = revision; return new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = snapshot }; }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => action(request, ct);
    }

    private sealed class NonSeekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    private sealed class FakeTransport : IRemoteProgressTransport
    {
        internal NormalSessionResponse RegisterResponse = new() { Outcome = "Ok", SessionEpoch = 2, ConsumerEpoch = 3, CommandEpoch = 3, NextSequence = 9, CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() };
        internal Func<NormalSessionRequest, CancellationToken, Task<NormalSessionResponse>>? RegisterAsyncImpl;
        internal Func<NormalProgressCommandEnvelope, CancellationToken, Task<NormalProgressResponse>>? ExecuteAsyncImpl;
        internal Queue<string> CommandOutcomes = new();
        internal int CommandCalls;
        internal Action? OnRead;
        internal ProgressInvalidationResponse ReadResponse = new() { Outcome = "Ok" };
        internal ProgressInvalidationResponse AckResponse = new() { Outcome = "Ok" };
        internal PlayerQueryResponse? QueryResponse;
        public Task<NormalSessionResponse> RegisterAsync(NormalSessionRequest request, CancellationToken ct) => RegisterAsyncImpl?.Invoke(request, ct) ?? Task.FromResult(RegisterResponse);
        public Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken ct) => Task.FromResult(QueryResponse ?? new PlayerQueryResponse { Outcome = "Ok", CatalogVersion = 1, CatalogFingerprint = "catalog", Player = Snapshot() });
        public Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope request, CancellationToken ct)
        {
            CommandCalls++;
            if (ExecuteAsyncImpl is not null) return ExecuteAsyncImpl(request, ct);
            if (CommandOutcomes.Count == 0) return Task.FromResult(Ok(request));
            string outcome = CommandOutcomes.Dequeue();
            return Task.FromResult(outcome == "Ok" ? Ok(request) : new NormalProgressResponse { Outcome = outcome, CommandEpoch = request.Command.CommandEpoch, NextSequence = request.Command.Sequence, ProgressRevision = 4 });
        }
        internal static NormalProgressResponse Ok(NormalProgressCommandEnvelope request) => new() { Outcome = "Ok", Recorded = true, CommandEpoch = request.Command.CommandEpoch, NextSequence = request.Command.Sequence + 1, ProgressRevision = 4, ChangedDomains = ["Inventory"], Player = Snapshot() };
        public Task<ProgressInvalidationResponse> ReadInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken ct) { OnRead?.Invoke(); return Task.FromResult(ReadResponse); }
        public Task<ProgressInvalidationResponse> AckInvalidationsAsync(ProgressInvalidationRequest request, CancellationToken ct) => Task.FromResult(AckResponse);
    }
}
