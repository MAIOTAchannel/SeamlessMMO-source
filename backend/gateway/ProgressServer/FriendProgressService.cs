using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Seamless.Progression;

namespace Seamless.Progress;

internal sealed class FriendProgressService
{
    private const int MaxFriends = 100;
    private const int MaxPending = 100;
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;

    internal FriendProgressService(ProgressDatabase database, UserCommandDispatcher dispatcher) => (_database, _dispatcher) = (database, dispatcher);

    internal async Task<FriendResponse> ExecuteAsync(FriendCommandRequest request, CancellationToken ct)
    {
        if (!ValidCommand(request)) return Fail("InvalidInput", request?.OperationId, "Invalid friend command.");
        FriendCommandRequest frozen = Freeze(request);
        FriendResponse? result = await _dispatcher.RunAsync(frozen.UserId, frozen.Operation, token => ExecuteCoreAsync(frozen, token), ct);
        return result is null ? Fail("Busy", frozen.OperationId, "The user queue is full.") : Clone(result);
    }

    internal async Task<FriendResponse> ReadAsync(FriendReadRequest request, CancellationToken ct)
    {
        if (!ValidRead(request)) return Fail("InvalidInput", null, "Invalid friend read.");
        FriendReadRequest frozen = Freeze(request);
        FriendResponse? result = await _dispatcher.RunAsync(frozen.UserId, "FriendOwnSnapshot", token => ReadCoreAsync(frozen, token), ct);
        return result is null ? Fail("Busy", null, "The user queue is full.") : Clone(result);
    }

