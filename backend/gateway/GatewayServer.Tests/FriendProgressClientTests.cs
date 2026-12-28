using System.Net;
using System.Text;
using System.Text.Json;
using GatewayServer;
using Seamless.Progression;

namespace GatewayServer.Tests;

public sealed class FriendProgressClientTests
{
    private const string Auth = "00000000-0000-0000-0000-000000000041";
    private const string Claim = "00000000-0000-0000-0000-000000000042";
    private const string Operation = "00000000-0000-0000-0000-000000000043";

    [Fact]
    public async Task CommandUsesCanonicalIdentityAndDoesNotAcceptSpoofedPayload()
    {
        FriendCommandRequest request = Command();
        using var handler = new DelegateHandler(async message =>
        {
            Assert.Equal("/api/friends/command", message.RequestUri!.AbsolutePath);
            Assert.Equal("secret", message.Headers.GetValues("X-Progress-Secret").Single());
            FriendCommandRequest body = JsonSerializer.Deserialize<FriendCommandRequest>(await message.Content!.ReadAsStringAsync())!;
            Assert.Equal("alice", body.UserId); Assert.Equal(Operation, body.OperationId); Assert.Equal("bob", body.TargetUserId);
            return Json(new FriendResponse { Outcome = "Changed", Recorded = true, OperationId = Operation, Pair = Pair("alice", "bob", "Pending", "alice", 1) });
        });
        using var client = new FriendProgressClient(new Uri("https://progress.example/"), "secret", handler);
        FriendResponse response = await client.CommandAsync(request, default);
        Assert.Equal("Changed", response.Outcome); Assert.True(response.Recorded);

        FriendCommandRequest invalid = Command(); invalid.UserId = "spoofed"; invalid.ExpectedPairRevision = 4;
        Assert.Equal("InvalidInput", (await client.CommandAsync(invalid, default)).Outcome);
    }

    [Fact]
    public async Task ReadReturnsFullThreeBucketSnapshotAndPreservesConsumerSuperseded()
    {
        using var handler = new DelegateHandler(message =>
        {
            Assert.Equal("/api/friends/read", message.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(new FriendResponse
            {
                Outcome = "Ok", Snapshot = new FriendSnapshot { Revision = 7,
                    Friends = [Pair("alice", "bob", "Friends", "alice", 4)],
                    Incoming = [Pair("alice", "carol", "Pending", "carol", 5)],
                    Outgoing = [Pair("alice", "dave", "Pending", "alice", 6)] },
            }));
        });
        using var client = new FriendProgressClient(new Uri("https://progress.example/"), "secret", handler);
        FriendResponse response = await client.OwnSnapshotAsync(Read(), default);
        Assert.True(FriendProgressClient.ValidOwnSnapshot(response, Read()));
        Assert.Equal(3, response.Snapshot!.Friends.Length + response.Snapshot.Incoming.Length + response.Snapshot.Outgoing.Length);

        using var supersededHandler = new DelegateHandler(_ => Task.FromResult(Json(new FriendResponse { Outcome = "ConsumerSuperseded" })));
        using var superseded = new FriendProgressClient(new Uri("https://progress.example/"), "secret", supersededHandler);
        Assert.Equal("ConsumerSuperseded", (await superseded.OwnSnapshotAsync(Read(), default)).Outcome);
    }

