using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.LegacyProgress;

internal sealed record CanonicalImportSource(
    ILegacyProgressReader Reader,
    string ExpectedSourceIdentitySha256,
    string ExpectedSourceManifestSha256,
    string ExpectedPlanSha256,
    string LogicalId,
    LegacySourceFence Fence,
    LegacySourceFenceContext FenceContext);

internal sealed record PlannedLegacySource(
    string SourceIdentitySha256,
    string SourceManifestSha256,
    string PlanSha256,
    string LogicalId,
    IReadOnlyList<LegacyStoredRecord> Records,
    LegacyInspectionReport Report);

internal sealed record CanonicalImportPlan(
    string BatchManifestSha256,
    IReadOnlyList<PlannedLegacySource> Sources)
{
    internal IReadOnlyList<(PlannedLegacySource Source, LegacyStoredRecord Record)> Records { get; } =
        Sources.SelectMany(source => source.Records.Select(record => (Source: source, Record: record)))
            .OrderBy(static value => value.Record.UserId, StringComparer.Ordinal)
            .ToArray();
}

internal static class CanonicalImportPlanner
{
    private const int MaxSources = 32;

    internal static async Task<CanonicalImportPlan> BuildAsync(
        IReadOnlyList<CanonicalImportSource> sources,
        LegacyValidationContext validation,
        LegacyReadLimits limits,
        CancellationToken cancellationToken)
    {
        limits.Validate();
        if (sources.Count is < 1 or > MaxSources)
            throw new LegacyMigrationException("InvalidSourceCount", "The source count is outside the supported range.");

        var planned = new List<PlannedLegacySource>(sources.Count);
        var sourceIdentities = new HashSet<string>(StringComparer.Ordinal);
        long totalRecords = 0;
        long totalPayloadBytes = 0;
        foreach (CanonicalImportSource source in sources.OrderBy(static value => string.IsNullOrEmpty(value.LogicalId) ? value.ExpectedSourceIdentitySha256 : value.LogicalId, StringComparer.Ordinal))
        {
            if (!sourceIdentities.Add(source.ExpectedSourceIdentitySha256))
                throw new LegacyMigrationException("DuplicateLegacySource", "A legacy source appears more than once in the reviewed batch.");
            await VerifySourceFenceAsync(source, null, cancellationToken);
            // PostgreSQL readers begin with a configuration identity and resolve
            // their physical identity only against a live source connection. Use
            // the reader's own rollback probe so this instance is hydrated before
            // comparing the reviewed physical identity.
            if (!await source.Reader.IsWriteFenceActiveAsync(cancellationToken))
                throw new LegacyMigrationException("LegacyWriteFenceMissing", "The legacy source write fence probe failed.");
            if (!string.Equals(source.Reader.SourceIdentitySha256, source.ExpectedSourceIdentitySha256, StringComparison.Ordinal))
                throw new LegacyMigrationException("SourceIdentityConflict", "A legacy source identity differs from the reviewed artifact.");
            var remainingLimits = new LegacyReadLimits(
                (int)Math.Max(1, limits.MaxRecords - totalRecords),
                limits.MaxPayloadBytes,
                Math.Max(1, limits.MaxTotalPayloadBytes - totalPayloadBytes));
            IReadOnlyList<LegacyStoredRecord> records;
            try
            {
                records = await source.Reader.ReadAllAsync(remainingLimits, cancellationToken);
            }
            catch (LegacyMigrationException exception) when (
                totalRecords > 0 && exception.Code == "LegacyRecordLimitExceeded")
            {
                throw new LegacyMigrationException("LegacyBatchRecordLimitExceeded", "The legacy source batch exceeds the configured record bound.", exception);
            }
            catch (LegacyMigrationException exception) when (
                totalPayloadBytes > 0 && exception.Code == "LegacyTotalPayloadLimitExceeded")
            {
                throw new LegacyMigrationException("LegacyBatchPayloadLimitExceeded", "The legacy source batch exceeds the configured payload byte bound.", exception);
            }
            totalRecords += records.Count;
            totalPayloadBytes += records.Sum(static record => (long)record.PayloadBytes);
            if (totalRecords > limits.MaxRecords)
                throw new LegacyMigrationException("LegacyBatchRecordLimitExceeded", "The legacy source batch exceeds the configured record bound.");
            if (totalPayloadBytes > limits.MaxTotalPayloadBytes)
                throw new LegacyMigrationException("LegacyBatchPayloadLimitExceeded", "The legacy source batch exceeds the configured payload byte bound.");
            if (!string.Equals(source.Reader.SourceIdentitySha256, source.ExpectedSourceIdentitySha256, StringComparison.Ordinal))
                throw new LegacyMigrationException("SourceIdentityConflict", "A legacy source identity differs from the reviewed artifact.");
            LegacyInspectionReport report = LegacyManifestBuilder.Build(
                "dry-run", source.Reader.SourceKind, source.Reader.SourceIdentitySha256, records, validation.Validator, validation.Identity);
            if (!report.Passed)
                throw new LegacyMigrationException("LegacyValidationFailed", "A legacy source failed canonical validation.");
            if (!string.Equals(report.SourceManifestSha256, source.ExpectedSourceManifestSha256, StringComparison.Ordinal) ||
                !string.Equals(report.PlanSha256, source.ExpectedPlanSha256, StringComparison.Ordinal))
                throw new LegacyMigrationException("ReviewedPlanConflict", "A legacy source or import plan differs from the reviewed artifact.");
            await VerifySourceFenceAsync(source, null, cancellationToken);
            if (!string.Equals(source.Reader.SourceIdentitySha256, source.ExpectedSourceIdentitySha256, StringComparison.Ordinal))
                throw new LegacyMigrationException("SourceIdentityConflict", "A legacy source identity changed while the reviewed plan was rebuilt.");
            planned.Add(new PlannedLegacySource(
                report.SourceIdentitySha256,
                report.SourceManifestSha256,
                report.PlanSha256!,
                source.LogicalId,
                records,
                report));
        }

        string? duplicateUser = planned.SelectMany(static source => source.Records)
            .GroupBy(static record => record.UserId, StringComparer.Ordinal)
            .FirstOrDefault(static group => group.Count() > 1)?.Key;
        if (duplicateUser is not null)
            throw new LegacyMigrationException("DuplicateUserAcrossSources", "A user appears in more than one legacy source.");

        return new CanonicalImportPlan(ComputeBatchHash(planned), planned);
    }

