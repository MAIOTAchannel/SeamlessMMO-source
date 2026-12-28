using System.Collections.Concurrent;

namespace Seamless.LoadTest;

/// <summary>
/// ゾーン転送の要求から完了までを追跡します（§7 の「zone transfer 成功率 99.5%以上」の判定材料）。
///
/// 転送の開始はゾーン代役（転送元）が <c>ZoneTransferRequestPacket</c> を送った時点、
/// 完了は Gateway がリレー先を切り替えて転送元へ <c>ClientLeavePacket{IsZoneTransfer=true}</c>
/// を返した時点とする。この 2 点はどちらもハーネス内のゾーン代役が観測できるため、
/// Gateway の内部状態を覗かずに成否と所要時間を出せる。
/// </summary>
internal sealed class LoadTransferTracker
{
    private readonly ConcurrentDictionary<string, long> _pendingStartTimestamps = new();
    private long _requested;
    private long _completed;
    private long _timedOut;

    /// <summary>完了した転送の所要時間（ミリ秒）。</summary>
    public SampleSet Duration { get; } = new();

    /// <summary>要求した転送の件数。</summary>
    public long Requested => Interlocked.Read(ref _requested);

    /// <summary>完了した転送の件数。</summary>
    public long Completed => Interlocked.Read(ref _completed);

    /// <summary>期限内に完了しなかった転送の件数。</summary>
    public long TimedOut => Interlocked.Read(ref _timedOut);

    /// <summary>いま完了を待っている転送の件数。</summary>
    public int Pending => _pendingStartTimestamps.Count;

    /// <summary>
    /// 転送の開始を記録します。同じセッションの転送が未完了なら二重に開始しません
    /// （Gateway 側も転送中の重複要求を無視するため、数えると成功率が実態より下がる）。
    /// </summary>
    /// <param name="sessionId">対象セッション。</param>
    /// <returns>開始を記録できた場合は <c>true</c>。</returns>
    public bool TryBegin(string sessionId)
    {
        if (!_pendingStartTimestamps.TryAdd(sessionId, System.Diagnostics.Stopwatch.GetTimestamp()))
            return false;

        Interlocked.Increment(ref _requested);
        return true;
    }

    /// <summary>
    /// 転送の完了を記録します。既に期限切れとして数えたものが後から完了した場合は何もしません
    /// （成功と失敗の二重計上を避ける）。
    /// </summary>
    /// <param name="sessionId">対象セッション。</param>
    public void Complete(string sessionId)
    {
        if (!_pendingStartTimestamps.TryRemove(sessionId, out long startTimestamp))
            return;

        Interlocked.Increment(ref _completed);
        Duration.Add(System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
    }

    /// <summary>期限を過ぎた転送を失敗として確定します。</summary>
    /// <param name="timeout">完了までの上限時間。</param>
    public void SweepTimeouts(TimeSpan timeout)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var pair in _pendingStartTimestamps)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(pair.Value, now) < timeout)
                continue;

            if (_pendingStartTimestamps.TryRemove(pair.Key, out _))
                Interlocked.Increment(ref _timedOut);
        }
    }

    /// <summary>
    /// 段の区切りで集計を捨てます。未完了の転送も捨てるため、段をまたいだ転送は
    /// どちらの段の成功率にも入らない（前段の失敗が後段に残るより誤解が少ない）。
    /// </summary>
    public void Reset()
    {
        _pendingStartTimestamps.Clear();
        Interlocked.Exchange(ref _requested, 0);
        Interlocked.Exchange(ref _completed, 0);
        Interlocked.Exchange(ref _timedOut, 0);
        Duration.Reset();
    }
}
