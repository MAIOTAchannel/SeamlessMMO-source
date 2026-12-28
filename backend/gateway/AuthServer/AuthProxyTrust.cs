using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace AuthServer;

/// <summary>
/// 信頼できるリバースプロキシ（traefik / HAProxy 経由の <c>X-Forwarded-For</c>）の扱い。
///
/// 直接受信した接続元（<c>ServerCallContext.Peer</c> / Kestrel の RemoteIpAddress）が
/// 信頼 CIDR 内のときだけ <c>X-Forwarded-For</c> を読み、右から順に信頼 CIDR 内の
/// ホップを辿って最初の「信頼されていない」クライアント IP を採用する。
///
/// CIDR は <c>AUTH_TRUSTED_PROXY_CIDRS</c>（カンマ区切り、例: <c>10.42.0.0/16,10.99.0.1/32</c>）
/// で明示設定した場合にだけ有効で、未設定なら従来どおり直接の接続元を使う。
/// これにより一般クライアントからの偽装ヘッダーは採用されない。
/// </summary>
internal sealed class AuthProxyTrust
{
    private readonly List<(IPAddress Network, int Prefix)> _cidrs;

    private AuthProxyTrust(List<(IPAddress, int)> cidrs) => _cidrs = cidrs;

    /// <summary>信頼プロキシが設定されていない（<c>X-Forwarded-For</c> を読まない）ことを示します。</summary>
    public bool IsEmpty => _cidrs.Count == 0;

    /// <summary>
    /// カンマ区切りの CIDR 一覧を解釈します。空や未設定は空の信頼集合になります。
    /// </summary>
    /// <param name="value">カンマ区切りの CIDR 一覧。</param>
    /// <exception cref="AuthServerConfigurationException">書式不正の項目がある場合。</exception>
    public static AuthProxyTrust Parse(string? value)
    {
        List<(IPAddress, int)> cidrs = new();
        if (string.IsNullOrWhiteSpace(value))
            return new AuthProxyTrust(cidrs);

        foreach (string raw in value.Split(','))
        {
            string entry = raw.Trim();
            if (entry.Length == 0)
                continue;

            if (!TryParseCidr(entry, out IPAddress network, out int prefix))
                throw new AuthServerConfigurationException(
                    $"AUTH_TRUSTED_PROXY_CIDRS の項目を解釈できません: {entry}");
            cidrs.Add((network, prefix));
        }

        return new AuthProxyTrust(cidrs);
    }

    /// <summary>
    /// CIDR 1項目（<c>10.42.0.0/16</c> 形式。プレフィックス長省略時は単一アドレス）を解釈します。
    /// </summary>
    /// <param name="value">CIDR 文字列。</param>
    /// <param name="network">ネットワークアドレス（ホスト部を0に正規化）。</param>
    /// <param name="prefix">プレフィックス長。</param>
    /// <returns>解釈できたか。</returns>
    public static bool TryParseCidr(string value, out IPAddress network, out int prefix)
    {
        network = IPAddress.None;
        prefix = 0;

        string entry = value.Trim();
        int slash = entry.IndexOf('/');
        string addressText = slash < 0 ? entry : entry[..slash];
        if (!IPAddress.TryParse(addressText, out IPAddress? address))
            return false;

        int maxPrefix = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        if (slash < 0)
        {
            prefix = maxPrefix;
        }
        else if (!int.TryParse(entry[(slash + 1)..], out prefix) || prefix < 0 || prefix > maxPrefix)
        {
            return false;
        }

        network = Mask(address, prefix);
        return true;
    }

    /// <summary>
    /// 接続元が信頼プロキシの CIDR 内かを判定します。
    /// </summary>
    /// <param name="address">直接の接続元 IP。</param>
    /// <returns>信頼集合内なら true。</returns>
    public bool IsTrusted(IPAddress address)
    {
        if (_cidrs.Count == 0 || address is null)
            return false;

        // デュアルスタックの待ち受けでは IPv4 接続が ::ffff:a.b.c.d（IPv4-mapped）で届く。
        // IPv4 CIDR と突き合わせるために先に正規化する。
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        foreach ((IPAddress network, int prefix) in _cidrs)
        {
            if (network.AddressFamily != address.AddressFamily)
                continue;

            if (Mask(address, prefix).Equals(network))
                return true;
        }

        return false;
    }

    /// <summary>
    /// <c>X-Forwarded-For</c> ヘッダーから、信頼チェーンの外側にいる最初の
    /// クライアント IP を右から左へ辿って採用します。
    /// </summary>
    /// <param name="forwardedFor">ヘッダー値（未設定や空もあり得る）。</param>
    /// <returns>採用したクライアント IP。全ホップが信頼内・解釈不能・未設定のときは null。</returns>
    public IPAddress? ResolveForwardedClient(string? forwardedFor)
    {
        // 信頼プロキシが未設定のときは X-Forwarded-For を一切採用しない。
        if (_cidrs.Count == 0 || string.IsNullOrWhiteSpace(forwardedFor))
            return null;

        string[] entries = forwardedFor.Split(',');
        for (int index = entries.Length - 1; index >= 0; index--)
        {
            if (!IPAddress.TryParse(entries[index].Trim(), out IPAddress? address))
                return null;   // 偽装・壊れた項目が混ざったら丸ごと信頼しない

            if (!IsTrusted(address))
                return address;
        }

        return null;
    }

    private static IPAddress Mask(IPAddress address, int prefix)
    {
        byte[] bytes = address.GetAddressBytes();
        int totalBits = bytes.Length * 8;
        for (int bit = prefix; bit < totalBits; bit++)
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        return new IPAddress(bytes);
    }
}
