using System.Text.Json;
using Npgsql;

namespace Seamless.Progress;

internal static class StoredProgressResult
{
    internal static T Read<T>(string payload, ProgressDatabase database, Func<T, bool> valid, JsonSerializerOptions? options = null) where T : class
    {
        try
        {
            T? value = JsonSerializer.Deserialize<T>(payload, options);
            if (value is null || !valid(value)) throw new JsonException("Stored result invariants are invalid.");
            return value;
        }
        catch (JsonException)
        {
            database.MarkSchemaInvalid();
            throw new NpgsqlException("Stored progress result is unavailable.");
        }
    }
}
