using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using StackExchange.Redis;

namespace GatewayServer;

/// <summary>短命な Gateway 間状態の保存先。</summary>
internal enum RealtimeStoreKind
{
    /// <summary>従来どおりプロセス内だけで完結する既定値。</summary>
    Memory,
    /// <summary>複数 Gateway で共有する Redis。</summary>
    Redis,
}

/// <summary>
/// #29-4 の Redis 設定を一か所で検証します。接続文字列を起動ログへ出さないのは、
/// パスワード付き URI を障害ログから回収できてしまう事故を防ぐためです。
/// </summary>
internal sealed record RedisRealtimeOptions(RealtimeStoreKind Kind, string ConnectionString, string Prefix)
{
    public const string StoreVariable = "GATEWAY_REALTIME_STORE";
    public const string ConnectionVariable = "GATEWAY_REDIS_CONNECTION_STRING";
    public const string PrefixVariable = "GATEWAY_REDIS_PREFIX";
    public const string DefaultPrefix = "seamlessmmo";

    public static RedisRealtimeOptions FromEnvironment()
        => FromValues(
            Environment.GetEnvironmentVariable(StoreVariable),
            Environment.GetEnvironmentVariable(ConnectionVariable),
            Environment.GetEnvironmentVariable(PrefixVariable));

    public static RedisRealtimeOptions FromValues(string? store, string? connectionString, string? prefix)
    {
        string normalizedPrefix = string.IsNullOrWhiteSpace(prefix) ? DefaultPrefix : prefix.Trim();
        if (normalizedPrefix.Length > 128 || normalizedPrefix.Any(c => !char.IsLetterOrDigit(c) && c != ':' && c != '-' && c != '_'))
        {
            throw new InvalidOperationException(
                $"{PrefixVariable} must contain only letters, digits, ':', '-' or '_' and be at most 128 characters.");
        }

        if (string.IsNullOrWhiteSpace(store) || string.Equals(store, "memory", StringComparison.OrdinalIgnoreCase))
            return new RedisRealtimeOptions(RealtimeStoreKind.Memory, string.Empty, normalizedPrefix);

        if (!string.Equals(store, "redis", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{StoreVariable}='{store}' is not known (expected 'memory' or 'redis').");
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"{StoreVariable}=redis requires {ConnectionVariable}.");
        }

        return new RedisRealtimeOptions(RealtimeStoreKind.Redis, connectionString, normalizedPrefix);
    }

    /// <summary>秘密を含まない起動ログ用の要約。</summary>
    public string DescribeForLog() => Kind == RealtimeStoreKind.Memory ? "stores=in-memory" : $"stores=redis, redisPrefix={Prefix}";
}

/// <summary>Gateway 間へ載せるチャット。クライアント packet と分け、Unity との型同期を不要にする。</summary>
internal sealed record RealtimeChatEnvelope(
    string MessageId,
    string SourceGatewayId,
    ChatChannel Channel,
    string SenderUserId,
    int ZoneId,
    string ZoneName,
    string Text,
    string ZoneManagerId = "",
    string SenderDisplayName = "");

/// <summary>
/// Redis は外部入力なので、JSON として読めてもクライアントへそのまま渡さない。
/// この境界を <see cref="ChatService"/> と同じ上限へ揃えないと、別 Gateway 経由だけが
/// packet の想定を越える本文を受け入れる静かな迂回路になる。
/// </summary>
internal static class RealtimeChatEnvelopeValidator
{
    public const int MaxMessageIdLength = 64;
    public const int MaxSourceGatewayIdLength = GatewayIdentity.MaxIdLength;
    public const int MaxSenderUserIdLength = 128;
    public const int MaxZoneNameLength = 128;

    public static bool IsValid(RealtimeChatEnvelope? envelope)
        => envelope != null &&
           IsCanonicalNonEmptyWithin(envelope.MessageId, MaxMessageIdLength) &&
           IsCanonicalNonEmptyWithin(envelope.SourceGatewayId, MaxSourceGatewayIdLength) &&
           IsCanonicalNonEmptyWithin(envelope.SenderUserId, MaxSenderUserIdLength) &&
           IsCanonicalWithin(envelope.SenderDisplayName, 128, required: false) &&
           envelope.ZoneId >= 0 &&
           IsCanonicalNonEmptyWithin(envelope.ZoneName, MaxZoneNameLength) &&
           IsCanonicalWithin(envelope.ZoneManagerId, 128, envelope.Channel == ChatChannel.Say) &&
           IsCanonicalChatText(envelope.Text) &&
           envelope.Channel is ChatChannel.Global or ChatChannel.Say;

    private static bool IsCanonicalNonEmptyWithin(string? value, int maxLength)
        => IsCanonicalWithin(value, maxLength, required: true);

    private static bool IsCanonicalWithin(string? value, int maxLength, bool required)
        => value != null &&
           (!required || value.Length > 0) &&
           value.Length <= maxLength &&
           value == value.Trim() &&
           !value.Any(char.IsControl);

    private static bool IsCanonicalChatText(string? value)
        => value != null &&
           value.Length > 0 &&
           value.Length <= ChatService.MaxTextLength &&
           // ChatService.Sanitize を唯一の正規化規則として使う。別 Gateway 経由だけが
           // 改行・制御文字・余分な空白を通せる分岐を作らないため。
           string.Equals(value, ChatService.Sanitize(value), StringComparison.Ordinal);
}

/// <summary>
/// callback thread は受信をキューへ積むだけにするための境界。
/// LiteNetLib の peer と Gateway の辞書は main loop 専用で、callback から触ると稀な破損になる。
/// </summary>
internal interface IRealtimeMessageBus : IDisposable
{
    bool IsReady { get; }
    long InvalidMessageCount { get; }
    void Publish(RealtimeChatEnvelope envelope);
    int Drain(int maxItems, Action<RealtimeChatEnvelope> sink);
}

/// <summary>単一 Gateway の既定値。publish しても他プロセスへの副作用を持たない。</summary>
internal sealed class NullRealtimeMessageBus : IRealtimeMessageBus
{
    public bool IsReady => true;
    public long InvalidMessageCount => 0;
    public void Publish(RealtimeChatEnvelope envelope) { }
    public int Drain(int maxItems, Action<RealtimeChatEnvelope> sink) => 0;
    public void Dispose() { }
}

/// <summary>
/// 決定的な 2 Gateway 試験用の process-local bus。hub は配達を即時にせず各 endpoint の
/// queue に積むため、本番 Redis callback と同じく明示的な Drain を通す。
/// </summary>
internal sealed class DeterministicRealtimeBusHub
{
    private readonly List<DeterministicRealtimeMessageBus> _members = [];

    public IRealtimeMessageBus Connect()
    {
        var endpoint = new DeterministicRealtimeMessageBus(this);
        _members.Add(endpoint);
        return endpoint;
    }

