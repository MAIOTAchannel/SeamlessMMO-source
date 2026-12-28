using System.Globalization;
using System.Text.Json;
using StackExchange.Redis;

namespace GatewayServer;

internal enum TargetedForwardKind
{
    ReliableGameplay = 0,
    MovementLatest = 1,
}

internal enum TargetedForwardDisposition
{
    Accept = 0,
    Reject = 1,
    Retry = 2,
}

internal sealed record TargetedForwardEnvelope(
    string MessageId,
    string SourceGatewayId,
    string TargetGatewayId,
    string SessionId,
    long TargetOwnershipFencingToken,
    int SourceZoneId,
    long TransferSequence,
    TargetedForwardKind Kind,
    byte[] Payload,
    DateTime CreatedUtc);

internal sealed record TargetedForwardingOptions(
    int MaxStreamLength = 10_000,
    int MaxPayloadBytes = 64 * 1024,
    TimeSpan? MaxAge = null,
    TimeSpan? PendingIdle = null,
    TimeSpan? DedupeTtl = null)
{
    public TimeSpan EffectiveMaxAge => MaxAge ?? TimeSpan.FromSeconds(30);
    public TimeSpan EffectivePendingIdle => PendingIdle ?? TimeSpan.FromSeconds(5);
    public TimeSpan EffectiveDedupeTtl => DedupeTtl ?? TimeSpan.FromMinutes(10);
}

internal static class TargetedForwardEnvelopeValidator
{
    public static bool IsValid(TargetedForwardEnvelope? value, string expectedTargetGatewayId,
        DateTime nowUtc, TargetedForwardingOptions options)
    {
        if (value is null || options is null ||
            !Canonical(value.MessageId, 64) ||
            !Canonical(value.SourceGatewayId, GatewayIdentity.MaxIdLength) ||
            !Canonical(value.TargetGatewayId, GatewayIdentity.MaxIdLength) ||
            !Canonical(value.SessionId, 160) ||
            string.Equals(value.SourceGatewayId, value.TargetGatewayId, StringComparison.Ordinal) ||
            !string.Equals(value.TargetGatewayId, expectedTargetGatewayId, StringComparison.Ordinal) ||
            value.TargetOwnershipFencingToken <= 0 || value.SourceZoneId < 0 ||
            value.TransferSequence < 0 || !Enum.IsDefined(value.Kind) ||
            value.Payload is null || value.Payload.Length == 0 || value.Payload.Length > options.MaxPayloadBytes)
            return false;

        if (value.CreatedUtc.Kind != DateTimeKind.Utc)
            return false;
        DateTime createdUtc = value.CreatedUtc;
        return createdUtc <= nowUtc + TimeSpan.FromSeconds(30) &&
               createdUtc > nowUtc - options.EffectiveMaxAge;
    }

    public static void ValidateForPublish(TargetedForwardEnvelope value, DateTime nowUtc,
        TargetedForwardingOptions options)
    {
        if (!IsValid(value, value.TargetGatewayId, nowUtc, options))
            throw new ArgumentException("Invalid targeted-forward envelope.", nameof(value));
    }

    private static bool Canonical(string? value, int maxLength)
        => !string.IsNullOrEmpty(value) && value.Length <= maxLength && value == value.Trim() &&
           !value.Any(char.IsControl);
}

internal sealed class RedisTargetedForwardPublisher
{
    private readonly IDatabase _database;
    private readonly string _prefix;
    private readonly TargetedForwardingOptions _options;

    public RedisTargetedForwardPublisher(IConnectionMultiplexer multiplexer, string prefix,
        TargetedForwardingOptions? options = null)
    {
        _database = (multiplexer ?? throw new ArgumentNullException(nameof(multiplexer))).GetDatabase();
        _prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
        _options = options ?? new TargetedForwardingOptions();
        ValidateOptions(_options);
    }

    public RedisValue Publish(TargetedForwardEnvelope envelope, DateTime nowUtc)
    {
        TargetedForwardEnvelopeValidator.ValidateForPublish(envelope, nowUtc, _options);
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(envelope);
        return _database.StreamAdd(StreamKey(envelope.TargetGatewayId, envelope.Kind), [new NameValueEntry("data", data)],
            maxLength: _options.MaxStreamLength, useApproximateMaxLength: false);
    }

