namespace Seamless.LegacyProgress;

internal sealed record LegacyGuildSnapshotV1(
    string GuildId,
    string Name,
    string MasterUserId,
    IReadOnlyList<string> MemberUserIds);

internal sealed record LegacyGuildRegistryEntryV1(LegacyGuildSnapshotV1 Snapshot, string RawPayload);
internal sealed record LegacyGuildRegistrySnapshotV1(IReadOnlyList<LegacyGuildRegistryEntryV1> Guilds);
