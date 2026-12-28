using System;
using System.Globalization;

/// <summary>
/// 接続先とサーバー間シークレットを、成果物へ直書きせず外から注入するための解決器
/// （docs/system-gap-analysis.md 3.1 / 4.1）。
///
/// 解決順は 起動引数 → 環境変数 → 呼び出し側の既定値 で、先に見つかったものを採用する。
/// 同一ビルドを開発・ステージング・本番へ向けられるようにするのが目的なので、
/// ここでは接続先を検証だけして保持し、シーンやコードへ環境ごとの値を焼き込まない。
///
/// 認識するキー:
///   -authServer  / SEAMLESS_AUTH_SERVER      … AuthServer の URL（例 https://auth.example.com）
///   -gateway     / SEAMLESS_GATEWAY          … Gateway の host:port（例 gw.example.com:9050）
///   -gatewayHost / SEAMLESS_GATEWAY_HOST     … Gateway のホストのみ
///   -gatewayPort / SEAMLESS_GATEWAY_PORT     … Gateway のポートのみ
///   -connectionKey / GATEWAY_CONNECTION_KEY  … LiteNetLib の接続キー。
///       **秘密ではなくプロトコル定数**。全クライアントに同梱され、接続時に提示する値なので、
///       クライアントを持つ人は全員知っている。認証は SessionHello の AuthToken が担う。
///       利用者に入力させるものではなく、配布ビルドには埋め込んでおくこと。ここで引数・環境変数から
///       解決できるのは、開発機とサーバー側プロセスで差し替えるためである。
///   -serverSecret  / GATEWAY_SERVER_SECRET   … Gateway ⇔ Zone のサーバー間シークレット
///   -authCertSha256 / SEAMLESS_AUTH_CERT_SHA256 … AuthServer の自己署名証明書をピン留めする SHA-256
///       指紋（コロン区切り可）。TLS 検証をこの指紋一致に置き換えるので、パブリック CA 証明書運用へ
///       移行したら空にして通常の CA 検証へ戻すこと。
/// </summary>
public static class NetworkEndpointConfig
{
    /// <summary>リポジトリに書かれた開発用の既定値。本番構成では使わせない。</summary>
    public const string DevConnectionKey = "SomeConnectionKey";
    public const string DevServerSecret = "SomeServerSecret";

    /// <summary>Gateway の host:port を表す解決結果。</summary>
    public readonly struct GatewayEndpoint
    {
        public GatewayEndpoint(string host, int port)
        {
            Host = host;
            Port = port;
        }

        public string Host { get; }
        public int Port { get; }

        public override string ToString() => $"{Host}:{Port}";
    }

    /// <summary>
    /// AuthServer の接続先を解決します。
    /// </summary>
    /// <param name="fallback">起動引数・環境変数のどちらも無い場合の既定値。</param>
    /// <returns>解決した URL。妥当な URL が無い場合は <paramref name="fallback"/>。</returns>
    public static string ResolveAuthServerAddress(string fallback)
    {
        string candidate = FirstNonEmpty(
            LaunchArgs.GetString("-authServer", null),
            GetEnvironmentVariable("SEAMLESS_AUTH_SERVER"));

        return TryNormalizeHttpUrl(candidate, out string normalized) ? normalized : fallback;
    }

    /// <summary>
    /// Gateway の接続先を解決します。<c>-gateway host:port</c> と、
    /// ホスト・ポートを個別に指定する形の両方を受け付けます。
    /// </summary>
    /// <param name="fallbackHost">既定のホスト。</param>
    /// <param name="fallbackPort">既定のポート。</param>
    /// <returns>解決した接続先。</returns>
    public static GatewayEndpoint ResolveGatewayEndpoint(string fallbackHost, int fallbackPort)
    {
        string host = fallbackHost;
        int port = fallbackPort;

        string combined = FirstNonEmpty(
            LaunchArgs.GetString("-gateway", null),
            GetEnvironmentVariable("SEAMLESS_GATEWAY"));
        if (TryParseHostPort(combined, out string combinedHost, out int combinedPort))
        {
            host = combinedHost;
            port = combinedPort;
        }

        string explicitHost = FirstNonEmpty(
            LaunchArgs.GetString("-gatewayHost", null),
            GetEnvironmentVariable("SEAMLESS_GATEWAY_HOST"));
        if (!string.IsNullOrWhiteSpace(explicitHost))
            host = explicitHost.Trim();

        string explicitPort = FirstNonEmpty(
            LaunchArgs.GetString("-gatewayPort", null),
            GetEnvironmentVariable("SEAMLESS_GATEWAY_PORT"));
        if (TryParsePort(explicitPort, out int parsedPort))
            port = parsedPort;

        return new GatewayEndpoint(host, port);
    }

