using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class FriendProgressServicePostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private FriendProgressService _service = null!;
    private const string Alice = "friend-alice";
    private const string Bob = "friend-bob";
    private const string Charlie = "friend-charlie";

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await SqlAsync(c, ProgressCanonicalSchema.V6.FullSql);
        await SqlAsync(c, $"""
            INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,6,'{ProgressCanonicalSchema.V6ExpectedFingerprint}',16);
            INSERT INTO trade_proof.service_state(id,generation) VALUES(1,0);
            UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('a',64) WHERE id=1;
            INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'00000000-0000-0000-0000-000000000101','Completed',repeat('a',64),repeat('a',64),repeat('a',64));
            """);
        _database = new ProgressDatabase(_postgres.GetConnectionString(), ProgressRuntimeMode.Canonical);
        _service = new FriendProgressService(_database, new UserCommandDispatcher());
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task OperationsEnforceRolesRevisionsAndDurableIdempotency()
    {
        await ResetAsync();
        Actor alice = await AddActorAsync(Alice);
        Actor bob = await AddActorAsync(Bob);
        Actor charlie = await AddActorAsync(Charlie);

        Assert.Equal("InvalidInput", (await _service.ExecuteAsync(Command(alice, "Request", Alice), default)).Outcome);
        FriendCommandRequest first = Command(alice, "Request", Bob);
        FriendResponse pending = await _service.ExecuteAsync(first, default);
        Assert.Equal("Changed", pending.Outcome);
        Assert.Equal(1, pending.Pair!.Revision);
        Assert.Equal("Changed", (await _service.ExecuteAsync(first, default)).Outcome);
        FriendCommandRequest conflict = Clone(first); conflict.TargetUserId = Charlie;
        Assert.Equal("IdempotencyConflict", (await _service.ExecuteAsync(conflict, default)).Outcome);
        Assert.Equal("InvalidState", (await _service.ExecuteAsync(Command(alice, "Request", Bob), default)).Outcome);
        Assert.Equal("NotRequester", (await _service.ExecuteAsync(Command(bob, "Cancel", Alice, 1), default)).Outcome);
        Assert.Equal("NotRecipient", (await _service.ExecuteAsync(Command(alice, "Reject", Bob, 1), default)).Outcome);
        Assert.Equal("InvalidState", (await _service.ExecuteAsync(Command(charlie, "Accept", Alice, 1), default)).Outcome);
        FriendResponse rejected = await _service.ExecuteAsync(Command(bob, "Reject", Alice, 1), default);
        Assert.Equal("Changed", rejected.Outcome);
        Assert.Equal(2, rejected.Pair!.Revision);

        FriendResponse resent = await _service.ExecuteAsync(Command(alice, "Request", Bob), default);
        Assert.Equal("Changed", resent.Outcome);
        Assert.Equal(3, resent.Pair!.Revision);
        Assert.Equal("RevisionMismatch", (await _service.ExecuteAsync(Command(alice, "Cancel", Bob, 1), default)).Outcome);
        Assert.Equal("Changed", (await _service.ExecuteAsync(Command(alice, "Cancel", Bob, 3), default)).Outcome);
        FriendResponse reused = await _service.ExecuteAsync(Command(alice, "Request", Bob), default);
        Assert.Equal("Changed", reused.Outcome);
        Assert.True(reused.Pair!.Revision > 4);

        FriendSnapshot incoming = (await _service.ReadAsync(Read(bob), default)).Snapshot!;
        Assert.Equal(Alice, Assert.Single(incoming.Incoming).OtherUserId);
        Assert.Empty(incoming.Friends);
        FriendResponse accepted = await _service.ExecuteAsync(Command(bob, "Accept", Alice, reused.Pair.Revision), default);
        Assert.Equal("Changed", accepted.Outcome);
        Assert.Equal(Bob, Assert.Single((await _service.ReadAsync(Read(alice), default)).Snapshot!.Friends).OtherUserId);
        Assert.Equal(Alice, Assert.Single((await _service.ReadAsync(Read(bob), default)).Snapshot!.Friends).OtherUserId);
    }

    [Fact]
    public async Task DirectionalPendingLimitsAndConcurrentAcceptCannotExceedFriendLimit()
    {
        await ResetAsync();
        Actor actor = await AddActorAsync("limit-actor");
        await AddRootsAsync(Enumerable.Range(0, 101).Select(i => "outgoing-" + i));
        await InsertPairsAsync(Enumerable.Range(0, 100).Select(i => (actor.UserId, "outgoing-" + i, "Pending", actor.UserId, 1L)));
        Assert.Equal("LimitExceeded", (await _service.ExecuteAsync(Command(actor, "Request", "outgoing-100"), default)).Outcome);

        await ResetAsync();
        Actor incomingActor = await AddActorAsync("incoming-actor");
        await AddRootsAsync(Enumerable.Range(0, 100).Select(i => "incoming-" + i));
        await InsertPairsAsync(Enumerable.Range(0, 100).Select(i => ("incoming-" + i, incomingActor.UserId, "Pending", "incoming-" + i, 1L)));
        Actor sender = await AddActorAsync("incoming-100");
        Assert.Equal("LimitExceeded", (await _service.ExecuteAsync(Command(sender, "Request", incomingActor.UserId), default)).Outcome);

        await ResetAsync();
        Actor cap = await AddActorAsync("cap-actor");
        await AddRootsAsync(Enumerable.Range(0, 101).Select(i => "cap-target-" + i));
        await InsertPairsAsync(Enumerable.Range(0, 99).Select(i => (cap.UserId, "cap-target-" + i, "Friends", cap.UserId, 1L)));
        await InsertPairsAsync(new[]
        {
            (cap.UserId, "cap-target-99", "Pending", "cap-target-99", 1L),
            (cap.UserId, "cap-target-100", "Pending", "cap-target-100", 1L)
        });
        Task<FriendResponse>[] accepts =
        [
            _service.ExecuteAsync(Command(cap, "Accept", "cap-target-99", 1), default),
            _service.ExecuteAsync(Command(cap, "Accept", "cap-target-100", 1), default)
        ];
        FriendResponse[] outcomes = await Task.WhenAll(accepts);
        Assert.Equal(1, outcomes.Count(x => x.Outcome == "Changed"));
        Assert.Equal(1, outcomes.Count(x => x.Outcome == "LimitExceeded"));
        FriendSnapshot snapshot = (await _service.ReadAsync(Read(cap), default)).Snapshot!;
        Assert.Equal(100, snapshot.Friends.Length);
    }

    [Fact]
    public async Task MutualConcurrentRequestsLeaveExactlyOnePendingPair()
    {
        await ResetAsync();
        Actor alice = await AddActorAsync("mutual-alice");
        Actor bob = await AddActorAsync("mutual-bob");
        FriendResponse[] responses = await Task.WhenAll(
            _service.ExecuteAsync(Command(alice, "Request", bob.UserId), default),
            _service.ExecuteAsync(Command(bob, "Request", alice.UserId), default));
        Assert.Equal(1, responses.Count(response => response.Outcome == "Changed"));
        Assert.Equal(1, responses.Count(response => response.Outcome == "InvalidState"));
        FriendSnapshot aliceSnapshot = (await _service.ReadAsync(Read(alice), default)).Snapshot!;
        FriendSnapshot bobSnapshot = (await _service.ReadAsync(Read(bob), default)).Snapshot!;
        Assert.Equal(1, aliceSnapshot.Incoming.Length + aliceSnapshot.Outgoing.Length);
        Assert.Equal(1, bobSnapshot.Incoming.Length + bobSnapshot.Outgoing.Length);
    }

    private async Task ResetAsync()
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await SqlAsync(c, "TRUNCATE TABLE trade_proof.player_root CASCADE;");
    }

    private async Task<Actor> AddActorAsync(string user)
    {
        Actor actor = Actor.Create(user);
        await AddRootsAsync([user]);
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        await SqlAsync(c, "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES(@u,@s,1,@a); INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES(@u,1,@a,1,@c,@g,1);", ("u", user), ("s", "auth-v3:" + actor.Auth), ("a", Guid.Parse(actor.Auth)), ("c", Guid.Parse(actor.Claim)), ("g", actor.Gateway));
        return actor;
    }

    private async Task AddRootsAsync(IEnumerable<string> users)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        foreach (string user in users) await SqlAsync(c, "INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES(@u,1);", ("u", user));
    }

    private async Task InsertPairsAsync(IEnumerable<(string First, string Second, string State, string Requester, long Revision)> values)
    {
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString());
        await c.OpenAsync();
        foreach ((string first, string second, string state, string requester, long revision) in values)
        {
            (string low, string high) = CompareUtf8(first, second) < 0 ? (first, second) : (second, first);
            await SqlAsync(c, "INSERT INTO trade_proof.friend_pair(user_low,user_high,state,requester_user_id,revision) VALUES(@l,@h,@s,@r,@v); INSERT INTO trade_proof.friend_user_state(user_id,revision) VALUES(@l,@v) ON CONFLICT(user_id) DO UPDATE SET revision=GREATEST(trade_proof.friend_user_state.revision,excluded.revision); INSERT INTO trade_proof.friend_user_state(user_id,revision) VALUES(@h,@v) ON CONFLICT(user_id) DO UPDATE SET revision=GREATEST(trade_proof.friend_user_state.revision,excluded.revision);", ("l", low), ("h", high), ("s", state), ("r", requester), ("v", revision));
        }
    }

    private static FriendCommandRequest Command(Actor actor, string operation, string target, long revision = 0) => new() { UserId = actor.UserId, SessionEpoch = 1, AuthSessionId = actor.Auth, ConsumerEpoch = 1, ConsumerClaimId = actor.Claim, GatewayInstanceId = actor.Gateway, RoutingOwnerFencingToken = 1, OperationId = Guid.NewGuid().ToString("D"), Operation = operation, TargetUserId = target, ExpectedPairRevision = revision };
    private static FriendReadRequest Read(Actor actor) => new() { UserId = actor.UserId, SessionEpoch = 1, AuthSessionId = actor.Auth, ConsumerEpoch = 1, ConsumerClaimId = actor.Claim, GatewayInstanceId = actor.Gateway, RoutingOwnerFencingToken = 1 };
    private static FriendCommandRequest Clone(FriendCommandRequest r) => new() { UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, OperationId = r.OperationId, Operation = r.Operation, TargetUserId = r.TargetUserId, ExpectedPairRevision = r.ExpectedPairRevision };
    private static int CompareUtf8(string a, string b) => System.Text.Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(System.Text.Encoding.UTF8.GetBytes(b));
    private static async Task SqlAsync(NpgsqlConnection c, string sql, params (string, object?)[] values) { await using var command = new NpgsqlCommand(sql, c); foreach ((string name, object? value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value); await command.ExecuteNonQueryAsync(); }
    private sealed record Actor(string UserId, string Auth, string Claim, string Gateway) { internal static Actor Create(string user) { byte[] bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(user)); return new(user, new Guid(bytes[..16]).ToString("D"), new Guid(bytes[16..]).ToString("D"), "gateway-" + user); } }
}
