using System.Collections.Concurrent;
using System.Text.Json;
using StackExchange.Redis;

namespace GatewayServer;

internal enum PartyRealtimeKind
{
    Invite = 0,
    PartyChanged = 1,
    PartyRemoved = 2,
    PresenceChanged = 3,
    PartyChat = 4,
}

/// <summary>Gateway 間の social 通知。client packet を Redis 契約へ露出させない。</summary>
internal sealed record PartyRealtimeEnvelope(
    string MessageId,
    string SourceGatewayId,
    PartyRealtimeKind Kind,
    string PartyId,
    string UserId,
    string FromUserId,
    long Revision,
    string Text,
    string[] AffectedUserIds,
    string SenderDisplayName = "");

internal static class PartyRealtimeEnvelopeValidator
{
    public static bool IsValid(PartyRealtimeEnvelope? value)
        => value is not null &&
           Canonical(value.MessageId, 64, true) &&
           Canonical(value.SourceGatewayId, GatewayIdentity.MaxIdLength, true) &&
           Canonical(value.PartyId, 160, value.Kind != PartyRealtimeKind.PresenceChanged) &&
           Canonical(value.UserId, 128, value.Kind is PartyRealtimeKind.Invite or PartyRealtimeKind.PresenceChanged or PartyRealtimeKind.PartyChat) &&
           Canonical(value.FromUserId, 128, value.Kind == PartyRealtimeKind.Invite) &&
           value.Revision >= 0 &&
           value.AffectedUserIds is { Length: <= PartyService.MaxMembers + 1 } &&
           value.AffectedUserIds.All(x => Canonical(x, 128, true)) &&
           Canonical(value.Text, ChatService.MaxTextLength, value.Kind == PartyRealtimeKind.PartyChat) &&
           Canonical(value.SenderDisplayName, 128, false) &&
           (value.Kind != PartyRealtimeKind.PartyChat || value.Text == ChatService.Sanitize(value.Text)) &&
           Enum.IsDefined(value.Kind);

    private static bool Canonical(string? value, int max, bool required)
        => value is not null && (!required || value.Length > 0) && value.Length <= max &&
           value == value.Trim() && !value.Any(char.IsControl);
}

internal interface IPartyRealtimeBus : IDisposable
{
    bool IsReady { get; }
    long InvalidMessageCount { get; }
    void Publish(PartyRealtimeEnvelope envelope);
    int Drain(int maxItems, Action<PartyRealtimeEnvelope> sink);
}

internal sealed class NullPartyRealtimeBus : IPartyRealtimeBus
{
    public bool IsReady => true;
    public long InvalidMessageCount => 0;
    public void Publish(PartyRealtimeEnvelope envelope) { }
    public int Drain(int maxItems, Action<PartyRealtimeEnvelope> sink) => 0;
    public void Dispose() { }
}

internal sealed class DeterministicPartyRealtimeBusHub
{
    private readonly List<Endpoint> _endpoints = [];
    public IPartyRealtimeBus Connect()
    {
        var endpoint = new Endpoint(this);
        _endpoints.Add(endpoint);
        return endpoint;
    }
    private void Publish(PartyRealtimeEnvelope envelope)
    {
        foreach (Endpoint endpoint in _endpoints.ToArray()) endpoint.Enqueue(envelope);
    }
    private sealed class Endpoint(DeterministicPartyRealtimeBusHub hub) : IPartyRealtimeBus
    {
        private readonly Queue<PartyRealtimeEnvelope> _queue = new();
        private bool _disposed;
        public bool IsReady => !_disposed;
        public long InvalidMessageCount { get; private set; }
        public void Publish(PartyRealtimeEnvelope envelope) { ObjectDisposedException.ThrowIf(_disposed, this); hub.Publish(envelope); }
        public void Enqueue(PartyRealtimeEnvelope envelope) { if (!_disposed) _queue.Enqueue(envelope); }
        public int Drain(int maxItems, Action<PartyRealtimeEnvelope> sink)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
            int count = 0;
            while (count < maxItems && _queue.Count > 0)
            {
                PartyRealtimeEnvelope value = _queue.Dequeue();
                if (PartyRealtimeEnvelopeValidator.IsValid(value)) sink(value); else InvalidMessageCount++;
                count++;
            }
            return count;
        }
        public void Dispose() => _disposed = true;
    }
}

