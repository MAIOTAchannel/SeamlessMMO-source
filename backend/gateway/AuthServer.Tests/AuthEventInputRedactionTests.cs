using System.Text.Json;
using Auth.V1;
using AuthServer;
using Grpc.Core;
using Xunit;

namespace AuthServer.Tests;

/// <summary>
/// 失敗・形式エラー・レート制限の監査行に、利用者が入力したユーザー名（パスワードの打ち間違いを含みうる）が載らないことを確かめる。
/// </summary>
public sealed class AuthEventInputRedactionTests : IDisposable
{
    private const string TypedSecret = "typed-in-username-field-9f3c";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "seamless-auth-redaction-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _lines = [];
    private readonly AuthGrpcService _service;

    public AuthEventInputRedactionTests()
    {
        Directory.CreateDirectory(_directory);
        var store = new UserStore(Path.Combine(_directory, "auth.db"));
        store.EnsureCreated();
        _service = new AuthGrpcService(
            store,
            new string('k', 64),
            TimeSpan.FromMinutes(5),
            loginLimiter: new LoginRateLimiter(maxFailures: 1, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15)),
            registerLimiter: new LoginRateLimiter(maxFailures: 2, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15)),
            eventSink: _lines.Add);
    }

    [Fact]
    public async Task LoginFailureAndRateLimitDoNotLogTypedUsername()
    {
        var context = new FakeServerCallContext("ipv4:10.0.0.5:5555");
        Assert.False((await _service.Login(new LoginRequest { Username = TypedSecret, Password = "wrong" }, context)).Success);
        Assert.False((await _service.Login(new LoginRequest { Username = TypedSecret, Password = "wrong" }, context)).Success);

        Assert.Equal(["failure", "rate_limited"], Outcomes("auth.login"));
        AssertNoTypedInput();
    }

    [Fact]
    public async Task RegisterFormatErrorDuplicateAndRateLimitDoNotLogTypedUsername()
    {
        var context = new FakeServerCallContext("ipv4:10.0.0.6:5555");
        Assert.True((await _service.Register(new RegisterRequest { Username = "dupuser", Password = "correct-password-1" }, context)).Success);
        Assert.False((await _service.Register(new RegisterRequest { Username = TypedSecret + " bad\n", Password = "x" }, context)).Success);
        Assert.False((await _service.Register(new RegisterRequest { Username = "dupuser", Password = "correct-password-1" }, context)).Success);
        Assert.False((await _service.Register(new RegisterRequest { Username = TypedSecret, Password = "correct-password-1" }, context)).Success);

        Assert.Equal(["success", "invalid_format", "duplicate_username", "rate_limited"], Outcomes("auth.register"));
        AssertNoTypedInput();
        // 成功行は確定したアカウントの userId を残す。
        using JsonDocument success = JsonDocument.Parse(_lines[0]);
        Assert.False(string.IsNullOrEmpty(success.RootElement.GetProperty("userId").GetString()));
        foreach (string line in _lines.Skip(1))
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            Assert.False(doc.RootElement.TryGetProperty("username", out _));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string[] Outcomes(string eventName) => _lines
        .Select(line => JsonDocument.Parse(line).RootElement)
        .Where(root => root.GetProperty("event").GetString() == eventName)
        .Select(root => root.GetProperty("outcome").GetString()!)
        .ToArray();

    private void AssertNoTypedInput()
    {
        Assert.NotEmpty(_lines);
        foreach (string line in _lines)
            Assert.DoesNotContain(TypedSecret, line, StringComparison.Ordinal);
    }

    private sealed class FakeServerCallContext(string peer) : ServerCallContext
    {
        private readonly Metadata _headers = new();
        private readonly Metadata _trailers = new();
        protected override string MethodCore => "/auth.v1.AuthService/Test";
        protected override string HostCore => "localhost";
        protected override string PeerCore => peer;
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore => _headers;
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore => _trailers;
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
