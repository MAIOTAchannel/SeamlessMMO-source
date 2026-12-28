using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Auth.V1;
using Backend.Shared;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Microsoft.Data.Sqlite;

if (args.Length != 2) throw new ArgumentException("Expected a reference DLL and a C++ executable.");
var runner = new Comparison(args[0], args[1]);
await runner.RunAsync();

sealed class Comparison(string reference, string executable)
{
    private const string Secret = "comparison-signing-key";
    private const string Username = "AuthFixture_01";
    private const string Password = "compare-test-only";
    private const string BadPassword = "compare-test-wrong";
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private readonly string directory = Path.Combine("/build/auth-ref", "run-" + Guid.NewGuid().ToString("N"));
    private readonly SortedDictionary<string, string> expected = new();
    private static readonly string[] AuthMetrics =
    [
        "auth_operation_duration_seconds", "auth_operations_total", "auth_pbkdf2_duration_seconds",
        "auth_route_metrics_version", "auth_sqlite_operation_duration_seconds", "auth_users_total"
    ];

    public async Task RunAsync()
    {
        Directory.CreateDirectory(directory);
        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        int port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        try
        {
            string refDb = Path.Combine(directory, "reference.db");
            string cppDb = Path.Combine(directory, "cpp.db");
            Issued byReference = await RunServer(true, refDb, port, Scenario, compareAudit: true);
            Issued byCpp = await RunServer(false, cppDb, port, Scenario, compareAudit: true);

            await RunServer(false, refDb, port,
                endpoint => Interoperate(endpoint, byReference, "C# DB → C++"));
            await RunServer(true, cppDb, port,
                endpoint => Interoperate(endpoint, byCpp, "C++ DB → C#"));
            Console.WriteLine($"PASS {expected.Count} reference comparisons and both interoperability directions");
            await RunServer(true, refDb, port, VerifyReceiveBoundaries);
            await RunServer(false, cppDb, port, VerifyReceiveBoundaries);
            Console.WriteLine("PASS protobuf receive boundary in C# and C++ (binary and text)");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<bool> VerifyReceiveBoundaries(Endpoint endpoint)
    {
        const int maximum = 4 * 1024 * 1024;
        foreach (bool text in new[] { false, true })
        {
            string type = text ? "application/grpc-web-text" : "application/grpc-web";
            foreach (int size in new[] { maximum, maximum + 1 })
            {
                var validWire = new ValidateTokenRequest { AuthToken = new string('A', size - 5) }.ToByteArray();
                Check(validWire.Length == size, "fixture serializes to the stated protobuf size");
                var frame = new byte[5 + size];
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), size);
                validWire.CopyTo(frame, 5);
                byte[] transport = text ? System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(frame)) : frame;
                using var body = new ByteArrayContent(transport);
                body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
                using var request = new HttpRequestMessage(HttpMethod.Post, "/auth.v1.AuthService/ValidateToken") { Content = body };
                request.Headers.Accept.ParseAdd(type);
                using var response = await endpoint.Http.SendAsync(request);
                string label = $"{(endpoint.IsReference ? "C#" : "C++")} {type}, protobuf {size} bytes";
                Check(response.StatusCode == HttpStatusCode.OK, $"{label}: HTTP {(int)response.StatusCode}");
                if (size > maximum)
                {
                    Check(response.Headers.GetValues("grpc-status").Single() == "8" &&
                          response.Headers.GetValues("grpc-message").Single() == "Received message exceeds the maximum configured message size.",
                        $"{label}: RESOURCE_EXHAUSTED");
                }
                else
                {
                    byte[] reply = text
                        ? DecodeGrpcWebText(await response.Content.ReadAsStringAsync())
                        : await response.Content.ReadAsByteArrayAsync();
                    Check(reply.AsSpan().EndsWith("grpc-status: 0\r\n"u8), $"{label}: accepted");
                }
                Console.WriteLine($"PASS {label}");
            }
        }
        return true;
    }

    private static byte[] DecodeGrpcWebText(string text)
    {
        using var bytes = new MemoryStream();
        for (int cursor = 0; cursor < text.Length;)
        {
            int padding = text.IndexOf('=', cursor);
            int end = padding < 0 ? text.Length : cursor + ((padding - cursor) / 4 + 1) * 4;
            bytes.Write(Convert.FromBase64String(text[cursor..end]));
            cursor = end;
        }
        return bytes.ToArray();
    }

    private async Task<T> RunServer<T>(bool isReference, string database, int port, Func<Endpoint, Task<T>> action,
        bool compareAudit = false)
    {
        var start = new ProcessStartInfo(isReference ? "dotnet" : executable)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        if (isReference) start.ArgumentList.Add(reference);
        start.Environment["AUTH_ENVIRONMENT"] = "Production";
        start.Environment["AUTH_TLS_TERMINATED_BY_PROXY"] = "true";
        start.Environment["AUTH_TOKEN_SECRET"] = Secret;
        start.Environment["AUTH_DB_PATH"] = database;
        start.Environment["AUTH_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        // Use the production-style wildcard listener, exercised by an IPv4 client.
        start.Environment["AUTH_BIND_LOOPBACK_ONLY"] = "false";

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start AuthServer.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var endpoint = new Endpoint($"http://127.0.0.1:{port}", isReference, database);
        bool completed = false;
        try
        {
            using var readiness = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                if (process.HasExited) throw new InvalidOperationException($"Server exited {process.ExitCode}.");
                try
                {
                    using var reply = await endpoint.Http.GetAsync("/readyz", readiness.Token);
                    if (reply.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException) { }
                await Task.Delay(40, readiness.Token);
            }
            T result = await action(endpoint);
            completed = true;
            return result;
        }
        catch
        {
            if (process.HasExited)
            {
                Console.Error.WriteLine(await stdout);
                Console.Error.WriteLine(await stderr);
            }
            throw;
        }
        finally
        {
            if (!process.HasExited)
            {
                using var signal = Process.Start("kill", $"-TERM {process.Id}");
                if (signal is not null) await signal.WaitForExitAsync();
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await process.WaitForExitAsync(shutdown.Token); }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                    throw;
                }
                Check(process.ExitCode == 0, $"SIGTERM exit was {process.ExitCode}");
            }
            if (completed && compareAudit) Audit(endpoint, await stdout);
        }
    }

    private async Task<Issued> Scenario(Endpoint endpoint)
    {
        var register = await Rpc(endpoint, "register", endpoint.Client.RegisterAsync(
            new RegisterRequest { Username = Username, Password = Password }), reply =>
            Shape(reply.Success, reply.Error));
        var registered = IssuedToken(register.Success, register.UserId, register.AuthToken, register.ExpiresAtUnix);

        var duplicate = await Rpc(endpoint, "duplicate register (NOCASE)", endpoint.Client.RegisterAsync(
            new RegisterRequest { Username = Username.ToLowerInvariant(), Password = Password }), reply =>
            Shape(reply.Success, reply.UserId, reply.AuthToken, reply.ExpiresAtUnix, reply.Error));
        Check(!duplicate.Success && duplicate.Error == "Username is already taken.", "duplicate rejection");

        var login = await Rpc(endpoint, "login", endpoint.Client.LoginAsync(
            new LoginRequest { Username = Username.ToLowerInvariant(), Password = Password }), reply =>
            Shape(reply.Success, reply.Error));
        var issued = IssuedToken(login.Success, login.UserId, login.AuthToken, login.ExpiresAtUnix);
        Check(registered.Id == issued.Id && registered.Session != issued.Session, "new login session");

        await Validate(endpoint, "ValidateToken success", issued.Token, issued);
        var now = DateTimeOffset.UtcNow;
        string expired = AuthTokenCodec.IssueV3(issued.Id, Username, Guid.NewGuid(), now.AddHours(-2),
            TimeSpan.FromHours(1), Secret);
        await Validate(endpoint, "ValidateToken expired", expired, null);
        int signatureStart = issued.Token.LastIndexOf('.') + 1;
        string tampered = issued.Token[..signatureStart] +
            (issued.Token[signatureStart] == 'A' ? 'B' : 'A') + issued.Token[(signatureStart + 1)..];
        await Validate(endpoint, "ValidateToken tampered", tampered, null);
        string foreign = AuthTokenCodec.IssueV3(issued.Id, Username, Guid.NewGuid(), now,
            TimeSpan.FromHours(1), "different-comparison-key");
        await Validate(endpoint, "ValidateToken another secret", foreign, null);
        await CompareWireErrors(endpoint);
        await CheckUnavailableDatabase(endpoint);

        for (int attempt = 1; attempt <= 11; ++attempt)
        {
            // A different username on the final attempt proves the IP-wide limit.
            string name = attempt == 11 ? "AnotherUser" : Username;
            var denied = await Rpc(endpoint, attempt == 1 ? "wrong password" : $"failed login {attempt}",
                endpoint.Client.LoginAsync(new LoginRequest { Username = name, Password = BadPassword }),
                reply => Shape(reply.Success, reply.UserId, reply.AuthToken, reply.ExpiresAtUnix, reply.Error));
            Check(!denied.Success && denied.Error == (attempt == 11 ? "Too many attempts. Try again later."
                : "Invalid username or password."), $"login threshold at attempt {attempt}");
        }

        for (int attempt = 1; attempt <= 20; ++attempt)
        {
            var denied = await Rpc(endpoint, $"failed register {attempt}", endpoint.Client.RegisterAsync(
                new RegisterRequest { Username = "!" }), reply =>
                Shape(reply.Success, reply.UserId, reply.AuthToken, reply.ExpiresAtUnix, reply.Error));
            Check(!denied.Success && denied.Error == (attempt == 20 ? "Too many attempts. Try again later."
                : "Username must be 3-32 characters."), $"register threshold at attempt {attempt}");
        }

        await Http(endpoint, "/", "AuthServer gRPC is running.");
        await Http(endpoint, "/healthz", "\"ok\"");
        await Http(endpoint, "/readyz", "\"ready\"");
        using (var stats = await endpoint.Http.GetAsync("/api/auth/stats"))
        {
            var body = JsonDocument.Parse(await stats.Content.ReadAsStringAsync()).RootElement;
            Check(body.EnumerateObject().Count() == 2 && body.GetProperty("userCount").GetInt64() == 1 &&
                (DateTimeOffset.UtcNow - body.GetProperty("generatedAtUtc").GetDateTimeOffset()).Duration() <
                TimeSpan.FromSeconds(30), "stats values and UTC time");
            Compare(endpoint, "/api/auth/stats", Shape(Headers(stats), body.GetProperty("userCount").GetInt64()));
        }
        using (var metrics = await endpoint.Http.GetAsync("/metrics"))
        {
            Check(metrics.IsSuccessStatusCode, "Metrics must be available");
            string[] lines = (await metrics.Content.ReadAsStringAsync()).Split('\n');
            string[] families = lines.Where(line => line.StartsWith("# TYPE auth_"))
                .Select(line => line.Split(' ')[2]).Order().ToArray();
            Check(families.SequenceEqual(AuthMetrics), "six auth metric families");
            string[] values = lines.Where(line => line.StartsWith("auth_") || line.StartsWith("# HELP auth_") ||
                line.StartsWith("# TYPE auth_")).Select(line =>
                line.Contains("_sum{") || line.Contains("_sum ") || line.Contains("_bucket{")
                    ? line[..line.LastIndexOf(' ')] : line.TrimEnd()).Order().ToArray();
            Compare(endpoint, "/metrics", Shape(Headers(metrics), values));
        }
        using (var preflight = new HttpRequestMessage(HttpMethod.Options, "/auth.v1.AuthService/Login"))
        {
            preflight.Headers.Add("Origin", "https://example.invalid");
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type,x-grpc-web");
            using var reply = await endpoint.Http.SendAsync(preflight);
            Compare(endpoint, "CORS preflight", Shape(Headers(reply), await reply.Content.ReadAsStringAsync()));
        }
        using (var call = endpoint.Client.RegisterAsync(new RegisterRequest { Username = "ProxyTest", Password = Password },
            new CallOptions(headers: new Metadata { { "x-forwarded-for", "203.0.113.9" } })))
        {
            var reply = await call.ResponseAsync;
            Check(reply.Error == "Too many attempts. Try again later.", "untrusted forwarding cannot bypass lockout");
            Compare(endpoint, "untrusted forwarding does not bypass lockout", Shape(reply.Error, endpoint.LastGrpcHeaders));
        }
        return issued;
    }

    private async Task CompareWireErrors(Endpoint endpoint)
    {
        (string Label, string Bytes, string Code, string Message)[] cases =
        [
            ("empty frame", "", "13", "Incomplete message."),
            ("single-byte frame", "00", "13", "Incomplete message."),
            ("truncated payload", "000000000278", "13", "Incomplete message."),
            ("extra frame", "00000000000000000000", "13", "Additional data after the message received."),
            ("compressed frame without encoding", "0100000000", "13",
                "Request did not include grpc-encoding value with compressed message."),
            ("invalid frame flag", "0200000000", "2", "Exception was thrown by handler."),
            ("invalid protobuf", "00000000010f", "2", "Exception was thrown by handler."),
        ];
        foreach (var (label, bytes, code, message) in cases)
        {
            using var content = new ByteArrayContent(Convert.FromHexString(bytes));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc-web");
            using var response = await endpoint.Http.PostAsync("/auth.v1.AuthService/Login", content);
            var body = await response.Content.ReadAsByteArrayAsync();
            Check(response.StatusCode == HttpStatusCode.OK && body.Length == 0 &&
                response.Headers.GetValues("grpc-status").Single() == code &&
                response.Headers.GetValues("grpc-message").Single() == message, label);
            Compare(endpoint, label, Shape(Headers(response), code, message, body.Length));
        }
    }

    private async Task CheckUnavailableDatabase(Endpoint endpoint)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = endpoint.Database,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await db.OpenAsync();
        using var statement = db.CreateCommand();
        statement.CommandText = "ALTER TABLE users RENAME TO unavailable_users;";
        await statement.ExecuteNonQueryAsync();
        try
        {
            using var health = await endpoint.Http.GetAsync("/healthz");
            using var readiness = await endpoint.Http.GetAsync("/readyz");
            Check(health.IsSuccessStatusCode && readiness.StatusCode == HttpStatusCode.ServiceUnavailable,
                "Database failure leaves liveness up and makes readiness fail");
            Compare(endpoint, "/readyz with unavailable database",
                Shape(Headers(readiness), await readiness.Content.ReadAsStringAsync()));

            using var call = endpoint.Client.LoginAsync(new LoginRequest { Username = Username, Password = Password });
            try
            {
                await call.ResponseAsync;
                throw new InvalidOperationException("Expected a gRPC error for an unavailable users table.");
            }
            catch (RpcException error)
            {
                Check(error.StatusCode == StatusCode.Unknown, "gRPC database error status");
                Compare(endpoint, "gRPC response for database failure",
                    Shape((int)error.StatusCode, error.Status.Detail, endpoint.LastGrpcHeaders));
            }
        }
        finally
        {
            statement.CommandText = "ALTER TABLE unavailable_users RENAME TO users;";
            await statement.ExecuteNonQueryAsync();
        }
    }

    private void Audit(Endpoint endpoint, string stdout)
    {
        var rows = new List<object>();
        foreach (string line in stdout.Split('\n').Where(line => line.StartsWith("{\"seamlessEvent\":true")))
        {
            Check(!line.Contains(Password) && !line.Contains(BadPassword), "password excluded from audit");
            using var json = JsonDocument.Parse(line);
            var row = json.RootElement;
            Check(row.GetProperty("seamlessEvent").GetBoolean() &&
                  Guid.TryParseExact(row.GetProperty("eventId").GetString(), "D", out _) &&
                  row.GetProperty("ts").GetDateTimeOffset().Offset == TimeSpan.Zero, "audit envelope format");
            var normalized = new SortedDictionary<string, string>();
            foreach (var field in row.EnumerateObject())
            {
                if (field.Name is "seamlessEvent" or "eventId" or "ts" or "serverId") continue;
                string value = field.Value.GetString() ?? "";
                if (field.Name is "userId" or "playerId")
                    value = Regex.IsMatch(value, "^[0-9a-f]{32}$") ? "canonical-id" : "unexpected-id";
                else if (field.Name is "expiresAt")
                    value = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).Offset == TimeSpan.Zero ? "utc" : "not-utc";
                else if (field.Name is "retryAfterSeconds")
                    value = int.Parse(value, CultureInfo.InvariantCulture) is >= 890 and <= 900 ? "about-900" : "unexpected-delay";
                normalized.Add(field.Name, value);
            }
            rows.Add(normalized);
        }
        Check(rows.Count == 39, $"39 audit rows, got {rows.Count}");
        Compare(endpoint, "audit envelope, peer formatting and fields", rows);
    }

    private async Task<bool> Interoperate(Endpoint endpoint, Issued sharedDatabase, string label)
    {
        using var call = endpoint.Client.LoginAsync(new LoginRequest { Username = Username, Password = Password });
        var login = await call.ResponseAsync;
        var issued = IssuedToken(login.Success, login.UserId, login.AuthToken, login.ExpiresAtUnix);
        Check(issued.Id == sharedDatabase.Id && issued.Session != sharedDatabase.Session, $"{label} login");
        using var validate = endpoint.Client.ValidateTokenAsync(new ValidateTokenRequest { AuthToken = sharedDatabase.Token });
        var response = await validate.ResponseAsync;
        Check(response.Valid && response.UserId == sharedDatabase.Id && response.ExpiresAtUnix == sharedDatabase.Expires,
            $"{label} peer token validation");
        Console.WriteLine($"PASS {label} login and peer-issued token validation");
        return true;
    }

    private async Task Validate(Endpoint endpoint, string label, string token, Issued? issued)
    {
        var result = await Rpc(endpoint, label, endpoint.Client.ValidateTokenAsync(new ValidateTokenRequest { AuthToken = token }),
            reply => Shape(reply.Valid, reply.UserId == (issued?.Id ?? ""),
                reply.ExpiresAtUnix == (issued?.Expires ?? 0)));
        Check(result.Valid == (issued is not null) && result.UserId == (issued?.Id ?? "") &&
            result.ExpiresAtUnix == (issued?.Expires ?? 0), label);
    }

    private async Task<T> Rpc<T>(Endpoint endpoint, string label, AsyncUnaryCall<T> call, Func<T, object> shape)
    {
        using (call)
        {
            try
            {
                T response = await call.ResponseAsync;
                var status = call.GetStatus();
                Compare(endpoint, label, Shape((int)status.StatusCode, status.Detail, endpoint.LastGrpcHeaders, shape(response)));
                return response;
            }
            catch (RpcException ex)
            {
                throw new InvalidOperationException($"{label}: {(int)ex.StatusCode} {ex.Status.Detail}", ex);
            }
        }
    }

    private async Task Http(Endpoint endpoint, string path, string expectedBody)
    {
        using var reply = await endpoint.Http.GetAsync(path);
        string body = await reply.Content.ReadAsStringAsync();
        Check(reply.StatusCode == HttpStatusCode.OK && body == expectedBody, path);
        Compare(endpoint, path, Shape(Headers(reply), body));
    }

    private static string[] Headers(HttpResponseMessage response)
    {
        string[] fields = ["content-type", "allow", "access-control-allow-origin", "access-control-allow-headers",
            "access-control-allow-methods", "access-control-allow-credentials", "access-control-expose-headers",
            "grpc-encoding", "grpc-accept-encoding", "vary"];
        return [(int)response.StatusCode + "", .. fields.Select(name =>
            response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
                ? name + "=" + string.Join(",", values) : name + "=")];
    }

    private static object[] Shape(params object[] values) => values;

    private void Compare(Endpoint endpoint, string label, object shape)
    {
        string actual = JsonSerializer.Serialize(shape, Json);
        if (endpoint.IsReference) expected.Add(label, actual);
        else
        {
            Check(expected[label] == actual, $"{label}\nC#:  {expected[label]}\nC++: {actual}");
            Console.WriteLine($"PASS {label}");
        }
    }

    private static Issued IssuedToken(bool success, string id, string token, long expiry)
    {
        Check(success && Regex.IsMatch(id, "^[0-9a-f]{32}$") && token.StartsWith("v3.", StringComparison.Ordinal),
            "success with canonical UUID and v3 token");
        Check(AuthTokenCodec.TryValidate(token, Secret, DateTimeOffset.UtcNow, out AuthTokenClaims claims),
            "C# AuthTokenCodec verifies token signature");
        Check(claims.UserId == id && claims.DisplayName == Username && claims.HasStableAuthSessionId &&
              claims.ExpiresAtUtc.ToUnixTimeSeconds() == expiry &&
              claims.ExpiresAtUtc - claims.IssuedAtUtc == TimeSpan.FromHours(24), "v3 claims and expiry");
        return new(id, token, expiry, claims.AuthSessionId);
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed record Issued(string Id, string Token, long Expires, Guid Session);

    private sealed class Endpoint : IDisposable
    {
        private readonly GrpcChannel channel;
        private readonly HeaderRecorder recorder = new();
        public Endpoint(string address, bool isReference, string database)
        {
            Http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10) };
            channel = GrpcChannel.ForAddress(address, new GrpcChannelOptions
            {
                HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, recorder),
                HttpVersion = HttpVersion.Version11,
                HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
                DisposeHttpClient = true
            });
            Client = new AuthService.AuthServiceClient(channel);
            IsReference = isReference;
            Database = database;
        }
        public AuthService.AuthServiceClient Client { get; }
        public HttpClient Http { get; }
        public bool IsReference { get; }
        public string Database { get; }
        public string[] LastGrpcHeaders => recorder.Last;
        public void Dispose()
        {
            channel.Dispose();
            Http.Dispose();
        }
    }

    private sealed class HeaderRecorder() : DelegatingHandler(new HttpClientHandler())
    {
        public string[] Last { get; private set; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            Last = Headers(response);
            return response;
        }
    }
}
