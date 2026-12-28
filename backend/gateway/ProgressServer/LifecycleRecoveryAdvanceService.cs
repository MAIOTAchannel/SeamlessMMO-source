using Npgsql;
using Seamless.Progression;
using Seamless.ZoneProgress;

namespace Seamless.Progress;

/// <summary>Inspects and records lifecycle results while an exact cleanup claim fences ordinary authority.</summary>
internal sealed class LifecycleRecoveryAdvanceService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;
    private readonly LifecycleRecoveryClaimService _claims;

    internal LifecycleRecoveryAdvanceService(ProgressDatabase database, UserCommandDispatcher dispatcher, LifecycleRecoveryClaimService claims) =>
        (_database, _dispatcher, _claims) = (database, dispatcher, claims);

    internal Task<LifecycleRecoveryAdvanceResponse> InspectAsync(LifecycleRecoveryInspectRequest request, CancellationToken ct) =>
        RunAsync(Freeze(request), LifecycleOperation.Inspect, ct);

    internal Task<LifecycleRecoveryAdvanceResponse> AdvanceCloseAsync(LifecycleRecoveryAdvanceCloseRequest request, CancellationToken ct) =>
        RunAsync(Freeze(request), LifecycleOperation.Close, ct);

    internal Task<LifecycleRecoveryAdvanceResponse> AdvanceSwitchAsync(LifecycleRecoveryAdvanceSwitchRequest request, CancellationToken ct) =>
        RunAsync(Freeze(request), LifecycleOperation.Switch, ct);

    internal Task<LifecycleRecoveryAdvanceResponse> PreparedCancelAsync(LifecycleRecoveryPreparedCancelRequest request, CancellationToken ct) =>
        RunAsync(Freeze(request), LifecycleOperation.CancelPrepared, ct);

    private Task<LifecycleRecoveryAdvanceResponse> RunAsync(FrozenRequest request, LifecycleOperation operation, CancellationToken ct)
    {
        if (request.ProtocolVersion != 2 || !LifecycleRecoveryClaimService.ValidLease(request.ExpectedClaim) ||
            !LifecycleRecoveryClaimService.ValidCurrent(request.CurrentRecoveryAuthority) ||
            !LifecycleRecoveryClaimService.TryRecord(request.CurrentAuthorityRecord, out ZoneLifecycleAuthorityRecord? record, out string hash))
            return Task.FromResult(Fail("InvalidInput"));
        if (!RecordMatchesOperation(record!, operation)) return Task.FromResult(Fail("InvalidTransition"));
        return DispatchAsync(request.ExpectedClaim.UserId,
            token => RunInDatabaseAsync(request, record!, hash, operation, token), ct);
    }

    private async Task<LifecycleRecoveryAdvanceResponse> DispatchAsync(string user,
        Func<CancellationToken, Task<LifecycleRecoveryAdvanceResponse>> action, CancellationToken ct) =>
        await _dispatcher.RunAsync(user, "LifecycleRecovery", action, ct) ?? Fail("Busy");

    private async Task<LifecycleRecoveryAdvanceResponse> RunInDatabaseAsync(FrozenRequest request,
        ZoneLifecycleAuthorityRecord record, string hash, LifecycleOperation operation, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection connection = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(ct);
            LifecycleRecoveryClaimAuthorization authorization = await _claims.AuthorizeLifecycleOperationAsync(
                connection, transaction, request.ExpectedClaim, record, hash, request.CurrentRecoveryAuthority, ct);
            if (!authorization.Authorized)
            {
                await transaction.RollbackAsync(ct);
                return Fail(authorization.Outcome);
            }

            LifecycleRecoveryAdvanceResponse result = operation switch
            {
                LifecycleOperation.Inspect => await InspectInDatabaseAsync(connection, transaction, record, ct),
                LifecycleOperation.Close => await CloseInDatabaseAsync(connection, transaction, record, ct),
                LifecycleOperation.Switch => await SwitchInDatabaseAsync(connection, transaction, record, ct),
                LifecycleOperation.CancelPrepared => await CancelPreparedInDatabaseAsync(connection, transaction, record, ct),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };
            if (operation == LifecycleOperation.Inspect || result.Outcome != "Ok" || !result.Mutated)
            {
                await transaction.RollbackAsync(ct);
                return result.WithoutMutation();
            }
            if (!await ProgressRuntimeGate.AllowsAsync(_database, connection, transaction, ct))
            {
                await transaction.RollbackAsync(ct);
                return Fail("Unavailable");
            }
            await transaction.CommitAsync(ct);
            return result.WithoutMutation();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Fail("RecoveryConflict");
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            if (operation != LifecycleOperation.Inspect) _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery);
            return Fail("Unavailable");
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            if (operation != LifecycleOperation.Inspect) _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery);
            return Fail("Unavailable");
        }
    }

    private static async Task<LifecycleRecoveryAdvanceResponse> InspectInDatabaseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ZoneLifecycleAuthorityRecord record, CancellationToken ct)
    {
        PlacementRow? source = await LoadPlacementAsync(connection, transaction, record.OriginalC2.UserId,
            Guid.ParseExact(record.OriginalC2.PlacementId, "D"), ct);
        if (source is null || !Matches(source, record.OriginalC2)) return Fail("LineageMismatch");

        if (record.OperationIntent == ZoneLifecycleOperationIntent.Switch && record.Handoff is not null)
            return await InspectSwitchAsync(connection, transaction, record, source, ct);
        if (record.OperationIntent == ZoneLifecycleOperationIntent.Close)
        {
            if (source.State == "Closed")
                return source.CloseReason == "Sealed" && source.FinalEventSequence == record.Outbox.FinalSequence
                    ? Result("Ok", "RecordedClose", source) : Result("RecoveryConflict", "Conflict", source);
            if (source.State == "Active")
                return LifecycleAlreadyRecorded(record.Phase)
                    ? Result("RecoveryConflict", "MissingCloseResult", source)
                    : Result("Ok", record.Phase == ZoneLifecycleAuthorityPhase.LifecycleIntent ? "PendingClose" : "Active", source);
            return Result("RecoveryRequired", "RecoveryRequired", source);
        }
        if (record.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared)
        {
            if (source.State == "Closed")
                return source.CloseReason == "PreparedCanceled" && source.FinalEventSequence == 0
                    ? Result("Ok", "RecordedPreparedCancel", source) : Result("RecoveryConflict", "Conflict", source);
            return source.State == "Prepared"
                ? LifecycleAlreadyRecorded(record.Phase)
                    ? Result("RecoveryConflict", "MissingPreparedCancelResult", source)
                    : Result("Ok", "PendingPreparedCancel", source)
                : Result("RecoveryRequired", "RecoveryRequired", source);
        }
        if (record.Role == ZoneLifecycleAuthorityRole.TransferPrepared || record.Phase == ZoneLifecycleAuthorityPhase.CommitIntent)
            return Result("RecoveryRequired", "RecoveryRequired", source);
        return source.State == "Active" ? Result("Ok", "Active", source) : Result("RecoveryRequired", "RecoveryRequired", source);
    }

    private static async Task<LifecycleRecoveryAdvanceResponse> InspectSwitchAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, ZoneLifecycleAuthorityRecord record, PlacementRow source, CancellationToken ct)
    {
        ZonePlacementSwitchRequest request = SwitchRequest(record);
        string inputHash = ZonePlacementSwitchCanonical.ComputeSha256(request);
        SwitchReceipt? receipt = await LoadSwitchReceiptAsync(connection, transaction, request.Source.UserId,
            Guid.ParseExact(request.TransferId, "D"), ct);
        if (receipt is not null)
            return receipt.Matches(request, inputHash)
                ? Result("Ok", "RecordedSwitchHistorical", source, null, inputHash)
                : Result("RecoveryConflict", "ConflictingSwitchReceipt", source, null, inputHash);
        PlacementRow? destination = await LoadPlacementAsync(connection, transaction, request.Destination.UserId,
            Guid.ParseExact(request.Destination.PlacementId, "D"), ct);
        if (destination is null || !Matches(destination, record.Handoff!.Destination))
            return Result("RecoveryRequired", "MissingSwitchPartner", source, destination, inputHash);
        if (LifecycleAlreadyRecorded(record.Phase))
            return Result("RecoveryConflict", "MissingSwitchReceipt", source, destination, inputHash);
        if (source.State == "Active" && destination.State == "Prepared")
            return Result("Ok", "PendingSwitch", source, destination, inputHash);
        if (source.State == "Closed" && destination.State == "Active")
            return Result("RecoveryConflict", "MissingSwitchReceipt", source, destination, inputHash);
        return Result("RecoveryRequired", "RecoveryRequired", source, destination, inputHash);
    }

    private static async Task<LifecycleRecoveryAdvanceResponse> CloseInDatabaseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ZoneLifecycleAuthorityRecord record, CancellationToken ct)
    {
        PlacementRow? source = await LoadPlacementAsync(connection, transaction, record.OriginalC2.UserId,
            Guid.ParseExact(record.OriginalC2.PlacementId, "D"), ct);
        if (source is null || !Matches(source, record.OriginalC2)) return Fail("LineageMismatch");
        long final = record.Outbox.FinalSequence;
        if (source.State == "Closed")
            return source.CloseReason == "Sealed" && source.FinalEventSequence == final
                ? Result("Ok", "RecordedClose", source) : Result("RecoveryConflict", "Conflict", source);
        if (source.State != "Active") return Result("RecoveryRequired", "RecoveryRequired", source);
        if (!await CanSealAtAsync(connection, transaction, record.OriginalC2.UserId,
                Guid.ParseExact(record.OriginalC2.PlacementId, "D"), final, ct))
            return Result("FinalSequenceTooLow", "Conflict", source);
        int changed = await ExecuteAsync(connection, transaction,
            "UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=@final,close_reason='Sealed' WHERE user_id=@u AND placement_id=@p AND state='Active';",
            ct, ("final", final), ("u", record.OriginalC2.UserId), ("p", Guid.ParseExact(record.OriginalC2.PlacementId, "D")));
        if (changed != 1) throw new NpgsqlException("Lifecycle source changed while locked.");
        return Result("Ok", "RecordedClose", source with { State = "Closed", FinalEventSequence = final, CloseReason = "Sealed" }, mutated: true);
    }

    private static async Task<LifecycleRecoveryAdvanceResponse> CancelPreparedInDatabaseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ZoneLifecycleAuthorityRecord record, CancellationToken ct)
    {
        PlacementRow? source = await LoadPlacementAsync(connection, transaction, record.OriginalC2.UserId,
            Guid.ParseExact(record.OriginalC2.PlacementId, "D"), ct);
        if (source is null || !Matches(source, record.OriginalC2)) return Fail("LineageMismatch");
        if (source.State == "Closed")
            return source.CloseReason == "PreparedCanceled" && source.FinalEventSequence == 0
                ? Result("Ok", "RecordedPreparedCancel", source) : Result("RecoveryConflict", "Conflict", source);
        if (source.State != "Prepared") return Result("RecoveryRequired", "RecoveryRequired", source);
        long eventCount = await ScalarLongAsync(connection, transaction,
            "SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u AND placement_id=@p;", ct,
            ("u", record.OriginalC2.UserId), ("p", Guid.ParseExact(record.OriginalC2.PlacementId, "D"))) ?? throw new InvalidCastException();
        if (eventCount != 0) return Result("RecoveryConflict", "Conflict", source);
        int changed = await ExecuteAsync(connection, transaction,
            "UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='PreparedCanceled' WHERE user_id=@u AND placement_id=@p AND state='Prepared';",
            ct, ("u", record.OriginalC2.UserId), ("p", Guid.ParseExact(record.OriginalC2.PlacementId, "D")));
        if (changed != 1) throw new NpgsqlException("Prepared lifecycle placement changed while locked.");
        return Result("Ok", "RecordedPreparedCancel", source with { State = "Closed", FinalEventSequence = 0, CloseReason = "PreparedCanceled" }, mutated: true);
    }

    private static async Task<LifecycleRecoveryAdvanceResponse> SwitchInDatabaseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ZoneLifecycleAuthorityRecord record, CancellationToken ct)
    {
        ZonePlacementSwitchRequest request = SwitchRequest(record);
        string inputHash = ZonePlacementSwitchCanonical.ComputeSha256(request);
        SwitchReceipt? receipt = await LoadSwitchReceiptAsync(connection, transaction, request.Source.UserId,
            Guid.ParseExact(request.TransferId, "D"), ct);
        if (receipt is not null)
            return receipt.Matches(request, inputHash)
                ? Result("Ok", "RecordedSwitchHistorical", null, null, inputHash)
                : Result("RecoveryConflict", "ConflictingSwitchReceipt", null, null, inputHash);
        if (!await OriginalRegistrationExistsAsync(connection, transaction, record.OriginalC2, ct))
            return Fail("LineageMismatch");

        PlacementRow? source = await LoadPlacementAsync(connection, transaction, request.Source.UserId,
            Guid.ParseExact(request.Source.PlacementId, "D"), ct);
        PlacementRow? destination = await LoadPlacementAsync(connection, transaction, request.Destination.UserId,
            Guid.ParseExact(request.Destination.PlacementId, "D"), ct);
        if (source is null || destination is null || !Matches(source, record.Handoff!.Source) || !Matches(destination, record.Handoff.Destination))
            return Result("RecoveryRequired", "MissingSwitchPartner", source, destination, inputHash);
        if (source.State == "Closed" && destination.State == "Active")
            return Result("RecoveryConflict", "MissingSwitchReceipt", source, destination, inputHash);
        if (source.State != "Active" || destination.State != "Prepared")
            return Result("RecoveryRequired", "RecoveryRequired", source, destination, inputHash);
        if (!await CanSealAtAsync(connection, transaction, request.Source.UserId,
                Guid.ParseExact(request.Source.PlacementId, "D"), request.SourceFinalSequence, ct))
            return Result("FinalSequenceTooLow", "Conflict", source, destination, inputHash);

        int closed = await ExecuteAsync(connection, transaction,
            "UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=@final,close_reason='Sealed' WHERE user_id=@u AND placement_id=@p AND state='Active';",
            ct, ("final", request.SourceFinalSequence), ("u", request.Source.UserId), ("p", Guid.ParseExact(request.Source.PlacementId, "D")));
        int activated = await ExecuteAsync(connection, transaction,
            "UPDATE trade_proof.player_zone_placement SET state='Active' WHERE user_id=@u AND placement_id=@p AND state='Prepared';",
            ct, ("u", request.Destination.UserId), ("p", Guid.ParseExact(request.Destination.PlacementId, "D")));
        if (closed != 1 || activated != 1) throw new NpgsqlException("Switch placement changed while locked.");
        int recorded = await ExecuteAsync(connection, transaction, """
            INSERT INTO trade_proof.player_zone_switch_result(
              user_id,transfer_id,handoff_id,input_hash,handoff_payload_hash,
              source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
              destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,
              final_event_sequence,outcome)
            VALUES(@u,@transfer,@handoff,@input,@payload,@source,@sourceSession,@sourceZone,@sourceName,
              @destination,@destinationSession,@destinationZone,@destinationName,@final,'Ok');
            """, ct, ("u", request.Source.UserId), ("transfer", Guid.ParseExact(request.TransferId, "D")),
            ("handoff", Guid.ParseExact(request.HandoffId, "D")), ("input", inputHash), ("payload", request.HandoffPayloadHash),
            ("source", Guid.ParseExact(request.Source.PlacementId, "D")), ("sourceSession", request.Source.SessionEpoch),
            ("sourceZone", request.Source.ZoneId), ("sourceName", request.Source.ZoneName),
            ("destination", Guid.ParseExact(request.Destination.PlacementId, "D")), ("destinationSession", request.Destination.SessionEpoch),
            ("destinationZone", request.Destination.ZoneId), ("destinationName", request.Destination.ZoneName),
            ("final", request.SourceFinalSequence));
        if (recorded != 1) throw new NpgsqlException("Switch result was not recorded.");
        return Result("Ok", "RecordedSwitchHistorical",
            source with { State = "Closed", FinalEventSequence = request.SourceFinalSequence, CloseReason = "Sealed" },
            destination with { State = "Active" }, inputHash, true);
    }

    private static bool RecordMatchesOperation(ZoneLifecycleAuthorityRecord record, LifecycleOperation operation)
    {
        if (operation == LifecycleOperation.Inspect) return true;
        if (record.Role != ZoneLifecycleAuthorityRole.Main || record.Phase != ZoneLifecycleAuthorityPhase.LifecycleIntent) return false;
        return operation switch
        {
            LifecycleOperation.Close => record.OperationIntent == ZoneLifecycleOperationIntent.Close &&
                record.Outbox.SealState == ZoneLifecycleOutboxSealState.Sealed && record.Correlations.RetirementId.Length != 0,
            LifecycleOperation.Switch => record.OperationIntent == ZoneLifecycleOperationIntent.Switch && record.Handoff is not null &&
                record.Outbox.SealState == ZoneLifecycleOutboxSealState.Sealed && record.Correlations.RetirementId.Length != 0,
            LifecycleOperation.CancelPrepared => record.OperationIntent == ZoneLifecycleOperationIntent.CancelPrepared &&
                record.RecoveryAction == ZoneLifecycleRecoveryAction.CancelPrepared && record.Outbox.SealState == ZoneLifecycleOutboxSealState.NeverOpened,
            _ => false,
        };
    }

    private static bool LifecycleAlreadyRecorded(ZoneLifecycleAuthorityPhase phase) => phase is
        ZoneLifecycleAuthorityPhase.LifecycleRecorded or ZoneLifecycleAuthorityPhase.RetirementAccepted or
        ZoneLifecycleAuthorityPhase.ReceiptReady or ZoneLifecycleAuthorityPhase.Confirmed;

    private static ZonePlacementSwitchRequest SwitchRequest(ZoneLifecycleAuthorityRecord record) => new()
    {
        Source = PlacementRequest(record.Handoff!.Source), Destination = PlacementRequest(record.Handoff.Destination),
        SourceFinalSequence = record.Outbox.FinalSequence, TransferId = record.Correlations.TransferId,
        HandoffId = record.Correlations.HandoffId, HandoffPayloadHash = record.Correlations.HandoffPayloadHash,
    };

    private static ZonePlacementRequest PlacementRequest(ZoneLifecycleFullC2 c2) => new()
    {
        ProtocolVersion = c2.ProtocolVersion, UserId = c2.UserId, SessionEpoch = c2.SessionEpoch,
        AuthSessionId = c2.AuthSessionId, ConsumerEpoch = c2.ConsumerEpoch, ConsumerClaimId = c2.ConsumerClaimId,
        GatewayInstanceId = c2.GatewayInstanceId, RoutingOwnerFencingToken = c2.RoutingOwnerFencingToken,
        PlacementId = c2.PlacementId, ZoneId = c2.ZoneId, ZoneName = c2.ZoneName,
    };

    private static async Task<bool> OriginalRegistrationExistsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ZoneLifecycleFullC2 original, CancellationToken ct)
    {
        await using NpgsqlCommand command = new("""
            SELECT 1 FROM trade_proof.player_root root
            JOIN trade_proof.session_registration registration
              ON registration.user_id=root.user_id AND registration.auth_session_id=@auth AND registration.session_epoch=@session
            WHERE root.user_id=@u AND root.session_epoch=@session FOR UPDATE OF root,registration;
            """, connection, transaction);
        Add(command, ("auth", Guid.ParseExact(original.AuthSessionId, "D")), ("session", original.SessionEpoch), ("u", original.UserId));
        return await command.ExecuteScalarAsync(ct) is not null and not DBNull;
    }

    private static async Task<PlacementRow?> LoadPlacementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string user, Guid placement, CancellationToken ct)
    {
        await using NpgsqlCommand command = new("SELECT session_epoch,zone_id,zone_name,state,final_event_sequence,close_reason FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p FOR UPDATE;", connection, transaction);
        Add(command, ("u", user), ("p", placement));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new PlacementRow(placement, reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5))
            : null;
    }

    private static async Task<SwitchReceipt?> LoadSwitchReceiptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string user, Guid transfer, CancellationToken ct)
    {
        await using NpgsqlCommand command = new("""
            SELECT handoff_id,input_hash,handoff_payload_hash,source_placement_id,source_session_epoch,source_zone_id,source_zone_name,
              destination_placement_id,destination_session_epoch,destination_zone_id,destination_zone_name,final_event_sequence,outcome
            FROM trade_proof.player_zone_switch_result WHERE user_id=@u AND transfer_id=@transfer FOR UPDATE;
            """, connection, transaction);
        Add(command, ("u", user), ("transfer", transfer));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new SwitchReceipt(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
            reader.GetGuid(3), reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetGuid(7), reader.GetInt64(8),
            reader.GetString(9), reader.GetString(10), reader.GetInt64(11), reader.GetString(12)) : null;
    }

    private static bool Matches(PlacementRow row, ZoneLifecycleFullC2 c2) => row.PlacementId.ToString("D") == c2.PlacementId &&
        row.SessionEpoch == c2.SessionEpoch && row.ZoneId == c2.ZoneId && row.ZoneName == c2.ZoneName;

    private static async Task<bool> CanSealAtAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string user, Guid placement, long final, CancellationToken ct) =>
        (await ScalarLongAsync(connection, transaction,
            "SELECT max(event_sequence) FROM trade_proof.reward_event_result WHERE user_id=@u AND placement_id=@p;",
            ct, ("u", user), ("p", placement)) ?? 0) <= final;

    private static async Task<long?> ScalarLongAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql, CancellationToken ct, params (string, object)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction); Add(command, parameters);
        object? value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : value is long result ? result : throw new InvalidCastException();
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql, CancellationToken ct, params (string, object)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection, transaction); Add(command, parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static void Add(NpgsqlCommand command, params (string, object)[] parameters)
    { foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value); }

    private static FrozenRequest Freeze(LifecycleRecoveryLifecycleRequest? request) => new(
        request?.ProtocolVersion ?? 0, LifecycleRecoveryClaimService.Freeze(request?.ExpectedClaim),
        request?.CurrentAuthorityRecord is null ? [] : (byte[])request.CurrentAuthorityRecord.Clone(),
        LifecycleRecoveryClaimService.Freeze(request?.CurrentRecoveryAuthority));

    private static LifecycleRecoveryAdvanceResponse Result(string outcome, string classification, PlacementRow? source,
        PlacementRow? destination = null, string inputHash = "", bool mutated = false) => new()
    {
        Outcome = outcome, Classification = classification, SourcePlacementId = source?.PlacementId.ToString("D") ?? string.Empty,
        SourceState = source?.State ?? string.Empty, SourceFinalSequence = source?.FinalEventSequence, SourceCloseReason = source?.CloseReason ?? string.Empty,
        DestinationPlacementId = destination?.PlacementId.ToString("D") ?? string.Empty, DestinationState = destination?.State ?? string.Empty,
        SwitchInputSha256 = inputHash, Mutated = mutated,
    };

    private static LifecycleRecoveryAdvanceResponse Fail(string outcome) => new() { Outcome = outcome };

    private enum LifecycleOperation { Inspect, Close, Switch, CancelPrepared }
    private sealed record FrozenRequest(int ProtocolVersion, LifecycleRecoveryClaimLease ExpectedClaim,
        byte[] CurrentAuthorityRecord, LifecycleRecoveryCurrentAuthority CurrentRecoveryAuthority);
    private sealed record PlacementRow(Guid PlacementId, long SessionEpoch, string ZoneId, string ZoneName,
        string State, long? FinalEventSequence, string? CloseReason);
    private sealed record SwitchReceipt(Guid HandoffId, string InputHash, string HandoffPayloadHash,
        Guid SourcePlacementId, long SourceSessionEpoch, string SourceZoneId, string SourceZoneName,
        Guid DestinationPlacementId, long DestinationSessionEpoch, string DestinationZoneId, string DestinationZoneName,
        long FinalEventSequence, string Outcome)
    {
        internal bool Matches(ZonePlacementSwitchRequest request, string inputHash) => Outcome == "Ok" && HandoffId.ToString("D") == request.HandoffId &&
            InputHash == inputHash && HandoffPayloadHash == request.HandoffPayloadHash && SourcePlacementId.ToString("D") == request.Source.PlacementId &&
            SourceSessionEpoch == request.Source.SessionEpoch && SourceZoneId == request.Source.ZoneId && SourceZoneName == request.Source.ZoneName &&
            DestinationPlacementId.ToString("D") == request.Destination.PlacementId && DestinationSessionEpoch == request.Destination.SessionEpoch &&
            DestinationZoneId == request.Destination.ZoneId && DestinationZoneName == request.Destination.ZoneName && FinalEventSequence == request.SourceFinalSequence;
    }
}

internal sealed class LifecycleRecoveryAdvanceResponse : LifecycleRecoveryLifecycleResponse
{
    internal bool Mutated { get; set; }
    internal LifecycleRecoveryAdvanceResponse WithoutMutation() { Mutated = false; return this; }
}