    private void Publish(RealtimeChatEnvelope envelope)
    {
        foreach (DeterministicRealtimeMessageBus member in _members.ToArray())
            member.Enqueue(envelope);
    }

    private sealed class DeterministicRealtimeMessageBus : IRealtimeMessageBus
    {
        private readonly DeterministicRealtimeBusHub _hub;
        private readonly Queue<RealtimeChatEnvelope> _incoming = new();
        private bool _disposed;

        public DeterministicRealtimeMessageBus(DeterministicRealtimeBusHub hub) => _hub = hub;
        public bool IsReady => !_disposed;
        public long InvalidMessageCount => 0;
        public void Publish(RealtimeChatEnvelope envelope)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _hub.Publish(envelope);
        }

        public int Drain(int maxItems, Action<RealtimeChatEnvelope> sink)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
            int drained = 0;
            while (drained < maxItems && _incoming.Count > 0)
            {
                sink(_incoming.Dequeue());
                drained++;
            }
            return drained;
        }

        public void Enqueue(RealtimeChatEnvelope envelope)
        {
            if (!_disposed) _incoming.Enqueue(envelope);
        }

        public void Dispose() => _disposed = true;
    }
}

/// <summary>
/// Redis の pub/sub 実装。Subscribe が返るまで publish を許可しないので、起動直後の最初の
/// Global 発言が「subscriber がまだ居なかった」ためだけに失われる窓を作らない。
/// </summary>
internal sealed class RedisRealtimeMessageBus : IRealtimeMessageBus
{
    private const string ChatChannelSuffix = "realtime:chat";
    private readonly IConnectionMultiplexer _multiplexer;
    private readonly bool _ownsMultiplexer;
    private readonly ISubscriber _subscriber;
    private readonly RedisChannel _channel;
    private readonly ChannelMessageQueue _subscription;
    private readonly ConcurrentQueue<RedisValue> _incoming = new();
    private long _invalidMessageCount;
    private bool _disposed;

    public RedisRealtimeMessageBus(IConnectionMultiplexer multiplexer, string prefix, bool ownsMultiplexer = false)
    {
        _multiplexer = multiplexer ?? throw new ArgumentNullException(nameof(multiplexer));
        _ownsMultiplexer = ownsMultiplexer;
        _subscriber = multiplexer.GetSubscriber();
        _channel = RedisChannel.Literal(prefix + ":" + ChatChannelSuffix);
        // 受信はキュー方式で購読する。コールバック方式（Subscribe(channel, handler)）は StackExchange.Redis が
        // 受信順の処理を保証せず、別 Gateway からの連続した通知が逆順に届くことがある。
        _subscription = _subscriber.Subscribe(_channel);
        _subscription.OnMessage(message => _incoming.Enqueue(message.Message));
        IsReady = true;
    }

    public bool IsReady { get; private set; }
    public long InvalidMessageCount => Interlocked.Read(ref _invalidMessageCount);

    public void Publish(RealtimeChatEnvelope envelope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsReady) throw new InvalidOperationException("Redis realtime subscription is not ready.");
        _subscriber.Publish(_channel, JsonSerializer.Serialize(envelope));
    }

    public int Drain(int maxItems, Action<RealtimeChatEnvelope> sink)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        int drained = 0;
        while (drained < maxItems && _incoming.TryDequeue(out RedisValue value))
        {
            string? serialized = (string?)value;
            if (string.IsNullOrEmpty(serialized))
            {
                Interlocked.Increment(ref _invalidMessageCount);
                drained++;
                continue;
            }

            try
            {
                RealtimeChatEnvelope? envelope = JsonSerializer.Deserialize<RealtimeChatEnvelope>(serialized);
                if (!RealtimeChatEnvelopeValidator.IsValid(envelope))
                {
                    Interlocked.Increment(ref _invalidMessageCount);
                }
                else
                {
                    sink(envelope!);
                }
            }
            catch (JsonException)
            {
                // 1 件の壊れた payload で main loop 全体を止めない。callback は raw 値だけを
                // 積むので、破棄判断も peer に触らないこの drain 境界で完結する。
                Interlocked.Increment(ref _invalidMessageCount);
            }
            drained++;
        }
        return drained;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsReady = false;
        try
        {
            // 自分の購読だけを解除する（同じ channel の別の購読者は残す）。
            _subscription.Unsubscribe();
        }
        finally
        {
            // Unsubscribe は切断済み Redis で例外になりうる。所有者なのにここを finally に
            // 置かないと multiplexer の socket / worker が shutdown 後も残る。
            if (_ownsMultiplexer) _multiplexer.Dispose();
        }
    }
}

/// <summary>pub/sub へ出す前と購読後に守る配送規則を、ネットワーク非依存に固定する。</summary>
internal sealed class RealtimeChatRouter
{
    private readonly string _gatewayId;
    private readonly IRealtimeMessageBus _bus;

    public RealtimeChatRouter(string gatewayId, IRealtimeMessageBus bus)
    {
        _gatewayId = gatewayId ?? throw new ArgumentNullException(nameof(gatewayId));
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
    }

    public void Publish(ChatChannel channel, string senderUserId, int zoneId, string zoneName, string text)
        => Publish(channel, senderUserId, zoneId, zoneName, text, string.Empty);

    public void Publish(ChatChannel channel, string senderUserId, int zoneId, string zoneName, string text, string zoneManagerId)
        => Publish(channel, senderUserId, zoneId, zoneName, text, zoneManagerId, string.Empty);

    public void Publish(ChatChannel channel, string senderUserId, int zoneId, string zoneName, string text,
        string zoneManagerId, string senderDisplayName)
    {
        if (channel is not (ChatChannel.Global or ChatChannel.Say)) return;
        if (channel == ChatChannel.Say && string.IsNullOrWhiteSpace(zoneManagerId)) return;
        Publish(new RealtimeChatEnvelope(
            Guid.NewGuid().ToString("N"), _gatewayId, channel, senderUserId, zoneId, zoneName, text, zoneManagerId, senderDisplayName));
    }

    public void Publish(RealtimeChatEnvelope envelope)
    {
        if (envelope.Channel is ChatChannel.Global or ChatChannel.Say)
            _bus.Publish(envelope);
    }

    public int Drain(int maxItems, Action<RealtimeChatEnvelope> localSink)
        => _bus.Drain(maxItems, envelope =>
        {
            // Redis は自分の publish も購読者へ返す。ここを通すと送信者だけ echo が二重になる。
            if (string.Equals(envelope.SourceGatewayId, _gatewayId, StringComparison.Ordinal)) return;
            if (envelope.Channel is ChatChannel.Global or ChatChannel.Say)
                localSink(envelope);
        });

    /// <summary>本番と試験が同じ Say のゾーン境界を使うための純粋な配送判定。</summary>
    public static bool ShouldDeliverToZone(RealtimeChatEnvelope envelope, int localZoneId, string localZoneManagerId = "")
        => envelope.Channel == ChatChannel.Global ||
           (envelope.Channel == ChatChannel.Say && !string.IsNullOrEmpty(envelope.ZoneManagerId) &&
            string.Equals(envelope.ZoneManagerId, localZoneManagerId, StringComparison.Ordinal));
}

