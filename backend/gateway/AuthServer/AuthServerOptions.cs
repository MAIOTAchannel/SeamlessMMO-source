using System;
using System.Collections.Generic;

namespace AuthServer;

/// <summary>起動時設定の不備を示します。AuthServer は待ち受け前にこの例外で停止します。</summary>
internal sealed class AuthServerConfigurationException : Exception
{
    public AuthServerConfigurationException(string message) : base(message) { }
}

/// <summary>
/// AuthServer の起動時設定（docs/system-gap-analysis.md 3.2）。
///
/// - 署名秘密は本番相当の環境（Development 以外）でリポジトリ既定値を拒否する。
/// - TLS 証明書が与えられていれば HTTPS で待ち受ける。
/// - <c>AUTH_REQUIRE_HTTPS</c>（既定: 本番相当で有効）のとき、TLS 終端も証明書も無い構成を拒否する。
///   クラスタ内で Ingress が TLS を終端する場合は <c>AUTH_TLS_TERMINATED_BY_PROXY=true</c> を設定する。
/// </summary>
internal sealed class AuthServerOptions
{
    /// <summary>リポジトリに書かれた開発用の既定値。本番環境では受け付けない。</summary>
    public const string DevTokenSecret = "SomeAuthTokenSecret";

    public const string DevelopmentEnvironmentName = "Development";
    public const int DefaultPort = 7070;

    private AuthServerOptions(
        string environmentName,
        string tokenSecret,
        string databasePath,
        int httpPort,
        string? tlsCertificatePath,
        string? tlsCertificateKeyPath,
        string? tlsCertificatePassword,
        string? tlsCertificateStoreThumbprint,
        bool requireHttps,
        bool tlsTerminatedByProxy,
        bool bindLoopbackOnly,
        string? trustedProxyCidrs)
    {
        EnvironmentName = environmentName;
        TokenSecret = tokenSecret;
        DatabasePath = databasePath;
        HttpPort = httpPort;
        TlsCertificatePath = tlsCertificatePath;
        TlsCertificateKeyPath = tlsCertificateKeyPath;
        TlsCertificatePassword = tlsCertificatePassword;
        TlsCertificateStoreThumbprint = tlsCertificateStoreThumbprint;
        RequireHttps = requireHttps;
        TlsTerminatedByProxy = tlsTerminatedByProxy;
        BindLoopbackOnly = bindLoopbackOnly;
        TrustedProxyCidrs = trustedProxyCidrs;
    }

    public string EnvironmentName { get; }
    public string TokenSecret { get; }
    public string DatabasePath { get; }
    public int HttpPort { get; }
    public string? TlsCertificatePath { get; }
    public string? TlsCertificateKeyPath { get; }
    public string? TlsCertificatePassword { get; }
    public string? TlsCertificateStoreThumbprint { get; }

    /// <summary>平文 HTTP のままの外部公開を禁止するか。</summary>
    public bool RequireHttps { get; }

    /// <summary>Ingress / ロードバランサーが TLS を終端しているか。</summary>
    public bool TlsTerminatedByProxy { get; }

    /// <summary>IPv4 loopback のみに待ち受けるか。</summary>
    public bool BindLoopbackOnly { get; }

    /// <summary>
    /// 信頼できるリバースプロキシの CIDR 一覧（<c>AUTH_TRUSTED_PROXY_CIDRS</c>）。
    /// 設定した接続元（traefik / HAProxy の wg0 アドレス等）から届いた
    /// <c>X-Forwarded-For</c> を、送信元 IP の絞り込みに採用する。
    /// 未設定なら <c>X-Forwarded-For</c> を一切読まない。
    /// </summary>
    public string? TrustedProxyCidrs { get; }

    /// <summary>プロセス内で TLS を終端するか。</summary>
    public bool UsesInProcessTls => TlsCertificateStoreThumbprint != null || !string.IsNullOrWhiteSpace(TlsCertificatePath);

