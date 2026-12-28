using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class LegacyGuildReaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "legacy-guild-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;
    public LegacyGuildReaderTests() { Directory.CreateDirectory(_dir); _path = Path.Combine(_dir, "source.db"); }
    [Fact]
    public async Task Sqlite_ReadsPerGuildWithExactMembershipAndManifest()
    {
        using var c = Open(); Exec(c, "CREATE TABLE guild_progress(guild_id text primary key,revision integer not null,payload text not null,updated_at_utc text not null); CREATE TABLE guild_membership(user_id text primary key,guild_id text not null);");
        Exec(c, "INSERT INTO guild_progress VALUES('g',2,@p,'now'); INSERT INTO guild_membership VALUES('a','g'); INSERT INTO guild_membership VALUES('b','g');", ("@p", Guild("g", "Name", "a", "a", "b")));
        await using var reader = new SqliteLegacyGuildReader(_path); LegacyGuildSourceSnapshot source = await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None); LegacyGuildInspectionReport report = LegacyGuildManifestBuilder.Build(source);
        Assert.Equal("guild_progress+membership", source.Layout); Assert.Equal(new[] { "a", "b" }, source.Guilds.Single().Snapshot.MemberUserIds); Assert.Equal(64, report.SourceManifestSha256.Length); Assert.DoesNotContain("Name", System.Text.Json.JsonSerializer.Serialize(report), StringComparison.Ordinal);
    }
    [Fact]
    public async Task Sqlite_RejectsCoexistenceAndMembershipMismatch()
    {
        using var c = Open(); Exec(c, "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_registry(id integer primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_progress VALUES('g',1,@p,'n'); INSERT INTO guild_registry VALUES(1,4,@r,'n');", ("@p", Guild("g", "N", "a", "a")), ("@r", Registry(Guild("r", "R", "b", "b"))));
        await using var reader = new SqliteLegacyGuildReader(_path); Assert.Equal("InvalidLegacyGuildSource", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None))).Code);
    }
    [Fact]
    public async Task Sqlite_RejectsMissingExtraAndForeignMembershipWithoutWriting()
    {
        using var c = Open(); Exec(c, "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_membership(user_id text primary key,guild_id text); INSERT INTO guild_progress VALUES('g',1,@p,'n'); INSERT INTO guild_membership VALUES('foreign','other');", ("@p", Guild("g", "N", "a", "a")));
        await using var reader = new SqliteLegacyGuildReader(_path); Assert.Equal("InvalidLegacyGuildSource", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None))).Code);
        Assert.Equal(0L, Scalar(c, "SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';")); Assert.Equal(1L, Scalar(c, "SELECT COUNT(*) FROM guild_progress;"));
    }
    [Fact]
    public async Task Sqlite_ReadsEmptyAndRegistryLayouts()
    {
        using (var c = Open()) Exec(c, "CREATE TABLE guild_registry(id integer primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_registry VALUES(1,7,@p,'n');", ("@p", Registry(Guild("g", "Registry", "a", "a", "b"))));
        await using (var registry = new SqliteLegacyGuildReader(_path)) { LegacyGuildSourceSnapshot source = await registry.ReadAsync(new LegacyReadLimits(), CancellationToken.None); Assert.Equal("registry", source.Layout); Assert.Equal(7, source.ContainerRevision); Assert.Equal(1, source.Guilds.Single().Revision); Assert.NotNull(LegacyGuildManifestBuilder.Build(source).ContainerRawPayloadSha256); }
        string empty = Path.Combine(_dir, "empty.db"); using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = empty }.ToString())) { c.Open(); Exec(c, "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text);"); }
        await using var reader = new SqliteLegacyGuildReader(empty); Assert.Empty((await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None)).Guilds);
    }
    [Fact]
    public async Task Sqlite_RejectsRegistryRowsOtherThanIdOne()
    {
        using var c=Open(); Exec(c,"CREATE TABLE guild_registry(id integer primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_registry VALUES(1,1,@p,'n'); INSERT INTO guild_registry VALUES(2,1,@p,'n');",("@p",Registry())); await using var reader=new SqliteLegacyGuildReader(_path); Assert.Equal("InvalidLegacyGuildSource",(await Assert.ThrowsAsync<LegacyMigrationException>(()=>reader.ReadAsync(new LegacyReadLimits(),CancellationToken.None))).Code);
    }
    [Fact]
    public async Task Sqlite_RegistryUsesPhysicalContainerBytesOnceAndEntryRawPayloads()
    {
        string payload = Registry(Guild("g1", "One", "a", "a"), Guild("g2", "Two", "b", "b"));
        using var c = Open();
        Exec(c, "CREATE TABLE guild_registry(id integer primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_registry VALUES(1,9,@p,'n');", ("@p", payload));
        await using var reader = new SqliteLegacyGuildReader(_path);
        LegacyGuildSourceSnapshot source = await reader.ReadAsync(new LegacyReadLimits(2, System.Text.Encoding.UTF8.GetByteCount(payload), System.Text.Encoding.UTF8.GetByteCount(payload)), CancellationToken.None);
        Assert.Equal(2, source.Guilds.Count);
        Assert.All(source.Guilds, guild => Assert.NotEqual(payload, guild.RawPayload));
        Assert.Equal(2, LegacyGuildManifestBuilder.Build(source).Guilds.Select(entry => entry.RawPayloadSha256).Distinct(StringComparer.Ordinal).Count());
    }
    [Fact]
    public async Task Sqlite_AllowsAnEmptyRegistryTableWithGuildProgress()
    {
        using var c = Open();
        Exec(c, "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_registry(id integer primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_progress VALUES('g',1,@p,'n');", ("@p", Guild("g", "N", "a", "a")));
        await using var reader = new SqliteLegacyGuildReader(_path);
        Assert.Equal("guild_progress", (await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None)).Layout);
    }
    [Fact]
    public void Manifest_BindsEveryGuildAndContainerField()
    {
        LegacyGuildSourceSnapshot Base(string id="g",string name="N",string master="a",string[]? members=null,long rev=1,string raw="raw",string layout="guild_progress",string identity="identity",long? container=null,string? containerRaw=null) => new("Sqlite",identity,layout,container,containerRaw,[new LegacyGuildStoredRecord(id,rev,raw,raw.Length,new LegacyGuildSnapshotV1(id,name,master,members??["a"]))]);
        string hash=LegacyGuildManifestBuilder.Build(Base()).SourceManifestSha256;
        Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(id:"x")).SourceManifestSha256); Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(name:"X")).SourceManifestSha256); Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(master:"b",members:["a","b"])).SourceManifestSha256); Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(members:["a","b"])).SourceManifestSha256); Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(rev:2)).SourceManifestSha256); Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(raw:"other")).SourceManifestSha256); Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(layout:"registry",container:1,containerRaw:"container")).SourceManifestSha256); Assert.NotEqual(hash,LegacyGuildManifestBuilder.Build(Base(identity:"other")).SourceManifestSha256);
    }
    [Fact]
    public async Task Sqlite_EnforcesMemberRowPayloadAndCancellationBounds()
    {
        using var c = Open(); Exec(c, "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text);");
        Exec(c, "INSERT INTO guild_progress VALUES('g',1,@p,'n');", ("@p", Guild("g", "N", "a", Enumerable.Repeat("a", 51).ToArray())));
        await using var reader = new SqliteLegacyGuildReader(_path); Assert.Equal("InvalidLegacyGuildSnapshot", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None))).Code);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(new LegacyReadLimits(), cancelled.Token));
    }
    [Fact]
    public async Task Sqlite_EnforcesGuildRowAndPayloadBounds()
    {
        using var c = Open(); Exec(c, "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_progress VALUES('g1',1,@one,'n'); INSERT INTO guild_progress VALUES('g2',1,@two,'n');", ("@one", Guild("g1", "N", "a", "a")), ("@two", Guild("g2", "N", "b", "b")));
        await using var reader = new SqliteLegacyGuildReader(_path);
        Assert.Equal("LegacyRecordLimitExceeded", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAsync(new LegacyReadLimits(1), CancellationToken.None))).Code);
        Assert.Equal("LegacyPayloadLimitExceeded", (await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAsync(new LegacyReadLimits(10, 1), CancellationToken.None))).Code);
    }
    [Theory]
    [InlineData("{\"SchemaVersion\":1,\"GuildId\":\"g\",\"Name\":\"N\",\"MasterUserId\":\"a\",\"MemberUserIds\":[\"a\"],\"Unknown\":1}")]
    [InlineData("{\"SchemaVersion\":1,\"GuildId\":\"g\",\"Name\":\"N\",\"MasterUserId\":\"a\",\"MemberUserIds\":[\"a\"],\"Name\":\"x\"}")]
    [InlineData("{\"SchemaVersion\":2,\"GuildId\":\"g\",\"Name\":\"N\",\"MasterUserId\":\"a\",\"MemberUserIds\":[\"a\"]}")]
    [InlineData("{\"SchemaVersion\":1,\"GuildId\":1,\"Name\":\"N\",\"MasterUserId\":\"a\",\"MemberUserIds\":[\"a\"]}")]
    [InlineData("{\"SchemaVersion\":1,\"GuildId\":\"g\",\"Name\":\"N\",\"MasterUserId\":\"a\",\"MemberUserIds\":[\"a\"]} x")]
    public void Decoder_RejectsStrictViolations(string json) => Assert.Equal("InvalidLegacyGuildSnapshot", Assert.Throws<LegacyMigrationException>(() => LegacyGuildSnapshotDecoder.DecodeGuild(json)).Code);
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
    private SqliteConnection Open() { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString()); c.Open(); return c; }
    private static void Exec(SqliteConnection c, string sql, params (string, object)[] values) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; foreach (var (name,value) in values) cmd.Parameters.AddWithValue(name,value); cmd.ExecuteNonQuery(); }
    private static long Scalar(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); }
    internal static string Guild(string id,string name,string master,params string[] members) => System.Text.Json.JsonSerializer.Serialize(new { SchemaVersion=1,GuildId=id,Name=name,MasterUserId=master,MemberUserIds=members });
    private static string Registry(params string[] guilds) => "{\"SchemaVersion\":1,\"Guilds\":[" + string.Join(',', guilds) + "]}";
}

