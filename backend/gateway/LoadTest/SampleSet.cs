namespace Seamless.LoadTest;

/// <summary>
/// 遅延サンプルの集計結果。単位はすべてミリ秒。
/// </summary>
/// <param name="Count">サンプル数。</param>
/// <param name="Mean">平均。</param>
/// <param name="P50">中央値。</param>
/// <param name="P95">95 パーセンタイル。</param>
/// <param name="P99">99 パーセンタイル。</param>
/// <param name="Max">最大値。</param>
internal readonly record struct SampleSummary(int Count, double Mean, double P50, double P95, double P99, double Max)
{
    /// <summary>1 行で読める形へ整形します。</summary>
    /// <returns>整形済み文字列。</returns>
    public override string ToString()
        => Count == 0
            ? "n=0"
            : $"n={Count} mean={Mean:F1}ms p50={P50:F1}ms p95={P95:F1}ms p99={P99:F1}ms max={Max:F1}ms";
}

/// <summary>
/// 複数スレッドから積まれる遅延サンプルの入れ物。
///
/// 負荷試験中は 1 サンプルあたりの記録コストが測定値そのものを歪めるため、
/// 集計は取り出し時にまとめて行い、記録側は追加だけに留める。
/// </summary>
internal sealed class SampleSet
{
    private readonly object _gate = new();
    private readonly List<double> _samples = new();

    /// <summary>サンプルを 1 件追加します。</summary>
    /// <param name="milliseconds">観測値（ミリ秒）。</param>
    public void Add(double milliseconds)
    {
        lock (_gate)
            _samples.Add(milliseconds);
    }

    /// <summary>これまでのサンプル数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
                return _samples.Count;
        }
    }

    /// <summary>
    /// 現時点のサンプルを集計します。呼び出してもサンプルは消えません。
    /// </summary>
    /// <returns>集計結果。</returns>
    public SampleSummary Summarize()
    {
        double[] copy;
        lock (_gate)
            copy = _samples.ToArray();

        if (copy.Length == 0)
            return new SampleSummary(0, 0, 0, 0, 0, 0);

        Array.Sort(copy);
        return new SampleSummary(
            copy.Length,
            copy.Average(),
            Quantile(copy, 0.50),
            Quantile(copy, 0.95),
            Quantile(copy, 0.99),
            copy[^1]);
    }

    /// <summary>
    /// 直近の区間だけを切り出して集計するため、現在のサンプルを捨てます。
    /// 段階的に人数を増やす試験では、前の段の値を引きずらないようにここで区切る。
    /// </summary>
    public void Reset()
    {
        lock (_gate)
            _samples.Clear();
    }

    /// <summary>
    /// 昇順に並んだ配列から線形補間でパーセンタイルを求めます。
    /// </summary>
    /// <param name="sorted">昇順の配列。</param>
    /// <param name="quantile">0〜1 の分位。</param>
    /// <returns>分位点の値。</returns>
    private static double Quantile(double[] sorted, double quantile)
    {
        if (sorted.Length == 1)
            return sorted[0];

        double position = quantile * (sorted.Length - 1);
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        if (lower == upper)
            return sorted[lower];

        double weight = position - lower;
        return (sorted[lower] * (1 - weight)) + (sorted[upper] * weight);
    }
}
