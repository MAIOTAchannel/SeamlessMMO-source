namespace GatewayServer;

/// <summary>管理操作は通常ログイン済みでも明示 allowlist に存在するユーザーだけを許可します。</summary>
internal sealed class AdminAuthorization
{
    private readonly HashSet<string> _allowedUserIds;

    private AdminAuthorization(HashSet<string> allowedUserIds) => _allowedUserIds = allowedUserIds;

    internal static AdminAuthorization FromEnvironment() => FromValue(Environment.GetEnvironmentVariable("SEAMLESS_ADMIN_USER_IDS"));

    internal static AdminAuthorization FromValue(string? raw)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(raw))
            foreach (string candidate in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (candidate.Length <= 256 && candidate.IndexOfAny(new[] { '\0', '\r', '\n' }) < 0) values.Add(candidate);
        return new AdminAuthorization(values);
    }

    internal bool IsAllowed(GatewaySession session) => session is not null && !session.IsDevelopmentTokenSession && _allowedUserIds.Contains(session.UserId);
}
