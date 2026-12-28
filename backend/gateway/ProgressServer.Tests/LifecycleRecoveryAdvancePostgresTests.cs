using System.Text.Json;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class LifecycleRecoveryAdvancePostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private const string Secret = "test-only-lifecycle-advance-secret";
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private NormalProgressService _normal = null!;
    private ZonePlacementService _placements = null!;
    private LifecycleRecoveryClaimService _claims = null!;
    private LifecycleRecoveryAdvanceService _advance = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        UserCommandDispatcher dispatcher = new();
        _normal = new NormalProgressService(_database, dispatcher, CanonicalCutoverFixture.EmptyCatalog());
        _placements = new ZonePlacementService(_database, dispatcher);
        _claims = new LifecycleRecoveryClaimService(_database, dispatcher, Secret);
        _advance = new LifecycleRecoveryAdvanceService(_database, dispatcher, _claims);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task AdvanceCloseRequiresExactClaimAndRecordsOnlyTheSealedFinal()
    {
        RecoveryContext context = await CreateAsync("close-user", 100, RecoveryKind.Close, long.MaxValue);
        LifecycleRecoveryInspectRequest inspect = Request<LifecycleRecoveryInspectRequest>(context);
        LifecycleRecoveryLifecycleResponse pending = await _advance.InspectAsync(inspect, default);
        Assert.Equal("Ok", pending.Outcome);
        Assert.Equal("PendingClose", pending.Classification);

        LifecycleRecoveryAdvanceCloseRequest stale = Request<LifecycleRecoveryAdvanceCloseRequest>(context);
        stale.ExpectedClaim.ClaimVersion++;
        Assert.Equal("InvalidAuthority", (await _advance.AdvanceCloseAsync(stale, default)).Outcome);
        LifecycleRecoveryAdvanceCloseRequest wrongOwner = Request<LifecycleRecoveryAdvanceCloseRequest>(context);
        wrongOwner.CurrentRecoveryAuthority.RedisOwnershipValidated = false;
        Assert.Equal("InvalidInput", (await _advance.AdvanceCloseAsync(wrongOwner, default)).Outcome);
        LifecycleRecoveryAdvanceCloseRequest staleOwner = Request<LifecycleRecoveryAdvanceCloseRequest>(context);
        staleOwner.CurrentRecoveryAuthority.GatewayInstanceId = "gateway-stale";
        staleOwner.CurrentRecoveryAuthority.RoutingOwnerFencingToken = 1;
        Assert.Equal("InvalidAuthority", (await _advance.AdvanceCloseAsync(staleOwner, default)).Outcome);

        ZoneLifecycleAuthorityRecord beforeReady = ActiveRecord(context.C2);
        LifecycleRecoveryAdvanceCloseRequest tooEarly = Request<LifecycleRecoveryAdvanceCloseRequest>(context);
        tooEarly.CurrentAuthorityRecord = Encode(beforeReady);
        Assert.Equal("InvalidTransition", (await _advance.AdvanceCloseAsync(tooEarly, default)).Outcome);
        ZoneLifecycleFullC2 wrongOriginal = new(context.C2.ProtocolVersion, context.C2.SessionId, context.C2.UserId,
            context.C2.AuthSessionId, context.C2.SessionEpoch, context.C2.ConsumerEpoch, context.C2.ConsumerClaimId,
            context.C2.GatewayInstanceId, context.C2.RoutingOwnerFencingToken, Id(190), Id(191), context.C2.ZoneName,
            context.C2.ZoneGeneration, Id(192), "Initial", string.Empty);
        LifecycleRecoveryAdvanceCloseRequest wrongOriginalRequest = Request<LifecycleRecoveryAdvanceCloseRequest>(context);
        wrongOriginalRequest.CurrentAuthorityRecord = Encode(LifecycleRecord(wrongOriginal, context.RecoveryId,
            context.Record.Correlations.RetirementId, long.MaxValue, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose));
        Assert.Equal("StaleClaim", (await _advance.AdvanceCloseAsync(wrongOriginalRequest, default)).Outcome);
        LifecycleRecoveryAdvanceCloseRequest wrongFinal = Request<LifecycleRecoveryAdvanceCloseRequest>(context);
        wrongFinal.CurrentAuthorityRecord = Encode(LifecycleRecord(context.C2, context.RecoveryId,
            context.Record.Correlations.RetirementId, long.MaxValue - 1, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose));
        Assert.Equal("StaleClaim", (await _advance.AdvanceCloseAsync(wrongFinal, default)).Outcome);
        Assert.Equal("ConsumerSuperseded", (await _placements.CloseAsync(context.SourceRequest, long.MaxValue, default)).Outcome);

        long claimVersion = await NumberAsync("SELECT claim_version FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", context.User));
        LifecycleRecoveryLifecycleResponse closed = await _advance.AdvanceCloseAsync(Request<LifecycleRecoveryAdvanceCloseRequest>(context), default);
        Assert.Equal("Ok", closed.Outcome);
        Assert.Equal("RecordedClose", closed.Classification);
        Assert.Equal("Closed|9223372036854775807|Sealed", await TextAsync(
            "SELECT concat_ws('|',state,final_event_sequence::text,close_reason) FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p;",
            ("u", context.User), ("p", Guid.Parse(context.C2.PlacementId))));
        Assert.Equal(claimVersion, await NumberAsync("SELECT claim_version FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal("RecordedClose", (await _advance.AdvanceCloseAsync(Request<LifecycleRecoveryAdvanceCloseRequest>(context), default)).Classification);
    }

    [Fact]
    public async Task PreparedCancelUsesNeverOpenedProofAndRuntimeGateFailureRollsBack()
    {
        RecoveryContext context = await CreateAsync("cancel-user", 200, RecoveryKind.CancelPrepared, 0);
        LifecycleRecoveryLifecycleResponse pending = await _advance.InspectAsync(Request<LifecycleRecoveryInspectRequest>(context), default);
        Assert.Equal("PendingPreparedCancel", pending.Classification);

        await SqlAsync("""
            CREATE FUNCTION trade_proof.test_freeze_recovery_gate() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $$
            BEGIN UPDATE trade_proof.progress_cutover_operation SET phase='Frozen' WHERE id=1; RETURN NEW; END $$;
            CREATE TRIGGER test_freeze_recovery_gate BEFORE UPDATE ON trade_proof.player_zone_placement
            FOR EACH ROW EXECUTE FUNCTION trade_proof.test_freeze_recovery_gate();
            """);
        LifecycleRecoveryLifecycleResponse unavailable = await _advance.PreparedCancelAsync(Request<LifecycleRecoveryPreparedCancelRequest>(context), default);
        Assert.Equal("Unavailable", unavailable.Outcome);
        Assert.Equal("Prepared", await TextAsync("SELECT state FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p;",
            ("u", context.User), ("p", Guid.Parse(context.C2.PlacementId))));
        Assert.Equal("Completed", await TextAsync("SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
    }

    [Fact]
    public async Task PreparedCancelRejectsCommitIntentAndReplaysExactCanceledState()
    {
        RecoveryContext context = await CreateAsync("cancel-replay-user", 300, RecoveryKind.CancelPrepared, 0);
        LifecycleRecoveryLifecycleResponse canceled = await _advance.PreparedCancelAsync(Request<LifecycleRecoveryPreparedCancelRequest>(context), default);
        Assert.Equal("RecordedPreparedCancel", canceled.Classification);
        Assert.Equal("RecordedPreparedCancel", (await _advance.PreparedCancelAsync(Request<LifecycleRecoveryPreparedCancelRequest>(context), default)).Classification);
        Assert.Equal("Closed|0|PreparedCanceled", await TextAsync(
            "SELECT concat_ws('|',state,final_event_sequence::text,close_reason) FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p;",
            ("u", context.User), ("p", Guid.Parse(context.C2.PlacementId))));

        RecoveryContext transfer = await CreateAsync("prepared-transfer-user", 400, RecoveryKind.TransferPrepared, 0);
        LifecycleRecoveryLifecycleResponse required = await _advance.InspectAsync(Request<LifecycleRecoveryInspectRequest>(transfer), default);
        Assert.Equal("RecoveryRequired", required.Outcome);
        Assert.Equal("InvalidTransition", (await _advance.PreparedCancelAsync(Request<LifecycleRecoveryPreparedCancelRequest>(transfer), default)).Outcome);
        Assert.Equal("Prepared", await TextAsync("SELECT state FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p;",
            ("u", transfer.User), ("p", Guid.Parse(transfer.C2.PlacementId))));

        RecoveryContext impossibleRecorded = await CreateAsync("recorded-mismatch-user", 450, RecoveryKind.Close, 2);
        ZoneLifecycleAuthorityRecord recordedRecord = new(3, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.LifecycleRecorded,
            impossibleRecorded.Record.PermitPhase, impossibleRecorded.Record.OperationIntent, impossibleRecorded.Record.RecoveryAction,
            impossibleRecorded.C2, impossibleRecorded.Record.OriginalLease, impossibleRecorded.Record.Outbox,
            impossibleRecorded.Record.Correlations);
        LifecycleRecoveryResponse checkpoint = await _claims.CheckpointAsync(new()
        {
            ExpectedClaim = impossibleRecorded.Claim, OldAuthorityRecord = Encode(impossibleRecorded.Record),
            NewAuthorityRecord = Encode(recordedRecord), CurrentRecoveryAuthority = impossibleRecorded.Owner,
        }, default);
        Assert.Equal("Ok", checkpoint.Outcome);
        RecoveryContext checkpointed = impossibleRecorded with { Record = recordedRecord, Claim = checkpoint.Claim! };
        LifecycleRecoveryLifecycleResponse mismatch = await _advance.InspectAsync(Request<LifecycleRecoveryInspectRequest>(checkpointed), default);
        Assert.Equal("RecoveryConflict", mismatch.Outcome);
        Assert.Equal("MissingCloseResult", mismatch.Classification);
        Assert.Equal("Active", await TextAsync("SELECT state FROM trade_proof.player_zone_placement WHERE user_id=@u AND placement_id=@p;",
            ("u", checkpointed.User), ("p", Guid.Parse(checkpointed.C2.PlacementId))));
    }

    [Fact]
    public async Task AdvanceSwitchRecordsAtomicReceiptAndKeepsHistoricalProofAfterDestinationCloses()
    {
        RecoveryContext context = await CreateAsync("switch-user", 500, RecoveryKind.Switch, 7);
        LifecycleRecoveryLifecycleResponse pending = await _advance.InspectAsync(Request<LifecycleRecoveryInspectRequest>(context), default);
        Assert.Equal("PendingSwitch", pending.Classification);
        Assert.Equal("Prepared", pending.DestinationState);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal("ConsumerSuperseded", (await _placements.SwitchAsync(context.SwitchRequest!, default)).Outcome);

        long version = context.Claim.ClaimVersion;
        LifecycleRecoveryLifecycleResponse recorded = await _advance.AdvanceSwitchAsync(Request<LifecycleRecoveryAdvanceSwitchRequest>(context), default);
        Assert.Equal("Ok", recorded.Outcome);
        Assert.Equal("RecordedSwitchHistorical", recorded.Classification);
        Assert.Equal(ZonePlacementSwitchCanonical.ComputeSha256(context.SwitchRequest!), recorded.SwitchInputSha256);
        Assert.Equal("Closed|Active|1", await TextAsync("""
            SELECT concat_ws('|',source.state,destination.state,
              (SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id=@u)::text)
            FROM trade_proof.player_zone_placement source,trade_proof.player_zone_placement destination
            WHERE source.user_id=@u AND source.placement_id=@source AND destination.user_id=@u AND destination.placement_id=@destination;
            """, ("u", context.User), ("source", Guid.Parse(context.C2.PlacementId)),
            ("destination", Guid.Parse(context.SwitchRequest!.Destination.PlacementId))));
        Assert.Equal(version, await NumberAsync("SELECT claim_version FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal("RecordedSwitchHistorical", (await _advance.AdvanceSwitchAsync(Request<LifecycleRecoveryAdvanceSwitchRequest>(context), default)).Classification);

        await SqlAsync("UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0,close_reason='Sealed' WHERE user_id=@u AND placement_id=@p;",
            ("u", context.User), ("p", Guid.Parse(context.SwitchRequest.Destination.PlacementId)));
        LifecycleRecoveryLifecycleResponse historical = await _advance.InspectAsync(Request<LifecycleRecoveryInspectRequest>(context), default);
        Assert.Equal("Ok", historical.Outcome);
        Assert.Equal("RecordedSwitchHistorical", historical.Classification);

        await SqlAsync("UPDATE trade_proof.player_zone_switch_result SET input_hash=repeat('0',64) WHERE user_id=@u;", ("u", context.User));
        LifecycleRecoveryLifecycleResponse conflict = await _advance.InspectAsync(Request<LifecycleRecoveryInspectRequest>(context), default);
        Assert.Equal("RecoveryConflict", conflict.Outcome);
        Assert.Equal("ConflictingSwitchReceipt", conflict.Classification);
    }

    [Fact]
    public async Task AdvanceSwitchNeverSynthesizesMissingReceiptFromPostHocPlacementStates()
    {
        RecoveryContext context = await CreateAsync("switch-conflict-user", 600, RecoveryKind.Switch, 3);
        await SqlAsync("""
            CREATE FUNCTION trade_proof.test_reject_recovery_receipt() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $$
            BEGIN RAISE EXCEPTION 'test receipt rejection'; END $$;
            CREATE TRIGGER test_reject_recovery_receipt BEFORE INSERT ON trade_proof.player_zone_switch_result
            FOR EACH ROW EXECUTE FUNCTION trade_proof.test_reject_recovery_receipt();
            """);
        Assert.Equal("Unavailable", (await _advance.AdvanceSwitchAsync(Request<LifecycleRecoveryAdvanceSwitchRequest>(context), default)).Outcome);
        Assert.Equal("Active|Prepared|0", await TextAsync("""
            SELECT concat_ws('|',source.state,destination.state,
              (SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id=@u)::text)
            FROM trade_proof.player_zone_placement source,trade_proof.player_zone_placement destination
            WHERE source.user_id=@u AND source.placement_id=@source AND destination.user_id=@u AND destination.placement_id=@destination;
            """, ("u", context.User), ("source", Guid.Parse(context.C2.PlacementId)),
            ("destination", Guid.Parse(context.SwitchRequest!.Destination.PlacementId))));
        await SqlAsync("DROP TRIGGER test_reject_recovery_receipt ON trade_proof.player_zone_switch_result; DROP FUNCTION trade_proof.test_reject_recovery_receipt();");
        await SqlAsync("""
            UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=3,close_reason='Sealed'
              WHERE user_id=@u AND placement_id=@source;
            UPDATE trade_proof.player_zone_placement SET state='Active'
              WHERE user_id=@u AND placement_id=@destination;
            """, ("u", context.User), ("source", Guid.Parse(context.C2.PlacementId)),
            ("destination", Guid.Parse(context.SwitchRequest!.Destination.PlacementId)));
        LifecycleRecoveryLifecycleResponse result = await _advance.AdvanceSwitchAsync(Request<LifecycleRecoveryAdvanceSwitchRequest>(context), default);
        Assert.Equal("RecoveryConflict", result.Outcome);
        Assert.Equal("MissingSwitchReceipt", result.Classification);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id=@u;", ("u", context.User)));
    }

    private async Task<RecoveryContext> CreateAsync(string user, int offset, RecoveryKind kind, long final)
    {
        string auth = Id(offset + 1), originalClaim = Id(offset + 2), currentClaim = Id(offset + 3);
        NormalSessionRequest originalRegistration = Registration(user, auth, originalClaim, "gateway-original", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(originalRegistration, default);
        Assert.Equal("Ok", original.Outcome);
        string preparedTransfer = kind == RecoveryKind.TransferPrepared ? Id(offset + 10) : string.Empty;
        ZoneLifecycleFullC2 sourceC2 = C2(user, original, originalRegistration, offset,
            kind == RecoveryKind.TransferPrepared ? "Transfer" : "Initial", preparedTransfer);
        ZonePlacementRequest sourceRequest = Placement(sourceC2);
        Assert.Equal("Ok", (await _placements.PrepareAsync(sourceRequest, default)).Outcome);
        ZonePlacementSwitchRequest? switchRequest = null;
        ZoneLifecycleSignedHandoff? handoff = null;
        if (kind is RecoveryKind.Close or RecoveryKind.Switch)
            Assert.Equal("Ok", (await _placements.ActivateAsync(sourceRequest, default)).Outcome);
        if (kind == RecoveryKind.Switch)
        {
            string transfer = Id(offset + 10);
            ZoneLifecycleFullC2 destinationC2 = C2(user, original, originalRegistration, offset + 20, "Transfer", transfer);
            Assert.Equal("Ok", (await _placements.PrepareAsync(Placement(destinationC2), default)).Outcome);
            string handoffId = Id(offset + 11);
            ZoneTransferSkillHandoffPayload payload = new(handoffId, transfer, Admission(sourceC2), Admission(destinationC2), []);
            handoff = new ZoneLifecycleSignedHandoff(payload.CanonicalBytes(), new string('b', 64));
            switchRequest = new()
            {
                Source = Placement(sourceC2), Destination = Placement(destinationC2), SourceFinalSequence = final,
                TransferId = transfer, HandoffId = handoffId, HandoffPayloadHash = handoff.PayloadHash,
            };
        }

        NormalSessionRequest currentRegistration = Registration(user, auth, currentClaim, "gateway-recovery", 2);
        NormalSessionResponse current = await _normal.RegisterSessionAsync(currentRegistration, default);
        bool usesOriginalConsumer = kind is RecoveryKind.CancelPrepared or RecoveryKind.Switch or RecoveryKind.TransferPrepared;
        if (usesOriginalConsumer)
        {
            Assert.Equal("PlacementDrainRequired", current.Outcome);
            Assert.Equal(original.ConsumerEpoch, await NumberAsync(
                "SELECT consumer_epoch FROM trade_proof.player_progress_consumer WHERE user_id=@u;", ("u", user)));
            Assert.Equal(originalClaim, await TextAsync(
                "SELECT consumer_claim_id::text FROM trade_proof.player_progress_consumer WHERE user_id=@u;", ("u", user)));
        }
        else
        {
            Assert.Equal("Ok", current.Outcome);
            Assert.Equal(original.ConsumerEpoch + 1, current.ConsumerEpoch);
        }
        string recovery = Id(offset + 4), retirement = kind is RecoveryKind.Close or RecoveryKind.Switch ? Id(offset + 5) : string.Empty;
        ZoneLifecycleAuthorityRecord record = kind switch
        {
            RecoveryKind.Close => LifecycleRecord(sourceC2, recovery, retirement, final, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose),
            RecoveryKind.CancelPrepared => CancelRecord(sourceC2, recovery),
            RecoveryKind.Switch => SwitchRecord(sourceC2, recovery, retirement, switchRequest!, handoff!),
            RecoveryKind.TransferPrepared => TransferPreparedRecord(sourceC2, recovery),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        LifecycleRecoveryCurrentAuthority owner = Owner();
        LifecycleRecoveryResponse created = await _claims.CreateAsync(new()
        {
            UserId = user, OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(sourceC2), AuthorityRecord = Encode(record),
            CurrentOrdinaryConsumerExpected = new()
            {
                SessionEpoch = usesOriginalConsumer ? original.SessionEpoch : current.SessionEpoch,
                AuthSessionId = auth,
                ConsumerEpoch = usesOriginalConsumer ? original.ConsumerEpoch : current.ConsumerEpoch,
                ConsumerClaimId = usesOriginalConsumer ? originalClaim : currentClaim,
                GatewayInstanceId = usesOriginalConsumer ? "gateway-original" : "gateway-recovery",
                RoutingOwnerFencingToken = usesOriginalConsumer ? 1 : 2,
            },
            CurrentRecoveryAuthority = owner,
        }, default);
        Assert.Equal("Ok", created.Outcome);
        return new RecoveryContext(user, sourceC2, sourceRequest, record, created.Claim!, owner, recovery, switchRequest);
    }

    private static ZoneLifecycleAuthorityRecord LifecycleRecord(ZoneLifecycleFullC2 c2, string recovery, string retirement,
        long final, ZoneLifecycleOperationIntent intent, ZoneLifecycleRecoveryAction action)
    {
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        return new ZoneLifecycleAuthorityRecord(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.LifecycleIntent,
            ZoneLifecyclePermitPhase.None, intent, action, c2, new(identity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(identity, ZoneLifecycleOutboxSealState.Sealed, final, final, final), new(recovery, retirement));
    }

    private static ZoneLifecycleAuthorityRecord CancelRecord(ZoneLifecycleFullC2 c2, string recovery)
    {
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        return new ZoneLifecycleAuthorityRecord(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.LifecycleIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared,
            c2, new(identity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1), new(recovery));
    }

    private static ZoneLifecycleAuthorityRecord SwitchRecord(ZoneLifecycleFullC2 c2, string recovery, string retirement,
        ZonePlacementSwitchRequest request, ZoneLifecycleSignedHandoff handoff)
    {
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        return new ZoneLifecycleAuthorityRecord(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.LifecycleIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Switch, ZoneLifecycleRecoveryAction.None,
            c2, new(identity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(identity, ZoneLifecycleOutboxSealState.Sealed, request.SourceFinalSequence, request.SourceFinalSequence, request.SourceFinalSequence),
            new(recovery, retirement, request.TransferId, request.HandoffId, request.HandoffPayloadHash), null!, null!, handoff);
    }

    private static ZoneLifecycleAuthorityRecord TransferPreparedRecord(ZoneLifecycleFullC2 c2, string recovery)
    {
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleFullC2 source = new(c2.ProtocolVersion, c2.SessionId, c2.UserId, c2.AuthSessionId, c2.SessionEpoch,
            c2.ConsumerEpoch, c2.ConsumerClaimId, c2.GatewayInstanceId, c2.RoutingOwnerFencingToken, Id(997),
            Id(996), " Recovery Advance Source ", c2.ZoneGeneration, Id(995), "Initial", string.Empty);
        ZoneTransferSkillHandoffPayload payload = new(Id(998), c2.TransferId, Admission(source), Admission(c2), []);
        ZoneLifecycleSignedHandoff handoff = new(payload.CanonicalBytes(), new string('c', 64));
        return new ZoneLifecycleAuthorityRecord(2, ZoneLifecycleAuthorityRole.TransferPrepared, ZoneLifecycleAuthorityPhase.ReadyAuthorized,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.None, c2,
            new(identity, ZoneLifecycleLeaseMode.Recovery, 9), new(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1),
            new(recovery, string.Empty, c2.TransferId, Id(998), handoff.PayloadHash), null!, null!, handoff);
    }

    private static ZoneLifecycleAuthorityRecord ActiveRecord(ZoneLifecycleFullC2 c2)
    {
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        return new ZoneLifecycleAuthorityRecord(1, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.None, c2,
            new(identity, ZoneLifecycleLeaseMode.Recovery, 9), new(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new());
    }

    private static T Request<T>(RecoveryContext context) where T : LifecycleRecoveryLifecycleRequest, new() => new()
    {
        ExpectedClaim = Clone(context.Claim), CurrentAuthorityRecord = Encode(context.Record),
        CurrentRecoveryAuthority = Clone(context.Owner),
    };

    private static NormalSessionRequest Registration(string user, string auth, string claim, string gateway, long token) => new()
    { ProtocolVersion = 2, UserId = user, AuthSessionId = auth, ConsumerClaimId = claim, GatewayInstanceId = gateway, RoutingOwnerFencingToken = token };

    private static ZoneLifecycleFullC2 C2(string user, NormalSessionResponse session, NormalSessionRequest registration,
        int offset, string purpose, string transfer) => new(2, "auth-v3:" + registration.AuthSessionId, user, registration.AuthSessionId,
        session.SessionEpoch, session.ConsumerEpoch, registration.ConsumerClaimId, registration.GatewayInstanceId,
        registration.RoutingOwnerFencingToken, Id(offset + 6), Id(offset + 7), " Recovery Advance Zone ", 1,
        Id(offset + 8), purpose, transfer);

    private static ZonePlacementRequest Placement(ZoneLifecycleFullC2 c2) => new()
    {
        ProtocolVersion = c2.ProtocolVersion, UserId = c2.UserId, SessionEpoch = c2.SessionEpoch, AuthSessionId = c2.AuthSessionId,
        ConsumerEpoch = c2.ConsumerEpoch, ConsumerClaimId = c2.ConsumerClaimId, GatewayInstanceId = c2.GatewayInstanceId,
        RoutingOwnerFencingToken = c2.RoutingOwnerFencingToken, PlacementId = c2.PlacementId, ZoneId = c2.ZoneId, ZoneName = c2.ZoneName,
    };

    private static ZoneTransferAdmissionTuple Admission(ZoneLifecycleFullC2 c2) => new(c2.ProtocolVersion, c2.SessionId, c2.UserId,
        c2.AuthSessionId, c2.SessionEpoch, c2.ConsumerEpoch, c2.ConsumerClaimId, c2.GatewayInstanceId,
        c2.RoutingOwnerFencingToken, c2.PlacementId, c2.ZoneId, c2.ZoneName, c2.ZoneGeneration,
        c2.AdmissionAttemptId, c2.AdmissionPurpose, c2.TransferId);

    private static LifecycleRecoveryCurrentAuthority Owner() => new()
    { GatewayInstanceId = "gateway-recovery", RoutingOwnerFencingToken = 2, ZoneRegistrationValidated = true, RecoveryLeaseValidated = true, RedisOwnershipValidated = true };

    private static byte[] Encode(ZoneLifecycleAuthorityRecord record) => ZoneLifecycleAuthorityCodec.Encode(record);
    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private static string Id(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");

    private async Task SqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> NumberAsync(string sql, params (string Name, object Value)[] parameters) =>
        Assert.IsType<long>(await ScalarAsync(sql, parameters));

    private async Task<string> TextAsync(string sql, params (string Name, object Value)[] parameters) =>
        Assert.IsType<string>(await ScalarAsync(sql, parameters));

    private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync();
    }

    private enum RecoveryKind { Close, CancelPrepared, Switch, TransferPrepared }
    private sealed record RecoveryContext(string User, ZoneLifecycleFullC2 C2, ZonePlacementRequest SourceRequest,
        ZoneLifecycleAuthorityRecord Record, LifecycleRecoveryClaimLease Claim, LifecycleRecoveryCurrentAuthority Owner,
        string RecoveryId, ZonePlacementSwitchRequest? SwitchRequest);
}
