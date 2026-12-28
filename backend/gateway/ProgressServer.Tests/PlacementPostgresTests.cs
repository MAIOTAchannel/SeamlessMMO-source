using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class PlacementPostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private ZonePlacementService _service = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _database = new ProgressDatabase(_postgres.GetConnectionString());
        await CanonicalCutoverFixture.BootstrapAsync(_database, _postgres.GetConnectionString());
        await CanonicalCutoverFixture.ReadyAsync(_database);
        _service = new ZonePlacementService(_database, new UserCommandDispatcher());
        await SqlAsync("INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('alice',7); INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('alice','auth-v3:00000000-0000-0000-0000-000000000101',7,'00000000-0000-0000-0000-000000000101'); INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('alice',7,'00000000-0000-0000-0000-000000000101',1,'00000000-0000-0000-0000-000000000102','gateway-a',1);");
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task CutoverReadDoesNotWaitForAnImporterHoldingTheStateRow()
    {
        await SqlAsync("UPDATE trade_proof.progress_cutover_state SET state='Legacy',source_manifest_sha256=NULL;");
        await using NpgsqlConnection importer = await _database.OpenConnectionAsync(default);
        await using NpgsqlTransaction transaction = await importer.BeginTransactionAsync();
        await using NpgsqlCommand importing = new("UPDATE trade_proof.progress_cutover_state SET state='Importing',source_manifest_sha256=repeat('a',64) WHERE id=1;", importer, transaction);
        await importing.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.Equal("Unavailable", (await _service.PrepareAsync(Request(Guid.NewGuid().ToString()), timeout.Token)).Outcome);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task PrepareActivateAndCloseReplayWithoutChangingThePlacement()
    {
        string placementId = Guid.NewGuid().ToString();
        ZonePlacementRequest request = Request(placementId);

        Assert.Equal("Ok", (await _service.PrepareAsync(request, default)).Outcome);
        Assert.Equal("Ok", (await _service.PrepareAsync(request, default)).Outcome);
        Assert.Equal("Ok", (await _service.ActivateAsync(request, default)).Outcome);
        Assert.Equal("Ok", (await _service.ActivateAsync(request, default)).Outcome);
        Assert.Equal("Ok", (await _service.CloseAsync(request, 4, default)).Outcome);
        Assert.Equal("Ok", (await _service.CloseAsync(request, 4, default)).Outcome);
        Assert.Equal("Ok", (await _service.PrepareAsync(request, default)).Outcome);
        Assert.Equal("Ok", (await _service.ActivateAsync(request, default)).Outcome);

        Assert.Equal("Closed", await ScalarAsync("SELECT state FROM trade_proof.player_zone_placement WHERE user_id='alice';"));
        Assert.Equal(4L, await NumberAsync("SELECT final_event_sequence FROM trade_proof.player_zone_placement WHERE user_id='alice';"));
    }

    [Fact]
    public async Task ClosedPlacementRejectsFinalSequenceChange()
    {
        string placementId = Guid.NewGuid().ToString();
        ZonePlacementRequest request = Request(placementId);
        await PrepareAndActivateAsync(request);
        Assert.Equal("Ok", (await _service.CloseAsync(request, 8, default)).Outcome);

        Assert.Equal("IdempotencyConflict", (await _service.CloseAsync(request, 9, default)).Outcome);
        Assert.Equal(8L, await NumberAsync("SELECT final_event_sequence FROM trade_proof.player_zone_placement WHERE user_id='alice';"));
    }

    [Fact]
    public async Task CloseAndSwitchCannotSealBeforeAnAppliedPlacementEvent()
    {
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString(), "zone-a", "Forest of Dawn");
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        await PrepareAndActivateAsync(source);
        Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);
        await SqlAsync($"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version,placement_id,event_sequence) VALUES('{Guid.NewGuid()}','alice','hash','Applied','{{}}','EnemyKilled','ProgressServerEventResponse',2,'{source.PlacementId}',6);");

        Assert.Equal("FinalSequenceTooLow", (await _service.CloseAsync(source, 5, default)).Outcome);
        Assert.Equal("Active", await PlacementStateAsync(source.PlacementId));
        Assert.Equal("FinalSequenceTooLow", (await _service.SwitchAsync(Switch(source, destination, 5), default)).Outcome);
        Assert.Equal("Active", await PlacementStateAsync(source.PlacementId));
        Assert.Equal("Prepared", await PlacementStateAsync(destination.PlacementId));
        Assert.Equal("Ok", (await _service.SwitchAsync(Switch(source, destination, 6), default)).Outcome);
    }

    [Fact]
    public async Task FreezesMutablePlacementRequestsBeforeQueueing()
    {
        string originalId = Guid.NewGuid().ToString();
        ZonePlacementRequest mutable = Request(originalId, "zone-a", "Forest of Dawn");
        Task<ZonePlacementResponse> pending = _service.PrepareAsync(mutable, default);
        mutable.UserId = "mallory";
        mutable.SessionEpoch = 8;
        mutable.PlacementId = Guid.NewGuid().ToString();
        mutable.ZoneId = "zone-b";
        mutable.ZoneName = "Town Square";

        Assert.Equal("Ok", (await pending).Outcome);
        Assert.Equal("zone-a", await ScalarAsync($"SELECT zone_id FROM trade_proof.player_zone_placement WHERE placement_id='{originalId}';"));
        Assert.Equal("Forest of Dawn", await ScalarAsync($"SELECT zone_name FROM trade_proof.player_zone_placement WHERE placement_id='{originalId}';"));
    }

    [Theory]
    [InlineData("auth")]
    [InlineData("consumerEpoch")]
    [InlineData("claim")]
    [InlineData("gateway")]
    [InlineData("token")]
    public async Task EachConsumerValueMustMatchTheCurrentOwnerBeforePlacementMutation(string field)
    {
        ZonePlacementRequest request = Request(Guid.NewGuid().ToString());
        switch (field)
        {
            case "auth": request.AuthSessionId = "00000000-0000-0000-0000-000000000103"; break;
            case "consumerEpoch": request.ConsumerEpoch = 2; break;
            case "claim": request.ConsumerClaimId = "00000000-0000-0000-0000-000000000103"; break;
            case "gateway": request.GatewayInstanceId = "gateway-b"; break;
            case "token": request.RoutingOwnerFencingToken = 2; break;
        }
        Assert.Equal("ConsumerSuperseded", (await _service.PrepareAsync(request, default)).Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_placement;"));
    }

    [Fact]
    public async Task SwitchRejectsDifferingNestedConsumerTupleWithoutChangingRows()
    {
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString());
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        await PrepareAndActivateAsync(source);
        Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);
        destination.ConsumerClaimId = "00000000-0000-0000-0000-000000000103";
        Assert.Equal("InvalidInput", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
        Assert.Equal("Active", await PlacementStateAsync(source.PlacementId));
        Assert.Equal("Prepared", await PlacementStateAsync(destination.PlacementId));
    }

    [Fact]
    public async Task RewardReplayRowsOnlyAllowTheDeclaredV1AndV2Shapes()
    {
        string validV1 = $"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload) VALUES('{Guid.NewGuid()}','alice','hash','Applied','{{}}');";
        await SqlAsync(validV1);
        string placementId = Guid.NewGuid().ToString();
        string validV2 = $"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version,placement_id,event_sequence) VALUES('{Guid.NewGuid()}','alice','hash','Applied','{{}}','ZoneVisited','ProgressServerEventResponse',2,'{placementId}',1);";
        await SqlAsync(validV2);

        await Assert.ThrowsAsync<PostgresException>(() => SqlAsync($"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version) VALUES('{Guid.NewGuid()}','alice','hash','Applied','{{}}','EnemyKilled','ProgressServerEventResponse',2);"));
        await Assert.ThrowsAsync<PostgresException>(() => SqlAsync($"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,placement_id,event_sequence) VALUES('{Guid.NewGuid()}','alice','hash','Applied','{{}}','{Guid.NewGuid()}',1);"));
        await Assert.ThrowsAsync<PostgresException>(() => SqlAsync($"INSERT INTO trade_proof.reward_event_result(event_id,user_id,input_hash,outcome,payload,event_kind,response_kind,response_version,placement_id,event_sequence) VALUES('{Guid.NewGuid()}','alice','hash','Applied','{{}}','Other','ProgressServerEventResponse',2,'{Guid.NewGuid()}',1);"));
    }

    [Theory]
    [InlineData("Legacy")]
    [InlineData("Importing")]
    public async Task CutoverMustBeReadyBeforeEveryPlacementMutation(string state)
    {
        await SqlAsync($"UPDATE trade_proof.progress_cutover_state SET state='{state}',source_manifest_sha256={(state == "Legacy" ? "NULL" : "repeat('a',64)")} WHERE id=1;");
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString());
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");

        Assert.Equal("Unavailable", (await _service.PrepareAsync(source, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.ActivateAsync(source, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.CloseAsync(source, 0, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_placement;"));
    }

    [Fact]
    public async Task ReadyWithoutCompletedOperationCannotMutatePlacements()
    {
        await SqlAsync("UPDATE trade_proof.progress_cutover_operation SET phase='RecoveryRequired';");
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString());
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        Assert.Equal("Unavailable", (await _service.PrepareAsync(source, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.ActivateAsync(source, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.CloseAsync(source, 0, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_placement;"));
    }

    [Fact]
    public async Task MissingCutoverStateIsUnavailableAndDoesNotRegisterAPlacement()
    {
        await SqlAsync("DROP TABLE trade_proof.progress_cutover_state;");
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString());
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        Assert.Equal("Unavailable", (await _service.PrepareAsync(source, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.ActivateAsync(source, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.CloseAsync(source, 0, default)).Outcome);
        Assert.Equal("Unavailable", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_placement;"));
    }

    [Fact]
    public async Task RejectsAnotherSessionAndAChangedServiceGeneration()
    {
        string placementId = Guid.NewGuid().ToString();
        ZonePlacementRequest request = Request(placementId);
        Assert.Equal("Ok", (await _service.PrepareAsync(request, default)).Outcome);

        Assert.Equal("SessionExpired", (await _service.ActivateAsync(Request(placementId, sessionEpoch: 8), default)).Outcome);
        Assert.Equal("Prepared", await ScalarAsync("SELECT state FROM trade_proof.player_zone_placement WHERE user_id='alice';"));

        await SqlAsync("UPDATE trade_proof.service_state SET generation=generation+1 WHERE id=1;");
        Assert.Equal("Unavailable", (await _service.ActivateAsync(request, default)).Outcome);
        Assert.Equal("Prepared", await ScalarAsync("SELECT state FROM trade_proof.player_zone_placement WHERE user_id='alice';"));
    }

    [Fact]
    public async Task EnforcesOneActivePlacementPerUser()
    {
        ZonePlacementRequest first = Request(Guid.NewGuid().ToString(), "zone-a", "Forest of Dawn");
        ZonePlacementRequest second = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        await PrepareAndActivateAsync(first);
        Assert.Equal("Ok", (await _service.PrepareAsync(second, default)).Outcome);

        Assert.Equal("ActivePlacementExists", (await _service.ActivateAsync(second, default)).Outcome);
        Assert.Equal(1L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_placement WHERE user_id='alice' AND state='Active';"));
        Assert.Equal("Prepared", await ScalarAsync($"SELECT state FROM trade_proof.player_zone_placement WHERE placement_id='{second.PlacementId}';"));
    }

    [Fact]
    public async Task SwitchClosesSourceAndActivatesDestinationAtomicallyAndReplays()
    {
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString(), "zone-a", "Forest of Dawn");
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        await PrepareAndActivateAsync(source);
        Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);

        ZonePlacementSwitchRequest firstSwitch = Switch(source, destination, 3);
        Assert.Equal("Ok", (await _service.SwitchAsync(firstSwitch, default)).Outcome);
        Assert.Equal("Ok", (await _service.SwitchAsync(firstSwitch, default)).Outcome);
        Assert.Equal("Closed", await PlacementStateAsync(source.PlacementId));
        Assert.Equal(3L, await PlacementSequenceAsync(source.PlacementId));
        Assert.Equal("Active", await PlacementStateAsync(destination.PlacementId));
        Assert.Equal("Town Square", await ScalarAsync($"SELECT zone_name FROM trade_proof.player_zone_placement WHERE placement_id='{destination.PlacementId}';"));
        Assert.Equal(1L, await NumberAsync($"SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id='alice' AND transfer_id='{firstSwitch.TransferId}' AND handoff_id='{firstSwitch.HandoffId}' AND input_hash='{ZonePlacementSwitchCanonical.ComputeSha256(firstSwitch)}' AND outcome='Ok';"));

        ZonePlacementRequest laterDestination = Request(Guid.NewGuid().ToString(), "zone-c", "Castle Gate");
        Assert.Equal("Ok", (await _service.PrepareAsync(laterDestination, default)).Outcome);
        Assert.Equal("Ok", (await _service.SwitchAsync(Switch(destination, laterDestination, 7), default)).Outcome);
        Assert.Equal("Ok", (await _service.SwitchAsync(firstSwitch, default)).Outcome);
    }

    [Fact]
    public async Task SwitchReceiptConflictingHashCannotReplayOrMutatePlacements()
    {
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString(), "zone-a", "Forest of Dawn");
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        await PrepareAndActivateAsync(source);
        Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);
        ZonePlacementSwitchRequest recorded = Switch(source, destination, 3);
        Assert.Equal("Ok", (await _service.SwitchAsync(recorded, default)).Outcome);

        ZonePlacementSwitchRequest conflict = Switch(source, destination, 3);
        conflict.TransferId = recorded.TransferId;
        conflict.HandoffPayloadHash = new string('b', 64);
        Assert.Equal("IdempotencyConflict", (await _service.SwitchAsync(conflict, default)).Outcome);
        Assert.Equal(1L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id='alice';"));
        Assert.Equal("Closed", await PlacementStateAsync(source.PlacementId));
        Assert.Equal("Active", await PlacementStateAsync(destination.PlacementId));
    }

    [Fact]
    public async Task HistoricalSwitchReceiptStillRequiresTheCurrentConsumerFence()
    {
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString(), "zone-a", "Forest of Dawn");
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        await PrepareAndActivateAsync(source);
        Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);
        ZonePlacementSwitchRequest recorded = Switch(source, destination, 3);
        Assert.Equal("Ok", (await _service.SwitchAsync(recorded, default)).Outcome);

        await SqlAsync("UPDATE trade_proof.player_progress_consumer SET consumer_epoch=2,consumer_claim_id='00000000-0000-0000-0000-000000000103',routing_owner_fencing_token=2 WHERE user_id='alice';");
        Assert.Equal("ConsumerSuperseded", (await _service.SwitchAsync(recorded, default)).Outcome);
        Assert.Equal(1L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_switch_result WHERE user_id='alice';"));
    }

    [Fact]
    public async Task SwitchReceiptAcceptsPaddedAndMultibyteZonesAtTheCanonicalByteLimit()
    {
        string sourceZone = " " + new string('界', 42) + " ";
        string destinationZone = " " + new string('森', 42) + " ";
        Assert.Equal(128, System.Text.Encoding.UTF8.GetByteCount(sourceZone));
        Assert.Equal(128, System.Text.Encoding.UTF8.GetByteCount(destinationZone));
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString(), sourceZone, " source name ");
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), destinationZone, " destination name ");
        await PrepareAndActivateAsync(source);
        Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);

        Assert.Equal("Ok", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
        Assert.Equal(sourceZone, await ScalarAsync("SELECT source_zone_id FROM trade_proof.player_zone_switch_result WHERE user_id='alice';"));
        Assert.Equal(destinationZone, await ScalarAsync("SELECT destination_zone_id FROM trade_proof.player_zone_switch_result WHERE user_id='alice';"));
    }

    [Fact]
    public async Task SwitchRejectsMalformedUtf8WithoutOpeningACommand()
    {
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString());
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        source.ZoneName = "\ud800";

        Assert.Equal("InvalidInput", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_placement;"));
        Assert.Equal(0L, await NumberAsync("SELECT count(*) FROM trade_proof.player_zone_switch_result;"));
    }

    [Fact]
    public async Task PlacementLifecycleAcceptsTheExisting128CharacterUserBoundary()
    {
        (string User, string Auth, string Claim)[] cases =
        [
            (new string('a', 128), "00000000-0000-0000-0000-000000000201", "00000000-0000-0000-0000-000000000202"),
            (new string('界', 128), "00000000-0000-0000-0000-000000000203", "00000000-0000-0000-0000-000000000204"),
        ];
        foreach ((string user, string auth, string claim) in cases)
        {
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(user) <= 512);
            await RegisterUserAsync(user, auth, claim);
            ZonePlacementRequest source = Request(Guid.NewGuid().ToString(), "zone-a", "Source");
            ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Destination");
            foreach (ZonePlacementRequest request in new[] { source, destination })
            {
                request.UserId = user;
                request.AuthSessionId = auth;
                request.ConsumerClaimId = claim;
            }

            Assert.Equal("Ok", (await _service.PrepareAsync(source, default)).Outcome);
            Assert.Equal("Ok", (await _service.ActivateAsync(source, default)).Outcome);
            Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);
            Assert.Equal("Ok", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
            Assert.Equal("Ok", (await _service.CloseAsync(destination, 0, default)).Outcome);
        }
    }

    [Fact]
    public async Task PlacementRejectsMalformedUserIdWithoutThrowing()
    {
        ZonePlacementRequest request = Request(Guid.NewGuid().ToString());
        request.UserId = "\ud800";
        Assert.Equal("InvalidInput", (await _service.PrepareAsync(request, default)).Outcome);
    }

    [Fact]
    public async Task FailedSwitchLeavesBothPlacementStatesUnchanged()
    {
        ZonePlacementRequest source = Request(Guid.NewGuid().ToString(), "zone-a", "Forest of Dawn");
        ZonePlacementRequest destination = Request(Guid.NewGuid().ToString(), "zone-b", "Town Square");
        await PrepareAndActivateAsync(source);
        Assert.Equal("Ok", (await _service.PrepareAsync(destination, default)).Outcome);
        ZonePlacementRequest conflictingDestination = Request(destination.PlacementId, "zone-b", "Different Name");

        Assert.Equal("IdempotencyConflict", (await _service.SwitchAsync(Switch(source, conflictingDestination, 5), default)).Outcome);
        Assert.Equal("Active", await PlacementStateAsync(source.PlacementId));
        Assert.Null(await PlacementSequenceAsync(source.PlacementId));
        Assert.Equal("Prepared", await PlacementStateAsync(destination.PlacementId));
    }

    [Fact]
    public async Task SwitchRejectsDifferentTextForTheSamePlacementGuid()
    {
        string placementId = Guid.NewGuid().ToString();
        ZonePlacementRequest source = Request(placementId);
        ZonePlacementRequest destination = Request(Guid.Parse(placementId).ToString("B"));
        Assert.Equal("InvalidInput", (await _service.SwitchAsync(Switch(source, destination, 0), default)).Outcome);
    }

    [Fact]
    public async Task ZoneIdAndZoneNameAreDistinctAndReregistrationCannotChangeName()
    {
        string placementId = Guid.NewGuid().ToString();
        ZonePlacementRequest request = Request(placementId, "zone-id-42", "Forest of Dawn");
        Assert.Equal("Ok", (await _service.PrepareAsync(request, default)).Outcome);

        ZonePlacementRequest changedName = Request(placementId, "zone-id-42", "Town Square");
        Assert.Equal("IdempotencyConflict", (await _service.PrepareAsync(changedName, default)).Outcome);
        Assert.Equal("zone-id-42", await ScalarAsync($"SELECT zone_id FROM trade_proof.player_zone_placement WHERE placement_id='{placementId}';"));
        Assert.Equal("Forest of Dawn", await ScalarAsync($"SELECT zone_name FROM trade_proof.player_zone_placement WHERE placement_id='{placementId}';"));
    }

    private static ZonePlacementRequest Request(string placementId, string zoneId = "zone-a", string zoneName = "Forest of Dawn", long sessionEpoch = 7) => new()
    {
        ProtocolVersion = 2, UserId = "alice", SessionEpoch = sessionEpoch, AuthSessionId = "00000000-0000-0000-0000-000000000101", ConsumerEpoch = 1,
        ConsumerClaimId = "00000000-0000-0000-0000-000000000102", GatewayInstanceId = "gateway-a", RoutingOwnerFencingToken = 1,
        PlacementId = placementId, ZoneId = zoneId, ZoneName = zoneName,
    };

    private static ZonePlacementSwitchRequest Switch(ZonePlacementRequest source, ZonePlacementRequest destination, long finalSequence) => new()
    {
        Source = source,
        Destination = destination,
        SourceFinalSequence = finalSequence,
        TransferId = destination.PlacementId,
        HandoffId = source.PlacementId,
        HandoffPayloadHash = new string('a', 64),
    };

    private async Task PrepareAndActivateAsync(ZonePlacementRequest request)
    {
        Assert.Equal("Ok", (await _service.PrepareAsync(request, default)).Outcome);
        Assert.Equal("Ok", (await _service.ActivateAsync(request, default)).Outcome);
    }

    private async Task SqlAsync(string sql)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task RegisterUserAsync(string user, string auth, string claim)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new("""
            INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES(@user,7);
            INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES(@user,@session,7,@auth::uuid);
            INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token)
              VALUES(@user,7,@auth::uuid,1,@claim::uuid,'gateway-a',1);
            """, connection);
        command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("session", "auth-v3:" + auth);
        command.Parameters.AddWithValue("auth", auth);
        command.Parameters.AddWithValue("claim", claim);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long?> PlacementSequenceAsync(string placementId)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new($"SELECT final_event_sequence FROM trade_proof.player_zone_placement WHERE placement_id='{placementId}';", connection);
        object? value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private Task<string> PlacementStateAsync(string placementId) =>
        ScalarAsync($"SELECT state FROM trade_proof.player_zone_placement WHERE placement_id='{placementId}';");

    private async Task<long> NumberAsync(string sql)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync(default);
        await using NpgsqlCommand command = new(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