    [Fact]
    public async Task ChunkedOversizedResponseFailsBeforeUnboundedAllocation()
    {
        using var handler = new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new RepeatingStream(1024 * 1024 + 1)),
        }));
        using var client = new FriendProgressClient(new Uri("https://progress.example/"), "secret", handler);
        Assert.Equal("Unavailable", (await client.OwnSnapshotAsync(Read(), default)).Outcome);
    }

    [Fact]
    public async Task UnicodeMaximumThreeBucketSnapshotFitsTheBoundedOneMiBResponse()
    {
        string owner = new('界', 128);
        FriendReadRequest read = new()
        {
            ProtocolVersion = 1,
            UserId = owner,
            SessionEpoch = 1,
            AuthSessionId = Auth,
            ConsumerEpoch = 1,
            ConsumerClaimId = Claim,
            GatewayInstanceId = "gateway",
            RoutingOwnerFencingToken = 1,
        };
        string Other(string prefix, int index) => prefix + index.ToString("D3") + new string('界', 124);
        FriendSnapshot snapshot = new()
        {
            Revision = 11,
            Friends = Enumerable.Range(0, 100).Select(index => Pair(owner, Other("f", index), "Friends", owner, index + 1)).ToArray(),
            Incoming = Enumerable.Range(0, 100).Select(index => Pair(owner, Other("i", index), "Pending", Other("i", index), index + 101)).ToArray(),
            Outgoing = Enumerable.Range(0, 100).Select(index => Pair(owner, Other("o", index), "Pending", owner, index + 201)).ToArray(),
        };
        FriendResponse reply = new() { Outcome = "Ok", Snapshot = snapshot };
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(reply);
        Assert.InRange(payload.Length, 512 * 1024 + 1, 1024 * 1024);
        using var handler = new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }));
        using var client = new FriendProgressClient(new Uri("https://progress.example/"), "secret", handler);
        FriendResponse response = await client.OwnSnapshotAsync(read, default);
        Assert.True(FriendProgressClient.ValidOwnSnapshot(response, read));
        Assert.Equal(300, response.Snapshot!.Friends.Length + response.Snapshot.Incoming.Length + response.Snapshot.Outgoing.Length);
    }

    [Fact]
    public async Task OverLimitAndOwnerRequestedIncomingSnapshotsAreUnavailableBeforeProjection()
    {
        FriendSnapshot tooMany = new()
        {
            Friends = Enumerable.Range(0, 101).Select(index => Pair("alice", "friend" + index, "Friends", "alice", index + 1)).ToArray(),
        };
        FriendSnapshot ownerRequestedIncoming = new()
        {
            Incoming = [Pair("alice", "bob", "Pending", "alice", 1)],
        };
        Assert.False(FriendProgressClient.ValidSnapshot(tooMany, "alice"));
        Assert.False(FriendProgressClient.ValidSnapshot(ownerRequestedIncoming, "alice"));

        using var handler = new DelegateHandler(_ => Task.FromResult(Json(new FriendResponse { Outcome = "Ok", Snapshot = ownerRequestedIncoming })));
        using var client = new FriendProgressClient(new Uri("https://progress.example/"), "secret", handler);
        Assert.Equal("Unavailable", (await client.OwnSnapshotAsync(Read(), default)).Outcome);
    }

    [Fact]
    public void PacketWireCarriesOnlyOperationFieldsAndMaintainsLongRevision()
    {
        var request = new FriendRequestPacket { ProtocolVersion = 1, OperationId = Operation, Operation = "Remove", TargetUserId = "bob", ExpectedPairRevision = 9_007_199_254_740_993 };
        Assert.Equal(9_007_199_254_740_993, request.ExpectedPairRevision);
        var entry = new FriendSnapshotEntryPacket { ProtocolVersion = 1, BatchSequence = 2, Revision = 3, Bucket = 2, EntryIndex = 0, UserId = "bob", State = "Pending", RequesterUserId = "alice", PairRevision = 4 };
        Assert.Equal(2, entry.Bucket); Assert.Equal("bob", entry.UserId);
    }

    private static FriendCommandRequest Command() => new()
    {
        ProtocolVersion = 1, UserId = "alice", SessionEpoch = 1, AuthSessionId = Auth, ConsumerEpoch = 1, ConsumerClaimId = Claim,
        GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 1, OperationId = Operation, Operation = "Request", TargetUserId = "bob", ExpectedPairRevision = 0,
    };
    private static FriendReadRequest Read() => new()
    {
        ProtocolVersion = 1, UserId = "alice", SessionEpoch = 1, AuthSessionId = Auth, ConsumerEpoch = 1, ConsumerClaimId = Claim,
        GatewayInstanceId = "gateway", RoutingOwnerFencingToken = 1,
    };
    private static FriendPairSnapshot Pair(string user, string other, string state, string requester, long revision) => new() { UserId = user, OtherUserId = other, State = state, RequesterUserId = requester, Revision = revision };
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request); }
    private sealed class RepeatingStream : Stream
    {
        private readonly int _length;
        private int _remaining;
        internal RepeatingStream(int length) { _length = length; _remaining = length; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => _length; public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) { int copied = Math.Min(count, _remaining); Array.Fill(buffer, (byte)'x', offset, copied); _remaining -= copied; return copied; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { int copied = Math.Min(buffer.Length, _remaining); buffer.Span[..copied].Fill((byte)'x'); _remaining -= copied; return ValueTask.FromResult(copied); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
