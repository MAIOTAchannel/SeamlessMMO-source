using Seamless.LoadTest;

namespace GatewayServer.Tests;

/// <summary>
/// 負荷試験ハーネスの引数解釈のテスト。
/// 不正な値を黙って受け取ると、測定が走った後で結果が無意味だったと分かることになる。
/// </summary>
public sealed class LoadTestOptionsTests
{
    [Theory]
    [InlineData("NaN")]
    [InlineData("nan")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("∞")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("")]
    public void Parse_InputHz_非有限や負値を拒否する(string value)
    {
        Assert.Throws<ArgumentException>(() => LoadTestOptions.Parse(["--input-hz", value]));
    }

    [Theory]
    [InlineData("0", 0d)]
    [InlineData("30", 30d)]
    [InlineData("0.5", 0.5d)]
    public void Parse_InputHz_有限な非負値を受け取る(string value, double expected)
    {
        LoadTestOptions options = LoadTestOptions.Parse(["--input-hz", value]);

        Assert.Equal(expected, options.InputHz);
    }

    [Fact]
    public void Parse_InputHz_小数点はロケールに依存せず解釈する()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // 小数点がカンマの文化圏でも "0.5" を 0.5 として読む（5 に化けない）。
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

            Assert.Equal(0.5d, LoadTestOptions.Parse(["--input-hz", "0.5"]).InputHz);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Parse_値の無いオプションを拒否する()
    {
        Assert.Throws<ArgumentException>(() => LoadTestOptions.Parse(["--input-hz"]));
    }
}
