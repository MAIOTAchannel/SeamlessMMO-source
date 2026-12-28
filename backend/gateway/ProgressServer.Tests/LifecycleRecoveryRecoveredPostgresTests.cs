using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using GatewayServer;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.ZoneProgress;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class LifecycleRecoveryRecoveredPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private const string Secret = "test-only-lifecycle-recovered-secret";
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private UserCommandDispatcher _dispatcher = null!;
    private NormalProgressService _normal = null!;
    private NormalProgressService _normalOther = null!;
    private ZonePlacementService _placements = null!;
    private LifecycleRecoveryClaimService _claims = null!;
    private LifecycleRecoveryRecoveredService _recovered = null!;
    private LifecycleRecoveryRecoveredService _otherRecovered = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        Assert.True(ItemCatalog.TryParse("""{"startingGold":0,"startingItems":[],"items":[{"id":"potion","category":"consumable","definitionVersion":1,"tradable":true,"maxStack":10,"buyPrice":1,"sellPrice":1}],"recipes":[]}""", out ItemCatalog items, out _));
        Assert.True(QuestCatalog.TryParse("""{"maxActiveQuests":2,"quests":[{"id":"kill","objectives":[{"kind":"Kill","targetId":"wolf","requiredCount":1}],"rewardExperience":200}]}""", out QuestCatalog quests, out _));
        RewardCatalog rewards = RewardCatalog.From([new() { EnemyId="wolf",Experience=100,DropItemId="potion",DropMaxStack=10 }]);
        _dispatcher = new UserCommandDispatcher();
        _normal = new NormalProgressService(_database, _dispatcher, items, quests, SkillCatalog.Empty);
        _normalOther = new NormalProgressService(_database, new UserCommandDispatcher(), items, quests, SkillCatalog.Empty);
        _placements = new ZonePlacementService(_database, _dispatcher);
        _claims = new LifecycleRecoveryClaimService(_database, _dispatcher, Secret);
        ServerEventService events = new(_database, _dispatcher, rewards, items, quests, SkillCatalog.Empty);
        _recovered = new LifecycleRecoveryRecoveredService(_database, _dispatcher, _claims, events, _normal);
        _otherRecovered = new LifecycleRecoveryRecoveredService(_database, new UserCommandDispatcher(), _claims, events, _normal);
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task EventLeaseBindsExactTransportAndSavedBytesAndReplaysTheExistingEventResult()
    {
        RecoveryContext context = await CreateAsync("recovered-event-user", 100, withPermit: false, recordGather: false);
        byte[] saved = EventBytes(context, Id(120), 1, "wolf");
        LifecycleRecoveryEventLeaseIssueRequest issue = EventIssue(context, saved);
        LifecycleRecoveryEventResponse issued = await _recovered.IssueEventLeaseAsync(issue, default);
        Assert.Equal("LeaseIssued", issued.Outcome);
        Assert.NotNull(issued.Lease);
        Assert.Equal(context.Transport.ZoneRegistrationReference, issued.Lease!.CurrentTransport.ZoneRegistrationReference);
        Assert.Equal(context.Transport.RecoveryLeaseRequestId, issued.Lease.CurrentTransport.RecoveryLeaseRequestId);
        Assert.Equal("InvalidLease", (await _otherRecovered.SubmitEventAsync(EventSubmit(context, saved, issued.Lease), default)).Outcome);
        LifecycleRecoveryEventResponse reissued = await _otherRecovered.IssueEventLeaseAsync(EventIssue(context, saved), default);
        Assert.Equal("LeaseIssued", reissued.Outcome);

        LifecycleRecoveryEventSubmitRequest wrongRegistration = EventSubmit(context, saved, issued.Lease);
        wrongRegistration.CurrentTransport.ZoneConnectionAttempt++;
        Assert.Equal("InvalidLease", (await _recovered.SubmitEventAsync(wrongRegistration, default)).Outcome);
        LifecycleRecoveryEventSubmitRequest wrongRecoveryLease = EventSubmit(context, saved, issued.Lease);
        wrongRecoveryLease.CurrentTransport.RecoveryLeaseRequestId = Guid.Parse(Id(121)).ToString("N");
        Assert.Equal("InvalidLease", (await _recovered.SubmitEventAsync(wrongRecoveryLease, default)).Outcome);
        LifecycleRecoveryEventLeaseIssueRequest wrongOutboxGeneration = EventIssue(context, saved);
        wrongOutboxGeneration.CurrentTransport.RecoveryLeaseRuntimeGeneration = 2;
        Assert.Equal("InvalidInput", (await _recovered.IssueEventLeaseAsync(wrongOutboxGeneration, default)).Outcome);
        byte[] changed = saved.ToArray(); changed[^1] ^= 1;
        Assert.Equal("InvalidLease", (await _recovered.SubmitEventAsync(EventSubmit(context, changed, issued.Lease), default)).Outcome);

        LifecycleRecoveryEventResponse recorded = await _recovered.SubmitEventAsync(EventSubmit(context, saved, issued.Lease), default);
        Assert.True(recorded.Recorded);
        Assert.Equal("Ok", recorded.Outcome);
        Assert.Equal(1L, await NumberAsync("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u;", ("u", context.User)));
        LifecycleRecoveryEventResponse replay = await _recovered.SubmitEventAsync(EventSubmit(context, saved, issued.Lease), default);
        Assert.True(replay.Recorded);
        Assert.Equal(recorded.SavedBytesSha256, replay.SavedBytesSha256);
        Assert.True((await _otherRecovered.SubmitEventAsync(EventSubmit(context, saved, reissued.Lease!), default)).Recorded);
        Assert.Equal(1L, await NumberAsync("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u;", ("u", context.User)));
    }

    [Fact]
    public async Task EventLeaseRejectsOutsideWindowAndAuthorityLossWithoutMutation()
    {
        RecoveryContext context = await CreateAsync("recovered-event-fence-user", 200, withPermit: false, recordGather: false);
        byte[] outside = EventBytes(context, Id(220), 2, "wolf");
        Assert.Equal("InvalidInput", (await _recovered.IssueEventLeaseAsync(EventIssue(context, outside), default)).Outcome);
        byte[] saved = EventBytes(context, Id(221), 1, "wolf");
        LifecycleRecoveryEventResponse issued = await _recovered.IssueEventLeaseAsync(EventIssue(context, saved), default);
        ZoneLifecycleAuthorityRecord next = EventDescendant(context.Record);
        LifecycleRecoveryResponse checkpoint = await _claims.CheckpointAsync(new()
        {
            ExpectedClaim=Clone(context.Claim),OldAuthorityRecord=Encode(context.Record),NewAuthorityRecord=Encode(next),
            CurrentRecoveryAuthority=Clone(context.Owner),
        },default);
        Assert.Equal("Ok",checkpoint.Outcome);
        LifecycleRecoveryEventSubmitRequest stale = EventSubmit(context, saved, issued.Lease!);
        Assert.Equal("Unavailable", (await _recovered.SubmitEventAsync(stale, default)).Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal(0L, await NumberAsync("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", ("u", context.User)));
    }

    [Fact]
    public async Task EventSubmitRechecksRuntimeGateBeforeCommitAndRollsBackAllMutation()
    {
        RecoveryContext context = await CreateAsync("recovered-event-runtime-gate", 250, withPermit: false, recordGather: false);
        byte[] saved = EventBytes(context, Id(270), 1, "wolf");
        LifecycleRecoveryEventResponse issued = await _recovered.IssueEventLeaseAsync(EventIssue(context, saved), default);
        Assert.Equal("LeaseIssued", issued.Outcome);
        await SqlAsync("""
            CREATE FUNCTION trade_proof.test_freeze_recovered_event_gate() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $$
            BEGIN UPDATE trade_proof.progress_cutover_operation SET phase='Frozen' WHERE id=1; RETURN NEW; END $$;
            CREATE TRIGGER test_freeze_recovered_event_gate BEFORE INSERT ON trade_proof.reward_event_result
            FOR EACH ROW EXECUTE FUNCTION trade_proof.test_freeze_recovered_event_gate();
            """);

        LifecycleRecoveryEventResponse unavailable = await _recovered.SubmitEventAsync(
            EventSubmit(context, saved, issued.Lease!), default);
        Assert.Equal("Unavailable", unavailable.Outcome);
        Assert.False(unavailable.Recorded);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal(0L, await NumberAsync("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal("Completed", await TextAsync("SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
    }

    [Fact]
    public async Task ZoneVisitedRequiresTheExactOriginalTransferCorrelation()
    {
        RecoveryContext initial = await CreateAsync("recovered-visit-initial", 280, withPermit: false, recordGather: false);
        Assert.Equal("InvalidInput", (await _recovered.IssueEventLeaseAsync(
            EventIssue(initial, VisitEventBytes(initial, Id(299), 1)), default)).Outcome);

        RecoveryContext transfer = await CreateAsync("recovered-visit-transfer", 800, withPermit: false,
            recordGather: false, transferAdmission: true);
        LifecycleRecoveryEventResponse exact = await _recovered.IssueEventLeaseAsync(
            EventIssue(transfer, VisitEventBytes(transfer, transfer.C2.TransferId, 1)), default);
        Assert.Equal("LeaseIssued", exact.Outcome);
        Assert.Equal("InvalidInput", (await _recovered.IssueEventLeaseAsync(
            EventIssue(transfer, VisitEventBytes(transfer, Id(899), 1)), default)).Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GatherQueryIsReadOnlyAndReturnsOnlyTheStoredDisposition(bool recordGather)
    {
        RecoveryContext context = await CreateAsync("recovered-gather-" + recordGather, recordGather ? 300 : 400,
            withPermit: true, recordGather: recordGather);
        LifecycleRecoveryGatherLeaseIssueRequest issue = GatherIssue(context);
        LifecycleRecoveryGatherResponse issued = await _recovered.IssueGatherLeaseAsync(issue, default);
        Assert.Equal("LeaseIssued", issued.Outcome);
        Assert.NotNull(issued.Lease);
        Assert.Equal("InvalidLease", (await _otherRecovered.QueryGatherAsync(
            GatherQuery(context, issued.Lease!), default)).Outcome);
        LifecycleRecoveryGatherResponse reissued = await _otherRecovered.IssueGatherLeaseAsync(issue, default);
        Assert.Equal("LeaseIssued", reissued.Outcome);
        Assert.NotNull(reissued.Lease);
        LifecycleRecoveryGatherResponse restarted = await _otherRecovered.QueryGatherAsync(
            GatherQuery(context, reissued.Lease!), default);
        Assert.Equal(recordGather ? "Recorded" : "NotRecorded", restarted.Outcome);
        AssertGatherIdentity(context, restarted);
        long revisionBefore = await NumberAsync("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", ("u", context.User));
        long sequenceBefore = await NumberAsync("SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e;",
            ("u", context.User), ("e", context.Command.CommandEpoch));

        NormalProgressLifecycleRecoveredGatherQuery query = GatherQuery(context, issued.Lease!);
        LifecycleRecoveryGatherResponse result = await _recovered.QueryGatherAsync(query, default);
        Assert.Equal(recordGather ? "Recorded" : "NotRecorded", result.Outcome);
        Assert.Equal(recordGather ? "UnknownItem" : string.Empty, result.RecordedOutcome);
        AssertGatherIdentity(context, result);
        Assert.Equal(revisionBefore, await NumberAsync("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal(sequenceBefore, await NumberAsync("SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e;",
            ("u", context.User), ("e", context.Command.CommandEpoch)));

        NormalProgressRecordedQueryRequest ordinary8A = new()
        {
            UserId=context.User,CurrentSessionEpoch=context.C2.SessionEpoch,CurrentAuthSessionId=context.C2.AuthSessionId,
            CurrentConsumerEpoch=context.C2.ConsumerEpoch+1,CurrentConsumerClaimId=Id((recordGather?300:400)+3),
            CurrentGatewayInstanceId="gateway-recovery",CurrentRoutingOwnerFencingToken=2,
            OriginalSessionEpoch=context.C2.SessionEpoch,OriginalAuthSessionId=context.C2.AuthSessionId,
            OriginalConsumerEpoch=context.C2.ConsumerEpoch,OriginalConsumerClaimId=context.C2.ConsumerClaimId,
            OriginalGatewayInstanceId=context.C2.GatewayInstanceId,OriginalRoutingOwnerFencingToken=context.C2.RoutingOwnerFencingToken,
            Command=Clone(context.Command),
        };
        Assert.Equal("ConsumerSuperseded", (await _normal.ReplayRecordedAsync(ordinary8A, default)).Outcome);
    }

    [Fact]
    public async Task GatherLeaseRejectsPermitIdentityAndTransportSubstitution()
    {
        RecoveryContext context = await CreateAsync("recovered-gather-conflict", 500, withPermit: true, recordGather: false);
        LifecycleRecoveryGatherResponse issued = await _recovered.IssueGatherLeaseAsync(GatherIssue(context), default);
        NormalProgressLifecycleRecoveredGatherQuery changedIdentity = GatherQuery(context, issued.Lease!);
        changedIdentity.Lease.CommandInputHash = new string('f', 64);
        Assert.Equal("InvalidLease", (await _recovered.QueryGatherAsync(changedIdentity, default)).Outcome);
        NormalProgressLifecycleRecoveredGatherQuery changedPeer = GatherQuery(context, issued.Lease!);
        changedPeer.CurrentTransport.ZoneRegistrationReference = Id(999);
        Assert.Equal("InvalidLease", (await _recovered.QueryGatherAsync(changedPeer, default)).Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;", ("u", context.User)));
    }

    [Fact]
    public async Task GatherIdentityOnlyQueryReportsStoredHashConflictWithoutMutation()
    {
        RecoveryContext context = await CreateAsync("recovered-gather-stored-conflict", 550, withPermit: true, recordGather: true);
        LifecycleRecoveryGatherResponse issued = await _recovered.IssueGatherLeaseAsync(GatherIssue(context), default);
        Assert.Equal("LeaseIssued", issued.Outcome);
        await SqlAsync("UPDATE trade_proof.normal_command_result SET input_hash=repeat('f',64) WHERE user_id=@u AND epoch=@e AND sequence=@s;",
            ("u", context.User), ("e", context.Command.CommandEpoch), ("s", context.Command.Sequence));
        long revisionBefore = await NumberAsync("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", ("u", context.User));
        long sequenceBefore = await NumberAsync("SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e;",
            ("u", context.User), ("e", context.Command.CommandEpoch));

        LifecycleRecoveryGatherResponse result = await _recovered.QueryGatherAsync(GatherQuery(context, issued.Lease!), default);

        Assert.Equal("IdempotencyConflict", result.Outcome);
        AssertGatherIdentity(context, result);
        Assert.Equal(revisionBefore, await NumberAsync("SELECT progress_revision FROM trade_proof.player_root WHERE user_id=@u;", ("u", context.User)));
        Assert.Equal(sequenceBefore, await NumberAsync("SELECT last_sequence FROM trade_proof.command_epoch WHERE user_id=@u AND epoch=@e;",
            ("u", context.User), ("e", context.Command.CommandEpoch)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GatherQueryAndOldPostSerializeOnTheDatabaseUserLock(bool queryFirst)
    {
        RecoveryContext context = await CreateAsync("recovered-gather-race-" + queryFirst, queryFirst ? 600 : 700,
            withPermit: true, recordGather: false);
        LifecycleRecoveryGatherResponse issued = await _recovered.IssueGatherLeaseAsync(GatherIssue(context), default);
        NormalProgressLifecycleRecoveredGatherQuery query = GatherQuery(context, issued.Lease!);
        NormalProgressCommandEnvelope oldPost = new()
        {
            ProtocolVersion=2,UserId=context.User,SessionEpoch=context.C2.SessionEpoch,AuthSessionId=context.C2.AuthSessionId,
            ConsumerEpoch=context.C2.ConsumerEpoch,ConsumerClaimId=context.C2.ConsumerClaimId,
            GatewayInstanceId=context.C2.GatewayInstanceId,RoutingOwnerFencingToken=context.C2.RoutingOwnerFencingToken,
            Command=Clone(context.Command),
        };
        await using NpgsqlConnection blocker = await _database.OpenConnectionAsync(default);
        await using NpgsqlTransaction held = await blocker.BeginTransactionAsync();
        string blockedTable = queryFirst ? "player_lifecycle_recovery_claim" : "player_root";
        await using (NpgsqlCommand hold = new($"SELECT 1 FROM trade_proof.{blockedTable} WHERE user_id=@u FOR UPDATE;", blocker, held))
        {
            hold.Parameters.AddWithValue("u", context.User);
            Assert.NotNull(await hold.ExecuteScalarAsync());
        }
        (long baseGranted, long baseWaiting) = await AdvisoryCountsAsync();
        Task<LifecycleRecoveryGatherResponse>? queryTask = null;
        Task<NormalProgressResponse>? postTask = null;
        if (queryFirst) queryTask = _recovered.QueryGatherAsync(query, default);
        else postTask = _normalOther.ExecuteAsync(oldPost, default);
        await WaitForAdvisoryAsync(granted => granted > baseGranted);
        if (queryFirst) postTask = _normalOther.ExecuteAsync(oldPost, default);
        else queryTask = _recovered.QueryGatherAsync(query, default);
        await WaitForAdvisoryAsync((_, waiting) => waiting > baseWaiting);
        await held.CommitAsync();
        LifecycleRecoveryGatherResponse recovered = await queryTask!;
        NormalProgressResponse old = await postTask!;
        Assert.Equal("NotRecorded", recovered.Outcome);
        Assert.Equal("ConsumerSuperseded", old.Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.normal_command_result WHERE user_id=@u;", ("u", context.User)));
    }

    private async Task<RecoveryContext> CreateAsync(string user, int offset, bool withPermit, bool recordGather,
        bool transferAdmission = false)
    {
        string auth=Id(offset+1),originalClaim=Id(offset+2),currentClaim=Id(offset+3);
        NormalSessionRequest registration = Registration(user, auth, originalClaim, "gateway-original", 1);
        NormalSessionResponse original = await _normal.RegisterSessionAsync(registration, default);
        Assert.Equal("Ok", original.Outcome);
        ZoneLifecycleFullC2 c2 = new(2, "auth-v3:"+auth, user, auth, original.SessionEpoch, original.ConsumerEpoch,
            originalClaim, "gateway-original", 1, Id(offset+6), Id(offset+7), " Recovered Zone ", 1,
            Id(offset+8), transferAdmission ? "Transfer" : "Initial", transferAdmission ? Id(offset+13) : string.Empty);
        ZonePlacementRequest placement = Placement(c2);
        Assert.Equal("Ok", (await _placements.PrepareAsync(placement, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(placement, default)).Outcome);
        NormalProgressCommand command = new()
        {
            CommandEpoch=original.CommandEpoch,Sequence=1,ExpectedProgressRevision=0,Operation="Gather",GatherNodeId="forest-tree",
        };
        if (recordGather)
        {
            NormalProgressResponse response = await _normal.ExecuteAsync(new()
            {
                ProtocolVersion=2,
                UserId=user,SessionEpoch=original.SessionEpoch,AuthSessionId=auth,ConsumerEpoch=original.ConsumerEpoch,
                ConsumerClaimId=originalClaim,GatewayInstanceId="gateway-original",RoutingOwnerFencingToken=1,
                Command=Clone(command),
            }, default);
            Assert.True(response.Recorded);
            Assert.Equal("UnknownItem", response.Outcome);
        }
        NormalSessionRequest currentRegistration = Registration(user, auth, currentClaim, "gateway-recovery", 2);
        NormalSessionResponse current = await _normal.RegisterSessionAsync(currentRegistration, default);
        Assert.Equal("Ok", current.Outcome);
        string recovery=Id(offset+4),retirement=Id(offset+5);
        ZoneLifecyclePlacementIdentity identity = c2.PlacementIdentity();
        ZoneLifecycleGatherPermit? permit = withPermit
            ? new ZoneLifecycleGatherPermit(c2, Id(offset+9), command.CommandEpoch, command.Sequence, "Gather",
                NormalProgressCommandHash.Compute(command), 512)
            : null;
        ZoneLifecycleAuthorityRecord record = new(2,ZoneLifecycleAuthorityRole.Main,ZoneLifecycleAuthorityPhase.Draining,
            withPermit?ZoneLifecyclePermitPhase.Granted:ZoneLifecyclePermitPhase.None,ZoneLifecycleOperationIntent.Close,
            ZoneLifecycleRecoveryAction.RecoveryClose,c2,new(identity,ZoneLifecycleLeaseMode.Recovery,9),
            new(identity,ZoneLifecycleOutboxSealState.Open,1,0,-1),new(recovery,retirement),null!,permit!);
        LifecycleRecoveryCurrentAuthority owner = new()
        { GatewayInstanceId="gateway-recovery",RoutingOwnerFencingToken=2,ZoneRegistrationValidated=true,RecoveryLeaseValidated=true,RedisOwnershipValidated=true };
        LifecycleRecoveryResponse created = await _claims.CreateAsync(new()
        {
            UserId=user,OriginalAuthorityKey=LifecycleRecoveryOriginalAuthorityKey.Compute(c2),AuthorityRecord=Encode(record),
            CurrentOrdinaryConsumerExpected=new()
            {
                SessionEpoch=current.SessionEpoch,AuthSessionId=auth,ConsumerEpoch=current.ConsumerEpoch,
                ConsumerClaimId=currentClaim,GatewayInstanceId="gateway-recovery",RoutingOwnerFencingToken=2,
            },CurrentRecoveryAuthority=owner,
        },default);
        Assert.Equal("Ok",created.Outcome);
        LifecycleRecoveryTransportEvidence transport = new()
        {
            GatewayInstanceId="gateway-recovery",RoutingOwnerFencingToken=2,ZoneRegistrationReference=Id(offset+10),
            ZoneConnectionAttempt=3,ZoneId=c2.ZoneId,ZoneName=c2.ZoneName,ZoneGeneration=3,GatewayHostGeneration=4,
            RecoveryLeaseHolderId=Guid.Parse(Id(offset+11)).ToString("N"),RecoveryLeaseRequestId=Guid.Parse(Id(offset+12)).ToString("N"),
            RecoveryLeaseZoneId=c2.ZoneId,RecoveryLeaseRuntimeGeneration=1,RecoveryLeaseUserId=user,
            RecoveryLeaseSessionEpoch=c2.SessionEpoch,RecoveryLeasePlacementId=c2.PlacementId,RecoveryLeaseMode="Recovery",
            RecoveryLeaseFencingToken=10,RecoveryLeaseExpiresUnixMilliseconds=DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
            CurrentPeerValidated=true,CurrentZoneRegistrationValidated=true,CurrentRecoveryLeaseValidated=true,
        };
        return new(user,c2,record,created.Claim!,owner,transport,command);
    }

    private static ZoneLifecycleAuthorityRecord EventDescendant(ZoneLifecycleAuthorityRecord record) => new(
        record.Generation+1,record.Role,record.Phase,record.PermitPhase,record.OperationIntent,record.RecoveryAction,
        record.OriginalC2,record.OriginalLease,new(record.Outbox.Identity,record.Outbox.SealState,2,0,-1),
        record.Correlations,record.Receipt,record.LatestPermit,record.Handoff);

    private static LifecycleRecoveryEventLeaseIssueRequest EventIssue(RecoveryContext c, byte[] bytes) => new()
    { ExpectedClaim=Clone(c.Claim),CurrentAuthorityRecord=Encode(c.Record),CurrentRecoveryAuthority=Clone(c.Owner),CurrentTransport=Clone(c.Transport),SavedEventBytes=bytes.ToArray() };
    private static LifecycleRecoveryEventSubmitRequest EventSubmit(RecoveryContext c, byte[] bytes, RecoveredZoneEventIngressLease lease) => new()
    { ExpectedClaim=Clone(c.Claim),CurrentAuthorityRecord=Encode(c.Record),CurrentRecoveryAuthority=Clone(c.Owner),CurrentTransport=Clone(c.Transport),Lease=Clone(lease),SavedEventBytes=bytes.ToArray() };
    private static LifecycleRecoveryGatherLeaseIssueRequest GatherIssue(RecoveryContext c) => new()
    { ExpectedClaim=Clone(c.Claim),CurrentAuthorityRecord=Encode(c.Record),CurrentRecoveryAuthority=Clone(c.Owner),CurrentTransport=Clone(c.Transport) };
    private static NormalProgressLifecycleRecoveredGatherQuery GatherQuery(RecoveryContext c, RecoveredGatherLifecycleLease lease) => new()
    { ExpectedClaim=Clone(c.Claim),CurrentAuthorityRecord=Encode(c.Record),CurrentRecoveryAuthority=Clone(c.Owner),CurrentTransport=Clone(c.Transport),Lease=Clone(lease) };
    private static void AssertGatherIdentity(RecoveryContext c, LifecycleRecoveryGatherResponse result)
    {
        ZoneLifecycleGatherPermit permit = c.Record.LatestPermit!;
        Assert.Equal(permit.PermitId, result.PermitId);
        Assert.Equal(permit.CommandEpoch, result.CommandEpoch);
        Assert.Equal(permit.Sequence, result.Sequence);
        Assert.Equal(permit.CommandInputHash, result.CommandInputHash);
    }

    private static byte[] EventBytes(RecoveryContext c, string eventId, long sequence, string enemy)
    {
        using MemoryStream s = new(); Write32(s,0x5A504556);s.WriteByte(1);Write32(s,2);s.WriteByte(1);
        Write(s,eventId);Write(s,c.User);Write64(s,c.C2.SessionEpoch);Write(s,c.C2.PlacementId);
        Write64(s,sequence);Write(s,c.C2.ZoneId);Write(s,string.Empty);Write(s,enemy);return s.ToArray();
    }
    private static byte[] VisitEventBytes(RecoveryContext c, string transferId, long sequence)
    {
        using MemoryStream s = new(); Write32(s,0x5A504556);s.WriteByte(1);Write32(s,2);s.WriteByte(2);
        Write(s,transferId);Write(s,c.User);Write64(s,c.C2.SessionEpoch);Write(s,c.C2.PlacementId);
        Write64(s,sequence);Write(s,c.C2.ZoneId);Write(s,transferId);Write(s,string.Empty);return s.ToArray();
    }
    private static void Write(Stream s,string value){byte[] b=Encoding.UTF8.GetBytes(value);Write32(s,b.Length);s.Write(b);}
    private static void Write32(Stream s,int value){Span<byte>b=stackalloc byte[4];BinaryPrimitives.WriteInt32BigEndian(b,value);s.Write(b);}
    private static void Write64(Stream s,long value){Span<byte>b=stackalloc byte[8];BinaryPrimitives.WriteInt64BigEndian(b,value);s.Write(b);}
    private static NormalSessionRequest Registration(string user,string auth,string claim,string gateway,long token)=>new()
    {ProtocolVersion=2,UserId=user,AuthSessionId=auth,ConsumerClaimId=claim,GatewayInstanceId=gateway,RoutingOwnerFencingToken=token};
    private static ZonePlacementRequest Placement(ZoneLifecycleFullC2 c)=>new()
    {ProtocolVersion=2,UserId=c.UserId,SessionEpoch=c.SessionEpoch,AuthSessionId=c.AuthSessionId,ConsumerEpoch=c.ConsumerEpoch,ConsumerClaimId=c.ConsumerClaimId,GatewayInstanceId=c.GatewayInstanceId,RoutingOwnerFencingToken=c.RoutingOwnerFencingToken,PlacementId=c.PlacementId,ZoneId=c.ZoneId,ZoneName=c.ZoneName};
    private static byte[] Encode(ZoneLifecycleAuthorityRecord record)=>ZoneLifecycleAuthorityCodec.Encode(record);
    private static T Clone<T>(T value)=>JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private static string Id(int value)=>new Guid(value,0,0,new byte[8]).ToString("D");
    private async Task<long> NumberAsync(string sql,params (string Name,object Value)[] values)
    {
        await using NpgsqlConnection c=await _database.OpenConnectionAsync(default);await using NpgsqlCommand q=new(sql,c);
        foreach((string n,object v)in values)q.Parameters.AddWithValue(n,v);return Assert.IsType<long>(await q.ExecuteScalarAsync());
    }
    private async Task<string> TextAsync(string sql)
    {
        await using NpgsqlConnection c=await _database.OpenConnectionAsync(default);await using NpgsqlCommand q=new(sql,c);
        return Assert.IsType<string>(await q.ExecuteScalarAsync());
    }
    private async Task SqlAsync(string sql, params (string Name, object Value)[] values)
    {
        await using NpgsqlConnection c=await _database.OpenConnectionAsync(default);await using NpgsqlCommand q=new(sql,c);
        foreach ((string n, object v) in values) q.Parameters.AddWithValue(n, v);
        await q.ExecuteNonQueryAsync();
    }
    private async Task<(long Granted,long Waiting)> AdvisoryCountsAsync()
    {
        await using NpgsqlConnection c=await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand q=new("SELECT count(*) FILTER (WHERE granted),count(*) FILTER (WHERE NOT granted) FROM pg_catalog.pg_locks WHERE locktype='advisory';",c);
        await using NpgsqlDataReader r=await q.ExecuteReaderAsync();Assert.True(await r.ReadAsync());return(r.GetInt64(0),r.GetInt64(1));
    }
    private async Task WaitForAdvisoryAsync(Func<long,bool> predicate) =>
        await WaitForAdvisoryAsync((granted,_)=>predicate(granted));
    private async Task WaitForAdvisoryAsync(Func<long,long,bool> predicate)
    {
        // hosted CI runner は手元の 5 倍ほど遅く、advisory lock の待ち行列が 10 秒では観測できないことがある。
        // 期限は「観測できる」ことだけを保証すればよいので余裕を持たせる。
        using CancellationTokenSource timeout=new(TimeSpan.FromSeconds(60));
        while(true)
        {
            (long granted,long waiting)=await AdvisoryCountsAsync();
            if(predicate(granted,waiting))return;
            await Task.Delay(10,timeout.Token);
        }
    }
    private sealed record RecoveryContext(string User,ZoneLifecycleFullC2 C2,ZoneLifecycleAuthorityRecord Record,
        LifecycleRecoveryClaimLease Claim,LifecycleRecoveryCurrentAuthority Owner,LifecycleRecoveryTransportEvidence Transport,
        NormalProgressCommand Command);
}
