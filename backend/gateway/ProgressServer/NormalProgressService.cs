using System.Text;
using System.Text.Json;
using GatewayServer;
using Npgsql;
using Seamless.Progression;
using Seamless.Gameplay;

namespace Seamless.Progress;

/// <summary>通常の所持品操作を、取引と共有する player_root/command_epoch 境界で確定する。</summary>
internal sealed class NormalProgressService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;
    private readonly ItemCatalog _catalog;
    private readonly SkillCatalog _skillCatalog;
    private readonly string _catalogFingerprint;
    private readonly PlayerProgressStore _progressStore;
    private readonly ItemAcquisitionAudit? _itemAudit;

    internal NormalProgressService(ProgressDatabase database, UserCommandDispatcher dispatcher, ItemCatalog catalog)
        : this(database, dispatcher, catalog, QuestCatalog.Empty, SkillCatalog.Empty) { }

    internal NormalProgressService(ProgressDatabase database, UserCommandDispatcher dispatcher, ItemCatalog catalog, QuestCatalog questCatalog, SkillCatalog skillCatalog, ItemAcquisitionAudit? itemAudit = null)
    {
        (_database, _dispatcher, _catalog, _skillCatalog) = (database, dispatcher, catalog, skillCatalog);
        _catalogFingerprint = ProgressCatalogBundleFingerprint.Create(catalog, questCatalog, skillCatalog);
        _progressStore = new PlayerProgressStore(questCatalog, skillCatalog, catalog);
        _itemAudit = itemAudit;
    }

    internal async Task<NormalSessionResponse> RegisterSessionAsync(NormalSessionRequest request, CancellationToken ct)
    {
        if (_database.Mode == ProgressRuntimeMode.Canonical)
        {
            if (!IsCanonicalSessionRequest(request)) return Fail("InvalidInput", "Invalid canonical session registration.");
            NormalSessionRequest frozen = Freeze(request);
            return await _dispatcher.RunAsync(frozen.UserId, "NormalSession",
                token => RegisterCanonicalSessionInDatabaseAsync(frozen, token), ct)
                ?? Fail("Busy", "The user queue is full.");
        }
        if (request.ProtocolVersion != 1 || !InputRules.IsUserId(request.UserId) || !InputRules.IsSessionId(request.SessionId) || !HasNoV2Fields(request.AuthSessionId, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken))
            return Fail("InvalidInput", "Invalid normal session registration.");
        NormalSessionRequest proofFrozen = Freeze(request);
        return await _dispatcher.RunAsync(proofFrozen.UserId, "NormalSession",
            token => RegisterSessionInDatabaseAsync(proofFrozen, token), ct)
            ?? Fail("Busy", "The user queue is full.");
    }

    private async Task<NormalSessionResponse> RegisterCanonicalSessionInDatabaseAsync(NormalSessionRequest request, CancellationToken ct)
    {
        try
        {
            Guid auth = Guid.ParseExact(request.AuthSessionId, "D");
            Guid claim = Guid.ParseExact(request.ConsumerClaimId, "D");
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c, t, ct)) return Fail("Unavailable", "Cutover is in progress.");
            await LockGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, request.UserId, ct);
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) return Fail("Unavailable", "Canonical progress cutover is not complete.");
            if (await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ct, ("u", request.UserId)))
            {
                await t.RollbackAsync(ct);
                return Fail("RecoveryRequired", "Lifecycle recovery must complete before registration.");
            }
            Root? root = await LockRootAsync(c, t, request.UserId, ct);
            string sessionId = "auth-v3:" + auth.ToString("D");
            object? legacy = await ScalarObjectAsync(c, t, "SELECT auth_session_id FROM trade_proof.session_registration WHERE user_id=@u AND session_id=@s FOR UPDATE;", ct, ("u", request.UserId), ("s", sessionId));
            if (legacy is DBNull)
            {
                await t.RollbackAsync(ct);
                return Fail("SessionRegistrationConflict", "A legacy registration owns this session identifier.");
            }
            long? known = await ScalarLongAsync(c, t, "SELECT session_epoch FROM trade_proof.session_registration WHERE user_id=@u AND auth_session_id=@a FOR UPDATE;", ct, ("u", request.UserId), ("a", auth));
            if (known.HasValue)
            {
                if (root is null || root.SessionEpoch != known.Value) { await t.RollbackAsync(ct); return Fail("SessionExpired", "The session was superseded."); }
                long consumer = await ClaimConsumerAsync(c, t, request.UserId, auth, known.Value, claim, request.GatewayInstanceId, request.RoutingOwnerFencingToken, ct);
                if (consumer == 0) { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded", "The consumer owner is newer."); }
                RecoveryPlacementHintLookup recovery = await LoadRecoveryPlacementHintAsync(c, t, request.UserId, known.Value, ct);
                if (recovery.IsAmbiguous) { await t.RollbackAsync(ct); return Fail("PlacementDrainRequired", "Retained placement recovery requires an exact active placement."); }
                long e = await GetOrOpenEpochAsync(c, t, request.UserId, root, ct);
                long next = await NextSequenceAsync(c, t, request.UserId, e, ct);
                PlayerSnapshot player = await LoadSnapshotAsync(c, t, request.UserId, ct);
                await t.CommitAsync(ct);
                return new() { Outcome="Ok", SessionEpoch=known.Value, ConsumerEpoch=consumer, CommandEpoch=e, NextSequence=next, CatalogVersion=_catalog.CatalogVersion, CatalogFingerprint=_catalogFingerprint, Player=player, RecoveryPlacementHint=recovery.Hint };
            }
            if (root is null && await HasLegacyProgressAsync(c, t, request.UserId, ct)) { await t.RollbackAsync(ct); return Fail("LegacyMigrationRequired", "Explicit legacy import is required."); }
            if (root is not null && await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.player_zone_placement WHERE user_id=@u AND state IN ('Prepared','Active');", ct, ("u", request.UserId))) { await t.RollbackAsync(ct); return Fail("PlacementDrainRequired", "Open placement must drain first."); }
            int created = await ExecuteAsync(c, t, "INSERT INTO trade_proof.player_root(user_id) VALUES(@u) ON CONFLICT DO NOTHING;", ct, ("u", request.UserId));
            if (created == 1) await SeedNormalUserAsync(c, t, request.UserId, ct);
            root = (await LockRootAsync(c, t, request.UserId, ct))!;
            long? session = await ScalarLongAsync(c, t, "UPDATE trade_proof.player_root SET session_epoch=session_epoch+1 WHERE user_id=@u AND session_epoch<9223372036854775807 RETURNING session_epoch;", ct, ("u", request.UserId));
            if (!session.HasValue) { await t.RollbackAsync(ct); return Fail("LimitExceeded", "Session epoch is exhausted."); }
            await ExecuteAsync(c, t, "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES(@u,@s,@e,@a);", ct, ("u",request.UserId),("s",sessionId),("e",session.Value),("a",auth));
            long consumerEpoch = await ClaimConsumerAsync(c, t, request.UserId, auth, session.Value, claim, request.GatewayInstanceId, request.RoutingOwnerFencingToken, ct);
            if (consumerEpoch == 0) { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded", "The consumer owner is newer."); }
            root = (await LockRootAsync(c, t, request.UserId, ct))!;
            long epoch = await GetOrOpenEpochAsync(c, t, request.UserId, root, ct);
            long nextSequence = await NextSequenceAsync(c, t, request.UserId, epoch, ct);
            PlayerSnapshot snapshot = await LoadSnapshotAsync(c, t, request.UserId, ct);
            await t.CommitAsync(ct);
            return new() { Outcome="Ok", SessionEpoch=session.Value, ConsumerEpoch=consumerEpoch, CommandEpoch=epoch, NextSequence=nextSequence, CatalogVersion=_catalog.CatalogVersion, CatalogFingerprint=_catalogFingerprint, Player=snapshot };
        }
        catch (NpgsqlException exception) { _database.ObserveDatabaseFailure(exception); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.SessionRegistration); return Fail("Unavailable", "The result is unknown; retry the same request."); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.SessionRegistration); return Fail("Unavailable", "The result is unknown; retry the same request."); }
    }

    /// <summary>Returns a discovery hint only when the locked user has exactly one well-formed Active placement.</summary>
    private static async Task<RecoveryPlacementHintLookup> LoadRecoveryPlacementHintAsync(NpgsqlConnection c, NpgsqlTransaction t, string userId, long sessionEpoch, CancellationToken ct)
    {
        await using NpgsqlCommand command = new("SELECT placement_id,session_epoch,zone_id,zone_name,state FROM trade_proof.player_zone_placement WHERE user_id=@u AND state IN ('Prepared','Active') FOR UPDATE;", c, t);
        command.Parameters.AddWithValue("u", userId);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        RecoveryPlacementHint? active = null;
        int count = 0;
        while (await reader.ReadAsync(ct))
        {
            count++;
            string placementId = reader.GetGuid(0).ToString("D");
            long placementSession = reader.GetInt64(1);
            string zoneId = reader.GetString(2);
            string zoneName = reader.GetString(3);
            string state = reader.GetString(4);
            if (state != "Active" || placementSession != sessionEpoch || active is not null ||
                !StrictUtf8AtMost(zoneId, 128) || !StrictUtf8AtMost(zoneName, 128))
                return new RecoveryPlacementHintLookup(null, true);
            active = new RecoveryPlacementHint { State = state, PlacementId = placementId, ZoneId = zoneId, ZoneName = zoneName, SessionEpoch = placementSession };
        }
        return count == 0 ? new RecoveryPlacementHintLookup(null, false) : new RecoveryPlacementHintLookup(active, false);
    }

    private async Task<NormalSessionResponse> RegisterSessionInDatabaseAsync(NormalSessionRequest request, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c, t, ct)) return Fail("Unavailable", "Cutover is in progress.");
            await LockGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, request.UserId, ct);
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
                return Fail("Unavailable", "Canonical progress cutover is not complete.");
            long? known = await ScalarLongAsync(c, t, "SELECT session_epoch FROM trade_proof.session_registration WHERE user_id=@u AND session_id=@s;", ct, ("u", request.UserId), ("s", request.SessionId));
            Root? root = await LockRootAsync(c, t, request.UserId, ct);
            if (known.HasValue)
            {
                if (root is null || root.SessionEpoch != known.Value)
                {
                    await t.RollbackAsync(ct);
                    return Fail("SessionExpired", "The session was superseded.");
                }
                long e = await GetOrOpenEpochAsync(c, t, request.UserId, root, ct);
                long knownNext = await NextSequenceAsync(c, t, request.UserId, e, ct);
                PlayerSnapshot player = await LoadSnapshotAsync(c, t, request.UserId, ct);
                await t.CommitAsync(ct);
                return new NormalSessionResponse { Outcome = "Ok", SessionEpoch = known.Value, CommandEpoch = e, NextSequence = knownNext, CatalogVersion = _catalog.CatalogVersion, CatalogFingerprint = _catalogFingerprint, Player = player };
            }
            if (root is null && await HasLegacyProgressAsync(c, t, request.UserId, ct))
            {
                await t.RollbackAsync(ct);
                return Fail("LegacyMigrationRequired", "Explicit legacy import is required.");
            }
            int created = await ExecuteAsync(c, t, "INSERT INTO trade_proof.player_root(user_id) VALUES(@u) ON CONFLICT DO NOTHING;", ct, ("u", request.UserId));
            if (created == 1) await SeedNormalUserAsync(c, t, request.UserId, ct);
            long session = (await ScalarLongAsync(c, t, "UPDATE trade_proof.player_root SET session_epoch=session_epoch+1 WHERE user_id=@u RETURNING session_epoch;", ct, ("u", request.UserId)))!.Value;
            await ExecuteAsync(c, t, "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES(@u,@s,@e);", ct, ("u", request.UserId), ("s", request.SessionId), ("e", session));
            root = (await LockRootAsync(c, t, request.UserId, ct))!;
            long epoch = await GetOrOpenEpochAsync(c, t, request.UserId, root, ct);
            long next = await NextSequenceAsync(c, t, request.UserId, epoch, ct);
            PlayerSnapshot snapshot = await LoadSnapshotAsync(c, t, request.UserId, ct);
            await t.CommitAsync(ct);
            return new NormalSessionResponse { Outcome = "Ok", SessionEpoch = session, CommandEpoch = epoch, NextSequence = next, CatalogVersion = _catalog.CatalogVersion, CatalogFingerprint = _catalogFingerprint, Player = snapshot };
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.SessionRegistration);
            return Fail("Unavailable", "The result is unknown; retry the same request.");
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.SessionRegistration);
            return Fail("Unavailable", "The result is unknown; retry the same request.");
        }
    }

    internal async Task<PlayerQueryResponse> QueryAsync(PlayerQueryRequest request, CancellationToken ct)
    {
        if ((_database.Mode == ProgressRuntimeMode.Canonical ? !IsCanonicalQueryRequest(request) : request.ProtocolVersion != 1 || !HasNoV2ConsumerFields(request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken)) || request.QueryKind != "Player" || !InputRules.IsUserId(request.UserId))
            return new PlayerQueryResponse { Outcome = "InvalidInput" };
        PlayerQueryRequest frozen = Freeze(request);
        return await _dispatcher.RunAsync(frozen.UserId, "NormalQuery",
            token => QueryInDatabaseAsync(frozen, token), ct)
            ?? new PlayerQueryResponse { Outcome = "Busy" };
    }

    private async Task<PlayerQueryResponse> QueryInDatabaseAsync(PlayerQueryRequest request, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c, t, ct)) return new PlayerQueryResponse { Outcome = "Unavailable" };
            await LockGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, request.UserId, ct);
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
                return new PlayerQueryResponse { Outcome = "Unavailable" };
            Root? root = await LockRootAsync(c, t, request.UserId, ct);
            if (root is null || root.SessionEpoch != request.SessionEpoch)
            {
                await t.RollbackAsync(ct);
                return new PlayerQueryResponse { Outcome = "SessionExpired" };
            }
            if (_database.Mode == ProgressRuntimeMode.Canonical && !await IsCurrentConsumerAsync(c, t, request.UserId, request.SessionEpoch, request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken, ct))
            {
                await t.RollbackAsync(ct);
                return new PlayerQueryResponse { Outcome = "ConsumerSuperseded" };
            }
            PlayerSnapshot player = await LoadSnapshotAsync(c, t, request.UserId, ct);
            await t.CommitAsync(ct);
            return new PlayerQueryResponse { Outcome = "Ok", Player = player, CatalogVersion = _catalog.CatalogVersion, CatalogFingerprint = _catalogFingerprint };
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            return new PlayerQueryResponse { Outcome = "Unavailable" };
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            return new PlayerQueryResponse { Outcome = "Unavailable" };
        }
    }

    internal async Task<NormalProgressResponse> ExecuteAsync(NormalProgressCommandEnvelope envelope, CancellationToken ct)
    {
        if (!IsValid(envelope))
            return Response("InvalidInput", false, envelope.Command?.CommandEpoch ?? 0, envelope.Command?.Sequence ?? 0, 0, "Invalid normal command.");
        NormalProgressCommandEnvelope frozen = Freeze(envelope);
        NormalProgressResponse? result = await _dispatcher.RunAsync(frozen.UserId, frozen.Command.Operation, token => ExecuteInDatabaseAsync(frozen, token), ct);
        return result ?? Response("Busy", false, frozen.Command.CommandEpoch, frozen.Command.Sequence, 0, "The user queue is full.");
    }

    /// <summary>
    /// Reads the terminal result for an old Gather command after a newer consumer has fenced it.
    /// This path deliberately does not call ExecuteAsync or create any normal-command state.
    /// </summary>
    internal async Task<NormalProgressRecordedQueryResponse> ReplayRecordedAsync(NormalProgressRecordedQueryRequest request, CancellationToken ct)
    {
        if (!IsValidRecordedQuery(request))
            return RecordedQueryFail("InvalidInput", "Invalid recorded normal command query.");
        NormalProgressRecordedQueryRequest frozen = Freeze(request);
        NormalProgressRecordedQueryResponse? result = await _dispatcher.RunAsync(frozen.UserId, "RecordedCommand",
            token => ReplayRecordedInDatabaseAsync(frozen, token), ct);
        return result ?? RecordedQueryFail("Busy", "The user queue is full.");
    }

    /// <summary>
    /// Reads an already-recorded Gather result inside the lifecycle caller's locked transaction.
    /// The stored player snapshot is validated as part of the canonical payload but is never returned as publication evidence.
    /// </summary>
    internal async Task<LifecycleRecoveryGatherResponse> ReadLifecycleRecoveredGatherAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string userId,
        string permitId, long commandEpoch, long sequence, string expectedHash, CancellationToken ct)
    {
        Stored? stored = await LoadLifecycleRecoveredNormalResultAsync(connection, transaction, userId, commandEpoch, sequence, ct);
        if (stored is null)
            return new LifecycleRecoveryGatherResponse
            {
                Outcome = "NotRecorded", PermitId = permitId, CommandEpoch = commandEpoch,
                Sequence = sequence, CommandInputHash = expectedHash,
            };
        if (stored.Hash != expectedHash || stored.Operation != "Gather")
            return new LifecycleRecoveryGatherResponse
            {
                Outcome = "IdempotencyConflict", PermitId = permitId, CommandEpoch = commandEpoch,
                Sequence = sequence, CommandInputHash = expectedHash,
            };
        var identity = new NormalProgressCommand { CommandEpoch = commandEpoch, Sequence = sequence, Operation = "Gather" };
        NormalProgressResponse response = Deserialize(stored, userId, identity);
        return new LifecycleRecoveryGatherResponse
        {
            Outcome = "Recorded", PermitId = permitId, CommandEpoch = commandEpoch,
            Sequence = sequence, CommandInputHash = expectedHash, RecordedOutcome = response.Outcome,
        };
    }

    /// <summary>Reads a retained Gather result without receiving or reconstructing the original command body.</summary>
    internal async Task<NormalProgressRecordedQueryResponse> ReplayRecoveredGatherAsync(NormalProgressRecoveredGatherQueryRequest request, CancellationToken ct)
    {
        if (!IsValidRecoveredGatherQuery(request)) return RecordedQueryFail("InvalidInput", "Invalid recovered Gather query.");
        NormalProgressRecoveredGatherQueryRequest frozen = Freeze(request);
        NormalProgressRecordedQueryResponse? result = await _dispatcher.RunAsync(frozen.UserId, "RecoveredGather",
            token => ReplayRecoveredGatherInDatabaseAsync(frozen, token), ct);
        return result ?? RecordedQueryFail("Busy", "The user queue is full.");
    }

    private async Task<NormalProgressRecordedQueryResponse> ReplayRecoveredGatherInDatabaseAsync(NormalProgressRecoveredGatherQueryRequest request, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await LockGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, request.UserId, ct);
            Root? root = await LockRootAsync(c, t, request.UserId, ct);
            if (root is null || root.SessionEpoch != request.CurrentSessionEpoch) { await t.RollbackAsync(ct); return RecordedQueryFail("SessionExpired", "The current session is expired."); }
            if (!await IsCurrentConsumerForUpdateAsync(c, t, request.UserId, request.CurrentSessionEpoch, request.CurrentAuthSessionId,
                    request.CurrentConsumerEpoch, request.CurrentConsumerClaimId, request.CurrentGatewayInstanceId, request.CurrentRoutingOwnerFencingToken, ct) ||
                request.CurrentConsumerEpoch <= request.OriginalConsumerEpoch || request.OriginalSessionEpoch != request.CurrentSessionEpoch ||
                request.OriginalAuthSessionId != request.CurrentAuthSessionId)
            { await t.RollbackAsync(ct); return RecordedQueryFail("ConsumerSuperseded", "The original consumer is not proven superseded."); }
            Placement? placement = await LockActivePlacementAsync(c, t, request.UserId, request.PlacementId, ct);
            if (placement is null || placement.SessionEpoch != request.PlacementSessionEpoch || placement.SessionEpoch != request.CurrentSessionEpoch ||
                placement.ZoneId != request.ZoneId || placement.ZoneName != request.ZoneName)
            { await t.RollbackAsync(ct); return RecordedQueryFail("InvalidPlacement", "The active placement is not exact."); }
            if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return RecordedQueryFail("Unavailable", "Canonical progress cutover is not complete."); }
            Stored? stored = await LoadNormalResultAsync(c, t, request.UserId, request.CommandEpoch, request.Sequence, ct);
            if (stored is null) { await t.CommitAsync(ct); return RecordedQueryFail("NotRecorded", "The normal command is not recorded."); }
            if (stored.Hash != request.CommandInputHash || stored.Operation != "Gather") { await t.RollbackAsync(ct); return RecordedQueryFail("IdempotencyConflict", "The sequence has different input."); }
            var identity = new NormalProgressCommand { CommandEpoch = request.CommandEpoch, Sequence = request.Sequence, Operation = "Gather" };
            NormalProgressResponse response = Deserialize(stored, request.UserId, identity);
            await t.CommitAsync(ct);
            return new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = response };
        }
        catch (NpgsqlException exception) { _database.ObserveDatabaseFailure(exception); return RecordedQueryFail("Unavailable", "The result is unknown; retry the recovered Gather query."); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return RecordedQueryFail("Unavailable", "The recovered Gather result is unavailable."); }
    }

    private async Task<NormalProgressRecordedQueryResponse> ReplayRecordedInDatabaseAsync(NormalProgressRecordedQueryRequest request, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await LockGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, request.UserId, ct);
            Root? root = await LockRootAsync(c, t, request.UserId, ct);
            if (root is null || root.SessionEpoch != request.CurrentSessionEpoch)
            {
                await t.RollbackAsync(ct);
                return RecordedQueryFail("SessionExpired", "The current session is expired.");
            }
            if (!await IsCurrentConsumerForUpdateAsync(c, t, request.UserId, request.CurrentSessionEpoch,
                    request.CurrentAuthSessionId, request.CurrentConsumerEpoch, request.CurrentConsumerClaimId,
                    request.CurrentGatewayInstanceId, request.CurrentRoutingOwnerFencingToken, ct) ||
                request.CurrentConsumerEpoch <= request.OriginalConsumerEpoch ||
                request.OriginalSessionEpoch > request.CurrentSessionEpoch)
            {
                await t.RollbackAsync(ct);
                return RecordedQueryFail("ConsumerSuperseded", "The original consumer is not proven superseded.");
            }
            if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
            {
                await t.RollbackAsync(ct);
                return RecordedQueryFail("Unavailable", "Canonical progress cutover is not complete.");
            }
            Stored? stored = await LoadNormalResultAsync(c, t, request.UserId, request.Command.CommandEpoch, request.Command.Sequence, ct);
            if (stored is null)
            {
                await t.CommitAsync(ct);
                return RecordedQueryFail("NotRecorded", "The normal command is not recorded.");
            }
            if (stored.Hash != NormalProgressCommandHash.Compute(request.Command) || stored.Operation != "Gather")
            {
                await t.RollbackAsync(ct);
                return RecordedQueryFail("IdempotencyConflict", "The sequence has different input.");
            }
            NormalProgressResponse response = Deserialize(stored, request.UserId, request.Command);
            await t.CommitAsync(ct);
            return new NormalProgressRecordedQueryResponse { Outcome = "Recorded", RecordedResponse = response };
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            return RecordedQueryFail("Unavailable", "The result is unknown; retry the recorded query.");
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            return RecordedQueryFail("Unavailable", "The recorded result is unavailable.");
        }
    }

    private async Task<NormalProgressResponse> ExecuteInDatabaseAsync(NormalProgressCommandEnvelope envelope, CancellationToken ct)
    {
        NormalProgressCommand command = envelope.Command;
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await LockGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, envelope.UserId, ct);
            Root? root = await LockRootAsync(c, t, envelope.UserId, ct);
            if (root is null || root.SessionEpoch != envelope.SessionEpoch)
            {
                await t.RollbackAsync(ct);
                return Response("SessionExpired", false, command.CommandEpoch, command.Sequence, 0, "Session is expired.");
            }
            if (_database.Mode == ProgressRuntimeMode.Canonical && !await IsCurrentConsumerAsync(c, t, envelope.UserId, envelope.SessionEpoch, envelope.AuthSessionId, envelope.ConsumerEpoch, envelope.ConsumerClaimId, envelope.GatewayInstanceId, envelope.RoutingOwnerFencingToken, ct))
            {
                await t.RollbackAsync(ct);
                return Response("ConsumerSuperseded", false, command.CommandEpoch, command.Sequence, root.Revision, "The consumer owner is newer.");
            }
            if (root.CurrentEpoch != command.CommandEpoch)
            {
                await t.RollbackAsync(ct);
                return Response("CommandEpochExpired", false, command.CommandEpoch, command.Sequence, root.Revision, "Open the current epoch.");
            }
            Epoch? epoch = await LockEpochAsync(c, t, envelope.UserId, command.CommandEpoch, ct);
            if (epoch is null || epoch.Closed || epoch.Expired)
            {
                await t.RollbackAsync(ct);
                return Response("CommandEpochExpired", false, command.CommandEpoch, command.Sequence, root.Revision, "Command epoch is closed.");
            }
            string hash = NormalProgressCommandHash.Compute(command);
            Stored? stored = await LoadNormalResultAsync(c, t, envelope.UserId, command.CommandEpoch, command.Sequence, ct);
            if (stored is not null)
            {
                await t.CommitAsync(ct);
                return stored.Hash == hash
                    ? Deserialize(stored, envelope.UserId, command)
                    : Response("IdempotencyConflict", false, command.CommandEpoch, epoch.LastSequence + 1, root.Revision, "Sequence already has different input.");
            }
            if (await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.command_result WHERE user_id=@u AND epoch=@e AND sequence=@s;", ct, ("u", envelope.UserId), ("e", command.CommandEpoch), ("s", command.Sequence))) { await t.RollbackAsync(ct); return Response("IdempotencyConflict", false, command.CommandEpoch, epoch.LastSequence + 1, root.Revision, "Trade consumed this sequence."); }
            if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
                return Response("Unavailable", false, command.CommandEpoch, command.Sequence, root.Revision, "Canonical progress cutover is not complete.");
            if (command.Sequence != epoch.LastSequence + 1)
            {
                await t.RollbackAsync(ct);
                return Response("SequenceOutOfOrder", false, command.CommandEpoch, epoch.LastSequence + 1, root.Revision, "Use the next sequence.");
            }
            if (!await ProgressInvalidationService.HasCapacityAsync(c, t, envelope.UserId, ct))
                return Response("OutboxBackpressure", false, command.CommandEpoch, command.Sequence, root.Revision, "Refresh and acknowledge the committed snapshot before retrying.");
            if (command.ExpectedProgressRevision != root.Revision)
                return await RecordRejectedAsync(c, t, envelope.UserId, command, hash, epoch.LastSequence + 1, root.Revision, "StaleRevision", "Saved revision differs.", ct);
            if (!_dispatcher.TryAcceptMutation(envelope.UserId, command.Operation))
            {
                await t.RollbackAsync(ct);
                return Response("Busy", false, command.CommandEpoch, command.Sequence, root.Revision, "Rate limit exceeded.");
            }
            if (root.Revision == long.MaxValue)
                return await RecordRejectedAsync(c, t, envelope.UserId, command, hash, epoch.LastSequence + 1, root.Revision, "LimitExceeded", "Command rejected.", ct);
            CanonicalProgressState state = await LoadStateForUpdateAsync(c, t, envelope.UserId, ct);
            var previousItems = _itemAudit is null ? null : ItemAcquisitionAudit.TryTotals(state);
            PlayerProgressAggregate? aggregate = await _progressStore.LoadAsync(c, t, envelope.UserId, ct);
            if (aggregate is null)
                throw CatalogFailure("Canonical normal progress rows do not match the active catalogs.");
            if (command.Operation == "Gather" && StarterTownGameplayCatalog.IsEnabled() &&
                !await HasValidStarterTownGatherPlacementAsync(c, t, envelope.UserId, envelope.SessionEpoch, command.GatherNodeId, ct))
                return await RecordRejectedAsync(c, t, envelope.UserId, command, hash, epoch.LastSequence + 1,
                    root.Revision, "InvalidState", "Gather node does not belong to the active placement.", ct);
            if (command.Operation == "Gather" && await ExistsAsync(c, t,
                "SELECT 1 FROM trade_proof.player_gather_cooldown WHERE user_id=@u AND gather_node_id=@n AND next_available_at>clock_timestamp();",
                ct, ("u", envelope.UserId), ("n", command.GatherNodeId)))
                return await RecordRejectedAsync(c, t, envelope.UserId, command, hash, epoch.LastSequence + 1,
                    root.Revision, "Cooldown", "Gathering is on cooldown.", ct);

            HashSet<string> changed = new(StringComparer.Ordinal);
            string? rejection;
            (QuestObjectiveKind Kind, string TargetId)? progressionEvent = ResolveProgressionEvent(command, state);
            try
            {
                if (IsAggregateOperation(command.Operation))
                {
                    CanonicalOperationResult aggregateResult = aggregate.ApplyNormal(command, inventoryEvidence: state);
                    rejection = aggregateResult.Changed ? null : aggregateResult.Outcome;
                    changed.UnionWith(aggregateResult.ChangedDomains);
                }
                else
                {
                    rejection = state.Gold is < 0 or > ProgressOptions.MaxGold
                        ? "LimitExceeded"
                        : Apply(command, state, out changed);
                }
            }
            catch (OverflowException)
            {
                rejection = "LimitExceeded";
            }
            if (rejection is not null)
                return await RecordRejectedAsync(c, t, envelope.UserId, command, hash, epoch.LastSequence + 1, root.Revision, rejection, "Command rejected.", ct);
            long revision = checked(root.Revision + 1);
            if (IsAggregateOperation(command.Operation))
                await _progressStore.SaveAsync(c, t, envelope.UserId, aggregate, ct);
            else
            {
                await SaveStateAsync(c, t, envelope.UserId, state, ct);
                // 採取・合成・装備の成功はクエスト目的にも数える。inventory 行と同じ transaction で quest 行を確定する。
                if (progressionEvent is (QuestObjectiveKind kind, string targetId) &&
                    aggregate.ApplyProgressionEvent(kind, targetId).Changed)
                {
                    await _progressStore.SaveAsync(c, t, envelope.UserId, aggregate, ct);
                    changed.Add("Quest");
                }
            }
            string? discoveredItem = null;
            if (command.Operation == "Craft" && _catalog.TryGetRecipe(command.RecipeId, out RecipeDefinition recipe))
                discoveredItem = recipe.ResultItemId;
            if (command.Operation == "Gather")
            {
                CanonicalProgressEngine.TryResolveGatherNode(command.GatherNodeId, out discoveredItem);
                await ExecuteAsync(c, t,
                    "DELETE FROM trade_proof.player_gather_cooldown WHERE user_id=@u AND next_available_at<=clock_timestamp();",
                    ct, ("u", envelope.UserId));
                await ExecuteAsync(c, t,
                    "INSERT INTO trade_proof.player_gather_cooldown(user_id,gather_node_id,next_available_at) VALUES(@u,@n,clock_timestamp()+interval '2 seconds') ON CONFLICT(user_id,gather_node_id) DO UPDATE SET next_available_at=EXCLUDED.next_available_at;",
                    ct, ("u", envelope.UserId), ("n", command.GatherNodeId));
            }
            if (discoveredItem is not null && _catalog.TryGet(discoveredItem, out ItemDefinition discovered))
            {
                int inserted = await ExecuteAsync(c, t,
                    "INSERT INTO trade_proof.player_discovered_item(user_id,item_definition_id,definition_version) VALUES(@u,@i,@v) ON CONFLICT DO NOTHING;",
                    ct, ("u", envelope.UserId), ("i", discovered.Id), ("v", discovered.DefinitionVersion));
                if (inserted != 0)
                    changed.Add("Compendium");
            }
            await ExecuteAsync(c, t, "UPDATE trade_proof.player_root SET progress_revision=@r WHERE user_id=@u; UPDATE trade_proof.command_epoch SET last_sequence=@s WHERE user_id=@u AND epoch=@e;", ct, ("r", revision), ("u", envelope.UserId), ("s", command.Sequence), ("e", command.CommandEpoch));
            PlayerSnapshot player = await LoadSnapshotAsync(c, t, envelope.UserId, ct);
            NormalProgressResponse response = new() { Outcome = "Ok", Recorded = true, CommandEpoch = command.CommandEpoch, NextSequence = command.Sequence + 1, ProgressRevision = revision, ChangedDomains = changed.OrderBy(x => x, StringComparer.Ordinal).ToArray(), Player = player };
            await SaveNormalResultAsync(c, t, envelope.UserId, command, hash, response, ct);
            await ProgressInvalidationService.EnqueueAsync(c, t, envelope.UserId, revision, command.Operation, null, ct);
            await t.CommitAsync(ct);
            if (_itemAudit is not null && previousItems is not null)
                _itemAudit.WriteNormalCommand(envelope.UserId, command.CommandEpoch, command.Sequence, revision, previousItems, state);
            return response;
        }
        catch (NpgsqlException exception)
        {
            _database.ObserveDatabaseFailure(exception);
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.NormalCommand);
            return Response("Unavailable", false, command.CommandEpoch, command.Sequence, 0, "The result is unknown; retry the same command.");
        }
        catch (InvalidCastException)
        {
            _database.MarkSchemaInvalid();
            _database.SaveMetrics.RecordFailure(ProgressSaveOperation.NormalCommand);
            return Response("Unavailable", false, command.CommandEpoch, command.Sequence, 0, "The result is unknown; retry the same command.");
        }
    }

    private string? Apply(NormalProgressCommand command, CanonicalProgressState state, out HashSet<string> changed)
    {
        CanonicalOperationResult native = CanonicalProgressEngine.ApplyInventory(command, state, _catalog);
        changed = new HashSet<string>(native.ChangedDomains, StringComparer.Ordinal);
        return native.Changed ? null : native.Outcome;
    }

    private async Task SeedNormalUserAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        await PlayerProgressStore.SeedNewUserDomainsAsync(c, t, user, _skillCatalog, ct);
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.wallet(user_id,balance) VALUES(@u,@g);", ct, ("u", user), ("g", _catalog.StartingGold));
        int slot = 0;
        foreach (StartingItem item in _catalog.StartingItems)
        {
            if (!_catalog.TryGet(item.ItemId, out ItemDefinition definition) || item.Count > definition.MaxStack)
                throw new InvalidOperationException("Starting catalog inventory is invalid.");

            await ExecuteAsync(c, t,
                "INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@id,@u,@s,@i,@v,@q);",
                ct,
                ("id", Guid.NewGuid()), ("u", user), ("s", slot++), ("i", item.ItemId), ("v", definition.DefinitionVersion), ("q", item.Count));
        }
    }
    private async Task<CanonicalProgressState> LoadStateForUpdateAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        CanonicalProgressState result = new();
        long? gold = await ScalarLongAsync(c, t, "SELECT balance FROM trade_proof.wallet WHERE user_id=@u FOR UPDATE;", ct, ("u", user));
        if (!gold.HasValue)
            throw CatalogFailure("Wallet row is missing for the canonical player root.");
        result.Gold = gold.Value;
        await using (NpgsqlCommand cmd = new("SELECT stack_id,slot_no,item_definition_id,definition_version,quantity FROM trade_proof.inventory_stack WHERE user_id=@u ORDER BY slot_no FOR UPDATE;", c, t))
        {
            cmd.Parameters.AddWithValue("u", user);
            await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                result.Inventory.Add(new CanonicalStack(r.GetGuid(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetInt64(4)));
        }
        await using (NpgsqlCommand cmd = new("SELECT equipment_slot,stack_id,item_definition_id,definition_version FROM trade_proof.player_equipment WHERE user_id=@u FOR UPDATE;", c, t))
        {
            cmd.Parameters.AddWithValue("u", user);
            await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                result.Equipment[r.GetInt16(0)] = new CanonicalEquipment(r.GetGuid(1), r.GetString(2), r.GetInt32(3));
        }
        ValidateInventoryState(result);
        return result;
    }
    private async Task SaveStateAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CanonicalProgressState state, CancellationToken ct)
    {
        ValidateInventoryState(state);
        await ExecuteAsync(c, t, "DELETE FROM trade_proof.player_equipment WHERE user_id=@u; DELETE FROM trade_proof.inventory_stack WHERE user_id=@u; UPDATE trade_proof.wallet SET balance=@g WHERE user_id=@u;", ct, ("u", user), ("g", state.Gold));
        foreach (CanonicalStack stack in state.Inventory)
            await ExecuteAsync(c, t, "INSERT INTO trade_proof.inventory_stack(stack_id,user_id,slot_no,item_definition_id,definition_version,quantity) VALUES(@id,@u,@s,@i,@v,@q);", ct, ("id", stack.StackId), ("u", user), ("s", stack.Slot), ("i", stack.ItemId), ("v", stack.DefinitionVersion), ("q", stack.Quantity));
        foreach ((int slot, CanonicalEquipment item) in state.Equipment)
            await ExecuteAsync(c, t, "INSERT INTO trade_proof.player_equipment(user_id,equipment_slot,stack_id,item_definition_id,definition_version) VALUES(@u,@s,@id,@i,@v);", ct, ("u", user), ("s", slot), ("id", item.StackId), ("i", item.ItemId), ("v", item.DefinitionVersion));
    }
    private void ValidateInventoryState(CanonicalProgressState state)
    {
        if (state.Gold is < 0 or > ProgressOptions.MaxGold || state.Inventory.Select(x => x.StackId).Concat(state.Equipment.Values.Select(x => x.StackId)).Distinct().Count() != state.Inventory.Count + state.Equipment.Count)
            throw CatalogFailure("Stack identity exists in inventory and equipment.");
        foreach (CanonicalStack row in state.Inventory)
            if (!CatalogStateValidation.IsValidStack(_catalog, row.ItemId, row.DefinitionVersion, row.Quantity, row.Slot))
                throw CatalogFailure("Inventory does not match the active catalog.");
        foreach ((int slot, CanonicalEquipment e) in state.Equipment)
            if (slot is < 0 or > 2 || !_catalog.TryGet(e.ItemId, out ItemDefinition def) ||
                def.Category != ItemCategory.Equipment || def.DefinitionVersion != e.DefinitionVersion ||
                def.EquipSlot is null || (int)def.EquipSlot.Value != slot)
                throw CatalogFailure("Equipment does not match the active catalog.");
    }
    internal async Task<PlayerSnapshot> LoadSnapshotAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        long? revision = await ScalarLongAsync(c, t, "SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", ct, ("u", user));
        if (!revision.HasValue)
            throw SchemaFailure("Canonical player root is missing for the snapshot.");
        CanonicalProgressState state = await LoadStateForUpdateAsync(c, t, user, ct);
        PlayerProgressAggregate? aggregate = await _progressStore.LoadAsync(c, t, user, ct);
        if (aggregate is null)
            throw CatalogFailure("Canonical normal progress rows do not match the active catalogs.");
        CanonicalProgressState progress = aggregate.Export();
        return new PlayerSnapshot
        {
            UserId = user,
            ProgressRevision = revision.Value,
            Gold = state.Gold,
            CatalogVersion = _catalog.CatalogVersion,
            CatalogFingerprint = _catalogFingerprint,
            DiscoveredItems = progress.DiscoveredItems.Select(item => new ProgressDiscoveredItem { ItemId = item.ItemId, DefinitionVersion = item.DefinitionVersion }).ToArray(),
            Status = new ProgressStatusSnapshot { Level = progress.Status.Level, Experience = progress.Status.ExperienceWithinLevel, UnspentSkillPoints = progress.Status.UnspentSkillPoints, CharacterClass = progress.Status.CharacterClass },
            ClaimedExperience = progress.ClaimedExperience,
            Quests = progress.Quests.Values.OrderBy(quest => quest.QuestId, StringComparer.Ordinal).Select(quest => new ProgressQuestSnapshot { QuestId = quest.QuestId, Status = quest.Status, ObjectiveCounts = quest.ObjectiveCounts.ToArray() }).ToArray(),
            LearnedSkillIds = progress.LearnedSkills.OrderBy(skill => skill, StringComparer.Ordinal).ToArray(),
            SkillLoadout = progress.SkillLoadout.ToArray(),
            EnemyKills = progress.EnemyKills.OrderBy(kill => kill.Key, StringComparer.Ordinal).Select(kill => new ProgressEnemyKillCount { EnemyId = kill.Key, Count = kill.Value }).ToArray(),
            Inventory = state.Inventory.OrderBy(x => x.Slot).Select(x => new ProgressInventoryStack
            {
                StackId = x.StackId.ToString(), Slot = x.Slot, ItemId = x.ItemId,
                DefinitionVersion = x.DefinitionVersion, Quantity = x.Quantity
            }).ToArray(),
            Equipment = state.Equipment.OrderBy(x => x.Key).Select(x => new ProgressEquipmentStack
            {
                EquipmentSlot = x.Key, StackId = x.Value.StackId.ToString(),
                ItemId = x.Value.ItemId, DefinitionVersion = x.Value.DefinitionVersion
            }).ToArray()
        };
    }
    private async Task<NormalProgressResponse> RecordRejectedAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, NormalProgressCommand command, string hash, long next, long revision, string outcome, string message, CancellationToken ct)
    {
        NormalProgressResponse response = Response(outcome, true, command.CommandEpoch, command.Sequence + 1, revision, message);
        await ExecuteAsync(c, t, "UPDATE trade_proof.command_epoch SET last_sequence=@s WHERE user_id=@u AND epoch=@e;", ct, ("s", command.Sequence), ("u", user), ("e", command.CommandEpoch));
        await SaveNormalResultAsync(c, t, user, command, hash, response, ct);
        await t.CommitAsync(ct);
        return response;
    }
    private bool IsValid(NormalProgressCommandEnvelope envelope)
    {
        NormalProgressCommand? command = envelope.Command;
        return (_database.Mode == ProgressRuntimeMode.Canonical ? IsCanonicalEnvelope(envelope) : envelope.ProtocolVersion == 1 && HasNoV2ConsumerFields(envelope.AuthSessionId, envelope.ConsumerEpoch, envelope.ConsumerClaimId, envelope.GatewayInstanceId, envelope.RoutingOwnerFencingToken)) && InputRules.IsUserId(envelope.UserId) &&
            envelope.SessionEpoch > 0 && command is not null && command.CommandEpoch > 0 &&
            command.Sequence is > 0 and < long.MaxValue && command.ExpectedProgressRevision >= 0 &&
            new[] { "UseItem", "DiscardItem", "Craft", "Gather", "Equip", "Unequip", "Buy", "Sell", "SetCharacterClass", "AcceptQuest", "AbandonQuest", "ClaimQuestReward", "UnlockSkill", "AssignSkillLoadout" }
                .Contains(command.Operation, StringComparer.Ordinal) &&
            new[] { command.ItemId, command.RecipeId, command.QuestId, command.SkillId, command.GatherNodeId }
                .All(value => value is not null && Encoding.UTF8.GetByteCount(value) <= 128);
    }
    private static bool IsValidRecordedQuery(NormalProgressRecordedQueryRequest? request)
    {
        NormalProgressCommand? command = request?.Command;
        return request is not null && request.ProtocolVersion == 2 && InputRules.IsUserId(request.UserId) &&
            IsCanonicalAuthority(request.CurrentSessionEpoch, request.CurrentAuthSessionId, request.CurrentConsumerEpoch,
                request.CurrentConsumerClaimId, request.CurrentGatewayInstanceId, request.CurrentRoutingOwnerFencingToken) &&
            IsCanonicalAuthority(request.OriginalSessionEpoch, request.OriginalAuthSessionId, request.OriginalConsumerEpoch,
                request.OriginalConsumerClaimId, request.OriginalGatewayInstanceId, request.OriginalRoutingOwnerFencingToken) &&
            command is not null && command.Operation == "Gather" && command.CommandEpoch > 0 &&
            command.Sequence is > 0 and < long.MaxValue && command.ExpectedProgressRevision >= 0 &&
            command.GatherNodeId is not null && Encoding.UTF8.GetByteCount(command.GatherNodeId) <= 128 &&
            new[] { command.ItemId, command.RecipeId, command.QuestId, command.SkillId }
                .All(value => value is not null && Encoding.UTF8.GetByteCount(value) <= 128);
    }
    private static bool IsValidRecoveredGatherQuery(NormalProgressRecoveredGatherQueryRequest? request) => request is not null && request.ProtocolVersion == 2 &&
        InputRules.IsUserId(request.UserId) && IsCanonicalAuthority(request.CurrentSessionEpoch, request.CurrentAuthSessionId, request.CurrentConsumerEpoch,
            request.CurrentConsumerClaimId, request.CurrentGatewayInstanceId, request.CurrentRoutingOwnerFencingToken) &&
        IsCanonicalAuthority(request.OriginalSessionEpoch, request.OriginalAuthSessionId, request.OriginalConsumerEpoch,
            request.OriginalConsumerClaimId, request.OriginalGatewayInstanceId, request.OriginalRoutingOwnerFencingToken) &&
        request.CurrentSessionEpoch == request.OriginalSessionEpoch && request.CurrentAuthSessionId == request.OriginalAuthSessionId &&
        request.CurrentConsumerEpoch > request.OriginalConsumerEpoch && IsCanonicalGuid(request.PlacementId) &&
        request.PlacementSessionEpoch == request.CurrentSessionEpoch && StrictUtf8AtMost(request.ZoneId, 128) &&
        StrictUtf8AtMost(request.ZoneName, 128) && request.CommandEpoch > 0 && request.Sequence is > 0 and < long.MaxValue &&
        request.Operation == "Gather" && request.CommandInputHash is { Length: 64 } && request.CommandInputHash.All(value => value is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static bool StrictUtf8AtMost(string? value, int maximumBytes)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        try { return new UTF8Encoding(false, true).GetByteCount(value) <= maximumBytes; }
        catch (EncoderFallbackException) { return false; }
    }
    private static NormalProgressResponse Response(string outcome, bool recorded, long epoch, long next, long revision, string message) => new() { Outcome = outcome, Recorded = recorded, CommandEpoch = epoch, NextSequence = next, ProgressRevision = revision, Message = message };
    private static NormalProgressRecordedQueryResponse RecordedQueryFail(string outcome, string message) => new() { Outcome = outcome, Message = message };
    private static bool IsAggregateOperation(string operation) => operation is "SetCharacterClass" or "AcceptQuest" or "AbandonQuest" or "ClaimQuestReward" or "UnlockSkill" or "AssignSkillLoadout";
    /// <summary>inventory 操作が成功したときに進めるクエスト目的。装備は適用前のスロット内容から対象を決める。</summary>
    private static (QuestObjectiveKind Kind, string TargetId)? ResolveProgressionEvent(NormalProgressCommand command, CanonicalProgressState state) => command.Operation switch
    {
        "Gather" when CanonicalProgressEngine.TryResolveGatherNode(command.GatherNodeId, out string gathered) => (QuestObjectiveKind.Gather, gathered),
        "Craft" when !string.IsNullOrWhiteSpace(command.RecipeId) => (QuestObjectiveKind.Craft, command.RecipeId),
        "Equip" when state.Inventory.SingleOrDefault(stack => stack.Slot == command.SlotIndex) is CanonicalStack stack => (QuestObjectiveKind.Equip, stack.ItemId),
        _ => null,
    };
    private static NormalSessionResponse Fail(string outcome, string message) => new() { Outcome = outcome, Message = message };
    private NpgsqlException CatalogFailure(string message)
    {
        _database.MarkCatalogInvalid();
        return new NpgsqlException(message);
    }
    private NpgsqlException SchemaFailure(string message)
    {
        _database.MarkSchemaInvalid();
        return new NpgsqlException(message);
    }

    private async Task LockGenerationAsync(NpgsqlConnection c, NpgsqlTransaction t, CancellationToken ct)
    {
        await _database.EnsureCurrentGenerationAsync(c, t, ct);
    }
    private static Task LockUserAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct) => ExecuteAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@k,0));", ct, ("k", "trade-user:" + user));
    private static async Task<Root?> LockRootAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        await using NpgsqlCommand q = new("SELECT progress_revision,session_epoch,last_issued_command_epoch,current_command_epoch FROM trade_proof.player_root WHERE user_id=@u FOR UPDATE;", c, t);
        q.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new Root(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3))
            : null;
    }
    private static async Task<Epoch?> LockEpochAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, long epoch, CancellationToken ct)
    {
        await using NpgsqlCommand q = new("SELECT closed,last_sequence,expires_at<=clock_timestamp() FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e FOR UPDATE;", c, t);
        q.Parameters.AddWithValue("u", user);
        q.Parameters.AddWithValue("e", epoch);
        await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new Epoch(r.GetBoolean(0), r.GetInt64(1), r.GetBoolean(2)) : null;
    }

    private static async Task<long> GetOrOpenEpochAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, Root root, CancellationToken ct)
    {
        if (root.CurrentEpoch is long existing)
        {
            Epoch? active = await LockEpochAsync(c, t, user, existing, ct);
            if (active is { Closed: false, Expired: false })
                return existing;
            if (active is not null)
                await ExecuteAsync(c, t, "UPDATE trade_proof.command_epoch SET closed=true WHERE user_id=@u AND epoch=@e;", ct, ("u", user), ("e", existing));
        }
        long epoch = checked(root.LastIssuedEpoch + 1);
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.command_epoch(user_id,epoch,expires_at) VALUES(@u,@e,clock_timestamp()+interval '24 hours'); UPDATE trade_proof.player_root SET last_issued_command_epoch=@e,current_command_epoch=@e WHERE user_id=@u;", ct, ("u", user), ("e", epoch));
        return epoch;
    }
    private static async Task<long> NextSequenceAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, long epoch, CancellationToken ct) => ((await ScalarLongAsync(c, t, "SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e;", ct, ("u", user), ("e", epoch))) ?? 0) + 1;
    private static async Task<Placement?> LockActivePlacementAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, string placementId, CancellationToken ct)
    {
        await using NpgsqlCommand q = new("SELECT session_epoch,zone_id,zone_name,state FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p FOR UPDATE;", c, t);
        q.Parameters.AddWithValue("u", user); q.Parameters.AddWithValue("p", Guid.ParseExact(placementId, "D"));
        await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && r.GetString(3) == "Active" ? new Placement(r.GetInt64(0), r.GetString(1), r.GetString(2)) : null;
    }
    private static async Task<bool> HasValidStarterTownGatherPlacementAsync(NpgsqlConnection c, NpgsqlTransaction t,
        string user, long sessionEpoch, string nodeId, CancellationToken ct)
    {
        bool isStarterTownNode = StarterTownGameplayCatalog.TryGetGather(nodeId, out _);
        await using NpgsqlCommand query = new(
            "SELECT session_epoch,zone_name FROM trade_proof.player_zone_placement WHERE user_id=@u AND state='Active' FOR UPDATE;", c, t);
        query.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader rows = await query.ExecuteReaderAsync(ct);
        int activeCount = 0;
        bool matches = false;
        while (await rows.ReadAsync(ct))
        {
            activeCount++;
            matches = IsValidStarterTownGatherOwner(nodeId, sessionEpoch, rows.GetInt64(0), rows.GetString(1));
        }
        return activeCount == 1 && matches || activeCount == 0 && !isStarterTownNode;
    }
    internal static bool IsValidStarterTownGatherOwner(string nodeId, long expectedSessionEpoch, long activeSessionEpoch, string activeZoneName)
    {
        bool knownNode = StarterTownGameplayCatalog.TryGetGather(nodeId, out StarterTownGameplayCatalog.Point point);
        if (StarterTownGameplayCatalog.IsStarterTownZone(activeZoneName))
            return knownNode && expectedSessionEpoch == activeSessionEpoch &&
                string.Equals(point.OwnerZoneName, activeZoneName, StringComparison.Ordinal);
        return !knownNode;
    }
    private static async Task<Stored?> LoadNormalResultAsync(NpgsqlConnection c, NpgsqlTransaction t, string u, long e, long s, CancellationToken ct) { await using NpgsqlCommand q = new("SELECT input_hash,operation,outcome,payload::text FROM trade_proof.normal_command_result WHERE user_id=@u AND epoch=@e AND sequence=@s FOR UPDATE;", c, t); q.Parameters.AddWithValue("u", u); q.Parameters.AddWithValue("e", e); q.Parameters.AddWithValue("s", s); await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct); return await r.ReadAsync(ct) ? new Stored(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)) : null; }
    private static async Task<Stored?> LoadLifecycleRecoveredNormalResultAsync(NpgsqlConnection c, NpgsqlTransaction t, string u, long e, long s, CancellationToken ct) { await using NpgsqlCommand q = new("SELECT input_hash,operation,outcome,payload::text FROM trade_proof.normal_command_result WHERE user_id=@u AND epoch=@e AND sequence=@s;", c, t); q.Parameters.AddWithValue("u", u); q.Parameters.AddWithValue("e", e); q.Parameters.AddWithValue("s", s); await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct); return await r.ReadAsync(ct) ? new Stored(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)) : null; }
    private static Task SaveNormalResultAsync(NpgsqlConnection c, NpgsqlTransaction t, string u, NormalProgressCommand cmd, string hash, NormalProgressResponse response, CancellationToken ct) => ExecuteAsync(c, t, "INSERT INTO trade_proof.normal_command_result(user_id,epoch,sequence,input_hash,operation,outcome,payload) VALUES(@u,@e,@s,@h,@o,@outcome,CAST(@p AS jsonb));", ct, ("u", u), ("e", cmd.CommandEpoch), ("s", cmd.Sequence), ("h", hash), ("o", cmd.Operation), ("outcome", response.Outcome), ("p", JsonSerializer.Serialize(response)));
    private NormalProgressResponse Deserialize(Stored stored, string user, NormalProgressCommand command) => StoredProgressResult.Read<NormalProgressResponse>(stored.Payload, _database, r =>
        stored.Operation == command.Operation && stored.Outcome == r.Outcome && r.Recorded &&
        r.CommandEpoch == command.CommandEpoch && command.Sequence < long.MaxValue && r.NextSequence == command.Sequence + 1 && r.ProgressRevision >= 0 &&
        IsResponseShapeValid(r, user, command.Operation));
    private bool IsResponseShapeValid(NormalProgressResponse response, string user, string operation)
    {
        if (!IsRecordedOutcome(operation, response.Outcome)) return false;
        if (response.Outcome != "Ok") return response.Player is null && response.ChangedDomains is { Length: 0 };
        return HasExpectedChangedDomains(operation, response.ChangedDomains) && response.Player is
        {
            UserId: var playerUser,
            ProgressRevision: var playerRevision,
            CatalogVersion: var catalogVersion,
            CatalogFingerprint: var catalogFingerprint,
        } && playerUser == user && playerRevision == response.ProgressRevision &&
            catalogVersion == _catalog.CatalogVersion && catalogFingerprint == _catalogFingerprint;
    }
    private static bool IsRecordedOutcome(string operation, string outcome) => outcome is "Ok" or "StaleRevision" or "LimitExceeded" ||
        operation == "Gather" && outcome == "Cooldown" ||
        operation switch
        {
            "UseItem" => outcome is "InvalidState",
            "DiscardItem" => outcome is "InvalidState" or "NotEnoughItems",
            "Craft" => outcome is "UnknownRecipe" or "NotEnoughItems" or "SlotFull",
            "Gather" => outcome is "InvalidState" or "UnknownItem" or "SlotFull",
            "Equip" or "Unequip" => outcome is "InvalidState" or "SlotFull",
            "Buy" => outcome is "InvalidState" or "UnknownItem" or "NotEnoughGold" or "SlotFull",
            "Sell" => outcome is "InvalidState" or "UnknownItem" or "NotEnoughItems",
            "SetCharacterClass" => outcome is "InvalidState" or "NoChange",
            "AcceptQuest" => outcome is "UnknownQuest" or "InvalidState" or "TooManyActive",
            "AbandonQuest" => outcome is "UnknownQuest" or "InvalidState",
            "ClaimQuestReward" => outcome is "UnknownQuest" or "InvalidState" or "LimitReached",
            "UnlockSkill" => outcome is "UnknownSkill" or "AlreadyLearned" or "LevelTooLow" or "ParentNotLearned" or "NotEnoughPoints",
            "AssignSkillLoadout" => outcome is "InvalidSlot" or "UnknownSkill" or "Locked",
            _ => false,
        };
    private static bool HasExpectedChangedDomains(string operation, string[]? domains)
    {
        if (domains is null || domains.Length == 0 || domains.Distinct(StringComparer.Ordinal).Count() != domains.Length) return false;
        return operation switch
        {
            "UseItem" or "DiscardItem" => domains.SequenceEqual(["Inventory"]),
            "Craft" or "Gather" => domains.SequenceEqual(["Inventory"]) || domains.SequenceEqual(["Compendium", "Inventory"]) ||
                                   domains.SequenceEqual(["Inventory", "Quest"]) || domains.SequenceEqual(["Compendium", "Inventory", "Quest"]),
            "Equip" => domains.SequenceEqual(["Equipment", "Inventory"]) || domains.SequenceEqual(["Equipment", "Inventory", "Quest"]),
            "Unequip" => domains.SequenceEqual(["Equipment", "Inventory"]),
            "Buy" or "Sell" => domains.SequenceEqual(["Inventory", "Wallet"]),
            "SetCharacterClass" => domains.SequenceEqual(["Status"]),
            "AcceptQuest" or "AbandonQuest" => domains.SequenceEqual(["Quest"]),
            "ClaimQuestReward" => domains.SequenceEqual(["Quest", "Status"]),
            "UnlockSkill" => domains.SequenceEqual(["Skill", "Status"]),
            "AssignSkillLoadout" => domains.SequenceEqual(["Skill"]),
            _ => false,
        };
    }
    private static async Task<bool> ExistsAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object? Value)[] p) { await using NpgsqlCommand q = new(sql, c, t); Add(q, p); return await q.ExecuteScalarAsync(ct) is not null and not DBNull; }
    private static async Task<object?> ScalarObjectAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object? Value)[] p) { await using NpgsqlCommand q = new(sql, c, t); Add(q, p); return await q.ExecuteScalarAsync(ct); }
    private static async Task<long?> ScalarLongAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object? Value)[] p) { await using NpgsqlCommand q = new(sql, c, t); Add(q, p); object? v = await q.ExecuteScalarAsync(ct); return v is null or DBNull ? null : v is long value ? value : throw new InvalidCastException("Expected a bigint canonical column."); }
    private static async Task<int> ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object? Value)[] p) { await using NpgsqlCommand q = new(sql, c, t); Add(q, p); return await q.ExecuteNonQueryAsync(ct); }
    private static void Add(NpgsqlCommand q, IEnumerable<(string Name, object? Value)> p) { foreach ((string n, object? v) in p) q.Parameters.AddWithValue(n, v ?? DBNull.Value); }
    private static async Task<bool> HasLegacyProgressAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct) { await using NpgsqlCommand exists = new("SELECT pg_catalog.to_regclass('public.player_progress') IS NOT NULL;", c, t); if (await exists.ExecuteScalarAsync(ct) is not true) return false; return await ExistsAsync(c, t, "SELECT 1 FROM public.player_progress WHERE user_id=@u;", ct, ("u", user)); }
    private static bool IsCanonicalSessionRequest(NormalSessionRequest request) =>
        request.ProtocolVersion == 2 && InputRules.IsUserId(request.UserId) && request.SessionId == string.Empty &&
        IsCanonicalGuid(request.AuthSessionId) && IsCanonicalGuid(request.ConsumerClaimId) &&
        request.RoutingOwnerFencingToken > 0 && !string.IsNullOrWhiteSpace(request.GatewayInstanceId) &&
        request.GatewayInstanceId.Length <= 128 && Encoding.UTF8.GetByteCount(request.GatewayInstanceId) <= 512;
    private static bool IsCanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static NormalSessionRequest Freeze(NormalSessionRequest request) => new()
    {
        ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, SessionId = request.SessionId,
        AuthSessionId = request.AuthSessionId, ConsumerClaimId = request.ConsumerClaimId,
        GatewayInstanceId = request.GatewayInstanceId, RoutingOwnerFencingToken = request.RoutingOwnerFencingToken,
    };
    private static PlayerQueryRequest Freeze(PlayerQueryRequest request) => new()
    {
        ProtocolVersion = request.ProtocolVersion, UserId = request.UserId, SessionEpoch = request.SessionEpoch,
        AuthSessionId = request.AuthSessionId, ConsumerEpoch = request.ConsumerEpoch,
        ConsumerClaimId = request.ConsumerClaimId, GatewayInstanceId = request.GatewayInstanceId,
        RoutingOwnerFencingToken = request.RoutingOwnerFencingToken, QueryKind = request.QueryKind,
    };
    private static NormalProgressCommandEnvelope Freeze(NormalProgressCommandEnvelope envelope) => new()
    {
        ProtocolVersion = envelope.ProtocolVersion, UserId = envelope.UserId, SessionEpoch = envelope.SessionEpoch,
        AuthSessionId = envelope.AuthSessionId, ConsumerEpoch = envelope.ConsumerEpoch,
        ConsumerClaimId = envelope.ConsumerClaimId, GatewayInstanceId = envelope.GatewayInstanceId,
        RoutingOwnerFencingToken = envelope.RoutingOwnerFencingToken, Command = new()
        {
            CommandEpoch = envelope.Command.CommandEpoch, Sequence = envelope.Command.Sequence,
            ExpectedProgressRevision = envelope.Command.ExpectedProgressRevision, Operation = envelope.Command.Operation,
            SlotIndex = envelope.Command.SlotIndex, Count = envelope.Command.Count, ItemId = envelope.Command.ItemId,
            RecipeId = envelope.Command.RecipeId, EquipmentSlot = envelope.Command.EquipmentSlot,
            QuestId = envelope.Command.QuestId, SkillId = envelope.Command.SkillId,
            LoadoutSlot = envelope.Command.LoadoutSlot, CharacterClass = envelope.Command.CharacterClass,
            GatherNodeId = envelope.Command.GatherNodeId,
        },
    };
    private static NormalProgressRecordedQueryRequest Freeze(NormalProgressRecordedQueryRequest request) => new()
    {
        ProtocolVersion = request.ProtocolVersion, UserId = request.UserId,
        CurrentSessionEpoch = request.CurrentSessionEpoch, CurrentAuthSessionId = request.CurrentAuthSessionId,
        CurrentConsumerEpoch = request.CurrentConsumerEpoch, CurrentConsumerClaimId = request.CurrentConsumerClaimId,
        CurrentGatewayInstanceId = request.CurrentGatewayInstanceId, CurrentRoutingOwnerFencingToken = request.CurrentRoutingOwnerFencingToken,
        OriginalSessionEpoch = request.OriginalSessionEpoch, OriginalAuthSessionId = request.OriginalAuthSessionId,
        OriginalConsumerEpoch = request.OriginalConsumerEpoch, OriginalConsumerClaimId = request.OriginalConsumerClaimId,
        OriginalGatewayInstanceId = request.OriginalGatewayInstanceId, OriginalRoutingOwnerFencingToken = request.OriginalRoutingOwnerFencingToken,
        Command = new()
        {
            CommandEpoch = request.Command.CommandEpoch, Sequence = request.Command.Sequence,
            ExpectedProgressRevision = request.Command.ExpectedProgressRevision, Operation = request.Command.Operation,
            SlotIndex = request.Command.SlotIndex, Count = request.Command.Count, ItemId = request.Command.ItemId,
            RecipeId = request.Command.RecipeId, EquipmentSlot = request.Command.EquipmentSlot,
            QuestId = request.Command.QuestId, SkillId = request.Command.SkillId,
            LoadoutSlot = request.Command.LoadoutSlot, CharacterClass = request.Command.CharacterClass,
            GatherNodeId = request.Command.GatherNodeId,
        },
    };
    private static NormalProgressRecoveredGatherQueryRequest Freeze(NormalProgressRecoveredGatherQueryRequest request) => new()
    {
        ProtocolVersion=request.ProtocolVersion, UserId=request.UserId, CurrentSessionEpoch=request.CurrentSessionEpoch, CurrentAuthSessionId=request.CurrentAuthSessionId,
        CurrentConsumerEpoch=request.CurrentConsumerEpoch, CurrentConsumerClaimId=request.CurrentConsumerClaimId, CurrentGatewayInstanceId=request.CurrentGatewayInstanceId, CurrentRoutingOwnerFencingToken=request.CurrentRoutingOwnerFencingToken,
        OriginalSessionEpoch=request.OriginalSessionEpoch, OriginalAuthSessionId=request.OriginalAuthSessionId, OriginalConsumerEpoch=request.OriginalConsumerEpoch, OriginalConsumerClaimId=request.OriginalConsumerClaimId,
        OriginalGatewayInstanceId=request.OriginalGatewayInstanceId, OriginalRoutingOwnerFencingToken=request.OriginalRoutingOwnerFencingToken,
        PlacementId=request.PlacementId, ZoneId=request.ZoneId, ZoneName=request.ZoneName, PlacementSessionEpoch=request.PlacementSessionEpoch,
        CommandEpoch=request.CommandEpoch, Sequence=request.Sequence, Operation=request.Operation, CommandInputHash=request.CommandInputHash,
    };
    private static bool HasNoV2Fields(string auth, string claim, string gateway, long routingToken) => auth == string.Empty && claim == string.Empty && gateway == string.Empty && routingToken == 0;
    private static bool HasNoV2ConsumerFields(string auth, long consumerEpoch, string claim, string gateway, long routingToken) =>
        consumerEpoch == 0 && HasNoV2Fields(auth, claim, gateway, routingToken);
    private static bool IsCanonicalQueryRequest(PlayerQueryRequest request) => request.ProtocolVersion == 2 && request.SessionEpoch > 0 &&
        IsCanonicalConsumerFields(request.AuthSessionId, request.ConsumerEpoch, request.ConsumerClaimId, request.GatewayInstanceId, request.RoutingOwnerFencingToken);
    private static bool IsCanonicalEnvelope(NormalProgressCommandEnvelope envelope) => envelope.ProtocolVersion == 2 && envelope.SessionEpoch > 0 &&
        IsCanonicalConsumerFields(envelope.AuthSessionId, envelope.ConsumerEpoch, envelope.ConsumerClaimId, envelope.GatewayInstanceId, envelope.RoutingOwnerFencingToken);
    private static bool IsCanonicalConsumerFields(string auth, long consumerEpoch, string claim, string gateway, long routingToken) =>
        IsCanonicalGuid(auth) && IsCanonicalGuid(claim) && consumerEpoch > 0 && routingToken > 0 && !string.IsNullOrWhiteSpace(gateway) && gateway.Length <= 128 && Encoding.UTF8.GetByteCount(gateway) <= 512;
    private static bool IsCanonicalAuthority(long sessionEpoch, string auth, long consumerEpoch, string claim, string gateway, long routingToken) =>
        sessionEpoch > 0 && IsCanonicalConsumerFields(auth, consumerEpoch, claim, gateway, routingToken);
    private static Task<bool> IsCurrentConsumerAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, long session, string auth, long consumerEpoch, string claim, string gateway, long routingToken, CancellationToken ct) =>
        ExistsAsync(c, t, """SELECT 1 FROM trade_proof.session_registration r JOIN trade_proof.player_progress_consumer c ON c.user_id=r.user_id WHERE r.user_id=@u AND r.auth_session_id=@a AND r.session_epoch=@s AND c.auth_session_id=@a AND c.session_epoch=@s AND c.consumer_epoch=@e AND c.consumer_claim_id=@claim AND c.gateway_instance_id=@g AND c.routing_owner_fencing_token=@t;""", ct,
            ("u", user), ("a", Guid.ParseExact(auth, "D")), ("s", session), ("e", consumerEpoch), ("claim", Guid.ParseExact(claim, "D")), ("g", gateway), ("t", routingToken));
    private static async Task<bool> IsCurrentConsumerForUpdateAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, long session, string auth, long consumerEpoch, string claim, string gateway, long routingToken, CancellationToken ct)
    {
        await using NpgsqlCommand command = new("SELECT auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token FROM trade_proof.player_progress_consumer WHERE user_id=@u FOR UPDATE;", c, t);
        command.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        Consumer? current = await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetGuid(3), reader.GetString(4), reader.GetInt64(5))
            : null;
        await reader.CloseAsync();
        if (current is null || current.Auth != Guid.ParseExact(auth, "D") || current.SessionEpoch != session ||
            current.ConsumerEpoch != consumerEpoch || current.Claim != Guid.ParseExact(claim, "D") ||
            current.Gateway != gateway || current.RoutingToken != routingToken)
            return false;
        return await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.session_registration WHERE user_id=@u AND auth_session_id=@a AND session_epoch=@s;", ct,
            ("u", user), ("a", current.Auth), ("s", session));
    }
    private static async Task<long> ClaimConsumerAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, Guid auth, long session,
        Guid claim, string gateway, long token, CancellationToken ct)
    {
        long highWater = await LockConsumerEpochHighWaterAsync(c, t, user, ct);
        await using NpgsqlCommand command = new("SELECT auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token FROM trade_proof.player_progress_consumer WHERE user_id=@u FOR UPDATE;", c, t);
        command.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
        Consumer? current = await reader.ReadAsync(ct)
            ? new(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetGuid(3), reader.GetString(4), reader.GetInt64(5))
            : null;
        await reader.CloseAsync();
        if (current is null)
        {
            if (highWater == long.MaxValue) return 0;
            long next = checked(highWater + 1);
            if (!await AdvanceConsumerEpochHighWaterAsync(c, t, user, highWater, next, ct)) return 0;
            int inserted = await ExecuteAsync(c, t, "INSERT INTO trade_proof.player_progress_consumer(user_id,auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES(@u,@a,@s,@e,@c,@g,@t);", ct,
                ("u", user), ("a", auth), ("s", session), ("e", next), ("c", claim), ("g", gateway), ("t", token));
            return inserted == 1 ? next : 0;
        }
        if (highWater < current.ConsumerEpoch) return 0;
        if (token < current.RoutingToken) return 0;
        if (token == current.RoutingToken)
            return current.Auth == auth && current.SessionEpoch == session && current.Claim == claim && current.Gateway == gateway
                ? current.ConsumerEpoch : 0;
        if (highWater == long.MaxValue) return 0;
        long nextEpoch = checked(highWater + 1);
        if (!await AdvanceConsumerEpochHighWaterAsync(c, t, user, highWater, nextEpoch, ct)) return 0;
        int updated = await ExecuteAsync(c, t, "UPDATE trade_proof.player_progress_consumer SET auth_session_id=@a,session_epoch=@s,consumer_epoch=@e,consumer_claim_id=@c,gateway_instance_id=@g,routing_owner_fencing_token=@t,claimed_at=clock_timestamp() WHERE user_id=@u;", ct,
            ("u", user), ("a", auth), ("s", session), ("e", nextEpoch), ("c", claim), ("g", gateway), ("t", token));
        return updated == 1 ? nextEpoch : 0;
    }
    private static async Task<long> LockConsumerEpochHighWaterAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.player_progress_consumer_epoch(user_id,last_consumer_epoch) VALUES(@u,0) ON CONFLICT(user_id) DO NOTHING;", ct, ("u", user));
        await using NpgsqlCommand command = new("SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id=@u FOR UPDATE;", c, t);
        command.Parameters.AddWithValue("u", user);
        object? value = await command.ExecuteScalarAsync(ct);
        if (value is not long epoch || epoch < 0) throw new NpgsqlException("Consumer epoch high-water is missing or invalid.");
        return epoch;
    }
    private static async Task<bool> AdvanceConsumerEpochHighWaterAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, long expected, long next, CancellationToken ct) =>
        await ExecuteAsync(c, t, "UPDATE trade_proof.player_progress_consumer_epoch SET last_consumer_epoch=@next,updated_at=clock_timestamp() WHERE user_id=@u AND last_consumer_epoch=@expected;", ct,
            ("u", user), ("expected", expected), ("next", next)) == 1;
    private sealed record Root(long Revision, long SessionEpoch, long LastIssuedEpoch, long? CurrentEpoch);
    private sealed record Consumer(Guid Auth, long SessionEpoch, long ConsumerEpoch, Guid Claim, string Gateway, long RoutingToken);
    private sealed record Epoch(bool Closed, long LastSequence, bool Expired);
    private sealed record Placement(long SessionEpoch, string ZoneId, string ZoneName);
    private sealed record RecoveryPlacementHintLookup(RecoveryPlacementHint? Hint, bool IsAmbiguous);
    private sealed record Stored(string Hash, string Operation, string Outcome, string Payload);
}
