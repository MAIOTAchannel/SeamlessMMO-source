using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GatewayServer.ZoneManager.V1;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using StackExchange.Redis;
using Zone.ZoneManager.V1;

if (args.Length != 3) throw new ArgumentException("Expected .NET assembly, C++ executable and Redis connection.");
const string active = "test-active-credential";
const string recovery = "test-recovery-credential";
const string validator = "test-validation-credential";
const string session = "comparison-session";
const string credential = "X-Zone-Outbox-Lease-Credential";
const string validationCredential = "X-Zone-Outbox-Lease-Validator-Credential";
const int port = 17060;
string prefix = "zm-compare-" + Guid.NewGuid().ToString("N");
using var redis = await ConnectionMultiplexer.ConnectAsync(args[2]);
var db = redis.GetDatabase();
var endpoint = redis.GetEndPoints().Single();
var redisServer = redis.GetServer(endpoint);

async Task Clear()
{
    await foreach (var key in redisServer.KeysAsync(db.Database, prefix + ":*"))
        await db.KeyDeleteAsync(key);
}

try
{
    const string connectionError = "It was not possible to connect to the redis server(s). Error connecting right now.";
    foreach (var (options, message) in new[] {
        ("", connectionError),
        ("connectTimeout=300,connectRetry=1,abortConnect=false,syncTimeout=400",
            "The message timed out in the backlog attempting to send because no connection became available (400ms)"),
    })
    {
        foreach (bool cpp in new[] { false, true }) await ColdStart(cpp, options, message);
        Console.WriteLine($"PASS Redis cold start {(options.Length == 0 ? "defaults" : options)}");
    }
    foreach (bool cpp in new[] { false, true })
    {
        int one = await ColdStart(cpp, "connectTimeout=300,connectRetry=1,syncTimeout=5000", connectionError, blackhole: true);
        int three = await ColdStart(cpp, "connectTimeout=300,connectRetry=3,syncTimeout=5000", connectionError, blackhole: true);
        Equal(true, one > 0, "cold start attempts to connect");
        Equal(3 * one, three, "cold start honors connectRetry against a silent TCP endpoint");
        Console.WriteLine($"PASS Redis silent endpoint and retry count {(cpp ? "C++" : "C#")} ({one}, {three} connections)");
    }

    foreach (bool durable in new[] { false, true })
    {
        await Clear();
        var reference = await Exercise(false, durable);
        await Clear();
        var candidate = await Exercise(true, durable);
        if (!reference.Keys.SequenceEqual(candidate.Keys)) throw new Exception("Different comparison coverage.");
        foreach (var (step, expected) in reference)
        {
            Equal(expected, candidate[step], step);
            Console.WriteLine($"PASS {(durable ? "Redis" : "InMemory")} {step}");
        }
    }

    foreach (bool cppWriter in new[] { false, true })
    {
        await Clear();
        string zoneId;
        JsonObject lease;
        using (var writer = await Start(cppWriter, true))
        {
            var registration = await writer.Zone.RegisterAsync(Register());
            Equal(true, registration.Success, "handoff register");
            zoneId = registration.ZoneId;
            await writer.Gateway.GetZoneAsync(new(), MetadataFor(1));
            lease = Lease(zoneId);
            var acquired = await writer.Lease("acquire", lease, credential, active);
            Equal("Acquired", acquired.Body!["Outcome"]!.GetValue<string>(), "handoff acquire");
            PutProof(lease, acquired.Body!);
        }
        using (var reader = await Start(!cppWriter, true))
        {
            var topology = await reader.Gateway.GetRuntimeZoneTopologyAsync(new());
            Equal(zoneId, topology.Zones.Single().ManagerZoneId, "handoff topology");
            Equal(true, (await reader.Zone.UpdateStatusAsync(new() { ZoneGeneration = 1, PlayerCount = 4 },
                new Metadata { { "zone-id", zoneId } })).Accepted, "handoff heartbeat");
            Equal(1, (await reader.Gateway.ReleaseZoneAsync(new() { SessionId = session }, MetadataFor(1))).Released, "handoff release reservation");
            var proof = await reader.Lease("validate", lease, validationCredential, validator);
            Equal("Valid", proof.Body!["Outcome"]!.GetValue<string>(), "handoff validates existing lease");
            var released = await reader.Lease("release", WithoutProof(lease), credential, active,
                lease["FencingToken"]!.GetValue<string>());
            Equal("Released", released.Body!["Outcome"]!.GetValue<string>(), "handoff releases existing lease");
        }
        Console.WriteLine($"PASS Redis handoff {(cppWriter ? "C++ to C#" : "C# to C++")}");
    }

    foreach (bool mixed in new[] { false, true })
    {
        await Clear();
        using var left = await Start(true, true);
        using var right = await Start(!mixed, true, port + 3);
        var replies = await Task.WhenAll(left.Zone.RegisterAsync(Register()).ResponseAsync,
            right.Zone.RegisterAsync(Register()).ResponseAsync);
        var winner = replies.Single(reply => reply.Success);
        Equal(1L, winner.ZoneGeneration, "concurrent registration generation");
        foreach (var reader in new[] { left, right })
        {
            var topology = (await reader.Gateway.GetRuntimeZoneTopologyAsync(new())).Zones.Single();
            Equal(winner.ZoneId, topology.ManagerZoneId, "concurrent registration persisted ID");
            Equal(1L, topology.Generation, "concurrent registration persisted generation");
        }
        Console.WriteLine($"PASS Redis simultaneous registration {(mixed ? "C# and C++" : "two C++ processes")}");
    }
}
finally { await Clear(); }

async Task<int> ColdStart(bool cpp, string options, string message, bool blackhole = false)
{
    // Reserve an isolated endpoint. It either refuses connections or accepts TCP without speaking Redis.
    using var unused = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    unused.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
    if (blackhole) unused.Listen(16);
    int redisPort = ((System.Net.IPEndPoint)unused.LocalEndPoint!).Port;
    int listenPort = port + 4;
    var info = LaunchInfo(cpp, true, listenPort);
    info.Environment["ZONE_REGISTRY_REDIS_CONNECTION"] = $"127.0.0.1:{redisPort}" +
        (options.Length == 0 ? "" : "," + options);
    info.RedirectStandardError = true;
    info.RedirectStandardOutput = true;
    using var process = Process.Start(info)!;
    try
    {
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        // The sync timeout is 5 s in the silent-endpoint cases. Startup must use the smaller connect timeout.
        var exit = process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(blackhole ? 4 : 15));
        using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(300) };
        while (!exit.IsCompleted)
        {
            try
            {
                using var response = await client.GetAsync($"http://127.0.0.1:{listenPort}/");
                throw new Exception($"Unavailable Redis must prevent the listener from starting: {response.StatusCode}");
            }
            catch (HttpRequestException) { }
            await Task.WhenAny(exit, Task.Delay(25));
        }
        await exit;
        Equal(134, process.ExitCode, "cold start exit code");
        Equal(false, (await stdout).Contains("Now listening"), "cold start never reports readiness");
        var diagnostic = (await stderr).Split('\n')[0];
        if (!diagnostic.StartsWith("Unhandled exception. StackExchange.Redis.RedisConnectionException: " + message,
            StringComparison.Ordinal))
            throw new Exception($"Unexpected cold start diagnostic: {diagnostic}");
        int connections = 0;
        while (blackhole && unused.Poll(0, SelectMode.SelectRead))
        {
            using var accepted = unused.Accept();
            ++connections;
        }
        return connections;
    }
    finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
}

async Task<Dictionary<string, string>> Exercise(bool cpp, bool durable)
{
    using var server = await Start(cpp, durable);
    var steps = new Dictionary<string, string>();
    void Record(string name, object value) => steps.Add(name, value.ToString()!);
    Record("root", await server.Http.GetStringAsync("/"));
    foreach (var (label, data) in new[] {
        ("incomplete gRPC frame", "0000000002ff"),
        ("trailing gRPC data", "00000000000000000000"),
        ("compressed gRPC without encoding", "010000000100"),
        ("invalid gRPC flag", "020000000100"),
        ("invalid protobuf payload", "0000000001ff"),
    })
        Record(label, await server.MalformedRegister(data));
    const int grpcLimit = 4 * 1024 * 1024;
    foreach (bool textMode in new[] { false, true })
    {
        var encoding = textMode ? "text" : "binary";
        var allowed = await server.RegisterAtSize(grpcLimit, textMode);
        Equal("200/accepted by transport", allowed, "4 MiB gRPC request");
        Record($"gRPC {encoding} exactly 4 MiB", allowed);
        var denied = await server.RegisterAtSize(grpcLimit + 1, textMode);
        Equal("200/ResourceExhausted/Received message exceeds the maximum configured message size.", denied,
            "over-limit gRPC response");
        Record($"gRPC {encoding} 4 MiB plus one byte", denied);
    }

    RegisterReply registration = await server.Zone.RegisterAsync(Register());
    Equal(true, registration.Success, "register");
    Equal(true, Regex.IsMatch(registration.ZoneId, "^[0-9a-f]{32}$"), "zone ID format");
    string id = registration.ZoneId;
    Record("register generation", registration.ZoneGeneration);
    Record("duplicate runtime", (await server.Zone.RegisterAsync(Register())).Success);
    Record("invalid host", (await server.Zone.RegisterAsync(new() { ZoneName = "x", Port = 1, AdvertiseHost = "bad" })).Success);
    var metadata = new Metadata { { "zone-id", id } };
    var heartbeat = new UpdateStatusRequest { PlayerCount = 2, ZoneGeneration = registration.ZoneGeneration, SnapshotSequence = 1 };
    heartbeat.ActiveSessionIds.Add("active-one");
    heartbeat.ActiveSessionIds.Add("active-two");
    Record("heartbeat and replay", $"{(await server.Zone.UpdateStatusAsync(heartbeat, metadata)).Accepted}/{(await server.Zone.UpdateStatusAsync(heartbeat, metadata)).Accepted}");
    var selected = await server.Gateway.GetZoneAsync(new(), MetadataFor(1));
    Equal(id, selected.Zone.ZoneId, "selected ID");
    Record("GetZone", $"{selected.Found}/{selected.Zone.ZoneName}/{selected.Zone.Ip}/{selected.Zone.Port}");
    Record("invalid fence", (await server.Gateway.GetZoneAsync(new(), new Metadata { { "zone-query-version", "3" } })).Found);
    Record("release and replay", $"{(await server.Gateway.ReleaseZoneAsync(new() { SessionId = session }, MetadataFor(1))).Released}/{(await server.Gateway.ReleaseZoneAsync(new() { SessionId = session }, MetadataFor(1))).Released}");
    var topology = (await server.Gateway.GetRuntimeZoneTopologyAsync(new())).Zones.Single();
    Equal(id, topology.ManagerZoneId, "topology ID");
    Record("runtime topology", $"{topology.RuntimeZoneId}/{topology.Generation}/{topology.ZoneName}/{topology.Ip}/{topology.Port}");
    Record("drain", Normalize(await server.Json(HttpMethod.Post, $"/api/zones/{id}/drain"), id));
    Record("query during drain", (await server.Gateway.GetZoneAsync(new(), MetadataFor(2))).Found);
    Record("drain status", Normalize(await server.Json(HttpMethod.Get, $"/api/zones/{id}/drain"), id));
    Record("undrain", Normalize(await server.Json(HttpMethod.Post, $"/api/zones/{id}/undrain"), id));
    Record("query after undrain", (await server.Gateway.GetZoneAsync(new(), MetadataFor(3))).Found);
    Record("zone listing", Normalize(await server.Json(HttpMethod.Get, "/api/zones"), id));
    if (durable)
    {
        string[] paths = ["/internal/zone-outbox-leases/acquire", "/INTERNAL/ZONE-OUTBOX-LEASES/ACQUIRE/",
            "/%69nternal/zone-outbox-leases/acqui%72e"];
        foreach (var path in paths)
        {
            var status = await server.OversizedLease(path);
            Equal("403", status, "oversized lease body");
            Record($"lease rejects oversized headers before reading body ({path})", status);
        }
        var lease = Lease(id);
        var acquired = await server.Lease("acquire", lease, credential, active, exactBodyBytes: 4096);
        Equal("Acquired", acquired.Body!["Outcome"]!.GetValue<string>(), "acquire");
        Record("lease acquire with 4096-byte body", Normalize(acquired, id));
        Record("lease replay", Normalize(await server.Lease("acquire", lease, credential, active), id));
        Record("lease wrong secret", Normalize(await server.Lease("acquire", lease, credential, recovery), id));
        string token = acquired.Body["FencingToken"]!.ToString();
        var renewed = await server.Lease("renew", lease, credential, active, token);
        Record("lease renew", Normalize(renewed, id));
        PutProof(lease, renewed.Body!);
        Record("lease validate", Normalize(await server.Lease("validate", lease, validationCredential, validator), id));
        Record("lease check", Normalize(await server.Lease("check", lease, credential, active), id));
        Record("lease validation wrong secret", Normalize(await server.Lease("validate", lease, validationCredential, active), id));
        Record("Redis key types and contents", await RedisState(id));
        var release = await server.Lease("release", WithoutProof(lease), credential, active, token);
        Record("lease release", Normalize(release, id));
        Record("lease validate after release", Normalize(await server.Lease("validate", lease, validationCredential, validator), id));
    }
    else
    {
        Record("lease routes absent in InMemory", Normalize(await server.Lease("acquire", Lease(id), credential, active), id));
    }
    await Task.Delay(TimeSpan.FromSeconds(16));
    Record("TTL topology", (await server.Gateway.GetRuntimeZoneTopologyAsync(new())).Zones.Count);
    Record("TTL listing and explicit cleanup", Normalize(await server.Json(HttpMethod.Get, "/api/zones"), id));
    var next = await server.Zone.RegisterAsync(Register());
    Record("TTL re-registration lineage", $"{next.Success}/{next.ZoneId == id}/{next.ZoneGeneration}");
    if (durable) Record("Redis state after TTL and re-registration", await RedisState(id));
    return steps;
}

async Task<string> RedisState(string zoneId)
{
    string Canonical(string text)
    {
        if (!text.StartsWith('{')) return text.Replace(zoneId, "<zone>");
        var obj = JsonNode.Parse(text)!.AsObject();
        obj.Remove("e");
        return new JsonObject(obj.OrderBy(pair => pair.Key)
            .Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone()))).ToJsonString()
            .Replace(zoneId, "<zone>");
    }
    string identity = await db.HashKeysAsync(prefix + ":{zone-registry}:outbox-leases") is { Length: 1 } keys
        ? keys[0].ToString() : "";
    string Alias(string text) => text.Replace(zoneId, "<zone>").Replace(identity.Length == 0 ? "<unused>" : identity, "<identity>");
    var rows = new List<string>();
    await foreach (var key in redisServer.KeysAsync(db.Database, prefix + ":*"))
    {
        var type = await db.KeyTypeAsync(key);
        string value = type switch
        {
            RedisType.Hash => string.Join("|", (await db.HashGetAllAsync(key)).Select(x =>
                Alias(x.Name.ToString()) + "=" + Canonical(x.Value.ToString())).Order()),
            RedisType.SortedSet => string.Join("|", (await db.SortedSetRangeByRankAsync(key)).Select(x => Alias(x.ToString())).Order()),
            RedisType.String => (await db.StringGetAsync(key)).ToString(),
            _ => throw new Exception("Unexpected Redis type " + type),
        };
        rows.Add(key.ToString()[(prefix.Length + 1)..] + " " + type + " " + value);
    }
    return string.Join("\n", rows.Order());
}