    private async Task<FriendResponse> ExecuteCoreAsync(FriendCommandRequest r, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            await LockUsersAsync(c, t, [r.UserId, r.TargetUserId], ct);
            if (!await IsCurrentConsumerAsync(c, t, r, ct)) { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded", r.OperationId, "The consumer owner is newer."); }
            string hash = Hash(r);
            Stored? stored = await LoadStoredAsync(c, t, r, ct);
            if (stored is not null)
            {
                if (stored.Hash != hash || stored.Operation != r.Operation) { await t.RollbackAsync(ct); return Fail("IdempotencyConflict", r.OperationId, "Operation id has different input."); }
                FriendResponse? replay = Deserialize(stored, r);
                if (replay is null) { _database.MarkSchemaInvalid(); await t.RollbackAsync(ct); return Fail("Unavailable", r.OperationId, "Stored friend result is invalid."); }
                await t.CommitAsync(ct);
                return replay;
            }
            if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable", r.OperationId, "Progress runtime is unavailable."); }
            if (await ScalarAsync(c, t, "SELECT 1 FROM trade_proof.player_root WHERE user_id=@u;", ct, ("u", r.TargetUserId)) is null)
                return await RecordAsync(c, t, r, hash, Fail("InvalidTarget", r.OperationId, "Target does not exist."), ct);
            (string low, string high) = Ordered(r.UserId, r.TargetUserId);
            Pair? pair = await LoadPairAsync(c, t, low, high, ct);
            FriendResponse response = r.Operation switch
            {
                "Request" => await RequestAsync(c, t, r, pair, ct),
                "Accept" => await AcceptAsync(c, t, r, pair, ct),
                "Reject" => await RejectAsync(c, t, r, pair, ct),
                "Cancel" => await CancelAsync(c, t, r, pair, ct),
                _ => await RemoveAsync(c, t, r, pair, ct)
            };
            return await RecordAsync(c, t, r, hash, response, ct);
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.FriendCommand); return Fail("Unavailable", r.OperationId, "Friend database is unavailable."); }
        catch (OverflowException) { return Fail("LimitExceeded", r.OperationId, "Friend revision limit reached."); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.FriendCommand); return Fail("Unavailable", r.OperationId, "Friend schema is invalid."); }
        catch (ObjectDisposedException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.FriendCommand); return Fail("Unavailable", r.OperationId, "Friend schema is invalid."); }
    }

    private async Task<FriendResponse> ReadCoreAsync(FriendReadRequest r, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c, t, ct)) return Fail("Unavailable", null, "Progress runtime is unavailable.");
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, r.UserId, ct);
            if (!await IsCurrentConsumerAsync(c, t, r, ct)) { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded", null, "The consumer owner is newer."); }
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable", null, "Progress runtime is unavailable."); }
            FriendSnapshot snapshot = await SnapshotAsync(c, t, r.UserId, ct);
            await t.CommitAsync(ct);
            return new FriendResponse { Outcome = "Ok", Snapshot = snapshot };
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return Fail("Unavailable", null, "Friend database is unavailable."); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return Fail("Unavailable", null, "Friend schema is invalid."); }
    }

    private static async Task<FriendResponse> RequestAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, Pair? pair, CancellationToken ct)
    {
        if (pair is not null) return Fail("InvalidState", r.OperationId, "Friend pair already exists.");
        if (!await HasPendingCapacityAsync(c, t, r.UserId, true, ct) || !await HasPendingCapacityAsync(c, t, r.TargetUserId, false, ct)) return Fail("LimitExceeded", r.OperationId, "Pending request limit reached.");
        long revision = await NextPairRevisionAsync(c, t, r.UserId, r.TargetUserId, ct);
        (string low, string high) = Ordered(r.UserId, r.TargetUserId);
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.friend_pair(user_low,user_high,state,requester_user_id,revision) VALUES(@l,@h,'Pending',@r,@v);", ct, ("l", low), ("h", high), ("r", r.UserId), ("v", revision));
        await AdvanceUsersAsync(c, t, r.UserId, r.TargetUserId, revision, ct);
        return Changed(r, r.TargetUserId, "Pending", r.UserId, revision);
    }

    private static async Task<FriendResponse> AcceptAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, Pair? pair, CancellationToken ct)
    {
        if (pair is null || pair.State != "Pending") return Fail("InvalidState", r.OperationId, "Pending request is unavailable.");
        if (pair.Requester == r.UserId) return Fail("NotRecipient", r.OperationId, "Only the recipient may accept.");
        if (!RevisionMatches(r, pair)) return Fail("RevisionMismatch", r.OperationId, "Friend request revision is stale.");
        if (!await HasCapacityAsync(c, t, r.UserId, "Friends", MaxFriends, ct) || !await HasCapacityAsync(c, t, r.TargetUserId, "Friends", MaxFriends, ct)) return Fail("LimitExceeded", r.OperationId, "Friend limit reached.");
        long revision = checked(pair.Revision + 1);
        await ExecuteAsync(c, t, "UPDATE trade_proof.friend_pair SET state='Friends',revision=@v,updated_at=clock_timestamp() WHERE user_low=@l AND user_high=@h;", ct, ("v", revision), ("l", pair.Low), ("h", pair.High));
        await AdvanceUsersAsync(c, t, r.UserId, r.TargetUserId, revision, ct);
        return Changed(r, r.TargetUserId, "Friends", pair.Requester, revision);
    }

    private static async Task<FriendResponse> RejectAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, Pair? pair, CancellationToken ct)
    {
        if (pair is null || pair.State != "Pending") return Fail("InvalidState", r.OperationId, "Pending request is unavailable.");
        if (pair.Requester == r.UserId) return Fail("NotRecipient", r.OperationId, "Only the recipient may reject.");
        if (!RevisionMatches(r, pair)) return Fail("RevisionMismatch", r.OperationId, "Friend request revision is stale.");
        return await DeleteAsync(c, t, r, pair, ct);
    }

    private static async Task<FriendResponse> CancelAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, Pair? pair, CancellationToken ct)
    {
        if (pair is null || pair.State != "Pending") return Fail("InvalidState", r.OperationId, "Pending request is unavailable.");
        if (pair.Requester != r.UserId) return Fail("NotRequester", r.OperationId, "Only the requester may cancel.");
        if (!RevisionMatches(r, pair)) return Fail("RevisionMismatch", r.OperationId, "Friend request revision is stale.");
        return await DeleteAsync(c, t, r, pair, ct);
    }

    private static async Task<FriendResponse> RemoveAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, Pair? pair, CancellationToken ct)
    {
        if (pair is null || pair.State != "Friends") return Fail("InvalidState", r.OperationId, "Friendship is unavailable.");
        if (!RevisionMatches(r, pair)) return Fail("RevisionMismatch", r.OperationId, "Friend revision is stale.");
        return await DeleteAsync(c, t, r, pair, ct);
    }

    private static async Task<FriendResponse> DeleteAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, Pair pair, CancellationToken ct)
    {
        long revision = checked(pair.Revision + 1);
        await ExecuteAsync(c, t, "DELETE FROM trade_proof.friend_pair WHERE user_low=@l AND user_high=@h;", ct, ("l", pair.Low), ("h", pair.High));
        await AdvanceUsersAsync(c, t, r.UserId, r.TargetUserId, revision, ct);
        return Changed(r, r.TargetUserId, string.Empty, string.Empty, revision);
    }

    private static async Task AdvanceUsersAsync(NpgsqlConnection c, NpgsqlTransaction t, string first, string second, long revision, CancellationToken ct)
    {
        foreach (string user in new[] { first, second }.Distinct(StringComparer.Ordinal))
            await ExecuteAsync(c, t, "INSERT INTO trade_proof.friend_user_state(user_id,revision) VALUES(@u,@r) ON CONFLICT(user_id) DO UPDATE SET revision=GREATEST(trade_proof.friend_user_state.revision,excluded.revision),updated_at=clock_timestamp();", ct, ("u", user), ("r", revision));
    }

    private static async Task<long> NextPairRevisionAsync(NpgsqlConnection c, NpgsqlTransaction t, string first, string second, CancellationToken ct)
    {
        object? maximum = await ScalarAsync(c, t, "SELECT greatest(COALESCE((SELECT revision FROM trade_proof.friend_user_state WHERE user_id=@a),0),COALESCE((SELECT revision FROM trade_proof.friend_user_state WHERE user_id=@b),0));", ct, ("a", first), ("b", second));
        return checked(Convert.ToInt64(maximum) + 1);
    }

    private static async Task<bool> HasCapacityAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, string state, int max, CancellationToken ct) => Convert.ToInt64(await ScalarAsync(c, t, "SELECT count(*) FROM trade_proof.friend_pair WHERE state=@s AND (user_low=@u OR user_high=@u);", ct, ("s", state), ("u", user))) < max;

    private static async Task<bool> HasPendingCapacityAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, bool outgoing, CancellationToken ct) => Convert.ToInt64(await ScalarAsync(c, t, "SELECT count(*) FROM trade_proof.friend_pair WHERE state='Pending' AND (user_low=@u OR user_high=@u) AND (requester_user_id=@u)=@outgoing;", ct, ("u", user), ("outgoing", outgoing))) < MaxPending;

    private static bool RevisionMatches(FriendCommandRequest r, Pair pair) => r.ExpectedPairRevision > 0 && r.ExpectedPairRevision == pair.Revision;

    private static async Task<Pair?> LoadPairAsync(NpgsqlConnection c, NpgsqlTransaction t, string low, string high, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT user_low,user_high,state,requester_user_id,revision FROM trade_proof.friend_pair WHERE user_low=@l AND user_high=@h FOR UPDATE;", c, t);
        q.Parameters.AddWithValue("l", low); q.Parameters.AddWithValue("h", high);
        await using NpgsqlDataReader reader = await q.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Pair(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4)) : null;
    }

    private static async Task<FriendSnapshot> SnapshotAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        long revision = Convert.ToInt64(await ScalarAsync(c, t, "SELECT COALESCE((SELECT revision FROM trade_proof.friend_user_state WHERE user_id=@u),0);", ct, ("u", user)));
        var friends = new List<FriendPairSnapshot>(); var incoming = new List<FriendPairSnapshot>(); var outgoing = new List<FriendPairSnapshot>();
        await using var q = new NpgsqlCommand("SELECT user_low,user_high,state,requester_user_id,revision FROM trade_proof.friend_pair WHERE user_low=@u OR user_high=@u ORDER BY state,user_low,user_high;", c, t); q.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader reader = await q.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string low = reader.GetString(0), high = reader.GetString(1), state = reader.GetString(2), requester = reader.GetString(3); string other = low == user ? high : low;
            var pair = new FriendPairSnapshot { UserId = user, OtherUserId = other, State = state, RequesterUserId = requester, Revision = reader.GetInt64(4) };
            if (state == "Friends") friends.Add(pair); else if (requester == user) outgoing.Add(pair); else incoming.Add(pair);
        }
        return new FriendSnapshot { Revision = revision, Friends = friends.ToArray(), Incoming = incoming.ToArray(), Outgoing = outgoing.ToArray() };
    }

    private async Task<FriendResponse> RecordAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, string hash, FriendResponse response, CancellationToken ct)
    {
        response.Recorded = true;
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.friend_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES(@u,@s,@id,decode(@h,'hex'),@o,@out,CAST(@p AS jsonb));", ct, ("u", r.UserId), ("s", r.SessionEpoch), ("id", Guid.ParseExact(r.OperationId, "D")), ("h", hash), ("o", r.Operation), ("out", response.Outcome), ("p", JsonSerializer.Serialize(response)));
        await t.CommitAsync(ct);
        return Clone(response);
    }

    private static async Task<Stored?> LoadStoredAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT encode(request_sha256,'hex'),operation,outcome,payload::text FROM trade_proof.friend_command_result WHERE actor_user_id=@u AND session_epoch=@s AND operation_id=@id FOR UPDATE;", c, t);
        q.Parameters.AddWithValue("u", r.UserId); q.Parameters.AddWithValue("s", r.SessionEpoch); q.Parameters.AddWithValue("id", Guid.ParseExact(r.OperationId, "D"));
        await using NpgsqlDataReader reader = await q.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Stored(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)) : null;
    }

    private static FriendResponse? Deserialize(Stored stored, FriendCommandRequest r)
    {
        try
        {
            FriendResponse? response = JsonSerializer.Deserialize<FriendResponse>(stored.Payload);
            return response is not null && ValidStoredResponse(response, stored.Outcome, r) ? Clone(response) : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool AllowedOutcome(string outcome) => outcome is "Changed" or "InvalidState" or "InvalidTarget" or "NotRequester" or "NotRecipient" or "RevisionMismatch" or "LimitExceeded";
    private static bool ValidStoredResponse(FriendResponse response, string outcome, FriendCommandRequest request)
    {
        if (!response.Recorded || response.OperationId != request.OperationId || response.Outcome != outcome || !AllowedOutcome(outcome) || response.Snapshot is not null || response.Message.Length > 1024) return false;
        if (outcome != "Changed") return response.Pair is null && response.Message.Length > 0;
        if (response.Message.Length != 0 || response.Pair is null || response.Pair.UserId != request.UserId || response.Pair.OtherUserId != request.TargetUserId || response.Pair.Revision <= 0) return false;
        return request.Operation switch
        {
            "Request" => response.Pair.State == "Pending" && response.Pair.RequesterUserId == request.UserId,
            "Accept" => response.Pair.State == "Friends" && response.Pair.RequesterUserId == request.TargetUserId,
            "Reject" or "Cancel" or "Remove" => response.Pair.State == string.Empty && response.Pair.RequesterUserId == string.Empty,
            _ => false
        };
    }
    private static FriendResponse Changed(FriendCommandRequest r, string other, string state, string requester, long revision) => new() { Outcome = "Changed", OperationId = r.OperationId, Pair = new FriendPairSnapshot { UserId = r.UserId, OtherUserId = other, State = state, RequesterUserId = requester, Revision = revision } };
    private static FriendResponse Fail(string outcome, string? operationId, string message) => new() { Outcome = outcome, OperationId = operationId ?? string.Empty, Message = message };
    private static (string Low, string High) Ordered(string a, string b) => CompareUtf8(a, b) < 0 ? (a, b) : (b, a);
    private static int CompareUtf8(string a, string b) => Encoding.UTF8.GetBytes(a).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(b));
    private static async Task<bool> IsCurrentConsumerAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendCommandRequest r, CancellationToken ct) => await IsCurrentConsumerAsync(c, t, r.UserId, r.SessionEpoch, r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken, ct);
    private static async Task<bool> IsCurrentConsumerAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendReadRequest r, CancellationToken ct) => await IsCurrentConsumerAsync(c, t, r.UserId, r.SessionEpoch, r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken, ct);
    private static async Task<bool> IsCurrentConsumerAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, long session, string auth, long epoch, string claim, string gateway, long token, CancellationToken ct) => await ScalarAsync(c, t, "SELECT 1 FROM trade_proof.session_registration s JOIN trade_proof.player_progress_consumer p ON p.user_id=s.user_id WHERE s.user_id=@u AND s.auth_session_id=@a AND s.session_epoch=@s AND p.auth_session_id=@a AND p.session_epoch=@s AND p.consumer_epoch=@e AND p.consumer_claim_id=@c AND p.gateway_instance_id=@g AND p.routing_owner_fencing_token=@t;", ct, ("u", user), ("a", Guid.ParseExact(auth, "D")), ("s", session), ("e", epoch), ("c", Guid.ParseExact(claim, "D")), ("g", gateway), ("t", token)) is not null;
    private static Task LockUserAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct) => ExecuteAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@k,0));", ct, ("k", "trade-user:" + user));
    private static async Task LockUsersAsync(NpgsqlConnection c, NpgsqlTransaction t, IEnumerable<string> users, CancellationToken ct) { foreach (string user in users.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal)) await LockUserAsync(c, t, user, ct); }
    private static async Task<object?> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string, object?)[] values) { await using var q = new NpgsqlCommand(sql, c, t); Add(q, values); return await q.ExecuteScalarAsync(ct); }
    private static async Task<int> ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string, object?)[] values) { await using var q = new NpgsqlCommand(sql, c, t); Add(q, values); return await q.ExecuteNonQueryAsync(ct); }
    private static void Add(NpgsqlCommand q, IEnumerable<(string, object?)> values) { foreach ((string key, object? value) in values) q.Parameters.AddWithValue(key, value ?? DBNull.Value); }
    private static bool ValidCommand(FriendCommandRequest? r) => r is not null && r.ProtocolVersion == 1 && ValidTuple(r.UserId, r.SessionEpoch, r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken) && Guid.TryParseExact(r.OperationId, "D", out Guid id) && id != Guid.Empty && r.OperationId == id.ToString("D") && r.Operation is "Request" or "Accept" or "Reject" or "Cancel" or "Remove" && InputRules.IsUserId(r.TargetUserId) && r.TargetUserId != r.UserId && (r.Operation == "Request" ? r.ExpectedPairRevision == 0 : r.ExpectedPairRevision > 0);
    private static bool ValidRead(FriendReadRequest? r) => r is not null && r.ProtocolVersion == 1 && ValidTuple(r.UserId, r.SessionEpoch, r.AuthSessionId, r.ConsumerEpoch, r.ConsumerClaimId, r.GatewayInstanceId, r.RoutingOwnerFencingToken);
    private static bool ValidTuple(string user, long session, string auth, long epoch, string claim, string gateway, long token) => InputRules.IsUserId(user) && session > 0 && epoch > 0 && token > 0 && Guid.TryParseExact(auth, "D", out Guid authId) && authId != Guid.Empty && auth == authId.ToString("D") && Guid.TryParseExact(claim, "D", out Guid claimId) && claimId != Guid.Empty && claim == claimId.ToString("D") && !string.IsNullOrWhiteSpace(gateway) && gateway == gateway.Trim() && gateway.Length <= 128 && Encoding.UTF8.GetByteCount(gateway) <= 512;
    private static FriendCommandRequest Freeze(FriendCommandRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken, OperationId = r.OperationId, Operation = r.Operation, TargetUserId = r.TargetUserId, ExpectedPairRevision = r.ExpectedPairRevision };
    private static FriendReadRequest Freeze(FriendReadRequest r) => new() { ProtocolVersion = r.ProtocolVersion, UserId = r.UserId, SessionEpoch = r.SessionEpoch, AuthSessionId = r.AuthSessionId, ConsumerEpoch = r.ConsumerEpoch, ConsumerClaimId = r.ConsumerClaimId, GatewayInstanceId = r.GatewayInstanceId, RoutingOwnerFencingToken = r.RoutingOwnerFencingToken };
    private static FriendResponse Clone(FriendResponse r) => new() { Outcome = r.Outcome, Recorded = r.Recorded, OperationId = r.OperationId, Pair = r.Pair is null ? null : Clone(r.Pair), Snapshot = r.Snapshot is null ? null : new FriendSnapshot { Revision = r.Snapshot.Revision, Friends = r.Snapshot.Friends.Select(Clone).ToArray(), Incoming = r.Snapshot.Incoming.Select(Clone).ToArray(), Outgoing = r.Snapshot.Outgoing.Select(Clone).ToArray() }, Message = r.Message };
    private static FriendPairSnapshot Clone(FriendPairSnapshot p) => new() { UserId = p.UserId, OtherUserId = p.OtherUserId, State = p.State, RequesterUserId = p.RequesterUserId, Revision = p.Revision };
    private static string Hash(FriendCommandRequest r) { using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); foreach (string value in new[] { "friend-command-v1", r.UserId, r.OperationId, r.Operation, r.TargetUserId, r.ExpectedPairRevision.ToString(System.Globalization.CultureInfo.InvariantCulture) }) { byte[] bytes = Encoding.UTF8.GetBytes(value); h.AppendData(BitConverter.GetBytes(bytes.Length)); h.AppendData(bytes); } return Convert.ToHexStringLower(h.GetHashAndReset()); }
    private sealed record Pair(string Low, string High, string State, string Requester, long Revision);
    private sealed record Stored(string Hash, string Operation, string Outcome, string Payload);
}
