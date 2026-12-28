using GatewayServer;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.Trading;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class ProgressConsumerV2PostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private NormalProgressService _normal = null!;
    private ProgressInvalidationService _invalidations = null!;
    private ZonePlacementService _placements = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        _normal = new NormalProgressService(_database, new UserCommandDispatcher(), CanonicalCutoverFixture.EmptyCatalog());
        _invalidations = new ProgressInvalidationService(_database, new UserCommandDispatcher());
        _placements = new ZonePlacementService(_database, new UserCommandDispatcher());
    }
    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task CanonicalRegistrationFencesConsumersAndAuthorizesTheFullTuple()
    {
        string auth = "00000000-0000-0000-0000-000000000011";
        string firstClaim = "00000000-0000-0000-0000-000000000012";
        NormalSessionResponse first = await Register(auth, firstClaim, 7);
        Assert.Equal("Ok", first.Outcome); Assert.Equal(1, first.ConsumerEpoch); Assert.True(first.SessionEpoch > 0);

        NormalSessionResponse replay = await Register(auth, firstClaim, 7);
        Assert.Equal("Ok", replay.Outcome); Assert.Equal(first.SessionEpoch, replay.SessionEpoch); Assert.Equal(1, replay.ConsumerEpoch);
        Assert.Equal("ConsumerSuperseded", (await Register(auth, "00000000-0000-0000-0000-000000000013", 7)).Outcome);
        NormalSessionResponse takeover = await Register(auth, "00000000-0000-0000-0000-000000000013", 8);
        Assert.Equal("Ok", takeover.Outcome); Assert.Equal(2, takeover.ConsumerEpoch);

        Assert.Equal("ConsumerSuperseded", (await _invalidations.ReadAsync(Invalidation(auth, firstClaim, 1, 7), default)).Outcome);
        Assert.Equal("Ok", (await _invalidations.ReadAsync(Invalidation(auth, "00000000-0000-0000-0000-000000000013", 2, 8), default)).Outcome);
        Assert.Equal("Ok", (await Register("00000000-0000-0000-0000-000000000014", "00000000-0000-0000-0000-000000000015", 9)).Outcome);
        Assert.Equal("SessionExpired", (await Register(auth, "00000000-0000-0000-0000-000000000013", 10)).Outcome);
    }

    [Fact]
    public async Task PreparedCancelRequiresCurrentConsumerAndOnlyCancelsPrepared()
    {
        string auth = "00000000-0000-0000-0000-000000000021";
        string claim = "00000000-0000-0000-0000-000000000022";
        NormalSessionResponse session = await Register(auth, claim, 1);
        string placement = "00000000-0000-0000-0000-000000000023";
        var zone = Placement(session, placement, "zone-a", auth, claim, 1);
        Assert.Equal("Ok", (await _placements.PrepareAsync(zone, default)).Outcome);
        var cancel = new PreparedPlacementCancelRequest { UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = auth, ConsumerEpoch = 1, ConsumerClaimId = claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 1, PlacementId = placement, ZoneId = "zone-a" };
        Assert.Equal("Ok", (await _placements.CancelPreparedAsync(cancel, default)).Outcome);
        Assert.Equal("Ok", (await _placements.CancelPreparedAsync(cancel, default)).Outcome);
    }

    [Fact]
    public async Task InvalidationReadAndAckRejectEveryConsumerTupleDifferenceAndSnapshotIncludesPriorAck()
    {
        const string auth = "00000000-0000-0000-0000-000000000081";
        const string claim = "00000000-0000-0000-0000-000000000082";
        NormalSessionResponse session = await Register(auth, claim, 1);
        await Sql("UPDATE trade_proof.player_root SET progress_revision=4 WHERE user_id='alice'; INSERT INTO trade_proof.player_progress_outbox(outbox_id,user_id,progress_revision,event_kind) VALUES('00000000-0000-0000-0000-000000000083','alice',4,'ConsumerTest');");

        ProgressInvalidationRequest current = Invalidation(auth, claim, session.ConsumerEpoch, 1);
        current.SessionEpoch = session.SessionEpoch;
        ProgressInvalidationRequest[] rejectedRequests =
        [
            new() { ProtocolVersion=2, UserId="mallory", SessionEpoch=current.SessionEpoch, AuthSessionId=auth, ConsumerEpoch=1, ConsumerClaimId=claim, GatewayInstanceId="gateway-a", RoutingOwnerFencingToken=1 },
            new() { ProtocolVersion=2, UserId="alice", SessionEpoch=current.SessionEpoch + 1, AuthSessionId=auth, ConsumerEpoch=1, ConsumerClaimId=claim, GatewayInstanceId="gateway-a", RoutingOwnerFencingToken=1 },
            Invalidation("00000000-0000-0000-0000-000000000084", claim, 1, 1),
            Invalidation(auth, claim, 2, 1),
            Invalidation(auth, "00000000-0000-0000-0000-000000000085", 1, 1),
            new() { ProtocolVersion=2, UserId="alice", SessionEpoch=current.SessionEpoch, AuthSessionId=auth, ConsumerEpoch=1, ConsumerClaimId=claim, GatewayInstanceId="gateway-b", RoutingOwnerFencingToken=1 },
            Invalidation(auth, claim, 1, 2),
        ];
        foreach (ProgressInvalidationRequest rejected in rejectedRequests)
        {
            rejected.AckThroughRevision = 4;
            Assert.NotEqual("Ok", (await _invalidations.ReadAsync(rejected, default)).Outcome);
            Assert.NotEqual("Ok", (await _invalidations.AckAsync(rejected, default)).Outcome);
            Assert.Equal(0, await Long("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE user_id='alice' AND delivered_at IS NOT NULL;"));
        }

        Assert.Single((await _invalidations.ReadAsync(current, default)).Events);
        current.AckThroughRevision = 4;
        Assert.Equal("Ok", (await _invalidations.AckAsync(current, default)).Outcome);
        NormalSessionResponse takeover = await Register(auth, "00000000-0000-0000-0000-000000000086", 2);
        Assert.Equal(4, takeover.Player!.ProgressRevision);
        Assert.Equal(0, await Long("SELECT count(*) FROM trade_proof.player_progress_outbox WHERE user_id='alice' AND delivered_at IS NULL;"));
    }

    [Fact]
    public async Task PreparedCancelRejectsHistoricActiveSealedForeignAndEventResultWithoutSideEffects()
    {
        const string firstAuth = "00000000-0000-0000-0000-000000000091";
        const string firstClaim = "00000000-0000-0000-0000-000000000092";
        NormalSessionResponse first = await Register(firstAuth, firstClaim, 1);
        string historicId = "00000000-0000-0000-0000-000000000093";
        ZonePlacementRequest historic = Placement(first, historicId, "zone-historic");
        Assert.Equal("Ok", (await _placements.PrepareAsync(historic, default)).Outcome);
        PreparedPlacementCancelRequest historicCancel = Cancel(first, firstAuth, firstClaim, 1, historicId, "zone-historic");
        Assert.Equal("Ok", (await _placements.CancelPreparedAsync(historicCancel, default)).Outcome);
        Assert.NotEqual("Ok", (await _placements.CloseAsync(historic, 0, default)).Outcome);

        const string secondAuth = "00000000-0000-0000-0000-000000000094";
        const string secondClaim = "00000000-0000-0000-0000-000000000095";
        NormalSessionResponse current = await Register(secondAuth, secondClaim, 2);
        await AssertCancelRejectedAsync(Cancel(current, secondAuth, secondClaim, 2, historicId, "zone-historic"), historicId);

        string activeId = "00000000-0000-0000-0000-000000000096";
        ZonePlacementRequest active = Placement(current, activeId, "zone-active", secondAuth, secondClaim, 2);
        Assert.Equal("Ok", (await _placements.PrepareAsync(active, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(active, default)).Outcome);
        await AssertCancelRejectedAsync(Cancel(current, secondAuth, secondClaim, 2, activeId, "zone-active"), activeId);
        Assert.Equal("Ok", (await _placements.CloseAsync(active, 0, default)).Outcome);
        await AssertCancelRejectedAsync(Cancel(current, secondAuth, secondClaim, 2, activeId, "zone-active"), activeId);

        string foreignId = "00000000-0000-0000-0000-000000000097";
        Assert.Equal("Ok", (await _placements.PrepareAsync(Placement(current, foreignId, "zone-foreign", secondAuth, secondClaim, 2), default)).Outcome);
        await AssertCancelRejectedAsync(Cancel(current, secondAuth, secondClaim, 2, foreignId, "zone-other"), foreignId);

        string eventId = "00000000-0000-0000-0000-000000000098";
        ZonePlacementRequest eventPlacement = Placement(current, eventId, "zone-event", secondAuth, secondClaim, 2);
        Assert.Equal("Ok", (await _placements.PrepareAsync(eventPlacement, default)).Outcome);
        await Sql("INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version,placement_id,event_sequence) VALUES('00000000-0000-0000-0000-000000000099','alice','hash','Applied','{}','ZoneVisited','ProgressServerEventResponse',2,'" + eventId + "',1);");
        await AssertCancelRejectedAsync(Cancel(current, secondAuth, secondClaim, 2, eventId, "zone-event"), eventId);
    }

    [Fact]
    public async Task NewAuthIsRefusedWhileAPlacementIsOpen()
    {
        NormalSessionResponse session = await Register("00000000-0000-0000-0000-000000000031", "00000000-0000-0000-0000-000000000032", 1);
        Assert.Equal("Ok", session.Outcome);
        Assert.Equal("Ok", (await _placements.PrepareAsync(Placement(session, "00000000-0000-0000-0000-000000000033", "zone-a", "00000000-0000-0000-0000-000000000031", "00000000-0000-0000-0000-000000000032", 1), default)).Outcome);
        Assert.Equal("PlacementDrainRequired", (await Register("00000000-0000-0000-0000-000000000034", "00000000-0000-0000-0000-000000000035", 2)).Outcome);
    }

    [Fact]
    public async Task RecoveryPlacementHintRequiresOneExactActivePlacementAndRejectedDiscoveryRollsBackTheConsumerClaim()
    {
        const string auth = "00000000-0000-0000-0000-000000000301";
        const string firstClaim = "00000000-0000-0000-0000-000000000302";
        NormalSessionResponse first = await Register(auth, firstClaim, 1);
        Assert.Equal("Ok", first.Outcome);
        Assert.Null(first.RecoveryPlacementHint);

        string preparedId = "00000000-0000-0000-0000-000000000303";
        ZonePlacementRequest prepared = Placement(first, preparedId, "zone-prepared", auth, firstClaim, 1);
        Assert.Equal("Ok", (await _placements.PrepareAsync(prepared, default)).Outcome);
        Assert.Equal("PlacementDrainRequired", (await Register(auth, "00000000-0000-0000-0000-000000000304", 2)).Outcome);
        Assert.Equal(firstClaim, await Text("SELECT consumer_claim_id::text FROM trade_proof.player_progress_consumer WHERE user_id='alice';"));
        Assert.Equal("Ok", (await _placements.CancelPreparedAsync(Cancel(first, auth, firstClaim, 1, preparedId, "zone-prepared"), default)).Outcome);

        string activeId = "00000000-0000-0000-0000-000000000305";
        ZonePlacementRequest active = Placement(first, activeId, "zone-active", auth, firstClaim, 1);
        Assert.Equal("Ok", (await _placements.PrepareAsync(active, default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(active, default)).Outcome);
        const string secondClaim = "00000000-0000-0000-0000-000000000306";
        NormalSessionResponse second = await Register(auth, secondClaim, 2);
        Assert.Equal("Ok", second.Outcome);
        Assert.NotNull(second.RecoveryPlacementHint);
        Assert.Equal("Active", second.RecoveryPlacementHint!.State);
        Assert.Equal(activeId, second.RecoveryPlacementHint.PlacementId);
        Assert.Equal("zone-active", second.RecoveryPlacementHint.ZoneId);

        string boundaryName = new string('界', 42) + "ab";
        await Sql("UPDATE trade_proof.player_zone_placement SET zone_name='" + boundaryName + "' WHERE placement_id='" + activeId + "';");
        const string thirdClaim = "00000000-0000-0000-0000-000000000307";
        NormalSessionResponse third = await Register(auth, thirdClaim, 3);
        Assert.Equal("Ok", third.Outcome);
        Assert.Equal(boundaryName, third.RecoveryPlacementHint!.ZoneName);

        await Sql("UPDATE trade_proof.player_zone_placement SET zone_name='" + new string('界', 43) + "' WHERE placement_id='" + activeId + "';");
        Assert.Equal("PlacementDrainRequired", (await Register(auth, "00000000-0000-0000-0000-000000000308", 4)).Outcome);
        Assert.Equal(thirdClaim, await Text("SELECT consumer_claim_id::text FROM trade_proof.player_progress_consumer WHERE user_id='alice';"));

        await Sql("UPDATE trade_proof.player_zone_placement SET zone_name='zone-active' WHERE placement_id='" + activeId + "';");
        string extraId = "00000000-0000-0000-0000-000000000309";
        Assert.Equal("Ok", (await _placements.PrepareAsync(Placement(third, extraId, "zone-extra", auth, thirdClaim, 3), default)).Outcome);
        Assert.Equal("PlacementDrainRequired", (await Register(auth, "00000000-0000-0000-0000-000000000310", 4)).Outcome);
        Assert.Equal(thirdClaim, await Text("SELECT consumer_claim_id::text FROM trade_proof.player_progress_consumer WHERE user_id='alice';"));
    }

    [Fact]
    public async Task StoredCommandReplayRequiresTheCurrentConsumer()
    {
        string auth = "00000000-0000-0000-0000-000000000041";
        string firstClaim = "00000000-0000-0000-0000-000000000042";
        NormalSessionResponse session = await Register(auth, firstClaim, 1);
        NormalProgressCommandEnvelope first = Command(session, auth, firstClaim, 1, 0);
        NormalProgressResponse recorded = await _normal.ExecuteAsync(first, default);
        Assert.True(recorded.Recorded);
        string secondClaim = "00000000-0000-0000-0000-000000000043";
        NormalSessionResponse current = await Register(auth, secondClaim, 2);
        Assert.Equal("ConsumerSuperseded", (await _normal.ExecuteAsync(first, default)).Outcome);
        NormalProgressCommandEnvelope replay = Command(current, auth, secondClaim, 2, 0);
        Assert.Equal(recorded.Outcome, (await _normal.ExecuteAsync(replay, default)).Outcome);
        Assert.Equal("IdempotencyConflict", (await _normal.ExecuteAsync(Command(current, auth, secondClaim, 2, 1), default)).Outcome);
    }

    [Fact]
    public async Task CanonicalTradeRegistrationDoesNotMutateState()
    {
        TradeService trade = new(_database, new UserCommandDispatcher());
        SessionRegistrationResponse result = await trade.RegisterSessionAsync(new() { UserId = "alice", SessionId = "opaque" }, default);
        Assert.Equal("NormalSessionRequired", result.Response.Outcome);
    }

    [Fact]
    public async Task LegacyNullAuthPrefixCollisionFailsClosed()
    {
        const string auth = "00000000-0000-0000-0000-000000000051";
        await Sql("INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('alice',1); INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES('alice','auth-v3:" + auth + "',1);");
        Assert.Equal("SessionRegistrationConflict", (await Register(auth, "00000000-0000-0000-0000-000000000052", 1)).Outcome);
    }

    [Fact]
    public async Task SessionAndConsumerEpochOverflowFailWithoutMutation()
    {
        await Sql("INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('alice',9223372036854775807);");
        Assert.Equal("LimitExceeded", (await Register("00000000-0000-0000-0000-000000000061", "00000000-0000-0000-0000-000000000062", 1)).Outcome);
        await Sql("DELETE FROM trade_proof.player_root WHERE user_id='alice'; INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('alice',1); INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('alice','auth-v3:00000000-0000-0000-0000-000000000063',1,'00000000-0000-0000-0000-000000000063'); INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('alice',1,'00000000-0000-0000-0000-000000000063',9223372036854775807,'00000000-0000-0000-0000-000000000064','gateway-a',1);");
        Assert.Equal("ConsumerSuperseded", (await Register("00000000-0000-0000-0000-000000000063", "00000000-0000-0000-0000-000000000065", 2)).Outcome);
    }

    [Fact]
    public async Task ConsumerEpochHighWaterSurvivesDeletionRestartConcurrencyOverflowAndRollback()
    {
        NormalSessionResponse first = await Register("00000000-0000-0000-0000-000000000601", "00000000-0000-0000-0000-000000000602", 1);
        Assert.Equal(1, first.ConsumerEpoch);
        await Sql("DELETE FROM trade_proof.player_progress_consumer WHERE user_id='alice';");
        Assert.Equal(1L, await Long("SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id='alice';"));

        await _database.DisposeAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await _database.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(), default);
        _normal = new NormalProgressService(_database, new UserCommandDispatcher(), CanonicalCutoverFixture.EmptyCatalog());

        NormalSessionResponse reclaimed = await Register("00000000-0000-0000-0000-000000000603", "00000000-0000-0000-0000-000000000604", 2);
        Assert.Equal("Ok", reclaimed.Outcome); Assert.Equal(2, reclaimed.ConsumerEpoch);
        NormalSessionResponse exactReplay = await Register("00000000-0000-0000-0000-000000000603", "00000000-0000-0000-0000-000000000604", 2);
        Assert.Equal(2, exactReplay.ConsumerEpoch);
        Assert.Equal(2L, await Long("SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id='alice';"));

        await Sql("DELETE FROM trade_proof.player_progress_consumer WHERE user_id='alice';");
        var left = new NormalProgressService(_database, new UserCommandDispatcher(), CanonicalCutoverFixture.EmptyCatalog());
        var right = new NormalProgressService(_database, new UserCommandDispatcher(), CanonicalCutoverFixture.EmptyCatalog());
        Task<NormalSessionResponse> leftClaim = left.RegisterSessionAsync(new() { ProtocolVersion=2, UserId="alice", AuthSessionId="00000000-0000-0000-0000-000000000605", ConsumerClaimId="00000000-0000-0000-0000-000000000606", GatewayInstanceId="gateway-a", RoutingOwnerFencingToken=3 }, default);
        Task<NormalSessionResponse> rightClaim = right.RegisterSessionAsync(new() { ProtocolVersion=2, UserId="alice", AuthSessionId="00000000-0000-0000-0000-000000000607", ConsumerClaimId="00000000-0000-0000-0000-000000000608", GatewayInstanceId="gateway-a", RoutingOwnerFencingToken=4 }, default);
        NormalSessionResponse[] concurrent = await Task.WhenAll(leftClaim, rightClaim);
        Assert.Equal("Ok", concurrent[1].Outcome);
        Assert.True(concurrent[0].Outcome is "Ok" or "ConsumerSuperseded");
        long[] concurrentEpochs = concurrent.Where(result => result.Outcome == "Ok").Select(result => result.ConsumerEpoch).OrderBy(epoch => epoch).ToArray();
        Assert.True(concurrentEpochs.SequenceEqual([3]) || concurrentEpochs.SequenceEqual([3, 4]));
        Assert.Equal(concurrentEpochs.Length, concurrentEpochs.Distinct().Count());
        Assert.Equal(4L, await Long("SELECT routing_owner_fencing_token FROM trade_proof.player_progress_consumer WHERE user_id='alice';"));
        Assert.Equal(concurrentEpochs[^1], await Long("SELECT last_consumer_epoch FROM trade_proof.player_progress_consumer_epoch WHERE user_id='alice';"));

        await Sql("DELETE FROM trade_proof.player_progress_consumer WHERE user_id='alice'; UPDATE trade_proof.player_progress_consumer_epoch SET last_consumer_epoch=9223372036854775807 WHERE user_id='alice';");
        string before = await Text("SELECT session_epoch::text || '|' || (SELECT count(*)::text FROM trade_proof.session_registration WHERE user_id='alice') || '|' || last_consumer_epoch::text FROM trade_proof.player_root JOIN trade_proof.player_progress_consumer_epoch USING(user_id) WHERE user_id='alice';");
        Assert.Equal("ConsumerSuperseded", (await Register("00000000-0000-0000-0000-000000000609", "00000000-0000-0000-0000-000000000610", 5)).Outcome);
        Assert.Equal(before, await Text("SELECT session_epoch::text || '|' || (SELECT count(*)::text FROM trade_proof.session_registration WHERE user_id='alice') || '|' || last_consumer_epoch::text FROM trade_proof.player_root JOIN trade_proof.player_progress_consumer_epoch USING(user_id) WHERE user_id='alice';"));

        await Sql("ALTER TABLE trade_proof.command_epoch ADD CONSTRAINT consumer_epoch_rollback_test CHECK (false) NOT VALID;");
        NormalSessionResponse failedAfterAdvance = await _normal.RegisterSessionAsync(new() { ProtocolVersion=2, UserId="rollback-user", AuthSessionId="00000000-0000-0000-0000-000000000611", ConsumerClaimId="00000000-0000-0000-0000-000000000612", GatewayInstanceId="gateway-a", RoutingOwnerFencingToken=1 }, default);
        Assert.Equal("Unavailable", failedAfterAdvance.Outcome);
        Assert.Equal("0|0|0|0", await Text("SELECT (SELECT count(*)::text FROM trade_proof.player_root WHERE user_id='rollback-user') || '|' || (SELECT count(*)::text FROM trade_proof.session_registration WHERE user_id='rollback-user') || '|' || (SELECT count(*)::text FROM trade_proof.player_progress_consumer WHERE user_id='rollback-user') || '|' || (SELECT count(*)::text FROM trade_proof.player_progress_consumer_epoch WHERE user_id='rollback-user');"));
    }

    [Fact]
    public async Task SameTokenDifferenceAndNewAuthClaimRejectionRollback()
    {
        NormalSessionResponse first = await Register("00000000-0000-0000-0000-000000000071", "00000000-0000-0000-0000-000000000072", 2);
        Assert.Equal("ConsumerSuperseded", (await Register("00000000-0000-0000-0000-000000000071", "00000000-0000-0000-0000-000000000073", 2)).Outcome);
        NormalSessionResponse changedGateway = await _normal.RegisterSessionAsync(new() { ProtocolVersion=2, UserId="alice", AuthSessionId="00000000-0000-0000-0000-000000000071", ConsumerClaimId="00000000-0000-0000-0000-000000000072", GatewayInstanceId="gateway-b", RoutingOwnerFencingToken=2 }, default);
        Assert.Equal("ConsumerSuperseded", changedGateway.Outcome);
        Assert.Equal("ConsumerSuperseded", (await Register("00000000-0000-0000-0000-000000000074", "00000000-0000-0000-0000-000000000075", 2)).Outcome);
        Assert.Equal(first.SessionEpoch, await Long("SELECT session_epoch FROM trade_proof.player_root WHERE user_id='alice';"));
        Assert.Equal(0, await Long("SELECT count(*) FROM trade_proof.session_registration WHERE auth_session_id='00000000-0000-0000-0000-000000000074';"));
    }

    [Fact]
    public async Task OrphanCloseClosesZeroEventActivePlacementAndIsIdempotent()
    {
        const string auth = "00000000-0000-0000-0000-000000000801";
        const string claim = "00000000-0000-0000-0000-000000000802";
        NormalSessionResponse session = await Register(auth, claim, 1);
        Assert.Equal("Ok", session.Outcome);
        string activeId = "00000000-0000-0000-0000-000000000803";
        Assert.Equal("Ok", (await _placements.PrepareAsync(Placement(session, activeId, "zone-active", auth, claim, 1), default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(Placement(session, activeId, "zone-active", auth, claim, 1), default)).Outcome);

        Assert.Equal("Ok", (await _placements.OrphanCloseAsync(Orphan(session, auth, claim, 1, activeId, "zone-active", 600), default)).Outcome);
        Assert.Equal("Closed|0|PreparedCanceled", await Text("SELECT state || '|' || final_event_sequence || '|' || close_reason FROM trade_proof.player_zone_placement WHERE user_id='alice' AND placement_id='" + activeId + "';"));
        Assert.Equal("Ok", (await _placements.OrphanCloseAsync(Orphan(session, auth, claim, 1, activeId, "zone-active", 600), default)).Outcome);
    }

    [Fact]
    public async Task OrphanCloseRefusesEventsClaimsStaleConsumersAndWeakEvidence()
    {
        const string auth = "00000000-0000-0000-0000-000000000811";
        const string claim = "00000000-0000-0000-0000-000000000812";
        NormalSessionResponse session = await Register(auth, claim, 1);
        Assert.Equal("Ok", session.Outcome);
        string activeId = "00000000-0000-0000-0000-000000000813";
        Assert.Equal("Ok", (await _placements.PrepareAsync(Placement(session, activeId, "zone-active", auth, claim, 1), default)).Outcome);
        Assert.Equal("Ok", (await _placements.ActivateAsync(Placement(session, activeId, "zone-active", auth, claim, 1), default)).Outcome);

        await Sql("INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version,placement_id,event_sequence) VALUES('00000000-0000-0000-0000-000000000814','alice','hash','Applied','{}','ZoneVisited','ProgressServerEventResponse',2,'" + activeId + "',1);");
        Assert.Equal("RecoveryRequired", (await _placements.OrphanCloseAsync(Orphan(session, auth, claim, 1, activeId, "zone-active", 600), default)).Outcome);
        await Sql("DELETE FROM trade_proof.reward_event_result WHERE user_id='alice';");

        await Sql("INSERT INTO trade_proof.player_lifecycle_recovery_claim(user_id,recovery_id,original_authority_key,original_authority_sha256,original_auth_session_id,original_session_epoch,original_consumer_epoch,original_placement_id,original_zone_id,original_zone_name,recovery_epoch,gateway_instance_id,routing_owner_fencing_token,sidecar_generation,sidecar_sha256,main_phase,permit_phase,recovery_role,operation_intent,recovery_action,claim_version) VALUES('alice','00000000-0000-0000-0000-000000000815','k','aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','" + auth + "',1,1,'" + activeId + "','zone-active','zone-active',1,'gateway-a',2,1,'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb','LifecycleIntent','None','Main','None','None',1);");
        Assert.Equal("RecoveryRequired", (await _placements.OrphanCloseAsync(Orphan(session, auth, claim, 1, activeId, "zone-active", 600), default)).Outcome);
        await Sql("DELETE FROM trade_proof.player_lifecycle_recovery_claim WHERE user_id='alice';");

        await Sql("UPDATE trade_proof.player_progress_consumer SET routing_owner_fencing_token=5 WHERE user_id='alice';");
        Assert.Equal("ConsumerSuperseded", (await _placements.OrphanCloseAsync(Orphan(session, auth, claim, 1, activeId, "zone-active", 600), default)).Outcome);
        await Sql("UPDATE trade_proof.player_progress_consumer SET routing_owner_fencing_token=1 WHERE user_id='alice';");

        Assert.Equal("InvalidInput", (await _placements.OrphanCloseAsync(Orphan(session, auth, claim, 1, activeId, "zone-active", 299), default)).Outcome);
        OrphanPlacementCloseRequest wrongZone = Orphan(session, auth, claim, 1, activeId, "zone-other", 600);
        Assert.Equal("InvalidPlacement", (await _placements.OrphanCloseAsync(wrongZone, default)).Outcome);
        Assert.Equal("Active", await Text("SELECT state FROM trade_proof.player_zone_placement WHERE user_id='alice' AND placement_id='" + activeId + "';"));
    }

    private static OrphanPlacementCloseRequest Orphan(NormalSessionResponse session, string auth, string claim, long token, string placementId, string zoneId, long expiredSec) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = auth,
        ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = claim, GatewayInstanceId = "gateway-a",
        RoutingOwnerFencingToken = token, PlacementId = placementId, ZoneId = zoneId, ZoneName = zoneId,
        ZoneHeartbeatExpiredForSec = expiredSec,
    };

    private Task<NormalSessionResponse> Register(string auth, string claim, long token) => _normal.RegisterSessionAsync(new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionId = string.Empty, AuthSessionId = auth, ConsumerClaimId = claim,
        GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = token,
    }, default);
    private static ProgressInvalidationRequest Invalidation(string auth, string claim, long epoch, long token) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = 1, AuthSessionId = auth, ConsumerClaimId = claim,
        ConsumerEpoch = epoch, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = token,
    };
    private static ZonePlacementRequest Placement(NormalSessionResponse session, string placementId, string zoneId, string auth = "00000000-0000-0000-0000-000000000091", string claim = "00000000-0000-0000-0000-000000000092", long token = 1) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = auth, ConsumerEpoch = session.ConsumerEpoch,
        ConsumerClaimId = claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = token, PlacementId = placementId, ZoneId = zoneId, ZoneName = zoneId,
    };
    private static PreparedPlacementCancelRequest Cancel(NormalSessionResponse session, string auth, string claim, long token, string placementId, string zoneId) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = auth,
        ConsumerEpoch = session.ConsumerEpoch, ConsumerClaimId = claim, GatewayInstanceId = "gateway-a",
        RoutingOwnerFencingToken = token, PlacementId = placementId, ZoneId = zoneId,
    };
    private static NormalProgressCommandEnvelope Command(NormalSessionResponse session, string auth, string claim, long token, long count) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = session.SessionEpoch, AuthSessionId = auth, ConsumerEpoch = session.ConsumerEpoch,
        ConsumerClaimId = claim, GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = token,
        Command = new() { Operation = "UseItem", CommandEpoch = session.CommandEpoch, Sequence = 1, ExpectedProgressRevision = 0, SlotIndex = 0, Count = count },
    };
    private async Task Sql(string sql) { await using var c=await _database.OpenConnectionAsync(default); await using var q=new Npgsql.NpgsqlCommand(sql,c); await q.ExecuteNonQueryAsync(); }
    private async Task<long> Long(string sql) { await using var c=await _database.OpenConnectionAsync(default); await using var q=new Npgsql.NpgsqlCommand(sql,c); return (long)(await q.ExecuteScalarAsync())!; }
    private async Task<string> Text(string sql) { await using var c=await _database.OpenConnectionAsync(default); await using var q=new Npgsql.NpgsqlCommand(sql,c); return (string)(await q.ExecuteScalarAsync())!; }
    private async Task AssertCancelRejectedAsync(PreparedPlacementCancelRequest request, string placementId)
    {
        string before = await Text("SELECT session_epoch::text || '|' || state || '|' || coalesce(final_event_sequence::text,'') || '|' || coalesce(close_reason,'') || '|' || (SELECT count(*)::text FROM trade_proof.reward_event_result WHERE user_id='alice') || '|' || (SELECT count(*)::text FROM trade_proof.player_progress_outbox WHERE user_id='alice') || '|' || (SELECT progress_revision::text FROM trade_proof.player_root WHERE user_id='alice') FROM trade_proof.player_zone_placement WHERE user_id='alice' AND placement_id='" + placementId + "';");
        Assert.NotEqual("Ok", (await _placements.CancelPreparedAsync(request, default)).Outcome);
        Assert.Equal(before, await Text("SELECT session_epoch::text || '|' || state || '|' || coalesce(final_event_sequence::text,'') || '|' || coalesce(close_reason,'') || '|' || (SELECT count(*)::text FROM trade_proof.reward_event_result WHERE user_id='alice') || '|' || (SELECT count(*)::text FROM trade_proof.player_progress_outbox WHERE user_id='alice') || '|' || (SELECT progress_revision::text FROM trade_proof.player_root WHERE user_id='alice') FROM trade_proof.player_zone_placement WHERE user_id='alice' AND placement_id='" + placementId + "';"));
    }
}
