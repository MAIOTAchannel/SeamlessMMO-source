using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.LegacyProgress;

internal sealed record LegacyGuildManifestEntry(string GuildId, long SourceRevision, string CanonicalPayloadSha256, string RawPayloadSha256, string MembershipOrderedSetSha256);
internal sealed record LegacyGuildInspectionReport(int Version, string SourceKind, string SourceIdentitySha256, string Layout, long? ContainerRevision, string? ContainerRawPayloadSha256, int GuildCount, string SourceManifestSha256, IReadOnlyList<LegacyGuildManifestEntry> Guilds);

internal static class LegacyGuildManifestBuilder
{
    internal static LegacyGuildInspectionReport Build(LegacyGuildSourceSnapshot source)
    {
        LegacyGuildSnapshotDecoder.ValidateAcrossGuilds(source.Guilds.Select(static value => value.Snapshot).ToArray());
        LegacyGuildManifestEntry[] entries = source.Guilds.OrderBy(static value => value.GuildId, StringComparer.Ordinal).Select(static value => new LegacyGuildManifestEntry(value.GuildId, value.Revision, CanonicalHash(value.Snapshot), Hash(value.RawPayload), OrderedMembersHash(value.Snapshot.MemberUserIds))).ToArray();
        string? containerRawPayloadSha256 = source.ContainerRawPayload is null ? null : Hash(source.ContainerRawPayload);
        using var stream = new MemoryStream(); Write(stream, "legacy-guild-manifest-v1"); Write(stream, source.SourceKind); Write(stream, source.SourceIdentitySha256); Write(stream, source.Layout); Write(stream, source.ContainerRevision?.ToString() ?? string.Empty); Write(stream, containerRawPayloadSha256 ?? string.Empty); WriteInt(stream, entries.Length);
        foreach (LegacyGuildManifestEntry entry in entries) { Write(stream, entry.GuildId); Write(stream, entry.SourceRevision.ToString()); Write(stream, entry.CanonicalPayloadSha256); Write(stream, entry.RawPayloadSha256); Write(stream, entry.MembershipOrderedSetSha256); }
        return new LegacyGuildInspectionReport(1, source.SourceKind, source.SourceIdentitySha256, source.Layout, source.ContainerRevision, containerRawPayloadSha256, entries.Length, Convert.ToHexStringLower(SHA256.HashData(stream.ToArray())), entries);
    }
    internal static string CanonicalHash(LegacyGuildSnapshotV1 value) { using var stream = new MemoryStream(); Write(stream, "legacy-guild-v1"); Write(stream, value.GuildId); Write(stream, value.Name); Write(stream, value.MasterUserId); WriteInt(stream, value.MemberUserIds.Count); foreach (string member in value.MemberUserIds) Write(stream, member); return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray())); }
    internal static string OrderedMembersHash(IReadOnlyList<string> values) { using var stream = new MemoryStream(); Write(stream, "legacy-guild-members-v1"); WriteInt(stream, values.Count); foreach (string value in values) Write(stream, value); return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray())); }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static void Write(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); WriteInt(stream, bytes.Length); stream.Write(bytes); }
    private static void WriteInt(Stream stream, int value) { Span<byte> bytes = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(bytes, value); stream.Write(bytes); }
}
