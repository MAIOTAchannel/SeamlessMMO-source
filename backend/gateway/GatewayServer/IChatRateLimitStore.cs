namespace GatewayServer;

/// <summary>
/// チャット連投制限の判定と枠消費を一体で扱うストア（#29 対応）。
/// 複数 Gateway が同じユーザーを同時に判定しても上限を超えて受理しないよう、
/// 外部ストア実装ではこの操作全体を原子的に行います。
/// </summary>
internal interface IChatRateLimitStore
{
    bool TryConsume(string userId, DateTime nowUtc, TimeSpan window, int maxMessages);
}

/// <summary>
/// プロセスローカルな記録を切断時に回収できるストアが実装します。
/// 共有ストアでは別 Gateway の有効な枠まで消さないよう、この契約を実装せず TTL で回収できます。
/// </summary>
internal interface IChatRateLimitCleanup
{
    void Forget(string userId);
}

/// <summary>単一 Gateway の従来挙動を保つインメモリ実装。</summary>
internal sealed class InMemoryChatRateLimitStore : IChatRateLimitStore, IChatRateLimitCleanup
{
    private readonly Dictionary<string, Queue<DateTime>> _recentSendsByUserId =
        new(StringComparer.Ordinal);

    public bool TryConsume(string userId, DateTime nowUtc, TimeSpan window, int maxMessages)
    {
        if (!_recentSendsByUserId.TryGetValue(userId, out Queue<DateTime>? recent))
        {
            recent = new Queue<DateTime>();
            _recentSendsByUserId[userId] = recent;
        }

        DateTime windowStart = nowUtc - window;
        while (recent.Count > 0 && recent.Peek() <= windowStart)
            recent.Dequeue();

        if (recent.Count >= maxMessages)
            return false;

        recent.Enqueue(nowUtc);
        return true;
    }

    public void Forget(string userId) => _recentSendsByUserId.Remove(userId);
}
