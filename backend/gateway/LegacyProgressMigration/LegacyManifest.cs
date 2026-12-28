using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.LegacyProgress;

internal sealed class LegacyInspectionReport
{
    public string Mode { get; init; } = string.Empty;
    public string SourceKind { get; init; } = string.Empty;
    public string SourceIdentitySha256 { get; init; } = string.Empty;
    public int RecordCount { get; init; }
    public long TotalPayloadBytes { get; init; }
    public string SourceManifestSha256 { get; init; } = string.Empty;
    public LegacyCatalogIdentity? CatalogIdentity { get; init; }
    public string? PlanSha256 { get; init; }
    public bool Passed { get; init; }
    public IReadOnlyList<LegacyManifestEntry> Records { get; init; } = Array.Empty<LegacyManifestEntry>();
}

internal sealed class LegacyManifestEntry
{
    public string UserId { get; init; } = string.Empty;
    public long SourceRevision { get; init; }
    public int PayloadBytes { get; init; }
    public string PayloadSha256 { get; init; } = string.Empty;
    public bool? IsValid { get; init; }
    public IReadOnlyList<LegacyValidationIssue> Issues { get; init; } = Array.Empty<LegacyValidationIssue>();
    public IReadOnlyList<LegacyTransformation> Transformations { get; init; } = Array.Empty<LegacyTransformation>();
    public IReadOnlyList<LegacyAssetIdentity> Assets { get; init; } = Array.Empty<LegacyAssetIdentity>();
}

internal static class LegacyManifestBuilder
{
    internal static LegacyInspectionReport Build(
        string mode,
        string sourceKind,
        string sourceIdentitySha256,
        IReadOnlyList<LegacyStoredRecord> source,
        LegacyValidator? validator,
        LegacyCatalogIdentity? catalogIdentity = null)
    {
        if ((validator is null) != (catalogIdentity is null))
            throw new LegacyMigrationException("InvalidValidationContext", "Validator and catalog identity must be supplied together.");

        LegacyStoredRecord[] ordered = source.OrderBy(static record => record.UserId, StringComparer.Ordinal).ToArray();
        var entries = new List<LegacyManifestEntry>(ordered.Length);
        foreach (LegacyStoredRecord record in ordered)
        {
            string payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(record.Payload)));
            LegacyValidationResult? validation = null;
            if (validator is not null)
            {
                try
                {
                    validation = validator.Validate(record.UserId, record.Revision, LegacySnapshotDecoder.Decode(record.Payload));
                }
                catch (LegacyMigrationException exception)
                {
                    validation = new LegacyValidationResult(
                        [new LegacyValidationIssue(exception.Code, "Payload")],
                        Array.Empty<LegacyTransformation>(),
                        Array.Empty<LegacyAssetIdentity>());
                }
            }

            entries.Add(new LegacyManifestEntry
            {
                UserId = record.UserId,
                SourceRevision = record.Revision,
                PayloadBytes = record.PayloadBytes,
                PayloadSha256 = payloadHash,
                IsValid = validation?.IsValid,
                Issues = validation?.Issues ?? Array.Empty<LegacyValidationIssue>(),
                Transformations = validation?.Transformations ?? Array.Empty<LegacyTransformation>(),
                Assets = validation?.Assets.OrderBy(static asset => asset.Location, StringComparer.Ordinal).ThenBy(static asset => asset.Slot).ToArray()
                    ?? Array.Empty<LegacyAssetIdentity>(),
            });
        }

        string sourceManifestSha256 = ComputeSourceManifestHash(sourceKind, sourceIdentitySha256, entries);
        return new LegacyInspectionReport
        {
            Mode = mode,
            SourceKind = sourceKind,
            SourceIdentitySha256 = sourceIdentitySha256,
            RecordCount = entries.Count,
            TotalPayloadBytes = entries.Sum(static entry => (long)entry.PayloadBytes),
            SourceManifestSha256 = sourceManifestSha256,
            CatalogIdentity = catalogIdentity,
            PlanSha256 = catalogIdentity is null ? null : ComputePlanHash(sourceManifestSha256, catalogIdentity, entries),
            Passed = validator is null || entries.All(static entry => entry.IsValid == true),
            Records = entries,
        };
    }

    private static string ComputeSourceManifestHash(string sourceKind, string sourceIdentitySha256, IReadOnlyList<LegacyManifestEntry> entries)
    {
        using var stream = new MemoryStream();
        WriteString(stream, "legacy-progress-manifest-v1");
        WriteString(stream, sourceKind);
        WriteString(stream, sourceIdentitySha256);
        WriteInt32(stream, entries.Count);
        foreach (LegacyManifestEntry entry in entries)
        {
            WriteString(stream, entry.UserId);
            WriteInt64(stream, entry.SourceRevision);
            WriteInt32(stream, entry.PayloadBytes);
            WriteString(stream, entry.PayloadSha256);
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static string ComputePlanHash(
        string sourceManifestSha256,
        LegacyCatalogIdentity catalogIdentity,
        IReadOnlyList<LegacyManifestEntry> entries)
    {
        using var stream = new MemoryStream();
        WriteString(stream, "legacy-progress-plan-v1");
        WriteString(stream, sourceManifestSha256);
        WriteString(stream, catalogIdentity.ItemsSha256);
        WriteString(stream, catalogIdentity.QuestsSha256);
        WriteString(stream, catalogIdentity.SkillsSha256);
        WriteInt32(stream, entries.Count);
        foreach (LegacyManifestEntry entry in entries)
        {
            WriteString(stream, entry.UserId);
            WriteInt64(stream, entry.SourceRevision);
            WriteString(stream, entry.PayloadSha256);
            stream.WriteByte(entry.IsValid == true ? (byte)1 : (byte)0);
            WriteInt32(stream, entry.Issues.Count);
            foreach (LegacyValidationIssue issue in entry.Issues)
            {
                WriteString(stream, issue.Code);
                WriteString(stream, issue.Path);
            }
            WriteInt32(stream, entry.Transformations.Count);
            foreach (LegacyTransformation transformation in entry.Transformations)
            {
                WriteString(stream, transformation.Code);
                WriteString(stream, transformation.Path);
                WriteInt32(stream, transformation.From);
                WriteInt32(stream, transformation.To);
            }
            WriteInt32(stream, entry.Assets.Count);
            foreach (LegacyAssetIdentity asset in entry.Assets)
            {
                WriteString(stream, asset.Location);
                WriteInt32(stream, asset.SourceSlot);
                WriteInt32(stream, asset.Slot);
                WriteString(stream, asset.ItemId);
                WriteInt32(stream, asset.Quantity);
                WriteInt32(stream, asset.Occurrence);
                WriteString(stream, asset.AssetId.ToString("D"));
            }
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

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
