using NUnit.Framework;

/// <summary>
/// 接続先の外部注入（docs/system-gap-analysis.md 4.1）。
/// 起動引数・環境変数が無い状態でも既定値へ落ちること、不正な入力を弾くことを固定する。
///
/// 起動引数と環境変数は Editor プロセス全体の状態なのでテストから差し替えない。
/// ここでは解析・検証規則と、上書きが無い場合のフォールバックだけを検証する。
/// </summary>
[TestFixture]
public class NetworkEndpointConfigTests
{
    [Test]
    public void HostPort_ParsesIpv4AndHostNames()
    {
        Assert.That(
            NetworkEndpointConfig.TryParseHostPort("gw.example.com:9050", out string host, out int port),
            Is.True);
        Assert.That(host, Is.EqualTo("gw.example.com"));
        Assert.That(port, Is.EqualTo(9050));

        Assert.That(NetworkEndpointConfig.TryParseHostPort("10.0.0.1:1", out host, out port), Is.True);
        Assert.That(host, Is.EqualTo("10.0.0.1"));
        Assert.That(port, Is.EqualTo(1));

        Assert.That(NetworkEndpointConfig.TryParseHostPort("192.168.0.71:9050", out host, out port), Is.True);
        Assert.That(host, Is.EqualTo("192.168.0.71"));
        Assert.That(port, Is.EqualTo(9050));
    }

    [Test]
    public void HostPort_ParsesBracketedIpv6()
    {
        Assert.That(NetworkEndpointConfig.TryParseHostPort("[::1]:9050", out string host, out int port), Is.True);
        Assert.That(host, Is.EqualTo("::1"));
        Assert.That(port, Is.EqualTo(9050));
    }

    [Test]
    public void HostPort_RejectsMalformedValues()
    {
        Assert.That(NetworkEndpointConfig.TryParseHostPort(null, out _, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParseHostPort("   ", out _, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParseHostPort("gw.example.com", out _, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParseHostPort("gw.example.com:", out _, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParseHostPort(":9050", out _, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParseHostPort("gw.example.com:0", out _, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParseHostPort("gw.example.com:70000", out _, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParseHostPort("gw.example.com:https", out _, out _), Is.False);

        // ポート無しの IPv6 リテラルを host:port と誤読しない。
        Assert.That(NetworkEndpointConfig.TryParseHostPort("fe80::1", out _, out _), Is.False);
    }

    [Test]
    public void HttpUrl_AcceptsOnlyAbsoluteHttpAndHttps()
    {
        Assert.That(NetworkEndpointConfig.TryNormalizeHttpUrl("https://auth.example.com/", out string normalized), Is.True);
        Assert.That(normalized, Is.EqualTo("https://auth.example.com"));

        Assert.That(NetworkEndpointConfig.TryNormalizeHttpUrl("  http://localhost:7070  ", out normalized), Is.True);
        Assert.That(normalized, Is.EqualTo("http://localhost:7070"));

        Assert.That(NetworkEndpointConfig.TryNormalizeHttpUrl("auth.example.com", out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryNormalizeHttpUrl("ftp://auth.example.com", out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryNormalizeHttpUrl(string.Empty, out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryNormalizeHttpUrl(null, out _), Is.False);
    }

    [Test]
    public void Port_RejectsOutOfRangeValues()
    {
        Assert.That(NetworkEndpointConfig.TryParsePort("9050", out int port), Is.True);
        Assert.That(port, Is.EqualTo(9050));
        Assert.That(NetworkEndpointConfig.TryParsePort("0", out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParsePort("65536", out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParsePort("-1", out _), Is.False);
        Assert.That(NetworkEndpointConfig.TryParsePort("abc", out _), Is.False);
    }

    [Test]
    public void Resolve_FallsBackWhenNothingIsInjected()
    {
        // Editor 実行時は -gateway / -authServer を渡していないため、必ず既定値へ落ちる。
        NetworkEndpointConfig.GatewayEndpoint gateway =
            NetworkEndpointConfig.ResolveGatewayEndpoint("fallback.example.com", 12345);
        Assert.That(gateway.Host, Is.EqualTo("fallback.example.com"));
        Assert.That(gateway.Port, Is.EqualTo(12345));

        Assert.That(
            NetworkEndpointConfig.ResolveAuthServerAddress("http://localhost:7070"),
            Is.EqualTo("http://localhost:7070"));
    }

    [Test]
    public void DevelopmentDefaultSecrets_AreRecognized()
    {
        Assert.That(
            NetworkEndpointConfig.IsDevelopmentDefaultSecret(NetworkEndpointConfig.DevConnectionKey),
            Is.True);
        Assert.That(
            NetworkEndpointConfig.IsDevelopmentDefaultSecret(NetworkEndpointConfig.DevServerSecret),
            Is.True);
        Assert.That(NetworkEndpointConfig.IsDevelopmentDefaultSecret("rotated-secret"), Is.False);
        Assert.That(NetworkEndpointConfig.IsDevelopmentDefaultSecret(string.Empty), Is.False);
    }
}