    internal static async Task VerifyFencesAsync(
        CanonicalImportPlan plan,
        IReadOnlyList<CanonicalImportSource> sources,
        CutoverOperationClaim claim,
        CancellationToken cancellationToken)
    {
        foreach (PlannedLegacySource source in plan.Sources)
        {
            CanonicalImportSource? input = sources.SingleOrDefault(candidate =>
                string.Equals(candidate.LogicalId, source.LogicalId, StringComparison.Ordinal) &&
                string.Equals(candidate.ExpectedSourceIdentitySha256, source.SourceIdentitySha256, StringComparison.Ordinal));
            if (input is null)
                throw new LegacyMigrationException("LegacyWriteFenceLost", "A planned legacy source is absent from the claimed source set.");
            await VerifySourceFenceAsync(input, claim, cancellationToken);
            if (!string.Equals(input.Reader.SourceIdentitySha256, source.SourceIdentitySha256, StringComparison.Ordinal))
                throw new LegacyMigrationException("SourceIdentityConflict", "A legacy source identity changed before cutover readiness.");
        }
    }

    internal static void VerifyClaimBindings(IReadOnlyList<CanonicalImportSource> sources, CutoverOperationClaim claim)
    {
        foreach (CanonicalImportSource source in sources)
            VerifySourceBinding(source, claim);
    }

    private static async Task VerifySourceFenceAsync(
        CanonicalImportSource source,
        CutoverOperationClaim? claim,
        CancellationToken cancellationToken)
    {
        VerifySourceBinding(source, claim);
        LegacySourceFenceStatus status = await source.Fence.GetStatusAsync(source.FenceContext, cancellationToken);
        if (status.State != "Frozen")
            throw new LegacyMigrationException("LegacyWriteFenceMissing", "The legacy source is not frozen.");
        if (!status.IsOwnedFrozen || status.Owner != source.FenceContext.Owner)
            throw new LegacyMigrationException("LegacyWriteFenceLost", "The legacy source is not frozen by the exact reviewed owner.");
    }

    private static void VerifySourceBinding(CanonicalImportSource source, CutoverOperationClaim? claim)
    {
        if (source.Fence is null || source.FenceContext is null)
            throw new LegacyMigrationException("InvalidFenceContext", "Every canonical import source requires its reviewed fence context.");
        source.FenceContext.Validate();
        LegacySourceFenceOwner owner = source.FenceContext.Owner;
        if (string.IsNullOrWhiteSpace(source.LogicalId) ||
            !string.Equals(owner.LogicalId, source.LogicalId, StringComparison.Ordinal) ||
            !string.Equals(owner.SourceIdentitySha256, source.ExpectedSourceIdentitySha256, StringComparison.Ordinal) ||
            !string.Equals(owner.SourceManifestSha256, source.ExpectedSourceManifestSha256, StringComparison.Ordinal) ||
            !string.Equals(owner.SourcePlanSha256, source.ExpectedPlanSha256, StringComparison.Ordinal))
            throw new LegacyMigrationException("FenceOwnerConflict", "The source fence owner differs from the reviewed source tuple.");
        if (claim is not null && (owner.OperationId != claim.OperationId ||
            !string.Equals(owner.CutoverPlanSha256, claim.CutoverPlanSha256, StringComparison.Ordinal)))
            throw new LegacyMigrationException("FenceOwnerConflict", "The source fence owner differs from the claimed operation.");
    }

    private static string ComputeBatchHash(IReadOnlyList<PlannedLegacySource> sources)
    {
        using var stream = new MemoryStream();
        WriteString(stream, "legacy-progress-batch-v1");
        WriteInt32(stream, sources.Count);
        foreach (PlannedLegacySource source in sources)
        {
            WriteString(stream, source.LogicalId);
            WriteString(stream, source.SourceIdentitySha256);
            WriteString(stream, source.SourceManifestSha256);
            WriteString(stream, source.PlanSha256);
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
