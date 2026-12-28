using System;
using System.Collections.Generic;

namespace AuthServer;

/// <summary>
/// 認証試行のブルートフォース対策（docs/system-gap-analysis.md 3.2）。
///
/// キー（送信元 IP / ユーザー名）ごとに直近の失敗回数を数え、
/// <c>window</c> 内に <c>maxFailures</c> 回失敗したキーを <c>lockout</c> の間だけ拒否する。
/// 成功したらそのキーの失敗履歴は消える。
///
/// 追跡キー数には上限があり、超過時は最も古い最終更新のキーから捨てる。
/// これは無作為なキーを大量に送り込まれたときのメモリ枯渇を防ぐため。
/// </summary>
internal sealed class LoginRateLimiter
{
    private sealed class Attempts
    {
        public readonly List<DateTimeOffset> Failures = new();
        public DateTimeOffset LockedUntil = DateTimeOffset.MinValue;
        public DateTimeOffset LastTouchedUtc;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Attempts> _byKey = new(StringComparer.Ordinal);
    private readonly int _maxFailures;
    private readonly TimeSpan _window;
    private readonly TimeSpan _lockout;
    private readonly int _maxTrackedKeys;

    /// <param name="maxFailures">ロックするまでに許容する window 内の失敗回数。</param>
    /// <param name="window">失敗回数を数える期間。</param>
    /// <param name="lockout">上限到達後に拒否し続ける期間。</param>
    /// <param name="maxTrackedKeys">同時に追跡するキー数の上限。</param>
    public LoginRateLimiter(int maxFailures, TimeSpan window, TimeSpan lockout, int maxTrackedKeys = 20_000)
    {
        if (maxFailures < 1) throw new ArgumentOutOfRangeException(nameof(maxFailures));
        if (window <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(window));
        if (lockout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lockout));
        if (maxTrackedKeys < 1) throw new ArgumentOutOfRangeException(nameof(maxTrackedKeys));

        _maxFailures = maxFailures;
        _window = window;
        _lockout = lockout;
        _maxTrackedKeys = maxTrackedKeys;
    }

    /// <summary>テストで追跡数の上限制御を確認するためのキー数。本番監視からは使用しません。</summary>
    public int TrackedKeyCount
    {
        get { lock (_gate) return _byKey.Count; }
    }

    /// <summary>
    /// キーが現在ロック中かを返します。
    /// </summary>
    /// <param name="key">送信元 IP やユーザー名などの識別子。</param>
    /// <param name="nowUtc">現在時刻。</param>
    /// <param name="retryAfter">ロック中の場合に解除までの残り時間。</param>
    /// <returns>拒否すべきなら <c>true</c>。</returns>
    public bool IsBlocked(string key, DateTimeOffset nowUtc, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (string.IsNullOrEmpty(key))
            return false;

        lock (_gate)
        {
            if (!_byKey.TryGetValue(key, out Attempts? attempts))
                return false;

            if (attempts.LockedUntil <= nowUtc)
                return false;

            retryAfter = attempts.LockedUntil - nowUtc;
            return true;
        }
    }

    /// <summary>
    /// 失敗を記録し、上限に達したらロックを開始します。
    /// </summary>
    /// <param name="key">識別子。</param>
    /// <param name="nowUtc">現在時刻。</param>
    /// <returns>この失敗でロック状態になったなら <c>true</c>。</returns>
    public bool RecordFailure(string key, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrEmpty(key))
            return false;

        lock (_gate)
        {
            if (!_byKey.TryGetValue(key, out Attempts? attempts))
            {
                EvictIfNeeded(nowUtc);
                attempts = new Attempts();
                _byKey[key] = attempts;
            }

            attempts.LastTouchedUtc = nowUtc;
            attempts.Failures.RemoveAll(at => nowUtc - at > _window);
            attempts.Failures.Add(nowUtc);

            if (attempts.Failures.Count < _maxFailures)
                return false;

            attempts.LockedUntil = nowUtc + _lockout;
            attempts.Failures.Clear();
            return true;
        }
    }

    /// <summary>
    /// 認証成功時に失敗履歴を消します。ロック中のキーはロックを維持します
    /// （ロック中は認証自体を試みないため、通常はここへ来ない）。
    /// </summary>
    /// <param name="key">識別子。</param>
    /// <param name="nowUtc">現在時刻。</param>
    public void RecordSuccess(string key, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrEmpty(key))
            return;

        lock (_gate)
        {
            if (!_byKey.TryGetValue(key, out Attempts? attempts))
                return;

            if (attempts.LockedUntil > nowUtc)
            {
                attempts.LastTouchedUtc = nowUtc;
                return;
            }

            _byKey.Remove(key);
        }
    }

    /// <summary>期限切れのキーを取り除きます。上限超過時は最終更新が古い順に捨てます。</summary>
    private void EvictIfNeeded(DateTimeOffset nowUtc)
    {
        if (_byKey.Count < _maxTrackedKeys)
            return;

        var expired = new List<string>();
        foreach (KeyValuePair<string, Attempts> entry in _byKey)
        {
            bool locked = entry.Value.LockedUntil > nowUtc;
            bool recent = nowUtc - entry.Value.LastTouchedUtc <= _window;
            if (!locked && !recent)
                expired.Add(entry.Key);
        }

        foreach (string key in expired)
            _byKey.Remove(key);

        while (_byKey.Count >= _maxTrackedKeys)
        {
            string? oldest = null;
            DateTimeOffset oldestTouched = DateTimeOffset.MaxValue;
            foreach (KeyValuePair<string, Attempts> entry in _byKey)
            {
                if (entry.Value.LastTouchedUtc >= oldestTouched)
                    continue;

                oldestTouched = entry.Value.LastTouchedUtc;
                oldest = entry.Key;
            }

            if (oldest == null)
                return;

            _byKey.Remove(oldest);
        }
    }
}
