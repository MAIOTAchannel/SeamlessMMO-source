using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Seamless.Progression;
using Seamless.ZoneProgress;

namespace Seamless.Progress;

/// <summary>Owns only the durable cleanup claim. Live Zone, lease, and Redis checks remain Gateway preconditions.</summary>
internal sealed class LifecycleRecoveryClaimService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;
    private readonly byte[] _authorityKey;

    internal LifecycleRecoveryClaimService(ProgressDatabase database, UserCommandDispatcher dispatcher, string serviceSecret)
    {
        _database = database;
        _dispatcher = dispatcher;
        _authorityKey = SHA256.HashData(Encoding.UTF8.GetBytes("lifecycle-recovery-claim-v1\0" + serviceSecret));
    }

    internal Task<LifecycleRecoveryResponse> CreateAsync(LifecycleRecoveryCreateClaimRequest request, CancellationToken ct)
    {
        LifecycleRecoveryCreateClaimRequest frozen = Freeze(request);
        if (!ValidCreate(frozen) || !TryRecord(frozen.AuthorityRecord, out ZoneLifecycleAuthorityRecord? record, out string recordHash) ||
            !TryRecoveryId(record!, out string recoveryId) || !RecordUser(record!, frozen.UserId) ||
            frozen.OriginalAuthorityKey != LifecycleRecoveryOriginalAuthorityKey.Compute(record!.OriginalC2))
            return Task.FromResult(Fail("InvalidInput"));
        string originalHash = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record!.OriginalC2);
        return DispatchAsync(frozen.UserId, token => CreateInDatabaseAsync(frozen, record!, recordHash, originalHash, recoveryId, token), ct);
    }

    internal Task<LifecycleRecoveryCurrentConsumerLookupResponse> LookupCurrentConsumerAsync(
        LifecycleRecoveryCurrentConsumerLookupRequest request, CancellationToken ct)
    {
        LifecycleRecoveryCurrentConsumerLookupRequest frozen = Freeze(request);
        if (!ValidCurrentConsumerLookup(frozen) ||
            !TryRecord(frozen.AuthorityRecord, out ZoneLifecycleAuthorityRecord? record, out string recordHash) ||
            !RecordLocatorMatches(frozen.UserId, frozen.RecoveryId, record!) ||
            frozen.OriginalAuthorityKey != LifecycleRecoveryOriginalAuthorityKey.Compute(record!.OriginalC2))
            return Task.FromResult(LookupFail("InvalidInput"));
        string originalHash = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record!.OriginalC2);
        return DispatchLookupAsync(frozen.UserId,
            token => LookupCurrentConsumerInDatabaseAsync(frozen, record!, recordHash, originalHash, token), ct);
    }

    internal Task<LifecycleRecoveryResponse> CheckpointAsync(LifecycleRecoveryCheckpointRequest request, CancellationToken ct)
    {
        LifecycleRecoveryCheckpointRequest frozen = Freeze(request);
        if (!ValidCheckpoint(frozen) || !TryRecord(frozen.OldAuthorityRecord, out ZoneLifecycleAuthorityRecord? oldRecord, out string oldHash) ||
            !TryRecord(frozen.NewAuthorityRecord, out ZoneLifecycleAuthorityRecord? newRecord, out string newHash))
            return Task.FromResult(Fail("InvalidInput"));
        return DispatchAsync(frozen.ExpectedClaim.UserId, token => CheckpointInDatabaseAsync(frozen, oldRecord!, oldHash, newRecord!, newHash, token), ct);
    }

    internal Task<LifecycleRecoveryResponse> TakeoverAsync(LifecycleRecoveryTakeoverRequest request, CancellationToken ct)
    {
        LifecycleRecoveryTakeoverRequest frozen = Freeze(request);
        if (!ValidTakeover(frozen) || !TryRecord(frozen.OldAuthorityRecord, out ZoneLifecycleAuthorityRecord? oldRecord, out string oldHash) ||
            !TryRecord(frozen.NewAuthorityRecord, out ZoneLifecycleAuthorityRecord? newRecord, out string newHash))
            return Task.FromResult(Fail("InvalidInput"));
        if (!RecordLocatorMatches(frozen.UserId, frozen.RecoveryId, oldRecord!) || !RecordLocatorMatches(frozen.UserId, frozen.RecoveryId, newRecord!))
            return Task.FromResult(Fail("InvalidInput"));
        return DispatchAsync(frozen.UserId, token => TakeoverInDatabaseAsync(frozen, oldRecord!, oldHash, newRecord!, newHash, token), ct);
    }

    internal Task<LifecycleRecoveryResponse> TerminalCleanupTakeoverAsync(LifecycleRecoveryTerminalTakeoverRequest request, CancellationToken ct)
    {
        LifecycleRecoveryTerminalTakeoverRequest frozen = Freeze(request);
        if (!ValidTerminalTakeover(frozen) || !TryRecord(frozen.ConfirmedAuthorityRecord, out ZoneLifecycleAuthorityRecord? record, out string hash) ||
            record!.Phase != ZoneLifecycleAuthorityPhase.Confirmed)
            return Task.FromResult(Fail("InvalidInput"));
        if (!RecordLocatorMatches(frozen.UserId, frozen.RecoveryId, record!)) return Task.FromResult(Fail("InvalidInput"));
        return DispatchAsync(frozen.UserId, token => TerminalTakeoverInDatabaseAsync(frozen, record!, hash, token), ct);
    }

    internal Task<LifecycleRecoveryResponse> CompleteAsync(LifecycleRecoveryCompleteRequest request, CancellationToken ct)
    {
        LifecycleRecoveryCompleteRequest frozen = Freeze(request);
        if (!ValidComplete(frozen) || !TryRecord(frozen.ConfirmedAuthorityRecord, out ZoneLifecycleAuthorityRecord? record, out string hash) ||
            record!.Phase != ZoneLifecycleAuthorityPhase.Confirmed)
            return Task.FromResult(Fail("InvalidInput"));
        return DispatchAsync(frozen.ExpectedClaim.UserId, token => CompleteInDatabaseAsync(frozen, record!, hash, token), ct);
    }

    internal Task<LifecycleRecoveryResponse> ReadCompletionAsync(LifecycleRecoveryCompletionQueryRequest request, CancellationToken ct)
    {
        LifecycleRecoveryCompletionQueryRequest frozen = Freeze(request);
        if (!ValidCompletionQuery(frozen)) return Task.FromResult(Fail("InvalidInput"));
        return DispatchAsync(frozen.UserId, token => ReadCompletionInDatabaseAsync(frozen, token), ct);
    }

    /// <summary>Authorizes one lifecycle database operation against the exact current cleanup claim.</summary>
    internal async Task<LifecycleRecoveryClaimAuthorization> AuthorizeLifecycleOperationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, LifecycleRecoveryClaimLease expected,
        ZoneLifecycleAuthorityRecord record, string recordHash, LifecycleRecoveryCurrentAuthority current, CancellationToken ct)
    {
        if (!await EnterAsync(connection, transaction, expected.UserId, ct))
            return LifecycleRecoveryClaimAuthorization.Fail("Unavailable");
        return await AuthorizeLockedLifecycleOperationAsync(connection, transaction, expected, record, recordHash, current, ct);
    }

    /// <summary>Checks the exact claim after a caller has acquired the protocol-specific advisory locks.</summary>
    internal async Task<LifecycleRecoveryClaimAuthorization> AuthorizeLockedLifecycleOperationAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, LifecycleRecoveryClaimLease expected,
        ZoneLifecycleAuthorityRecord record, string recordHash, LifecycleRecoveryCurrentAuthority current, CancellationToken ct)
    {
        if (!ValidLease(expected) || !ValidCurrent(current) ||
            current.GatewayInstanceId != expected.GatewayInstanceId ||
            current.RoutingOwnerFencingToken != expected.RoutingOwnerFencingToken ||
            !VerifyAuthority(expected))
            return LifecycleRecoveryClaimAuthorization.Fail("InvalidAuthority");
        ClaimRow? stored = await LoadClaimAsync(connection, transaction, expected.UserId, ct);
        if (stored is null) return LifecycleRecoveryClaimAuthorization.Fail("RecoveryNotFound");
        if (!ClaimMatches(stored, expected) || !OwnerMatches(stored, current) || !RecordMatches(stored, record, recordHash))
            return LifecycleRecoveryClaimAuthorization.Fail("StaleClaim");
        string originalHash = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(record.OriginalC2);
        if (stored.OriginalAuthoritySha256 != originalHash || stored.OriginalAuthorityKey != LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2))
            return LifecycleRecoveryClaimAuthorization.Fail("LineageMismatch");
        return LifecycleRecoveryClaimAuthorization.Ok();
    }

    private async Task<LifecycleRecoveryResponse> DispatchAsync(string user, Func<CancellationToken, Task<LifecycleRecoveryResponse>> action, CancellationToken ct) =>
        await _dispatcher.RunAsync(user, "LifecycleRecovery", action, ct) ?? Fail("Busy");

    private async Task<LifecycleRecoveryCurrentConsumerLookupResponse> DispatchLookupAsync(string user,
        Func<CancellationToken, Task<LifecycleRecoveryCurrentConsumerLookupResponse>> action, CancellationToken ct) =>
        await _dispatcher.RunAsync(user, "LifecycleRecoveryCurrentConsumer", action, ct) ?? LookupFail("Busy");

    private async Task<LifecycleRecoveryCurrentConsumerLookupResponse> LookupCurrentConsumerInDatabaseAsync(
        LifecycleRecoveryCurrentConsumerLookupRequest request, ZoneLifecycleAuthorityRecord record,
        string recordHash, string originalHash, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await EnterAsync(c, t, request.UserId, ct)) return LookupFail("Unavailable");

            ClaimRow? claim = await LoadClaimAsync(c, t, request.UserId, ct);
            if (claim is not null)
            {
                await t.RollbackAsync(ct);
                return ClaimIdentityMatchesLookup(claim, request, record, recordHash, originalHash) &&
                    RecoveryOwnerCanTakeOver(claim, request.CurrentRecoveryAuthority)
                    ? LookupFail("ClaimExists") : LookupFail("RecoveryConflict");
            }

            CompletionRow? completion = await LoadCompletionAsync(c, t, request.UserId,
                Guid.ParseExact(request.RecoveryId, "D"), ct, forUpdate: true);
            if (completion is not null)
            {
                await t.RollbackAsync(ct);
                return completion.MatchesLookup(request, record.Generation, recordHash, originalHash)
                    ? LookupFail("RecoveryAlreadyCompleted") : LookupFail("RecoveryConflict");
            }

            OriginalRow? original = await LoadOriginalAsync(c, t, request.UserId, record, ct);
            if (original is null)
            {
                await t.RollbackAsync(ct);
                return LookupFail("LineageMismatch");
            }
            ConsumerRow? consumer = await LoadConsumerAsync(c, t, request.UserId, ct);
            if (consumer is null || !ConsumerDescendsFromOriginal(consumer, record.OriginalC2) ||
                !RecoveryOwnerCanAcquire(consumer, request.CurrentRecoveryAuthority))
            {
                await t.RollbackAsync(ct);
                return LookupFail("ConsumerSuperseded");
            }
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
            {
                await t.RollbackAsync(ct);
                return LookupFail("Unavailable");
            }
            await t.RollbackAsync(ct);
            return LookupOk(request, record.Generation, recordHash, consumer);
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return LookupFail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return LookupFail("Unavailable"); }
    }

    private async Task<LifecycleRecoveryResponse> CreateInDatabaseAsync(LifecycleRecoveryCreateClaimRequest request,
        ZoneLifecycleAuthorityRecord record, string recordHash, string originalHash, string recoveryId, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await EnterAsync(c, t, request.UserId, ct)) return Fail("Unavailable");

            ClaimRow? existing = await LoadClaimAsync(c, t, request.UserId, ct);
            if (existing is not null)
            {
                await t.RollbackAsync(ct);
                return existing.RecoveryId.ToString("D") == recoveryId && existing.OriginalAuthorityKey == request.OriginalAuthorityKey &&
                    existing.OriginalAuthoritySha256 == originalHash && existing.RecoveryEpoch == 1 && existing.ClaimVersion == 1 &&
                    OwnerMatches(existing, request.CurrentRecoveryAuthority) && RecordMatches(existing, record, recordHash)
                    ? Ok(existing) : Fail("RecoveryConflict");
            }
            if (await CompletionExistsAsync(c, t, request.UserId, Guid.ParseExact(recoveryId, "D"), ct))
            { await t.RollbackAsync(ct); return Fail("RecoveryAlreadyCompleted"); }

            OriginalRow? root = await LoadOriginalAsync(c, t, request.UserId, record, ct);
            if (root is null) { await t.RollbackAsync(ct); return Fail("LineageMismatch"); }
            ConsumerRow? consumer = await LoadConsumerAsync(c, t, request.UserId, ct);
            if (consumer is null || !ConsumerMatches(consumer, request.CurrentOrdinaryConsumerExpected) ||
                !ConsumerDescendsFromOriginal(consumer, record.OriginalC2) || !RecoveryOwnerCanAcquire(consumer, request.CurrentRecoveryAuthority))
            { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded"); }
            long? highWater = await ScalarLongAsync(c, t,
                "SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id=@u FOR UPDATE;", ct, ("u", request.UserId));
            if (highWater is null || highWater < consumer.ConsumerEpoch) throw new InvalidCastException("Consumer high-water is inconsistent.");

            int deleted = await ExecuteAsync(c, t, """
                DELETE FROM trade_proof.player_progress_consumer
                WHERE user_id=@u AND auth_session_id=@a AND session_epoch=@s AND consumer_epoch=@e
                  AND consumer_claim_id=@claim AND gateway_instance_id=@g AND routing_owner_fencing_token=@token;
                """, ct, ("u", request.UserId), ("a", consumer.AuthSessionId), ("s", consumer.SessionEpoch),
                ("e", consumer.ConsumerEpoch), ("claim", consumer.ConsumerClaimId), ("g", consumer.GatewayInstanceId), ("token", consumer.RoutingToken));
            if (deleted != 1) { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded"); }

            Checkpoint checkpoint = Checkpoint.From(record, recordHash);
            int inserted = await ExecuteAsync(c, t, """
                INSERT INTO trade_proof.player_lifecycle_recovery_claim(
                  user_id,recovery_id,original_authority_key,original_authority_sha256,original_auth_session_id,
                  original_session_epoch,original_consumer_epoch,original_placement_id,original_zone_id,original_zone_name,
                  recovery_epoch,gateway_instance_id,routing_owner_fencing_token,sidecar_generation,sidecar_sha256,
                  main_phase,permit_phase,recovery_role,operation_intent,recovery_action,correlation_id,claim_version)
                VALUES(@u,@rid,@key,@originalHash,@auth,@session,@consumer,@placement,@zone,@zoneName,
                  1,@gateway,@routing,@generation,@sidecarHash,@phase,@permit,@role,@intent,@action,NULLIF(@correlation,'')::uuid,1);
                """, ct, ("u", request.UserId), ("rid", Guid.ParseExact(recoveryId, "D")), ("key", request.OriginalAuthorityKey),
                ("originalHash", originalHash), ("auth", Guid.ParseExact(record.OriginalC2.AuthSessionId, "D")),
                ("session", record.OriginalC2.SessionEpoch), ("consumer", record.OriginalC2.ConsumerEpoch),
                ("placement", Guid.ParseExact(record.OriginalC2.PlacementId, "D")), ("zone", record.OriginalC2.ZoneId),
                ("zoneName", record.OriginalC2.ZoneName), ("gateway", request.CurrentRecoveryAuthority.GatewayInstanceId),
                ("routing", request.CurrentRecoveryAuthority.RoutingOwnerFencingToken), ("generation", checkpoint.Generation),
                ("sidecarHash", checkpoint.Sha256), ("phase", checkpoint.MainPhase), ("permit", checkpoint.PermitPhase),
                ("role", checkpoint.RecoveryRole), ("intent", checkpoint.OperationIntent), ("action", checkpoint.RecoveryAction),
                ("correlation", checkpoint.CorrelationId));
            if (inserted != 1) throw new NpgsqlException("Recovery claim was not inserted.");
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable"); }
            await t.CommitAsync(ct);
            ClaimRow created = ClaimRow.Create(request.UserId, request.OriginalAuthorityKey, originalHash, record, request.CurrentRecoveryAuthority, checkpoint);
            return Ok(created);
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
    }

    private async Task<LifecycleRecoveryResponse> CheckpointInDatabaseAsync(LifecycleRecoveryCheckpointRequest request,
        ZoneLifecycleAuthorityRecord oldRecord, string oldHash, ZoneLifecycleAuthorityRecord newRecord, string newHash, CancellationToken ct)
    {
        if (!RecordPairMatchesRequest(request.ExpectedClaim, oldRecord, oldHash, newRecord) ||
            !ZoneLifecycleAuthorityValidator.IsLegalDescendant(oldRecord, newRecord)) return Fail("InvalidTransition");
        return await MutateClaimAsync(request.ExpectedClaim, oldRecord, oldHash, newRecord, newHash, request.CurrentRecoveryAuthority, ct);
    }

    private async Task<LifecycleRecoveryResponse> TakeoverInDatabaseAsync(LifecycleRecoveryTakeoverRequest request,
        ZoneLifecycleAuthorityRecord oldRecord, string oldHash, ZoneLifecycleAuthorityRecord newRecord, string newHash, CancellationToken ct)
    {
        bool same = oldRecord.Generation == newRecord.Generation && oldHash == newHash;
        bool descendant = oldRecord.Generation < newRecord.Generation && ZoneLifecycleAuthorityValidator.IsLegalDescendant(oldRecord, newRecord);
        // IsLegalDescendant preserves every correlation already introduced while allowing the
        // one-way introduction of a recovery RetirementId. That transition may be present only
        // in the durable sidecar when a Gateway is cold-starting before the DB checkpoint.
        if (!(same || descendant)) return Fail("InvalidTransition");
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await EnterAsync(c, t, request.UserId, ct)) return Fail("Unavailable");
            ClaimRow? current = await LoadClaimAsync(c, t, request.UserId, ct);
            if (current is null) { await t.RollbackAsync(ct); return Fail("RecoveryNotFound"); }
            if (!LocatorMatches(current, request.RecoveryId, request.OriginalAuthorityKey))
            { await t.RollbackAsync(ct); return Fail("RecoveryConflict"); }
            if (current.MainPhase == ZoneLifecycleAuthorityPhase.Confirmed.ToString())
            { await t.RollbackAsync(ct); return Fail("TerminalOnly"); }
            Checkpoint desired = Checkpoint.From(newRecord, newHash);
            if (OwnerMatches(current, request.NewRecoveryAuthority) && RecordMatches(current, newRecord, newHash))
            { await t.RollbackAsync(ct); return Ok(current); }
            if (!RecordMatches(current, oldRecord, oldHash))
            { await t.RollbackAsync(ct); return Fail("StaleClaim"); }
            if (request.NewRecoveryAuthority.RoutingOwnerFencingToken <= current.RoutingToken)
            { await t.RollbackAsync(ct); return Fail("OwnerNotNewer"); }
            if (!TryIncrement(current.ClaimVersion, out long nextVersion) || !TryIncrement(current.RecoveryEpoch, out long nextRecovery))
            { await t.RollbackAsync(ct); return Fail("LimitExceeded"); }
            int updated = await UpdateClaimAsync(c, t, current, request.NewRecoveryAuthority, nextRecovery, nextVersion, desired, ct);
            if (updated != 1) { await t.RollbackAsync(ct); return Fail("StaleClaim"); }
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable"); }
            await t.CommitAsync(ct);
            return Ok(current.With(request.NewRecoveryAuthority, nextRecovery, nextVersion, desired));
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
    }

    private async Task<LifecycleRecoveryResponse> MutateClaimAsync(LifecycleRecoveryClaimLease expected,
        ZoneLifecycleAuthorityRecord oldRecord, string oldHash, ZoneLifecycleAuthorityRecord newRecord, string newHash,
        LifecycleRecoveryCurrentAuthority desiredOwner, CancellationToken ct)
    {
        try
        {
            if (!TryIncrement(expected.ClaimVersion, out long nextVersion)) return Fail("LimitExceeded");
            long nextRecoveryEpoch = expected.RecoveryEpoch;
            Checkpoint desiredCheckpoint = Checkpoint.From(newRecord, newHash);
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await EnterAsync(c, t, expected.UserId, ct)) return Fail("Unavailable");
            ClaimRow? current = await LoadClaimAsync(c, t, expected.UserId, ct);
            if (current is null) { await t.RollbackAsync(ct); return Fail("RecoveryNotFound"); }
            if (!VerifyAuthority(expected) || !RecordMatches(expected, oldRecord, oldHash))
            { await t.RollbackAsync(ct); return Fail("InvalidAuthority"); }

            if (MatchesDesiredReplay(current, expected, desiredOwner, nextRecoveryEpoch, nextVersion, desiredCheckpoint))
            { await t.RollbackAsync(ct); return Ok(current); }
            if (!ClaimMatches(current, expected) || !RecordMatches(current, oldRecord, oldHash))
            { await t.RollbackAsync(ct); return Fail("StaleClaim"); }
            if (oldRecord.Phase == ZoneLifecycleAuthorityPhase.Confirmed)
            { await t.RollbackAsync(ct); return Fail("TerminalOnly"); }
            if (!OwnerMatches(current, desiredOwner))
            { await t.RollbackAsync(ct); return Fail("InvalidAuthority"); }

            int updated = await UpdateClaimAsync(c, t, current, desiredOwner, nextRecoveryEpoch, nextVersion, desiredCheckpoint, ct);
            if (updated != 1) { await t.RollbackAsync(ct); return Fail("StaleClaim"); }
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable"); }
            await t.CommitAsync(ct);
            return Ok(current.With(desiredOwner, nextRecoveryEpoch, nextVersion, desiredCheckpoint));
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
    }

    private static Task<int> UpdateClaimAsync(NpgsqlConnection c, NpgsqlTransaction t, ClaimRow current,
        LifecycleRecoveryCurrentAuthority owner, long recoveryEpoch, long claimVersion, Checkpoint checkpoint, CancellationToken ct) =>
        ExecuteAsync(c, t, """
            UPDATE trade_proof.player_lifecycle_recovery_claim SET
              recovery_epoch=@newRecovery,gateway_instance_id=@newGateway,routing_owner_fencing_token=@newRouting,
              sidecar_generation=@newGeneration,sidecar_sha256=@newHash,main_phase=@newPhase,permit_phase=@newPermit,
              recovery_role=@newRole,operation_intent=@newIntent,recovery_action=@newAction,
              correlation_id=NULLIF(@newCorrelation,'')::uuid,claim_version=@newVersion,updated_at=clock_timestamp()
            WHERE user_id=@u AND recovery_id=@rid AND recovery_epoch=@oldRecovery AND claim_version=@oldVersion
              AND gateway_instance_id=@oldGateway AND routing_owner_fencing_token=@oldRouting
              AND sidecar_generation=@oldGeneration AND sidecar_sha256=@oldHash;
            """, ct, ("newRecovery", recoveryEpoch), ("newGateway", owner.GatewayInstanceId),
            ("newRouting", owner.RoutingOwnerFencingToken), ("newGeneration", checkpoint.Generation),
            ("newHash", checkpoint.Sha256), ("newPhase", checkpoint.MainPhase), ("newPermit", checkpoint.PermitPhase),
            ("newRole", checkpoint.RecoveryRole), ("newIntent", checkpoint.OperationIntent),
            ("newAction", checkpoint.RecoveryAction), ("newCorrelation", checkpoint.CorrelationId),
            ("newVersion", claimVersion), ("u", current.UserId), ("rid", current.RecoveryId), ("oldRecovery", current.RecoveryEpoch),
            ("oldVersion", current.ClaimVersion), ("oldGateway", current.GatewayInstanceId), ("oldRouting", current.RoutingToken),
            ("oldGeneration", current.SidecarGeneration), ("oldHash", current.SidecarSha256));

    private async Task<LifecycleRecoveryResponse> TerminalTakeoverInDatabaseAsync(LifecycleRecoveryTerminalTakeoverRequest request,
        ZoneLifecycleAuthorityRecord record, string hash, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await EnterAsync(c, t, request.UserId, ct)) return Fail("Unavailable");
            ClaimRow? current = await LoadClaimAsync(c, t, request.UserId, ct);
            if (current is null) { await t.RollbackAsync(ct); return Fail("RecoveryNotFound"); }
            Checkpoint checkpoint = Checkpoint.From(record, hash);
            if (!LocatorMatches(current, request.RecoveryId, request.OriginalAuthorityKey))
            { await t.RollbackAsync(ct); return Fail("RecoveryConflict"); }
            if (!RecordMatches(current, record, hash) || current.MainPhase != ZoneLifecycleAuthorityPhase.Confirmed.ToString())
            { await t.RollbackAsync(ct); return Fail("StaleClaim"); }
            if (OwnerMatches(current, request.NewRecoveryAuthority))
            { await t.RollbackAsync(ct); return Ok(current); }
            if (request.NewRecoveryAuthority.RoutingOwnerFencingToken <= current.RoutingToken)
            { await t.RollbackAsync(ct); return Fail("OwnerNotNewer"); }
            if (!TryIncrement(current.ClaimVersion, out long nextVersion) || !TryIncrement(current.RecoveryEpoch, out long nextRecovery))
            { await t.RollbackAsync(ct); return Fail("LimitExceeded"); }
            int updated = await ExecuteAsync(c, t, """
                UPDATE trade_proof.player_lifecycle_recovery_claim
                SET recovery_epoch=@re,gateway_instance_id=@g,routing_owner_fencing_token=@token,claim_version=@version,updated_at=clock_timestamp()
                WHERE user_id=@u AND recovery_id=@rid AND claim_version=@oldVersion AND recovery_epoch=@oldRecovery
                  AND gateway_instance_id=@oldGateway AND routing_owner_fencing_token=@oldToken
                  AND sidecar_generation=@generation AND sidecar_sha256=@hash AND main_phase='Confirmed';
                """, ct, ("re", nextRecovery), ("g", request.NewRecoveryAuthority.GatewayInstanceId),
                ("token", request.NewRecoveryAuthority.RoutingOwnerFencingToken), ("version", nextVersion),
                ("u", current.UserId), ("rid", current.RecoveryId), ("oldVersion", current.ClaimVersion),
                ("oldRecovery", current.RecoveryEpoch), ("oldGateway", current.GatewayInstanceId), ("oldToken", current.RoutingToken),
                ("generation", current.SidecarGeneration), ("hash", current.SidecarSha256));
            if (updated != 1) { await t.RollbackAsync(ct); return Fail("StaleClaim"); }
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable"); }
            await t.CommitAsync(ct);
            return Ok(current.With(request.NewRecoveryAuthority, nextRecovery, nextVersion, checkpoint));
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
    }

    private async Task<LifecycleRecoveryResponse> CompleteInDatabaseAsync(LifecycleRecoveryCompleteRequest request,
        ZoneLifecycleAuthorityRecord record, string hash, CancellationToken ct)
    {
        LifecycleRecoveryClaimLease expected = request.ExpectedClaim;
        if (!RecordMatches(expected, record, hash)) return Fail("InvalidAuthority");
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await EnterAsync(c, t, expected.UserId, ct)) return Fail("Unavailable");
            ClaimRow? current = await LoadClaimAsync(c, t, expected.UserId, ct);
            if (current is null) { await t.RollbackAsync(ct); return Fail("RecoveryNotFound"); }
            if (!VerifyAuthority(expected) || !ClaimMatches(current, expected) || !RecordMatches(current, record, hash) ||
                !OwnerMatches(current, request.CurrentRecoveryAuthority))
            { await t.RollbackAsync(ct); return Fail("InvalidAuthority"); }
            if (await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.player_zone_placement WHERE user_id=@u AND state IN ('Prepared','Active');", ct, ("u", current.UserId)))
            { await t.RollbackAsync(ct); return Fail("PlacementStillOpen"); }
            int inserted = await ExecuteAsync(c, t, """
                INSERT INTO trade_proof.player_lifecycle_recovery_completion(
                  user_id,recovery_id,original_authority_key,original_authority_sha256,confirmed_generation,confirmed_sha256,outcome)
                VALUES(@u,@rid,@key,@originalHash,@generation,@hash,'Completed');
                """, ct, ("u", current.UserId), ("rid", current.RecoveryId), ("key", current.OriginalAuthorityKey),
                ("originalHash", current.OriginalAuthoritySha256), ("generation", current.SidecarGeneration), ("hash", current.SidecarSha256));
            int deleted = await ExecuteAsync(c, t, """
                DELETE FROM trade_proof.player_lifecycle_recovery_claim
                WHERE user_id=@u AND recovery_id=@rid AND claim_version=@version AND recovery_epoch=@re
                  AND gateway_instance_id=@g AND routing_owner_fencing_token=@token
                  AND sidecar_generation=@generation AND sidecar_sha256=@hash AND main_phase='Confirmed';
                """, ct, ("u", current.UserId), ("rid", current.RecoveryId), ("version", current.ClaimVersion),
                ("re", current.RecoveryEpoch), ("g", current.GatewayInstanceId), ("token", current.RoutingToken),
                ("generation", current.SidecarGeneration), ("hash", current.SidecarSha256));
            if (inserted != 1 || deleted != 1) throw new NpgsqlException("Recovery completion was not atomic.");
            if (!await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable"); }
            await t.CommitAsync(ct);
            return Completed(current);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation) { return Fail("CompletionConflict"); }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return Fail("Unavailable"); }
    }

    private async Task<LifecycleRecoveryResponse> ReadCompletionInDatabaseAsync(LifecycleRecoveryCompletionQueryRequest request, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await EnterAsync(c, t, request.UserId, ct)) return Fail("Unavailable");
            CompletionRow? row = await LoadCompletionAsync(c, t, request.UserId, Guid.ParseExact(request.RecoveryId, "D"), ct);
            await t.RollbackAsync(ct);
            if (row is null) return Fail("NotFound");
            return row.Matches(request) ? Completed(row) : Fail("CompletionConflict");
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return Fail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return Fail("Unavailable"); }
    }

    private async Task<bool> EnterAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        if (_database.Mode != ProgressRuntimeMode.Canonical || !await ProgressRuntimeGate.TryEnterAsync(c, t, ct)) return false;
        if (_database.HasCatalogFailure) throw new NpgsqlException("Catalog integrity validation failed.");
        await ExecuteAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", ct, ("key", "trade-user:" + user));
        await _database.EnsureCurrentGenerationAsync(c, t, ct);
        return await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct);
    }

    private static async Task<OriginalRow?> LoadOriginalAsync(NpgsqlConnection c, NpgsqlTransaction t, string user,
        ZoneLifecycleAuthorityRecord record, CancellationToken ct)
    {
        await using NpgsqlCommand q = new("""
            SELECT r.session_epoch,p.session_epoch,p.zone_id,p.zone_name
            FROM trade_proof.player_root root
            JOIN trade_proof.session_registration r ON r.user_id=root.user_id AND r.auth_session_id=@auth AND r.session_epoch=@session
            JOIN trade_proof.player_zone_placement p ON p.user_id=root.user_id AND p.placement_id=@placement
            WHERE root.user_id=@u AND root.session_epoch=@session
              AND p.session_epoch=@session AND p.zone_id=@zone AND p.zone_name=@zoneName
            FOR UPDATE OF root,r,p;
            """, c, t);
        Add(q, ("auth", Guid.ParseExact(record.OriginalC2.AuthSessionId, "D")), ("session", record.OriginalC2.SessionEpoch),
            ("placement", Guid.ParseExact(record.OriginalC2.PlacementId, "D")), ("u", user),
            ("zone", record.OriginalC2.ZoneId), ("zoneName", record.OriginalC2.ZoneName));
        await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new OriginalRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3)) : null;
    }

    private static async Task<ConsumerRow?> LoadConsumerAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        await using NpgsqlCommand q = new("SELECT auth_session_id,session_epoch,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token FROM trade_proof.player_progress_consumer WHERE user_id=@u FOR UPDATE;", c, t);
        q.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new ConsumerRow(r.GetGuid(0), r.GetInt64(1), r.GetInt64(2), r.GetGuid(3), r.GetString(4), r.GetInt64(5)) : null;
    }

    private static async Task<ClaimRow?> LoadClaimAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct)
    {
        await using NpgsqlCommand q = new("""
            SELECT recovery_id,original_authority_key,original_authority_sha256,original_auth_session_id,
              original_session_epoch,original_consumer_epoch,original_placement_id,original_zone_id,original_zone_name,
              recovery_epoch,gateway_instance_id,routing_owner_fencing_token,sidecar_generation,sidecar_sha256,
              main_phase,permit_phase,recovery_role,operation_intent,recovery_action,correlation_id,claim_version
            FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u FOR UPDATE;
            """, c, t);
        q.Parameters.AddWithValue("u", user);
        await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new ClaimRow(user, r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetGuid(3),
            r.GetInt64(4), r.GetInt64(5), r.GetGuid(6), r.GetString(7), r.GetString(8), r.GetInt64(9), r.GetString(10),
            r.GetInt64(11), r.GetInt64(12), r.GetString(13), r.GetString(14), r.GetString(15), r.GetString(16), r.GetString(17),
            r.GetString(18), r.IsDBNull(19) ? null : r.GetGuid(19), r.GetInt64(20)) : null;
    }

    private static async Task<bool> CompletionExistsAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, Guid recoveryId, CancellationToken ct) =>
        await ExistsAsync(c, t, "SELECT 1 FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=@u AND recovery_id=@rid;", ct, ("u", user), ("rid", recoveryId));

    private static async Task<CompletionRow?> LoadCompletionAsync(NpgsqlConnection c, NpgsqlTransaction t, string user,
        Guid recoveryId, CancellationToken ct, bool forUpdate = false)
    {
        string suffix = forUpdate ? " FOR UPDATE;" : ";";
        await using NpgsqlCommand q = new("SELECT original_authority_key,original_authority_sha256,confirmed_generation,confirmed_sha256,outcome FROM trade_proof.player_lifecycle_recovery_completion WHERE user_id=@u AND recovery_id=@rid" + suffix, c, t);
        Add(q, ("u", user), ("rid", recoveryId));
        await using NpgsqlDataReader r = await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new CompletionRow(user, recoveryId, r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4)) : null;
    }

    private static bool ConsumerDescendsFromOriginal(ConsumerRow current, ZoneLifecycleFullC2 original) =>
        current.AuthSessionId.ToString("D") == original.AuthSessionId && current.SessionEpoch == original.SessionEpoch &&
        (current.ConsumerEpoch > original.ConsumerEpoch || current.ConsumerEpoch == original.ConsumerEpoch &&
         current.ConsumerClaimId.ToString("D") == original.ConsumerClaimId && current.GatewayInstanceId == original.GatewayInstanceId &&
         current.RoutingToken == original.RoutingOwnerFencingToken);

    private static bool ConsumerMatches(ConsumerRow row, LifecycleRecoveryConsumerTuple expected) =>
        row.AuthSessionId.ToString("D") == expected.AuthSessionId && row.SessionEpoch == expected.SessionEpoch &&
        row.ConsumerEpoch == expected.ConsumerEpoch && row.ConsumerClaimId.ToString("D") == expected.ConsumerClaimId &&
        row.GatewayInstanceId == expected.GatewayInstanceId && row.RoutingToken == expected.RoutingOwnerFencingToken;

    private static bool RecoveryOwnerCanAcquire(ConsumerRow consumer, LifecycleRecoveryCurrentAuthority owner) =>
        owner.RoutingOwnerFencingToken > consumer.RoutingToken || owner.RoutingOwnerFencingToken == consumer.RoutingToken && owner.GatewayInstanceId == consumer.GatewayInstanceId;

    private static bool RecoveryOwnerCanTakeOver(ClaimRow claim, LifecycleRecoveryCurrentAuthority owner) =>
        owner.RoutingOwnerFencingToken > claim.RoutingToken ||
        owner.RoutingOwnerFencingToken == claim.RoutingToken && owner.GatewayInstanceId == claim.GatewayInstanceId;

    private static bool ClaimIdentityMatchesLookup(ClaimRow claim,
        LifecycleRecoveryCurrentConsumerLookupRequest request, ZoneLifecycleAuthorityRecord record,
        string recordHash, string originalHash)
    {
        ZoneLifecycleFullC2 original = record.OriginalC2;
        bool checkpoint = record.Generation == claim.SidecarGeneration && recordHash == claim.SidecarSha256 ||
            claim.SidecarGeneration < long.MaxValue && record.Generation == claim.SidecarGeneration + 1;
        return claim.UserId == request.UserId && claim.RecoveryId.ToString("D") == request.RecoveryId &&
            claim.OriginalAuthorityKey == request.OriginalAuthorityKey && claim.OriginalAuthoritySha256 == originalHash &&
            claim.OriginalAuthSessionId.ToString("D") == original.AuthSessionId &&
            claim.OriginalSessionEpoch == original.SessionEpoch && claim.OriginalConsumerEpoch == original.ConsumerEpoch &&
            claim.OriginalPlacementId.ToString("D") == original.PlacementId &&
            claim.OriginalZoneId == original.ZoneId && claim.OriginalZoneName == original.ZoneName && checkpoint;
    }

    private bool VerifyAuthority(LifecycleRecoveryClaimLease lease)
    {
        if (!ValidLease(lease) || !TryDecodeAuthority(lease.Authority, out byte[] supplied)) return false;
        byte[] expected = ComputeAuthorityBytes(lease);
        return CryptographicOperations.FixedTimeEquals(expected, supplied);
    }

    private LifecycleRecoveryClaimLease Lease(ClaimRow row)
    {
        LifecycleRecoveryClaimLease lease = row.ToLease();
        lease.Authority = Base64Url(ComputeAuthorityBytes(lease));
        return lease;
    }

    private byte[] ComputeAuthorityBytes(LifecycleRecoveryClaimLease lease)
    {
        using MemoryStream stream = new();
        Write(stream, "lifecycle-recovery-claim-authority-v1"); Write(stream, lease.UserId); Write(stream, lease.RecoveryId);
        Write(stream, lease.OriginalAuthorityKey); Write(stream, lease.OriginalAuthoritySha256); Write(stream, lease.GatewayInstanceId);
        Write(stream, lease.RoutingOwnerFencingToken); Write(stream, lease.RecoveryEpoch); Write(stream, lease.ClaimVersion);
        Write(stream, lease.SidecarGeneration); Write(stream, lease.SidecarSha256); Write(stream, lease.MainPhase); Write(stream, lease.PermitPhase);
        Write(stream, lease.RecoveryRole); Write(stream, lease.OperationIntent); Write(stream, lease.RecoveryAction); Write(stream, lease.CorrelationId);
        using HMACSHA256 hmac = new(_authorityKey); return hmac.ComputeHash(stream.ToArray());
    }

    private static bool RecordPairMatchesRequest(LifecycleRecoveryClaimLease expected, ZoneLifecycleAuthorityRecord oldRecord, string oldHash, ZoneLifecycleAuthorityRecord newRecord) =>
        RecordMatches(expected, oldRecord, oldHash) && TryRecoveryId(newRecord, out string nextRecovery) && nextRecovery == expected.RecoveryId && RecordUser(newRecord, expected.UserId);

    private static bool RecordLocatorMatches(string user, string recoveryId, ZoneLifecycleAuthorityRecord record) =>
        RecordUser(record, user) && TryRecoveryId(record, out string found) && found == recoveryId;

    private static bool LocatorMatches(ClaimRow row, string recoveryId, string originalAuthorityKey) =>
        row.RecoveryId.ToString("D") == recoveryId && row.OriginalAuthorityKey == originalAuthorityKey;

    private static bool RecordMatches(LifecycleRecoveryClaimLease lease, ZoneLifecycleAuthorityRecord record, string hash) =>
        lease.SidecarGeneration == record.Generation && lease.SidecarSha256 == hash && lease.MainPhase == record.Phase.ToString() &&
        lease.PermitPhase == record.PermitPhase.ToString() && lease.RecoveryRole == record.Role.ToString() &&
        lease.OperationIntent == record.OperationIntent.ToString() && lease.RecoveryAction == record.RecoveryAction.ToString() &&
        lease.CorrelationId == CorrelationId(record) && TryRecoveryId(record, out string recoveryId) && recoveryId == lease.RecoveryId && RecordUser(record, lease.UserId);

    private static bool RecordMatches(ClaimRow row, ZoneLifecycleAuthorityRecord record, string hash) =>
        row.SidecarGeneration == record.Generation && row.SidecarSha256 == hash && row.MainPhase == record.Phase.ToString() &&
        row.PermitPhase == record.PermitPhase.ToString() && row.RecoveryRole == record.Role.ToString() &&
        row.OperationIntent == record.OperationIntent.ToString() && row.RecoveryAction == record.RecoveryAction.ToString() &&
        (row.CorrelationId?.ToString("D") ?? string.Empty) == CorrelationId(record) &&
        row.RecoveryId.ToString("D") == record.Correlations.RecoveryId && row.OriginalAuthSessionId.ToString("D") == record.OriginalC2.AuthSessionId &&
        row.OriginalSessionEpoch == record.OriginalC2.SessionEpoch && row.OriginalConsumerEpoch == record.OriginalC2.ConsumerEpoch &&
        row.OriginalPlacementId.ToString("D") == record.OriginalC2.PlacementId && row.OriginalZoneId == record.OriginalC2.ZoneId &&
        row.OriginalZoneName == record.OriginalC2.ZoneName && row.UserId == record.OriginalC2.UserId;

    private static bool ClaimMatches(ClaimRow row, LifecycleRecoveryClaimLease lease) =>
        row.UserId == lease.UserId && row.RecoveryId.ToString("D") == lease.RecoveryId && row.OriginalAuthorityKey == lease.OriginalAuthorityKey &&
        row.OriginalAuthoritySha256 == lease.OriginalAuthoritySha256 && row.GatewayInstanceId == lease.GatewayInstanceId &&
        row.RoutingToken == lease.RoutingOwnerFencingToken && row.RecoveryEpoch == lease.RecoveryEpoch && row.ClaimVersion == lease.ClaimVersion &&
        row.SidecarGeneration == lease.SidecarGeneration && row.SidecarSha256 == lease.SidecarSha256 && row.MainPhase == lease.MainPhase &&
        row.PermitPhase == lease.PermitPhase && row.RecoveryRole == lease.RecoveryRole && row.OperationIntent == lease.OperationIntent &&
        row.RecoveryAction == lease.RecoveryAction && (row.CorrelationId?.ToString("D") ?? string.Empty) == lease.CorrelationId;

    private static bool MatchesDesiredReplay(ClaimRow row, LifecycleRecoveryClaimLease expected, LifecycleRecoveryCurrentAuthority owner,
        long recoveryEpoch, long version, Checkpoint checkpoint) => row.UserId == expected.UserId && row.RecoveryId.ToString("D") == expected.RecoveryId &&
        row.OriginalAuthorityKey == expected.OriginalAuthorityKey && row.OriginalAuthoritySha256 == expected.OriginalAuthoritySha256 &&
        row.GatewayInstanceId == owner.GatewayInstanceId && row.RoutingToken == owner.RoutingOwnerFencingToken &&
        row.RecoveryEpoch == recoveryEpoch && row.ClaimVersion == version && checkpoint.Matches(row);

    private static bool OwnerMatches(ClaimRow row, LifecycleRecoveryCurrentAuthority owner) =>
        row.GatewayInstanceId == owner.GatewayInstanceId && row.RoutingToken == owner.RoutingOwnerFencingToken;

    internal static bool TryRecord(byte[] bytes, out ZoneLifecycleAuthorityRecord? record, out string hash)
    {
        record = null; hash = string.Empty;
        if (bytes is null || !ZoneLifecycleAuthorityCodec.TryDecode(bytes, out ZoneLifecycleAuthorityRecord value)) return false;
        byte[] canonical = ZoneLifecycleAuthorityCodec.Encode(value);
        if (!CryptographicOperations.FixedTimeEquals(bytes, canonical)) return false;
        record = value; hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(); return true;
    }

    private static bool TryRecoveryId(ZoneLifecycleAuthorityRecord record, out string recoveryId)
    { recoveryId = record.Correlations.RecoveryId; return Guid.TryParseExact(recoveryId, "D", out Guid id) && id != Guid.Empty; }
    private static bool RecordUser(ZoneLifecycleAuthorityRecord record, string user) => record.OriginalC2.UserId == user;
    private static string CorrelationId(ZoneLifecycleAuthorityRecord record) =>
        record.Correlations.TransferId.Length != 0 ? record.Correlations.TransferId : record.Correlations.RetirementId;

    private static bool ValidCreate(LifecycleRecoveryCreateClaimRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) &&
        ValidAuthorityKey(r.OriginalAuthorityKey) && ValidConsumer(r.CurrentOrdinaryConsumerExpected) && ValidCurrent(r.CurrentRecoveryAuthority);
    private static bool ValidCurrentConsumerLookup(LifecycleRecoveryCurrentConsumerLookupRequest r) =>
        r.ProtocolVersion == 2 && ValidUser(r.UserId) && CanonicalGuid(r.RecoveryId) &&
        ValidAuthorityKey(r.OriginalAuthorityKey) && ValidCurrent(r.CurrentRecoveryAuthority);
    private static bool ValidCheckpoint(LifecycleRecoveryCheckpointRequest r) => r.ProtocolVersion == 2 && ValidLease(r.ExpectedClaim) &&
        ValidCurrent(r.CurrentRecoveryAuthority) && r.CurrentRecoveryAuthority.GatewayInstanceId == r.ExpectedClaim.GatewayInstanceId &&
        r.CurrentRecoveryAuthority.RoutingOwnerFencingToken == r.ExpectedClaim.RoutingOwnerFencingToken;
    private static bool ValidTakeover(LifecycleRecoveryTakeoverRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) &&
        CanonicalGuid(r.RecoveryId) && ValidAuthorityKey(r.OriginalAuthorityKey) && ValidCurrent(r.NewRecoveryAuthority);
    private static bool ValidTerminalTakeover(LifecycleRecoveryTerminalTakeoverRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) &&
        CanonicalGuid(r.RecoveryId) && ValidAuthorityKey(r.OriginalAuthorityKey) && ValidCurrent(r.NewRecoveryAuthority);
    private static bool ValidComplete(LifecycleRecoveryCompleteRequest r) => r.ProtocolVersion == 2 && ValidLease(r.ExpectedClaim) &&
        ValidCurrent(r.CurrentRecoveryAuthority) && r.NoUnresolvedZoneObligationValidated &&
        r.CurrentRecoveryAuthority.GatewayInstanceId == r.ExpectedClaim.GatewayInstanceId &&
        r.CurrentRecoveryAuthority.RoutingOwnerFencingToken == r.ExpectedClaim.RoutingOwnerFencingToken;
    private static bool ValidCompletionQuery(LifecycleRecoveryCompletionQueryRequest r) => r.ProtocolVersion == 2 && ValidUser(r.UserId) &&
        CanonicalGuid(r.RecoveryId) && ValidAuthorityKey(r.OriginalAuthorityKey) && LowerHash(r.OriginalAuthoritySha256) &&
        r.ConfirmedGeneration > 0 && LowerHash(r.ConfirmedSha256);
    internal static bool ValidLease(LifecycleRecoveryClaimLease r) => r is not null && ValidUser(r.UserId) && CanonicalGuid(r.RecoveryId) &&
        ValidAuthorityKey(r.OriginalAuthorityKey) && LowerHash(r.OriginalAuthoritySha256) && ValidGateway(r.GatewayInstanceId) &&
        r.RoutingOwnerFencingToken > 0 && r.RecoveryEpoch > 0 && r.ClaimVersion > 0 && r.SidecarGeneration > 0 && LowerHash(r.SidecarSha256) &&
        EnumExact<ZoneLifecycleAuthorityPhase>(r.MainPhase) && EnumExact<ZoneLifecyclePermitPhase>(r.PermitPhase) &&
        EnumExact<ZoneLifecycleAuthorityRole>(r.RecoveryRole) && EnumExact<ZoneLifecycleOperationIntent>(r.OperationIntent) &&
        EnumExact<ZoneLifecycleRecoveryAction>(r.RecoveryAction) && (r.CorrelationId.Length == 0 || CanonicalGuid(r.CorrelationId)) &&
        r.Authority is { Length: 43 };
    private static bool ValidConsumer(LifecycleRecoveryConsumerTuple r) => r is not null && r.SessionEpoch > 0 && CanonicalGuid(r.AuthSessionId) &&
        r.ConsumerEpoch > 0 && CanonicalGuid(r.ConsumerClaimId) && ValidGateway(r.GatewayInstanceId) && r.RoutingOwnerFencingToken > 0;
    internal static bool ValidCurrent(LifecycleRecoveryCurrentAuthority r) => r is not null && ValidGateway(r.GatewayInstanceId) &&
        r.RoutingOwnerFencingToken > 0 && r.ZoneRegistrationValidated && r.RecoveryLeaseValidated && r.RedisOwnershipValidated;
    private static bool ValidUser(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && StrictUtf8(value, 512);
    private static bool ValidGateway(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && StrictUtf8(value, 512);
    private static bool ValidAuthorityKey(string? value) => !string.IsNullOrWhiteSpace(value) && value == value.Trim() && value.Length <= 256 && StrictUtf8(value, 1024);
    private static bool CanonicalGuid(string? value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool EnumExact<T>(string? value) where T : struct, Enum =>
        Enum.TryParse(value, ignoreCase: false, out T parsed) && Enum.IsDefined(parsed) && parsed.ToString() == value;
    private static bool LowerHash(string? value) => value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool StrictUtf8(string value, int maximum) { try { return new UTF8Encoding(false, true).GetByteCount(value) <= maximum; } catch (EncoderFallbackException) { return false; } }
    private static bool TryIncrement(long value, out long next) { if (value <= 0 || value == long.MaxValue) { next = 0; return false; } next = value + 1; return true; }

    private static LifecycleRecoveryCreateClaimRequest Freeze(LifecycleRecoveryCreateClaimRequest r) => new()
    { ProtocolVersion=r?.ProtocolVersion ?? 0,UserId=r?.UserId ?? string.Empty,OriginalAuthorityKey=r?.OriginalAuthorityKey ?? string.Empty,AuthorityRecord=Copy(r?.AuthorityRecord),CurrentOrdinaryConsumerExpected=Freeze(r?.CurrentOrdinaryConsumerExpected),CurrentRecoveryAuthority=Freeze(r?.CurrentRecoveryAuthority) };
    private static LifecycleRecoveryCurrentConsumerLookupRequest Freeze(LifecycleRecoveryCurrentConsumerLookupRequest r) => new()
    { ProtocolVersion=r?.ProtocolVersion ?? 0,UserId=r?.UserId ?? string.Empty,RecoveryId=r?.RecoveryId ?? string.Empty,OriginalAuthorityKey=r?.OriginalAuthorityKey ?? string.Empty,AuthorityRecord=Copy(r?.AuthorityRecord),CurrentRecoveryAuthority=Freeze(r?.CurrentRecoveryAuthority) };
    private static LifecycleRecoveryCheckpointRequest Freeze(LifecycleRecoveryCheckpointRequest r) => new()
    { ProtocolVersion=r?.ProtocolVersion ?? 0,ExpectedClaim=Freeze(r?.ExpectedClaim),OldAuthorityRecord=Copy(r?.OldAuthorityRecord),NewAuthorityRecord=Copy(r?.NewAuthorityRecord),CurrentRecoveryAuthority=Freeze(r?.CurrentRecoveryAuthority) };
    private static LifecycleRecoveryTakeoverRequest Freeze(LifecycleRecoveryTakeoverRequest r) => new()
    { ProtocolVersion=r?.ProtocolVersion ?? 0,UserId=r?.UserId ?? string.Empty,RecoveryId=r?.RecoveryId ?? string.Empty,OriginalAuthorityKey=r?.OriginalAuthorityKey ?? string.Empty,OldAuthorityRecord=Copy(r?.OldAuthorityRecord),NewAuthorityRecord=Copy(r?.NewAuthorityRecord),NewRecoveryAuthority=Freeze(r?.NewRecoveryAuthority) };
    private static LifecycleRecoveryTerminalTakeoverRequest Freeze(LifecycleRecoveryTerminalTakeoverRequest r) => new()
    { ProtocolVersion=r?.ProtocolVersion ?? 0,UserId=r?.UserId ?? string.Empty,RecoveryId=r?.RecoveryId ?? string.Empty,OriginalAuthorityKey=r?.OriginalAuthorityKey ?? string.Empty,ConfirmedAuthorityRecord=Copy(r?.ConfirmedAuthorityRecord),NewRecoveryAuthority=Freeze(r?.NewRecoveryAuthority) };
    private static LifecycleRecoveryCompleteRequest Freeze(LifecycleRecoveryCompleteRequest r) => new()
    { ProtocolVersion=r?.ProtocolVersion ?? 0,ExpectedClaim=Freeze(r?.ExpectedClaim),ConfirmedAuthorityRecord=Copy(r?.ConfirmedAuthorityRecord),CurrentRecoveryAuthority=Freeze(r?.CurrentRecoveryAuthority),NoUnresolvedZoneObligationValidated=r?.NoUnresolvedZoneObligationValidated ?? false };
    private static LifecycleRecoveryCompletionQueryRequest Freeze(LifecycleRecoveryCompletionQueryRequest r) => new()
    { ProtocolVersion=r?.ProtocolVersion ?? 0,UserId=r?.UserId ?? string.Empty,RecoveryId=r?.RecoveryId ?? string.Empty,OriginalAuthorityKey=r?.OriginalAuthorityKey ?? string.Empty,OriginalAuthoritySha256=r?.OriginalAuthoritySha256 ?? string.Empty,ConfirmedGeneration=r?.ConfirmedGeneration ?? 0,ConfirmedSha256=r?.ConfirmedSha256 ?? string.Empty };
    private static LifecycleRecoveryConsumerTuple Freeze(LifecycleRecoveryConsumerTuple? r) => new()
    { SessionEpoch=r?.SessionEpoch ?? 0,AuthSessionId=r?.AuthSessionId ?? string.Empty,ConsumerEpoch=r?.ConsumerEpoch ?? 0,ConsumerClaimId=r?.ConsumerClaimId ?? string.Empty,GatewayInstanceId=r?.GatewayInstanceId ?? string.Empty,RoutingOwnerFencingToken=r?.RoutingOwnerFencingToken ?? 0 };
    internal static LifecycleRecoveryCurrentAuthority Freeze(LifecycleRecoveryCurrentAuthority? r) => new()
    { GatewayInstanceId=r?.GatewayInstanceId ?? string.Empty,RoutingOwnerFencingToken=r?.RoutingOwnerFencingToken ?? 0,ZoneRegistrationValidated=r?.ZoneRegistrationValidated ?? false,RecoveryLeaseValidated=r?.RecoveryLeaseValidated ?? false,RedisOwnershipValidated=r?.RedisOwnershipValidated ?? false };
    internal static LifecycleRecoveryClaimLease Freeze(LifecycleRecoveryClaimLease? r) => new()
    { UserId=r?.UserId ?? string.Empty,RecoveryId=r?.RecoveryId ?? string.Empty,OriginalAuthorityKey=r?.OriginalAuthorityKey ?? string.Empty,OriginalAuthoritySha256=r?.OriginalAuthoritySha256 ?? string.Empty,GatewayInstanceId=r?.GatewayInstanceId ?? string.Empty,RoutingOwnerFencingToken=r?.RoutingOwnerFencingToken ?? 0,RecoveryEpoch=r?.RecoveryEpoch ?? 0,ClaimVersion=r?.ClaimVersion ?? 0,SidecarGeneration=r?.SidecarGeneration ?? 0,SidecarSha256=r?.SidecarSha256 ?? string.Empty,MainPhase=r?.MainPhase ?? string.Empty,PermitPhase=r?.PermitPhase ?? string.Empty,RecoveryRole=r?.RecoveryRole ?? string.Empty,OperationIntent=r?.OperationIntent ?? string.Empty,RecoveryAction=r?.RecoveryAction ?? string.Empty,CorrelationId=r?.CorrelationId ?? string.Empty,Authority=r?.Authority ?? string.Empty };
    private static byte[] Copy(byte[]? bytes) => bytes is null ? [] : (byte[])bytes.Clone();

    private static async Task<bool> ExistsAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string,object)[] p)
    { await using NpgsqlCommand q = new(sql,c,t); Add(q,p); return await q.ExecuteScalarAsync(ct) is not null and not DBNull; }
    private static async Task<long?> ScalarLongAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string,object)[] p)
    { await using NpgsqlCommand q = new(sql,c,t); Add(q,p); object? value=await q.ExecuteScalarAsync(ct); return value is null or DBNull ? null : value is long l ? l : throw new InvalidCastException(); }
    private static async Task<int> ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string,object)[] p)
    { await using NpgsqlCommand q = new(sql,c,t); Add(q,p); return await q.ExecuteNonQueryAsync(ct); }
    private static void Add(NpgsqlCommand q, params (string,object)[] p) { foreach ((string name,object value) in p) q.Parameters.AddWithValue(name,value); }
    private static void Write(Stream s,string value) { byte[] b=Encoding.UTF8.GetBytes(value); Span<byte> n=stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(n,b.Length); s.Write(n); s.Write(b); }
    private static void Write(Stream s,long value) { Span<byte> b=stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b,value); s.Write(b); }
    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+','-').Replace('/','_');
    private static bool TryDecodeAuthority(string value,out byte[] bytes) { try { bytes=Convert.FromBase64String(value.Replace('-','+').Replace('_','/')+"="); return bytes.Length==32; } catch(FormatException){bytes=[];return false;} }

    private LifecycleRecoveryResponse Ok(ClaimRow row) => new() { Outcome="Ok",Claim=Lease(row) };
    private static LifecycleRecoveryResponse Fail(string outcome) => new() { Outcome=outcome };
    private static LifecycleRecoveryResponse Completed(ClaimRow row) => new() { Outcome="Completed",Completion=row.Completion() };
    private static LifecycleRecoveryResponse Completed(CompletionRow row) => new() { Outcome="Completed",Completion=row.ToReceipt() };
    private static LifecycleRecoveryCurrentConsumerLookupResponse LookupFail(string outcome) => new() { Outcome=outcome };
    private static LifecycleRecoveryCurrentConsumerLookupResponse LookupOk(LifecycleRecoveryCurrentConsumerLookupRequest request,
        long generation, string hash, ConsumerRow consumer) => new()
    {
        Outcome="Ok",UserId=request.UserId,RecoveryId=request.RecoveryId,OriginalAuthorityKey=request.OriginalAuthorityKey,
        SidecarGeneration=generation,SidecarSha256=hash,CurrentOrdinaryConsumer=new()
        {
            AuthSessionId=consumer.AuthSessionId.ToString("D"),SessionEpoch=consumer.SessionEpoch,
            ConsumerEpoch=consumer.ConsumerEpoch,ConsumerClaimId=consumer.ConsumerClaimId.ToString("D"),
            GatewayInstanceId=consumer.GatewayInstanceId,RoutingOwnerFencingToken=consumer.RoutingToken,
        },
    };

    private sealed record OriginalRow(long RootSession,long PlacementSession,string ZoneId,string ZoneName);
    private sealed record ConsumerRow(Guid AuthSessionId,long SessionEpoch,long ConsumerEpoch,Guid ConsumerClaimId,string GatewayInstanceId,long RoutingToken);
    private sealed record CompletionRow(string UserId,Guid RecoveryId,string OriginalAuthorityKey,string OriginalAuthoritySha256,long ConfirmedGeneration,string ConfirmedSha256,string Outcome)
    {
        internal bool Matches(LifecycleRecoveryCompletionQueryRequest r) => OriginalAuthorityKey==r.OriginalAuthorityKey && OriginalAuthoritySha256==r.OriginalAuthoritySha256 && ConfirmedGeneration==r.ConfirmedGeneration && ConfirmedSha256==r.ConfirmedSha256 && Outcome=="Completed";
        internal bool MatchesLookup(LifecycleRecoveryCurrentConsumerLookupRequest r, long generation, string hash, string originalHash) =>
            OriginalAuthorityKey==r.OriginalAuthorityKey && OriginalAuthoritySha256==originalHash &&
            ConfirmedGeneration==generation && ConfirmedSha256==hash && Outcome=="Completed";
        internal LifecycleRecoveryCompletionReceipt ToReceipt()=>new(){UserId=UserId,RecoveryId=RecoveryId.ToString("D"),OriginalAuthorityKey=OriginalAuthorityKey,OriginalAuthoritySha256=OriginalAuthoritySha256,ConfirmedGeneration=ConfirmedGeneration,ConfirmedSha256=ConfirmedSha256,Outcome=Outcome};
    }
    private sealed record Checkpoint(long Generation,string Sha256,string MainPhase,string PermitPhase,string RecoveryRole,string OperationIntent,string RecoveryAction,string CorrelationId)
    {
        internal static Checkpoint From(ZoneLifecycleAuthorityRecord r,string hash)=>new(r.Generation,hash,r.Phase.ToString(),r.PermitPhase.ToString(),r.Role.ToString(),r.OperationIntent.ToString(),r.RecoveryAction.ToString(),LifecycleRecoveryClaimService.CorrelationId(r));
        internal bool Matches(ClaimRow r)=>Generation==r.SidecarGeneration&&Sha256==r.SidecarSha256&&MainPhase==r.MainPhase&&PermitPhase==r.PermitPhase&&RecoveryRole==r.RecoveryRole&&OperationIntent==r.OperationIntent&&RecoveryAction==r.RecoveryAction&&CorrelationId==(r.CorrelationId?.ToString("D")??string.Empty);
    }
    private sealed record ClaimRow(string UserId,Guid RecoveryId,string OriginalAuthorityKey,string OriginalAuthoritySha256,Guid OriginalAuthSessionId,long OriginalSessionEpoch,long OriginalConsumerEpoch,Guid OriginalPlacementId,string OriginalZoneId,string OriginalZoneName,long RecoveryEpoch,string GatewayInstanceId,long RoutingToken,long SidecarGeneration,string SidecarSha256,string MainPhase,string PermitPhase,string RecoveryRole,string OperationIntent,string RecoveryAction,Guid? CorrelationId,long ClaimVersion)
    {
        internal static ClaimRow Create(string user,string key,string originalHash,ZoneLifecycleAuthorityRecord r,LifecycleRecoveryCurrentAuthority owner,Checkpoint p)=>new(user,Guid.ParseExact(r.Correlations.RecoveryId,"D"),key,originalHash,Guid.ParseExact(r.OriginalC2.AuthSessionId,"D"),r.OriginalC2.SessionEpoch,r.OriginalC2.ConsumerEpoch,Guid.ParseExact(r.OriginalC2.PlacementId,"D"),r.OriginalC2.ZoneId,r.OriginalC2.ZoneName,1,owner.GatewayInstanceId,owner.RoutingOwnerFencingToken,p.Generation,p.Sha256,p.MainPhase,p.PermitPhase,p.RecoveryRole,p.OperationIntent,p.RecoveryAction,p.CorrelationId.Length==0?null:Guid.ParseExact(p.CorrelationId,"D"),1);
        internal ClaimRow With(LifecycleRecoveryCurrentAuthority owner,long recovery,long version,Checkpoint p)=>this with{RecoveryEpoch=recovery,GatewayInstanceId=owner.GatewayInstanceId,RoutingToken=owner.RoutingOwnerFencingToken,SidecarGeneration=p.Generation,SidecarSha256=p.Sha256,MainPhase=p.MainPhase,PermitPhase=p.PermitPhase,RecoveryRole=p.RecoveryRole,OperationIntent=p.OperationIntent,RecoveryAction=p.RecoveryAction,CorrelationId=p.CorrelationId.Length==0?null:Guid.ParseExact(p.CorrelationId,"D"),ClaimVersion=version};
        internal LifecycleRecoveryClaimLease ToLease()=>new(){UserId=UserId,RecoveryId=RecoveryId.ToString("D"),OriginalAuthorityKey=OriginalAuthorityKey,OriginalAuthoritySha256=OriginalAuthoritySha256,GatewayInstanceId=GatewayInstanceId,RoutingOwnerFencingToken=RoutingToken,RecoveryEpoch=RecoveryEpoch,ClaimVersion=ClaimVersion,SidecarGeneration=SidecarGeneration,SidecarSha256=SidecarSha256,MainPhase=MainPhase,PermitPhase=PermitPhase,RecoveryRole=RecoveryRole,OperationIntent=OperationIntent,RecoveryAction=RecoveryAction,CorrelationId=CorrelationId?.ToString("D")??string.Empty};
        internal LifecycleRecoveryCompletionReceipt Completion()=>new(){UserId=UserId,RecoveryId=RecoveryId.ToString("D"),OriginalAuthorityKey=OriginalAuthorityKey,OriginalAuthoritySha256=OriginalAuthoritySha256,ConfirmedGeneration=SidecarGeneration,ConfirmedSha256=SidecarSha256,Outcome="Completed"};
    }
}

internal sealed record LifecycleRecoveryClaimAuthorization(bool Authorized, string Outcome)
{
    internal static LifecycleRecoveryClaimAuthorization Ok() => new(true, "Ok");
    internal static LifecycleRecoveryClaimAuthorization Fail(string outcome) => new(false, outcome);
}
