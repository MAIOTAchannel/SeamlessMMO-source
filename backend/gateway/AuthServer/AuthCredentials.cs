namespace AuthServer;

internal static class AuthCredentials
{
    internal const int MinUsernameLength = 3;
    internal const int MaxUsernameLength = 32;
    internal const int MinPasswordLength = 8;

    internal static string? Validate(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) ||
            username.Length is < MinUsernameLength or > MaxUsernameLength)
            return $"Username must be {MinUsernameLength}-{MaxUsernameLength} characters.";

        foreach (char c in username)
        {
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '-')
                return "Username may contain only letters, digits, '_' and '-'.";
        }

        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            return $"Password must be at least {MinPasswordLength} characters.";

        return null;
    }
}
