using Microsoft.Data.Sqlite;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class SqliteLegacyGuildSourceFenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "legacy-guild-fence-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public SqliteLegacyGuildSourceFenceTests()
    {
        Directory.CreateDirectory(_directory); _path = Path.Combine(_directory, "source.db");
        using SqliteConnection c = Open();
        Exec(c, "CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('player',1,'{}','now'); CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_membership(user_id text,guild_id text);");
        Exec(c, "INSERT INTO guild_progress VALUES('g',1,@payload,'now'); INSERT INTO guild_membership VALUES('member','g');", ("@payload", LegacyGuildReaderTests.Guild("g", "Guild", "member", "member")));
    }

    [Fact]
    public async Task FreezeAndUnfreeze_RequireExactParentAndRejectEveryGuildRelationWrite()
    {
        LegacySourceFenceContext parent = await ParentAsync();
        await LegacySourceFence.ForSqlite(_path).FreezeAsync(parent, CancellationToken.None);
        await using var reader = new SqliteLegacyGuildReader(_path);
        LegacyGuildSourceSnapshot snapshot = await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
        LegacyGuildSourceFenceOwner owner = new(Guid.NewGuid(), Hash('b'), parent.Owner, LegacyGuildManifestBuilder.Build(snapshot).SourceManifestSha256);
        var context = new LegacyGuildSourceFenceContext(owner, reader, new LegacyReadLimits());
        LegacyGuildSourceFence fence = LegacyGuildSourceFence.ForSqlite(_path);

        await fence.FreezeAsync(context, CancellationToken.None);
        Assert.True((await fence.GetStatusAsync(context, CancellationToken.None)).IsOwnedFrozen);
        AssertRejected("INSERT INTO guild_progress VALUES('x',1,'{}','now');");
        AssertRejected("UPDATE guild_progress SET revision=2 WHERE guild_id='g';");
        AssertRejected("DELETE FROM guild_progress WHERE guild_id='g';");
        AssertRejected("INSERT INTO guild_membership VALUES('x','g');");
        AssertRejected("UPDATE guild_membership SET guild_id='g' WHERE user_id='member';");
        AssertRejected("DELETE FROM guild_membership WHERE user_id='member';");

        await fence.UnfreezeAsync(context, CancellationToken.None);
        using SqliteConnection writable = Open(); using SqliteTransaction rollback = writable.BeginTransaction();
        Exec(writable, "UPDATE guild_progress SET revision=revision WHERE guild_id='g'; UPDATE guild_membership SET guild_id=guild_id WHERE user_id='member';", transaction: rollback); rollback.Rollback();
    }

    [Fact]
    public async Task Freeze_RejectsMissingOrWrongParentFence()
    {
        LegacySourceFenceContext parent = await ParentAsync();
        await using var reader = new SqliteLegacyGuildReader(_path);
        LegacyGuildSourceSnapshot snapshot = await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
        var owner = new LegacyGuildSourceFenceOwner(Guid.NewGuid(), Hash('c'), parent.Owner, LegacyGuildManifestBuilder.Build(snapshot).SourceManifestSha256);
        var context = new LegacyGuildSourceFenceContext(owner, reader, new LegacyReadLimits());
        Assert.Equal("ParentFenceRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => LegacyGuildSourceFence.ForSqlite(_path).FreezeAsync(context, CancellationToken.None))).Code);

        await LegacySourceFence.ForSqlite(_path).FreezeAsync(parent, CancellationToken.None);
        LegacyGuildSourceFenceOwner wrong = owner with { ParentOwner = parent.Owner with { OperationId = Guid.NewGuid() } };
        Assert.Equal("ParentFenceRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => LegacyGuildSourceFence.ForSqlite(_path).FreezeAsync(new(wrong, reader, new LegacyReadLimits()), CancellationToken.None))).Code);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private async Task<LegacySourceFenceContext> ParentAsync()
    {
        var reviewer = new SqliteReviewer(_path); LegacySourceFenceReview review = await reviewer.RebuildAfterFenceAsync(CancellationToken.None);
        return new(new LegacySourceFenceOwner(Guid.NewGuid(), Hash('a'), "source", review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256), reviewer);
    }
    private SqliteConnection Open() { var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString()); c.Open(); return c; }
    private void AssertRejected(string sql) { using SqliteConnection c = Open(); SqliteException e = Assert.Throws<SqliteException>(() => Exec(c, sql)); Assert.Contains("guild writes are frozen", e.Message, StringComparison.Ordinal); }
    private static void Exec(SqliteConnection c, string sql, params (string Name, object Value)[] values) => Exec(c, sql, null, values);
    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? transaction, params (string Name, object Value)[] values) { using var cmd = transaction is null ? c.CreateCommand() : new SqliteCommand(sql, c, transaction); cmd.CommandText = sql; foreach ((string name, object value) in values) cmd.Parameters.AddWithValue(name, value); cmd.ExecuteNonQuery(); }
    private static string Hash(char value) => new(value, 64);
}