ProcessStartInfo LaunchInfo(bool cpp, bool durable, int listenPort)
{
    var info = new ProcessStartInfo(cpp ? args[1] : "dotnet") { UseShellExecute = false };
    if (!cpp) info.ArgumentList.Add(args[0]);
    info.Environment["Logging__LogLevel__Microsoft.AspNetCore"] = "Warning";
    info.Environment["ZONEMANAGER_GRPC_PORT"] = listenPort.ToString();
    info.Environment["ZONE_REGISTRY_STORE"] = durable ? "redis" : "memory";
    info.Environment["ZONE_REGISTRY_PREFIX"] = prefix;
    info.Environment["ZONE_REGISTRY_REDIS_CONNECTION"] = args[2];
    info.Environment["ZONE_OUTBOX_LEASE_ACTIVE_SECRET"] = active;
    info.Environment["ZONE_OUTBOX_LEASE_RECOVERY_SECRET"] = recovery;
    info.Environment["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = validator;
    return info;
}

async Task<Server> Start(bool cpp, bool durable, int listenPort = port)
{
    var server = new Server(Process.Start(LaunchInfo(cpp, durable, listenPort))!, $"http://127.0.0.1:{listenPort}");
    try
    {
        for (int i = 0; i < 100; i++)
        {
            if (server.Process.HasExited) throw new Exception($"Server exited {server.Process.ExitCode}.");
            try
            {
                if ((await server.Http.GetStringAsync("/")).Contains("ZoneManagerServer")) return server;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100);
        }
        throw new TimeoutException("ZoneManager readiness.");
    }
    catch { server.Dispose(); throw; }
}

static RegisterRequest Register() => new() { ZoneName = "compare", Port = 19050, RuntimeZoneId = 42 };
static Metadata MetadataFor(long version) => new() { { "session-id", session },
    { "ownership-fencing-token", "9007199254740993" }, { "zone-query-version", version.ToString() } };
static JsonObject Lease(string id) => new()
{
    ["HolderId"] = "a0000000000000000000000000000001", ["RequestId"] = "b0000000000000000000000000000001",
    ["ZoneId"] = id, ["RuntimeGeneration"] = 1, ["UserId"] = "compare-user", ["SessionEpoch"] = 7,
    ["PlacementId"] = "ABCD0000-0000-0000-0000-000000000001", ["Mode"] = "Active", ["TtlMilliseconds"] = 5000,
};
static void PutProof(JsonObject lease, JsonObject reply)
{
    lease.Remove("TtlMilliseconds");
    lease["FencingToken"] = reply["FencingToken"]!.ToString();
    lease["ExpiresUnixMilliseconds"] = reply["ExpiresUnixMilliseconds"]!.DeepClone();
}
static JsonObject WithoutProof(JsonObject lease)
{
    var result = lease.DeepClone().AsObject();
    result.Remove("FencingToken");
    result.Remove("ExpiresUnixMilliseconds");
    result["TtlMilliseconds"] = 5000;
    return result;
}
static string Normalize((int Status, JsonObject? Body) response, string zoneId)
{
    static void Scrub(JsonNode? node)
    {
        if (node is JsonArray array) foreach (var child in array) Scrub(child);
        else if (node is JsonObject obj)
        {
            foreach (string key in new[] { "ExpiresUnixMilliseconds", "generatedAtUtc", "expiresInSec" }) obj.Remove(key);
            foreach (var pair in obj) Scrub(pair.Value);
        }
    }
    var body = response.Body?.DeepClone();
    Scrub(body);
    return response.Status + " " + body?.ToJsonString().Replace(zoneId, "<zone>");
}
static void Equal<T>(T expected, T actual, string step)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{step}: expected {expected}, actual {actual}");
}

