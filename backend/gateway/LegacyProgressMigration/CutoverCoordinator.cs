using System.Data;
using Npgsql;
using Seamless.Progress;

namespace Seamless.LegacyProgress;

/// <summary>Reviewed, immutable identity of one canonical cutover operation.</summary>
internal sealed record CutoverOperationClaim(
    Guid OperationId,
    string TargetIdentitySha256,
    string BatchManifestSha256,
    string CutoverPlanSha256)
{
    internal void Validate()
    {
        if (OperationId == Guid.Empty || !IsHash(TargetIdentitySha256) || !IsHash(BatchManifestSha256) || !IsHash(CutoverPlanSha256))
            throw new LegacyMigrationException("InvalidCutoverClaim", "The cutover operation claim is incomplete.");
    }

    private static bool IsHash(string value) => value.Length == 64 && value.All(static character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

/// <summary>A physical source and its reviewed fence ownership tuple.</summary>
internal sealed record CutoverCoordinatorSource(LegacySourceFence Fence, LegacySourceFenceContext FenceContext)
{
    internal LegacySourceFenceOwner Owner => FenceContext.Owner;
}

internal sealed record CutoverCoordinatorStatus(string TargetState, string? OperationPhase, IReadOnlyList<LegacySourceFenceStatus> Sources);

/// <summary>Internal deterministic hooks for connection-loss acceptance tests.</summary>
internal sealed record CutoverCoordinatorHooks(Func<int, NpgsqlConnection, CancellationToken, Task>? BeforeSource = null);

/// <summary>
/// Coordinates only the freeze and rollback-freeze phases.  It never creates
/// or repairs target schema, imports data, or interprets an artifact file.
/// </summary>
internal sealed class CutoverCoordinator
{
    private readonly string _targetConnectionString;
    private readonly string _targetConfiguredIdentity;
    private readonly CutoverCoordinatorHooks _hooks;

    internal CutoverCoordinator(string targetConnectionString, CutoverCoordinatorHooks? hooks = null)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(targetConnectionString) { Pooling = false };
            _targetConnectionString = builder.ConnectionString;
            _targetConfiguredIdentity = SourceIdentity.ForPostgresConfig(builder);
            _hooks = hooks ?? new CutoverCoordinatorHooks();
        }
        catch (ArgumentException exception)
        {
            throw new LegacyMigrationException("InvalidTargetConnection", "The canonical target connection is invalid.", exception);
        }
    }

    internal async Task FreezeAsync(
        CutoverOperationClaim claim,
        IReadOnlyList<CutoverCoordinatorSource> sourceInput,
        string journalPath,
        CancellationToken cancellationToken)
    {
        claim.Validate();
        SourceSet sources = SnapshotSources(claim, sourceInput);
        await using TargetSession session = await TargetSession.OpenAsync(_targetConnectionString, _targetConfiguredIdentity, claim, cancellationToken);
        bool claimed = false;
        try
        {
            await session.AcquireExclusiveAsync(cancellationToken);
            await session.VerifyIdentityAndSchemaAsync(cancellationToken);
            TargetSnapshot before = await session.ReadSnapshotAsync(cancellationToken);
            EnsureFreezePreflight(before, claim);

            if (before.Operation?.Phase == "Frozen")
            {
                CutoverJournalInspection completed = await CutoverJournal.InspectAsync(journalPath, sources.Context, cancellationToken);
                if (completed.HasPartialTail || completed.Records.Count != sources.Items.Count || completed.Records.Any(static record => record.Kind != "Frozen"))
                    throw Recovery("A Frozen operation does not have a complete frozen journal prefix.");
                await ValidateJournalAgainstSourcesAsync(completed, sources.Items, allowUnfrozenReconciliation: false, cancellationToken);
                return;
            }

            // A RolledBack operation can be reclaimed only after every source
            // is proven writable.  This happens before the target row changes.
            if (before.Operation is null || before.Operation.Phase == "RolledBack")
                foreach (CutoverCoordinatorSource source in sources.Items)
                    await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, cancellationToken);

            await session.BeginFreezingAsync(claim, before, cancellationToken);
            claimed = true;

            CutoverJournal journal = await OpenJournalForFreezeAsync(journalPath, sources.Context, sources.Items, cancellationToken);
            await using (journal)
            {
                for (int index = 0; index < sources.Items.Count; index++)
                {
                    CutoverCoordinatorSource source = sources.Items[index];
                    if (_hooks.BeforeSource is not null) await _hooks.BeforeSource(index, session.Connection, cancellationToken);
                    await session.EnsureActiveAsync(claim, "Freezing", cancellationToken);
                    string? prior = (await CutoverJournal.InspectAsync(journalPath, sources.Context, cancellationToken)).LastKind(source.Owner.LogicalId, source.Owner.SourceIdentitySha256);
                    if (prior == "Frozen")
                    {
                        LegacySourceFenceStatus status = await source.Fence.GetStatusAsync(source.FenceContext, cancellationToken);
                        if (!status.IsOwnedFrozen) throw Recovery("A journaled source is no longer frozen by this operation.");
                        continue;
                    }
                    if (prior is not null) throw Recovery("A freeze journal contains an invalid source stage.");
                    await source.Fence.FreezeAsync(source.FenceContext, cancellationToken);
                    await journal.AppendAsync("Frozen", source.Owner.LogicalId, source.Owner.SourceIdentitySha256, cancellationToken);
                }
            }

            await session.EnsureActiveAsync(claim, "Freezing", cancellationToken);
            await session.SetPhaseAsync(claim, "Freezing", "Frozen", cancellationToken);
        }
        catch
        {
            if (claimed)
                await session.TryMarkRecoveryRequiredAsync(claim, cancellationToken);
            throw;
        }
    }

    internal async Task RollbackFreezeAsync(
        CutoverOperationClaim claim,
        IReadOnlyList<CutoverCoordinatorSource> sourceInput,
        string journalPath,
        CancellationToken cancellationToken)
    {
        claim.Validate();
        SourceSet sources = SnapshotSources(claim, sourceInput);
        await using TargetSession session = await TargetSession.OpenAsync(_targetConnectionString, _targetConfiguredIdentity, claim, cancellationToken);
        bool rollingBack = false;
        try
        {
            await session.AcquireExclusiveAsync(cancellationToken);
            await session.VerifyIdentityAndSchemaAsync(cancellationToken);
            TargetSnapshot before = await session.ReadSnapshotAsync(cancellationToken);
            EnsureRollbackPreflight(before, claim);
            await session.BeginRollingBackAsync(claim, cancellationToken);
            rollingBack = true;

            // Inspect is read-only.  It is intentionally completed before an
            // incomplete tail may be truncated by OpenForResumeAsync.
            CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(journalPath, sources.Context, cancellationToken);
            await ValidateJournalAgainstSourcesAsync(inspection, sources.Items, allowUnfrozenReconciliation: true, cancellationToken);
            await using CutoverJournal journal = await CutoverJournal.OpenForResumeAsync(journalPath, sources.Context, cancellationToken);
            await ReconstructUnjournaledFrozenPrefixAsync(journal, journalPath, sources.Items, cancellationToken);

            for (int index = 0; index < sources.Items.Count; index++)
            {
                CutoverCoordinatorSource source = sources.Items[index];
                if (_hooks.BeforeSource is not null) await _hooks.BeforeSource(index, session.Connection, cancellationToken);
                await session.EnsureActiveAsync(claim, "RollingBack", cancellationToken);
                string? prior = (await CutoverJournal.InspectAsync(journalPath, sources.Context, cancellationToken)).LastKind(source.Owner.LogicalId, source.Owner.SourceIdentitySha256);
                if (prior == "Unfrozen")
                {
                    await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, cancellationToken);
                    continue;
                }
                if (prior == "Frozen")
                {
                    await source.Fence.UnfreezeAsync(source.FenceContext, cancellationToken);
                    await journal.AppendAsync("Unfrozen", source.Owner.LogicalId, source.Owner.SourceIdentitySha256, cancellationToken);
                    continue;
                }

                LegacySourceFenceStatus status = await source.Fence.GetStatusAsync(source.FenceContext, cancellationToken);
                if (status.IsOwnedFrozen)
                {
                    // The fence transaction may have committed immediately
                    // before a process crash.  Reconstruct only the next
                    // permitted Frozen record, then remove that exact fence.
                    await journal.AppendAsync("Frozen", source.Owner.LogicalId, source.Owner.SourceIdentitySha256, cancellationToken);
                    await source.Fence.UnfreezeAsync(source.FenceContext, cancellationToken);
                    await journal.AppendAsync("Unfrozen", source.Owner.LogicalId, source.Owner.SourceIdentitySha256, cancellationToken);
                    continue;
                }
                if (status.State != "Legacy" || status.Owner is not null) throw Recovery("An unjournaled source is ambiguous.");
                await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, cancellationToken);
            }

            foreach (CutoverCoordinatorSource source in sources.Items)
                await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, cancellationToken);
            await session.EnsureActiveAsync(claim, "RollingBack", cancellationToken);
            await session.SetPhaseAsync(claim, "RollingBack", "RolledBack", cancellationToken);
        }
        catch
        {
            if (rollingBack)
                await session.TryMarkRecoveryRequiredAsync(claim, cancellationToken);
            throw;
        }
    }

    internal async Task<CutoverCoordinatorStatus> StatusAsync(
        CutoverOperationClaim claim,
        IReadOnlyList<CutoverCoordinatorSource> sourceInput,
        string journalPath,
        CancellationToken cancellationToken)
    {
        claim.Validate();
        SourceSet sources = SnapshotSources(claim, sourceInput);
        try
        {
            await using TargetSession session = await TargetSession.OpenAsync(_targetConnectionString, _targetConfiguredIdentity, claim, cancellationToken);
            await session.VerifyIdentityAndSchemaAsync(cancellationToken);
            TargetSnapshot target = await session.ReadSnapshotAsync(cancellationToken);
            if (target.Operation is null)
            {
                if (target.State != "Legacy" || target.SourceManifestSha256 is not null || target.MarkerCount != 0)
                    throw Recovery("The target has no operation row but is not an untouched Legacy target.");
                IReadOnlyList<LegacySourceFenceStatus> untouched = await RequireAllLegacyWritableAsync(sources.Items, cancellationToken);
                return new CutoverCoordinatorStatus(target.State, null, untouched);
            }
            if (!target.Matches(claim)) throw Recovery("The target operation tuple is not the reviewed claim.");

            CutoverJournalInspection journal = await CutoverJournal.InspectAsync(journalPath, sources.Context, cancellationToken);
            IReadOnlyList<LegacySourceFenceStatus> statuses = await ReadStatusesAsync(sources.Items, cancellationToken);
            switch (target.Operation.Phase)
            {
                case "Freezing":
                    await ValidateFreezingStatusAsync(journal, sources.Items, statuses, cancellationToken);
                    break;
                case "Frozen":
                    await ValidateFrozenStatusAsync(journal, sources.Items, statuses, cancellationToken);
                    break;
                case "RollingBack":
                    await ValidateRollingBackStatusAsync(journal, sources.Items, statuses, cancellationToken);
                    break;
                case "RolledBack":
                    await ValidateRolledBackStatusAsync(journal, sources.Items, statuses, cancellationToken);
                    break;
                case "Completed":
                    if (target.State != "Ready" || !string.Equals(target.SourceManifestSha256, claim.BatchManifestSha256, StringComparison.Ordinal))
                        throw Recovery("A Completed operation does not have the exact Ready cutover state.");
                    await ValidateFrozenStatusAsync(journal, sources.Items, statuses, cancellationToken);
                    break;
                case "RecoveryRequired":
                    // A recorded Unfrozen stage is the only evidence which
                    // distinguishes an interrupted rollback from an
                    // interrupted freeze once the target phase was lost.
                    if (!journal.Records.Any(static record => record.Kind == "Unfrozen"))
                        throw Recovery("Recovery state does not uniquely identify a cutover stage.");
                    await ValidateRollingBackStatusAsync(journal, sources.Items, statuses, cancellationToken);
                    break;
                default:
                    throw Recovery("The target operation phase is not a cutover recovery phase.");
            }
            return new CutoverCoordinatorStatus(target.State, target.Operation.Phase, statuses);
        }
        catch (LegacyMigrationException exception) when (IsStatusSourceMismatch(exception))
        {
            throw Recovery("The source state cannot be reconciled with the cutover status.");
        }
    }

    private static bool IsStatusSourceMismatch(LegacyMigrationException exception) => exception.Code is
        "LegacyWriteFenceMismatch" or "LegacyWriteFenceMissing" or "LegacyWriteFenceStillActive" or
        "LegacyWriteFenceOwned" or "RollbackDenied" or "JournalCorrupt";

    private static async Task<IReadOnlyList<LegacySourceFenceStatus>> ReadStatusesAsync(
        IReadOnlyList<CutoverCoordinatorSource> sources,
        CancellationToken cancellationToken)
    {
        var statuses = new List<LegacySourceFenceStatus>(sources.Count);
        foreach (CutoverCoordinatorSource source in sources)
            statuses.Add(await source.Fence.GetStatusAsync(source.FenceContext, cancellationToken));
        return statuses;
    }

    private static async Task<IReadOnlyList<LegacySourceFenceStatus>> RequireAllLegacyWritableAsync(
        IReadOnlyList<CutoverCoordinatorSource> sources,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<LegacySourceFenceStatus> statuses = await ReadStatusesAsync(sources, cancellationToken);
        for (int index = 0; index < sources.Count; index++)
            await RequireLegacyWritableAsync(sources[index], statuses[index], cancellationToken);
        return statuses;
    }

    private static async Task RequireLegacyWritableAsync(
        CutoverCoordinatorSource source,
        LegacySourceFenceStatus status,
        CancellationToken cancellationToken)
    {
        if (status.State != "Legacy" || status.Owner is not null)
            throw Recovery("A source expected to be Legacy is not unfenced.");
        await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, cancellationToken);
    }

    private static void RequireOwnedFrozen(LegacySourceFenceStatus status)
    {
        if (!status.IsOwnedFrozen)
            throw Recovery("A source expected to be Frozen is not owned by this operation.");
    }

    private static async Task ValidateFreezingStatusAsync(
        CutoverJournalInspection journal,
        IReadOnlyList<CutoverCoordinatorSource> sources,
        IReadOnlyList<LegacySourceFenceStatus> statuses,
        CancellationToken cancellationToken)
    {
        if (journal.Records.Any(static record => record.Kind != "Frozen"))
            throw Recovery("A Freezing operation contains rollback journal records.");

        int frozen = journal.Records.Count;
        for (int index = 0; index < sources.Count; index++)
        {
            if (index < frozen)
            {
                RequireOwnedFrozen(statuses[index]);
                continue;
            }
            if (index == frozen && statuses[index].IsOwnedFrozen)
                continue; // fence COMMIT succeeded before its Frozen frame
            await RequireLegacyWritableAsync(sources[index], statuses[index], cancellationToken);
        }
    }

    private static async Task ValidateFrozenStatusAsync(
        CutoverJournalInspection journal,
        IReadOnlyList<CutoverCoordinatorSource> sources,
        IReadOnlyList<LegacySourceFenceStatus> statuses,
        CancellationToken cancellationToken)
    {
        if (journal.HasPartialTail || journal.Records.Count != sources.Count || journal.Records.Any(static record => record.Kind != "Frozen"))
            throw Recovery("A Frozen operation does not have a complete frozen journal.");
        for (int index = 0; index < sources.Count; index++)
            RequireOwnedFrozen(statuses[index]);
        await Task.CompletedTask;
    }

    private static async Task ValidateRollingBackStatusAsync(
        CutoverJournalInspection journal,
        IReadOnlyList<CutoverCoordinatorSource> sources,
        IReadOnlyList<LegacySourceFenceStatus> statuses,
        CancellationToken cancellationToken)
    {
        int frozen = journal.Records.TakeWhile(static record => record.Kind == "Frozen").Count();
        int unfrozen = journal.Records.Count - frozen;
        if (unfrozen > frozen || journal.Records.Skip(frozen).Any(static record => record.Kind != "Unfrozen"))
            throw Recovery("A RollingBack operation has an invalid journal stage.");

        for (int index = 0; index < sources.Count; index++)
        {
            if (index < unfrozen)
            {
                await RequireLegacyWritableAsync(sources[index], statuses[index], cancellationToken);
                continue;
            }
            if (index < frozen)
            {
                // Exactly the next frozen source can have committed its
                // Unfreeze transaction before appending the Unfrozen frame.
                if (index == unfrozen && statuses[index].State == "Legacy" && statuses[index].Owner is null)
                {
                    await RequireLegacyWritableAsync(sources[index], statuses[index], cancellationToken);
                    continue;
                }
                RequireOwnedFrozen(statuses[index]);
                continue;
            }
            await RequireLegacyWritableAsync(sources[index], statuses[index], cancellationToken);
        }
    }

    private static async Task ValidateRolledBackStatusAsync(
        CutoverJournalInspection journal,
        IReadOnlyList<CutoverCoordinatorSource> sources,
        IReadOnlyList<LegacySourceFenceStatus> statuses,
        CancellationToken cancellationToken)
    {
        int frozen = journal.Records.TakeWhile(static record => record.Kind == "Frozen").Count();
        int unfrozen = journal.Records.Count - frozen;
        if (journal.HasPartialTail || frozen > sources.Count || unfrozen != frozen ||
            journal.Records.Skip(frozen).Any(static record => record.Kind != "Unfrozen"))
            throw Recovery("A RolledBack operation does not have a complete rollback journal prefix.");
        for (int index = 0; index < sources.Count; index++)
            await RequireLegacyWritableAsync(sources[index], statuses[index], cancellationToken);
    }

    private static async Task<CutoverJournal> OpenJournalForFreezeAsync(string path, JournalContext context, IReadOnlyList<CutoverCoordinatorSource> sources, CancellationToken ct)
    {
        if (!File.Exists(path)) return await CutoverJournal.CreateNewAsync(path, context, ct);
        CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(path, context, ct);
        await ValidateJournalAgainstSourcesAsync(inspection, sources, allowUnfrozenReconciliation: false, ct);
        return await CutoverJournal.OpenForResumeAsync(path, context, ct);
    }

    private static async Task ValidateJournalAgainstSourcesAsync(CutoverJournalInspection inspection, IReadOnlyList<CutoverCoordinatorSource> sources, bool allowUnfrozenReconciliation, CancellationToken ct)
    {
        foreach (CutoverCoordinatorSource source in sources)
        {
            string? last = inspection.LastKind(source.Owner.LogicalId, source.Owner.SourceIdentitySha256);
            LegacySourceFenceStatus status = await source.Fence.GetStatusAsync(source.FenceContext, ct);
            if (last is null)
            {
                if (status.IsOwnedFrozen) continue;
                if (status.State == "Legacy" && status.Owner is null)
                {
                    await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, ct);
                    continue;
                }
                throw Recovery("An unjournaled source is neither writable nor owned-frozen.");
            }
            if (last == "Frozen" && status.IsOwnedFrozen) continue;
            if (last == "Frozen" && allowUnfrozenReconciliation && status.State == "Legacy" && status.Owner is null)
            {
                await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, ct);
                continue;
            }
            if (last == "Unfrozen" && status.State == "Legacy" && status.Owner is null)
            {
                await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, ct);
                continue;
            }
            throw Recovery("A journal record does not match source state.");
        }
    }

    private static async Task ReconstructUnjournaledFrozenPrefixAsync(CutoverJournal journal, string journalPath, IReadOnlyList<CutoverCoordinatorSource> sources, CancellationToken ct)
    {
        CutoverJournalInspection inspection = await CutoverJournal.InspectAsync(journalPath,
            new JournalContext(sources[0].Owner.OperationId, sources[0].Owner.CutoverPlanSha256,
                sources.Select(static source => new JournalSource(source.Owner.LogicalId, source.Owner.SourceIdentitySha256)).ToArray()), ct);
        if (inspection.Records.Any(static record => record.Kind == "Unfrozen")) return;
        bool sawLegacy = false;
        foreach (CutoverCoordinatorSource source in sources)
        {
            string? last = inspection.LastKind(source.Owner.LogicalId, source.Owner.SourceIdentitySha256);
            if (last == "Frozen") continue;
            if (last is not null) throw Recovery("A pre-rollback journal has an invalid stage.");
            LegacySourceFenceStatus status = await source.Fence.GetStatusAsync(source.FenceContext, ct);
            if (status.IsOwnedFrozen)
            {
                if (sawLegacy) throw Recovery("The source fence state is not a prefix.");
                await journal.AppendAsync("Frozen", source.Owner.LogicalId, source.Owner.SourceIdentitySha256, ct);
                inspection = await CutoverJournal.InspectAsync(journalPath,
                    new JournalContext(sources[0].Owner.OperationId, sources[0].Owner.CutoverPlanSha256,
                        sources.Select(static source => new JournalSource(source.Owner.LogicalId, source.Owner.SourceIdentitySha256)).ToArray()), ct);
                continue;
            }
            if (status.State != "Legacy" || status.Owner is not null) throw Recovery("An unjournaled source is ambiguous.");
            await source.Fence.VerifyUnfencedWritableAsync(source.FenceContext, ct);
            sawLegacy = true;
        }
    }

    private static SourceSet SnapshotSources(CutoverOperationClaim claim, IReadOnlyList<CutoverCoordinatorSource> sourceInput)
    {
        if (sourceInput is null || sourceInput.Count is < 1 or > 32) throw new LegacyMigrationException("InvalidSourceCount", "The cutover source count is invalid.");
        CutoverCoordinatorSource[] ordered = sourceInput.Select(static source => source ?? throw new LegacyMigrationException("InvalidCutoverSource", "A cutover source is missing."))
            .OrderBy(static source => source.Owner.LogicalId, StringComparer.Ordinal).ToArray();
        var logical = new HashSet<string>(StringComparer.Ordinal);
        var physical = new HashSet<string>(StringComparer.Ordinal);
        foreach (CutoverCoordinatorSource source in ordered)
        {
            if (source.Fence is null || source.FenceContext is null)
                throw new LegacyMigrationException("InvalidCutoverSource", "A cutover source is incomplete.");
            source.FenceContext.Validate();
            LegacySourceFenceOwner owner = source.Owner;
            if (owner.OperationId != claim.OperationId || !string.Equals(owner.CutoverPlanSha256, claim.CutoverPlanSha256, StringComparison.Ordinal) ||
                !logical.Add(owner.LogicalId) || !physical.Add(owner.SourceIdentitySha256))
                throw new LegacyMigrationException("CutoverClaimMismatch", "The source set does not match the reviewed operation claim.");
        }
        JournalContext context = new(claim.OperationId, claim.CutoverPlanSha256,
            ordered.Select(static source => new JournalSource(source.Owner.LogicalId, source.Owner.SourceIdentitySha256)).ToArray());
        if (!CutoverJournal.ContextMatches(context, context)) throw new LegacyMigrationException("CutoverJournalMismatch", "The reviewed journal context is invalid.");
        return new SourceSet(ordered, context);
    }

    private static void EnsureFreezePreflight(TargetSnapshot target, CutoverOperationClaim claim)
    {
        if (target.State != "Legacy" || target.MarkerCount != 0 || target.SourceManifestSha256 is not null) throw new LegacyMigrationException("CutoverConflict", "The canonical target is not an empty Legacy cutover.");
        if (target.Operation is null) return;
        if (target.Operation.Phase == "RolledBack") return;
        if (!target.Matches(claim) || target.Operation.Phase is not ("Freezing" or "Frozen" or "RecoveryRequired"))
            throw new LegacyMigrationException("CutoverConflict", "The canonical target already belongs to another operation.");
    }

    private static void EnsureRollbackPreflight(TargetSnapshot target, CutoverOperationClaim claim)
    {
        if (target.State != "Legacy" || target.MarkerCount != 0 || target.SourceManifestSha256 is not null || !target.Matches(claim) ||
            target.Operation?.Phase is not ("Freezing" or "Frozen" or "RecoveryRequired" or "RollingBack"))
            throw new LegacyMigrationException("RollbackDenied", "The canonical target cannot roll back this freeze operation.");
    }

    private static LegacyMigrationException Recovery(string message) => new("RecoveryRequired", message);

    private sealed record SourceSet(IReadOnlyList<CutoverCoordinatorSource> Items, JournalContext Context);

    private sealed record OperationSnapshot(Guid OperationId, string Phase, string TargetIdentitySha256, string BatchManifestSha256, string CutoverPlanSha256, DateTimeOffset UpdatedAt)
    {
        internal bool Matches(CutoverOperationClaim claim) => OperationId == claim.OperationId &&
            string.Equals(TargetIdentitySha256, claim.TargetIdentitySha256, StringComparison.Ordinal) &&
            string.Equals(BatchManifestSha256, claim.BatchManifestSha256, StringComparison.Ordinal) &&
            string.Equals(CutoverPlanSha256, claim.CutoverPlanSha256, StringComparison.Ordinal);
    }

    private sealed record TargetSnapshot(string State, string? SourceManifestSha256, DateTimeOffset UpdatedAt, long MarkerCount, OperationSnapshot? Operation)
    {
        internal bool Matches(CutoverOperationClaim claim) => Operation?.Matches(claim) == true;
    }

    private sealed class TargetSession : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly string _configuredIdentity;
        private readonly CutoverOperationClaim _claim;
        private long _advisoryKey;
        private bool _locked;

        private TargetSession(NpgsqlConnection connection, string configuredIdentity, CutoverOperationClaim claim)
            => (_connection, _configuredIdentity, _claim) = (connection, configuredIdentity, claim);

        internal NpgsqlConnection Connection => _connection;

        internal static async Task<TargetSession> OpenAsync(string connectionString, string configuredIdentity, CutoverOperationClaim claim, CancellationToken ct)
        {
            var connection = new NpgsqlConnection(connectionString);
            try
            {
                await connection.OpenAsync(ct);
                return new TargetSession(connection, configuredIdentity, claim);
            }
            catch { await connection.DisposeAsync(); throw; }
        }

        internal async Task AcquireExclusiveAsync(CancellationToken ct)
        {
            await using var command = new NpgsqlCommand("SELECT pg_catalog.hashtextextended(@name,0),pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended(@name,0));", _connection);
            command.Parameters.AddWithValue("name", ProgressCutoverSchema.AdvisoryLockName);
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || !reader.GetBoolean(1)) throw new LegacyMigrationException("CutoverBusy", "Another cutover session owns the target lock.");
            _advisoryKey = reader.GetInt64(0);
            _locked = true;
        }

        internal async Task VerifyIdentityAndSchemaAsync(CancellationToken ct)
        {
            await using (var transaction = await _connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
            {
                await using var user = new NpgsqlCommand("SELECT current_user;", _connection, transaction);
                string currentUser = (string)(await user.ExecuteScalarAsync(ct))!;
                string identity = SourceIdentity.ForPostgresResolved(_configuredIdentity, currentUser, "trade_proof");
                if (!string.Equals(identity, _claim.TargetIdentitySha256, StringComparison.Ordinal))
                    throw new LegacyMigrationException("TargetIdentityConflict", "The canonical target identity differs from the reviewed claim.");
                if (!await ProgressSchemaInspector.ValidateAsync(_connection, transaction, ct))
                    throw new LegacyMigrationException("TargetSchemaMismatch", "The canonical target schema is not the reviewed schema.");
                await transaction.RollbackAsync(ct);
            }
        }

        internal async Task<TargetSnapshot> ReadSnapshotAsync(CancellationToken ct)
        {
            await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            TargetSnapshot snapshot = await ReadSnapshotAsync(transaction, false, ct);
            await transaction.RollbackAsync(ct);
            return snapshot;
        }

        internal async Task BeginFreezingAsync(CutoverOperationClaim claim, TargetSnapshot expected, CancellationToken ct)
        {
            await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(ct);
            TargetSnapshot current = await ReadSnapshotAsync(transaction, true, ct);
            if (current != expected || current.MarkerCount != 0) throw new LegacyMigrationException("CutoverConflict", "The target changed after cutover preflight.");
            if (current.Operation is null)
                await ExecuteAsync(transaction, "INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,@operation,'Freezing',@target,@batch,@plan);", ct,
                    ("operation", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
            else if (current.Operation.Phase == "RolledBack")
                await ExecuteAsync(transaction, "UPDATE trade_proof.progress_cutover_operation SET operation_id=@operation,phase='Freezing',target_identity_sha256=@target,batch_manifest_sha256=@batch,cutover_plan_sha256=@plan,updated_at=pg_catalog.clock_timestamp() WHERE id=1 AND phase='RolledBack';", ct,
                    ("operation", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
            else if (current.Operation.Phase == "RecoveryRequired" && current.Matches(claim))
                await ExecuteAsync(transaction, "UPDATE trade_proof.progress_cutover_operation SET phase='Freezing',updated_at=pg_catalog.clock_timestamp() WHERE id=1 AND phase='RecoveryRequired' AND operation_id=@operation AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan;", ct,
                    ("operation", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
            else if (current.Operation.Phase == "Freezing" && current.Matches(claim))
            {
                // A previous process reached the target claim. Reconcile the
                // journal/source prefix without replacing the operation row.
            }
            else if (current.Operation.Phase == "Frozen" && current.Matches(claim))
            {
                // Verified idempotent freeze; the final source checks below
                // make this a no-op only when the journal/source tuple agrees.
            }
            else throw new LegacyMigrationException("CutoverConflict", "The target operation cannot be claimed.");
            await transaction.CommitAsync(ct);
        }

        internal async Task BeginRollingBackAsync(CutoverOperationClaim claim, CancellationToken ct)
        {
            await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(ct);
            TargetSnapshot current = await ReadSnapshotAsync(transaction, true, ct);
            EnsureRollbackPreflight(current, claim);
            if (current.Operation!.Phase != "RollingBack")
                await SetPhaseAsync(transaction, claim, current.Operation.Phase, "RollingBack", ct);
            await transaction.CommitAsync(ct);
        }

        internal async Task EnsureActiveAsync(CutoverOperationClaim claim, string phase, CancellationToken ct)
        {
            if (!await HoldsExactLockAsync(ct)) throw new LegacyMigrationException("CutoverLockLost", "The target session no longer owns its exclusive cutover lock.");
            await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            TargetSnapshot current = await ReadSnapshotAsync(transaction, false, ct);
            await transaction.RollbackAsync(ct);
            if (!current.Matches(claim) || current.Operation?.Phase != phase || current.State != "Legacy" ||
                current.SourceManifestSha256 is not null || current.MarkerCount != 0)
                throw new LegacyMigrationException("CutoverPhaseChanged", "The target operation changed while sources were being processed.");
        }

        internal async Task SetPhaseAsync(CutoverOperationClaim claim, string prior, string next, CancellationToken ct)
        {
            await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(ct);
            await SetPhaseAsync(transaction, claim, prior, next, ct);
            await transaction.CommitAsync(ct);
        }

        internal async Task TryMarkRecoveryRequiredAsync(CutoverOperationClaim claim, CancellationToken ct)
        {
            try
            {
                if (!_locked || !await HoldsExactLockAsync(ct)) return;
                await using NpgsqlTransaction transaction = await _connection.BeginTransactionAsync(ct);
                await ExecuteAsync(transaction, "UPDATE trade_proof.progress_cutover_operation SET phase='RecoveryRequired',updated_at=pg_catalog.clock_timestamp() WHERE id=1 AND operation_id=@operation AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan AND phase IN ('Freezing','Frozen','RollingBack','RecoveryRequired');", ct,
                    ("operation", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
                await transaction.CommitAsync(ct);
            }
            catch { /* Cleanup must never hide the original cutover failure. */ }
        }

        private async Task<TargetSnapshot> ReadSnapshotAsync(NpgsqlTransaction transaction, bool forUpdate, CancellationToken ct)
        {
            string suffix = forUpdate ? " FOR UPDATE" : string.Empty;
            string state;
            string? manifest;
            DateTimeOffset stateUpdatedAt;
            await using (var command = new NpgsqlCommand("SELECT state,source_manifest_sha256,updated_at FROM trade_proof.progress_cutover_state WHERE id=1" + suffix + ";", _connection, transaction))
            {
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) throw new LegacyMigrationException("TargetStateMissing", "The canonical target has no cutover state row.");
                state = reader.GetString(0);
                manifest = reader.IsDBNull(1) ? null : reader.GetString(1);
                stateUpdatedAt = reader.GetFieldValue<DateTimeOffset>(2);
            }
            long markers = await ScalarInt64Async(transaction, "SELECT COUNT(*) FROM trade_proof.legacy_player_import;", ct);
            OperationSnapshot? operation = null;
            await using (var command = new NpgsqlCommand("SELECT operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256,updated_at FROM trade_proof.progress_cutover_operation WHERE id=1" + suffix + ";", _connection, transaction))
            {
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct)) operation = new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5));
            }
            return new TargetSnapshot(state, manifest, stateUpdatedAt, markers, operation);
        }

        private async Task SetPhaseAsync(NpgsqlTransaction transaction, CutoverOperationClaim claim, string prior, string next, CancellationToken ct)
        {
            int updated = await ExecuteAsync(transaction, "UPDATE trade_proof.progress_cutover_operation SET phase=@next,updated_at=pg_catalog.clock_timestamp() WHERE id=1 AND phase=@prior AND operation_id=@operation AND target_identity_sha256=@target AND batch_manifest_sha256=@batch AND cutover_plan_sha256=@plan;", ct,
                ("next", next), ("prior", prior), ("operation", claim.OperationId), ("target", claim.TargetIdentitySha256), ("batch", claim.BatchManifestSha256), ("plan", claim.CutoverPlanSha256));
            if (updated != 1) throw new LegacyMigrationException("CutoverPhaseChanged", "The canonical target phase changed unexpectedly.");
        }

        private async Task<bool> HoldsExactLockAsync(CancellationToken ct)
        {
            uint high = unchecked((uint)(_advisoryKey >> 32));
            uint low = unchecked((uint)_advisoryKey);
            const string sql = "SELECT EXISTS(SELECT 1 FROM pg_catalog.pg_locks WHERE locktype='advisory' AND pid=pg_catalog.pg_backend_pid() AND mode='ExclusiveLock' AND granted AND classid=@high::oid AND objid=@low::oid AND objsubid=1);";
            await using var command = new NpgsqlCommand(sql, _connection);
            command.Parameters.AddWithValue("high", unchecked((int)high));
            command.Parameters.AddWithValue("low", unchecked((int)low));
            return await command.ExecuteScalarAsync(ct) is true;
        }

        private async Task<long> ScalarInt64Async(NpgsqlTransaction transaction, string sql, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(sql, _connection, transaction);
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        }

        private async Task<int> ExecuteAsync(NpgsqlTransaction transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using var command = new NpgsqlCommand(sql, _connection, transaction);
            foreach ((string name, object value) in parameters) command.Parameters.AddWithValue(name, value);
            return await command.ExecuteNonQueryAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            if (_locked)
            {
                try
                {
                    await using var command = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_unlock(@key);", _connection);
                    command.Parameters.AddWithValue("key", _advisoryKey);
                    await command.ExecuteScalarAsync();
                }
                catch { /* Never mask the operation failure during cleanup. */ }
            }
            await _connection.DisposeAsync();
        }
    }
}
