using System;
using System.Collections.Generic;

namespace GatewayServer;

/// <summary>
/// セッションの所在を照会した結果（#29 対応）。
/// </summary>
internal enum SessionOwnershipStatus
{
    /// <summary>そんなセッションは存在しない（または既に解放済み）。</summary>
    Unknown,

    /// <summary>この Gateway が所有している。従来どおりローカルで処理してよい。</summary>
    OwnedBySelf,

    /// <summary>
    /// 別の Gateway が所有している。**「知らない」とは違う。**
    /// 転送を実装するまでは配送できないが、捨てた理由がこちらであることは分かる。
    /// </summary>
    OwnedByOther,
}

/// <summary>
/// セッション 1 件の所有権レコード。共有ストア（Redis 等）へそのまま置ける値だけで構成する。
/// <see cref="GatewaySession"/> は <c>NetPeer</c> を抱えていてプロセス外へ出せないため、
/// 所有権はこの別の型で表す。
/// </summary>
/// <param name="SessionId">対象セッション。</param>
/// <param name="GatewayId">現在の所有 Gateway（<see cref="GatewayIdentity.Id"/>）。</param>
/// <param name="ZoneId">所有 Gateway が把握している現在のゾーン。未確定は -1。</param>
/// <param name="LeaseExpiresUtc">リース期限。これを過ぎたら別 Gateway が引き取れる。</param>
/// <param name="FencingToken">
/// 所有権が移るたびに単調増加する番号。古い所有者の書き込みを弾くために使う。
/// </param>
internal readonly record struct SessionOwnership(
    string SessionId,
    string GatewayId,
    int ZoneId,
    DateTime LeaseExpiresUtc,
    long FencingToken)
{
    /// <summary>リースが切れているか。</summary>
    public bool IsLeaseExpired(DateTime nowUtc) => nowUtc > LeaseExpiresUtc;
}

/// <summary>
/// <see cref="ISessionOwnershipStore.Lookup"/> の結果。
/// <see cref="Status"/> が <see cref="SessionOwnershipStatus.Unknown"/> のとき
/// <see cref="Ownership"/> は既定値で、意味を持たない。
/// </summary>
internal readonly record struct SessionOwnershipLookup(
    SessionOwnershipStatus Status,
    SessionOwnership Ownership)
{
    public static SessionOwnershipLookup NotFound { get; } =
        new(SessionOwnershipStatus.Unknown, default);
}

/// <summary>
/// <c>sessionId → (gatewayId, zoneId, リース期限)</c> の所有権ストア（#29 対応）。
///
/// 何を防ぐか:
///   - 所有権が無いと、他 Gateway が持つセッション宛のパケットが「知らないセッション」と
///     同じ扱いで無言に捨てられる（<c>GatewayServer.OnTargetedPacket</c>）。
///     <see cref="Lookup"/> はこの 2 つを別の状態として返す。
///   - リースが無いと、落ちた Gateway が持っていたセッションを誰も引き取れない。
///   - fencing token が無いと、ネットワーク分断から復帰した旧所有者の書き込みが
///     後から届いて、新しい所有者が作った状態を静かに上書きする。
///
/// 判定と書き込みを 1 メソッドにまとめてあるのは <see cref="IChatRateLimitStore"/> と同じ理由で、
/// 共有ストア実装が原子的に行えるようにするため。分けると 2 台が同時に
/// 「まだ誰も持っていない」と見て両方が所有者になる。
/// </summary>
internal interface ISessionOwnershipStore
{
    /// <summary>
    /// セッションの所有権を取得（または再取得）します。
    /// 生きたリースを別 Gateway が持っている場合だけ失敗します。
    /// </summary>
    /// <param name="sessionId">対象セッション。</param>
    /// <param name="gatewayId">所有者になろうとしている Gateway。</param>
    /// <param name="zoneId">現在のゾーン。未確定なら -1。</param>
    /// <param name="nowUtc">現在時刻（UTC）。</param>
    /// <param name="leaseDuration">発行するリースの長さ。</param>
    /// <param name="ownership">
    /// 成功時は発行された所有権。失敗時は**現在の所有者**のレコード（転送先を決めるのに使える）。
    /// </param>
    /// <returns>取得できたら <c>true</c>。</returns>
    bool TryAcquire(
        string sessionId,
        string gatewayId,
        int zoneId,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        out SessionOwnership ownership);

