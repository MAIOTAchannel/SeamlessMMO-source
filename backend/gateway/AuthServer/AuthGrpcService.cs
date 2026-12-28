using Auth.V1;
using Backend.Shared;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using System.Net;

namespace AuthServer;

/// <summary>
/// アカウント登録・ログイン・トークン検証を提供する gRPC サービス実装。
/// ログイン成功時に HMAC 署名付き authToken を発行する（設計書 §11.2）。
///
/// Login は送信元 IP とユーザー名の両方、Register は送信元 IP のみを
/// <see cref="LoginRateLimiter"/> で絞り込みます。ValidateToken はレート制限しません。
/// 3 エンドポイントとも、すべての試行を <see cref="AuthEventLog"/> へ 1 行 JSON で残します
/// （docs/system-gap-analysis.md 3.2）。
/// </summary>
internal sealed class AuthGrpcService : AuthService.AuthServiceBase
{
    /// <summary>ロック中に返す文言。アカウントの存在は漏らさない。</summary>
    internal const string RateLimitedMessage = "Too many attempts. Try again later.";

    private readonly UserStore _users;
    private readonly string _tokenSecret;
    private readonly TimeSpan _tokenLifetime;
    private readonly LoginRateLimiter _loginLimiter;
    private readonly LoginRateLimiter _registerLimiter;
    private readonly AuthProxyTrust _trustedProxies;
    private readonly Action<string>? _eventSink;

    public AuthGrpcService(
        UserStore users,
        string tokenSecret,
        TimeSpan tokenLifetime,
        LoginRateLimiter? loginLimiter = null,
        LoginRateLimiter? registerLimiter = null,
        AuthProxyTrust? trustedProxies = null,
        Action<string>? eventSink = null)
    {
        _eventSink = eventSink;
        _users = users;
        _tokenSecret = tokenSecret;
        _tokenLifetime = tokenLifetime;
        _trustedProxies = trustedProxies ?? AuthProxyTrust.Parse(null);
        _loginLimiter = loginLimiter
            ?? new LoginRateLimiter(maxFailures: 10, window: TimeSpan.FromMinutes(5), lockout: TimeSpan.FromMinutes(15));
        _registerLimiter = registerLimiter
            ?? new LoginRateLimiter(maxFailures: 20, window: TimeSpan.FromMinutes(10), lockout: TimeSpan.FromMinutes(15));
    }

