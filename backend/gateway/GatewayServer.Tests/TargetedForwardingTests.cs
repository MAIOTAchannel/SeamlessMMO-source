using GatewayServer;
using StackExchange.Redis;
using System.Text.Json;

namespace GatewayServer.Tests;

[Collection(RedisCollection.Name)]
public sealed class TargetedForwardingTests
{
    private readonly RedisContainerFixture _redis;

    public TargetedForwardingTests(RedisContainerFixture redis) => _redis = redis;

    [Fact]
    public void ValidatorRejectsWrongTargetPayloadSizeAndExpiredEnvelope()
    {
        DateTime now = DateTime.UtcNow;
        var options = new TargetedForwardingOptions(MaxPayloadBytes: 4, MaxAge: TimeSpan.FromSeconds(10));
        TargetedForwardEnvelope valid = Envelope("m", "gateway-b", 1, TargetedForwardKind.ReliableGameplay, now, [1]);
        Assert.True(TargetedForwardEnvelopeValidator.IsValid(valid, "gateway-b", now, options));
        Assert.False(TargetedForwardEnvelopeValidator.IsValid(valid, "gateway-c", now, options));
        Assert.False(TargetedForwardEnvelopeValidator.IsValid(valid with { Payload = new byte[5] }, "gateway-b", now, options));
        Assert.False(TargetedForwardEnvelopeValidator.IsValid(valid with { CreatedUtc = now.AddSeconds(-10) }, "gateway-b", now, options));
        Assert.False(TargetedForwardEnvelopeValidator.IsValid(valid with { SessionId = " bad " }, "gateway-b", now, options));
        Assert.False(TargetedForwardEnvelopeValidator.IsValid(valid with { TargetOwnershipFencingToken = 0 }, "gateway-b", now, options));
        Assert.False(TargetedForwardEnvelopeValidator.IsValid(valid with { SourceZoneId = -1 }, "gateway-b", now, options));
    }

    [Fact]
    public void RouteValidatorRequiresCurrentOwnerFenceZoneAndTransferBeforeAck()
    {
        DateTime now = DateTime.UtcNow;
        TargetedForwardEnvelope envelope = Envelope(
            "route", "gateway-b", 4, TargetedForwardKind.ReliableGameplay, now, [1]);
        var ownership = new SessionOwnershipLookup(
            SessionOwnershipStatus.OwnedBySelf,
            new SessionOwnership("session-1", "gateway-b", 2, now.AddMinutes(1), 11));
        var current = new TargetedForwardLocalState(11, 2, 4, ClientCanSend: true);

        Assert.Equal(TargetedForwardDisposition.Accept,
            TargetedForwardRouteValidator.Evaluate(envelope, ownership, current));
        Assert.Equal(TargetedForwardDisposition.Retry,
            TargetedForwardRouteValidator.Evaluate(envelope, ownership, localState: null));
        Assert.Equal(TargetedForwardDisposition.Retry,
            TargetedForwardRouteValidator.Evaluate(envelope, ownership, current with { ClientCanSend = false }));
        Assert.Equal(TargetedForwardDisposition.Reject,
            TargetedForwardRouteValidator.Evaluate(envelope, ownership, current with { OwnershipFencingToken = 12 }));
        Assert.Equal(TargetedForwardDisposition.Reject,
            TargetedForwardRouteValidator.Evaluate(envelope, ownership, current with { CurrentZoneId = 3 }));
        Assert.Equal(TargetedForwardDisposition.Reject,
            TargetedForwardRouteValidator.Evaluate(envelope, ownership, current with { CurrentTransferSequence = 3 }));
        Assert.Equal(TargetedForwardDisposition.Reject,
            TargetedForwardRouteValidator.Evaluate(
                envelope,
                ownership with { Status = SessionOwnershipStatus.OwnedByOther },
                current));
    }

    [Fact]
    public void RedisPublishDrainAndAckDoNotRedeliver()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer producerConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        using ConnectionMultiplexer consumerConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var publisher = new RedisTargetedForwardPublisher(producerConnection, prefix);
        var consumer = new RedisTargetedForwardConsumer(consumerConnection, prefix, "gateway-b", "consumer-b");
        publisher.Publish(Envelope("message-1", "gateway-b", 1, TargetedForwardKind.ReliableGameplay, now, [1, 2]), now);
        var received = new List<TargetedForwardEnvelope>();

