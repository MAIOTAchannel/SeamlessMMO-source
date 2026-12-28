namespace Seamless.LoadTest;

/// <summary>
/// 全 Bot を 1 本のループから駆動します。
///
/// 以前は Bot 1 体につき受信ポンプと送信ループの 2 本を走らせており、どちらも
/// <c>Task.Delay(1)</c> を回していました。600 体で 1,200 本のタイマーが毎ミリ秒起きることになり、
/// **ハーネス自身が測定対象より重くなって**、Gateway 側の限界なのかハーネスの限界なのかが
/// 切り分けられなくなっていました（`docs/handoff_20260906.md` の項目 B）。
///
/// 受信は 1ms 刻みのまま（折り返しの検出が遅れると RTT がそのぶん水増しされるため）、
/// 送信は Bot ごとの期限で判断します。**送信周期をループ周期に引きずらせないこと**が要件で、
/// 判断は <see cref="LoadBotSchedule"/> が持ちます。
/// </summary>
internal sealed class LoadBotTicker : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly List<LoadBot> _bots = new();
    private readonly object _gate = new();
    private readonly Task _loop;

    /// <summary>ティッカーを起動します。</summary>
    public LoadBotTicker()
    {
        _loop = Task.Run(RunAsync);
    }

    /// <summary>駆動対象へ加えます。</summary>
    /// <param name="bot">対象の Bot。</param>
    public void Register(LoadBot bot)
    {
        lock (_gate)
            _bots.Add(bot);
    }

    /// <summary>駆動対象から外します。</summary>
    /// <param name="bot">対象の Bot。</param>
    public void Unregister(LoadBot bot)
    {
        lock (_gate)
            _bots.Remove(bot);
    }

    private async Task RunAsync()
    {
        var snapshot = new List<LoadBot>();

        while (!_cancellation.IsCancellationRequested)
        {
            // ロックの中で Tick を呼ばない。Tick は送信を含み、Bot の増減はその最中にも起きる。
            snapshot.Clear();
            lock (_gate)
                snapshot.AddRange(_bots);

            DateTime now = DateTime.UtcNow;
            for (int i = 0; i < snapshot.Count; i++)
            {
                try
                {
                    snapshot[i].Tick(now);
                }
                catch (Exception ex)
                {
                    // 1 体の失敗で全 Bot の受信が止まると、原因が「Gateway が落ちた」に見える。
                    // その Bot の失敗として記録し、ループは回し続ける。
                    snapshot[i].RecordTickFailure(ex);
                }
            }

            try
            {
                await Task.Delay(1, _cancellation.Token);
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>ループを止めます。</summary>
    /// <returns>停止を待つ Task。</returns>
    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        catch (Exception)
        {
            // 停止時の競合は測定結果に影響しない。
        }

        _cancellation.Dispose();
    }
}
