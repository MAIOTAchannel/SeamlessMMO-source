namespace GatewayServer;

/// <summary>
/// Gateway main loop only. Caches the live presence list used for the advisory guild candidate list so that a
/// broadcast (or a burst of admissions) does not repeat a full presence read (one index read plus one read per
/// user on Redis) for every recipient. Candidates are advisory; eligibility for an invite remains the canonical
/// Progress read behind v2 Invite, so a list that is at most <see cref="DefaultTtl"/> old does not widen what a
/// player may do. The instance is not thread-safe: both callers (the admission handler and the remote guild
/// completion processing) run on the gateway main tick thread.
/// </summary>
internal sealed class GuildCandidatePresenceCache
{
    internal static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(2);
    internal const int MaxCandidates = 8;

    /// <summary>One presence list, already ordered by UserId (ordinal). Shared by every recipient of a broadcast.</summary>
    internal sealed class Snapshot
    {
        private readonly PlayerPresence[] _ordered;
        private readonly DateTime _nowUtc;

        internal Snapshot(PlayerPresence[] ordered, DateTime nowUtc)
        {
            _ordered = ordered;
            _nowUtc = nowUtc;
        }

        /// <summary>Everyone except <paramref name="userId"/>, in UserId order, at most <see cref="MaxCandidates"/>.</summary>
        internal PlayerPresence[] SelectFor(string userId)
        {
            var result = new List<PlayerPresence>(MaxCandidates);
            foreach (PlayerPresence item in _ordered)
            {
                if (item.UserId == userId || item.ExpiresUtc < _nowUtc) continue;
                result.Add(item);
                if (result.Count == MaxCandidates) break;
            }
            return result.ToArray();
        }
    }

    private readonly Func<IPlayerPresenceStore> _store;
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _ttl;
    private IPlayerPresenceStore? _loadedFrom;
    private DateTime _loadedUtc;
    private PlayerPresence[]? _ordered;

    internal GuildCandidatePresenceCache(Func<IPlayerPresenceStore> store, Func<DateTime>? clock = null, TimeSpan? ttl = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? (() => DateTime.UtcNow);
        _ttl = ttl ?? DefaultTtl;
    }

    /// <summary>Returns the cached list, re-reading the store when it is older than the ttl, the store instance changed or the clock went back.</summary>
    internal Snapshot GetSnapshot()
    {
        DateTime now = _clock();
        IPlayerPresenceStore store = _store();
        if (_ordered is null || !ReferenceEquals(store, _loadedFrom) || now < _loadedUtc || now - _loadedUtc >= _ttl)
        {
            // If the read throws nothing is cached, so the next call reads again.
            PlayerPresence[] ordered = store.ListLive(now).OrderBy(item => item.UserId, StringComparer.Ordinal).ToArray();
            _ordered = ordered;
            _loadedFrom = store;
            _loadedUtc = now;
        }
        return new Snapshot(_ordered, now);
    }
}
