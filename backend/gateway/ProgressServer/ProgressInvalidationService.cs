using Npgsql;
using Seamless.Progression;

namespace Seamless.Progress;

/// <summary>Durable, bounded notifications that a committed player snapshot must be refreshed.</summary>
internal sealed class ProgressInvalidationService(ProgressDatabase database, UserCommandDispatcher dispatcher)
{
    internal const int MaxPendingPerUser = 1024;
    internal const int ReadLimit = 64;
    internal const int AckLimit = 256;

    internal Task<ProgressInvalidationResponse> ReadAsync(ProgressInvalidationRequest request, CancellationToken ct) => RunAsync(request, false, ct);
    internal Task<ProgressInvalidationResponse> AckAsync(ProgressInvalidationRequest request, CancellationToken ct) => RunAsync(request, true, ct);

    private async Task<ProgressInvalidationResponse> RunAsync(ProgressInvalidationRequest request, bool ack, CancellationToken ct)
    {
        if (database.Mode == ProgressRuntimeMode.Canonical)
            return await RunCanonicalAsync(request, ack, ct);
        if (request is null || request.ProtocolVersion != 1 || !HasNoV2Fields(request) || !InputRules.IsUserId(request.UserId) || request.SessionEpoch <= 0 ||
            request.AckThroughRevision < 0 || !ack && request.AckThroughRevision != 0)
            return new() { Outcome = "InvalidInput" };
        string user = request.UserId;
        long epoch = request.SessionEpoch, revision = request.AckThroughRevision;
        return await dispatcher.RunAsync(user, "ProgressInvalidation", token => ExecuteAsync(user, epoch, ack, revision, token), ct)
            ?? new() { Outcome = "Busy" };
    }

    private async Task<ProgressInvalidationResponse> RunCanonicalAsync(ProgressInvalidationRequest? request, bool ack, CancellationToken ct)
    {
        if (!IsCanonical(request) || request!.AckThroughRevision < 0 || !ack && request.AckThroughRevision != 0)
            return new() { Outcome = "InvalidInput" };
        ProgressInvalidationRequest frozen = Freeze(request!);
        return await dispatcher.RunAsync(frozen.UserId, "ProgressInvalidation",
            token => ExecuteCanonicalAsync(frozen, ack, token), ct) ?? new() { Outcome = "Busy" };
    }

