using Microsoft.Data.Sqlite;
using Npgsql;
using Seamless.LegacyProgress;

namespace LegacyProgressMigration.Tests;

[Collection(LegacyPostgresCollection.Name)]
public sealed class CanonicalProgressImporterTests(LegacyPostgresFixture fixture)
{
    [Fact]
    public async Task Import_CommitsCanonicalStateThenReplaysAsNoOp()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user", 7)], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);

        await using var importer = new CanonicalProgressImporter(target);
        CanonicalImportResult applied = await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        CanonicalImportResult replay = await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal(new CanonicalImportResult("Applied", 1, 0), applied);
        Assert.Equal(new CanonicalImportResult("AlreadyApplied", 0, 1), replay);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal("Ready", await ScalarAsync<string>(connection, "SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
        Assert.Equal(7L, await ScalarAsync<long>(connection, "SELECT progress_revision FROM trade_proof.player_root WHERE user_id='legacy-user';"));
        Assert.Equal(100L, await ScalarAsync<long>(connection, "SELECT balance FROM trade_proof.wallet WHERE user_id='legacy-user';"));
        Assert.Equal(2L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM (SELECT stack_id FROM trade_proof.inventory_stack UNION ALL SELECT stack_id FROM trade_proof.player_equipment) AS assets;"));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.legacy_player_import;"));
    }

