using System;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Auth.V1;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;

/// <summary>
/// AuthServer へ gRPC-Web でログイン・登録を行うクライアントヘルパー。
/// 取得した authToken を SessionHelloPacket.AuthToken に渡して Gateway へ接続する。
/// </summary>
public static class AuthClient
{
    /// <summary>1 回の認証操作（自動登録時の再試行を含む）の上限秒数。</summary>
    public const int AuthenticationTimeoutSeconds = 10;

    /// <summary>ログイン試行の結果。</summary>
    public sealed class LoginResult
    {
        public bool   Success   { get; set; }
        public string UserId    { get; set; } = string.Empty;
        public string AuthToken { get; set; } = string.Empty;
        public string Error     { get; set; } = string.Empty;
    }

    /// <summary>
    /// ユーザー名とパスワードでログインし、失敗時に autoRegister が有効なら
    /// アカウントを自動作成してから再ログインします（開発用の便宜）。
    /// </summary>
    /// <param name="address">AuthServer のアドレス（例: http://localhost:7070）。</param>
    /// <param name="username">ユーザー名。</param>
    /// <param name="password">パスワード。</param>
    /// <param name="autoRegister">未登録時にアカウントを自動作成するか。</param>
    /// <param name="pinnedCertSha256">
    /// 自己署名証明書をピン留めする SHA-256 指紋（コロン区切り可）。Windows Unity の HTTPS では利用不可。空なら CA の通常検証を使う。
    /// </param>
    /// <returns>ログイン結果。</returns>
    public static async Task<LoginResult> LoginAsync(
        string address, string username, string password, bool autoRegister, string pinnedCertSha256 = null,
        CancellationToken cancellationToken = default, DateTime? deadlineUtc = null)
    {
        DateTime deadline = (deadlineUtc ?? DateTime.UtcNow.AddSeconds(AuthenticationTimeoutSeconds)).ToUniversalTime();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TimeSpan remaining = deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
            timeout.Cancel();
        else
            timeout.CancelAfter(remaining);

        try
        {
            using var channel = CreateChannel(address, pinnedCertSha256);
            var client = new AuthService.AuthServiceClient(channel);

            var login = await client.LoginAsync(
                new LoginRequest { Username = username, Password = password },
                deadline: deadline,
                cancellationToken: timeout.Token);
            if (login.Success)
                return ToResult(login);

            if (!autoRegister)
                return new LoginResult { Success = false, Error = login.Error };

            // 「ユーザー不在」と「パスワード誤り」はサーバーが区別して返さないため、
            // 登録を試して重複ならパスワード誤りとみなし、元のログインエラーを返す。
            var register = await client.RegisterAsync(
                new RegisterRequest { Username = username, Password = password },
                deadline: deadline,
                cancellationToken: timeout.Token);
            if (!register.Success)
                return new LoginResult { Success = false, Error = login.Error };

            var retry = await client.LoginAsync(
                new LoginRequest { Username = username, Password = password },
                deadline: deadline,
                cancellationToken: timeout.Token);
            return retry.Success
                ? ToResult(retry)
                : new LoginResult { Success = false, Error = retry.Error };
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded ||
                                      IsTimeout(timeout, cancellationToken, deadline))
        {
            return TimeoutResult();
        }
        catch (OperationCanceledException) when (IsTimeout(timeout, cancellationToken, deadline))
        {
            return TimeoutResult();
        }
        catch (OperationCanceledException)
        {
            return new LoginResult { Success = false, Error = "認証がキャンセルされました。" };
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled)
        {
            return new LoginResult { Success = false, Error = "認証がキャンセルされました。" };
        }
        catch (UnsupportedCertificatePinningException ex)
        {
            return new LoginResult { Success = false, Error = ex.Message };
        }
        catch (System.Exception ex)
        {
            return new LoginResult { Success = false, Error = $"AuthServer unreachable: {ex.Message}" };
        }
    }