    internal RedisKey StreamKey(string targetGatewayId, TargetedForwardKind kind)
        => _prefix + ":{gateway-forward}:target:" + targetGatewayId + ":" +
           (kind == TargetedForwardKind.ReliableGameplay ? "reliable" : "movement");

    internal static void ValidateOptions(TargetedForwardingOptions options)
    {
        if (options.MaxStreamLength <= 0 || options.MaxPayloadBytes <= 0 ||
            options.EffectiveMaxAge <= TimeSpan.Zero || options.EffectivePendingIdle < TimeSpan.Zero ||
            options.EffectiveDedupeTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options));
    }
}

/// <summary>
/// 対象 Gateway 専用 Stream を consumer group で読む。sink が Accept/Reject を返すまで ACK せず、
/// Retry は pending に残す。ownership/fencing の最終判断は sink 側が行う。
/// </summary>
internal sealed class RedisTargetedForwardConsumer
{
    private const string DataField = "data";
    private const string StoreMaximumScript =
        "local old=redis.call('GET',KEYS[1]); if old then " +
        "local bar=string.find(old,'|'); local dash=string.find(old,'-',bar+1); " +
        "local ot=tonumber(string.sub(old,1,bar-1)); local om=tonumber(string.sub(old,bar+1,dash-1)); local os=tonumber(string.sub(old,dash+1)); " +
        "if ot>tonumber(ARGV[1]) or (ot==tonumber(ARGV[1]) and (om>tonumber(ARGV[2]) or (om==tonumber(ARGV[2]) and os>=tonumber(ARGV[3])))) then return 0 end end; " +
        "redis.call('SET',KEYS[1],ARGV[1]..'|'..ARGV[2]..'-'..ARGV[3],'PX',ARGV[4]); return 1";
    private readonly IDatabase _database;
    private readonly string _prefix;
    private readonly string _targetGatewayId;
    private readonly string _consumerName;
    private readonly TargetedForwardingOptions _options;
    private readonly Dictionary<(string SessionId, long FencingToken), MovementForwardOrder>
        _latestMovementSequence = new();
    private readonly Queue<(string SessionId, long FencingToken)> _latestMovementOrder = new();
    private readonly RedisKey _reliableStreamKey;
    private readonly RedisKey _movementStreamKey;
    private readonly RedisValue _reliableGroupName;
    private readonly RedisValue _movementGroupName;

    public RedisTargetedForwardConsumer(IConnectionMultiplexer multiplexer, string prefix,
        string targetGatewayId, string consumerName, TargetedForwardingOptions? options = null)
    {
        _database = (multiplexer ?? throw new ArgumentNullException(nameof(multiplexer))).GetDatabase();
        _prefix = prefix ?? throw new ArgumentNullException(nameof(prefix));
        if (!Canonical(targetGatewayId, GatewayIdentity.MaxIdLength)) throw new ArgumentException("Invalid target gateway ID.", nameof(targetGatewayId));
        if (!Canonical(consumerName, 128)) throw new ArgumentException("Invalid consumer name.", nameof(consumerName));
        _targetGatewayId = targetGatewayId;
        _consumerName = consumerName;
        _options = options ?? new TargetedForwardingOptions();
        RedisTargetedForwardPublisher.ValidateOptions(_options);
        _reliableStreamKey = StreamKey(targetGatewayId, TargetedForwardKind.ReliableGameplay);
        _movementStreamKey = StreamKey(targetGatewayId, TargetedForwardKind.MovementLatest);
        _reliableGroupName = "target:" + targetGatewayId + ":reliable";
        _movementGroupName = "target:" + targetGatewayId + ":movement";
        EnsureGroup(_reliableStreamKey, _reliableGroupName);
        EnsureGroup(_movementStreamKey, _movementGroupName);
    }

    public int Drain(int maxItems, DateTime nowUtc,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> sink)
        => Drain(maxItems, nowUtc, static _ => TargetedForwardDisposition.Accept, sink);

    public int Drain(
        int maxItems,
        DateTime nowUtc,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> preflight,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> sink)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        ArgumentNullException.ThrowIfNull(preflight);
        ArgumentNullException.ThrowIfNull(sink);

