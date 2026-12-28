using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Seamless.Progression;

namespace Seamless.Progress;

internal sealed class GuildProgressService
{
    private readonly ProgressDatabase _database;
    private readonly UserCommandDispatcher _dispatcher;

    internal GuildProgressService(ProgressDatabase database, UserCommandDispatcher dispatcher) => (_database, _dispatcher) = (database, dispatcher);

    internal async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct); await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c,t,ct)) return false; await _database.EnsureCurrentGenerationAsync(c,t,ct); return await ProgressRuntimeGate.AllowsAsync(_database,c,t,ct) && await GuildReadyAsync(c,t,ct);
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return false; }
        catch (Exception e) when (e is InvalidCastException or ObjectDisposedException) { _database.MarkSchemaInvalid(); return false; }
    }

    internal async Task<GuildResponse> ExecuteAsync(GuildCommandRequest request, CancellationToken ct)
    {
        if (!ValidCommand(request)) return Fail("InvalidInput", request?.OperationId, "Invalid guild command.");
        GuildCommandRequest frozen = Freeze(request);
        GuildResponse? response = await _dispatcher.RunAsync(frozen.UserId, frozen.Operation, token => ExecuteCoreAsync(frozen, token), ct);
        return response is null ? Fail("Busy", frozen.OperationId, "The user queue is full.") : CloneResponse(response);
    }

    /// <summary>Reads an already recorded command only. This path never invokes a guild mutation or inserts a result.</summary>
    internal async Task<GuildResponse> ReplayRecordedAsync(GuildCommandRequest request, CancellationToken ct)
    {
        if (!ValidCommand(request)) return Fail("InvalidInput", request?.OperationId, "Invalid recorded guild command.");
        GuildCommandRequest frozen = Freeze(request);
        GuildResponse? response = await _dispatcher.RunAsync(frozen.UserId, "RecordedCommand", token => ReplayRecordedCoreAsync(frozen, token), ct);
        return response is null ? Fail("Busy", frozen.OperationId, "The user queue is full.") : CloneResponse(response);
    }

    internal async Task<GuildResponse> ReadAsync(GuildReadRequest request, CancellationToken ct)
    {
        if (!ValidRead(request)) return Fail("InvalidInput", null, "Invalid guild read.");
        GuildReadRequest frozen = Freeze(request);
        GuildResponse? response = await _dispatcher.RunAsync(frozen.UserId, frozen.ReadKind, token => ReadCoreAsync(frozen, token), ct);
        return response is null ? Fail("Busy", null, "The user queue is full.") : CloneResponse(response);
    }

    private async Task<GuildResponse> ExecuteCoreAsync(GuildCommandRequest r, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            bool entered = await ProgressRuntimeGate.TryEnterAsync(c, t, ct);
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            if (r.Operation == "Kick") await LockUsersAsync(c, t, [r.UserId, r.TargetUserId], ct); else await LockUserAsync(c, t, r.UserId, ct);
            if (!await IsCurrentConsumerAsync(c, t, r, ct)) { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded", r.OperationId, "The consumer owner is newer."); }
            string hash = Hash(r);
            Stored? stored = await LoadStoredAsync(c, t, r, ct);
            if (stored is not null)
            {
                if (stored.Hash != hash || stored.Operation != r.Operation) { await t.RollbackAsync(ct); return Fail("IdempotencyConflict", r.OperationId, "Operation id has different input."); }
                GuildResponse? replay = Deserialize(stored, r);
                if (replay is null) { _database.MarkSchemaInvalid(); await t.RollbackAsync(ct); return Fail("Unavailable", r.OperationId, "Stored guild result is invalid."); }
                await t.CommitAsync(ct); return replay;
            }
            if (!entered || !await ProgressRuntimeGate.AllowsAsync(_database, c, t, ct) || !await GuildReadyAsync(c, t, ct)) { await t.RollbackAsync(ct); return Fail("Unavailable", r.OperationId, "Guild cutover is not ready."); }
            if (r.Operation == "AcceptInvite") return await AcceptInviteAsync(c, t, r, hash, ct);
            if (r.Operation == "Leave") return await LeaveAsync(c, t, r, hash, ct);
            if (r.Operation == "Kick") return await KickAsync(c, t, r, hash, ct);
            if (await ScalarAsync(c, t, "SELECT guild_id FROM trade_proof.guild_member WHERE user_id=@u;", ct, ("u", r.UserId)) is not null)
                return await RecordAsync(c, t, r, hash, Fail("InvalidState", r.OperationId, "User already belongs to a guild."), ct);
            string name = r.Name.Trim();
            if (name.Length is < 1 or > 24 || Encoding.UTF8.GetByteCount(name) > 96)
                return await RecordAsync(c, t, r, hash, Fail("NameInvalid", r.OperationId, "Guild name is invalid."), ct);
            string guildId = "guild-" + Guid.NewGuid().ToString("N");
            await ExecuteAsync(c, t, "INSERT INTO trade_proof.guild_state(guild_id,state,name,master_user_id,revision,next_join_order) VALUES(@g,'Active',@n,@u,1,2); INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES(@u,@g,1);", ct, ("g", guildId), ("n", name), ("u", r.UserId));
            return await RecordAsync(c, t, r, hash, new GuildResponse { Outcome="Changed", Recorded=true, OperationId=r.OperationId, GuildId=guildId, GuildName=name, MasterUserId=r.UserId, Revision=1, Members=[new GuildMemberSnapshot { UserId=r.UserId, JoinOrder=1 }] }, ct);
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.GuildCommand); return Fail("Unavailable", r.OperationId, "Guild database is unavailable."); }
        catch (OverflowException) { return Fail("LimitExceeded", r.OperationId, "Guild limit reached."); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.GuildCommand); return Fail("Unavailable", r.OperationId, "Guild schema is invalid."); }
        catch (ObjectDisposedException) { _database.MarkSchemaInvalid(); _database.SaveMetrics.RecordFailure(ProgressSaveOperation.GuildCommand); return Fail("Unavailable", r.OperationId, "Guild schema is invalid."); }
    }

    private async Task<GuildResponse> ReplayRecordedCoreAsync(GuildCommandRequest r, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct);
            await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            await _database.EnsureCurrentGenerationAsync(c, t, ct);
            await LockUserAsync(c, t, r.UserId, ct);
            if (!await IsCurrentConsumerAsync(c, t, r, ct))
            {
                await t.RollbackAsync(ct);
                return Fail("ConsumerSuperseded", r.OperationId, "The consumer owner is newer.");
            }
            Stored? stored = await LoadStoredForReplayAsync(c, t, r, ct);
            if (stored is null) { await t.CommitAsync(ct); return Fail("NotRecorded", r.OperationId, "Guild command is not recorded."); }
            if (stored.Hash != Hash(r) || stored.Operation != r.Operation)
            {
                await t.RollbackAsync(ct);
                return Fail("IdempotencyConflict", r.OperationId, "Operation id has different input.");
            }
            GuildResponse? replay = Deserialize(stored, r);
            if (replay is null)
            {
                _database.MarkSchemaInvalid();
                await t.RollbackAsync(ct);
                return Fail("Unavailable", r.OperationId, "Stored guild result is invalid.");
            }
            await t.CommitAsync(ct);
            return replay;
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return Fail("Unavailable", r.OperationId, "Guild database is unavailable."); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return Fail("Unavailable", r.OperationId, "Guild schema is invalid."); }
        catch (ObjectDisposedException) { _database.MarkSchemaInvalid(); return Fail("Unavailable", r.OperationId, "Guild schema is invalid."); }
    }

    private async Task<GuildResponse> KickAsync(NpgsqlConnection c,NpgsqlTransaction t,GuildCommandRequest r,string hash,CancellationToken ct)
    {
        if(r.UserId==r.TargetUserId)return await RecordAsync(c,t,r,hash,Fail("InvalidTarget",r.OperationId,"Cannot kick self."),ct);
        object? found=await ScalarAsync(c,t,"SELECT guild_id FROM trade_proof.guild_member WHERE user_id=@u;",ct,("u",r.UserId));
        if(found is not string guild)return await RecordAsync(c,t,r,hash,Fail("InvalidState",r.OperationId,"User has no guild."),ct);
        await using var q=new NpgsqlCommand("SELECT name,master_user_id,revision FROM trade_proof.guild_state WHERE guild_id=@g AND state='Active' FOR UPDATE;",c,t);q.Parameters.AddWithValue("g",guild);await using var rd=await q.ExecuteReaderAsync(ct);if(!await rd.ReadAsync(ct)){await rd.CloseAsync();return await RecordAsync(c,t,r,hash,Fail("InvalidState",r.OperationId,"Guild is unavailable."),ct);}string name=rd.GetString(0),master=rd.GetString(1);long rev=rd.GetInt64(2);await rd.CloseAsync();
        if(master!=r.UserId)return await RecordAsync(c,t,r,hash,Fail("NotMaster",r.OperationId,"Only master may kick."),ct);if(rev==long.MaxValue)return await RecordAsync(c,t,r,hash,Fail("LimitExceeded",r.OperationId,"Guild limit reached."),ct);
        object? target=await ScalarAsync(c,t,"SELECT 1 FROM trade_proof.guild_member WHERE guild_id=@g AND user_id=@u;",ct,("g",guild),("u",r.TargetUserId));if(target is null)return await RecordAsync(c,t,r,hash,Fail("InvalidTarget",r.OperationId,"Target is not a member."),ct);
        await ExecuteAsync(c,t,"DELETE FROM trade_proof.guild_member WHERE user_id=@u; UPDATE trade_proof.guild_state SET revision=@r,updated_at=clock_timestamp() WHERE guild_id=@g;",ct,("u",r.TargetUserId),("r",checked(rev+1)),("g",guild));GuildResponse response=await SnapshotAsync(c,t,guild,ct);response.Outcome="Changed";response.OperationId=r.OperationId;response.GuildName=name;return await RecordAsync(c,t,r,hash,response,ct);
    }

    private async Task<GuildResponse> LeaveAsync(NpgsqlConnection c,NpgsqlTransaction t,GuildCommandRequest r,string hash,CancellationToken ct)
    {
        object? found=await ScalarAsync(c,t,"SELECT guild_id FROM trade_proof.guild_member WHERE user_id=@u;",ct,("u",r.UserId));
        if(found is not string guild) return await RecordAsync(c,t,r,hash,Fail("InvalidState",r.OperationId,"User has no guild."),ct);
        await using var q=new NpgsqlCommand("SELECT name,master_user_id,revision FROM trade_proof.guild_state WHERE guild_id=@g AND state='Active' FOR UPDATE;",c,t);q.Parameters.AddWithValue("g",guild);await using var rd=await q.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct)){await rd.CloseAsync();return await RecordAsync(c,t,r,hash,Fail("InvalidState",r.OperationId,"Guild is unavailable."),ct);} string name=rd.GetString(0),master=rd.GetString(1);long rev=rd.GetInt64(2);await rd.CloseAsync();
        if(rev==long.MaxValue) return await RecordAsync(c,t,r,hash,Fail("LimitExceeded",r.OperationId,"Guild limit reached."),ct);
        long count=(long)(await ScalarAsync(c,t,"SELECT count(*) FROM trade_proof.guild_member WHERE guild_id=@g;",ct,("g",guild))??0L);
        await ExecuteAsync(c,t,"DELETE FROM trade_proof.guild_member WHERE user_id=@u;",ct,("u",r.UserId));
        if(count==1){await ExecuteAsync(c,t,"UPDATE trade_proof.guild_state SET state='Disbanded',master_user_id=NULL,revision=@r,updated_at=clock_timestamp() WHERE guild_id=@g;",ct,("r",checked(rev+1)),("g",guild));return await RecordAsync(c,t,r,hash,new(){Outcome="Changed",Recorded=true,OperationId=r.OperationId,GuildId=guild,GuildName=name,Revision=checked(rev+1)},ct);}
        if(master==r.UserId){object? next=await ScalarAsync(c,t,"SELECT user_id FROM trade_proof.guild_member WHERE guild_id=@g ORDER BY join_order LIMIT 1;",ct,("g",guild));master=(string)next!;}
        await ExecuteAsync(c,t,"UPDATE trade_proof.guild_state SET master_user_id=@m,revision=@r,updated_at=clock_timestamp() WHERE guild_id=@g;",ct,("m",master),("r",checked(rev+1)),("g",guild)); GuildResponse response=await SnapshotAsync(c,t,guild,ct);response.Outcome="Changed";response.OperationId=r.OperationId;return await RecordAsync(c,t,r,hash,response,ct);
    }

    private async Task<GuildResponse> AcceptInviteAsync(NpgsqlConnection c, NpgsqlTransaction t, GuildCommandRequest r, string hash, CancellationToken ct)
    {
        if (await ScalarAsync(c, t, "SELECT guild_id FROM trade_proof.guild_member WHERE user_id=@u;", ct, ("u", r.UserId)) is not null)
            return await RecordAsync(c, t, r, hash, Fail("InvalidState", r.OperationId, "User already belongs to a guild."), ct);
        await using var state = new NpgsqlCommand("SELECT name,master_user_id,revision,next_join_order FROM trade_proof.guild_state WHERE guild_id=@g AND state='Active' FOR UPDATE;", c, t);
        state.Parameters.AddWithValue("g", r.GuildId);
        await using var reader = await state.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) { await reader.CloseAsync(); return await RecordAsync(c,t,r,hash,Fail("InviteExpired",r.OperationId,"Guild is unavailable."),ct); }
        string name = reader.GetString(0); string master = reader.GetString(1); long revision = reader.GetInt64(2); long joinOrder = reader.GetInt64(3);
        await reader.CloseAsync();
        long count = (long)(await ScalarAsync(c,t,"SELECT count(*) FROM trade_proof.guild_member WHERE guild_id=@g;",ct,("g",r.GuildId)) ?? 0L);
        if (count >= 50) return await RecordAsync(c,t,r,hash,Fail("GuildFull",r.OperationId,"Guild is full."),ct);
        if (revision == long.MaxValue || joinOrder == long.MaxValue) return await RecordAsync(c,t,r,hash,Fail("LimitExceeded",r.OperationId,"Guild limit reached."),ct);
        await ExecuteAsync(c,t,"INSERT INTO trade_proof.guild_member(user_id,guild_id,join_order) VALUES(@u,@g,@j); UPDATE trade_proof.guild_state SET revision=@r,next_join_order=@n,updated_at=clock_timestamp() WHERE guild_id=@g;",ct,("u",r.UserId),("g",r.GuildId),("j",joinOrder),("r",checked(revision+1)),("n",checked(joinOrder+1)));
        GuildResponse response = await SnapshotAsync(c,t,r.GuildId,ct); response.Outcome="Changed"; response.Recorded=true; response.OperationId=r.OperationId; response.GuildName=name; response.MasterUserId=master;
        return await RecordAsync(c,t,r,hash,response,ct);
    }

    private async Task<GuildResponse> ReadCoreAsync(GuildReadRequest r, CancellationToken ct)
    {
        try
        {
            await using NpgsqlConnection c = await _database.OpenConnectionAsync(ct); await using NpgsqlTransaction t = await c.BeginTransactionAsync(ct);
            if (!await ProgressRuntimeGate.TryEnterAsync(c,t,ct)) return Fail("Unavailable", null, "Guild cutover is unavailable.");
            await _database.EnsureCurrentGenerationAsync(c,t,ct); if(r.ReadKind=="InviteEligibility") await LockUsersAsync(c,t,[r.UserId,r.TargetUserId],ct); else await LockUserAsync(c,t,r.UserId,ct);
            if (!await IsCurrentConsumerAsync(c,t,r,ct)) { await t.RollbackAsync(ct); return Fail("ConsumerSuperseded", null, "The consumer owner is newer."); }
            if (!await ProgressRuntimeGate.AllowsAsync(_database,c,t,ct) || !await GuildReadyAsync(c,t,ct)) { await t.RollbackAsync(ct); return Fail("Unavailable", null, "Guild cutover is not ready."); }
            if(r.ReadKind=="InviteEligibility") { GuildResponse e=await InviteEligibilityAsync(c,t,r,ct);await t.CommitAsync(ct);return e; }
            object? guildValue = await ScalarAsync(c,t,"SELECT guild_id FROM trade_proof.guild_member WHERE user_id=@u;",ct,("u",r.UserId));
            if (guildValue is not string guildId) { await t.CommitAsync(ct); return Fail("InvalidState",null,"User has no guild."); }
            GuildResponse response = await SnapshotAsync(c,t,guildId,ct); await t.CommitAsync(ct); return response;
        }
        catch (NpgsqlException e) { _database.ObserveDatabaseFailure(e); return Fail("Unavailable",null,"Guild database is unavailable."); }
        catch (InvalidCastException) { _database.MarkSchemaInvalid(); return Fail("Unavailable", null, "Guild schema is invalid."); }
        catch (ObjectDisposedException) { _database.MarkSchemaInvalid(); return Fail("Unavailable", null, "Guild schema is invalid."); }
    }

    private static async Task<GuildResponse> InviteEligibilityAsync(NpgsqlConnection c,NpgsqlTransaction t,GuildReadRequest r,CancellationToken ct)
    { if(await ScalarAsync(c,t,"SELECT 1 FROM trade_proof.guild_member WHERE user_id=@u;",ct,("u",r.TargetUserId)) is not null)return Fail("InvalidState",null,"Target already belongs to a guild.");object? found=await ScalarAsync(c,t,"SELECT guild_id FROM trade_proof.guild_member WHERE user_id=@u;",ct,("u",r.UserId));if(found is not string guild)return Fail("InvalidState",null,"Actor has no guild.");await using var q=new NpgsqlCommand("SELECT name,master_user_id,revision FROM trade_proof.guild_state WHERE guild_id=@g AND state='Active' FOR UPDATE;",c,t);q.Parameters.AddWithValue("g",guild);await using var rd=await q.ExecuteReaderAsync(ct);if(!await rd.ReadAsync(ct))return Fail("InvalidState",null,"Guild unavailable.");string name=rd.GetString(0),master=rd.GetString(1);long rev=rd.GetInt64(2);await rd.CloseAsync();if(master!=r.UserId)return Fail("NotMaster",null,"Only master may invite.");long count=(long)(await ScalarAsync(c,t,"SELECT count(*) FROM trade_proof.guild_member WHERE guild_id=@g;",ct,("g",guild))??0L);return count>=50?Fail("GuildFull",null,"Guild is full."):new(){Outcome="Changed",GuildId=guild,GuildName=name,MasterUserId=master,Revision=rev}; }

    private static async Task<GuildResponse> SnapshotAsync(NpgsqlConnection c,NpgsqlTransaction t,string guildId,CancellationToken ct)
    { await using var q=new NpgsqlCommand("SELECT name,master_user_id,revision FROM trade_proof.guild_state WHERE guild_id=@g AND state='Active' FOR UPDATE;",c,t); q.Parameters.AddWithValue("g",guildId); await using var rd=await q.ExecuteReaderAsync(ct); if(!await rd.ReadAsync(ct)) return Fail("InvalidState",null,"Guild is unavailable."); string name=rd.GetString(0), master=rd.GetString(1); long rev=rd.GetInt64(2); await rd.CloseAsync(); var members=new List<GuildMemberSnapshot>(); await using var m=new NpgsqlCommand("SELECT user_id,join_order FROM trade_proof.guild_member WHERE guild_id=@g ORDER BY join_order;",c,t); m.Parameters.AddWithValue("g",guildId); await using var mr=await m.ExecuteReaderAsync(ct); while(await mr.ReadAsync(ct)) members.Add(new(){UserId=mr.GetString(0),JoinOrder=mr.GetInt64(1)}); return new(){Outcome="Ok",GuildId=guildId,GuildName=name,MasterUserId=master,Revision=rev,Members=members.ToArray()}; }
    private async Task<GuildResponse> RecordAsync(NpgsqlConnection c, NpgsqlTransaction t, GuildCommandRequest r, string hash, GuildResponse response, CancellationToken ct)
    {
        response.Recorded = true;
        await ExecuteAsync(c, t, "INSERT INTO trade_proof.guild_command_result(actor_user_id,session_epoch,operation_id,request_sha256,operation,outcome,payload) VALUES(@u,@s,@id,decode(@h,'hex'),@o,@out,CAST(@p AS jsonb));", ct,
            ("u", r.UserId), ("s", r.SessionEpoch), ("id", Guid.ParseExact(r.OperationId,"D")), ("h",hash), ("o",r.Operation), ("out",response.Outcome), ("p",JsonSerializer.Serialize(response)));
        await t.CommitAsync(ct);
        return CloneResponse(response);
    }

    private static async Task<Stored?> LoadStoredAsync(NpgsqlConnection c, NpgsqlTransaction t, GuildCommandRequest r, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT encode(request_sha256,'hex'),operation,outcome,payload::text FROM trade_proof.guild_command_result WHERE actor_user_id=@u AND session_epoch=@s AND operation_id=@id FOR UPDATE;",c,t);
        q.Parameters.AddWithValue("u",r.UserId); q.Parameters.AddWithValue("s",r.SessionEpoch); q.Parameters.AddWithValue("id",Guid.ParseExact(r.OperationId,"D"));
        await using var rd=await q.ExecuteReaderAsync(ct);
        return await rd.ReadAsync(ct) ? new(rd.GetString(0),rd.GetString(1),rd.GetString(2),rd.GetString(3)) : null;
    }

    /// <summary>The replay read binds the result row to the exact authenticated session registration as well.</summary>
    private static async Task<Stored?> LoadStoredForReplayAsync(NpgsqlConnection c, NpgsqlTransaction t, GuildCommandRequest r, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT encode(r.request_sha256,'hex'),r.operation,r.outcome,r.payload::text FROM trade_proof.guild_command_result r JOIN trade_proof.session_registration s ON s.user_id=r.actor_user_id AND s.session_epoch=r.session_epoch WHERE r.actor_user_id=@u AND r.session_epoch=@s AND r.operation_id=@id AND s.auth_session_id=@a FOR UPDATE OF r;", c, t);
        q.Parameters.AddWithValue("u", r.UserId); q.Parameters.AddWithValue("s", r.SessionEpoch); q.Parameters.AddWithValue("id", Guid.ParseExact(r.OperationId, "D")); q.Parameters.AddWithValue("a", Guid.ParseExact(r.AuthSessionId, "D"));
        await using NpgsqlDataReader rd = await q.ExecuteReaderAsync(ct); if (!await rd.ReadAsync(ct)) return null;
        return new Stored(rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetString(3));
    }

    private static GuildResponse? Deserialize(Stored stored, GuildCommandRequest r)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(stored.Payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !HasExactResponseShape(root)) return null;
            GuildResponse? response = JsonSerializer.Deserialize<GuildResponse>(stored.Payload);
            if (response is null || !ValidateStoredResponse(response, stored.Outcome, r)) return null;
            return CloneResponse(response);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool HasExactResponseShape(JsonElement root)
    {
        string[] expected=["Outcome","Recorded","OperationId","GuildId","GuildName","MasterUserId","Revision","Members","Message"];
        var names=root.EnumerateObject().Select(x=>x.Name).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        if (!names.SequenceEqual(expected.OrderBy(x=>x,StringComparer.Ordinal),StringComparer.Ordinal)) return false;
        return root.GetProperty("Outcome").ValueKind==JsonValueKind.String && root.GetProperty("Recorded").ValueKind is JsonValueKind.True or JsonValueKind.False &&
               root.GetProperty("OperationId").ValueKind==JsonValueKind.String && root.GetProperty("GuildId").ValueKind==JsonValueKind.String &&
               root.GetProperty("GuildName").ValueKind==JsonValueKind.String && root.GetProperty("MasterUserId").ValueKind==JsonValueKind.String &&
               root.GetProperty("Revision").TryGetInt64(out _) && root.GetProperty("Members").ValueKind==JsonValueKind.Array && root.GetProperty("Message").ValueKind==JsonValueKind.String &&
               root.GetProperty("Members").EnumerateArray().All(member => member.ValueKind==JsonValueKind.Object &&
                   member.EnumerateObject().Select(x=>x.Name).OrderBy(x=>x,StringComparer.Ordinal).SequenceEqual(["JoinOrder","UserId"],StringComparer.Ordinal) &&
                   member.GetProperty("UserId").ValueKind==JsonValueKind.String && member.GetProperty("JoinOrder").TryGetInt64(out _));
    }

    private static bool ValidateStoredResponse(GuildResponse x, string databaseOutcome, GuildCommandRequest r)
    {
        if (!x.Recorded || x.OperationId != r.OperationId || x.Outcome != databaseOutcome || x.Members is null || x.Members.Length > 50 || x.Message.Length > 1024 || !AllowedOutcome(r.Operation,x.Outcome)) return false;
        if (x.Outcome != "Changed")
            return x.GuildId==string.Empty && x.GuildName==string.Empty && x.MasterUserId==string.Empty && x.Revision==0 && x.Members.Length==0 && x.Message.Length>0;
        if (x.Message.Length!=0 || !ValidGuildId(x.GuildId) || !ValidGuildName(x.GuildName) || x.Revision<=0 || !ValidMembers(x.Members)) return false;
        return r.Operation switch
        {
            "Create" => x.Revision==1 && x.MasterUserId==r.UserId && x.Members.Length==1 && x.Members[0].UserId==r.UserId && x.Members[0].JoinOrder==1,
            "AcceptInvite" => x.GuildId==r.GuildId && x.Members.Length is >=2 and <=50 && x.Members.Any(m=>m.UserId==r.UserId) && ValidMasterMember(x),
            "Leave" => x.Members.Length==0 ? x.MasterUserId==string.Empty : x.Members.Length is >=1 and <=49 && !x.Members.Any(m=>m.UserId==r.UserId) && ValidMasterMember(x),
            "Kick" => x.Members.Length is >=1 and <=49 && x.MasterUserId==r.UserId && x.Members.Any(m=>m.UserId==r.UserId) && !x.Members.Any(m=>m.UserId==r.TargetUserId),
            _ => false
        };
    }

    private static bool AllowedOutcome(string operation,string outcome) => operation switch
    {
        "Create" => outcome is "Changed" or "InvalidState" or "NameInvalid",
        "AcceptInvite" => outcome is "Changed" or "InvalidState" or "InviteExpired" or "GuildFull" or "LimitExceeded",
        "Leave" => outcome is "Changed" or "InvalidState" or "LimitExceeded",
        "Kick" => outcome is "Changed" or "InvalidState" or "InvalidTarget" or "NotMaster" or "LimitExceeded",
        _ => false
    };

    private static bool ValidMembers(IReadOnlyList<GuildMemberSnapshot> members)
    {
        long previous=0; var users=new HashSet<string>(StringComparer.Ordinal);
        foreach (GuildMemberSnapshot member in members)
        {
            if (!ValidUser(member.UserId) || !users.Add(member.UserId) || member.JoinOrder<=0 || member.JoinOrder<=previous) return false;
            previous=member.JoinOrder;
        }
        return true;
    }

    private static bool ValidMasterMember(GuildResponse response) => ValidUser(response.MasterUserId) && response.Members.Any(member=>member.UserId==response.MasterUserId);
    private static bool ValidGuildName(string? value) => !string.IsNullOrWhiteSpace(value) && value==value.Trim() && value.Length is >=1 and <=24 && Encoding.UTF8.GetByteCount(value)<=96;
    private static bool ValidUser(string? value) => InputRules.IsUserId(value) && value==value!.Trim() && Encoding.UTF8.GetByteCount(value)<=512 && !value.Any(char.IsControl);
    private static async Task<bool> GuildReadyAsync(NpgsqlConnection c,NpgsqlTransaction t,CancellationToken ct) => await ScalarAsync(c,t,"SELECT state='Ready' FROM trade_proof.guild_cutover_state WHERE id=1;",ct) is true;
    private static Task<bool> IsCurrentConsumerAsync(NpgsqlConnection c,NpgsqlTransaction t,GuildCommandRequest r,CancellationToken ct) => IsCurrentConsumerCoreAsync(c,t,r.UserId,r.SessionEpoch,r.AuthSessionId,r.ConsumerEpoch,r.ConsumerClaimId,r.GatewayInstanceId,r.RoutingOwnerFencingToken,ct);
    private static Task<bool> IsCurrentConsumerAsync(NpgsqlConnection c,NpgsqlTransaction t,GuildReadRequest r,CancellationToken ct) => IsCurrentConsumerCoreAsync(c,t,r.UserId,r.SessionEpoch,r.AuthSessionId,r.ConsumerEpoch,r.ConsumerClaimId,r.GatewayInstanceId,r.RoutingOwnerFencingToken,ct);
    private static async Task<bool> IsCurrentConsumerCoreAsync(NpgsqlConnection c,NpgsqlTransaction t,string user,long session,string auth,long epoch,string claim,string gateway,long token,CancellationToken ct) => await ScalarAsync(c,t,"SELECT 1 FROM trade_proof.session_registration s JOIN trade_proof.player_progress_consumer p ON p.user_id=s.user_id WHERE s.user_id=@u AND s.auth_session_id=@a AND s.session_epoch=@s AND p.auth_session_id=@a AND p.session_epoch=@s AND p.consumer_epoch=@e AND p.consumer_claim_id=@c AND p.gateway_instance_id=@g AND p.routing_owner_fencing_token=@t;",ct,("u",user),("a",Guid.ParseExact(auth,"D")),("s",session),("e",epoch),("c",Guid.ParseExact(claim,"D")),("g",gateway),("t",token)) is not null;
    private static Task LockUserAsync(NpgsqlConnection c,NpgsqlTransaction t,string user,CancellationToken ct)=>ExecuteAsync(c,t,"SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@k,0));",ct,("k","trade-user:"+user));
    private static async Task LockUsersAsync(NpgsqlConnection c,NpgsqlTransaction t,IEnumerable<string> users,CancellationToken ct){foreach(string user in users.Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal))await LockUserAsync(c,t,user,ct);}
    private static async Task<object?> ScalarAsync(NpgsqlConnection c,NpgsqlTransaction t,string sql,CancellationToken ct,params (string,object?)[] p){await using var q=new NpgsqlCommand(sql,c,t);Add(q,p);return await q.ExecuteScalarAsync(ct);} private static async Task<int> ExecuteAsync(NpgsqlConnection c,NpgsqlTransaction t,string sql,CancellationToken ct,params (string,object?)[] p){await using var q=new NpgsqlCommand(sql,c,t);Add(q,p);return await q.ExecuteNonQueryAsync(ct);} private static void Add(NpgsqlCommand q,IEnumerable<(string,object?)> p){foreach(var x in p)q.Parameters.AddWithValue(x.Item1,x.Item2??DBNull.Value);}
    private static bool ValidCommand(GuildCommandRequest? r) => r is not null && r.ProtocolVersion==2 && ValidTuple(r) && CanonicalNonEmptyGuid(r.OperationId) && r.Operation is "Create" or "AcceptInvite" or "Leave" or "Kick" &&
        (r.Operation=="Create" ? r.GuildId==string.Empty && r.FromUserId==string.Empty && r.InviteRevision==0 && r.TargetUserId==string.Empty :
         r.Operation=="AcceptInvite" ? r.Name==string.Empty && ValidGuildId(r.GuildId) && InputRules.IsUserId(r.FromUserId) && r.InviteRevision>0 && r.TargetUserId==string.Empty :
         r.Operation=="Leave" ? r.Name==string.Empty && r.GuildId==string.Empty && r.FromUserId==string.Empty && r.InviteRevision==0 && r.TargetUserId==string.Empty :
         r.Name==string.Empty && r.GuildId==string.Empty && r.FromUserId==string.Empty && r.InviteRevision==0 && InputRules.IsUserId(r.TargetUserId));
    private static bool ValidRead(GuildReadRequest? r) => r is not null && r.ProtocolVersion==2 && ValidTuple(r) && r.ReadKind is "OwnSnapshot" or "InviteEligibility" && (r.ReadKind=="OwnSnapshot" ? r.TargetUserId==string.Empty : InputRules.IsUserId(r.TargetUserId) && r.TargetUserId!=r.UserId);
    private static bool ValidTuple(GuildCommandRequest r) => ValidTupleCore(r.UserId,r.SessionEpoch,r.AuthSessionId,r.ConsumerEpoch,r.ConsumerClaimId,r.GatewayInstanceId,r.RoutingOwnerFencingToken);
    private static bool ValidTuple(GuildReadRequest r) => ValidTupleCore(r.UserId,r.SessionEpoch,r.AuthSessionId,r.ConsumerEpoch,r.ConsumerClaimId,r.GatewayInstanceId,r.RoutingOwnerFencingToken);
    private static bool ValidTupleCore(string user,long session,string auth,long epoch,string claim,string gateway,long token) => InputRules.IsUserId(user) && session>0 && epoch>0 && token>0 && CanonicalNonEmptyGuid(auth) && CanonicalNonEmptyGuid(claim) && !string.IsNullOrWhiteSpace(gateway) && gateway==gateway.Trim() && gateway.Length<=128 && Encoding.UTF8.GetByteCount(gateway)<=512;
    private static bool CanonicalNonEmptyGuid(string? value) => Guid.TryParseExact(value,"D",out Guid id) && id!=Guid.Empty && value==id.ToString("D");
    private static bool ValidGuildId(string? value) => !string.IsNullOrWhiteSpace(value) && value==value.Trim() && value.Length is >=1 and <=128 && Encoding.UTF8.GetByteCount(value)<=512 && !value.Any(char.IsControl);
    private static GuildCommandRequest Freeze(GuildCommandRequest r)=>new(){ProtocolVersion=r.ProtocolVersion,UserId=r.UserId,SessionEpoch=r.SessionEpoch,AuthSessionId=r.AuthSessionId,ConsumerEpoch=r.ConsumerEpoch,ConsumerClaimId=r.ConsumerClaimId,GatewayInstanceId=r.GatewayInstanceId,RoutingOwnerFencingToken=r.RoutingOwnerFencingToken,OperationId=r.OperationId,Operation=r.Operation,Name=r.Name,GuildId=r.GuildId,FromUserId=r.FromUserId,InviteRevision=r.InviteRevision,TargetUserId=r.TargetUserId};
    private static GuildReadRequest Freeze(GuildReadRequest r)=>new(){ProtocolVersion=r.ProtocolVersion,UserId=r.UserId,SessionEpoch=r.SessionEpoch,AuthSessionId=r.AuthSessionId,ConsumerEpoch=r.ConsumerEpoch,ConsumerClaimId=r.ConsumerClaimId,GatewayInstanceId=r.GatewayInstanceId,RoutingOwnerFencingToken=r.RoutingOwnerFencingToken,ReadKind=r.ReadKind,TargetUserId=r.TargetUserId};
    private static GuildResponse CloneResponse(GuildResponse r)=>new(){Outcome=r.Outcome,Recorded=r.Recorded,OperationId=r.OperationId,GuildId=r.GuildId,GuildName=r.GuildName,MasterUserId=r.MasterUserId,Revision=r.Revision,Members=r.Members?.Select(m=>new GuildMemberSnapshot{UserId=m.UserId,JoinOrder=m.JoinOrder}).ToArray()??[],Message=r.Message};
    private static GuildResponse Fail(string outcome,string? id,string message)=>new(){Outcome=outcome,OperationId=id??string.Empty,Message=message};
    private static string Hash(GuildCommandRequest r)
    {
        using var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(h,"guild-command-v2"); AppendField(h,r.UserId); AppendField(h,r.OperationId); AppendField(h,r.Operation); AppendField(h,r.Name); AppendField(h,r.GuildId); AppendField(h,r.FromUserId); AppendField(h,r.InviteRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)); AppendField(h,r.TargetUserId);
        return Convert.ToHexStringLower(h.GetHashAndReset());
    }
    private static void AppendField(IncrementalHash h,string value){byte[] bytes=Encoding.UTF8.GetBytes(value); h.AppendData(BitConverter.GetBytes(bytes.Length)); h.AppendData(bytes);}
    private sealed record Stored(string Hash,string Operation,string Outcome,string Payload);
}