internal sealed class RedisPartyRealtimeBus : IPartyRealtimeBus
{
    private readonly ISubscriber _subscriber;
    private readonly RedisChannel _channel;
    private readonly ChannelMessageQueue _subscription;
    private readonly ConcurrentQueue<RedisValue> _incoming = new();
    private bool _disposed;
    private long _invalid;
    public RedisPartyRealtimeBus(IConnectionMultiplexer multiplexer, string prefix)
    {
        _subscriber = (multiplexer ?? throw new ArgumentNullException(nameof(multiplexer))).GetSubscriber();
        _channel = RedisChannel.Literal((prefix ?? throw new ArgumentNullException(nameof(prefix))) + ":realtime:party");
        // 受信はキュー方式で購読する。コールバック方式（Subscribe(channel, handler)）は StackExchange.Redis が
        // 受信順の処理を保証せず、別 Gateway からの連続した通知が逆順に届くことがある。
        _subscription = _subscriber.Subscribe(_channel);
        _subscription.OnMessage(message => _incoming.Enqueue(message.Message));
        IsReady = true;
    }
    public bool IsReady { get; private set; }
    public long InvalidMessageCount => Interlocked.Read(ref _invalid);
    public void Publish(PartyRealtimeEnvelope envelope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!PartyRealtimeEnvelopeValidator.IsValid(envelope)) throw new ArgumentException("Invalid party realtime envelope.", nameof(envelope));
        _subscriber.Publish(_channel, JsonSerializer.Serialize(envelope));
    }
    public int Drain(int maxItems, Action<PartyRealtimeEnvelope> sink)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        int count = 0;
        while (count < maxItems && _incoming.TryDequeue(out RedisValue raw))
        {
            try
            {
                PartyRealtimeEnvelope? value = JsonSerializer.Deserialize<PartyRealtimeEnvelope>((string?)raw ?? string.Empty);
                if (PartyRealtimeEnvelopeValidator.IsValid(value)) sink(value!); else Interlocked.Increment(ref _invalid);
            }
            catch (JsonException) { Interlocked.Increment(ref _invalid); }
            count++;
        }
        return count;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsReady = false;
        // 自分の購読だけを解除する（同じ channel の別の購読者は残す）。
        _subscription.Unsubscribe();
    }
}

/// <summary>echo・重複・順序逆転を除き、main loop だけへ通知する。</summary>
internal sealed class PartyRealtimeRouter
{
    private const int MaxSeen = 2048;
    private readonly string _gatewayId;
    private readonly IPartyRealtimeBus _bus;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly Dictionary<string, long> _lastRevision = new(StringComparer.Ordinal);
    public PartyRealtimeRouter(string gatewayId, IPartyRealtimeBus bus) { _gatewayId = gatewayId; _bus = bus; }
    public void Publish(PartyRealtimeKind kind, string partyId = "", string userId = "", string fromUserId = "", long revision = 0, string text = "", IReadOnlyList<string>? affected = null, string senderDisplayName = "")
        => _bus.Publish(new PartyRealtimeEnvelope(Guid.NewGuid().ToString("N"), _gatewayId, kind, partyId, userId, fromUserId, revision, text, affected?.ToArray() ?? [], senderDisplayName));
    public int Drain(int maxItems, Action<PartyRealtimeEnvelope> sink) => _bus.Drain(maxItems, value =>
    {
        if (value.SourceGatewayId == _gatewayId || !_seen.Add(value.MessageId)) return;
        _seenOrder.Enqueue(value.MessageId);
        if (_seenOrder.Count > MaxSeen) _seen.Remove(_seenOrder.Dequeue());
        string revisionKey = value.Kind + ":" + value.PartyId + ":" + value.UserId;
        if (value.Revision > 0 && _lastRevision.TryGetValue(revisionKey, out long last) && value.Revision <= last) return;
        if (value.Revision > 0)
        {
            if (_lastRevision.Count >= MaxSeen) _lastRevision.Clear();
            _lastRevision[revisionKey] = value.Revision;
        }
        sink(value);
    });
}

/// <summary>
/// 定期再同期で、最後に実際にクライアントへ送った party 表示を記録する。
/// 通知を受信したことではなく配送完了後に <see cref="MarkPartyDelivered"/> するため、
/// pub/sub 欠落後も正本との差分を次回走査で回復できる。
/// </summary>
internal sealed class PartyReconcileTracker
{
    private readonly Dictionary<string, string> _partyBySession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _inviteBySession = new(StringComparer.Ordinal);

    public bool NeedsPartyDelivery(string sessionId, string fingerprint)
        => !_partyBySession.TryGetValue(sessionId, out string? delivered) ||
           !string.Equals(delivered, fingerprint, StringComparison.Ordinal);

    public void MarkPartyDelivered(string sessionId, string fingerprint)
        => _partyBySession[sessionId] = fingerprint;

    public bool NeedsInviteDelivery(string sessionId, long revision)
        => !_inviteBySession.TryGetValue(sessionId, out long delivered) || delivered != revision;

    public void MarkInviteDelivered(string sessionId, long revision)
        => _inviteBySession[sessionId] = revision;

    public void ClearInvite(string sessionId) => _inviteBySession.Remove(sessionId);

    public void RemoveSession(string sessionId)
    {
        _partyBySession.Remove(sessionId);
        _inviteBySession.Remove(sessionId);
    }
}

