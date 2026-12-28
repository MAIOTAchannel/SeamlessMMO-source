using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

public sealed class SqliteLegacySourceFenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "legacy-source-fence-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public SqliteLegacySourceFenceTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "legacy.db");
        using SqliteConnection connection = Open();
        Execute(connection, "CREATE TABLE player_progress(user_id TEXT PRIMARY KEY, revision INTEGER NOT NULL, payload TEXT NOT NULL, updated_at_utc TEXT NOT NULL);");
        Execute(connection, "INSERT INTO player_progress VALUES('before',1,'{}','now');");
    }

    [Fact]
    public async Task FreezeResumeAndRollback_RequireTheExactOwnedTuple()
    {
        LegacySourceFenceContext context = await CreateContextAsync(Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForSqlite(_path);

        await fence.FreezeAsync(context, CancellationToken.None);
        LegacySourceFenceStatus frozen = await fence.GetStatusAsync(context, CancellationToken.None);
        await fence.FreezeAsync(context, CancellationToken.None);

        Assert.True(frozen.IsOwnedFrozen);
        Assert.True(frozen.TriggerDefinitionMatches);
        Assert.Equal(context.Owner, frozen.Owner);
        AssertRejected("INSERT INTO player_progress VALUES('after',1,'{}','now');");
        AssertRejected("UPDATE player_progress SET revision=2 WHERE user_id='before';");
        AssertRejected("DELETE FROM player_progress WHERE user_id='before';");

        await fence.UnfreezeAsync(context, CancellationToken.None);
        using SqliteConnection verify = Open();
        using SqliteTransaction rollback = verify.BeginTransaction();
        Execute(verify, "INSERT INTO player_progress VALUES('after',1,'{}','now');", rollback);
        Execute(verify, "UPDATE player_progress SET revision=2 WHERE user_id='before';", rollback);
        Execute(verify, "DELETE FROM player_progress WHERE user_id='after';", rollback);
        rollback.Rollback();
        await AssertLegacyOwnerIsNullAsync();
    }

    [Fact]
    public async Task ForeignFrozenFence_CannotBeTakenOrUnfrozen()
    {
        LegacySourceFence fence = LegacySourceFence.ForSqlite(_path);
        LegacySourceFenceContext foreign = await CreateContextAsync(Guid.NewGuid());
        await fence.FreezeAsync(foreign, CancellationToken.None);
        LegacySourceFenceContext ours = await CreateContextAsync(Guid.NewGuid());

        Assert.Equal("LegacyWriteFenceOwned", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(ours, CancellationToken.None))).Code);
        Assert.Equal("RollbackDenied", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.UnfreezeAsync(ours, CancellationToken.None))).Code);
        await AssertOwnerAsync(foreign.Owner);
    }

    [Fact]
    public async Task ContextForAnotherSqliteFile_CannotCreateMetadataOrFreezeIt()
    {
        string otherPath = Path.Combine(_directory, "other.db");
        using (var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = otherPath }.ToString()))
        {
            other.Open();
            Execute(other, "CREATE TABLE player_progress(user_id TEXT PRIMARY KEY, revision INTEGER NOT NULL, payload TEXT NOT NULL, updated_at_utc TEXT NOT NULL); INSERT INTO player_progress VALUES('other',1,'{}','now');");
        }
        LegacySourceFenceContext sourceA = await CreateContextAsync(Guid.NewGuid());
        LegacySourceFence sourceB = LegacySourceFence.ForSqlite(otherPath);

        Assert.Equal("SourceIdentityConflict", (await Assert.ThrowsAsync<LegacyMigrationException>(() => sourceB.FreezeAsync(sourceA, CancellationToken.None))).Code);
        Assert.Equal("SourceIdentityConflict", (await Assert.ThrowsAsync<LegacyMigrationException>(() => sourceB.UnfreezeAsync(sourceA, CancellationToken.None))).Code);

        using (var other = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = otherPath }.ToString()))
        {
            other.Open();
            Execute(other, "UPDATE player_progress SET revision=2 WHERE user_id='other';");
            using var metadata = new SqliteCommand("SELECT COUNT(*) FROM sqlite_master WHERE type IN ('table','trigger') AND name IN ('legacy_progress_cutover','legacy_player_progress_frozen_insert','legacy_player_progress_frozen_update','legacy_player_progress_frozen_delete');", other);
            Assert.Equal(0L, (long)metadata.ExecuteScalar()!);
        }
        using SqliteConnection original = Open();
        Execute(original, "UPDATE player_progress SET revision=2 WHERE user_id='before';");
    }

    [Fact]
    public async Task VerifyUnfencedWritable_IsDdlFreeForAnUntouchedSqliteSource()
    {
        LegacySourceFenceContext context = await CreateContextAsync(Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForSqlite(_path);

        await fence.VerifyUnfencedWritableAsync(context, CancellationToken.None);

        using SqliteConnection verify = Open();
        using var objects = new SqliteCommand("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'legacy_progress_cutover' OR name LIKE 'legacy_player_progress_frozen_%';", verify);
        Assert.Equal(0L, (long)objects.ExecuteScalar()!);
        Execute(verify, "UPDATE player_progress SET revision=2 WHERE user_id='before';");
    }

    [Fact]
    public void SourceIdentityHelpersPreserveTheEstablishedHashFieldOrder()
    {
        string fullPath = Path.GetFullPath(_path);
        string normalizedPath = OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
        Assert.Equal(SourceIdentity.Hash("sqlite", normalizedPath), SourceIdentity.ForSqlitePath(fullPath));

        var builder = new NpgsqlConnectionStringBuilder("Host=host;Port=5433;Database=legacy;Username=reader;Ssl Mode=Require;Search Path=legacy,public");
        string config = SourceIdentity.Hash("postgres-config-v1", "host", "5433", "legacy", "Require", "reader", "legacy,public");
        Assert.Equal(config, SourceIdentity.ForPostgresConfig(builder));
        Assert.Equal(SourceIdentity.Hash("postgres-resolved-v1", config, "reader", "legacy"), SourceIdentity.ForPostgresResolved(config, "reader", "legacy"));
    }

    [Fact]
    public async Task UnownedFrozenMetadata_CannotBeAdoptedOrCleared()
    {
        using (SqliteConnection connection = Open())
        {
            Execute(connection, LegacyWriteFenceSql.SqliteCreateMetadataTable);
            Execute(connection, "INSERT INTO legacy_progress_cutover(id,state,frozen_at_utc) VALUES(1,'Frozen','old');");
        }
        LegacySourceFence fence = LegacySourceFence.ForSqlite(_path);
        LegacySourceFenceContext context = await CreateContextAsync(Guid.NewGuid());

        Assert.Equal("LegacyWriteFenceOwned", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(context, CancellationToken.None))).Code);
        Assert.Equal("RollbackDenied", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.UnfreezeAsync(context, CancellationToken.None))).Code);
        using SqliteConnection verify = Open();
        using SqliteCommand command = verify.CreateCommand();
        command.CommandText = "SELECT state,operation_id FROM legacy_progress_cutover WHERE id=1;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Frozen", reader.GetString(0));
        Assert.True(reader.IsDBNull(1));
    }

    [Fact]
    public async Task PostCommitHashMismatch_LeavesTheSourceFrozenForReconciliation()
    {
        LegacySourceFenceContext context = await CreateContextAsync(Guid.NewGuid());
        using (SqliteConnection connection = Open()) Execute(connection, "UPDATE player_progress SET revision=2 WHERE user_id='before';");

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => LegacySourceFence.ForSqlite(_path).FreezeAsync(context, CancellationToken.None));

        Assert.Equal("ReviewedPlanMismatch", exception.Code);
        AssertRejected("UPDATE player_progress SET revision=3 WHERE user_id='before';");
    }

    [Fact]
    public async Task StatusRejectsTamperedTriggerDefinition()
    {
        LegacySourceFenceContext context = await CreateContextAsync(Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForSqlite(_path);
        await fence.FreezeAsync(context, CancellationToken.None);
        using (SqliteConnection connection = Open())
        {
            Execute(connection, "DROP TRIGGER legacy_player_progress_frozen_insert;");
            Execute(connection, "CREATE TRIGGER legacy_player_progress_frozen_insert BEFORE INSERT ON player_progress BEGIN SELECT RAISE(ABORT, 'legacy player_progress writes are frozen'); END;");
        }

        Assert.Equal("LegacyWriteFenceMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.GetStatusAsync(context, CancellationToken.None))).Code);
    }

    [Fact]
    public async Task StatusRejectsResidualNamedFenceTriggerInLegacyState()
    {
        LegacySourceFenceContext context = await CreateContextAsync(Guid.NewGuid());
        using (SqliteConnection connection = Open())
            Execute(connection, "CREATE TRIGGER legacy_player_progress_frozen_insert BEFORE INSERT ON player_progress BEGIN SELECT 1; END;");

        Assert.Equal("LegacyWriteFenceMismatch", (await Assert.ThrowsAsync<LegacyMigrationException>(() => LegacySourceFence.ForSqlite(_path).GetStatusAsync(context, CancellationToken.None))).Code);
    }

    [Fact]
    public async Task CommitUnknownAfterUnfreeze_ReconcilesLegacyNullMetadataAndWritableProbe()
    {
        LegacySourceFenceContext context = await CreateContextAsync(Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForSqlite(_path);
        await fence.FreezeAsync(context, CancellationToken.None);
        using (SqliteConnection connection = Open())
        {
            Execute(connection, "DROP TRIGGER legacy_player_progress_frozen_insert; DROP TRIGGER legacy_player_progress_frozen_update; DROP TRIGGER legacy_player_progress_frozen_delete; UPDATE legacy_progress_cutover SET state='Legacy',frozen_at_utc=NULL,operation_id=NULL,cutover_plan_sha256=NULL,logical_id=NULL,source_identity_sha256=NULL,source_manifest_sha256=NULL,source_plan_sha256=NULL WHERE id=1;");
        }

        await fence.UnfreezeAsync(context, CancellationToken.None);
        using SqliteConnection verify = Open();
        Execute(verify, "UPDATE player_progress SET revision=2 WHERE user_id='before';");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private async Task<LegacySourceFenceContext> CreateContextAsync(Guid operationId)
    {
        var reviewer = new SqliteReviewer(_path);
        LegacySourceFenceReview review = await reviewer.RebuildAfterFenceAsync(CancellationToken.None);
        return new LegacySourceFenceContext(new LegacySourceFenceOwner(operationId, Hash('a'), "sqlite-source", review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256), reviewer);
    }

    private async Task AssertOwnerAsync(LegacySourceFenceOwner expected)
    {
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256 FROM legacy_progress_cutover WHERE id=1;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expected.OperationId.ToString("D"), reader.GetString(0));
        Assert.Equal(expected.CutoverPlanSha256, reader.GetString(1));
        Assert.Equal(expected.LogicalId, reader.GetString(2));
        Assert.Equal(expected.SourceIdentitySha256, reader.GetString(3));
        Assert.Equal(expected.SourceManifestSha256, reader.GetString(4));
        Assert.Equal(expected.SourcePlanSha256, reader.GetString(5));
    }

    private async Task AssertLegacyOwnerIsNullAsync()
    {
        using SqliteConnection connection = Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT state,operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256 FROM legacy_progress_cutover WHERE id=1;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Legacy", reader.GetString(0));
        for (int index = 1; index <= 6; index++) Assert.True(reader.IsDBNull(index));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, DefaultTimeout = 5 }.ToString());
        connection.Open();
        return connection;
    }

    private void AssertRejected(string sql)
    {
        using SqliteConnection connection = Open();
        SqliteException exception = Assert.Throws<SqliteException>(() => Execute(connection, sql));
        Assert.Contains("writes are frozen", exception.Message, StringComparison.Ordinal);
    }

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using SqliteCommand command = transaction is null ? connection.CreateCommand() : new SqliteCommand(sql, connection, transaction);
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string Hash(char value) => new(value, 64);
}