        int processed = DrainReliable(maxItems, nowUtc, preflight, sink);
        if (processed < maxItems)
            processed += DrainMovement(maxItems - processed, nowUtc, preflight, sink);
        return processed;
    }

    private int DrainReliable(
        int maxItems,
        DateTime nowUtc,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> preflight,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> sink)
    {
        StreamEntry[] pending = ReadReliablePendingPrefix(maxItems);
        bool retryBlocked = Process(
            _reliableStreamKey, _reliableGroupName, pending, nowUtc, preflight, sink,
            out int processed);
        if (retryBlocked || processed >= maxItems ||
            _database.StreamPending(_reliableStreamKey, _reliableGroupName).PendingMessageCount > 0)
            return processed;

        StreamEntry[] fresh = _database.StreamReadGroup(
            _reliableStreamKey, _reliableGroupName, _consumerName, ">", maxItems - processed);
        Process(
            _reliableStreamKey, _reliableGroupName, fresh, nowUtc, preflight, sink,
            out int freshProcessed);
        return processed + freshProcessed;
    }

    private StreamEntry[] ReadReliablePendingPrefix(int maxItems)
    {
        StreamPendingMessageInfo[] metadata = _database.StreamPendingMessages(
            _reliableStreamKey, _reliableGroupName, maxItems, RedisValue.Null,
            minId: null, maxId: null, minIdleTimeInMs: 0);
        if (metadata.Length == 0)
            return [];

        var entries = ReadOwnPending(
                _reliableStreamKey, _reliableGroupName, maxItems)
            .ToDictionary(entry => entry.Id);
        long idleMilliseconds = checked((long)_options.EffectivePendingIdle.TotalMilliseconds);
        var claimIds = new List<RedisValue>();
        foreach (StreamPendingMessageInfo pending in metadata
            .OrderBy(value => RedisStreamSequence.Parse(value.MessageId)))
        {
            if ((string?)pending.ConsumerName == _consumerName)
                continue;
            if (pending.IdleTimeInMilliseconds < idleMilliseconds)
                break;
            claimIds.Add(pending.MessageId);
        }
        if (claimIds.Count > 0)
        {
            foreach (StreamEntry entry in _database.StreamClaim(
                _reliableStreamKey, _reliableGroupName, _consumerName,
                idleMilliseconds, claimIds.ToArray()))
                entries[entry.Id] = entry;
        }

        var contiguous = new List<StreamEntry>();
        foreach (StreamPendingMessageInfo pending in metadata
            .OrderBy(value => RedisStreamSequence.Parse(value.MessageId)))
        {
            if (!entries.TryGetValue(pending.MessageId, out StreamEntry entry))
                break;
            contiguous.Add(entry);
        }
        return contiguous.ToArray();
    }

    private int DrainMovement(
        int maxItems,
        DateTime nowUtc,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> preflight,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> sink)
    {
        var pendingBatch = new Dictionary<RedisValue, StreamEntry>();
        foreach (StreamEntry entry in ReadOwnPending(
            _movementStreamKey, _movementGroupName, maxItems))
            pendingBatch[entry.Id] = entry;
        if (pendingBatch.Count < maxItems)
        {
            foreach (StreamEntry entry in Reclaim(
                _movementStreamKey, _movementGroupName, maxItems - pendingBatch.Count))
                pendingBatch[entry.Id] = entry;
        }
        StreamEntry[] fresh = pendingBatch.Count >= maxItems
            ? []
            : _database.StreamReadGroup(
                _movementStreamKey, _movementGroupName, _consumerName, ">", maxItems - pendingBatch.Count);
        StreamEntry[] batch = pendingBatch.Values.Concat(fresh)
            .OrderBy(entry => RedisStreamSequence.Parse(entry.Id))
            .ToArray();
        Process(
            _movementStreamKey, _movementGroupName, batch, nowUtc, preflight, sink,
            out int processed);
        return processed;
    }

    private bool Process(
        RedisKey streamKey,
        RedisValue groupName,
        StreamEntry[] entries,
        DateTime nowUtc,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> preflight,
        Func<TargetedForwardEnvelope, TargetedForwardDisposition> sink,
        out int processed)
    {
        processed = 0;
        var parsed = new List<(StreamEntry Entry, RedisStreamSequence StreamSequence,
            TargetedForwardEnvelope? Envelope)>(entries.Length);
        foreach (StreamEntry entry in entries)
            parsed.Add((entry, RedisStreamSequence.Parse(entry.Id), Parse(entry)));

        var preflightResults = new Dictionary<RedisValue, TargetedForwardDisposition>();
        var handled = new HashSet<RedisValue>();
        foreach ((StreamEntry entry, _, TargetedForwardEnvelope? envelope) in parsed)
        {
            if (!TargetedForwardEnvelopeValidator.IsValid(envelope, _targetGatewayId, nowUtc, _options) ||
                WasAccepted(envelope!.MessageId))
            {
                Acknowledge(streamKey, groupName, entry.Id);
                handled.Add(entry.Id);
                continue;
            }
            TargetedForwardDisposition disposition;
            try { disposition = preflight(envelope); }
            catch { disposition = TargetedForwardDisposition.Retry; }
            if (disposition == TargetedForwardDisposition.Reject)
            {
                Acknowledge(streamKey, groupName, entry.Id);
                handled.Add(entry.Id);
            }
            else
            {
                preflightResults[entry.Id] = disposition;
            }
        }

        var newestMovement = parsed
            .Where(x => x.Envelope?.Kind == TargetedForwardKind.MovementLatest &&
                preflightResults.TryGetValue(
                    x.Entry.Id, out TargetedForwardDisposition disposition) &&
                disposition == TargetedForwardDisposition.Accept)
            .GroupBy(x => (x.Envelope!.SessionId, x.Envelope.TargetOwnershipFencingToken))
            .ToDictionary(
                group => group.Key,
                group => group.Max(x => new MovementForwardOrder(
                    x.Envelope!.TransferSequence, x.StreamSequence)));

        foreach ((StreamEntry entry, RedisStreamSequence streamSequence,
                     TargetedForwardEnvelope? envelope) in parsed)
        {
            processed++;
            if (handled.Contains(entry.Id))
                continue;
            if (preflightResults.GetValueOrDefault(entry.Id) == TargetedForwardDisposition.Retry)
            {
                if (envelope!.Kind == TargetedForwardKind.ReliableGameplay)
                    return true;
                continue;
            }
            if (WasAccepted(envelope!.MessageId))
            {
                Acknowledge(streamKey, groupName, entry.Id);
                continue;
            }

            if (envelope.Kind == TargetedForwardKind.MovementLatest &&
                (new MovementForwardOrder(envelope.TransferSequence, streamSequence) <
                    newestMovement[(envelope.SessionId, envelope.TargetOwnershipFencingToken)] ||
                 new MovementForwardOrder(envelope.TransferSequence, streamSequence) <=
                    LatestMovementSequence(
                        envelope.SessionId, envelope.TargetOwnershipFencingToken)))
            {
                Acknowledge(streamKey, groupName, entry.Id);
                continue;
            }

            TargetedForwardDisposition disposition;
            try { disposition = sink(envelope); }
            catch { disposition = TargetedForwardDisposition.Retry; }

            if (disposition == TargetedForwardDisposition.Retry)
            {
                if (envelope.Kind == TargetedForwardKind.ReliableGameplay)
                    return true;
                continue;
            }

            if (disposition == TargetedForwardDisposition.Accept)
                MarkAccepted(envelope.MessageId);
            if (disposition == TargetedForwardDisposition.Accept &&
                envelope.Kind == TargetedForwardKind.MovementLatest)
            {
                MarkMovementSequence(
                    envelope.SessionId, envelope.TargetOwnershipFencingToken,
                    envelope.TransferSequence, streamSequence);
            }
            Acknowledge(streamKey, groupName, entry.Id);
        }
        return false;
    }

    private StreamEntry[] Reclaim(RedisKey streamKey, RedisValue groupName, int maxItems)
    {
        long idleMilliseconds = checked((long)_options.EffectivePendingIdle.TotalMilliseconds);
        StreamPendingMessageInfo[] pending = _database.StreamPendingMessages(
            streamKey, groupName, maxItems, RedisValue.Null, minId: null, maxId: null,
            minIdleTimeInMs: idleMilliseconds);
        RedisValue[] ids = pending.Select(value => value.MessageId).ToArray();
        return ids.Length == 0
            ? []
            : _database.StreamClaim(streamKey, groupName, _consumerName, idleMilliseconds, ids);
    }

    private StreamEntry[] ReadOwnPending(RedisKey streamKey, RedisValue groupName, int maxItems)
        => _database.StreamReadGroup(
            streamKey, groupName, _consumerName, "0-0", maxItems);

    private TargetedForwardEnvelope? Parse(StreamEntry entry)
    {
        NameValueEntry value = entry.Values.FirstOrDefault(x => x.Name == DataField);
        if (!value.Value.HasValue) return null;
        byte[] data = (byte[]?)value.Value ?? [];
        if (data.Length > _options.MaxPayloadBytes * 2L + 2048L) return null;
        try { return JsonSerializer.Deserialize<TargetedForwardEnvelope>(data); }
        catch (JsonException) { return null; }
    }

    private bool WasAccepted(string messageId) => _database.KeyExists(DedupeKey(messageId));
    private void MarkAccepted(string messageId)
        => _database.StringSet(DedupeKey(messageId), "1", _options.EffectiveDedupeTtl, When.NotExists);
    private MovementForwardOrder LatestMovementSequence(string sessionId, long fencingToken)
    {
        var key = (sessionId, fencingToken);
        if (_latestMovementSequence.TryGetValue(key, out MovementForwardOrder local))
            return local;
        RedisValue stored = _database.StringGet(MovementSequenceKey(sessionId, fencingToken));
        MovementForwardOrder sequence = stored.HasValue
            ? MovementForwardOrder.Parse(stored)
            : MovementForwardOrder.None;
        CacheMovementSequence(key, sequence);
        return sequence;
    }
    private void MarkMovementSequence(
        string sessionId, long fencingToken, long transferSequence, RedisStreamSequence sequence)
    {
        var order = new MovementForwardOrder(transferSequence, sequence);
        var key = (sessionId, fencingToken);
        CacheMovementSequence(key, MovementForwardOrder.Max(
            LatestMovementSequence(sessionId, fencingToken), order));

        _database.ScriptEvaluate(StoreMaximumScript, [MovementSequenceKey(sessionId, fencingToken)],
            [transferSequence.ToString(CultureInfo.InvariantCulture),
             sequence.Milliseconds.ToString(CultureInfo.InvariantCulture),
             sequence.Ordinal.ToString(CultureInfo.InvariantCulture),
             checked((long)_options.EffectiveDedupeTtl.TotalMilliseconds).ToString(CultureInfo.InvariantCulture)]);
    }
    private void CacheMovementSequence(
        (string SessionId, long FencingToken) key, MovementForwardOrder sequence)
    {
        if (_latestMovementSequence.TryAdd(key, sequence))
        {
            _latestMovementOrder.Enqueue(key);
            while (_latestMovementOrder.Count > _options.MaxStreamLength)
                _latestMovementSequence.Remove(_latestMovementOrder.Dequeue());
            return;
        }
        _latestMovementSequence[key] = sequence;
    }
    private void Acknowledge(RedisKey streamKey, RedisValue groupName, RedisValue streamId)
        => _database.StreamAcknowledge(streamKey, groupName, streamId);

    private void EnsureGroup(RedisKey streamKey, RedisValue groupName)
    {
        try { _database.StreamCreateConsumerGroup(streamKey, groupName, "0-0", createStream: true); }
        catch (RedisServerException ex) when (ex.Message.Contains("BUSYGROUP", StringComparison.Ordinal)) { }
    }

    private RedisKey StreamKey(string targetGatewayId, TargetedForwardKind kind)
        => _prefix + ":{gateway-forward}:target:" + targetGatewayId + ":" +
           (kind == TargetedForwardKind.ReliableGameplay ? "reliable" : "movement");
    private RedisKey DedupeKey(string messageId)
        => _prefix + ":{gateway-forward}:dedupe:" + _targetGatewayId + ":" + messageId;
    private RedisKey MovementSequenceKey(string sessionId, long fencingToken)
        => _prefix + ":{gateway-forward}:movement:" + _targetGatewayId + ":" + sessionId + ":" +
           fencingToken.ToString(CultureInfo.InvariantCulture);
    private static bool Canonical(string? value, int maxLength)
        => !string.IsNullOrEmpty(value) && value.Length <= maxLength && value == value.Trim() &&
           !value.Any(char.IsControl);
}

