using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AuthServer;

internal static class ControlPanelUsersCli
{
    private const int MaxInputCharacters = 64 * 1024;
    private const int MaxSearchLength = 128;
    private const int MaxLimit = 100;
    private const int MaxOffset = 1_000_000;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static async Task<int> RunAsync()
    {
        try
        {
            string input = await ReadInputAsync(Console.In);
            if (input.Length > 0 && input[0] == '\uFEFF') input = input[1..];
            using JsonDocument document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ControlPanelUsersException(400, "要求を確認してください。");

            AuthServerOptions options = AuthServerOptions.FromEnvironment();
            var store = new UserStore(options.DatabasePath, requireExisting: true);
            if (!store.Exists()) throw new ControlPanelUsersException(400, "既存のアカウントデータを開けません。AuthServer の設定を確認してください。");
            if (!store.HasManagementRevisionColumn()) throw new ControlPanelUsersException(400, "アカウント管理には更新済みの AuthServer が必要です。");

            object response = Execute(document.RootElement, store);
            Write(response);
            return 0;
        }
        catch (ControlPanelUsersException exception)
        {
            Write(new { ok = false, status = exception.StatusCode, error = exception.Message });
            return 0;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            Write(new { ok = false, status = 503, error = "アカウントデータが使用中です。少し待ってから再試行してください。" });
            return 0;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            Write(new { ok = false, status = 409, error = "同じユーザー名のアカウントが既にあります。" });
            return 0;
        }
        catch
        {
            Write(new { ok = false, status = 500, error = "アカウント操作に失敗しました。" });
            return 0;
        }
    }

    private static object Execute(JsonElement request, UserStore store)
    {
        string action = RequiredString(request, "action", 16);
        return action switch
        {
            "list" => List(request, store),
            "create" => Create(request, store),
            "update" => Update(request, store),
            "delete" => Delete(request, store),
            _ => throw new ControlPanelUsersException(400, "操作を確認してください。"),
        };
    }

    private static object List(JsonElement request, UserStore store)
    {
        string search = OptionalString(request, "search", MaxSearchLength) ?? string.Empty;
        int limit = OptionalInteger(request, "limit", 50, 1, MaxLimit);
        int offset = OptionalInteger(request, "offset", 0, 0, MaxOffset);
        var result = store.ListControlPanelUsers(search, limit, offset);
        return new
        {
            ok = true,
            rows = result.Rows.Select(ToPublicRow),
            hasMore = result.HasMore,
        };
    }

    private static object Create(JsonElement request, UserStore store)
    {
        string username = RequiredString(request, "username", AuthCredentials.MaxUsernameLength);
        string password = RequiredString(request, "password", MaxInputCharacters);
        ValidateCredentials(username, password);
        UserStore.ControlPanelUserRecord row = store.CreateControlPanelUser(username, password);
        return new { ok = true, changed = 1, row = ToPublicRow(row) };
    }

    private static object Update(JsonElement request, UserStore store)
    {
        string userId = RequiredString(request, "userId", 128);
        long version = RequiredVersion(request);
        string username = RequiredString(request, "username", AuthCredentials.MaxUsernameLength);
        string? password = OptionalString(request, "password", MaxInputCharacters);
        ValidateCredentials(username, password ?? new string('x', AuthCredentials.MinPasswordLength));
        try
        {
            UserStore.ControlPanelUserRecord row = store.UpdateControlPanelUser(userId, version, username, password);
            return new { ok = true, changed = 1, row = ToPublicRow(row) };
        }
        catch (ControlPanelConcurrencyException)
        {
            throw new ControlPanelUsersException(409, "アカウントは変更または削除されています。表示を更新して再試行してください。");
        }
    }

    private static object Delete(JsonElement request, UserStore store)
    {
        string userId = RequiredString(request, "userId", 128);
        long version = RequiredVersion(request);
        try
        {
            store.DeleteControlPanelUser(userId, version);
            return new { ok = true, changed = 1 };
        }
        catch (ControlPanelConcurrencyException)
        {
            throw new ControlPanelUsersException(409, "アカウントは変更または削除されています。表示を更新して再試行してください。");
        }
    }

    private static object ToPublicRow(UserStore.ControlPanelUserRecord row)
        => new
        {
            userId = row.UserId,
            username = row.Username,
            createdAtUtc = row.CreatedAtUtc,
            lastLoginUtc = row.LastLoginUtc,
            version = row.ManagementRevision.ToString(CultureInfo.InvariantCulture),
        };

    private static void ValidateCredentials(string username, string password)
    {
        if (AuthCredentials.Validate(username, password) is not null)
            throw new ControlPanelUsersException(400, "ユーザー名またはパスワードの形式を確認してください。");
    }

    private static long RequiredVersion(JsonElement request)
    {
        string value = RequiredString(request, "version", 32);
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long version) || version < 0)
            throw new ControlPanelUsersException(400, "表示を更新して再試行してください。");
        return version;
    }

    private static string RequiredString(JsonElement request, string name, int maxLength)
        => OptionalString(request, name, maxLength) is { Length: > 0 } value
            ? value
            : throw new ControlPanelUsersException(400, "要求を確認してください。");

    private static string? OptionalString(JsonElement request, string name, int maxLength)
    {
        if (!request.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new ControlPanelUsersException(400, "要求を確認してください。");
        string text = value.GetString() ?? string.Empty;
        if (text.Length > maxLength || text.IndexOf('\0') >= 0) throw new ControlPanelUsersException(400, "要求を確認してください。");
        return text;
    }

    private static int OptionalInteger(JsonElement request, string name, int fallback, int minimum, int maximum)
    {
        if (!request.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return fallback;
        if (!value.TryGetInt32(out int number) || number < minimum || number > maximum)
            throw new ControlPanelUsersException(400, "要求を確認してください。");
        return number;
    }

    private static async Task<string> ReadInputAsync(TextReader reader)
    {
        var builder = new StringBuilder();
        char[] buffer = new char[4096];
        while (true)
        {
            int read = await reader.ReadAsync(buffer);
            if (read == 0) break;
            if (builder.Length + read > MaxInputCharacters) throw new ControlPanelUsersException(400, "要求が大きすぎます。");
            builder.Append(buffer, 0, read);
        }
        if (builder.Length == 0) throw new ControlPanelUsersException(400, "要求を確認してください。");
        return builder.ToString();
    }

    private static void Write(object response)
    {
        Console.Out.Write(JsonSerializer.Serialize(response, JsonOptions));
        Console.Out.Flush();
    }
}

internal sealed class ControlPanelUsersException(int statusCode, string message) : Exception(message)
{
    internal int StatusCode { get; } = statusCode;
}
