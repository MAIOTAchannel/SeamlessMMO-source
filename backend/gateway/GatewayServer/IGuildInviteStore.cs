namespace GatewayServer;

/// <summary>Gateway 間で共有する短命なギルド招待。Revision は招待の置換ごとに変わる identity。</summary>
internal readonly record struct GuildInviteRecord(
    string GuildId,
    string FromUserId,
    DateTime ExpiresUtc,
    long Revision);

/// <summary>承諾要求が Progress 側で確定するまで保持する、招待の単一所有 claim。</summary>
internal readonly record struct GuildInviteAcceptanceClaim(
    string UserId,
    string GuildId,
    string FromUserId,
    long InviteRevision,
    string AuthSessionId,
    string OperationId);

/// <summary>
/// ギルド本体とは寿命が異なる招待だけの共有ストア。
/// 発行・置換と identity 指定 consume を各 1 操作にし、別 Gateway の応答競合を直列化する。
/// </summary>
internal interface IGuildInviteStore
{
    bool TryGet(string userId, DateTime nowUtc, out GuildInviteRecord invite);

    bool TryIssue(
        string userId,
        string guildId,
        string fromUserId,
        DateTime expiresUtc,
        DateTime nowUtc,
        out GuildInviteRecord issued,
        out GuildInviteRecord? replaced);

    bool TryConsume(
        string userId,
        string expectedGuildId,
        long expectedRevision,
        DateTime nowUtc,
        out GuildInviteRecord invite);

    bool TryRemove(string userId, long expectedRevision);

    /// <summary>Decline removes only the exact offered delivery identity; it never removes a pending acceptance.</summary>
    bool TryRemoveExact(string userId, string expectedGuildId, string expectedFromUserId, long expectedRevision);

    /// <summary>
    /// Offered 招待を、指定した durable operation だけが再送できる PendingAcceptance に遷移する。
    /// Pending は Progress の記録済み終端結果でだけ削除するため、通信不明で招待を失わない。
    /// </summary>
    bool TryClaimAcceptance(
        string userId,
        string expectedGuildId,
        string expectedFromUserId,
        long expectedRevision,
        string authSessionId,
        string operationId,
        DateTime nowUtc,
        out GuildInviteAcceptanceClaim claim);

    /// <summary>同じ PendingAcceptance claim だけを完了として削除する。</summary>
    bool TryCompleteAcceptance(GuildInviteAcceptanceClaim claim);

    /// <summary>再入場後に同じ operation だけが pending claim を再送するための限定読取。</summary>
    bool TryGetPendingAcceptance(string userId, string authSessionId, string operationId, out GuildInviteAcceptanceClaim claim);

    IReadOnlyList<string> SweepExpired(DateTime nowUtc) => Array.Empty<string>();
}

/// <summary>単一 Gateway 用。Redis 実装と同じ revision・expiry・single-consumer 契約を保つ。</summary>
internal sealed class InMemoryGuildInviteStore : IGuildInviteStore
{
    private sealed class Entry(GuildInviteRecord invite)
    {
        internal GuildInviteRecord Invite = invite;
        internal string? PendingAuthSessionId;
        internal string? PendingOperationId;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _invites = new(StringComparer.Ordinal);
    private long _nextRevision;

    public bool TryGet(string userId, DateTime nowUtc, out GuildInviteRecord invite)
    {
        lock (_gate)
        {
            if (!_invites.TryGetValue(userId, out Entry? entry) || entry.PendingOperationId is not null)
            {
                invite = default;
                return false;
            }
            invite = entry.Invite;
            if (invite.ExpiresUtc > nowUtc)
                return true;
            _invites.Remove(userId);
            invite = default;
            return false;
        }
    }

    public bool TryIssue(string userId, string guildId, string fromUserId, DateTime expiresUtc,
        DateTime nowUtc, out GuildInviteRecord issued, out GuildInviteRecord? replaced)
    {
        ValidateIssue(userId, guildId, fromUserId);
        lock (_gate)
        {
            issued = default;
            replaced = null;
            if (expiresUtc <= nowUtc)
                return false;
            if (_invites.TryGetValue(userId, out Entry? existing))
            {
                if (existing.PendingOperationId is not null)
                    return false;
                if (existing.Invite.ExpiresUtc > nowUtc)
                    replaced = existing.Invite;
            }
            if (_nextRevision == long.MaxValue)
                return false;
            long revision = ++_nextRevision;
            issued = new GuildInviteRecord(guildId, fromUserId, expiresUtc, revision);
            _invites[userId] = new Entry(issued);
            return true;
        }
    }

    public bool TryConsume(string userId, string expectedGuildId, long expectedRevision,
        DateTime nowUtc, out GuildInviteRecord invite)
    {
        lock (_gate)
        {
            if (!_invites.TryGetValue(userId, out Entry? entry) || entry.PendingOperationId is not null)
            {
                invite = default;
                return false;
            }
            invite = entry.Invite;
            if (invite.ExpiresUtc <= nowUtc || invite.Revision != expectedRevision ||
                !string.Equals(invite.GuildId, expectedGuildId, StringComparison.Ordinal))
            {
                if (invite.ExpiresUtc <= nowUtc)
                    _invites.Remove(userId);
                invite = default;
                return false;
            }
            _invites.Remove(userId);
            return true;
        }
    }

