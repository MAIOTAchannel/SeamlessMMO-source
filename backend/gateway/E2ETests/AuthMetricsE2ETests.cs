using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Auth.V1;
using Xunit;

namespace Seamless.E2ETests;

/// <summary>
/// Auth の /metrics が実際に出す内容を確かめます。
///
/// これは「出ていることと正しいことは別」（docs/performance-todo_20260903.md §0）への対処です。
/// バケット範囲もラベルもコードを読めば正しく見えるのに、実行して初めて分かる欠落が
/// この計測では繰り返し見つかっている。ここでは実際に呼んでから /metrics を読む。
/// </summary>
public class AuthMetricsE2ETests
{
    [Fact]
    public async Task LoginHistogram_CoversTheSloThreshold_AndRateLimitingHasItsOwnOutcome()
    {
        using var cluster = TestCluster.Start();
        var (channel, client) = cluster.CreateAuthClient();
        using (channel)
        {
            string username = "metrics-" + Guid.NewGuid().ToString("N")[..8];
            RegisterReply registered = await client.RegisterAsync(
                new RegisterRequest { Username = username, Password = "correct-horse-battery" });
            Assert.True(registered.Success, registered.Error);

            LoginReply ok = await client.LoginAsync(
                new LoginRequest { Username = username, Password = "correct-horse-battery" });
            Assert.True(ok.Success, ok.Error);

            // 既定は 5 分窓で 10 回失敗すると 15 分ロック。ロックに入るまで叩く。
            string? lastError = null;
            for (var attempt = 0; attempt < 15; attempt++)
            {
                LoginReply failed = await client.LoginAsync(
                    new LoginRequest { Username = username, Password = "wrong-password" });
                lastError = failed.Error;
                if (failed.Error == "Too many attempts. Try again later.")
                    break;
            }

            Assert.Equal("Too many attempts. Try again later.", lastError);
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string metrics = await http.GetStringAsync($"{cluster.AuthAddress}/metrics");

        // §7 の login SLO は 1.5 秒。最上位バケットが 1.0 のままだと histogram_quantile が
        // 1.0 で頭打ちになり、違反そのものを表現できない。
        Assert.Contains("auth_operation_duration_seconds_bucket", metrics);
        Assert.True(
            HasBucket(metrics, "1.5"),
            "login SLO の 1.5 秒を跨ぐバケットが無い。/metrics:" + Environment.NewLine + metrics);

        // レート制限と認証失敗を同じ outcome にまとめると、締め出しの発生が失敗数に紛れる。
        Assert.Contains("auth_operations_total{operation=\"login\",outcome=\"rate_limited\"}", metrics);
        Assert.Contains("auth_operations_total{operation=\"login\",outcome=\"failure\"}", metrics);
        Assert.Contains("auth_operations_total{operation=\"login\",outcome=\"success\"}", metrics);
    }

    /// <summary>指定した上限値のバケット行が出ているかを判定します。</summary>
    /// <param name="metrics">/metrics の応答本文。</param>
    /// <param name="upperBound">バケットの上限（Prometheus の <c>le</c> ラベル）。</param>
    /// <returns>見つかれば <c>true</c>。</returns>
    private static bool HasBucket(string metrics, string upperBound)
        => metrics.Split('\n').Any(line =>
            line.StartsWith("auth_operation_duration_seconds_bucket", StringComparison.Ordinal)
            && line.Contains($"le=\"{upperBound}\"", StringComparison.Ordinal));
}
