using Backend.Shared;

namespace AuthServer;

internal delegate void AuthAuditWriter(
    string eventName,
    string outcome,
    params (string Key, string? Value)[] fields);

internal readonly record struct AuthTokenValidationResult(
    bool Valid,
    string UserId,
    DateTimeOffset ExpiresAtUtc);

/// <summary>トークン検証と、その結果の監査記録を一つの処理として実行します。</summary>
internal static class AuthTokenValidation
{
    /// <summary>
    /// トークンを検証し、成功・失敗のどちらも <c>auth.validate</c> として記録します。
    /// </summary>
    /// <param name="token">検証するトークン。</param>
    /// <param name="secret">署名用の共有秘密。</param>
    /// <param name="nowUtc">現在時刻。</param>
    /// <param name="remoteIp">監査ログへ記録する送信元 IP キー。</param>
    /// <param name="auditWriter">テストで差し替え可能な監査ログ出力先。</param>
    /// <returns>検証結果。</returns>
    public static AuthTokenValidationResult ValidateAndAudit(
        string token,
        string secret,
        DateTimeOffset nowUtc,
        string remoteIp,
        AuthAuditWriter? auditWriter = null)
    {
        bool valid = AuthTokenCodec.TryValidate(
            token, secret, nowUtc, out string userId, out DateTimeOffset expiresAtUtc);

        auditWriter ??= AuthEventLog.Write;
        if (valid)
        {
            auditWriter(
                "auth.validate",
                "success",
                ("remoteIp", remoteIp),
                ("userId", userId),
                ("expiresAt", expiresAtUtc.ToString("O")));
        }
        else
        {
            auditWriter("auth.validate", "failure", ("remoteIp", remoteIp));
        }

        return new AuthTokenValidationResult(valid, userId, expiresAtUtc);
    }
}
