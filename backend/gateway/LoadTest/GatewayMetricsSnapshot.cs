using System.Globalization;
using System.Net.Http;

namespace Seamless.LoadTest;

/// <summary>
/// Gateway の /metrics を 1 回取得した結果。
///
/// 段ごとに生テキストを保存しておくと、あとから Prometheus へ取り込まなくても
/// 「どの段で何が増えたか」を差分で追える。ヒストグラムのバケットもそのまま残る。
/// </summary>
internal sealed class GatewayMetricsSnapshot
{
    private readonly Dictionary<string, double> _series;

    private GatewayMetricsSnapshot(string rawText, Dictionary<string, double> series)
    {
        RawText = rawText;
        _series = series;
    }

    /// <summary>取得した生テキスト。</summary>
    public string RawText { get; }

    /// <summary>取得できた系列数。</summary>
    public int SeriesCount => _series.Count;

    /// <summary>
    /// /metrics を取得します。取得できなければ <c>null</c> を返す。
    /// 計測が未実装の段階でも負荷試験自体は続行できるようにするため、例外にはしない。
    /// </summary>
    /// <param name="metricsPort">Gateway の /metrics ポート。</param>
    /// <param name="cancellation">中断トークン。</param>
    /// <returns>スナップショット。失敗時は <c>null</c>。</returns>
    public static async Task<GatewayMetricsSnapshot?> FetchAsync(int metricsPort, CancellationToken cancellation)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string text = await http.GetStringAsync(
                $"http://127.0.0.1:{metricsPort}/metrics", cancellation);

            return FromText(text);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 取得済みのテキストからスナップショットを組み立てます。HTTP を伴わないため、
    /// ユニットテストで固定の /metrics 本文を与えて検証するのに使う。
    /// </summary>
    /// <param name="rawText">/metrics の本文。</param>
    /// <returns>スナップショット。</returns>
    internal static GatewayMetricsSnapshot FromText(string rawText) => new(rawText, Parse(rawText));

    /// <summary>
    /// 名前が前方一致する系列の合計を返します。ラベル違いはまとめて足す。
    /// </summary>
    /// <param name="namePrefix">系列名の先頭。</param>
    /// <returns>合計値。該当なしなら 0。</returns>
    public double Sum(string namePrefix)
        => _series
            .Where(entry => entry.Key.StartsWith(namePrefix, StringComparison.Ordinal))
            .Sum(entry => entry.Value);

    /// <summary>
    /// 前回スナップショットからの増分を返します。
    /// </summary>
    /// <param name="previous">前回。<c>null</c> なら今回の値をそのまま返す。</param>
    /// <param name="namePrefix">系列名の先頭。</param>
    /// <returns>増分。</returns>
    public double Delta(GatewayMetricsSnapshot? previous, string namePrefix)
        => Sum(namePrefix) - (previous?.Sum(namePrefix) ?? 0);

    /// <summary>
    /// メトリクス名が完全一致し、かつ指定したラベルの断片（例: <c>socket="client"</c>）を
    /// すべて含む系列だけを合計します。ラベルの並び順に依存しないための Contains 判定であり、
    /// また <c>Sum(string)</c> の前方一致と違って "packet_loss" が "packet_loss_percent" まで
    /// 拾ってしまうような取り違えを避けられます。
    /// </summary>
    /// <param name="metricName">系列名（ラベルを除いた部分と完全一致）。</param>
    /// <param name="labelFragments">系列名に含まれているべきラベル文字列の断片。</param>
    /// <returns>合計値。該当なしなら 0。</returns>
    public double SumExact(string metricName, params string[] labelFragments)
        => _series
            .Where(entry => MatchesExact(entry.Key, metricName, labelFragments))
            .Sum(entry => entry.Value);

    /// <summary>
    /// <see cref="SumExact"/> の前回スナップショットからの増分版。
    /// </summary>
    /// <param name="previous">前回。<c>null</c> なら今回の値をそのまま返す。</param>
    /// <param name="metricName">系列名（ラベルを除いた部分と完全一致）。</param>
    /// <param name="labelFragments">系列名に含まれているべきラベル文字列の断片。</param>
    /// <returns>増分。</returns>
    public double DeltaExact(GatewayMetricsSnapshot? previous, string metricName, params string[] labelFragments)
        => SumExact(metricName, labelFragments) - (previous?.SumExact(metricName, labelFragments) ?? 0);

    private static bool MatchesExact(string seriesKey, string metricName, string[] labelFragments)
    {
        int brace = seriesKey.IndexOf('{');
        string name = brace < 0 ? seriesKey : seriesKey[..brace];
        if (!string.Equals(name, metricName, StringComparison.Ordinal))
            return false;

        foreach (string fragment in labelFragments)
        {
            if (!seriesKey.Contains(fragment, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>
    /// テキスト形式を系列名（ラベル込み）と値へ分解します。
    /// </summary>
    /// <param name="text">/metrics の本文。</param>
    /// <returns>系列名から値への辞書。</returns>
    private static Dictionary<string, double> Parse(string text)
    {
        var series = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            int separator = line.LastIndexOf(' ');
            if (separator <= 0)
                continue;

            string name = line[..separator];
            if (!double.TryParse(
                    line[(separator + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                continue;
            }

            series[name] = value;
        }

        return series;
    }
}
