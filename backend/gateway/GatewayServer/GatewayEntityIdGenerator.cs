using System;
using System.Globalization;
using System.Text;

namespace GatewayServer;

/// <summary>
/// パーティ・ギルドのように「Gateway が採番して、他 Gateway と同じ空間で使う」ID を作る採番器（#29-2）。
///
/// 何を防ぐか: 以前は各プロセスが <c>party-1</c> / <c>guild-1</c> と自前の連番を振っていた。
/// 単一 Gateway では衝突しないが、共有ストアを差した瞬間に **2 台が同じ ID を別の実体へ割り当てる**。
/// <c>IPartyStore.SaveParty</c> / <c>IGuildStore.SaveGuild</c> は上書き保存なので、
/// 衝突しても例外は出ず、片方のパーティ／ギルドが静かに消える（メンバーの所属だけが残り、
/// 「所属しているのに実体が無い」状態になる）。ここで採番段階から衝突しない形にしておく。
///
/// ID の形: <c>{種別}-{gatewayId}-{起動スタンプ}-{連番}</c>（例: <c>guild-gateway-0-1a2b3c-7</c>）。
///
/// - **不透明な GUID にしない。** ID はログ・メトリクス・障害調査で人が読む。
///   「どの Gateway がいつ採番したか」が目で分かる形のほうが、2 台構成の切り分けで効く。
/// - **gatewayId を短縮しない。** Kubernetes の Pod 名は <c>gateway-7d9f8b6c5d-abcde</c> のように
///   前方が共通で末尾だけが違う。頭で切り詰めると別 Pod が同じ ID を名乗る。
///   長さは <see cref="GatewayIdentity.MaxIdLength"/> で既に頭打ちになっている。
/// - **起動スタンプを入れる理由**: gatewayId + 連番だけだと、同じ Gateway が再起動したときに
///   連番が 1 に戻る。共有ストアには再起動前に作ったパーティ／ギルドが残っているので、
///   再起動直後の採番がそれを上書きする。起動スタンプが違えば衝突しない。
/// </summary>
internal sealed class GatewayEntityIdGenerator
{
    /// <summary>パーティ ID の種別。従来の <c>party-N</c> と同じ接頭辞を保つ。</summary>
    public const string PartyKind = "party";

    /// <summary>ギルド ID の種別。従来の <c>guild-N</c> と同じ接頭辞を保つ。</summary>
    public const string GuildKind = "guild";

    /// <summary>
    /// 起動スタンプの基準時刻。UNIX epoch ではなくここを基準にしているのは、
    /// base36 で 6 桁に収めて ID を短く保つため（2088 年まで 6 桁）。
    /// </summary>
    private static readonly DateTime StampEpochUtc = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly object _gate = new();
    private long _sequence;

    /// <param name="gatewayId">採番元の Gateway ID（<see cref="GatewayIdentity.Id"/>）。</param>
    /// <param name="bootUtc">このプロセスが採番を始めた時刻。通常は起動時刻。</param>
    public GatewayEntityIdGenerator(string gatewayId, DateTime bootUtc)
    {
        GatewayId = string.IsNullOrWhiteSpace(gatewayId) ? GatewayIdentity.FallbackId : gatewayId;
        BootStamp = EncodeStamp(bootUtc);
    }

    /// <summary>採番元の Gateway ID。</summary>
    public string GatewayId { get; }

    /// <summary>このプロセスの起動スタンプ（base36）。</summary>
    public string BootStamp { get; }

    /// <summary>
    /// 環境変数から Gateway ID を決めて採番器を作ります。
    /// 本番の組み立ては <see cref="GatewayComposition"/> が行うので、こちらは
    /// 引数なしで <c>PartyService</c> / <c>GuildService</c> を作るテスト等の保険。
    /// </summary>
    public static GatewayEntityIdGenerator CreateDefault()
        => new(GatewayIdentity.FromEnvironment().Id, DateTime.UtcNow);

    /// <summary>
    /// 指定種別の ID がすべて共有する接頭辞（連番の直前まで）。
    /// 「この ID は自分がこの起動で採番したか」を判定するのに使う。
    /// </summary>
    /// <param name="kind">種別（<see cref="PartyKind"/> など）。</param>
    /// <returns>末尾が '-' の接頭辞。</returns>
    public string PrefixFor(string kind)
        => string.Concat(kind, "-", GatewayId, "-", BootStamp, "-");

    /// <summary>新しい ID を 1 つ払い出します。スレッドセーフ。</summary>
    /// <param name="kind">種別（<see cref="PartyKind"/> など）。</param>
    /// <returns>他 Gateway・他起動と衝突しない ID。</returns>
    public string Next(string kind)
    {
        long next;
        lock (_gate)
            next = ++_sequence;

        return PrefixFor(kind) + next.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 既に存在する ID を採番器に知らせ、必要なら連番をその先へ進めます。
    ///
    /// 何のためか: ギルドは永続化されており、起動直後に保存済みレジストリを読み込む
    /// （<c>GuildService.ImportState</c>）。同じ秒のうちにプロセスが再起動すると起動スタンプまで一致し、
    /// 連番 1 から振り直して**保存済みギルドを上書きしてしまう**。読み込んだ ID をここへ通せば、
    /// 自分の接頭辞に一致するものだけを見て連番を追い越せる。
    ///
    /// 連番は**下げない**。<c>ImportState</c> は保存競合のロールバックでも呼ばれるため、
    /// そこで巻き戻すと「一度払い出した ID をもう一度払い出す」ようになる。
    /// </summary>
    /// <param name="kind">種別。</param>
    /// <param name="id">既存の ID。自分の採番でなければ無視される。</param>
    public void ObserveExistingId(string kind, string? id)
    {
        if (string.IsNullOrEmpty(id))
            return;

        string prefix = PrefixFor(kind);
        if (!id.StartsWith(prefix, StringComparison.Ordinal))
            return;

        if (!long.TryParse(
                id.AsSpan(prefix.Length),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long observed))
        {
            return;
        }

        lock (_gate)
        {
            if (observed > _sequence)
                _sequence = observed;
        }
    }

    /// <summary>秘密情報を含まない、起動ログ用の一行要約を返します。</summary>
    public string DescribeForLog()
        => $"entityIdPrefix={PrefixFor(PartyKind)}… / {PrefixFor(GuildKind)}…";

    /// <summary>時刻を base36 の短い文字列へ変換します（小文字・英数字のみ）。</summary>
    private static string EncodeStamp(DateTime utc)
    {
        long seconds = (long)(utc.ToUniversalTime() - StampEpochUtc).TotalSeconds;

        // 基準時刻より前（テストの固定時刻や、時計が大きくずれたホスト）でも
        // ID が壊れないように 0 で床を張る。衝突耐性は連番と gatewayId 側で担保している。
        if (seconds < 0)
            seconds = 0;

        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (seconds == 0)
            return "0";

        var builder = new StringBuilder(8);
        while (seconds > 0)
        {
            builder.Insert(0, digits[(int)(seconds % 36)]);
            seconds /= 36;
        }

        return builder.ToString();
    }
}
