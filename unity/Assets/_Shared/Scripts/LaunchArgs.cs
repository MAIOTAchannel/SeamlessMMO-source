using System;

/// <summary>
/// <c>-key value</c> 形式の起動引数を読み取ります（大文字小文字は区別しない）。
///
/// 例: <c>ZoneServer.exe -zonePort 10001 -zoneName Zone_A</c>
///
/// 以前は同じ走査が 2 か所にあった（<c>_Server</c> 側の <c>ServerLaunchArgs</c> と
/// <c>NetworkEndpointConfig</c> の private メソッド）。片方だけ直すと、同じ引数の解釈が
/// 呼び出し元によって変わるので 1 本に寄せてある。<c>_Shared</c> に置くのは、
/// クライアント・サーバーどちらからも同じ規則で読む必要があるため。
/// </summary>
public static class LaunchArgs
{
    /// <summary>
    /// 指定キーの次の引数を返します。
    /// </summary>
    /// <param name="key">引数キー（先頭の <c>-</c> を含む）。</param>
    /// <param name="fallback">見つからなかった場合に返す値。</param>
    /// <returns>見つかった値。無ければ <paramref name="fallback"/>。</returns>
    public static string GetString(string key, string fallback)
    {
        string[] args;
        try
        {
            args = Environment.GetCommandLineArgs();
        }
        catch (NotSupportedException)
        {
            // 一部のプラットフォームでは取得できない。既定値で続ける。
            return fallback;
        }

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }

        return fallback;
    }

    /// <summary>
    /// 指定キーの値を整数として解釈します。不正または未指定なら既定値を返します。
    /// </summary>
    /// <param name="key">引数キー。</param>
    /// <param name="fallback">解釈できない場合に返す値。</param>
    /// <returns>解釈した整数。</returns>
    public static int GetInt(string key, int fallback)
        => int.TryParse(GetString(key, null), out int parsed) ? parsed : fallback;

    /// <summary>指定したフラグが渡されているかを返します（値は取らない引数用）。</summary>
    /// <param name="key">引数キー。</param>
    /// <returns>渡されていれば <c>true</c>。</returns>
    public static bool HasArg(string key)
    {
        string[] args;
        try
        {
            args = Environment.GetCommandLineArgs();
        }
        catch (NotSupportedException)
        {
            return false;
        }

        foreach (string arg in args)
        {
            if (string.Equals(arg, key, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