    private async Task<ProgressInvalidationResponse> ExecuteCanonicalAsync(ProgressInvalidationRequest request, bool ack, CancellationToken ct)
    {
        try
        {
            Guid auth = Guid.ParseExact(request.AuthSessionId, "D");
            Guid claim = Guid.ParseExact(request.ConsumerClaimId, "D");
            await using NpgsqlConnection c = await database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c, t, ct) || database.HasCatalogFailure) return new() { Outcome = "Unavailable" };
            await database.EnsureCurrentGenerationAsync(c, t, ct);
            await ExecuteSqlAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@k,0));", ct, ("k", "trade-user:" + request.UserId));
            if (!await ProgressRuntimeGate.AllowsAsync(database, c, t, ct)) return new() { Outcome = "Unavailable" };
            long currentRevision;
            await using (NpgsqlCommand root = Command(c, t, "SELECT session_epoch,progress_revision FROM trade_proof.player_root WHERE user_id=@u FOR UPDATE;", [("u", request.UserId)]))
            {
                await using NpgsqlDataReader r = await root.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct) || r.GetInt64(0) != request.SessionEpoch) return new() { Outcome = "SessionExpired" };
                currentRevision = r.GetInt64(1);
            }
            bool owner = await ExistsAsync(c, t, """
                SELECT 1 FROM trade_proof.session_registration r
                JOIN trade_proof.player_progress_consumer c ON c.user_id=r.user_id
                WHERE r.user_id=@u AND r.auth_session_id=@a AND r.session_epoch=@s
                  AND c.auth_session_id=@a AND c.session_epoch=@s AND c.consumer_epoch=@e
                  AND c.consumer_claim_id=@claim AND c.gateway_instance_id=@g AND c.routing_owner_fencing_token=@token;
                """, ct, ("u", request.UserId), ("a", auth), ("s", request.SessionEpoch), ("e", request.ConsumerEpoch), ("claim", claim), ("g", request.GatewayInstanceId), ("token", request.RoutingOwnerFencingToken));
            if (!owner) return new() { Outcome = "ConsumerSuperseded" };
            return await ReadOrAckAsync(c, t, request.UserId, ack, request.AckThroughRevision, currentRevision, ct);
        }
        catch (NpgsqlException exception) { database.ObserveDatabaseFailure(exception); return new() { Outcome = "Unavailable" }; }
        catch (InvalidCastException) { database.MarkSchemaInvalid(); return new() { Outcome = "Unavailable" }; }
    }

    private async Task<ProgressInvalidationResponse> ExecuteAsync(string user, long epoch, bool ack, long revision, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c, t, ct)) return new() { Outcome = "Unavailable" };
            if (database.HasCatalogFailure)
                return new() { Outcome = "Unavailable" };
            await database.EnsureCurrentGenerationAsync(c, t, ct);
            await ExecuteSqlAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@k,0));", ct, ("k", "trade-user:" + user));
            if (!await ProgressRuntimeGate.AllowsAsync(database, c, t, ct)) return new() { Outcome = "Unavailable" };
            long currentRevision;
            await using (NpgsqlCommand root = Command(c, t, "SELECT session_epoch,progress_revision FROM trade_proof.player_root WHERE user_id=@u FOR UPDATE;", [("u", user)]))
            {
                await using NpgsqlDataReader r = await root.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct) || r.GetInt64(0) != epoch) return new() { Outcome = "SessionExpired" };
                currentRevision = r.GetInt64(1);
            }
            return await ReadOrAckAsync(c, t, user, ack, revision, currentRevision, ct);
        }
        catch (NpgsqlException exception) { database.ObserveDatabaseFailure(exception); return new() { Outcome = "Unavailable" }; }
        catch (InvalidCastException) { database.MarkSchemaInvalid(); return new() { Outcome = "Unavailable" }; }
    }

    private static async Task<ProgressInvalidationResponse> ReadOrAckAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, bool ack, long revision, long currentRevision, CancellationToken ct)
    {
            if (ack && revision > currentRevision) return new() { Outcome = "InvalidInput" };
            if (ack)
            {
                await ExecuteSqlAsync(c, t, """
                    WITH batch AS (
                      SELECT outbox_id FROM trade_proof.player_progress_outbox
                      WHERE user_id=@u AND delivered_at IS NULL AND progress_revision<=@r
                      ORDER BY progress_revision LIMIT 256 FOR UPDATE)
                    UPDATE trade_proof.player_progress_outbox o SET delivered_at=clock_timestamp()
                    FROM batch WHERE o.outbox_id=batch.outbox_id;
                    """, ct, ("u", user), ("r", revision));
                // Only delivered rows are eligible. SKIP LOCKED prevents cleanup from blocking another user.
                await ExecuteSqlAsync(c, t, """
                    WITH batch AS (
                      SELECT outbox_id FROM trade_proof.player_progress_outbox
                      WHERE delivered_at<clock_timestamp()-interval '24 hours'
                      ORDER BY delivered_at,event_sequence LIMIT 256 FOR UPDATE SKIP LOCKED)
                    DELETE FROM trade_proof.player_progress_outbox o USING batch WHERE o.outbox_id=batch.outbox_id;
                    """, ct);
                bool remaining = await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.player_progress_outbox WHERE user_id=@u AND delivered_at IS NULL AND progress_revision<=@r LIMIT 1;", ct, ("u", user), ("r", revision));
                await t.CommitAsync(ct);
                return new() { Outcome = "Ok", Remaining = remaining };
            }
            List<ProgressInvalidation> events = [];
            await using (NpgsqlCommand read = Command(c, t, "SELECT outbox_id,progress_revision,event_kind,event_id FROM trade_proof.player_progress_outbox WHERE user_id=@u AND delivered_at IS NULL ORDER BY progress_revision LIMIT 65;", [("u", user)]))
            {
                await using NpgsqlDataReader r = await read.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) events.Add(new()
                {
                    OutboxId = r.GetGuid(0).ToString(), ProgressRevision = r.GetInt64(1), EventKind = r.GetString(2),
                    EventId = r.IsDBNull(3) ? string.Empty : r.GetGuid(3).ToString(),
                });
            }
            await t.CommitAsync(ct);
            return new() { Outcome = "Ok", Events = events.Take(ReadLimit).ToArray(), Remaining = events.Count > ReadLimit };
    }
    private static bool IsCanonical(ProgressInvalidationRequest? request) => request is not null && request.ProtocolVersion == 2 &&
        InputRules.IsUserId(request.UserId) && request.SessionEpoch > 0 && request.ConsumerEpoch > 0 && request.RoutingOwnerFencingToken > 0 &&
        IsCanonicalGuid(request.AuthSessionId) && IsCanonicalGuid(request.ConsumerClaimId) && !string.IsNullOrWhiteSpace(request.GatewayInstanceId) &&
        request.GatewayInstanceId.Length <= 128 && System.Text.Encoding.UTF8.GetByteCount(request.GatewayInstanceId) <= 512;
    private static bool IsCanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool HasNoV2Fields(ProgressInvalidationRequest request) => request.AuthSessionId == string.Empty && request.ConsumerEpoch == 0 &&
        request.ConsumerClaimId == string.Empty && request.GatewayInstanceId == string.Empty && request.RoutingOwnerFencingToken == 0;
    private static ProgressInvalidationRequest Freeze(ProgressInvalidationRequest request) => new()
    {
        ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, SessionEpoch = request.SessionEpoch,
        AckThroughRevision = request.AckThroughRevision, AuthSessionId = request.AuthSessionId,
        ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId,
        GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken,
    };

    // Call only inside the same generation/user-locked transaction as the mutation.
    internal static async Task<bool> HasCapacityAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
        => !await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.player_progress_outbox WHERE user_id=@u AND delivered_at IS NULL ORDER BY progress_revision OFFSET 1023 LIMIT 1;", ct, ("u", user));

    internal static Task EnqueueAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, long revision, string kind, Guid? eventId, CancellationToken ct)
        => ExecuteSqlAsync(c, t, "INSERT INTO trade_proof.player_progress_outbox(outbox_id,user_id,progress_revision,event_kind,event_id) VALUES(@id,@u,@r,@k,@event);", ct,
            ("id", Guid.NewGuid()), ("u", user), ("r", revision), ("k", kind), ("event", eventId));

    private static async Task<bool> ExistsAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object? Value)[] values)
    {
        await using NpgsqlCommand q = Command(c, t, sql, values);
        object? result = await q.ExecuteScalarAsync(ct);
        return result is not null and not DBNull;
    }
    private static async Task ExecuteSqlAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object? Value)[] values)
    {
        await using NpgsqlCommand q = Command(c, t, sql, values);
        await q.ExecuteNonQueryAsync(ct);
    }
    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction t, string sql, (string Name, object? Value)[] values)
    {
        NpgsqlCommand q = new(sql, c, t);
        foreach (var value in values) q.Parameters.AddWithValue(value.Name, value.Value ?? DBNull.Value);
        return q;
    }
}