internal readonly record struct RedisStreamSequence(long Milliseconds, long Ordinal)
    : IComparable<RedisStreamSequence>
{
    public static RedisStreamSequence None { get; } = new(-1, -1);
    public int CompareTo(RedisStreamSequence other)
    {
        int milliseconds = Milliseconds.CompareTo(other.Milliseconds);
        return milliseconds != 0 ? milliseconds : Ordinal.CompareTo(other.Ordinal);
    }
    public static RedisStreamSequence Parse(RedisValue value)
    {
        string text = (string?)value ?? string.Empty;
        int dash = text.IndexOf('-');
        if (dash <= 0 ||
            !long.TryParse(text.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out long ms) ||
            !long.TryParse(text.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out long ordinal))
            return None;
        return new RedisStreamSequence(ms, ordinal);
    }
    public static RedisStreamSequence Max(RedisStreamSequence left, RedisStreamSequence right)
        => left >= right ? left : right;
    public static bool operator <(RedisStreamSequence left, RedisStreamSequence right)
        => left.CompareTo(right) < 0;
    public static bool operator >(RedisStreamSequence left, RedisStreamSequence right)
        => left.CompareTo(right) > 0;
    public static bool operator <=(RedisStreamSequence left, RedisStreamSequence right)
        => left.CompareTo(right) <= 0;
    public static bool operator >=(RedisStreamSequence left, RedisStreamSequence right)
        => left.CompareTo(right) >= 0;
}

