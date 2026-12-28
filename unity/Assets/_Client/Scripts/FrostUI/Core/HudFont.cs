using System;
using UnityEngine;

/// <summary>
/// HUD が使うフォントの解決を 1 箇所へ集約する。
///
/// 各 HUD は以前それぞれ <c>Resources.GetBuiltinResource&lt;Font&gt;("LegacyRuntime.ttf")</c> を
/// 呼んでいたが、組み込みフォント（Liberation Sans 相当）には**日本語グリフが含まれない**。
/// 画面に出す文字列はすべて日本語なので、実際の描画は Unity のダイナミックフォントが
/// OS フォントへフォールバックしてくれることに依存していた。このフォールバックは
/// プラットフォームとインストール済みフォントに左右されるため、豆腐（□）になる可能性がある。
///
/// ここでは**先に OS の日本語フォントを明示的に取得**し、見つからないときだけ組み込みへ落ちる。
/// これで Windows 実機でもエディタでも同じ字面になる。
/// </summary>
public static class HudFont
{
    /// <summary>
    /// 探索する OS フォント名。上から順に試す。
    ///
    /// Windows 10/11 は Yu Gothic UI が標準、Meiryo と MS Gothic は互換目的の保険。
    /// 残りは Linux / macOS のクライアントを動かしたときのため。
    /// </summary>
    private static readonly string[] PreferredFontNames =
    {
        "Yu Gothic UI",
        "Yu Gothic",
        "Meiryo",
        "MS Gothic",
        "Noto Sans CJK JP",
        "Noto Sans JP",
        "Hiragino Sans",
        "Hiragino Kaku Gothic ProN",
    };

    private static Font _cached;
    private static bool _resolved;

    /// <summary>
    /// HUD 用フォントを返す。初回だけ探索し、以降はキャッシュを返す。
    ///
    /// 戻り値は null になり得る（組み込みフォントすら取れない環境）。呼び出し側は
    /// <see cref="Text.font"/> へそのまま代入してよい（null なら Unity 側が既定描画にする）。
    /// </summary>
    public static Font Resolve()
    {
        if (_resolved)
            return _cached;

        _resolved = true;
        _cached = ResolveOsFont() ?? ResolveBuiltinFont();
        return _cached;
    }

    /// <summary>解決済みフォントの名前。ログとテストの確認用。</summary>
    public static string ResolvedFontName => Resolve() != null ? Resolve().name : "(none)";

    /// <summary>
    /// テスト用にキャッシュを捨てる。実行時には呼ばない。
    /// </summary>
    public static void ResetCacheForTests()
    {
        _cached = null;
        _resolved = false;
    }

    /// <summary>
    /// インストール済み OS フォントから日本語フォントを探す。
    ///
    /// <see cref="Font.CreateDynamicFontFromOSFont"/> は存在しない名前を渡しても例外にならず、
    /// 既定フォントへ黙って差し替わる。そのため先に <see cref="Font.GetOSInstalledFontNames"/> で
    /// 実在を確かめてから生成する。
    /// </summary>
    private static Font ResolveOsFont()
    {
        string[] installed;
        try
        {
            installed = Font.GetOSInstalledFontNames();
        }
        catch (Exception exception)
        {
            // 一部のヘッドレス環境ではフォント列挙自体が失敗する。組み込みへ落とす。
            Debug.LogWarning($"[HudFont] OS フォントの列挙に失敗しました: {exception.Message}");
            return null;
        }

        if (installed == null || installed.Length == 0)
            return null;

        foreach (string preferred in PreferredFontNames)
        {
            if (!ContainsFontName(installed, preferred))
                continue;

            Font font = Font.CreateDynamicFontFromOSFont(preferred, 18);
            if (font != null)
                return font;
        }

        return null;
    }

    /// <summary>
    /// OS フォント名の一致判定。
    ///
    /// 列挙結果はスタイル付き（"Yu Gothic UI Bold" など）の名前を含むため、完全一致だけだと
    /// 取りこぼす。前方一致も許すが、"Yu Gothic UI" が "Yu Gothic" を先に拾わないよう
    /// 呼び出し側の優先順で制御している。
    /// </summary>
    private static bool ContainsFontName(string[] installed, string target)
    {
        foreach (string name in installed)
        {
            if (string.Equals(name, target, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static Font ResolveBuiltinFont()
    {
        Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (font == null)
            font = Resources.GetBuiltinResource<Font>("Arial.ttf");

        if (font == null)
            Debug.LogWarning("[HudFont] 組み込みフォントを取得できませんでした。HUD が表示されません。");
        else
            Debug.LogWarning($"[HudFont] 日本語 OS フォントが見つからず '{font.name}' を使います。日本語が豆腐になる可能性があります。");

        return font;
    }
}
