using System.Collections.Concurrent;
using System.Text.Json;
using StackExchange.Redis;

namespace GatewayServer;

internal enum GuildRealtimeKind { GuildChanged = 0, GuildChat = 1, Invite = 2 }

/// <summary>
/// GuildChanged は保存成功後の無効化通知だけを運ぶ。所属の正本は PostgreSQL に残し、
/// pub/sub の到着順や欠落から guild 本体を復元しない。
/// </summary>
internal sealed record GuildRealtimeEnvelope(
    string MessageId, string SourceGatewayId, GuildRealtimeKind Kind, string GuildId,
    long Revision, string UserId = "", string FromUserId = "", string Text = "", string SenderDisplayName = "",
    string GuildName = "");

internal static class GuildRealtimeEnvelopeValidator
{
    public static bool IsValid(GuildRealtimeEnvelope? value)
    {
        if (value is null || !Canonical(value.MessageId, 64, true) ||
            !Canonical(value.SourceGatewayId, GatewayIdentity.MaxIdLength, true) ||
            !Canonical(value.GuildId, 160, true) || value.Revision < 0 ||
            !Canonical(value.UserId, 128, false) || !Canonical(value.FromUserId, 128, false) ||
            !Canonical(value.Text, ChatService.MaxTextLength, false) || !Canonical(value.SenderDisplayName, 128, false) ||
            !Canonical(value.GuildName, 96, false)) return false;

        return value.Kind switch
        {
            GuildRealtimeKind.GuildChanged => value.Revision > 0 && value.UserId.Length == 0 &&
                value.FromUserId.Length == 0 && value.Text.Length == 0,
            GuildRealtimeKind.GuildChat => value.UserId.Length > 0 && value.FromUserId.Length == 0 &&
                value.Text.Length > 0 && value.Text == ChatService.Sanitize(value.Text),
            GuildRealtimeKind.Invite => value.Revision > 0 && value.UserId.Length > 0 &&
                value.FromUserId.Length > 0 && value.Text.Length == 0,
            _ => false,
        };
    }

    private static bool Canonical(string? value, int max, bool required)
        => value is not null && (!required || value.Length > 0) && value.Length <= max &&
           value == value.Trim() && !value.Any(char.IsControl);
}

internal interface IGuildRealtimeBus : IDisposable
{
    bool IsReady { get; }
    long InvalidMessageCount { get; }
    long DroppedMessageCount { get; }
    void Publish(GuildRealtimeEnvelope envelope);
    int Drain(int maxItems, Action<GuildRealtimeEnvelope> sink);
}

/// <summary>Redis callback では peer を操作せず、有界キューから main loop へ渡す。</summary>
internal sealed class GuildRealtimeInbox
{
    internal const int MaxPayloadLength = 16384;
    internal const int MaxPending = 4096;
    private readonly ConcurrentQueue<string> _incoming = new();
    private int _pending;
    private long _invalid;
    private long _dropped;
    public long InvalidMessageCount => Interlocked.Read(ref _invalid);
    public long DroppedMessageCount => Interlocked.Read(ref _dropped);

    public void Enqueue(string raw)
    {
        if (raw.Length == 0 || raw.Length > MaxPayloadLength)
        {
            Interlocked.Increment(ref _invalid);
            return;
        }
        if (Interlocked.Increment(ref _pending) > MaxPending)
        {
            Interlocked.Decrement(ref _pending);
            Interlocked.Increment(ref _dropped);
            return;
        }
        _incoming.Enqueue(raw);
    }

    public int Drain(int maxItems, Action<GuildRealtimeEnvelope> sink)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        ArgumentNullException.ThrowIfNull(sink);
        int count = 0;
        while (count < maxItems && _incoming.TryDequeue(out string? raw))
        {
            Interlocked.Decrement(ref _pending);
            count++;
            GuildRealtimeEnvelope? value;
            try { value = JsonSerializer.Deserialize<GuildRealtimeEnvelope>(raw); }
            catch (JsonException) { Interlocked.Increment(ref _invalid); continue; }
            if (!GuildRealtimeEnvelopeValidator.IsValid(value))
            {
                Interlocked.Increment(ref _invalid);
                continue;
            }
            // sink の例外は不正 Redis payload と混同しない。再読込失敗は呼出元が保留する。
            sink(value!);
        }
        return count;
    }

    public void Clear()
    {
        while (_incoming.TryDequeue(out _)) Interlocked.Decrement(ref _pending);
    }
}