[Collection(LegacyPostgresCollection.Name)]
public sealed class PostgresLegacyGuildSourceFenceTests(LegacyPostgresFixture fixture)
{
    [Theory]
    [InlineData(false, "empty")]
    [InlineData(false, "registry")]
    [InlineData(false, "guild")]
    [InlineData(false, "guild-membership")]
    [InlineData(true, "empty")]
    [InlineData(true, "registry")]
    [InlineData(true, "guild")]
    [InlineData(true, "guild-membership")]
    public async Task Matrix_AllLayoutsFreezeAndUnfreeze(bool postgres, string layout)
    {
        string? directory = null;
        string cs;
        if (postgres) cs = await fixture.CreateDatabaseAsync();
        else { directory = Path.Combine(Path.GetTempPath(), "guild-fence-matrix-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory); cs = Path.Combine(directory, "source.db"); }
        try
        {
            if (postgres)
            {
                await using var setup = new Npgsql.NpgsqlConnection(cs); await setup.OpenAsync();
                await using var cmd = new Npgsql.NpgsqlCommand("CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO player_progress VALUES('p',1,'{}',clock_timestamp());", setup); await cmd.ExecuteNonQueryAsync();
            }
            else { using var setup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = cs }.ToString()); setup.Open(); using var cmd = setup.CreateCommand(); cmd.CommandText = "CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('p',1,'{}','now');"; cmd.ExecuteNonQuery(); }
            string payload = LegacyGuildReaderTests.Guild("g", "Guild", "member", "member");
            string ddl = layout switch { "empty" => "", "registry" => postgres ? "CREATE TABLE guild_registry(id bigint primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO guild_registry VALUES(1,1,@p,clock_timestamp());" : "CREATE TABLE guild_registry(id integer primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_registry VALUES(1,1,@p,'now');", "guild" => postgres ? "CREATE TABLE guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO guild_progress VALUES('g',1,@p,clock_timestamp());" : "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_progress VALUES('g',1,@p,'now');", _ => postgres ? "CREATE TABLE guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_membership(user_id text,guild_id text); INSERT INTO guild_progress VALUES('g',1,@p,clock_timestamp()); INSERT INTO guild_membership VALUES('member','g');" : "CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_membership(user_id text,guild_id text); INSERT INTO guild_progress VALUES('g',1,@p,'now'); INSERT INTO guild_membership VALUES('member','g');" };
            if (ddl.Length != 0 && postgres) { await using var c = new Npgsql.NpgsqlConnection(cs); await c.OpenAsync(); await using var cmd = new Npgsql.NpgsqlCommand(ddl, c); cmd.Parameters.AddWithValue("p", layout == "registry" ? "{\"SchemaVersion\":1,\"Guilds\":[" + payload + "]}" : payload); await cmd.ExecuteNonQueryAsync(); }
            else if (ddl.Length != 0) { using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = cs }.ToString()); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = ddl; cmd.Parameters.AddWithValue("@p", layout == "registry" ? "{\"SchemaVersion\":1,\"Guilds\":[" + payload + "]}" : payload); cmd.ExecuteNonQuery(); }
            ILegacySourceFenceReviewer reviewer = postgres ? new PostgresReviewer(cs) : new SqliteReviewer(cs);
            LegacySourceFenceReview review = await reviewer.RebuildAfterFenceAsync(CancellationToken.None);
            var parent = new LegacySourceFenceContext(new(Guid.NewGuid(), new string('a',64), "source", review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256), reviewer);
            LegacySourceFence playerFence = postgres ? LegacySourceFence.ForPostgres(cs) : LegacySourceFence.ForSqlite(cs); await playerFence.FreezeAsync(parent, CancellationToken.None);
            await using ILegacyGuildReader reader = postgres ? new PostgresLegacyGuildReader(cs) : new SqliteLegacyGuildReader(cs);
            LegacyGuildSourceSnapshot source = await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
            var context = new LegacyGuildSourceFenceContext(new(Guid.NewGuid(), new string('b',64), parent.Owner, LegacyGuildManifestBuilder.Build(source).SourceManifestSha256), reader, new LegacyReadLimits());
            LegacyGuildSourceFence fence = postgres ? LegacyGuildSourceFence.ForPostgres(cs) : LegacyGuildSourceFence.ForSqlite(cs);
            await fence.FreezeAsync(context, CancellationToken.None); Assert.True((await fence.GetStatusAsync(context, CancellationToken.None)).IsOwnedFrozen); await fence.UnfreezeAsync(context, CancellationToken.None);
        }
        finally { if (directory is not null) { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); } }
    }

    [Fact]
    public async Task FreezeAndUnfreeze_FencesRegistryGuildAndMembershipRelations()
    {
        string cs = await fixture.CreateDatabaseAsync();
        await using (var setup = new Npgsql.NpgsqlConnection(cs))
        {
            await setup.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("CREATE TABLE player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO player_progress VALUES('player',1,'{}',clock_timestamp()); CREATE TABLE guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE guild_membership(user_id text,guild_id text);", setup);
            await command.ExecuteNonQueryAsync();
        }
        var reviewer = new PostgresReviewer(cs); LegacySourceFenceReview parentReview = await reviewer.RebuildAfterFenceAsync(CancellationToken.None);
        var parent = new LegacySourceFenceContext(new(Guid.NewGuid(), new string('a', 64), "source", parentReview.SourceIdentitySha256, parentReview.SourceManifestSha256, parentReview.SourcePlanSha256), reviewer);
        await LegacySourceFence.ForPostgres(cs).FreezeAsync(parent, CancellationToken.None);
        await using var guildReader = new PostgresLegacyGuildReader(cs);
        LegacyGuildSourceSnapshot snapshot = await guildReader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
        var context = new LegacyGuildSourceFenceContext(new(Guid.NewGuid(), new string('b', 64), parent.Owner, LegacyGuildManifestBuilder.Build(snapshot).SourceManifestSha256), guildReader, new LegacyReadLimits());
        LegacyGuildSourceFence fence = LegacyGuildSourceFence.ForPostgres(cs);

        await fence.FreezeAsync(context, CancellationToken.None);
        await using (var verify = new Npgsql.NpgsqlConnection(cs))
        {
            await verify.OpenAsync();
            await using var write = new Npgsql.NpgsqlCommand("INSERT INTO guild_progress VALUES('g',1,'{}',clock_timestamp());", verify);
            Npgsql.PostgresException error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => write.ExecuteNonQueryAsync());
            Assert.Equal("55000", error.SqlState);
        }
        await fence.UnfreezeAsync(context, CancellationToken.None);
    }
}