    /// <summary>
    /// LiteNetLib の接続キーを解決します。
    /// </summary>
    /// <param name="fallback">既定値。</param>
    /// <returns>解決した接続キー。</returns>
    public static string ResolveConnectionKey(string fallback)
        => FirstNonEmpty(
            LaunchArgs.GetString("-connectionKey", null),
            GetEnvironmentVariable("GATEWAY_CONNECTION_KEY"))
           ?? fallback;

    /// <summary>
    /// Gateway ⇔ Zone のサーバー間シークレットを解決します。
    /// </summary>
    /// <param name="fallback">既定値。</param>
    /// <returns>解決したシークレット。</returns>
    public static string ResolveServerSecret(string fallback)
        => FirstNonEmpty(
            LaunchArgs.GetString("-serverSecret", null),
            GetEnvironmentVariable("GATEWAY_SERVER_SECRET"))
           ?? fallback;

    /// <summary>
    /// AuthServer の自己署名証明書をピン留めする SHA-256 指紋を解決します。
    /// LAN 内の自己署名構成（例: k3s Ingress）でのみ使う想定で、パブリック CA 証明書のときは
    /// 空文字のままにして通常の CA 検証を使わせること。
    /// </summary>
    /// <param name="fallback">起動引数・環境変数のどちらも無い場合の既定値（通常は Inspector 値）。</param>
    /// <returns>解決した指紋。未指定なら空文字。</returns>
    public static string ResolveAuthCertSha256(string fallback)
        => FirstNonEmpty(
            LaunchArgs.GetString("-authCertSha256", null),
            GetEnvironmentVariable("SEAMLESS_AUTH_CERT_SHA256"))
           ?? fallback;

    /// <summary>
    /// 値がリポジトリ既定の開発用シークレットのままかを返します。
    /// 呼び出し側は本番相当のビルドで警告・停止の判断に使う。
    /// </summary>
    /// <param name="value">検査する値。</param>
    /// <returns>開発用の既定値のままなら <c>true</c>。</returns>
    public static bool IsDevelopmentDefaultSecret(string value)
        => string.Equals(value, DevConnectionKey, StringComparison.Ordinal)
        || string.Equals(value, DevServerSecret, StringComparison.Ordinal);

    /// <summary>
    /// 接続先 URL を検証し、余分な空白と末尾のスラッシュを落とした形へ整えます。
    /// </summary>
    /// <param name="value">検証する値。</param>
    /// <param name="normalized">整形後の URL。</param>
    /// <returns>http / https の絶対 URL として妥当なら <c>true</c>。</returns>
    public static bool TryNormalizeHttpUrl(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        string trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        normalized = trimmed.TrimEnd('/');
        return normalized.Length > 0;
    }

    /// <summary>
    /// <c>host:port</c> 形式を解釈します。IPv6 リテラルは <c>[::1]:9050</c> の形を受け付けます。
    /// </summary>
    /// <param name="value">解釈する値。</param>
    /// <param name="host">解釈できたホスト。</param>
    /// <param name="port">解釈できたポート。</param>
    /// <returns>両方を取り出せたら <c>true</c>。</returns>
    public static bool TryParseHostPort(string value, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        if (string.IsNullOrWhiteSpace(value))
            return false;

        string trimmed = value.Trim();

        // "[::1]:9050" 形式
        if (trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            int closing = trimmed.IndexOf(']');
            if (closing <= 1 || closing + 2 >= trimmed.Length || trimmed[closing + 1] != ':')
                return false;

            host = trimmed.Substring(1, closing - 1);
            return TryParsePort(trimmed.Substring(closing + 2), out port);
        }

        int separator = trimmed.LastIndexOf(':');
        if (separator <= 0 || separator == trimmed.Length - 1)
            return false;

        // ポート無しの IPv6 リテラルを host:port と誤読しない。
        if (trimmed.IndexOf(':') != separator)
            return false;

        host = trimmed.Substring(0, separator);
        return TryParsePort(trimmed.Substring(separator + 1), out port);
    }

    /// <summary>ポート番号として妥当な値かを検証します。</summary>
    /// <param name="value">検証する値。</param>
    /// <param name="port">解釈できたポート。</param>
    /// <returns>1〜65535 の整数なら <c>true</c>。</returns>
    public static bool TryParsePort(string value, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return false;

        if (parsed is < 1 or > 65535)
            return false;

        port = parsed;
        return true;
    }


    /// <summary>環境変数を読み、参照できない環境では <c>null</c> を返します。</summary>
    /// <param name="name">環境変数名。</param>
    /// <returns>値。無ければ <c>null</c>。</returns>
    private static string GetEnvironmentVariable(string name)
    {
        try
        {
            return Environment.GetEnvironmentVariable(name);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>最初の空でない値を返します。</summary>
    /// <param name="values">候補。</param>
    /// <returns>最初の空でない値。すべて空なら <c>null</c>。</returns>
    private static string FirstNonEmpty(params string[] values)
    {
        foreach (string value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }
}