/// <summary>
/// 受信した Gateway 間チャットを、この Gateway 配下のクライアントへ配る境界。
/// production と結合試験で packet 化・zone 判定を共有し、Redis まで届くのに client へは
/// 届かない誤配線を、bus 単体試験だけが見逃す状態に戻さない。
/// </summary>
internal static class RealtimeChatDispatcher
{
    public static int Drain<TRecipient>(
        RealtimeChatRouter router,
        int maxItems,
        IEnumerable<TRecipient> recipients,
        Func<TRecipient, int> getZoneId,
        Func<TRecipient, string>? getZoneManagerId,
        Action<TRecipient, ChatMessagePacket> deliver)
        => router.Drain(
            maxItems,
            envelope => Dispatch(envelope, recipients, getZoneId, getZoneManagerId, deliver));

    public static int Drain<TRecipient>(RealtimeChatRouter router, int maxItems, IEnumerable<TRecipient> recipients,
        Func<TRecipient, int> getZoneId, Action<TRecipient, ChatMessagePacket> deliver)
        => Drain(router, maxItems, recipients, getZoneId, null, deliver);

    public static int Dispatch<TRecipient>(
        RealtimeChatEnvelope envelope,
        IEnumerable<TRecipient> recipients,
        Func<TRecipient, int> getZoneId,
        Func<TRecipient, string>? getZoneManagerId,
        Action<TRecipient, ChatMessagePacket> deliver)
    {
        var message = new ChatMessagePacket
        {
            Channel = (int)envelope.Channel,
            SenderUserId = envelope.SenderUserId,
            SenderDisplayName = envelope.SenderDisplayName,
            Text = envelope.Text,
            ZoneName = envelope.ZoneName,
            IsSystem = false,
        };

        int delivered = 0;
        foreach (TRecipient recipient in recipients)
        {
            if (!RealtimeChatRouter.ShouldDeliverToZone(envelope, getZoneId(recipient), getZoneManagerId?.Invoke(recipient) ?? string.Empty))
                continue;

            deliver(recipient, message);
            delivered++;
        }
        return delivered;
    }

    public static int Dispatch<TRecipient>(RealtimeChatEnvelope envelope, IEnumerable<TRecipient> recipients,
        Func<TRecipient, int> getZoneId, Action<TRecipient, ChatMessagePacket> deliver)
        => Dispatch(envelope, recipients, getZoneId, null, deliver);
}

/// <summary>presence は後続の targeted 転送の宛先選択にも使うため、チャット配送と別に保持する。</summary>
/// <summary>
/// Redis の session ownership。read/compare/write を Lua 1 回にまとめ、同時起動した 2 台が
/// ともに lease を取る競合と、古い fencing token が新所有者を消す競合を防ぐ。
/// ownership record 自体が presence でもある。別キーへ遅延 Upsert すると、旧所有者が
/// 新所有者の zone を戻せるため、gateway / token / zone / lease を同じ fenced record に置く。
/// </summary>
internal sealed class RedisSessionOwnershipStore : ISessionOwnershipStore
{
    private const string AcquireScript = "redis.call('ZREMRANGEBYSCORE',KEYS[3],'-inf',ARGV[3]); local e=redis.call('HGETALL',KEYS[1]); local m={}; for i=1,#e,2 do m[e[i]]=e[i+1] end; if m['g'] and m['g']~=ARGV[1] and tonumber(m['e'])>=tonumber(ARGV[3]) then return {0,m['g'],m['z'],m['e'],m['f']} end; local f=redis.call('INCR',KEYS[2]); local x=tonumber(ARGV[3])+tonumber(ARGV[4]); redis.call('HSET',KEYS[1],'g',ARGV[1],'z',ARGV[2],'e',x,'f',f); redis.call('PEXPIREAT',KEYS[1],ARGV[6]); redis.call('ZADD',KEYS[3],ARGV[6],ARGV[5]); return {1,ARGV[1],ARGV[2],x,f}";
    private const string RenewScript = "redis.call('ZREMRANGEBYSCORE',KEYS[2],'-inf',ARGV[4]); local e=redis.call('HGETALL',KEYS[1]); if #e==0 then return {0} end; local m={}; for i=1,#e,2 do m[e[i]]=e[i+1] end; if m['g']~=ARGV[1] or m['f']~=ARGV[2] then return {0,m['g'],m['z'],m['e'],m['f']} end; local x=tonumber(ARGV[4])+tonumber(ARGV[5]); redis.call('HSET',KEYS[1],'z',ARGV[3],'e',x); redis.call('PEXPIREAT',KEYS[1],ARGV[7]); redis.call('ZADD',KEYS[2],ARGV[7],ARGV[6]); return {1,m['g'],ARGV[3],x,m['f']}";
    private const string RenewPreservingZoneScript = "local e=redis.call('HGETALL',KEYS[1]); if #e==0 then return {0} end; local m={}; for i=1,#e,2 do m[e[i]]=e[i+1] end; if m['g']~=ARGV[1] or m['f']~=ARGV[2] or tonumber(m['e'])<tonumber(ARGV[3]) then return {0,m['g'],m['z'],m['e'],m['f']} end; local x=tonumber(ARGV[3])+tonumber(ARGV[4]); redis.call('HSET',KEYS[1],'e',x); redis.call('PEXPIREAT',KEYS[1],ARGV[6]); redis.call('ZADD',KEYS[2],ARGV[6],ARGV[5]); return {1,m['g'],m['z'],x,m['f']}";
    private const string ReleaseScript = "if redis.call('HGET',KEYS[1],'g')==ARGV[1] and redis.call('HGET',KEYS[1],'f')==ARGV[2] then redis.call('DEL',KEYS[1]); return redis.call('ZREM',KEYS[2],ARGV[3]) end return 0";
    private const string ListLiveSessionIdsScript = "redis.call('ZREMRANGEBYSCORE',KEYS[1],'-inf',ARGV[1]); return redis.call('ZRANGE',KEYS[1],0,-1)";
    private readonly IDatabase _database;
    private readonly string _prefix;

    public RedisSessionOwnershipStore(IConnectionMultiplexer multiplexer, string prefix)
    {
        _database = multiplexer.GetDatabase();
        _prefix = prefix;
    }

    public bool TryAcquire(string sessionId, string gatewayId, int zoneId, DateTime nowUtc, TimeSpan leaseDuration, out SessionOwnership ownership)
    {
        RedisResult result = Measure(() => _database.ScriptEvaluate(AcquireScript, [OwnershipKey(sessionId), CounterKey(), IndexKey()], [gatewayId, zoneId.ToString(CultureInfo.InvariantCulture), UnixMilliseconds(nowUtc), Milliseconds(leaseDuration), sessionId, UnixMilliseconds(HardExpiry(nowUtc, leaseDuration))]));
        return ReadResult(result, sessionId, out ownership);
    }

