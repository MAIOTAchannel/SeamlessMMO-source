namespace Seamless.LoadTest;

/// <summary>
/// Bot 1 体分の「次に何をする時刻か」。共有 tick から毎回問い合わせられる想定で、
/// 時計にもネットワークにも触れない（現在時刻は呼び出し側が渡す）ため単体で検証できます。
///
/// Bot ごとにループを持たせていた頃は、この判断が送信ループの中に埋まっていて、
/// 600 体規模ではタイマーだけで測定対象より重くなっていました。
/// </summary>
internal sealed class LoadBotSchedule
{
    private readonly TimeSpan _sendInterval;
    private DateTime _nextSend;
    private DateTime _nextControl;
    private DateTime _nextReconnect;

    /// <param name="startedAt">走り始めの時刻。ここを基準に各期限を置きます。</param>
    /// <param name="sendInterval">
    /// 送信周期。<see cref="Timeout.InfiniteTimeSpan"/> なら一度も送りません
    /// （<c>--input-hz 0</c>）。
    /// </param>
    /// <param name="reconnectDelay">最初の再接続までの間隔。Bot ごとにばらして渡します。</param>
    public LoadBotSchedule(DateTime startedAt, TimeSpan sendInterval, TimeSpan reconnectDelay)
    {
        _sendInterval = sendInterval;
        _nextSend = startedAt;
        _nextControl = startedAt + TimeSpan.FromSeconds(5);
        _nextReconnect = startedAt + reconnectDelay;
    }

    /// <summary>
    /// 送信の期限が来ていれば期限を次へ進めて <c>true</c> を返します。
    /// </summary>
    /// <param name="now">現在時刻。</param>
    /// <returns>このティックで送るなら <c>true</c>。</returns>
    /// <remarks>
    /// 遅れた分をまとめ送りしないよう、次の期限は「今 + 周期」に置きます。
    /// 前回期限に周期を足すと、詰まった後に指定 Hz を超える山ができます。
    /// </remarks>
    public bool TryTakeSend(DateTime now)
    {
        if (_sendInterval == Timeout.InfiniteTimeSpan || now < _nextSend)
            return false;

        _nextSend = now + _sendInterval;
        return true;
    }

    /// <summary>
    /// 制御パケットの期限が来ていれば期限を次へ進めて <c>true</c> を返します。
    /// </summary>
    /// <param name="now">現在時刻。</param>
    /// <param name="interval">次の期限までの間隔。シナリオごとに異なります。</param>
    /// <returns>このティックで送るなら <c>true</c>。</returns>
    public bool TryTakeControl(DateTime now, TimeSpan interval)
    {
        if (now < _nextControl)
            return false;

        _nextControl = now + interval;
        return true;
    }

    /// <summary>
    /// 再接続の期限が来ていれば期限を次へ進めて <c>true</c> を返します。
    /// </summary>
    /// <param name="now">現在時刻。</param>
    /// <param name="nextDelay">次の再接続までの間隔。Bot ごとにばらして渡します。</param>
    /// <returns>このティックで再接続するなら <c>true</c>。</returns>
    public bool TryTakeReconnect(DateTime now, TimeSpan nextDelay)
    {
        if (now < _nextReconnect)
            return false;

        _nextReconnect = now + nextDelay;
        return true;
    }

    /// <summary>
    /// 送信を止めていた間に溜まった期限を捨て、次の期限を今から数え直します。
    /// </summary>
    /// <param name="now">現在時刻。</param>
    /// <remarks>
    /// 観測窓の境界で送信を止めている間も時刻は進むため、そのまま再開すると
    /// 止めていた長さぶんの送信が一気に出ます。窓の頭でその山を測ってしまうので捨てます。
    /// </remarks>
    public void SkipMissedSends(DateTime now)
    {
        if (_sendInterval != Timeout.InfiniteTimeSpan && _nextSend < now)
            _nextSend = now;
    }
}
