using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AuthServer.Tests;

public sealed class TlsCertificateLoaderTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("synthetic-pfx-password")]
    public async Task ActualLoader_KeepsPkcs12KeyEphemeral_AndKestrelCompletesValidatedTls(string? password)
    {
        using var fixture = new CertificateFixture(password);
        using var certificate = LoadActualCertificate(fixture.PfxPath, password);
        Assert.True(certificate.HasPrivateKey);
        using RSA key = certificate.GetRSAPrivateKey()!;
        if (OperatingSystem.IsWindows())
            Assert.True(Assert.IsType<RSACng>(key).Key.IsEphemeral);
        byte[] challenge = RandomNumberGenerator.GetBytes(32);
        byte[] signature = key.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using RSA publicKey = certificate.GetRSAPublicKey()!;
        Assert.True(publicKey.VerifyData(challenge, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        await VerifyKestrelTls(certificate, fixture.PublicRoot, "localhost", expectSuccess: true);
    }

    [Fact]
    public async Task ActualLoader_SchannelServerCompletesTls()
    {
        using var fixture = new CertificateFixture("synthetic-pfx-password");
        using var certificate = LoadActualCertificate(fixture.PfxPath, "synthetic-pfx-password");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync(timeout.Token);
            using var ssl = new SslStream(tcp.GetStream());
            return await Record.ExceptionAsync(() => ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, timeout.Token));
        });
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
        using var clientSsl = new SslStream(client.GetStream());
        var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
        chain.CustomTrustStore.Add(fixture.PublicRoot);
        // Keep the same normal chain/hostname checks while observing the server error.
        _ = await Record.ExceptionAsync(() => clientSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            CertificateChainPolicy = chain,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, timeout.Token));
        Exception? error = await server;
        var codes = new List<string>();
        for (Exception? current = error; current != null; current = current.InnerException)
            codes.Add(current.GetType().FullName + ":HResult=" + current.HResult.ToString("X8") +
                (current is System.ComponentModel.Win32Exception native ? ":NativeCode=" + native.NativeErrorCode.ToString("X8") : ""));
        Assert.True(error == null, string.Join(";", codes));
    }

    [Fact]
    public void ActualLoader_RejectsIncorrectPkcs12Password()
    {
        using var fixture = new CertificateFixture("synthetic-pfx-password");
        var error = Assert.Throws<TargetInvocationException>(() => LoadActualCertificate(fixture.PfxPath, "wrong-synthetic-password"));
        Assert.IsType<CryptographicException>(error.InnerException);
    }

    [Fact]
    public async Task ActualLoader_DoesNotBypassTlsHostnameValidation()
    {
        using var fixture = new CertificateFixture("synthetic-pfx-password");
        using var certificate = LoadActualCertificate(fixture.PfxPath, "synthetic-pfx-password");
        await VerifyKestrelTls(certificate, fixture.PublicRoot, "incorrect.invalid", expectSuccess: false);
    }

    private static X509Certificate2 LoadActualCertificate(string path, string? password)
    {
        // Exercise the production private method without changing its visibility or duplicating it.
        Assembly assembly = Assembly.Load("AuthServer");
        Type optionsType = assembly.GetType("AuthServer.AuthServerOptions", throwOnError: true)!;
        MethodInfo optionsFactory = optionsType.GetMethod("FromEnvironment", [typeof(Func<string, string?>)])!;
        Func<string, string?> read = name => name switch
        {
            "AUTH_ENVIRONMENT" => "Production",
            "AUTH_TOKEN_SECRET" => "synthetic-auth-token-never-a-production-secret",
            "AUTH_TLS_CERT_PATH" => path,
            "AUTH_TLS_CERT_PASSWORD" => password,
            "AUTH_REQUIRE_HTTPS" => "true",
            _ => null
        };
        object options = optionsFactory.Invoke(null, [read])!;
        MethodInfo loader = assembly.GetType("AuthServer.AuthServer", throwOnError: true)!
            .GetMethod("LoadCertificate", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (X509Certificate2)loader.Invoke(null, [options])!;
    }

    private static async Task VerifyKestrelTls(X509Certificate2 certificate, X509Certificate2 root, string targetHost, bool expectSuccess)
    {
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
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            using var ssl = new SslStream(tcp.GetStream());
            var chain = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            chain.CustomTrustStore.Add(root);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                CertificateChainPolicy = chain,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            };
            if (!expectSuccess)
            {
                await Assert.ThrowsAsync<AuthenticationException>(() => ssl.AuthenticateAsClientAsync(options, timeout.Token));
                return;
            }
            // Normal chain and hostname validation, with one synthetic test root; no callback/store changes.
            await ssl.AuthenticateAsClientAsync(options, timeout.Token);
            Assert.True(ssl.IsAuthenticated && ssl.IsEncrypted);
            await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"), timeout.Token);
            using var reader = new StreamReader(ssl, Encoding.UTF8, leaveOpen: true);
            string response = await reader.ReadToEndAsync(timeout.Token);
            Assert.StartsWith("HTTP/1.1 200", response);
            Assert.Contains("validated-tls", response);
        }
        finally
        {
            await app.StopAsync(timeout.Token);
        }
    }

    private sealed class CertificateFixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "seamless-auth-ephemeral-" + Guid.NewGuid().ToString("N"));
        public string PfxPath { get; }
        public X509Certificate2 PublicRoot { get; }

        public CertificateFixture(string? password)
        {
            Directory.CreateDirectory(directory);
            PfxPath = Path.Combine(directory, "synthetic.pfx");
            using RSA rootKey = RSA.Create(2048);
            var rootRequest = new CertificateRequest("CN=Synthetic Auth TLS Test Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using X509Certificate2 root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(2));
            PublicRoot = X509CertificateLoader.LoadCertificate(root.Export(X509ContentType.Cert));
            using RSA leafKey = RSA.Create(2048);
            var leafRequest = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");san.AddIpAddress(IPAddress.Loopback);
            leafRequest.CertificateExtensions.Add(san.Build());
            using X509Certificate2 leaf = leafRequest.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
            using X509Certificate2 withKey = leaf.CopyWithPrivateKey(leafKey);
            byte[] pfx = withKey.Export(X509ContentType.Pkcs12, password);
            try { File.WriteAllBytes(PfxPath, pfx); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }

        public void Dispose()
        {
            PublicRoot.Dispose();
            if (File.Exists(PfxPath)) File.Delete(PfxPath);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }
}