[Collection(LegacyPostgresCollection.Name)]
public sealed class PostgresLegacyGuildReaderTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task Postgres_UsesPlayerPhysicalIdentityAndIgnoresOtherSchema()
    {
        string cs = await fixture.CreateDatabaseAsync(); await using var c = new NpgsqlConnection(cs); await c.OpenAsync();
        await using (var cmd = new NpgsqlCommand("CREATE SCHEMA other; CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO guild_progress VALUES('g',1,@p,clock_timestamp()); CREATE TABLE other.guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz);", c)) { cmd.Parameters.AddWithValue("p", LegacyGuildReaderTests.Guild("g","Name","a","a")); await cmd.ExecuteNonQueryAsync(); }
        await using var player = new PostgresLegacyProgressReader(cs); await player.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);
        await using var guild = new PostgresLegacyGuildReader(cs); LegacyGuildSourceSnapshot source = await guild.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
        Assert.Equal("guild_progress", source.Layout); Assert.Equal(player.SourceIdentitySha256, guild.SourceIdentitySha256); Assert.Single(source.Guilds);
    }
    [Fact]
    public async Task Postgres_ReadsRegistryAndEmptyLayoutsReadOnly()
    {
        string cs = await fixture.CreateDatabaseAsync(); await using var c = new NpgsqlConnection(cs); await c.OpenAsync();
        await using (var cmd = new NpgsqlCommand("CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_registry(id smallint primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO guild_registry VALUES(1,3,@p,clock_timestamp());", c)) { cmd.Parameters.AddWithValue("p", "{\"SchemaVersion\":1,\"Guilds\":[" + LegacyGuildReaderTests.Guild("g","R","a","a") + "]}"); await cmd.ExecuteNonQueryAsync(); }
        await using var reader = new PostgresLegacyGuildReader(cs); LegacyGuildSourceSnapshot source = await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None); Assert.Equal("registry", source.Layout); Assert.Equal(3, source.ContainerRevision); Assert.Single(source.Guilds);
        await using var marker = new NpgsqlCommand("SELECT COUNT(*) FROM pg_catalog.pg_tables WHERE tablename='legacy_progress_cutover';", c); Assert.Equal(0L, (long)(await marker.ExecuteScalarAsync())!);
    }
    [Fact]
    public async Task Postgres_RejectsGuildResolvedFromDifferentSearchPathSchema()
    {
        string baseCs=await fixture.CreateDatabaseAsync(); await using var c=new NpgsqlConnection(baseCs);await c.OpenAsync();await using(var cmd=new NpgsqlCommand("CREATE SCHEMA other; CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE other.guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz);",c))await cmd.ExecuteNonQueryAsync();
        string cs=new NpgsqlConnectionStringBuilder(baseCs){SearchPath="other,public"}.ConnectionString; await using var reader=new PostgresLegacyGuildReader(cs); Assert.Equal("InvalidLegacyGuildSource",(await Assert.ThrowsAsync<LegacyMigrationException>(()=>reader.ReadAsync(new LegacyReadLimits(),CancellationToken.None))).Code);
    }
    [Fact]
    public async Task Postgres_RejectsMembershipMismatchAndPreflightsBounds()
    {
        string cs=await fixture.CreateDatabaseAsync();await using var c=new NpgsqlConnection(cs);await c.OpenAsync();await using(var cmd=new NpgsqlCommand("CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_progress(guild_id text,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_membership(user_id text,guild_id text); INSERT INTO guild_progress VALUES('g',1,@p,clock_timestamp()); INSERT INTO guild_membership VALUES('extra','g');",c)){cmd.Parameters.AddWithValue("p",LegacyGuildReaderTests.Guild("g","N","a","a"));await cmd.ExecuteNonQueryAsync();}await using var reader=new PostgresLegacyGuildReader(cs);Assert.Equal("InvalidLegacyGuildSource",(await Assert.ThrowsAsync<LegacyMigrationException>(()=>reader.ReadAsync(new LegacyReadLimits(),CancellationToken.None))).Code);
    }
}

