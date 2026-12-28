namespace GatewayServer;

/// <summary>
/// 新しいゾーン名指定を優先しつつ、既存クライアントの初期ゾーンID指定を維持します。
/// </summary>
public static class InitialZoneSelection
{
    public const string DefaultZoneNameEnvironmentVariable = "GATEWAY_DEFAULT_INITIAL_ZONE_NAME";

    // ID 1 remains the legacy client's default-request marker, not the deployment's runtime ID.
    public static string ReadDefaultZoneName(Func<string, string?> getEnvironmentVariable)
    {
        string? value = getEnvironmentVariable(DefaultZoneNameEnvironmentVariable);
        if (value is null) return "Zone_Default";
        if (value.Length is < 1 or > 128 || value != value.Trim() || value.Any(char.IsControl))
            throw new InitialZoneConfigurationException(
                $"{DefaultZoneNameEnvironmentVariable} must be a non-empty zone name of at most 128 characters without surrounding whitespace or control characters.");
        return value;
    }

    public static bool ShouldUseConnectedZoneId(
        string? requestedZoneName,
        int requestedZoneId,
        int legacyInitialZoneId)
        => string.IsNullOrWhiteSpace(requestedZoneName) &&
           requestedZoneId >= 0 &&
           requestedZoneId != legacyInitialZoneId;

    public static string? ResolvePreferredZoneName(
        string? requestedZoneName,
        int requestedZoneId,
        int legacyInitialZoneId,
        string legacyInitialZoneName)
    {
        if (!string.IsNullOrWhiteSpace(requestedZoneName))
            return requestedZoneName.Trim();

        return requestedZoneId == legacyInitialZoneId ? legacyInitialZoneName : null;
    }
}

public sealed class InitialZoneConfigurationException(string message) : Exception(message);
