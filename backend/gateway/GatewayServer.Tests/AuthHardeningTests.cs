using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using AuthServer;
using Backend.Shared;

namespace GatewayServer.Tests;

/// <summary>
/// 認証エンドポイントのブルートフォース対策・監査ログ・TLS 必須化
/// （docs/system-gap-analysis.md 3.2）。
/// </summary>
public class AuthHardeningTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);

    private static Func<string, string?> Env(params (string Key, string Value)[] values)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in values)
            map[key] = value;

        return name => map.TryGetValue(name, out string? value) ? value : null;
    }

    [Fact]
    public void RateLimiter_LocksOutAfterTheConfiguredFailureCount()
    {
        var limiter = new LoginRateLimiter(
            maxFailures: 3, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15));

        Assert.False(limiter.RecordFailure("ip:1.2.3.4", Now));
        Assert.False(limiter.RecordFailure("ip:1.2.3.4", Now.AddSeconds(1)));
        Assert.False(limiter.IsBlocked("ip:1.2.3.4", Now.AddSeconds(1), out _));

        Assert.True(limiter.RecordFailure("ip:1.2.3.4", Now.AddSeconds(2)));
        Assert.True(limiter.IsBlocked("ip:1.2.3.4", Now.AddSeconds(3), out TimeSpan retryAfter));
        Assert.InRange(retryAfter, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void RateLimiter_ReleasesTheKeyWhenTheLockoutExpires()
    {
        var limiter = new LoginRateLimiter(
            maxFailures: 2, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15));

        limiter.RecordFailure("ip:1.2.3.4", Now);
        limiter.RecordFailure("ip:1.2.3.4", Now);

        Assert.True(limiter.IsBlocked("ip:1.2.3.4", Now.AddMinutes(14), out _));
        Assert.False(limiter.IsBlocked("ip:1.2.3.4", Now.AddMinutes(16), out _));
    }

    [Fact]
    public void RateLimiter_ForgetsFailuresOlderThanTheWindow()
    {
        var limiter = new LoginRateLimiter(
            maxFailures: 3, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15));

        limiter.RecordFailure("ip:1.2.3.4", Now);
        limiter.RecordFailure("ip:1.2.3.4", Now.AddMinutes(1));

        // 最初の 2 件は window から外れるため、6 分後の失敗ではロックしない。
        Assert.False(limiter.RecordFailure("ip:1.2.3.4", Now.AddMinutes(7)));
        Assert.False(limiter.IsBlocked("ip:1.2.3.4", Now.AddMinutes(7), out _));
    }

    [Fact]
    public void RateLimiter_ClearsFailuresOnSuccess()
    {
        var limiter = new LoginRateLimiter(
            maxFailures: 3, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15));

        limiter.RecordFailure("ip:1.2.3.4", Now);
        limiter.RecordFailure("ip:1.2.3.4", Now);
        limiter.RecordSuccess("ip:1.2.3.4", Now);

        Assert.Equal(0, limiter.TrackedKeyCount);
        Assert.False(limiter.RecordFailure("ip:1.2.3.4", Now));
    }

    [Fact]
    public void RateLimiter_KeepsTrackedKeysBounded()
    {
        var limiter = new LoginRateLimiter(
            maxFailures: 3, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15), maxTrackedKeys: 32);

        for (int i = 0; i < 500; i++)
            limiter.RecordFailure($"ip:10.0.0.{i}", Now.AddSeconds(i));

        Assert.InRange(limiter.TrackedKeyCount, 1, 32);
    }

    [Fact]
    public void RateLimiter_SeparatesIpAndUsernameKeys()
    {
        var limiter = new LoginRateLimiter(
            maxFailures: 2, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15));

        string usernameKey = "user:player1";
        limiter.RecordFailure(usernameKey, Now);
        limiter.RecordFailure(usernameKey, Now);

        Assert.True(limiter.IsBlocked(usernameKey, Now, out _));
        Assert.False(limiter.IsBlocked("ip:1.2.3.4", Now, out _));
    }

    [Fact]
    public void AuditLog_RedactsPasswordsTokensAndCookies()
    {
        const string password = "correct horse battery staple";
        const string token = "v1.abcdef.ghijkl";
        const string cookie = "session=deadbeef";

        string line = AuthEventLog.Format(
            "auth.login",
            "success",
            new[]
            {
                new KeyValuePair<string, string?>("username", "player1"),
                new KeyValuePair<string, string?>("password", password),
                new KeyValuePair<string, string?>("authToken", token),
                new KeyValuePair<string, string?>("cookie", cookie),
            },
            Now);

        Assert.False(AuthEventLog.ContainsAny(line, password, token, cookie));
        Assert.Contains(AuthEventLog.Redacted, line);
        Assert.Contains("player1", line);
        Assert.DoesNotContain("\n", line);
    }

    [Fact]
    public void AuditLog_KeepsOneEventPerLine()
    {
        string line = AuthEventLog.Format(
            "auth.login",
            "failure",
            new[] { new KeyValuePair<string, string?>("username", "evil\nauth.login\ruser") },
            Now);

        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("\r", line);
    }

    [Fact]
    public void AuditLog_EmitsSeamlessV1EnvelopeWithFractionalUtcTimestamp()
    {
        string line = AuthEventLog.Format(
            "auth.login",
            "success",
            new[]
            {
                new KeyValuePair<string, string?>("userId", "player-42"),
                new KeyValuePair<string, string?>("username", "hero"),
            },
            Now);

        using var doc = System.Text.Json.JsonDocument.Parse(line);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("seamlessEvent").GetBoolean());
        Assert.Equal("seamless.v1", root.GetProperty("eventSchema").GetString());
        Assert.True(Guid.TryParseExact(root.GetProperty("eventId").GetString(), "D", out _));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z$", root.GetProperty("ts").GetString()!);
        Assert.Equal("normal", root.GetProperty("level").GetString());
        Assert.Equal("auth", root.GetProperty("source").GetString());
        Assert.Equal("auth.login", root.GetProperty("event").GetString());
        Assert.Equal("success", root.GetProperty("outcome").GetString());
        Assert.Equal("player-42", root.GetProperty("playerId").GetString());
    }

    [Fact]
    public void TokenValidation_AuditsSuccessAndFailure()
    {
        const string secret = "unit-test-validation-secret";
        const string remoteIp = "ip:ipv4:127.0.0.1";
        string token = AuthTokenCodec.Issue("user-42", Now, TimeSpan.FromHours(1), secret);
        var events = new List<(string EventName, string Outcome, (string Key, string? Value)[] Fields)>();

        void Capture(
            string eventName,
            string outcome,
            params (string Key, string? Value)[] fields)
            => events.Add((eventName, outcome, fields));

        AuthTokenValidationResult success = AuthTokenValidation.ValidateAndAudit(
            token, secret, Now, remoteIp, Capture);
        AuthTokenValidationResult failure = AuthTokenValidation.ValidateAndAudit(
            "invalid-token", secret, Now, remoteIp, Capture);

        Assert.True(success.Valid);
        Assert.Equal("user-42", success.UserId);
        Assert.False(failure.Valid);
        Assert.Collection(
            events,
            entry =>
            {
                Assert.Equal("auth.validate", entry.EventName);
                Assert.Equal("success", entry.Outcome);
                Assert.Contains(entry.Fields, field => field == ("remoteIp", remoteIp));
                Assert.Contains(entry.Fields, field => field == ("userId", "user-42"));
            },
            entry =>
            {
                Assert.Equal("auth.validate", entry.EventName);
                Assert.Equal("failure", entry.Outcome);
                Assert.Contains(entry.Fields, field => field == ("remoteIp", remoteIp));
                Assert.DoesNotContain(entry.Fields, field => field.Key == "userId");
            });
    }

    [Fact]
    public void TokenValidation_RejectsMalformedIssuedTimeWithValidSignature()
    {
        const string secret = "unit-test-validation-secret";
        string expiresUnix = Now.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string token = CreateSignedToken($"user-42|not-a-unix-time|{expiresUnix}", secret);

        Assert.False(AuthTokenCodec.TryValidate(token, secret, Now, out _, out _));
    }

    [Fact]
    public void Options_RejectDevelopmentTokenSecretOutsideDevelopment()
    {
        var exception = Assert.Throws<AuthServerConfigurationException>(() =>
            AuthServerOptions.FromEnvironment(Env(
                ("AUTH_ENVIRONMENT", "Production"),
                ("AUTH_TLS_TERMINATED_BY_PROXY", "true"))));

        Assert.Contains("AUTH_TOKEN_SECRET", exception.Message);
    }

    [Fact]
    public void Options_RejectPlaintextHttpOutsideDevelopment()
    {
        var exception = Assert.Throws<AuthServerConfigurationException>(() =>
            AuthServerOptions.FromEnvironment(Env(
                ("AUTH_ENVIRONMENT", "Production"),
                ("AUTH_TOKEN_SECRET", "unit-test-production-secret"))));

        Assert.Contains("AUTH_TLS", exception.Message);
    }

    [Fact]
    public void Options_AcceptTlsTerminatedByProxy()
    {
        AuthServerOptions options = AuthServerOptions.FromEnvironment(Env(
            ("AUTH_ENVIRONMENT", "Production"),
            ("AUTH_TOKEN_SECRET", "unit-test-production-secret"),
            ("AUTH_TLS_TERMINATED_BY_PROXY", "true")));

        Assert.True(options.RequireHttps);
        Assert.True(options.TlsTerminatedByProxy);
        Assert.False(options.UsesInProcessTls);
        Assert.DoesNotContain("unit-test-production-secret", options.DescribeForLog());
    }

    [Fact]
    public void Options_DevelopmentDefaultsToPlaintext()
    {
        AuthServerOptions options = AuthServerOptions.FromEnvironment(Env(
            ("AUTH_ENVIRONMENT", "Development")));

        Assert.False(options.RequireHttps);
        Assert.Equal(AuthServerOptions.DefaultPort, options.HttpPort);
    }

    [Fact]
    public void UsernameKey_IsCaseInsensitiveAndNamespaced()
    {
        Assert.Equal("user:player1", AuthRateLimitKeys.BuildUsernameKey(" Player1 "));
        Assert.Equal(string.Empty, AuthRateLimitKeys.BuildUsernameKey("   "));
        Assert.Equal(string.Empty, AuthRateLimitKeys.BuildUsernameKey(null));
    }

    [Fact]
    public void RemoteKey_DropsThePortAndCannotBeSpoofedByAUsername()
    {
        Assert.Equal("ip:ipv4:127.0.0.1", AuthRateLimitKeys.BuildRemoteKey("ipv4:127.0.0.1:54321"));
        Assert.Equal(AuthRateLimitKeys.UnknownRemoteKey, AuthRateLimitKeys.BuildRemoteKey(null));
        Assert.Equal(AuthRateLimitKeys.UnknownRemoteKey, AuthRateLimitKeys.BuildRemoteKey("  "));

        // ユーザー名由来のキーは必ず "user:" 接頭辞になるため、IP 側の集計とは衝突しない。
        Assert.StartsWith(AuthRateLimitKeys.UsernamePrefix, AuthRateLimitKeys.BuildUsernameKey("ip:1.2.3.4"));
    }

    private static string CreateSignedToken(string payload, string secret)
    {
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload);
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payloadBytes);
        return $"v1.{ToBase64Url(payloadBytes)}.{ToBase64Url(signature)}";
    }

    private static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