internal readonly record struct MovementForwardOrder(
    long TransferSequence,
    RedisStreamSequence StreamSequence) : IComparable<MovementForwardOrder>
{
    public static MovementForwardOrder None { get; } = new(-1, RedisStreamSequence.None);
    public int CompareTo(MovementForwardOrder other)
    {
        int transfer = TransferSequence.CompareTo(other.TransferSequence);
        return transfer != 0 ? transfer : StreamSequence.CompareTo(other.StreamSequence);
    }
    public static MovementForwardOrder Parse(RedisValue value)
    {
        string text = (string?)value ?? string.Empty;
        int bar = text.IndexOf('|');
        if (bar <= 0 ||
            !long.TryParse(text.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture,
                out long transferSequence))
            return None;
        RedisStreamSequence stream = RedisStreamSequence.Parse(text[(bar + 1)..]);
        return stream == RedisStreamSequence.None ? None : new(transferSequence, stream);
    }
    public static MovementForwardOrder Max(MovementForwardOrder left, MovementForwardOrder right)
        => left >= right ? left : right;
    public static bool operator <(MovementForwardOrder left, MovementForwardOrder right)
        => left.CompareTo(right) < 0;
    public static bool operator >(MovementForwardOrder left, MovementForwardOrder right)
        => left.CompareTo(right) > 0;
    public static bool operator <=(MovementForwardOrder left, MovementForwardOrder right)
        => left.CompareTo(right) <= 0;
    public static bool operator >=(MovementForwardOrder left, MovementForwardOrder right)
        => left.CompareTo(right) >= 0;
}

