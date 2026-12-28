using System.Text;
using System.Text.Json;

namespace Seamless.LegacyProgress;

internal static class LegacyGuildSnapshotDecoder
{
    internal static LegacyGuildSnapshotV1 DecodeGuild(string payload)
    {
        using JsonDocument document = Parse(payload);
        return DecodeGuildDocument(document);
    }

    internal static LegacyGuildRegistrySnapshotV1 DecodeRegistry(string payload)
    {
        using JsonDocument document = Parse(payload);
        JsonElement root = document.RootElement;
        RequireObject(root); RequireProperties(root, "SchemaVersion", "Guilds");
        RequireVersion(root.GetProperty("SchemaVersion"));
        JsonElement guilds = root.GetProperty("Guilds");
        if (guilds.ValueKind != JsonValueKind.Array) Fail();
        var values = new List<LegacyGuildRegistryEntryV1>();
        foreach (JsonElement guild in guilds.EnumerateArray()) values.Add(new LegacyGuildRegistryEntryV1(DecodeGuildObject(guild), guild.GetRawText()));
        ValidateAcrossGuilds(values.Select(static value => value.Snapshot).ToArray());
        return new LegacyGuildRegistrySnapshotV1(values);
    }

    internal static void ValidateAcrossGuilds(IReadOnlyList<LegacyGuildSnapshotV1> guilds)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal); var users = new HashSet<string>(StringComparer.Ordinal);
        foreach (LegacyGuildSnapshotV1 guild in guilds)
        {
            if (!ids.Add(guild.GuildId)) Fail();
            foreach (string user in guild.MemberUserIds) if (!users.Add(user)) Fail();
        }
    }

    private static LegacyGuildSnapshotV1 DecodeGuildDocument(JsonDocument document) => DecodeGuildObject(document.RootElement);
    private static LegacyGuildSnapshotV1 DecodeGuildObject(JsonElement root)
    {
        RequireObject(root); RequireProperties(root, "SchemaVersion", "GuildId", "Name", "MasterUserId", "MemberUserIds");
        RequireVersion(root.GetProperty("SchemaVersion"));
        string id = RequireText(root.GetProperty("GuildId"), 128);
        string name = RequireText(root.GetProperty("Name"), 24);
        string master = RequireText(root.GetProperty("MasterUserId"), 128);
        JsonElement members = root.GetProperty("MemberUserIds"); if (members.ValueKind != JsonValueKind.Array) Fail();
        var result = new List<string>(); var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement member in members.EnumerateArray()) { string value = RequireText(member, 128); if (!unique.Add(value)) Fail(); result.Add(value); }
        if (result.Count is < 1 or > 50 || !unique.Contains(master)) Fail();
        return new LegacyGuildSnapshotV1(id, name, master, result.ToArray());
    }

    private static JsonDocument Parse(string payload)
    {
        try { return JsonDocument.Parse(payload, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow }); }
        catch (JsonException) { Fail(); throw; }
    }
    private static void RequireProperties(JsonElement value, params string[] expected)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject()) if (!seen.Add(property.Name) || !expected.Contains(property.Name, StringComparer.Ordinal)) Fail();
        if (seen.Count != expected.Length || expected.Any(name => !seen.Contains(name))) Fail();
    }
    private static void RequireObject(JsonElement value) { if (value.ValueKind != JsonValueKind.Object) Fail(); }
    private static void RequireVersion(JsonElement value) { if (!value.TryGetInt32(out int version) || version != 1) Fail(); }
    private static string RequireText(JsonElement value, int maxCharacters)
    {
        if (value.ValueKind != JsonValueKind.String) { Fail(); return string.Empty; }
        string? text = value.GetString(); if (string.IsNullOrEmpty(text) || text.Length > maxCharacters || Encoding.UTF8.GetByteCount(text) > 512 || text != text.Trim()) Fail();
        return text!;
    }
    private static void Fail() => throw new LegacyMigrationException("InvalidLegacyGuildSnapshot", "The legacy guild snapshot is not strict V1 data.");
}
