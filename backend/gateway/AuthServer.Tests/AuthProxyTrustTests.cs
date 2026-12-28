using System.Net;
using AuthServer;
using Xunit;

public sealed class AuthProxyTrustTests
{
    [Fact]
    public void EmptyValueMeansNoTrustedProxy()
    {
        AuthProxyTrust trust = AuthProxyTrust.Parse(null);
        Assert.True(trust.IsEmpty);
        Assert.False(trust.IsTrusted(IPAddress.Parse("10.42.0.5")));
        Assert.Null(trust.ResolveForwardedClient("203.0.113.7"));
    }

    [Fact]
    public void ParseRejectsMalformedEntry()
    {
        Assert.Throws<AuthServerConfigurationException>(() => AuthProxyTrust.Parse("10.42.0.0/16,not-a-cidr"));
        Assert.Throws<AuthServerConfigurationException>(() => AuthProxyTrust.Parse("10.42.0.0/33"));
    }

    [Fact]
    public void CidrMasksHostBits()
    {
        Assert.True(AuthProxyTrust.TryParseCidr("10.42.3.7/16", out IPAddress network, out int prefix));
        Assert.Equal(16, prefix);
        Assert.Equal(IPAddress.Parse("10.42.0.0"), network);
    }

    [Fact]
    public void BareAddressMeansSingleHost()
    {
        Assert.True(AuthProxyTrust.TryParseCidr("10.99.0.1", out IPAddress network, out int prefix));
        Assert.Equal(32, prefix);
        Assert.Equal(IPAddress.Parse("10.99.0.1"), network);
    }

    [Fact]
    public void TrustedSubnetContainsPeer()
    {
        AuthProxyTrust trust = AuthProxyTrust.Parse("10.42.0.0/16");
        Assert.True(trust.IsTrusted(IPAddress.Parse("10.42.9.200")));
        Assert.False(trust.IsTrusted(IPAddress.Parse("10.43.9.200")));
        Assert.False(trust.IsTrusted(IPAddress.Parse("203.0.113.7")));
    }

    [Fact]
    public void IPv4MappedAddressIsNormalizedBeforeMatch()
    {
        AuthProxyTrust trust = AuthProxyTrust.Parse("10.42.0.0/16");
        IPAddress mapped = IPAddress.Parse("::ffff:10.42.9.200");
        Assert.True(mapped.IsIPv4MappedToIPv6);
        Assert.True(trust.IsTrusted(mapped));
        Assert.False(trust.IsTrusted(IPAddress.Parse("::ffff:203.0.113.7")));
    }

    [Fact]
    public void TrailingUntrustedEntryWinsOverFakeHeaderPrefix()
    {
        AuthProxyTrust trust = AuthProxyTrust.Parse("10.42.0.0/16");
        // traefik(10.42.0.5) は実クライアントを右端に追加する。偽装された左端は採用しない。
        IPAddress? client = trust.ResolveForwardedClient("198.51.100.9, 203.0.113.7");
        Assert.Equal(IPAddress.Parse("203.0.113.7"), client);
    }

    [Fact]
    public void SkipsTrustedHopsFromTheRight()
    {
        // HAProxy(10.99.0.1) → traefik(10.42.0.5) → クライアント
        AuthProxyTrust trust = AuthProxyTrust.Parse("10.42.0.0/16,10.99.0.1/32");
        IPAddress? client = trust.ResolveForwardedClient("203.0.113.7, 10.99.0.1, 10.42.0.5");
        Assert.Equal(IPAddress.Parse("203.0.113.7"), client);
    }

    [Fact]
    public void MalformedHeaderIsRejectedEntirely()
    {
        AuthProxyTrust trust = AuthProxyTrust.Parse("10.42.0.0/16");
        Assert.Null(trust.ResolveForwardedClient("198.51.100.9, broken"));
        Assert.Null(trust.ResolveForwardedClient(""));
        Assert.Null(trust.ResolveForwardedClient(null));
    }

    [Fact]
    public void AllTrustedChainYieldsNothing()
    {
        AuthProxyTrust trust = AuthProxyTrust.Parse("10.42.0.0/16");
        Assert.Null(trust.ResolveForwardedClient("10.42.1.1, 10.42.0.5"));
    }

    [Fact]
    public void RemoteKeyFromResolvedIpUsesIpPrefix()
    {
        Assert.Equal("ip:203.0.113.7", AuthRateLimitKeys.BuildRemoteKeyFromIp(IPAddress.Parse("203.0.113.7")));
        Assert.Equal("ip:unknown", AuthRateLimitKeys.BuildRemoteKeyFromIp(null));
    }

    [Fact]
    public void OptionsValidateTrustedProxyCidrs()
    {
        var env = new Dictionary<string, string?> { ["AUTH_ENVIRONMENT"] = "Development", ["AUTH_TRUSTED_PROXY_CIDRS"] = "10.42.0.0/16,10.99.0.1/32" };
        AuthServerOptions options = AuthServerOptions.FromEnvironment(name => env.GetValueOrDefault(name));
        Assert.Equal("10.42.0.0/16,10.99.0.1/32", options.TrustedProxyCidrs);

        var invalid = new Dictionary<string, string?> { ["AUTH_ENVIRONMENT"] = "Development", ["AUTH_TRUSTED_PROXY_CIDRS"] = "300.1.2.3/24" };
        Assert.Throws<AuthServerConfigurationException>(
            () => AuthServerOptions.FromEnvironment(name => invalid.GetValueOrDefault(name)));
    }

    [Fact]
    public void OptionsDefaultLeavesTrustedProxyUnset()
    {
        var env = new Dictionary<string, string?> { ["AUTH_ENVIRONMENT"] = "Development" };
        AuthServerOptions options = AuthServerOptions.FromEnvironment(name => env.GetValueOrDefault(name));
        Assert.Null(options.TrustedProxyCidrs);
    }
}
