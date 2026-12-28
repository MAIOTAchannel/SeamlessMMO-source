namespace GatewayServer;

/// <summary>
/// 同一 guild の保存・DB再読込を直列化する。別 guild の要求は独立して開始できる。
/// revision は状態そのものではなく、再読込を省略しないための下限ヒントとして保持する。
/// </summary>
internal sealed class GuildRefreshDeferral
{
    private readonly Dictionary<string, long> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _active = new(StringComparer.Ordinal);

    public bool TryStart(
        string guildId,
        long revisionHint,
        bool guildSaveInFlight,
        out long effectiveRevisionHint)
    {
        effectiveRevisionHint = 0;
        if (string.IsNullOrEmpty(guildId))
            return false;
        if (guildSaveInFlight || _active.Contains(guildId))
        {
            _pending[guildId] = Math.Max(_pending.GetValueOrDefault(guildId), revisionHint);
            return false;
        }

        effectiveRevisionHint = Math.Max(_pending.GetValueOrDefault(guildId), revisionHint);
        _pending.Remove(guildId);
        _active.Add(guildId);
        return true;
    }

    public bool Finish(string guildId, long acceptedRevision, out long nextRevisionHint)
    {
        _active.Remove(guildId);
        nextRevisionHint = _pending.GetValueOrDefault(guildId);
        if (nextRevisionHint > acceptedRevision)
        {
            _pending.Remove(guildId);
            _active.Add(guildId);
            return true;
        }

        _pending.Remove(guildId);
        nextRevisionHint = 0;
        return false;
    }

    public bool Retry(string guildId, long revisionHint, out long effectiveRevisionHint)
    {
        _active.Remove(guildId);
        return TryStart(guildId, revisionHint, guildSaveInFlight: false, out effectiveRevisionHint);
    }

    public void DeferActive(string guildId, long revisionHint)
    {
        _active.Remove(guildId);
        _pending[guildId] = Math.Max(_pending.GetValueOrDefault(guildId), revisionHint);
    }

    public bool TryStartPending(string guildId, out long revisionHint)
    {
        revisionHint = _pending.GetValueOrDefault(guildId);
        if (!_pending.ContainsKey(guildId) || _active.Contains(guildId))
            return false;
        _pending.Remove(guildId);
        _active.Add(guildId);
        return true;
    }
}

/// <summary>DB refresh 後の cache を使って remote guild chat の送信者と受信者を再認可する。</summary>
internal static class GuildChatAudience
{
    public static IReadOnlyList<string> Resolve(
        GuildRealtimeEnvelope envelope,
        GuildService guilds,
        IEnumerable<string> localUserIds)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(guilds);
        ArgumentNullException.ThrowIfNull(localUserIds);
        if (envelope.Kind != GuildRealtimeKind.GuildChat ||
            !string.Equals(guilds.GetGuildId(envelope.UserId), envelope.GuildId, StringComparison.Ordinal))
        {
            return Array.Empty<string>();
        }

        return localUserIds
            .Where(userId => string.Equals(
                guilds.GetGuildId(userId), envelope.GuildId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}

internal enum GuildInviteDeliveryDecision { Reject = 0, Ready = 1, NeedsGuildRefresh = 2 }

/// <summary>通知payloadを信用せず、共有招待と現在のguild cacheの両方で配送可否を決める。</summary>
internal static class GuildInviteDeliveryValidator
{
    public static GuildInviteDeliveryDecision Evaluate(
        IGuildInviteStore invites,
        GuildService guilds,
        string userId,
        string guildId,
        string fromUserId,
        long revision,
        DateTime nowUtc,
        out GuildInviteRecord invite)
    {
        ArgumentNullException.ThrowIfNull(invites);
        ArgumentNullException.ThrowIfNull(guilds);
        if (!invites.TryGet(userId, nowUtc, out invite) ||
            invite.Revision != revision ||
            !string.Equals(invite.GuildId, guildId, StringComparison.Ordinal) ||
            !string.Equals(invite.FromUserId, fromUserId, StringComparison.Ordinal))
        {
            invite = default;
            return GuildInviteDeliveryDecision.Reject;
        }

        return string.Equals(guilds.GetGuildId(fromUserId), guildId, StringComparison.Ordinal)
            ? GuildInviteDeliveryDecision.Ready
            : GuildInviteDeliveryDecision.NeedsGuildRefresh;
    }
}