internal sealed class NullGuildRealtimeBus : IGuildRealtimeBus
{
    private bool _disposed;
    public bool IsReady => !_disposed;
    public long InvalidMessageCount => 0;
    public long DroppedMessageCount => 0;
    public void Publish(GuildRealtimeEnvelope envelope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!GuildRealtimeEnvelopeValidator.IsValid(envelope)) throw new ArgumentException("Invalid guild realtime envelope.", nameof(envelope));
    }
    public int Drain(int maxItems, Action<GuildRealtimeEnvelope> sink)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        ArgumentNullException.ThrowIfNull(sink);
        return 0;
    }
    public void Dispose() => _disposed = true;
}

internal sealed class DeterministicGuildRealtimeBusHub
{
    private readonly List<Endpoint> _endpoints = [];
    public IGuildRealtimeBus Connect()
    {
        var endpoint = new Endpoint(this);
        _endpoints.Add(endpoint);
        return endpoint;
    }
    internal void PublishRaw(string raw)
    {
        foreach (Endpoint endpoint in _endpoints.ToArray()) endpoint.Inbox.Enqueue(raw);
    }
    private sealed class Endpoint(DeterministicGuildRealtimeBusHub hub) : IGuildRealtimeBus
    {
        public GuildRealtimeInbox Inbox { get; } = new();
        private bool _disposed;
        public bool IsReady => !_disposed;
        public long InvalidMessageCount => Inbox.InvalidMessageCount;
        public long DroppedMessageCount => Inbox.DroppedMessageCount;
        public void Publish(GuildRealtimeEnvelope envelope)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!GuildRealtimeEnvelopeValidator.IsValid(envelope)) throw new ArgumentException("Invalid guild realtime envelope.", nameof(envelope));
            hub.PublishRaw(JsonSerializer.Serialize(envelope));
        }
        public int Drain(int maxItems, Action<GuildRealtimeEnvelope> sink)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Inbox.Drain(maxItems, sink);
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            hub._endpoints.Remove(this);
            Inbox.Clear();
        }
    }
}

internal sealed class RedisGuildRealtimeBus : IGuildRealtimeBus
{
    private readonly IConnectionMultiplexer _multiplexer;
    private readonly ISubscriber _subscriber;
    private readonly RedisChannel _channel;
    private readonly ChannelMessageQueue _subscription;
    private readonly GuildRealtimeInbox _inbox = new();
    private readonly object _callbackGate = new();
    private bool _disposed;

    public RedisGuildRealtimeBus(IConnectionMultiplexer multiplexer, string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        _multiplexer = multiplexer ?? throw new ArgumentNullException(nameof(multiplexer));
        _subscriber = multiplexer.GetSubscriber();
        _channel = RedisChannel.Literal(prefix + ":realtime:guild");
        // Subscribe 完了前に Publish を許可しない。
        // 受信はキュー方式で購読する。コールバック方式（Subscribe(channel, handler)）は StackExchange.Redis が
        // 受信順の処理を保証せず、別 Gateway からの連続した通知が逆順に届くことがある。
        _subscription = _subscriber.Subscribe(_channel);
        _subscription.OnMessage(message =>
        {
            lock (_callbackGate)
                if (!_disposed) _inbox.Enqueue((string?)message.Message ?? string.Empty);
        });
    }
    public bool IsReady => !Volatile.Read(ref _disposed) && _multiplexer.IsConnected && _subscriber.IsConnected(_channel);
    public long InvalidMessageCount => _inbox.InvalidMessageCount;
    public long DroppedMessageCount => _inbox.DroppedMessageCount;
    public void Publish(GuildRealtimeEnvelope envelope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!GuildRealtimeEnvelopeValidator.IsValid(envelope)) throw new ArgumentException("Invalid guild realtime envelope.", nameof(envelope));
        if (!IsReady) throw new InvalidOperationException("Redis guild subscription is not ready.");
        _subscriber.Publish(_channel, JsonSerializer.Serialize(envelope));
    }
    public int Drain(int maxItems, Action<GuildRealtimeEnvelope> sink)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _inbox.Drain(maxItems, sink);
    }
    public void Dispose()
    {
        lock (_callbackGate)
        {
            if (_disposed) return;
            _disposed = true;
            _inbox.Clear();
        }
        // 同じ multiplexer/channel を使う別 bus の購読まで解除しない。
        // multiplexer の寿命は composition root が管理する。
        _subscription.Unsubscribe();
    }
}