    /// <summary>
    /// リースを延長し、あわせて現在のゾーンを更新します。
    /// 提示された fencing token が最新でなければ拒否します（＝古い所有者の書き込み）。
    /// </summary>
    /// <param name="sessionId">対象セッション。</param>
    /// <param name="gatewayId">自分の Gateway ID。</param>
    /// <param name="fencingToken">取得時に受け取った token。</param>
    /// <param name="zoneId">現在のゾーン。未確定なら -1。</param>
    /// <param name="nowUtc">現在時刻（UTC）。</param>
    /// <param name="leaseDuration">延長するリースの長さ。</param>
    /// <param name="ownership">成功時は更新後の所有権。失敗時は現在の所有者のレコード。</param>
    /// <returns>更新できたら <c>true</c>。</returns>
    bool TryRenew(
        string sessionId,
        string gatewayId,
        long fencingToken,
        int zoneId,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        out SessionOwnership ownership);

    /// <summary>
    /// Extends an exact live ownership lease without changing its stored routing zone.
    /// Recovery traffic uses this when another normal path may have already advanced the zone.
    /// </summary>
    bool TryRenewPreservingZone(
        string sessionId,
        string gatewayId,
        long fencingToken,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        out SessionOwnership ownership);

    /// <summary>
    /// セッションの所在を、呼び出し元 Gateway から見た形で照会します。
    /// リースが切れていても、記録が残っていれば <see cref="SessionOwnershipStatus.Unknown"/> にはしません。
    /// 「期限切れだが誰の持ち物だったか」は引き取り先を決めるのに要る情報で、
    /// 「知らないセッション」と潰してしまうとまた同じ無言破棄に戻る。
    /// </summary>
    /// <param name="sessionId">対象セッション。</param>
    /// <param name="gatewayId">照会している Gateway。</param>
    /// <param name="nowUtc">現在時刻（UTC）。</param>
    /// <returns>照会結果。</returns>
    SessionOwnershipLookup Lookup(string sessionId, string gatewayId, DateTime nowUtc);

    /// <summary>
    /// 所有権を手放します。**自分が最新の所有者であるときだけ**成功します。
    /// 引き取られた後に届いた旧所有者の後片付けで、新しい所有者の記録を消さないため
    /// （<see cref="IChatRateLimitCleanup"/> を分けたのと同じ理由）。
    /// </summary>
    /// <param name="sessionId">対象セッション。</param>
    /// <param name="gatewayId">自分の Gateway ID。</param>
    /// <param name="fencingToken">取得時に受け取った token。</param>
    /// <returns>解放できたら <c>true</c>。</returns>
    bool TryRelease(string sessionId, string gatewayId, long fencingToken);

    /// <summary>
    /// 指定 Gateway が現在保持しているセッション一覧。**複製を返す**ので反復中に更新しても壊れません。
    /// </summary>
    /// <param name="gatewayId">対象 Gateway。</param>
    /// <param name="nowUtc">現在時刻（UTC）。期限切れは除く。</param>
    /// <returns>所有権レコードの複製。</returns>
    IReadOnlyList<SessionOwnership> ListOwnedBy(string gatewayId, DateTime nowUtc);
}

/// <summary>
/// 単一プロセス内で所有権を保持するインメモリ実装。
/// 単一 Gateway 構成では所有者が常に自分なので、<see cref="ISessionOwnershipStore.Lookup"/> は
/// 「登録済みなら自分、未登録なら Unknown」に退化し、従来の挙動と一致します。
/// </summary>
internal sealed class InMemorySessionOwnershipStore : ISessionOwnershipStore
{
    private readonly Dictionary<string, SessionOwnership> _ownerships = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    // ストア全体で 1 本の連番にしてある。セッションごとに持つより単純で、
    // 共有ストアでも単一のカウンタ（Redis の INCR 等）にそのまま置き換えられる。
    // 必要なのは「引き取りのたびに前より大きい値が出ること」だけで、連続している必要はない。
    private long _nextFencingToken;

