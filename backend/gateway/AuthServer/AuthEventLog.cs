using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Seamless.Shared;

namespace AuthServer;

/// <summary>
/// 認証操作の監査ログ（docs/system-gap-analysis.md 3.2）。
///
/// 1 行 1 イベントの JSON で出力し、追跡できる最小限の項目だけを載せる。
/// パスワード・authToken・Cookie は値そのものを一切書かない。呼び出し側が誤って
/// 秘密情報を渡した場合に備え、<see cref="Format"/> は既知の秘匿キー名の値を伏せ字にする。
/// </summary>
internal static class AuthEventLog
{
    /// <summary>値を出力してはならないフィールド名（小文字で比較）。</summary>
    private static readonly HashSet<string> RedactedFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "authtoken", "token", "accesstoken", "refreshtoken",
        "cookie", "setcookie", "authorization", "secret", "passwordhash", "passwordsalt",
    };

    /// <summary>伏せ字。</summary>
    public const string Redacted = "[redacted]";

    private static readonly string ServerId = StructuredEventLog.ResolveServerId("auth", "AUTH_SERVER_ID", "POD_NAME");

    private static readonly HashSet<string> ReservedEnvelopeKeys = new(StringComparer.Ordinal)
    {
        "seamlessEvent", "eventSchema", "eventId", "ts", "level", "source", "serverId", "event", "outcome",
    };

    /// <summary>
    /// 監査イベントを 1 行の JSON へ整形します。
    /// </summary>
    /// <param name="eventName">イベント名（例: <c>auth.login</c>）。</param>
    /// <param name="outcome">結果（例: <c>success</c> / <c>failure</c> / <c>rate_limited</c>）。</param>
    /// <param name="fields">追加フィールド。秘匿キー名の値は伏せ字になる。</param>
    /// <param name="timestampUtc">イベント時刻。</param>
    /// <returns>改行を含まない JSON 文字列。</returns>
    public static string Format(
        string eventName,
        string outcome,
        IEnumerable<KeyValuePair<string, string?>>? fields,
        DateTimeOffset timestampUtc)
    {
        var buffer = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("seamlessEvent", true);
            writer.WriteString("eventSchema", StructuredEventLog.SchemaVersion);
            writer.WriteString("eventId", Guid.NewGuid().ToString("D"));
            writer.WriteString("ts", timestampUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture));
            writer.WriteString("level", "normal");
            writer.WriteString("source", "auth");
            writer.WriteString("serverId", ServerId);
            writer.WriteString("event", StructuredEventLog.Sanitize(eventName));
            writer.WriteString("outcome", StructuredEventLog.Sanitize(outcome));

            if (fields != null)
            {
                string? playerId = null;
                foreach (KeyValuePair<string, string?> field in fields)
                {
                    if (string.IsNullOrEmpty(field.Key) || ReservedEnvelopeKeys.Contains(field.Key))
                        continue;

                    string value = RedactedFieldNames.Contains(field.Key)
                        ? Redacted
                        : StructuredEventLog.Sanitize(field.Value);
                    if (string.Equals(field.Key, "userId", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(value))
                    {
                        playerId = value;
                    }
                    if (!string.Equals(field.Key, "playerId", StringComparison.Ordinal))
                    {
                        writer.WriteString(field.Key, value);
                    }
                    else if (!string.IsNullOrWhiteSpace(value))
                    {
                        playerId = value;
                    }
                }

                if (!string.IsNullOrWhiteSpace(playerId))
                {
                    writer.WriteString("playerId", playerId);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>監査イベントを標準出力へ 1 行で書き出します。</summary>
    /// <param name="eventName">イベント名。</param>
    /// <param name="outcome">結果。</param>
    /// <param name="fields">追加フィールド。</param>
    public static void Write(
        string eventName,
        string outcome,
        params (string Key, string? Value)[] fields) => Write(null, eventName, outcome, fields);

    /// <summary>監査イベントを 1 行で書き出します。<paramref name="sink"/> が null なら標準出力へ書きます。</summary>
    /// <param name="sink">出力先（テスト用）。</param>
    /// <param name="eventName">イベント名。</param>
    /// <param name="outcome">結果。</param>
    /// <param name="fields">追加フィールド。</param>
    public static void Write(
        Action<string>? sink,
        string eventName,
        string outcome,
        params (string Key, string? Value)[] fields)
    {
        var pairs = new List<KeyValuePair<string, string?>>(fields.Length);
        foreach ((string key, string? value) in fields)
            pairs.Add(new KeyValuePair<string, string?>(key, value));

        (sink ?? Console.WriteLine)(Format(eventName, outcome, pairs, DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// ログ行に混入すると危険な値が含まれていないかを検査するテスト専用ヘルパーです。
    /// 本番の監査ログ出力処理からは使用しません。
    /// </summary>
    /// <param name="logLine">検査対象の行。</param>
    /// <param name="secrets">出力されてはならない値。</param>
    /// <returns>いずれかの値が含まれていれば <c>true</c>。</returns>
    public static bool ContainsAny(string logLine, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(logLine) || secrets == null)
            return false;

        foreach (string? secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret) && logLine.Contains(secret, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
