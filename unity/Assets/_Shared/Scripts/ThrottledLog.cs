using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 遷移中クライアントの入力レート（毎秒30-60回）などホットパスで連続発火しうる診断ログを、
/// 同一キーにつき一定間隔（既定1秒）へ間引くための静的ヘルパー。
/// ログ自体は遷移バグ等の診断に有用なため削除せず、間引いた件数を次回出力時に "(suppressed N)" として添えることで
/// 診断価値を保ちます。Warn / Info でそれぞれ独立したキー空間を持つため、呼び出し箇所ごとに数値キー
/// （entityId など）をそのまま使い回しても衝突しません。
/// </summary>
public static class ThrottledLog
{
    private const float DefaultIntervalSec = 1f;

    private static readonly Dictionary<long, float> lastWarnTime = new();
    private static readonly Dictionary<long, int> suppressedWarnCount = new();
    private static readonly Dictionary<long, float> lastInfoTime = new();
    private static readonly Dictionary<long, int> suppressedInfoCount = new();

    /// <summary>
    /// 指定キーにつき intervalSec 秒に 1 回まで Debug.LogWarning を出力します。
    /// </summary>
    /// <param name="key">間引きの単位となるキー（entityId や peer.Id など）。</param>
    /// <param name="message">出力するメッセージ。</param>
    /// <param name="intervalSec">同一キーで再度出力できるようになるまでの最短間隔（秒）。</param>
    public static void Warn(long key, string message, float intervalSec = DefaultIntervalSec)
        => Emit(key, message, intervalSec, lastWarnTime, suppressedWarnCount, Debug.LogWarning);

    /// <summary>
    /// 指定キーにつき intervalSec 秒に 1 回まで Debug.Log を出力します。
    /// </summary>
    /// <param name="key">間引きの単位となるキー（entityId や peer.Id など）。</param>
    /// <param name="message">出力するメッセージ。</param>
    /// <param name="intervalSec">同一キーで再度出力できるようになるまでの最短間隔（秒）。</param>
    public static void Info(long key, string message, float intervalSec = DefaultIntervalSec)
        => Emit(key, message, intervalSec, lastInfoTime, suppressedInfoCount, Debug.Log);

    private static void Emit(
        long key,
        string message,
        float intervalSec,
        Dictionary<long, float> lastTimeByKey,
        Dictionary<long, int> suppressedCountByKey,
        Action<object> logAction)
    {
        float now = Time.unscaledTime;
        if (lastTimeByKey.TryGetValue(key, out float lastTime) && now - lastTime < intervalSec)
        {
            suppressedCountByKey.TryGetValue(key, out int suppressedCount);
            suppressedCountByKey[key] = suppressedCount + 1;
            return;
        }

        if (suppressedCountByKey.TryGetValue(key, out int suppressed) && suppressed > 0)
            message = $"{message} (suppressed {suppressed})";

        suppressedCountByKey[key] = 0;
        lastTimeByKey[key] = now;
        logAction(message);
    }
}