    public bool TryRenew(string sessionId, string gatewayId, long fencingToken, int zoneId, DateTime nowUtc, TimeSpan leaseDuration, out SessionOwnership ownership)
    {
        RedisResult result = Measure(() => _database.ScriptEvaluate(RenewScript, [OwnershipKey(sessionId), IndexKey()], [gatewayId, fencingToken.ToString(CultureInfo.InvariantCulture), zoneId.ToString(CultureInfo.InvariantCulture), UnixMilliseconds(nowUtc), Milliseconds(leaseDuration), sessionId, UnixMilliseconds(HardExpiry(nowUtc, leaseDuration))]));
        return ReadResult(result, sessionId, out ownership);
    }

    public bool TryRenewPreservingZone(string sessionId, string gatewayId, long fencingToken,
        DateTime nowUtc, TimeSpan leaseDuration, out SessionOwnership ownership)
    {
        if (!TryRenewTimes(nowUtc, leaseDuration, out DateTime hardExpiry))
        {
            ownership = default;
            return false;
        }

        RedisResult result = Measure(() => _database.ScriptEvaluate(RenewPreservingZoneScript,
            [OwnershipKey(sessionId), IndexKey()],
            [gatewayId, fencingToken.ToString(CultureInfo.InvariantCulture), UnixMilliseconds(nowUtc),
                Milliseconds(leaseDuration), sessionId, UnixMilliseconds(hardExpiry)]));
        return ReadResult(result, sessionId, out ownership);
    }

    public SessionOwnershipLookup Lookup(string sessionId, string gatewayId, DateTime nowUtc)
    {
        HashEntry[] values = Measure(() => _database.HashGetAll(OwnershipKey(sessionId)));
        if (values.Length == 0) return SessionOwnershipLookup.NotFound;
        SessionOwnership ownership = FromHash(sessionId, values);
        return new SessionOwnershipLookup(
            string.Equals(ownership.GatewayId, gatewayId, StringComparison.Ordinal) ? SessionOwnershipStatus.OwnedBySelf : SessionOwnershipStatus.OwnedByOther,
            ownership);
    }

    public bool TryRelease(string sessionId, string gatewayId, long fencingToken)
        => (long)Measure(() => _database.ScriptEvaluate(ReleaseScript, [OwnershipKey(sessionId), IndexKey()], [gatewayId, fencingToken.ToString(CultureInfo.InvariantCulture), sessionId])) != 0;

    public IReadOnlyList<SessionOwnership> ListOwnedBy(string gatewayId, DateTime nowUtc)
    {
        var result = new List<SessionOwnership>();
        RedisResult[] sessionIdValues = (RedisResult[])Measure(() => _database.ScriptEvaluate(
            ListLiveSessionIdsScript,
            [IndexKey()],
            [UnixMilliseconds(nowUtc)]))!;
        foreach (RedisResult sessionIdValue in sessionIdValues)
        {
            string sessionId = (string?)sessionIdValue ?? string.Empty;
            HashEntry[] values = Measure(() => _database.HashGetAll(OwnershipKey(sessionId)));
            if (values.Length == 0) continue;
            SessionOwnership ownership = FromHash(sessionId, values);
            if (string.Equals(ownership.GatewayId, gatewayId, StringComparison.Ordinal) && !ownership.IsLeaseExpired(nowUtc)) result.Add(ownership);
        }
        return result;
    }

