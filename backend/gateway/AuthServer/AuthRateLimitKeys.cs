using System;

namespace AuthServer;

/// <summary>
/// <see cref="LoginRateLimiter"/> へ渡す識別子の作り方（docs/system-gap-analysis.md 3.2）。
///
/// 送信元 IP 由来のキーとユーザー名由来のキーは接頭辞で分け、
/// ユーザー名 "ip:1.2.3.4" のような入力で IP 側の集計を汚せないようにする。
/// </summary>
internal static class AuthRateLimitKeys
{
    /// <summary>IP 由来のキーの接頭辞。</summary>
    public const string RemotePrefix = "ip:";

    /// <summary>ユーザー名由来のキーの接頭辞。</summary>
    public const string UsernamePrefix = "user:";

    /// <summary>送信元が特定できないときのキー。</summary>
    public const string UnknownRemoteKey = RemotePrefix + "unknown";

    /// <summary>
    /// ユーザー名から絞り込みキーを作ります。大文字小文字は区別しません。
    /// </summary>
    /// <param name="username">申告されたユーザー名。</param>
    /// <returns>絞り込みキー。ユーザー名が空なら空文字。</returns>
    public static string BuildUsernameKey(string? username)
        => string.IsNullOrWhiteSpace(username)
            ? string.Empty
            : UsernamePrefix + username.Trim().ToLowerInvariant();

    /// <summary>
    /// gRPC の <c>ServerCallContext.Peer</c>（例: <c>ipv4:127.0.0.1:54321</c>）から
    /// ポートを落とした送信元キーを作ります。
    /// </summary>
    /// <param name="peer">呼び出し元の peer 文字列。</param>
    /// <returns>絞り込みキー。</returns>
    public static string BuildRemoteKey(string? peer)
    {
        if (string.IsNullOrWhiteSpace(peer))
            return UnknownRemoteKey;

        string trimmed = peer.Trim();
        int lastColon = trimmed.LastIndexOf(':');
        string withoutPort = lastColon > 0 ? trimmed[..lastColon] : trimmed;
        return RemotePrefix + withoutPort;
    }

    /// <summary>
    /// 解決済みの送信元 IP から絞り込みキーを作ります。
    /// 信頼プロキシ経由で <c>X-Forwarded-For</c> を解決した結果に使う。
    /// </summary>
    /// <param name="address">採用したクライアント IP。</param>
    /// <returns>絞り込みキー。</returns>
    public static string BuildRemoteKeyFromIp(System.Net.IPAddress? address)
        => address is null ? UnknownRemoteKey : RemotePrefix + address;
}
