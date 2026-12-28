using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.LegacyProgress;

internal sealed record CanonicalGuildImportSource(ILegacyGuildReader Reader, string LogicalId, string ExpectedSourceIdentitySha256, string ExpectedGuildSourceManifestSha256);
internal sealed record PlannedGuildMember(string UserId, int JoinOrdinal);
internal sealed record PlannedGuildRecord(string GuildId, string Name, string MasterUserId, long SourceRevision, long CanonicalRevision, string MarkerCanonicalPayloadSha256, IReadOnlyList<PlannedGuildMember> Members);
internal sealed record PlannedGuildSource(string LogicalId, string SourceIdentitySha256, string GuildManifestSha256, IReadOnlyList<PlannedGuildRecord> Guilds);
internal sealed record CanonicalGuildImportPlan(string GuildBatchManifestSha256, string GuildPlanSha256, IReadOnlyList<PlannedGuildSource> Sources);

internal static class CanonicalGuildImportPlanner
{
    internal static async Task<CanonicalGuildImportPlan> BuildAsync(GuildCutoverPlanArtifact artifact, IReadOnlyList<CanonicalGuildImportSource> sources, LegacyReadLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(artifact); limits.Validate();
        if (sources.Count != artifact.Sources.Count || sources.Count is < 1 or > 32) throw new LegacyMigrationException("GuildSourceBindingConflict", "The guild source set differs from the artifact.");
        var planned = new List<PlannedGuildSource>(sources.Count); var physical = new HashSet<string>(StringComparer.Ordinal); var guildIds = new HashSet<string>(StringComparer.Ordinal); var users = new HashSet<string>(StringComparer.Ordinal);
        long totalRecords = 0, totalBytes = 0;
        for (int index = 0; index < sources.Count; index++)
        {
            CanonicalGuildImportSource source = sources[index]; GuildCutoverPlanSource expected = artifact.Sources[index];
            if (!Same(source.LogicalId, expected.LogicalId) || !Same(source.ExpectedSourceIdentitySha256, expected.SourceIdentitySha256) || !Same(source.ExpectedGuildSourceManifestSha256, expected.GuildSourceManifestSha256)) throw new LegacyMigrationException("GuildSourceBindingConflict", "A guild source differs from its artifact tuple.");
            if (!physical.Add(source.ExpectedSourceIdentitySha256)) throw new LegacyMigrationException("DuplicateLegacySource", "A guild source physical identity appears more than once.");
            int remainingRecords = checked((int)Math.Max(1, limits.MaxRecords - totalRecords)); long remainingBytes = Math.Max(1, limits.MaxTotalPayloadBytes - totalBytes);
            LegacyGuildSourceSnapshot snapshot;
            try { snapshot = await source.Reader.ReadAsync(new LegacyReadLimits(remainingRecords, limits.MaxPayloadBytes, remainingBytes), cancellationToken); }
            catch (LegacyMigrationException exception) when (totalBytes > 0 && exception.Code == "LegacyTotalPayloadLimitExceeded")
            { throw new LegacyMigrationException("LegacyBatchPayloadLimitExceeded", "The guild batch exceeds the payload bound.", exception); }
            if (!Same(snapshot.SourceIdentitySha256, source.ExpectedSourceIdentitySha256)) throw new LegacyMigrationException("SourceIdentityConflict", "A guild source identity differs from the reviewed artifact.");
            LegacyGuildInspectionReport report = LegacyGuildManifestBuilder.Build(snapshot);
            if (!Same(report.SourceManifestSha256, source.ExpectedGuildSourceManifestSha256)) throw new LegacyMigrationException("ReviewedPlanConflict", "A guild source differs from the reviewed artifact.");
            totalRecords += snapshot.Guilds.Count; totalBytes += PhysicalPayloadBytes(snapshot);
            if (totalRecords > limits.MaxRecords) throw new LegacyMigrationException("LegacyBatchRecordLimitExceeded", "The guild batch exceeds the record bound.");
            if (totalBytes > limits.MaxTotalPayloadBytes) throw new LegacyMigrationException("LegacyBatchPayloadLimitExceeded", "The guild batch exceeds the payload bound.");
            var guilds = new List<PlannedGuildRecord>(snapshot.Guilds.Count);
            foreach (LegacyGuildStoredRecord guild in snapshot.Guilds.OrderBy(static item => item.GuildId, StringComparer.Ordinal))
            {
                if (!guildIds.Add(guild.GuildId)) throw new LegacyMigrationException("DuplicateGuildAcrossSources", "A guild appears in more than one source.");
                var members = new List<PlannedGuildMember>(guild.Snapshot.MemberUserIds.Count);
                for (int member = 0; member < guild.Snapshot.MemberUserIds.Count; member++) { string user = guild.Snapshot.MemberUserIds[member]; if (!users.Add(user)) throw new LegacyMigrationException("DuplicateGuildUserAcrossSources", "A guild user appears more than once in the source batch."); members.Add(new PlannedGuildMember(user, member + 1)); }
                guilds.Add(new PlannedGuildRecord(guild.GuildId, guild.Snapshot.Name, guild.Snapshot.MasterUserId, guild.Revision, guild.Revision, LegacyGuildManifestBuilder.CanonicalHash(guild.Snapshot), Array.AsReadOnly(members.ToArray())));
            }
            planned.Add(new PlannedGuildSource(source.LogicalId, snapshot.SourceIdentitySha256, report.SourceManifestSha256, Array.AsReadOnly(guilds.ToArray())));
        }
        string batch = ComputeBatchHash(planned);
        if (!Same(batch, artifact.GuildBatchManifestSha256)) throw new LegacyMigrationException("ReviewedPlanConflict", "The guild batch manifest differs from the artifact.");
        if (!Same(artifact.GuildPlanSha256, GuildCutoverPlanArtifact.ComputeHash(artifact))) throw new LegacyMigrationException("GuildPlanHashMismatch", "The guild plan hash differs from the artifact.");
        return new CanonicalGuildImportPlan(batch, artifact.GuildPlanSha256, Array.AsReadOnly(planned.ToArray()));
    }

    internal static string ComputeBatchHash(IReadOnlyList<PlannedGuildSource> sources)
    {
        using var stream = new MemoryStream(); Write(stream, "legacy-guild-batch-v1"); WriteInt(stream, sources.Count);
        foreach (PlannedGuildSource source in sources) { Write(stream, source.LogicalId); Write(stream, source.SourceIdentitySha256); Write(stream, source.GuildManifestSha256); }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }
    internal static long PhysicalPayloadBytes(LegacyGuildSourceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Layout == "registry")
        {
            if (snapshot.ContainerRawPayload is null) throw new LegacyMigrationException("InvalidLegacyGuildSource", "A registry guild source is missing its physical payload.");
            return Encoding.UTF8.GetByteCount(snapshot.ContainerRawPayload);
        }
        return snapshot.Guilds.Sum(static guild => (long)guild.PayloadBytes);
    }
    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);
    private static void Write(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt(stream, bytes.Length); stream.Write(bytes); }
    private static void WriteInt(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
}