    [Fact]
    public async Task VerifyApplied_ReadOnlyProofAcceptsExactCompletedSnapshotWithoutUpdatingTarget()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        DateTime stateBefore = await ScalarAsync<DateTime>(connection, "SELECT updated_at FROM trade_proof.progress_cutover_state WHERE id=1;");
        DateTime operationBefore = await ScalarAsync<DateTime>(connection, "SELECT updated_at FROM trade_proof.progress_cutover_operation WHERE id=1;");
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);

        CanonicalImportResult result = await importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);

        Assert.Equal(new CanonicalImportResult("AlreadyApplied", 0, 1), result);
        Assert.Equal(stateBefore, await ScalarAsync<DateTime>(connection, "SELECT updated_at FROM trade_proof.progress_cutover_state WHERE id=1;"));
        Assert.Equal(operationBefore, await ScalarAsync<DateTime>(connection, "SELECT updated_at FROM trade_proof.progress_cutover_operation WHERE id=1;"));
    }

    [Fact]
    public async Task VerifyApplied_RejectsFrozenOperationWithoutChangingTarget()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await InsertClaimAsync(target, claim, "Frozen");
        await using var importer = new CanonicalProgressImporter(target);

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("CutoverOperationConflict", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task VerifyApplied_RejectsChangedMarkerWithoutChangingTheCompletedTarget()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await ExecuteAsync(target, "UPDATE trade_proof.legacy_player_import SET source_revision=2,imported_progress_revision=2 WHERE user_id='legacy-user';");

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("ImportVerificationFailed", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal(2L, await ScalarAsync<long>(connection, "SELECT source_revision FROM trade_proof.legacy_player_import WHERE user_id='legacy-user';"));
        Assert.Equal("Ready", await ScalarAsync<string>(connection, "SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
    }

    [Fact]
    public async Task VerifyApplied_RejectsChangedRootAndRuntimeRowsWithoutMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await ExecuteAsync(target, "UPDATE trade_proof.player_root SET session_epoch=1,last_issued_command_epoch=1 WHERE user_id='legacy-user';");
        await ExecuteAsync(target, "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES('legacy-user','runtime-session',1);");

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("ImportVerificationFailed", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT session_epoch FROM trade_proof.player_root WHERE user_id='legacy-user';"));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.session_registration WHERE user_id='legacy-user';"));
    }

    [Fact]
    public async Task VerifyApplied_RejectsLostSourceFenceWithoutChangingTheCompletedTarget()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await reviewed.Fence.UnfreezeAsync(reviewed.FenceContext, CancellationToken.None);

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("LegacyWriteFenceMissing", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal("Ready", await ScalarAsync<string>(connection, "SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
    }

    [Fact]
    public async Task VerifyApplied_RejectsWrongTargetIdentityBeforeReadingSources()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        CutoverOperationClaim claim = (await CreateClaimAsync(target, [reviewed], validation)) with { TargetIdentitySha256 = Hash("wrong-target") };
        reviewed = reviewed with { Reader = new ThrowingReader(reviewed.Reader) };

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("TargetIdentityConflict", exception.Code);
    }

    [Fact]
    public async Task VerifyApplied_RejectsSchemaMismatchBeforeReadingSources()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await ExecuteAsync(target, "UPDATE trade_proof.progress_schema_state SET schema_fingerprint=repeat('0',64) WHERE id=1;");
        reviewed = reviewed with { Reader = new ThrowingReader(reviewed.Reader) };

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("TargetSchemaMismatch", exception.Code);
    }

    [Fact]
    public async Task VerifyApplied_ReportsBusyWithoutReadingSourcesOrMutatingTarget()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await using var lockConnection = new NpgsqlConnection(target);
        await lockConnection.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended('legacy-progress-import-cutover', 0));", lockConnection)) await command.ExecuteNonQueryAsync();
        try
        {
            reviewed = reviewed with { Reader = new ThrowingReader(reviewed.Reader) };
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => importer.VerifyAppliedAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));
            Assert.Equal("CutoverBusy", exception.Code);
        }
        finally
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended('legacy-progress-import-cutover', 0));", lockConnection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Import_RejectsReviewedHashMismatchBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        reviewed = reviewed with { ExpectedPlanSha256 = new string('0', 64) };

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("FenceOwnerConflict", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RejectsReadyMarkerReplayWhenCanonicalStateChanged()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        await ExecuteAsync(target, "UPDATE trade_proof.wallet SET balance=99 WHERE user_id='legacy-user';");

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("ImportVerificationFailed", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal(99L, await ScalarAsync<long>(connection, "SELECT balance FROM trade_proof.wallet WHERE user_id='legacy-user';"));
    }

    [Fact]
    public async Task Import_RejectsReadyReplayWhenRootAndRuntimeStateExist()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        await ExecuteAsync(target, "UPDATE trade_proof.player_root SET session_epoch=1,last_issued_command_epoch=1 WHERE user_id='legacy-user';");
        await ExecuteAsync(target, "INSERT INTO trade_proof.session_registration(user_id,session_id,session_epoch) VALUES('legacy-user','runtime-session',1);");
        await ExecuteAsync(target, "INSERT INTO trade_proof.player_gather_cooldown(user_id,gather_node_id,next_available_at) VALUES('legacy-user','slime_field',clock_timestamp());");

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("ImportVerificationFailed", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT session_epoch FROM trade_proof.player_root WHERE user_id='legacy-user';"));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.session_registration WHERE user_id='legacy-user';"));
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.player_gather_cooldown WHERE user_id='legacy-user';"));
    }

    [Fact]
    public async Task Import_RejectsReadyReplayWhenUserParticipatesInCanonicalTrade()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target);
        await ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        await ExecuteAsync(target, "INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES('other-user',0);");
        await ExecuteAsync(target, "INSERT INTO trade_proof.trade(trade_id,user_a,user_b,state,offer_version,trade_revision,offer_hash,gold_a,gold_b,expires_at) VALUES(@id,'legacy-user','other-user','Open',0,0,'hash',0,0,clock_timestamp()+interval '1 minute');", ("id", Guid.NewGuid()));

        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("ImportVerificationFailed", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.trade WHERE user_a='legacy-user' OR user_b='legacy-user';"));
    }

    [Fact]
    public async Task Import_RejectsUnfrozenSourceBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], false);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("LegacyWriteFenceMissing", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_EnforcesRecordAndPayloadLimitsAcrossAllSources()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture first = await SourceFixture.CreateAsync([TestData.Record("first")], true);
        await using SourceFixture second = await SourceFixture.CreateAsync([TestData.Record("second")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewedFirst = await first.ReviewAsync(validation);
        CanonicalImportSource reviewedSecond = await second.ReviewAsync(validation, reviewedFirst.FenceContext.Owner.OperationId, reviewedFirst.FenceContext.Owner.CutoverPlanSha256);
        await using var importer = new CanonicalProgressImporter(target);

        LegacyMigrationException records = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewedFirst, reviewedSecond], validation, new LegacyReadLimits(1), CancellationToken.None));
        int payloadBytes = System.Text.Encoding.UTF8.GetByteCount(TestData.ValidJson);
        LegacyMigrationException payload = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewedFirst, reviewedSecond], validation, new LegacyReadLimits(10, 1_048_576, payloadBytes), CancellationToken.None));

        Assert.Equal("LegacyBatchRecordLimitExceeded", records.Code);
        Assert.Equal("LegacyBatchPayloadLimitExceeded", payload.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RollsBackEveryUserAndCutoverStateWhenPersistenceFails()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync(
            [TestData.Record("first"), TestData.Record("second")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(
            target,
            static (_, _) => throw new InvalidOperationException("injected failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RollsBackWhenAReviewedSourceFenceIsLostBeforeReady()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        await using var importer = new CanonicalProgressImporter(target, async (_, ct) => await reviewed.Fence.UnfreezeAsync(reviewed.FenceContext, ct));
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("LegacyWriteFenceMissing", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RejectsForeignFenceOwnerBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        LegacySourceFenceOwner foreignOwner = reviewed.FenceContext.Owner with { OperationId = Guid.NewGuid() };
        reviewed = reviewed with { FenceContext = new LegacySourceFenceContext(foreignOwner, reviewed.FenceContext.Reviewer) };

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("LegacyWriteFenceMismatch", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RejectsMissingFenceBindingBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = (await source.ReviewAsync(validation)) with { Fence = null! };

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("InvalidFenceContext", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RejectsFenceForAnotherPhysicalSourceBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        await using SourceFixture other = await SourceFixture.CreateAsync([TestData.Record("other-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        CanonicalImportSource otherReviewed = await other.ReviewAsync(validation);
        reviewed = reviewed with { Fence = otherReviewed.Fence };

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("SourceIdentityConflict", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RejectsWrongTargetIdentityBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        CanonicalImportPlan plan = await CanonicalImportPlanner.BuildAsync([reviewed], validation, new LegacyReadLimits(), CancellationToken.None);
        LegacySourceFenceOwner owner = reviewed.FenceContext.Owner;
        var wrong = new CutoverOperationClaim(owner.OperationId, Hash("wrong-target"), plan.BatchManifestSha256, owner.CutoverPlanSha256);

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.ImportAsync(wrong, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("TargetIdentityConflict", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RejectsMissingCanonicalSchemaBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.ImportAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("TargetSchemaMismatch", exception.Code);
    }

    [Fact]
    public async Task Import_RejectsNonFrozenOperationPhaseBeforeTargetMutation()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await InsertClaimAsync(target, claim, "Freezing");
        reviewed = reviewed with { Reader = new ThrowingReader(reviewed.Reader) };

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => importer.ImportAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("CutoverOperationConflict", exception.Code);
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_ReportsBusyWithoutChangingTargetState()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);
        CutoverOperationClaim claim = await CreateClaimAsync(target, [reviewed], validation);
        await using var lockConnection = new NpgsqlConnection(target);
        await lockConnection.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended('legacy-progress-import-cutover', 0));", lockConnection))
            await command.ExecuteNonQueryAsync();
        try
        {
            await using var importer = new CanonicalProgressImporter(target);
            LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
                () => importer.ImportAsync(claim, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));
            Assert.Equal("CutoverBusy", exception.Code);
        }
        finally
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended('legacy-progress-import-cutover', 0));", lockConnection);
            await command.ExecuteNonQueryAsync();
        }
        await AssertLegacyStateEmptyAsync(target);
    }

    [Fact]
    public async Task Import_RejectsCanonicalUserConflictAndPreservesExistingState()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await ExecuteAsync(target, "INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES('legacy-user',99);");
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("CanonicalUserConflict", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal(99L, await ScalarAsync<long>(connection, "SELECT progress_revision FROM trade_proof.player_root WHERE user_id='legacy-user';"));
        Assert.Equal("Legacy", await ScalarAsync<string>(connection, "SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
        Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.legacy_player_import;"));
    }

    [Fact]
    public async Task Import_RejectsDifferentExistingMarkerAndRollsBack()
    {
        string target = await fixture.CreateDatabaseAsync();
        await InitializeTargetAsync(target);
        await ExecuteAsync(target, """
            INSERT INTO trade_proof.player_root(user_id,progress_revision) VALUES('legacy-user',3);
            INSERT INTO trade_proof.legacy_player_import(user_id,source_identity_sha256,source_revision,source_payload_sha256,imported_progress_revision)
            VALUES('legacy-user',repeat('a',64),3,repeat('b',64),3);
            """);
        await using SourceFixture source = await SourceFixture.CreateAsync([TestData.Record("legacy-user")], true);
        LegacyValidationContext validation = TestData.CreateValidationContext();
        CanonicalImportSource reviewed = await source.ReviewAsync(validation);

        await using var importer = new CanonicalProgressImporter(target);
        LegacyMigrationException exception = await Assert.ThrowsAsync<LegacyMigrationException>(
            () => ImportClaimedAsync(importer, target, [reviewed], validation, new LegacyReadLimits(), CancellationToken.None));

        Assert.Equal("ImportMarkerConflict", exception.Code);
        await using var connection = new NpgsqlConnection(target);
        await connection.OpenAsync();
        Assert.Equal("Legacy", await ScalarAsync<string>(connection, "SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
    }

    private static async Task<CanonicalImportResult> ImportClaimedAsync(CanonicalProgressImporter importer, string target, IReadOnlyList<CanonicalImportSource> sources, LegacyValidationContext validation, LegacyReadLimits limits, CancellationToken cancellationToken)
    {
        CanonicalImportPlan plan = await CanonicalImportPlanner.BuildAsync(sources, validation, limits, cancellationToken);
        var builder = new NpgsqlConnectionStringBuilder(target) { Pooling = false };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        string user;
        await using (var userCommand = new NpgsqlCommand("SELECT current_user;", connection)) user = (string)(await userCommand.ExecuteScalarAsync(cancellationToken))!;
        string targetIdentity = SourceIdentity.ForPostgresResolved(SourceIdentity.ForPostgresConfig(builder), user, "trade_proof");
        await using var existing = new NpgsqlCommand("SELECT operation_id,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256 FROM trade_proof.progress_cutover_operation WHERE id=1;", connection);
        await using NpgsqlDataReader reader = await existing.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            Guid operation = reader.GetGuid(0); string existingTarget = reader.GetString(1); string batch = reader.GetString(2); string planHash = reader.GetString(3);
            await reader.DisposeAsync();
            if (!string.Equals(batch, plan.BatchManifestSha256, StringComparison.Ordinal)) throw new LegacyMigrationException("CutoverOperationConflict", "Test claim batch changed.");
            return await importer.ImportAsync(new CutoverOperationClaim(operation, existingTarget, batch, planHash), sources, validation, limits, cancellationToken);
        }
        await reader.DisposeAsync();
        LegacySourceFenceOwner owner = sources[0].FenceContext.Owner;
        var claim = new CutoverOperationClaim(owner.OperationId, targetIdentity, plan.BatchManifestSha256, owner.CutoverPlanSha256);
        await using (var insert = new NpgsqlCommand("INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@id,'Frozen',@target,@batch,@plan);", connection))
        { insert.Parameters.AddWithValue("id", claim.OperationId); insert.Parameters.AddWithValue("target", claim.TargetIdentitySha256); insert.Parameters.AddWithValue("batch", claim.BatchManifestSha256); insert.Parameters.AddWithValue("plan", claim.CutoverPlanSha256); await insert.ExecuteNonQueryAsync(cancellationToken); }
        return await importer.ImportAsync(claim, sources, validation, limits, cancellationToken);
    }

    private static async Task<CutoverOperationClaim> CreateClaimAsync(string target, IReadOnlyList<CanonicalImportSource> sources, LegacyValidationContext validation)
    {
        CanonicalImportPlan plan = await CanonicalImportPlanner.BuildAsync(sources, validation, new LegacyReadLimits(), CancellationToken.None);
        var builder = new NpgsqlConnectionStringBuilder(target) { Pooling = false };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_user;", connection);
        string user = (string)(await command.ExecuteScalarAsync())!;
        LegacySourceFenceOwner owner = sources[0].FenceContext.Owner;
        return new CutoverOperationClaim(owner.OperationId, SourceIdentity.ForPostgresResolved(SourceIdentity.ForPostgresConfig(builder), user, "trade_proof"), plan.BatchManifestSha256, owner.CutoverPlanSha256);
    }

    private static async Task InsertClaimAsync(string target, CutoverOperationClaim claim, string phase)
        => await ExecuteAsync(target, "INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@id,@phase,@target,@batch,@plan);",
            ("id", claim.OperationId), ("phase", phase), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));

    private static string Hash(string value) => SourceIdentity.Hash(value);

    private static async Task AssertLegacyStateEmptyAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        Assert.Equal("Legacy", await ScalarAsync<string>(connection, "SELECT state FROM trade_proof.progress_cutover_state WHERE id=1;"));
        Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.player_root;"));
        Assert.Equal(0L, await ScalarAsync<long>(connection, "SELECT COUNT(*) FROM trade_proof.legacy_player_import;"));
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql, params (string Name, object Value)[] values)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach ((string name, object value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InitializeTargetAsync(string connectionString)
    {
        await ExecuteAsync(connectionString, Seamless.Progress.ProgressCanonicalSchema.Sql);
        await ExecuteAsync(connectionString, "INSERT INTO trade_proof.progress_schema_state(id,schema_version,schema_fingerprint,postgres_major) VALUES(1,1,@fingerprint,16);", ("fingerprint", Seamless.Progress.ProgressCanonicalSchema.ExpectedFingerprint));
        await ExecuteAsync(connectionString, CutoverSchema.Sql);
    }

    private sealed class SourceFixture : IAsyncDisposable
    {
        private readonly string _path;
        private readonly bool _freezeWhenReviewed;

        private SourceFixture(string path, SqliteLegacyProgressReader reader, bool freezeWhenReviewed)
        {
            _path = path;
            Reader = reader;
            _freezeWhenReviewed = freezeWhenReviewed;
        }

        internal SqliteLegacyProgressReader Reader { get; }

        internal static async Task<SourceFixture> CreateAsync(IReadOnlyList<LegacyStoredRecord> records, bool freeze)
        {
            string path = Path.Combine(Path.GetTempPath(), "legacy-import-" + Guid.NewGuid().ToString("N") + ".db");
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            await using (connection)
            {
                await connection.OpenAsync();
                await using var transaction = connection.BeginTransaction();
                await using (var create = connection.CreateCommand())
                {
                    create.Transaction = transaction;
                    create.CommandText = "CREATE TABLE player_progress(user_id TEXT PRIMARY KEY,revision INTEGER NOT NULL,payload TEXT NOT NULL,updated_at_utc TEXT NOT NULL);";
                    await create.ExecuteNonQueryAsync();
                }
                foreach (LegacyStoredRecord record in records)
                {
                    await using var insert = connection.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText = "INSERT INTO player_progress VALUES($u,$r,$p,'now');";
                    insert.Parameters.AddWithValue("$u", record.UserId);
                    insert.Parameters.AddWithValue("$r", record.Revision);
                    insert.Parameters.AddWithValue("$p", record.Payload);
                    await insert.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync();
            }
            return new SourceFixture(path, new SqliteLegacyProgressReader(path), freeze);
        }

        internal async Task<CanonicalImportSource> ReviewAsync(LegacyValidationContext validation, Guid? operationId = null, string? cutoverPlanSha256 = null)
        {
            IReadOnlyList<LegacyStoredRecord> records = await Reader.ReadAllAsync(new LegacyReadLimits(), CancellationToken.None);
            LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", Reader.SourceKind, Reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
            string logicalId = "test-source-" + Path.GetFileNameWithoutExtension(_path);
            var owner = new LegacySourceFenceOwner(operationId ?? Guid.NewGuid(), cutoverPlanSha256 ?? Hash("test-cutover-plan"), logicalId,
                Reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!);
            var context = new LegacySourceFenceContext(owner, new SourceReviewer(_path, validation));
            LegacySourceFence fence = LegacySourceFence.ForSqlite(_path);
            if (_freezeWhenReviewed)
                await fence.FreezeAsync(context, CancellationToken.None);
            return new CanonicalImportSource(Reader, Reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!, logicalId, fence, context);
        }

        private sealed class SourceReviewer(string path, LegacyValidationContext validation) : ILegacySourceFenceReviewer
        {
            public async Task<LegacySourceFenceReview> RebuildAfterFenceAsync(CancellationToken cancellationToken)
            {
                await using var reader = new SqliteLegacyProgressReader(path);
                IReadOnlyList<LegacyStoredRecord> records = await reader.ReadAllAsync(new LegacyReadLimits(), cancellationToken);
                LegacyInspectionReport report = LegacyManifestBuilder.Build("dry-run", reader.SourceKind, reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
                return new LegacySourceFenceReview(reader.SourceIdentitySha256, report.SourceManifestSha256, report.PlanSha256!);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Reader.DisposeAsync();
            SqliteConnection.ClearAllPools();
            File.Delete(_path);
        }
    }

    private sealed class ThrowingReader(ILegacyProgressReader inner) : ILegacyProgressReader
    {
        public string SourceKind => inner.SourceKind;
        public string SourceIdentitySha256 => inner.SourceIdentitySha256;
        public Task<IReadOnlyList<LegacyStoredRecord>> ReadAllAsync(LegacyReadLimits limits, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The source plan must not be rebuilt for an invalid operation phase.");
        public Task<bool> IsWriteFenceActiveAsync(CancellationToken cancellationToken) => inner.IsWriteFenceActiveAsync(cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

}
