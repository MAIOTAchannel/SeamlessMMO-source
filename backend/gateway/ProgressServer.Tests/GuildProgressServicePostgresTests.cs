using System.Text.Json;
using Npgsql;
using Seamless.Progress;
using Seamless.Progression;
using Xunit;

namespace Seamless.ProgressTests;

public sealed class GuildProgressServicePostgresTests(PostgresClusterFixture postgresCluster) : IAsyncLifetime, IClassFixture<PostgresClusterFixture>
{
    private readonly PostgresTestCluster _postgres = postgresCluster.NewTestCluster();
    private ProgressDatabase _database = null!;
    private GuildProgressService _service = null!;
    private const string Auth = "00000000-0000-0000-0000-000000000501";
    private const string Claim = "00000000-0000-0000-0000-000000000502";

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync(); _database = new ProgressDatabase(_postgres.GetConnectionString());
        await using var c = new NpgsqlConnection(_postgres.GetConnectionString()); await c.OpenAsync();
        await Sql(c, ProgressCanonicalSchema.V6.FullSql);
        await Sql(c, $"INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,6,'{ProgressCanonicalSchema.V6ExpectedFingerprint}',16); INSERT INTO trade_proof.service_state(id,generation) VALUES(1,0); UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('a',64) WHERE id=1; INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'00000000-0000-0000-0000-000000000503','Completed',repeat('a',64),repeat('a',64),repeat('a',64)); INSERT INTO trade_proof.guild_cutover_state(id,state) VALUES(1,'Pending');");
        await _database.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(), default); _service = new GuildProgressService(_database, new UserCommandDispatcher());
        await AddConsumer("alice", Auth, Claim, 1, "gateway-a", 1);
    }
    public async Task DisposeAsync() { await _database.DisposeAsync(); await _postgres.DisposeAsync(); }

    [Fact]
    public async Task CreateRecordsReplayAndEnforcesMembership()
    {
        await SetGuildReady();
        GuildResponse first = await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000510", " Knights "), default);
        Assert.Equal("Changed", first.Outcome); Assert.True(first.Recorded); Assert.Equal("Knights", first.GuildName); Assert.Equal("alice", first.MasterUserId); Assert.Equal(1, first.Revision); Assert.Single(first.Members);
        Assert.Equal("alice", await Scalar("SELECT master_user_id FROM trade_proof.guild_state WHERE guild_id=@g;", ("g", first.GuildId)));
        Assert.Equal(1L, await Scalar("SELECT join_order FROM trade_proof.guild_member WHERE user_id='alice';"));
        GuildResponse replay = await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000510", " Knights "), default);
        Assert.Equal(first.GuildId, replay.GuildId); Assert.Equal("Changed", replay.Outcome);
        Assert.Equal("IdempotencyConflict", (await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000510", "Other"), default)).Outcome);
        Assert.Equal("InvalidState", (await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000511", "Other"), default)).Outcome);
    }

    [Fact]
    public async Task FullConsumerAndGuildPendingAreRejectedWithoutMutation()
    {
        GuildCommandRequest request = Create("00000000-0000-0000-0000-000000000520", "Guild"); request.ConsumerClaimId = "00000000-0000-0000-0000-000000000599";
        Assert.Equal("ConsumerSuperseded", (await _service.ExecuteAsync(request, default)).Outcome); Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.guild_state;"));
        await Sql("UPDATE trade_proof.guild_cutover_state SET state='Pending',operation_id=NULL,source_manifest_sha256=NULL,batch_manifest_sha256=NULL,started_at=NULL,ready_at=NULL WHERE id=1;");
        Assert.Equal("Unavailable", (await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000521", "Guild"), default)).Outcome); Assert.Equal(0L, await Scalar("SELECT count(*) FROM trade_proof.guild_state;"));
    }

    [Fact]
    public async Task OwnSnapshotReturnsOneGuildRevisionAndOrderedMembers()
    {
        await SetGuildReady();
        GuildResponse created = await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000530", "Guild"), default);
        await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('bob',@g,2); UPDATE trade_proof.guild_state SET revision=2,next_join_order=3 WHERE guild_id=@g;", ("g", created.GuildId));
        GuildResponse snapshot = await _service.ReadAsync(new() { ProtocolVersion=2,UserId="alice",SessionEpoch=1,AuthSessionId=Auth,ConsumerEpoch=1,ConsumerClaimId=Claim,GatewayInstanceId="gateway-a",RoutingOwnerFencingToken=1,ReadKind="OwnSnapshot" }, default);
        Assert.Equal("Ok",snapshot.Outcome); Assert.Equal(2,snapshot.Revision); Assert.Equal(["alice","bob"],snapshot.Members.Select(x=>x.UserId)); Assert.Equal([1L,2L],snapshot.Members.Select(x=>x.JoinOrder));
    }

    [Fact]
    public async Task AcceptInviteUsesInviteProofNotGuildRevisionAndRecordsOutcomes()
    {
        await SetGuildReady(); GuildResponse guild = await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000540", "Guild"), default);
        await AddConsumer("bob", "00000000-0000-0000-0000-000000000541", "00000000-0000-0000-0000-000000000542", 1, "gateway-b", 1);
        await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('charlie',@g,2); UPDATE trade_proof.guild_state SET master_user_id='charlie',revision=2,next_join_order=3 WHERE guild_id=@g;",("g",guild.GuildId));
        GuildCommandRequest accept = Accept(guild.GuildId,"00000000-0000-0000-0000-000000000543");
        GuildResponse accepted = await _service.ExecuteAsync(accept,default); Assert.Equal("Changed",accepted.Outcome); Assert.Equal(3,accepted.Revision); Assert.Equal(3L,await Scalar("SELECT join_order FROM trade_proof.guild_member WHERE user_id='bob';"));
        Assert.Equal("Changed",(await _service.ExecuteAsync(Accept(guild.GuildId,"00000000-0000-0000-0000-000000000543"),default)).Outcome);
        GuildCommandRequest conflict=Accept(guild.GuildId,"00000000-0000-0000-0000-000000000543"); conflict.InviteRevision=2; Assert.Equal("IdempotencyConflict",(await _service.ExecuteAsync(conflict,default)).Outcome);
    }

    [Fact]
    public async Task AcceptReplayWithDifferentPayloadGuildIdLatchesWithoutMutation()
    {
        await SetGuildReady(); GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000544","Guild"),default);
        await AddConsumer("bob","00000000-0000-0000-0000-000000000545","00000000-0000-0000-0000-000000000546",1,"gateway-b",1);
        GuildCommandRequest request=AcceptWith("00000000-0000-0000-0000-000000000545","00000000-0000-0000-0000-000000000546",guild.GuildId,"00000000-0000-0000-0000-000000000547"); Assert.Equal("Changed",(await _service.ExecuteAsync(request,default)).Outcome);
        long states=(long)(await Scalar("SELECT count(*) FROM trade_proof.guild_state;"))!, members=(long)(await Scalar("SELECT count(*) FROM trade_proof.guild_member;"))!, results=(long)(await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"))!;
        await Sql("UPDATE trade_proof.guild_command_result SET payload=jsonb_set(payload,'{GuildId}',to_jsonb('guild-tampered'::text)) WHERE actor_user_id='bob' AND session_epoch=1 AND operation_id=@id;",("id",Guid.Parse(request.OperationId)));
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(request,default)).Outcome); Assert.False(await _service.IsReadyAsync(default));
        Assert.Equal(states,await Scalar("SELECT count(*) FROM trade_proof.guild_state;")); Assert.Equal(members,await Scalar("SELECT count(*) FROM trade_proof.guild_member;")); Assert.Equal(results,await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"));
    }
    [Fact]
    public async Task AcceptInviteRecordsGuildFullAndAlreadyMember()
    {
        await SetGuildReady(); GuildResponse guild = await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000550", "Guild"), default);
        await AddConsumer("bob", "00000000-0000-0000-0000-000000000551", "00000000-0000-0000-0000-000000000552", 1, "gateway-b", 1);
        for (int i=2;i<=50;i++) await Sql($"INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('full-{i}',@g,{i});",("g",guild.GuildId));
        await Sql("UPDATE trade_proof.guild_state SET next_join_order=51 WHERE guild_id=@g;",("g",guild.GuildId));
        GuildCommandRequest full=AcceptWith("00000000-0000-0000-0000-000000000551","00000000-0000-0000-0000-000000000552",guild.GuildId,"00000000-0000-0000-0000-000000000553"); Assert.Equal("GuildFull",(await _service.ExecuteAsync(full,default)).Outcome);
        await Sql("INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('other','Active','Other','bob',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('bob','other',1);");
        GuildCommandRequest owned=AcceptWith("00000000-0000-0000-0000-000000000551","00000000-0000-0000-0000-000000000552",guild.GuildId,"00000000-0000-0000-0000-000000000554"); Assert.Equal("InvalidState",(await _service.ExecuteAsync(owned,default)).Outcome);
    }

    [Fact]
    public async Task LeaveTransfersToOldestAndLastLeaveDisbandsWithReplay()
    {
        await SetGuildReady(); GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000560","Guild"),default);
        await AddConsumer("charlie","00000000-0000-0000-0000-000000000561","00000000-0000-0000-0000-000000000562",1,"gateway-c",1); await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('charlie',@g,2); UPDATE trade_proof.guild_state SET next_join_order=3 WHERE guild_id=@g;",("g",guild.GuildId));
        GuildResponse left=await _service.ExecuteAsync(Leave("alice",Auth,Claim,"gateway-a","00000000-0000-0000-0000-000000000563"),default);Assert.Equal("Changed",left.Outcome);Assert.Equal("charlie",await Scalar("SELECT master_user_id FROM trade_proof.guild_state WHERE guild_id=@g;",("g",guild.GuildId)));
        Assert.Equal("Changed",(await _service.ExecuteAsync(Leave("alice",Auth,Claim,"gateway-a","00000000-0000-0000-0000-000000000563"),default)).Outcome);
        await _service.ExecuteAsync(Leave("charlie","00000000-0000-0000-0000-000000000561","00000000-0000-0000-0000-000000000562","gateway-c","00000000-0000-0000-0000-000000000564"),default);Assert.Equal("Disbanded",await Scalar("SELECT state FROM trade_proof.guild_state WHERE guild_id=@g;",("g",guild.GuildId)));Assert.Equal(true,await Scalar("SELECT master_user_id IS NULL FROM trade_proof.guild_state WHERE guild_id=@g;",("g",guild.GuildId)));
    }

    [Fact]
    public async Task KickRequiresMasterAndRecordsReplay()
    {
        await SetGuildReady(); GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000570","Guild"),default);await AddConsumer("bob","00000000-0000-0000-0000-000000000571","00000000-0000-0000-0000-000000000572",1,"gateway-b",1);await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('bob',@g,2);",("g",guild.GuildId));
        GuildCommandRequest self=Kick("alice",Auth,Claim,"gateway-a","alice","00000000-0000-0000-0000-000000000573");Assert.Equal("InvalidTarget",(await _service.ExecuteAsync(self,default)).Outcome);GuildCommandRequest nonmaster=Kick("bob","00000000-0000-0000-0000-000000000571","00000000-0000-0000-0000-000000000572","gateway-b","alice","00000000-0000-0000-0000-000000000574");Assert.Equal("NotMaster",(await _service.ExecuteAsync(nonmaster,default)).Outcome);
        GuildCommandRequest kick=Kick("alice",Auth,Claim,"gateway-a","bob","00000000-0000-0000-0000-000000000575");Assert.Equal("Changed",(await _service.ExecuteAsync(kick,default)).Outcome);Assert.Equal("Changed",(await _service.ExecuteAsync(kick,default)).Outcome);Assert.Equal(0L,await Scalar("SELECT count(*) FROM trade_proof.guild_member WHERE user_id='bob';"));
    }

    [Fact]
    public async Task KickRejectsForeignNonmemberAndOverflowWithoutMutation()
    {
        await SetGuildReady(); GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000580","Guild"),default);await AddConsumer("bob","00000000-0000-0000-0000-000000000581","00000000-0000-0000-0000-000000000582",1,"gateway-b",1);await AddConsumer("charlie","00000000-0000-0000-0000-000000000583","00000000-0000-0000-0000-000000000584",1,"gateway-c",1);
        Assert.Equal("InvalidState",(await _service.ExecuteAsync(Kick("charlie","00000000-0000-0000-0000-000000000583","00000000-0000-0000-0000-000000000584","gateway-c","alice","00000000-0000-0000-0000-000000000585"),default)).Outcome);Assert.Equal("InvalidTarget",(await _service.ExecuteAsync(Kick("alice",Auth,Claim,"gateway-a","bob","00000000-0000-0000-0000-000000000586"),default)).Outcome);
        await Sql("UPDATE trade_proof.guild_state SET revision=9223372036854775807 WHERE guild_id=@g;",("g",guild.GuildId));Assert.Equal("LimitExceeded",(await _service.ExecuteAsync(Kick("alice",Auth,Claim,"gateway-a","charlie","00000000-0000-0000-0000-000000000587"),default)).Outcome);Assert.Equal(0L,await Scalar("SELECT count(*) FROM trade_proof.guild_member WHERE user_id='charlie';"));
    }

    [Fact]
    public async Task KickAndLeaveWithReverseUserOrderCompleteWithoutDeadlock()
    {
        await SetGuildReady(); GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000590","Guild"),default);await AddConsumer("bob","00000000-0000-0000-0000-000000000591","00000000-0000-0000-0000-000000000592",1,"gateway-b",1);await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('bob',@g,2);",("g",guild.GuildId));
        Task<GuildResponse> kick=_service.ExecuteAsync(Kick("alice",Auth,Claim,"gateway-a","bob","00000000-0000-0000-0000-000000000593"),default);Task<GuildResponse> leave=_service.ExecuteAsync(Leave("bob","00000000-0000-0000-0000-000000000591","00000000-0000-0000-0000-000000000592","gateway-b","00000000-0000-0000-0000-000000000594"),default);Task all=Task.WhenAll(kick,leave);Assert.Same(all,await Task.WhenAny(all,Task.Delay(TimeSpan.FromSeconds(10))));Assert.True((await Scalar("SELECT count(*) FROM trade_proof.guild_member WHERE guild_id=@g;",("g",guild.GuildId))) is 0L or 1L);Assert.True((string)(await Scalar("SELECT state FROM trade_proof.guild_state WHERE guild_id=@g;",("g",guild.GuildId)))! is "Active" or "Disbanded");
    }

    [Fact]
    public async Task InviteEligibilityIsReadOnlyAndMatchesGuildRules()
    {
        await SetGuildReady();GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000600","Guild"),default);long results=(long)(await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"))!;await AddConsumer("bob","00000000-0000-0000-0000-000000000601","00000000-0000-0000-0000-000000000602",1,"gateway-b",1);GuildReadRequest read=new(){ProtocolVersion=2,UserId="alice",SessionEpoch=1,AuthSessionId=Auth,ConsumerEpoch=1,ConsumerClaimId=Claim,GatewayInstanceId="gateway-a",RoutingOwnerFencingToken=1,ReadKind="InviteEligibility",TargetUserId="bob"};Assert.Equal("Changed",(await _service.ReadAsync(read,default)).Outcome);Assert.Equal(results,await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"));await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('bob',@g,2);",("g",guild.GuildId));Assert.Equal("InvalidState",(await _service.ReadAsync(read,default)).Outcome);
    }

    [Theory]
    [InlineData("AuthSessionId")]
    [InlineData("ConsumerClaimId")]
    [InlineData("GatewayInstanceId")]
    [InlineData("SessionEpoch")]
    [InlineData("ConsumerEpoch")]
    [InlineData("RoutingOwnerFencingToken")]
    public async Task FullConsumerTupleRejectsEveryGuildRouteWithoutMutation(string field)
    {
        await SetGuildReady();
        foreach (string operation in new[] { "Create", "AcceptInvite", "Leave", "Kick" })
        {
            GuildCommandRequest request = Create(Guid.NewGuid().ToString("D"), "Guild"); request.Operation=operation;
            if (operation=="AcceptInvite") { request.Name=""; request.GuildId="guild-x"; request.FromUserId="alice"; request.InviteRevision=1; }
            if (operation=="Leave") request.Name="";
            if (operation=="Kick") { request.Name=""; request.TargetUserId="bob"; }
            BreakTuple(request,field);
            Assert.Equal("InvalidInput", (await _service.ExecuteAsync(request,default)).Outcome);
        }
        foreach (string readKind in new[] { "OwnSnapshot", "InviteEligibility" })
        {
            var request=new GuildReadRequest { ProtocolVersion=2,UserId="alice",SessionEpoch=1,AuthSessionId=Auth,ConsumerEpoch=1,ConsumerClaimId=Claim,GatewayInstanceId="gateway-a",RoutingOwnerFencingToken=1,ReadKind=readKind,TargetUserId=readKind=="InviteEligibility"?"bob":"" };
            BreakTuple(request,field);
            Assert.Equal("InvalidInput", (await _service.ReadAsync(request,default)).Outcome);
        }
        Assert.Equal(0L,await Scalar("SELECT count(*) FROM trade_proof.guild_state;"));
    }

    [Fact]
    public async Task StoredResultCorruptionLatchesUnavailableAndNeverReplays()
    {
        await SetGuildReady(); GuildCommandRequest request=Create("00000000-0000-0000-0000-000000000610","Guild");
        await _service.ExecuteAsync(request,default);
        await Sql("""UPDATE trade_proof.guild_command_result SET payload=' {"Outcome":"Changed","Recorded":true,"OperationId":"00000000-0000-0000-0000-000000000610","GuildId":"x","GuildName":"Guild","MasterUserId":"alice","Revision":1,"Members":[],"Message":""}'::jsonb WHERE actor_user_id='alice' AND operation_id='00000000-0000-0000-0000-000000000610';""");
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(request,default)).Outcome);
        Assert.False(await _service.IsReadyAsync(default));
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000611","Other"),default)).Outcome);
    }

    [Fact]
    public async Task RecordedCommandLookupIsReadOnlyAndRequiresTheExactAcceptedTuple()
    {
        await SetGuildReady();
        GuildResponse guild = await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000660", "Guild"), default);
        await AddConsumer("bob", "00000000-0000-0000-0000-000000000661", "00000000-0000-0000-0000-000000000662", 1, "gateway-b", 1);
        GuildCommandRequest accepted = AcceptWith("00000000-0000-0000-0000-000000000661", "00000000-0000-0000-0000-000000000662", guild.GuildId, "00000000-0000-0000-0000-000000000663");
        Assert.Equal("Changed", (await _service.ExecuteAsync(accepted, default)).Outcome);
        long states = (long)(await Scalar("SELECT count(*) FROM trade_proof.guild_state;"))!;
        long members = (long)(await Scalar("SELECT count(*) FROM trade_proof.guild_member;"))!;
        long results = (long)(await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"))!;

        Assert.Equal("Changed", (await _service.ReplayRecordedAsync(accepted, default)).Outcome);
        GuildCommandRequest changedGuild = AcceptWith(accepted.AuthSessionId, accepted.ConsumerClaimId, "other", accepted.OperationId);
        GuildCommandRequest changedFrom = AcceptWith(accepted.AuthSessionId, accepted.ConsumerClaimId, accepted.GuildId, accepted.OperationId); changedFrom.FromUserId = "other";
        GuildCommandRequest changedRevision = AcceptWith(accepted.AuthSessionId, accepted.ConsumerClaimId, accepted.GuildId, accepted.OperationId); changedRevision.InviteRevision = 2;
        GuildCommandRequest changedOperation = Create(accepted.OperationId, "Other"); changedOperation.UserId = "bob"; changedOperation.AuthSessionId = accepted.AuthSessionId; changedOperation.ConsumerClaimId = accepted.ConsumerClaimId; changedOperation.GatewayInstanceId = "gateway-b";
        foreach (GuildCommandRequest changed in new[] { changedGuild, changedFrom, changedRevision, changedOperation })
            Assert.Equal("IdempotencyConflict", (await _service.ReplayRecordedAsync(changed, default)).Outcome);
        GuildCommandRequest wrongAuth = AcceptWith("00000000-0000-0000-0000-000000000664", accepted.ConsumerClaimId, accepted.GuildId, accepted.OperationId);
        GuildCommandRequest wrongSession = AcceptWith(accepted.AuthSessionId, accepted.ConsumerClaimId, accepted.GuildId, accepted.OperationId); wrongSession.SessionEpoch = 2;
        GuildCommandRequest wrongUser = AcceptWith(accepted.AuthSessionId, accepted.ConsumerClaimId, accepted.GuildId, accepted.OperationId); wrongUser.UserId = "charlie";
        foreach (GuildCommandRequest changed in new[] { wrongAuth, wrongSession, wrongUser })
            Assert.Equal("ConsumerSuperseded", (await _service.ReplayRecordedAsync(changed, default)).Outcome);
        Assert.Equal(states, await Scalar("SELECT count(*) FROM trade_proof.guild_state;"));
        Assert.Equal(members, await Scalar("SELECT count(*) FROM trade_proof.guild_member;"));
        Assert.Equal(results, await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"));

        GuildCommandRequest missing = AcceptWith(accepted.AuthSessionId, accepted.ConsumerClaimId, accepted.GuildId, "00000000-0000-0000-0000-000000000665");
        Assert.Equal("NotRecorded", (await _service.ReplayRecordedAsync(missing, default)).Outcome);
        Assert.Equal(results, await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"));
        await Sql("UPDATE trade_proof.guild_command_result SET payload='{}'::jsonb WHERE actor_user_id='bob' AND session_epoch=1 AND operation_id=@id;", ("id", Guid.Parse(accepted.OperationId)));
        Assert.Equal("Unavailable", (await _service.ReplayRecordedAsync(accepted, default)).Outcome);
        Assert.Equal(states, await Scalar("SELECT count(*) FROM trade_proof.guild_state;"));
        Assert.Equal(members, await Scalar("SELECT count(*) FROM trade_proof.guild_member;"));
    }

    [Fact]
    public async Task RecordedCommandLookupRejectsAGenerationChangeWithoutReturningItsStoredResult()
    {
        await SetGuildReady();
        GuildCommandRequest request = Create("00000000-0000-0000-0000-000000000666", "Guild");
        Assert.Equal("Changed", (await _service.ExecuteAsync(request, default)).Outcome);
        long states = (long)(await Scalar("SELECT count(*) FROM trade_proof.guild_state;"))!;
        long members = (long)(await Scalar("SELECT count(*) FROM trade_proof.guild_member;"))!;
        long results = (long)(await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"))!;
        await Sql("UPDATE trade_proof.service_state SET generation=generation+1 WHERE id=1;");

        GuildResponse response = await _service.ReplayRecordedAsync(request, default);
        Assert.Equal("Unavailable", response.Outcome);
        Assert.False(response.Recorded);
        Assert.Equal(states, await Scalar("SELECT count(*) FROM trade_proof.guild_state;"));
        Assert.Equal(members, await Scalar("SELECT count(*) FROM trade_proof.guild_member;"));
        Assert.Equal(results, await Scalar("SELECT count(*) FROM trade_proof.guild_command_result;"));
    }

    [Fact]
    public async Task StoredOutcomeAndJsonTypeMismatchesLatchUnavailable()
    {
        await SetGuildReady(); GuildCommandRequest request=Create("00000000-0000-0000-0000-000000000612","Guild"); await _service.ExecuteAsync(request,default);
        await Sql("""UPDATE trade_proof.guild_command_result SET outcome='Unknown',payload=' {"Outcome":7}'::jsonb WHERE actor_user_id='alice' AND operation_id='00000000-0000-0000-0000-000000000612';""");
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(request,default)).Outcome); Assert.False(await _service.IsReadyAsync(default));
    }

    [Fact]
    public async Task ConcurrentAcceptIntoTwoGuildsLeavesOneMembership()
    {
        await SetGuildReady();
        await AddConsumer("bob","00000000-0000-0000-0000-000000000620","00000000-0000-0000-0000-000000000621",1,"gateway-b",1);
        await Sql("INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES('guild-a','Active','A','alice',1,2),('guild-b','Active','B','charlie',1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('alice','guild-a',1),('charlie','guild-b',1);");
        Task<GuildResponse> a=_service.ExecuteAsync(AcceptWith("00000000-0000-0000-0000-000000000620","00000000-0000-0000-0000-000000000621","guild-a","00000000-0000-0000-0000-000000000622"),default);
        Task<GuildResponse> b=_service.ExecuteAsync(AcceptWith("00000000-0000-0000-0000-000000000620","00000000-0000-0000-0000-000000000621","guild-b","00000000-0000-0000-0000-000000000623"),default);
        GuildResponse[] responses=await Task.WhenAll(a,b); Assert.Single(responses, x=>x.Outcome=="Changed"); Assert.Single(responses, x=>x.Outcome=="InvalidState"); Assert.Equal(1L,await Scalar("SELECT count(*) FROM trade_proof.guild_member WHERE user_id='bob';"));
    }
    [Fact]
    public async Task MissingGuildSchemaLatchesHealthUnavailable()
    {
        await SetGuildReady();
        await Sql("DROP TABLE trade_proof.guild_cutover_state;");
        Assert.False(await _service.IsReadyAsync(default));
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000619","Guild"),default)).Outcome);
    }
    [Fact]
    public async Task DomainLengthHashPreventsSeparatorCollisionAndReplayIsImmutable()
    {
        await SetGuildReady(); GuildCommandRequest first=Create("00000000-0000-0000-0000-000000000613","X\nY"); GuildResponse created=await _service.ExecuteAsync(first,default);
        GuildCommandRequest different=Create("00000000-0000-0000-0000-000000000613","X"); different.GuildId="Y";
        Assert.Equal("InvalidInput",(await _service.ExecuteAsync(different,default)).Outcome);
        created.Members[0].UserId="mutated"; created.GuildName="mutated";
        GuildResponse replay=await _service.ExecuteAsync(first,default); Assert.Equal("alice",replay.Members[0].UserId); Assert.Equal("X\nY",replay.GuildName);
        GuildResponse read=await _service.ReadAsync(new(){ProtocolVersion=2,UserId="alice",SessionEpoch=1,AuthSessionId=Auth,ConsumerEpoch=1,ConsumerClaimId=Claim,GatewayInstanceId="gateway-a",RoutingOwnerFencingToken=1,ReadKind="OwnSnapshot"},default); Assert.Equal("alice",read.Members[0].UserId);
    }

    [Fact]
    public async Task AcceptJoinOrderOverflowAndLeaveRevisionOverflowRecordWithoutMutation()
    {
        await SetGuildReady(); GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000614","Guild"),default); await AddConsumer("bob","00000000-0000-0000-0000-000000000615","00000000-0000-0000-0000-000000000616",1,"gateway-b",1);
        await Sql("UPDATE trade_proof.guild_state SET next_join_order=9223372036854775807 WHERE guild_id=@g;",("g",guild.GuildId));
        Assert.Equal("LimitExceeded",(await _service.ExecuteAsync(AcceptWith("00000000-0000-0000-0000-000000000615","00000000-0000-0000-0000-000000000616",guild.GuildId,"00000000-0000-0000-0000-000000000617"),default)).Outcome); Assert.Equal(0L,await Scalar("SELECT count(*) FROM trade_proof.guild_member WHERE user_id='bob';"));
        await Sql("UPDATE trade_proof.guild_state SET revision=9223372036854775807 WHERE guild_id=@g;",("g",guild.GuildId));
        Assert.Equal("LimitExceeded",(await _service.ExecuteAsync(Leave("alice",Auth,Claim,"gateway-a","00000000-0000-0000-0000-000000000618"),default)).Outcome); Assert.Equal(1L,await Scalar("SELECT count(*) FROM trade_proof.guild_member WHERE user_id='alice';"));
    }

    private static void BreakTuple(GuildCommandRequest request,string field) { switch(field) { case "AuthSessionId":request.AuthSessionId="00000000-0000-0000-0000-00000000050A";break; case "ConsumerClaimId":request.ConsumerClaimId="00000000-0000-0000-0000-00000000050B";break; case "GatewayInstanceId":request.GatewayInstanceId="";break; case "SessionEpoch":request.SessionEpoch=0;break;case "ConsumerEpoch":request.ConsumerEpoch=0;break;default:request.RoutingOwnerFencingToken=0;break; } }
    private static void BreakTuple(GuildReadRequest request,string field) { switch(field) { case "AuthSessionId":request.AuthSessionId="00000000-0000-0000-0000-00000000050A";break; case "ConsumerClaimId":request.ConsumerClaimId="00000000-0000-0000-0000-00000000050B";break; case "GatewayInstanceId":request.GatewayInstanceId="";break; case "SessionEpoch":request.SessionEpoch=0;break;case "ConsumerEpoch":request.ConsumerEpoch=0;break;default:request.RoutingOwnerFencingToken=0;break; } }
    [Theory]
    [InlineData("revision")]
    [InlineData("count")]
    [InlineData("duplicate")]
    public async Task StoredCreateRevisionAndMemberCountCorruptionLatches(string kind)
    {
        await SetGuildReady(); GuildCommandRequest request=Create("00000000-0000-0000-0000-000000000649","Guild"); GuildResponse corrupt=await _service.ExecuteAsync(request,default);
        if(kind=="revision") corrupt.Revision=2;
        else if(kind=="count") corrupt.Members=[new(){UserId="alice",JoinOrder=1},new(){UserId="other",JoinOrder=2}];
        else corrupt.Members=[new(){UserId="alice",JoinOrder=1},new(){UserId="alice",JoinOrder=2}];
        await Sql("UPDATE trade_proof.guild_command_result SET payload=CAST(@p AS jsonb) WHERE actor_user_id='alice' AND session_epoch=1 AND operation_id=@id;",("p",JsonSerializer.Serialize(corrupt)),("id",Guid.Parse(request.OperationId)));
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(request,default)).Outcome); Assert.False(await _service.IsReadyAsync(default));
    }
    [Theory]
    [InlineData("Create")]
    [InlineData("AcceptInvite")]
    [InlineData("Leave")]
    [InlineData("Kick")]
    public async Task StoredChangedActorMasterAndTargetCorruptionLatches(string operation)
    {
        await SetGuildReady(); GuildCommandRequest request; GuildResponse good;
        if (operation=="Create")
        {
            request=Create("00000000-0000-0000-0000-000000000650","Guild"); good=await _service.ExecuteAsync(request,default);
            good.MasterUserId="other"; good.Members=[new(){UserId="other",JoinOrder=1}];
        }
        else if (operation=="AcceptInvite")
        {
            GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000651","Guild"),default); await AddConsumer("bob","00000000-0000-0000-0000-000000000652","00000000-0000-0000-0000-000000000653",1,"gateway-b",1); await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('charlie',@g,2); UPDATE trade_proof.guild_state SET next_join_order=3 WHERE guild_id=@g;",("g",guild.GuildId)); request=AcceptWith("00000000-0000-0000-0000-000000000652","00000000-0000-0000-0000-000000000653",guild.GuildId,"00000000-0000-0000-0000-000000000654"); good=await _service.ExecuteAsync(request,default); good.Members=[new(){UserId="alice",JoinOrder=1},new(){UserId="charlie",JoinOrder=2}];
        }
        else if (operation=="Leave")
        {
            GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000655","Guild"),default); await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('charlie',@g,2); UPDATE trade_proof.guild_state SET next_join_order=3 WHERE guild_id=@g;",("g",guild.GuildId)); request=Leave("alice",Auth,Claim,"gateway-a","00000000-0000-0000-0000-000000000656"); good=await _service.ExecuteAsync(request,default); good.MasterUserId="alice"; good.Members=[new(){UserId="alice",JoinOrder=1}];
        }
        else
        {
            GuildResponse guild=await _service.ExecuteAsync(Create("00000000-0000-0000-0000-000000000657","Guild"),default); await Sql("INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES('bob',@g,2);",("g",guild.GuildId)); request=Kick("alice",Auth,Claim,"gateway-a","bob","00000000-0000-0000-0000-000000000658"); good=await _service.ExecuteAsync(request,default); good.Members=[new(){UserId="alice",JoinOrder=1},new(){UserId="bob",JoinOrder=2}];
        }
        await Sql("UPDATE trade_proof.guild_command_result SET outcome='Changed',payload=CAST(@p AS jsonb) WHERE actor_user_id=@u AND session_epoch=@s AND operation_id=@id;",("p",JsonSerializer.Serialize(good)),("u",request.UserId),("s",request.SessionEpoch),("id",Guid.Parse(request.OperationId)));
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(request,default)).Outcome); Assert.False(await _service.IsReadyAsync(default));
    }
    [Theory]
    [InlineData("Create", "InviteExpired")]
    [InlineData("Create", "GuildFull")]
    [InlineData("Create", "LimitExceeded")]
    [InlineData("Create", "InvalidTarget")]
    [InlineData("Create", "NotMaster")]
    [InlineData("AcceptInvite", "NameInvalid")]
    [InlineData("AcceptInvite", "InvalidTarget")]
    [InlineData("AcceptInvite", "NotMaster")]
    [InlineData("Leave", "NameInvalid")]
    [InlineData("Leave", "InviteExpired")]
    [InlineData("Leave", "GuildFull")]
    [InlineData("Leave", "InvalidTarget")]
    [InlineData("Leave", "NotMaster")]
    [InlineData("Kick", "NameInvalid")]
    [InlineData("Kick", "InviteExpired")]
    [InlineData("Kick", "GuildFull")]
    public async Task StoredForeignOperationOutcomeLatches(string operation, string foreignOutcome)
    {
        await SetGuildReady(); GuildCommandRequest request;
        if (operation=="Create") request=Create("00000000-0000-0000-0000-000000000630","Guild");
        else if (operation=="Leave") request=Leave("alice",Auth,Claim,"gateway-a","00000000-0000-0000-0000-000000000631");
        else if (operation=="Kick") request=Kick("alice",Auth,Claim,"gateway-a","alice","00000000-0000-0000-0000-000000000632");
        else { await AddConsumer("bob","00000000-0000-0000-0000-000000000633","00000000-0000-0000-0000-000000000634",1,"gateway-b",1); request=AcceptWith("00000000-0000-0000-0000-000000000633","00000000-0000-0000-0000-000000000634","missing","00000000-0000-0000-0000-000000000635"); }
        GuildResponse first=await _service.ExecuteAsync(request,default); Assert.NotEqual("Unavailable",first.Outcome);
        await Sql("UPDATE trade_proof.guild_command_result SET outcome=@o,payload=CAST(@p AS jsonb) WHERE actor_user_id=@u AND session_epoch=@s AND operation_id=@id;",("o",foreignOutcome),("p",FailurePayload(request.OperationId,foreignOutcome)),("u",request.UserId),("s",request.SessionEpoch),("id",Guid.Parse(request.OperationId)));
        Assert.Equal("Unavailable",(await _service.ExecuteAsync(request,default)).Outcome); Assert.False(await _service.IsReadyAsync(default));
    }

    [Fact]
    public async Task StoredAllowedFailureReplaysForEveryOperation()
    {
        await SetGuildReady();
        GuildCommandRequest[] requests=[Create("00000000-0000-0000-0000-000000000636",""),Leave("alice",Auth,Claim,"gateway-a","00000000-0000-0000-0000-000000000637"),Kick("alice",Auth,Claim,"gateway-a","alice","00000000-0000-0000-0000-000000000638")];
        await AddConsumer("bob","00000000-0000-0000-0000-000000000639","00000000-0000-0000-0000-000000000640",1,"gateway-b",1);
        requests=[..requests,AcceptWith("00000000-0000-0000-0000-000000000639","00000000-0000-0000-0000-000000000640","missing","00000000-0000-0000-0000-000000000641")];
        foreach(GuildCommandRequest request in requests){GuildResponse first=await _service.ExecuteAsync(request,default);GuildResponse replay=await _service.ExecuteAsync(request,default);Assert.Equal(first.Outcome,replay.Outcome);Assert.True(replay.Recorded);}
    }

    private static string FailurePayload(string operationId,string outcome) => JsonSerializer.Serialize(new GuildResponse { Outcome=outcome, Recorded=true, OperationId=operationId, Message="Recorded failure." });
    private GuildCommandRequest Create(string id,string name)=>new(){ProtocolVersion=2,UserId="alice",SessionEpoch=1,AuthSessionId=Auth,ConsumerEpoch=1,ConsumerClaimId=Claim,GatewayInstanceId="gateway-a",RoutingOwnerFencingToken=1,OperationId=id,Operation="Create",Name=name};
    private static GuildCommandRequest Accept(string guild,string id)=>new(){ProtocolVersion=2,UserId="bob",SessionEpoch=1,AuthSessionId="00000000-0000-0000-0000-000000000541",ConsumerEpoch=1,ConsumerClaimId="00000000-0000-0000-0000-000000000542",GatewayInstanceId="gateway-b",RoutingOwnerFencingToken=1,OperationId=id,Operation="AcceptInvite",GuildId=guild,FromUserId="alice",InviteRevision=1};
    private static GuildCommandRequest AcceptWith(string auth,string claim,string guild,string id)=>new(){ProtocolVersion=2,UserId="bob",SessionEpoch=1,AuthSessionId=auth,ConsumerEpoch=1,ConsumerClaimId=claim,GatewayInstanceId="gateway-b",RoutingOwnerFencingToken=1,OperationId=id,Operation="AcceptInvite",GuildId=guild,FromUserId="alice",InviteRevision=1};
    private static GuildCommandRequest Leave(string user,string auth,string claim,string gateway,string id)=>new(){ProtocolVersion=2,UserId=user,SessionEpoch=1,AuthSessionId=auth,ConsumerEpoch=1,ConsumerClaimId=claim,GatewayInstanceId=gateway,RoutingOwnerFencingToken=1,OperationId=id,Operation="Leave"};
    private static GuildCommandRequest Kick(string user,string auth,string claim,string gateway,string target,string id)=>new(){ProtocolVersion=2,UserId=user,SessionEpoch=1,AuthSessionId=auth,ConsumerEpoch=1,ConsumerClaimId=claim,GatewayInstanceId=gateway,RoutingOwnerFencingToken=1,OperationId=id,Operation="Kick",TargetUserId=target};
    private Task SetGuildReady()=>Sql("UPDATE trade_proof.guild_cutover_state SET state='Ready',operation_id='00000000-0000-0000-0000-000000000504',source_manifest_sha256=repeat('a',64),batch_manifest_sha256=repeat('a',64),started_at=clock_timestamp(),ready_at=clock_timestamp() WHERE id=1;");
    private async Task AddConsumer(string user,string auth,string claim,long epoch,string gateway,long token)=>await Sql($"INSERT INTO trade_proof.player_root(user_id,session_epoch) VALUES('{user}',1); INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch,auth_session_id) VALUES('{user}','auth-v3:{auth}',1,'{auth}'); INSERT INTO trade_proof.player_progress_consumer(user_id,session_epoch,auth_session_id,consumer_epoch,consumer_claim_id,gateway_instance_id,routing_owner_fencing_token) VALUES('{user}',1,'{auth}',{epoch},'{claim}','{gateway}',{token});");
    private async Task Sql(string sql,params (string,object?)[] p){await using var c=new NpgsqlConnection(_postgres.GetConnectionString());await c.OpenAsync();await Sql(c,sql,p);} private static async Task Sql(NpgsqlConnection c,string sql,params (string,object?)[] p){await using var q=new NpgsqlCommand(sql,c);foreach(var x in p)q.Parameters.AddWithValue(x.Item1,x.Item2??DBNull.Value);await q.ExecuteNonQueryAsync();} private async Task<object?> Scalar(string sql,params (string,object?)[] p){await using var c=new NpgsqlConnection(_postgres.GetConnectionString());await c.OpenAsync();await using var q=new NpgsqlCommand(sql,c);foreach(var x in p)q.Parameters.AddWithValue(x.Item1,x.Item2??DBNull.Value);return await q.ExecuteScalarAsync();}
}
