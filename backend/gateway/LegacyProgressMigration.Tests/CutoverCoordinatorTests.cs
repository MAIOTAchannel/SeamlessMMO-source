using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;
using Seamless.Progress;

namespace LegacyProgressMigration.Tests;

[Collection(LegacyPostgresCollection.Name)]
public sealed class CutoverCoordinatorTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task FreezeThenRollback_UsesTheClaimedTargetAndOnlyTheOwnedSourceFence()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var coordinator = new CutoverCoordinator(target);
            await coordinator.FreezeAsync(claim, [reviewed], journal, CancellationToken.None);

            Assert.Equal("Frozen", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            await Assert.ThrowsAsync<SqliteException>(() => source.ExecuteAsync("UPDATE player_progress SET revision=2 WHERE user_id='legacy-user';"));

            await coordinator.RollbackFreezeAsync(claim, [reviewed], journal, CancellationToken.None);

            Assert.Equal("RolledBack", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            await source.ExecuteAsync("UPDATE player_progress SET revision=2 WHERE user_id='legacy-user';");
            Assert.Equal(2L, await source.ScalarAsync<long>("SELECT revision FROM player_progress WHERE user_id='legacy-user';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task WrongTargetIdentityRejectsBeforeTargetOrSourceMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, Hash("wrong-target"), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("TargetIdentityConflict", exception.Code);
            Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT COUNT(*) FROM trade_proof.progress_cutover_operation;"));
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.False(File.Exists(journal));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task LegacyStatusIsReadOnlyForAnUntouchedTargetAndSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            CutoverCoordinatorStatus status = await new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None);

            Assert.Equal("Legacy", status.TargetState);
            Assert.Null(status.OperationPhase);
            Assert.Equal("Legacy", Assert.Single(status.Sources).State);
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.False(File.Exists(journal));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task UntouchedLegacyStatusRejectsAWriteDeniedSourceWithoutCreatingFenceDdl()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await source.ExecuteAsync("CREATE TRIGGER status_write_deny BEFORE UPDATE ON player_progress BEGIN SELECT RAISE(ABORT, 'status write deny'); END;");

            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("RecoveryRequired", exception.Code);
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.False(File.Exists(journal));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task FrozenStatusRejectsAnUnfrozenSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None);
            await reviewed.Fence.UnfreezeAsync(reviewed.FenceContext, CancellationToken.None);

            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("RecoveryRequired", exception.Code);
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RolledBackStatusRejectsAStillFrozenSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None);
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='RolledBack' WHERE id=1;");

            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("RecoveryRequired", exception.Code);
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task FreezingStatusRejectsRollbackJournalEvidence()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None);
            await reviewed.Fence.UnfreezeAsync(reviewed.FenceContext, CancellationToken.None);
            await using (CutoverJournal writable = await CutoverJournal.OpenForResumeAsync(journal, JournalContextFor(operationId, reviewed), CancellationToken.None))
                await writable.AppendAsync("Unfrozen", reviewed.Owner.LogicalId, reviewed.Owner.SourceIdentitySha256, CancellationToken.None);
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='Freezing' WHERE id=1;");

            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("RecoveryRequired", exception.Code);
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RollingBackStatusAcceptsAnUnfreezeCommittedBeforeItsJournalAppend()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None);
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='RollingBack' WHERE id=1;");
            await reviewed.Fence.UnfreezeAsync(reviewed.FenceContext, CancellationToken.None);

            CutoverCoordinatorStatus status = await new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None);

            Assert.Equal("RollingBack", status.OperationPhase);
            Assert.Equal("Legacy", Assert.Single(status.Sources).State);
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task FreezingStatusAllowsTheNextFenceCommittedBeforeItsJournalFrame()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None);
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='Freezing' WHERE id=1;");
            File.Delete(journal);
            await using (CutoverJournal ignored = await CutoverJournal.CreateNewAsync(journal, JournalContextFor(operationId, reviewed), CancellationToken.None)) { }

            CutoverCoordinatorStatus status = await new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None);

            Assert.Equal("Freezing", status.OperationPhase);
            Assert.True(Assert.Single(status.Sources).IsOwnedFrozen);
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RecoveryRequiredStatusReportsOnlyRecordedRollbackEvidence()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None);
            await reviewed.Fence.UnfreezeAsync(reviewed.FenceContext, CancellationToken.None);
            await using (CutoverJournal writable = await CutoverJournal.OpenForResumeAsync(journal, JournalContextFor(operationId, reviewed), CancellationToken.None))
                await writable.AppendAsync("Unfrozen", reviewed.Owner.LogicalId, reviewed.Owner.SourceIdentitySha256, CancellationToken.None);
            await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='RecoveryRequired' WHERE id=1;");

            CutoverCoordinatorStatus status = await new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None);

            Assert.Equal("RecoveryRequired", status.OperationPhase);
            Assert.Equal("Legacy", Assert.Single(status.Sources).State);
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task MissingTargetSchemaRejectsBeforeSourceMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("TargetSchemaMismatch", exception.Code);
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.False(File.Exists(journal));
        }
        finally { File.Delete(journal); }
    }

    [Theory]
    [InlineData("Ready")]
    [InlineData("Importing")]
    public async Task NonLegacyTargetStateRejectsBeforeSourceMutation(string state)
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_state SET state=@state,source_manifest_sha256=@hash;", ("state", state), ("hash", Hash("existing")));
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverConflict", exception.Code);
            Assert.Equal(state, await ScalarAsync<string>(target, "SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task ExistingImportMarkerRejectsBeforeSourceMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await ExecuteAsync(target, "INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES('existing',1); INSERT INTO trade_proof.legacy_player_import(user_id,source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision) VALUES('existing',@identity,1,@payload,1);", ("identity", Hash("source")), ("payload", Hash("payload")));
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverConflict", exception.Code);
            Assert.Equal(1L, await ScalarAsync<long>(target, "SELECT COUNT(*) FROM trade_proof.legacy_player_import;"));
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RolledBackOperationIsReclaimedOnlyAfterNewPlanSourcesAreWritable()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid oldOperation = Guid.NewGuid();
        CutoverCoordinatorSource oldSource = await source.ReviewAsync(oldOperation, Hash("old-plan"));
        CutoverOperationClaim oldClaim = new(oldOperation, await TargetIdentityAsync(target), Hash("old-batch"), Hash("old-plan"));
        string oldJournal = TemporaryJournalPath();
        string newJournal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(oldClaim, [oldSource], oldJournal, CancellationToken.None);
            await new CutoverCoordinator(target).RollbackFreezeAsync(oldClaim, [oldSource], oldJournal, CancellationToken.None);
            DateTime before = await ScalarAsync<DateTime>(target, "SELECT updated_at FROM trade_proof.progress_cutover_operation WHERE id=1;");
            await oldSource.Fence.FreezeAsync(oldSource.FenceContext, CancellationToken.None);

            Guid newOperation = Guid.NewGuid();
            CutoverCoordinatorSource newSource = await source.ReviewAsync(newOperation, Hash("new-plan"));
            CutoverOperationClaim newClaim = new(newOperation, await TargetIdentityAsync(target), Hash("new-batch"), Hash("new-plan"));
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(newClaim, [newSource], newJournal, CancellationToken.None));

            Assert.Equal("LegacyWriteFenceMismatch", exception.Code);
            await using var verify = new NpgsqlConnection(target);
            await verify.OpenAsync();
            await using var query = new NpgsqlCommand("SELECT operation_id,phase,batch_manifest_sha256,cutover_plan_sha256,updated_at FROM trade_proof.progress_cutover_operation WHERE id=1;", verify);
            await using NpgsqlDataReader row = await query.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal(oldOperation, row.GetGuid(0));
            Assert.Equal("RolledBack", row.GetString(1));
            Assert.Equal(Hash("old-batch"), row.GetString(2));
            Assert.Equal(Hash("old-plan"), row.GetString(3));
            Assert.Equal(before, row.GetDateTime(4));
        }
        finally
        {
            File.Delete(oldJournal);
            File.Delete(newJournal);
        }
    }

    [Fact]
    public async Task BusyTargetLockRejectsBeforeAnySourceOrTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        await using var holder = new NpgsqlConnection(target);
        await holder.OpenAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock(pg_catalog.hashtextextended(@name,0));", holder))
        {
            hold.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            await hold.ExecuteNonQueryAsync();
        }
        try
        {
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverBusy", exception.Code);
            Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT COUNT(*) FROM trade_proof.progress_cutover_operation;"));
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended(@name,0));", holder);
            release.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            await release.ExecuteNonQueryAsync();
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task DuplicatePhysicalSourceIsRejectedBeforeOpeningTheTarget()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource first = await source.ReviewAsync(operationId, Hash("plan"));
        LegacySourceFenceOwner secondOwner = first.Owner with { LogicalId = "source-b" };
        CutoverCoordinatorSource duplicate = new(first.Fence, new LegacySourceFenceContext(secondOwner, first.FenceContext.Reviewer));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(claim, [first, duplicate], journal, CancellationToken.None));

            Assert.Equal("CutoverClaimMismatch", exception.Code);
            Assert.Equal(0L, await ScalarAsync<long>(target, "SELECT COUNT(*) FROM trade_proof.progress_cutover_operation;"));
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task LostTargetSessionLockStopsBeforeTheNextSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var hooks = new CutoverCoordinatorHooks(async (index, connection, ct) =>
            {
                if (index != 1) return;
                await using var unlock = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended(@name,0));", connection);
                unlock.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
                await unlock.ExecuteNonQueryAsync(ct);
            });
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, hooks).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverLockLost", exception.Code);
            Assert.Equal("Freezing", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            Assert.Equal(1L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.Equal(0L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RolledBackStatusAcceptsARecoveredFrozenPrefixShorterThanTheSourceSet()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var loseLock = new CutoverCoordinatorHooks(async (index, connection, ct) =>
            {
                if (index != 1) return;
                await using var unlock = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended(@name,0));", connection);
                unlock.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
                await unlock.ExecuteNonQueryAsync(ct);
            });
            await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, loseLock).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            await new CutoverCoordinator(target).RollbackFreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);
            CutoverCoordinatorStatus status = await new CutoverCoordinator(target).StatusAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);

            Assert.Equal("RolledBack", status.OperationPhase);
            Assert.All(status.Sources, static source => Assert.Equal("Legacy", source.State));
            Assert.Equal(["Frozen", "Unfrozen"], (await CutoverJournal.InspectAsync(journal, JournalContextFor(operationId, firstReviewed, secondReviewed), CancellationToken.None)).Records.Select(static record => record.Kind));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RolledBackStatusAcceptsAnEmptyRecoveredFrozenPrefix()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var loseLock = new CutoverCoordinatorHooks(async (index, connection, ct) =>
            {
                if (index != 0) return;
                await using var unlock = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended(@name,0));", connection);
                unlock.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
                await unlock.ExecuteNonQueryAsync(ct);
            });
            await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, loseLock).FreezeAsync(claim, [reviewed], journal, CancellationToken.None));

            await new CutoverCoordinator(target).RollbackFreezeAsync(claim, [reviewed], journal, CancellationToken.None);
            CutoverCoordinatorStatus status = await new CutoverCoordinator(target).StatusAsync(claim, [reviewed], journal, CancellationToken.None);

            Assert.Equal("RolledBack", status.OperationPhase);
            Assert.Empty((await CutoverJournal.InspectAsync(journal, JournalContextFor(operationId, reviewed), CancellationToken.None)).Records);
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task ChangedTargetPhaseStopsBeforeTheNextSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var hooks = new CutoverCoordinatorHooks(async (index, _, _) =>
            {
                if (index == 1)
                    await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET phase='RecoveryRequired' WHERE id=1;");
            });
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, hooks).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverPhaseChanged", exception.Code);
            Assert.Equal(1L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.Equal(0L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task ChangedTargetStateStopsBeforeTheNextSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var hooks = new CutoverCoordinatorHooks(async (index, _, _) =>
            {
                if (index == 1)
                    await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_state SET state='Importing',source_manifest_sha256=@hash;", ("hash", Hash("changed")));
            });
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, hooks).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverPhaseChanged", exception.Code);
            Assert.Equal(1L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.Equal(0L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task FreezingRecoveryReconcilesTheFrozenJournalPrefixBeforeTruncatingItsPartialTail()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var loseLock = new CutoverCoordinatorHooks(async (index, connection, ct) =>
            {
                if (index != 1) return;
                await using var unlock = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended(@name,0));", connection);
                unlock.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
                await unlock.ExecuteNonQueryAsync(ct);
            });
            await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, loseLock).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));
            await File.AppendAllBytesAsync(journal, [0x00]);

            await new CutoverCoordinator(target).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);

            Assert.Equal("Frozen", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            Assert.Equal(1L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.Equal(1L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RollingBackRecoveryResumesFromTheUnfrozenJournalPrefix()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);
            var loseLock = new CutoverCoordinatorHooks(async (index, connection, ct) =>
            {
                if (index != 1) return;
                await using var unlock = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended(@name,0));", connection);
                unlock.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
                await unlock.ExecuteNonQueryAsync(ct);
            });
            await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, loseLock).RollbackFreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            await new CutoverCoordinator(target).RollbackFreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);

            Assert.Equal("RolledBack", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            Assert.Equal(0L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'legacy_player_progress_frozen_%';"));
            Assert.Equal(0L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'legacy_player_progress_frozen_%';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RollingBackReconstructsAnUnfreezeThatCommittedBeforeJournalAppend()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);
            await firstReviewed.Fence.UnfreezeAsync(firstReviewed.FenceContext, CancellationToken.None);

            await new CutoverCoordinator(target).RollbackFreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);

            Assert.Equal("RolledBack", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            Assert.Equal(0L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'legacy_player_progress_frozen_%';"));
            Assert.Equal(0L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'legacy_player_progress_frozen_%';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task RollingBackReconstructsEveryCommittedFrozenPrefixBeforeWritingUnfrozen()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);
            File.Delete(journal);
            JournalContext context = new(operationId, Hash("plan"),
                [new JournalSource(firstReviewed.Owner.LogicalId, firstReviewed.Owner.SourceIdentitySha256), new JournalSource(secondReviewed.Owner.LogicalId, secondReviewed.Owner.SourceIdentitySha256)]);
            await using (CutoverJournal reconstructed = await CutoverJournal.CreateNewAsync(journal, context, CancellationToken.None))
                await reconstructed.AppendAsync("Frozen", firstReviewed.Owner.LogicalId, firstReviewed.Owner.SourceIdentitySha256, CancellationToken.None);

            await new CutoverCoordinator(target).RollbackFreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);

            CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(journal, context, CancellationToken.None);
            Assert.Equal(["Frozen", "Frozen", "Unfrozen", "Unfrozen"], inspection.Records.Select(static record => record.Kind));
            Assert.Equal("RolledBack", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task AmbiguousUnrecordedSourceLeavesPartialJournalTailUntouched()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None);
            await secondReviewed.Fence.UnfreezeAsync(secondReviewed.FenceContext, CancellationToken.None);
            LegacySourceFenceOwner foreignOwner = secondReviewed.Owner with { OperationId = Guid.NewGuid() };
            var foreign = new LegacySourceFenceContext(foreignOwner, secondReviewed.FenceContext.Reviewer);
            await secondReviewed.Fence.FreezeAsync(foreign, CancellationToken.None);

            File.Delete(journal);
            JournalContext context = new(operationId, Hash("plan"),
                [new JournalSource(firstReviewed.Owner.LogicalId, firstReviewed.Owner.SourceIdentitySha256), new JournalSource(secondReviewed.Owner.LogicalId, secondReviewed.Owner.SourceIdentitySha256)]);
            await using (CutoverJournal reconstructed = await CutoverJournal.CreateNewAsync(journal, context, CancellationToken.None))
                await reconstructed.AppendAsync("Frozen", firstReviewed.Owner.LogicalId, firstReviewed.Owner.SourceIdentitySha256, CancellationToken.None);
            await File.AppendAllBytesAsync(journal, [0x00]);
            byte[] before = await File.ReadAllBytesAsync(journal);

            await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).RollbackFreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            Assert.Equal(before, await File.ReadAllBytesAsync(journal));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task AddedTargetMarkerStopsBeforeTheNextSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var hooks = new CutoverCoordinatorHooks(async (index, _, _) =>
            {
                if (index == 1)
                    await ExecuteAsync(target, "INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES('late-marker',1); INSERT INTO trade_proof.legacy_player_import(user_id,source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision) VALUES('late-marker',@identity,1,@payload,1);", ("identity", Hash("source")), ("payload", Hash("payload")));
            });
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, hooks).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverPhaseChanged", exception.Code);
            Assert.Equal(1L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.Equal(0L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task UnrelatedAdvisoryLockDoesNotInvalidateTheExactTargetLock()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        await using var unrelated = new NpgsqlConnection(target);
        await unrelated.OpenAsync();
        await using (var lockOther = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock(pg_catalog.hashtextextended('unrelated-cutover-key',0));", unrelated))
            await lockOther.ExecuteNonQueryAsync();
        try
        {
            await new CutoverCoordinator(target).FreezeAsync(claim, [secondReviewed, firstReviewed], journal, CancellationToken.None);

            Assert.Equal("Frozen", await ScalarAsync<string>(target, "SELECT phase FROM trade_proof.progress_cutover_operation WHERE id=1;"));
            JournalContext context = new(operationId, Hash("plan"),
                [new JournalSource(firstReviewed.Owner.LogicalId, firstReviewed.Owner.SourceIdentitySha256), new JournalSource(secondReviewed.Owner.LogicalId, secondReviewed.Owner.SourceIdentitySha256)]);
            Assert.Equal(["source-a", "source-b"], (await CutoverJournal.InspectAsync(journal, context, CancellationToken.None)).Records.Select(static record => record.LogicalId));
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(pg_catalog.hashtextextended('unrelated-cutover-key',0));", unrelated);
            await release.ExecuteNonQueryAsync();
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task MismatchedJournalContextCannotFreezeAnySource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource source = await SqliteSource.CreateAsync("source-a", "legacy-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource reviewed = await source.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            JournalContext wrong = new(operationId, Hash("other-plan"), [new JournalSource(reviewed.Owner.LogicalId, reviewed.Owner.SourceIdentitySha256)]);
            await using (CutoverJournal ignored = await CutoverJournal.CreateNewAsync(journal, wrong, CancellationToken.None)) { }
            byte[] before = await File.ReadAllBytesAsync(journal);

            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target).FreezeAsync(claim, [reviewed], journal, CancellationToken.None));

            Assert.Equal("JournalCorrupt", exception.Code);
            Assert.Equal(0L, await source.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.Equal(before, await File.ReadAllBytesAsync(journal));
        }
        finally { File.Delete(journal); }
    }

    [Fact]
    public async Task ChangedTargetTupleStopsBeforeTheNextSource()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeCanonicalTargetAsync(target);
        await using SqliteSource first = await SqliteSource.CreateAsync("source-a", "first-user");
        await using SqliteSource second = await SqliteSource.CreateAsync("source-b", "second-user");
        Guid operationId = Guid.NewGuid();
        CutoverCoordinatorSource firstReviewed = await first.ReviewAsync(operationId, Hash("plan"));
        CutoverCoordinatorSource secondReviewed = await second.ReviewAsync(operationId, Hash("plan"));
        CutoverOperationClaim claim = new(operationId, await TargetIdentityAsync(target), Hash("batch"), Hash("plan"));
        string journal = TemporaryJournalPath();
        try
        {
            var hooks = new CutoverCoordinatorHooks(async (index, _, _) =>
            {
                if (index == 1)
                    await ExecuteAsync(target, "UPDATE trade_proof.progress_cutover_operation SET batch_manifest_sha256=@hash WHERE id=1;", ("hash", Hash("different-batch")));
            });
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => new CutoverCoordinator(target, hooks).FreezeAsync(claim, [firstReviewed, secondReviewed], journal, CancellationToken.None));

            Assert.Equal("CutoverPhaseChanged", exception.Code);
            Assert.Equal(1L, await first.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
            Assert.Equal(0L, await second.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name='legacy_progress_cutover';"));
        }
        finally { File.Delete(journal); }
    }

    private static async Task InitializeCanonicalTargetAsync(string connectionString)
    {
        await ExecuteAsync(connectionString, ProgressCanonicalSchema.Sql);
        await ExecuteAsync(connectionString, "INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,1,@fingerprint,16);", ("fingerprint", ProgressCanonicalSchema.ExpectedFingerprint));
    }

    private static JournalContext JournalContextFor(Guid operationId, params CutoverCoordinatorSource[] sources) =>
        new(operationId, Hash("plan"), sources.Select(static source => new JournalSource(source.Owner.LogicalId, source.Owner.SourceIdentitySha256)).ToArray());

    private static async Task<string> TargetIdentityAsync(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_user;", connection);
        string user = (string)(await command.ExecuteScalarAsync())!;
        return SourceIdentity.ForPostgresResolved(SourceIdentity.ForPostgresConfig(builder), user, "trade_proof");
    }

    private static async Task<T> ScalarAsync<T>(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static string Hash(string value) => SourceIdentity.Hash(value);
    private static string TemporaryJournalPath() => Path.Combine(Path.GetTempPath(), "cutover-coordinator-" + Guid.NewGuid().ToString("N"));

    private sealed class SqliteSource : IAsyncDisposable
    {
        private readonly string _path;
        private readonly string _logicalId;
        private SqliteSource(string path, string logicalId) => (_path, _logicalId) = (path, logicalId);

        internal static async Task<SqliteSource> CreateAsync(string logicalId, string userId)
        {
            string path = Path.Combine(Path.GetTempPath(), "cutover-coordinator-source-" + Guid.NewGuid().ToString("N") + ".db");
            var source = new SqliteSource(path, logicalId);
            await source.ExecuteAsync("CREATE TABLE player_progress(user_id TEXT PRIMARY KEY,revision INTEGER NOT NULL,payload TEXT NOT NULL,updated_at_utc TEXT NOT NULL);");
            await source.ExecuteAsync("INSERT INTO player_progress VALUES(@user,1,@payload,'now');", ("@user", userId), ("@payload", TestData.ValidJson));
            return source;
        }

        internal async Task<CutoverCoordinatorSource> ReviewAsync(Guid operationId, string planHash)
        {
            var reviewer = new SqliteReviewer(_path);
            LegacySourceFenceReview review = await reviewer.RebuildAfterFenceAsync(CancellationToken.None);
            LegacySourceFenceOwner owner = new(operationId, planHash, _logicalId, review.SourceIdentitySha256, review.SourceManifestSha256, review.SourcePlanSha256);
            return new CutoverCoordinatorSource(LegacySourceFence.ForSqlite(_path), new LegacySourceFenceContext(owner, reviewer));
        }

        internal async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
            await connection.OpenAsync();
            await using var command = new SqliteCommand(sql, connection);
            foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }

        internal async Task<T> ScalarAsync<T>(string sql)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
            await connection.OpenAsync();
            await using var command = new SqliteCommand(sql, connection);
            return (T)(await command.ExecuteScalarAsync())!;
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            File.Delete(_path);
            return ValueTask.CompletedTask;
        }
    }
}