    /// <summary>
    /// 入力を検証してアカウントを作成します。ユーザー名の重複は失敗として返します。
    /// 送信元 IP 単位でレート制限し、すべての試行を監査ログへ記録します。
    /// </summary>
    /// <param name="request">受信したリクエスト。</param>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    public override Task<RegisterReply> Register(RegisterRequest request, ServerCallContext context)
    {
        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var now = DateTimeOffset.UtcNow;
        string remoteIp = ResolveRemoteIp(context);

        // PBKDF2・SQLite・監査ログのどこで例外が出ても operation count / duration を
        // 必ず 1 回だけ記録する。正常系の各 return 直前で記録した場合はここでは何もしない。
        bool recorded = false;
        try
        {
            if (_registerLimiter.IsBlocked(remoteIp, now, out TimeSpan retryAfter))
            {
                AuthEventLog.Write(_eventSink, "auth.register", "rate_limited",
                    ("remoteIp", remoteIp),
                    ("retryAfterSeconds", ((int)retryAfter.TotalSeconds).ToString()));
                // レート制限は認証失敗と原因が違うため outcome を分ける。
                AuthMetrics.RecordOperation("register", "rate_limited", startTimestamp);
                recorded = true;
                return Task.FromResult(new RegisterReply { Success = false, Error = RateLimitedMessage });
            }

            string? error = AuthCredentials.Validate(request.Username, request.Password);
            if (error != null)
            {
                _registerLimiter.RecordFailure(remoteIp, now);
                // 失敗系の行には利用者が入力した文字列（パスワードの打ち間違いを含みうる）を載せない。
                AuthEventLog.Write(_eventSink, "auth.register", "invalid_format",
                    ("remoteIp", remoteIp));
                AuthMetrics.RecordOperation("register", "failure", startTimestamp);
                recorded = true;
                return Task.FromResult(new RegisterReply { Success = false, Error = error });
            }

            var (salt, hash, iterations) = PasswordHasher.Hash(request.Password);
            var user = new UserStore.UserRecord(
                UserId: Guid.NewGuid().ToString("N"),
                Username: request.Username,
                PasswordSalt: salt,
                PasswordHash: hash,
                HashIterations: iterations);

            if (!_users.TryCreate(user))
            {
                _registerLimiter.RecordFailure(remoteIp, now);
                AuthEventLog.Write(_eventSink, "auth.register", "duplicate_username",
                    ("remoteIp", remoteIp));
                AuthMetrics.RecordOperation("register", "failure", startTimestamp);
                recorded = true;
                return Task.FromResult(new RegisterReply { Success = false, Error = "Username is already taken." });
            }

            _registerLimiter.RecordSuccess(remoteIp, now);
            AuthEventLog.Write(_eventSink, "auth.register", "success",
                ("remoteIp", remoteIp),
                ("username", user.Username),
                ("userId", user.UserId));
            AuthMetrics.RecordOperation("register", "success", startTimestamp);
            recorded = true;
            var issuedAt = now;
            var expiresAt = issuedAt.Add(_tokenLifetime);
            string token = AuthTokenCodec.IssueV3(
                user.UserId, user.Username, Guid.NewGuid(), issuedAt, _tokenLifetime, _tokenSecret);
            return Task.FromResult(new RegisterReply
            {
                Success = true,
                UserId = user.UserId,
                AuthToken = token,
                ExpiresAtUnix = expiresAt.ToUnixTimeSeconds(),
            });
        }
        finally
        {
            if (!recorded)
                AuthMetrics.RecordOperation("register", "error", startTimestamp);
        }
    }

    /// <summary>
    /// パスワードを検証し、成功時に署名付きトークンを発行します。
    /// ユーザー不在とパスワード不一致は同じ失敗メッセージにし、アカウントの存在を漏らしません。
    /// 送信元 IP とユーザー名の両単位でレート制限し、すべての試行を監査ログへ記録します。
    /// </summary>
    /// <param name="request">受信したリクエスト。</param>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    public override Task<LoginReply> Login(LoginRequest request, ServerCallContext context)
    {
        const string invalidCredentials = "Invalid username or password.";

        long startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var now = DateTimeOffset.UtcNow;
        string remoteIp = ResolveRemoteIp(context);
        string usernameKey = AuthRateLimitKeys.BuildUsernameKey(request.Username);

        // PBKDF2・SQLite・監査ログのどこで例外が出ても operation count / duration を
        // 必ず 1 回だけ記録する。正常系の各 return 直前で記録した場合はここでは何もしない。
        bool recorded = false;
        try
        {
            bool ipBlocked = _loginLimiter.IsBlocked(remoteIp, now, out TimeSpan ipRetryAfter);
            bool userBlocked = _loginLimiter.IsBlocked(usernameKey, now, out TimeSpan userRetryAfter);
            if (ipBlocked || userBlocked)
            {
                TimeSpan retryAfter = ipRetryAfter > userRetryAfter ? ipRetryAfter : userRetryAfter;
                AuthEventLog.Write(_eventSink, "auth.login", "rate_limited",
                    ("remoteIp", remoteIp),
                    ("retryAfterSeconds", ((int)retryAfter.TotalSeconds).ToString()));
                // レート制限は認証失敗と原因が違うため outcome を分ける。
                AuthMetrics.RecordOperation("login", "rate_limited", startTimestamp);
                recorded = true;
                return Task.FromResult(new LoginReply { Success = false, Error = RateLimitedMessage });
            }

            var user = _users.FindByUsername(request.Username ?? string.Empty);
            if (user == null ||
                !PasswordHasher.Verify(request.Password ?? string.Empty, user.PasswordSalt, user.PasswordHash, user.HashIterations))
            {
                bool ipLocked = _loginLimiter.RecordFailure(remoteIp, now);
                bool userLocked = _loginLimiter.RecordFailure(usernameKey, now);
                AuthEventLog.Write(_eventSink, "auth.login", "failure",
                    ("remoteIp", remoteIp),
                    ("lockedOut", (ipLocked || userLocked) ? "true" : "false"));
                AuthMetrics.RecordOperation("login", "failure", startTimestamp);
                recorded = true;
                return Task.FromResult(new LoginReply { Success = false, Error = invalidCredentials });
            }

            var issuedAt = now;
            string token = AuthTokenCodec.IssueV3(
                user.UserId, user.Username, Guid.NewGuid(), issuedAt, _tokenLifetime, _tokenSecret);
            _users.UpdateLastLogin(user.UserId);
            _loginLimiter.RecordSuccess(remoteIp, now);
            _loginLimiter.RecordSuccess(usernameKey, now);

            var expiresAt = issuedAt.Add(_tokenLifetime);
            AuthEventLog.Write(_eventSink, "auth.login", "success",
                ("remoteIp", remoteIp),
                ("username", user.Username),
                ("userId", user.UserId),
                ("expiresAt", expiresAt.ToString("O")));
            AuthMetrics.RecordOperation("login", "success", startTimestamp);
            recorded = true;
            return Task.FromResult(new LoginReply
            {
                Success       = true,
                UserId        = user.UserId,
                AuthToken     = token,
                ExpiresAtUnix = expiresAt.ToUnixTimeSeconds(),
            });
        }
        finally
        {
            if (!recorded)
                AuthMetrics.RecordOperation("login", "error", startTimestamp);
        }
    }

