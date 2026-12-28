using System.Security.Cryptography;
using System.Text.Json;
using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class LifecycleRecoveryClaimPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private const string User = "recovery-user";
    private const string Auth = "00000000-0000-0000-0000-000000000701";
    private const string OriginalClaim = "00000000-0000-0000-0000-000000000702";
    private const string CurrentClaim = "00000000-0000-0000-0000-000000000703";
    private const string Placement = "00000000-0000-0000-0000-000000000704";
    private const string Zone = "00000000-0000-0000-0000-000000000705";
    private const string Admission = "00000000-0000-0000-0000-000000000706";
    private const string Recovery = "00000000-0000-0000-0000-000000000707";
    private const string Receipt = "00000000-0000-0000-0000-000000000708";

    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private NormalProgressService _normal = null!;
    private ZonePlacementService _placements = null!;
    private LifecycleRecoveryClaimService _claims = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        UserCommandDispatcher dispatcher = new();
        _normal = new NormalProgressService(_database, dispatcher, CanonicalCutoverFixture.EmptyCatalog());
        _placements = new ZonePlacementService(_database, dispatcher);
        _claims = new LifecycleRecoveryClaimService(_database, dispatcher, "test-only-recovery-authority-secret");
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task ClaimLifecycleFencesOrdinaryAuthorityAndCompletesWithImmutableReceipt()
    {
        NormalSessionRequest originalRegistration = Registration(Auth, OriginalClaim, "gateway-a", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(originalRegistration, default);
        Assert.Equal("Ok", original.Outcome);
        ZonePlacementRequest placement = PlacementRequest(original, originalRegistration);
        Assert.Equal("Ok", (await _placements.PrepareAsync(placement, default)).Outcome);

        NormalSessionRequest currentRegistration = Registration(Auth, CurrentClaim, "gateway-b", 2);
        NormalSessionResponse current = await _normal.RegisterSessionAsync(currentRegistration, default);
        Assert.Equal("PlacementDrainRequired", current.Outcome);
        Assert.Equal(original.ConsumerEpoch, await NumberAsync(
            "SELECT consumer_epoch FROM trade_proof.player_progress_consumer WHERE user_id=@u;", ("u", User)));
        Assert.Equal(OriginalClaim, await ScalarAsync(
            "SELECT consumer_claim_id::text FROM trade_proof.player_progress_consumer WHERE user_id=@u;", ("u", User)));

        ZoneLifecycleFullC2 c2 = C2(original);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new(identity, ZoneLifecycleLeaseMode.Recovery, 9);
        ZoneLifecycleOutboxSnapshot outbox = new(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1);
        ZoneLifecycleCorrelations correlations = new(Recovery);
        ZoneLifecycleAuthorityRecord intent = Record(2, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, outbox, correlations);
        LifecycleRecoveryCreateClaimRequest create = new()
        {
            UserId = User,
            OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c2),
            AuthorityRecord = Encode(intent),
            CurrentOrdinaryConsumerExpected = Consumer(original, originalRegistration),
            CurrentRecoveryAuthority = Owner("gateway-b", 2),
        };

        LifecycleRecoveryCreateClaimRequest wrongTuple = Clone(create);
        wrongTuple.CurrentOrdinaryConsumerExpected.ConsumerClaimId = Guid.NewGuid().ToString("D");
        Assert.Equal("ConsumerSuperseded", (await _claims.CreateAsync(wrongTuple, default)).Outcome);
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));
        Assert.Equal(0L, await CountAsync("player_lifecycle_recovery_claim"));
        LifecycleRecoveryCreateClaimRequest zeroOwner = Clone(create);
        zeroOwner.CurrentRecoveryAuthority.RoutingOwnerFencingToken = 0;
        Assert.Equal("InvalidInput", (await _claims.CreateAsync(zeroOwner, default)).Outcome);
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));
        LifecycleRecoveryCreateClaimRequest equalTokenOtherGateway = Clone(create);
        equalTokenOtherGateway.CurrentRecoveryAuthority = Owner("gateway-c", 1);
        Assert.Equal("ConsumerSuperseded", (await _claims.CreateAsync(equalTokenOtherGateway, default)).Outcome);
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));

        LifecycleRecoveryResponse created = await _claims.CreateAsync(create, default);
        Assert.Equal("Ok", created.Outcome);
        LifecycleRecoveryClaimLease claim = created.Claim!;
        Assert.Equal(LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(c2), claim.OriginalAuthoritySha256);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(create.AuthorityRecord)).ToLowerInvariant(), claim.OriginalAuthoritySha256);
        LifecycleRecoveryResponse createReplay = await _claims.CreateAsync(create, default);
        Assert.Equal(claim.Authority, createReplay.Claim!.Authority);
        LifecycleRecoveryCreateClaimRequest createConflict = Clone(create);
        createConflict.AuthorityRecord = Encode(Record(2, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2, lease, outbox,
            new ZoneLifecycleCorrelations("00000000-0000-0000-0000-000000000711")));
        Assert.Equal("RecoveryConflict", (await _claims.CreateAsync(createConflict, default)).Outcome);
        LifecycleRecoveryCreateClaimRequest nonDeterministicKey = Clone(create);
        nonDeterministicKey.OriginalAuthorityKey = "memory-only-random-key";
        Assert.Equal("InvalidInput", (await _claims.CreateAsync(nonDeterministicKey, default)).Outcome);
        Assert.Equal(0L, await CountAsync("player_progress_consumer"));
        Assert.Equal(1L, await CountAsync("player_lifecycle_recovery_claim"));

        Assert.Equal("RecoveryRequired", (await _normal.RegisterSessionAsync(currentRegistration, default)).Outcome);
        Assert.Equal("RecoveryRequired", (await _normal.RegisterSessionAsync(
            Registration("00000000-0000-0000-0000-000000000709", "00000000-0000-0000-0000-000000000710", "gateway-new", 3), default)).Outcome);
        NormalProgressResponse ordinary = await _normal.ExecuteAsync(new()
        {
            ProtocolVersion = 2, UserId = User, SessionEpoch = original.SessionEpoch, AuthSessionId = Auth,
            ConsumerEpoch = original.ConsumerEpoch, ConsumerClaimId = OriginalClaim, GatewayInstanceId = "gateway-a",
            RoutingOwnerFencingToken = 1,
            Command = new NormalProgressCommand { Operation = "UseItem", CommandEpoch = original.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0 },
        }, default);
        Assert.Equal("ConsumerSuperseded", ordinary.Outcome);
        GuildProgressService guild = new(_database, new UserCommandDispatcher());
        GuildResponse guildResult = await guild.ExecuteAsync(new()
        {
            ProtocolVersion = 2, UserId = User, SessionEpoch = original.SessionEpoch, AuthSessionId = Auth,
            ConsumerEpoch = original.ConsumerEpoch, ConsumerClaimId = OriginalClaim, GatewayInstanceId = "gateway-a",
            RoutingOwnerFencingToken = 1, OperationId = Guid.NewGuid().ToString("D"), Operation = "Create", Name = "Recovery Guild",
        }, default);
        Assert.Equal("ConsumerSuperseded", guildResult.Outcome);
        ZonePlacementRequest fencedPlacement = PlacementRequest(original, originalRegistration);
        fencedPlacement.PlacementId = Guid.NewGuid().ToString("D");
        Assert.Equal("ConsumerSuperseded", (await _placements.PrepareAsync(fencedPlacement, default)).Outcome);

        ZoneLifecycleAuthorityRecord recorded = Record(3, ZoneLifecycleAuthorityPhase.LifecycleRecorded, c2, lease, outbox, correlations);
        LifecycleRecoveryCheckpointRequest checkpoint = Checkpoint(claim, intent, recorded, Owner(claim.GatewayInstanceId, claim.RoutingOwnerFencingToken));
        LifecycleRecoveryResponse checkpointed = await _claims.CheckpointAsync(checkpoint, default);
        Assert.Equal("Ok", checkpointed.Outcome);
        Assert.Equal(checkpointed.Claim!.Authority, (await _claims.CheckpointAsync(checkpoint, default)).Claim!.Authority);
        LifecycleRecoveryCheckpointRequest staleCheckpoint = Checkpoint(claim, intent,
            Record(3, ZoneLifecycleAuthorityPhase.LifecycleRecorded, c2, lease, outbox, new ZoneLifecycleCorrelations("00000000-0000-0000-0000-000000000711")),
            Owner(claim.GatewayInstanceId, claim.RoutingOwnerFencingToken));
        Assert.Equal("InvalidTransition", (await _claims.CheckpointAsync(staleCheckpoint, default)).Outcome);

        await SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET recovery_epoch=9223372036854775807 WHERE user_id=@u;", ("u", User));
        Assert.Equal("LimitExceeded", (await _claims.TakeoverAsync(Takeover(checkpointed.Claim!, recorded, Owner("gateway-overflow", 3)), default)).Outcome);
        Assert.Equal(checkpointed.Claim!.ClaimVersion, await NumberAsync("SELECT claim_version FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id='recovery-user';"));
        Assert.Equal("gateway-b", await ScalarAsync("SELECT gateway_instance_id FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", User)));
        await SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET recovery_epoch=@re WHERE user_id=@u;", ("re", checkpointed.Claim.RecoveryEpoch), ("u", User));
        await SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET claim_version=9223372036854775807 WHERE user_id=@u;", ("u", User));
        Assert.Equal("LimitExceeded", (await _claims.TakeoverAsync(Takeover(checkpointed.Claim, recorded, Owner("gateway-overflow", 3)), default)).Outcome);
        Assert.Equal("gateway-b", await ScalarAsync("SELECT gateway_instance_id FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", User)));
        await SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_claim SET claim_version=@version WHERE user_id=@u;", ("version", checkpointed.Claim.ClaimVersion), ("u", User));

        ZoneLifecycleAuthorityRecord accepted = Record(4, ZoneLifecycleAuthorityPhase.RetirementAccepted, c2, lease, outbox, correlations);
        LifecycleRecoveryClaimService coldService = new(_database, new UserCommandDispatcher(), "test-only-recovery-authority-secret");
        LifecycleRecoveryTakeoverRequest coldTakeover = Takeover(checkpointed.Claim, recorded, accepted, Owner("gateway-c", 3));
        LifecycleRecoveryResponse coldTaken = await coldService.TakeoverAsync(coldTakeover, default);
        Assert.Equal("Ok", coldTaken.Outcome);
        Assert.Equal(coldTaken.Claim!.Authority, (await coldService.TakeoverAsync(coldTakeover, default)).Claim!.Authority);
        Assert.Equal("StaleClaim", (await _claims.CheckpointAsync(
            Checkpoint(checkpointed.Claim, recorded, accepted, Owner(checkpointed.Claim.GatewayInstanceId, checkpointed.Claim.RoutingOwnerFencingToken)), default)).Outcome);
        claim = coldTaken.Claim;

        LifecycleRecoveryTakeoverRequest take4 = Takeover(claim, accepted, Owner("gateway-d", 4));
        LifecycleRecoveryTakeoverRequest take5 = Takeover(claim, accepted, Owner("gateway-e", 5));
        LifecycleRecoveryResponse[] raced = await Task.WhenAll(coldService.TakeoverAsync(take4, default), coldService.TakeoverAsync(take5, default));
        Assert.Contains(raced, static response => response.Outcome == "Ok" && response.Claim?.RoutingOwnerFencingToken == 5);
        Assert.All(raced, static response => Assert.Contains(response.Outcome, new[] { "Ok", "OwnerNotNewer" }));
        claim = raced.Single(static response => response.Claim?.RoutingOwnerFencingToken == 5).Claim!;
        ZoneLifecycleRetirementReceipt receipt = new(Recovery, "CancelPrepared", 0, Receipt);
        ZoneLifecycleAuthorityRecord receiptReady = Record(5, ZoneLifecycleAuthorityPhase.ReceiptReady, c2, lease, outbox, correlations, receipt);
        claim = (await _claims.CheckpointAsync(Checkpoint(claim, accepted, receiptReady, Owner(claim.GatewayInstanceId, claim.RoutingOwnerFencingToken)), default)).Claim!;
        ZoneLifecycleAuthorityRecord confirmed = Record(6, ZoneLifecycleAuthorityPhase.Confirmed, c2, lease, outbox, correlations, receipt);
        claim = (await _claims.CheckpointAsync(Checkpoint(claim, receiptReady, confirmed, Owner(claim.GatewayInstanceId, claim.RoutingOwnerFencingToken)), default)).Claim!;

        Assert.Equal("TerminalOnly", (await _claims.TakeoverAsync(Takeover(claim, confirmed, Owner("gateway-terminal", claim.RoutingOwnerFencingToken + 1)), default)).Outcome);
        LifecycleRecoveryTerminalTakeoverRequest terminal = new()
        {
            UserId = claim.UserId, RecoveryId = claim.RecoveryId, OriginalAuthorityKey = claim.OriginalAuthorityKey,
            ConfirmedAuthorityRecord = Encode(confirmed),
            NewRecoveryAuthority = Owner("gateway-terminal", claim.RoutingOwnerFencingToken + 1),
        };
        LifecycleRecoveryClaimService terminalColdService = new(_database, new UserCommandDispatcher(), "test-only-recovery-authority-secret");
        LifecycleRecoveryResponse terminalTaken = await terminalColdService.TerminalCleanupTakeoverAsync(terminal, default);
        Assert.Equal("Ok", terminalTaken.Outcome);
        Assert.Equal(terminalTaken.Claim!.Authority, (await terminalColdService.TerminalCleanupTakeoverAsync(terminal, default)).Claim!.Authority);
        claim = terminalTaken.Claim!;

        LifecycleRecoveryCompleteRequest complete = new()
        {
            ExpectedClaim = claim, ConfirmedAuthorityRecord = Encode(confirmed),
            CurrentRecoveryAuthority = Owner(claim.GatewayInstanceId, claim.RoutingOwnerFencingToken),
            NoUnresolvedZoneObligationValidated = true,
        };
        LifecycleRecoveryCompleteRequest unresolved = Clone(complete);
        unresolved.NoUnresolvedZoneObligationValidated = false;
        Assert.Equal("InvalidInput", (await _claims.CompleteAsync(unresolved, default)).Outcome);
        Assert.Equal("PlacementStillOpen", (await _claims.CompleteAsync(complete, default)).Outcome);
        Assert.Equal(1L, await CountAsync("player_lifecycle_recovery_claim"));
        await SqlAsync("UPDATE trade_proof.player_zone_placement SET state='Closed',final_event_sequence=0 WHERE user_id=@u;", ("u", User));
        LifecycleRecoveryResponse completed = await _claims.CompleteAsync(complete, default);
        Assert.Equal("Completed", completed.Outcome);
        Assert.NotEqual(claim.OriginalAuthoritySha256, claim.SidecarSha256);
        Assert.Equal(claim.OriginalAuthoritySha256, completed.Completion!.OriginalAuthoritySha256);
        Assert.Equal(claim.SidecarSha256, completed.Completion.ConfirmedSha256);
        Assert.Equal("RecoveryNotFound", (await _claims.CompleteAsync(complete, default)).Outcome);
        byte[] confirmedBytes = Encode(confirmed);
        Assert.True(ZoneLifecycleAuthorityCodec.TryDecode(confirmedBytes, out ZoneLifecycleAuthorityRecord recoveredConfirmed));
        LifecycleRecoveryCompletionQueryRequest query = new()
        {
            UserId = recoveredConfirmed.OriginalC2.UserId,
            RecoveryId = recoveredConfirmed.Correlations.RecoveryId,
            OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(recoveredConfirmed.OriginalC2),
            OriginalAuthoritySha256 = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(recoveredConfirmed.OriginalC2),
            ConfirmedGeneration = recoveredConfirmed.Generation,
            ConfirmedSha256 = Convert.ToHexString(SHA256.HashData(confirmedBytes)).ToLowerInvariant(),
        };
        Assert.Equal(claim.OriginalAuthorityKey, query.OriginalAuthorityKey);
        Assert.Equal(claim.OriginalAuthoritySha256, query.OriginalAuthoritySha256);
        Assert.Equal(claim.SidecarSha256, query.ConfirmedSha256);
        Assert.Equal("Completed", (await _claims.ReadCompletionAsync(query, default)).Outcome);
        LifecycleRecoveryCompletionQueryRequest conflictingQuery = Clone(query);
        conflictingQuery.ConfirmedSha256 = new string('0', 64);
        Assert.Equal("CompletionConflict", (await _claims.ReadCompletionAsync(conflictingQuery, default)).Outcome);
        Assert.Equal(0L, await CountAsync("player_lifecycle_recovery_claim"));
        Assert.Equal(1L, await CountAsync("player_lifecycle_recovery_completion"));

        NormalSessionRequest resumedRegistration = Registration(Auth, Guid.NewGuid().ToString("D"), "gateway-resumed", claim.RoutingOwnerFencingToken + 1);
        NormalSessionResponse resumed = await _normal.RegisterSessionAsync(resumedRegistration, default);
        Assert.Equal("Ok", resumed.Outcome);
        Assert.Equal(original.ConsumerEpoch + 1, resumed.ConsumerEpoch);
    }

    [Fact]
    public async Task CurrentConsumerLookupIsReadOnlyAndCreateKeepsItsExactConsumerCompareAndSwap()
    {
        NormalSessionRequest originalRegistration = Registration(Auth, OriginalClaim, "gateway-a", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(originalRegistration, default);
        Assert.Equal("Ok", original.Outcome);
        ZonePlacementRequest placement = PlacementRequest(original, originalRegistration);
        Assert.Equal("Ok", (await _placements.PrepareAsync(placement, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(placement, default)).Outcome);

        ZoneLifecycleFullC2 c2 = C2(original);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleAuthorityRecord active = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain,
            c2, new(identity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new(Recovery));
        LifecycleRecoveryCurrentConsumerLookupRequest lookup = Lookup(active, Owner("gateway-a", 1));

        LifecycleRecoveryCurrentConsumerLookupResponse originalResult = await _claims.LookupCurrentConsumerAsync(lookup, default);
        Assert.Equal("Ok", originalResult.Outcome);
        Assert.Equal(OriginalClaim, originalResult.CurrentOrdinaryConsumer!.ConsumerClaimId);
        Assert.Equal(0L, await CountAsync("player_lifecycle_recovery_claim"));
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));

        await SqlAsync("UPDATE trade_proof.player_progress_consumer SET consumer_claim_id=@claim WHERE user_id=@u;",
            ("claim", Guid.Parse(TestId(720))), ("u", User));
        Assert.Equal("ConsumerSuperseded", (await _claims.LookupCurrentConsumerAsync(
            Lookup(active, Owner("gateway-b", 2)), default)).Outcome);
        await SqlAsync("UPDATE trade_proof.player_progress_consumer SET consumer_claim_id=@claim WHERE user_id=@u;",
            ("claim", Guid.Parse(OriginalClaim)), ("u", User));

        NormalSessionRequest currentRegistration = Registration(Auth, CurrentClaim, "gateway-b", 2);
        NormalSessionResponse current = await _normal.RegisterSessionAsync(currentRegistration, default);
        Assert.Equal("Ok", current.Outcome);
        Assert.Equal(original.ConsumerEpoch + 1, current.ConsumerEpoch);
        lookup = Lookup(active, Owner("gateway-b", 2));
        LifecycleRecoveryCurrentConsumerLookupResponse located = await _claims.LookupCurrentConsumerAsync(lookup, default);
        Assert.Equal("Ok", located.Outcome);
        Assert.Equal(current.ConsumerEpoch, located.CurrentOrdinaryConsumer!.ConsumerEpoch);
        Assert.Equal(CurrentClaim, located.CurrentOrdinaryConsumer.ConsumerClaimId);
        Assert.Equal("gateway-b", located.CurrentOrdinaryConsumer.GatewayInstanceId);
        Assert.Equal(active.Generation, located.SidecarGeneration);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encode(active))).ToLowerInvariant(), located.SidecarSha256);
        Assert.Equal("ConsumerSuperseded", (await _claims.LookupCurrentConsumerAsync(
            Lookup(active, Owner("gateway-other", 2)), default)).Outcome);
        Assert.Equal("ConsumerSuperseded", (await _claims.LookupCurrentConsumerAsync(
            Lookup(active, Owner("gateway-other", 1)), default)).Outcome);

        ZoneLifecycleFullC2 foreign = new(c2.ProtocolVersion, c2.SessionId, c2.UserId, c2.AuthSessionId, c2.SessionEpoch,
            c2.ConsumerEpoch, c2.ConsumerClaimId, c2.GatewayInstanceId, c2.RoutingOwnerFencingToken, c2.PlacementId,
            c2.ZoneId, "foreign-zone-name", c2.ZoneGeneration, c2.AdmissionAttemptId, c2.AdmissionPurpose, c2.TransferId);
        ZoneLifecyclePlacementIdentity foreignIdentity = foreign.PlacementIdentity();
        ZoneLifecycleAuthorityRecord foreignRecord = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain,
            foreign, new(foreignIdentity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(foreignIdentity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new(Recovery));
        Assert.Equal("LineageMismatch", (await _claims.LookupCurrentConsumerAsync(
            Lookup(foreignRecord, Owner("gateway-b", 2)), default)).Outcome);

        NormalSessionRequest interveningRegistration = Registration(Auth, TestId(721), "gateway-c", 3);
        NormalSessionResponse intervening = await _normal.RegisterSessionAsync(interveningRegistration, default);
        Assert.Equal("Ok", intervening.Outcome);
        LifecycleRecoveryCreateClaimRequest staleCreate = new()
        {
            UserId = User, OriginalAuthorityKey = lookup.OriginalAuthorityKey,
            AuthorityRecord = Encode(active), CurrentOrdinaryConsumerExpected = located.CurrentOrdinaryConsumer,
            CurrentRecoveryAuthority = Owner("gateway-b", 2),
        };
        Assert.Equal("ConsumerSuperseded", (await _claims.CreateAsync(staleCreate, default)).Outcome);
        Assert.Equal(0L, await CountAsync("player_lifecycle_recovery_claim"));
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));

        LifecycleRecoveryCurrentConsumerLookupRequest currentLookup = Lookup(active, Owner("gateway-c", 3));
        LifecycleRecoveryCurrentConsumerLookupResponse currentLocated = await _claims.LookupCurrentConsumerAsync(currentLookup, default);
        Assert.Equal("Ok", currentLocated.Outcome);
        LifecycleRecoveryCreateClaimRequest create = new()
        {
            UserId = User, OriginalAuthorityKey = currentLookup.OriginalAuthorityKey,
            AuthorityRecord = Encode(active), CurrentOrdinaryConsumerExpected = currentLocated.CurrentOrdinaryConsumer!,
            CurrentRecoveryAuthority = Owner("gateway-c", 3),
        };
        LifecycleRecoveryResponse created = await _claims.CreateAsync(create, default);
        Assert.Equal("Ok", created.Outcome);
        await SqlAsync("""
            INSERT INTO trade_proof.player_lifecycle_recovery_completion(
              user_id,recovery_id,original_authority_key,original_authority_sha256,confirmed_generation,confirmed_sha256,outcome)
            VALUES(@u,@rid,@key,@original,@generation,@hash,'Completed');
            """, ("u", User), ("rid", Guid.Parse(Recovery)), ("key", currentLookup.OriginalAuthorityKey),
            ("original", LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(c2)), ("generation", active.Generation),
            ("hash", Convert.ToHexString(SHA256.HashData(Encode(active))).ToLowerInvariant()));
        Assert.Equal("ClaimExists", (await _claims.LookupCurrentConsumerAsync(currentLookup, default)).Outcome);

        const string retirement = "00000000-0000-0000-0000-000000000722";
        ZoneLifecycleAuthorityRecord drain = new(3, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.DrainIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            c2, active.OriginalLease, active.Outbox, new(Recovery, retirement));
        LifecycleRecoveryCurrentAuthority nextOwner = Owner("gateway-d", 4);
        Assert.Equal("ClaimExists", (await _claims.LookupCurrentConsumerAsync(Lookup(drain, nextOwner), default)).Outcome);
        Assert.Equal("Ok", (await _claims.TakeoverAsync(Takeover(created.Claim!, active, drain, nextOwner), default)).Outcome);
    }

    [Fact]
    public async Task CurrentConsumerLookupReturnsExactCompletionBeforeReadingLineageAndHonorsRuntimeGate()
    {
        NormalSessionRequest registration = Registration(Auth, OriginalClaim, "gateway-a", 1);
        NormalSessionResponse session = await _normal.RegisterSessionAsync(registration, default);
        Assert.Equal("Ok", session.Outcome);
        ZonePlacementRequest placement = PlacementRequest(session, registration);
        Assert.Equal("Ok", (await _placements.PrepareAsync(placement, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(placement, default)).Outcome);
        ZoneLifecycleFullC2 c2 = C2(session);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleAuthorityRecord confirmed = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Confirmed,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            c2, new(identity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(identity, ZoneLifecycleOutboxSealState.Sealed, 0, 0, 0),
            new(Recovery, TestId(723)), new(TestId(723), "Close", 0, Receipt));
        byte[] bytes = Encode(confirmed);
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string key = LifecycleRecoveryOriginalAuthorityKey.Compute(c2);
        string originalHash = LifecycleRecoveryOriginalAuthorityKey.ComputeSha256(c2);
        await SqlAsync("""
            INSERT INTO trade_proof.player_lifecycle_recovery_completion(
              user_id,recovery_id,original_authority_key,original_authority_sha256,confirmed_generation,confirmed_sha256,outcome)
            VALUES(@u,@rid,@key,@original,@generation,@hash,'Completed');
            """, ("u", User), ("rid", Guid.Parse(Recovery)), ("key", key), ("original", originalHash),
            ("generation", confirmed.Generation), ("hash", hash));
        LifecycleRecoveryCurrentConsumerLookupRequest request = Lookup(confirmed, Owner("gateway-a", 1));
        Assert.Equal("RecoveryAlreadyCompleted", (await _claims.LookupCurrentConsumerAsync(request, default)).Outcome);
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));
        await SqlAsync("UPDATE trade_proof.player_lifecycle_recovery_completion SET confirmed_sha256=repeat('0',64) WHERE user_id=@u;",
            ("u", User));
        Assert.Equal("RecoveryConflict", (await _claims.LookupCurrentConsumerAsync(request, default)).Outcome);
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));

        await SqlAsync("DELETE FROM trade_proof.player_lifecycle_recovery_completion; UPDATE trade_proof.progress_cutover_operation SET phase='Frozen';");
        Assert.Equal("Unavailable", (await _claims.LookupCurrentConsumerAsync(request, default)).Outcome);
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));
        Assert.Equal(0L, await CountAsync("player_lifecycle_recovery_claim"));
    }

    [Theory]
    [InlineData("Register", true)]
    [InlineData("Register", false)]
    [InlineData("Create", true)]
    [InlineData("Create", false)]
    public async Task CurrentConsumerLookupSerializesWithRegistrationAndClaimCreation(
        string operation, bool lookupFirst)
    {
        NormalSessionRequest originalRegistration = Registration(Auth, OriginalClaim, "gateway-a", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(originalRegistration, default);
        Assert.Equal("Ok", original.Outcome);
        ZonePlacementRequest placement = PlacementRequest(original, originalRegistration);
        Assert.Equal("Ok", (await _placements.PrepareAsync(placement, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(placement, default)).Outcome);

        ZoneLifecycleFullC2 c2 = C2(original);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleAuthorityRecord active = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain,
            c2, new(identity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new(Recovery));
        LifecycleRecoveryCurrentConsumerLookupRequest lookup = Lookup(active, Owner("gateway-recovery", 3));
        LifecycleRecoveryCreateClaimRequest create = new()
        {
            UserId = User, OriginalAuthorityKey = lookup.OriginalAuthorityKey, AuthorityRecord = Encode(active),
            CurrentOrdinaryConsumerExpected = Consumer(original, originalRegistration),
            CurrentRecoveryAuthority = Owner("gateway-recovery", 3),
        };
        NormalSessionRequest nextRegistration = Registration(Auth, CurrentClaim, "gateway-b", 2);
        var lookupService = new LifecycleRecoveryClaimService(_database, new UserCommandDispatcher(),
            "test-only-recovery-authority-secret");
        var normalService = new NormalProgressService(_database, new UserCommandDispatcher(),
            CanonicalCutoverFixture.EmptyCatalog());
        var claimService = new LifecycleRecoveryClaimService(_database, new UserCommandDispatcher(),
            "test-only-recovery-authority-secret");

        Task<LifecycleRecoveryCurrentConsumerLookupResponse>? lookupTask = null;
        Task<NormalSessionResponse>? registrationTask = null;
        Task<LifecycleRecoveryResponse>? createTask = null;
        const long operationBarrierKey = 870_202;
        if (!lookupFirst)
        {
            string target = operation == "Register" ? "player_progress_consumer" : "player_lifecycle_recovery_claim";
            string action = operation == "Register" ? "UPDATE" : "INSERT";
            await SqlAsync($"""
                CREATE FUNCTION trade_proof.pause_current_consumer_race() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN PERFORM pg_advisory_xact_lock({operationBarrierKey}); RETURN NEW; END $$;
                CREATE TRIGGER pause_current_consumer_race BEFORE {action} ON trade_proof.{target}
                FOR EACH ROW EXECUTE FUNCTION trade_proof.pause_current_consumer_race();
                """);
        }
        await using NpgsqlConnection barrierConnection = await _database.OpenConnectionAsync(default);
        await using NpgsqlTransaction barrierTransaction = await barrierConnection.BeginTransactionAsync();
        string barrierSql = lookupFirst
            ? "SELECT 1 FROM trade_proof.player_progress_consumer WHERE user_id=@key FOR UPDATE;"
            : "SELECT pg_advisory_xact_lock(@key);";
        await using (NpgsqlCommand hold = new(barrierSql, barrierConnection, barrierTransaction))
        {
            hold.Parameters.AddWithValue("key", lookupFirst ? User : operationBarrierKey);
            await hold.ExecuteNonQueryAsync();
        }
        try
        {
            if (lookupFirst)
            {
                lookupTask = lookupService.LookupCurrentConsumerAsync(lookup, default);
                int lookupPid = await WaitForBlockedConsumerReaderAsync(barrierConnection.ProcessID);
                if (operation == "Register") registrationTask = normalService.RegisterSessionAsync(nextRegistration, default);
                else createTask = claimService.CreateAsync(create, default);
                await WaitForAdvisoryWaiterBlockedByAsync(lookupPid);
            }
            else
            {
                if (operation == "Register") registrationTask = normalService.RegisterSessionAsync(nextRegistration, default);
                else createTask = claimService.CreateAsync(create, default);
                int operationPid = await WaitForAdvisoryWaiterBlockedByAsync(
                    barrierConnection.ProcessID, operationBarrierKey);
                lookupTask = lookupService.LookupCurrentConsumerAsync(lookup, default);
                await WaitForAdvisoryWaiterBlockedByAsync(operationPid);
            }
            Assert.False(lookupTask.IsCompleted);
            Assert.False(operation == "Register" ? registrationTask!.IsCompleted : createTask!.IsCompleted);
        }
        finally
        {
            await barrierTransaction.RollbackAsync();
        }

        LifecycleRecoveryCurrentConsumerLookupResponse located = await lookupTask!;
        if (operation == "Register")
        {
            NormalSessionResponse registered = await registrationTask!;
            Assert.Equal("Ok", registered.Outcome);
            Assert.Equal("Ok", located.Outcome);
            Assert.Equal(lookupFirst ? original.ConsumerEpoch : registered.ConsumerEpoch,
                located.CurrentOrdinaryConsumer!.ConsumerEpoch);
            Assert.Equal(lookupFirst ? OriginalClaim : CurrentClaim,
                located.CurrentOrdinaryConsumer.ConsumerClaimId);
            Assert.Equal(0L, await CountAsync("player_lifecycle_recovery_claim"));
            Assert.Equal(CurrentClaim, await ScalarAsync(
                "SELECT consumer_claim_id::text FROM trade_proof.player_progress_consumer WHERE user_id=@u;", ("u", User)));
        }
        else
        {
            LifecycleRecoveryResponse created = await createTask!;
            Assert.Equal("Ok", created.Outcome);
            Assert.Equal(lookupFirst ? "Ok" : "ClaimExists", located.Outcome);
            Assert.Equal(lookupFirst ? OriginalClaim : null, located.CurrentOrdinaryConsumer?.ConsumerClaimId);
            Assert.Equal(1L, await CountAsync("player_lifecycle_recovery_claim"));
            Assert.Equal(0L, await CountAsync("player_progress_consumer"));
        }
    }

    [Fact]
    public async Task CurrentConsumerLookupRechecksRuntimeGateAfterItsLockedSnapshot()
    {
        NormalSessionRequest registration = Registration(Auth, OriginalClaim, "gateway-a", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(registration, default);
        Assert.Equal("Ok", original.Outcome);
        ZonePlacementRequest placement = PlacementRequest(original, registration);
        Assert.Equal("Ok", (await _placements.PrepareAsync(placement, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(placement, default)).Outcome);
        ZoneLifecycleFullC2 c2 = C2(original);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleAuthorityRecord active = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain,
            c2, new(identity, ZoneLifecycleLeaseMode.Recovery, 9),
            new(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1), new(Recovery));
        LifecycleRecoveryCurrentConsumerLookupRequest lookup = Lookup(active, Owner("gateway-recovery", 2));
        var service = new LifecycleRecoveryClaimService(_database, new UserCommandDispatcher(),
            "test-only-recovery-authority-secret");

        await using NpgsqlConnection barrierConnection = await _database.OpenConnectionAsync(default);
        await using NpgsqlTransaction barrierTransaction = await barrierConnection.BeginTransactionAsync();
        await using (NpgsqlCommand hold = new(
            "SELECT 1 FROM trade_proof.player_progress_consumer WHERE user_id=@u FOR UPDATE;",
            barrierConnection, barrierTransaction))
        {
            hold.Parameters.AddWithValue("u", User);
            await hold.ExecuteNonQueryAsync();
        }
        Task<LifecycleRecoveryCurrentConsumerLookupResponse> pending = service.LookupCurrentConsumerAsync(lookup, default);
        await WaitForBlockedConsumerReaderAsync(barrierConnection.ProcessID);
        await SqlAsync("UPDATE trade_proof.progress_cutover_operation SET phase='Frozen';");
        await barrierTransaction.RollbackAsync();

        LifecycleRecoveryCurrentConsumerLookupResponse unavailable = await pending;
        Assert.Equal("Unavailable", unavailable.Outcome);
        Assert.Null(unavailable.CurrentOrdinaryConsumer);
        Assert.Equal(string.Empty, unavailable.UserId);
        Assert.Equal(1L, await CountAsync("player_progress_consumer"));
        Assert.Equal(0L, await CountAsync("player_lifecycle_recovery_claim"));
    }

    [Fact]
    public async Task ColdTakeoverAcceptsOneWayRetirementCorrelationIntroductionAndThenKeepsItFixed()
    {
        NormalSessionRequest originalRegistration = Registration(Auth, OriginalClaim, "gateway-a", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(originalRegistration, default);
        Assert.Equal("Ok", original.Outcome);
        ZonePlacementRequest placement = PlacementRequest(original, originalRegistration);
        Assert.Equal("Ok", (await _placements.PrepareAsync(placement, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(placement, default)).Outcome);

        NormalSessionRequest currentRegistration = Registration(Auth, CurrentClaim, "gateway-b", 2);
        NormalSessionResponse current = await _normal.RegisterSessionAsync(currentRegistration, default);
        Assert.Equal("Ok", current.Outcome);
        Assert.Equal(original.ConsumerEpoch + 1, current.ConsumerEpoch);
        ZoneLifecycleFullC2 c2 = C2(original);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleOriginalLease lease = new(identity, ZoneLifecycleLeaseMode.Recovery, 9);
        ZoneLifecycleOutboxSnapshot open = new(identity, ZoneLifecycleOutboxSealState.Open, 0, 0, -1);
        ZoneLifecycleAuthorityRecord active = new(1, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.Active,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.None, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain,
            c2, lease, open, new ZoneLifecycleCorrelations(Recovery));
        LifecycleRecoveryCurrentAuthority owner = Owner("gateway-b", 2);
        LifecycleRecoveryResponse created = await _claims.CreateAsync(new()
        {
            UserId = User, OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c2), AuthorityRecord = Encode(active),
            CurrentOrdinaryConsumerExpected = Consumer(current, currentRegistration), CurrentRecoveryAuthority = owner,
        }, default);
        Assert.Equal("Ok", created.Outcome);

        ZoneLifecycleSignedHandoff switchHandoff = OutgoingHandoff(c2, TestId(714), TestId(715));
        ZoneLifecycleCorrelations recoverySwitchCorrelations = new(Recovery, TestId(716), switchHandoff.TransferId,
            switchHandoff.HandoffId, switchHandoff.PayloadHash);
        ZoneLifecycleAuthorityRecord recoverySwitch = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.DrainIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Switch, ZoneLifecycleRecoveryAction.RecoveredActiveForDrain,
            c2, lease, open, recoverySwitchCorrelations, handoff: switchHandoff);
        LifecycleRecoveryResponse rejectedSwitch = await _claims.TakeoverAsync(
            Takeover(created.Claim!, active, recoverySwitch, Owner("gateway-recovery-switch", 3)), default);
        Assert.Equal("InvalidTransition", rejectedSwitch.Outcome);
        Assert.Equal(1L, await NumberAsync(
            "SELECT sidecar_generation FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", User)));
        Assert.Equal("None", await ScalarAsync(
            "SELECT operation_intent FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", User)));

        const string retirement = "00000000-0000-0000-0000-000000000712";
        ZoneLifecycleAuthorityRecord recoveryClose = new(2, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.DrainIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            c2, lease, open, new ZoneLifecycleCorrelations(Recovery, retirement));
        LifecycleRecoveryResponse taken = await _claims.TakeoverAsync(Takeover(created.Claim!, active, recoveryClose, Owner("gateway-c", 3)), default);
        Assert.Equal("Ok", taken.Outcome);
        Assert.Equal(retirement, taken.Claim!.CorrelationId);

        ZoneLifecycleAuthorityRecord changedRetirement = new(3, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.DrainIntent,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.Close, ZoneLifecycleRecoveryAction.RecoveryClose,
            c2, lease, open, new ZoneLifecycleCorrelations(Recovery, "00000000-0000-0000-0000-000000000713"));
        LifecycleRecoveryResponse rejected = await _claims.TakeoverAsync(
            Takeover(taken.Claim, recoveryClose, changedRetirement, Owner("gateway-d", 4)), default);
        Assert.Equal("InvalidTransition", rejected.Outcome);
        Assert.Equal(retirement, await ScalarAsync(
            "SELECT correlation_id::text FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id=@u;", ("u", User)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClaimAcquisitionAndOrdinaryPostSerializeOnTheSameUserLock(bool ordinaryPostFirst)
    {
        NormalSessionRequest originalRegistration = Registration(Auth, OriginalClaim, "gateway-a", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(originalRegistration, default);
        Assert.Equal("Ok", original.Outcome);
        Assert.Equal("Ok", (await _placements.PrepareAsync(PlacementRequest(original, originalRegistration), default)).Outcome);
        NormalSessionRequest currentRegistration = Registration(Auth, CurrentClaim, "gateway-b", 2);
        NormalSessionResponse current = await _normal.RegisterSessionAsync(currentRegistration, default);
        Assert.Equal("PlacementDrainRequired", current.Outcome);
        Assert.Equal(original.ConsumerEpoch, await NumberAsync(
            "SELECT consumer_epoch FROM trade_proof.player_progress_consumer WHERE user_id=@u;", ("u", User)));
        Assert.Equal(OriginalClaim, await ScalarAsync(
            "SELECT consumer_claim_id::text FROM trade_proof.player_progress_consumer WHERE user_id=@u;", ("u", User)));

        ZoneLifecycleFullC2 c2 = C2(original);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        LifecycleRecoveryCreateClaimRequest create = new()
        {
            UserId = User,
            OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(c2),
            AuthorityRecord = Encode(Record(2, ZoneLifecycleAuthorityPhase.LifecycleIntent, c2,
                new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Recovery, 9),
                new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.NeverOpened, 0, 0, -1),
                new ZoneLifecycleCorrelations(Recovery))),
            CurrentOrdinaryConsumerExpected = Consumer(original, originalRegistration),
            CurrentRecoveryAuthority = Owner("gateway-b", 2),
        };
        NormalProgressCommandEnvelope ordinary = new()
        {
            ProtocolVersion = 2, UserId = User, SessionEpoch = original.SessionEpoch, AuthSessionId = Auth,
            ConsumerEpoch = original.ConsumerEpoch, ConsumerClaimId = OriginalClaim, GatewayInstanceId = "gateway-a",
            RoutingOwnerFencingToken = 1,
            Command = new NormalProgressCommand
            {
                Operation = "SetCharacterClass", CommandEpoch = original.CommandEpoch, Sequence = 1,
                ExpectedProgressRevision = 0, CharacterClass = 1,
            },
        };

        const long barrierKey = 870_201;
        string target = ordinaryPostFirst ? "normal_command_result" : "player_lifecycle_recovery_claim";
        await SqlAsync($"""
            CREATE FUNCTION trade_proof.pause_recovery_race() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock({barrierKey}); RETURN NEW; END $$;
            CREATE TRIGGER pause_recovery_race BEFORE INSERT ON trade_proof.{target}
            FOR EACH ROW EXECUTE FUNCTION trade_proof.pause_recovery_race();
            """);
        NormalProgressService ordinaryService = new(_database, new UserCommandDispatcher(), CanonicalCutoverFixture.EmptyCatalog());
        LifecycleRecoveryClaimService claimService = new(_database, new UserCommandDispatcher(), "test-only-recovery-authority-secret");

        Task<NormalProgressResponse>? ordinaryTask = null;
        Task<LifecycleRecoveryResponse>? claimTask = null;
        await using NpgsqlConnection barrierConnection = await _database.OpenConnectionAsync(default);
        await using NpgsqlTransaction barrierTransaction = await barrierConnection.BeginTransactionAsync();
        await using (NpgsqlCommand hold = new("SELECT pg_advisory_xact_lock(@key);", barrierConnection, barrierTransaction))
        {
            hold.Parameters.AddWithValue("key", barrierKey);
            await hold.ExecuteNonQueryAsync();
        }
        try
        {
            if (ordinaryPostFirst)
            {
                ordinaryTask = ordinaryService.ExecuteAsync(ordinary, default);
                await WaitForAdvisoryWaitersAsync(1, barrierKey);
                claimTask = claimService.CreateAsync(create, default);
            }
            else
            {
                claimTask = claimService.CreateAsync(create, default);
                await WaitForAdvisoryWaitersAsync(1, barrierKey);
                ordinaryTask = ordinaryService.ExecuteAsync(ordinary, default);
            }
            await WaitForAdvisoryWaitersAsync(2);
            Assert.False(ordinaryPostFirst ? claimTask!.IsCompleted : ordinaryTask!.IsCompleted);
        }
        finally
        {
            await barrierTransaction.RollbackAsync();
        }

        NormalProgressResponse ordinaryResult = await ordinaryTask!;
        LifecycleRecoveryResponse claimResult = await claimTask!;
        Assert.Equal("Ok", claimResult.Outcome);
        Assert.Equal(ordinaryPostFirst ? "Ok" : "ConsumerSuperseded", ordinaryResult.Outcome);
        Assert.Equal(ordinaryPostFirst ? 1L : 0L,
            await NumberAsync("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id='recovery-user';"));
        Assert.Equal(0L, await CountAsync("player_progress_consumer"));
        Assert.Equal(1L, await CountAsync("player_lifecycle_recovery_claim"));
    }

    private static NormalSessionRequest Registration(string auth, string claim, string gateway, long token) => new()
    {
        ProtocolVersion = 2, UserId = User, AuthSessionId = auth, ConsumerClaimId = claim,
        GatewayInstanceId = gateway, RoutingOwnerFencingToken = token,
    };

    private static ZonePlacementRequest PlacementRequest(NormalSessionResponse session, NormalSessionRequest registration) => new()
    {
        ProtocolVersion = 2, UserId = User, SessionEpoch = session.SessionEpoch, AuthSessionId = registration.AuthSessionId,
        ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = registration.ConsumerClaimId,
        GatewayInstanceId = registration.GatewayInstanceId, RoutingOwnerFencingToken = registration.RoutingOwnerFencingToken,
        PlacementId = Placement, ZoneId = Zone, ZoneName = " Recovery Zone ",
    };

    private static LifecycleRecoveryConsumerTuple Consumer(NormalSessionResponse session, NormalSessionRequest registration) => new()
    {
        SessionEpoch = session.SessionEpoch, AuthSessionId = registration.AuthSessionId, ConsumerEpoch = session.ConsumerEpoch,
        ConsumerClaimId = registration.ConsumerClaimId, GatewayInstanceId = registration.GatewayInstanceId,
        RoutingOwnerFencingToken = registration.RoutingOwnerFencingToken,
    };

    private static LifecycleRecoveryCurrentConsumerLookupRequest Lookup(ZoneLifecycleAuthorityRecord record,
        LifecycleRecoveryCurrentAuthority owner) => new()
    {
        UserId = record.OriginalC2.UserId, RecoveryId = record.Correlations.RecoveryId,
        OriginalAuthorityKey = LifecycleRecoveryOriginalAuthorityKey.Compute(record.OriginalC2),
        AuthorityRecord = Encode(record), CurrentRecoveryAuthority = owner,
    };

    private static LifecycleRecoveryCurrentAuthority Owner(string gateway, long token) => new()
    {
        GatewayInstanceId = gateway, RoutingOwnerFencingToken = token,
        ZoneRegistrationValidated = true, RecoveryLeaseValidated = true, RedisOwnershipValidated = true,
    };

    private static ZoneLifecycleFullC2 C2(NormalSessionResponse original) => new(2, "auth-v3:" + Auth, User, Auth,
        original.SessionEpoch, original.ConsumerEpoch, OriginalClaim, "gateway-a", 1, Placement, Zone, " Recovery Zone ", 1, Admission, "Initial", string.Empty);

    private static ZoneLifecycleAuthorityRecord Record(long generation, ZoneLifecycleAuthorityPhase phase, ZoneLifecycleFullC2 c2,
        ZoneLifecycleOriginalLease lease, ZoneLifecycleOutboxSnapshot outbox, ZoneLifecycleCorrelations correlations,
        ZoneLifecycleRetirementReceipt? receipt = null) => new(generation, ZoneLifecycleAuthorityRole.Main, phase,
            ZoneLifecyclePermitPhase.None, ZoneLifecycleOperationIntent.CancelPrepared, ZoneLifecycleRecoveryAction.CancelPrepared,
            c2, lease, outbox, correlations, receipt!);

    private static ZoneLifecycleSignedHandoff OutgoingHandoff(ZoneLifecycleFullC2 source, string handoffId, string transferId)
    {
        ZoneTransferAdmissionTuple sourceTuple = new(source.ProtocolVersion, source.SessionId, source.UserId, source.AuthSessionId,
            source.SessionEpoch, source.ConsumerEpoch, source.ConsumerClaimId, source.GatewayInstanceId,
            source.RoutingOwnerFencingToken, source.PlacementId, source.ZoneId, source.ZoneName, source.ZoneGeneration,
            source.AdmissionAttemptId, source.AdmissionPurpose, source.TransferId);
        ZoneTransferAdmissionTuple destination = new(source.ProtocolVersion, source.SessionId, source.UserId, source.AuthSessionId,
            source.SessionEpoch, source.ConsumerEpoch, source.ConsumerClaimId, source.GatewayInstanceId,
            source.RoutingOwnerFencingToken, TestId(717), TestId(718), "Recovery destination", source.ZoneGeneration,
            TestId(719), "Transfer", transferId);
        ZoneTransferSkillHandoffPayload payload = new(handoffId, transferId, sourceTuple, destination, []);
        return new ZoneLifecycleSignedHandoff(payload.CanonicalBytes(), new string('b', 64));
    }

    private static byte[] Encode(ZoneLifecycleAuthorityRecord record) => ZoneLifecycleAuthorityCodec.Encode(record);

    private static LifecycleRecoveryCheckpointRequest Checkpoint(LifecycleRecoveryClaimLease claim, ZoneLifecycleAuthorityRecord oldRecord,
        ZoneLifecycleAuthorityRecord newRecord, LifecycleRecoveryCurrentAuthority owner) => new()
    {
        ExpectedClaim = claim, OldAuthorityRecord = Encode(oldRecord), NewAuthorityRecord = Encode(newRecord), CurrentRecoveryAuthority = owner,
    };

    private static LifecycleRecoveryTakeoverRequest Takeover(LifecycleRecoveryClaimLease claim, ZoneLifecycleAuthorityRecord record,
        LifecycleRecoveryCurrentAuthority owner) => Takeover(claim, record, record, owner);

    private static LifecycleRecoveryTakeoverRequest Takeover(LifecycleRecoveryClaimLease claim, ZoneLifecycleAuthorityRecord oldRecord,
        ZoneLifecycleAuthorityRecord newRecord, LifecycleRecoveryCurrentAuthority owner) => new()
    {
        UserId = claim.UserId, RecoveryId = claim.RecoveryId, OriginalAuthorityKey = claim.OriginalAuthorityKey,
        OldAuthorityRecord = Encode(oldRecord), NewAuthorityRecord = Encode(newRecord), NewRecoveryAuthority = owner,
    };

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    private async Task<long> CountAsync(string table) => await NumberAsync($"SELECT count(*) FROM trade_proof.{table};");

    private async Task<long> NumberAsync(string sql, params (string Name, object Value)[] parameters)
    {
        object? value = await ScalarAsync(sql, parameters);
        return Assert.IsType<long>(value);
    }

    private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync();
    }

    private async Task WaitForAdvisoryWaitersAsync(long minimum, long? key = null)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            long waiting = key.HasValue
                ? await NumberAsync("""
                    SELECT count(*) FROM pg_catalog.pg_locks
                    WHERE locktype='advisory' AND NOT granted AND classid::bigint=0 AND objid::bigint=@key AND objsubid=1;
                    """, ("key", key.Value))
                : await NumberAsync("SELECT count(*) FROM pg_catalog.pg_locks WHERE locktype='advisory' AND NOT granted;");
            if (waiting >= minimum) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("The recovery race operations did not reach their advisory-lock barriers.");
    }

    private async Task<int> WaitForBlockedConsumerReaderAsync(int blockerPid)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            object? waiting = await ScalarAsync("""
                SELECT pid FROM pg_catalog.pg_stat_activity
                WHERE datname=current_database() AND wait_event_type='Lock'
                  AND query LIKE '%FROM trade_proof.player_progress_consumer WHERE user_id=%FOR UPDATE%'
                  AND @blocker=ANY(pg_catalog.pg_blocking_pids(pid)) LIMIT 1;
                """, ("blocker", blockerPid));
            if (waiting is int pid) return pid;
            await Task.Delay(25);
        }
        throw new TimeoutException("The lookup did not reach the locked consumer snapshot.");
    }

    private async Task<int> WaitForAdvisoryWaiterBlockedByAsync(int blockerPid, long? key = null)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            string keyPredicate = key.HasValue
                ? "AND l.classid::bigint=0 AND l.objid::bigint=@key AND l.objsubid=1" : string.Empty;
            object? waiting = await ScalarAsync($"""
                SELECT a.pid FROM pg_catalog.pg_locks l
                JOIN pg_catalog.pg_stat_activity a ON a.pid=l.pid
                WHERE l.locktype='advisory' AND NOT l.granted
                  AND @blocker=ANY(pg_catalog.pg_blocking_pids(a.pid)) {keyPredicate} LIMIT 1;
                """, key.HasValue ? [("blocker", blockerPid), ("key", key.Value)] : [("blocker", blockerPid)]);
            if (waiting is int pid) return pid;
            await Task.Delay(25);
        }
        throw new TimeoutException("The second recovery operation did not wait behind the first user lock owner.");
    }

    private async Task SqlAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    internal static byte[] MaximumAuthorityRecordBytes()
    {
        string text = new('x', 128);
        string transfer = TestId(80);
        ZoneTransferAdmissionTuple source = new(2, text, text, TestId(81), long.MaxValue, long.MaxValue, TestId(82), text,
            long.MaxValue, TestId(83), TestId(84), text, long.MaxValue, TestId(85), "Transfer", transfer);
        ZoneTransferAdmissionTuple destination = new(2, text, text, TestId(81), long.MaxValue, long.MaxValue, TestId(82), text,
            long.MaxValue, TestId(86), TestId(87), text, long.MaxValue, TestId(88), "Transfer", transfer);
        ZoneTransferSkillHandoffPayload empty = new(TestId(89), transfer, source, destination, []);
        const int count = 256;
        int remaining = ZoneLifecycleHandoffCanonical.MaximumEncodedBytes - empty.CanonicalBytes().Length - count * 12 - count * 4;
        List<ZoneTransferSkillCooldown> cooldowns = [];
        for (int i = 0; i < count; i++)
        {
            int extra = Math.Min(124, remaining);
            remaining -= extra;
            cooldowns.Add(new ZoneTransferSkillCooldown(i.ToString("D3") + ":" + new string('x', extra), long.MaxValue % 3_600_001));
        }
        Assert.Equal(0, remaining);
        ZoneTransferSkillHandoffPayload payload = new(TestId(89), transfer, source, destination, cooldowns);
        byte[] canonicalHandoff = payload.CanonicalBytes();
        Assert.Equal(ZoneLifecycleHandoffCanonical.MaximumEncodedBytes, canonicalHandoff.Length);
        ZoneLifecycleSignedHandoff handoff = new(canonicalHandoff, new string('b', 64));
        ZoneLifecycleFullC2 c2 = new(source.ProtocolVersion, source.SessionId, source.UserId, source.AuthSessionId,
            source.SessionEpoch, source.ConsumerEpoch, source.ConsumerClaimId, source.GatewayInstanceId,
            source.RoutingOwnerFencingToken, source.PlacementId, source.ZoneId, source.ZoneName, source.ZoneGeneration,
            source.AdmissionAttemptId, source.AdmissionPurpose, source.TransferId);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleGatherPermit permit = new(c2, TestId(30), long.MaxValue, long.MaxValue - 1, "Gather", new string('A', 64), ZoneLifecycleGatherPermit.MaximumFrozenRequestByteCount);
        ZoneLifecycleCorrelations correlations = new(TestId(31), TestId(32), handoff.TransferId, handoff.HandoffId, handoff.PayloadHash);
        ZoneLifecycleRetirementReceipt receipt = new(correlations.RetirementId, "Switch", long.MaxValue, TestId(33));
        ZoneLifecycleAuthorityRecord record = new(long.MaxValue, ZoneLifecycleAuthorityRole.Main, ZoneLifecycleAuthorityPhase.ReceiptReady,
            ZoneLifecyclePermitPhase.Released, ZoneLifecycleOperationIntent.Switch, ZoneLifecycleRecoveryAction.None,
            c2, new ZoneLifecycleOriginalLease(identity, ZoneLifecycleLeaseMode.Recovery, long.MaxValue),
            new ZoneLifecycleOutboxSnapshot(identity, ZoneLifecycleOutboxSealState.Sealed, long.MaxValue, long.MaxValue, long.MaxValue),
            correlations, receipt, permit, handoff);
        byte[] encoded = ZoneLifecycleAuthorityCodec.Encode(record);
        Assert.Equal(ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes, encoded.Length);
        return encoded;
    }

    private static string TestId(int value) => new Guid(value, 0, 0, new byte[8]).ToString("D");
}
