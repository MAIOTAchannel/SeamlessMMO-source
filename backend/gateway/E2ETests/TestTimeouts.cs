using System.Globalization;

namespace Seamless.E2ETests;

/// <summary>
/// E2E テスト全体で共有するタイムアウトの倍率。
///
/// self-hosted runner が他ジョブと資源を取り合って遅くなる時間帯があり、
/// 各テストクラスが固定秒数で組んでいる待ち時間だけがボトルネックになって flake する。
/// 環境変数 <c>SEAMLESS_TEST_TIMEOUT_SCALE</c>（既定 1.0）を掛けることで、
/// CI 側だけ待ち時間を伸ばせるようにする（テスト内容・assert は変えない）。
/// </summary>
internal static class TestTimeouts
{
    /// <summary>環境変数から読み取った倍率。未設定・不正値・0 以下なら 1.0。</summary>
    public static readonly double Scale = ResolveScale();

    /// <summary><see cref="TestGameClient.WaitFor"/> がタイムアウト省略時に使う既定値（スケール込み）。</summary>
    public static readonly TimeSpan Default = Scaled(TimeSpan.FromSeconds(10));

    /// <summary>基準となる <paramref name="baseline"/> に <see cref="Scale"/> を掛けます。</summary>
    /// <param name="baseline">CI 未介入時の基準時間。</param>
    /// <returns>倍率を適用した時間。</returns>
    public static TimeSpan Scaled(TimeSpan baseline) => TimeSpan.FromTicks((long)(baseline.Ticks * Scale));

    private static double ResolveScale()
    {
        string? raw = Environment.GetEnvironmentVariable("SEAMLESS_TEST_TIMEOUT_SCALE");
        if (!string.IsNullOrWhiteSpace(raw) &&
            double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        return 1.0;
    }
}