/// <summary>
/// Party revision に加えて、クライアント表示へ出る全 presence 項目を再同期キーへ含める。
/// HP 等だけが変わった場合や TTL 失効で offline になった場合も通知の有無に依存せず検出する。
/// </summary>
internal static class PartyStateFingerprint
{
    public static string Create(PartyData party, PartySnapshot snapshot, IReadOnlyList<string> zoneManagerIds)
    {
        ArgumentNullException.ThrowIfNull(party);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(zoneManagerIds);
        if (snapshot.Members.Count != zoneManagerIds.Count)
            throw new ArgumentException("A zone manager id is required for every party member.", nameof(zoneManagerIds));

        var members = new string[snapshot.Members.Count];
        for (int index = 0; index < snapshot.Members.Count; index++)
        {
            PartyMemberSnapshot member = snapshot.Members[index];
            string managerId = zoneManagerIds[index] ?? string.Empty;
            members[index] = FormattableString.Invariant(
                $"{member.UserId.Length}:{member.UserId}|{(member.IsOnline ? 1 : 0)}|{managerId.Length}:{managerId}|{member.ZoneName.Length}:{member.ZoneName}|{member.CurrentHealth}|{member.MaxHealth}|{member.CurrentMana}|{member.MaxMana}|{(int)member.Class}|{(member.IsLeader ? 1 : 0)}");
        }

        return FormattableString.Invariant(
            $"{party.PartyId.Length}:{party.PartyId}|{party.Revision}|{party.LeaderUserId.Length}:{party.LeaderUserId}|{string.Join(";", members)}");
    }
}

internal sealed record PartyRealtimeState(PartySnapshot Snapshot, string Fingerprint);

/// <summary>
/// 共有 party store を正本として realtime 通知をクライアント配送へ変換する。
/// Gateway 本体と結合試験が同じ membership 再検査・空状態配送規則を使うための本番 coordinator。
/// </summary>
internal static class PartyRealtimeDispatcher
{
    public static int Drain<TRecipient>(
        PartyRealtimeRouter router,
        int maxItems,
        PartyService parties,
        DateTime nowUtc,
        IEnumerable<TRecipient> recipients,
        Func<TRecipient, string> getUserId,
        Func<string, PartyRealtimeState?> getSnapshot,
        Func<string, string> getZoneName,
        Action<TRecipient, PartyInviteData> deliverInvite,
        Action<TRecipient, PartyRealtimeState> deliverState,
        Action<TRecipient, ChatMessagePacket> deliverChat)
    {
        TRecipient[] local = recipients.ToArray();
        return router.Drain(maxItems, envelope =>
        {
            switch (envelope.Kind)
            {
                case PartyRealtimeKind.Invite:
                    if (parties.TryGetInvite(envelope.UserId, out PartyInviteData invite) &&
                        invite.ExpiresUtc >= nowUtc &&
                        invite.PartyId == envelope.PartyId &&
                        invite.FromUserId == envelope.FromUserId)
                    {
                        foreach (TRecipient recipient in local)
                            if (string.Equals(getUserId(recipient), envelope.UserId, StringComparison.Ordinal))
                                deliverInvite(recipient, invite);
                    }
                    break;

                case PartyRealtimeKind.PartyChanged:
                case PartyRealtimeKind.PartyRemoved:
                    foreach (TRecipient recipient in local)
                    {
                        string userId = getUserId(recipient);
                        if (!envelope.AffectedUserIds.Contains(userId, StringComparer.Ordinal))
                            continue;
                        string? currentPartyId = parties.GetPartyId(userId);
                        PartyRealtimeState? state = string.IsNullOrEmpty(currentPartyId) ? null : getSnapshot(currentPartyId);
                        deliverState(recipient, state ?? new PartyRealtimeState(
                            PartyService.CreateDisbandedSnapshot(envelope.PartyId), string.Empty));
                    }
                    break;

                case PartyRealtimeKind.PresenceChanged:
                    string? presencePartyId = parties.GetPartyId(envelope.UserId);
                    if (string.IsNullOrEmpty(presencePartyId))
                        break;
                    PartyRealtimeState? presenceState = getSnapshot(presencePartyId);
                    if (presenceState is null)
                        break;
                    foreach (TRecipient recipient in local)
                        if (string.Equals(parties.GetPartyId(getUserId(recipient)), presencePartyId, StringComparison.Ordinal))
                            deliverState(recipient, presenceState);
                    break;

                case PartyRealtimeKind.PartyChat:
                    // 発行時と受信時の両方で正本 membership を確認し、脱退後に遅延 chat を漏らさない。
                    if (!string.Equals(parties.GetPartyId(envelope.UserId), envelope.PartyId, StringComparison.Ordinal))
                        break;
                    var message = new ChatMessagePacket
                    {
                        Channel = (int)ChatChannel.Party,
                        SenderUserId = envelope.UserId,
                        SenderDisplayName = envelope.SenderDisplayName,
                        Text = envelope.Text,
                        ZoneName = getZoneName(envelope.UserId),
                        IsSystem = false,
                    };
                    foreach (TRecipient recipient in local)
                        if (string.Equals(parties.GetPartyId(getUserId(recipient)), envelope.PartyId, StringComparison.Ordinal))
                            deliverChat(recipient, message);
                    break;
            }
        });
    }
}