    /// <summary>
    /// トークンの署名と有効期限を検証します（監視・デバッグツール向け）。
    /// この軽量な検証はレート制限せず、成功・失敗のすべてを監査ログへ記録します。
    /// </summary>
    /// <param name="request">受信したリクエスト。</param>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>非同期処理を表すタスク。</returns>
    public override Task<ValidateTokenReply> ValidateToken(ValidateTokenRequest request, ServerCallContext context)
    {
        AuthTokenValidationResult result = AuthTokenValidation.ValidateAndAudit(
            request.AuthToken, _tokenSecret, DateTimeOffset.UtcNow, ResolveRemoteIp(context));

        return Task.FromResult(new ValidateTokenReply
        {
            Valid         = result.Valid,
            UserId        = result.Valid ? result.UserId : string.Empty,
            ExpiresAtUnix = result.Valid ? result.ExpiresAtUtc.ToUnixTimeSeconds() : 0,
        });
    }

    /// <summary>
    /// 送信元 IP を取得します。取得できない場合は固定キーへまとめます。
    ///
    /// 直接受信した接続元が信頼プロキシ（traefik / HAProxy）の CIDR 内のときだけ
    /// <c>X-Forwarded-For</c> を読み、プロキシチェーンの外側にいる実クライアント IP を採用する。
    /// 信頼 CIDR 未設定のときは従来どおり直接の接続元を使い、偽装ヘッダーを採用しない。
    /// </summary>
    /// <param name="context">呼び出しコンテキスト。</param>
    /// <returns>絞り込みキーとして使う送信元識別子。</returns>
    private string ResolveRemoteIp(ServerCallContext context)
    {
        string peer = context?.Peer ?? string.Empty;
        if (_trustedProxies.IsEmpty)
            return AuthRateLimitKeys.BuildRemoteKey(peer);

        IPAddress? peerIp = context.GetHttpContext()?.Connection.RemoteIpAddress;
        if (peerIp is null || !_trustedProxies.IsTrusted(peerIp))
            return AuthRateLimitKeys.BuildRemoteKey(peer);

        IPAddress? client = _trustedProxies.ResolveForwardedClient(
            context.GetHttpContext()?.Request.Headers["X-Forwarded-For"].ToString());
        return AuthRateLimitKeys.BuildRemoteKeyFromIp(client);
    }
}