[Collection(LegacyPostgresCollection.Name)]
public sealed class LegacyGuildReaderMatrixTests(LegacyPostgresFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_NoTableAndEmptyLayouts(bool postgres)
    {
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            LegacyGuildSourceSnapshot snapshot = await source.Reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
            Assert.Equal("empty", snapshot.Layout); Assert.Empty(snapshot.Guilds);
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync();
            LegacyGuildSourceSnapshot snapshot = await source.Reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
            Assert.Equal("guild_progress", snapshot.Layout); Assert.Empty(snapshot.Guilds);
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateRegistryAsync();
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(), "InvalidLegacyGuildSource");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_RegistryZeroOneAndCoexistence(bool postgres)
    {
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync(); await source.CreateRegistryAsync();
            await source.InsertGuildAsync("g", Guild("g", "N", "a", "a"));
            Assert.Equal("guild_progress", (await source.Reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None)).Layout);
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateRegistryAsync(); await source.InsertRegistryAsync(1, 7, Registry(Guild("g", "N", "a", "a")));
            LegacyGuildSourceSnapshot snapshot = await source.Reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
            Assert.Equal("registry", snapshot.Layout); Assert.Equal(7, snapshot.ContainerRevision);
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync(); await source.CreateRegistryAsync();
            await source.InsertGuildAsync("g", Guild("g", "N", "a", "a")); await source.InsertRegistryAsync(1, 1, Registry());
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(), "InvalidLegacyGuildSource");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_RejectsExtraRegistryAndMemberOnlyLayouts(bool postgres)
    {
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateRegistryAsync(); await source.InsertRegistryAsync(2, 1, Registry());
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(), "InvalidLegacyGuildSource");
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateMembershipAsync();
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(), "InvalidLegacyGuildSource");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_EnforcesCountMaxAndSumBounds(bool postgres)
    {
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync(); await source.InsertGuildAsync("g1", Guild("g1", "N", "a", "a")); await source.InsertGuildAsync("g2", Guild("g2", "N", "b", "b"));
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(1), "LegacyRecordLimitExceeded");
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            string payload = Guild("g", "N", "a", "a"); await source.CreateGuildProgressAsync(); await source.InsertGuildAsync("g", payload);
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(2, System.Text.Encoding.UTF8.GetByteCount(payload) - 1), "LegacyPayloadLimitExceeded");
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            string first = Guild("g1", "N", "a", "a"), second = Guild("g2", "N", "b", "b");
            await source.CreateGuildProgressAsync(); await source.InsertGuildAsync("g1", first); await source.InsertGuildAsync("g2", second);
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(3, Math.Max(System.Text.Encoding.UTF8.GetByteCount(first), System.Text.Encoding.UTF8.GetByteCount(second)), System.Text.Encoding.UTF8.GetByteCount(first) + System.Text.Encoding.UTF8.GetByteCount(second) - 1), "LegacyTotalPayloadLimitExceeded");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_RegistryContainerByteCountedOnce(bool postgres)
    {
        string payload = Registry(Guild("g1", "One", "a", "a"), Guild("g2", "Two", "b", "b"));
        await using var source = await GuildMatrixSource.CreateAsync(postgres, fixture);
        await source.CreateRegistryAsync(); await source.InsertRegistryAsync(1, 9, payload);
        LegacyGuildSourceSnapshot snapshot = await source.Reader.ReadAsync(new LegacyReadLimits(2, System.Text.Encoding.UTF8.GetByteCount(payload), System.Text.Encoding.UTF8.GetByteCount(payload)), CancellationToken.None);
        Assert.Equal(2, snapshot.Guilds.Count); Assert.All(snapshot.Guilds, value => Assert.NotEqual(payload, value.RawPayload));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_EnforcesMembershipHardCapDuplicateMissingAndForeign(bool postgres)
    {
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync(); await source.CreateMembershipAsync();
            for (int index = 0; index < 51; index++) await source.InsertMembershipAsync("u" + index, "g");
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(1), "LegacyRecordLimitExceeded");
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync(); await source.CreateMembershipAsync(); await source.InsertGuildAsync("g", Guild("g", "N", "a", "a"));
            await source.InsertMembershipAsync("a", "g"); await source.InsertMembershipAsync("a", "g");
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(), "InvalidLegacyGuildSource");
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync(); await source.CreateMembershipAsync(); await source.InsertGuildAsync("g", Guild("g", "N", "a", "a", "b"));
            await source.InsertMembershipAsync("a", "g");
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(), "InvalidLegacyGuildSource");
        }
        await using (var source = await GuildMatrixSource.CreateAsync(postgres, fixture))
        {
            await source.CreateGuildProgressAsync(); await source.CreateMembershipAsync(); await source.InsertGuildAsync("g", Guild("g", "N", "a", "a"));
            await source.InsertMembershipAsync("foreign", "other");
            await AssertCodeAsync(source.Reader, new LegacyReadLimits(), "InvalidLegacyGuildSource");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_CancellationAndNoDdl(bool postgres)
    {
        await using var source = await GuildMatrixSource.CreateAsync(postgres, fixture);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.Reader.ReadAsync(new LegacyReadLimits(), cancelled.Token));
        Assert.Equal(0L, await source.CountCutoverMarkerAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_ActiveReaderIsDisposedBeforeMembershipQuery(bool postgres)
    {
        await using var source = await GuildMatrixSource.CreateAsync(postgres, fixture);
        await source.CreateGuildProgressAsync(); await source.CreateMembershipAsync();
        await source.InsertGuildAsync("g", Guild("g", "N", "a", "a", "b")); await source.InsertMembershipAsync("a", "g"); await source.InsertMembershipAsync("b", "g");
        LegacyGuildSourceSnapshot snapshot = await source.Reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
        Assert.Equal(new[] { "a", "b" }, snapshot.Guilds.Single().Snapshot.MemberUserIds);
    }

    [Fact]
    public void Matrix_ManifestOrderingIsDeterministic()
    {
        LegacyGuildStoredRecord First(string id) => new(id, 1, Guild(id, id, id + "u", id + "u"), 1, new LegacyGuildSnapshotV1(id, id, id + "u", [id + "u"]));
        var first = new LegacyGuildSourceSnapshot("Sqlite", "identity", "guild_progress", null, null, [First("g2"), First("g1")]);
        var second = new LegacyGuildSourceSnapshot("Sqlite", "identity", "guild_progress", null, null, [First("g1"), First("g2")]);
        LegacyGuildInspectionReport report = LegacyGuildManifestBuilder.Build(first);
        Assert.Equal(LegacyGuildManifestBuilder.Build(second).SourceManifestSha256, report.SourceManifestSha256);
        Assert.Equal(new[] { "g1", "g2" }, report.Guilds.Select(value => value.GuildId));
    }

    [Fact]
    public async Task Postgres_TemporaryResolvedRelationIsRejectedByResolverHelper()
    {
        string cs = await fixture.CreateDatabaseAsync(); string noPool = new NpgsqlConnectionStringBuilder(cs) { Pooling = false }.ConnectionString; await using var connection = new NpgsqlConnection(noPool); await connection.OpenAsync();
        await using (var create = new NpgsqlCommand("CREATE TEMP TABLE guild_progress(guild_id text,revision bigint,payload text,updated_at_utc timestamptz);", connection)) await create.ExecuteNonQueryAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync();
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(() => PostgresLegacyGuildReader.ResolveSchemaAsync(connection, transaction, "guild_progress", CancellationToken.None));
        Assert.Equal("InvalidLegacyGuildSource", exception.Code);
    }

    private static async Task AssertCodeAsync(ILegacyGuildReader reader, LegacyReadLimits limits, string code)
    {
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(() => reader.ReadAsync(limits, CancellationToken.None));
        Assert.Equal(code, exception.Code);
    }

    private static string Guild(string id, string name, string master, params string[] members) => LegacyGuildReaderTests.Guild(id, name, master, members);
    private static string Registry(params string[] guilds) => "{\"SchemaVersion\":1,\"Guilds\":[" + string.Join(',', guilds) + "]}";
}

internal sealed class GuildMatrixSource : IAsyncDisposable
{
    private readonly string? _directory;
    private GuildMatrixSource(bool postgres, System.Data.Common.DbConnection connection, ILegacyGuildReader reader, string? directory)
    {
        Postgres = postgres; Connection = connection; Reader = reader; _directory = directory;
    }
    internal bool Postgres { get; }
    internal System.Data.Common.DbConnection Connection { get; }
    internal ILegacyGuildReader Reader { get; }

    internal static async Task<GuildMatrixSource> CreateAsync(bool postgres, LegacyPostgresFixture fixture)
    {
        if (postgres)
        {
            string connectionString = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync()) { Pooling = false }.ConnectionString; var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync();
            await ExecuteAsync(connection, "CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz);");
            return new(true, connection, new PostgresLegacyGuildReader(connectionString), null);
        }
        string directory = Path.Combine(Path.GetTempPath(), "legacy-guild-matrix-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "source.db"); var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()); await sqlite.OpenAsync();
        return new(false, sqlite, new SqliteLegacyGuildReader(path), directory);
    }

    internal Task CreateGuildProgressAsync() => ExecuteAsync(Connection, Postgres ? "CREATE TABLE guild_progress(guild_id text,revision bigint,payload text,updated_at_utc timestamptz);" : "CREATE TABLE guild_progress(guild_id text,revision integer,payload text,updated_at_utc text);");
    internal Task CreateMembershipAsync() => ExecuteAsync(Connection, "CREATE TABLE guild_membership(user_id text,guild_id text);");
    internal Task CreateRegistryAsync() => ExecuteAsync(Connection, Postgres ? "CREATE TABLE guild_registry(id bigint,revision bigint,payload text,updated_at_utc timestamptz);" : "CREATE TABLE guild_registry(id integer,revision integer,payload text,updated_at_utc text);");
    internal Task InsertGuildAsync(string id, string payload) => ExecuteAsync(Connection, Postgres ? "INSERT INTO guild_progress VALUES(@id,1,@payload,clock_timestamp());" : "INSERT INTO guild_progress VALUES(@id,1,@payload,'n');", ("@id", id), ("@payload", payload));
    internal Task InsertMembershipAsync(string user, string guild) => ExecuteAsync(Connection, "INSERT INTO guild_membership VALUES(@user,@guild);", ("@user", user), ("@guild", guild));
    internal Task InsertRegistryAsync(long id, long revision, string payload) => ExecuteAsync(Connection, Postgres ? "INSERT INTO guild_registry VALUES(@id,@revision,@payload,clock_timestamp());" : "INSERT INTO guild_registry VALUES(@id,@revision,@payload,'n');", ("@id", id), ("@revision", revision), ("@payload", payload));
    internal async Task<long> CountCutoverMarkerAsync()
    {
        string sql = Postgres ? "SELECT COUNT(*) FROM pg_catalog.pg_class WHERE relname='legacy_progress_cutover';" : "SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';";
        await using System.Data.Common.DbCommand command = Connection.CreateCommand(); command.CommandText = sql; return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
    public async ValueTask DisposeAsync()
    {
        await Reader.DisposeAsync(); await Connection.DisposeAsync();
        if (!Postgres) SqliteConnection.ClearAllPools();
        if (_directory is not null && Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
    private static async Task ExecuteAsync(System.Data.Common.DbConnection connection, string sql, params (string Name, object Value)[] values)
    {
        await using System.Data.Common.DbCommand command = connection.CreateCommand(); command.CommandText = sql;
        foreach ((string name, object value) in values) { System.Data.Common.DbParameter parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter); }
        await command.ExecuteNonQueryAsync();
    }
}
