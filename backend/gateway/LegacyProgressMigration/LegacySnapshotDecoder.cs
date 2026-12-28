using System.Text.Json;
using System.Text.Json.Serialization;

namespace Seamless.LegacyProgress;

internal static class LegacySnapshotDecoder
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 64,
    };

    internal static LegacyPlayerProgressSnapshotV1 Decode(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            throw new LegacyMigrationException("LegacyPayloadEmpty", "A legacy player payload is empty.");

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 64 });
            RejectDuplicateProperties(document.RootElement, "$", 0);
            LegacyPlayerProgressSnapshotV1 snapshot = JsonSerializer.Deserialize<LegacyPlayerProgressSnapshotV1>(payload, Options)
                ?? throw new LegacyMigrationException("LegacyPayloadNull", "A legacy player payload decoded to null.");
            if (snapshot.SchemaVersion > LegacyPlayerProgressSnapshotV1.CurrentSchemaVersion)
                throw new LegacyMigrationException("UnsupportedLegacySchema", "A legacy player payload uses a newer schema version.");
            return snapshot with { SchemaVersion = LegacyPlayerProgressSnapshotV1.CurrentSchemaVersion };
        }
        catch (JsonException exception)
        {
            throw new LegacyMigrationException("LegacyPayloadInvalidJson", "A legacy player payload is not valid schema-v1 JSON.", exception);
        }
    }

    private static void RejectDuplicateProperties(JsonElement element, string path, int depth)
    {
        if (depth > 64)
            throw new LegacyMigrationException("LegacyPayloadTooDeep", "A legacy player payload exceeds the supported nesting depth.");

        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new LegacyMigrationException("LegacyPayloadDuplicateProperty", "A legacy player payload contains duplicate JSON properties at " + path + ".");
                RejectDuplicateProperties(property.Value, path + "." + property.Name, depth + 1);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement child in element.EnumerateArray())
                RejectDuplicateProperties(child, path + "[" + index++ + "]", depth + 1);
        }
    }
}

internal sealed class LegacyMigrationException : Exception
{
    internal LegacyMigrationException(string code, string message, Exception? innerException = null) : base(message, innerException) => Code = code;
    internal string Code { get; }
}