    /// <summary>プロセスの環境変数から設定を組み立てます。</summary>
    public static AuthServerOptions FromEnvironment()
        => FromEnvironment(Environment.GetEnvironmentVariable);

    /// <summary>
    /// 任意の環境変数リーダーから設定を組み立てます（テスト用）。
    /// </summary>
    /// <param name="read">環境変数名から値を返す関数。未設定は <c>null</c>。</param>
    /// <returns>検証済みの設定。</returns>
    /// <exception cref="AuthServerConfigurationException">本番相当の環境で安全でない構成の場合。</exception>
    public static AuthServerOptions FromEnvironment(Func<string, string?> read)
    {
        if (read is null) throw new ArgumentNullException(nameof(read));

        string environmentName = FirstNonEmpty(
            read("AUTH_ENVIRONMENT"),
            read("DOTNET_ENVIRONMENT"),
            read("ASPNETCORE_ENVIRONMENT"))
            ?? "Production";

        bool isDevelopment =
            string.Equals(environmentName, DevelopmentEnvironmentName, StringComparison.OrdinalIgnoreCase);

        string tokenSecret = FirstNonEmpty(read("AUTH_TOKEN_SECRET")) ?? DevTokenSecret;
        string databasePath = FirstNonEmpty(read("AUTH_DB_PATH")) ?? "auth.db";
        int port = ParsePort(read("AUTH_PORT")) ?? DefaultPort;

        string? certificatePath = FirstNonEmpty(read("AUTH_TLS_CERT_PATH"));
        string? certificateKeyPath = FirstNonEmpty(read("AUTH_TLS_KEY_PATH"));
        string? certificatePassword = FirstNonEmpty(read("AUTH_TLS_CERT_PASSWORD"));
        string? storeThumbprint = read("AUTH_TLS_CERT_STORE_THUMBPRINT");
        bool tlsTerminatedByProxy = ParseBoolean(read("AUTH_TLS_TERMINATED_BY_PROXY"));
        bool requireHttps = ParseBoolean(read("AUTH_REQUIRE_HTTPS"), defaultValue: !isDevelopment);
        string? trustedProxyCidrs = read("AUTH_TRUSTED_PROXY_CIDRS");

        var problems = new List<string>();
        string? bindValue = read("AUTH_BIND_LOOPBACK_ONLY");
        bool bindLoopbackOnly = false;
        if (bindValue is not null && !TryParseExplicitBoolean(bindValue, out bindLoopbackOnly))
            problems.Add("AUTH_BIND_LOOPBACK_ONLY は true または false を指定してください。");
        if (storeThumbprint != null)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(storeThumbprint, "\\A[0-9A-Fa-f]{40}\\z"))
                problems.Add("AUTH_TLS_CERT_STORE_THUMBPRINT は40桁の16進数で指定してください。");
            if (certificatePath != null || certificateKeyPath != null || certificatePassword != null || tlsTerminatedByProxy)
                problems.Add("証明書ストアモードとファイル／プロキシTLSモードは併用できません。");
            if (!OperatingSystem.IsWindows()) problems.Add("証明書ストアモードはWindowsのみ対応します。");
        }

        // CIDR の書式検査。解釈できない値は起動前に拒否する（実行時に黙って無視しない）。
        foreach (System.Net.IPAddress _ in ParseTrustedProxyCidrs(trustedProxyCidrs, problems))
        {
            // 検証のみが目的。実際の判定は AuthProxyTrust が行う。
        }

        if (!isDevelopment && string.Equals(tokenSecret, DevTokenSecret, StringComparison.Ordinal))
            problems.Add("AUTH_TOKEN_SECRET が未設定、または開発用の既定値のままです。");

        if (requireHttps && storeThumbprint == null && string.IsNullOrWhiteSpace(certificatePath) && !tlsTerminatedByProxy)
        {
            problems.Add(
                "平文 HTTP で待ち受けようとしています。AUTH_TLS_CERT_PATH で証明書を渡すか、"
                + "TLS を終端する Ingress の背後に置いて AUTH_TLS_TERMINATED_BY_PROXY=true を設定してください。");
        }

        if (!string.IsNullOrWhiteSpace(certificatePath) && !System.IO.File.Exists(certificatePath))
            problems.Add($"AUTH_TLS_CERT_PATH のファイルがありません: {certificatePath}");

        if (!string.IsNullOrWhiteSpace(certificateKeyPath) && !System.IO.File.Exists(certificateKeyPath))
            problems.Add($"AUTH_TLS_KEY_PATH のファイルがありません: {certificateKeyPath}");

        if (problems.Count > 0)
        {
            throw new AuthServerConfigurationException(
                $"環境 '{environmentName}' の AuthServer 設定を拒否しました: " + string.Join(" / ", problems));
        }

        return new AuthServerOptions(
            environmentName,
            tokenSecret,
            databasePath,
            port,
            certificatePath,
            certificateKeyPath,
            certificatePassword,
            storeThumbprint?.ToUpperInvariant(),
            requireHttps,
            tlsTerminatedByProxy,
            bindLoopbackOnly,
            trustedProxyCidrs);
    }

    /// <summary>
    /// CIDR 一覧を検証します。書式不正は problems に追加し、その項目は返却しない。
    /// </summary>
    /// <param name="value">カンマ区切りの CIDR 一覧。</param>
    /// <param name="problems">検証結果の蓄積先。</param>
    /// <returns>解釈済みのネットワークアドレス（検証用）。</returns>
    private static IEnumerable<System.Net.IPAddress> ParseTrustedProxyCidrs(
        string? value, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(value))
            yield break;

        foreach (string raw in value.Split(','))
        {
            string entry = raw.Trim();
            if (entry.Length == 0)
                continue;

            if (!AuthProxyTrust.TryParseCidr(entry, out System.Net.IPAddress network, out int _))
            {
                problems.Add($"AUTH_TRUSTED_PROXY_CIDRS の項目を解釈できません: {entry}");
                continue;
            }

            yield return network;
        }
    }

    /// <summary>秘密情報を含まない、起動ログ用の一行要約を返します。</summary>
    public string DescribeForLog()
    {
        string transport = UsesInProcessTls
            ? "https(in-process)"
            : TlsTerminatedByProxy ? "http(tls-terminated-by-proxy)" : "http(plaintext)";
        return $"environment={EnvironmentName}, port={HttpPort}, transport={transport}, db={DatabasePath},"
               + $" trustedProxyCidrs={(!string.IsNullOrWhiteSpace(TrustedProxyCidrs) ? "configured" : "none")}";
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }

    private static int? ParsePort(string? value)
        => int.TryParse(value, out int parsed) && parsed is > 0 and <= 65535 ? parsed : null;

    private static bool TryParseExplicitBoolean(string value, out bool result)
    {
        string normalized = value.Trim();
        if (normalized.Equals("true", StringComparison.OrdinalIgnoreCase) || normalized == "1" || normalized.Equals("yes", StringComparison.OrdinalIgnoreCase)) { result = true; return true; }
        if (normalized.Equals("false", StringComparison.OrdinalIgnoreCase) || normalized == "0" || normalized.Equals("no", StringComparison.OrdinalIgnoreCase)) { result = false; return true; }
        result = false;
        return false;
    }

    private static bool ParseBoolean(string? value, bool defaultValue = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        string normalized = value.Trim();
        if (normalized.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("1", StringComparison.Ordinal) ||
            normalized.Equals("yes", StringComparison.OrdinalIgnoreCase))
            return true;

        if (normalized.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("0", StringComparison.Ordinal) ||
            normalized.Equals("no", StringComparison.OrdinalIgnoreCase))
            return false;

        return defaultValue;
    }
}