    public bool TryRemove(string userId, long expectedRevision)
    {
        lock (_gate)
            return _invites.TryGetValue(userId, out Entry? entry) && entry.PendingOperationId is null &&
                   entry.Invite.Revision == expectedRevision && _invites.Remove(userId);
    }

    public bool TryRemoveExact(string userId, string expectedGuildId, string expectedFromUserId, long expectedRevision)
    {
        lock (_gate)
            return _invites.TryGetValue(userId, out Entry? entry) && entry.PendingOperationId is null &&
                   Matches(entry.Invite, expectedGuildId, expectedFromUserId, expectedRevision) && _invites.Remove(userId);
    }

    public bool TryClaimAcceptance(string userId, string expectedGuildId, string expectedFromUserId,
        long expectedRevision, string authSessionId, string operationId, DateTime nowUtc, out GuildInviteAcceptanceClaim claim)
    {
        ValidateAcceptance(userId, expectedGuildId, expectedFromUserId, expectedRevision, authSessionId, operationId);
        lock (_gate)
        {
            claim = default;
            if (!_invites.TryGetValue(userId, out Entry? entry))
                return false;
            GuildInviteRecord invite = entry.Invite;
            if (entry.PendingOperationId is not null)
            {
                if (entry.PendingAuthSessionId != authSessionId || entry.PendingOperationId != operationId || !Matches(invite, expectedGuildId, expectedFromUserId, expectedRevision))
                    return false;
                claim = new(userId, invite.GuildId, invite.FromUserId, invite.Revision, authSessionId, operationId);
                return true;
            }
            if (invite.ExpiresUtc <= nowUtc)
            {
                _invites.Remove(userId);
                return false;
            }
            if (!Matches(invite, expectedGuildId, expectedFromUserId, expectedRevision))
                return false;
            entry.PendingAuthSessionId = authSessionId;
            entry.PendingOperationId = operationId;
            claim = new(userId, invite.GuildId, invite.FromUserId, invite.Revision, authSessionId, operationId);
            return true;
        }
    }

    public bool TryCompleteAcceptance(GuildInviteAcceptanceClaim claim)
    {
        lock (_gate)
            return _invites.TryGetValue(claim.UserId, out Entry? entry) &&
                   entry.PendingAuthSessionId == claim.AuthSessionId && entry.PendingOperationId == claim.OperationId &&
                   Matches(entry.Invite, claim.GuildId, claim.FromUserId, claim.InviteRevision) &&
                   _invites.Remove(claim.UserId);
    }

    public bool TryGetPendingAcceptance(string userId, string authSessionId, string operationId, out GuildInviteAcceptanceClaim claim)
    {
        lock (_gate)
        {
            claim = default;
            if (!_invites.TryGetValue(userId, out Entry? entry) || entry.PendingAuthSessionId != authSessionId || entry.PendingOperationId != operationId)
                return false;
            GuildInviteRecord invite = entry.Invite;
            claim = new(userId, invite.GuildId, invite.FromUserId, invite.Revision, authSessionId, operationId);
            return true;
        }
    }

    public IReadOnlyList<string> SweepExpired(DateTime nowUtc)
    {
        lock (_gate)
        {
            string[] expired = _invites
                .Where(pair => pair.Value.PendingOperationId is null && pair.Value.Invite.ExpiresUtc <= nowUtc)
                .Select(pair => pair.Key)
                .ToArray();
            foreach (string userId in expired)
                _invites.Remove(userId);
            return expired;
        }
    }

    internal static void ValidateIssue(string userId, string guildId, string fromUserId)
    {
        ValidateId(userId, nameof(userId));
        ValidateId(guildId, nameof(guildId));
        ValidateId(fromUserId, nameof(fromUserId));
    }

    internal static void ValidateAcceptance(string userId, string guildId, string fromUserId, long revision, string authSessionId, string operationId)
    {
        ValidateIssue(userId, guildId, fromUserId);
        if (revision <= 0) throw new ArgumentOutOfRangeException(nameof(revision));
        if (!Guid.TryParseExact(authSessionId, "D", out Guid auth) || auth == Guid.Empty || auth.ToString("D") != authSessionId)
            throw new ArgumentException("Auth session id must be a canonical non-empty UUID.", nameof(authSessionId));
        if (!Guid.TryParseExact(operationId, "D", out Guid parsed) || parsed == Guid.Empty || parsed.ToString("D") != operationId)
            throw new ArgumentException("Operation id must be a canonical non-empty UUID.", nameof(operationId));
    }

    private static bool Matches(GuildInviteRecord invite, string guildId, string fromUserId, long revision)
        => invite.Revision == revision && string.Equals(invite.GuildId, guildId, StringComparison.Ordinal) &&
           string.Equals(invite.FromUserId, fromUserId, StringComparison.Ordinal);

    private static void ValidateId(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value != value.Trim() || value.Any(char.IsControl))
            throw new ArgumentException("Identifier must be canonical and at most 160 characters.", parameterName);
    }
}
