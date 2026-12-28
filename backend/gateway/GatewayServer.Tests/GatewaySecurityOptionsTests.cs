using System;
using System.Collections.Generic;
using Backend.Shared;
using GatewayServer;

namespace GatewayServer.Tests;

/// <summary>
/// Gateway の認証境界（docs/system-gap-analysis.md 3.1）。
/// 固定トークン・偽ユーザー ID・不正なゾーン登録が本番相当の構成で通らないことを固定する。
/// </summary>
public class GatewaySecurityOptionsTests
{
    private const string ProductionSecret = "unit-test-production-secret";
    private static readonly DateTimeOffset Now = new(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);

    private static Func<string, string?> Env(params (string Key, string Value)[] values)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in values)
            map[key] = value;

        return name => map.TryGetValue(name, out string? value) ? value : null;
    }

    private static GatewaySecurityOptions ProductionOptions(params (string Key, string Value)[] extra)
    {
        var values = new List<(string, string)>
        {
            ("GATEWAY_ENVIRONMENT", "Production"),
            ("AUTH_TOKEN_SECRET", ProductionSecret),
            ("GATEWAY_SERVER_SECRET", "unit-test-server-secret"),
            ("GATEWAY_CONNECTION_KEY", "unit-test-connection-key"),
            ("GATEWAY_PROGRESS_MODE", "remote"),
            ("PROGRESS_SERVICE_ADDRESS", "https://progress.example.test/"),
            ("PROGRESS_SERVICE_SECRET", "unit-test-progress-secret"),
            ("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET", "unit-test-validator-secret"),
            ("ZONE_TRANSFER_HANDOFF_SECRET", "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA="),
            ("GATEWAY_REALTIME_STORE", "redis"),
            ("GATEWAY_REDIS_CONNECTION_STRING", "localhost:6379"),
        };
        values.AddRange(extra);
        return GatewaySecurityOptions.FromEnvironment(Env(values.ToArray()));
    }

    private static GatewaySecurityOptions DevelopmentOptions(params (string Key, string Value)[] extra)
    {
        var values = new List<(string, string)>
        {
            ("GATEWAY_ENVIRONMENT", "Development"),
            ("GATEWAY_PROGRESS_MODE", "remote"),
            ("PROGRESS_SERVICE_ADDRESS", "https://progress.example.test/"),
            ("PROGRESS_SERVICE_SECRET", "unit-test-progress-secret"),
            ("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET", "unit-test-validator-secret"),
            ("ZONE_TRANSFER_HANDOFF_SECRET", "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA="),
            ("GATEWAY_REALTIME_STORE", "redis"),
            ("GATEWAY_REDIS_CONNECTION_STRING", "localhost:6379"),
        };
        values.AddRange(extra);
        return GatewaySecurityOptions.FromEnvironment(Env(values.ToArray()));
    }

    [Fact]
    public void DevTokenFallback_IsDisabledByDefaultEvenInDevelopment()
    {
        GatewaySecurityOptions options = DevelopmentOptions();

        Assert.False(options.AllowDevTokenFallback);
        Assert.False(options.TryAuthenticate(
            GatewaySecurityOptions.DevFallbackToken, "victim", Now, out string userId));
        Assert.Equal(string.Empty, userId);
    }

    [Fact]
    public void DevTokenFallback_CanBeEnabledOnlyInDevelopment()
    {
        GatewaySecurityOptions options = DevelopmentOptions(("GATEWAY_ALLOW_DEV_TOKEN", "true"));

        Assert.True(options.AllowDevTokenFallback);
        Assert.True(options.TryAuthenticate(
            GatewaySecurityOptions.DevFallbackToken, "bot-1", Now, out string userId));
        Assert.Equal("bot-1", userId);
    }

    [Fact]
    public void DevTokenFallback_IsRejectedAtStartupOutsideDevelopment()
    {
        var exception = Assert.Throws<GatewaySecurityConfigurationException>(() =>
            ProductionOptions(("GATEWAY_ALLOW_DEV_TOKEN", "true")));

        Assert.Contains("GATEWAY_ALLOW_DEV_TOKEN", exception.Message);
    }

    [Theory]
    [InlineData("AUTH_TOKEN_SECRET")]
    [InlineData("GATEWAY_SERVER_SECRET")]
    [InlineData("GATEWAY_CONNECTION_KEY")]
    public void DevelopmentDefaultSecrets_AreRejectedOutsideDevelopment(string missingVariable)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GATEWAY_ENVIRONMENT"] = "Production",
            ["AUTH_TOKEN_SECRET"] = ProductionSecret,
            ["GATEWAY_SERVER_SECRET"] = "unit-test-server-secret",
            ["GATEWAY_CONNECTION_KEY"] = "unit-test-connection-key",
            ["GATEWAY_PROGRESS_MODE"] = "remote",
            ["PROGRESS_SERVICE_ADDRESS"] = "https://progress.example.test/",
            ["PROGRESS_SERVICE_SECRET"] = "unit-test-progress-secret",
            ["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"] = "unit-test-validator-secret",
            ["ZONE_TRANSFER_HANDOFF_SECRET"] = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=",
            ["GATEWAY_REALTIME_STORE"] = "redis",
            ["GATEWAY_REDIS_CONNECTION_STRING"] = "localhost:6379",
        };
        values.Remove(missingVariable);

        var exception = Assert.Throws<GatewaySecurityConfigurationException>(() =>
            GatewaySecurityOptions.FromEnvironment(
                name => values.TryGetValue(name, out string? value) ? value : null));

        Assert.Contains(missingVariable, exception.Message);
    }

    [Fact]
    public void UnsetEnvironment_DefaultsToProductionAndRefusesDevDefaults()
    {
        Assert.Throws<GatewaySecurityConfigurationException>(() =>
            GatewaySecurityOptions.FromEnvironment(Env()));
    }

    [Fact]
    public void ProductionOptions_AcceptOnlySignedTokens()
    {
        GatewaySecurityOptions options = ProductionOptions();

        Assert.False(options.TryAuthenticate(
            GatewaySecurityOptions.DevFallbackToken, "victim", Now, out _));
        Assert.False(options.TryAuthenticate("not-a-token", "victim", Now, out _));
        Assert.False(options.TryAuthenticate(string.Empty, "victim", Now, out _));
        Assert.False(options.TryAuthenticate(null, "victim", Now, out _));

        string token = AuthTokenCodec.Issue("user-42", Now, TimeSpan.FromHours(1), ProductionSecret);
        Assert.True(options.TryAuthenticate(token, "user-42", Now, out string userId));
        Assert.Equal("user-42", userId);
    }

    [Fact]
    public void SignedDisplayName_IsExposedOnlyFromTheToken()
    {
        GatewaySecurityOptions options = ProductionOptions();
        string token = AuthTokenCodec.Issue("user-42", "勇者Alice", Now, TimeSpan.FromHours(1), ProductionSecret);

        Assert.True(options.TryAuthenticate(token, "user-42", Now, out string userId, out string displayName));
        Assert.Equal("user-42", userId);
        Assert.Equal("勇者Alice", displayName);
    }

    [Fact]
    public void RemoteAuthenticationAcceptsOnlySignedV3MetadataWithoutRawToken()
    {
        GatewaySecurityOptions options = ProductionOptions(
            ("GATEWAY_PROGRESS_MODE", "remote"),
            ("PROGRESS_SERVICE_ADDRESS", "https://progress:7080/"),
            ("PROGRESS_SERVICE_SECRET", "unit-test-progress-secret"),
            ("GATEWAY_REALTIME_STORE", "redis"),
            ("GATEWAY_REDIS_CONNECTION_STRING", "localhost:6379"));
        Guid session = Guid.Parse("00000000-0000-0000-0000-000000000071");
        string v3 = AuthTokenCodec.IssueV3("user-42", "Alice", session, Now, TimeSpan.FromHours(1), ProductionSecret);
        string v2 = AuthTokenCodec.Issue("user-42", "Alice", Now, TimeSpan.FromHours(1), ProductionSecret);

        Assert.True(options.TryAuthenticateRemote(v3, "user-42", Now, out RemoteProgressAuthMetadata metadata));
        Assert.Equal("user-42", metadata.UserId);
        Assert.Equal(session.ToString("D"), metadata.AuthSessionId);
        Assert.Equal("Alice", metadata.DisplayName);
        Assert.False(options.TryAuthenticateRemote(v2, "user-42", Now, out _));
        Assert.False(options.TryAuthenticateRemote(GatewaySecurityOptions.DevFallbackToken, "user-42", Now, out _));
        Assert.Equal(GatewayProgressMode.Remote, options.ProgressMode);
        Assert.Equal("https://progress:7080/", options.ProgressServiceAddress!.AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("legacy")]
    [InlineData("tradeproof")]
    [InlineData("something-else")]
    public void ProgressModeRejectsMissingAndNonRemoteValues(string? mode)
    {
        Assert.Throws<GatewaySecurityConfigurationException>(() => ProductionOptions(("GATEWAY_PROGRESS_MODE", mode)));
    }

    [Theory]
    [InlineData("http://progress:7080/")]
    [InlineData("https://progress.example.test/path")]
    public void RemoteModeValidatesItsOwnProgressOrigin(string address)
    {
        Assert.Throws<GatewaySecurityConfigurationException>(() => ProductionOptions(
            ("GATEWAY_PROGRESS_MODE", "remote"), ("PROGRESS_SERVICE_ADDRESS", address), ("PROGRESS_SERVICE_SECRET", "test"),
            ("GATEWAY_REALTIME_STORE", "redis"), ("GATEWAY_REDIS_CONNECTION_STRING", "localhost:6379")));
    }

    [Fact]
    public void RemoteModeRejectsMemoryRealtimeOwnership()
    {
        Assert.Throws<GatewaySecurityConfigurationException>(() => ProductionOptions(
            ("GATEWAY_PROGRESS_MODE", "remote"), ("PROGRESS_SERVICE_ADDRESS", "https://progress.example.test/"),
            ("PROGRESS_SERVICE_SECRET", "test"), ("GATEWAY_REALTIME_STORE", "memory")));
    }

    [Fact]
    public void RemoteModeRequiresTheDedicatedZoneOutboxValidatorCredential()
    {
        var exception = Assert.Throws<GatewaySecurityConfigurationException>(() => GatewaySecurityOptions.FromEnvironment(Env(
            ("GATEWAY_ENVIRONMENT", "Production"), ("AUTH_TOKEN_SECRET", ProductionSecret),
            ("GATEWAY_SERVER_SECRET", "unit-test-server-secret"), ("GATEWAY_CONNECTION_KEY", "unit-test-connection-key"),
            ("GATEWAY_PROGRESS_MODE", "remote"), ("PROGRESS_SERVICE_ADDRESS", "https://progress.example.test/"),
            ("PROGRESS_SERVICE_SECRET", "test"), ("GATEWAY_REALTIME_STORE", "redis"),
            ("GATEWAY_REDIS_CONNECTION_STRING", "localhost:6379"))));

        Assert.Contains("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET", exception.Message);
    }

    [Theory]
    [InlineData("unit-test-progress-secret")]
    [InlineData(ProductionSecret)]
    [InlineData("unit-test-server-secret")]
    [InlineData("unit-test-connection-key")]
    public void RemoteModeRejectsAReusedZoneOutboxValidatorCredential(string reusedSecret)
    {
        var exception = Assert.Throws<GatewaySecurityConfigurationException>(() => ProductionOptions(
            ("GATEWAY_PROGRESS_MODE", "remote"), ("PROGRESS_SERVICE_ADDRESS", "https://progress.example.test/"),
            ("PROGRESS_SERVICE_SECRET", "unit-test-progress-secret"), ("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET", reusedSecret),
            ("GATEWAY_REALTIME_STORE", "redis"), ("GATEWAY_REDIS_CONNECTION_STRING", "localhost:6379")));

        Assert.Contains("ZONE_OUTBOX_LEASE_VALIDATOR_SECRET", exception.Message);
        Assert.DoesNotContain(reusedSecret, exception.Message);
    }

    [Fact]
    public void RemoteModeRequiresASeparateCanonicalTransferHandoffSecret()
    {
        var values = new Dictionary<string,string>(StringComparer.Ordinal)
        {
            ["GATEWAY_ENVIRONMENT"]="Production",["AUTH_TOKEN_SECRET"]=ProductionSecret,["GATEWAY_SERVER_SECRET"]="unit-test-server-secret",
            ["GATEWAY_CONNECTION_KEY"]="unit-test-connection-key",["GATEWAY_PROGRESS_MODE"]="remote",["PROGRESS_SERVICE_ADDRESS"]="https://progress.example.test/",
            ["PROGRESS_SERVICE_SECRET"]="unit-test-progress-secret",["ZONE_OUTBOX_LEASE_VALIDATOR_SECRET"]="unit-test-validator-secret",
            ["GATEWAY_REALTIME_STORE"]="redis",["GATEWAY_REDIS_CONNECTION_STRING"]="localhost:6379"
        };
        var missing=Assert.Throws<GatewaySecurityConfigurationException>(()=>GatewaySecurityOptions.FromEnvironment(name=>values.TryGetValue(name,out string? value)?value:null));
        Assert.Contains("ZONE_TRANSFER_HANDOFF_SECRET",missing.Message);
        values["PROGRESS_SERVICE_SECRET"]="AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";
        values["ZONE_TRANSFER_HANDOFF_SECRET"]=values["PROGRESS_SERVICE_SECRET"];
        var reused=Assert.Throws<GatewaySecurityConfigurationException>(()=>GatewaySecurityOptions.FromEnvironment(name=>values.TryGetValue(name,out string? value)?value:null));
        Assert.Contains("ZONE_TRANSFER_HANDOFF_SECRET",reused.Message);
    }

    [Fact]
    public void LegacyToken_RemainsValidWithAnEmptyDisplayName()
    {
        string token = AuthTokenCodec.Issue("user-42", Now, TimeSpan.FromHours(1), ProductionSecret);

        Assert.True(AuthTokenCodec.TryValidate(token, ProductionSecret, Now,
            out string userId, out string displayName, out _));
        Assert.Equal("user-42", userId);
        Assert.Equal(string.Empty, displayName);
    }

    [Fact]
    public void TamperedDisplayNameToken_IsRejected()
    {
        string token = AuthTokenCodec.Issue("user-42", "Alice", Now, TimeSpan.FromHours(1), ProductionSecret);
        string[] parts = token.Split('.');
        char replacement = parts[1][0] == 'A' ? 'B' : 'A';
        parts[1] = replacement + parts[1][1..];

        Assert.False(AuthTokenCodec.TryValidate(string.Join('.', parts), ProductionSecret, Now,
            out _, out _, out _));
    }

    [Fact]
    public void UserId_ComesFromTheTokenSubjectAndNotFromTheClaim()
    {
        GatewaySecurityOptions options = ProductionOptions();
        string token = AuthTokenCodec.Issue("real-user", Now, TimeSpan.FromHours(1), ProductionSecret);

        // 別ユーザーを名乗る要求は拒否する。
        Assert.False(options.TryAuthenticate(token, "someone-else", Now, out _));

        // 申告が無い場合はトークンの subject を採用する。
        Assert.True(options.TryAuthenticate(token, string.Empty, Now, out string userId));
        Assert.Equal("real-user", userId);
    }

    [Fact]
    public void ExpiredOrTamperedTokens_AreRejected()
    {
        GatewaySecurityOptions options = ProductionOptions();

        string expired = AuthTokenCodec.Issue("user-42", Now.AddHours(-2), TimeSpan.FromHours(1), ProductionSecret);
        Assert.False(options.TryAuthenticate(expired, "user-42", Now, out _));

        string foreign = AuthTokenCodec.Issue("user-42", Now, TimeSpan.FromHours(1), "some-other-secret");
        Assert.False(options.TryAuthenticate(foreign, "user-42", Now, out _));
    }

    [Fact]
    public void ZoneRegistration_RequiresTheConfiguredServerSecret()
    {
        GatewaySecurityOptions options = ProductionOptions();

        Assert.True(options.MatchesServerSecret("unit-test-server-secret"));
        Assert.False(options.MatchesServerSecret(GatewaySecurityOptions.DevServerSecret));
        Assert.False(options.MatchesServerSecret("unit-test-server-secre"));
        Assert.False(options.MatchesServerSecret(string.Empty));
        Assert.False(options.MatchesServerSecret(null));
    }

    [Fact]
    public void LogSummary_NeverContainsSecrets()
    {
        GatewaySecurityOptions options = ProductionOptions();
        string summary = options.DescribeForLog();

        Assert.DoesNotContain(ProductionSecret, summary);
        Assert.DoesNotContain("unit-test-server-secret", summary);
        Assert.DoesNotContain("unit-test-connection-key", summary);
    }
}
