using System.Text;
using Npgsql;
using Seamless.Progression;

namespace Seamless.Progress;

/// <summary>Durable Zone placement history. The Gateway must provide a registry-verified Zone identity.</summary>
internal sealed class ZonePlacementService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;

    internal ZonePlacementService(ProgressDatabase database, UserCommandDispatcher dispatcher) => (_database, _dispatcher) = (database, dispatcher);

    internal Task<ZonePlacementResponse> PrepareAsync(ZonePlacementRequest request, CancellationToken cancellationToken) =>
        RunAsync(Freeze(request), PlacementAction.Prepare, null, cancellationToken);

    internal Task<ZonePlacementResponse> ActivateAsync(ZonePlacementRequest request, CancellationToken cancellationToken) =>
        RunAsync(Freeze(request), PlacementAction.Activate, null, cancellationToken);

    internal Task<ZonePlacementResponse> CloseAsync(ZonePlacementRequest request, long finalSequence, CancellationToken cancellationToken) =>
        RunAsync(Freeze(request), PlacementAction.Close, finalSequence, cancellationToken);

    internal async Task<ZonePlacementResponse> CancelPreparedAsync(PreparedPlacementCancelRequest request, CancellationToken cancellationToken)
    {
        PreparedPlacementCancelRequest frozen = FreezeCancel(request)!;
        if (!IsValidCancel(frozen)) return Fail("InvalidInput", frozen?.PlacementId);
        return await _dispatcher.RunAsync(frozen.UserId, "ZonePlacement", async ct =>
        {
            try
            {
                await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
                await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
                string? sessionFailure = await LockCurrentConsumerAsync(c, t, frozen, ct);
                if (sessionFailure is not null) { await t.RollbackAsync(ct); return Fail(sessionFailure, frozen.PlacementId); }
                Guid placement = Guid.ParseExact(frozen.PlacementId, "D");
                await using NpgsqlCommand read = new("SELECT session_epoch,zone_id,state,final_event_sequence,close_reason FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p FOR UPDATE;", c, t);
                read.Parameters.AddWithValue("u", frozen.UserId); read.Parameters.AddWithValue("p", placement);
                await using NpgsqlDataReader row = await read.ExecuteReaderAsync(ct);
                bool found = await row.ReadAsync(ct);
                if (!found) { await row.CloseAsync(); await t.RollbackAsync(ct); return Fail("InvalidPlacement", frozen.PlacementId); }
                long placementSession = row.GetInt64(0); string zone = row.GetString(1); string state = row.GetString(2); long? sequence = row.IsDBNull(3) ? null : row.GetInt64(3); string? reason = row.IsDBNull(4) ? null : row.GetString(4);
                await row.CloseAsync();
                if (placementSession != frozen.SessionEpoch) { await t.RollbackAsync(ct); return Fail("InvalidPlacement", frozen.PlacementId); }
                if (!string.Equals(zone, frozen.ZoneId, StringComparison.Ordinal)) { await t.RollbackAsync(ct); return Fail("IdempotencyConflict", frozen.PlacementId); }
                if (state == "Closed")
                {
                    await t.RollbackAsync(ct);
                    return sequence == 0 && reason == "PreparedCanceled" ? Ok(frozen.PlacementId) : Fail("InvalidPlacement", frozen.PlacementId);
                }
                if (state != "Prepared") { await t.RollbackAsync(ct); return Fail("InvalidPlacement", frozen.PlacementId); }
                long? eventCount = await ScalarCanonicalLongAsync(c, t, "SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u AND placement_id=@p;", ct, ("u", frozen.UserId), ("p", placement));
                if (eventCount != 0) { await t.RollbackAsync(ct); return Fail("InvalidPlacement", frozen.PlacementId); }
                int updated = await ExecuteAsync(c, t, "UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' WHERE user_id=@u AND placement_id=@p AND state='Prepared';", ct, ("u", frozen.UserId), ("p", placement));
                if (updated != 1) throw new NpgsqlException("Prepared placement changed while locked.");
                await t.CommitAsync(ct);
                return Ok(frozen.PlacementId);
            }
            catch (NpgsqlException exception) { _database.ObserveDatabaseFailure(exception); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement); return Fail("Unavailable", frozen.PlacementId); }
            catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement); return Fail("Unavailable", frozen.PlacementId); }
        }, cancellationToken) ?? Fail("Busy", frozen.PlacementId);
    }

    /// <summary>ゾーン死の attest 付きで残留 placement を閉じます。0イベント検証済みの行だけが
    /// 対象で、close_reason は既存 CHECK 制約の語彙に収めるため PreparedCanceled を使います
    /// （0イベント確定＝open前に取り消されたのと同値）。証跡は呼び出し側のログ/メトリクスに残します。</summary>
    internal const long OrphanCloseMinHeartbeatExpiredSec = 300;

    internal async Task<ZonePlacementResponse> OrphanCloseAsync(OrphanPlacementCloseRequest request, CancellationToken cancellationToken)
    {
        OrphanPlacementCloseRequest frozen = FreezeOrphan(request)!;
        if (!IsValidOrphan(frozen)) return Fail("InvalidInput", frozen?.PlacementId);
        return await _dispatcher.RunAsync(frozen.UserId, "ZonePlacement", async ct =>
        {
            try
            {
                await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
                await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
                string? sessionFailure = await LockCurrentConsumerAsync(c, t, frozen.UserId, frozen.SessionEpoch, frozen.AuthSessionId, frozen.ConsumerEpoch, frozen.ConsumerClaimId, frozen.GatewayInstanceId, frozen.RoutingOwnerFencingToken, ct);
                if (sessionFailure is not null) { await t.RollbackAsync(ct); return Fail(sessionFailure, frozen.PlacementId); }
                Guid placement = Guid.ParseExact(frozen.PlacementId, "D");
                PlacementRow? row = await LoadPlacementAsync(c, t, frozen.UserId, placement, ct);
                if (row is null) { await t.RollbackAsync(ct); return Fail("InvalidPlacement", frozen.PlacementId); }
                if (row.State == "Closed") { await t.RollbackAsync(ct); return Ok(frozen.PlacementId); }
                if (row.State is not ("Prepared" or "Active") || row.SessionEpoch != frozen.SessionEpoch ||
                    !string.Equals(row.ZoneId, frozen.ZoneId, StringComparison.Ordinal) ||
                    !string.Equals(row.ZoneName, frozen.ZoneName, StringComparison.Ordinal))
                { await t.RollbackAsync(ct); return Fail("InvalidPlacement", frozen.PlacementId); }
                if (frozen.ZoneHeartbeatExpiredForSec < OrphanCloseMinHeartbeatExpiredSec) { await t.RollbackAsync(ct); return Fail("InvalidInput", frozen.PlacementId); }
                long? openClaims = await ScalarCanonicalLongAsync(c, t, "SELECT count(*) FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ct, ("u", frozen.UserId));
                if (openClaims != 0) { await t.RollbackAsync(ct); return Fail("RecoveryRequired", frozen.PlacementId); }
                long? eventCount = await ScalarCanonicalLongAsync(c, t, "SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u AND placement_id=@p;", ct, ("u", frozen.UserId), ("p", placement));
                if (eventCount != 0) { await t.RollbackAsync(ct); return Fail("RecoveryRequired", frozen.PlacementId); }
                int updated = await ExecuteAsync(c, t, "UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' WHERE user_id=@u AND placement_id=@p AND state IN ('Prepared','Active');", ct, ("u", frozen.UserId), ("p", placement));
                if (updated != 1) throw new NpgsqlException("Orphan placement changed while locked.");
                await t.CommitAsync(ct);
                return Ok(frozen.PlacementId);
            }
            catch (NpgsqlException exception) { _database.ObserveDatabaseFailure(exception); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement); return Fail("Unavailable", frozen.PlacementId); }
            catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement); return Fail("Unavailable", frozen.PlacementId); }
        }, cancellationToken) ?? Fail("Busy", frozen.PlacementId);
    }

    internal async Task<ZonePlacementResponse> SwitchAsync(ZonePlacementSwitchRequest request, CancellationToken cancellationToken)
    {
        if (request?.Source is null || request.Destination is null)
            return Fail("InvalidInput", request?.Destination?.PlacementId);
        ZonePlacementSwitchRequest frozen = ZonePlacementSwitchCanonical.Copy(request);
        PlacementRequest? frozenSource = Freeze(frozen.Source);
        PlacementRequest? frozenDestination = Freeze(frozen.Destination);
        if (frozenSource is null || frozenDestination is null || !IsValid(frozenSource) || !IsValid(frozenDestination) || frozen.SourceFinalSequence < 0 ||
            !IsCanonicalGuid(frozen.TransferId) || !IsCanonicalGuid(frozen.HandoffId) || !ZonePlacementSwitchCanonical.IsLowerHexSha256(frozen.HandoffPayloadHash) ||
            !string.Equals(frozenSource.UserId, frozenDestination.UserId, StringComparison.Ordinal) ||
            frozenSource.SessionEpoch != frozenDestination.SessionEpoch ||
            frozenSource.ProtocolVersion != frozenDestination.ProtocolVersion ||
            !string.Equals(frozenSource.AuthSessionId, frozenDestination.AuthSessionId, StringComparison.Ordinal) ||
            frozenSource.ConsumerEpoch != frozenDestination.ConsumerEpoch ||
            !string.Equals(frozenSource.ConsumerClaimId, frozenDestination.ConsumerClaimId, StringComparison.Ordinal) ||
            !string.Equals(frozenSource.GatewayInstanceId, frozenDestination.GatewayInstanceId, StringComparison.Ordinal) ||
            frozenSource.RoutingOwnerFencingToken != frozenDestination.RoutingOwnerFencingToken ||
            Guid.Parse(frozenSource.PlacementId) == Guid.Parse(frozenDestination.PlacementId))
            return Fail("InvalidInput", frozenDestination?.PlacementId);

        PlacementRequest sourceRequest = frozenSource;
        PlacementRequest destinationRequest = frozenDestination;
        if (!ZonePlacementSwitchCanonical.TryComputeSha256(frozen, out string inputHash)) return Fail("InvalidInput", frozen.Destination.PlacementId);
        Guid transferId = Guid.ParseExact(frozen.TransferId, "D");
        Guid handoffId = Guid.ParseExact(frozen.HandoffId, "D");

        ZonePlacementResponse? response = await _dispatcher.RunAsync(destinationRequest.UserId, "ZonePlacement", async ct =>
        {
            try
            {
                await using NpgsqlConnection connection = await _database.OpenConnectionAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                string? sessionFailure = await LockCurrentConsumerAsync(connection, transaction, destinationRequest, ct);
                if (sessionFailure is not null)
                {
                    await transaction.RollbackAsync(ct);
                    return Fail(sessionFailure, destinationRequest.PlacementId);
                }

                SwitchReceipt? receipt = await LoadSwitchReceiptAsync(connection, transaction, destinationRequest.UserId, transferId, ct);
                if (receipt is not null)
                {
                    await transaction.RollbackAsync(ct);
                    return receipt.Matches(frozen, inputHash)
                        ? Ok(destinationRequest.PlacementId)
                        : Fail("IdempotencyConflict", destinationRequest.PlacementId);
                }

                PlacementRow? sourceRow = await LoadPlacementAsync(connection, transaction, sourceRequest.UserId, Guid.Parse(sourceRequest.PlacementId), ct);
                PlacementRow? destinationRow = await LoadPlacementAsync(connection, transaction, destinationRequest.UserId, Guid.Parse(destinationRequest.PlacementId), ct);
                if (sourceRow is null || destinationRow is null)
                {
                    await transaction.RollbackAsync(ct);
                    return Fail("InvalidPlacement", destinationRequest.PlacementId);
                }
                if (!Matches(sourceRow, sourceRequest) || !Matches(destinationRow, destinationRequest))
                {
                    await transaction.RollbackAsync(ct);
                    return Fail("IdempotencyConflict", destinationRequest.PlacementId);
                }

                if (sourceRow.State != "Active" || destinationRow.State != "Prepared")
                {
                    await transaction.RollbackAsync(ct);
                    return Fail("InvalidPlacement", destinationRequest.PlacementId);
                }

                if (!await CanSealAtAsync(connection, transaction, sourceRequest.UserId, Guid.Parse(sourceRequest.PlacementId), frozen.SourceFinalSequence, ct))
                {
                    await transaction.RollbackAsync(ct);
                    return Fail("FinalSequenceTooLow", destinationRequest.PlacementId);
                }

                int closed = await ExecuteAsync(connection, transaction,
                    "UPDATE trade_proof.player_zone_placement SET state='Closed', final_event_sequence=@sequence,close_reason='Sealed' WHERE user_id=@userId AND placement_id=@placementId AND state='Active';",
                    ct, ("sequence", frozen.SourceFinalSequence), ("userId", sourceRequest.UserId), ("placementId", Guid.Parse(sourceRequest.PlacementId)));
                int activated = await ExecuteAsync(connection, transaction,
                    "UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id=@userId AND placement_id=@placementId AND state='Prepared';",
                    ct, ("userId", destinationRequest.UserId), ("placementId", Guid.Parse(destinationRequest.PlacementId)));
                if (closed != 1 || activated != 1) throw new InvalidOperationException("Placement changed while locked.");

                int recorded = await ExecuteAsync(connection, transaction, """
                    INSERT INTO trade_proof.player_zone_switch_result(
                      user_id,transfer_id,handoff_id,input_hash,handoff_payload_hash,
                      source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
                      destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,
                      final_event_sequence,outcome)
                    VALUES(@userId,@transferId,@handoffId,@inputHash,@payloadHash,
                      @sourcePlacement,@sourceSession,@sourceZoneId,@sourceZoneName,
                      @destinationPlacement,@destinationSession,@destinationZoneId,@destinationZoneName,
                      @finalSequence,'Ok');
                    """, ct,
                    ("userId", sourceRequest.UserId), ("transferId", transferId), ("handoffId", handoffId),
                    ("inputHash", inputHash), ("payloadHash", frozen.HandoffPayloadHash),
                    ("sourcePlacement", Guid.Parse(sourceRequest.PlacementId)), ("sourceSession", sourceRequest.SessionEpoch),
                    ("sourceZoneId", sourceRequest.ZoneId), ("sourceZoneName", sourceRequest.ZoneName),
                    ("destinationPlacement", Guid.Parse(destinationRequest.PlacementId)), ("destinationSession", destinationRequest.SessionEpoch),
                    ("destinationZoneId", destinationRequest.ZoneId), ("destinationZoneName", destinationRequest.ZoneName),
                    ("finalSequence", frozen.SourceFinalSequence));
                if (recorded != 1) throw new InvalidOperationException("Switch receipt was not recorded.");

                await transaction.CommitAsync(ct);
                return Ok(destinationRequest.PlacementId);
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Fail("ActivePlacementExists", destinationRequest.PlacementId);
            }
            catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement);
                return Fail("Unavailable", destinationRequest.PlacementId);
            }
            catch (InvalidCastException)
            {
                _database.MarkSchemaInvalid();
                _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement);
                return Fail("Unavailable", destinationRequest.PlacementId);
            }
        }, cancellationToken);
        return response ?? Fail("Busy", destinationRequest.PlacementId);
    }

    private static async Task<SwitchReceipt?> LoadSwitchReceiptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string userId, Guid transferId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new("""
            SELECT handoff_id,input_hash,handoff_payload_hash,
              source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
              destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,
              final_event_sequence,outcome
            FROM trade_proof.player_zone_switch_result
            WHERE user_id=@userId AND transfer_id=@transferId FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("transferId", transferId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new SwitchReceipt(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetGuid(3), reader.GetInt64(4),
                reader.GetString(5), reader.GetString(6), reader.GetGuid(7), reader.GetInt64(8), reader.GetString(9), reader.GetString(10),
                reader.GetInt64(11), reader.GetString(12))
            : null;
    }

    private async Task<ZonePlacementResponse> RunAsync(PlacementRequest? request, PlacementAction action, long? finalSequence, CancellationToken cancellationToken)
    {
        if (request is null || !IsValid(request) || (action == PlacementAction.Close && finalSequence is < 0))
            return Fail("InvalidInput", request?.PlacementId);

        PlacementRequest frozen = request;
        ZonePlacementResponse? response = await _dispatcher.RunAsync(frozen.UserId, "ZonePlacement", async ct =>
        {
            try
            {
                await using NpgsqlConnection connection = await _database.OpenConnectionAsync(ct);
                await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
                string? sessionFailure = await LockCurrentConsumerAsync(connection, transaction, frozen, ct);
                if (sessionFailure is not null)
                {
                    await transaction.RollbackAsync(ct);
                    return Fail(sessionFailure, frozen.PlacementId);
                }

                Guid placementId = Guid.Parse(frozen.PlacementId);
                PlacementRow? existing = await LoadPlacementAsync(connection, transaction, frozen.UserId, placementId, ct);
                ZonePlacementResponse result = action switch
                {
                    PlacementAction.Prepare => await PrepareAsync(connection, transaction, frozen, existing, ct),
                    PlacementAction.Activate => await ActivateAsync(connection, transaction, frozen, existing, ct),
                    PlacementAction.Close => await CloseAsync(connection, transaction, frozen, existing, finalSequence!.Value, ct),
                    _ => throw new ArgumentOutOfRangeException(nameof(action)),
                };
                if (result.Outcome != "Ok")
                {
                    await transaction.RollbackAsync(ct);
                    return result;
                }

                await transaction.CommitAsync(ct);
                return result;
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                return Fail("ActivePlacementExists", frozen.PlacementId);
            }
            catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement);
                return Fail("Unavailable", frozen.PlacementId);
            }
            catch (InvalidCastException)
            {
                _database.MarkSchemaInvalid();
                _database.SaveMetrics.RecordFailure(ProgressSaveOperation.ZonePlacement);
                return Fail("Unavailable", frozen.PlacementId);
            }
        }, cancellationToken);
        return response ?? Fail("Busy", frozen.PlacementId);
    }

    private static async Task<ZonePlacementResponse> PrepareAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PlacementRequest request, PlacementRow? existing, CancellationToken cancellationToken)
    {
        if (existing is not null)
            return !Matches(existing, request)
                ? Fail("IdempotencyConflict", request.PlacementId)
                : existing.State is "Prepared" or "Active" or "Closed" ? Ok(request.PlacementId) : Fail("InvalidPlacement", request.PlacementId);

        await ExecuteAsync(connection, transaction,
            "INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES(@userId,@placementId,@sessionEpoch,@zoneId,@zoneName,'Prepared');",
            cancellationToken, ("userId", request.UserId), ("placementId", Guid.Parse(request.PlacementId)),
            ("sessionEpoch", request.SessionEpoch), ("zoneId", request.ZoneId), ("zoneName", request.ZoneName));
        return Ok(request.PlacementId);
    }

    private static async Task<ZonePlacementResponse> ActivateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PlacementRequest request, PlacementRow? existing, CancellationToken cancellationToken)
    {
        if (existing is null) return Fail("InvalidPlacement", request.PlacementId);
        if (!Matches(existing, request)) return Fail("IdempotencyConflict", request.PlacementId);
        if (existing.State == "Active" || existing.State == "Closed" && existing.CloseReason == "Sealed") return Ok(request.PlacementId);
        if (existing.State != "Prepared") return Fail("InvalidPlacement", request.PlacementId);

        long activeCount = await ScalarComputedLongAsync(connection, transaction,
            "SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id=@userId AND state='Active';", cancellationToken,
            ("userId", request.UserId)) ?? throw new InvalidOperationException("Active placement count was null.");
        if (activeCount != 0) return Fail("ActivePlacementExists", request.PlacementId);

        int updated = await ExecuteAsync(connection, transaction,
            "UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id=@userId AND placement_id=@placementId AND state='Prepared';",
            cancellationToken, ("userId", request.UserId), ("placementId", Guid.Parse(request.PlacementId)));
        return updated == 1 ? Ok(request.PlacementId) : Fail("InvalidPlacement", request.PlacementId);
    }

    private static async Task<ZonePlacementResponse> CloseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PlacementRequest request, PlacementRow? existing, long finalSequence, CancellationToken cancellationToken)
    {
        if (existing is null) return Fail("InvalidPlacement", request.PlacementId);
        if (!Matches(existing, request)) return Fail("IdempotencyConflict", request.PlacementId);
        if (existing.State == "Closed")
            return existing.CloseReason == "Sealed" && existing.FinalEventSequence == finalSequence
                ? Ok(request.PlacementId)
                : Fail("IdempotencyConflict", request.PlacementId);
        if (existing.State != "Active") return Fail("InvalidPlacement", request.PlacementId);
        if (!await CanSealAtAsync(connection, transaction, request.UserId, Guid.Parse(request.PlacementId), finalSequence, cancellationToken))
            return Fail("FinalSequenceTooLow", request.PlacementId);

        int updated = await ExecuteAsync(connection, transaction,
            "UPDATE trade_proof.player_zone_placement SET state='Closed', final_event_sequence=@sequence,close_reason='Sealed' WHERE user_id=@userId AND placement_id=@placementId AND state='Active';",
            cancellationToken, ("sequence", finalSequence), ("userId", request.UserId), ("placementId", Guid.Parse(request.PlacementId)));
        return updated == 1 ? Ok(request.PlacementId) : Fail("InvalidPlacement", request.PlacementId);
    }

    private async Task<string?> LockCurrentConsumerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PreparedPlacementCancelRequest request, CancellationToken ct)
        => await LockCurrentConsumerAsync(connection, transaction, request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken, ct);

    private async Task<string?> LockCurrentConsumerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PlacementRequest request, CancellationToken ct)
        => await LockCurrentConsumerAsync(connection, transaction, request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken, ct);

    private async Task<string?> LockCurrentConsumerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string userId, long sessionEpoch, string authSessionId, long consumerEpoch, string consumerClaimId, string gatewayInstanceId, long routingOwnerFencingToken, CancellationToken ct)
    {
        if (_database.Mode != ProgressRuntimeMode.Canonical || !await ProgressRuntimeGate.TryEnterAsync(connection, transaction, ct)) return "Unavailable";
        if (_database.HasCatalogFailure) throw new NpgsqlException("Catalog integrity validation failed.");
        await ExecuteAsync(connection, transaction, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", ct, ("key", "trade-user:" + userId));
        await _database.EnsureCurrentGenerationAsync(connection, transaction, ct);
        Guid auth = Guid.ParseExact(authSessionId, "D"); Guid claim = Guid.ParseExact(consumerClaimId, "D");
        long? current = await ScalarCanonicalLongAsync(connection, transaction, "SELECT session_epoch FROM trade_proof.player_root WHERE user_id=@u FOR UPDATE;", ct, ("u", userId));
        if (current is null) return "PlayerNotRegistered";
        if (current != sessionEpoch) return "SessionExpired";
        long? owner = await ScalarCanonicalLongAsync(connection, transaction, """
            SELECT consumer_epoch FROM trade_proof.player_progress_consumer
            WHERE user_id=@u AND auth_session_id=@a AND session_epoch=@s AND consumer_epoch=@e
              AND consumer_claim_id=@c AND gateway_instance_id=@g AND routing_owner_fencing_token=@t FOR UPDATE;
            """, ct, ("u", userId), ("a", auth), ("s", sessionEpoch), ("e", consumerEpoch), ("c", claim), ("g", gatewayInstanceId), ("t", routingOwnerFencingToken));
        if (owner is null) return "ConsumerSuperseded";
        return await ProgressRuntimeGate.AllowsAsync(_database, connection, transaction, ct) ? null : "Unavailable";
    }

    private static async Task<PlacementRow?> LoadPlacementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string userId, Guid placementId, CancellationToken cancellationToken)
    {
        await using NpgsqlCommand command = new(
            "SELECT session_epoch,zone_id,zone_name,state,final_event_sequence,close_reason FROM trade_proof.player_zone_placement WHERE user_id=@userId AND placement_id=@placementId FOR UPDATE;",
            connection, transaction);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("placementId", placementId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PlacementRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5))
            : null;
    }

    private static bool Matches(PlacementRow row, PlacementRequest request) =>
        row.SessionEpoch == request.SessionEpoch && string.Equals(row.ZoneId, request.ZoneId, StringComparison.Ordinal) &&
        string.Equals(row.ZoneName, request.ZoneName, StringComparison.Ordinal);

    private static bool IsValid(PlacementRequest? request) =>
        request is not null && request.ProtocolVersion == 2 && InputRules.IsUserId(request.UserId) && StrictUtf8AtMost(request.UserId, 512) && request.SessionEpoch > 0 &&
        IsCanonicalGuid(request.PlacementId) && request.ConsumerEpoch > 0 && request.RoutingOwnerFencingToken > 0 &&
        IsCanonicalGuid(request.AuthSessionId) && IsCanonicalGuid(request.ConsumerClaimId) && IsGatewayValue(request.GatewayInstanceId) &&
        IsZoneValue(request.ZoneId) && IsZoneValue(request.ZoneName);

    private static PlacementRequest? Freeze(ZonePlacementRequest? request) => request is null ? null : new(request.ProtocolVersion, request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken, request.PlacementId, request.ZoneId, request.ZoneName);
    private static PreparedPlacementCancelRequest? FreezeCancel(PreparedPlacementCancelRequest? request) => request is null ? null : new()
    {
        ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, SessionEpoch = request.SessionEpoch, AuthSessionId = request.AuthSessionId,
        ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId,
        RoutingOwnerFencingToken = request.RoutingOwnerFencingToken, PlacementId = request.PlacementId, ZoneId = request.ZoneId,
    };
    private static bool IsValidCancel(PreparedPlacementCancelRequest? request) => request is not null && request.ProtocolVersion == 2 &&
        InputRules.IsUserId(request.UserId) && StrictUtf8AtMost(request.UserId, 512) && request.SessionEpoch > 0 && request.ConsumerEpoch > 0 && request.RoutingOwnerFencingToken > 0 &&
        IsCanonicalGuid(request.AuthSessionId) && IsCanonicalGuid(request.ConsumerClaimId) && IsCanonicalGuid(request.PlacementId) &&
        IsZoneValue(request.ZoneId) && IsGatewayValue(request.GatewayInstanceId);
    private static OrphanPlacementCloseRequest? FreezeOrphan(OrphanPlacementCloseRequest? request) => request is null ? null : new()
    {
        ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, SessionEpoch = request.SessionEpoch, AuthSessionId = request.AuthSessionId,
        ConsumerEpoch = request.ConsumerEpoch, ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId,
        RoutingOwnerFencingToken = request.RoutingOwnerFencingToken, PlacementId = request.PlacementId, ZoneId = request.ZoneId,
        ZoneName = request.ZoneName, ZoneHeartbeatExpiredForSec = request.ZoneHeartbeatExpiredForSec,
    };
    private static bool IsValidOrphan(OrphanPlacementCloseRequest? request) => request is not null && request.ProtocolVersion == 2 &&
        InputRules.IsUserId(request.UserId) && StrictUtf8AtMost(request.UserId, 512) && request.SessionEpoch > 0 && request.ConsumerEpoch > 0 && request.RoutingOwnerFencingToken > 0 &&
        IsCanonicalGuid(request.AuthSessionId) && IsCanonicalGuid(request.ConsumerClaimId) && IsCanonicalGuid(request.PlacementId) &&
        IsZoneValue(request.ZoneId) && IsZoneValue(request.ZoneName) && IsGatewayValue(request.GatewayInstanceId) &&
        request.ZoneHeartbeatExpiredForSec >= 0;
    private static bool IsCanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;

    private static bool IsZoneValue(string? value) => !string.IsNullOrWhiteSpace(value) && StrictUtf8AtMost(value, 128);
    private static bool IsGatewayValue(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && StrictUtf8AtMost(value, 512);
    private static bool StrictUtf8AtMost(string? value, int maximum)
    {
        try { return value is not null && new UTF8Encoding(false, true).GetByteCount(value) <= maximum; }
        catch (EncoderFallbackException) { return false; }
    }
    private static async Task<bool> CanSealAtAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string userId, Guid placementId, long finalSequence, CancellationToken cancellationToken)
    {
        long maximum = await ScalarComputedLongAsync(connection, transaction,
            "SELECT max(event_sequence) FROM trade_proof.reward_event_result WHERE user_id=@userId AND placement_id=@placementId;",
            cancellationToken, ("userId", userId), ("placementId", placementId)) ?? 0;
        return maximum <= finalSequence;
    }
    private static ZonePlacementResponse Ok(string placementId) => new() { Outcome = "Ok", PlacementId = placementId };
    private static ZonePlacementResponse Fail(string outcome, string? placementId) => new() { Outcome = outcome, PlacementId = placementId ?? string.Empty };

    private static async Task<long?> ScalarCanonicalLongAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction);
        AddParameters(command, parameters);
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : value is long result ? result : throw new InvalidCastException("Expected a bigint canonical column.");
    }
    private static async Task<long?> ScalarComputedLongAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction);
        AddParameters(command, parameters);
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : value is long result ? result : throw new InvalidCastException("Expected a bigint calculation.");
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction);
        AddParameters(command, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddParameters(NpgsqlCommand command, IEnumerable<(string Name, object Value)> parameters)
    {
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
    }

    private enum PlacementAction { Prepare, Activate, Close }
    private sealed record PlacementRequest(int ProtocolVersion, string UserId, long SessionEpoch, string AuthSessionId, long ConsumerEpoch, string ConsumerClaimId, string GatewayInstanceId, long RoutingOwnerFencingToken, string PlacementId, string ZoneId, string ZoneName);
    private sealed record PlacementRow(long SessionEpoch, string ZoneId, string ZoneName, string State, long? FinalEventSequence, string? CloseReason);
    private sealed record SwitchReceipt(Guid HandoffId, string InputHash, string HandoffPayloadHash,
        Guid SourcePlacementId, long SourceSessionEpoch, string SourceZoneId, string SourceZoneName,
        Guid DestinationPlacementId, long DestinationSessionEpoch, string DestinationZoneId, string DestinationZoneName,
        long FinalEventSequence, string Outcome)
    {
        internal bool Matches(ZonePlacementSwitchRequest request, string inputHash) =>
            Outcome == "Ok" && InputHash == inputHash && HandoffId.ToString("D") == request.HandoffId &&
            HandoffPayloadHash == request.HandoffPayloadHash && SourcePlacementId.ToString("D") == request.Source.PlacementId &&
            SourceSessionEpoch == request.Source.SessionEpoch && SourceZoneId == request.Source.ZoneId && SourceZoneName == request.Source.ZoneName &&
            DestinationPlacementId.ToString("D") == request.Destination.PlacementId && DestinationSessionEpoch == request.Destination.SessionEpoch &&
            DestinationZoneId == request.Destination.ZoneId && DestinationZoneName == request.Destination.ZoneName &&
            FinalEventSequence == request.SourceFinalSequence;
    }
}
