using System;

/// <summary>取引実証モードの明示 opt-in を解決します。</summary>
public static class TradeProofMode
{
    public const int ProtocolVersion = 1;
    private const string EnvironmentVariable = "SEAMLESS_TRADE_PROOF";

    public static bool IsEnabled(string[] args = null, string environmentValue = null)
    {
        args ??= Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "-tradeProof", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        environmentValue ??= Environment.GetEnvironmentVariable(EnvironmentVariable);
        return string.Equals(environmentValue, "1", StringComparison.Ordinal);
    }
}
