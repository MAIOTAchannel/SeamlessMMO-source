using System;
using System.Text;

namespace GatewayServer;

/// <summary>
/// この Gateway プロセスを識別する ID（#29 対応）。
///
/// なぜ要るか: セッションの所有権は「どの Gateway が持っているか」で表す。ID が無いと
/// 所有権レコードを書けず、「自分のセッション」と「他方のセッション」を区別できない。
/// 区別できないまま 2 台構成にすると、他方が所有するセッション宛のパケットが
/// <c>GatewayServer.OnTargetedPacket</c> で無言のまま捨てられる（ログにもエラーにも出ない）。
///
/// 既定値をランダムにしない理由: 再起動のたびに ID が変わると、共有ストア上に
/// 二度と回収されない死んだ所有者の記録が積み上がり、そのセッションはリース期限が来るまで
/// どの Gateway も引き取れない。ホスト名（Kubernetes では Pod 名）は同じ実体に対して
/// 安定していて、かつ Pod 間では一意なので、既定値にはこれを使う。
/// </summary>
internal sealed class GatewayIdentity
{
    /// <summary>ID を明示したいときの環境変数。単一 Gateway 構成では設定不要。</summary>
    public const string GatewayIdVariable = "GATEWAY_ID";

    /// <summary>どこからも ID を得られなかった場合の最終手段。</summary>
    public const string FallbackId = "gateway-local";

    /// <summary>ID に許す最大長。共有ストアのキーに埋め込むため、無制限には伸ばさない。</summary>
    public const int MaxIdLength = 64;

    private GatewayIdentity(string id, bool isExplicit)
    {
        Id = id;
        IsExplicit = isExplicit;
    }

    /// <summary>この Gateway プロセスの ID。</summary>
    public string Id { get; }

    /// <summary><see cref="GatewayIdVariable"/> で明示されたか。false なら派生した既定値。</summary>
    public bool IsExplicit { get; }

    /// <summary>プロセスの環境変数から ID を決めます。</summary>
    public static GatewayIdentity FromEnvironment()
        => FromEnvironment(Environment.GetEnvironmentVariable, Environment.MachineName);

    /// <summary>
    /// 任意の環境変数リーダーから ID を決めます（テスト用）。
    /// </summary>
    /// <param name="read">環境変数名から値を返す関数。未設定は <c>null</c>。</param>
    /// <param name="machineName">環境変数から得られなかったときに使うホスト名。</param>
    /// <returns>正規化済みの ID。</returns>
    public static GatewayIdentity FromEnvironment(Func<string, string?> read, string? machineName)
    {
        if (read is null) throw new ArgumentNullException(nameof(read));

        string? explicitId = Normalize(read(GatewayIdVariable));
        if (explicitId is not null)
            return new GatewayIdentity(explicitId, isExplicit: true);

        // HOSTNAME は Kubernetes が Pod 名を入れる。replicas > 1 でも Pod ごとに違い、
        // 再起動しても StatefulSet なら同じ名前が戻ってくる。
        string? derived = Normalize(read("HOSTNAME")) ?? Normalize(machineName);
        return new GatewayIdentity(derived ?? FallbackId, isExplicit: false);
    }

    /// <summary>秘密情報を含まない、起動ログ用の一行要約を返します。</summary>
    public string DescribeForLog()
        => $"gatewayId={Id} ({(IsExplicit ? "explicit" : "derived")})";

    public override string ToString() => Id;

    /// <summary>
    /// 共有ストアのキーとして扱える形へ正規化します。空白・記号は '-' に潰し、
    /// 大小文字の違いで別 Gateway に見えないよう小文字へ揃えます。
    /// </summary>
    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var builder = new StringBuilder(Math.Min(value.Length, MaxIdLength));
        foreach (char c in value.Trim())
        {
            if (builder.Length >= MaxIdLength)
                break;

            if (char.IsLetterOrDigit(c))
                builder.Append(char.ToLowerInvariant(c));
            else if (c is '-' or '_' or '.')
                builder.Append(c);
            else
                builder.Append('-');
        }

        string normalized = builder.ToString().Trim('-');
        return normalized.Length == 0 ? null : normalized;
    }
}