sealed class Server : IDisposable
{
    public Process Process { get; }
    public HttpClient Http { get; }
    public GatewayAndZoneManager.GatewayAndZoneManagerClient Gateway { get; }
    public ZoneAndZoneManager.ZoneAndZoneManagerClient Zone { get; }
    private readonly GrpcChannel channel;

    public Server(Process process, string url)
    {
        Process = process;
        Http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(5) };
        channel = GrpcChannel.ForAddress(url, new GrpcChannelOptions { HttpHandler = new GrpcWebHandler(new HttpClientHandler()), HttpVersion = System.Net.HttpVersion.Version11, HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact });
        Gateway = new(channel);
        Zone = new(channel);
    }

    public async Task<string> MalformedRegister(string data)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/zone.zone_manager.v1.ZoneAndZoneManager/Register")
        {
            Content = new ByteArrayContent(Convert.FromHexString(data)),
        };
        request.Content.Headers.ContentType = new("application/grpc-web+proto");
        using var response = await Http.SendAsync(request);
        return $"{(int)response.StatusCode}/{response.Headers.GetValues("grpc-status").Single()}/" +
            Uri.UnescapeDataString(response.Headers.GetValues("grpc-message").Single());
    }

    public Task<(int, JsonObject?)> Json(HttpMethod method, string path) => Send(new(method, path));

    public async Task<string> OversizedLease(string path)
    {
        using var socket = new TcpClient();
        var url = Http.BaseAddress!;
        await socket.ConnectAsync(url.Host, url.Port);
        var stream = socket.GetStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST {path} HTTP/1.1\r\nHost: {url.Authority}\r\nContent-Length: 4097\r\nContent-Type: application/json\r\n\r\n"),
            timeout.Token);
        using var reader = new StreamReader(stream);
        return (await reader.ReadLineAsync(timeout.Token))!.Split(' ')[1];
    }

    public async Task<string> RegisterAtSize(int size, bool textMode)
    {
        var transport = new CaptureHttpStatus();
        using var limited = GrpcChannel.ForAddress(Http.BaseAddress!, new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(textMode ? GrpcWebMode.GrpcWebText : GrpcWebMode.GrpcWeb, transport),
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        });
        var request = new RegisterRequest { ZoneName = new string('x', size - 5) };
        if (request.CalculateSize() != size) throw new Exception("Unexpected protobuf field overhead.");
        try
        {
            var reply = await new ZoneAndZoneManager.ZoneAndZoneManagerClient(limited).RegisterAsync(request,
                deadline: DateTime.UtcNow.AddSeconds(10));
            return reply.Success ? "unexpected zone registration" : $"{transport.Status}/accepted by transport";
        }
        catch (RpcException error) { return $"{transport.Status}/{error.StatusCode}/{error.Status.Detail}"; }
    }

    private sealed class CaptureHttpStatus : DelegatingHandler
    {
        public int Status { get; private set; }

        public CaptureHttpStatus() : base(new HttpClientHandler()) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            Status = (int)response.StatusCode;
            return response;
        }
    }

    public Task<(int Status, JsonObject? Body)> Lease(string action, JsonObject body, string header, string secret,
        string? token = null, int? exactBodyBytes = null)
    {
        string json = body.ToJsonString();
        if (exactBodyBytes is int size)
            json += new string(' ', size - Encoding.UTF8.GetByteCount(json));
        var message = new HttpRequestMessage(HttpMethod.Post, "/internal/zone-outbox-leases/" + action)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        message.Headers.Add(header, secret);
        if (token is not null) message.Headers.Add("X-Zone-Outbox-Fencing-Token", token);
        return Send(message);
    }

    private async Task<(int Status, JsonObject? Body)> Send(HttpRequestMessage message)
    {
        using (message)
        using (var response = await Http.SendAsync(message))
        {
            var raw = await response.Content.ReadAsStringAsync();
            return ((int)response.StatusCode, string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw)!.AsObject());
        }
    }

    public void Dispose()
    {
        channel.Dispose();
        Http.Dispose();
        if (!Process.HasExited)
        {
            using var signal = Process.Start("kill", $"-TERM {Process.Id}");
            signal!.WaitForExit();
            if (!Process.WaitForExit(7000))
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit();
            }
        }
        Process.Dispose();
    }
}
