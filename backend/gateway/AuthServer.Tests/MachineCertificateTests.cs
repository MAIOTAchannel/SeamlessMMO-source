using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AuthServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AuthServer.Tests;

public sealed class MachineCertificateTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("ABCD")]
    [InlineData("GGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGGG")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n")]
    public void StoreMode_RejectsMalformedThumbprints(string value)
        => Assert.Throws<AuthServerConfigurationException>(() => Options(new() { ["AUTH_TLS_CERT_STORE_THUMBPRINT"] = value }));

    [Theory]
    [InlineData("AUTH_TLS_CERT_PATH", "synthetic.pfx")]
    [InlineData("AUTH_TLS_KEY_PATH", "synthetic.pem")]
    [InlineData("AUTH_TLS_CERT_PASSWORD", "synthetic-password")]
    [InlineData("AUTH_TLS_TERMINATED_BY_PROXY", "true")]
    public void StoreMode_RejectsMixedMode(string name, string value)
        => Assert.Throws<AuthServerConfigurationException>(() => Options(new() { ["AUTH_TLS_CERT_STORE_THUMBPRINT"] = new string('A', 40), [name] = value }));

    [Fact]
    public void StoreMode_SelectsHttpsWithoutFileOrPassword()
    {
        if (!OperatingSystem.IsWindows()) return;
        AuthServerOptions options = Options(new() { ["AUTH_TLS_CERT_STORE_THUMBPRINT"] = new string('a', 40) });
        Assert.True(options.UsesInProcessTls && options.RequireHttps);
        Assert.Equal(new string('A', 40), options.TlsCertificateStoreThumbprint);
        Assert.Null(options.TlsCertificatePath);
        Assert.Null(options.TlsCertificatePassword);
        Assert.DoesNotContain("synthetic-token", options.DescribeForLog());
    }

    [Fact]
    public void ExactStoreSelection_RejectsMissingDuplicateUnreadableAndEphemeralKeys_AndDisposesReaderCertificates()
    {
        using var fixture = new Fixture();
        MethodInfo load = Method("LoadMachineCertificate");
        void Reject(Func<X509Certificate2[]> read) => Assert.Equal("AuthServer.AuthServerConfigurationException",
            Assert.Throws<TargetInvocationException>(() => load.Invoke(null, [fixture.Certificate.Thumbprint, read])).InnerException!.GetType().FullName);
        Reject(() => []);
        Reject(() => throw new UnauthorizedAccessException("synthetic-only"));
        var first = new X509Certificate2(fixture.Certificate);
        var second = new X509Certificate2(fixture.Certificate);
        Reject(() => [first, second]);
        Assert.Equal(IntPtr.Zero, first.Handle);
        Assert.Equal(IntPtr.Zero, second.Handle);
        var ephemeral = new X509Certificate2(fixture.Certificate);
        Reject(() => [ephemeral]);
        Assert.Equal(IntPtr.Zero, ephemeral.Handle);
    }

    [Fact]
    public void MachinePolicyAndPrivatePublicMatching_RejectWrongThumbExpiryEkuProviderExportAndKey()
    {
        using var fixture = new Fixture();
        using RSA key = fixture.Certificate.GetRSAPrivateKey()!;
        void Validate(X509Certificate2 certificate, string thumb, RSA rsa, bool machine = true, bool ephemeral = false,
            CngExportPolicies export = CngExportPolicies.None, string provider = "Microsoft Software Key Storage Provider")
            => Method("ValidateMachineCertificate").Invoke(null, [certificate, thumb, rsa, machine, ephemeral, export, provider]);
        // Only policy metadata is injected: production obtains it from the actual RSACng key.
        Validate(fixture.Certificate, fixture.Certificate.Thumbprint, key);
        void Reject(Action action) => Assert.IsType<CryptographicException>(Assert.Throws<TargetInvocationException>(action).InnerException);
        Reject(() => Validate(fixture.Certificate, new string('A', 40), key));
        Reject(() => Validate(fixture.Certificate, fixture.Certificate.Thumbprint, key, machine: false));
        Reject(() => Validate(fixture.Certificate, fixture.Certificate.Thumbprint, key, ephemeral: true));
        Reject(() => Validate(fixture.Certificate, fixture.Certificate.Thumbprint, key, export: CngExportPolicies.AllowExport));
        Reject(() => Validate(fixture.Certificate, fixture.Certificate.Thumbprint, key, provider: "unsupported"));
        using RSA unrelated = RSA.Create(3072);
        Reject(() => Validate(fixture.Certificate, fixture.Certificate.Thumbprint, unrelated));
        using var expired = new Fixture(expired: true);
        using RSA expiredKey = expired.Certificate.GetRSAPrivateKey()!;
        Reject(() => Validate(expired.Certificate, expired.Certificate.Thumbprint, expiredKey));
        using var noEku = new Fixture(serverEku: false);
        using RSA noEkuKey = noEku.Certificate.GetRSAPrivateKey()!;
        Reject(() => Validate(noEku.Certificate, noEku.Certificate.Thumbprint, noEkuKey));
    }

    [Fact]
    public async Task OriginalFileMode_CompletesValidatedKestrelTls_RejectsWrongHost_AndReleasesCertificateAfterStop()
    {
        using var fixture = new Fixture();
        using var certificate = LoadActualFile(fixture.PfxPath);
        Assert.True(certificate.HasPrivateKey);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            listen.Protocols = HttpProtocols.Http1;
            listen.UseHttps(certificate);
        }));
        await using WebApplication app = builder.Build();
        app.MapGet("/", () => "validated-tls");
        await app.StartAsync(timeout.Token);
        try
        {
            int port = new Uri(app.Urls.Single()).Port;
            async Task<SslStream> Connect(string host)
            {
                var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
                var ssl = new SslStream(tcp.GetStream());
                var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
                chain.CustomTrustStore.Add(fixture.PublicRoot);
                try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, CertificateChainPolicy = chain }, timeout.Token); return ssl; }
                catch { ssl.Dispose(); tcp.Dispose(); throw; }
            }
            using SslStream ssl = await Connect("localhost");
            Assert.True(ssl.IsAuthenticated && ssl.IsEncrypted);
            await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"), timeout.Token);
            using var reader = new StreamReader(ssl, Encoding.UTF8, leaveOpen: true);
            Assert.Contains("validated-tls", await reader.ReadToEndAsync(timeout.Token));
            await Assert.ThrowsAsync<AuthenticationException>(() => Connect("incorrect.invalid"));
        }
        finally { await app.StopAsync(timeout.Token); }
        certificate.Dispose();
        Assert.Equal(IntPtr.Zero, certificate.Handle);
    }

    private static AuthServerOptions Options(Dictionary<string, string?> values)
        => AuthServerOptions.FromEnvironment(name => name == "AUTH_TOKEN_SECRET" ? "synthetic-token" : values.GetValueOrDefault(name));
    private static MethodInfo Method(string name) => Assembly.Load("AuthServer").GetType("AuthServer.AuthServer", true)!
        .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;
    private static X509Certificate2 LoadActualFile(string path)
    {
        Assembly assembly = Assembly.Load("AuthServer");
        Func<string, string?> read = name => name switch { "AUTH_TOKEN_SECRET" => "synthetic-token", "AUTH_TLS_CERT_PATH" => path, "AUTH_TLS_CERT_PASSWORD" => "synthetic-password", _ => null };
        object options = assembly.GetType("AuthServer.AuthServerOptions", true)!.GetMethod("FromEnvironment", [typeof(Func<string, string?>)])!.Invoke(null, [read])!;
        return (X509Certificate2)Method("LoadCertificate").Invoke(null, [options])!;
    }
    private sealed class Fixture : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory("seamless-machine-test-").FullName;
        public string PfxPath { get; }
        public X509Certificate2 Certificate { get; }
        public X509Certificate2 PublicRoot { get; }
        public Fixture(bool expired = false, bool serverEku = true)
        {
            using RSA rootKey = RSA.Create(3072);
            var rootRequest = new CertificateRequest("CN=Synthetic Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using X509Certificate2 root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(2));
            PublicRoot = X509CertificateLoader.LoadCertificate(root.Export(X509ContentType.Cert));
            using RSA key = RSA.Create(3072);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            if (serverEku) request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); request.CertificateExtensions.Add(san.Build());
            using X509Certificate2 leaf = request.Create(root, DateTimeOffset.UtcNow.AddDays(-1), expired ? DateTimeOffset.UtcNow.AddHours(-1) : DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
            Certificate = leaf.CopyWithPrivateKey(key);
            PfxPath = Path.Combine(directory, "synthetic.pfx");
            byte[] bytes = Certificate.Export(X509ContentType.Pkcs12, "synthetic-password");
            try { File.WriteAllBytes(PfxPath, bytes); } finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        public void Dispose() { Certificate.Dispose(); PublicRoot.Dispose(); File.Delete(PfxPath); Directory.Delete(directory); }
    }
}