[Collection(LegacyPostgresCollection.Name)]
public sealed class GuildSourceFenceFailureMatrixTests(LegacyPostgresFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_ParentNotFrozenOrWrongFullOwner_DoesNotTouchParentFence(bool postgres)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.CreateParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        LegacyGuildSourceFence fence = source.CreateGuildFence();

        Assert.Equal("ParentFenceRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(context, CancellationToken.None))).Code);
        Assert.Equal(0, await source.GuildFenceObjectCountAsync());

        await source.CreatePlayerFence().FreezeAsync(parent, CancellationToken.None);
        string parentBefore = await source.ParentFenceFingerprintAsync();
        LegacyGuildSourceFenceContext wrong = context with { Owner = context.Owner with { ParentOwner = parent.Owner with { SourcePlanSha256 = new string('f', 64) } } };
        Assert.Equal("ParentFenceRequired", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(wrong, CancellationToken.None))).Code);
        Assert.Equal(parentBefore, await source.ParentFenceFingerprintAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_ForeignGuildOwner_IsNeverAdoptedOrUnfrozen(bool postgres)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader foreignReader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext foreign = await source.CreateGuildContextAsync(parent, foreignReader, 'b');
        LegacyGuildSourceFence fence = source.CreateGuildFence();
        await fence.FreezeAsync(foreign, CancellationToken.None);
        string parentBefore = await source.ParentFenceFingerprintAsync();
        await using ILegacyGuildReader oursReader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext ours = await source.CreateGuildContextAsync(parent, oursReader, 'c');

        Assert.Equal("LegacyGuildWriteFenceOwned", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(ours, CancellationToken.None))).Code);
        Assert.Equal("RollbackDenied", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.UnfreezeAsync(ours, CancellationToken.None))).Code);
        Assert.Equal(parentBefore, await source.ParentFenceFingerprintAsync());
        Assert.True((await fence.GetStatusAsync(foreign, CancellationToken.None)).IsOwnedFrozen);
    }

    [Theory]
    [InlineData(false, "missing")]
    [InlineData(false, "extra")]
    [InlineData(false, "body")]
    [InlineData(true, "missing")]
    [InlineData(true, "extra")]
    [InlineData(true, "body")]
    public async Task Matrix_MissingExtraOrAlteredTrigger_IsRejectedAndNeverRepaired(bool postgres, string mutation)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        LegacyGuildSourceFence fence = source.CreateGuildFence();
        await fence.FreezeAsync(context, CancellationToken.None);
        string parentBefore = await source.ParentFenceFingerprintAsync();
        await source.MutateGuildFenceAsync(mutation);

        Assert.Equal("LegacyGuildWriteFenceMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.GetStatusAsync(context, CancellationToken.None))).Code);
        Assert.Equal("LegacyGuildWriteFenceOwned", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(context, CancellationToken.None))).Code);
        Assert.Equal(parentBefore, await source.ParentFenceFingerprintAsync());
        Assert.True(await source.GuildFenceMutationRemainsAsync(mutation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_PartialInstallationFault_RollsBackEveryGuildFenceObject(bool postgres)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        string parentBefore = await source.ParentFenceFingerprintAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        using (LegacyGuildSourceFenceTestHooks.FailOnceAt("before-freeze-owner", new InvalidOperationException("injected partial install")))
            await Assert.ThrowsAsync<InvalidOperationException>(() => source.CreateGuildFence().FreezeAsync(context, CancellationToken.None));

        await source.CreateGuildFence().VerifyUnfencedWritableAsync(context, CancellationToken.None);
        Assert.Equal(0, await source.GuildFenceObjectCountAsync());
        Assert.Equal(parentBefore, await source.ParentFenceFingerprintAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_PostCommitReviewManifestMismatch_LeavesGuildFenceFrozen(bool postgres)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        await source.ChangeGuildPayloadAsync();

        Assert.Equal("ReviewedGuildPlanMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => source.CreateGuildFence().FreezeAsync(context, CancellationToken.None))).Code);
        Assert.True(await source.IsGuildMetadataFrozenAsync());
        await source.AssertEveryGuildWriteRejectedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_CommitUnknown_ConvergesToExactFrozenThenLegacyNullWithoutResidualObjects(bool postgres)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        LegacyGuildSourceFence fence = source.CreateGuildFence();
        using (LegacyGuildSourceFenceTestHooks.FailOnceAt("after-freeze-commit", new IOException("unknown freeze commit")))
            await Assert.ThrowsAsync<IOException>(() => fence.FreezeAsync(context, CancellationToken.None));
        Assert.True((await fence.GetStatusAsync(context, CancellationToken.None)).IsOwnedFrozen);

        using (LegacyGuildSourceFenceTestHooks.FailOnceAt("after-unfreeze-commit", new IOException("unknown unfreeze commit")))
            await Assert.ThrowsAsync<IOException>(() => fence.UnfreezeAsync(context, CancellationToken.None));
        await fence.VerifyUnfencedWritableAsync(context, CancellationToken.None);
        Assert.Equal("Legacy", (await fence.GetStatusAsync(context, CancellationToken.None)).State);
        Assert.Equal(0, await source.GuildFenceResidualObjectCountAsync());
        Assert.True(await source.GuildMetadataIsLegacyAndNullAsync());
    }

    [Theory]
    [InlineData(false, "empty")]
    [InlineData(false, "registry")]
    [InlineData(false, "guild")]
    [InlineData(false, "guild-membership")]
    [InlineData(true, "empty")]
    [InlineData(true, "registry")]
    [InlineData(true, "guild")]
    [InlineData(true, "guild-membership")]
    public async Task Matrix_EachExistingRelationRejectsInsertUpdateDelete_ThenUnfreezesWritable(bool postgres, string layout)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, layout);
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        LegacyGuildSourceFence fence = source.CreateGuildFence();
        await fence.FreezeAsync(context, CancellationToken.None);
        await source.AssertEveryGuildWriteRejectedAsync();

        await fence.UnfreezeAsync(context, CancellationToken.None);
        await source.AssertEveryGuildWriteWritableAsync();
    }

    [Fact]
    public async Task Matrix_PostgresCrossWiredSearchPath_CannotCreateGuildFenceInOtherSchema()
    {
        string database = await fixture.CreateDatabaseAsync();
        await GuildFenceMatrixSource.CreatePostgresSchemaAsync(database, "source_a", "guild-membership");
        await GuildFenceMatrixSource.CreatePostgresSchemaAsync(database, "source_b", "guild-membership");
        string sourceA = new Npgsql.NpgsqlConnectionStringBuilder(database) { SearchPath = "source_a, public" }.ToString();
        string sourceB = new Npgsql.NpgsqlConnectionStringBuilder(database) { SearchPath = "source_b, source_a, public" }.ToString();
        await using var a = await GuildFenceMatrixSource.OpenExistingPostgresAsync(sourceA);
        LegacySourceFenceContext parent = await a.FreezeParentAsync();
        await using ILegacyGuildReader reader = a.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await a.CreateGuildContextAsync(parent, reader);

        Assert.Equal("SourceIdentityConflict", (await Assert.ThrowsAsync<LegacyMigrationException>(() => LegacyGuildSourceFence.ForPostgres(sourceB).FreezeAsync(context, CancellationToken.None))).Code);
        await using var verify = new Npgsql.NpgsqlConnection(database); await verify.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand("SELECT pg_catalog.to_regclass('source_b.legacy_guild_cutover') IS NULL AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class r ON r.oid=t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid=r.relnamespace WHERE n.nspname='source_b' AND t.tgname LIKE 'legacy_guild_%_frozen_write');", verify);
        Assert.True((bool)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Matrix_PostgresTwoSchemas_OwnedFencesStatusAndUnfreezeAreSchemaLocal()
    {
        string database = await fixture.CreateDatabaseAsync();
        await GuildFenceMatrixSource.CreatePostgresSchemaAsync(database, "source_a", "guild-membership");
        await GuildFenceMatrixSource.CreatePostgresSchemaAsync(database, "source_b", "guild-membership");
        string aConnection = new Npgsql.NpgsqlConnectionStringBuilder(database) { SearchPath = "source_a, public" }.ToString();
        string bConnection = new Npgsql.NpgsqlConnectionStringBuilder(database) { SearchPath = "source_b, public" }.ToString();
        await using var a = await GuildFenceMatrixSource.OpenExistingPostgresAsync(aConnection);
        await using var b = await GuildFenceMatrixSource.OpenExistingPostgresAsync(bConnection);
        LegacySourceFenceContext parentA = await a.FreezeParentAsync(); LegacySourceFenceContext parentB = await b.FreezeParentAsync();
        await using ILegacyGuildReader readerA = a.CreateGuildReader(); await using ILegacyGuildReader readerB = b.CreateGuildReader();
        LegacyGuildSourceFenceContext contextA = await a.CreateGuildContextAsync(parentA, readerA); LegacyGuildSourceFenceContext contextB = await b.CreateGuildContextAsync(parentB, readerB);
        LegacyGuildSourceFence fenceA = a.CreateGuildFence(); LegacyGuildSourceFence fenceB = b.CreateGuildFence();

        await fenceA.FreezeAsync(contextA, CancellationToken.None); await fenceB.FreezeAsync(contextB, CancellationToken.None);
        Assert.True((await fenceA.GetStatusAsync(contextA, CancellationToken.None)).IsOwnedFrozen);
        Assert.True((await fenceB.GetStatusAsync(contextB, CancellationToken.None)).IsOwnedFrozen);
        await fenceA.UnfreezeAsync(contextA, CancellationToken.None); await fenceB.UnfreezeAsync(contextB, CancellationToken.None);
        Assert.Equal("Legacy", (await fenceA.GetStatusAsync(contextA, CancellationToken.None)).State);
        Assert.Equal("Legacy", (await fenceB.GetStatusAsync(contextB, CancellationToken.None)).State);
    }

    [Fact]
    public async Task Matrix_PostgresFunctionOverload_IsResidualAndCannotBeRepairedOrUnfrozen()
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(true, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        LegacyGuildSourceFence fence = source.CreateGuildFence(); await fence.FreezeAsync(context, CancellationToken.None);
        await source.CreatePostgresGuildFunctionOverloadAsync();

        Assert.Equal("LegacyGuildWriteFenceMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.GetStatusAsync(context, CancellationToken.None))).Code);
        Assert.Equal("LegacyGuildWriteFenceOwned", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(context, CancellationToken.None))).Code);
        Assert.Equal("RollbackDenied", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.UnfreezeAsync(context, CancellationToken.None))).Code);
        Assert.True(await source.PostgresGuildFunctionOverloadExistsAsync());
    }

    [Theory]
    [InlineData(false, "empty-row")]
    [InlineData(false, "wrong-shape")]
    [InlineData(false, "extra-column")]
    [InlineData(false, "default")]
    [InlineData(false, "weak-id-two")]
    [InlineData(false, "weak-state")]
    [InlineData(false, "extra-constraint")]
    [InlineData(true, "empty-row")]
    [InlineData(true, "wrong-shape")]
    [InlineData(true, "extra-column")]
    [InlineData(true, "default")]
    [InlineData(true, "weak-id-two")]
    [InlineData(true, "weak-state")]
    [InlineData(true, "extra-constraint")]
    public async Task Matrix_ExistingGuildMetadataEmptyOrMalformed_IsRejectedBeforeDdlAndUnchanged(bool postgres, string kind)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        await source.CreateExistingGuildMetadataAsync(kind);
        string before = await source.GuildMetadataFingerprintAsync();
        LegacyGuildSourceFence fence = source.CreateGuildFence();

        Assert.Equal("LegacyGuildWriteFenceMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.GetStatusAsync(context, CancellationToken.None))).Code);
        Assert.Equal("LegacyGuildWriteFenceMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(context, CancellationToken.None))).Code);
        Assert.Equal(before, await source.GuildMetadataFingerprintAsync());
    }

    [Fact]
    public async Task Matrix_PostgresMetadataRowLockBarrier_PreservesForeignOwnerDuringUnfreeze()
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(true, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader foreignReader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext foreign = await source.CreateGuildContextAsync(parent, foreignReader, 'b');
        LegacyGuildSourceFence fence = source.CreateGuildFence(); await fence.FreezeAsync(foreign, CancellationToken.None);
        await using ILegacyGuildReader oursReader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext ours = await source.CreateGuildContextAsync(parent, oursReader, 'c');
        await using var barrier = new Npgsql.NpgsqlConnection(source.ConnectionString); await barrier.OpenAsync(); await using var tx = await barrier.BeginTransactionAsync();
        await new Npgsql.NpgsqlCommand("SELECT id FROM legacy_guild_cutover WHERE id=1 FOR UPDATE;", barrier, tx).ExecuteNonQueryAsync();
        Task pending = fence.UnfreezeAsync(ours, CancellationToken.None);
        await Task.Delay(100); Assert.False(pending.IsCompleted);
        await tx.RollbackAsync();
        Assert.Equal("RollbackDenied", (await Assert.ThrowsAsync<LegacyMigrationException>(() => pending)).Code);
        Assert.True((await fence.GetStatusAsync(foreign, CancellationToken.None)).IsOwnedFrozen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_MetadataMissingCreatesAndStrictFrozenLegacyRowsAreAccepted(bool postgres)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        LegacyGuildSourceFence fence = source.CreateGuildFence();
        Assert.Equal(0, await source.GuildFenceObjectCountAsync());
        await fence.FreezeAsync(context, CancellationToken.None);
        Assert.True((await fence.GetStatusAsync(context, CancellationToken.None)).IsOwnedFrozen);
        await fence.UnfreezeAsync(context, CancellationToken.None);
        Assert.Equal("Legacy", (await fence.GetStatusAsync(context, CancellationToken.None)).State);
        Assert.True(await source.GuildMetadataIsLegacyAndNullAsync());
    }

    [Fact]
    public async Task Matrix_PostgresStatusAndVerifyUsePlainSelectUnderReadOnlyAndOwnerRowBarrier()
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(true, fixture, "guild-membership");
        LegacySourceFenceContext parent = await source.FreezeParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        LegacyGuildSourceFence writer = source.CreateGuildFence(); await writer.FreezeAsync(context, CancellationToken.None);
        LegacyGuildSourceFence readOnly = LegacyGuildSourceFence.ForPostgres(new Npgsql.NpgsqlConnectionStringBuilder(source.ConnectionString) { Options = "-c default_transaction_read_only=on" }.ToString());
        Assert.True((await readOnly.GetStatusAsync(context, CancellationToken.None)).IsOwnedFrozen);

        await using var barrier = new Npgsql.NpgsqlConnection(source.ConnectionString); await barrier.OpenAsync(); await using var tx = await barrier.BeginTransactionAsync();
        await new Npgsql.NpgsqlCommand("SELECT id FROM legacy_guild_cutover WHERE id=1 FOR UPDATE;", barrier, tx).ExecuteNonQueryAsync();
        Task<LegacyGuildSourceFenceStatus> status = readOnly.GetStatusAsync(context, CancellationToken.None);
        Assert.True(await Task.WhenAny(status, Task.Delay(500)) == status);
        Assert.True((await status).IsOwnedFrozen);
        await tx.RollbackAsync();

        await writer.UnfreezeAsync(context, CancellationToken.None);
        Assert.Equal("Legacy", (await readOnly.GetStatusAsync(context, CancellationToken.None)).State);
        await writer.VerifyUnfencedWritableAsync(context, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matrix_VerifyUnfencedWritable_RejectsRollbackOnlyWriteDeniedByForeignTrigger(bool postgres)
    {
        await using var source = await GuildFenceMatrixSource.CreateAsync(postgres, fixture, "guild");
        LegacySourceFenceContext parent = await source.CreateParentAsync();
        await using ILegacyGuildReader reader = source.CreateGuildReader();
        LegacyGuildSourceFenceContext context = await source.CreateGuildContextAsync(parent, reader);
        await source.CreateForeignGuildDenyTriggerAsync();
        Assert.Equal("LegacyGuildWriteFenceMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => source.CreateGuildFence().VerifyUnfencedWritableAsync(context, CancellationToken.None))).Code);
    }
}

internal sealed class GuildFenceMatrixSource : IAsyncDisposable
{
    private readonly bool _postgres;
    private readonly string? _directory;
    private readonly string _connection;
    private readonly string _layout;
    internal string ConnectionString => _connection;

    private GuildFenceMatrixSource(bool postgres, string? directory, string connection, string layout)
    {
        _postgres = postgres; _directory = directory; _connection = connection; _layout = layout;
    }

    internal static async Task<GuildFenceMatrixSource> CreateAsync(bool postgres, LegacyPostgresFixture fixture, string layout)
    {
        if (postgres)
        {
            string connection = await fixture.CreateDatabaseAsync();
            await CreatePostgresSchemaAsync(connection, "public", layout);
            return new(true, null, connection, layout);
        }
        string directory = Path.Combine(Path.GetTempPath(), "guild-fence-failure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); string path = Path.Combine(directory, "source.db");
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString()); c.Open(); CreateSqliteSchema(c, layout);
        return new(false, directory, path, layout);
    }

    internal static async Task<GuildFenceMatrixSource> OpenExistingPostgresAsync(string connection)
    {
        await using var c = new Npgsql.NpgsqlConnection(connection); await c.OpenAsync();
        return new(true, null, connection, "guild-membership");
    }

    internal static async Task CreatePostgresSchemaAsync(string connection, string schema, string layout)
    {
        await using var c = new Npgsql.NpgsqlConnection(connection); await c.OpenAsync();
        if (schema != "public") await new Npgsql.NpgsqlCommand($"CREATE SCHEMA {Q(schema)};", c).ExecuteNonQueryAsync();
        string prefix = schema == "public" ? "public." : Q(schema) + ".";
        string payload = LegacyGuildReaderTests.Guild("g", "Guild", "member", "member").Replace("'", "''", StringComparison.Ordinal);
        string registry = ("{\"SchemaVersion\":1,\"Guilds\":[" + LegacyGuildReaderTests.Guild("g", "Guild", "member", "member") + "]}").Replace("'", "''", StringComparison.Ordinal);
        string sql = $"CREATE TABLE {prefix}player_progress(user_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO {prefix}player_progress VALUES('p',1,'{{}}',pg_catalog.clock_timestamp());";
        sql += layout switch
        {
            "empty" => "",
            "registry" => $"CREATE TABLE {prefix}guild_registry(id bigint primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO {prefix}guild_registry VALUES(1,1,'{registry}',pg_catalog.clock_timestamp());",
            "guild" => $"CREATE TABLE {prefix}guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); INSERT INTO {prefix}guild_progress VALUES('g',1,'{payload}',pg_catalog.clock_timestamp());",
            _ => $"CREATE TABLE {prefix}guild_progress(guild_id text primary key,revision bigint,payload text,updated_at_utc timestamptz); CREATE TABLE {prefix}guild_membership(user_id text,guild_id text REFERENCES {prefix}guild_progress(guild_id)); INSERT INTO {prefix}guild_progress VALUES('g',1,'{payload}',pg_catalog.clock_timestamp()); INSERT INTO {prefix}guild_membership VALUES('member','g');"
        };
        await new Npgsql.NpgsqlCommand(sql, c).ExecuteNonQueryAsync();
    }

    private static void CreateSqliteSchema(SqliteConnection c, string layout)
    {
        string payload = LegacyGuildReaderTests.Guild("g", "Guild", "member", "member").Replace("'", "''", StringComparison.Ordinal);
        string registry = ("{\"SchemaVersion\":1,\"Guilds\":[" + LegacyGuildReaderTests.Guild("g", "Guild", "member", "member") + "]}").Replace("'", "''", StringComparison.Ordinal);
        string sql = "CREATE TABLE player_progress(user_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO player_progress VALUES('p',1,'{}','now');";
        sql += layout switch
        {
            "empty" => "",
            "registry" => $"CREATE TABLE guild_registry(id integer primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_registry VALUES(1,1,'{registry}','now');",
            "guild" => $"CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); INSERT INTO guild_progress VALUES('g',1,'{payload}','now');",
            _ => $"CREATE TABLE guild_progress(guild_id text primary key,revision integer,payload text,updated_at_utc text); CREATE TABLE guild_membership(user_id text,guild_id text REFERENCES guild_progress(guild_id)); INSERT INTO guild_progress VALUES('g',1,'{payload}','now'); INSERT INTO guild_membership VALUES('member','g');"
        };
        using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    internal ILegacyGuildReader CreateGuildReader() => _postgres ? new PostgresLegacyGuildReader(_connection) : new SqliteLegacyGuildReader(_connection);
    internal LegacyGuildSourceFence CreateGuildFence() => _postgres ? LegacyGuildSourceFence.ForPostgres(_connection) : LegacyGuildSourceFence.ForSqlite(_connection);
    internal LegacySourceFence CreatePlayerFence() => _postgres ? LegacySourceFence.ForPostgres(_connection) : LegacySourceFence.ForSqlite(_connection);

    internal async Task<LegacySourceFenceContext> CreateParentAsync()
    {
        ILegacySourceFenceReviewer reviewer = _postgres ? new PostgresReviewer(_connection) : new SqliteReviewer(_connection);
        LegacySourceFenceReview review = await reviewer.RebuildAfterFenceAsync(CancellationToken.None);
        return new(new(Guid.NewGuid(), new string('a', 64), "source", review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256), reviewer);
    }

    internal async Task<LegacySourceFenceContext> FreezeParentAsync()
    {
        LegacySourceFenceContext parent = await CreateParentAsync(); await CreatePlayerFence().FreezeAsync(parent, CancellationToken.None); return parent;
    }

    internal async Task<LegacyGuildSourceFenceContext> CreateGuildContextAsync(LegacySourceFenceContext parent, ILegacyGuildReader reader, char planHash = 'b')
    {
        LegacyGuildSourceSnapshot snapshot = await reader.ReadAsync(new LegacyReadLimits(), CancellationToken.None);
        return new(new(Guid.NewGuid(), new string(planHash, 64), parent.Owner, LegacyGuildManifestBuilder.Build(snapshot).SourceManifestSha256), reader, new LegacyReadLimits());
    }

    internal async Task<string> ParentFenceFingerprintAsync() => await ScalarStringAsync("SELECT state || '|' || coalesce(operation_id,'') || '|' || coalesce(cutover_plan_sha256,'') || '|' || coalesce(logical_id,'') || '|' || coalesce(source_identity_sha256,'') || '|' || coalesce(source_manifest_sha256,'') || '|' || coalesce(source_plan_sha256,'') FROM legacy_progress_cutover WHERE id=1;", "SELECT state || '|' || coalesce(operation_id::text,'') || '|' || coalesce(cutover_plan_sha256,'') || '|' || coalesce(logical_id,'') || '|' || coalesce(source_identity_sha256,'') || '|' || coalesce(source_manifest_sha256,'') || '|' || coalesce(source_plan_sha256,'') FROM legacy_progress_cutover WHERE id=1;");

    internal async Task<int> GuildFenceObjectCountAsync() => await ScalarIntAsync("SELECT (SELECT count(*) FROM sqlite_master WHERE (type='table' AND name='legacy_guild_cutover') OR (type='trigger' AND name LIKE 'legacy_guild_%_frozen_%'));", "SELECT (SELECT count(*) FROM pg_catalog.pg_class r JOIN pg_catalog.pg_namespace n ON n.oid=r.relnamespace WHERE n.nspname=current_schema() AND r.relname='legacy_guild_cutover') + (SELECT count(*) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class r ON r.oid=t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid=r.relnamespace WHERE n.nspname=current_schema() AND t.tgname LIKE 'legacy_guild_%_frozen_write' AND NOT t.tgisinternal) + (SELECT count(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=current_schema() AND p.proname='reject_frozen_legacy_guild_write');");
    internal async Task<int> GuildFenceResidualObjectCountAsync() => await ScalarIntAsync("SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name LIKE 'legacy_guild_%_frozen_%';", "SELECT (SELECT count(*) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class r ON r.oid=t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid=r.relnamespace WHERE n.nspname=current_schema() AND t.tgname LIKE 'legacy_guild_%_frozen_write' AND NOT t.tgisinternal) + (SELECT count(*) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=current_schema() AND p.proname='reject_frozen_legacy_guild_write');");

    internal async Task MutateGuildFenceAsync(string mutation)
    {
        string sqlite = mutation switch { "missing" => "DROP TRIGGER legacy_guild_guild_progress_frozen_insert;", "extra" => "CREATE TRIGGER legacy_guild_extra_frozen_insert BEFORE INSERT ON guild_progress BEGIN SELECT 1; END;", _ => "DROP TRIGGER legacy_guild_guild_progress_frozen_insert; CREATE TRIGGER legacy_guild_guild_progress_frozen_insert BEFORE INSERT ON guild_progress BEGIN SELECT 1; END;" };
        string postgres = mutation switch { "missing" => "DROP TRIGGER legacy_guild_guild_progress_frozen_write ON guild_progress;", "extra" => "CREATE TRIGGER legacy_guild_extra_frozen_write BEFORE INSERT OR UPDATE OR DELETE ON guild_progress FOR EACH ROW EXECUTE FUNCTION reject_frozen_legacy_guild_write();", _ => "CREATE OR REPLACE FUNCTION reject_frozen_legacy_guild_write() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RETURN NEW; END; $f$;" };
        await ExecuteAsync(sqlite, postgres);
    }

    internal async Task<bool> GuildFenceMutationRemainsAsync(string mutation)
    {
        string sqlite = mutation == "missing" ? "SELECT NOT EXISTS(SELECT 1 FROM sqlite_master WHERE type='trigger' AND name='legacy_guild_guild_progress_frozen_insert');" : mutation == "extra" ? "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='trigger' AND name='legacy_guild_extra_frozen_insert');" : "SELECT sql LIKE '%SELECT 1%' FROM sqlite_master WHERE type='trigger' AND name='legacy_guild_guild_progress_frozen_insert';";
        string postgres = mutation == "missing" ? "SELECT NOT EXISTS(SELECT 1 FROM pg_catalog.pg_trigger WHERE tgname='legacy_guild_guild_progress_frozen_write' AND NOT tgisinternal);" : mutation == "extra" ? "SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_trigger WHERE tgname='legacy_guild_extra_frozen_write' AND NOT tgisinternal);" : "SELECT p.prosrc LIKE '%RETURN NEW%' FROM pg_catalog.pg_proc p WHERE p.oid=pg_catalog.to_regprocedure('reject_frozen_legacy_guild_write()');";
        return await ScalarBoolAsync(sqlite, postgres);
    }

    internal async Task ChangeGuildPayloadAsync() => await ExecuteAsync("UPDATE guild_progress SET payload='{" + "\"SchemaVersion\":1,\"GuildId\":\"g\",\"Name\":\"Changed\",\"MasterUserId\":\"member\",\"MemberUserIds\":[\"member\"]}" + "' WHERE guild_id='g';", "UPDATE guild_progress SET payload='{" + "\"SchemaVersion\":1,\"GuildId\":\"g\",\"Name\":\"Changed\",\"MasterUserId\":\"member\",\"MemberUserIds\":[\"member\"]}' WHERE guild_id='g';");
    internal async Task<bool> IsGuildMetadataFrozenAsync() => await ScalarBoolAsync("SELECT state='Frozen' FROM legacy_guild_cutover WHERE id=1;", "SELECT state='Frozen' FROM legacy_guild_cutover WHERE id=1;");
    internal async Task<bool> GuildMetadataIsLegacyAndNullAsync() => await ScalarBoolAsync("SELECT state='Legacy' AND guild_operation_id IS NULL AND guild_plan_sha256 IS NULL AND parent_operation_id IS NULL AND parent_cutover_plan_sha256 IS NULL AND parent_logical_id IS NULL AND parent_source_identity_sha256 IS NULL AND parent_source_manifest_sha256 IS NULL AND parent_source_plan_sha256 IS NULL AND guild_manifest_sha256 IS NULL FROM legacy_guild_cutover WHERE id=1;", "SELECT state='Legacy' AND guild_operation_id IS NULL AND guild_plan_sha256 IS NULL AND parent_operation_id IS NULL AND parent_cutover_plan_sha256 IS NULL AND parent_logical_id IS NULL AND parent_source_identity_sha256 IS NULL AND parent_source_manifest_sha256 IS NULL AND parent_source_plan_sha256 IS NULL AND guild_manifest_sha256 IS NULL FROM legacy_guild_cutover WHERE id=1;");

    internal async Task CreatePostgresGuildFunctionOverloadAsync() => await ExecuteAsync("SELECT 1;", "CREATE FUNCTION reject_frozen_legacy_guild_write(value text) RETURNS text LANGUAGE sql AS $f$ SELECT value $f$;");
    internal async Task<bool> PostgresGuildFunctionOverloadExistsAsync() => await ScalarBoolAsync("SELECT 1;", "SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_proc p WHERE p.proname='reject_frozen_legacy_guild_write' AND p.pronargs=1);");
    internal async Task CreateForeignGuildDenyTriggerAsync() => await ExecuteAsync("CREATE TRIGGER test_deny_guild_write BEFORE INSERT ON guild_progress BEGIN SELECT RAISE(ABORT,'deny'); END;", "CREATE FUNCTION test_deny_guild_write() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'deny' USING ERRCODE='55000'; END; $f$; CREATE TRIGGER test_deny_guild_write BEFORE INSERT ON guild_progress FOR EACH ROW EXECUTE FUNCTION test_deny_guild_write();");

    internal async Task CreateExistingGuildMetadataAsync(string kind)
    {
        if (kind == "empty-row")
        {
            await ExecuteAsync(LegacyWriteFenceSql.SqliteCreateGuildMetadataTable, LegacyWriteFenceSql.PostgresCreateGuildMetadataTableFor("\"public\".\"legacy_guild_cutover\""));
            return;
        }
        if (kind == "wrong-shape") { await ExecuteAsync("CREATE TABLE legacy_guild_cutover(id integer primary key,state text);", "CREATE TABLE legacy_guild_cutover(id smallint primary key,state text);"); return; }
        string sqlite = LegacyWriteFenceSql.SqliteCreateGuildMetadataTable;
        string postgres = LegacyWriteFenceSql.PostgresCreateGuildMetadataTableFor("\"public\".\"legacy_guild_cutover\"");
        (sqlite, postgres) = kind switch
        {
            "extra-column" => (sqlite + " ALTER TABLE legacy_guild_cutover ADD COLUMN unexpected TEXT;", postgres + " ALTER TABLE legacy_guild_cutover ADD COLUMN unexpected text;"),
            "default" => (sqlite.Replace("guild_manifest_sha256 TEXT NULL", "guild_manifest_sha256 TEXT DEFAULT 'x' NULL", StringComparison.Ordinal), postgres.Replace("guild_manifest_sha256 text NULL", "guild_manifest_sha256 text DEFAULT 'x' NULL", StringComparison.Ordinal)),
            "weak-id-two" => (sqlite.Replace("CHECK(id = 1)", "CHECK(id = 1 OR 1)", StringComparison.Ordinal) + " INSERT INTO legacy_guild_cutover(id,state) VALUES(1,'Legacy'),(2,'Legacy');", postgres.Replace("CHECK(id = 1)", "CHECK(id = 1 OR true)", StringComparison.Ordinal) + " INSERT INTO legacy_guild_cutover(id,state) VALUES(1,'Legacy'),(2,'Legacy');"),
            "weak-state" => (sqlite.Replace("CHECK(state IN ('Legacy', 'Frozen'))", "CHECK(state IN ('Legacy', 'Frozen') OR 1)", StringComparison.Ordinal), postgres.Replace("CHECK(state IN ('Legacy', 'Frozen'))", "CHECK(state IN ('Legacy', 'Frozen') OR true)", StringComparison.Ordinal)),
            _ => (sqlite.Replace("guild_manifest_sha256 TEXT NULL", "guild_manifest_sha256 TEXT NULL CHECK(1)", StringComparison.Ordinal), postgres.Replace("guild_manifest_sha256 text NULL", "guild_manifest_sha256 text NULL CHECK (true)", StringComparison.Ordinal))
        };
        await ExecuteAsync(sqlite, postgres);
    }

    internal async Task<string> GuildMetadataFingerprintAsync() => await ScalarStringAsync("SELECT coalesce((SELECT sql FROM sqlite_master WHERE type='table' AND name='legacy_guild_cutover'),'') || '|' || (SELECT count(*) FROM legacy_guild_cutover);", "SELECT coalesce((SELECT string_agg(a.attname || ':' || pg_catalog.format_type(a.atttypid,a.atttypmod),',' ORDER BY a.attnum) FROM pg_catalog.pg_attribute a WHERE a.attrelid=pg_catalog.to_regclass('legacy_guild_cutover') AND a.attnum>0 AND NOT a.attisdropped),'') || '|' || (SELECT count(*) FROM legacy_guild_cutover);");

    internal async Task AssertEveryGuildWriteRejectedAsync()
    {
        foreach (string sql in GuildWrites()) await AssertWriteAsync(sql, rejected: true);
    }
    internal async Task AssertEveryGuildWriteWritableAsync()
    {
        if (_layout == "guild-membership")
        {
            await ExecuteManyInRollbackAsync(
                "INSERT INTO guild_progress VALUES('__probe__',1,'{}'," + (_postgres ? "pg_catalog.clock_timestamp()" : "'now'") + ");",
                "INSERT INTO guild_membership VALUES('__probe__','__probe__');",
                "UPDATE guild_membership SET guild_id=guild_id WHERE user_id='__probe__';",
                "DELETE FROM guild_membership WHERE user_id='__probe__';",
                "UPDATE guild_progress SET revision=revision WHERE guild_id='__probe__';",
                "DELETE FROM guild_progress WHERE guild_id='__probe__';");
            return;
        }
        foreach (string sql in GuildWrites()) await AssertWriteAsync(sql, rejected: false);
    }

    private IEnumerable<string> GuildWrites()
    {
        if (_layout is "guild" or "guild-membership") { yield return "INSERT INTO guild_progress VALUES('__probe__',1,'{}'," + (_postgres ? "pg_catalog.clock_timestamp()" : "'now'") + ");"; yield return "UPDATE guild_progress SET revision=revision WHERE guild_id='g';"; yield return "DELETE FROM guild_progress WHERE guild_id='g';"; }
        if (_layout == "guild-membership") { yield return "INSERT INTO guild_membership VALUES('__probe__','g');"; yield return "UPDATE guild_membership SET guild_id=guild_id WHERE user_id='member';"; yield return "DELETE FROM guild_membership WHERE user_id='member';"; }
        if (_layout == "registry") { yield return "INSERT INTO guild_registry VALUES(-999,1,'{}'," + (_postgres ? "pg_catalog.clock_timestamp()" : "'now'") + ");"; yield return "UPDATE guild_registry SET revision=revision WHERE id=1;"; yield return "DELETE FROM guild_registry WHERE id=1;"; }
    }

    private async Task AssertWriteAsync(string sql, bool rejected)
    {
        try { await ExecuteInRollbackAsync(sql); if (rejected) Assert.Fail("Guild write was not rejected: " + sql); }
        catch (Exception e) when (e is SqliteException or Npgsql.PostgresException) { if (!rejected) throw; }
    }

    private async Task ExecuteInRollbackAsync(string sql)
    {
        if (_postgres) { await using var c = new Npgsql.NpgsqlConnection(_connection); await c.OpenAsync(); await using var tx = await c.BeginTransactionAsync(); await new Npgsql.NpgsqlCommand(sql, c, tx).ExecuteNonQueryAsync(); await tx.RollbackAsync(); }
        else { using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _connection, ForeignKeys = true }.ToString()); c.Open(); using var tx = c.BeginTransaction(); using var cmd = new SqliteCommand(sql, c, tx); cmd.ExecuteNonQuery(); tx.Rollback(); }
    }

    private async Task ExecuteManyInRollbackAsync(params string[] statements)
    {
        string sql = string.Concat(statements);
        await ExecuteInRollbackAsync(sql);
    }

    private async Task ExecuteAsync(string sqlite, string postgres)
    {
        if (_postgres) { await using var c = new Npgsql.NpgsqlConnection(_connection); await c.OpenAsync(); await new Npgsql.NpgsqlCommand(postgres, c).ExecuteNonQueryAsync(); }
        else { using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _connection, ForeignKeys = true }.ToString()); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sqlite; cmd.ExecuteNonQuery(); }
    }
    private async Task<string> ScalarStringAsync(string sqlite, string postgres) => _postgres ? (string)(await ScalarAsync(postgres))! : (string)(await ScalarAsync(sqlite))!;
    private async Task<int> ScalarIntAsync(string sqlite, string postgres) => Convert.ToInt32(await ScalarAsync(_postgres ? postgres : sqlite));
    private async Task<bool> ScalarBoolAsync(string sqlite, string postgres) => Convert.ToBoolean(await ScalarAsync(_postgres ? postgres : sqlite));
    private async Task<object?> ScalarAsync(string sql)
    {
        if (_postgres) { await using var c = new Npgsql.NpgsqlConnection(_connection); await c.OpenAsync(); return await new Npgsql.NpgsqlCommand(sql, c).ExecuteScalarAsync(); }
        using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _connection, ForeignKeys = true }.ToString()); sqlite.Open(); using var cmd = sqlite.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar();
    }

    public ValueTask DisposeAsync()
    {
        if (_postgres) Npgsql.NpgsqlConnection.ClearAllPools();
        if (_directory is not null) { SqliteConnection.ClearAllPools(); if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
        return ValueTask.CompletedTask;
    }

    private static string Q(string value) => '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
}
