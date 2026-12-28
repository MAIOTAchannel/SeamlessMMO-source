using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Prometheus;

namespace AuthServer;

internal class AuthServer
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// SQLite ユーザーストアを初期化し、Unity クライアントから利用できるよう
    /// gRPC-Web を HTTP/1.1 で公開して認証サービスを起動します。
    ///
    /// 設定は <see cref="AuthServerOptions"/> が検証し、本番相当の環境で開発用の署名秘密を拒否します。
    /// 本番相当では平文 HTTP を既定で拒否しますが、<c>AUTH_REQUIRE_HTTPS=false</c> の明示設定で許可できます
    /// （docs/system-gap-analysis.md 3.2）。
    /// </summary>
    /// <param name="args">コマンドライン引数。</param>
    /// <returns>プロセス終了コード。設定不備は 78（EX_CONFIG）。</returns>
    private static int Main(string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], "--control-panel-users", StringComparison.Ordinal))
            return ControlPanelUsersCli.RunAsync().GetAwaiter().GetResult();

        AuthServerOptions options;
        try
        {
            options = AuthServerOptions.FromEnvironment();
        }
        catch (AuthServerConfigurationException ex)
        {
            Console.Error.WriteLine($"[FATAL] AuthServer configuration rejected: {ex.Message}");
            return 78;   // EX_CONFIG
        }

        var builder = WebApplication.CreateBuilder(args);
        var configuredEndpoints = builder.Configuration.GetSection("Kestrel:Endpoints");
        if (options.BindLoopbackOnly && (configuredEndpoints.Value is not null || configuredEndpoints.GetChildren().Any()))
        {
            Console.Error.WriteLine("[FATAL] AuthServer loopback binding cannot be combined with configured Kestrel endpoints.");
            return 78;
        }

        AuthMetrics.Initialize();
        // Own the certificate for the entire host lifetime; host disposal precedes key disposal.
        using var tlsCertificate = options.UsesInProcessTls ? LoadCertificate(options) : null;
        var userStore = new UserStore(options.DatabasePath);
        userStore.EnsureCreated();

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            void ConfigureListener(ListenOptions listenOptions)
            {
                // gRPC-Web runs over HTTP/1.1 for the Unity client setup.
                listenOptions.Protocols = HttpProtocols.Http1;
                if (options.UsesInProcessTls)
                    listenOptions.UseHttps(tlsCertificate!);
            }
            if (options.BindLoopbackOnly)
                kestrel.Listen(IPAddress.Loopback, options.HttpPort, ConfigureListener);
            else
                kestrel.ListenAnyIP(options.HttpPort, ConfigureListener);
        });

        builder.Services.AddGrpc();
        builder.Services.AddSingleton(userStore);
        builder.Services.AddSingleton(new AuthGrpcService(
            userStore, options.TokenSecret, TokenLifetime,
            trustedProxies: AuthProxyTrust.Parse(options.TrustedProxyCidrs)));

        // Prometheus 用のカスタムメトリクス。スクレイプ時に登録ユーザー数を反映する。
        var usersGauge = Metrics.CreateGauge("auth_users_total", "Number of registered users.");
        Metrics.DefaultRegistry.AddBeforeCollectCallback(() => usersGauge.Set(userStore.CountUsers()));

        using var app = builder.Build();
        app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
        app.MapGrpcService<AuthGrpcService>();
        app.MapMetrics();   // /metrics（Prometheus 形式。プロセス既定メトリクス＋上記ゲージ）
        app.MapGet("/", () => "AuthServer gRPC is running.");

        // Kubernetes 用の liveness / readiness。readiness は SQLite へ実際に問い合わせる
        // （docs/system-gap-analysis.md 5.4: プロセス生存だけでなく依存先の可用性を判定する）。
        app.MapGet("/healthz", () => Results.Ok("ok"));
        app.MapGet("/readyz", () =>
        {
            try
            {
                _ = userStore.CountUsers();
                return Results.Ok("ready");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WARN] readiness probe failed: {ex.GetType().Name}");
                return Results.StatusCode(503);
            }
        });

        // Web 制御パネル向けの状態 API（JSON）。
        app.MapGet("/api/auth/stats", () => Results.Json(new
        {
            generatedAtUtc = DateTime.UtcNow,
            userCount      = userStore.CountUsers(),
        }));

        Console.WriteLine($"AuthServer starting: {options.DescribeForLog()}");
        using var runtimeControl = Seamless.RuntimeOperations.PrivateRuntimeControl.StartFromEnvironment(app.Lifetime.StopApplication);
        app.Run();
        return 0;
    }

    /// <summary>
    /// PEM またはPKCS#12 の証明書を読み込みます。
    /// </summary>
    /// <param name="options">検証済みの起動設定。</param>
    /// <returns>Kestrel へ渡す証明書。</returns>
    private static X509Certificate2 LoadCertificate(AuthServerOptions options)
    {
        if (options.TlsCertificateStoreThumbprint != null)
            return LoadMachineCertificate(options.TlsCertificateStoreThumbprint, ReadMachineCertificates);
        string certificatePath = options.TlsCertificatePath!;

        if (!string.IsNullOrWhiteSpace(options.TlsCertificateKeyPath))
            return X509Certificate2.CreateFromPemFile(certificatePath, options.TlsCertificateKeyPath);

        return string.IsNullOrEmpty(options.TlsCertificatePassword)
            ? X509CertificateLoader.LoadPkcs12FromFile(certificatePath, password: null)
            : X509CertificateLoader.LoadPkcs12FromFile(certificatePath, options.TlsCertificatePassword);
    }

    private static X509Certificate2[] ReadMachineCertificates()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates.Cast<X509Certificate2>().ToArray();
    }

    // The reader seam permits exact-selection/closed-failure tests without writing a global store.
    private static X509Certificate2 LoadMachineCertificate(string thumbprint, Func<X509Certificate2[]> read)
    {
        X509Certificate2[] certificates = [];
        X509Certificate2? selected = null;
        try
        {
            certificates = read();
            X509Certificate2[] matches = certificates.Where(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1) throw new CryptographicException();
            selected = new X509Certificate2(matches[0]);
            using RSA? privateKey = selected.GetRSAPrivateKey();
            if (privateKey is not RSACng rsa) throw new CryptographicException();
            ValidateMachineCertificate(selected, thumbprint, rsa, rsa.Key.IsMachineKey, rsa.Key.IsEphemeral,
                rsa.Key.ExportPolicy, rsa.Key.Provider?.Provider ?? "");
            X509Certificate2 result = selected;
            selected = null;
            return result;
        }
        catch
        {
            // Never expose native key names, paths, store diagnostics or credential values.
            throw new AuthServerConfigurationException("Machine TLS certificate rejected.");
        }
        finally
        {
            selected?.Dispose();
            foreach (X509Certificate2 certificate in certificates) certificate.Dispose();
        }
    }

    private static void ValidateMachineCertificate(X509Certificate2 certificate, string thumbprint, RSA privateKey,
        bool machineKey, bool ephemeralKey, CngExportPolicies exportPolicy, string provider)
    {
        if (!string.Equals(certificate.Thumbprint, thumbprint, StringComparison.Ordinal) || !certificate.HasPrivateKey ||
            certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow ||
            !machineKey || ephemeralKey || exportPolicy != CngExportPolicies.None ||
            provider != "Microsoft Software Key Storage Provider" || privateKey.KeySize != 3072)
            throw new CryptographicException();
        X509EnhancedKeyUsageExtension[] eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToArray();
        if (eku.Length != 1 || !eku[0].EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1"))
            throw new CryptographicException();
        using RSA? publicKey = certificate.GetRSAPublicKey();
        if (publicKey == null || publicKey.KeySize != 3072 ||
            !privateKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKey.ExportSubjectPublicKeyInfo()))
            throw new CryptographicException();
        byte[] challenge = RandomNumberGenerator.GetBytes(32);
        byte[] signature = privateKey.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (!publicKey.VerifyData(challenge, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException();
    }
}
