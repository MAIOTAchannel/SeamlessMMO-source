namespace GatewayServer;

/// <summary>
/// 外部へ出る副作用を進行保存の commit 境界まで保持する。
/// Capture は配列コピーを返すため、次の制御トランザクションが同じバッファを使っても
/// 既にキューへ渡したジョブの内容は変化しない。
/// </summary>
internal sealed class DeferredEffectBuffer<T>
{
    private readonly List<T> _pending = [];

    public void Add(T effect) => _pending.Add(effect);

    public IReadOnlyList<T> CaptureAndClear()
    {
        T[] captured = _pending.ToArray();
        _pending.Clear();
        return captured;
    }

    public void Flush(Action<T> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        IReadOnlyList<T> captured = CaptureAndClear();
        foreach (T effect in captured)
            apply(effect);
    }

    public void Discard() => _pending.Clear();

    public static void ApplyAfterSave(IReadOnlyList<T> captured, bool committed, Action<T> apply)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(apply);
        if (!committed)
            return;
        foreach (T effect in captured)
            apply(effect);
    }

    /// <summary>
    /// commit 済み副作用のうち fencing に関わる critical effect を先に確定し、
    /// 全件成功した場合だけ成功応答と best-effort effect を流す。
    /// effect ごとの例外は呼び出し側へ逃がさず、critical 失敗だけを false で返す。
    /// </summary>
    public static bool TryApplyCriticalThen(
        IReadOnlyList<T> captured,
        Func<T, bool> isCritical,
        Func<T, bool> tryApply,
        Action afterCritical,
        Action<T, Exception>? onException = null)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(isCritical);
        ArgumentNullException.ThrowIfNull(tryApply);
        ArgumentNullException.ThrowIfNull(afterCritical);

        foreach (T effect in captured)
        {
            if (!isCritical(effect)) continue;
            try
            {
                if (!tryApply(effect)) return false;
            }
            catch (Exception ex)
            {
                onException?.Invoke(effect, ex);
                return false;
            }
        }

        afterCritical();
        foreach (T effect in captured)
        {
            if (isCritical(effect)) continue;
            try
            {
                _ = tryApply(effect);
            }
            catch (Exception ex)
            {
                onException?.Invoke(effect, ex);
            }
        }
        return true;
    }
}

/// <summary>
/// 保存確定待ちの副作用を user と transaction journal identity で分離するバッファ。
///
/// 同じ process に A/B の保存が並んでも、B の job は B の副作用だけを回収する。A の
/// 後発 transaction は別 journal entry として残るため、先行 A job の成否で B の通知を誤送信・破棄しない。
/// </summary>
internal sealed class UserScopedDeferredEffectBuffer<T>
{
    private readonly Dictionary<(string UserId, long TransactionId), List<T>> _pending = new();

    public int Count => _pending.Values.Sum(static effects => effects.Count);

    public void Add(string userId, long transactionId, T effect)
    {
        if (string.IsNullOrWhiteSpace(userId) || transactionId <= 0)
            throw new ArgumentException("A deferred effect requires its owning user.", nameof(userId));

        var key = (userId, transactionId);
        if (!_pending.TryGetValue(key, out List<T>? effects))
        {
            effects = [];
            _pending[key] = effects;
        }
        effects.Add(effect);
    }

    public IReadOnlyList<T> CaptureForTransactions(string userId, IEnumerable<long> transactionIds)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return Array.Empty<T>();
        var captured = new List<T>();
        foreach (long transactionId in transactionIds.Distinct())
        {
            if (transactionId > 0 && _pending.Remove((userId, transactionId), out List<T>? effects))
                captured.AddRange(effects);
        }
        return captured.ToArray();
    }

    /// <summary>失敗した user の未確定世代だけを破棄する。他 user の保留分は残す。</summary>
    public void Discard(string userId, long transactionId)
    {
        if (!string.IsNullOrWhiteSpace(userId) && transactionId > 0)
            _pending.Remove((userId, transactionId));
    }

    public IReadOnlyList<T> CaptureAll()
    {
        T[] captured = _pending.Values.SelectMany(static effects => effects).ToArray();
        _pending.Clear();
        return captured;
    }

    public void DiscardAll() => _pending.Clear();
}

internal static class PresenceAdmissionBoundary
{
    public static bool TryEstablish(Func<bool> establish, Action cleanup, Action reject)
    {
        ArgumentNullException.ThrowIfNull(establish);
        ArgumentNullException.ThrowIfNull(cleanup);
        ArgumentNullException.ThrowIfNull(reject);
        bool established;
        try { established = establish(); }
        catch { established = false; }
        if (established) return true;
        try { cleanup(); }
        finally { reject(); }
        return false;
    }
}

/// <summary>
/// 保存開始時の presence 値ではなく所有権 identity だけを保持し、commit 完了時に
/// main loop の最新セッション状態から payload を再構築する境界。
/// </summary>
internal readonly record struct DeferredPresenceIdentity(string SessionId, string GatewayId, long FencingToken);

internal static class DeferredPresenceResolver
{
    public static bool TryResolve(
        DeferredPresenceIdentity identity,
        Func<DeferredPresenceIdentity, PlayerPresence?> buildCurrent,
        out PlayerPresence presence)
    {
        ArgumentNullException.ThrowIfNull(buildCurrent);
        PlayerPresence? current = buildCurrent(identity);
        if (current is not PlayerPresence value ||
            !string.Equals(value.SessionId, identity.SessionId, StringComparison.Ordinal) ||
            !string.Equals(value.GatewayId, identity.GatewayId, StringComparison.Ordinal) ||
            value.FencingToken != identity.FencingToken)
        {
            presence = default;
            return false;
        }

        presence = value;
        return true;
    }
}

/// <summary>複数 packet から成る 1 配送は全 enqueue/send 成功時だけ成功とする。</summary>
internal static class DeliveryBatchBoundary
{
    public static bool TryDeliver<T>(IEnumerable<T> packets, Func<T, bool> tryDeliver)
    {
        ArgumentNullException.ThrowIfNull(packets);
        ArgumentNullException.ThrowIfNull(tryDeliver);
        bool delivered = true;
        foreach (T packet in packets)
        {
            // 途中失敗後も残りを試すが、batch 全体の成功へは戻さない。
            if (!tryDeliver(packet))
                delivered = false;
        }
        return delivered;
    }
}

internal static class CompletionBoundary
{
    public static void Run(Action complete, Action releasePending, Action<Exception> onException)
    {
        ArgumentNullException.ThrowIfNull(complete);
        ArgumentNullException.ThrowIfNull(releasePending);
        ArgumentNullException.ThrowIfNull(onException);
        try { complete(); }
        catch (Exception ex) { onException(ex); }
        finally { releasePending(); }
    }
}