    public bool TryAcquire(
        string sessionId,
        string gatewayId,
        int zoneId,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        out SessionOwnership ownership)
    {
        lock (_gate)
        {
            if (_ownerships.TryGetValue(sessionId, out SessionOwnership existing) &&
                !string.Equals(existing.GatewayId, gatewayId, StringComparison.Ordinal) &&
                !existing.IsLeaseExpired(nowUtc))
            {
                // 生きたリースを別 Gateway が持っている。奪うとその Gateway がまだ
                // 中継しているクライアントの状態を二重に触ることになるので、待つ。
                ownership = existing;
                return false;
            }

            ownership = new SessionOwnership(
                sessionId,
                gatewayId,
                zoneId,
                nowUtc + leaseDuration,
                ++_nextFencingToken);
            _ownerships[sessionId] = ownership;
            return true;
        }
    }

    public bool TryRenew(
        string sessionId,
        string gatewayId,
        long fencingToken,
        int zoneId,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        out SessionOwnership ownership)
    {
        lock (_gate)
        {
            if (!_ownerships.TryGetValue(sessionId, out SessionOwnership existing))
            {
                // 解放済みのセッションを延長で復活させない。切断済みの相手宛に
                // 所有権だけが残り、他 Gateway が引き取れなくなる。
                ownership = default;
                return false;
            }

            if (existing.FencingToken != fencingToken ||
                !string.Equals(existing.GatewayId, gatewayId, StringComparison.Ordinal))
            {
                // ここが fencing の本体。分断から復帰した旧所有者が、引き取り後の状態を
                // 上書きしてしまうのをここで止める。token だけで判別できるが、
                // 呼び出し側が転送先を決められるよう現在の所有者を返す。
                ownership = existing;
                return false;
            }

            ownership = existing with
            {
                ZoneId = zoneId,
                LeaseExpiresUtc = nowUtc + leaseDuration,
            };
            _ownerships[sessionId] = ownership;
            return true;
        }
    }

    public bool TryRenewPreservingZone(
        string sessionId,
        string gatewayId,
        long fencingToken,
        DateTime nowUtc,
        TimeSpan leaseDuration,
        out SessionOwnership ownership)
    {
        lock (_gate)
        {
            if (!_ownerships.TryGetValue(sessionId, out SessionOwnership existing))
            {
                ownership = default;
                return false;
            }

            if (existing.FencingToken != fencingToken ||
                !string.Equals(existing.GatewayId, gatewayId, StringComparison.Ordinal) ||
                existing.IsLeaseExpired(nowUtc) ||
                !TryCalculateLeaseExpiry(nowUtc, leaseDuration, out DateTime expiry))
            {
                ownership = existing;
                return false;
            }

            ownership = existing with { LeaseExpiresUtc = expiry };
            _ownerships[sessionId] = ownership;
            return true;
        }
    }

    private static bool TryCalculateLeaseExpiry(DateTime nowUtc, TimeSpan leaseDuration, out DateTime expiry)
    {
        expiry = default;
        if (leaseDuration < TimeSpan.FromMilliseconds(1))
            return false;

        try
        {
            expiry = nowUtc + leaseDuration;
            return expiry > nowUtc;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public SessionOwnershipLookup Lookup(string sessionId, string gatewayId, DateTime nowUtc)
    {
        lock (_gate)
        {
            if (!_ownerships.TryGetValue(sessionId, out SessionOwnership existing))
                return SessionOwnershipLookup.NotFound;

            SessionOwnershipStatus status =
                string.Equals(existing.GatewayId, gatewayId, StringComparison.Ordinal)
                    ? SessionOwnershipStatus.OwnedBySelf
                    : SessionOwnershipStatus.OwnedByOther;

            return new SessionOwnershipLookup(status, existing);
        }
    }

    public bool TryRelease(string sessionId, string gatewayId, long fencingToken)
    {
        lock (_gate)
        {
            if (!_ownerships.TryGetValue(sessionId, out SessionOwnership existing))
                return false;

            if (existing.FencingToken != fencingToken ||
                !string.Equals(existing.GatewayId, gatewayId, StringComparison.Ordinal))
                return false;

            return _ownerships.Remove(sessionId);
        }
    }

    public IReadOnlyList<SessionOwnership> ListOwnedBy(string gatewayId, DateTime nowUtc)
    {
        lock (_gate)
        {
            var owned = new List<SessionOwnership>();
            foreach (SessionOwnership ownership in _ownerships.Values)
            {
                if (string.Equals(ownership.GatewayId, gatewayId, StringComparison.Ordinal) &&
                    !ownership.IsLeaseExpired(nowUtc))
                {
                    owned.Add(ownership);
                }
            }

            return owned;
        }
    }
}
