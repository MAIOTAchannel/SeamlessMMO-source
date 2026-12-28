using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Seamless.Progression;
using Seamless.ZoneProgress;

namespace Seamless.Progress;

/// <summary>
/// Issues and consumes cleanup-only leases. Live peer, Redis, and Recovery outbox lease validation
/// are authenticated Gateway preconditions represented by <see cref="LifecycleRecoveryTransportEvidence"/>.
/// </summary>
internal sealed class LifecycleRecoveryRecoveredService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;
    private readonly LifecycleRecoveryClaimService _claims;
    private readonly ServerEventService _events;
    private readonly NormalProgressService _normal;
    private readonly byte[] _leaseKey;

    internal LifecycleRecoveryRecoveredService(ProgressDatabase database, UserCommandDispatcher dispatcher,
        LifecycleRecoveryClaimService claims, ServerEventService events, NormalProgressService normal)
    {
        (_database, _dispatcher, _claims, _events, _normal) = (database, dispatcher, claims, events, normal);
        // Process-local issuance key: an authenticated Gateway can use a lease but cannot mint one.
        // A Progress restart intentionally requires exact re-issuance against the durable cleanup claim;
        // InvalidLease alone is not a database-conflict verdict.
        _leaseKey = RandomNumberGenerator.GetBytes(32);
    }

    internal Task<LifecycleRecoveryEventResponse> IssueEventLeaseAsync(LifecycleRecoveryEventLeaseIssueRequest request, CancellationToken ct)
    {
        LifecycleRecoveryEventLeaseIssueRequest frozen = Freeze(request);
        ProgressServerEventEnvelope envelope = new();
        if (!TryCommon(frozen, out ZoneLifecycleAuthorityRecord? record, out string recordHash) ||
            !ZoneProgressEventSavedBytesCodec.TryDecode(frozen.SavedEventBytes, out envelope) ||
            !EventMatchesRecord(envelope, record!) || !EventWindow(record!, envelope.EventSequence) ||
            !ValidTransport(frozen.CurrentTransport, frozen.CurrentRecoveryAuthority, record!))
            return Task.FromResult(EventFail("InvalidInput", envelope.EventId));
        string savedHash = Sha256(frozen.SavedEventBytes);
        return DispatchEventAsync(frozen.ExpectedClaim.UserId, "RecoveredEventLease",
            token => IssueEventInDatabaseAsync(frozen, record!, recordHash, envelope, savedHash, token), envelope.EventId, ct);
    }

    internal Task<LifecycleRecoveryEventResponse> SubmitEventAsync(LifecycleRecoveryEventSubmitRequest request, CancellationToken ct)
    {
        LifecycleRecoveryEventSubmitRequest frozen = Freeze(request);
        ProgressServerEventEnvelope envelope = new();
        if (!TryCommon(frozen, out ZoneLifecycleAuthorityRecord? record, out string recordHash) ||
            !ZoneProgressEventSavedBytesCodec.TryDecode(frozen.SavedEventBytes, out envelope) ||
            !EventMatchesRecord(envelope, record!) || !EventWindow(record!, envelope.EventSequence) ||
            !ValidTransport(frozen.CurrentTransport, frozen.CurrentRecoveryAuthority, record!))
            return Task.FromResult(EventFail("InvalidInput", envelope.EventId));
        string savedHash = Sha256(frozen.SavedEventBytes);
        RecoveredZoneEventIngressLease expected = EventLease(frozen, record!, recordHash, envelope, savedHash);
        if (!EventLeaseEquals(expected, frozen.Lease) || !VerifyEventLease(frozen.Lease))
            return Task.FromResult(EventFail("InvalidLease", envelope.EventId));
        return DispatchEventAsync(frozen.ExpectedClaim.UserId, "RecoveredEventSubmit",
            token => SubmitEventInDatabaseAsync(frozen, record!, recordHash, envelope, savedHash, token), envelope.EventId, ct);
    }

    internal Task<LifecycleRecoveryGatherResponse> IssueGatherLeaseAsync(LifecycleRecoveryGatherLeaseIssueRequest request, CancellationToken ct)
    {
        LifecycleRecoveryGatherLeaseIssueRequest frozen = Freeze(request);
        if (!TryCommon(frozen, out ZoneLifecycleAuthorityRecord? record, out string recordHash) ||
            !GatherRecord(record!) || !ValidTransport(frozen.CurrentTransport, frozen.CurrentRecoveryAuthority, record!))
            return Task.FromResult(GatherFail("InvalidInput"));
        return DispatchGatherAsync(frozen.ExpectedClaim.UserId, "RecoveredGatherLease",
            token => IssueGatherInDatabaseAsync(frozen, record!, recordHash, token), ct);
    }

    internal Task<LifecycleRecoveryGatherResponse> QueryGatherAsync(NormalProgressLifecycleRecoveredGatherQuery request, CancellationToken ct)
    {
        NormalProgressLifecycleRecoveredGatherQuery frozen = Freeze(request);
        if (!TryCommon(frozen, out ZoneLifecycleAuthorityRecord? record, out string recordHash) ||
            !GatherRecord(record!) || !ValidTransport(frozen.CurrentTransport, frozen.CurrentRecoveryAuthority, record!))
            return Task.FromResult(GatherFail("InvalidInput"));
        RecoveredGatherLifecycleLease expected = GatherLease(frozen, record!, recordHash);
        if (!GatherLeaseEquals(expected, frozen.Lease) || !VerifyGatherLease(frozen.Lease))
            return Task.FromResult(GatherFail("InvalidLease"));
        return DispatchGatherAsync(frozen.ExpectedClaim.UserId, "RecoveredGatherQuery",
            token => QueryGatherInDatabaseAsync(frozen, record!, recordHash, token), ct);
    }

    private async Task<LifecycleRecoveryEventResponse> IssueEventInDatabaseAsync(
        LifecycleRecoveryEventLeaseIssueRequest request, ZoneLifecycleAuthorityRecord record, string recordHash,
        ProgressServerEventEnvelope envelope, string savedHash, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            await LockEventAsync(c, t, envelope.EventId, ct);
            await LockUserAsync(c, t, request.ExpectedClaim.UserId, ct);
            LifecycleRecoveryClaimAuthorization auth = await _claims.AuthorizeLockedLifecycleOperationAsync(
                c, t, request.ExpectedClaim, record, recordHash, request.CurrentRecoveryAuthority, ct);
            if (!auth.Authorized || !ValidTransport(request.CurrentTransport, request.CurrentRecoveryAuthority, record) ||
                !entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
                return EventFail(auth.Authorized ? "Unavailable" : auth.Outcome, envelope.EventId);
            RecoveredZoneEventIngressLease lease = EventLease(request, record, recordHash, envelope, savedHash);
            lease.Authority = SignEventLease(lease);
            await t.CommitAsync(ct);
            return new LifecycleRecoveryEventResponse { Outcome = "LeaseIssued", EventId = envelope.EventId, SavedBytesSha256 = savedHash, Lease = lease };
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return EventFail("Unavailable", envelope.EventId); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return EventFail("Unavailable", envelope.EventId); }
    }

    private async Task<LifecycleRecoveryEventResponse> SubmitEventInDatabaseAsync(
        LifecycleRecoveryEventSubmitRequest request, ZoneLifecycleAuthorityRecord record, string recordHash,
        ProgressServerEventEnvelope envelope, string savedHash, CancellationToken ct)
    {
        EventTransactionAuthority authority = new(this, request, record, recordHash, envelope, savedHash);
        ProgressServerEventResponse response = await _events.ExecuteRecoveredAsync(envelope, authority, ct);
        return response.Recorded
            ? new LifecycleRecoveryEventResponse { Outcome = response.Outcome, Recorded = true, EventId = envelope.EventId, SavedBytesSha256 = savedHash }
            : EventFail(response.Outcome, envelope.EventId);
    }

    private async Task<LifecycleRecoveryGatherResponse> IssueGatherInDatabaseAsync(
        LifecycleRecoveryGatherLeaseIssueRequest request, ZoneLifecycleAuthorityRecord record, string recordHash, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, request.ExpectedClaim.UserId, ct);
            LifecycleRecoveryClaimAuthorization auth = await _claims.AuthorizeLockedLifecycleOperationAsync(
                c, t, request.ExpectedClaim, record, recordHash, request.CurrentRecoveryAuthority, ct);
            if (!auth.Authorized || !ValidTransport(request.CurrentTransport, request.CurrentRecoveryAuthority, record) ||
                !await OriginalPlacementActiveAsync(c, t, record, ct) ||
                !entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
                return GatherFail(auth.Authorized ? "Unavailable" : auth.Outcome);
            RecoveredGatherLifecycleLease lease = GatherLease(request, record, recordHash);
            lease.Authority = SignGatherLease(lease);
            await t.CommitAsync(ct);
            return new LifecycleRecoveryGatherResponse
            {
                Outcome = "LeaseIssued", PermitId = lease.PermitId, CommandEpoch = lease.CommandEpoch,
                Sequence = lease.Sequence, CommandInputHash = lease.CommandInputHash, Lease = lease,
            };
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return GatherFail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.LifecycleRecovery); return GatherFail("Unavailable"); }
    }

    private async Task<LifecycleRecoveryGatherResponse> QueryGatherInDatabaseAsync(
        NormalProgressLifecycleRecoveredGatherQuery request, ZoneLifecycleAuthorityRecord record, string recordHash, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, request.ExpectedClaim.UserId, ct);
            LifecycleRecoveryClaimAuthorization auth = await _claims.AuthorizeLockedLifecycleOperationAsync(
                c, t, request.ExpectedClaim, record, recordHash, request.CurrentRecoveryAuthority, ct);
            if (!auth.Authorized || !ValidTransport(request.CurrentTransport, request.CurrentRecoveryAuthority, record) ||
                !await OriginalPlacementActiveAsync(c, t, record, ct) ||
                !entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
                return GatherFail(auth.Authorized ? "Unavailable" : auth.Outcome);
            LifecycleRecoveryGatherResponse response = await _normal.ReadLifecycleRecoveredGatherAsync(
                c, t, request.ExpectedClaim.UserId, request.Lease.PermitId, request.Lease.CommandEpoch,
                request.Lease.Sequence, request.Lease.CommandInputHash, ct);
            LifecycleRecoveryClaimAuthorization final = await _claims.AuthorizeLockedLifecycleOperationAsync(
                c, t, request.ExpectedClaim, record, recordHash, request.CurrentRecoveryAuthority, ct);
            if (!final.Authorized || !ValidTransport(request.CurrentTransport, request.CurrentRecoveryAuthority, record) ||
                !GatherLeaseEquals(GatherLease(request, record, recordHash), request.Lease) ||
                !VerifyGatherLease(request.Lease) || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct))
            {
                await t.RollbackAsync(ct);
                return GatherFail("Unavailable");
            }
            await t.CommitAsync(ct);
            return response;
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return GatherFail("Unavailable"); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return GatherFail("Unavailable"); }
        catch (System.Text.Json.JsonException) { return GatherFail("Unavailable"); }
    }

    private bool TryCommon(LifecycleRecoveryLifecycleRequest request,
        out ZoneLifecycleAuthorityRecord? record, out string recordHash)
    {
        record = null; recordHash = string.Empty;
        return request.ProtocolVersion == 2 && LifecycleRecoveryClaimService.ValidLease(request.ExpectedClaim) &&
            LifecycleRecoveryClaimService.ValidCurrent(request.CurrentRecoveryAuthority) &&
            LifecycleRecoveryClaimService.TryRecord(request.CurrentAuthorityRecord, out record, out recordHash);
    }

    private static bool EventMatchesRecord(ProgressServerEventEnvelope envelope, ZoneLifecycleAuthorityRecord record) =>
        record.Role == ZoneLifecycleAuthorityRole.Main &&
        record.Phase is ZoneLifecycleAuthorityPhase.DrainIntent or ZoneLifecycleAuthorityPhase.Draining &&
        envelope.UserId == record.OriginalC2.UserId && envelope.SessionEpoch == record.OriginalC2.SessionEpoch &&
        envelope.PlacementId == record.OriginalC2.PlacementId && envelope.ZoneId == record.OriginalC2.ZoneId &&
        (envelope.EventKind != "ZoneVisited" ||
            record.OriginalC2.AdmissionPurpose == "Transfer" && envelope.TransferId == record.OriginalC2.TransferId);

    private static bool EventWindow(ZoneLifecycleAuthorityRecord record, long sequence) =>
        record.Outbox.SealState is ZoneLifecycleOutboxSealState.Open or ZoneLifecycleOutboxSealState.Sealed &&
        record.Outbox.LastAcknowledgedSequence < record.Outbox.LastIssuedSequence &&
        sequence > record.Outbox.LastAcknowledgedSequence && sequence <= record.Outbox.LastIssuedSequence;

    private static bool GatherRecord(ZoneLifecycleAuthorityRecord record) =>
        record.Role == ZoneLifecycleAuthorityRole.Main && record.LatestPermit is not null &&
        record.PermitPhase is ZoneLifecyclePermitPhase.GrantIntent or ZoneLifecyclePermitPhase.Granted or ZoneLifecyclePermitPhase.ReleaseIntent;

    private static bool ValidTransport(LifecycleRecoveryTransportEvidence value,
        LifecycleRecoveryCurrentAuthority current, ZoneLifecycleAuthorityRecord record)
    {
        if (value is null || !value.CurrentPeerValidated || !value.CurrentZoneRegistrationValidated ||
            !value.CurrentRecoveryLeaseValidated || value.GatewayInstanceId != current.GatewayInstanceId ||
            value.RoutingOwnerFencingToken != current.RoutingOwnerFencingToken ||
            !CanonicalGuid(value.ZoneRegistrationReference) || value.ZoneConnectionAttempt <= 0 ||
            value.ZoneId != record.OriginalC2.ZoneId || value.ZoneName != record.OriginalC2.ZoneName ||
            value.ZoneGeneration <= 0 || value.GatewayHostGeneration <= 0 ||
            !CanonicalN(value.RecoveryLeaseHolderId) || !CanonicalN(value.RecoveryLeaseRequestId) ||
            value.RecoveryLeaseZoneId != record.OriginalC2.ZoneId ||
            value.RecoveryLeaseRuntimeGeneration != record.Outbox.Identity.ZoneGeneration ||
            value.RecoveryLeaseRuntimeGeneration <= 0 || value.RecoveryLeaseRuntimeGeneration >= value.ZoneGeneration ||
            value.RecoveryLeaseUserId != record.OriginalC2.UserId ||
            value.RecoveryLeaseSessionEpoch != record.OriginalC2.SessionEpoch ||
            value.RecoveryLeasePlacementId != record.OriginalC2.PlacementId ||
            value.RecoveryLeaseMode != "Recovery" || value.RecoveryLeaseFencingToken <= 0 ||
            value.RecoveryLeaseExpiresUnixMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) return false;
        return true;
    }

    private static async Task<bool> OriginalPlacementActiveAsync(NpgsqlConnection c, NpgsqlTransaction t,
        ZoneLifecycleAuthorityRecord record, CancellationToken ct)
    {
        await using NpgsqlCommand q = new("""
            SELECT 1
            FROM trade_proof.player_root root
            JOIN trade_proof.session_registration registration
              ON registration.user_id=root.user_id AND registration.auth_session_id=@auth AND registration.session_epoch=@session
            JOIN trade_proof.player_zone_placement placement
              ON placement.user_id=root.user_id AND placement.placement_id=@placement
            WHERE root.user_id=@u AND root.session_epoch=@session
              AND placement.session_epoch=@session AND placement.zone_id=@zone AND placement.zone_name=@zoneName
              AND placement.state='Active'
            FOR UPDATE OF root,registration,placement;
            """, c, t);
        q.Parameters.AddWithValue("auth", Guid.ParseExact(record.OriginalC2.AuthSessionId, "D"));
        q.Parameters.AddWithValue("session", record.OriginalC2.SessionEpoch);
        q.Parameters.AddWithValue("placement", Guid.ParseExact(record.OriginalC2.PlacementId, "D"));
        q.Parameters.AddWithValue("u", record.OriginalC2.UserId);
        q.Parameters.AddWithValue("zone", record.OriginalC2.ZoneId);
        q.Parameters.AddWithValue("zoneName", record.OriginalC2.ZoneName);
        return await q.ExecuteScalarAsync(ct) is not null and not DBNull;
    }

    private RecoveredZoneEventIngressLease EventLease(LifecycleRecoveryLifecycleRequest request,
        ZoneLifecycleAuthorityRecord record, string recordHash, ProgressServerEventEnvelope envelope, string savedHash)
    {
        long minimum = checked(record.Outbox.LastAcknowledgedSequence + 1);
        return new RecoveredZoneEventIngressLease
        {
            UserId = request.ExpectedClaim.UserId, RecoveryId = request.ExpectedClaim.RecoveryId,
            OriginalAuthoritySha256 = request.ExpectedClaim.OriginalAuthoritySha256,
            ClaimVersion = request.ExpectedClaim.ClaimVersion, SidecarGeneration = record.Generation, SidecarSha256 = recordHash,
            OriginalPlacementId = record.OriginalC2.PlacementId, OriginalZoneId = record.OriginalC2.ZoneId,
            OriginalZoneName = record.OriginalC2.ZoneName, OriginalZoneGeneration = record.OriginalC2.ZoneGeneration,
            OriginalSessionEpoch = record.OriginalC2.SessionEpoch, MinimumEventSequence = minimum,
            MaximumEventSequence = record.Outbox.LastIssuedSequence, EventId = envelope.EventId,
            EventSequence = envelope.EventSequence, EventKind = envelope.EventKind, TransferId = envelope.TransferId,
            SavedBytesSha256 = savedHash,
            CurrentTransport = request switch
            {
                LifecycleRecoveryEventLeaseIssueRequest issue => Freeze(issue.CurrentTransport),
                LifecycleRecoveryEventSubmitRequest submit => Freeze(submit.CurrentTransport),
                _ => new LifecycleRecoveryTransportEvidence(),
            },
        };
    }

    private static RecoveredGatherLifecycleLease GatherLease(LifecycleRecoveryLifecycleRequest request,
        ZoneLifecycleAuthorityRecord record, string recordHash)
    {
        ZoneLifecycleGatherPermit permit = record.LatestPermit!;
        return new RecoveredGatherLifecycleLease
        {
            UserId = request.ExpectedClaim.UserId, RecoveryId = request.ExpectedClaim.RecoveryId,
            OriginalAuthoritySha256 = request.ExpectedClaim.OriginalAuthoritySha256,
            ClaimVersion = request.ExpectedClaim.ClaimVersion, SidecarGeneration = record.Generation, SidecarSha256 = recordHash,
            PermitId = permit.PermitId, CommandEpoch = permit.CommandEpoch, Sequence = permit.Sequence,
            CommandInputHash = permit.CommandInputHash, FrozenRequestByteCount = permit.FrozenRequestByteCount,
            CurrentTransport = request switch
            {
                LifecycleRecoveryGatherLeaseIssueRequest issue => Freeze(issue.CurrentTransport),
                NormalProgressLifecycleRecoveredGatherQuery query => Freeze(query.CurrentTransport),
                _ => new LifecycleRecoveryTransportEvidence(),
            },
        };
    }

    private string SignEventLease(RecoveredZoneEventIngressLease lease)
    {
        using MemoryStream s = new(); Write(s, "recovered-zone-event-ingress-v1");
        Write(s, lease.UserId); Write(s, lease.RecoveryId); Write(s, lease.OriginalAuthoritySha256);
        Write(s, lease.ClaimVersion); Write(s, lease.SidecarGeneration); Write(s, lease.SidecarSha256);
        Write(s, lease.OriginalPlacementId); Write(s, lease.OriginalZoneId); Write(s, lease.OriginalZoneName);
        Write(s, lease.OriginalZoneGeneration); Write(s, lease.OriginalSessionEpoch);
        Write(s, lease.MinimumEventSequence); Write(s, lease.MaximumEventSequence); Write(s, lease.EventId);
        Write(s, lease.EventSequence); Write(s, lease.EventKind); Write(s, lease.TransferId); Write(s, lease.SavedBytesSha256);
        Write(s, lease.CurrentTransport); return Sign(s);
    }

    private string SignGatherLease(RecoveredGatherLifecycleLease lease)
    {
        using MemoryStream s = new(); Write(s, "recovered-gather-lifecycle-v1");
        Write(s, lease.UserId); Write(s, lease.RecoveryId); Write(s, lease.OriginalAuthoritySha256);
        Write(s, lease.ClaimVersion); Write(s, lease.SidecarGeneration); Write(s, lease.SidecarSha256);
        Write(s, lease.PermitId); Write(s, lease.CommandEpoch); Write(s, lease.Sequence);
        Write(s, lease.CommandInputHash); Write(s, lease.FrozenRequestByteCount);
        Write(s, lease.CurrentTransport); return Sign(s);
    }

    private bool VerifyEventLease(RecoveredZoneEventIngressLease lease) =>
        TryDecodeAuthority(lease.Authority, out byte[] supplied) &&
        CryptographicOperations.FixedTimeEquals(supplied, DecodeSigned(SignEventLease(lease)));
    private bool VerifyGatherLease(RecoveredGatherLifecycleLease lease) =>
        TryDecodeAuthority(lease.Authority, out byte[] supplied) &&
        CryptographicOperations.FixedTimeEquals(supplied, DecodeSigned(SignGatherLease(lease)));
    private string Sign(MemoryStream stream)
    { using HMACSHA256 hmac = new(_leaseKey); return Base64Url(hmac.ComputeHash(stream.ToArray())); }

    private static bool EventLeaseEquals(RecoveredZoneEventIngressLease expected, RecoveredZoneEventIngressLease actual) =>
        actual is not null && expected.UserId == actual.UserId && expected.RecoveryId == actual.RecoveryId &&
        expected.OriginalAuthoritySha256 == actual.OriginalAuthoritySha256 && expected.ClaimVersion == actual.ClaimVersion &&
        expected.SidecarGeneration == actual.SidecarGeneration && expected.SidecarSha256 == actual.SidecarSha256 &&
        expected.OriginalPlacementId == actual.OriginalPlacementId && expected.OriginalZoneId == actual.OriginalZoneId &&
        expected.OriginalZoneName == actual.OriginalZoneName && expected.OriginalZoneGeneration == actual.OriginalZoneGeneration &&
        expected.OriginalSessionEpoch == actual.OriginalSessionEpoch && expected.MinimumEventSequence == actual.MinimumEventSequence &&
        expected.MaximumEventSequence == actual.MaximumEventSequence && expected.EventId == actual.EventId &&
        expected.EventSequence == actual.EventSequence && expected.EventKind == actual.EventKind &&
        expected.TransferId == actual.TransferId && expected.SavedBytesSha256 == actual.SavedBytesSha256 &&
        TransportEquals(expected.CurrentTransport, actual.CurrentTransport);

    private static bool GatherLeaseEquals(RecoveredGatherLifecycleLease expected, RecoveredGatherLifecycleLease actual) =>
        actual is not null && expected.UserId == actual.UserId && expected.RecoveryId == actual.RecoveryId &&
        expected.OriginalAuthoritySha256 == actual.OriginalAuthoritySha256 && expected.ClaimVersion == actual.ClaimVersion &&
        expected.SidecarGeneration == actual.SidecarGeneration && expected.SidecarSha256 == actual.SidecarSha256 &&
        expected.PermitId == actual.PermitId && expected.CommandEpoch == actual.CommandEpoch &&
        expected.Sequence == actual.Sequence && expected.CommandInputHash == actual.CommandInputHash &&
        expected.FrozenRequestByteCount == actual.FrozenRequestByteCount &&
        TransportEquals(expected.CurrentTransport, actual.CurrentTransport);

    private static bool TransportEquals(LifecycleRecoveryTransportEvidence a, LifecycleRecoveryTransportEvidence b) =>
        a is not null && b is not null && a.GatewayInstanceId == b.GatewayInstanceId &&
        a.RoutingOwnerFencingToken == b.RoutingOwnerFencingToken &&
        a.ZoneRegistrationReference == b.ZoneRegistrationReference && a.ZoneConnectionAttempt == b.ZoneConnectionAttempt &&
        a.ZoneId == b.ZoneId && a.ZoneName == b.ZoneName && a.ZoneGeneration == b.ZoneGeneration &&
        a.GatewayHostGeneration == b.GatewayHostGeneration && a.RecoveryLeaseHolderId == b.RecoveryLeaseHolderId &&
        a.RecoveryLeaseRequestId == b.RecoveryLeaseRequestId && a.RecoveryLeaseZoneId == b.RecoveryLeaseZoneId &&
        a.RecoveryLeaseRuntimeGeneration == b.RecoveryLeaseRuntimeGeneration &&
        a.RecoveryLeaseUserId == b.RecoveryLeaseUserId && a.RecoveryLeaseSessionEpoch == b.RecoveryLeaseSessionEpoch &&
        a.RecoveryLeasePlacementId == b.RecoveryLeasePlacementId && a.RecoveryLeaseMode == b.RecoveryLeaseMode &&
        a.RecoveryLeaseFencingToken == b.RecoveryLeaseFencingToken &&
        a.RecoveryLeaseExpiresUnixMilliseconds == b.RecoveryLeaseExpiresUnixMilliseconds &&
        a.CurrentPeerValidated == b.CurrentPeerValidated &&
        a.CurrentZoneRegistrationValidated == b.CurrentZoneRegistrationValidated &&
        a.CurrentRecoveryLeaseValidated == b.CurrentRecoveryLeaseValidated;

    private async Task<LifecycleRecoveryEventResponse> DispatchEventAsync(string user, string operation,
        Func<CancellationToken, Task<LifecycleRecoveryEventResponse>> action, string eventId, CancellationToken ct) =>
        await _dispatcher.RunAsync(user, operation, action, ct) ?? EventFail("Busy", eventId);
    private async Task<LifecycleRecoveryGatherResponse> DispatchGatherAsync(string user, string operation,
        Func<CancellationToken, Task<LifecycleRecoveryGatherResponse>> action, CancellationToken ct) =>
        await _dispatcher.RunAsync(user, operation, action, ct) ?? GatherFail("Busy");

    private static Task LockEventAsync(NpgsqlConnection c, NpgsqlTransaction t, string eventId, CancellationToken ct) =>
        ExecuteAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", ct,
            ("key", "progress-event:" + Guid.ParseExact(eventId, "D").ToString("D")));
    private static Task LockUserAsync(NpgsqlConnection c, NpgsqlTransaction t, string user, CancellationToken ct) =>
        ExecuteAsync(c, t, "SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@key,0));", ct, ("key", "trade-user:" + user));
    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct,
        params (string Name, object Value)[] values)
    {
        await using NpgsqlCommand q = new(sql, c, t);
        foreach ((string name, object value) in values) q.Parameters.AddWithValue(name, value);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static bool CanonicalGuid(string value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == value;
    private static bool CanonicalN(string value) => Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty && id.ToString("N") == value;
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] DecodeSigned(string value) { TryDecodeAuthority(value, out byte[] bytes); return bytes; }
    private static bool TryDecodeAuthority(string value, out byte[] bytes)
    {
        bytes = [];
        if (value is null || value.Length != 43 || value.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))) return false;
        try { bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "="); return bytes.Length == 32; }
        catch (FormatException) { bytes = []; return false; }
    }
    private static void Write(Stream stream, LifecycleRecoveryTransportEvidence v)
    {
        Write(stream, v.GatewayInstanceId); Write(stream, v.RoutingOwnerFencingToken); Write(stream, v.ZoneRegistrationReference);
        Write(stream, v.ZoneConnectionAttempt); Write(stream, v.ZoneId); Write(stream, v.ZoneName); Write(stream, v.ZoneGeneration);
        Write(stream, v.GatewayHostGeneration); Write(stream, v.RecoveryLeaseHolderId); Write(stream, v.RecoveryLeaseRequestId);
        Write(stream, v.RecoveryLeaseZoneId); Write(stream, v.RecoveryLeaseRuntimeGeneration); Write(stream, v.RecoveryLeaseUserId);
        Write(stream, v.RecoveryLeaseSessionEpoch); Write(stream, v.RecoveryLeasePlacementId); Write(stream, v.RecoveryLeaseMode);
        Write(stream, v.RecoveryLeaseFencingToken); Write(stream, v.RecoveryLeaseExpiresUnixMilliseconds);
        Write(stream, v.CurrentPeerValidated ? 1L : 0L); Write(stream, v.CurrentZoneRegistrationValidated ? 1L : 0L);
        Write(stream, v.CurrentRecoveryLeaseValidated ? 1L : 0L);
    }
    private static void Write(Stream stream, string value)
    { byte[] bytes = Encoding.UTF8.GetBytes(value); Span<byte> length = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length); stream.Write(length); stream.Write(bytes); }
    private static void Write(Stream stream, long value)
    { Span<byte> bytes = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(bytes, value); stream.Write(bytes); }

    private static LifecycleRecoveryEventLeaseIssueRequest Freeze(LifecycleRecoveryEventLeaseIssueRequest r) => new()
    {
        ProtocolVersion = r?.ProtocolVersion ?? 0, ExpectedClaim = LifecycleRecoveryClaimService.Freeze(r?.ExpectedClaim),
        CurrentAuthorityRecord = r?.CurrentAuthorityRecord?.ToArray() ?? [],
        CurrentRecoveryAuthority = LifecycleRecoveryClaimService.Freeze(r?.CurrentRecoveryAuthority),
        CurrentTransport = Freeze(r?.CurrentTransport), SavedEventBytes = r?.SavedEventBytes?.ToArray() ?? [],
    };
    private static LifecycleRecoveryEventSubmitRequest Freeze(LifecycleRecoveryEventSubmitRequest r) => new()
    {
        ProtocolVersion = r?.ProtocolVersion ?? 0, ExpectedClaim = LifecycleRecoveryClaimService.Freeze(r?.ExpectedClaim),
        CurrentAuthorityRecord = r?.CurrentAuthorityRecord?.ToArray() ?? [],
        CurrentRecoveryAuthority = LifecycleRecoveryClaimService.Freeze(r?.CurrentRecoveryAuthority),
        CurrentTransport = Freeze(r?.CurrentTransport), Lease = Freeze(r?.Lease),
        SavedEventBytes = r?.SavedEventBytes?.ToArray() ?? [],
    };
    private static LifecycleRecoveryGatherLeaseIssueRequest Freeze(LifecycleRecoveryGatherLeaseIssueRequest r) => new()
    {
        ProtocolVersion = r?.ProtocolVersion ?? 0, ExpectedClaim = LifecycleRecoveryClaimService.Freeze(r?.ExpectedClaim),
        CurrentAuthorityRecord = r?.CurrentAuthorityRecord?.ToArray() ?? [],
        CurrentRecoveryAuthority = LifecycleRecoveryClaimService.Freeze(r?.CurrentRecoveryAuthority),
        CurrentTransport = Freeze(r?.CurrentTransport),
    };
    private static NormalProgressLifecycleRecoveredGatherQuery Freeze(NormalProgressLifecycleRecoveredGatherQuery r) => new()
    {
        ProtocolVersion = r?.ProtocolVersion ?? 0, ExpectedClaim = LifecycleRecoveryClaimService.Freeze(r?.ExpectedClaim),
        CurrentAuthorityRecord = r?.CurrentAuthorityRecord?.ToArray() ?? [],
        CurrentRecoveryAuthority = LifecycleRecoveryClaimService.Freeze(r?.CurrentRecoveryAuthority),
        CurrentTransport = Freeze(r?.CurrentTransport), Lease = Freeze(r?.Lease),
    };
    private static LifecycleRecoveryTransportEvidence Freeze(LifecycleRecoveryTransportEvidence? r) => new()
    {
        GatewayInstanceId=r?.GatewayInstanceId??string.Empty,RoutingOwnerFencingToken=r?.RoutingOwnerFencingToken??0,
        ZoneRegistrationReference=r?.ZoneRegistrationReference??string.Empty,ZoneConnectionAttempt=r?.ZoneConnectionAttempt??0,
        ZoneId=r?.ZoneId??string.Empty,ZoneName=r?.ZoneName??string.Empty,ZoneGeneration=r?.ZoneGeneration??0,
        GatewayHostGeneration=r?.GatewayHostGeneration??0,RecoveryLeaseHolderId=r?.RecoveryLeaseHolderId??string.Empty,
        RecoveryLeaseRequestId=r?.RecoveryLeaseRequestId??string.Empty,RecoveryLeaseZoneId=r?.RecoveryLeaseZoneId??string.Empty,
        RecoveryLeaseRuntimeGeneration=r?.RecoveryLeaseRuntimeGeneration??0,RecoveryLeaseUserId=r?.RecoveryLeaseUserId??string.Empty,
        RecoveryLeaseSessionEpoch=r?.RecoveryLeaseSessionEpoch??0,RecoveryLeasePlacementId=r?.RecoveryLeasePlacementId??string.Empty,
        RecoveryLeaseMode=r?.RecoveryLeaseMode??string.Empty,RecoveryLeaseFencingToken=r?.RecoveryLeaseFencingToken??0,
        RecoveryLeaseExpiresUnixMilliseconds=r?.RecoveryLeaseExpiresUnixMilliseconds??0,
        CurrentPeerValidated=r?.CurrentPeerValidated??false,CurrentZoneRegistrationValidated=r?.CurrentZoneRegistrationValidated??false,
        CurrentRecoveryLeaseValidated=r?.CurrentRecoveryLeaseValidated??false,
    };
    private static RecoveredZoneEventIngressLease Freeze(RecoveredZoneEventIngressLease? r) => new()
    {
        UserId=r?.UserId??string.Empty,RecoveryId=r?.RecoveryId??string.Empty,OriginalAuthoritySha256=r?.OriginalAuthoritySha256??string.Empty,
        ClaimVersion=r?.ClaimVersion??0,SidecarGeneration=r?.SidecarGeneration??0,SidecarSha256=r?.SidecarSha256??string.Empty,
        OriginalPlacementId=r?.OriginalPlacementId??string.Empty,OriginalZoneId=r?.OriginalZoneId??string.Empty,
        OriginalZoneName=r?.OriginalZoneName??string.Empty,OriginalZoneGeneration=r?.OriginalZoneGeneration??0,
        OriginalSessionEpoch=r?.OriginalSessionEpoch??0,MinimumEventSequence=r?.MinimumEventSequence??0,
        MaximumEventSequence=r?.MaximumEventSequence??0,EventId=r?.EventId??string.Empty,EventSequence=r?.EventSequence??0,
        EventKind=r?.EventKind??string.Empty,TransferId=r?.TransferId??string.Empty,SavedBytesSha256=r?.SavedBytesSha256??string.Empty,
        CurrentTransport=Freeze(r?.CurrentTransport),Authority=r?.Authority??string.Empty,
    };
    private static RecoveredGatherLifecycleLease Freeze(RecoveredGatherLifecycleLease? r) => new()
    {
        UserId=r?.UserId??string.Empty,RecoveryId=r?.RecoveryId??string.Empty,OriginalAuthoritySha256=r?.OriginalAuthoritySha256??string.Empty,
        ClaimVersion=r?.ClaimVersion??0,SidecarGeneration=r?.SidecarGeneration??0,SidecarSha256=r?.SidecarSha256??string.Empty,
        PermitId=r?.PermitId??string.Empty,CommandEpoch=r?.CommandEpoch??0,Sequence=r?.Sequence??0,
        CommandInputHash=r?.CommandInputHash??string.Empty,FrozenRequestByteCount=r?.FrozenRequestByteCount??0,
        CurrentTransport=Freeze(r?.CurrentTransport),Authority=r?.Authority??string.Empty,
    };
    private static LifecycleRecoveryEventResponse EventFail(string outcome, string? eventId) => new() { Outcome=outcome,EventId=eventId??string.Empty };
    private static LifecycleRecoveryGatherResponse GatherFail(string outcome) => new() { Outcome=outcome };

    /// <summary>A single-purpose authority object that always performs the exact claim and ingress-lease checks.</summary>
    internal sealed class EventTransactionAuthority
    {
        private readonly LifecycleRecoveryRecoveredService _owner;
        private readonly LifecycleRecoveryEventSubmitRequest _request;
        private readonly ZoneLifecycleAuthorityRecord _record;
        private readonly string _recordHash;
        private readonly ProgressServerEventEnvelope _envelope;
        private readonly string _savedHash;

        internal EventTransactionAuthority(LifecycleRecoveryRecoveredService owner, LifecycleRecoveryEventSubmitRequest request,
            ZoneLifecycleAuthorityRecord record, string recordHash, ProgressServerEventEnvelope envelope, string savedHash)
        {
            (_owner,_request,_record,_recordHash,_envelope,_savedHash)=(owner,request,record,recordHash,envelope,savedHash);
        }

        internal async Task<bool> AuthorizeAsync(NpgsqlConnection c, NpgsqlTransaction t, CancellationToken ct)
        {
            LifecycleRecoveryClaimAuthorization result = await _owner._claims.AuthorizeLockedLifecycleOperationAsync(
                c,t,_request.ExpectedClaim,_record,_recordHash,_request.CurrentRecoveryAuthority,ct);
            return result.Authorized &&
                ValidTransport(_request.CurrentTransport,_request.CurrentRecoveryAuthority,_record) &&
                EventLeaseEquals(_owner.EventLease(_request,_record,_recordHash,_envelope,_savedHash),_request.Lease) &&
                _owner.VerifyEventLease(_request.Lease);
        }

        internal async Task<bool> AuthorizeForCommitAsync(NpgsqlConnection c, NpgsqlTransaction t, CancellationToken ct) =>
            await AuthorizeAsync(c, t, ct) && await ProgressRuntimeGate.AllowsAsync(_owner._database, c, t, ct);
    }
}