[Collection(LegacyPostgresCollection.Name)]
public sealed class PostgresLegacySourceFenceTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task FreezeResumeAndRollback_UseOwnedMetadataAndRealPostgresWrites()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        LegacySourceFenceContext context = await CreateContextAsync(connectionString, Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForPostgres(connectionString);

        await fence.FreezeAsync(context, CancellationToken.None);
        await fence.FreezeAsync(context, CancellationToken.None);
        Assert.True((await fence.GetStatusAsync(context, CancellationToken.None)).IsOwnedFrozen);
        await AssertRejectedAsync(connectionString, "INSERT INTO player_progress VALUES('after',1,'{}',clock_timestamp());");
        await AssertRejectedAsync(connectionString, "UPDATE player_progress SET revision=2 WHERE user_id='before';");
        await AssertRejectedAsync(connectionString, "DELETE FROM player_progress WHERE user_id='before';");

        await fence.UnfreezeAsync(context, CancellationToken.None);
        await fence.FreezeAsync(context, CancellationToken.None);
        await fence.UnfreezeAsync(context, CancellationToken.None);
        await using var verify = new NpgsqlConnection(connectionString);
        await verify.OpenAsync();
        await using NpgsqlTransaction rollback = await verify.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("INSERT INTO player_progress VALUES('after',1,'{}',clock_timestamp()); UPDATE player_progress SET revision=2 WHERE user_id='before'; DELETE FROM player_progress WHERE user_id='after';", verify, rollback);
        await command.ExecuteNonQueryAsync();
        await rollback.RollbackAsync();
    }

    [Fact]
    public async Task ForeignOwnership_IsNotOverwrittenOrUnfrozen()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        LegacySourceFence fence = LegacySourceFence.ForPostgres(connectionString);
        LegacySourceFenceContext foreign = await CreateContextAsync(connectionString, Guid.NewGuid());
        await fence.FreezeAsync(foreign, CancellationToken.None);
        LegacySourceFenceContext ours = await CreateContextAsync(connectionString, Guid.NewGuid());

        Assert.Equal("LegacyWriteFenceOwned", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.FreezeAsync(ours, CancellationToken.None))).Code);
        Assert.Equal("RollbackDenied", (await Assert.ThrowsAsync<LegacyMigrationException>(() => fence.UnfreezeAsync(ours, CancellationToken.None))).Code);
        await AssertOwnerAsync(connectionString, foreign.Owner);
    }

    [Fact]
    public async Task ContextForAnotherPostgresDatabase_CannotCreateMetadataOrFreezeIt()
    {
        string sourceAConnection = await fixture.CreateDatabaseAsync();
        string sourceBConnection = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(sourceAConnection);
        await CreateSourceAsync(sourceBConnection);
        LegacySourceFenceContext sourceA = await CreateContextAsync(sourceAConnection, Guid.NewGuid());
        LegacySourceFence sourceB = LegacySourceFence.ForPostgres(sourceBConnection);

        Assert.Equal("SourceIdentityConflict", (await Assert.ThrowsAsync<LegacyMigrationException>(() => sourceB.FreezeAsync(sourceA, CancellationToken.None))).Code);
        Assert.Equal("SourceIdentityConflict", (await Assert.ThrowsAsync<LegacyMigrationException>(() => sourceB.UnfreezeAsync(sourceA, CancellationToken.None))).Code);
        await AssertNoFenceObjectsAsync(sourceBConnection);
        await using var verifyB = new NpgsqlConnection(sourceBConnection);
        await verifyB.OpenAsync();
        await using var writeB = new NpgsqlCommand("UPDATE player_progress SET revision=2 WHERE user_id='before';", verifyB);
        Assert.Equal(1, await writeB.ExecuteNonQueryAsync());
        await AssertNoFenceObjectsAsync(sourceAConnection);
    }

    [Fact]
    public async Task ContextForAnotherSchemaInTheSamePostgresDatabase_CannotFreezeIt()
    {
        string databaseConnection = await fixture.CreateDatabaseAsync();
        await using (var connection = new NpgsqlConnection(databaseConnection))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE SCHEMA source_a; CREATE SCHEMA source_b; CREATE TABLE source_a.player_progress(user_id text PRIMARY KEY, revision bigint NOT NULL, payload text NOT NULL, updated_at_utc timestamptz NOT NULL); CREATE TABLE source_b.player_progress(LIKE source_a.player_progress INCLUDING ALL); INSERT INTO source_a.player_progress VALUES('before',1,'{}',clock_timestamp()); INSERT INTO source_b.player_progress VALUES('before',1,'{}',clock_timestamp());", connection);
            await command.ExecuteNonQueryAsync();
        }
        string sourceAConnection = new NpgsqlConnectionStringBuilder(databaseConnection) { SearchPath = "source_a" }.ToString();
        string sourceBConnection = new NpgsqlConnectionStringBuilder(databaseConnection) { SearchPath = "source_b" }.ToString();
        LegacySourceFenceContext sourceA = await CreateContextAsync(sourceAConnection, Guid.NewGuid());
        LegacySourceFence sourceB = LegacySourceFence.ForPostgres(sourceBConnection);

        Assert.Equal("SourceIdentityConflict", (await Assert.ThrowsAsync<LegacyMigrationException>(() => sourceB.FreezeAsync(sourceA, CancellationToken.None))).Code);
        await AssertNoFenceObjectsAsync(sourceBConnection);
        await using var verify = new NpgsqlConnection(sourceBConnection);
        await verify.OpenAsync();
        await using var write = new NpgsqlCommand("UPDATE player_progress SET revision=2 WHERE user_id='before';", verify);
        Assert.Equal(1, await write.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task CommitUnknownAfterUnfreeze_ReconcilesLegacyNullMetadataAndWritableProbe()
    {
        string connectionString = await fixture.CreateDatabaseAsync();
        await CreateSourceAsync(connectionString);
        LegacySourceFenceContext context = await CreateContextAsync(connectionString, Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForPostgres(connectionString);
        await fence.FreezeAsync(context, CancellationToken.None);

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("DROP TRIGGER legacy_player_progress_frozen_write ON public.player_progress; DROP FUNCTION public.reject_frozen_legacy_player_progress_write(); UPDATE public.legacy_progress_cutover SET state='Legacy',frozen_at_utc=NULL,operation_id=NULL,cutover_plan_sha256=NULL,logical_id=NULL,source_identity_sha256=NULL,source_manifest_sha256=NULL,source_plan_sha256=NULL WHERE id=1;", connection);
            await command.ExecuteNonQueryAsync();
        }

        await fence.UnfreezeAsync(context, CancellationToken.None);
        await using var verify = new NpgsqlConnection(connectionString);
        await verify.OpenAsync();
        await using var write = new NpgsqlCommand("UPDATE player_progress SET revision=2 WHERE user_id='before';", verify);
        Assert.Equal(1, await write.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task NonPublicSchema_IsFullyQualifiedAndDoesNotUsePublicObjects()
    {
        string databaseConnection = await fixture.CreateDatabaseAsync();
        await using (var connection = new NpgsqlConnection(databaseConnection))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE SCHEMA legacy; CREATE TABLE legacy.player_progress(user_id text PRIMARY KEY, revision bigint NOT NULL, payload text NOT NULL, updated_at_utc timestamptz NOT NULL); INSERT INTO legacy.player_progress VALUES('before',1,'{}',clock_timestamp()); CREATE TABLE public.player_progress(LIKE legacy.player_progress INCLUDING ALL); INSERT INTO public.player_progress VALUES('public',1,'{}',clock_timestamp());", connection);
            await command.ExecuteNonQueryAsync();
        }
        string connectionString = new NpgsqlConnectionStringBuilder(databaseConnection) { SearchPath = "legacy, public" }.ToString();
        LegacySourceFenceContext context = await CreateContextAsync(connectionString, Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForPostgres(connectionString);

        await fence.FreezeAsync(context, CancellationToken.None);
        await AssertRejectedAsync(connectionString, "UPDATE legacy.player_progress SET revision=2 WHERE user_id='before';");
        await using var verify = new NpgsqlConnection(databaseConnection);
        await verify.OpenAsync();
        await using var publicWrite = new NpgsqlCommand("UPDATE public.player_progress SET revision=2 WHERE user_id='public';", verify);
        Assert.Equal(1, await publicWrite.ExecuteNonQueryAsync());
        await using var publicMetadata = new NpgsqlCommand("SELECT to_regclass('public.legacy_progress_cutover')::text;", verify);
        Assert.Equal(DBNull.Value, await publicMetadata.ExecuteScalarAsync());
        await fence.UnfreezeAsync(context, CancellationToken.None);
    }

    [Fact]
    public async Task HostileCatalogShadowingCannotRedirectTheFenceToAnotherSource()
    {
        string databaseConnection = await fixture.CreateDatabaseAsync();
        await using (var connection = new NpgsqlConnection(databaseConnection))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE SCHEMA hostile; CREATE TABLE hostile.player_progress(user_id text PRIMARY KEY, revision bigint NOT NULL, payload text NOT NULL, updated_at_utc timestamptz NOT NULL); CREATE TABLE public.player_progress(LIKE hostile.player_progress INCLUDING ALL); INSERT INTO hostile.player_progress VALUES('source-a',1,'{}',pg_catalog.clock_timestamp()); INSERT INTO public.player_progress VALUES('source-b',1,'{}',pg_catalog.clock_timestamp()); CREATE TABLE hostile.pg_trigger(tgrelid oid, tgname name, tgisinternal boolean, tgenabled \"char\", tgtype smallint, tgfoid oid); CREATE FUNCTION hostile.to_regclass(text) RETURNS pg_catalog.regclass LANGUAGE sql AS $$ SELECT 'public.player_progress'::pg_catalog.regclass $$;", connection);
            await command.ExecuteNonQueryAsync();
        }
        string connectionString = new NpgsqlConnectionStringBuilder(databaseConnection) { SearchPath = "hostile, pg_catalog" }.ToString();
        LegacySourceFenceContext context = await CreateContextAsync(connectionString, Guid.NewGuid());
        LegacySourceFence fence = LegacySourceFence.ForPostgres(connectionString);

        await fence.FreezeAsync(context, CancellationToken.None);
        await AssertRejectedAsync(connectionString, "UPDATE hostile.player_progress SET revision=2 WHERE user_id='source-a';");
        await using (var verify = new NpgsqlConnection(databaseConnection))
        {
            await verify.OpenAsync();
            await using var write = new NpgsqlCommand("UPDATE public.player_progress SET revision=2 WHERE user_id='source-b';", verify);
            Assert.Equal(1, await write.ExecuteNonQueryAsync());
            await using var metadata = new NpgsqlCommand("SELECT pg_catalog.to_regclass('hostile.legacy_progress_cutover')::text, pg_catalog.to_regclass('public.legacy_progress_cutover')::text;", verify);
            await using NpgsqlDataReader reader = await metadata.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("hostile.legacy_progress_cutover", reader.GetString(0));
            Assert.True(reader.IsDBNull(1));
        }
        await fence.UnfreezeAsync(context, CancellationToken.None);
    }

    [Fact]
    public async Task SearchPathContainingPgTemp_UsesTheResolvedNonTemporarySchema()
    {
        string databaseConnection = await fixture.CreateDatabaseAsync();
        await using (var connection = new NpgsqlConnection(databaseConnection))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("CREATE SCHEMA legacy; CREATE TABLE legacy.player_progress(user_id text PRIMARY KEY, revision bigint NOT NULL, payload text NOT NULL, updated_at_utc timestamptz NOT NULL); INSERT INTO legacy.player_progress VALUES('legacy',1,'{}',clock_timestamp());", connection);
            await command.ExecuteNonQueryAsync();
        }
        string connectionString = new NpgsqlConnectionStringBuilder(databaseConnection) { SearchPath = "pg_temp, legacy" }.ToString();
        LegacySourceFenceContext context = await CreateContextAsync(connectionString, Guid.NewGuid());

        LegacySourceFence fence = LegacySourceFence.ForPostgres(connectionString);
        await fence.FreezeAsync(context, CancellationToken.None);
        await using var verify = new NpgsqlConnection(databaseConnection);
        await verify.OpenAsync();
        await using var metadata = new NpgsqlCommand("SELECT to_regclass('legacy.legacy_progress_cutover')::text;", verify);
        Assert.Equal("legacy.legacy_progress_cutover", await metadata.ExecuteScalarAsync());
        await fence.UnfreezeAsync(context, CancellationToken.None);
    }

    private static async Task CreateSourceAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("CREATE TABLE player_progress(user_id text PRIMARY KEY, revision bigint NOT NULL, payload text NOT NULL, updated_at_utc timestamptz NOT NULL); INSERT INTO player_progress VALUES('before',1,'{}',clock_timestamp());", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<LegacySourceFenceContext> CreateContextAsync(string connectionString, Guid operationId)
    {
        var reviewer = new PostgresReviewer(connectionString);
        LegacySourceFenceReview review = await reviewer.RebuildAfterFenceAsync(CancellationToken.None);
        return new LegacySourceFenceContext(new LegacySourceFenceOwner(operationId, new string('a', 64), "postgres-source", review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256), reviewer);
    }

    private static async Task AssertRejectedAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        PostgresException exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal("55000", exception.SqlState);
    }

    private static async Task AssertOwnerAsync(string connectionString, LegacySourceFenceOwner expected)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT operation_id,cutover_plan_sha256,logical_id,source_identity_sha256,source_manifest_sha256,source_plan_sha256 FROM legacy_progress_cutover WHERE id=1;", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expected.OperationId, reader.GetGuid(0));
        Assert.Equal(expected.CutoverPlanSha256, reader.GetString(1));
        Assert.Equal(expected.LogicalId, reader.GetString(2));
    }

    private static async Task AssertNoFenceObjectsAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass('legacy_progress_cutover') IS NULL AND NOT EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid=to_regclass('player_progress') AND tgname='legacy_player_progress_frozen_write');", connection);
        Assert.True((bool)(await command.ExecuteScalarAsync())!);
    }
}

internal sealed class SqliteReviewer(string path) : ILegacySourceFenceReviewer
{
    public async Task<LegacySourceFenceReview> RebuildAfterFenceAsync(CancellationToken cancellationToken)
    {
        await using var reader = new SqliteLegacyProgressReader(path);
        IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), cancellationToken);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
        return new LegacySourceFenceReview(reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!);
    }
}

internal sealed class PostgresReviewer(string connectionString) : ILegacySourceFenceReviewer
{
    public async Task<LegacySourceFenceReview> RebuildAfterFenceAsync(CancellationToken cancellationToken)
    {
        await using var reader = new PostgresLegacyProgressReader(connectionString);
        IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), cancellationToken);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
        return new LegacySourceFenceReview(reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!);
    }
}
