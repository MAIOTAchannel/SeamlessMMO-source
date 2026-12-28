using Npgsql;
using Seamless.Progress;
using Xunit;
namespace Seamless.ProgressTests;
public sealed class ItemAuditSchemaStartupTests(PostgresClusterFixture fixture) : IClassFixture<PostgresClusterFixture>
{
    [Fact]
    public async Task V6WithoutAuditStillStartsAndV7MigrationRequiresRestart()
    {
        await using var cluster=fixture.NewTestCluster(); await cluster.StartAsync();
        string cs=cluster.GetConnectionString();
        await using var old=new ProgressDatabase(cs);
        await CanonicalCutoverFixture.BootstrapAsync(old,cs);
        Assert.Equal(6,old.CanonicalSchema.Version);
        Assert.True(await old.IsRuntimeReadyAsync(default));
        await using (var oldConn = await old.OpenConnectionAsync(default))
            Assert.False(await ProgressSchemaInspector.ValidateAsync(oldConn, null, ProgressCanonicalSchema.V7, default));
        await ItemAuditSchemaTestFixture.MakeGuildReadyAsync(cs);
        await ItemAcquisitionAudit.MigrateAsync(cs,new NpgsqlConnectionStringBuilder(cs).Database!,default);
        Assert.False(await old.IsCurrentGenerationAsync(default));
        Assert.False(await old.IsRuntimeReadyAsync(default));
        await using var restarted=new ProgressDatabase(cs);
        await restarted.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(),default);
        Assert.Equal(7,restarted.CanonicalSchema.Version);
        Assert.True(await restarted.IsRuntimeReadyAsync(default));
        await using (var v7Conn = await restarted.OpenConnectionAsync(default))
            Assert.True(await ProgressSchemaInspector.ValidateAsync(v7Conn, null, ProgressCanonicalSchema.V7, default));
        // Exact target retry does not increment generation or require a running migration.
        long generation=restarted.Generation;
        await ItemAcquisitionAudit.MigrateAsync(cs,new NpgsqlConnectionStringBuilder(cs).Database!,default);
        Assert.True(await restarted.IsCurrentGenerationAsync(default));
        Assert.Equal(generation,restarted.Generation);
        await using var secondRestart=new ProgressDatabase(cs);
        await secondRestart.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(),default);
        Assert.True(await secondRestart.IsRuntimeReadyAsync(default));
    }

    [Theory]
    [InlineData("DROP INDEX trade_proof.item_acquisition_audit_pending;")]
    [InlineData("DROP TABLE trade_proof.item_acquisition_audit_owner;")]
    [InlineData("ALTER TABLE trade_proof.item_acquisition_audit_outbox ALTER COLUMN revision TYPE text USING revision::text;")]
    [InlineData("CREATE TABLE trade_proof.unknown_item_audit(payload text);")]
    [InlineData("CREATE SCHEMA unknown_item_audit;")]
    public async Task V7RestartRejectsMissingMalformedAndUnknownObjects(string corruption)
    {
        await using var cluster=fixture.NewTestCluster(); await cluster.StartAsync();
        string cs=cluster.GetConnectionString();
        await using var first=new ProgressDatabase(cs);
        await CanonicalCutoverFixture.BootstrapAsync(first,cs);
        await ItemAuditSchemaTestFixture.MigrateAndRestartAsync(first,cs);
        await using(var c=new NpgsqlConnection(cs))
        { await c.OpenAsync(); await using var ddl=new NpgsqlCommand(corruption,c); await ddl.ExecuteNonQueryAsync(); }
        await using var restart=new ProgressDatabase(cs);
        await Assert.ThrowsAsync<NpgsqlException>(()=>restart.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(),default));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ItemAcquisitionAudit.MigrateAsync(cs,new NpgsqlConnectionStringBuilder(cs).Database!,default));
    }

    [Fact]
    public async Task UnversionedAuditTablesCannotBeAdoptedAndPendingCutoverCannotMigrate()
    {
        await using var cluster=fixture.NewTestCluster(); await cluster.StartAsync();
        string cs=cluster.GetConnectionString();
        await using var db=new ProgressDatabase(cs);
        await CanonicalCutoverFixture.BootstrapAsync(db,cs);
        string name=new NpgsqlConnectionStringBuilder(cs).Database!;
        // Guild cutover is still Pending; migration cannot silently expand the schema.
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ItemAcquisitionAudit.MigrateAsync(cs,name,default));
        await using(var c=new NpgsqlConnection(cs))
        {
            await c.OpenAsync();
            await using var ddl=new NpgsqlCommand(ProgressCanonicalSchema.V7.UpgradeFromPreviousSql!,c); await ddl.ExecuteNonQueryAsync();
        }
        await ItemAuditSchemaTestFixture.MakeGuildReadyAsync(cs);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ItemAcquisitionAudit.MigrateAsync(cs,name,default));
        await using var restart=new ProgressDatabase(cs);
        await Assert.ThrowsAsync<NpgsqlException>(()=>restart.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(),default));
    }

    [Fact]
    public async Task MigrationRefusesActiveRuntimeGateAndOpenPlacement()
    {
        await using var cluster=fixture.NewTestCluster(); await cluster.StartAsync();
        string cs=cluster.GetConnectionString();
        await using var db=new ProgressDatabase(cs); await CanonicalCutoverFixture.BootstrapAsync(db,cs);
        await ItemAuditSchemaTestFixture.MakeGuildReadyAsync(cs);
        await using(var c=new NpgsqlConnection(cs))
        {
            await c.OpenAsync(); await using var t=await c.BeginTransactionAsync();
            Assert.True(await ProgressRuntimeGate.TryEnterAsync(c,t,default));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>ItemAcquisitionAudit.MigrateAsync(cs,new NpgsqlConnectionStringBuilder(cs).Database!,default));
            await t.RollbackAsync();
            await using var insert=new NpgsqlCommand("INSERT INTO trade_proof.player_root(user_id) VALUES('alice'); INSERT INTO trade_proof.player_zone_placement(user_id,placement_id,session_epoch,zone_id,zone_name,state) VALUES('alice','00000000-0000-0000-0000-000000000333',1,'zone-a','Zone_1','Active');",c);
            await insert.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ItemAcquisitionAudit.MigrateAsync(cs,new NpgsqlConnectionStringBuilder(cs).Database!,default));
    }

    [Fact]
    public async Task VersionSevenMigrationCliAndStatusUseStrictTarget()
    {
        await using var cluster=fixture.NewTestCluster(); await cluster.StartAsync();
        string cs=cluster.GetConnectionString();
        await using var db=new ProgressDatabase(cs); await CanonicalCutoverFixture.BootstrapAsync(db,cs);
        await ItemAuditSchemaTestFixture.MakeGuildReadyAsync(cs);
        Assert.Equal(0,await RunMigration("apply","--to-version","7"));
        Assert.Equal(0,await RunMigration("status","--expect-version","7"));
        Assert.NotEqual(0,await RunMigration("status","--expect-version","6"));
        await using(var c=new NpgsqlConnection(cs))
        { await c.OpenAsync(); await using var ddl=new NpgsqlCommand("DROP INDEX trade_proof.item_acquisition_audit_pending;",c); await ddl.ExecuteNonQueryAsync(); }
        Assert.NotEqual(0,await RunMigration("apply","--to-version","7"));
        Assert.NotEqual(0,await RunMigration("status","--expect-version","7"));
        async Task<int> RunMigration(params string[] arguments)
        {
            string configuration=new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            string dll=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../ProgressSchemaMigration/bin",configuration,"net10.0/ProgressSchemaMigration.dll"));
            var start=new System.Diagnostics.ProcessStartInfo("dotnet") {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            start.ArgumentList.Add(dll); foreach(string argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["PROGRESS_POSTGRES_CONNECTION_STRING"]=cs;
            using var child=System.Diagnostics.Process.Start(start)!;
            Task<string> output=child.StandardOutput.ReadToEndAsync(),error=child.StandardError.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await child.WaitForExitAsync(timeout.Token); await output; await error; return child.ExitCode;
        }
    }

    [Fact]
    public async Task FreshV7MatchesPinnedCatalog()
    {
        await using var cluster=fixture.NewTestCluster(); await cluster.StartAsync();
        await using var c=new NpgsqlConnection(cluster.GetConnectionString()); await c.OpenAsync();
        await using(var ddl=new NpgsqlCommand(ProgressCanonicalSchema.V7.FullSql,c)) await ddl.ExecuteNonQueryAsync();
        string actual=await ProgressSchemaInspector.FingerprintAsync(c,null,ProgressCanonicalSchema.V7,default);
        Assert.True(ProgressCanonicalSchema.V7.ExpectedFingerprint==actual,"Fingerprint="+actual);
        Assert.Equal(ProgressCanonicalSchema.V7.ExpectedObjectManifest.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries),await ProgressSchemaInspector.ObjectManifestAsync(c,null,default));
    }
}

internal static class ItemAuditSchemaTestFixture
{
    internal static async Task MigrateAndRestartAsync(ProgressDatabase database,string connectionString)
    {
        await MakeGuildReadyAsync(connectionString);
        await ItemAcquisitionAudit.MigrateAsync(connectionString,new NpgsqlConnectionStringBuilder(connectionString).Database!,default);
        await database.InitializeCanonicalAsync(CanonicalCutoverFixture.EmptyCatalog(),default);
    }
    internal static async Task MakeGuildReadyAsync(string connectionString)
    {
        await using(var c=new NpgsqlConnection(connectionString))
        {
            await c.OpenAsync();
            await using var ready=new NpgsqlCommand("UPDATE trade_proof.guild_cutover_state SET state='Ready',operation_id='00000000-0000-0000-0000-000000000504',source_manifest_sha256=repeat('a',64),batch_manifest_sha256=repeat('a',64),started_at=clock_timestamp(),ready_at=clock_timestamp() WHERE id=1 AND state<>'Ready';",c);
            await ready.ExecuteNonQueryAsync();
        }
    }
}