    /// <summary>
    /// アカウントを新規作成します。ログイン画面の「新規登録」から呼ばれ、
    /// 成功後は呼び出し側が続けて <see cref="LoginAsync"/> を実行します。
    /// </summary>
    /// <param name="address">AuthServer のアドレス（例: http://localhost:7070）。</param>
    /// <param name="username">ユーザー名。</param>
    /// <param name="password">パスワード。</param>
    /// <param name="pinnedCertSha256">
    /// 自己署名証明書をピン留めする SHA-256 指紋（コロン区切り可）。Windows Unity の HTTPS では利用不可。空なら CA の通常検証を使う。
    /// </param>
    /// <returns>登録結果。成功時は署名付き authToken も返します。</returns>
    public static async Task<LoginResult> RegisterAsync(
        string address, string username, string password, string pinnedCertSha256 = null,
        CancellationToken cancellationToken = default, DateTime? deadlineUtc = null)
    {
        DateTime deadline = (deadlineUtc ?? DateTime.UtcNow.AddSeconds(AuthenticationTimeoutSeconds)).ToUniversalTime();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TimeSpan remaining = deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
            timeout.Cancel();
        else
            timeout.CancelAfter(remaining);

        try
        {
            using var channel = CreateChannel(address, pinnedCertSha256);
            var client = new AuthService.AuthServiceClient(channel);

            var register = await client.RegisterAsync(
                new RegisterRequest { Username = username, Password = password },
                deadline: deadline,
                cancellationToken: timeout.Token);
            return register.Success
                ? new LoginResult { Success = true, UserId = register.UserId, AuthToken = register.AuthToken }
                : new LoginResult { Success = false, Error = register.Error };
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded ||
                                      IsTimeout(timeout, cancellationToken, deadline))
        {
            return TimeoutResult();
        }
        catch (OperationCanceledException) when (IsTimeout(timeout, cancellationToken, deadline))
        {
            return TimeoutResult();
        }
        catch (OperationCanceledException)
        {
            return new LoginResult { Success = false, Error = "認証がキャンセルされました。" };
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled)
        {
            return new LoginResult { Success = false, Error = "認証がキャンセルされました。" };
        }
        catch (UnsupportedCertificatePinningException ex)
        {
            return new LoginResult { Success = false, Error = ex.Message };
        }
        catch (System.Exception ex)
        {
            return new LoginResult { Success = false, Error = $"AuthServer unreachable: {ex.Message}" };
        }
    }

    /// <summary>
    /// gRPC-Web チャンネルを作成する。
    /// </summary>
    /// <param name="address">address。</param>
    /// <param name="pinnedCertSha256">
    /// 自己署名証明書をピン留めする SHA-256 指紋（コロン区切り可）。Windows Unity の HTTPS では利用不可。空なら CA の通常検証を使う。
    /// </param>
    /// <returns>処理結果。</returns>
    private static GrpcChannel CreateChannel(string address, string pinnedCertSha256)
    {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        // Windows Unity の TLS バックエンドでは証明書 callback を利用できない。
        // 接続前に拒否し、検証の無効化や HTTP への自動切替は行わない。
        if (UsesHttps(address) && !string.IsNullOrWhiteSpace(pinnedCertSha256))
            throw new UnsupportedCertificatePinningException();
#endif
        // GrpcChannel は既定でリクエストを HTTP/2 にするため、HTTP/1.1 に上書きして gRPC-Web で接続する。
        var httpHandler = new HttpClientHandler();
        // ピン留めは TLS 証明書の検証だけに使う。Control Panel が確立する
        // ローカル SSH トンネルは HTTP なので、Windows Unity の未対応な
        // certificate callback を設定しない。HTTPS でピンが空のときは従来どおり
        // OS の CA 検証を使い、検証を無効化しない。
        if (UsesHttps(address) && !string.IsNullOrWhiteSpace(pinnedCertSha256))
        {
            string expectedHash = NormalizeHash(pinnedCertSha256);
            httpHandler.ServerCertificateCustomValidationCallback =
                (_, certificate, _, _) => certificate != null &&
                    string.Equals(GetSha256(certificate), expectedHash, StringComparison.OrdinalIgnoreCase);
        }

        var handler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, httpHandler);
        return GrpcChannel.ForAddress(address, new GrpcChannelOptions
        {
            HttpHandler = handler,
            HttpVersion = System.Net.HttpVersion.Version11,
        });
    }

    private static bool UsesHttps(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out Uri endpoint)
           && string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private sealed class UnsupportedCertificatePinningException : NotSupportedException
    {
        public UnsupportedCertificatePinningException()
            : base("Windows Unity では HTTPS の証明書ピン留めを利用できません。" +
                   "Control Panel でローカル HTTP トンネル／リレーを確立し、その接続先を指定するか、" +
                   "OS が信頼する CA の証明書を使う HTTPS 接続先を指定して証明書ピンを空にしてください。" +
                   "証明書検証は無効化されません。")
        {
        }
    }

    private static string NormalizeHash(string value)
        => value.Replace(":", string.Empty).Replace(" ", string.Empty).Trim();

    private static string GetSha256(X509Certificate certificate)
        => new X509Certificate2(certificate).GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);

    private static bool IsTimeout(CancellationTokenSource timeout, CancellationToken callerCancellation,
        DateTime deadline)
        => !callerCancellation.IsCancellationRequested &&
           (timeout.IsCancellationRequested || DateTime.UtcNow >= deadline);

    private static LoginResult TimeoutResult() => new LoginResult
    {
        Success = false,
        Error = "AuthServer が時間内に応答しませんでした。サーバーの起動状態を確認して再試行してください。"
    };

    /// <summary>
    /// gRPC 応答をクライアント内部で使う結果型へ写します。
    /// </summary>
    /// <param name="reply">ログイン応答。</param>
    /// <returns>変換した結果。</returns>
    private static LoginResult ToResult(LoginReply reply) => new LoginResult
    {
        Success   = true,
        UserId    = reply.UserId,
        AuthToken = reply.AuthToken,
    };
}