        Assert.Equal(1, consumer.Drain(8, now, value => { received.Add(value); return TargetedForwardDisposition.Accept; }));
        Assert.Single(received);
        Assert.Equal(0, consumer.Drain(8, now, _ => throw new InvalidOperationException("acked message redelivered")));
    }

    [Fact]
    public void RedisRetryRemainsPendingAndAnotherConsumerReclaimsIt()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var options = new TargetedForwardingOptions(PendingIdle: TimeSpan.FromMilliseconds(20));
        var publisher = new RedisTargetedForwardPublisher(firstConnection, prefix, options);
        var first = new RedisTargetedForwardConsumer(firstConnection, prefix, "gateway-b", "consumer-1", options);
        var second = new RedisTargetedForwardConsumer(secondConnection, prefix, "gateway-b", "consumer-2", options);
        publisher.Publish(Envelope("retry", "gateway-b", 1, TargetedForwardKind.ReliableGameplay, now, [1]), now);

        Assert.Equal(1, first.Drain(8, now, _ => TargetedForwardDisposition.Retry));
        Assert.True(SpinWait.SpinUntil(() =>
            second.Drain(8, DateTime.UtcNow, _ => TargetedForwardDisposition.Accept) == 1,
            TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void ReliableRetryImmediatelyBlocksLaterReliableForTheSameConsumer()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var publisher = new RedisTargetedForwardPublisher(connection, prefix);
        var consumer = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "consumer");
        publisher.Publish(Envelope("reliable-1", "gateway-b", 4, TargetedForwardKind.ReliableGameplay, now, [1]), now);
        Assert.Equal(1, consumer.Drain(8, now, _ => TargetedForwardDisposition.Retry));
        publisher.Publish(Envelope("reliable-2", "gateway-b", 4, TargetedForwardKind.ReliableGameplay, now, [2]), now);

        Assert.Equal(1, consumer.Drain(8, now, value =>
        {
            Assert.Equal(1, value.Payload[0]);
            return TargetedForwardDisposition.Retry;
        }));
        var delivered = new List<byte>();
        Assert.Equal(2, consumer.Drain(8, now, value =>
        {
            delivered.Add(value.Payload[0]);
            return TargetedForwardDisposition.Accept;
        }));
        Assert.Equal([1, 2], delivered);
    }

    [Fact]
    public void ReliablePendingOwnedByAnotherConsumerBlocksFreshUntilClaimable()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var slowReclaim = new TargetedForwardingOptions(PendingIdle: TimeSpan.FromSeconds(2));
        var publisher = new RedisTargetedForwardPublisher(connection, prefix, slowReclaim);
        _ = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "setup", slowReclaim);
        var second = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "second", slowReclaim);
        publisher.Publish(Envelope("reliable-1", "gateway-b", 4, TargetedForwardKind.ReliableGameplay, now, [1]), now);
        // XREADGROUP直後にprocessが落ち、旧barrier方式なら印が一切残らない窓を再現する。
        Assert.Single(connection.GetDatabase().StreamReadGroup(
            publisher.StreamKey("gateway-b", TargetedForwardKind.ReliableGameplay),
            "target:gateway-b:reliable", "crashed-consumer", ">", 1));
        publisher.Publish(Envelope("reliable-2", "gateway-b", 4, TargetedForwardKind.ReliableGameplay, now, [2]), now);

        Assert.Equal(0, second.Drain(8, now, _ => throw new InvalidOperationException("fresh overtook pending")));

        var immediateReclaim = slowReclaim with { PendingIdle = TimeSpan.Zero };
        var afterIdle = new RedisTargetedForwardConsumer(
            connection, prefix, "gateway-b", "after-idle", immediateReclaim);
        var delivered = new List<byte>();
        Assert.Equal(2, afterIdle.Drain(8, now, value =>
        {
            delivered.Add(value.Payload[0]);
            return TargetedForwardDisposition.Accept;
        }));
        Assert.Equal([1, 2], delivered);
    }

    [Fact]
    public void MovementPreflightRejectsWrongRouteBeforeLatestSelection()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var publisher = new RedisTargetedForwardPublisher(connection, prefix);
        var consumer = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "consumer");
        TargetedForwardEnvelope valid = Envelope(
            "valid-route", "gateway-b", 4, TargetedForwardKind.MovementLatest, now, [1]);
        publisher.Publish(valid, now);
        publisher.Publish(valid with
        {
            MessageId = "wrong-zone-newer",
            SourceZoneId = 3,
            TransferSequence = 99,
            Payload = [2],
        }, now);
        publisher.Publish(valid with
        {
            MessageId = "wrong-transfer-newer",
            TransferSequence = 98,
            Payload = [3],
        }, now);
        var ownership = new SessionOwnershipLookup(
            SessionOwnershipStatus.OwnedBySelf,
            new SessionOwnership("session-1", "gateway-b", 2, now.AddMinutes(1), 11));
        var local = new TargetedForwardLocalState(11, 2, 4, ClientCanSend: true);
        var delivered = new List<byte>();

        Assert.Equal(3, consumer.Drain(
            8,
            now,
            envelope => TargetedForwardRouteValidator.Evaluate(envelope, ownership, local),
            envelope =>
            {
                delivered.Add(envelope.Payload[0]);
                return TargetedForwardDisposition.Accept;
            }));
        Assert.Equal([1], delivered);
    }

    [Fact]
    public void MovementPreflightRetryDoesNotSuppressAnOlderDeliverableSnapshot()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var options = new TargetedForwardingOptions(PendingIdle: TimeSpan.Zero);
        var publisher = new RedisTargetedForwardPublisher(connection, prefix, options);
        var consumer = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "consumer", options);
        publisher.Publish(Envelope(
            "older-ready", "gateway-b", 4, TargetedForwardKind.MovementLatest, now, [1]), now);
        publisher.Publish(Envelope(
            "newer-retry", "gateway-b", 4, TargetedForwardKind.MovementLatest, now, [2]), now);
        var delivered = new List<byte>();

        Assert.Equal(2, consumer.Drain(
            8,
            now,
            envelope => envelope.Payload[0] == 2
                ? TargetedForwardDisposition.Retry
                : TargetedForwardDisposition.Accept,
            envelope =>
            {
                delivered.Add(envelope.Payload[0]);
                return TargetedForwardDisposition.Accept;
            }));
        Assert.Equal([1], delivered);

        Assert.Equal(1, consumer.Drain(8, now, _ => TargetedForwardDisposition.Accept, envelope =>
        {
            delivered.Add(envelope.Payload[0]);
            return TargetedForwardDisposition.Accept;
        }));
        Assert.Equal([1, 2], delivered);
    }

    [Fact]
    public void RedisMessageIdDedupeAndTargetPrefixIsolationAreEnforced()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer firstConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        using ConnectionMultiplexer secondConnection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var publisher = new RedisTargetedForwardPublisher(firstConnection, prefix);
        var intended = new RedisTargetedForwardConsumer(secondConnection, prefix, "gateway-b", "intended");
        var wrongTarget = new RedisTargetedForwardConsumer(secondConnection, prefix, "gateway-c", "wrong-target");
        var wrongPrefix = new RedisTargetedForwardConsumer(secondConnection, prefix + "-other", "gateway-b", "wrong-prefix");
        TargetedForwardEnvelope duplicate = Envelope("same-id", "gateway-b", 1, TargetedForwardKind.ReliableGameplay, now, [1]);
        publisher.Publish(duplicate, now);
        publisher.Publish(duplicate, now);
        int deliveries = 0;

        Assert.Equal(2, intended.Drain(8, now, _ => { deliveries++; return TargetedForwardDisposition.Accept; }));
        Assert.Equal(1, deliveries);
        Assert.Equal(0, wrongTarget.Drain(8, now, _ => throw new InvalidOperationException()));
        Assert.Equal(0, wrongPrefix.Drain(8, now, _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void RedisExpiredEntriesAreAckedWithoutCallingSink()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var options = new TargetedForwardingOptions(MaxAge: TimeSpan.FromSeconds(1));
        var publisher = new RedisTargetedForwardPublisher(connection, prefix, options);
        var consumer = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "consumer", options);
        publisher.Publish(Envelope("expired", "gateway-b", 1, TargetedForwardKind.ReliableGameplay, now, [1]), now);

        Assert.Equal(1, consumer.Drain(8, now.AddSeconds(2), _ => throw new InvalidOperationException("expired delivered")));
        Assert.Equal(0, consumer.Drain(8, now.AddSeconds(2), _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void RedisMovementUsesStreamOrderWithinATransferAndPersistsLatestAcrossRestart()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var options = new TargetedForwardingOptions(PendingIdle: TimeSpan.FromSeconds(2));
        var publisher = new RedisTargetedForwardPublisher(connection, prefix, options);
        var consumer = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "consumer", options);
        publisher.Publish(Envelope("movement-1", "gateway-b", 4, TargetedForwardKind.MovementLatest, now, [1]), now);
        publisher.Publish(Envelope("movement-2", "gateway-b", 4, TargetedForwardKind.MovementLatest, now, [2]), now);
        publisher.Publish(Envelope("movement-old-transfer", "gateway-b", 3, TargetedForwardKind.MovementLatest, now, [0]), now);
        publisher.Publish(Envelope("reliable-2", "gateway-b", 2, TargetedForwardKind.ReliableGameplay, now, [2]), now);
        publisher.Publish(Envelope("reliable-1", "gateway-b", 1, TargetedForwardKind.ReliableGameplay, now, [1]), now);
        var movement = new List<byte>();
        var reliable = new List<long>();

        Assert.Equal(5, consumer.Drain(8, now, value =>
        {
            if (value.Kind == TargetedForwardKind.MovementLatest) movement.Add(value.Payload[0]);
            else reliable.Add(value.TransferSequence);
            return TargetedForwardDisposition.Accept;
        }));
        Assert.Equal([2], movement);
        Assert.Equal([2L, 1L], reliable);

        publisher.Publish(Envelope("movement-pending", "gateway-b", 4, TargetedForwardKind.MovementLatest, now, [3]), now);
        Assert.Equal(1, consumer.Drain(1, now, _ => TargetedForwardDisposition.Retry));
        publisher.Publish(Envelope("movement-new", "gateway-b", 4, TargetedForwardKind.MovementLatest, now, [4]), now);
        var acceptingConsumer = new RedisTargetedForwardConsumer(
            connection, prefix, "gateway-b", "consumer-accept-new", options);
        Assert.Equal(1, acceptingConsumer.Drain(8, now, value =>
        {
            movement.Add(value.Payload[0]);
            return TargetedForwardDisposition.Accept;
        }));
        Assert.Equal([2, 4], movement);

        var immediateReclaim = options with { PendingIdle = TimeSpan.Zero };
        var restartedConsumer = new RedisTargetedForwardConsumer(
            connection, prefix, "gateway-b", "consumer-after-restart", immediateReclaim);
        Assert.Equal(1, restartedConsumer.Drain(
            8, now, _ => throw new InvalidOperationException("older pending movement redelivered")));
    }

    [Fact]
    public void MovementRejectDoesNotAdvanceWatermarkAndNewFenceCanRestartTransferSequence()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var publisher = new RedisTargetedForwardPublisher(connection, prefix);
        var consumer = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "consumer");

        publisher.Publish(Envelope(
            "old-rejected", "gateway-b", 99, TargetedForwardKind.MovementLatest, now, [1]), now);
        Assert.Equal(1, consumer.Drain(8, now, _ => TargetedForwardDisposition.Reject));
        publisher.Publish(Envelope(
            "same-fence-lower", "gateway-b", 1, TargetedForwardKind.MovementLatest, now, [2]), now);
        var delivered = new List<byte>();
        Assert.Equal(1, consumer.Drain(8, now, value =>
        {
            delivered.Add(value.Payload[0]);
            return TargetedForwardDisposition.Accept;
        }));

        publisher.Publish(Envelope(
            "old-fence-high", "gateway-b", 100, TargetedForwardKind.MovementLatest, now, [3]), now);
        Assert.Equal(1, consumer.Drain(8, now, _ => TargetedForwardDisposition.Accept));
        TargetedForwardEnvelope newFence = Envelope(
            "new-fence-low", "gateway-b", 0, TargetedForwardKind.MovementLatest, now, [4]) with
        {
            TargetOwnershipFencingToken = 12,
        };
        publisher.Publish(newFence, now);
        var restarted = new RedisTargetedForwardConsumer(
            connection, prefix, "gateway-b", "consumer-new-owner");
        Assert.Equal(1, restarted.Drain(8, now, value =>
        {
            delivered.Add(value.Payload[0]);
            return TargetedForwardDisposition.Accept;
        }));
        Assert.Equal([2, 4], delivered);
    }

    [Fact]
    public void InvalidHigherMovementDoesNotSuppressAValidSnapshotInTheSameBatch()
    {
        if (!DockerAvailability.IsAvailable) return;
        using ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(_redis.ConnectionString);
        string prefix = Prefix();
        DateTime now = DateTime.UtcNow;
        var publisher = new RedisTargetedForwardPublisher(connection, prefix);
        var consumer = new RedisTargetedForwardConsumer(connection, prefix, "gateway-b", "consumer");
        publisher.Publish(Envelope(
            "valid", "gateway-b", 1, TargetedForwardKind.MovementLatest, now, [1]), now);
        TargetedForwardEnvelope invalid = Envelope(
            "invalid", "gateway-b", 99, TargetedForwardKind.MovementLatest, now, [9]) with
        {
            TargetOwnershipFencingToken = 0,
        };
        connection.GetDatabase().StreamAdd(
            publisher.StreamKey("gateway-b", TargetedForwardKind.MovementLatest),
            [new NameValueEntry("data", JsonSerializer.SerializeToUtf8Bytes(invalid))]);
        var delivered = new List<byte>();

        Assert.Equal(2, consumer.Drain(8, now, value =>
        {
            delivered.Add(value.Payload[0]);
            return TargetedForwardDisposition.Accept;
        }));
        Assert.Equal([1], delivered);
    }

    private static TargetedForwardEnvelope Envelope(string messageId, string target, long sequence,
        TargetedForwardKind kind, DateTime createdUtc, byte[] payload)
        => new(messageId, "gateway-a", target, "session-1", 11, 2, sequence, kind, payload, createdUtc);

    private static string Prefix() => "redis-targeted-forward-it-" + Guid.NewGuid().ToString("N");
}