/// <summary>
/// 自己 echo と同一 message の重複だけを除く。revision はDB再読込のヒントなので、
/// 未反映のrevision通知をここで消さず、inflightとの調整はcoordinatorへ委譲する。
/// </summary>
internal sealed class GuildRealtimeRouter
{
    private const int MaxSeen = 2048;
    private readonly string _gatewayId;
    private readonly IGuildRealtimeBus _bus;
    private readonly HashSet<(string Source, string Message)> _seen = new();
    private readonly Queue<(string Source, string Message)> _seenOrder = new();
    public GuildRealtimeRouter(string gatewayId, IGuildRealtimeBus bus)
    {
        if (!GuildRealtimeEnvelopeValidator.IsValid(new GuildRealtimeEnvelope("validation", gatewayId,
                GuildRealtimeKind.GuildChanged, "validation", 1))) throw new ArgumentException("Invalid gateway id.", nameof(gatewayId));
        _gatewayId = gatewayId;
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
    }
    /// <summary>DB保存成功が確定したrevisionだけを通知する。保存実行そのものは担当しない。</summary>
    public void PublishChanged(string guildId, long committedRevision)
        => Publish(GuildRealtimeKind.GuildChanged, guildId, committedRevision);
    /// <summary>配送先は受信側で現在のDB所属を再検証する。イベントは所属を証明しない。</summary>
    public void PublishChat(string guildId, string userId, string text, long revision = 0, string senderDisplayName = "")
        => Publish(GuildRealtimeKind.GuildChat, guildId, revision, userId, text: text, senderDisplayName: senderDisplayName);
    /// <summary>inviteRevisionは短命招待の世代。通知受信後に招待ストアを照合する。</summary>
    public void PublishInvite(string guildId, string userId, string fromUserId, long inviteRevision)
        => PublishInvite(guildId, userId, fromUserId, inviteRevision, string.Empty);
    /// <summary>Remote v2 delivery carries the authoritative eligibility name; legacy callers retain the old overload.</summary>
    public void PublishInvite(string guildId, string userId, string fromUserId, long inviteRevision, string guildName)
        => Publish(GuildRealtimeKind.Invite, guildId, inviteRevision, userId, fromUserId, guildName: guildName);
    private void Publish(GuildRealtimeKind kind, string guildId, long revision, string userId = "", string fromUserId = "", string text = "", string senderDisplayName = "", string guildName = "")
        => _bus.Publish(new GuildRealtimeEnvelope(Guid.NewGuid().ToString("N"), _gatewayId, kind, guildId, revision, userId, fromUserId, text, senderDisplayName, guildName));
    public int Drain(int maxItems, Action<GuildRealtimeEnvelope> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        return _bus.Drain(maxItems, value =>
        {
            var key = (value.SourceGatewayId, value.MessageId);
            if (value.SourceGatewayId == _gatewayId || _seen.Contains(key)) return;
            sink(value);
            _seen.Add(key);
            _seenOrder.Enqueue(key);
            if (_seenOrder.Count > MaxSeen) _seen.Remove(_seenOrder.Dequeue());
        });
    }
}