internal readonly record struct TargetedForwardLocalState(
    long OwnershipFencingToken,
    int CurrentZoneId,
    long CurrentTransferSequence,
    bool ClientCanSend);

/// <summary>受信Gatewayでownershipと実行時routeを再検証し、ACK可否を決める。</summary>
internal static class TargetedForwardRouteValidator
{
    public static TargetedForwardDisposition Evaluate(
        TargetedForwardEnvelope envelope,
        SessionOwnershipLookup ownership,
        TargetedForwardLocalState? localState)
    {
        if (ownership.Status != SessionOwnershipStatus.OwnedBySelf ||
            ownership.Ownership.FencingToken != envelope.TargetOwnershipFencingToken ||
            ownership.Ownership.ZoneId != envelope.SourceZoneId)
        {
            return TargetedForwardDisposition.Reject;
        }

        if (!localState.HasValue)
            return TargetedForwardDisposition.Retry;
        TargetedForwardLocalState local = localState.Value;
        if (local.OwnershipFencingToken != envelope.TargetOwnershipFencingToken ||
            local.CurrentZoneId != envelope.SourceZoneId ||
            local.CurrentTransferSequence != envelope.TransferSequence)
        {
            return TargetedForwardDisposition.Reject;
        }

        return local.ClientCanSend
            ? TargetedForwardDisposition.Accept
            : TargetedForwardDisposition.Retry;
    }
}
