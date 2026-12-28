namespace GatewayServer
{
    /// <summary>canonical user ID から、プロトコル上限内の安定した既定ギルド名を作ります。</summary>
    internal static class GuildDefaultName
    {
        private const string Suffix = " の団";

        public static string Create(string? canonicalUserId)
        {
            string prefix = canonicalUserId ?? string.Empty;
            int maxPrefixLength = GuildService.MaxNameLength - Suffix.Length;
            if (prefix.Length > maxPrefixLength)
            {
                int length = maxPrefixLength;
                if (length > 0 && char.IsHighSurrogate(prefix[length - 1]) &&
                    length < prefix.Length && char.IsLowSurrogate(prefix[length]))
                {
                    length--;
                }
                prefix = prefix[..length];
            }
            return prefix + Suffix;
        }
    }
}
