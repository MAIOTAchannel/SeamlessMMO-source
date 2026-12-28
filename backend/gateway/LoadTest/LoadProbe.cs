using LiteNetLib.Utils;

namespace Seamless.LoadTest;

/// <summary>
/// ゲームプレイチャンネルを往復させる計測用ペイロード。
///
/// Gateway はゲームプレイチャンネルを中身を解釈せずそのまま中継する
/// （GatewayServer.cs:2948-2963）。そのため形式はこちらで自由に決められるが、
/// ゾーン代役が折り返し先を決められるようセッション ID を自分で載せる必要がある。
///
/// 並び: [marker(1)] [sessionId(長さ付き文字列)] [送信時刻 ticks(8)]
/// </summary>
internal static class LoadProbe
{
    /// <summary>計測用パケットの目印。ゲームプレイチャンネルの他の通信と混ざらないようにする。</summary>
    public const byte Marker = 0xEC;

    /// <summary>
    /// 計測用ペイロードを書き出します。
    /// </summary>
    /// <param name="writer">書き込み先。呼び出し側で Reset 済みであること。</param>
    /// <param name="sessionId">折り返し先のセッション ID。</param>
    /// <param name="timestampTicks">送信時刻（<see cref="System.Diagnostics.Stopwatch"/> のタイムスタンプ）。</param>
    public static void Write(NetDataWriter writer, string sessionId, long timestampTicks)
    {
        writer.Put(Marker);
        writer.Put(sessionId);
        writer.Put(timestampTicks);
    }

    /// <summary>
    /// 折り返し先のセッション ID を読み取ります。
    /// </summary>
    /// <param name="payload">受信したペイロード。</param>
    /// <param name="sessionId">読み取れたセッション ID。</param>
    /// <returns>計測用パケットとして読めたら <c>true</c>。</returns>
    public static bool TryReadSessionId(byte[] payload, out string sessionId)
    {
        sessionId = string.Empty;
        try
        {
            var reader = new NetDataReader(payload);
            if (reader.GetByte() != Marker)
                return false;

            sessionId = reader.GetString();
            return sessionId.Length > 0;
        }
        catch (Exception)
        {
            // 壊れたペイロードは黙って捨てる。負荷試験を止める理由にはならない。
            return false;
        }
    }

    /// <summary>
    /// 送信時刻を読み取ります。
    /// </summary>
    /// <param name="payload">受信したペイロード。</param>
    /// <param name="timestampTicks">読み取れた送信時刻。</param>
    /// <returns>計測用パケットとして読めたら <c>true</c>。</returns>
    public static bool TryReadTimestamp(byte[] payload, out long timestampTicks)
    {
        timestampTicks = 0;
        try
        {
            var reader = new NetDataReader(payload);
            if (reader.GetByte() != Marker)
                return false;

            _ = reader.GetString();
            timestampTicks = reader.GetLong();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