    private static T Measure<T>(Func<T> operation)
    {
        long started = Stopwatch.GetTimestamp();
        GatewayRouteOutcome outcome = GatewayRouteOutcome.Error;
        try
        {
            T result = operation();
            outcome = GatewayRouteOutcome.Ok;
            return result;
        }
        finally
        {
            GatewayMetrics.RecordRouteOperation(GatewayRouteEndpoint.Redis, GatewayRouteCategory.Other,
                outcome, Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    private bool ReadResult(RedisResult result, string sessionId, out SessionOwnership ownership)
    {
        RedisResult[] values = (RedisResult[])result!;
        if (values.Length < 5) { ownership = default; return false; }
        ownership = new SessionOwnership(sessionId, (string?)values[1] ?? string.Empty, int.Parse((string?)values[2] ?? "0", CultureInfo.InvariantCulture), DateTimeOffset.FromUnixTimeMilliseconds(long.Parse((string?)values[3] ?? "0", CultureInfo.InvariantCulture)).UtcDateTime, long.Parse((string?)values[4] ?? "0", CultureInfo.InvariantCulture));
        return (long)values[0] != 0;
    }

    private static SessionOwnership FromHash(string sessionId, HashEntry[] values)
    {
        var map = values.ToDictionary(entry => (string?)entry.Name ?? string.Empty, entry => (string?)entry.Value ?? string.Empty);
        return new SessionOwnership(sessionId, map["g"], int.Parse(map["z"], CultureInfo.InvariantCulture), DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(map["e"], CultureInfo.InvariantCulture)).UtcDateTime, long.Parse(map["f"], CultureInfo.InvariantCulture));
    }

    // Lua が触る全 key に同じ hash tag を付ける。Redis Cluster は multi-key script の slot が
    // 異なると CROSSSLOT で拒否するため、prefix を変えてもこの tag は固定にしている。
    private string KeyRoot => _prefix + ":{gateway-realtime}";
    private RedisKey OwnershipKey(string sessionId) => KeyRoot + ":ownership:" + sessionId;
    private RedisKey CounterKey() => KeyRoot + ":ownership:fencing";
    private RedisKey IndexKey() => KeyRoot + ":ownership:index";
    private static string UnixMilliseconds(DateTime value) => new DateTimeOffset(value).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
    private static string Milliseconds(TimeSpan value) => ((long)value.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
    private static DateTime HardExpiry(DateTime nowUtc, TimeSpan leaseDuration) => nowUtc + leaseDuration + leaseDuration;
    private static bool TryRenewTimes(DateTime nowUtc, TimeSpan leaseDuration, out DateTime hardExpiry)
    {
        hardExpiry = default;
        if (leaseDuration < TimeSpan.FromMilliseconds(1))
            return false;

        try
        {
            DateTime logicalExpiry = nowUtc + leaseDuration;
            hardExpiry = logicalExpiry + leaseDuration;
            return logicalExpiry > nowUtc && hardExpiry > logicalExpiry;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}

/// <summary>Redis の sliding-window rate limit。判定と消費を Lua 1 回にし、TTL でだけ回収する。</summary>
internal sealed class RedisChatRateLimitStore : IChatRateLimitStore
{
    private const string ConsumeScript = "redis.call('ZREMRANGEBYSCORE',KEYS[1],'-inf',ARGV[1]); if redis.call('ZCARD',KEYS[1])>=tonumber(ARGV[2]) then return 0 end; redis.call('ZADD',KEYS[1],ARGV[3],ARGV[4]); redis.call('PEXPIRE',KEYS[1],ARGV[5]); return 1";
    private readonly IDatabase _database;
    private readonly string _prefix;
    public RedisChatRateLimitStore(IConnectionMultiplexer multiplexer, string prefix) { _database = multiplexer.GetDatabase(); _prefix = prefix; }

    public bool TryConsume(string userId, DateTime nowUtc, TimeSpan window, int maxMessages)
    {
        long now = new DateTimeOffset(nowUtc).ToUnixTimeMilliseconds();
        long windowMs = (long)window.TotalMilliseconds;
        RedisResult result = _database.ScriptEvaluate(ConsumeScript, [_prefix + ":chat-rate:" + userId], [(now - windowMs).ToString(CultureInfo.InvariantCulture), maxMessages.ToString(CultureInfo.InvariantCulture), now.ToString(CultureInfo.InvariantCulture), now.ToString(CultureInfo.InvariantCulture) + ":" + Guid.NewGuid().ToString("N"), windowMs.ToString(CultureInfo.InvariantCulture)]);
        return (long)result != 0;
    }
}

/// <summary>
/// Redis 共有パーティ。party 本体と user→party 索引を同じ Lua 操作で更新するため、
/// 途中状態や二重所属を観測させない。全キーに固定 hash tag を付け、Redis Cluster でも
/// CROSSSLOT にならない。
/// </summary>
internal sealed class RedisPartyStore : IPartyStore
{
    private const string CreateScript = "if redis.call('HEXISTS',KEYS[2],ARGV[2])==1 then return {3,3} end; if redis.call('EXISTS',KEYS[1])==1 then return {3,5} end; local m=cjson.encode({ARGV[2]}); redis.call('HSET',KEYS[1],'l',ARGV[2],'r','1','m',m); redis.call('HSET',KEYS[2],ARGV[2],ARGV[1]); return {1,0,ARGV[2],'1',m,0}";
    private const string AddScript = "if redis.call('HEXISTS',KEYS[2],ARGV[3])==1 then return {3,3} end; local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {3,1} end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; if tonumber(h['r'])~=tonumber(ARGV[2]) then return {2,0} end; local m=cjson.decode(h['m']); if #m>=tonumber(ARGV[4]) then return {3,2} end; table.insert(m,ARGV[3]); local j=cjson.encode(m); local r=tostring(tonumber(h['r'])+1); redis.call('HSET',KEYS[1],'r',r,'m',j); redis.call('HSET',KEYS[2],ARGV[3],ARGV[1]); return {1,0,h['l'],r,j,0}";
    private const string RemoveScript = "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {3,1} end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; if tonumber(h['r'])~=tonumber(ARGV[2]) then return {2,0} end; local m=cjson.decode(h['m']); local at=0; for i=1,#m do if m[i]==ARGV[3] then at=i break end end; if at==0 then return {3,4} end; table.remove(m,at); redis.call('HDEL',KEYS[2],ARGV[3]); if #m<=tonumber(ARGV[5]) then for i=1,#m do redis.call('HDEL',KEYS[2],m[i]) end; redis.call('DEL',KEYS[1]); return {1,0,'','0','[]',1} end; local l=h['l']; if l==ARGV[3] then local found=false; if ARGV[4]~='' then for i=1,#m do if m[i]==ARGV[4] then l=ARGV[4]; found=true break end end end; if not found then l=m[1] end end; local j=cjson.encode(m); local r=tostring(tonumber(h['r'])+1); redis.call('HSET',KEYS[1],'l',l,'r',r,'m',j); return {1,0,l,r,j,0}";
    private const string LeaderScript = "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {3,1} end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; if tonumber(h['r'])~=tonumber(ARGV[2]) then return {2,0} end; local m=cjson.decode(h['m']); local found=false; for i=1,#m do if m[i]==ARGV[3] then found=true break end end; if not found then return {3,4} end; local r=tostring(tonumber(h['r'])+1); redis.call('HSET',KEYS[1],'l',ARGV[3],'r',r); return {1,0,ARGV[3],r,h['m'],0}";
    private const string DisbandScript = "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {3,1} end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; if tonumber(h['r'])~=tonumber(ARGV[2]) then return {2,0} end; local m=cjson.decode(h['m']); for i=1,#m do redis.call('HDEL',KEYS[2],m[i]) end; redis.call('DEL',KEYS[1]); return {1,0,'','0','[]',1}";
    private const string SaveInviteScript = "if tonumber(ARGV[3])<=tonumber(ARGV[6]) then return {0} end; local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {0} end; local p={}; for i=1,#x,2 do p[x[i]]=x[i+1] end; if p['r']~=ARGV[5] or p['l']~=ARGV[2] then return {0} end; local members=cjson.decode(p['m']); local leaderFound=false; for i=1,#members do if members[i]==ARGV[2] then leaderFound=true break end end; if not leaderFound or redis.call('HEXISTS',KEYS[2],ARGV[4])==1 then return {0} end; local old=redis.call('HGETALL',KEYS[3]); local h={}; for i=1,#old,2 do h[old[i]]=old[i+1] end; local r=tostring(redis.call('INCR',KEYS[5])); redis.call('HSET',KEYS[3],'p',ARGV[1],'f',ARGV[2],'e',ARGV[3],'r',r,'pr',ARGV[5]); redis.call('ZADD',KEYS[4],ARGV[3],ARGV[4]); if #old==0 then return {1,r,0} end; return {1,r,1,h['p'] or '',h['f'] or '',h['e'] or '0',h['r'] or '0',h['pr'] or '0'}";
    private const string ConsumeInviteScript = "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return {0} end; local h={}; for i=1,#x,2 do h[x[i]]=x[i+1] end; if h['p']~=ARGV[1] or h['r']~=ARGV[2] then return {0} end; redis.call('DEL',KEYS[1]); redis.call('ZREM',KEYS[2],ARGV[3]); return {1,h['p'],h['f'],h['e'],h['r'],h['pr'] or '0'}";
    private const string RemoveInviteScript = "local existed=redis.call('DEL',KEYS[1]); redis.call('ZREM',KEYS[2],ARGV[1]); return existed";
    private const string RemoveMissingInviteIndexScript = "if redis.call('EXISTS',KEYS[1])~=0 then return 0 end; local score=redis.call('ZSCORE',KEYS[2],ARGV[1]); if not score or tonumber(score)~=tonumber(ARGV[2]) then return 0 end; return redis.call('ZREM',KEYS[2],ARGV[1])";
    private const string DisbandAbandonedScript = "local x=redis.call('HGETALL',KEYS[1]); if #x==0 then return 0 end; local p={}; for i=1,#x,2 do p[x[i]]=x[i+1] end; if p['r']~=ARGV[2] then return 0 end; local members=cjson.decode(p['m']); if #members~=1 or members[1]~=p['l'] then return 0 end; local ids=redis.call('ZRANGEBYSCORE',KEYS[3],ARGV[3],'+inf'); for i=1,#ids do local ik=ARGV[4]..ids[i]; local ip=redis.call('HGET',ik,'p'); local ie=redis.call('HGET',ik,'e'); if ip==ARGV[1] and ie and tonumber(ie)>=tonumber(ARGV[3]) then return 0 end end; if redis.call('HGET',KEYS[2],p['l'])==ARGV[1] then redis.call('HDEL',KEYS[2],p['l']) end; redis.call('DEL',KEYS[1]); return 1";

    private readonly IDatabase _database;
    private readonly string _prefix;
    private readonly Action<string>? _beforeMissingInviteIndexCleanup;

    public RedisPartyStore(IConnectionMultiplexer multiplexer, string prefix, Action<string>? beforeMissingInviteIndexCleanup = null)
    {
        _database = (multiplexer ?? throw new ArgumentNullException(nameof(multiplexer))).GetDatabase();
        _prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
        _beforeMissingInviteIndexCleanup = beforeMissingInviteIndexCleanup;
    }

    public bool TryGetParty(string partyId, [NotNullWhen(true)] out PartyData? party)
    {
        HashEntry[] values = _database.HashGetAll(PartyKey(partyId));
        if (values.Length == 0) { party = null; return false; }
        var map = values.ToDictionary(x => (string)x.Name!, x => (string)x.Value!);
        try
        {
            party = new PartyData { PartyId = partyId, LeaderUserId = map["l"], Revision = long.Parse(map["r"], CultureInfo.InvariantCulture), Members = JsonSerializer.Deserialize<string[]>(map["m"]) ?? Array.Empty<string>() };
            return true;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or FormatException or JsonException)
        {
            // 壊れた状態を「空の party」として補完すると索引を失う。運用者が復旧できるよう読み取り拒否にする。
            party = null;
            return false;
        }
    }

    public bool TryGetPartyIdByUser(string userId, [NotNullWhen(true)] out string? partyId)
    {
        RedisValue value = _database.HashGet(UserIndexKey(), userId);
        partyId = value.HasValue ? (string?)value : null;
        return partyId != null;
    }

    public PartyWriteResult TryCreateParty(string partyId, string leaderUserId) => ReadWrite(_database.ScriptEvaluate(CreateScript, [PartyKey(partyId), UserIndexKey()], [partyId, leaderUserId]), partyId);
    public PartyWriteResult TryAddMember(string partyId, long expectedRevision, string userId, int maxMembers) => ReadWrite(_database.ScriptEvaluate(AddScript, [PartyKey(partyId), UserIndexKey()], [partyId, expectedRevision.ToString(CultureInfo.InvariantCulture), userId, maxMembers.ToString(CultureInfo.InvariantCulture)]), partyId);
    public PartyWriteResult TryRemoveMember(string partyId, long expectedRevision, string userId, string? preferredSuccessorUserId, int disbandWhenAtMost) => ReadWrite(_database.ScriptEvaluate(RemoveScript, [PartyKey(partyId), UserIndexKey()], [partyId, expectedRevision.ToString(CultureInfo.InvariantCulture), userId, preferredSuccessorUserId ?? string.Empty, disbandWhenAtMost.ToString(CultureInfo.InvariantCulture)]), partyId);
    public PartyWriteResult TrySetLeader(string partyId, long expectedRevision, string newLeaderUserId) => ReadWrite(_database.ScriptEvaluate(LeaderScript, [PartyKey(partyId), UserIndexKey()], [partyId, expectedRevision.ToString(CultureInfo.InvariantCulture), newLeaderUserId]), partyId);
    public PartyWriteResult TryDisband(string partyId, long expectedRevision) => ReadWrite(_database.ScriptEvaluate(DisbandScript, [PartyKey(partyId), UserIndexKey()], [partyId, expectedRevision.ToString(CultureInfo.InvariantCulture)]), partyId);

    public bool TryGetInvite(string userId, out PartyInviteData invite)
    {
        HashEntry[] values = _database.HashGetAll(InviteKey(userId));
        if (values.Length == 0) { invite = default; return false; }
        var map = values.ToDictionary(x => (string)x.Name!, x => (string)x.Value!);
        try { invite = new PartyInviteData(map["p"], map["f"], DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(map["e"], CultureInfo.InvariantCulture)).UtcDateTime, long.Parse(map["r"], CultureInfo.InvariantCulture), map.TryGetValue("pr", out string? partyRevision) ? long.Parse(partyRevision, CultureInfo.InvariantCulture) : 0); return true; }
        catch (Exception ex) when (ex is KeyNotFoundException or FormatException) { invite = default; return false; }
    }

    public bool TrySaveInvite(string userId, PartyInviteData invite, long expectedPartyRevision, DateTime nowUtc, out PartyInviteData? replacedInvite)
    {
        replacedInvite = null;
        long expiry = UnixMilliseconds(invite.ExpiresUtc);
        RedisResult[] result = (RedisResult[])_database.ScriptEvaluate(SaveInviteScript, [PartyKey(invite.PartyId), UserIndexKey(), InviteKey(userId), InviteIndexKey(), InviteCounterKey()], [invite.PartyId, invite.FromUserId, expiry.ToString(CultureInfo.InvariantCulture), userId, expectedPartyRevision.ToString(CultureInfo.InvariantCulture), UnixMilliseconds(nowUtc).ToString(CultureInfo.InvariantCulture)])!;
        if (result.Length < 3 || (long)result[0] == 0) return false;
        if ((long)result[2] != 0 && result.Length >= 8)
            replacedInvite = new PartyInviteData((string?)result[3] ?? string.Empty, (string?)result[4] ?? string.Empty, DateTimeOffset.FromUnixTimeMilliseconds(long.Parse((string?)result[5] ?? "0", CultureInfo.InvariantCulture)).UtcDateTime, long.Parse((string?)result[6] ?? "0", CultureInfo.InvariantCulture), long.Parse((string?)result[7] ?? "0", CultureInfo.InvariantCulture));
        return true;
    }

    public bool RemoveInvite(string userId) => (long)_database.ScriptEvaluate(RemoveInviteScript, [InviteKey(userId), InviteIndexKey()], [userId]) != 0;

    public bool TryConsumeInvite(string userId, string expectedPartyId, long expectedRevision, DateTime nowUtc, out PartyInviteData invite)
    {
        RedisResult[] result = (RedisResult[])_database.ScriptEvaluate(ConsumeInviteScript, [InviteKey(userId), InviteIndexKey()], [expectedPartyId, expectedRevision.ToString(CultureInfo.InvariantCulture), userId])!;
        if (result.Length < 5 || (long)result[0] == 0) { invite = default; return false; }
        invite = new PartyInviteData((string?)result[1] ?? string.Empty, (string?)result[2] ?? string.Empty, DateTimeOffset.FromUnixTimeMilliseconds(long.Parse((string?)result[3] ?? "0", CultureInfo.InvariantCulture)).UtcDateTime, long.Parse((string?)result[4] ?? "0", CultureInfo.InvariantCulture), long.Parse((string?)result[5] ?? "0", CultureInfo.InvariantCulture));
        return true;
    }

    public IEnumerable<KeyValuePair<string, PartyInviteData>> GetAllInvites()
    {
        SortedSetEntry[] entries = _database.SortedSetRangeByRankWithScores(InviteIndexKey());
        var result = new List<KeyValuePair<string, PartyInviteData>>();
        foreach (SortedSetEntry entry in entries)
        {
            string userId = (string?)entry.Element ?? string.Empty;
            if (TryGetInvite(userId, out PartyInviteData invite)) result.Add(new(userId, invite));
            else
            {
                _beforeMissingInviteIndexCleanup?.Invoke(userId);
                _database.ScriptEvaluate(RemoveMissingInviteIndexScript, [InviteKey(userId), InviteIndexKey()], [userId, entry.Score.ToString("R", CultureInfo.InvariantCulture)]);
            }
        }
        return result;
    }

    public bool TryDisbandAbandonedParty(string partyId, long expectedRevision, DateTime nowUtc)
        => (long)_database.ScriptEvaluate(DisbandAbandonedScript, [PartyKey(partyId), UserIndexKey(), InviteIndexKey()], [partyId, expectedRevision.ToString(CultureInfo.InvariantCulture), UnixMilliseconds(nowUtc).ToString(CultureInfo.InvariantCulture), KeyRoot + ":party:invite:"]) != 0;

    private PartyWriteResult ReadWrite(RedisResult raw, string partyId)
    {
        RedisResult[] value = (RedisResult[])raw!;
        long outcome = (long)value[0];
        if (outcome == 2) return PartyWriteResult.Stale();
        if (outcome == 3) return PartyWriteResult.Reject((PartyWriteRejection)(long)value[1]);
        bool disbanded = (long)value[5] != 0;
        if (disbanded) return PartyWriteResult.Ok(null, true);
        var members = JsonSerializer.Deserialize<string[]>((string?)value[4] ?? "[]") ?? Array.Empty<string>();
        return PartyWriteResult.Ok(new PartyData { PartyId = partyId, LeaderUserId = (string?)value[2] ?? string.Empty, Revision = long.Parse((string?)value[3] ?? "0", CultureInfo.InvariantCulture), Members = members });
    }

    private string KeyRoot => _prefix + ":{gateway-realtime}";
    private RedisKey PartyKey(string partyId) => KeyRoot + ":party:" + partyId;
    private RedisKey UserIndexKey() => KeyRoot + ":party:users";
    private RedisKey InviteKey(string userId) => KeyRoot + ":party:invite:" + userId;
    private RedisKey InviteIndexKey() => KeyRoot + ":party:invites";
    private RedisKey InviteCounterKey() => KeyRoot + ":party:invite-revision";
    private static long UnixMilliseconds(DateTime value) => new DateTimeOffset(value).ToUnixTimeMilliseconds();
}

/// <summary>
/// プロセス外へ出してよいプレイヤーの観測状態。ZoneManagerId はゾーン接続ごとに安定した
/// GUID で、未割当て時は空文字（ZoneName も空）にする。LiteNetLib の一時的 ZoneId は
/// Gateway 内部のルーティング専用なのでここへ保存しない。
/// </summary>
internal readonly record struct PlayerPresence(
    string UserId,
    string SessionId,
    string GatewayId,
    long FencingToken,
    string ZoneManagerId,
    string ZoneName,
    int CurrentHealth,
    int MaxHealth,
    int CurrentMana,
    int MaxMana,
    CharacterClass Class,
    DateTime ExpiresUtc);

/// <summary>presence は ownership と同じ fencing 条件でのみ書く。</summary>
internal interface IPlayerPresenceStore
{
    bool TryUpsert(PlayerPresence presence, DateTime nowUtc, TimeSpan ttl);
    bool TryRemove(string userId, string sessionId, string gatewayId, long fencingToken);
    bool TryGet(string userId, DateTime nowUtc, out PlayerPresence presence);
    IReadOnlyList<PlayerPresence> ListLive(DateTime nowUtc);
}

/// <summary>既定構成用の process-local presence。Redis と同じ fencing / single-user 契約を保つ。</summary>
internal sealed class InMemoryPlayerPresenceStore : IPlayerPresenceStore
{
    private readonly ISessionOwnershipStore _owners;
    private readonly Dictionary<string, PlayerPresence> _values = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public InMemoryPlayerPresenceStore(ISessionOwnershipStore owners) => _owners = owners;

    public bool TryUpsert(PlayerPresence presence, DateTime nowUtc, TimeSpan ttl)
    {
        SessionOwnershipLookup ownership = _owners.Lookup(presence.SessionId, presence.GatewayId, nowUtc);
        if (ownership.Status != SessionOwnershipStatus.OwnedBySelf || ownership.Ownership.FencingToken != presence.FencingToken)
            return false;
        lock (_gate)
        {
            if (_values.TryGetValue(presence.UserId, out PlayerPresence current) && current.ExpiresUtc >= nowUtc &&
                !string.Equals(current.SessionId, presence.SessionId, StringComparison.Ordinal))
                return false;
            _values[presence.UserId] = presence with { ExpiresUtc = nowUtc + ttl };
            return true;
        }
    }

    public bool TryRemove(string userId, string sessionId, string gatewayId, long fencingToken)
    {
        lock (_gate)
        {
            if (!_values.TryGetValue(userId, out PlayerPresence current) || current.SessionId != sessionId ||
                current.GatewayId != gatewayId || current.FencingToken != fencingToken)
                return false;
            return _values.Remove(userId);
        }
    }

    public bool TryGet(string userId, DateTime nowUtc, out PlayerPresence presence)
    {
        lock (_gate)
        {
            if (_values.TryGetValue(userId, out presence) && presence.ExpiresUtc >= nowUtc) return true;
            _values.Remove(userId);
            presence = default;
            return false;
        }
    }

    public IReadOnlyList<PlayerPresence> ListLive(DateTime nowUtc)
    {
        lock (_gate)
        {
            foreach (string expired in _values.Where(x => x.Value.ExpiresUtc < nowUtc).Select(x => x.Key).ToArray()) _values.Remove(expired);
            return _values.Values.ToArray();
        }
    }
}

/// <summary>
/// Redis user presence。ownership と照合してから user record を更新する Lua により、同じ
/// UserId の同時 Hello は生存 TTL 内では一方だけになり、旧 session/token の遅延 cleanup
/// は新しい presence を消せない。index は TTL と読み取り時掃除の二重で有限に回収する。
/// </summary>
internal sealed class RedisPlayerPresenceStore : IPlayerPresenceStore
{
    private const string UpsertScript = "local o=redis.call('HGETALL',KEYS[2]); if #o==0 then return 0 end; local oh={}; for i=1,#o,2 do oh[o[i]]=o[i+1] end; if oh['g']~=ARGV[3] or oh['f']~=ARGV[4] then return 0 end; local e=redis.call('HGETALL',KEYS[1]); if #e>0 then local h={}; for i=1,#e,2 do h[e[i]]=e[i+1] end; if tonumber(h['e'])>=tonumber(ARGV[2]) and h['s']~=ARGV[1] then return 0 end end; local untilAt=tonumber(ARGV[2])+tonumber(ARGV[11]); redis.call('HSET',KEYS[1],'s',ARGV[1],'g',ARGV[3],'f',ARGV[4],'zm',ARGV[5],'zn',ARGV[6],'hp',ARGV[7],'mh',ARGV[8],'mp',ARGV[9],'mm',ARGV[10],'c',ARGV[12],'e',untilAt); redis.call('PEXPIREAT',KEYS[1],untilAt+tonumber(ARGV[11])); redis.call('ZREMRANGEBYSCORE',KEYS[3],'-inf',tonumber(ARGV[2])-1); redis.call('ZADD',KEYS[3],untilAt,ARGV[13]); redis.call('PEXPIRE',KEYS[3],tonumber(ARGV[11])*2); return 1";
    private const string RemoveScript = "local h=redis.call('HGETALL',KEYS[1]); if #h==0 then return 0 end; local m={}; for i=1,#h,2 do m[h[i]]=h[i+1] end; if m['s']~=ARGV[1] or m['g']~=ARGV[2] or m['f']~=ARGV[3] then return 0 end; redis.call('DEL',KEYS[1]); redis.call('ZREM',KEYS[2],ARGV[4]); return 1";
    private const string RemoveExpiredScript = "local h=redis.call('HGETALL',KEYS[1]); if #h==0 then return 0 end; local m={}; for i=1,#h,2 do m[h[i]]=h[i+1] end; if m['s']~=ARGV[1] or m['g']~=ARGV[2] or m['f']~=ARGV[3] or m['e']~=ARGV[4] or tonumber(m['e'])>=tonumber(ARGV[5]) then return 0 end; redis.call('DEL',KEYS[1]); local score=redis.call('ZSCORE',KEYS[2],ARGV[6]); if score and tonumber(score)==tonumber(ARGV[4]) then redis.call('ZREM',KEYS[2],ARGV[6]) end; return 1";
    private readonly IDatabase _database;
    private readonly string _prefix;
    private readonly Action? _beforeExpiredCleanup;

    public RedisPlayerPresenceStore(IConnectionMultiplexer multiplexer, string prefix, Action? beforeExpiredCleanup = null)
    {
        _database = (multiplexer ?? throw new ArgumentNullException(nameof(multiplexer))).GetDatabase();
        _prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
        _beforeExpiredCleanup = beforeExpiredCleanup;
    }

    public bool TryUpsert(PlayerPresence presence, DateTime nowUtc, TimeSpan ttl)
    {
        if (string.IsNullOrWhiteSpace(presence.UserId) || string.IsNullOrWhiteSpace(presence.SessionId) ||
            string.IsNullOrWhiteSpace(presence.GatewayId) || presence.FencingToken <= 0 || ttl <= TimeSpan.Zero)
            return false;
        long now = UnixMilliseconds(nowUtc);
        long ttlMs = (long)ttl.TotalMilliseconds;
        return (long)_database.ScriptEvaluate(UpsertScript,
            [PresenceKey(presence.UserId), OwnershipKey(presence.SessionId), PresenceIndexKey()],
            [presence.SessionId, now.ToString(CultureInfo.InvariantCulture), presence.GatewayId,
             presence.FencingToken.ToString(CultureInfo.InvariantCulture), presence.ZoneManagerId ?? string.Empty,
             presence.ZoneName ?? string.Empty, presence.CurrentHealth.ToString(CultureInfo.InvariantCulture),
             presence.MaxHealth.ToString(CultureInfo.InvariantCulture), presence.CurrentMana.ToString(CultureInfo.InvariantCulture),
             presence.MaxMana.ToString(CultureInfo.InvariantCulture), ttlMs.ToString(CultureInfo.InvariantCulture),
             ((int)presence.Class).ToString(CultureInfo.InvariantCulture), presence.UserId]) != 0;
    }

    public bool TryRemove(string userId, string sessionId, string gatewayId, long fencingToken)
        => (long)_database.ScriptEvaluate(RemoveScript, [PresenceKey(userId), PresenceIndexKey()], [sessionId, gatewayId, fencingToken.ToString(CultureInfo.InvariantCulture), userId]) != 0;

    public bool TryGet(string userId, DateTime nowUtc, out PlayerPresence presence)
    {
        HashEntry[] entries = _database.HashGetAll(PresenceKey(userId));
        if (entries.Length == 0) { presence = default; return false; }
        var m = entries.ToDictionary(x => (string)x.Name!, x => (string)x.Value!);
        try
        {
            DateTime expiry = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(m["e"], CultureInfo.InvariantCulture)).UtcDateTime;
            if (expiry < nowUtc)
            {
                _beforeExpiredCleanup?.Invoke();
                _database.ScriptEvaluate(RemoveExpiredScript, [PresenceKey(userId), PresenceIndexKey()], [m["s"], m["g"], m["f"], m["e"], UnixMilliseconds(nowUtc).ToString(CultureInfo.InvariantCulture), userId]);
                presence = default;
                return false;
            }
            presence = new PlayerPresence(userId, m["s"], m["g"], long.Parse(m["f"], CultureInfo.InvariantCulture), m["zm"], m["zn"], int.Parse(m["hp"], CultureInfo.InvariantCulture), int.Parse(m["mh"], CultureInfo.InvariantCulture), int.Parse(m["mp"], CultureInfo.InvariantCulture), int.Parse(m["mm"], CultureInfo.InvariantCulture), (CharacterClass)int.Parse(m["c"], CultureInfo.InvariantCulture), expiry);
            return true;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or FormatException)
        {
            presence = default;
            return false;
        }
    }

    public IReadOnlyList<PlayerPresence> ListLive(DateTime nowUtc)
    {
        RedisValue[] users = _database.SortedSetRangeByScore(PresenceIndexKey(), new DateTimeOffset(nowUtc).ToUnixTimeMilliseconds(), double.PositiveInfinity);
        var result = new List<PlayerPresence>(users.Length);
        foreach (RedisValue user in users)
            if (TryGet((string?)user ?? string.Empty, nowUtc, out PlayerPresence presence)) result.Add(presence);
        return result;
    }

    private string KeyRoot => _prefix + ":{gateway-realtime}";
    private RedisKey PresenceKey(string userId) => KeyRoot + ":presence:" + userId;
    private RedisKey OwnershipKey(string sessionId) => KeyRoot + ":ownership:" + sessionId;
    private RedisKey PresenceIndexKey() => KeyRoot + ":presence:index";
    private static long UnixMilliseconds(DateTime value) => new DateTimeOffset(value).ToUnixTimeMilliseconds();
}
